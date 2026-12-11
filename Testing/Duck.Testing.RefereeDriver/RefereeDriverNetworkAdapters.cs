using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace Duck.Testing.RefereeDriver;

public interface IRefereePacketReceiver
{
    ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);
}

public sealed class UdpRefereeCommandSource : IRefereeCommandSource, IDisposable
{
    public const string DefaultMulticastAddress = "224.5.23.1";
    public const int DefaultPort = 11003;

    private readonly IRefereePacketReceiver receiver;
    private readonly IDisposable? ownedReceiver;
    private readonly bool observeTouchLineOut;

    public UdpRefereeCommandSource(
        string multicastAddress = DefaultMulticastAddress,
        int port = DefaultPort,
        IPAddress? interfaceAddress = null)
    {
        var udpReceiver = new UdpMulticastPacketReceiver(multicastAddress, port, interfaceAddress);
        receiver = udpReceiver;
        ownedReceiver = udpReceiver;
    }

    public UdpRefereeCommandSource(IRefereePacketReceiver receiver, bool observeTouchLineOut = false)
    {
        this.receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));
        this.observeTouchLineOut = observeTouchLineOut;
    }

    public async ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
        uint? previousCommandCounter,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var packet = await receiver.ReceiveAsync(cancellationToken);
            var referee = Referee.Parser.ParseFrom(packet.ToArray());
            if (previousCommandCounter is null ||
                referee.CommandCounter > previousCommandCounter ||
                referee.Stage == Referee.Types.Stage.PostGame)
            {
                return new RefereeCommandSnapshot(
                    referee.Command,
                    referee.CommandCounter,
                    referee.Yellow?.Name ?? string.Empty,
                    referee.Stage,
                    referee.PacketTimestamp,
                    referee.Blue?.Score ?? 0,
                    referee.Yellow?.Score ?? 0,
                    referee.HasNextCommand ? referee.NextCommand : null,
                    referee.DesignatedPosition is not null ? referee.DesignatedPosition.X : null,
                    referee.DesignatedPosition is not null ? referee.DesignatedPosition.Y : null,
                    referee.HasBlueTeamOnPositiveHalf ? referee.BlueTeamOnPositiveHalf : null,
                    referee.HasStageTimeLeft ? referee.StageTimeLeft : null,
                    referee.HasCommandTimestamp ? referee.CommandTimestamp : null,
                    referee.Blue?.Name,
                    referee.HasSourceIdentifier ? referee.SourceIdentifier : null)
                {
                    TouchLineOutEvent = observeTouchLineOut ? GetOfficialTouchLineOutEvent(referee) : null,
                };
            }
        }
    }

    internal static string? GetOfficialTouchLineOutEvent(Referee referee)
    {
        if (referee.Command is not (Referee.Types.Command.BallPlacementBlue or Referee.Types.Command.BallPlacementYellow))
            return null;

        // These two fouls keep the placement position and restart command in the
        // pinned Game Controller. Stop at any event that might replace the restart.
        var index = referee.GameEvents.Count - 1;
        while (index >= 0 && referee.GameEvents[index] is
            ({ BotInterferedPlacement: not null } or { BotTooFastInStop: not null }))
            index--;

        if (index < 0 || referee.GameEvents[index] is not { BallLeftFieldTouchLine: { } outEvent } touchLine ||
            (outEvent.ByTeam, referee.NextCommand) is not
                ((Team.Blue, Referee.Types.Command.DirectFreeYellow) or (Team.Yellow, Referee.Types.Command.DirectFreeBlue)))
            return null;

        if (touchLine.HasId && !string.IsNullOrWhiteSpace(touchLine.Id))
            return touchLine.Id;
        return touchLine.HasCreatedTimestamp ? $"timestamp:{touchLine.CreatedTimestamp}" : null;
    }

    public void Dispose()
    {
        ownedReceiver?.Dispose();
    }

    private sealed class UdpMulticastPacketReceiver : IRefereePacketReceiver, IDisposable
    {
        private readonly UdpClient client;

        public UdpMulticastPacketReceiver(
            string multicastAddress,
            int port,
            IPAddress? interfaceAddress)
        {
            var group = IPAddress.Parse(multicastAddress);
            if (group.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new ArgumentException(
                    "Referee multicast address must be IPv4.",
                    nameof(multicastAddress));
            }

            client = new UdpClient(AddressFamily.InterNetwork)
            {
                ExclusiveAddressUse = false,
            };
            client.Client.SetSocketOption(
                SocketOptionLevel.Socket,
                SocketOptionName.ReuseAddress,
                true);
            client.Client.Bind(new IPEndPoint(IPAddress.Any, port));

            if (interfaceAddress is null)
            {
                client.JoinMulticastGroup(group);
            }
            else
            {
                client.JoinMulticastGroup(group, interfaceAddress);
            }
        }

        public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken)
        {
            var datagram = await client.ReceiveAsync(cancellationToken);
            return datagram.Buffer;
        }

        public void Dispose()
        {
            client.Dispose();
        }
    }
}

public interface IGameControllerWebSocketTransport
{
    Task SendJsonAsync(Uri endpoint, string json, CancellationToken cancellationToken);

    Task<GameControllerContinuationState?> ReadContinuationStateAsync(
        Uri endpoint, CancellationToken cancellationToken);

    Task<bool?> ReadAutoContinueAsync(Uri endpoint, CancellationToken cancellationToken) =>
        Task.FromResult<bool?>(null);

    Task<bool> SendConfigDeltaAndWaitForAutoContinueAsync(
        Uri endpoint,
        string json,
        bool expectedAutoContinue,
        CancellationToken cancellationToken) => Task.FromResult(false);
}

internal enum GameControllerSendMilestone
{
    InitialOutputReceived,
    SendStarted,
    SendFinished,
}

public static class GameControllerWebSocketTransportOperations
{
    private static readonly TimeSpan ConfigConfirmationTimeout = TimeSpan.FromSeconds(3);

    public static Task<GameControllerContinuationState?> ReadContinuationStateAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Uri endpoint,
        CancellationToken cancellationToken) =>
        new GameControllerStateClient(endpoint, connect).ReadContinuationStateAsync(cancellationToken);

    public static Task SendJsonAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Uri endpoint,
        string json,
        CancellationToken cancellationToken) =>
        SendJsonAsync(connect, endpoint, json, cancellationToken, null);

    internal static async Task SendJsonAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Uri endpoint,
        string json,
        CancellationToken cancellationToken,
        Action<GameControllerSendMilestone, Exception?>? observe)
    {
        using var socket = await connect(endpoint, cancellationToken).ConfigureAwait(false);
        Exception? sendError = null;
        try
        {
            _ = await ReceiveTextMessageAsync(socket, cancellationToken).ConfigureAwait(false);
            observe?.Invoke(GameControllerSendMilestone.InitialOutputReceived, null);
            var payload = Encoding.UTF8.GetBytes(json);
            cancellationToken.ThrowIfCancellationRequested();
            observe?.Invoke(GameControllerSendMilestone.SendStarted, null);
            await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text,
                endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            sendError = exception;
            throw;
        }
        finally
        {
            try
            {
                observe?.Invoke(GameControllerSendMilestone.SendFinished, sendError);
            }
            finally
            {
                await CloseOutputGracefullyAsync(socket).ConfigureAwait(false);
            }
        }
    }

    internal static async Task CloseOutputGracefullyAsync(WebSocket socket)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        try
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "request complete", timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Closing is best-effort and must not replace the request result or cancellation.
        }
        catch (WebSocketException)
        {
            // A peer that already closed is already being torn down.
        }
    }

    public static async Task<bool?> ReadAutoContinueAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Uri endpoint,
        CancellationToken cancellationToken)
    {
        using var timeout = CreateConfigTimeout(cancellationToken);
        try
        {
            var socket = await connect(endpoint, timeout.Token).ConfigureAwait(false);
            try
            {
                while (true)
                {
                    var message = await ReceiveTextMessageAsync(socket, timeout.Token).ConfigureAwait(false);
                    if (TryReadAutoContinue(message, out var enabled))
                        return enabled;
                }
            }
            finally
            {
                await CloseOutputGracefullyAsync(socket).ConfigureAwait(false);
                socket.Dispose();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Game Controller did not publish its autoContinue config within three seconds.");
        }
    }

    public static async Task<bool> SendConfigDeltaAndWaitForAutoContinueAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Uri endpoint,
        string json,
        bool expectedAutoContinue,
        CancellationToken cancellationToken)
    {
        using var timeout = CreateConfigTimeout(cancellationToken);
        try
        {
            var socket = await connect(endpoint, timeout.Token).ConfigureAwait(false);
            try
            {
                _ = await ReceiveTextMessageAsync(socket, timeout.Token).ConfigureAwait(false);
                await SendTextMessageAsync(socket, json, timeout.Token).ConfigureAwait(false);
                while (true)
                {
                    var message = await ReceiveTextMessageAsync(socket, timeout.Token).ConfigureAwait(false);
                    if (TryReadAutoContinue(message, out var enabled) && enabled == expectedAutoContinue)
                        return true;
                }
            }
            finally
            {
                await CloseOutputGracefullyAsync(socket).ConfigureAwait(false);
                socket.Dispose();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Game Controller did not confirm autoContinue={expectedAutoContinue} within three seconds.");
        }
    }

    public static bool TryReadAutoContinue(string outputJson, out bool enabled)
    {
        enabled = false;
        using var document = System.Text.Json.JsonDocument.Parse(outputJson);
        if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("config", out var config) ||
            config.ValueKind != System.Text.Json.JsonValueKind.Object)
            return false;

        if (!config.TryGetProperty("autoContinue", out var value) &&
            !config.TryGetProperty("auto_continue", out value))
            return false;

        if (value.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
            return false;
        enabled = value.GetBoolean();
        return true;
    }

    private static CancellationTokenSource CreateConfigTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConfigConfirmationTimeout);
        return timeout;
    }

    private static async Task SendTextMessageAsync(WebSocket socket, string json, CancellationToken cancellationToken)
    {
        await socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text,
            endOfMessage: true, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReceiveTextMessageAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("Game Controller closed the control WebSocket before Output.config was received.");
            if (result.MessageType != WebSocketMessageType.Text)
                throw new InvalidOperationException($"Game Controller control WebSocket returned {result.MessageType} instead of text Output.");

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, checked((int)message.Length));
        }
    }
}

public sealed class GameControllerWebSocketControlClient : IGameControllerControlClient
{
    public static Uri DefaultEndpoint { get; } = new("ws://127.0.0.1:8082/api/control");

    private readonly IGameControllerWebSocketTransport transport;
    private readonly Uri endpoint;

    public GameControllerWebSocketControlClient(Uri? endpoint = null)
        : this(new ClientWebSocketJsonTransport(ClientWebSocketJsonTransport.ConnectAsync), endpoint)
    {
    }

    internal GameControllerWebSocketControlClient(
        Uri endpoint, Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Action<GameControllerSendMilestone, Exception?> observeSend)
        : this(new ClientWebSocketJsonTransport(connect, observeSend), endpoint)
    {
    }

    public GameControllerWebSocketControlClient(
        IGameControllerWebSocketTransport transport,
        Uri? endpoint = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.endpoint = endpoint ?? DefaultEndpoint;
    }

    public Task SendContinueActionAsync(
        GameControllerContinueAction action,
        CancellationToken cancellationToken)
    {
        return transport.SendJsonAsync(
            endpoint,
            CreateContinueActionMessage(action),
            cancellationToken);
    }

    public Task<bool?> ReadAutoContinueAsync(CancellationToken cancellationToken) =>
        transport.ReadAutoContinueAsync(endpoint, cancellationToken);

    public Task<bool> SetAutoContinueAsync(bool enabled, CancellationToken cancellationToken) =>
        transport.SendConfigDeltaAndWaitForAutoContinueAsync(
            endpoint,
            CreateAutoContinueConfigMessage(enabled),
            enabled,
            cancellationToken);

    public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
        transport.ReadContinuationStateAsync(endpoint, cancellationToken);

    public Task SendYellowTeamNameAsync(string teamName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamName);
        return transport.SendJsonAsync(
            endpoint,
            CreateYellowTeamNameMessage(teamName),
            cancellationToken);
    }

    public static string CreateYellowTeamNameMessage(string teamName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamName);
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            change = new
            {
                update_team_state_change = new
                {
                    for_team = "YELLOW",
                    team_name = teamName,
                },
            },
        });
    }

    public static string CreateContinueActionMessage(GameControllerContinueAction action)
    {
        return $"{{\"continue_action\":{{\"type\":\"{GetContinueActionName(action)}\",\"for_team\":\"UNKNOWN\"}}}}";
    }

    internal static string GetContinueActionName(GameControllerContinueAction action) => action switch
    {
        GameControllerContinueAction.ResumeFromHalt => "RESUME_FROM_HALT",
        GameControllerContinueAction.NextCommand => "NEXT_COMMAND",
        GameControllerContinueAction.ForceStart => "FORCE_START",
        GameControllerContinueAction.NormalStart => "NORMAL_START",
        GameControllerContinueAction.StopGame => "STOP_GAME",
        GameControllerContinueAction.NextStage => "NEXT_STAGE",
        GameControllerContinueAction.EndGame => "END_GAME",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    public static string CreateAutoContinueConfigMessage(bool enabled) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            config_delta = new { auto_continue = enabled },
        });

    private sealed class ClientWebSocketJsonTransport(
        Func<Uri, CancellationToken, Task<WebSocket>> connect, Action<GameControllerSendMilestone, Exception?>? observe = null)
        : IGameControllerWebSocketTransport
    {
        public Task SendJsonAsync(
            Uri endpoint,
            string json,
            CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.SendJsonAsync(connect, endpoint, json, cancellationToken, observe);

        public Task<bool?> ReadAutoContinueAsync(Uri endpoint, CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.ReadAutoContinueAsync(connect, endpoint, cancellationToken);

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(
            Uri endpoint, CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.ReadContinuationStateAsync(
                connect, endpoint, cancellationToken);

        public Task<bool> SendConfigDeltaAndWaitForAutoContinueAsync(
            Uri endpoint, string json, bool expectedAutoContinue, CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.SendConfigDeltaAndWaitForAutoContinueAsync(
                connect, endpoint, json, expectedAutoContinue, cancellationToken);

        internal static async Task<WebSocket> ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
        {
            var socket = new ClientWebSocket();
            try
            {
                await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}
