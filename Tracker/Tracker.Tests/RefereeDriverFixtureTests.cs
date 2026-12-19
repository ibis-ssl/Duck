using System.Net.WebSockets;
using Duck.Testing.RefereeDriver;

namespace Tracker.Tests;

public sealed class RefereeDriverFixtureTests
{
    [Theory]
    [InlineData(Referee.Types.Command.PrepareKickoffYellow, "YELLOW", 4, Referee.Types.Command.PrepareKickoffYellow, 4)]
    [InlineData(Referee.Types.Command.PrepareKickoffBlue, "BLUE", 5, Referee.Types.Command.PrepareKickoffBlue, 5)]
    [InlineData(Referee.Types.Command.PrepareKickoffYellow, "YELLOW", 4, Referee.Types.Command.NormalStart, 2)]
    [InlineData(Referee.Types.Command.PrepareKickoffBlue, "BLUE", 5, Referee.Types.Command.NormalStart, 2)]
    public async Task DriveToActiveAsyncAcceptsPinnedAndLinuxPreparePacketVariantsForEitherKickoffTeam(
        Referee.Types.Command prepareCommand,
        string expectedTeam,
        int expectedCommandWireValue,
        Referee.Types.Command nextCommand,
        int expectedNextCommandWireValue)
    {
        Assert.Equal(expectedCommandWireValue, (int)prepareCommand);
        Assert.Equal(expectedNextCommandWireValue, (int)nextCommand);

        var preparation = new RefereeCommandSnapshot(prepareCommand, 4,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 400,
            BlueScore: 1, YellowScore: 2, NextCommand: nextCommand);
        var active = preparation with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 5,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp = 500,
        };
        var observation = KickoffObservation(1, preparation);
        Assert.Equal(expectedTeam, observation.ApiSnapshot?.NextCommandForTeam);
        var client = new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(
            new FakeRefereeCommandSource(
                new(Referee.Types.Command.Stop, 3, Stage: Referee.Types.Stage.NormalFirstHalfPre,
                    PacketTimestamp: 300), preparation, active),
            client,
            new ExhaustingLifecycleObservationSource(observation));

        var result = await fixture.DriveToActiveAsync(CancellationToken.None);

        Assert.Equal(Referee.Types.Command.NormalStart, result.Command);
        Assert.Equal([GameControllerContinueAction.NextCommand, GameControllerContinueAction.NormalStart], client.Actions);
    }

    [Theory]
    [InlineData("team")]
    [InlineData("linux-team")]
    [InlineData("stage")]
    [InlineData("score")]
    public async Task DriveToActiveAsyncWaitsForMatchingFreshKickoffApiState(string mismatch)
    {
        var linuxWireVariant = mismatch == "linux-team";
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 8,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 800,
            BlueScore: 1, YellowScore: 2,
            NextCommand: linuxWireVariant ? Referee.Types.Command.NormalStart : Referee.Types.Command.PrepareKickoffYellow);
        var active = preparation with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 9,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp = 900,
        };
        var valid = KickoffObservation(2, preparation with { PacketTimestamp = 802 });
        var api = valid.ApiSnapshot!;
        var mismatchedApi = mismatch switch
        {
            "team" or "linux-team" => api with
            {
                NextCommandForTeam = "BLUE",
                CommandForTeam = "BLUE",
                PhaseForTeam = "BLUE",
            },
            "stage" => api with { Stage = "NORMAL_SECOND_HALF_PRE" },
            "score" => api with { BlueScore = 0 },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch)),
        };
        var mismatched = valid with
        {
            RequestSequence = 1,
            ApiSnapshot = mismatchedApi,
            ApiStage = mismatchedApi.Stage,
        };
        var client = new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(
            new FakeRefereeCommandSource(
                new(Referee.Types.Command.Stop, 7, Stage: Referee.Types.Stage.NormalFirstHalfPre,
                    PacketTimestamp: 700), preparation, active),
            client,
            new SequenceLifecycleObservationSource(mismatched, valid));

        var result = await fixture.DriveToActiveAsync(CancellationToken.None);

        Assert.Equal(Referee.Types.Command.NormalStart, result.Command);
        Assert.Equal(1, client.ReadCount);
        Assert.Equal([GameControllerContinueAction.NextCommand, GameControllerContinueAction.NormalStart], client.Actions);
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("packet")]
    [InlineData("wrong-pair")]
    public async Task DriveToActiveAsyncRejectsStaleOrDifferentPreparationEvidence(string mismatch)
    {
        var preparationNextCommand = mismatch == "wrong-pair"
            ? Referee.Types.Command.PrepareKickoffBlue
            : Referee.Types.Command.PrepareKickoffYellow;
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 8,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 800,
            BlueScore: 1, YellowScore: 2, NextCommand: preparationNextCommand);
        var active = preparation with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 9,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp = 900,
        };
        var observation = KickoffObservation(mismatch == "sequence" ? 0 : 1, preparation with
        {
            PacketTimestamp = mismatch == "packet" ? 799UL : 801UL,
            NextCommand = preparationNextCommand,
        });
        var client = new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(
            new FakeRefereeCommandSource(
                new(Referee.Types.Command.Stop, 7, Stage: Referee.Types.Stage.NormalFirstHalfPre,
                    PacketTimestamp: 700), preparation, active),
            client,
            new ExhaustingLifecycleObservationSource(observation));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.DriveToActiveAsync(CancellationToken.None));

        Assert.Contains(mismatch switch
        {
            "sequence" => "sequence did not advance",
            "packet" => "preparation context changed",
            _ => "Unexpected additional lifecycle observation request",
        },
            failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.NextCommand], client.Actions);
    }

    [Fact]
    public async Task DriveToActiveAsyncContinuesDirectlyFromInitialStop()
    {
        var source = new FakeRefereeCommandSource(
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100),
            new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 2,
                YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
                NextCommand: Referee.Types.Command.PrepareKickoffBlue),
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 3,
                YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 300));
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 2,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var client = new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(source, client,
            new SequenceLifecycleObservationSource(KickoffObservation(1, preparation)));

        var active = await fixture.DriveToActiveAsync(CancellationToken.None);

        Assert.Equal(Referee.Types.Command.NormalStart, active.Command);
        Assert.Equal([GameControllerContinueAction.NextCommand, GameControllerContinueAction.NormalStart], client.Actions);
    }

    [Fact]
    public async Task DriveToActiveAsyncObservesOfficialBallPlacementBeforePreparation()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100);
        var placement = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 2,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            DesignatedPositionX: 0.25f, DesignatedPositionY: -0.5f);
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 3,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 300,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var active = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 4,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 400);
        var placementApi = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF_PRE",
            CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW", PlacementX: 0.25f, PlacementY: -0.5f);
        var placementObservation = new RefereeLifecycleObservation(1, placement,
            "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF_PRE", null, placementApi);
        var fixture = new RefereeDriverFixture(
            new FakeRefereeCommandSource(stop, placement, preparation, active),
            new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO")),
            new SequenceLifecycleObservationSource(placementObservation, KickoffObservation(2, preparation)));
        var observed = new List<RefereeCommandSnapshot>();
        var loopRecords = new List<RefereeLoopDecisionRecord>();

        var result = await fixture.DriveToActiveAsync(CancellationToken.None,
            observeLifecycle: (observation, _) =>
            {
                observed.Add(observation.Udp);
                return Task.CompletedTask;
            }, onLoopDecision: loopRecords.Add);

        Assert.Equal(Referee.Types.Command.NormalStart, result.Command);
        Assert.Equal([placement], observed);
        var lifecycleWait = Assert.Single(loopRecords, record => record.LoopName == "start_preparation" && record.Iteration == 1);
        Assert.Equal(0, lifecycleWait.PreviousRequestSequence);
        Assert.Equal(1u, lifecycleWait.PreviousCommandCounter);
        var udpWait = Assert.Single(loopRecords, record => record.LoopName == "start_preparation" && record.Iteration == 2);
        Assert.Null(udpWait.PreviousRequestSequence);
        Assert.Equal(2u, udpWait.PreviousCommandCounter);
    }

    [Fact]
    public async Task DriveToActiveAsyncRejectsBallPlacementWithoutMatchedControllerState()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100);
        var placement = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 2,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200);
        var mismatchedApi = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF_PRE",
            CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        var observation = new RefereeLifecycleObservation(1, placement,
            "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF_PRE", null, mismatchedApi);
        var control = new LifecycleControlClient();
        var fixture = new RefereeDriverFixture(
            new FakeRefereeCommandSource(stop, placement), control,
            new SequenceLifecycleObservationSource(observation));
        var callbackInvoked = false;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.DriveToActiveAsync(CancellationToken.None,
                observeLifecycle: (_, _) =>
                {
                    callbackInvoked = true;
                    return Task.CompletedTask;
                }));

        Assert.Contains("Could not match official", failure.Message, StringComparison.Ordinal);
        Assert.False(callbackInvoked);
        Assert.Equal([GameControllerContinueAction.NextCommand], control.Actions);
    }

    [Theory]
    [InlineData("FreeKick", "YELLOW")]
    [InlineData("Running", "UNKNOWN")]
    public async Task WaitForDirectFreeAfterStopAsyncObservesOfficialPlacementBeforeDirectFree(
        string apiPhaseName,
        string apiPhaseTeam)
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 4,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 400,
            NextCommand: Referee.Types.Command.DirectFreeYellow);
        var placement = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 5,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500);
        var active = new RefereeCommandSnapshot(Referee.Types.Command.DirectFreeYellow, 6,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 600);
        var placementApi = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF", NextCommand: "DIRECT",
            NextCommandForTeam: "YELLOW", CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");
        var directApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Direct,
            Enum.Parse<GameControllerMatchPhase>(apiPhaseName), "NORMAL_FIRST_HALF",
            CommandForTeam: "YELLOW", PhaseForTeam: apiPhaseTeam);
        var placementObservation = new RefereeLifecycleObservation(1, placement, "BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, placementApi);
        var directObservation = new RefereeLifecycleObservation(2, active, "Direct", apiPhaseName,
            "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(5), directApi);
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Direct", apiPhaseName, "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(5), [], null, null, 0, 0));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(placementObservation, directObservation));
        var observedCommands = new List<Referee.Types.Command>();

        var result = await fixture.WaitForDirectFreeAfterStopAsync(stop, CancellationToken.None,
            (observation, _) =>
            {
                observedCommands.Add(observation.Udp.Command);
                return Task.CompletedTask;
            });

        Assert.Equal(Referee.Types.Command.DirectFreeYellow, result.Command);
        Assert.Equal(
            [Referee.Types.Command.BallPlacementYellow, Referee.Types.Command.DirectFreeYellow],
            observedCommands);
        Assert.Empty(control.Actions);
    }

    [Fact]
    public async Task WaitForMotionWhileActiveAsyncAcceptsDirectFreeCommand()
    {
        var directFree = new RefereeCommandSnapshot(Referee.Types.Command.DirectFreeYellow, 5,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500);

        var result = await RefereeDriverFixture.WaitForMotionWhileActiveAsync(
            new BlockingRefereeCommandSource(), directFree, TimeSpan.FromSeconds(1),
            _ => Task.FromResult("motion observed"), CancellationToken.None);

        Assert.Equal("motion observed", result);
    }

    [Fact]
    public async Task DriveToActiveAsyncResumesFromHaltThenAdvancesFromStop()
    {
        var source = new FakeRefereeCommandSource(
            new RefereeCommandSnapshot(Referee.Types.Command.Halt, 10,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100),
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 11,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 110),
            new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 12,
                YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
                NextCommand: Referee.Types.Command.PrepareKickoffBlue),
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 13,
                YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 300));
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 12,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var client = new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(source, client,
            new SequenceLifecycleObservationSource(KickoffObservation(1, preparation)));
        var loopRecords = new List<RefereeLoopDecisionRecord>();

        RefereeCommandSnapshot? stoppedAtCallback = null;
        await fixture.DriveToActiveAsync(CancellationToken.None, (stop, _) =>
        {
            stoppedAtCallback = stop;
            Assert.Equal([GameControllerContinueAction.ResumeFromHalt], client.Actions);
            return Task.CompletedTask;
        }, onLoopDecision: loopRecords.Add);

        Assert.Equal(11u, stoppedAtCallback?.CommandCounter);
        Assert.Equal(Referee.Types.Command.Stop, stoppedAtCallback?.Command);
        Assert.Equal(
            ["ResumeFromHalt", "NextCommand", "NormalStart"],
            client.Actions.Select(action => action.ToString()));
        Assert.Equal("completed", Assert.Single(Assert.Single(loopRecords,
            record => record.LoopName == "start_initial" && record.Iteration == 2).Operations!).Outcome);
        Assert.Equal("completed", Assert.Single(Assert.Single(loopRecords,
            record => record.LoopName == "next_command_send").Operations!).Outcome);
        Assert.Equal("completed", Assert.Single(Assert.Single(loopRecords,
            record => record.LoopName == "start_initial" && record.Iteration == 3).Operations!).Outcome);
        Assert.Equal("completed", Assert.Single(Assert.Single(loopRecords,
            record => record.LoopName == "normal_start_send").Operations!).Outcome);
        Assert.All(loopRecords.SelectMany(record => record.Operations ?? []),
            operation => Assert.Equal("completed", operation.Outcome));
    }

    [Fact]
    public async Task DriveToActiveAsyncUsesNormalStartAfterPreparationCommand()
    {
        var source = new FakeRefereeCommandSource(
            new RefereeCommandSnapshot(Referee.Types.Command.Halt, 20,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100),
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 21,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 110),
            new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 22,
                YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
                NextCommand: Referee.Types.Command.PrepareKickoffYellow),
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 23,
                YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 300));
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 22,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            NextCommand: Referee.Types.Command.PrepareKickoffYellow);
        var client = new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(source, client,
            new SequenceLifecycleObservationSource(KickoffObservation(1, preparation)));

        await fixture.DriveToActiveAsync(CancellationToken.None);

        Assert.Equal(
            [GameControllerContinueAction.ResumeFromHalt, GameControllerContinueAction.NextCommand, GameControllerContinueAction.NormalStart],
            client.Actions);
    }

    [Fact]
    public async Task DriveToActiveAsyncWaitsForCurrentNormalStartReadyAutoAction()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100);
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 2,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var active = preparation with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 3,
            PacketTimestamp = 300,
        };
        var source = new FakeRefereeCommandSource(stop, preparation, active);
        var observations = new SequenceLifecycleObservationSource(
            KickoffObservation(1, preparation with { PacketTimestamp = 201 }),
            KickoffObservation(2, preparation with { PacketTimestamp = 202 }),
            KickoffObservation(3, preparation with { PacketTimestamp = 203 }));
        var client = new LifecycleControlClient(
            KickoffContinuation(preparation, "READY_MANUAL"),
            KickoffContinuation(preparation, "READY_MANUAL"),
            KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(source, client, observations);
        var loopRecords = new List<RefereeLoopDecisionRecord>();

        var result = await fixture.DriveToActiveAsync(CancellationToken.None, onLoopDecision: loopRecords.Add);

        Assert.Equal(Referee.Types.Command.NormalStart, result.Command);
        Assert.Equal(3, client.ReadCount);
        Assert.Equal([GameControllerContinueAction.NextCommand, GameControllerContinueAction.NormalStart],
            client.Actions);
        Assert.Equal(["initial_stop_received", "preparation_received", "normal_start_received"],
            loopRecords.Where(record => record.LoopName is "start_initial" or "start_preparation")
                .Select(record => record.Decision));
        var readinessRecords = loopRecords.Where(record => record.LoopName == "normal_start_readiness").ToArray();
        Assert.Equal(3, readinessRecords.Length);
        Assert.Equal(["continue_normal_start_not_ready", "continue_normal_start_not_ready", "normal_start_ready_auto"],
            readinessRecords.Select(record => record.Decision));
        Assert.All(readinessRecords, record => Assert.Equal(preparation, record.ComparisonSnapshot));
        Assert.Equal([1L, 2L, 3L], readinessRecords.Select(record => record.LifecycleObservation!.RequestSequence));
        Assert.Equal(["READY_MANUAL", "READY_MANUAL", "READY_AUTO"], readinessRecords.Select(record =>
            record.ContinuationState!.ContinueActions.Single().State));
    }

    [Fact]
    public async Task DriveToActiveAsyncDoesNotRecordAcquisitionTimeForFailedKickoffContinuationRead()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100);
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 2,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var active = preparation with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 3,
            PacketTimestamp = 300,
        };
        var readAt = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
        var control = new LifecycleControlClient(null, KickoffContinuation(preparation, "READY_AUTO"))
        {
            ReadAcquiredAtUtc = readAt,
            ReadFailureAtUtc = readAt.AddMilliseconds(-5),
            ReadDiagnosticKind = GameControllerStateReadDiagnosticKind.MalformedJson,
        };
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(stop, preparation, active), control,
            new SequenceLifecycleObservationSource(
                KickoffObservation(1, preparation with { PacketTimestamp = 201 }),
                KickoffObservation(2, preparation with { PacketTimestamp = 202 })));
        var records = new List<RefereeLoopDecisionRecord>();

        var result = await fixture.DriveToActiveAsync(CancellationToken.None, onLoopDecision: records.Add);

        Assert.Equal(Referee.Types.Command.NormalStart, result.Command);
        var failedRead = Assert.Single(records, record => record.LoopName == "normal_start_readiness" &&
            record.Iteration == 1);
        Assert.Null(failedRead.ContinuationState);
        Assert.Null(failedRead.ContinuationReadAtUtc);
        Assert.Equal(readAt.AddMilliseconds(-5), failedRead.ContinuationReadFailureAtUtc);
        Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson,
            failedRead.ContinuationReadDiagnosticKind);
        var successfulRead = Assert.Single(records, record => record.LoopName == "normal_start_readiness" &&
            record.Iteration == 2);
        Assert.Equal(readAt, successfulRead.ContinuationReadAtUtc);
    }

    [Fact]
    public async Task DriveToActiveAsyncCarriesContinuationApiFailureBoundaryIntoKickoffLoopRecord()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100);
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 2,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var active = preparation with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 3,
            PacketTimestamp = 300,
        };
        const string readyKickoff =
            """{"matchState":{"command":{"type":"KICKOFF","forTeam":"YELLOW"},"gameState":{"type":"KICKOFF"},"stage":"NORMAL_FIRST_HALF_PRE","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}},"nextCommand":{"type":"KICKOFF","forTeam":"BLUE"}},"gcState":{"continueActions":[{"type":"NORMAL_START","forTeam":"UNKNOWN","state":"READY_AUTO","continuationIssues":[]}]}}""";
        var failedSocket = new GameControllerStateClientTests.RecordingWebSocket(
            TimeSpan.FromMilliseconds(100), "{");
        var readySocket = new GameControllerStateClientTests.RecordingWebSocket(
            TimeSpan.FromMilliseconds(100), readyKickoff);
        var control = new WebSocketSequenceControlClient(failedSocket, readySocket);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(stop, preparation, active), control,
            new SequenceLifecycleObservationSource(
                KickoffObservation(1, preparation with { PacketTimestamp = 201 }),
                KickoffObservation(2, preparation with { PacketTimestamp = 202 })));
        var records = new List<RefereeLoopDecisionRecord>();

        var result = await fixture.DriveToActiveAsync(CancellationToken.None, onLoopDecision: records.Add);

        Assert.Equal(Referee.Types.Command.NormalStart, result.Command);
        var failedRead = Assert.Single(records, record => record.LoopName == "normal_start_readiness" &&
            record.Iteration == 1);
        Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson,
            failedRead.ContinuationReadDiagnosticKind);
        Assert.Null(failedRead.ContinuationReadAtUtc);
        Assert.NotNull(failedRead.ContinuationReadFailureAtUtc);
        Assert.NotNull(failedSocket.CloseCompletedAtUtc);
        Assert.True(failedRead.ContinuationReadFailureAtUtc < failedSocket.CloseCompletedAtUtc);
        var successfulRead = Assert.Single(records, record => record.LoopName == "normal_start_readiness" &&
            record.Iteration == 2);
        Assert.NotNull(successfulRead.ContinuationReadAtUtc);
        Assert.NotNull(readySocket.CloseCompletedAtUtc);
        Assert.True(successfulRead.ContinuationReadAtUtc < readySocket.CloseCompletedAtUtc);
    }

    [Fact]
    public async Task DriveToActiveAsyncRecordsNormalStartSendFailureAsUnknownOutcome()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100);
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 2,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var source = new FakeRefereeCommandSource(stop, preparation);
        var client = new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO"))
        {
            SendException = new IOException("synthetic NORMAL_START send failure"),
            FailAction = GameControllerContinueAction.NormalStart,
        };
        var fixture = new RefereeDriverFixture(source, client,
            new SequenceLifecycleObservationSource(KickoffObservation(1, preparation)));
        var records = new List<RefereeLoopDecisionRecord>();

        await Assert.ThrowsAsync<IOException>(() => fixture.DriveToActiveAsync(
            CancellationToken.None, onLoopDecision: records.Add));

        var send = Assert.Single(records, record => record.LoopName == "normal_start_send");
        Assert.Equal("send_outcome_unknown", send.Decision);
        Assert.Equal(nameof(IOException), send.FailureType);
        Assert.Equal("send_continue_action", send.OperationName);
        Assert.Equal(nameof(GameControllerContinueAction.NormalStart), send.CandidateAction);
    }

    [Fact]
    public async Task DriveToActiveAsyncRecordsUdpWaitAtCounter41WithoutLifecycleSequence()
    {
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.Halt, 41,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100);
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 42,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200);
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 43,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 300,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var active = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 44,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 400);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(initial, stop, preparation, active),
            new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO")),
            new SequenceLifecycleObservationSource(KickoffObservation(1, preparation)));
        var records = new List<RefereeLoopDecisionRecord>();

        await fixture.DriveToActiveAsync(CancellationToken.None, onLoopDecision: records.Add);

        var udpWait = Assert.Single(records, record => record.LoopName == "start_initial" && record.Iteration == 3);
        Assert.Null(udpWait.PreviousRequestSequence);
        Assert.Equal(41u, udpWait.PreviousCommandCounter);
    }

    [Fact]
    public async Task DriveToActiveAsyncRecordsUdpWaitAtCounter71WithoutLifecycleSequence()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 71,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 710);
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 72,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 720,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var active = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 73,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 730);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(stop, preparation, active),
            new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO")),
            new SequenceLifecycleObservationSource(KickoffObservation(1, preparation)));
        var records = new List<RefereeLoopDecisionRecord>();

        await fixture.DriveToActiveAsync(CancellationToken.None, onLoopDecision: records.Add);

        var udpWait = Assert.Single(records, record => record.LoopName == "start_preparation");
        Assert.Null(udpWait.PreviousRequestSequence);
        Assert.Equal(71u, udpWait.PreviousCommandCounter);
    }

    [Fact]
    public async Task DriveToActiveAsyncRecordsNextCommandSendFailureAsUnknownOutcome()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 71,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 710);
        var control = new LifecycleControlClient { SendException = new IOException("NEXT_COMMAND send failed") };
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(stop), control);
        var records = new List<RefereeLoopDecisionRecord>();

        await Assert.ThrowsAsync<IOException>(() => fixture.DriveToActiveAsync(
            CancellationToken.None, onLoopDecision: records.Add));

        var send = Assert.Single(records, record => record.LoopName == "next_command_send");
        Assert.Equal("send_continue_action", send.OperationName);
        Assert.Equal(nameof(GameControllerContinueAction.NextCommand), send.CandidateAction);
        Assert.Equal("send_outcome_unknown", send.Decision);
        Assert.Equal([GameControllerContinueAction.NextCommand], control.Actions);
    }

    [Fact]
    public async Task DriveToActiveAsyncRecordsResumeFromHaltSendFailureAsUnknownOutcome()
    {
        var halt = new RefereeCommandSnapshot(Referee.Types.Command.Halt, 41,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 410);
        var control = new LifecycleControlClient { SendException = new IOException("RESUME_FROM_HALT send failed") };
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(halt), control);
        var records = new List<RefereeLoopDecisionRecord>();

        await Assert.ThrowsAsync<IOException>(() => fixture.DriveToActiveAsync(
            CancellationToken.None, onLoopDecision: records.Add));

        var send = Assert.Single(records, record => record.LoopName == "start_initial" && record.Iteration == 2);
        Assert.Equal("send_continue_action", send.OperationName);
        Assert.Equal(nameof(GameControllerContinueAction.ResumeFromHalt), send.CandidateAction);
        Assert.Equal("send_outcome_unknown", send.Decision);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    [Fact]
    public async Task DriveToActiveAsyncRejectsForceStartWithoutObservedPreparation()
    {
        var source = new FakeRefereeCommandSource(
            new RefereeCommandSnapshot(Referee.Types.Command.Halt, 30),
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 31),
            new RefereeCommandSnapshot(Referee.Types.Command.ForceStart, 32));
        var client = new RecordingGameControllerControlClient();
        var fixture = new RefereeDriverFixture(source, client);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.DriveToActiveAsync(CancellationToken.None));

        Assert.Contains("PREPARE_KICKOFF", failure.Message, StringComparison.Ordinal);
        Assert.Equal(
            [GameControllerContinueAction.ResumeFromHalt, GameControllerContinueAction.NextCommand],
            client.Actions);
    }

    [Fact]
    public async Task DriveToActiveAsyncRejectsRegressingRefereeCounter()
    {
        var source = new FakeRefereeCommandSource(
            new RefereeCommandSnapshot(Referee.Types.Command.Halt, 30),
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 29));
        var client = new RecordingGameControllerControlClient();
        var fixture = new RefereeDriverFixture(source, client);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.DriveToActiveAsync(CancellationToken.None));

        Assert.Contains("was not newer", failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], client.Actions);
    }

    [Fact]
    public async Task DriveToActiveAsyncFailsWhenSecondContinueActionDoesNotReachActiveCommand()
    {
        var source = new FakeRefereeCommandSource(
            new RefereeCommandSnapshot(Referee.Types.Command.Halt, 40,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100),
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 41,
                Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 110),
            new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 42,
                YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
                NextCommand: Referee.Types.Command.PrepareKickoffYellow),
            new RefereeCommandSnapshot(Referee.Types.Command.Stop, 43,
                YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 300));
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 42,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            NextCommand: Referee.Types.Command.PrepareKickoffYellow);
        var client = new LifecycleControlClient(KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(source, client,
            new SequenceLifecycleObservationSource(KickoffObservation(1, preparation)));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.DriveToActiveAsync(CancellationToken.None));

        Assert.Equal(1, client.ReadCount);
        Assert.Contains("NORMAL_START", failure.Message, StringComparison.Ordinal);
        Assert.Equal(
            [GameControllerContinueAction.ResumeFromHalt, GameControllerContinueAction.NextCommand, GameControllerContinueAction.NormalStart],
            client.Actions);
    }

    [Fact]
    public async Task ContinueMatchUntilPostGameUsesFreshManualActionsAcrossBothNormalHalves()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 10, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 100);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 11, Referee.Types.Stage.NormalFirstHalf, 101,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.NormalFirstHalf, 102,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(3, Referee.Types.Command.Stop, 13, Referee.Types.Stage.NormalFirstHalf, 103,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1)),
            Observation(4, Referee.Types.Command.Halt, 14, Referee.Types.Stage.NormalHalfTime, 104,
                "Halt", "Halt", "NORMAL_HALF_TIME", TimeSpan.FromSeconds(5)),
            Observation(5, Referee.Types.Command.Halt, 15, Referee.Types.Stage.NormalHalfTime, 105,
                "Halt", "Halt", "NORMAL_HALF_TIME", TimeSpan.FromSeconds(-1)),
            Observation(6, Referee.Types.Command.Stop, 16, Referee.Types.Stage.NormalSecondHalfPre, 106,
                "Stop", "Stop", "NORMAL_SECOND_HALF_PRE", TimeSpan.FromSeconds(45)),
            Observation(7, Referee.Types.Command.NormalStart, 17, Referee.Types.Stage.NormalSecondHalf, 107,
                "NormalStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1)),
            Observation(8, Referee.Types.Command.Stop, 18, Referee.Types.Stage.NormalSecondHalf, 108,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1)),
            Observation(9, Referee.Types.Command.Stop, 19, Referee.Types.Stage.PostGame, 109,
                "Stop", "Stop", "POST_GAME", null));
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25), "RESUME_FROM_HALT"),
            ContinueState("Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1), "NEXT_STAGE"),
            ContinueState("Halt", "Halt", "NORMAL_HALF_TIME", TimeSpan.FromSeconds(-1), "NEXT_STAGE"),
            ContinueState("NormalStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1), "STOP_GAME"),
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1), "END_GAME"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(Referee.Types.Stage.PostGame, result.LastSnapshot.Stage);
        Assert.Equal(
            [GameControllerContinueAction.ResumeFromHalt, GameControllerContinueAction.NextStage,
                GameControllerContinueAction.NextStage, GameControllerContinueAction.StopGame,
                GameControllerContinueAction.EndGame],
            control.Actions);
    }

    [Fact]
    public async Task ContinueMatchAcceptsFreshSameStageStopAfterResumeFromHalt()
    {
        var stage = Referee.Types.Stage.NormalFirstHalf;
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 30, Stage: stage, PacketTimestamp: 300);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 31, stage, 301,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.Stop, 32, stage, 302,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25), "RESUME_FROM_HALT"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal(Referee.Types.Command.Stop, result.LastSnapshot.Command);
        Assert.Equal(32u, result.LastSnapshot.CommandCounter);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    [Fact]
    public async Task ContinueMatchContinuesUntilMaximumAfterFirstInMatchStop()
    {
        var stage = Referee.Types.Stage.NormalFirstHalf;
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 31, stage, 301,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.BallPlacementYellow, 32, stage, 302,
                "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(3, Referee.Types.Command.PrepareKickoffBlue, 33, stage, 303,
                "Kickoff", "Kickoff", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(8)),
            Observation(4, Referee.Types.Command.NormalStart, 34, stage, 304,
                "NormalStart", "Kickoff", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(8)));
        var control = new LifecycleControlClient();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 30, Stage: stage, PacketTimestamp: 300),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.False(result.IsSuccess);
        Assert.Equal(Referee.Types.Command.NormalStart, result.LastSnapshot.Command);
        Assert.Equal(34u, result.LastSnapshot.CommandCounter);
        Assert.Empty(control.Actions);
    }

    [Fact]
    public async Task ContinueMatchContinuesAfterRunningResumesAndStopsAgain()
    {
        var stage = Referee.Types.Stage.NormalFirstHalf;
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 31, stage, 301,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.BallPlacementYellow, 32, stage, 302,
                "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(3, Referee.Types.Command.DirectFreeYellow, 33, stage, 303,
                "Direct", "FreeKick", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(4, Referee.Types.Command.DirectFreeYellow, 34, stage, 304,
                "Direct", "Running", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(5, Referee.Types.Command.Stop, 35, stage, 305,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new LifecycleControlClient();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 30, Stage: stage, PacketTimestamp: 300),
            TimeSpan.FromMilliseconds(250), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal(Referee.Types.Command.Stop, result.LastSnapshot.Command);
        Assert.Equal(35u, result.LastSnapshot.CommandCounter);
        Assert.Empty(control.Actions);
    }

    [Fact]
    public async Task ContinueMatchAcceptsFreshSameStageBallPlacementBlueAfterResumeFromHalt()
    {
        var stage = Referee.Types.Stage.NormalFirstHalf;
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 30, Stage: stage, PacketTimestamp: 300);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 31, stage, 301,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.BallPlacementBlue, 32, stage, 302,
                "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25), "RESUME_FROM_HALT"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal(Referee.Types.Command.BallPlacementBlue, result.LastSnapshot.Command);
        Assert.Equal(32u, result.LastSnapshot.CommandCounter);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    [Fact]
    public async Task ContinueMatchRejectsUnrelatedFreshStateAfterResumeFromHalt()
    {
        var stage = Referee.Types.Stage.NormalFirstHalf;
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 30, Stage: stage, PacketTimestamp: 300);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 31, stage, 301,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.BallPlacementYellow, 32, stage, 302,
                "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25), "RESUME_FROM_HALT"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.Contains("did not produce its required fresh state", failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    [Fact]
    public async Task ContinueMatchRejectsBallPlacementStateWithoutCommandCounterAdvanceAfterResumeFromHalt()
    {
        var stage = Referee.Types.Stage.NormalFirstHalf;
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 30, Stage: stage, PacketTimestamp: 300);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 31, stage, 301,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.BallPlacementBlue, 31, stage, 302,
                "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25), "RESUME_FROM_HALT"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.Contains("did not produce its required fresh state", failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    [Fact]
    public async Task ContinueMatchUntilPostGameDoesNotRepeatResumeWhileSameHaltPersists()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 20, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 200);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 21, Referee.Types.Stage.NormalFirstHalf, 201,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.Halt, 21, Referee.Types.Stage.NormalFirstHalf, 202,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(24)));
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25), "RESUME_FROM_HALT"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    [Fact]
    public async Task ContinueMatchIssuesReadyManualForceStartForStoppedNextCommandEvenWhileClockHasTimeLeft()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            Observation(2, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 502,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            Observation(3, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalSecondHalf, 503,
                "ForceStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17)));
        var control = new LifecycleControlClient(
            new GameControllerContinuationState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN"))
        {
            ReadAcquiredAtUtc = DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
        };
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        var diagnostics = new List<RefereeContinuationDiagnostic>();
        var loopRecords = new List<RefereeLoopDecisionRecord>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None,
            onDiagnostic: diagnostics.Add, onLoopDecision: loopRecords.Add);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal([GameControllerContinueAction.ForceStart], control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_started" &&
            item.Reason == "local_send_started" && item.Udp.CommandCounter == 51 &&
            item.ContinuationState?.ContinueActions.Single().State == "READY_MANUAL");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_returned" &&
            item.Reason == "local_send_completed_no_gc_ack");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_observed" &&
            item.Reason == "fresh_referee_force_start_received" && item.Udp.Command == Referee.Types.Command.ForceStart);
        Assert.Contains(loopRecords[1].ActionEvidence!, evidence => evidence.EventName == "pending_effect" && evidence.Outcome == "not_observed");
        Assert.Contains(loopRecords[2].ActionEvidence!, evidence => evidence.EventName == "pending_effect" && evidence.Outcome == "observed");
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T00:00:00Z"), loopRecords[0].ContinuationReadAtUtc);
    }

    [Fact]
    public async Task ContinueMatchRecordsForceStartLocalSendExceptionWithoutTreatingItAsGcReceipt()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart, ForceStartApiSnapshot());
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"))
        {
            SendException = new IOException("synthetic send failure"),
        };
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));
        var diagnostics = new List<RefereeContinuationDiagnostic>();
        var loopRecords = new List<RefereeLoopDecisionRecord>();

        await Assert.ThrowsAsync<IOException>(() => fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(1), CancellationToken.None, onDiagnostic: diagnostics.Add,
            onLoopDecision: loopRecords.Add));

        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_started");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_exception" &&
            item.Reason == "local_send_outcome_unknown" && item.ErrorType == nameof(IOException));
        Assert.DoesNotContain(diagnostics, item => item.EventName == "force_start_observed");
        var failedLoop = Assert.Single(loopRecords);
        Assert.Equal("send_outcome_unknown", failedLoop.Decision);
        Assert.Equal(nameof(IOException), failedLoop.FailureType);
        Assert.Equal(observation, failedLoop.LifecycleObservation);
        Assert.Equal("FORCE_START", failedLoop.ContinuationState!.ContinueActions.Single().Type);
        Assert.Equal("send_continue_action", failedLoop.OperationName);
        Assert.Equal(nameof(GameControllerContinueAction.ForceStart), failedLoop.CandidateAction);
        Assert.Equal("send_outcome_unknown", failedLoop.Decision);
        Assert.Contains(failedLoop.ActionEvidence!, evidence => evidence.EventName == "initial_candidate_selected" &&
            evidence.Action == nameof(GameControllerContinueAction.ForceStart));
        Assert.Contains(failedLoop.ActionEvidence!, evidence => evidence.EventName == "api_reselected_candidate" &&
            evidence.Action == nameof(GameControllerContinueAction.ForceStart));
        Assert.Contains(failedLoop.ActionEvidence!, evidence => evidence.EventName == "force_start_recheck" &&
            evidence.Outcome == "context_confirmed_after_api_reselection");
        Assert.Contains(failedLoop.ActionEvidence!, evidence => evidence.EventName == "send_result" && evidence.Outcome == "outcome_unknown");
    }

    [Fact]
    public async Task ContinueMatchDistinguishesCallbackAndApiRereadIoExceptionsOnTheSameObservation()
    {
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 50,
            Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart, ForceStartApiSnapshot());

        var callbackRecords = new List<RefereeLoopDecisionRecord>();
        var callbackFixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), new LifecycleControlClient(),
            new SequenceLifecycleObservationSource(observation));
        await Assert.ThrowsAsync<IOException>(() => callbackFixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(1), CancellationToken.None,
            onLoopObservation: (_, _, _) => Task.FromException(new IOException("callback failed")),
            onLoopDecision: callbackRecords.Add));

        var callbackFailure = Assert.Single(callbackRecords);
        Assert.Equal(nameof(IOException), callbackFailure.FailureType);
        Assert.Equal("invoke_loop_observation_callback", callbackFailure.OperationName);
        Assert.Null(callbackFailure.CandidateAction);

        var apiRecords = new List<RefereeLoopDecisionRecord>();
        var apiClient = new LifecycleControlClient { ReadException = new IOException("API reread failed") };
        var apiFixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), apiClient,
            new SequenceLifecycleObservationSource(observation));
        await Assert.ThrowsAsync<IOException>(() => apiFixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(1), CancellationToken.None, onLoopDecision: apiRecords.Add));

        var apiFailure = Assert.Single(apiRecords);
        Assert.Equal(nameof(IOException), apiFailure.FailureType);
        Assert.Equal("read_continuation_state", apiFailure.OperationName);
        Assert.Equal(nameof(GameControllerContinueAction.ForceStart), apiFailure.CandidateAction);
        Assert.Equal(observation, apiFailure.LifecycleObservation);
    }

    [Fact]
    public async Task ContinueMatchRecordsNoFreshForceStartWhenOnlyLocalSendReturns()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart, ForceStartApiSnapshot());
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new BlockingAfterFirstLifecycleObservationSource(observation));
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromMilliseconds(150),
            CancellationToken.None, onDiagnostic: diagnostics.Add);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_returned");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_not_observed_at_timeout" &&
            item.Reason == "no_fresh_force_start_before_match_timeout" && item.RelatedCommandCounter == 51);
        Assert.DoesNotContain(diagnostics, item => item.EventName == "force_start_observed");
    }

    [Fact]
    public async Task ContinueMatchUsesRecheckedNextStageWithoutRecordingForceStartSend()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalFirstHalf, 501,
            "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart, ForceStartApiSnapshot(stage: "NORMAL_FIRST_HALF"));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.Zero,
            [new("NEXT_STAGE", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"))
        {
            SendException = new IOException("synthetic NextStage send failure"),
        };
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new BlockingAfterFirstLifecycleObservationSource(observation));
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        await Assert.ThrowsAsync<IOException>(() => fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(150), CancellationToken.None, onDiagnostic: diagnostics.Add));

        Assert.Equal([GameControllerContinueAction.NextStage], control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_not_selected" &&
            item.Reason == "post_read_selected:NextStage");
        Assert.DoesNotContain(diagnostics, item => item.EventName is "force_start_send_started" or
            "force_start_send_returned" or "force_start_send_exception");
    }

    [Fact]
    public async Task ContinueMatchRecordsForceStartWhenRecheckChangesNextStageToForceStart()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500);
        var observations = new BlockingAfterFirstLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalFirstHalf, 501,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.Zero,
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot(stage: "NORMAL_FIRST_HALF", stageTimeLeft: TimeSpan.Zero)),
            Observation(2, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalFirstHalf, 502,
                "ForceStart", "Running", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(17)));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromMilliseconds(150),
            CancellationToken.None, onDiagnostic: diagnostics.Add);

        Assert.Equal([GameControllerContinueAction.ForceStart], control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_not_selected" &&
            item.Reason == "post_read_selected:ForceStart");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_started");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_returned");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_observed");
    }

    [Fact]
    public async Task ContinueMatchRecordsRecheckedForceStartContextMismatchButStillSends()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500);
        var observations = new BlockingAfterFirstLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalFirstHalf, 501,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.Zero,
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot(stage: "NORMAL_FIRST_HALF", stageTimeLeft: TimeSpan.Zero)),
            Observation(2, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalFirstHalf, 502,
                "ForceStart", "Running", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(17)));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "NORMAL_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromMilliseconds(150),
            CancellationToken.None, onDiagnostic: diagnostics.Add);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal([GameControllerContinueAction.ForceStart], control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_context_mismatch_observed" &&
            item.Reason == "api_force_start_context_mismatch_after_recheck");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_started");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_returned");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_observed");
    }

    [Fact]
    public async Task ContinueMatchForceStartProgressesThroughEndGameToPostGame()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            Observation(2, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalSecondHalf, 502,
                "ForceStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17)),
            Observation(3, Referee.Types.Command.Stop, 53, Referee.Types.Stage.NormalSecondHalf, 503,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero),
            Observation(4, Referee.Types.Command.Stop, 54, Referee.Types.Stage.PostGame, 504,
                "Stop", "PostGame", "POST_GAME", TimeSpan.Zero));
        var control = new LifecycleControlClient(
            new GameControllerContinuationState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN"),
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero, "END_GAME"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        var loopRecords = new List<RefereeLoopDecisionRecord>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(1), CancellationToken.None, onLoopDecision: loopRecords.Add);

        Assert.True(result.IsSuccess);
        Assert.Equal(Referee.Types.Stage.PostGame, result.LastSnapshot.Stage);
        Assert.Equal([GameControllerContinueAction.ForceStart, GameControllerContinueAction.EndGame], control.Actions);
        Assert.Equal(4, loopRecords.Count);
        Assert.Equal(4, loopRecords.Select(record => record.Iteration).Distinct().Count());
        Assert.Equal("post_game_termination", loopRecords[^1].Decision);
        Assert.Equal(Referee.Types.Stage.PostGame, loopRecords[^1].LifecycleObservation!.Udp.Stage);
        Assert.Equal(Referee.Types.Command.Stop, loopRecords[0].ComparisonSnapshot!.Command);
        Assert.Equal(GameControllerContinueAction.ForceStart.ToString(), loopRecords[1].PendingAction);
        Assert.Equal("continue_action_sent", loopRecords[0].Decision);
    }

    [Fact]
    public async Task ContinueMatchFailsWhenForceStartProducesAnUnexpectedRefereeEffect()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            Observation(2, Referee.Types.Command.NormalStart, 52, Referee.Types.Stage.NormalSecondHalf, 502,
                "NormalStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17)));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(1), CancellationToken.None,
                onDiagnostic: diagnostics.Add));

        Assert.Contains("did not produce its required fresh state", failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.ForceStart], control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_observation_mismatch" &&
            item.Reason == "newer_referee_state_was_not_force_start" && item.Udp.CommandCounter == 52);
    }

    [Fact]
    public async Task ContinueMatchRejectsRegressingForceStartEffectAfterManualAction()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            Observation(2, Referee.Types.Command.ForceStart, 50, Referee.Types.Stage.NormalSecondHalf, 500,
                "ForceStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17)));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.Contains("regressed in counter or packet timestamp", failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.ForceStart], control.Actions);
    }

    [Fact]
    public async Task ContinueMatchRejectsForceStartEffectForDifferentStage()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            Observation(2, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalFirstHalf, 502,
                "ForceStart", "Running", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(17)));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.Contains("did not produce its required fresh state", failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.ForceStart], control.Actions);
    }

    [Theory]
    [InlineData(null, "UNKNOWN")]
    [InlineData("NORMAL_START", "UNKNOWN")]
    [InlineData("FORCE_START", "YELLOW")]
    [InlineData("FORCE_START", null)]
    public async Task ContinueMatchWaitsWhenForceStartDoesNotMatchLatestApiContext(
        string? apiNextCommand,
        string? apiNextCommandForTeam)
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart,
            ForceStartApiSnapshot(apiNextCommand, apiNextCommandForTeam));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None,
            onDiagnostic: diagnostics.Add);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_blocked" &&
            item.Reason == "api_force_start_context_mismatch" &&
            item.ContinuationState?.ContinueActions.Single().Type == "FORCE_START");
    }

    [Theory]
    [InlineData("NORMAL_START", "UNKNOWN")]
    [InlineData(null, "UNKNOWN")]
    [InlineData("FORCE_START", null)]
    [InlineData("FORCE_START", "YELLOW")]
    public async Task ContinueMatchWaitsWhenPreSendForceStartReadDisagreesWithObservedApi(
        string? continuationNextCommand,
        string? continuationNextCommandForTeam)
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart, ForceStartApiSnapshot());
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            continuationNextCommand, continuationNextCommandForTeam));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(control.Actions);
    }

    [Theory]
    [InlineData("Stop", "Stop", "NORMAL_FIRST_HALF")]
    [InlineData("Halt", "Halt", "NORMAL_SECOND_HALF")]
    public async Task ContinueMatchWaitsWhenPreSendForceStartReadHasStaleLifecycleContext(
        string contextCommand,
        string contextPhase,
        string contextStage)
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart, ForceStartApiSnapshot());
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            contextCommand, contextPhase, contextStage, TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(control.Actions);
    }

    [Theory]
    [InlineData("BLOCKED", false)]
    [InlineData("READY_AUTO", false)]
    [InlineData("READY_MANUAL", true)]
    public async Task ContinueMatchWaitsWhenForceStartIsNotUnblockedManual(
        string actionState,
        bool hasIssues)
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart, ForceStartApiSnapshot());
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", actionState, hasIssues)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None,
            onDiagnostic: diagnostics.Add);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_blocked" &&
            item.Reason == "force_start_not_ready_manual_or_has_issues" &&
            item.ContinuationState?.ContinueActions.Single().State == actionState);
    }

    [Fact]
    public async Task ContinueMatchWaitsWhenForceStartApiSnapshotIsUnavailable()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observation = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17), Referee.Types.Command.ForceStart);
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(control.Actions);
    }

    [Fact]
    public async Task ContinueMatchUntilPostGameFailsClosedWhenManualActionIsBlocked()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 30, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 300);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 31, Referee.Types.Stage.NormalFirstHalf, 301,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25),
            [new("RESUME_FROM_HALT", "UNKNOWN", "DISABLED", HasContinuationIssues: true)]));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(control.Actions);
    }

    [Fact]
    public async Task ContinueMatchUsesOfferedNextStageAtRoundedZeroAndDoesNotChooseLaterKickoff()
    {
        var stopped = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 80, Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: 800);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 80, Referee.Types.Stage.NormalFirstHalf, 800,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.Zero,
                nextCommand: Referee.Types.Command.ForceStart));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.Zero,
            [new("NEXT_STAGE", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false),
             new("NEXT_COMMAND", "UNKNOWN", "READY_AUTO", HasContinuationIssues: false)],
            NextCommand: "FORCE_START", NextCommandForTeam: "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 79, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 790),
            TimeSpan.FromMilliseconds(40), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal([GameControllerContinueAction.NextStage], control.Actions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinueMatchPersistsMaximumTimeWhenBudgetExpiresDuringControlOperation(bool blockRead)
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 40, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 400);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 41, Referee.Types.Stage.NormalFirstHalf, 401,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new BlockingContinuationControlClient(blockRead);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal(Referee.Types.Command.Halt, result.LastSnapshot.Command);
        Assert.Equal(41u, result.LastSnapshot.CommandCounter);
    }

    [Fact]
    public async Task ContinueMatchPreservesCallerCancellationDuringControlRead()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 50, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 51, Referee.Types.Stage.NormalFirstHalf, 501,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new BlockingContinuationControlClient(blockRead: true);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        using var cancellation = new CancellationTokenSource();

        var continuation = fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(5), cancellation.Token);
        await control.ControlReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => continuation);
    }

    private static RefereeLifecycleObservation Observation(
        long sequence,
        Referee.Types.Command command,
        uint counter,
        Referee.Types.Stage stage,
        ulong packetTimestamp,
        string apiCommand,
        string apiPhase,
        string apiStage,
        TimeSpan? stageTimeLeft,
        Referee.Types.Command? nextCommand = null,
        GameControllerMatchSnapshot? apiSnapshot = null) =>
        new(sequence, new(command, counter, Stage: stage, PacketTimestamp: packetTimestamp, NextCommand: nextCommand),
            apiCommand, apiPhase, apiStage, stageTimeLeft, apiSnapshot);

    private static GameControllerMatchSnapshot ForceStartApiSnapshot(
        string? nextCommand = "FORCE_START",
        string? nextCommandForTeam = "UNKNOWN",
        string stage = "NORMAL_SECOND_HALF",
        TimeSpan? stageTimeLeft = null) =>
        new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, stage,
            stageTimeLeft ?? TimeSpan.FromSeconds(17), nextCommand, nextCommandForTeam);

    private static RefereeLifecycleObservation KickoffObservation(
        long sequence,
        RefereeCommandSnapshot udp)
    {
        const string stage = "NORMAL_FIRST_HALF_PRE";
        var expectedTeam = udp.Command == Referee.Types.Command.PrepareKickoffBlue ? "BLUE" : "YELLOW";
        var api = new GameControllerMatchSnapshot(
            GameControllerCommandKind.Kickoff,
            GameControllerMatchPhase.Kickoff,
            stage,
            TimeSpan.FromSeconds(8),
            "KICKOFF",
            expectedTeam,
            udp.BlueScore,
            udp.YellowScore,
            CommandForTeam: expectedTeam,
            PhaseForTeam: expectedTeam);
        return new(sequence, udp, "Kickoff", "Kickoff", stage, TimeSpan.FromSeconds(8), api);
    }

    private static GameControllerContinuationState KickoffContinuation(
        RefereeCommandSnapshot udp,
        string actionState)
    {
        const string stage = "NORMAL_FIRST_HALF_PRE";
        var expectedTeam = udp.Command == Referee.Types.Command.PrepareKickoffBlue ? "BLUE" : "YELLOW";
        return new("Kickoff", "Kickoff", stage, TimeSpan.FromSeconds(8),
            [new("NORMAL_START", "UNKNOWN", actionState, HasContinuationIssues: false)],
            "KICKOFF", expectedTeam, udp.BlueScore, udp.YellowScore);
    }

    private static GameControllerContinuationState ContinueState(
        string command,
        string phase,
        string stage,
        TimeSpan? stageTimeLeft,
        string action) =>
        new(command, phase, stage, stageTimeLeft,
            [new(action, "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)]);

    private sealed class SequenceLifecycleObservationSource(params RefereeLifecycleObservation[] observations)
        : IRefereeLifecycleObservationSource
    {
        private readonly Queue<RefereeLifecycleObservation> remaining = new(observations);

        public async Task<RefereeLifecycleObservation> WaitForNextAsync(
            long previousRequestSequence,
            CancellationToken cancellationToken)
        {
            if (remaining.TryDequeue(out var observation) && observation.RequestSequence > previousRequestSequence)
                return observation;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The lifecycle observation wait should be canceled at maximum time.");
        }
    }

    private sealed class BlockingAfterFirstLifecycleObservationSource(params RefereeLifecycleObservation[] observations)
        : IRefereeLifecycleObservationSource
    {
        private readonly Queue<RefereeLifecycleObservation> remaining = new(observations);

        public async Task<RefereeLifecycleObservation> WaitForNextAsync(
            long previousRequestSequence,
            CancellationToken cancellationToken)
        {
            if (remaining.TryDequeue(out var observation))
                return observation;

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The canceled observation wait unexpectedly returned.");
        }
    }

    private sealed class ExhaustingLifecycleObservationSource(params RefereeLifecycleObservation[] observations)
        : IRefereeLifecycleObservationSource
    {
        private readonly Queue<RefereeLifecycleObservation> remaining = new(observations);

        public Task<RefereeLifecycleObservation> WaitForNextAsync(
            long previousRequestSequence,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (remaining.TryDequeue(out var observation))
                return Task.FromResult(observation);
            throw new InvalidOperationException("Unexpected additional lifecycle observation request.");
        }
    }

    private sealed class LifecycleControlClient(params GameControllerContinuationState?[] states)
        : IGameControllerControlClient, ITimedGameControllerControlClient
    {
        private readonly Queue<GameControllerContinuationState?> remaining = new(states);
        public List<GameControllerContinueAction> Actions { get; } = [];
        public int ReadCount { get; private set; }
        public Exception? SendException { get; init; }
        public Exception? ReadException { get; init; }
        public GameControllerContinueAction? FailAction { get; init; }
        public DateTimeOffset? ReadAcquiredAtUtc { get; init; }
        public DateTimeOffset? ReadFailureAtUtc { get; init; }
        public GameControllerStateReadDiagnosticKind? ReadDiagnosticKind { get; init; }

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCount++;
            if (ReadException is { } exception)
                return Task.FromException<GameControllerContinuationState?>(exception);
            return Task.FromResult<GameControllerContinuationState?>(
                remaining.TryDequeue(out var state) ? state : null);
        }

        public async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
            CancellationToken cancellationToken)
        {
            var state = await ReadContinuationStateAsync(cancellationToken);
            return state is null
                ? new(null, null, ReadDiagnosticKind, ReadFailureAtUtc)
                : new(state, ReadAcquiredAtUtc ?? DateTimeOffset.UtcNow);
        }

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(action);
            if (SendException is { } exception && (FailAction is null || FailAction == action))
                return Task.FromException(exception);
            return Task.CompletedTask;
        }
    }

    private sealed class WebSocketSequenceControlClient(params WebSocket[] sockets)
        : IGameControllerControlClient, ITimedGameControllerControlClient
    {
        private readonly Queue<WebSocket> remaining = new(sockets);
        private static readonly Uri Endpoint = new("ws://game-controller:8082/api/control");
        public List<GameControllerContinueAction> Actions { get; } = [];

        public async Task<GameControllerContinuationState?> ReadContinuationStateAsync(
            CancellationToken cancellationToken) =>
            (await ReadContinuationStateWithTimingAsync(cancellationToken)).State;

        public Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!remaining.TryDequeue(out var socket))
                throw new InvalidOperationException("No fake continuation WebSocket remains.");
            return new GameControllerStateClient(Endpoint, (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(socket);
            }).ReadContinuationStateWithTimingAsync(cancellationToken);
        }

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingContinuationControlClient(bool blockRead) : IGameControllerControlClient
    {
        public TaskCompletionSource ControlReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
        {
            ControlReadEntered.TrySetResult();
            if (blockRead)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25),
                "RESUME_FROM_HALT");
        }

        public async Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
        {
            if (!blockRead)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class FakeRefereeCommandSource(params RefereeCommandSnapshot[] commands)
        : IRefereeCommandSource
    {
        private readonly Queue<RefereeCommandSnapshot> commands = new(commands);

        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            while (commands.Count > 0)
            {
                var command = commands.Dequeue();
                if (previousCommandCounter is null || command.CommandCounter != previousCommandCounter)
                {
                    return ValueTask.FromResult(command);
                }
            }

            throw new InvalidOperationException("No referee command remains in the fixture.");
        }
    }

    private sealed class BlockingRefereeCommandSource : IRefereeCommandSource
    {
        public async ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The referee wait should be canceled after motion completes.");
        }
    }

    private sealed class RecordingGameControllerControlClient : IGameControllerControlClient
    {
        public List<GameControllerContinueAction> Actions { get; } = [];

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<GameControllerContinuationState?>(null);
        }

        public Task SendContinueActionAsync(
            GameControllerContinueAction action,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }
}
