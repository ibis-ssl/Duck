using System.Net.WebSockets;
using System.Text;
using Duck.Testing.AppHost;
using Duck.Testing.RefereeDriver;

namespace Tracker.Tests;

public sealed class GameControllerStateTransportTests
{
    private const string HaltJson =
        """{"matchState":{"command":{"type":"HALT","forTeam":"UNKNOWN"},"gameState":{"type":"HALT"}}}""";

    /// <summary>UTF8文字の途中で分かれたTextも、完成messageを組み立ててから正規化する。</summary>
    [Fact]
    public async Task FragmentedUtf8MatchStateReturnsHalt()
    {
        var payload = Encoding.UTF8.GetBytes(HaltJson[..^1] + ""","note":"審判"}""");
        var cut = Array.IndexOf(payload, (byte)0xe5) + 1;
        Assert.True(cut > 0 && cut < payload.Length - 1);
        using var socket = new ScriptedSocket(
            new Frame(payload[..cut], End: false),
            new Frame(payload[cut..(cut + 1)], End: false),
            new Frame(payload[(cut + 1)..]));
        var client = CreateClient(socket);

        var observed = await client.ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Equal(GameControllerCommandKind.Halt, observed.Command);
        Assert.Equal(GameControllerMatchPhase.Halt, observed.Phase);
        Assert.Equal(3, socket.ReceiveCalls);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>分割された初期Outputの後も別messageとしてmatchStateを読み、前messageのbyteを混ぜない。</summary>
    [Fact]
    public async Task FragmentedInitialOutputDoesNotEndMatchStateRead()
    {
        using var socket = new ScriptedSocket(
            new Frame(Encoding.UTF8.GetBytes("""{"gcSta"""), End: false),
            new Frame(Encoding.UTF8.GetBytes("""te":{}}""")),
            Text(HaltJson));
        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Equal(GameControllerCommandKind.Halt, observed.Command);
        Assert.Equal(3, socket.ReceiveCalls);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>不正JSONやOutputではない構造を成功にせず、通常の入力失敗として観測値なしを返す。</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("\"not-an-output\"")]
    [InlineData("{\"matchState\":[]}")]
    public async Task InvalidOutputReturnsNoObservation(string json)
    {
        using var socket = new ScriptedSocket(Text(json));
        GameControllerMatchSnapshot? observed = null;
        var error = await Record.ExceptionAsync(async () =>
            observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Null(error);
        Assert.Null(observed);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>Closeやbinaryを状態JSONと解釈しない。</summary>
    [Theory]
    [InlineData(WebSocketMessageType.Close)]
    [InlineData(WebSocketMessageType.Binary)]
    public async Task NonTextMessageReturnsNoObservation(WebSocketMessageType type)
    {
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Type: type));
        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(observed);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>受信中の切断を成功にせず、接続を破棄して観測値なしへ戻す。</summary>
    [Fact]
    public async Task ReceiveDisconnectReturnsNoObservation()
    {
        using var socket = new ScriptedSocket(new Frame(ReadOnlyMemory<byte>.Empty,
            Failure: new WebSocketException(WebSocketError.ConnectionClosedPrematurely)));
        GameControllerMatchSnapshot? observed = null;
        var error = await Record.ExceptionAsync(async () =>
            observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Null(error);
        Assert.Null(observed);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>上限ちょうどの完成messageは受理し、正常JSONでも一byte超過すれば観測値を返さない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogicalMessageByteLimitHasAnInclusiveBoundary(bool oneByteOver)
    {
        var payload = Encoding.UTF8.GetBytes(HaltJson + (oneByteOver ? " " : ""));
        using var socket = new ScriptedSocket(new Frame(payload));
        var options = new GameControllerStateReadOptions
        {
            MaximumMessageBytes = Encoding.UTF8.GetByteCount(HaltJson),
            Timeout = TimeSpan.FromSeconds(2),
        };
        var observed = await CreateClient(socket, options).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        if (oneByteOver)
            Assert.Null(observed);
        else
        {
            Assert.NotNull(observed);
            Assert.Equal(GameControllerCommandKind.Halt, observed.Command);
        }
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>一fragmentごとではなく、完成messageの合計byte数で上限を確認する。</summary>
    [Fact]
    public async Task FragmentedMessageOverTotalByteLimitReturnsNoObservation()
    {
        var payload = Encoding.UTF8.GetBytes(HaltJson + " ");
        var split = payload.Length / 2;
        using var socket = new ScriptedSocket(new Frame(payload[..split], End: false), new Frame(payload[split..]));
        var options = new GameControllerStateReadOptions
        {
            MaximumMessageBytes = payload.Length - 1,
            Timeout = TimeSpan.FromSeconds(2),
        };
        var observed = await CreateClient(socket, options).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(observed);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>明示した読取窓の満了後に解放された正常frameを、新しい成功にしない。</summary>
    [Fact]
    public async Task DeadlineRejectsValidFrameReleasedAtExpiry()
    {
        var clock = new ManualReadClock();
        var release = NewSignal();
        using var cancellation = new CancellationTokenSource();
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task));
        var options = new GameControllerStateReadOptions { Timeout = TimeSpan.FromSeconds(2) };
        var read = CreateClient(socket, options, clock).ReadMatchStateAsync(cancellation.Token);
        try
        {
            await socket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(options.Timeout);
            release.TrySetResult();
            GameControllerMatchSnapshot? observed = null;
            var error = await Record.ExceptionAsync(async () =>
                observed = await read.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Null(error);
            Assert.Null(observed);
            AssertClosedWithoutWrites(socket);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(read.IsCompleted, "期限fixtureの読取Taskを回収する。");
        }
    }

    /// <summary>呼出し元の明示取消は成功や通常の空観測に変換せず、読取と接続を終端する。</summary>
    [Fact]
    public async Task CallerCancellationDuringReceiveRemainsCancellation()
    {
        var release = NewSignal();
        using var cancellation = new CancellationTokenSource();
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task));
        var read = CreateClient(socket).ReadMatchStateAsync(cancellation.Token);
        try
        {
            await socket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            AssertClosedWithoutWrites(socket);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(read.IsCompleted, "取消fixtureの読取Taskを回収する。");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultBudgetReadsFragmentedMatchHistoryLargerThanFourKiB(bool continuation)
    {
        var json = HaltJson[..^2] + ",\"gameEvents\":[{\"note\":\"" + new string('x', 32 * 1024) + "\"}]}}";
        var payload = Encoding.UTF8.GetBytes(json);
        var parts = payload.Chunk(1024).ToArray();
        var frames = parts.Select((part, index) => new Frame(part, End: index == parts.Length - 1))
            .Append(Text("""{"gcState":{"continueActions":[]}}""")).ToArray();
        using var socket = new ScriptedSocket(frames);
        var client = CreateClient(socket);
        if (continuation)
        {
            var state = await client.ReadContinuationStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(state);
            Assert.Equal("Halt", state.Command);
        }
        else
        {
            var state = await client.ReadMatchStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(state);
            Assert.Equal(GameControllerCommandKind.Halt, state.Command);
        }
        AssertClosedWithoutWrites(socket);
    }

    [Fact]
    public async Task SettledContinuationReadUsesTheLatestGcStateAfterAnInterleavedMatchState()
    {
        const string stop = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":0,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"YELLOW"}}}""";
        const string distanceOnly = """{"gcState":{"trackers":{"tracker-a":"source-a","tracker-b":"source-b"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"YELLOW","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]}}""";
        const string additionalBlocker = """{"gcState":{"trackers":{"tracker-a":"source-a","tracker-b":"source-b"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"YELLOW","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos","Robots too close to ball: 3 YELLOW"]}]}}""";
        using var socket = new ScriptedSocket(
            Text(distanceOnly), Text("""{"config":{"activeTrackerSource":"tracker-a"}}"""), Text(stop),
            Text(additionalBlocker), Text("""{"config":{"activeTrackerSource":"tracker-b"}}"""),
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));

        var observed = await CreateClient(socket).ReadSettledContinuationStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotNull(observed);
        var issues = Assert.Single(observed.ContinueActions!).ContinuationIssues!;
        Assert.Equal(2, issues.Count);
        Assert.Contains("Robots too close to ball: 3 YELLOW", issues);
        Assert.Equal("tracker-b", observed.SelectedTrackerUuid);
        Assert.Equal("source-b", observed.SelectedTrackerSourceName);
        Assert.Equal("UNKNOWN", observed.CommandForTeam);
        Assert.Equal("UNKNOWN", observed.PhaseForTeam);
        AssertClosedWithoutWrites(socket);
    }

    [Fact]
    public async Task SettledContinuationReadReturnsStableFarBallStateAfterOneQuietWindow()
    {
        const string stop = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":0,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"YELLOW"}}}""";
        const string distanceOnly = """{"gcState":{"continueActions":[{"type":"NEXT_COMMAND","forTeam":"YELLOW","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]}}""";
        using var socket = new ScriptedSocket(
            Text(distanceOnly), Text(stop),
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var options = new GameControllerStateReadOptions
        {
            ContinuationQuietWindow = TimeSpan.FromMilliseconds(30),
        };
        var clock = new ManualReadClock();
        var read = CreateClient(socket, options, clock).ReadContinuationStateAsync(CancellationToken.None);

        await socket.WaitForReceiveCallAsync(3).WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(options.ContinuationQuietWindow);
        var observed = await read.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotNull(observed);
        Assert.Equal("Ball is 7.10 m (>1.00 m) away from placement pos",
            Assert.Single(Assert.Single(observed.ContinueActions!).ContinuationIssues!));
        Assert.Equal(options.ContinuationQuietWindow.Ticks, clock.GetTimestamp());
        Assert.Equal(3, socket.ReceiveCalls);
        AssertClosedWithoutWrites(socket);
    }

    [Fact]
    public async Task PenaltyOneShotReadRejectsControllerBlockerAndTrackerChange()
    {
        const string match = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}}}""";
        const string gcState = """{"gcState":{"trackers":{"tracker-a":"source-a","tracker-b":"source-b"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]}}""";
        const string lateBlocker = """{"gcState":{"trackers":{"tracker-a":"source-a","tracker-b":"source-b"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos","Robots too close to ball: 3 BLUE"]}]}}""";
        var oldUdp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "yellow",
            Referee.Types.Stage.NormalFirstHalf, 120, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var nextUdp = oldUdp with { PacketTimestamp = 130 };
        var referee = new MutableRefereeCommandSource(oldUdp);
        using var socket = new ScriptedSocket(
            Text(gcState), Text("""{"config":{"activeTrackerSource":"tracker-a"}}"""), Text(match),
            Text(lateBlocker), Text("""{"config":{"activeTrackerSource":"tracker-b"}}"""),
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var connectCalls = 0;
        var api = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                connectCalls++;
                return Task.FromResult<WebSocket>(socket);
            });
        var observationSource = new ComposeRefereeObservation(referee, api, "yellow");

        var read = observationSource.WaitForNextWithContinuationAsync(10, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(25));
        referee.Publish(nextUdp);
        var observation = await read.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(observation);
        Assert.Equal(1, referee.Calls);
        Assert.Equal(1, connectCalls);
        AssertClosedWithoutWrites(socket);
    }

    [Theory]
    [InlineData("blocker-round-trip")]
    [InlineData("tracker-round-trip")]
    [InlineData("api-team-round-trip")]
    [InlineData("api-position-round-trip")]
    public async Task PenaltyOneShotReadRemembersSafetyDriftAndAllowsStableRetry(string drift)
    {
        const string match = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}}}""";
        const string gcState = """{"gcState":{"trackers":{"tracker-a":"source-a","tracker-b":"source-b"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]}}""";
        const string addedBlocker = """{"gcState":{"trackers":{"tracker-a":"source-a","tracker-b":"source-b"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos","Robots too close to ball: 3 BLUE"]}]}}""";
        const string trackerA = """{"config":{"activeTrackerSource":"tracker-a"}}""";
        const string trackerB = """{"config":{"activeTrackerSource":"tracker-b"}}""";
        const string yellowPenaltyMatch = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"YELLOW"}}}""";
        const string changedPositionMatch = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-2500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}}}""";
        var initialUdp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "yellow",
            Referee.Types.Stage.NormalFirstHalf, 120, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var referee = new MutableRefereeCommandSource(initialUdp);
        var driftFrames = drift switch
        {
            "blocker-round-trip" => new[] { Text(addedBlocker), Text(gcState) },
            "tracker-round-trip" => new[] { Text(trackerB), Text(trackerA) },
            "api-team-round-trip" => new[] { Text(yellowPenaltyMatch), Text(match) },
            "api-position-round-trip" => new[] { Text(changedPositionMatch), Text(match) },
            _ => throw new ArgumentOutOfRangeException(nameof(drift)),
        };
        using var driftSocket = new ScriptedSocket(new[] { Text(gcState), Text(trackerA), Text(match) }
            .Concat(driftFrames).Append(new Frame(ReadOnlyMemory<byte>.Empty,
                Release: Task.Delay(Timeout.Infinite))).ToArray());
        using var stableSocket = new ScriptedSocket(Text(gcState), Text(trackerA), Text(match),
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var sockets = new Queue<ScriptedSocket>([driftSocket, stableSocket]);
        var connectCalls = 0;
        var api = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                connectCalls++;
                return Task.FromResult<WebSocket>(sockets.Dequeue());
            });
        var observationSource = new ComposeRefereeObservation(referee, api, "yellow");

        var firstRead = observationSource.WaitForNextWithContinuationAsync(10, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(25));
        referee.Publish(initialUdp with { PacketTimestamp = 130 });
        var firstObservation = await firstRead.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(firstObservation);
        Assert.Equal(1, referee.Calls);
        Assert.Equal(1, connectCalls);

        var retry = await observationSource.WaitForNextWithContinuationAsync(10, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotNull(retry);
        Assert.Equal(Referee.Types.Command.Stop, retry.Udp.Command);
        Assert.Equal(12u, retry.Udp.CommandCounter);
        Assert.Equal(3, referee.Calls);
        Assert.Equal(2, connectCalls);
        AssertClosedWithoutWrites(driftSocket);
        AssertClosedWithoutWrites(stableSocket);
    }

    [Theory]
    [InlineData("continueActions")]
    [InlineData("trackers")]
    public async Task PenaltyOneShotReadVetoesExplicitIncompleteGcStateEvenAfterItRecovers(string missingField)
    {
        const string match = """{"gcState":null,"config":null,"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}},"protocol":null}""";
        const string gcState = """{"gcState":{"trackers":{"tracker-a":"source-a","tracker-b":"source-b"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]},"config":null,"matchState":null,"protocol":null}""";
        const string trackerA = """{"gcState":null,"config":{"activeTrackerSource":"tracker-a"},"matchState":null,"protocol":null}""";
        const string trackerB = """{"gcState":null,"config":{"activeTrackerSource":"tracker-b"},"matchState":null,"protocol":null}""";
        var incompleteGcState = missingField switch
        {
            "continueActions" => """{"gcState":{"trackers":{"tracker-a":"source-a","tracker-b":"source-b"}},"config":null,"matchState":null,"protocol":null}""",
            "trackers" => """{"gcState":{"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]},"config":null,"matchState":null,"protocol":null}""",
            _ => throw new ArgumentOutOfRangeException(nameof(missingField)),
        };
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "yellow",
            Referee.Types.Stage.NormalFirstHalf, 120, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var referee = new MutableRefereeCommandSource(udp);
        using var socket = new ScriptedSocket(Text(gcState), Text(trackerA), Text(match),
            Text(incompleteGcState), Text(trackerB), Text(trackerA), Text(gcState),
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var connectCalls = 0;
        var api = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                connectCalls++;
                return Task.FromResult<WebSocket>(socket);
            });
        var observationSource = new ComposeRefereeObservation(referee, api, "yellow");

        var observation = await observationSource.WaitForNextWithContinuationAsync(10, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(observation);
        Assert.Equal(1, referee.Calls);
        Assert.Equal(1, connectCalls);
        AssertClosedWithoutWrites(socket);
    }

    [Fact]
    public async Task PenaltyOneShotReadAllowsInitialGcStateToArriveAfterOtherFrames()
    {
        const string match = """{"gcState":null,"config":null,"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}},"protocol":null}""";
        const string gcState = """{"gcState":{"trackers":{"tracker-a":"source-a"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]},"config":null,"matchState":null,"protocol":null}""";
        const string trackerA = """{"gcState":null,"config":{"activeTrackerSource":"tracker-a"},"matchState":null,"protocol":null}""";
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "yellow",
            Referee.Types.Stage.NormalFirstHalf, 120, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var referee = new MutableRefereeCommandSource(udp);
        using var socket = new ScriptedSocket(Text(match), Text(trackerA), Text(gcState),
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var connectCalls = 0;
        var api = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                connectCalls++;
                return Task.FromResult<WebSocket>(socket);
            });
        var observationSource = new ComposeRefereeObservation(referee, api, "yellow");

        var read = observationSource.WaitForNextWithContinuationAsync(10, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(25));
        referee.Publish(udp with { PacketTimestamp = 130 });
        var observation = await read.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotNull(observation);
        Assert.Equal(130UL, observation.Udp.PacketTimestamp);
        Assert.Equal(2, referee.Calls);
        Assert.Equal(1, connectCalls);
        AssertClosedWithoutWrites(socket);
    }

    [Theory]
    [InlineData("advanced-command")]
    [InlineData("yellow-penalty")]
    [InlineData("changed-position")]
    public async Task PenaltyOneShotReadRejectsRequestThatDriftedBetweenUdpSamples(string drift)
    {
        const string gcState = """{"gcState":{"trackers":{"tracker-a":"source-a"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]}}""";
        const string config = """{"config":{"activeTrackerSource":"tracker-a"}}""";
        const string match = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}}}""";
        var original = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "yellow",
            Referee.Types.Stage.NormalFirstHalf, 120, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var intermediate = drift switch
        {
            "advanced-command" => original with
            {
                PacketTimestamp = 125,
                Command = Referee.Types.Command.PreparePenaltyBlue,
                CommandCounter = 13,
                NextCommand = Referee.Types.Command.NormalStart,
            },
            "yellow-penalty" => original with
            {
                PacketTimestamp = 125,
                NextCommand = Referee.Types.Command.PreparePenaltyYellow,
            },
            "changed-position" => original with
            {
                PacketTimestamp = 125,
                DesignatedPositionX = -2500,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(drift)),
        };
        var referee = new MutableRefereeCommandSource(intermediate);
        using var socket = new ScriptedSocket(Text(gcState), Text(config), Text(match),
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var connectCalls = 0;
        var api = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                connectCalls++;
                return Task.FromResult<WebSocket>(socket);
            });
        var observationSource = new ComposeRefereeObservation(referee, api, "yellow");

        var read = observationSource.WaitForNextWithContinuationAsync(10, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(25));
        referee.Publish(original with { PacketTimestamp = 130 });
        var observation = await read.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(observation);
        Assert.Equal(2, referee.Calls);
        Assert.Equal(1, connectCalls);
        AssertClosedWithoutWrites(socket);
    }

    [Fact]
    public async Task PenaltyOneShotReadAcceptsStableRequestAcrossUdpSamples()
    {
        const string gcState = """{"gcState":{"trackers":{"tracker-a":"source-a"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 7.10 m (>1.00 m) away from placement pos"]}]},"config":null,"matchState":null,"protocol":null}""";
        const string config = """{"gcState":null,"config":{"activeTrackerSource":"tracker-a"},"matchState":null,"protocol":null}""";
        const string match = """{"gcState":null,"config":null,"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}},"protocol":null}""";
        const string matchWithClock = """{"gcState":null,"config":null,"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},"stage":"NORMAL_FIRST_HALF","stageTimeLeft":"2s","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}},"protocol":null}""";
        const string movingDistance = """{"gcState":{"trackers":{"tracker-a":"source-a"},"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED","continuationIssues":["Ball is 6.80 m (>1.00 m) away from placement pos"]}]},"config":null,"matchState":null,"protocol":null}""";
        const string protocol = """{"gcState":null,"config":null,"matchState":null,"protocol":{}}""";
        var original = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "yellow",
            Referee.Types.Stage.NormalFirstHalf, 120, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var referee = new MutableRefereeCommandSource(original);
        using var socket = new ScriptedSocket(Text(gcState), Text(config), Text(match),
            Text(protocol), Text(movingDistance), Text(matchWithClock), Text(match),
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var connectCalls = 0;
        var api = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                connectCalls++;
                return Task.FromResult<WebSocket>(socket);
            });
        var observationSource = new ComposeRefereeObservation(referee, api, "yellow");

        var read = observationSource.WaitForNextWithContinuationAsync(10, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(25));
        referee.Publish(original with { PacketTimestamp = 130, StageTimeLeftMicroseconds = 1_000_000 });
        var observation = await read.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotNull(observation);
        Assert.Equal(Referee.Types.Command.Stop, observation.Udp.Command);
        Assert.Equal(12u, observation.Udp.CommandCounter);
        Assert.Equal(130UL, observation.Udp.PacketTimestamp);
        Assert.Equal(2, referee.Calls);
        Assert.Equal(1, connectCalls);
        AssertClosedWithoutWrites(socket);
    }

    [Fact]
    public async Task PenaltyOneShotReadReturnsFailureOnceWhenContinuationIsMissing()
    {
        const string match = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"placementPos":{"x":-3500,"y":0},"nextCommand":{"type":"PENALTY","forTeam":"BLUE"}}}""";
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "yellow",
            Referee.Types.Stage.NormalFirstHalf, 120, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var referee = new MutableRefereeCommandSource(udp);
        using var socket = new ScriptedSocket(
            Text(match), new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var connectCalls = 0;
        var api = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                connectCalls++;
                return Task.FromResult<WebSocket>(socket);
            });
        var observationSource = new ComposeRefereeObservation(referee, api, "yellow");
        var started = DateTimeOffset.UtcNow;

        var observation = await observationSource.WaitForNextWithContinuationAsync(10, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(observation);
        Assert.InRange(DateTimeOffset.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Assert.Equal(1, referee.Calls);
        Assert.Equal(1, connectCalls);
        AssertClosedWithoutWrites(socket);
    }

    [Fact]
    public async Task PenaltyOneShotReadPropagatesCallerCancellationInsteadOfTimeoutFailure()
    {
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "yellow",
            Referee.Types.Stage.NormalFirstHalf, 120, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var referee = new MutableRefereeCommandSource(udp);
        using var socket = new ScriptedSocket(
            new Frame(ReadOnlyMemory<byte>.Empty, Release: Task.Delay(Timeout.Infinite)));
        var connectCalls = 0;
        var api = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                connectCalls++;
                return Task.FromResult<WebSocket>(socket);
            });
        var observationSource = new ComposeRefereeObservation(referee, api, "yellow");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            observationSource.WaitForNextWithContinuationAsync(10, cancellation.Token));

        Assert.Equal(1, referee.Calls);
        Assert.Equal(1, connectCalls);
        AssertClosedWithoutWrites(socket);
    }

    private static GameControllerStateClient CreateClient(
        ScriptedSocket socket,
        GameControllerStateReadOptions? options = null,
        TimeProvider? clock = null) =>
        new(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult<WebSocket>(socket);
            }, options, clock);

    private static Frame Text(string json) => new Frame(Encoding.UTF8.GetBytes(json));

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void AssertClosedWithoutWrites(ScriptedSocket socket)
    {
        Assert.Equal(0, socket.SendCalls);
        Assert.Equal(1, socket.DisposeCalls);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    private sealed record Frame(
        ReadOnlyMemory<byte> Payload,
        WebSocketMessageType Type = WebSocketMessageType.Text,
        bool End = true,
        Task? Release = null,
        Exception? Failure = null);

    private sealed class ScriptedSocket(params Frame[] frames) : WebSocket
    {
        private readonly object receiveGate = new();
        private readonly List<(int Target, TaskCompletionSource Signal)> receiveWaiters = [];
        private readonly Queue<Frame> frames = new(frames);
        private WebSocketState state = WebSocketState.Open;
        private int receiveCalls;
        private bool disposed;
        public int ReceiveCalls => Volatile.Read(ref receiveCalls);
        public int SendCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public TaskCompletionSource ReceiveEntered { get; } = NewSignal();
        public Task WaitForReceiveCallAsync(int count)
        {
            lock (receiveGate)
            {
                if (receiveCalls >= count) return Task.CompletedTask;
                var signal = NewSignal();
                receiveWaiters.Add((count, signal));
                return signal.Task;
            }
        }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => null;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (frames.Count == 0)
                throw new InvalidOperationException("境界fixtureのframeを最後まで読み終えた。");
            var frame = frames.Dequeue();
            List<TaskCompletionSource> reached = [];
            lock (receiveGate)
            {
                receiveCalls++;
                foreach (var waiter in receiveWaiters.Where(waiter => waiter.Target <= receiveCalls).ToArray())
                {
                    receiveWaiters.Remove(waiter);
                    reached.Add(waiter.Signal);
                }
            }
            foreach (var signal in reached) signal.TrySetResult();
            ReceiveEntered.TrySetResult();
            if (frame.Release is not null)
                await frame.Release.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.Failure is not null)
                throw frame.Failure;
            if (frame.Payload.Length > buffer.Count)
                throw new InvalidOperationException("境界fixtureのframeを収める領域が不足した。");
            frame.Payload.Span.CopyTo(buffer.AsSpan());
            return new(frame.Payload.Length, frame.Type, frame.End);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SendCalls++;
            return Task.CompletedTask;
        }

        public override void Abort() => state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => CloseAsync(closeStatus, statusDescription, cancellationToken);
        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            state = WebSocketState.Closed;
            DisposeCalls++;
        }
    }

    private sealed class MutableRefereeCommandSource(RefereeCommandSnapshot initial) : IRefereeCommandSource
    {
        private readonly object gate = new();
        private RefereeCommandSnapshot latest = initial;
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public void Publish(RefereeCommandSnapshot snapshot)
        {
            lock (gate) latest = snapshot;
        }

        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref calls) == 1)
                return ValueTask.FromResult(initial);
            lock (gate) return ValueTask.FromResult(latest);
        }
    }

    /// <summary>読取期限用の単発timerを実時間に依存せず進める。</summary>
    private sealed class ManualReadClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ReadTimer> timers = [];
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (gate) return timestamp; }
        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 10, 22, 0, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ReadTimer(this, callback, state);
            lock (gate) timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            List<Action> callbacks = [];
            lock (gate)
            {
                timestamp += elapsed.Ticks;
                foreach (var timer in timers)
                    if (timer.TakeDueCallback(timestamp) is { } callback)
                        callbacks.Add(callback);
            }
            foreach (var callback in callbacks) callback();
        }

        private sealed class ReadTimer(ManualReadClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long due = long.MaxValue;
            private bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                    throw new NotSupportedException("読取期限fixtureは単発timerだけを使用する。");
                lock (clock.gate)
                {
                    if (disposed) return false;
                    due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.timestamp + dueTime.Ticks;
                    return true;
                }
            }
            public Action? TakeDueCallback(long now)
            {
                if (disposed || now < due) return null;
                due = long.MaxValue;
                return () => callback(state);
            }
            public void Dispose() { lock (clock.gate) { disposed = true; due = long.MaxValue; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
