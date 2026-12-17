using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Duck.Testing.AppHost;
using Duck.Testing.RefereeDriver;

namespace Tracker.Tests;

/// <summary>試合制御の状態を審判のステージやチーム別指令と照合する条件を検証します。</summary>
public sealed class GameControllerStateMappingTests
{
    /// <summary>公開APIの名前を内部指令と試合状態へ正規化し、API数値をUDP列挙値へ直接変換しない。</summary>
    [Theory]
    [InlineData("HALT", "HALT", "Halt", "Halt")]
    [InlineData("STOP", "STOP", "Stop", "Stop")]
    [InlineData("NORMAL_START", "RUNNING", "NormalStart", "Running")]
    [InlineData("KICKOFF", "KICKOFF", "Kickoff", "Kickoff")]
    [InlineData("NORMAL_START", "KICKOFF", "NormalStart", "Kickoff")]
    [InlineData("FORCE_START", "RUNNING", "ForceStart", "Running")]
    [InlineData("KICKOFF", "STOP", "Kickoff", "Stop")]
    [InlineData("BALL_PLACEMENT", "BALL_PLACEMENT", "BallPlacement", "BallPlacement")]
    [InlineData("DIRECT", "FREE_KICK", "Direct", "FreeKick")]
    [InlineData("DIRECT", "RUNNING", "Direct", "Running")]
    [InlineData("PENALTY", "PENALTY", "Penalty", "Penalty")]
    public async Task NormalizesSupportedApiNames(
        string command, string phase, string expectedCommand, string expectedPhase)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            matchState = new { command = new { type = command, forTeam = "UNKNOWN" },
                gameState = new { type = phase, forTeam = "YELLOW" } },
        });
        using var socket = new OneOutputSocket(json);
        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Equal(expectedCommand, observed.Command.ToString());
        Assert.Equal(expectedPhase, observed.Phase.ToString());
        Assert.Equal("UNKNOWN", observed.CommandForTeam);
        Assert.Equal("YELLOW", observed.PhaseForTeam);
        Assert.Equal(0, socket.SendCalls);
        Assert.Equal(1, socket.DisposeCalls);
    }

    /// <summary>試合状態に明示された青チームの陣地を、正側・負側ともに保持することを確認します。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreservesExplicitBlueTeamHalfFromGameControllerState(bool blueOnPositiveHalf)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            matchState = new
            {
                command = new { type = "HALT", forTeam = "UNKNOWN" },
                gameState = new { type = "HALT", forTeam = "UNKNOWN" },
                teamState = new
                {
                    BLUE = new { onPositiveHalf = blueOnPositiveHalf },
                    YELLOW = new { onPositiveHalf = !blueOnPositiveHalf },
                },
            },
        });
        using var socket = new OneOutputSocket(json);

        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Equal(blueOnPositiveHalf, observed.BlueTeamOnPositiveHalf);
    }

    /// <summary>試合時計の明示0秒を含め、別々の応答から試合状態と操作候補を読み取ることを確認します。</summary>
    [Theory]
    [InlineData("-1s", -1)]
    [InlineData("0s", 0)]
    public async Task ReadsContinuationActionsAcrossSeparateCurrentOutputMessages(string clock, int seconds)
    {
        using var socket = new OneOutputSocket(
            $$$$"""{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_FIRST_HALF","stageTimeLeft":"{{{{clock}}}}","teamState":{"BLUE":{"goals":1},"YELLOW":{"goals":0}},"placementPos":{"x":0,"y":0},"nextCommand":{"type":"KICKOFF","forTeam":"YELLOW"}}}""",
            """{"gcState":{"continueActions":[{"type":"NEXT_COMMAND","forTeam":"YELLOW","state":"BLOCKED","continuationIssues":["Ball is 3.72 m (>1.00 m) away from placement pos"]}]}}""");

        var observed = await CreateClient(socket).ReadContinuationStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Equal("Stop", observed.Command);
        Assert.Equal("Stop", observed.Phase);
        Assert.Equal("NORMAL_FIRST_HALF", observed.Stage);
        Assert.Equal(TimeSpan.FromSeconds(seconds), observed.StageTimeLeft);
        Assert.Equal("KICKOFF", observed.NextCommand);
        Assert.Equal("YELLOW", observed.NextCommandForTeam);
        Assert.Equal((uint)1, observed.BlueScore);
        Assert.Equal((uint)0, observed.YellowScore);
        Assert.Equal(0, observed.PlacementX);
        Assert.Equal(0, observed.PlacementY);
        Assert.Collection(observed.ContinueActions,
            action =>
            {
                Assert.Equal("NEXT_COMMAND", action.Type);
                Assert.Equal("YELLOW", action.ForTeam);
                Assert.Equal("BLOCKED", action.State);
                Assert.True(action.HasContinuationIssues);
                Assert.Equal("Ball is 3.72 m (>1.00 m) away from placement pos",
                    Assert.Single(action.ContinuationIssues!));
            });
    }

    /// <summary>同じ接続で、キックオフ状態と試合終了の候補を両方取得できること。</summary>
    [Fact]
    public async Task ReadsEndGameOfferAlongsideKICKOFFMatchStateFromOneControllerSession()
    {
        using var socket = new OneOutputSocket(
            """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","stageTimeLeft":"30s","teamState":{"BLUE":{"goals":10},"YELLOW":{"goals":8}},"nextCommand":{"type":"KICKOFF","forTeam":"BLUE"}}}""",
            """{"gcState":{"continueActions":[{"type":"END_GAME","forTeam":"UNKNOWN","state":"READY_MANUAL","continuationIssues":[]}]}}""");

        var observed = await CreateClient(socket).ReadLifecycleStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Equal("KICKOFF", observed.MatchState.NextCommand);
        Assert.Equal("BLUE", observed.MatchState.NextCommandForTeam);
        Assert.Equal((uint?)10, observed.MatchState.BlueScore);
        Assert.Equal((uint?)8, observed.MatchState.YellowScore);
        Assert.Equal("KICKOFF", observed.Continuation!.NextCommand);
        Assert.Collection(observed.Continuation.ContinueActions,
            action =>
            {
                Assert.Equal("END_GAME", action.Type);
                Assert.Equal("UNKNOWN", action.ForTeam);
                Assert.Equal("READY_MANUAL", action.State);
                Assert.False(action.HasContinuationIssues);
            });
        Assert.Equal(1, socket.DisposeCalls);
        Assert.Equal(0, socket.SendCalls);
    }

    /// <summary>固定した試合状態と黄チームの次指令の通知から、初回の黄キックオフ準備に進めると判定することを確認します。</summary>
    [Fact]
    public async Task PinnedControllerFixtureAcceptsItsYellowKickoffOffer()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match", "state-store-initial.json.stream");
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
        var output = JsonSerializer.Serialize(new { matchState = fixture.RootElement.GetProperty("state") });
        using var socket = new OneOutputSocket(output,
            """{"gcState":{"continueActions":[{"type":"NEXT_COMMAND","forTeam":"YELLOW","state":"READY_AUTO","continuationIssues":[]}]}}""");

        var offer = await CreateClient(socket).ReadContinuationStateAsync(CancellationToken.None);

        Assert.NotNull(offer);
        Assert.Equal("YELLOW", offer.NextCommandForTeam);
        Assert.True(WindowsDevelopmentMatch.HasFirstKickoffOffer(offer, Referee.Types.Command.PrepareKickoffYellow));
    }

    /// <summary>前後半の開始前と試合中、ハーフタイム、試合終了の各ステージ名を対応する審判の値に変換することを確認します。</summary>
    [Theory]
    [InlineData("NORMAL_FIRST_HALF_PRE", Referee.Types.Stage.NormalFirstHalfPre)]
    [InlineData("NORMAL_FIRST_HALF", Referee.Types.Stage.NormalFirstHalf)]
    [InlineData("NORMAL_HALF_TIME", Referee.Types.Stage.NormalHalfTime)]
    [InlineData("NORMAL_SECOND_HALF_PRE", Referee.Types.Stage.NormalSecondHalfPre)]
    [InlineData("NORMAL_SECOND_HALF", Referee.Types.Stage.NormalSecondHalf)]
    [InlineData("POST_GAME", Referee.Types.Stage.PostGame)]
    public void ParsesWireStageNames(string wireName, Referee.Types.Stage expected)
    {
        Assert.True(GameControllerStateMapping.TryParseStage(wireName, out var actual));
        Assert.Equal(expected, actual);
    }

    /// <summary>未対応の延長前半と未指定のステージ名は変換を拒否することを確認します。</summary>
    [Fact]
    public void RejectsUnsupportedWireStageNames()
    {
        Assert.False(GameControllerStateMapping.TryParseStage("EXTRA_FIRST_HALF", out _));
        Assert.False(GameControllerStateMapping.TryParseStage(null, out _));
    }

    /// <summary>未取得、欠落、未知、未対応、型不正の状態を正常な指令へ補完しない。</summary>
    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"matchState":null}""")]
    [InlineData("""{"matchState":{}}""")]
    [InlineData("""{"matchState":{"command":null,"gameState":{"type":"HALT"}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"HALT"},"gameState":null}}""")]
    [InlineData("""{"matchState":{"command":{},"gameState":{"type":"HALT"}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"HALT"},"gameState":{}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"UNKNOWN"},"gameState":{"type":"HALT"}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"INDIRECT"},"gameState":{"type":"FREE_KICK"}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"HALT"},"gameState":{"type":"UNKNOWN"}}}""")]
    [InlineData("""{"matchState":{"command":{"type":999},"gameState":{"type":"HALT"}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"HALT"},"gameState":{"type":true}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"HALT"},"gameState":{"type":"HALT"},"teamState":{"BLUE":{"goals":"1"}}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"HALT"},"gameState":{"type":"HALT"},"teamState":{"BLUE":{"goals":-1}}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"HALT"},"gameState":{"type":"HALT"},"teamState":{"BLUE":{"goals":1.5}}}}""")]
    [InlineData("""{"matchState":{"command":{"type":"HALT"},"gameState":{"type":"HALT"},"teamState":{"BLUE":{"goals":4294967296}}}}""")]
    public async Task UnusableApiStateReturnsNoObservation(string json)
    {
        using var socket = new OneOutputSocket(json);
        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(observed);
        Assert.Equal(0, socket.SendCalls);
        Assert.Equal(1, socket.DisposeCalls);
    }

    /// <summary>両チームの得点が null なら、0 点とせず未取得のまま扱うこと。</summary>
    [Fact]
    public async Task NullGoalsArePreservedAsMissingScores()
    {
        using var socket = new OneOutputSocket(
            """{"matchState":{"command":{"type":"STOP"},"gameState":{"type":"STOP"},"stage":"NORMAL_SECOND_HALF","teamState":{"BLUE":{"goals":null},"YELLOW":{"goals":null}}}}""");

        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Null(observed.BlueScore);
        Assert.Null(observed.YellowScore);
    }

    /// <summary>得点は 0 以上の符号付き 32 ビット整数か欠落だけを受け付けること。</summary>
    [Theory]
    [InlineData("2147483647", 2147483647u, true)]
    [InlineData("2147483648", 0u, false)]
    [InlineData("-1", 0u, false)]
    [InlineData("0", 0u, true)]
    [InlineData("null", 0u, true)]
    [InlineData("", 0u, true)]
    [InlineData("1.5", 0u, false)]
    [InlineData("\"1\"", 0u, false)]
    public async Task RefereeScoreUsesSignedInt32RangeAndPermitsOnlyMissingValues(
        string rawScore, uint expected, bool accepted)
    {
        var goals = rawScore.Length == 0 ? "" : $"\"goals\":{rawScore}";
        var blue = goals.Length == 0 ? "{}" : $"{{{goals}}}";
        using var socket = new OneOutputSocket(
            $"{{\"matchState\":{{\"command\":{{\"type\":\"STOP\"}},\"gameState\":{{\"type\":\"STOP\"}},\"teamState\":{{\"BLUE\":{blue},\"YELLOW\":{{\"goals\":0}}}}}}}}");

        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(accepted, observed is not null);
        if (rawScore.Contains("2147483647", StringComparison.Ordinal))
            Assert.Equal(expected, observed?.BlueScore);
    }

    /// <summary>指令と試合状態の両方を明示対応し、別指令・矛盾した状態・未知値を一致としない。</summary>
    [Theory]
    [InlineData("Halt", "Halt", Referee.Types.Command.Halt, true)]
    [InlineData("Stop", "Stop", Referee.Types.Command.Stop, true)]
    [InlineData("NormalStart", "Running", Referee.Types.Command.NormalStart, true)]
    [InlineData("ForceStart", "Running", Referee.Types.Command.ForceStart, true)]
    [InlineData("Halt", "Halt", Referee.Types.Command.Stop, false)]
    [InlineData("Stop", "Stop", Referee.Types.Command.Halt, false)]
    [InlineData("NormalStart", "Running", Referee.Types.Command.ForceStart, false)]
    [InlineData("ForceStart", "Running", Referee.Types.Command.NormalStart, false)]
    [InlineData("BallPlacement", "BallPlacement", Referee.Types.Command.BallPlacementBlue, true)]
    [InlineData("BallPlacement", "BallPlacement", Referee.Types.Command.BallPlacementYellow, true)]
    [InlineData("Direct", "FreeKick", Referee.Types.Command.DirectFreeBlue, true)]
    [InlineData("Direct", "FreeKick", Referee.Types.Command.DirectFreeYellow, true)]
    [InlineData("BallPlacement", "BallPlacement", Referee.Types.Command.DirectFreeBlue, false)]
    [InlineData("Direct", "FreeKick", Referee.Types.Command.BallPlacementYellow, false)]
    [InlineData("Direct", "Running", Referee.Types.Command.DirectFreeBlue, true)]
    [InlineData("Kickoff", "Stop", Referee.Types.Command.PrepareKickoffBlue, true)]
    [InlineData("Kickoff", "Stop", Referee.Types.Command.PrepareKickoffYellow, true)]
    [InlineData("Kickoff", "Kickoff", Referee.Types.Command.PrepareKickoffBlue, true)]
    [InlineData("Kickoff", "Kickoff", Referee.Types.Command.PrepareKickoffYellow, true)]
    [InlineData("NormalStart", "Kickoff", Referee.Types.Command.NormalStart, true)]
    [InlineData("Penalty", "Penalty", Referee.Types.Command.PreparePenaltyBlue, true)]
    [InlineData("Penalty", "Penalty", Referee.Types.Command.PreparePenaltyYellow, true)]
    [InlineData("NormalStart", "Penalty", Referee.Types.Command.NormalStart, true)]
    [InlineData("Kickoff", "Running", Referee.Types.Command.PrepareKickoffBlue, false)]
    [InlineData("Kickoff", "Kickoff", Referee.Types.Command.NormalStart, false)]
    [InlineData("NormalStart", "Kickoff", Referee.Types.Command.ForceStart, false)]
    [InlineData("Halt", "Running", Referee.Types.Command.Halt, false)]
    [InlineData("NormalStart", "Stop", Referee.Types.Command.NormalStart, false)]
    [InlineData("Unknown", "Halt", Referee.Types.Command.Halt, false)]
    [InlineData("Halt", "Unknown", Referee.Types.Command.Halt, false)]
    [InlineData("Halt", "Halt", (Referee.Types.Command)999, false)]
    [InlineData(null, null, Referee.Types.Command.Halt, false)]
    public void MatchesOnlyExplicitCommandAndPhasePairs(
        string? command, string? phase, Referee.Types.Command udp, bool expected)
    {
        var api = command is null || phase is null ? null : new GameControllerMatchSnapshot(
            Enum.Parse<GameControllerCommandKind>(command), Enum.Parse<GameControllerMatchPhase>(phase));

        Assert.Equal(expected, GameControllerStateMapping.MatchesUdpCommand(api, udp));
    }

    /// <summary>黄の配置と直接フリーキックは指令や局面の対象チームの不一致を拒否し、プレー中の直接フリーキックでは局面のチームが未指定でも一致とすることを確認します。</summary>
    [Fact]
    public void MatchesBallPlacementAndDirectCommandsOnlyWhenApiTeamMatchesUdpTeam()
    {
        var placementUdp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 4);
        var placementApi = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");
        Assert.True(GameControllerStateMapping.MatchesUdpCommand(placementApi, placementUdp));
        Assert.False(GameControllerStateMapping.MatchesUdpCommand(
            placementApi with { PhaseForTeam = "BLUE" }, placementUdp));
        Assert.False(GameControllerStateMapping.MatchesUdpCommand(
            placementApi with { CommandForTeam = "UNKNOWN" }, placementUdp));

        var directUdp = new RefereeCommandSnapshot(Referee.Types.Command.DirectFreeYellow, 5);
        var directApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Direct,
            GameControllerMatchPhase.FreeKick, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");
        Assert.True(GameControllerStateMapping.MatchesUdpCommand(directApi, directUdp));
        Assert.False(GameControllerStateMapping.MatchesUdpCommand(
            directApi with { PhaseForTeam = "BLUE" }, directUdp));
        Assert.False(GameControllerStateMapping.MatchesUdpCommand(
            directApi with { CommandForTeam = "BLUE" }, directUdp));

        Assert.True(GameControllerStateMapping.MatchesUdpCommand(
            directApi with { Phase = GameControllerMatchPhase.Running, PhaseForTeam = null }, directUdp));
    }

    /// <summary>青と黄のペナルティー準備で API と UDP の対象チームが一致する場合を受け入れ、指令や局面のチームが異なる場合は拒否することを確認します。</summary>
    [Fact]
    public void MatchesPenaltyCommandsOnlyWhenApiTeamMatchesUdpTeam()
    {
        var blueUdp = new RefereeCommandSnapshot(Referee.Types.Command.PreparePenaltyBlue, 6);
        var blueApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Penalty,
            GameControllerMatchPhase.Penalty, CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        Assert.True(GameControllerStateMapping.MatchesUdpCommand(blueApi, blueUdp));
        Assert.False(GameControllerStateMapping.MatchesUdpCommand(
            blueApi with { CommandForTeam = "YELLOW" }, blueUdp));
        Assert.False(GameControllerStateMapping.MatchesUdpCommand(
            blueApi with { PhaseForTeam = "YELLOW" }, blueUdp));

        var yellowUdp = new RefereeCommandSnapshot(Referee.Types.Command.PreparePenaltyYellow, 7);
        var yellowApi = blueApi with
        {
            CommandForTeam = "YELLOW",
            PhaseForTeam = "YELLOW",
        };
        Assert.True(GameControllerStateMapping.MatchesUdpCommand(yellowApi, yellowUdp));
        Assert.False(GameControllerStateMapping.MatchesUdpCommand(
            yellowApi with { CommandForTeam = "BLUE" }, yellowUdp));
    }

    private static GameControllerStateClient CreateClient(WebSocket socket) =>
        new(new Uri("ws://game-controller:8082/api/control"), (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(socket);
        });

    /// <summary>一つの公開Outputの後はCloseを返し、状態欠落時も試験を有限に終端する。</summary>
    private sealed class OneOutputSocket(params string[] json) : WebSocket
    {
        private readonly byte[][] payloads = json.Select(Encoding.UTF8.GetBytes).ToArray();
        private int nextPayload;
        private bool disposed;
        public int SendCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (nextPayload >= payloads.Length)
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            var payload = payloads[nextPayload++];
            payload.AsSpan().CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(payload.Length, WebSocketMessageType.Text, true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            SendCalls++;
            throw new InvalidOperationException("観測専用fixtureで書込みを行わない。");
        }

        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            DisposeCalls++;
        }
    }
}
