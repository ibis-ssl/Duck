using Duck.Testing.RefereeDriver;
using Duck.Testing.RefereeDriver.Hosting;

namespace Tracker.Tests;

public sealed class SimulatorBallPlacementFixtureTests
{
    [Theory]
    [InlineData("adjacent_stop", true)]
    [InlineData("halt_api_already_stop", true)]
    [InlineData("halt_api_already_ready", true)]
    [InlineData("wrong_team", false)]
    [InlineData("changed_stage", false)]
    [InlineData("corrected_score", false)]
    [InlineData("counter_gap", false)]
    [InlineData("old_packet", false)]
    [InlineData("intervening_direct", false)]
    [InlineData("natural_ready", false)]
    [InlineData("post_game", false)]
    public async Task WindowsWaitsForScoredHaltToAdjacentStop(string scenario, bool expectedSend)
    {
        var sender = new RecordingSimulatorControlClient();
        var halt = ScoreSnapshot() with { Command = Referee.Types.Command.Halt, CommandCounter = 10,
            PacketTimestamp = 100, BlueScore = 0, YellowScore = 1, NextCommand = Referee.Types.Command.PrepareKickoffBlue };
        var stop = halt with { Command = Referee.Types.Command.Stop, CommandCounter = 11, PacketTimestamp = 110 };
        var stopApi = CurrentApiSnapshot() with { BlueScore = 0, YellowScore = 1, NextCommandForTeam = "BLUE" };
        var haltApi = stopApi with { Command = GameControllerCommandKind.Halt, Phase = GameControllerMatchPhase.Halt };
        var blocked = BlockedKickoff() with { BlueScore = 0, YellowScore = 1, NextCommandForTeam = "BLUE",
            ContinueActions = [new("NEXT_COMMAND", "BLUE", "BLOCKED", true, ["Ball is away from placement pos"])] };
        var haltState = blocked with { Command = "Halt", Phase = "Halt" };
        var ready = blocked with { ContinueActions = [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false, [])] };
        var initialState = scenario == "halt_api_already_stop" ? blocked :
            scenario == "halt_api_already_ready" ? ready : haltState;
        var initialApi = scenario is "halt_api_already_stop" or "halt_api_already_ready" ? stopApi : haltApi;
        var fixture = WindowsFixture(new SequenceControlClient(initialState, scenario == "natural_ready" ? ready : blocked), sender);
        await fixture.ObserveAsync(new(1, halt, initialApi.Command.ToString(), initialApi.Phase.ToString(), "NORMAL_FIRST_HALF", null, initialApi), default);
        Assert.Empty(sender.Placements);
        Assert.Equal("not_sent", Assert.Single(fixture.Events).Status);
        if (scenario == "wrong_team") stop = stop with { NextCommand = Referee.Types.Command.PrepareKickoffYellow };
        if (scenario == "changed_stage") stop = stop with { Stage = Referee.Types.Stage.NormalSecondHalf };
        if (scenario == "corrected_score") stop = stop with { YellowScore = 0 };
        if (scenario == "counter_gap") stop = stop with { CommandCounter = 12 };
        if (scenario == "old_packet") stop = stop with { PacketTimestamp = 100 };
        if (scenario == "post_game") stop = stop with { Stage = Referee.Types.Stage.PostGame };
        if (scenario == "intervening_direct")
            await fixture.ObserveAsync(new(2, halt with { Command = Referee.Types.Command.DirectFreeBlue,
                CommandCounter = 11, PacketTimestamp = 105 }, "Direct", "FreeKick", "NORMAL_FIRST_HALF", null,
                stopApi with { Command = GameControllerCommandKind.Direct, Phase = GameControllerMatchPhase.FreeKick }), default);
        await fixture.ObserveAsync(new(3, stop, "Stop", "Stop", "NORMAL_FIRST_HALF", null, stopApi), default);
        Assert.Equal(expectedSend ? 1 : 0, sender.SendCalls);
        if (expectedSend)
        {
            Assert.Equal((0f, 0f), Assert.Single(sender.Placements));
            Assert.Equal((uint)11, fixture.Events.Last().CommandCounter);
            await fixture.ObserveAsync(new(4, stop with { PacketTimestamp = 120 }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, stopApi), default);
            Assert.Single(sender.Placements);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsPromotedStopStillRequiresFreshMatchingContextBeforeDispatch(bool progress)
    {
        var sender = new RecordingSimulatorControlClient();
        var halt = ScoreSnapshot() with { Command = Referee.Types.Command.Halt, CommandCounter = 10, PacketTimestamp = 100 };
        var stop = halt with { Command = Referee.Types.Command.Stop, CommandCounter = 11, PacketTimestamp = 110 };
        var stopApi = CurrentApiSnapshot();
        var haltApi = stopApi with { Command = GameControllerCommandKind.Halt, Phase = GameControllerMatchPhase.Halt };
        var haltState = BlockedKickoff() with { Command = "Halt", Phase = "Halt" };
        var calls = 0;
        var fixture = new BallPlacementFixtureCore(
            new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(haltState, BlockedKickoff(), BlockedKickoff())),
            _ => Task.FromResult(true), _ => Task.FromResult(true), sender.SendBallToPositionAsync,
            (_, _) => Task.CompletedTask, new string('a', 64), "run-a",
            new(Referee.Types.Command.NormalStart, 9, Stage: Referee.Types.Stage.NormalFirstHalf),
            BallPlacementModes.WindowsDefault, false, (sequence, _) =>
            {
                calls++;
                var refreshed = stop with { PacketTimestamp = 120 };
                if (progress) refreshed = refreshed with { Command = Referee.Types.Command.PrepareKickoffYellow, CommandCounter = 12 };
                return Task.FromResult(new RefereeLifecycleObservation(sequence + 1, refreshed,
                    "Stop", "Stop", "NORMAL_FIRST_HALF", null, stopApi));
            });
        await fixture.ObserveAsync(new(1, halt, "Halt", "Halt", "NORMAL_FIRST_HALF", null, haltApi), default);
        Assert.Empty(sender.Placements);
        await fixture.ObserveAsync(new(2, stop, "Stop", "Stop", "NORMAL_FIRST_HALF", null, stopApi), default);
        Assert.Equal(1, calls);
        Assert.Equal(progress ? 0 : 1, sender.SendCalls);
        Assert.Equal(progress ? "stale_before_send" : "sent_unconfirmed", fixture.Events.Last().Status);
    }

    [Fact]
    public async Task WindowsConsumesNaturalGoalAndHandlesLaterOppositeGoalWithoutHalfTimeTeleport()
    {
        var sender = new RecordingSimulatorControlClient();
        var blueGoal = ScoreSnapshot();
        var blueApi = CurrentApiSnapshot();
        var yellowGoal = blueGoal with { CommandCounter = 21, PacketTimestamp = 210,
            YellowScore = 1, NextCommand = Referee.Types.Command.PrepareKickoffBlue };
        var yellowApi = blueApi with { YellowScore = 1, NextCommandForTeam = "BLUE" };
        var yellowBlocked = BlockedKickoff() with { YellowScore = 1, NextCommandForTeam = "BLUE",
            ContinueActions = [new("NEXT_COMMAND", "BLUE", "BLOCKED", true, ["Ball is away from placement pos"])] };
        var fixture = WindowsFixture(new SequenceControlClient(ReadyKickoff(), yellowBlocked), sender);
        await fixture.ObserveAsync(new(10, blueGoal, "Stop", "Stop", "NORMAL_FIRST_HALF", null, blueApi), default);
        await fixture.ObserveAsync(new(11, yellowGoal, "Stop", "Stop", "NORMAL_FIRST_HALF", null, yellowApi), default);
        Assert.Equal(1, sender.SendCalls);
        Assert.Equal(1u, fixture.Events.Last().YellowScore);

        sender = new();
        fixture = WindowsFixture(new SequenceControlClient(ReadyKickoff(), BlockedBlueSecondHalfKickoff()), sender);
        await fixture.ObserveAsync(new(10, blueGoal, "Stop", "Stop", "NORMAL_FIRST_HALF", null, blueApi), default);
        var half = blueGoal with { Stage = Referee.Types.Stage.NormalSecondHalfPre, CommandCounter = 30,
            PacketTimestamp = 300, NextCommand = Referee.Types.Command.PrepareKickoffBlue };
        await fixture.ObserveAsync(new(11, half, "Stop", "Stop", "NORMAL_SECOND_HALF_PRE", null, BlueSecondHalfKickoffApi()), default);
        Assert.Equal(0, sender.SendCalls);
    }

    [Fact]
    public async Task WindowsClosesUnconfirmedGoalBeforeIndependentOfficialPlacementAtSameScoreAndHalf()
    {
        var sender = new RecordingSimulatorControlClient();
        var state = new GameControllerContinuationState("BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, [], "DIRECT", "BLUE", 1, 0, 2.5f, -1.25f);
        var fixture = WindowsFixture(new SequenceControlClient(BlockedKickoff(), state), sender, official: true);
        await fixture.ObserveAsync(new(1, ScoreSnapshot(), "Stop", "Stop", "NORMAL_FIRST_HALF", null, CurrentApiSnapshot()), default);
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 20,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 200, BlueScore: 1,
            NextCommand: Referee.Types.Command.DirectFreeBlue, DesignatedPositionX: 2500, DesignatedPositionY: -1250);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF", NextCommand: "DIRECT",
            NextCommandForTeam: "BLUE", BlueScore: 1, YellowScore: 0, PlacementX: 2.5f, PlacementY: -1.25f,
            CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");
        await fixture.ObserveAsync(new(2, udp, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, api), default);
        Assert.Equal(2, sender.SendCalls);
        Assert.Equal("unconfirmed_closed", fixture.Events[0].Status);
        Assert.Equal("official", fixture.Events[1].PlacementKind);
    }

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("advanced", false)]
    [InlineData("ready", false)]
    [InlineData("old_packet", false)]
    [InlineData("post_game", false)]
    public async Task WindowsRechecksCurrentRefereeAndEligibilityAfterPreflight(string scenario, bool send)
    {
        var sender = new RecordingSimulatorControlClient();
        var udp = ScoreSnapshot();
        var api = CurrentApiSnapshot();
        var refreshed = udp with { PacketTimestamp = 120 };
        if (scenario == "advanced") refreshed = refreshed with { CommandCounter = 12, Command = Referee.Types.Command.PrepareKickoffYellow };
        if (scenario == "old_packet") refreshed = refreshed with { PacketTimestamp = udp.PacketTimestamp };
        if (scenario == "post_game") refreshed = refreshed with { Stage = Referee.Types.Stage.PostGame };
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(),
            new SequenceControlClient(BlockedKickoff(), scenario == "ready" ? ReadyKickoff() : BlockedKickoff()));
        var preflight = false;
        var fixture = new BallPlacementFixtureCore(driver, _ => { preflight = true; return Task.FromResult(true); },
            _ => Task.FromResult(true), sender.SendBallToPositionAsync, (_, _) => Task.CompletedTask,
            new string('a', 64), "run-a", new(Referee.Types.Command.NormalStart, 9, Stage: Referee.Types.Stage.NormalFirstHalf),
            BallPlacementModes.WindowsDefault, false,
            (sequence, _) => { Assert.True(preflight); return Task.FromResult(new RefereeLifecycleObservation(
                sequence + 1, refreshed, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api)); });
        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);
        Assert.Equal(send ? 1 : 0, sender.SendCalls);
        Assert.Equal(send ? "sent_unconfirmed" : "stale_before_send", Assert.Single(fixture.Events).Status);
    }

    [Theory]
    [InlineData("initial_post_game")]
    [InlineData("refresh_post_game")]
    [InlineData("refresh_direct")]
    public async Task WindowsOfficialPlacementDoesNotSendAfterGameOrRestart(string scenario)
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, state) = OfficialRequest(10, 100, 2.5f, -1.25f);
        if (scenario == "initial_post_game")
        {
            udp = udp with { Stage = Referee.Types.Stage.PostGame };
            api = api with { Stage = "POST_GAME" };
            state = state with { Stage = "POST_GAME" };
        }
        var latest = udp with { PacketTimestamp = 110 };
        var latestApi = api;
        var latestState = state;
        if (scenario == "refresh_post_game")
        {
            latest = latest with { Stage = Referee.Types.Stage.PostGame };
            latestApi = latestApi with { Stage = "POST_GAME" };
            latestState = latestState with { Stage = "POST_GAME" };
        }
        if (scenario == "refresh_direct")
        {
            latest = latest with { Command = Referee.Types.Command.DirectFreeBlue, CommandCounter = 11 };
            latestApi = latestApi with { Command = GameControllerCommandKind.Direct, Phase = GameControllerMatchPhase.FreeKick,
                CommandForTeam = "BLUE", PhaseForTeam = "BLUE" };
            latestState = latestState with { Command = "Direct", Phase = "FreeKick" };
        }
        var fixture = WindowsOfficialFixture(sender, new SequenceControlClient(state, latestState),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1, latest,
                latestApi.Command.ToString(), latestApi.Phase.ToString(), latestApi.Stage, null, latestApi)));
        await fixture.ObserveAsync(new(1, udp, "BallPlacement", "BallPlacement", api.Stage, null, api), default);
        Assert.Empty(sender.Placements);
    }

    [Fact]
    public async Task WindowsOfficialPlacementReevaluatesSameCounterUpdatedTargetWithoutResending()
    {
        var sender = new RecordingSimulatorControlClient();
        var (oldUdp, oldApi, oldState) = OfficialRequest(10, 100, 2.5f, -1.25f);
        var (newUdp, newApi, newState) = OfficialRequest(10, 110, 1.5f, 2.0f);
        var freshCalls = 0;
        var fixture = WindowsOfficialFixture(sender,
            new SequenceControlClient(oldState, newState, newState, newState),
            (sequence, _) =>
            {
                freshCalls++;
                return Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                    newUdp with { PacketTimestamp = (ulong)(110 + (freshCalls - 1) * 20) },
                    "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, newApi));
            });
        await fixture.ObserveAsync(new(1, oldUdp, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, oldApi), default);
        Assert.Empty(sender.Placements);
        await fixture.ObserveAsync(new(3, newUdp with { PacketTimestamp = 120 }, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, newApi), default);
        Assert.Equal((1.5f, 2.0f), Assert.Single(sender.Placements));
        await fixture.ObserveAsync(new(5, newUdp with { PacketTimestamp = 140 }, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, newApi), default);
        var (thirdUdp, thirdApi, _) = OfficialRequest(10, 150, 3.0f, 0.5f);
        await fixture.ObserveAsync(new(6, thirdUdp, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, thirdApi), default);
        Assert.Single(sender.Placements);
        Assert.Equal(2, freshCalls);
    }

    [Fact]
    public async Task WindowsOfficialPlacementDoesNotRequireGoalDistanceBlockerWhileCommandIsActive()
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, state) = OfficialRequest(10, 100, 2.5f, -1.25f);
        var fixture = WindowsOfficialFixture(sender, new SequenceControlClient(state, state),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                udp with { PacketTimestamp = 110 }, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, api)));
        await fixture.ObserveAsync(new(1, udp, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, api), default);
        Assert.Equal((2.5f, -1.25f), Assert.Single(sender.Placements));
    }

    [Fact]
    public async Task WindowsPenaltyPlacementUsesTwoFreshObservationsAndSendsOnlyOnce()
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var ready = blocked with
        {
            ContinueActions = [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false, [])],
        };
        var freshCalls = 0;
        var fixture = WindowsPenaltyFixture(sender,
            new SequenceControlClient(blocked, blocked, blocked, ready),
            (sequence, _) =>
            {
                freshCalls++;
                return Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                    udp with { PacketTimestamp = 130 }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api));
            });

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);
        Assert.Equal(1, sender.SendCalls);
        Assert.Equal((-3.5f, 0f), Assert.Single(sender.Placements));
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);
        Assert.Equal("penalty", Assert.Single(fixture.Events).PlacementKind);

        await fixture.ObserveAsync(new(5, udp with { PacketTimestamp = 140 }, "Stop", "Stop",
            "NORMAL_FIRST_HALF", null, api), default);
        Assert.Equal(2, freshCalls);
        Assert.Single(sender.Placements);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
    }

    [Theory]
    [InlineData("team")]
    [InlineData("position")]
    [InlineData("distance")]
    [InlineData("additional_blocker")]
    public async Task WindowsPenaltyPlacementDoesNotSendWhenFreshPreflightChanges(string change)
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var (freshUdp, freshApi, freshState) = change switch
        {
            "team" => PenaltyRequest(12, 130, "YELLOW", -3.5f, 0),
            "position" => PenaltyRequest(12, 130, "BLUE", -2.0f, 0),
            "distance" => (udp with { PacketTimestamp = 130 }, api,
                blocked with { ContinueActions = [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false, [])] }),
            "additional_blocker" => (udp with { PacketTimestamp = 130 }, api,
                WithPenaltyIssues(blocked, ["Ball is 6.84 m (>1.00 m) away from placement pos", "Robots too close to ball: 3 YELLOW"])),
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        var fixture = WindowsPenaltyFixture(sender, new SequenceControlClient(blocked, freshState),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1, freshUdp,
                "Stop", "Stop", "NORMAL_FIRST_HALF", null, freshApi)));

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Empty(sender.Placements);
        Assert.Equal("stale_before_send", Assert.Single(fixture.Events).Status);
    }

    [Theory]
    [InlineData("distance_changed", true)]
    [InlineData("added_blocker", false)]
    [InlineData("replaced_blocker", false)]
    public async Task WindowsPenaltyPlacementComparesFreshContinuationIssueKinds(string change, bool send)
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var distance = "Ball is 7.10 m (>1.00 m) away from placement pos";
        var initialIssues = change == "replaced_blocker"
            ? new[] { distance, "Ball is outside of field: x: -1.28 m, y: -3.28 m" }
            : [distance];
        var freshIssues = change switch
        {
            "distance_changed" => new[] { "Ball is 6.84 m (>1.00 m) away from placement pos" },
            "added_blocker" => new[] { "Ball is 6.84 m (>1.00 m) away from placement pos", "Ball is outside of field: x: -1.20 m, y: -3.10 m" },
            "replaced_blocker" => new[] { "Ball is 6.84 m (>1.00 m) away from placement pos", "Ball is inside the defense area" },
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        var initialState = WithPenaltyIssues(blocked, initialIssues);
        var freshState = WithPenaltyIssues(blocked, freshIssues);
        var fixture = WindowsPenaltyFixture(sender, new SequenceControlClient(initialState, freshState),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                udp with { PacketTimestamp = 130 }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api)));

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Equal(send ? 1 : 0, sender.SendCalls);
        Assert.Equal(send ? "sent_unconfirmed" : "stale_before_send", Assert.Single(fixture.Events).Status);
    }

    [Fact]
    public async Task WindowsPenaltyPlacementPreservesRobotIdsWhenComparingFreshIssues()
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var initialState = WithPenaltyIssues(blocked,
            ["Ball is 7.10 m (>1.00 m) away from placement pos", "Robots too close to ball: 2 BLUE"]);
        var freshState = WithPenaltyIssues(blocked,
            ["Ball is 6.84 m (>1.00 m) away from placement pos", "Robots too close to ball: 3 BLUE"]);
        var fixture = WindowsPenaltyFixture(sender, new SequenceControlClient(initialState, freshState),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                udp with { PacketTimestamp = 130 }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api)));

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Empty(sender.Placements);
        Assert.Equal("stale_before_send", Assert.Single(fixture.Events).Status);
    }

    [Theory]
    [InlineData("near", false)]
    [InlineData("equal", false)]
    [InlineData("far", true)]
    [InlineData("different_uuid", false)]
    [InlineData("old_frame", false)]
    [InlineData("stale", false)]
    [InlineData("missing", false)]
    [InlineData("missing_ball", false)]
    [InlineData("old_data_timestamp", false)]
    [InlineData("missing_visibility", false)]
    [InlineData("zero_visibility", false)]
    [InlineData("nonfinite_visibility", false)]
    public async Task WindowsPenaltyRequiresFreshSelectedTrackerBallBeyondConfiguredDistance(string sampleKind, bool send)
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        PenaltyPlacementTrackerBallSample? sample = sampleKind switch
        {
            "near" => TestPenaltyTrackerBall() with { X = -3.4f },
            "equal" => TestPenaltyTrackerBall() with { X = -2.5f },
            "far" => TestPenaltyTrackerBall(),
            "different_uuid" => TestPenaltyTrackerBall() with { Uuid = "other" },
            "old_frame" => TestPenaltyTrackerBall() with { FrameNumber = 100, TimestampSeconds = InitialTrackerTimestampSeconds },
            "old_data_timestamp" => TestPenaltyTrackerBall() with
                { TimestampSeconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d - 719 },
            "missing_visibility" => TestPenaltyTrackerBall() with { Visibility = null },
            "zero_visibility" => TestPenaltyTrackerBall() with { Visibility = 0 },
            "nonfinite_visibility" => TestPenaltyTrackerBall() with { Visibility = float.NaN },
            "stale" => TestPenaltyTrackerBall() with { ReceivedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3) },
            "missing" => null,
            "missing_ball" => TestPenaltyTrackerBall() with { X = null },
            _ => throw new ArgumentOutOfRangeException(nameof(sampleKind)),
        };
        var fixture = WindowsPenaltyFixture(sender, new SequenceControlClient(blocked, blocked),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                udp with { PacketTimestamp = 130 }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api)),
            _ => Task.FromResult(sample));

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Equal(send ? 1 : 0, sender.SendCalls);
        Assert.Equal(send ? "sent_unconfirmed" : "stale_before_send", Assert.Single(fixture.Events).Status);
    }

    [Fact]
    public async Task WindowsPenaltyDoesNotSendWhenTrackerSelectionChangesDuringSameStop()
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var changedSelection = blocked with
        {
            SelectedTrackerUuid = "tracker-b",
            SelectedTrackerSourceName = "source-b",
        };
        var fixture = WindowsPenaltyFixture(sender,
            new SequenceControlClient(blocked, blocked, changedSelection),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                udp with { PacketTimestamp = 130 }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api)));

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Empty(sender.Placements);
        Assert.Equal("stale_before_send", Assert.Single(fixture.Events).Status);
    }

    [Theory]
    [InlineData("command_counter")]
    [InlineData("team")]
    [InlineData("position")]
    [InlineData("distance")]
    [InlineData("additional_blocker")]
    [InlineData("tracker_selection")]
    [InlineData("missing_continuation")]
    public async Task WindowsPenaltyRechecksStopRequestAndDistanceAfterTrackerWait(string change)
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var calls = 0;
        GameControllerContinuationState? changedAction = change switch
        {
            "distance" => blocked with { ContinueActions = [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false, [])] },
            "additional_blocker" => WithPenaltyIssues(blocked, [
                    "Ball is 7.10 m (>1.00 m) away from placement pos",
                    "Robots too close to ball: 3 BLUE",
                ]),
            "tracker_selection" => blocked with { SelectedTrackerUuid = "tracker-b", SelectedTrackerSourceName = "source-b" },
            "missing_continuation" => null,
            _ => blocked,
        };
        var fixture = WindowsPenaltyFixture(sender,
            new SequenceControlClient(blocked, blocked, changedAction),
            (sequence, _) =>
            {
                calls++;
                var changedUdp = change switch
                {
                    "command_counter" when calls > 1 => udp with { CommandCounter = 13, PacketTimestamp = 140 },
                    "team" when calls > 1 => udp with { NextCommand = Referee.Types.Command.DirectFreeYellow, PacketTimestamp = 140 },
                    "position" when calls > 1 => udp with { DesignatedPositionX = -2000, PacketTimestamp = 140 },
                    _ => udp with { PacketTimestamp = calls > 1 ? 140UL : 130UL },
                };
                return Task.FromResult(new RefereeLifecycleObservation(sequence + 1, changedUdp,
                    "Stop", "Stop", "NORMAL_FIRST_HALF", null, api));
            });

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Empty(sender.Placements);
        Assert.Equal("stale_before_send", Assert.Single(fixture.Events).Status);
    }

    [Fact]
    public async Task WindowsPenaltyDoesNotSendWhenNextRefereeCommandArrivesDuringSettledRead()
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var nextUdp = udp with
        {
            Command = Referee.Types.Command.PreparePenaltyBlue,
            CommandCounter = 13,
            PacketTimestamp = 150,
            NextCommand = Referee.Types.Command.NormalStart,
        };
        var nextApi = new GameControllerMatchSnapshot(
            GameControllerCommandKind.Penalty, GameControllerMatchPhase.Penalty, "NORMAL_FIRST_HALF",
            NextCommand: "NORMAL_START", NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -3.5f, PlacementY: 0, CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        var calls = 0;
        var fixture = WindowsPenaltyFixture(sender, new SequenceControlClient(blocked, blocked, blocked),
            (sequence, _) =>
            {
                calls++;
                var isNextCommand = calls > 1;
                return Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                    isNextCommand ? nextUdp : udp with { PacketTimestamp = (ulong)(120 + calls * 10) },
                    isNextCommand ? "Penalty" : "Stop", isNextCommand ? "Penalty" : "Stop",
                    "NORMAL_FIRST_HALF", null, isNextCommand ? nextApi : api));
            });

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Equal(2, calls);
        Assert.Empty(sender.Placements);
        Assert.Equal("stale_before_send", Assert.Single(fixture.Events).Status);
    }

    [Fact]
    public async Task WindowsPenaltyDoesNotSendWhenBoundedFinalObservationFails()
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var finalCalls = 0;
        var fixture = WindowsPenaltyFixture(sender, new SequenceControlClient(blocked, blocked),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                udp with { PacketTimestamp = 130 }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api)),
            finalPenaltyObservation: (_, _) =>
            {
                finalCalls++;
                return Task.FromResult<RefereeLifecycleObservation?>(null);
            });

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Equal(1, finalCalls);
        Assert.Empty(sender.Placements);
        Assert.Equal("stale_before_send", Assert.Single(fixture.Events).Status);
        Assert.Contains("one-shot final", Assert.Single(fixture.Events).Reason);
    }

    [Fact]
    public async Task WindowsPenaltyReplacementRequiresFreshNewEpisodeAndDoesNotResendNotifications()
    {
        var sender = new RecordingSimulatorControlClient();
        var (oldUdp, oldApi, oldState) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var canceledUdp = oldUdp with
        {
            CommandCounter = 13,
            PacketTimestamp = 140,
            NextCommand = Referee.Types.Command.PrepareKickoffBlue,
            DesignatedPositionX = 0,
            DesignatedPositionY = 0,
        };
        var canceledApi = oldApi with
        {
            NextCommand = "KICKOFF",
            NextCommandForTeam = "BLUE",
            PlacementX = 0,
            PlacementY = 0,
        };
        var (newUdp, newApi, newState) = PenaltyRequest(14, 150, "YELLOW", -2.5f, 0);
        var refreshCalls = 0;
        var fixture = WindowsPenaltyFixture(sender,
            new SequenceControlClient(oldState, oldState, oldState, newState, newState, newState),
            (sequence, _) =>
            {
                refreshCalls++;
                var refreshed = refreshCalls <= 2
                    ? oldUdp with { PacketTimestamp = 125 }
                    : newUdp with { PacketTimestamp = 160 };
                var api = refreshCalls <= 2 ? oldApi : newApi;
                return Task.FromResult(new RefereeLifecycleObservation(sequence + 1, refreshed,
                    "Stop", "Stop", "NORMAL_FIRST_HALF", null, api));
            });

        await fixture.ObserveAsync(new(1, oldUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, oldApi), default);
        Assert.Single(sender.Placements);

        // A replay, then a newer datagram with the same command number, are still the old episode.
        await fixture.ObserveAsync(new(3, oldUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, oldApi), default);
        await fixture.ObserveAsync(new(4, oldUdp with { PacketTimestamp = 130 }, "Stop", "Stop",
            "NORMAL_FIRST_HALF", null, oldApi), default);
        Assert.Single(sender.Placements);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);

        await fixture.ObserveAsync(new(5, canceledUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, canceledApi), default);
        Assert.Single(sender.Placements);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);

        await fixture.ObserveAsync(new(6, newUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, newApi), default);
        Assert.Equal(2, sender.SendCalls);
        Assert.Equal("unconfirmed_closed", fixture.Events[0].Status);
        Assert.Equal("sent_unconfirmed", fixture.Events[1].Status);
        Assert.Equal("penalty", fixture.Events[1].PlacementKind);

        // Re-notifying the new request cannot send it a second time.
        await fixture.ObserveAsync(new(8, newUdp with { PacketTimestamp = 170 }, "Stop", "Stop",
            "NORMAL_FIRST_HALF", null, newApi), default);
        Assert.Equal(2, sender.SendCalls);
        Assert.Equal(4, refreshCalls);
        Assert.Equal("unconfirmed_closed", fixture.Events[0].Status);
        Assert.Equal("sent_unconfirmed", fixture.Events[1].Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsPenaltyProgressionWithSkippedCommandCountersDoesNotConfirm(bool normalStart)
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var progressed = new GameControllerContinuationState(
            normalStart ? "NormalStart" : "Penalty", "Penalty", "NORMAL_FIRST_HALF", null, [],
            "NORMAL_START", "BLUE", 0, 0, -3.5f, 0);
        var fixture = WindowsPenaltyFixture(sender,
            new SequenceControlClient(blocked, blocked, blocked, progressed),
            (sequence, _) => Task.FromResult(new RefereeLifecycleObservation(sequence + 1,
                udp with { PacketTimestamp = 130 }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api)));

        await fixture.ObserveAsync(new(1, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        var progressedUdp = normalStart
            ? new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 15,
                Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 150)
            : new RefereeCommandSnapshot(Referee.Types.Command.PreparePenaltyBlue, 15,
                Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 150,
                NextCommand: Referee.Types.Command.NormalStart);
        var progressedApi = new GameControllerMatchSnapshot(
            normalStart ? GameControllerCommandKind.NormalStart : GameControllerCommandKind.Penalty,
            GameControllerMatchPhase.Penalty, "NORMAL_FIRST_HALF", NextCommand: "NORMAL_START",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -3.5f, PlacementY: 0,
            CommandForTeam: normalStart ? "UNKNOWN" : "BLUE", PhaseForTeam: "BLUE");

        await fixture.ObserveAsync(new(2, progressedUdp, normalStart ? "NormalStart" : "Penalty",
            "Penalty", "NORMAL_FIRST_HALF", null, progressedApi), default);

        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);
    }

    [Fact]
    public async Task WindowsPenaltyReplacesPendingGoalCenterWithFreshYellowPenalty()
    {
        var sender = new RecordingSimulatorControlClient();
        var (udp, api, penaltyState) = PenaltyRequest(12, 120, "YELLOW", -3.5f, 0);
        udp = udp with { BlueScore = 1 };
        api = api with { BlueScore = 1 };
        penaltyState = penaltyState with { BlueScore = 1 };
        var goalUdp = ScoreSnapshot();
        var goalApi = CurrentApiSnapshot();
        var refreshCalls = 0;
        IGameControllerControlClient control = new SequenceControlClient(
            BlockedKickoff(), BlockedKickoff(), penaltyState, penaltyState);
        Task<RefereeLifecycleObservation> Refresh(long sequence)
        {
            refreshCalls++;
            var refreshed = refreshCalls == 1
                ? new RefereeLifecycleObservation(sequence + 1, goalUdp with { PacketTimestamp = 120 },
                    "Stop", "Stop", "NORMAL_FIRST_HALF", null, goalApi)
                : new RefereeLifecycleObservation(sequence + 1, udp with { PacketTimestamp = 140 },
                    "Stop", "Stop", "NORMAL_FIRST_HALF", null, api);
            return Task.FromResult(refreshed);
        }
        var fixture = new BallPlacementFixtureCore(
            new RefereeDriverFixture(new EmptyRefereeSource(), control),
            _ => Task.FromResult(true), _ => Task.FromResult(true), sender.SendBallToPositionAsync,
            (_, _) => Task.CompletedTask, new string('a', 64), "run-a",
            new(Referee.Types.Command.NormalStart, 9, Stage: Referee.Types.Stage.NormalFirstHalf),
            BallPlacementModes.WindowsDefault, false,
            (sequence, _) =>
            {
                return Refresh(sequence);
            },
            freshPenaltyTrackerBall: _ => Task.FromResult<PenaltyPlacementTrackerBallSample?>(TestPenaltyTrackerBall()),
            penaltyPlacementRequiredDistanceMeters: 1,
            initialTrackerFrameNumber: 100,
            initialTrackerTimestampSeconds: 200,
            freshPenaltyBeforeDispatch: async (sequence, token) =>
            {
                var observation = await Refresh(sequence);
                var continuation = await control.ReadSettledContinuationStateAsync(token);
                return observation with { ContinuationState = continuation };
            });

        await fixture.ObserveAsync(new(1, goalUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, goalApi), default);
        Assert.True(sender.Placements.Count == 1,
            string.Join("; ", fixture.Events.Select(item => $"{item.Status}: {item.Reason}")));
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);

        udp = udp with { PacketTimestamp = 130 };
        await fixture.ObserveAsync(new(3, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Equal(2, sender.SendCalls);
        Assert.Equal("unconfirmed_closed", fixture.Events[0].Status);
        Assert.Equal("penalty", fixture.Events[1].PlacementKind);
        Assert.Equal("sent_unconfirmed", fixture.Events[1].Status);
        Assert.Equal(3, refreshCalls);
    }

    [Fact]
    public async Task WindowsPenaltyCommandCounterChangeCannotConfirmCancelledSameTeamTarget()
    {
        var sender = new RecordingSimulatorControlClient();
        var (oldUdp, api, blocked) = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var ready = blocked with { ContinueActions = [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false, [])] };
        var canceledUdp = oldUdp with
        {
            CommandCounter = 13,
            PacketTimestamp = 130,
            NextCommand = Referee.Types.Command.PrepareKickoffBlue,
            DesignatedPositionX = 0,
            DesignatedPositionY = 0,
        };
        var canceledApi = api with { NextCommand = "KICKOFF", PlacementX = 0, PlacementY = 0 };
        var newUdp = oldUdp with { CommandCounter = 14, PacketTimestamp = 150 };
        var refreshCalls = 0;
        var fixture = WindowsPenaltyFixture(sender, new SequenceControlClient(blocked, blocked, blocked, ready),
            (sequence, _) =>
            {
                refreshCalls++;
                var refreshed = sequence >= 4
                    ? newUdp with { PacketTimestamp = 140 + (ulong)refreshCalls * 10 }
                    : oldUdp with { PacketTimestamp = 125 + (ulong)refreshCalls * 5 };
                return Task.FromResult(new RefereeLifecycleObservation(sequence + 1, refreshed,
                    "Stop", "Stop", "NORMAL_FIRST_HALF", null, api));
            });

        await fixture.ObserveAsync(new(1, oldUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);
        Assert.Single(sender.Placements);

        await fixture.ObserveAsync(new(5, canceledUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, canceledApi), default);
        Assert.Equal("sent_unconfirmed", fixture.Events[0].Status);

        await fixture.ObserveAsync(new(6, newUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), default);

        Assert.Single(sender.Placements);
        Assert.Equal("unconfirmed_closed", fixture.Events[0].Status);
        Assert.NotEqual("confirmed", fixture.Events[0].Status);
        Assert.Equal("not_sent", fixture.Events[1].Status);

        await fixture.ObserveAsync(new(7, newUdp with { PacketTimestamp = 170 }, "Stop", "Stop",
            "NORMAL_FIRST_HALF", null, api), default);
        Assert.Single(sender.Placements);
        Assert.Equal("unconfirmed_closed", fixture.Events[0].Status);
    }

    private static GameControllerContinuationState WithPenaltyIssues(
        GameControllerContinuationState state, IReadOnlyList<string> issues) => state with
    {
        ContinueActions = [state.ContinueActions.Single() with
        {
            State = "BLOCKED",
            HasContinuationIssues = true,
            ContinuationIssues = issues,
        }],
    };

    private static (RefereeCommandSnapshot Udp, GameControllerMatchSnapshot Api, GameControllerContinuationState State)
        PenaltyRequest(uint counter, ulong timestamp, string team, float x, float y) =>
        (new(Referee.Types.Command.Stop, counter, Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: timestamp, NextCommand: team == "BLUE"
                ? Referee.Types.Command.PreparePenaltyBlue : Referee.Types.Command.PreparePenaltyYellow,
            DesignatedPositionX: x * 1000, DesignatedPositionY: y * 1000),
        new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "NORMAL_FIRST_HALF",
            NextCommand: "PENALTY", NextCommandForTeam: team, BlueScore: 0, YellowScore: 0,
            PlacementX: x, PlacementY: y),
        new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF", null, [],
            "PENALTY", team, 0, 0, x, y) with
        {
            SelectedTrackerUuid = "ibis",
            SelectedTrackerSourceName = "ibis",
            ContinueActions = [new("NEXT_COMMAND", team, "BLOCKED", true,
                ["Ball is away from placement pos"])],
        });

    private static BallPlacementFixtureCore WindowsPenaltyFixture(RecordingSimulatorControlClient sender,
        IGameControllerControlClient control,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> refresh,
        Func<CancellationToken, Task<PenaltyPlacementTrackerBallSample?>>? trackerSample = null,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation?>>? finalPenaltyObservation = null)
    {
        finalPenaltyObservation ??= async (sequence, token) =>
        {
            var observation = await refresh(sequence, token);
            var continuation = await control.ReadSettledContinuationStateAsync(token);
            return observation with { ContinuationState = continuation };
        };

        return new(new RefereeDriverFixture(new EmptyRefereeSource(), control), _ => Task.FromResult(true),
            _ => Task.FromResult(true), sender.SendBallToPositionAsync, (_, _) => Task.CompletedTask,
            new string('a', 64), "run-a", new(Referee.Types.Command.NormalStart, 9,
                Stage: Referee.Types.Stage.NormalFirstHalf), BallPlacementModes.WindowsDefault, false, refresh,
            trackerSample ?? (_ => Task.FromResult<PenaltyPlacementTrackerBallSample?>(TestPenaltyTrackerBall())),
            penaltyPlacementRequiredDistanceMeters: 1,
            initialTrackerFrameNumber: 100,
            initialTrackerTimestampSeconds: InitialTrackerTimestampSeconds,
            freshPenaltyBeforeDispatch: finalPenaltyObservation);
    }

    private static double InitialTrackerTimestampSeconds => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d - 720d;

    private static PenaltyPlacementTrackerBallSample TestPenaltyTrackerBall() =>
        new("ibis", "ibis", 101, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d,
            0, 0, DateTimeOffset.UtcNow, 1f);

    [Fact]
    public async Task ExistingHostPenaltySequenceMatchesLegacyLinuxCommandCounterBehavior()
    {
        var sender = new RecordingSimulatorControlClient();
        var blue = PenaltyRequest(12, 120, "BLUE", -3.5f, 0);
        var readyBlue = blue.State with
        {
            ContinueActions = [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false, [])],
        };
        var yellow = PenaltyRequest(15, 150, "YELLOW", -3.5f, 0);
        var fixture = new BallPlacementFixtureCore(
            new RefereeDriverFixture(new EmptyRefereeSource(),
                new SequenceControlClient(blue.State, readyBlue, yellow.State)),
            _ => Task.FromResult(true), _ => Task.FromResult(true), sender.SendBallToPositionAsync,
            (_, _) => Task.CompletedTask, new string('a', 64), "run-a",
            new(Referee.Types.Command.NormalStart, 11, Stage: Referee.Types.Stage.NormalFirstHalf),
            BallPlacementModes.ExistingHost, includeOtherFixtures: true);

        await fixture.ObserveAsync(new(20, blue.Udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, blue.Api), default);
        await fixture.ObserveAsync(new(21, blue.Udp with { CommandCounter = 13, PacketTimestamp = 130 },
            "Stop", "Stop", "NORMAL_FIRST_HALF", null, blue.Api), default);
        await fixture.ObserveAsync(new(22, yellow.Udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, yellow.Api), default);

        Assert.Equal([(-3.5f, 0f), (-3.5f, 0f)], sender.Placements);
        Assert.Equal(["confirmed", "sent_unconfirmed"], fixture.Events.Select(item => item.Status));
        Assert.Equal([12u, 15u], fixture.Events.Select(item => item.CommandCounter));
    }

    private static (RefereeCommandSnapshot Udp, GameControllerMatchSnapshot Api, GameControllerContinuationState State)
        OfficialRequest(uint counter, ulong timestamp, float x, float y) =>
        (new(Referee.Types.Command.BallPlacementYellow, counter, Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: timestamp, NextCommand: Referee.Types.Command.DirectFreeBlue,
            DesignatedPositionX: x * 1000, DesignatedPositionY: y * 1000),
        new(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF",
            NextCommand: "DIRECT", NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: x, PlacementY: y, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW"),
        new("BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, [], "DIRECT", "BLUE", 0, 0, x, y));

    private static BallPlacementFixtureCore WindowsOfficialFixture(RecordingSimulatorControlClient sender,
        IGameControllerControlClient control, Func<long, CancellationToken, Task<RefereeLifecycleObservation>> refresh) =>
        new(new RefereeDriverFixture(new EmptyRefereeSource(), control), _ => Task.FromResult(true),
            _ => Task.FromResult(true), sender.SendBallToPositionAsync, (_, _) => Task.CompletedTask,
            new string('a', 64), "run-a", new(Referee.Types.Command.NormalStart, 9, Stage: Referee.Types.Stage.NormalFirstHalf),
            new(true, true), false, refresh);

    [Fact]
    public async Task WindowsClosesUnconfirmedOfficialEpisodeBeforeIndependentGoal()
    {
        var sender = new RecordingSimulatorControlClient();
        var officialState = new GameControllerContinuationState("BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, [], "DIRECT", "BLUE", 0, 0, 2.5f, -1.25f);
        var fixture = WindowsFixture(new SequenceControlClient(officialState, BlockedKickoff()), sender, official: true);
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 10,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 100,
            NextCommand: Referee.Types.Command.DirectFreeBlue, DesignatedPositionX: 2500, DesignatedPositionY: -1250);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF", NextCommand: "DIRECT",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0, PlacementX: 2.5f, PlacementY: -1.25f,
            CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");
        await fixture.ObserveAsync(new(1, udp, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, api), default);
        await fixture.ObserveAsync(new(2, ScoreSnapshot(), "Stop", "Stop", "NORMAL_FIRST_HALF", null, CurrentApiSnapshot()), default);
        Assert.Equal(2, sender.SendCalls);
        Assert.Equal("unconfirmed_closed", fixture.Events[0].Status);
        Assert.Equal("goal_center", fixture.Events[1].PlacementKind);
        Assert.Equal("sent_unconfirmed", fixture.Events[1].Status);
    }

    [Theory]
    [InlineData(false, false, "send_outcome_unknown")]
    [InlineData(true, false, "identity_lost")]
    [InlineData(true, true, "sent_unconfirmed")]
    public async Task WindowsDispatchRecordsLocalCompletionAndIdentitySeparately(bool sendCompletes, bool sameIdentity, string status)
    {
        var sender = new RecordingSimulatorControlClient();
        var calls = 0;
        var fixture = new BallPlacementFixtureCore(
            new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(BlockedKickoff())),
            _ => Task.FromResult(++calls == 1 || sameIdentity), _ => Task.FromResult(true),
            (x, y, token) => sendCompletes ? sender.SendBallToPositionAsync(x, y, token) : throw new OperationCanceledException(),
            (_, _) => Task.CompletedTask, new string('a', 64), "run-a",
            new(Referee.Types.Command.NormalStart, 9, Stage: Referee.Types.Stage.NormalFirstHalf),
            BallPlacementModes.WindowsDefault, false);
        var observation = new RefereeLifecycleObservation(10, ScoreSnapshot(), "Stop", "Stop", "NORMAL_FIRST_HALF", null, CurrentApiSnapshot());
        if (status == "sent_unconfirmed") await fixture.ObserveAsync(observation, default);
        else await Assert.ThrowsAnyAsync<Exception>(() => fixture.ObserveAsync(observation, default));
        var result = Assert.Single(fixture.Events);
        Assert.Equal(status, result.Status);
        Assert.NotNull(result.DispatchEvidence!.SendStartedAtUtc);
        Assert.Equal(sendCompletes, result.DispatchEvidence.SendCompletedAtUtc.HasValue);
    }

    [Theory]
    [InlineData(false, "identity_lost_before_send")]
    [InlineData(true, "identity_unconfirmed_before_send")]
    public async Task WindowsBlocksDispatchAndRecordsPrecheckFailure(bool throws, string status)
    {
        var sender = new RecordingSimulatorControlClient();
        var fixture = new BallPlacementFixtureCore(
            new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(BlockedKickoff())),
            _ => throws ? Task.FromException<bool>(new OperationCanceledException()) : Task.FromResult(false),
            _ => Task.FromResult(true), sender.SendBallToPositionAsync, (_, _) => Task.CompletedTask,
            new string('a', 64), "run-a", new(Referee.Types.Command.NormalStart, 9, Stage: Referee.Types.Stage.NormalFirstHalf),
            BallPlacementModes.WindowsDefault, false);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.ObserveAsync(
            new(10, ScoreSnapshot(), "Stop", "Stop", "NORMAL_FIRST_HALF", null, CurrentApiSnapshot()), default));
        Assert.Equal(0, sender.SendCalls);
        var result = Assert.Single(fixture.Events);
        Assert.Equal(status, result.Status);
        Assert.Null(result.DispatchEvidence);
    }

    private static BallPlacementFixtureCore WindowsFixture(IGameControllerControlClient control,
        RecordingSimulatorControlClient sender, bool official = false) =>
        new(new RefereeDriverFixture(new EmptyRefereeSource(), control), _ => Task.FromResult(true),
            _ => Task.FromResult(true), sender.SendBallToPositionAsync, (_, _) => Task.CompletedTask,
            new string('a', 64), "run-a", new(Referee.Types.Command.NormalStart, 9, Stage: Referee.Types.Stage.NormalFirstHalf),
            new(true, official), false);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WindowsModesIndependentlyGateScoreAndOfficialPlacement(bool goal, bool official)
    {
        var sender = new RecordingSimulatorControlClient();
        var control = new SequenceControlClient(BlockedKickoff(), ReadyKickoff());
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), control);
        var baseline = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 9,
            Stage: Referee.Types.Stage.NormalFirstHalf);
        var fixture = new BallPlacementFixtureCore(driver, _ => Task.FromResult(true), _ => Task.FromResult(true),
            sender.SendBallToPositionAsync, (_, _) => Task.CompletedTask, new string('a', 64), "run-a",
            baseline, new(goal, official), includeOtherFixtures: false);
        var udp = ScoreSnapshot();
        var api = CurrentApiSnapshot();
        await fixture.ObserveAsync(new(10, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), CancellationToken.None);
        await fixture.ObserveAsync(new(11, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), CancellationToken.None);
        await fixture.ObserveAsync(new(12, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), CancellationToken.None);
        Assert.Equal(goal ? 1 : 0, sender.SendCalls);
        Assert.Equal(goal ? "confirmed" : "disabled", Assert.Single(fixture.Events).Status);

        var officialSender = new RecordingSimulatorControlClient();
        var officialDriver = new RefereeDriverFixture(new EmptyRefereeSource(),
            new SequenceControlClient(new GameControllerContinuationState(
                "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, [],
                "DIRECT", "BLUE", 0, 0, 2.5f, -1.25f)));
        var officialFixture = new BallPlacementFixtureCore(officialDriver, _ => Task.FromResult(true),
            _ => Task.FromResult(true), officialSender.SendBallToPositionAsync, (_, _) => Task.CompletedTask,
            new string('a', 64), "run-a", baseline, new(goal, official), includeOtherFixtures: false);
        var placementUdp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 14,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 400,
            NextCommand: Referee.Types.Command.DirectFreeBlue, DesignatedPositionX: 2500, DesignatedPositionY: -1250);
        var placementApi = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF", NextCommand: "DIRECT",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0, PlacementX: 2.5f, PlacementY: -1.25f,
            CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");
        await officialFixture.ObserveAsync(new(20, placementUdp, "BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, placementApi), CancellationToken.None);
        await officialFixture.ObserveAsync(new(21, placementUdp, "BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, placementApi), CancellationToken.None);
        Assert.Equal(official ? 1 : 0, officialSender.SendCalls);
        Assert.Equal(official ? "sent_unconfirmed" : "disabled", Assert.Single(officialFixture.Events).Status);
    }

    [Fact]
    public async Task WaitsForFreshSameSimulatorEvidenceAfterSendingInitialSetupOnlyOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new SequenceCurrentSimulatorReadinessProbe(
            new(now, [simulatorIdentity]),
            new(now.AddSeconds(-3), [simulatorIdentity]),
            new(DateTimeOffset.UtcNow, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var fixture = new SimulatorBallPlacementFixture(
            new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient()),
            readiness,
            sender,
            simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 0,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, BlueTeamOnPositiveHalf: true));

        await fixture.SendInitialOwnHalfSetupAsync(CancellationToken.None);

        Assert.Equal(1, sender.InitialSetupCalls);
        Assert.Equal(3, readiness.ReadCalls);
        Assert.Equal("initial_setup_sent_unconfirmed", Assert.Single(fixture.Events).Status);
    }

    [Theory]
    [InlineData("container")]
    [InlineData("run")]
    [InlineData("resource")]
    [InlineData("state")]
    [InlineData("health")]
    public async Task DoesNotRetryInitialSetupWhenPostSendIdentityIsNotCurrentAndHealthy(string mismatch)
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var changedIdentity = mismatch switch
        {
            "container" => simulatorIdentity with { ContainerId = new string('b', 64) },
            "run" => simulatorIdentity with { RunId = "run-b" },
            "resource" => simulatorIdentity with { ResourceId = "other-simulator" },
            "state" => simulatorIdentity with { State = "Exited" },
            "health" => simulatorIdentity with { HealthStatus = "Unhealthy" },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch)),
        };
        var readiness = new SequenceCurrentSimulatorReadinessProbe(
            new(now, [simulatorIdentity]),
            new(DateTimeOffset.UtcNow, [changedIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var fixture = new SimulatorBallPlacementFixture(
            new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient()),
            readiness,
            sender,
            simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 0,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, BlueTeamOnPositiveHalf: true));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.SendInitialOwnHalfSetupAsync(CancellationToken.None));

        Assert.Equal("Simulator identity changed while sending the initial own-half setup.", exception.Message);
        Assert.Equal(1, sender.InitialSetupCalls);
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public async Task SendsBallOnlyOnceAndRecordsFreshReadyConfirmationForTheSameSimulator()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now,
            [simulatorIdentity]));
        var control = new SequenceControlClient(BlockedKickoff(), ReadyKickoff());
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), control);
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 9,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var udp = ScoreSnapshot();
        var api = CurrentApiSnapshot();

        await fixture.ObserveAsync(new(10, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api),
            CancellationToken.None);
        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);

        await fixture.ObserveAsync(new(11, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api),
            CancellationToken.None);
        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.False(Assert.Single(fixture.Events).RestartProgressionObserved);

        await fixture.ObserveAsync(new(12, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api),
            CancellationToken.None);
        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
    }

    [Fact]
    public async Task SendsBallOnlyForObservedScoreInvariantHalfTimeToSecondHalfKickoff()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(
            BlockedBlueSecondHalfKickoff(), ReadyBlueSecondHalfKickoff()));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 19,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 1, YellowScore: 0));

        var halfTime = new RefereeLifecycleObservation(20,
            new(Referee.Types.Command.Halt, 20, Stage: Referee.Types.Stage.NormalHalfTime,
                PacketTimestamp: 200, BlueScore: 1, YellowScore: 0),
            "Stop", "Stop", "NORMAL_HALF_TIME", null,
            new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "NORMAL_HALF_TIME",
                BlueScore: 1, YellowScore: 0));
        var secondHalfPre = new RefereeLifecycleObservation(21,
            new(Referee.Types.Command.Stop, 20, Stage: Referee.Types.Stage.NormalSecondHalfPre,
                PacketTimestamp: 210, BlueScore: 1, YellowScore: 0),
            "Stop", "Stop", "NORMAL_SECOND_HALF_PRE", null,
            BlueSecondHalfKickoffApi());

        await fixture.ObserveAsync(halfTime, CancellationToken.None);
        Assert.Equal(0, sender.SendCalls);

        await fixture.ObserveAsync(secondHalfPre, CancellationToken.None);
        Assert.Equal(0, sender.SendCalls);

        var blockedKickoff = secondHalfPre with
        {
            RequestSequence = 22,
            Udp = secondHalfPre.Udp with { PacketTimestamp = 220, NextCommand = Referee.Types.Command.PrepareKickoffBlue },
        };
        await fixture.ObserveAsync(blockedKickoff, CancellationToken.None);
        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);

        await fixture.ObserveAsync(blockedKickoff with
        {
            RequestSequence = 23,
            Udp = blockedKickoff.Udp with { PacketTimestamp = 230 },
        }, CancellationToken.None);
        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.False(Assert.Single(fixture.Events).RestartProgressionObserved);
        Assert.Contains("NORMAL_HALF_TIME to NORMAL_SECOND_HALF_PRE", fixture.Events[0].Reason);
    }

    [Fact]
    public void ScoreInvariantPlacementRequiresObservedHalfTimeTransitionAndNormalSecondHalfKickoff()
    {
        var previous = new RefereeLifecycleObservation(20,
            new(Referee.Types.Command.Halt, 20, Stage: Referee.Types.Stage.NormalHalfTime,
                PacketTimestamp: 200, BlueScore: 1, YellowScore: 0),
            "Stop", "Stop", "NORMAL_HALF_TIME", null,
            new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "NORMAL_HALF_TIME",
                BlueScore: 1, YellowScore: 0));
        var current = new RefereeLifecycleObservation(21,
            new(Referee.Types.Command.Stop, 20, Stage: Referee.Types.Stage.NormalSecondHalfPre,
                PacketTimestamp: 210, BlueScore: 1, YellowScore: 0,
                NextCommand: Referee.Types.Command.PrepareKickoffBlue),
            "Stop", "Stop", "NORMAL_SECOND_HALF_PRE", null,
            BlueSecondHalfKickoffApi());

        Assert.True(SimulatorBallPlacementFixture.IsObservedSecondHalfKickoff(previous, current));
        var stageOnly = current with
        {
            Udp = current.Udp with { NextCommand = null },
        };
        Assert.True(SimulatorBallPlacementFixture.IsObservedSecondHalfKickoff(previous, stageOnly));
        Assert.False(SimulatorBallPlacementFixture.IsEligiblePlacement(
            stageOnly.Udp, stageOnly.ApiSnapshot, BlockedBlueSecondHalfKickoff(), 1, 0,
            observedSecondHalfKickoff: true, out _));
        Assert.True(SimulatorBallPlacementFixture.IsEligiblePlacement(
            current.Udp, current.ApiSnapshot, BlockedBlueSecondHalfKickoff(), 1, 0,
            observedSecondHalfKickoff: true, out _));
        Assert.False(SimulatorBallPlacementFixture.IsEligiblePlacement(
            current.Udp, current.ApiSnapshot, BlockedBlueSecondHalfKickoff(), 1, 0,
            observedSecondHalfKickoff: false, out _));
        var wrongTeam = current with
        {
            Udp = current.Udp with { NextCommand = Referee.Types.Command.PrepareKickoffYellow },
        };
        Assert.True(SimulatorBallPlacementFixture.IsObservedSecondHalfKickoff(previous, wrongTeam));
        Assert.False(SimulatorBallPlacementFixture.IsEligiblePlacement(
            wrongTeam.Udp, wrongTeam.ApiSnapshot, BlockedBlueSecondHalfKickoff(), 1, 0,
            observedSecondHalfKickoff: true, out _));
        Assert.False(SimulatorBallPlacementFixture.IsObservedSecondHalfKickoff(
            previous, current with { Udp = current.Udp with { BlueScore = 2 } }));
        Assert.False(SimulatorBallPlacementFixture.IsObservedSecondHalfKickoff(
            previous, current with { Udp = current.Udp with { PacketTimestamp = 200 } }));
    }

    [Fact]
    public async Task ConfirmsPlacementWhenFreshMatchedObservationAlreadyAdvancedToExpectedKickoff()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(
            BlockedKickoff(),
            new("Kickoff", "Kickoff", "NORMAL_FIRST_HALF", null, [], "NORMAL_START", null, 1, 0, 0, 0)));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 9,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));

        await fixture.ObserveAsync(new(10, ScoreSnapshot(), "Stop", "Stop", "NORMAL_FIRST_HALF", null,
            CurrentApiSnapshot()), CancellationToken.None);
        var kickoffUdp = new RefereeCommandSnapshot(
            Referee.Types.Command.PrepareKickoffYellow, 12, Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: 120, BlueScore: 1, YellowScore: 0,
            NextCommand: Referee.Types.Command.NormalStart);
        var kickoffApi = new GameControllerMatchSnapshot(
            GameControllerCommandKind.Kickoff, GameControllerMatchPhase.Kickoff, "NORMAL_FIRST_HALF",
            NextCommand: "NORMAL_START", BlueScore: 1, YellowScore: 0, CommandForTeam: "YELLOW");

        await fixture.ObserveAsync(new(11, kickoffUdp, "Kickoff", "Kickoff", "NORMAL_FIRST_HALF", null,
            kickoffApi), CancellationToken.None);

        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.False(fixture.HasUnconfirmedPlacement);
    }

    [Fact]
    public async Task ConfirmsPlacementWhenFreshMatchedObservationAdvancedToNormalStartForExpectedTeam()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(
            BlockedKickoff(),
            new("NormalStart", "Kickoff", "NORMAL_FIRST_HALF", null, [], "STOP", null, 1, 0)));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 9,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var normalStartUdp = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 12, Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: 120, BlueScore: 1, YellowScore: 0);
        var normalStartApi = new GameControllerMatchSnapshot(
            GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Kickoff, "NORMAL_FIRST_HALF",
            NextCommand: "STOP", BlueScore: 1, YellowScore: 0,
            CommandForTeam: "UNKNOWN", PhaseForTeam: "YELLOW");

        await fixture.ObserveAsync(new(10, ScoreSnapshot(), "Stop", "Stop", "NORMAL_FIRST_HALF", null,
            CurrentApiSnapshot()), CancellationToken.None);
        await fixture.ObserveAsync(new(11, normalStartUdp, "NormalStart", "Kickoff", "NORMAL_FIRST_HALF", null,
            normalStartApi), CancellationToken.None);

        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.False(fixture.HasUnconfirmedPlacement);
    }

    [Fact]
    public async Task DoesNotConfirmNormalStartWhenKickoffTeamProvenanceIsMissing()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(
            BlockedKickoff(),
            new("NormalStart", "Kickoff", "NORMAL_FIRST_HALF", null, [], "STOP", null, 1, 0)));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 9,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var normalStartUdp = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 12, Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: 120, BlueScore: 1, YellowScore: 0);
        var normalStartApi = new GameControllerMatchSnapshot(
            GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Kickoff, "NORMAL_FIRST_HALF",
            NextCommand: "STOP", BlueScore: 1, YellowScore: 0,
            CommandForTeam: "UNKNOWN", PhaseForTeam: "UNKNOWN");

        await fixture.ObserveAsync(new(10, ScoreSnapshot(), "Stop", "Stop", "NORMAL_FIRST_HALF", null,
            CurrentApiSnapshot()), CancellationToken.None);
        await fixture.ObserveAsync(new(11, normalStartUdp, "NormalStart", "Kickoff", "NORMAL_FIRST_HALF", null,
            normalStartApi), CancellationToken.None);

        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);
        Assert.True(fixture.HasUnconfirmedPlacement);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DoesNotSendToAReplacementSimulatorContainerOrRun(bool keepContainer, bool keepRun)
    {
        var expected = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var current = expected with
        {
            ContainerId = keepContainer ? expected.ContainerId : new string('b', 64),
            RunId = keepRun ? expected.RunId : "run-b",
        };
        var readiness = new CurrentSimulatorReadinessProbe(new(DateTimeOffset.UtcNow, [current]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(BlockedKickoff()));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, expected,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 9,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));

        await fixture.ObserveAsync(new(10, ScoreSnapshot(), "Stop", "Stop", "NORMAL_FIRST_HALF", null,
            CurrentApiSnapshot()), CancellationToken.None);

        Assert.Equal(0, sender.SendCalls);
        Assert.Equal("not_sent", Assert.Single(fixture.Events).Status);
        Assert.Contains("identity changed", Assert.Single(fixture.Events).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyRequestsBallPlacementForAnAcceptedScoreAndDistanceBlockedCenterKickoff()
    {
        var udp = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop,
            11,
            Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: 110,
            BlueScore: 1,
            YellowScore: 0,
            NextCommand: Referee.Types.Command.PrepareKickoffYellow);
        var api = new GameControllerMatchSnapshot(
            GameControllerCommandKind.Stop,
            GameControllerMatchPhase.Stop,
            "NORMAL_FIRST_HALF",
            NextCommand: "KICKOFF",
            NextCommandForTeam: "YELLOW",
            BlueScore: 1,
            YellowScore: 0,
            PlacementX: 0,
            PlacementY: 0);
        var continuation = new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_FIRST_HALF", null,
            [new("NEXT_COMMAND", "YELLOW", "BLOCKED", true,
                ["Ball is 3.72 m (>1.00 m) away from placement pos"])],
            "KICKOFF", "YELLOW", 1, 0, 0, 0);

        Assert.True(SimulatorBallPlacementFixture.IsEligibleGoalPlacement(
            udp, api, continuation, previousBlueScore: 0, previousYellowScore: 0, out _));
    }

    [Fact]
    public void RejectsPlacementWhenTheBlockedReasonOrOfficialStateDoesNotMatch()
    {
        var udp = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 11, Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: 110, BlueScore: 1, YellowScore: 0,
            NextCommand: Referee.Types.Command.PrepareKickoffYellow);
        var api = new GameControllerMatchSnapshot(
            GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_FIRST_HALF", NextCommand: "KICKOFF", NextCommandForTeam: "YELLOW",
            BlueScore: 1, YellowScore: 0, PlacementX: 0, PlacementY: 0);

        var wrongIssue = new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_FIRST_HALF", null,
            [new("NEXT_COMMAND", "YELLOW", "BLOCKED", true, ["A different action is blocked."])],
            "KICKOFF", "YELLOW", 1, 0, 0, 0);
        Assert.False(SimulatorBallPlacementFixture.IsEligibleGoalPlacement(
            udp, api, wrongIssue, 0, 0, out _));

        var wrongPosition = api with { PlacementX = 0.5f };
        var distanceBlock = wrongIssue with
        {
            ContinueActions = [new("NEXT_COMMAND", "YELLOW", "BLOCKED", true,
                ["Ball is away from placement pos"])],
        };
        Assert.False(SimulatorBallPlacementFixture.IsEligibleGoalPlacement(
            udp, wrongPosition, distanceBlock, 0, 0, out _));

        Assert.False(SimulatorBallPlacementFixture.IsEligibleGoalPlacement(
            udp with { Stage = Referee.Types.Stage.NormalSecondHalf }, api, distanceBlock, 0, 0, out _));

        Assert.False(SimulatorBallPlacementFixture.IsEligibleGoalPlacement(
            udp with { Command = Referee.Types.Command.NormalStart }, api,
            distanceBlock, 0, 0, out _));
        Assert.False(SimulatorBallPlacementFixture.IsEligibleGoalPlacement(
            udp, api, distanceBlock, 1, 0, out _));
    }

    [Fact]
    public void SimulatorControlCommandTeleportsOnlyTheBallToCenterOnOfficialControlPort()
    {
        var command = SimulatorCommand.Parser.ParseFrom(SimulatorBallControlClient.CreateBallPlacementCommand(0, 0));

        Assert.Equal(SimulatorBallControlClient.DefaultControlPort, 10300);
        Assert.Equal("simulator", SimulatorBallControlClient.SimulatorResourceHost);
        Assert.NotNull(command.Control);
        Assert.NotNull(command.Control.TeleportBall);
        Assert.Equal(0, command.Control.TeleportBall.X);
        Assert.Equal(0, command.Control.TeleportBall.Y);
        Assert.Equal(0, command.Control.TeleportBall.Vx);
        Assert.Equal(0, command.Control.TeleportBall.Vy);
        Assert.Empty(command.Control.TeleportRobot);

        var designated = SimulatorCommand.Parser.ParseFrom(
            SimulatorBallControlClient.CreateBallPlacementCommand(2.5f, -1.25f));
        Assert.Equal(2.5f, designated.Control.TeleportBall.X);
        Assert.Equal(-1.25f, designated.Control.TeleportBall.Y);
        Assert.Equal(0, designated.Control.TeleportBall.Vx);
        Assert.Equal(0, designated.Control.TeleportBall.Vy);
        Assert.Empty(designated.Control.TeleportRobot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InitialOwnHalfSetupCommandPlacesRobotsOnDeclaredOwnHalves(bool blueTeamOnPositiveHalf)
    {
        var command = SimulatorCommand.Parser.ParseFrom(
            SimulatorBallControlClient.CreateInitialOwnHalfSetupCommand(blueTeamOnPositiveHalf));

        Assert.Equal(0, command.Control.TeleportBall.X);
        Assert.Equal(0, command.Control.TeleportBall.Y);
        Assert.Equal(0, command.Control.TeleportBall.Vx);
        Assert.Equal(0, command.Control.TeleportBall.Vy);
        Assert.Equal(0, command.Control.TeleportBall.Z);
        Assert.Equal(0, command.Control.TeleportBall.Vz);
        Assert.Equal(22, command.Control.TeleportRobot.Count);
        foreach (var robot in command.Control.TeleportRobot)
        {
            var positiveHalf = robot.Id.Team == Team.Blue
                ? blueTeamOnPositiveHalf
                : !blueTeamOnPositiveHalf;
            Assert.True(positiveHalf ? robot.X > 0 : robot.X < 0);
            Assert.True(robot.X * robot.X + robot.Y * robot.Y > 0.5f * 0.5f);
            Assert.Equal(0, robot.VX);
            Assert.Equal(0, robot.VY);
            Assert.Equal(0, robot.VAngular);
            Assert.False(robot.ByForce);
            Assert.False(robot.HasPresent);
        }
        Assert.Equal(11, command.Control.TeleportRobot.Count(robot => robot.Id.Team == Team.Yellow));
        Assert.Equal(11, command.Control.TeleportRobot.Count(robot => robot.Id.Team == Team.Blue));
        foreach (var team in new[] { Team.Yellow, Team.Blue })
        {
            var ids = command.Control.TeleportRobot.Where(robot => robot.Id.Team == team)
                .Select(robot => robot.Id.Id).Order().ToArray();
            Assert.Equal(Enumerable.Range(0, 11).Select(id => (uint)id), ids);
        }
    }

    [Fact]
    public async Task SendsOfficialBallPlacementToMatchedDesignatedPositionOnceAndConfirmsDirectRestart()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", null, "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var actionState = new GameControllerContinuationState(
            "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1),
            [new("BALL_PLACEMENT_CANCEL", "UNKNOWN", "READY_MANUAL", false),
             new("BALL_PLACEMENT_COMPLETE", "UNKNOWN", "READY_MANUAL", false),
             new("BALL_PLACEMENT_FAIL", "UNKNOWN", "READY_MANUAL", false)],
            "DIRECT", "BLUE", 0, 0, 2.5f, -1.25f);
        var directState = new GameControllerContinuationState(
            "Direct", "FreeKick", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1), [],
            "NORMAL_START", "UNKNOWN", 0, 0, 2.5f, -1.25f);
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(),
            new SequenceControlClient(actionState, directState));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 3,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 4,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 400,
            NextCommand: Referee.Types.Command.DirectFreeBlue,
            DesignatedPositionX: 2500, DesignatedPositionY: -1250);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF",
            NextCommand: "DIRECT", NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: 2.5f, PlacementY: -1.25f, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");

        var observation = new RefereeLifecycleObservation(10, udp, "BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, api);
        await fixture.ObserveAsync(observation, CancellationToken.None);

        var placement = Assert.Single(sender.Placements);
        Assert.Equal(2.5f, placement.X);
        Assert.Equal(-1.25f, placement.Y);
        var sentEvent = Assert.Single(fixture.Events);
        Assert.Equal("sent_unconfirmed", sentEvent.Status);
        var dispatchEvidence = System.Text.Json.JsonSerializer.Serialize(sentEvent);
        Assert.Contains("\"SendStartedAtUtc\"", dispatchEvidence);
        Assert.Contains("\"SendCompletedAtUtc\"", dispatchEvidence);
        Assert.Contains("\"UdpCommand\":\"BallPlacementYellow\"", dispatchEvidence);
        Assert.Contains("\"CommandCounter\":4", dispatchEvidence);
        Assert.Contains("\"ApiPhase\":\"BallPlacement\"", dispatchEvidence);
        Assert.Contains("\"ApiNextCommandForTeam\":\"BLUE\"", dispatchEvidence);
        Assert.Contains("\"PlacementX\":2.5", dispatchEvidence);
        Assert.Contains("\"PlacementY\":-1.25", dispatchEvidence);

        var prematureKickoffUdp = new RefereeCommandSnapshot(
            Referee.Types.Command.PrepareKickoffBlue, 5,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 450,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.NormalStart);
        var prematureKickoffApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Kickoff,
            GameControllerMatchPhase.Kickoff, "NORMAL_FIRST_HALF", NextCommand: "NORMAL_START",
            NextCommandForTeam: "UNKNOWN", BlueScore: 0, YellowScore: 0,
            CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(11, prematureKickoffUdp, "Kickoff", "Kickoff",
            "NORMAL_FIRST_HALF", null, prematureKickoffApi), CancellationToken.None);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);

        var directUdp = new RefereeCommandSnapshot(Referee.Types.Command.DirectFreeBlue, 6,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500, BlueScore: 0, YellowScore: 0);
        var directApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Direct,
            GameControllerMatchPhase.FreeKick, "NORMAL_FIRST_HALF", NextCommand: "NORMAL_START",
            NextCommandForTeam: "UNKNOWN", BlueScore: 0, YellowScore: 0,
            CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(12, directUdp, "Direct", "FreeKick", "NORMAL_FIRST_HALF", null,
            directApi), CancellationToken.None);
        Assert.Single(sender.Placements);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.True(Assert.Single(fixture.Events).RestartProgressionObserved);
    }

    [Fact]
    public async Task ConfirmsFirstOfficialPlacementWithNullDirectTargetAndSendsSecondOfficialPlacementOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var firstPlacement = new GameControllerContinuationState(
            "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1), [],
            "DIRECT", "BLUE", 0, 0, 0, 0);
        var directWithoutTarget = new GameControllerContinuationState(
            "Direct", "FreeKick", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1),
            [new("STOP_GAME", "UNKNOWN", "READY_MANUAL", false)],
            null, null, 0, 0, null, null);
        var secondPlacement = new GameControllerContinuationState(
            "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1), [],
            "DIRECT", "BLUE", 0, 0, -1.5f, -2.5f);
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(),
            new SequenceControlClient(firstPlacement, directWithoutTarget, secondPlacement));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 3,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));

        var firstUdp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementBlue, 4,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 4_000,
            NextCommand: Referee.Types.Command.DirectFreeBlue,
            DesignatedPositionX: 0, DesignatedPositionY: 0);
        var firstApi = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF",
            NextCommand: "DIRECT", NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: 0, PlacementY: 0, CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(10, firstUdp, "BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, firstApi), CancellationToken.None);

        var progressedUdp = new RefereeCommandSnapshot(Referee.Types.Command.DirectFreeBlue, 6,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 6_000,
            BlueScore: 0, YellowScore: 0);
        var progressedApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Direct,
            GameControllerMatchPhase.FreeKick, "NORMAL_FIRST_HALF", BlueScore: 0, YellowScore: 0,
            CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(11, progressedUdp, "Direct", "FreeKick",
            "NORMAL_FIRST_HALF", null, progressedApi), CancellationToken.None);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);

        var secondUdp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementBlue, 8,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 8_000,
            NextCommand: Referee.Types.Command.DirectFreeBlue,
            DesignatedPositionX: -1500, DesignatedPositionY: -2500);
        var secondApi = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF",
            NextCommand: "DIRECT", NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -1.5f, PlacementY: -2.5f, CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(12, secondUdp, "BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, secondApi), CancellationToken.None);
        Assert.Equal(2, sender.SendCalls);
        Assert.Equal((-1.5f, -2.5f), sender.Placements[1]);

        await fixture.ObserveAsync(new(13, secondUdp, "BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, secondApi), CancellationToken.None);
        Assert.Equal(2, sender.SendCalls);
        Assert.Equal(2, fixture.Events.Count);
    }
    [Theory]
    [InlineData("fresh", true)]
    [InlineData("old_sequence", false)]
    [InlineData("old_counter", false)]
    [InlineData("old_packet", false)]
    [InlineData("different_stage", false)]
    [InlineData("different_score", false)]
    [InlineData("mismatched_target", false)]
    public async Task NewOfficialPlacementSupersedesUnconfirmedEarlierEpisodeOnlyWithFreshMatchedContext(
        string scenario, bool sendsNewPlacement)
    {
        var identity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(DateTimeOffset.UtcNow, [identity]));
        var sender = new RecordingSimulatorControlClient();
        var firstControl = new GameControllerContinuationState(
            "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, [],
            "DIRECT", "BLUE", 0, 0, 0, 0);
        var secondControl = firstControl with { NextCommandForTeam = "YELLOW", PlacementX = -1.5f, PlacementY = -2.5f };
        var fixture = new SimulatorBallPlacementFixture(
            new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(firstControl, secondControl)),
            readiness, sender, identity,
            new(Referee.Types.Command.NormalStart, 3, Stage: Referee.Types.Stage.NormalFirstHalf));
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementBlue, 4,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 4000,
            NextCommand: Referee.Types.Command.DirectFreeBlue, DesignatedPositionX: 0, DesignatedPositionY: 0);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF", NextCommand: "DIRECT",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: 0, PlacementY: 0, CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(10, udp, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null, api),
            CancellationToken.None);

        // The earlier episode never reached its expected BLUE restart. GC subsequently requests
        // a new designated placement; the earlier send must not block that official request forever.
        var nextUdp = udp with { Command = Referee.Types.Command.BallPlacementYellow, CommandCounter = 8,
            PacketTimestamp = 8000, NextCommand = Referee.Types.Command.DirectFreeYellow,
            DesignatedPositionX = -1500, DesignatedPositionY = -2500 };
        var nextApi = api with { CommandForTeam = "YELLOW", PhaseForTeam = "YELLOW",
            NextCommandForTeam = "YELLOW", PlacementX = -1.5f, PlacementY = -2.5f };
        long sequence = 12;
        switch (scenario)
        {
            case "old_sequence": sequence = 10; break;
            case "old_counter": nextUdp = nextUdp with { CommandCounter = 4 }; break;
            case "old_packet": nextUdp = nextUdp with { PacketTimestamp = 4000 }; break;
            case "different_stage":
                nextUdp = nextUdp with { Stage = Referee.Types.Stage.NormalSecondHalf };
                nextApi = nextApi with { Stage = "NORMAL_SECOND_HALF" }; break;
            case "different_score":
                nextUdp = nextUdp with { BlueScore = 1 }; nextApi = nextApi with { BlueScore = 1 }; break;
            case "mismatched_target": nextApi = nextApi with { PlacementX = -1.4f }; break;
        }
        var next = new RefereeLifecycleObservation(sequence, nextUdp, "BallPlacement", "BallPlacement",
            nextApi.Stage, null, nextApi);
        await fixture.ObserveAsync(next, CancellationToken.None);
        Assert.Equal(sendsNewPlacement ? 2 : 1, sender.SendCalls);
        Assert.True(fixture.HasUnconfirmedPlacement);
        Assert.Equal(sendsNewPlacement ? "superseded" : "sent_unconfirmed", fixture.Events[0].Status);
        Assert.DoesNotContain(fixture.Events, e => e.Status == "confirmed");
        if (sendsNewPlacement)
        {
            Assert.Equal((-1.5f, -2.5f), sender.Placements[1]);
            await fixture.ObserveAsync(next with { RequestSequence = 13 }, CancellationToken.None);
            Assert.Equal(2, sender.SendCalls);
        }
    }

    [Theory]
    [InlineData("neutral", true)]
    [InlineData("assigned_team", false)]
    [InlineData("different_udp_next", false)]
    public async Task OfficialPlacementSupportsOnlyMatchedGcSelectedNeutralRestart(string scenario, bool eligible)
    {
        var identity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(DateTimeOffset.UtcNow, [identity]));
        var sender = new RecordingSimulatorControlClient();
        var placementControl = new GameControllerContinuationState(
            "BallPlacement", "BallPlacement", "NORMAL_SECOND_HALF", null, [],
            "FORCE_START", "UNKNOWN", 0, 0, -1.5f, 2.5f);
        var runningControl = new GameControllerContinuationState(
            "ForceStart", "Running", "NORMAL_SECOND_HALF", null, [], null, null, 0, 0);
        var fixture = new SimulatorBallPlacementFixture(
            new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(placementControl, runningControl)),
            readiness, sender, identity,
            new(Referee.Types.Command.NormalStart, 3, Stage: Referee.Types.Stage.NormalSecondHalf));
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementBlue, 4,
            Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 4000,
            NextCommand: scenario == "different_udp_next" ? Referee.Types.Command.DirectFreeBlue : Referee.Types.Command.ForceStart,
            DesignatedPositionX: -1500, DesignatedPositionY: 2500);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_SECOND_HALF", NextCommand: "FORCE_START",
            NextCommandForTeam: scenario == "assigned_team" ? "BLUE" : "UNKNOWN", BlueScore: 0, YellowScore: 0,
            PlacementX: -1.5f, PlacementY: 2.5f, CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(10, udp, "BallPlacement", "BallPlacement", "NORMAL_SECOND_HALF", null, api),
            CancellationToken.None);
        Assert.Equal(eligible ? 1 : 0, sender.SendCalls);
        if (!eligible)
            return;
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);
        var runningUdp = udp with { Command = Referee.Types.Command.ForceStart, CommandCounter = 6,
            PacketTimestamp = 6000, NextCommand = null, DesignatedPositionX = null, DesignatedPositionY = null };
        var runningApi = new GameControllerMatchSnapshot(GameControllerCommandKind.ForceStart,
            GameControllerMatchPhase.Running, "NORMAL_SECOND_HALF", BlueScore: 0, YellowScore: 0,
            CommandForTeam: "UNKNOWN");
        await fixture.ObserveAsync(new(11, runningUdp, "ForceStart", "Running", "NORMAL_SECOND_HALF", null, runningApi),
            CancellationToken.None);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.False(fixture.HasUnconfirmedPlacement);
        Assert.Equal(1, sender.SendCalls);
    }

    [Fact]
    public void RejectsOfficialPlacementWhenUdpTeamOrDesignatedPositionDiffers()
    {
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 4,
            Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0,
            DesignatedPositionX: 2500, DesignatedPositionY: -1250);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF",
            NextCommand: "DIRECT", NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: 2.5f, PlacementY: -1.25f,
            CommandForTeam: "YELLOW");
        var continuation = new GameControllerContinuationState(
            "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null,
            [new("BALL_PLACEMENT_CANCEL", "UNKNOWN", "READY_MANUAL", false)],
            "DIRECT", "BLUE",
            BlueScore: 0, YellowScore: 0, PlacementX: 2.5f, PlacementY: -1.25f);
        udp = udp with { NextCommand = Referee.Types.Command.DirectFreeBlue };

        Assert.False(SimulatorBallPlacementFixture.IsEligibleOfficialPlacement(
            udp with { Command = Referee.Types.Command.BallPlacementBlue }, api, continuation,
            "YELLOW", out _, out _, out _, out _));
        Assert.False(SimulatorBallPlacementFixture.IsEligibleOfficialPlacement(
            udp, api with { PlacementX = 2.4f }, continuation, "YELLOW", out _, out _, out _, out _));
    }

    [Fact]
    public async Task PlacesPenaltyBallAtMatchedOfficialTargetAndConfirmsNativeNextCommandReady()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(
            BlockedBluePenalty(), ReadyBluePenalty()));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 6,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 7,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 700,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop,
            GameControllerMatchPhase.Stop, "NORMAL_FIRST_HALF", NextCommand: "PENALTY",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -3.5f, PlacementY: 0);

        await fixture.ObserveAsync(new(10, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api),
            CancellationToken.None);
        Assert.Equal([(-3.5f, 0f)], sender.Placements);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);

        await fixture.ObserveAsync(new(11, udp with { PacketTimestamp = 701 }, "Stop", "Stop",
            "NORMAL_FIRST_HALF", null, api), CancellationToken.None);
        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.Contains("NEXT_COMMAND ready", Assert.Single(fixture.Events).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmsPenaltyBallWhenAutoContinueAdvancesPastPrepareBeforeObservation()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(
            BlockedBluePenalty(), ProgressedBluePenalty()));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 6,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var stoppedUdp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 7,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 700,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var stoppedApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop,
            GameControllerMatchPhase.Stop, "NORMAL_FIRST_HALF", NextCommand: "PENALTY",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -3.5f, PlacementY: 0);

        await fixture.ObserveAsync(new(10, stoppedUdp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, stoppedApi),
            CancellationToken.None);
        var penaltyUdp = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 8,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 701,
            BlueScore: 0, YellowScore: 0);
        var penaltyApi = new GameControllerMatchSnapshot(GameControllerCommandKind.NormalStart,
            GameControllerMatchPhase.Penalty, "NORMAL_FIRST_HALF", NextCommand: "NORMAL_START",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -3.5f, PlacementY: 0, CommandForTeam: "UNKNOWN", PhaseForTeam: "BLUE");

        await fixture.ObserveAsync(new(11, penaltyUdp, "NormalStart", "Penalty", "NORMAL_FIRST_HALF", null, penaltyApi),
            CancellationToken.None);

        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.Contains("advanced through the captured team's penalty restart", Assert.Single(fixture.Events).Reason,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoesNotConfirmPenaltyPlacementWhenFreshUdpTargetIsMissing()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(
            BlockedBluePenalty(), ReadyBluePenalty()));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 6,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 7,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 700,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop,
            GameControllerMatchPhase.Stop, "NORMAL_FIRST_HALF", NextCommand: "PENALTY",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -3.5f, PlacementY: 0);

        await fixture.ObserveAsync(new(10, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api),
            CancellationToken.None);
        await fixture.ObserveAsync(new(11, udp with
        {
            PacketTimestamp = 701,
            DesignatedPositionX = null,
            DesignatedPositionY = null,
        }, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api), CancellationToken.None);

        Assert.Equal(1, sender.SendCalls);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);
    }

    [Fact]
    public async Task DoesNotPlacePenaltyBallWhenApiTargetDoesNotMatchUdpDesignatedTarget()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(
            BlockedBluePenalty() with { PlacementX = -3.4f, PlacementY = 0 },
            BlockedBluePenalty() with
            {
                ContinueActions = [new("NEXT_COMMAND", "BLUE", "BLOCKED", true, ["Ball is outside of field"])],
            }));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 6,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 7,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 700,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop,
            GameControllerMatchPhase.Stop, "NORMAL_FIRST_HALF", NextCommand: "PENALTY",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -3.5f, PlacementY: 0);

        await fixture.ObserveAsync(new(10, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api),
            CancellationToken.None);
        Assert.Empty(sender.Placements);
        Assert.Equal("not_sent", Assert.Single(fixture.Events).Status);
    }

    [Fact]
    public async Task DoesNotPlacePenaltyBallWhenNextCommandIsBlockedForAnotherReason()
    {
        var now = DateTimeOffset.UtcNow;
        var simulatorIdentity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(now, [simulatorIdentity]));
        var sender = new RecordingSimulatorControlClient();
        var wrongBlocker = BlockedBluePenalty() with
        {
            ContinueActions = [new("NEXT_COMMAND", "BLUE", "BLOCKED", true, ["Ball is outside of field"])],
        };
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(), new SequenceControlClient(wrongBlocker));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 6,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0));
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 7,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 700,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PreparePenaltyBlue,
            DesignatedPositionX: -3500, DesignatedPositionY: 0);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop,
            GameControllerMatchPhase.Stop, "NORMAL_FIRST_HALF", NextCommand: "PENALTY",
            NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: -3.5f, PlacementY: 0);

        await fixture.ObserveAsync(new(10, udp, "Stop", "Stop", "NORMAL_FIRST_HALF", null, api),
            CancellationToken.None);

        Assert.Empty(sender.Placements);
        Assert.Equal("not_sent", Assert.Single(fixture.Events).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmsSecondHalfPlacementThroughRegularKickoffProgression(bool normalStart)
    {
        var stage = normalStart ? "NORMAL_SECOND_HALF" : "NORMAL_SECOND_HALF_PRE";
        var control = new GameControllerContinuationState(
            normalStart ? "NormalStart" : "Kickoff", "Kickoff", stage, TimeSpan.FromSeconds(45), [],
            normalStart ? null : "KICKOFF", normalStart ? null : "BLUE", 1, 0,
            normalStart ? null : 0, normalStart ? null : 0);
        var fixture = await PendingSecondHalfPlacementAsync(control);
        var udp = new RefereeCommandSnapshot(
            normalStart ? Referee.Types.Command.NormalStart : Referee.Types.Command.PrepareKickoffBlue,
            21, Stage: normalStart ? Referee.Types.Stage.NormalSecondHalf : Referee.Types.Stage.NormalSecondHalfPre,
            PacketTimestamp: 220, BlueScore: 1, YellowScore: 0,
            NextCommand: normalStart ? null : Referee.Types.Command.PrepareKickoffBlue,
            DesignatedPositionX: normalStart ? null : 0, DesignatedPositionY: normalStart ? null : 0);
        var api = new GameControllerMatchSnapshot(
            normalStart ? GameControllerCommandKind.NormalStart : GameControllerCommandKind.Kickoff,
            GameControllerMatchPhase.Kickoff, stage, NextCommand: normalStart ? null : "KICKOFF",
            NextCommandForTeam: normalStart ? null : "BLUE", BlueScore: 1, YellowScore: 0,
            PlacementX: normalStart ? null : 0, PlacementY: normalStart ? null : 0,
            CommandForTeam: normalStart ? "UNKNOWN" : "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(22, udp, normalStart ? "NormalStart" : "Kickoff", "Kickoff",
            stage, null, api), CancellationToken.None);
        Assert.False(fixture.HasUnconfirmedPlacement);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
    }

    [Theory]
    [InlineData("wrong_half")]
    [InlineData("wrong_team")]
    [InlineData("old_counter")]
    [InlineData("old_packet")]
    [InlineData("changed_score")]
    public async Task RejectsUnrelatedSecondHalfStartConfirmation(string mismatch)
    {
        var fixture = await PendingSecondHalfPlacementAsync(new(
            "NormalStart", "Kickoff", "NORMAL_SECOND_HALF", null, [], null, null, 1, 0));
        var stage = mismatch == "wrong_half" ? "NORMAL_FIRST_HALF" : "NORMAL_SECOND_HALF";
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart,
            mismatch == "old_counter" ? 20u : 21u,
            Stage: mismatch == "wrong_half" ? Referee.Types.Stage.NormalFirstHalf : Referee.Types.Stage.NormalSecondHalf,
            PacketTimestamp: mismatch == "old_packet" ? 210ul : 220ul,
            BlueScore: mismatch == "changed_score" ? 2u : 1u, YellowScore: 0);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.NormalStart,
            GameControllerMatchPhase.Kickoff, stage, BlueScore: udp.BlueScore, YellowScore: 0,
            CommandForTeam: "UNKNOWN", PhaseForTeam: mismatch == "wrong_team" ? "YELLOW" : "BLUE");
        await fixture.ObserveAsync(new(22, udp, "NormalStart", "Kickoff", stage, null, api), CancellationToken.None);
        Assert.True(fixture.HasUnconfirmedPlacement);
    }

    private static async Task<SimulatorBallPlacementFixture> PendingSecondHalfPlacementAsync(
        GameControllerContinuationState progression)
    {
        var identity = new MatchParticipantResourceEvidence(
            "simulator", "Running", "Healthy", "simulator", new string('a', 64), "run-a");
        var readiness = new CurrentSimulatorReadinessProbe(new(DateTimeOffset.UtcNow, [identity]));
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(),
            new SequenceControlClient(BlockedBlueSecondHalfKickoff(), progression));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, new RecordingSimulatorControlClient(),
            identity, new(Referee.Types.Command.NormalStart, 19, Stage: Referee.Types.Stage.NormalFirstHalf,
                BlueScore: 1, YellowScore: 0));
        await fixture.ObserveAsync(new(20,
            new(Referee.Types.Command.Halt, 20, Stage: Referee.Types.Stage.NormalHalfTime,
                PacketTimestamp: 200, BlueScore: 1, YellowScore: 0),
            "Stop", "Stop", "NORMAL_HALF_TIME", null,
            new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "NORMAL_HALF_TIME",
                BlueScore: 1, YellowScore: 0)), CancellationToken.None);
        await fixture.ObserveAsync(new(21,
            new(Referee.Types.Command.Stop, 20, Stage: Referee.Types.Stage.NormalSecondHalfPre,
                PacketTimestamp: 210, BlueScore: 1, YellowScore: 0,
                NextCommand: Referee.Types.Command.PrepareKickoffBlue),
            "Stop", "Stop", "NORMAL_SECOND_HALF_PRE", null, BlueSecondHalfKickoffApi()), CancellationToken.None);
        Assert.True(fixture.HasUnconfirmedPlacement);
        return fixture;
    }

    private static GameControllerContinuationState BlockedBluePenalty() => new(
        "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(24),
        [new("NEXT_COMMAND", "BLUE", "BLOCKED", true,
            ["Ball is 3.96 m (>1.00 m) away from placement pos", "Ball is outside of field: x: -1.28 m, y: -3.28 m"])],
        "PENALTY", "BLUE", 0, 0, -3.5f, 0);

    private static GameControllerContinuationState ReadyBluePenalty() => new(
        "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(24),
        [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false, [])],
        "PENALTY", "BLUE", 0, 0, -3.5f, 0);

    private static GameControllerContinuationState ProgressedBluePenalty() => new(
        "NormalStart", "Penalty", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(22), [],
        "NORMAL_START", "BLUE", 0, 0, -3.5f, 0);
    private static RefereeCommandSnapshot ScoreSnapshot() => new(
        Referee.Types.Command.Stop, 11, Stage: Referee.Types.Stage.NormalFirstHalf,
        PacketTimestamp: 110, BlueScore: 1, YellowScore: 0,
        NextCommand: Referee.Types.Command.PrepareKickoffYellow);

    private static GameControllerMatchSnapshot CurrentApiSnapshot() => new(
        GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "NORMAL_FIRST_HALF",
        NextCommand: "KICKOFF", NextCommandForTeam: "YELLOW", BlueScore: 1,
        YellowScore: 0, PlacementX: 0, PlacementY: 0);

    private static GameControllerContinuationState BlockedKickoff() => new(
        "Stop", "Stop", "NORMAL_FIRST_HALF", null,
        [new("NEXT_COMMAND", "YELLOW", "BLOCKED", true,
            ["Ball is 3.72 m (>1.00 m) away from placement pos"])],
        "KICKOFF", "YELLOW", 1, 0, 0, 0);

    private static GameControllerContinuationState ReadyKickoff() => new(
        "Stop", "Stop", "NORMAL_FIRST_HALF", null,
        [new("NEXT_COMMAND", "YELLOW", "READY_AUTO", false, [])],
        "KICKOFF", "YELLOW", 1, 0, 0, 0);

    private static GameControllerMatchSnapshot BlueSecondHalfKickoffApi() => new(
        GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "NORMAL_SECOND_HALF_PRE",
        NextCommand: "KICKOFF", NextCommandForTeam: "BLUE", BlueScore: 1, YellowScore: 0,
        PlacementX: 0, PlacementY: 0);

    private static GameControllerContinuationState BlockedBlueSecondHalfKickoff() => new(
        "Stop", "Stop", "NORMAL_SECOND_HALF_PRE", null,
        [new("NEXT_COMMAND", "BLUE", "BLOCKED", true,
            ["Ball is 2.55 m (>1.00 m) away from placement pos"])],
        "KICKOFF", "BLUE", 1, 0, 0, 0);

    private static GameControllerContinuationState ReadyBlueSecondHalfKickoff() => new(
        "Stop", "Stop", "NORMAL_SECOND_HALF_PRE", null,
        [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false, [])],
        "KICKOFF", "BLUE", 1, 0, 0, 0);

    private sealed class CurrentSimulatorReadinessProbe(MatchParticipantStatusEvidence evidence)
        : IMatchControllerReadinessProbe
    {
        public TimeSpan ReadinessTimeout { get; } = TimeSpan.FromSeconds(30);

        public Task<MatchControllerReadiness> WaitForInitialReadinessAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<MatchControllerReadiness> ReadFinalReadinessAsync(
            RefereeCommandSnapshot finalSnapshot, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<MatchParticipantStatusEvidence?> ReadCurrentParticipantEvidenceAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<MatchParticipantStatusEvidence?>(evidence);
        }
    }

    private sealed class SequenceCurrentSimulatorReadinessProbe(
        params MatchParticipantStatusEvidence?[] evidenceSnapshots) : IMatchControllerReadinessProbe
    {
        private int index;

        public int ReadCalls => index;
        public TimeSpan ReadinessTimeout { get; } = TimeSpan.FromSeconds(30);

        public Task<MatchControllerReadiness> WaitForInitialReadinessAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<MatchControllerReadiness> ReadFinalReadinessAsync(
            RefereeCommandSnapshot finalSnapshot, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<MatchParticipantStatusEvidence?> ReadCurrentParticipantEvidenceAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = evidenceSnapshots[Math.Min(index++, evidenceSnapshots.Length - 1)];
            return Task.FromResult(snapshot);
        }
    }

    private sealed class RecordingSimulatorControlClient : ISimulatorBallControlClient
    {
        public List<(float X, float Y)> Placements { get; } = [];
        public int SendCalls => Placements.Count;
        public int InitialSetupCalls { get; private set; }

        public Task SendBallToPositionAsync(float x, float y, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Placements.Add((x, y));
            return Task.CompletedTask;
        }

        public Task<SimulatorSetupDispatchReceipt> SendInitialOwnHalfSetupAsync(
            bool blueTeamOnPositiveHalf,
            CancellationToken sendCancellationToken,
            CancellationToken observationCancellationToken)
        {
            sendCancellationToken.ThrowIfCancellationRequested();
            InitialSetupCalls++;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new SimulatorSetupDispatchReceipt(
                "test-request", "127.0.0.1", 10300, 0, string.Empty, now, now));
        }
    }

    private sealed class SequenceControlClient(params GameControllerContinuationState?[] states)
        : IGameControllerControlClient
    {
        private int index;

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(index < states.Length ? states[index++] : states[^1]);
        }

        public Task<bool?> ReadAutoContinueAsync(CancellationToken cancellationToken) => Task.FromResult<bool?>(true);
        public Task<bool> SetAutoContinueAsync(bool enabled, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EmptyRefereeSource : IRefereeCommandSource
    {
        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter, CancellationToken cancellationToken) =>
            ValueTask.FromException<RefereeCommandSnapshot>(new NotSupportedException());
    }
}
