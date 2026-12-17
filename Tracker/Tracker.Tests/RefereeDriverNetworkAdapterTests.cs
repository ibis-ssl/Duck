using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using System.Net.WebSockets;
using System.Text;

namespace Tracker.Tests;

/// <summary>審判の UDP 通知からの指令と配置理由の取得、および試合制御用 WebSocket の送受信を検証します。</summary>
public sealed class RefereeDriverNetworkAdapterTests
{
    /// <summary>衝突や速度違反が後に続いてもタッチライン外の事象を特定し、配置の成否や境界通過、不明・不整合な事象を越えては探さないことを確認します。</summary>
    [Theory]
    [InlineData("unique", "out-1")]
    [InlineData("drawn", "out-1")]
    [InlineData("speed,fouls", "out-1")]
    [InlineData("interference,unique,speed,fouls,cards,drawn", "out-1")]
    [InlineData("failed,unique", null)]
    [InlineData("succeeded,fouls", null)]
    [InlineData("boundary,drawn", null)]
    [InlineData("unknown,speed", null)]
    [InlineData("mismatched,unique", null)]
    public void TouchLineOutLookupStopsAtTheCurrentPlacementBoundary(string suffix, string? expected)
    {
        var referee = new Referee
        {
            Command = Referee.Types.Command.BallPlacementYellow,
            NextCommand = Referee.Types.Command.DirectFreeYellow,
        };
        referee.GameEvents.Add(new GameEvent
        {
            Id = "out-1", BallLeftFieldTouchLine = new() { ByTeam = Team.Blue },
        });
        foreach (var eventName in suffix.Split(','))
        {
            referee.GameEvents.Add(eventName switch
            {
                "unique" => new GameEvent { BotCrashUnique = new() },
                "drawn" => new GameEvent { BotCrashDrawn = new() },
                "speed" => new GameEvent { BotTooFastInStop = new() },
                "interference" => new GameEvent { BotInterferedPlacement = new() },
                "fouls" => new GameEvent { MultipleFouls = new() },
                "cards" => new GameEvent { MultipleCards = new() },
                "failed" => new GameEvent { PlacementFailed = new() },
                "succeeded" => new GameEvent { PlacementSucceeded = new() },
                "boundary" => new GameEvent { BoundaryCrossing = new() },
                "unknown" => new GameEvent(),
                "mismatched" => new GameEvent { Type = GameEvent.Types.Type.PlacementFailed, BotCrashDrawn = new() },
                _ => throw new ArgumentOutOfRangeException(nameof(suffix)),
            });
        }

        Assert.Equal(expected, UdpRefereeCommandSource.GetOfficialPlacementEventId(referee));
    }

    /// <summary>黄チームの二度触りを青チームの配置理由に採用するのは、位置と種別が揃い、配置が失敗で終わっておらず、次が青の直接フリーキックの場合に限ることを確認します。</summary>
    [Theory]
    [InlineData("direct_blue", "double-1")]
    [InlineData("direct_yellow", null)]
    [InlineData("penalty", null)]
    [InlineData("missing_location", null)]
    [InlineData("mismatched_type", null)]
    [InlineData("ended_episode", null)]
    public void DoubleTouchRequiresCurrentOfficialPlacementAndOppositeDirectRestart(string scenario, string? expected)
    {
        var referee = new Referee
        {
            Command = Referee.Types.Command.BallPlacementBlue,
            NextCommand = scenario switch
            {
                "direct_yellow" => Referee.Types.Command.DirectFreeYellow,
                "penalty" => Referee.Types.Command.PreparePenaltyBlue,
                _ => Referee.Types.Command.DirectFreeBlue,
            },
        };
        var foul = new GameEvent
        {
            Id = "double-1",
            Type = scenario == "mismatched_type" ? GameEvent.Types.Type.PlacementFailed : GameEvent.Types.Type.AttackerDoubleTouchedBall,
            AttackerDoubleTouchedBall = new() { ByTeam = Team.Yellow },
        };
        if (scenario != "missing_location")
            foul.AttackerDoubleTouchedBall.Location = new() { X = 3, Y = 4 };
        referee.GameEvents.Add(foul);
        if (scenario == "ended_episode")
            referee.GameEvents.Add(new GameEvent { PlacementFailed = new() { ByTeam = Team.Blue } });
        referee.GameEvents.Add(new GameEvent { BotTooFastInStop = new() });

        Assert.Equal(expected, UdpRefereeCommandSource.GetOfficialPlacementEventId(referee));
    }

    /// <summary>指令番号7の後に届いた6を読み飛ばし、8の強制開始指令と黄チーム名を取得することを確認します。</summary>
    [Fact]
    public async Task UdpSourceSkipsPacketsWithNonAdvancingCommandCounter()
    {
        var receiver = new RecordingPacketReceiver(
            CreatePacket(Referee.Types.Command.Stop, 6),
            CreatePacket(Referee.Types.Command.ForceStart, 8));
        var source = new UdpRefereeCommandSource(receiver);

        var snapshot = await source.WaitForChangeAsync(7, CancellationToken.None);

        Assert.Equal(Referee.Types.Command.ForceStart, snapshot.Command);
        Assert.Equal((uint)8, snapshot.CommandCounter);
        Assert.Equal("yellow", snapshot.YellowTeamName);
        Assert.Equal(2, receiver.ReceiveCount);
    }

    /// <summary>審判の UDP 通知が示す青チームの陣地を、正側と負側のどちらでもそのまま保持することを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UdpSourceRetainsDeclaredBlueTeamHalf(bool blueTeamOnPositiveHalf)
    {
        var packet = new Referee
        {
            PacketTimestamp = 1,
            Stage = Referee.Types.Stage.NormalFirstHalfPre,
            Command = Referee.Types.Command.Stop,
            CommandCounter = 0,
            CommandTimestamp = 1,
            BlueTeamOnPositiveHalf = blueTeamOnPositiveHalf,
            Yellow = CreateTeam("yellow"),
            Blue = CreateTeam("blue"),
        }.ToByteArray();
        var source = new UdpRefereeCommandSource(new RecordingPacketReceiver(packet));

        var snapshot = await source.WaitForChangeAsync(null, CancellationToken.None);

        Assert.Equal(blueTeamOnPositiveHalf, snapshot.BlueTeamOnPositiveHalf);
    }

    /// <summary>再開・次の指令・強制開始・通常開始の各操作を対象チーム UNKNOWN の Crane 互換 JSON に変換し、既定の接続先へ1回送ることを確認します。</summary>
    [Theory]
    [InlineData(GameControllerContinueAction.ResumeFromHalt, "RESUME_FROM_HALT")]
    [InlineData(GameControllerContinueAction.NextCommand, "NEXT_COMMAND")]
    [InlineData(GameControllerContinueAction.ForceStart, "FORCE_START")]
    [InlineData(GameControllerContinueAction.NormalStart, "NORMAL_START")]
    public async Task ControlClientSendsCraneCompatibleJson(
        GameControllerContinueAction action,
        string expectedType)
    {
        var transport = new RecordingWebSocketTransport();
        var client = new GameControllerWebSocketControlClient(transport);

        await client.SendContinueActionAsync(action, CancellationToken.None);

        var sent = Assert.Single(transport.Messages);
        Assert.Equal(GameControllerWebSocketControlClient.DefaultEndpoint, sent.Endpoint);
        Assert.Equal(
            $"{{\"continue_action\":{{\"type\":\"{expectedType}\",\"for_team\":\"UNKNOWN\"}}}}",
            sent.Json);
    }

    /// <summary>次の指令を求める JSON をそのまま送信し、WebSocket の送信側を1回閉じることを確認します。</summary>
    [Fact]
    public async Task SendJsonCompletesTheWebSocketCloseHandshakeOutput()
    {
        var socket = new RecordingWebSocket("initial output");

        await GameControllerWebSocketTransportOperations.SendJsonAsync(
            (_, _) => Task.FromResult<WebSocket>(socket),
            new Uri("ws://localhost/api/control"),
            "{\"continue_action\":{\"type\":\"NEXT_COMMAND\",\"for_team\":\"UNKNOWN\"}}",
            CancellationToken.None);

        Assert.Equal(1, socket.CloseOutputCount);
        Assert.Equal(
            "{\"continue_action\":{\"type\":\"NEXT_COMMAND\",\"for_team\":\"UNKNOWN\"}}",
            Encoding.UTF8.GetString(socket.SentBytes));
    }

    /// <summary>初回応答を受信してから再判定し、許可された場合だけ制御メッセージを送ること。</summary>
    [Theory]
    [InlineData(GameControllerContinueAction.EndGame, true)]
    [InlineData(GameControllerContinueAction.EndGame, false)]
    [InlineData(GameControllerContinueAction.ForceStart, true)]
    [InlineData(GameControllerContinueAction.ForceStart, false)]
    public async Task GuardedControlClientValidatesAfterInitialOutputAndSendsOnlyWhenApproved(
        GameControllerContinueAction action, bool allow)
    {
        var socket = new RecordingWebSocket("initial output");
        var validatedAfterInitialOutput = false;
        var client = new GameControllerWebSocketControlClient(
            new Uri("ws://localhost/api/control"),
            (_, _) => Task.FromResult<WebSocket>(socket),
            (_, _) => { });

        var sent = await client.SendContinueActionAsync(
            action,
            _ =>
            {
                validatedAfterInitialOutput = socket.ReceiveCount == 1;
                return Task.FromResult(allow);
            },
            CancellationToken.None);

        Assert.Equal(allow, sent);
        Assert.True(validatedAfterInitialOutput);
        if (allow)
            Assert.NotEmpty(socket.SentBytes);
        else
            Assert.Empty(socket.SentBytes);
        Assert.Equal(allow ? 1 : 0, socket.SendCalls);
        Assert.Equal(1, socket.CloseOutputCount);
    }

    /// <summary>既定の接続先へチーム情報の更新を1回送り、対象を黄チーム、チーム名を crane とすることを確認します。</summary>
    [Fact]
    public async Task ControlClientSetsYellowTeamNameUsingGameControllerUpdateTeamState()
    {
        var transport = new RecordingWebSocketTransport();
        var client = new GameControllerWebSocketControlClient(transport);

        await client.SendYellowTeamNameAsync("crane", CancellationToken.None);

        var sent = Assert.Single(transport.Messages);
        Assert.Equal(GameControllerWebSocketControlClient.DefaultEndpoint, sent.Endpoint);
        using var json = System.Text.Json.JsonDocument.Parse(sent.Json);
        var teamChange = json.RootElement
            .GetProperty("change")
            .GetProperty("update_team_state_change");
        Assert.Equal("YELLOW", teamChange.GetProperty("for_team").GetString());
        Assert.Equal("crane", teamChange.GetProperty("team_name").GetString());
    }

    /// <summary>既定の接続先の出力設定から自動続行が無効であることを読み取れることを確認します。</summary>
    [Fact]
    public async Task ControlClientReadsAutoContinueFromGameControllerOutputConfig()
    {
        var transport = new RecordingWebSocketTransport { AutoContinue = false };
        var client = new GameControllerWebSocketControlClient(transport);

        var enabled = await client.ReadAutoContinueAsync(CancellationToken.None);

        Assert.False(enabled);
        Assert.Equal(GameControllerWebSocketControlClient.DefaultEndpoint, transport.ReadEndpoint);
    }

    /// <summary>既定の接続先へ自動続行を有効にする設定差分を1回送り、有効化を確認できたときに成功を返すことを確認します。</summary>
    [Fact]
    public async Task ControlClientRestoresAutoContinueThroughConfigDeltaAndAwaitsConfirmation()
    {
        var transport = new RecordingWebSocketTransport { ConfirmedAutoContinue = true };
        var client = new GameControllerWebSocketControlClient(transport);

        var confirmed = await client.SetAutoContinueAsync(true, CancellationToken.None);

        Assert.True(confirmed);
        var sent = Assert.Single(transport.ConfigMessages);
        Assert.Equal(GameControllerWebSocketControlClient.DefaultEndpoint, sent.Endpoint);
        Assert.True(sent.ExpectedAutoContinue);
        using var json = System.Text.Json.JsonDocument.Parse(sent.Json);
        Assert.True(json.RootElement.GetProperty("config_delta").GetProperty("auto_continue").GetBoolean());
    }

    /// <summary>出力設定の autoContinue と auto_continue の両方の表記から真偽値を読み取れることを確認します。</summary>
    [Theory]
    [InlineData("{\"config\":{\"autoContinue\":false}}", false)]
    [InlineData("{\"config\":{\"auto_continue\":true}}", true)]
    public void OutputConfigParserReadsTheConfirmedAutoContinueValue(string json, bool expected)
    {
        Assert.True(GameControllerWebSocketTransportOperations.TryReadAutoContinue(json, out var actual));
        Assert.Equal(expected, actual);
    }

    private static ReadOnlyMemory<byte> CreatePacket(Referee.Types.Command command, uint commandCounter)
    {
        var message = new Referee
        {
            PacketTimestamp = 1,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            Command = command,
            CommandCounter = commandCounter,
            CommandTimestamp = 1,
            Yellow = CreateTeam("yellow"),
            Blue = CreateTeam("blue"),
        };

        return message.ToByteArray();
    }

    private static Referee.Types.TeamInfo CreateTeam(string name)
    {
        return new Referee.Types.TeamInfo
        {
            Name = name,
            Score = 0,
            RedCards = 0,
            YellowCards = 0,
            Timeouts = 0,
            TimeoutTime = 0,
            Goalkeeper = 0,
        };
    }

    private sealed class RecordingPacketReceiver(params ReadOnlyMemory<byte>[] packets)
        : IRefereePacketReceiver
    {
        private readonly Queue<ReadOnlyMemory<byte>> packets = new(packets);

        public int ReceiveCount { get; private set; }

        public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReceiveCount++;
            return ValueTask.FromResult(packets.Dequeue());
        }
    }

    private sealed class RecordingWebSocketTransport : IGameControllerWebSocketTransport
    {
        public List<(Uri Endpoint, string Json)> Messages { get; } = [];
        public List<(Uri Endpoint, string Json, bool ExpectedAutoContinue)> ConfigMessages { get; } = [];
        public Uri? ReadEndpoint { get; private set; }
        public bool? AutoContinue { get; init; }
        public bool ConfirmedAutoContinue { get; init; }

        public Task SendJsonAsync(Uri endpoint, string json, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Messages.Add((endpoint, json));
            return Task.CompletedTask;
        }

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(
            Uri endpoint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<GameControllerContinuationState?>(null);
        }

        public Task<bool?> ReadAutoContinueAsync(Uri endpoint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadEndpoint = endpoint;
            return Task.FromResult(AutoContinue);
        }

        public Task<bool> SendConfigDeltaAndWaitForAutoContinueAsync(
            Uri endpoint,
            string json,
            bool expectedAutoContinue,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConfigMessages.Add((endpoint, json, expectedAutoContinue));
            return Task.FromResult(ConfirmedAutoContinue == expectedAutoContinue);
        }
    }

    internal sealed class RecordingWebSocket(string initialMessage, bool failSend = false, Action? afterReceive = null, Action? beforeSend = null,
        Func<Task>? closeOutput = null, string[]? subsequentMessages = null) : WebSocket
    {
        private readonly byte[][] output = new[] { initialMessage }.Concat(subsequentMessages ?? []).Select(Encoding.UTF8.GetBytes).ToArray();
        private int receiveCount;
        private WebSocketState state = WebSocketState.Open;

        public int CloseOutputCount { get; private set; }
        public int ReceiveCount => receiveCount;
        public int SendCalls { get; private set; }
        public byte[] SentBytes { get; private set; } = [];
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => null;

        public override void Abort() => state = WebSocketState.Aborted;
        public override void Dispose() => state = WebSocketState.Closed;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CloseOutputCount++;
            state = WebSocketState.CloseSent;
            return closeOutput?.Invoke() ?? Task.CompletedTask;
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (receiveCount >= output.Length)
                throw new InvalidOperationException("The fake socket has no more input messages.");
            var bytes = output[receiveCount++];
            bytes.AsSpan().CopyTo(buffer.AsSpan());
            afterReceive?.Invoke();
            return Task.FromResult(new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, endOfMessage: true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SendCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            beforeSend?.Invoke();
            if (failSend) throw new WebSocketException("synthetic send failure");
            SentBytes = buffer.ToArray();
            return Task.CompletedTask;
        }
    }
}
