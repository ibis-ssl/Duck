using System.Text.Json;
using System.Security.Cryptography;
using System.Net.WebSockets;
using System.Text;
using Aspire.Hosting;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

public sealed class WindowsDevelopmentMatchTests
{
    [Theory]
    [InlineData(99, true, true, 10, 20, false)] // received before the boundary, published after it
    [InlineData(100, true, true, 10, 20, false)]
    [InlineData(101, false, false, 0, 0, false)] // cached Tracker flags with a fresh publication
    [InlineData(101, true, false, 10, 20, false)]
    [InlineData(101, true, true, 20, 10, false)]
    [InlineData(101, true, true, 10, 20, true)]
    public void PostGameCraneRequiresFreshReceiveParseAndPublish(
        long received, bool hasReceive, bool hasParse, int parsedUs, int publishedUs, bool expected)
    {
        var output = $"ball_info:\n  tracker_detected: true\nrobot_info:\n- id: 0\n  available_tracker: true\n" +
            $"delay_checkpoints:\n  reference_timestamp_ns: {received}\n  checkpoints:\n" +
            (hasReceive ? "  - name: tracker_udp_received\n    relative_time_us: 0\n    value: ''\n" : "") +
            (hasParse ? $"  - name: tracker_parsed\n    relative_time_us: {parsedUs}\n    value: ''\n" : "") +
            $"  - name: world_model_published\n    relative_time_us: {publishedUs}\n    value: ''\n---\n";

        Assert.True(WindowsDevelopmentMatch.HasCraneTracker(output));
        Assert.Equal(expected, WindowsDevelopmentMatch.HasFreshCraneTrackerCheckpoints(output, 100));
    }

    [Fact]
    public async Task ComposeObservationReadsUdpAgainAfterControllerApi()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            new(Referee.Types.Command.Stop, 10, "ibis-yellow", Referee.Types.Stage.NormalSecondHalf, 100,
                BlueScore: 10, YellowScore: 8, StageTimeLeftMicroseconds: 500_000,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true),
            new(Referee.Types.Command.Stop, 11, "ibis-yellow", Referee.Types.Stage.NormalSecondHalf, 101,
                BlueScore: 9, YellowScore: 8, StageTimeLeftMicroseconds: 400_000,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true));
        const string apiJson = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_SECOND_HALF","stageTimeLeft":"0s","teamState":{"BLUE":{"goals":9},"YELLOW":{"goals":8}}},"gcState":{"continueActions":[{"type":"END_GAME","forTeam":"UNKNOWN","state":"READY_MANUAL","continuationIssues":[]}]}}""";
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"), (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            calls.Add("api");
            return Task.FromResult<WebSocket>(new LifecycleWebSocket(apiJson));
        });
        var source = new ComposeRefereeObservation(referee, client, "ibis-yellow");

        var observation = await source.WaitForNextAsync(0, CancellationToken.None);

        Assert.Equal(["udp:100", "api", "udp:101"], calls);
        Assert.Equal((ulong)101, observation.Udp.PacketTimestamp);
        Assert.Equal((uint)9, observation.Udp.BlueScore);
        Assert.Equal((uint)8, observation.ApiSnapshot?.YellowScore);
    }

    [Fact]
    public async Task ComposeObservationSendsClockExpiryWhenScoresAreMissingButEndGameIsReady()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, null, null, 0), NormalSecondHalfStop(101, null, null, 0),
            NormalSecondHalfStop(102, null, null, 0), NormalSecondHalfStop(103, null, null, 0),
            NormalSecondHalfStop(104, null, null, 0), NormalSecondHalfStop(105, null, null, 0),
            PostGamePacket(106, 10, 8), PostGamePacket(107, 10, 8));
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("POST_GAME", "0s", 10, 8),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow");
        var continuation = EndGameContinuation(blueScore: null, yellowScore: null);
        var control = new ComposeBoundaryControlClient(continuation);
        var fixture = new RefereeDriverFixture(
            new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(RefereeMatchTerminationCause.ClockExpiry, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
        Assert.Equal(4, calls.Count(call => call == "api"));
    }

    [Theory]
    [InlineData(null, null, "POST_GAME", 107, "ibis-yellow", true)]
    [InlineData(10u, 10u, "POST_GAME", 107, "ibis-yellow", true)]
    [InlineData(null, null, "POST_GAME", 105, "ibis-yellow", false)]
    [InlineData(null, null, "NORMAL_SECOND_HALF", 107, "ibis-yellow", false)]
    [InlineData(10u, 9u, "POST_GAME", 107, "ibis-yellow", false)]
    [InlineData(null, null, "POST_GAME", 107, "other-team", false)]
    public async Task ComposeObservationConfirmsSentClockExpiryOnlyWithFreshMatchingPostGame(
        uint? udpBlue, uint? apiBlue, string apiStage, ulong timestamp, string team, bool success)
    {
        var calls = new List<string>();
        var postGame = udpBlue is { } score ? PostGamePacket(timestamp, score, 8) : PostGameWithoutScores(timestamp);
        postGame = postGame with { YellowTeamName = team };
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, null, null, 0), NormalSecondHalfStop(101, null, null, 0),
            NormalSecondHalfStop(102, null, null, 0), NormalSecondHalfStop(103, null, null, 0),
            NormalSecondHalfStop(104, null, null, 0), NormalSecondHalfStop(105, null, null, 0),
            postGame, postGame);
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson(apiStage, "0s", apiBlue, apiBlue.HasValue ? 8u : null),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow");
        var control = new ComposeBoundaryControlClient(EndGameContinuation(null, null));
        var fixture = new RefereeDriverFixture(new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow",
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 99),
            TimeSpan.FromMilliseconds(500), CancellationToken.None);

        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(success ? RefereeMatchTerminationCause.ClockExpiry : RefereeMatchTerminationCause.MaximumDuration,
            result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
        Assert.Equal(4, calls.Count(call => call == "api"));
        if (success)
            Assert.Equal(timestamp, result.LastSnapshot.PacketTimestamp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposeObservationRequiresScoresForPostGameBeforeSendingEndGame(bool hasScores)
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, null, null, 400_000), NormalSecondHalfStop(101, null, null, 400_000),
            hasScores ? PostGamePacket(102, 10, 8) : PostGameWithoutScores(102),
            hasScores ? PostGamePacket(103, 10, 8) : PostGameWithoutScores(103));
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("POST_GAME", "0s", hasScores ? 10u : null, hasScores ? 8u : null),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow");
        var control = new ComposeBoundaryControlClient(EndGameContinuation(null, null));
        var fixture = new RefereeDriverFixture(new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromMilliseconds(300), CancellationToken.None);

        Assert.Equal(hasScores, result.IsSuccess);
        Assert.Equal(hasScores ? RefereeMatchTerminationCause.Unknown : RefereeMatchTerminationCause.MaximumDuration,
            result.Cause);
        Assert.Empty(control.Actions);
        Assert.False(control.ValidatedAfterInitialOutput);
    }

    [Fact]
    public async Task ComposeObservationDoesNotAcceptScorelessPostGameAtPreSendBoundary()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, null, null, 0), NormalSecondHalfStop(101, null, null, 0),
            NormalSecondHalfStop(102, null, null, 0), NormalSecondHalfStop(103, null, null, 0),
            PostGameWithoutScores(104), PostGameWithoutScores(105),
            PostGameWithoutScores(106), PostGameWithoutScores(107));
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("POST_GAME", "0s", null, null),
            LifecycleApiJson("POST_GAME", "0s", null, null),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow");
        var control = new ComposeBoundaryControlClient(EndGameContinuation(null, null));
        var fixture = new RefereeDriverFixture(new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromMilliseconds(300), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
    }

    [Fact]
    public async Task ComposeObservationDoesNotTreatRoundedZeroAsClockExpiryWhenUdpHasTimeLeft()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, 10, 8, 400_000), NormalSecondHalfStop(101, 10, 8, 400_000),
            NormalSecondHalfStop(102, 10, 8, 400_000), NormalSecondHalfStop(103, 10, 8, 400_000),
            NormalSecondHalfStop(104, 10, 8, 400_000), NormalSecondHalfStop(105, 10, 8, 400_000),
            PostGamePacket(106, 10, 8), PostGamePacket(107, 10, 8));
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", 10, 8),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", 10, 8),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", 10, 8),
            LifecycleApiJson("POST_GAME", "0s", 10, 8),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow");
        var control = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var fixture = new RefereeDriverFixture(
            new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(RefereeMatchTerminationCause.ScoreDifference, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
    }

    [Fact]
    public async Task ComposeObservationDoesNotUseClockExceptionToBypassPresentScoreMismatch()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, 9, 8, 0), NormalSecondHalfStop(101, 9, 8, 0));
        var client = CreateLifecycleClient(calls,
            new Queue<string>([LifecycleApiJson("NORMAL_SECOND_HALF", "0s", 10, 8)]));
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow");
        var control = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var fixture = new RefereeDriverFixture(
            new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromMilliseconds(250), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
        Assert.False(control.ValidatedAfterInitialOutput);
    }

    [Fact]
    public void CustomNormalHalfDurationKeepsOvertimeAndOriginalFixture()
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-match-");
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        var originalPath = Path.Combine(root, "ssl-game-controller-match.yaml");
        var original = File.ReadAllBytes(originalPath);
        try
        {
            WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane", 60);
            var actual = File.ReadAllText(Path.Combine(output.FullName, "ssl-game-controller.yaml"));
            Assert.Contains("half-duration: 60s", actual);
            Assert.Contains("half-duration: 30s", actual);
            Assert.DoesNotContain("half-duration: 45s", actual);
            Assert.Equal(original, File.ReadAllBytes(originalPath));
            Assert.Throws<ArgumentOutOfRangeException>(() => WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane", 149));
        }
        finally { output.Delete(recursive: true); }
    }

    private const string SimulatorReference = "ghcr.io/ibis-ssl/framework-simulatorcli:a52b6bd";
    private const string SimulatorDefaultImageId = "sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79";
    private const string SimulatorPlatformImageId = "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554";

    private sealed class QueueRefereeCommandSource(List<string> calls, params RefereeCommandSnapshot[] snapshots)
        : IRefereeCommandSource
    {
        private readonly Queue<RefereeCommandSnapshot> remaining = new(snapshots);

        public async ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (remaining.Count == 0)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            var snapshot = remaining.Dequeue();
            calls.Add($"udp:{snapshot.PacketTimestamp}");
            return snapshot;
        }
    }

    private static GameControllerStateClient CreateLifecycleClient(List<string> calls, Queue<string> apiResponses) =>
        new(new Uri("ws://game-controller:8082/api/control"), (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            calls.Add("api");
            return Task.FromResult<WebSocket>(new LifecycleWebSocket(apiResponses.Dequeue()));
        });

    [Theory]
    [InlineData("different_run", 0)]
    [InlineData("stale", 0)]
    [InlineData("mismatched_score", 0)]
    [InlineData("missing_offer", 0)]
    [InlineData("valid", 1)]
    public async Task ScoreVerificationHandoffUsesExistingEndGame(string scenario, int expectedSends)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(10000);
        const ulong stamp = 9999990;
        var udp = NormalSecondHalfStop(stamp, 10, 8, 400_000);
        var remaining = TimeSpan.FromMilliseconds(400);
        var continuation = EndGameContinuation(10, 8) with { StageTimeLeft = remaining };
        var prepared = new WindowsScoreVerificationHandoff("run", "commit", stamp - 1, stamp, udp.CommandCounter);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_SECOND_HALF", remaining, BlueScore: 10, YellowScore: 8);
        var observation = new RefereeLifecycleObservation(1, udp, "Stop", "Stop", "NORMAL_SECOND_HALF",
            remaining, api, continuation);
        var control = new ComposeBoundaryControlClient(continuation);
        var evidence = new WindowsMatchStartDiagnostics();

        if (scenario == "different_run")
            prepared = prepared with { RunId = "other" };
        if (scenario == "stale")
            now = now.AddSeconds(2);
        if (scenario == "mismatched_score")
            observation = observation with { ApiSnapshot = api with { BlueScore = 9 } };
        if (scenario == "missing_offer")
            observation = observation with { ApiContinuation = continuation with { ContinueActions = [] } };

        if (WindowsScoreVerification.CanContinue("run", "commit", stamp - 1, prepared, observation, now))
        {
            var referee = new QueueRefereeCommandSource(new List<string>(),
                NormalSecondHalfStop(stamp + 1, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 2, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 3, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 4, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 5, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 6, 10, 8, 400_000),
                PostGamePacket(stamp + 7, 10, 8), PostGamePacket(stamp + 8, 10, 8));
            var responses = new Queue<string>([
                LifecycleApiJson("NORMAL_SECOND_HALF", "0.4s", 10, 8),
                LifecycleApiJson("NORMAL_SECOND_HALF", "0.4s", 10, 8),
                LifecycleApiJson("NORMAL_SECOND_HALF", "0.4s", 10, 8),
                LifecycleApiJson("POST_GAME", "0s", 10, 8)
            ]);
            var lifecycle = new ComposeRefereeObservation(referee,
                CreateLifecycleClient(new List<string>(), responses), "ibis-yellow");
            var driver = new RefereeDriverFixture(new NoCommandSource(), new WindowsScoreVerificationControl(
                new RecordingGameControllerControlClient(control, evidence)), lifecycle);
            var result = await driver.ContinueMatchUntilPostGameAsync(udp, TimeSpan.FromSeconds(1),
                CancellationToken.None);
            WindowsScoreVerification.RequireTermination(udp, result, evidence.Snapshot(), now);
        }

        Assert.Equal(expectedSends, control.Actions.Count);
        Assert.All(control.Actions, action => Assert.Equal(GameControllerContinueAction.EndGame, action));
    }

    [Theory]
    [InlineData(-1001, false)]
    [InlineData(-1000, true)]
    [InlineData(1, false)]
    public void ScoreVerificationRejectsExpiredApiElements(int offsetMs, bool expected)
    {
        var now = DateTimeOffset.UnixEpoch;
        Assert.Equal(expected, ComposeRefereeObservation.IsFreshApiRead(now.AddMilliseconds(offsetMs), now));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScoreVerificationChecksIndividualApiAgeAtSocketBoundary(bool stale)
    {
        var stamp = (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000);
        var udp = NormalSecondHalfStop(101, 10, 8, 400_000) with { PacketTimestamp = stamp };
        var clock = new SplitApiClock(stale);
        var api = new GameControllerStateClient(new Uri("ws://127.0.0.1/api/control"),
            (_, _) => Task.FromResult<WebSocket>(new LifecycleWebSocket(
                LifecycleApiJson("NORMAL_SECOND_HALF", "0.4s", 10, 8))), timeProvider: clock);
        var observation = new ComposeRefereeObservation(new RepeatingVerificationReferee(udp), api, "ibis-yellow", true);
        var inner = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var control = new WindowsScoreVerificationControl(inner, token => WindowsScoreVerification.RecheckAsync(
            "run", "commit", stamp - 1, new("run", "commit", stamp - 1, stamp, udp.CommandCounter),
            _ => Task.FromResult<bool?>(false), ct => observation.WaitForNextAsync(0, ct), token));
        Assert.Equal(!stale, await control.SendContinueActionAsync(GameControllerContinueAction.EndGame,
            _ => Task.FromResult(true), CancellationToken.None));
        Assert.Equal(stale ? 0 : 1, inner.Actions.Count);
        Assert.True(clock.Reads >= 2);
    }

    private sealed class SplitApiClock(bool stale) : TimeProvider
    {
        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.UtcNow.AddSeconds(++Reads % 2 == 1 && stale ? -2 : 0);
    }

    private sealed class RepeatingVerificationReferee(RefereeCommandSnapshot sample) : IRefereeCommandSource
    {
        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(uint? previousCommandCounter, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(sample);
        }
    }

    [Fact]
    public async Task ScoreVerificationStaleUdpAtSocketBoundarySendsNothing()
    {
        var stamp = (ulong)(DateTimeOffset.UtcNow.AddSeconds(-2).ToUnixTimeMilliseconds() * 1000);
        var udp = NormalSecondHalfStop(101, 10, 8, 400_000) with { PacketTimestamp = stamp };
        var remaining = TimeSpan.FromMilliseconds(400);
        var continuation = EndGameContinuation(10, 8) with { StageTimeLeft = remaining };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_SECOND_HALF", remaining, BlueScore: 10, YellowScore: 8);
        var observation = new RefereeLifecycleObservation(1, udp, "Stop", "Stop", "NORMAL_SECOND_HALF",
            remaining, api, continuation);
        var inner = new ComposeBoundaryControlClient(continuation);
        var control = new WindowsScoreVerificationControl(inner, token => WindowsScoreVerification.RecheckAsync(
            "run", "commit", stamp - 1, new("run", "commit", stamp - 1, stamp, udp.CommandCounter),
            _ => Task.FromResult<bool?>(false), _ => Task.FromResult(observation), token));
        Assert.False(await control.SendContinueActionAsync(GameControllerContinueAction.EndGame,
            _ => throw new InvalidOperationException("Stale UDP must prevent the product gate."), CancellationToken.None));
        Assert.Empty(inner.Actions);
    }

    [Fact]
    public async Task ScoreVerificationRefusalAtSocketBoundarySendsNothing()
    {
        var inner = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var control = new WindowsScoreVerificationControl(inner, token => WindowsScoreVerification.RecheckAsync(
            "run", "commit", 100, new("run", "commit", 100, 101, 1), _ => Task.FromResult<bool?>(true),
            _ => throw new InvalidOperationException("No observation is allowed after autoContinue changed."), token));
        Assert.False(await control.SendContinueActionAsync(GameControllerContinueAction.EndGame,
            _ => throw new InvalidOperationException("The product gate must not run after refusal."), CancellationToken.None));
        Assert.Empty(inner.Actions);
    }

    [Fact]
    public async Task ScoreVerificationRejectsVisionReceivedBeforeBoundaryOrWithoutUtc()
    {
        var boundary = DateTimeOffset.UnixEpoch;
        var vision = Health(4, 3);
        Assert.Throws<InvalidDataException>(() => WindowsDevelopmentMatch.RequireVisionReceivedAfter(
            vision with { Diagnostics = vision.Diagnostics with { LastReceivedAt = boundary } }, boundary));
        Assert.Throws<InvalidDataException>(() => WindowsDevelopmentMatch.RequireVisionReceivedAfter(
            vision with { Diagnostics = vision.Diagnostics with { LastReceivedAt = null } }, boundary));
        var fresh = vision with { Diagnostics = vision.Diagnostics with { LastReceivedAt = boundary.AddTicks(1) } };
        var samples = new Queue<RuntimeVisionHealthResponse>([
            vision with { Diagnostics = vision.Diagnostics with { LastReceivedAt = boundary } },
            vision with { Diagnostics = vision.Diagnostics with { LastReceivedAt = null } },
            fresh,
        ]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.Same(fresh, await WindowsDevelopmentMatch.WaitForVisionSampleAsync(
            _ => Task.FromResult<RuntimeVisionHealthResponse?>(samples.Dequeue()), null, boundary, deadline.Token));
        Assert.Empty(samples);
    }

    [Fact]
    public void ScoreVerificationRejectsMissingOrStaleFinalTracker()
    {
        var baseline = new WindowsMatchTrackerSample("ibis", "tracker", 12, 1.0);
        Assert.Throws<InvalidDataException>(() =>
            WindowsDevelopmentMatch.RequireAdvancedFinalTracker(baseline, null));
        Assert.Throws<InvalidDataException>(() =>
            WindowsDevelopmentMatch.RequireAdvancedFinalTracker(baseline, baseline with { FrameNumber = 13 }));
        WindowsDevelopmentMatch.RequireAdvancedFinalTracker(baseline,
            baseline with { FrameNumber = 13, Timestamp = 1.1 });
    }

    private static RefereeCommandSnapshot NormalSecondHalfStop(
        ulong timestamp, uint? blueScore, uint? yellowScore, long stageTimeLeftMicroseconds) =>
        new(Referee.Types.Command.Stop, checked((uint)timestamp), "ibis-yellow",
            Referee.Types.Stage.NormalSecondHalf, timestamp,
            blueScore ?? 0, yellowScore ?? 0, StageTimeLeftMicroseconds: stageTimeLeftMicroseconds,
            HasBlueTeamInfo: blueScore.HasValue, HasYellowTeamInfo: yellowScore.HasValue,
            HasBlueScore: blueScore.HasValue, HasYellowScore: yellowScore.HasValue);

    private static RefereeCommandSnapshot PostGamePacket(ulong timestamp, uint blueScore, uint yellowScore) =>
        new(Referee.Types.Command.Stop, checked((uint)timestamp), "ibis-yellow",
            Referee.Types.Stage.PostGame, timestamp, blueScore, yellowScore,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true);

    private static RefereeCommandSnapshot PostGameWithoutScores(ulong timestamp) =>
        new(Referee.Types.Command.Stop, checked((uint)timestamp), "ibis-yellow",
            Referee.Types.Stage.PostGame, timestamp);

    private static string LifecycleApiJson(string stage, string stageTimeLeft, uint? blueScore, uint? yellowScore)
    {
        var matchState = new Dictionary<string, object?>
        {
            ["command"] = new { type = "STOP", forTeam = "UNKNOWN" },
            ["gameState"] = new { type = "STOP" },
            ["stage"] = stage,
            ["stageTimeLeft"] = stageTimeLeft,
        };
        if (blueScore.HasValue || yellowScore.HasValue)
        {
            var teamState = new Dictionary<string, object>();
            if (blueScore is { } blue)
                teamState["BLUE"] = new { goals = blue };
            if (yellowScore is { } yellow)
                teamState["YELLOW"] = new { goals = yellow };
            matchState["teamState"] = teamState;
        }
        else
        {
            matchState["teamState"] = new
            {
                BLUE = new { goals = (uint?)null },
                YELLOW = new { goals = (uint?)null },
            };
        }

        return JsonSerializer.Serialize(new
        {
            matchState,
            gcState = new
            {
                continueActions = new[]
                {
                    new { type = "END_GAME", forTeam = "UNKNOWN", state = "READY_MANUAL", continuationIssues = Array.Empty<string>() },
                },
            },
        });
    }

    private static GameControllerContinuationState EndGameContinuation(uint? blueScore, uint? yellowScore) =>
        new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
            [new("END_GAME", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            BlueScore: blueScore, YellowScore: yellowScore);

    private sealed class ComposeBoundaryControlClient(GameControllerContinuationState continuation)
        : IGameControllerControlClient
    {
        public List<GameControllerContinueAction> Actions { get; } = [];
        public bool ValidatedAfterInitialOutput { get; private set; }

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<GameControllerContinuationState?>(continuation);
        }

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(action);
            return Task.CompletedTask;
        }

        public async Task<bool> SendContinueActionAsync(
            GameControllerContinueAction action,
            Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
            CancellationToken cancellationToken)
        {
            ValidatedAfterInitialOutput = true;
            if (!await validateAfterInitialOutput(cancellationToken))
                return false;
            Actions.Add(action);
            return true;
        }
    }

    private sealed class NoCommandSource : IRefereeCommandSource
    {
        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter, CancellationToken cancellationToken) =>
            ValueTask.FromException<RefereeCommandSnapshot>(new InvalidOperationException("Unused by lifecycle fixture."));
    }

    private sealed class LifecycleWebSocket(string json) : WebSocket
    {
        private readonly byte[] payload = Encoding.UTF8.GetBytes(json);
        private bool sent;
        private bool disposed;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sent)
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            sent = true;
            payload.AsSpan().CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(payload.Length, WebSocketMessageType.Text, true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("Observation fixture must remain read-only."));

        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() => disposed = true;
    }

    [Fact]
    public async Task ImagePreflightKeepsDefaultImageIdSeparateFromSelectedPlatformImageId()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-image-preflight-");
        try
        {
            var dockerfileDirectory = Path.Combine(temporary.FullName, "transfer");
            Directory.CreateDirectory(dockerfileDirectory);
            await File.WriteAllTextAsync(Path.Combine(dockerfileDirectory, "Dockerfile"),
                "FROM mcr.microsoft.com/dotnet/runtime@sha256:" + new string('a', 64) + "\n");
            var builder = DistributedApplication.CreateBuilder([]);
            var stack = new ComposeSimulationStack("image-preflight", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName,
                "ghcr.io/ibis-ssl/orion-cm4-sim:fixed", isOwner: true);
            stack.AddService(builder, "simulator", "simulator", SimulatorReference);
            stack.AddService(builder, "game-controller", "game-controller", "robocupssl/ssl-game-controller:3.20.3");
            stack.AddService(builder, "crane", "crane", "ghcr.io/ibis-ssl/crane:fixed");
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", image: null,
                buildContext: dockerfileDirectory);
            var runner = new ImageInspectionRunner(SimulatorReference, SimulatorDefaultImageId, SimulatorPlatformImageId);

            var preflight = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None);

            var simulator = Assert.Single(preflight.Images, image => image.Service == "simulator");
            Assert.Equal(SimulatorDefaultImageId, simulator.DefaultImageId);
            Assert.Equal(SimulatorPlatformImageId, simulator.PlatformImageId);
            Assert.Equal("linux/amd64", simulator.Platform);
            var simulatorCalls = runner.Calls.Where(call => call[^1] == SimulatorReference).ToArray();
            Assert.Equal(2, simulatorCalls.Length);
            Assert.Contains(simulatorCalls, call => !call.Contains("--platform", StringComparer.Ordinal));
            Assert.Contains(simulatorCalls, call => call.Contains("--platform", StringComparer.Ordinal));

            var observedRuntime = WindowsMatchRunningImageEvidence.Begin("simulator", simulator, requiresPreflightImage: true)
                .WithRuntimeImage(SimulatorDefaultImageId, SimulatorReference);
            Assert.Equal("captured", observedRuntime.VerificationStatus);
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(observedRuntime, "simulator");
            var differentImage = WindowsMatchRunningImageEvidence.Begin("simulator", simulator, requiresPreflightImage: true)
                .WithRuntimeImage($"sha256:{new string('9', 64)}", SimulatorReference);
            Assert.Equal("image_mismatch", differentImage.VerificationStatus);
            Assert.Throws<InvalidOperationException>(() =>
                WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(differentImage, "simulator"));
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProgressRequiresRunningAndALaterFreshRefereePacketWithALowerClock()
    {
        var progress = new RefereeMatchProgress();
        progress.Observe(Sample(100, 45, "Kickoff"));
        progress.Observe(Sample(101, 44));
        progress.Observe(Sample(101, 43)); // Same referee datagram.
        progress.Observe(Sample(102, 44)); // Same clock.
        progress.Observe(Sample(103, 43, stage: "NORMAL_SECOND_HALF"));
        Assert.Null(progress.Evidence);

        progress.Observe(Sample(104, 43));
        Assert.Equal(TimeSpan.FromSeconds(44), progress.Evidence!.First.StageTimeLeft);
        Assert.Equal(TimeSpan.FromSeconds(43), progress.Evidence.Later.StageTimeLeft);
        Assert.Equal(104ul, progress.Evidence.Later.PacketTimestamp);
    }

    [Theory]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffBlue)]
    [InlineData("YELLOW", "BLUE", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("BLUE", "YELLOW", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "UNKNOWN", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "BLOCKED", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", true, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", false, null)]
    public void FirstKickoffRejectsMissingOrMismatchedTeamAndBlockedActions(
        string nextTeam, string actionTeam, string actionState, bool hasIssues, Referee.Types.Command? udpNext)
    {
        var offer = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE", TimeSpan.FromSeconds(45),
            [new("NEXT_COMMAND", actionTeam, actionState, hasIssues)], "KICKOFF", nextTeam);
        Assert.False(WindowsDevelopmentMatch.HasFirstKickoffOffer(offer, udpNext));
    }

    [Fact]
    public void TransportUsesFreshDetectionAndTrackerDeltasRatherThanHostReadiness()
    {
        var initial = Health(3, 2);
        Assert.True(WindowsDevelopmentMatch.IsFreshTransport(initial, null));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(3, 4), initial));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 2), initial));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 4, ageSeconds: 6), initial));
        Assert.True(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 4), initial));
    }

    [Theory]
    [InlineData("ball_info:\n  tracker_detected: true\nrobot_info_ours:\n- id: 0\n  available_tracker: true\n", true)]
    [InlineData("ball_info:\n  tracker_detected: true\nrobot_info_ours:\n- id: 0\n  available_tracker: false\n", false)]
    [InlineData("ball_info:\n  tracker_detected: false\nrobot_info_ours:\n- id: 0\n  available_tracker: true\n", false)]
    public void CraneProbeRequiresBothTrackerFlags(string output, bool expected) =>
        Assert.Equal(expected, WindowsDevelopmentMatch.HasCraneTracker(output));

    [Fact]
    public void RunningImageEvidencePreservesSuccessAndMismatchValuesInJsonAndLogs()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();

        var verified = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('a', 64))
            .WithRuntimeImage("sha256:preflight", "registry/simulator:unexpected-tag") with
            {
                VerificationStatus = "verified",
            };
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, verified, logger);
        WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(verified, "simulator");
        var mismatch = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('b', 64))
            .WithRuntimeImage("sha256:runtime", "registry/simulator:fixed");
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, mismatch, logger);
        Assert.Contains("differs from preflight", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(mismatch, "simulator")).Message, StringComparison.Ordinal);

        var serialized = JsonSerializer.Serialize(new { runningImages = evidence }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(serialized);
        var entries = document.RootElement.GetProperty("runningImages").EnumerateArray().ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("verified", entries[0].GetProperty("verificationStatus").GetString());
        Assert.Equal("registry/simulator:fixed", entries[0].GetProperty("preflightReference").GetString());
        Assert.Equal("sha256:preflight", entries[0].GetProperty("preflightImageId").GetString());
        Assert.Equal("sha256:platform-image", entries[0].GetProperty("platformImageId").GetString());
        Assert.Equal("registry/simulator:unexpected-tag", entries[0].GetProperty("runtimeConfigImage").GetString());
        Assert.Equal("linux/amd64", entries[0].GetProperty("selectedPlatform").GetString());
        Assert.Equal(new string('a', 64), entries[0].GetProperty("containerId").GetString());
        Assert.Equal("image_mismatch", entries[1].GetProperty("verificationStatus").GetString());
        Assert.Equal("sha256:runtime", entries[1].GetProperty("runtimeImage").GetString());
        Assert.Equal("registry/simulator:fixed", entries[1].GetProperty("runtimeConfigImage").GetString());
        Assert.Equal(new string('b', 64), entries[1].GetProperty("containerId").GetString());
        Assert.Contains(logger.Entries, entry => entry.Contains("sha256:runtime", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Contains("registry/simulator:fixed", StringComparison.Ordinal));
    }

    [Fact]
    public void PartialRunningImageFailureRetainsPreflightAndContainerEvidenceInJsonAndLogs()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var partial = WindowsMatchRunningImageEvidence.Begin("simulator", expected)
            .WithContainerId(new string('c', 64))
            .WithFailure("failed", "Docker inspect failed before returning container image data.");
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, partial, logger);
        Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(partial, "simulator"));

        var serialized = JsonSerializer.Serialize(new { runningImages = evidence }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(serialized);
        var saved = Assert.Single(document.RootElement.GetProperty("runningImages").EnumerateArray().ToArray());
        Assert.Equal("failed", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal("sha256:preflight", saved.GetProperty("preflightImageId").GetString());
        Assert.Equal("linux/amd64", saved.GetProperty("selectedPlatform").GetString());
        Assert.Equal(new string('c', 64), saved.GetProperty("containerId").GetString());
        Assert.False(saved.TryGetProperty("runtimeImage", out _));
        Assert.False(saved.TryGetProperty("runtimeConfigImage", out _));
        Assert.Contains(logger.Entries, entry => entry.Contains("Docker inspect failed", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Contains("sha256:preflight", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingRuntimeImageForLocalTransferIsARecordedFailure()
    {
        var evidence = WindowsMatchRunningImageEvidence.Begin("development-udp-transfer", null)
            .WithContainerId(new string('d', 64));
        var result = WindowsDevelopmentMatch.CaptureRuntimeImageAfterOwnershipCheck(evidence, true,
            () => (null, "duck-development-udp-transfer:local"));
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, result, logger);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var saved = Assert.Single(document.RootElement.EnumerateArray().ToArray());

        Assert.Equal("runtime_image_missing", result.VerificationStatus);
        Assert.Equal("Runtime Image is missing from container inspect.", result.Failure);
        Assert.Contains("image is missing", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(result, "development-udp-transfer")).Message,
            StringComparison.Ordinal);
        Assert.Null(result.RuntimeImage);
        Assert.Equal("duck-development-udp-transfer:local", result.RuntimeConfigImage);
        Assert.Equal("runtime_image_missing", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal(new string('d', 64), saved.GetProperty("containerId").GetString());
        Assert.Contains(logger.Entries, entry => entry.Contains("runtime_image_missing", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingPreflightImageIdForFixedServiceIsRejectedBeforeContainerVerification()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithFailure("preflight_image_id_missing", "The fixed image preflight ID is missing for simulator.");
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, evidence, logger);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var saved = Assert.Single(document.RootElement.EnumerateArray().ToArray());

        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true, expected));
        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true, null));
        Assert.True(WindowsDevelopmentMatch.HasRequiredPreflightImage(false, null));
        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true,
            new WindowsMatchImage("simulator", expected.Reference, "sha256:present", "linux/amd64",
                expected.RepoDigests, expected.PlatformDigest, "")));
        Assert.Contains("preflight image ID", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(evidence, "simulator")).Message,
            StringComparison.Ordinal);
        Assert.Equal("preflight_image_id_missing", evidence.VerificationStatus);
        Assert.Null(evidence.RuntimeImage);
        Assert.Equal("preflight_image_id_missing", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal("registry/simulator:fixed", saved.GetProperty("preflightReference").GetString());
        Assert.False(saved.TryGetProperty("runtimeImage", out _));
        Assert.Contains(logger.Entries, entry => entry.Contains("registry/simulator:fixed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnosticLoggerFailureDoesNotPreventResultSaveOrApplicationStop()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-windows-match-result-");
        try
        {
            var resultPath = Path.Combine(temporary.FullName, "windows-match-result.json");
            var logger = new ThrowingLogger<WindowsDevelopmentMatch>();
            var markedFailed = false;
            var stopped = false;

            var outcome = await WindowsDevelopmentMatch.PersistResultAndStopAsync(
                resultPath,
                "passed",
                () => JsonSerializer.Serialize(new { status = "passed", runId = "run-128" }),
                new { actions = Array.Empty<object>() },
                Array.Empty<object>(),
                logger,
                () => markedFailed = true,
                () => stopped = true);

            Assert.Equal("passed", outcome);
            Assert.True(File.Exists(resultPath));
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            Assert.Equal("passed", result.RootElement.GetProperty("status").GetString());
            Assert.Equal("run-128", result.RootElement.GetProperty("runId").GetString());
            Assert.False(markedFailed);
            Assert.True(stopped);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    [Fact]
    public void OwnershipMismatchTakesPrecedenceAndDoesNotReadOrStoreForeignImageFields()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('e', 64));
        var readRuntimeFields = false;
        var result = WindowsDevelopmentMatch.CaptureRuntimeImageAfterOwnershipCheck(evidence, false, () =>
        {
            readRuntimeFields = true;
            return ("sha256:foreign-image", "foreign/simulator:tag");
        });
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, result, logger);

        Assert.False(readRuntimeFields);
        Assert.Equal("ownership_mismatch", result.VerificationStatus);
        Assert.Equal("Container ownership does not match the current run.", result.Failure);
        Assert.Contains("ownership", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(result, "simulator")).Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.RuntimeImage);
        Assert.Null(result.RuntimeConfigImage);
        Assert.Equal("registry/simulator:fixed", result.PreflightReference);
        Assert.Equal("sha256:preflight", result.PreflightImageId);
        Assert.Equal("linux/amd64", result.SelectedPlatform);
        Assert.Equal(new string('e', 64), result.ContainerId);
        var serialized = JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("foreign-image", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign/simulator", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign-image", Assert.Single(logger.Entries), StringComparison.Ordinal);
        Assert.DoesNotContain("foreign/simulator", Assert.Single(logger.Entries), StringComparison.Ordinal);
    }

    [Fact]
    public void MatchOptionUsesTheExistingOwnedWindowsSession()
    {
        var match = Launcher.Options.Parse(["--play-match"]);
        Assert.True(match.HostRuntime);
        Assert.True(match.PlayMatch);
        Assert.False(Launcher.Options.Parse([]).PlayMatch);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--helper-free-compose"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--persistent"]));
    }

    [Fact]
    public async Task RefereeObserverParsesTheOwnedNamespaceUdpPacket()
    {
        var referee = new Referee
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 9,
            PacketTimestamp = 123,
            StageTimeLeft = 456789,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            Yellow = new() { Name = "crane", Score = 0 },
            Blue = new() { Name = "ibis", Score = 10 },
        };
        var receiver = new ComposeMatchUdp((_, arguments) =>
        {
            Assert.Equal(new[]
            {
                "exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                "--observe", "referee",
            }, arguments);
            return Task.FromResult(Convert.ToBase64String(referee.ToByteArray()));
        });
        using var source = new UdpRefereeCommandSource(receiver);
        var sample = await source.WaitForChangeAsync(8, CancellationToken.None);
        Assert.Equal(9u, sample.CommandCounter);
        Assert.Equal(123ul, sample.PacketTimestamp);
        Assert.Equal(456789, sample.StageTimeLeftMicroseconds);
        Assert.Equal("crane", sample.YellowTeamName);
        Assert.True(sample.HasBlueTeamInfo);
        Assert.True(sample.HasYellowTeamInfo);
        Assert.True(sample.HasBlueScore);
        Assert.True(sample.HasYellowScore);
        Assert.Equal(10u, sample.BlueScore);
        Assert.Equal(0u, sample.YellowScore);
    }

    [Fact]
    public async Task RefereeObserverDistinguishesMissingStageTimeFromExplicitZero()
    {
        static async Task<long?> ObserveStageTimeAsync(Referee packet)
        {
            var source = new UdpRefereeCommandSource(new ComposeMatchUdp((_, _) =>
                Task.FromResult(Convert.ToBase64String(packet.ToByteArray()))));
            return (await source.WaitForChangeAsync(null, CancellationToken.None)).StageTimeLeftMicroseconds;
        }

        var omitted = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 1 };
        var explicitZero = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 1, StageTimeLeft = 0 };

        Assert.False(omitted.HasStageTimeLeft);
        Assert.True(explicitZero.HasStageTimeLeft);
        Assert.Null(await ObserveStageTimeAsync(omitted));
        Assert.Equal(0L, await ObserveStageTimeAsync(explicitZero));
    }

    [Fact]
    public async Task StartDiagnosticsSeparatesLocalContinueSendFromControllerAndRefereeEvidence()
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var controllerState = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE",
            TimeSpan.FromMinutes(5), [new("NORMAL_START", "YELLOW", "READY_AUTO", false)],
            "KICKOFF", "YELLOW");
        var control = new RecordingGameControllerControlClient(new DiagnosticControlClient(controllerState), diagnostics);
        var refereeSnapshot = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 12, "crane",
            Referee.Types.Stage.NormalFirstHalfPre, 3456, 0, 0, Referee.Types.Command.NormalStart,
            StageTimeLeftMicroseconds: 300_000_000);
        var activeSnapshot = refereeSnapshot with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 13,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp = 4567,
            StageTimeLeftMicroseconds = 299_000_000,
        };
        var referee = new Duck.Testing.AppHost.RecordingRefereeCommandSource(
            new DiagnosticRefereeSource(refereeSnapshot, activeSnapshot), diagnostics);

        Assert.Equal(refereeSnapshot, await referee.WaitForChangeAsync(null, CancellationToken.None));
        Assert.Equal(controllerState, await control.ReadContinuationStateAsync(CancellationToken.None));
        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        Assert.Equal(activeSnapshot, await referee.WaitForChangeAsync(12, CancellationToken.None));
        await control.ReadContinuationStateAsync(CancellationToken.None);

        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Equal("NormalStart", action.Action);
        Assert.Equal("send_completed_locally", action.LocalSendOutcome);
        Assert.Equal("acknowledgement_not_provided_by_control_send", action.Acknowledgement);
        Assert.Equal("READY_AUTO", action.LatestControllerStateBeforeSend!.State!.ContinueActions[0].State);
        Assert.Equal(12u, action.LatestRefereeBeforeSend!.Snapshot.CommandCounter);
        Assert.Equal(300_000_000, action.LatestRefereeBeforeSend.Snapshot.StageTimeLeftMicroseconds);
        Assert.Equal(13u, action.LatestRefereeAfterSend!.Snapshot.CommandCounter);
        Assert.Equal(4567ul, action.LatestRefereeAfterSend.Snapshot.PacketTimestamp);
        Assert.Equal(299_000_000, action.LatestRefereeAfterSend.Snapshot.StageTimeLeftMicroseconds);
        Assert.Equal("NORMAL_FIRST_HALF_PRE", action.LatestControllerStateAfterSend!.State!.Stage);
        Assert.NotNull(action.SendCompletedAtUtc);
        Assert.True(action.SendCompletedAtUtc >= action.SendStartedAtUtc);
        diagnostics.Freeze();
        await control.SendContinueActionAsync(GameControllerContinueAction.NextCommand, CancellationToken.None);
        Assert.Single(diagnostics.Snapshot());
    }

    [Fact]
    public async Task StartDiagnosticsMarksCanceledContinueSendOutcomeUnknown()
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var control = new RecordingGameControllerControlClient(new DiagnosticControlClient(null, cancelSend: true), diagnostics);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            control.SendContinueActionAsync(GameControllerContinueAction.NextCommand, CancellationToken.None));

        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Equal("send_canceled_outcome_unknown", action.LocalSendOutcome);
        Assert.Null(action.SendCompletedAtUtc);
        Assert.Equal("OperationCanceledException", action.ErrorType);
        Assert.Equal("acknowledgement_not_provided_by_control_send", action.Acknowledgement);
    }

    [Fact]
    public void SetupAndPostSetupVisionEvidenceUsesFreshRuntimeDecodeWithoutClaimingRemoteReceipt()
    {
        var datagram = SimulatorKickoffFixture.CreateOwnHalfSetupCommand(false);
        var setup = WindowsDevelopmentMatch.CreateSimulatorSetupEvidence("run-128", new(
            Referee.Types.Command.Stop, 10, "crane", Referee.Types.Stage.NormalFirstHalfPre,
            456, 0, 0, Referee.Types.Command.PrepareKickoffYellow, StageTimeLeftMicroseconds: 300_000_000),
            datagram, DateTimeOffset.Parse("2026-11-26T00:00:00Z"), DateTimeOffset.Parse("2026-11-26T00:00:01Z"),
            "send_completed_locally", null);
        Assert.Equal(datagram.Length, setup.DatagramLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(datagram)).ToLowerInvariant(), setup.DatagramSha256);
        Assert.Equal("acknowledgement_not_provided_by_udp_send", setup.Acknowledgement);
        Assert.DoesNotContain(Convert.ToBase64String(datagram), JsonSerializer.Serialize(setup), StringComparison.Ordinal);

        var previous = Health(3, 2);
        var receivedAt = DateTimeOffset.Parse("2026-11-26T00:00:02Z");
        var setupCompletedAt = DateTimeOffset.Parse("2026-11-26T00:00:01Z");
        var current = Health(4, 3) with
        {
            Diagnostics = Health(4, 3).Diagnostics with { LastReceivedAt = receivedAt },
        };
        Assert.True(WindowsDevelopmentMatch.IsFreshVisionDecode(current, previous));
        var vision = WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.Parse("2026-11-26T00:00:01Z"), current, previous, setupCompletedAt);
        Assert.Equal("vision_decode_observed", vision.Outcome);
        Assert.Equal("received_after_setup_send_completed", vision.SetupTimingStatus);
        Assert.Equal(setupCompletedAt, vision.SimulatorSetupSendCompletedAtUtc);
        Assert.Equal(3, vision.BaselineDecodedCount);
        Assert.Equal(4, vision.ObservedDecodedCount);
        Assert.Equal(receivedAt, vision.LastReceivedAtUtc);
        Assert.Equal("127.0.0.1:12345", vision.RemoteEndpoint);
        Assert.False(WindowsDevelopmentMatch.IsFreshVisionDecode(previous, previous));
        var earlierReceive = current with
        {
            Diagnostics = current.Diagnostics with { LastReceivedAt = setupCompletedAt.AddTicks(-1) },
        };
        Assert.Equal("received_before_or_at_setup_send_completed", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, earlierReceive, previous, setupCompletedAt).SetupTimingStatus);
        Assert.Equal("unconfirmed_timing", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, current, previous, null).SetupTimingStatus);
        var noReceiveTime = current with { Diagnostics = current.Diagnostics with { LastReceivedAt = null } };
        Assert.Equal("unconfirmed_timing", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, noReceiveTime, previous, setupCompletedAt).SetupTimingStatus);
        var timeout = WindowsDevelopmentMatch.CreatePostSetupVisionFailure(DateTimeOffset.UtcNow, previous,
            setupCompletedAt, "observation_timeout_or_canceled", "OperationCanceledException");
        Assert.Equal("observation_timeout_or_canceled", timeout.Outcome);
        Assert.Equal(3, timeout.BaselineDecodedCount);
        Assert.Null(timeout.ObservedDecodedCount);
        Assert.Equal("OperationCanceledException", timeout.ErrorType);
    }

    [Fact]
    public async Task SimulatorControlUsesTheOwnedTransferExecutableAndPreservesTheDatagram()
    {
        var packet = SimulatorKickoffFixture.CreateOwnHalfSetupCommand(false);
        var udp = new ComposeMatchUdp((_, arguments) =>
        {
            Assert.Equal(new[]
            {
                "exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                "--send-simulator-control", Convert.ToBase64String(packet),
            }, arguments);
            return Task.FromResult(string.Empty);
        });
        await udp.SendSimulatorControlAsync(packet, CancellationToken.None);
    }

    [Fact]
    public void WindowsFixtureReusesShortMatchButSetsTheCurrentTeamAndKickoffTimeout()
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-match-");
        var fixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        try
        {
            var mounts = WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, fixtureRoot, "crane");
            Assert.Equal(3, mounts.Count);
            Assert.All(mounts, mount => Assert.StartsWith(output.FullName, mount.Source, StringComparison.Ordinal));
            var configuration = File.ReadAllText(Path.Combine(output.FullName, "ssl-game-controller.yaml"));
            Assert.Contains("half-duration: 45s", configuration, StringComparison.Ordinal);
            Assert.Contains("prepare-timeout: 3s", configuration, StringComparison.Ordinal);
            using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(output.FullName, "state-store.json.stream")));
            Assert.Equal("crane", state.RootElement.GetProperty("state").GetProperty("teamState").GetProperty("YELLOW")
                .GetProperty("name").GetString());
            Assert.Equal("NORMAL_FIRST_HALF_PRE", state.RootElement.GetProperty("state").GetProperty("stage").GetString());
        }
        finally
        {
            output.Delete(recursive: true);
        }
    }

    private static RefereeLifecycleObservation Sample(ulong packet, int seconds, string phase = "Running",
        string stage = "NORMAL_FIRST_HALF") =>
        new((long)packet,
            new(Referee.Types.Command.NormalStart, 5, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: packet),
            "NormalStart", phase, stage, TimeSpan.FromSeconds(seconds));

    private static RuntimeVisionHealthResponse Health(long decoded, long sent, int ageSeconds = 1) =>
        new(decoded, false,
            new(null, "vision", 1, "", null, null, "127.0.0.1:12345", decoded, 0,
                DateTimeOffset.UtcNow, TimeSpan.FromSeconds(ageSeconds), DiagnosticDecodeStatus.Succeeded, false, "Unattributed"),
            []) { TrackerOutput = new("sim", sent, 0, (uint)sent, 1, 1, DateTimeOffset.UtcNow) };

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        internal List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add(formatter(state, exception));
    }

    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => throw new InvalidOperationException("synthetic logger failure");
    }

    private sealed class DiagnosticControlClient(GameControllerContinuationState? state, bool cancelSend = false)
        : IGameControllerControlClient
    {
        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(state);

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
            cancelSend ? Task.FromException(new OperationCanceledException()) : Task.CompletedTask;
    }

    private sealed class DiagnosticRefereeSource(params RefereeCommandSnapshot[] snapshots) : IRefereeCommandSource
    {
        private int index;

        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(uint? previousCommandCounter,
            CancellationToken cancellationToken) => ValueTask.FromResult(snapshots[Math.Min(index++, snapshots.Length - 1)]);
    }

    [Theory]
    [InlineData(0, "engine-id", true)]
    [InlineData(0, "substitute", false)]
    [InlineData(0, "", false)]
    [InlineData(1, "engine-id", false)]
    public async Task VerificationCleanupChecksActualEngineBeforeDown(int code, string id, bool shouldDown)
    {
        const string run = "verification-run";
        var stack = new ComposeSimulationStack(ComposeSimulationStackRegistration.RunProjectName(run, run),
            "fixture.compose.yaml", "docker", "desktop-linux", stackId: run, runId: run)
            { VerificationCleanupEngineId = "engine-id" };
        var runner = new CleanupBoundaryRunner(new(code, id, ""));
        var refusals = 0;
        if (shouldDown)
            await ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None, () => refusals++);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None, () => refusals++));
        Assert.Equal(new[] { "--context", "desktop-linux", "info", "--format", "{{.ID}}" }, runner.Calls[0]);
        Assert.Equal(shouldDown ? 1 : 0, runner.Calls.Count(args => args.Contains("down")));
        Assert.Equal(shouldDown ? 0 : 1, refusals);
        Assert.Equal(Launcher.VerificationEngineRefusedExitCode, AppHostTerminationState.VerificationEngineRefusedExitCode);
    }

    [Theory]
    [InlineData("owned", true)]
    [InlineData("other-run", false)]
    [InlineData("missing-labels", false)]
    [InlineData("inspect-error", false)]
    [InlineData("network-foreign", false)]
    public async Task VerificationCleanupRefusesUnownedComposeResources(string scenario, bool shouldDown)
    {
        const string run = "verification-run";
        var stack = new ComposeSimulationStack(ComposeSimulationStackRegistration.RunProjectName(run, run),
            "fixture.compose.yaml", "docker", "desktop-linux", stackId: run, runId: run)
            { VerificationCleanupEngineId = "engine-id" };
        var builder = Aspire.Hosting.DistributedApplication.CreateBuilder();
        _ = stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName, "cm4:locked", isOwner: true);
        var runner = new CleanupBoundaryRunner(new(0, "engine-id", ""), args =>
        {
            if (args[2] == "ps")
            {
                Assert.Contains("--all", args);
                return new(0, "running-id\nstopped-id", "");
            }
            if (args[2] == "container")
            {
                var stopped = args[^1] == "stopped-id";
                if (stopped && scenario == "inspect-error") return new(1, "", "missing");
                return new(0, stopped && scenario == "missing-labels" ? "null" :
                    JsonSerializer.Serialize(Labels(stopped && scenario == "other-run" ? "other" : run)), "");
            }
            if (args[2] == "network" && args[3] == "ls") return new(0, "network-id", "");
            if (args[2] == "network") return new(0, JsonSerializer.Serialize(new
            {
                Name = stack.NetworkName,
                Labels = Labels(run),
                Containers = new Dictionary<string, object> { [scenario == "network-foreign" ? "foreign" : "running-id"] = new { } },
            }), "");
            return new(0, "", "");
        });
        if (shouldDown)
            await ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, ["--rmi", "local"], CancellationToken.None);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None));
        var changes = runner.Calls.Where(args => args.Contains("down")).ToArray();
        Assert.Equal(shouldDown ? 1 : 0, changes.Length);
        if (shouldDown)
        {
            Assert.DoesNotContain("--rmi", changes[0]);
            Assert.DoesNotContain("--volumes", changes[0]);
            Assert.Contains("--remove-orphans=false", changes[0]);
            Assert.DoesNotContain("--remove-orphans", changes[0]);
        }

        Dictionary<string, string> Labels(string ownerRun) => new()
        {
            ["duck.aspire.run"] = ownerRun, ["duck.aspire.stack"] = run, ["duck.aspire.owner"] = "duck-apphost",
            ["com.docker.compose.project"] = stack.ProjectName, ["com.docker.compose.service"] = ComposeSimulationStack.OwnerServiceName,
            ["duck.aspire.resource"] = "compose-cm4-sim", ["com.docker.compose.network"] = "duck-simulation",
        };
    }

    [Fact]
    public async Task StandardCleanupRetainsOrphanRemoval()
    {
        var stack = new ComposeSimulationStack("standard", "fixture.compose.yaml", "docker");
        var runner = new CleanupBoundaryRunner(new(0, "", ""));
        await ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None);
        var args = Assert.Single(runner.Calls);
        Assert.Contains("--remove-orphans", args);
        Assert.DoesNotContain("--remove-orphans=false", args);
    }

    private sealed class CleanupBoundaryRunner(ComposeCommandResult info, Func<string[], ComposeCommandResult>? read = null) : IComposeCommandRunner
    {
        public List<string[]> Calls { get; } = [];

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            Calls.Add(arguments.ToArray());
            return Task.FromResult(arguments.Contains("info") ? info : read?.Invoke(arguments.ToArray()) ?? new ComposeCommandResult(0, "", ""));
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerificationReadsManualModeAgainAfterProductValidation(bool changesToAutomatic)
    {
        var inner = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var automatic = false;
        var reads = 0;
        var control = new WindowsScoreVerificationControl(inner, _ => Task.FromResult(!automatic), _ =>
        {
            reads++;
            return Task.FromResult<bool?>(automatic);
        });
        var sent = await control.SendContinueActionAsync(GameControllerContinueAction.EndGame, _ =>
        {
            automatic = changesToAutomatic;
            return Task.FromResult(true);
        }, CancellationToken.None);
        Assert.Equal(1, reads);
        Assert.Equal(!changesToAutomatic, sent);
        Assert.Equal(changesToAutomatic ? 0 : 1, inner.Actions.Count);
    }

    [Fact]
    public void ScoreOnlyResultMarksPostGameTransportUnverified()
    {
        var result = new { status = "passed", finalTransport = (object?)null };
        using var score = JsonDocument.Parse(WindowsDevelopmentMatch.SerializeMatchResult(result, true, 9750000));
        Assert.Equal("score_only", score.RootElement.GetProperty("verificationScope").GetString());
        Assert.Equal("not_verified", score.RootElement.GetProperty("postGameTransport").GetString());
        Assert.True(score.RootElement.GetProperty("cleanupEvidenceRequired").GetBoolean());
        Assert.Equal(9750000UL, score.RootElement.GetProperty("scoreVerificationBaselinePacketTimestamp").GetUInt64());
        Assert.False(score.RootElement.TryGetProperty("finalTransport", out _));
        using var standard = JsonDocument.Parse(WindowsDevelopmentMatch.SerializeMatchResult(result, false));
        Assert.True(standard.RootElement.TryGetProperty("finalTransport", out _));
        Assert.False(standard.RootElement.TryGetProperty("verificationScope", out _));
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("older")]
    [InlineData("stale")]
    [InlineData("missing")]
    [InlineData("not-post-game")]
    [InlineData("wrong-cause")]
    [InlineData("zero-sends")]
    [InlineData("two-sends")]
    [InlineData("unknown-send")]
    public void ScoreOnlyRequiresNewPostGameAndExactlyOneKnownSend(string scenario)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(10);
        var before = NormalSecondHalfStop(9_750_000, 10, 8, 400_000);
        ulong? stamp = scenario switch
        {
            "older" => before.PacketTimestamp,
            "stale" => 8_000_000UL,
            "missing" => null,
            _ => 9_900_000UL,
        };
        if (scenario == "stale")
            before = before with { PacketTimestamp = 7_900_000 };
        var last = before with { Stage = scenario == "not-post-game" ? before.Stage : Referee.Types.Stage.PostGame,
            PacketTimestamp = stamp };
        var termination = new RefereeMatchTerminationResult(RefereeMatchTerminationKind.PostGame, last,
            scenario == "wrong-cause" ? RefereeMatchTerminationCause.ClockExpiry : RefereeMatchTerminationCause.ScoreDifference);
        var send = new WindowsMatchControlActionEvidence("EndGame", now, now, "send_completed_locally", "", null, null, null);
        WindowsMatchControlActionEvidence[] actions = scenario switch
        {
            "zero-sends" => [],
            "two-sends" => [send, send],
            "unknown-send" => [send, send with { LocalSendOutcome = "send_failed_outcome_unknown" }],
            _ => [send],
        };
        if (scenario == "fresh")
            WindowsScoreVerification.RequireTermination(before, termination, actions, now);
        else
            Assert.Throws<InvalidDataException>(() => WindowsScoreVerification.RequireTermination(before, termination, actions, now));
    }

    private sealed class ImageInspectionRunner(
        string simulatorReference, string simulatorDefaultId, string simulatorPlatformId) : IComposeCommandRunner
    {
        internal List<string[]> Calls { get; } = [];

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            var call = arguments.ToArray();
            Calls.Add(call);
            if (call.Contains("info", StringComparer.Ordinal))
                return Task.FromResult(new ComposeCommandResult(0, "engine-id|linux|x86_64|29.9.1|Docker Desktop", ""));

            var reference = call[^1];
            var platformInspection = call.Contains("--platform", StringComparer.Ordinal);
            var imageId = reference == simulatorReference
                ? platformInspection ? simulatorPlatformId : simulatorDefaultId
                : $"sha256:{new string('d', 64)}";
            var repository = reference.Split('@', 2)[0];
            var colon = repository.LastIndexOf(':');
            var slash = repository.LastIndexOf('/');
            if (colon > slash)
                repository = repository[..colon];
            var response = JsonSerializer.Serialize(new
            {
                Id = imageId,
                RepoDigests = new[] { $"{repository}@sha256:{new string('e', 64)}" },
                Os = "linux",
                Architecture = "amd64",
                Descriptor = new { digest = $"sha256:{new string('f', 64)}" },
            });
            return Task.FromResult(new ComposeCommandResult(0, response, ""));
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }
}
