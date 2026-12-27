using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Duck.Testing.RefereeDriver;

public interface IRefereePacketReceiver
{
    ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>UDP の受信境界で取得した時刻を審判パケットと一緒に返す受信器です。</summary>
internal interface IRefereeTimestampedPacketReceiver
{
    /// <summary>審判パケットを、受信境界で観測した時刻とともに受け取ります。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>パケットと受信時刻。時刻が分からない場合は診断理由を含むことがあります。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    ValueTask<RefereePacketReceiveResult> ReceiveWithTimestampAsync(CancellationToken cancellationToken);
}

/// <summary>受信した審判パケットと、受信時刻または時刻を得られなかった理由です。</summary>
/// <param name="Payload">受信したパケットのバイト列。</param>
/// <param name="ReceivedAtUtc">受信境界の UTC 時刻。確認できなければ null。</param>
/// <param name="TimestampDiagnostic">受信時刻が分からない理由。分かる場合は null。</param>
internal sealed record RefereePacketReceiveResult(ReadOnlyMemory<byte> Payload, DateTimeOffset? ReceivedAtUtc,
    string? TimestampDiagnostic = null);

/// <summary>UDP で受信した審判パケットを、試合進行の観測に使う状態に変換します。</summary>
public sealed class UdpRefereeCommandSource : IRefereeCommandSource, IDisposable
{
    public const string DefaultMulticastAddress = "224.5.23.1";
    public const int DefaultPort = 11003;

    private readonly IRefereePacketReceiver receiver;
    private readonly IDisposable? ownedReceiver;
    private readonly bool observeOfficialPlacement;
    private readonly TimeProvider clock;

    /// <summary>指定したマルチキャストグループに参加し、審判指令を受信します。</summary>
    /// <param name="multicastAddress">受信する IPv4 マルチキャストアドレス。</param>
    /// <param name="port">受信する UDP ポート番号。</param>
    /// <param name="interfaceAddress">参加に使うネットワークインターフェイスのアドレス。省略時は既定の経路を使います。</param>
    /// <param name="timeProvider">受信時点を記録する時計。省略時はシステムの時計を使います。</param>
    public UdpRefereeCommandSource(
        string multicastAddress = DefaultMulticastAddress,
        int port = DefaultPort,
        IPAddress? interfaceAddress = null,
        TimeProvider? timeProvider = null)
    {
        var udpReceiver = new UdpMulticastPacketReceiver(multicastAddress, port, interfaceAddress);
        receiver = udpReceiver;
        ownedReceiver = udpReceiver;
        clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>呼び出し側が管理する受信器から審判指令を読み取ります。</summary>
    /// <param name="receiver">審判パケットの受信器。破棄は呼び出し側が行います。</param>
    /// <param name="observeOfficialPlacement">公式のボール配置指令に対応するイベント ID を調べる場合は true。</param>
    /// <param name="timeProvider">受信時点を記録する時計。省略時はシステムの時計を使います。</param>
    public UdpRefereeCommandSource(
        IRefereePacketReceiver receiver,
        bool observeOfficialPlacement = false,
        TimeProvider? timeProvider = null)
    {
        this.receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));
        this.observeOfficialPlacement = observeOfficialPlacement;
        clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>審判パケットを受け取り、指定した指令番号と違う状態が届くまで待ちます。</summary>
    /// <param name="previousCommandCounter">除外する指令番号。null の場合は最初のパケットを使います。</param>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>受信した指令と観測時刻。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    /// <exception cref="Google.Protobuf.InvalidProtocolBufferException">受信した本文を審判パケットとして解釈できないとき。</exception>
    public async ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
        uint? previousCommandCounter,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var received = receiver is IRefereeTimestampedPacketReceiver timestamped
                ? await timestamped.ReceiveWithTimestampAsync(cancellationToken).ConfigureAwait(false)
                : new RefereePacketReceiveResult(await receiver.ReceiveAsync(cancellationToken).ConfigureAwait(false),
                    clock.GetUtcNow());
            var receivedAtTimestamp = clock.GetTimestamp();
            var referee = Referee.Parser.ParseFrom(received.Payload.ToArray());
            if (previousCommandCounter is null ||
                referee.CommandCounter > previousCommandCounter ||
                referee.Stage == Referee.Types.Stage.PostGame)
            {
                var identity = observeOfficialPlacement ? GetOfficialPlacementIdentity(referee) : null;
                // 未設定の座標は protobuf の既定値 0（センター）と区別する。
                var target = referee.DesignatedPosition;
                if (observeOfficialPlacement && target is not { HasX: true, HasY: true })
                    target = null;
                return new RefereeCommandSnapshot(
                    referee.Command,
                    referee.CommandCounter,
                    referee.Yellow?.Name ?? string.Empty,
                    referee.Stage,
                    referee.PacketTimestamp,
                    referee.Blue?.Score ?? 0,
                    referee.Yellow?.Score ?? 0,
                    referee.HasNextCommand ? referee.NextCommand : null,
                    target?.X,
                    target?.Y,
                    referee.HasBlueTeamOnPositiveHalf ? referee.BlueTeamOnPositiveHalf : null,
                    referee.HasStageTimeLeft ? referee.StageTimeLeft : null,
                    referee.HasCommandTimestamp ? referee.CommandTimestamp : null,
                    referee.Blue?.Name,
                    referee.HasSourceIdentifier ? referee.SourceIdentifier : null,
                    HasBlueTeamInfo: referee.Blue is not null,
                    HasYellowTeamInfo: referee.Yellow is not null,
                    HasBlueScore: referee.Blue?.HasScore == true,
                    HasYellowScore: referee.Yellow?.HasScore == true,
                    ReceivedAtUtc: received.ReceivedAtUtc,
                    ReceivedAtUtcDiagnostic: received.TimestampDiagnostic)
                {
                    OfficialPlacementEventId = identity?.EventId,
                    OfficialPlacementHandoff = identity?.Handoff,
                    HasCommandCounter = referee.HasCommandCounter,
                    ReceivedAtTimestamp = receivedAtTimestamp,
                };
            }
        }
    }

    internal static string? GetOfficialPlacementEventId(Referee referee)
        => GetOfficialPlacementIdentity(referee)?.EventId;

    private static OfficialPlacementIdentity? GetOfficialPlacementIdentity(Referee referee)
    {
        if (referee.Command is not (Referee.Types.Command.BallPlacementBlue or Referee.Types.Command.BallPlacementYellow))
            return null;

        var index = referee.GameEvents.Count - 1;
        GameEvent? failed = null;
        while (index >= 0)
        {
            var candidate = referee.GameEvents[index];
            if (PreservesOfficialPlacement(candidate))
            {
                index--;
                continue;
            }
            if (candidate.EventCase == GameEvent.EventOneofCase.PlacementFailed)
            {
                if (candidate.HasType && candidate.Type != GameEvent.Types.Type.PlacementFailed ||
                    candidate.PlacementFailed.ByTeam is not (Team.Blue or Team.Yellow))
                    return null;
                failed = candidate;
                index--;
                continue;
            }
            break;
        }

        if (index < 0)
            return null;

        var gameEvent = referee.GameEvents[index];
        var byTeam = gameEvent switch
        {
            { BallLeftFieldTouchLine: { } touchLine }
                when !gameEvent.HasType || gameEvent.Type == GameEvent.Types.Type.BallLeftFieldTouchLine => touchLine.ByTeam,
            { HasType: true, Type: GameEvent.Types.Type.BallLeftFieldGoalLine,
                BallLeftFieldGoalLine: { Location: { HasX: true, HasY: true } exit } goalLine }
                when float.IsFinite(exit.X) && exit.X != 0 && float.IsFinite(exit.Y) => goalLine.ByTeam,
            { HasType: true, Type: GameEvent.Types.Type.AttackerDoubleTouchedBall,
                AttackerDoubleTouchedBall: { Location: { HasX: true, HasY: true } location } doubleTouch }
                when float.IsFinite(location.X) && float.IsFinite(location.Y) => doubleTouch.ByTeam,
            _ => (Team?)null,
        };
        if (byTeam is not (Team.Blue or Team.Yellow))
            return null;

        var eventId = gameEvent.HasId && !string.IsNullOrWhiteSpace(gameEvent.Id)
            ? gameEvent.Id
            : gameEvent.HasCreatedTimestamp ? $"timestamp:{gameEvent.CreatedTimestamp}" : null;
        if (eventId is null)
            return null;

        if (failed is not null)
        {
            var failedBy = failed.PlacementFailed.ByTeam;
            var currentPlacementTeam = referee.Command == Referee.Types.Command.BallPlacementBlue ? Team.Blue : Team.Yellow;
            // GC は非場外のダブルタッチでは配置担当だけを交代し、元の直接フリーキックを維持する。
            var restartTeam = gameEvent.EventCase == GameEvent.EventOneofCase.AttackerDoubleTouchedBall &&
                !HasFieldOutHistory(referee) ? Opposite(byTeam.Value) : currentPlacementTeam;
            if (!referee.HasCommandCounter || !referee.HasCommandTimestamp ||
                referee.DesignatedPosition is not { HasX: true, HasY: true } target ||
                !float.IsFinite(target.X) || !float.IsFinite(target.Y) ||
                currentPlacementTeam != Opposite(failedBy) ||
                referee.NextCommand != DirectFor(restartTeam) ||
                !failed.HasCreatedTimestamp ||
                CompareGameEventToCommand(failed.CreatedTimestamp, referee.CommandTimestamp) >= 0)
                return null;
        }
        else if ((byTeam, referee.NextCommand) is not
            ((Team.Blue, Referee.Types.Command.DirectFreeYellow) or (Team.Yellow, Referee.Types.Command.DirectFreeBlue)))
        {
            return null;
        }

        return new(eventId, failed is null ? null :
            new(failed.HasId && !string.IsNullOrWhiteSpace(failed.Id) ? failed.Id : $"timestamp:{failed.CreatedTimestamp}",
                failed.PlacementFailed.ByTeam, failed.CreatedTimestamp));
    }

    // 固定版 GC の ballLeftField と同じ事象を調べる。新たな配置指令の種類は受理しない。
    private static bool HasFieldOutHistory(Referee referee) =>
        referee.GameEvents.Any(gameEvent =>
            gameEvent.Type is GameEvent.Types.Type.BallLeftFieldGoalLine or GameEvent.Types.Type.BallLeftFieldTouchLine
                or GameEvent.Types.Type.AimlessKick or GameEvent.Types.Type.PossibleGoal ||
            gameEvent.EventCase is GameEvent.EventOneofCase.BallLeftFieldGoalLine or GameEvent.EventOneofCase.BallLeftFieldTouchLine
                or GameEvent.EventOneofCase.AimlessKick or GameEvent.EventOneofCase.PossibleGoal);

    private static Team Opposite(Team team) => team == Team.Blue ? Team.Yellow : Team.Blue;

    private static Referee.Types.Command DirectFor(Team team) =>
        team == Team.Blue ? Referee.Types.Command.DirectFreeBlue : Referee.Types.Command.DirectFreeYellow;

    private static int CompareGameEventToCommand(ulong eventTimestamp, ulong commandTimestamp) =>
        eventTimestamp.CompareTo(commandTimestamp);

    private sealed record OfficialPlacementIdentity(string EventId, OfficialPlacementHandoffEvidence? Handoff);

    private static bool PreservesOfficialPlacement(GameEvent gameEvent)
    {
        // Pinned GC: placementPos.go keeps the current position for these events;
        // nextCommandForEvent and stopsTheGame leave the restart intact. The card
        // and foul events can be generated by GC while processing the same foul.
        var type = gameEvent.EventCase switch
        {
            GameEvent.EventOneofCase.BotCrashUnique => GameEvent.Types.Type.BotCrashUnique,
            GameEvent.EventOneofCase.BotCrashDrawn => GameEvent.Types.Type.BotCrashDrawn,
            GameEvent.EventOneofCase.BotTooFastInStop => GameEvent.Types.Type.BotTooFastInStop,
            GameEvent.EventOneofCase.BotInterferedPlacement => GameEvent.Types.Type.BotInterferedPlacement,
            GameEvent.EventOneofCase.MultipleFouls => GameEvent.Types.Type.MultipleFouls,
            GameEvent.EventOneofCase.MultipleCards => GameEvent.Types.Type.MultipleCards,
            _ => (GameEvent.Types.Type?)null,
        };
        return type is not null && (!gameEvent.HasType || gameEvent.Type == type);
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

    /// <summary>初回応答の後に再判定してから制御メッセージを送ります。既定実装は送信しません。</summary>
    /// <param name="endpoint">審判の制御用 WebSocket の接続先。</param>
    /// <param name="json">送信する制御メッセージ。</param>
    /// <param name="validateAfterInitialOutput">接続先の初回応答を受信した後に、送信してよいかを再判定する処理。</param>
    /// <param name="cancellationToken">処理の取り消しを通知するトークン。</param>
    /// <returns>送信を完了した場合は true。審判が操作を適用したことまでは示しません。既定実装は false を返します。</returns>
    Task<bool> SendJsonAsync(
        Uri endpoint,
        string json,
        Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
        CancellationToken cancellationToken) => Task.FromResult(false);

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

/// <summary>WebSocket で取得した継続状態を、取得または失敗の時刻とともに返す通信境界です。</summary>
public interface IGameControllerTimedWebSocketTransport
{
    /// <summary>指定した接続先から継続状態と時刻を読み取ります。</summary>
    /// <param name="endpoint">Game Controller の WebSocket 接続先。</param>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>継続状態と取得時刻、または読み取れなかった理由と時刻を保持する結果。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
        Uri endpoint, CancellationToken cancellationToken);
}

/// <summary>Game Controller の WebSocket への読み取りと送信を行います。</summary>
public static class GameControllerWebSocketTransportOperations
{
    private static readonly TimeSpan ConfigConfirmationTimeout = TimeSpan.FromSeconds(3);

    public static Task<GameControllerContinuationState?> ReadContinuationStateAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Uri endpoint,
        CancellationToken cancellationToken) =>
        new GameControllerStateClient(endpoint, connect).ReadContinuationStateAsync(cancellationToken);

    /// <summary>一つの WebSocket 接続で継続状態を読み取り、取得時刻または失敗の診断を返します。</summary>
    /// <param name="connect">指定された接続先に WebSocket を開く処理。</param>
    /// <param name="endpoint">Game Controller の WebSocket 接続先。</param>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>継続状態と取得時刻、または読み取れなかった理由と時刻を保持する結果。</returns>
    /// <exception cref="ArgumentNullException">接続先または接続処理が null のとき。</exception>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    public static async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Uri endpoint,
        CancellationToken cancellationToken)
    {
        var result = await new GameControllerStateClient(endpoint, connect)
            .ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false);
        return new(result.State, result.AcquiredAtUtc, result.DiagnosticKind, result.FailureObservedAtUtc);
    }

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
        Action<GameControllerSendMilestone, Exception?>? observe,
        Action<GameControllerMatchSnapshot>? validateBeforeSend = null)
    {
        using var socket = await connect(endpoint, cancellationToken).ConfigureAwait(false);
        Exception? sendError = null;
        try
        {
            var initialOutput = await ReceiveTextMessageAsync(socket, cancellationToken).ConfigureAwait(false);
            observe?.Invoke(GameControllerSendMilestone.InitialOutputReceived, null);
            if (validateBeforeSend is not null)
            {
                // Pinned GC publishes gcState, config, and then matchState as separate initial Outputs.
                GameControllerMatchSnapshot? match = null;
                while (match is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var output = JsonDocument.Parse(initialOutput);
                    if (output.RootElement.TryGetProperty("matchState", out var state) &&
                        state.ValueKind != JsonValueKind.Null)
                    {
                        match = GameControllerStateMapping.Normalize(state)
                            ?? throw new InvalidDataException("The Game Controller's initial matchState was invalid.");
                    }
                    else
                    {
                        initialOutput = await ReceiveTextMessageAsync(socket, cancellationToken).ConfigureAwait(false);
                    }
                }
                validateBeforeSend(match);
            }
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

    /// <summary>接続先の初回応答を受け取り、再判定が通った場合だけ送信し、接続を閉じます。</summary>
    /// <param name="connect">指定の接続先に WebSocket を開く処理。</param>
    /// <param name="endpoint">審判の制御用 WebSocket の接続先。</param>
    /// <param name="json">送信する制御メッセージ。</param>
    /// <param name="validateAfterInitialOutput">接続先の初回応答を受信した後に、送信してよいかを再判定する処理。</param>
    /// <param name="cancellationToken">処理の取り消しを通知するトークン。</param>
    /// <returns>送信を完了した場合は true。審判が操作を適用したことまでは示しません。再判定で送信を見送った場合は false。</returns>
    public static async Task<bool> SendJsonAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Uri endpoint,
        string json,
        Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
        CancellationToken cancellationToken)
    {
        using var socket = await connect(endpoint, cancellationToken).ConfigureAwait(false);
        try
        {
            _ = await ReceiveTextMessageAsync(socket, cancellationToken).ConfigureAwait(false);
            if (!await validateAfterInitialOutput(cancellationToken).ConfigureAwait(false))
                return false;
            await SendTextMessageAsync(socket, json, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            await CloseOutputGracefullyAsync(socket).ConfigureAwait(false);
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

/// <summary>Game Controller の状態を読み取り、試合を進める操作を WebSocket に送ります。</summary>
public sealed class GameControllerWebSocketControlClient : IGameControllerControlClient, ITimedGameControllerControlClient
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

    /// <summary>指定した操作を制御メッセージに変換し、送信直前の再判定を通信処理に委ねます。</summary>
    /// <param name="action">試合を進めるために審判へ要求する操作。</param>
    /// <param name="validateAfterInitialOutput">接続先の初回応答を受信した後に、送信してよいかを再判定する処理。</param>
    /// <param name="cancellationToken">処理の取り消しを通知するトークン。</param>
    /// <returns>送信を完了した場合は true。審判が操作を適用したことまでは示しません。再判定を扱えない既定の通信実装では false。</returns>
    public Task<bool> SendContinueActionAsync(
        GameControllerContinueAction action,
        Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
        CancellationToken cancellationToken) =>
        transport.SendJsonAsync(endpoint, CreateContinueActionMessage(action),
            validateAfterInitialOutput, cancellationToken);

    internal Task SendInitialNormalStartAsync(RefereeCommandSnapshot preparation, CancellationToken cancellationToken)
    {
        if (transport is not ClientWebSocketJsonTransport websocket)
            throw new InvalidOperationException("Initial kickoff requires a guarded Game Controller WebSocket.");

        return websocket.SendJsonAsync(endpoint, CreateContinueActionMessage(GameControllerContinueAction.NormalStart),
            cancellationToken, match =>
            {
                if (match.Command == GameControllerCommandKind.NormalStart)
                    throw new InvalidOperationException("The Game Controller already issued NORMAL_START before the local send.");

                var team = preparation.Command == Referee.Types.Command.PrepareKickoffBlue ? "BLUE" : "YELLOW";
                if (match is not { Command: GameControllerCommandKind.Kickoff, Phase: GameControllerMatchPhase.Kickoff } ||
                    match.CommandForTeam != team || match.PhaseForTeam != team ||
                    !GameControllerStateMapping.TryParseStage(match.Stage, out var stage) || stage != preparation.Stage ||
                    !GameControllerStateMapping.MatchesUdpCommand(match, preparation) ||
                    match.BlueTeamName != preparation.BlueTeamName || match.YellowTeamName != preparation.YellowTeamName ||
                    match.BlueScore != preparation.BlueScore || match.YellowScore != preparation.YellowScore)
                    throw new InvalidOperationException("The Game Controller's initial state no longer matches the prepared kickoff.");
            });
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

    /// <summary>継続状態を読み取ります。時刻に対応しない通信処理では、状態を受け取った時刻を使います。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>継続状態と取得時刻、または読み取れなかった理由と時刻を保持する結果。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    public async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
        CancellationToken cancellationToken)
    {
        if (transport is IGameControllerTimedWebSocketTransport timed)
            return await timed.ReadContinuationStateWithTimingAsync(endpoint, cancellationToken).ConfigureAwait(false);
        var state = await transport.ReadContinuationStateAsync(endpoint, cancellationToken).ConfigureAwait(false);
        return new(state, state is null ? null : DateTimeOffset.UtcNow);
    }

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
        : IGameControllerWebSocketTransport, IGameControllerTimedWebSocketTransport
    {
        public Task SendJsonAsync(
            Uri endpoint,
            string json,
            CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.SendJsonAsync(connect, endpoint, json, cancellationToken, observe);

        internal Task SendJsonAsync(Uri endpoint, string json, CancellationToken cancellationToken,
            Action<GameControllerMatchSnapshot> validateBeforeSend) =>
            GameControllerWebSocketTransportOperations.SendJsonAsync(connect, endpoint, json, cancellationToken, observe, validateBeforeSend);

        public Task<bool> SendJsonAsync(
            Uri endpoint,
            string json,
            Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
            CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.SendJsonAsync(
                connect, endpoint, json, validateAfterInitialOutput, cancellationToken);

        public Task<bool?> ReadAutoContinueAsync(Uri endpoint, CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.ReadAutoContinueAsync(connect, endpoint, cancellationToken);

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(
            Uri endpoint, CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.ReadContinuationStateAsync(
                connect, endpoint, cancellationToken);

        /// <inheritdoc/>
        public Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
            Uri endpoint, CancellationToken cancellationToken) =>
            GameControllerWebSocketTransportOperations.ReadContinuationStateWithTimingAsync(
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
