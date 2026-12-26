using System.Net.WebSockets;
using System.Text.Json;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Fizzy.McapSharp;
using Tracker.Diagnostics.Mcap;
using Duck.Testing.RefereeDriver;
using RecordingWebSocket = Tracker.Tests.RefereeDriverNetworkAdapterTests.RecordingWebSocket;

namespace Tracker.Tests;

/// <summary>審判指令と試合制御の観測を受けて試合を開始・再開する条件と、異常時や期限到達時の判断を検証します。</summary>
public sealed class RefereeDriverFixtureTests
{
    /// <summary>黄・青どちらのキックオフ準備でも、次指令が同じ準備指令または通常開始なら、次指令の要求に続いて通常開始を送ることを確認します。</summary>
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

    /// <summary>キックオフのチーム・ステージ・得点に食い違いがある間は待ち、一致する観測が届いてから通常開始に進むことを確認します。</summary>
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

    /// <summary>観測番号が進まないかパケット時刻が古い場合は拒否し、準備と次指令のチームが異なる場合は追加の観測を求め、いずれも通常開始を送らないことを確認します。</summary>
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

    /// <summary>最初から STOP なら HALT からの再開を要求せず、次指令を要求して青のキックオフ準備から通常開始に進むことを確認します。</summary>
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

    /// <summary>キックオフ準備の前に黄チームの正式な配置指示を一度だけ通知し、その後に通常開始に進むことを確認します。</summary>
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

    /// <summary>UDP の黄チームの配置指示に対し API が青チームを示すと、配置を通知せず次指令の要求だけで失敗することを確認します。</summary>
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

    /// <summary>STOP 後に黄の配置と直接フリーキックを順に通知し、API の局面がフリーキックでもプレー中でも制御操作を送らないことを確認します。</summary>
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

    /// <summary>黄チームの直接フリーキック中は動作の観測結果を受け取れることを確認します。</summary>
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

    /// <summary>HALT の解除後に STOP を通知し、それから次指令の要求と通常開始を順に送ることを確認します。</summary>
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

    /// <summary>HALT の解除と次指令の要求に続き、黄のキックオフ準備後には通常開始を送ることを確認します。</summary>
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

    /// <summary>通常開始が手動可の間は待ち、2回目の読み取りで自動実行可になってから通常開始を一度送ることを確認します。</summary>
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

    /// <summary>キックオフ準備で継続状態の読み取りに失敗した周回に、取得時刻を付けないことを確認します。</summary>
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

    /// <summary>継続状態の取得に失敗した箇所と時刻が、キックオフの周回記録に残ることを確認します。</summary>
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
        var clock = new GameControllerStateClientTests.ReadDiagnosticClock();
        using var failedSocket = new GameControllerStateClientTests.RecordingWebSocket(clock.AdvanceOnClose, "{");
        using var readySocket = new GameControllerStateClientTests.RecordingWebSocket(clock.AdvanceOnClose, readyKickoff);
        var control = new WebSocketSequenceControlClient(clock, failedSocket, readySocket);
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

    /// <summary>試合開始指令の送信が失敗したとき、適用結果を不明のまま記録することを確認します。</summary>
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

    /// <summary>指令番号 41 の UDP 待ちに、未取得の API 観測番号を付けないことを確認します。</summary>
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

    /// <summary>指令番号 71 の UDP 待ちに、未取得の API 観測番号を付けないことを確認します。</summary>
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

    /// <summary>次の指令の送信が失敗したとき、適用結果を不明のまま記録することを確認します。</summary>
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

    /// <summary>停止解除の送信が失敗したとき、適用結果を不明のまま記録することを確認します。</summary>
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

    /// <summary>キックオフ準備を観測せずに強制開始が届くと、準備指令が必要なことを示して試合開始を拒否することを確認します。</summary>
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

    /// <summary>HALT の解除後に指令番号が30から29に戻ると、次指令を要求せずエラーを返すことを確認します。</summary>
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

    /// <summary>通常開始を要求した後に STOP が届くと、通常開始を確認できなかったことを示して失敗することを確認します。</summary>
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

    /// <summary>開始直後の場外では通常の続行処理を使い、試合終了には時計の進行を要求すること。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningOutUsesOrdinaryContinuationAndPostGameStillRequiresClockProgress(bool clockAdvances)
    {
        var kickoff = WindowsDevelopmentMatchTests.WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart).Udp;
        var progress = new RefereeMatchProgress();
        progress.RecordInitialKickoff(kickoff);
        var diagnostics = new WindowsMatchStartDiagnostics();
        var time = new MatchDeadlineClock();
        var deadline = new RefereeMatchDeadline(time, time.GetTimestamp(), TimeSpan.FromSeconds(1));
        var samples = new SequenceLifecycleObservationSource(
            WindowsDevelopmentMatchTests.WindowsRunningSample(210, 3, 45, Referee.Types.Command.Stop),
            WindowsDevelopmentMatchTests.WindowsRunningSample(220, 4, 45, Referee.Types.Command.BallPlacementBlue),
            WindowsDevelopmentMatchTests.WindowsRunningSample(240, 6, 44, Referee.Types.Command.DirectFreeBlue),
            WindowsDevelopmentMatchTests.WindowsRunningSample(250, 6, clockAdvances ? 43 : 44, Referee.Types.Command.DirectFreeBlue),
            Observation(260, Referee.Types.Command.Stop, 7, Referee.Types.Stage.PostGame, 260,
                "Stop", "Stop", "POST_GAME", null) with
            {
                Udp = Observation(260, Referee.Types.Command.Stop, 7, Referee.Types.Stage.PostGame, 260,
                    "Stop", "Stop", "POST_GAME", null).Udp with
                {
                    BlueTeamName = "Blue",
                    YellowTeamName = "Yellow",
                },
            });
        var control = new LifecycleControlClient();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, samples);

        // A stale/re-entry loop must fail this regression quickly instead of waiting the full match budget.
        var termination = await fixture.ContinueMatchUntilPostGameAsync(kickoff, TimeSpan.FromSeconds(1),
            CancellationToken.None, (sample, _) =>
            {
                time.Timestamp = sample.RequestSequence switch { 210 => 10, 220 => 20, 240 => 30, 250 => 40, _ => 50 };
                WindowsDevelopmentMatch.ObserveContinuedClock(kickoff, progress, sample, diagnostics);
                return Task.CompletedTask;
            }, null, deadline);

        Assert.Empty(control.Actions);
        Assert.Equal(RefereeMatchTerminationKind.PostGame, termination.Kind);
        if (clockAdvances)
            WindowsDevelopmentMatch.EnsureMatchCompleted(termination, progress);
        else
            Assert.Throws<InvalidOperationException>(() => WindowsDevelopmentMatch.EnsureMatchCompleted(termination, progress));
    }

    /// <summary>当初の監視期限より前に届いた試合終了だけを受理すること。</summary>
    [Theory]
    [InlineData(299_999, true)]
    [InlineData(300_000, false)]
    [InlineData(300_001, false)]
    public async Task PostGameMustArriveBeforeOriginalMatchDeadline(long observedAt, bool expected)
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 10, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 100);
        var postGame = Observation(1, Referee.Types.Command.Stop, 11, Referee.Types.Stage.PostGame, 101,
            "Stop", "Stop", "POST_GAME", null);
        var time = new MatchDeadlineClock { Timestamp = 299_000 };
        var deadline = new RefereeMatchDeadline(time, 0, TimeSpan.FromMinutes(5));
        var observations = new DeadlineObservationSource(postGame, () => time.Timestamp = observedAt);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), new LifecycleControlClient(), observations);

        var decisions = new List<RefereeLoopDecisionRecord>();
        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMinutes(5), CancellationToken.None, null, null, deadline, decisions.Add);

        Assert.Equal(expected ? "post_game_termination" : "maximum_duration_reached", Assert.Single(decisions).Decision);
        Assert.Equal(expected, result.IsSuccess);
        Assert.Equal(expected ? Referee.Types.Stage.PostGame : initial.Stage, result.LastSnapshot.Stage);
    }

    /// <summary>終了表示だけの観測を待ち、得点付きの終了が届いたときだけ受理し、両方の理由を記録する。</summary>
    [Fact]
    public async Task UnconfirmedPostGameAndLaterConfirmedPostGameHaveSeparateRecordedDecisions()
    {
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 10,
            Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 100);
        var unconfirmed = Observation(1, Referee.Types.Command.Stop, 11, Referee.Types.Stage.PostGame, 101,
            "Stop", "Stop", "POST_GAME", null) with { ApiSnapshot = null };
        var confirmed = Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.PostGame, 102,
            "Stop", "Stop", "POST_GAME", null);
        var control = new LifecycleControlClient();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(unconfirmed, confirmed));
        var decisions = new List<RefereeLoopDecisionRecord>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(5),
            CancellationToken.None, onLoopDecision: decisions.Add);

        Assert.Equal(RefereeMatchTerminationKind.PostGame, result.Kind);
        Assert.Equal(102ul, result.LastSnapshot.PacketTimestamp);
        Assert.Empty(control.Actions);
        Assert.Equal(new[] { "continue_post_game_not_confirmed", "post_game_termination" },
            decisions.Select(record => record.Decision));
    }

    /// <summary>期限内に試合終了を観測しても、通知処理中に期限を過ぎたら時間上限とすること。</summary>
    [Fact]
    public async Task PostGameObservedBeforeDeadlineExpiresDuringCallbackReturnsMaximumTimeReached()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 10, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 100);
        var postGame = Observation(1, Referee.Types.Command.Stop, 11, Referee.Types.Stage.PostGame, 101,
            "Stop", "Stop", "POST_GAME", null) with { ApiStage = "NORMAL_FIRST_HALF" };
        var time = new MatchDeadlineClock { Timestamp = 0 };
        var deadline = new RefereeMatchDeadline(time, 0, TimeSpan.FromSeconds(1));
        var observations = new ExhaustingLifecycleObservationSource(postGame);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), new LifecycleControlClient(), observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(1), CancellationToken.None,
            (_, _) =>
            {
                time.Timestamp = 1000;
                return Task.CompletedTask;
            }, null, deadline);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal(initial.Stage, result.LastSnapshot.Stage);
    }

    /// <summary>終了指令の直前に試合終了を観測しても、通知処理で期限を過ぎたら時間上限とすること。</summary>
    [Fact]
    public async Task EndGamePreSendPostGameExpiresDuringCallbackReturnsMaximumTimeReached()
    {
        var initial = ScoreMatchInitial();
        var scoreEvidence = ScoreDifferenceObservation(10, 8, 101, requestSequence: 1);
        var postGame = Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.PostGame, 102,
            "Stop", "Stop", "POST_GAME", null) with
        {
            Udp = Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.PostGame, 102,
                "Stop", "Stop", "POST_GAME", null).Udp with
            {
                YellowTeamName = scoreEvidence.Udp.YellowTeamName,
            },
        };
        var time = new MatchDeadlineClock();
        var deadline = new RefereeMatchDeadline(time, 0, TimeSpan.FromSeconds(1));
        var observations = new SequenceLifecycleObservationSource(scoreEvidence, postGame);
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        var postGameNotifications = 0;

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(2), CancellationToken.None,
            (sample, _) =>
            {
                if (sample.Udp.Stage == Referee.Types.Stage.PostGame)
                {
                    postGameNotifications++;
                    time.Timestamp = 1000;
                }
                return Task.CompletedTask;
            }, null, deadline);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal(Referee.Types.Stage.NormalSecondHalf, result.LastSnapshot.Stage);
        Assert.Equal(1, postGameNotifications);
        Assert.Empty(control.Actions);
    }

    private sealed class MatchDeadlineClock : TimeProvider
    {
        internal long Timestamp { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Timestamp;
    }

    private sealed class DeadlineObservationSource(RefereeLifecycleObservation sample, Action onRead)
        : IRefereeLifecycleObservationSource
    {
        public Task<RefereeLifecycleObservation> WaitForNextAsync(long sequence, CancellationToken cancellationToken)
        {
            onRead();
            return Task.FromResult(sample);
        }
    }

    /// <summary>休憩の残り時間が未設定か正なら待ち、明示の0秒以下で一度だけ後半へ進め、試合を終了できることを確認します。</summary>
    [Theory]
    [InlineData(5, -1)]
    [InlineData(null, 0)]
    public async Task ContinueMatchUntilPostGameUsesFreshManualActionsAcrossBothNormalHalves(
        int? firstHalfTimeSampleSeconds, int halfTimeRemainingSeconds)
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 10, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 100);
        var halfTimeRemaining = TimeSpan.FromSeconds(halfTimeRemainingSeconds);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 11, Referee.Types.Stage.NormalFirstHalf, 101,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.NormalFirstHalf, 102,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(3, Referee.Types.Command.Stop, 13, Referee.Types.Stage.NormalFirstHalf, 103,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1)),
            Observation(4, Referee.Types.Command.Halt, 14, Referee.Types.Stage.NormalHalfTime, 104,
                "Halt", "Halt", "NORMAL_HALF_TIME", firstHalfTimeSampleSeconds is { } secondsLeft ? TimeSpan.FromSeconds(secondsLeft) : null),
            Observation(5, Referee.Types.Command.Halt, 15, Referee.Types.Stage.NormalHalfTime, 105,
                "Halt", "Halt", "NORMAL_HALF_TIME", halfTimeRemaining),
            Observation(6, Referee.Types.Command.Stop, 16, Referee.Types.Stage.NormalSecondHalfPre, 106,
                "Stop", "Stop", "NORMAL_SECOND_HALF_PRE", TimeSpan.FromSeconds(45)),
            Observation(7, Referee.Types.Command.NormalStart, 17, Referee.Types.Stage.NormalSecondHalf, 107,
                "NormalStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1)),
            Observation(8, Referee.Types.Command.Stop, 18, Referee.Types.Stage.NormalSecondHalf, 108,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1)),
            Observation(9, Referee.Types.Command.Stop, 19, Referee.Types.Stage.NormalSecondHalf, 109,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1),
                apiSnapshot: MatchApiSnapshot("NORMAL_SECOND_HALF", 0, 0), blueScore: 0, yellowScore: 0) with
            {
                ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF",
                    TimeSpan.FromSeconds(-1), "END_GAME", 0, 0),
            },
            Observation(10, Referee.Types.Command.Stop, 20, Referee.Types.Stage.NormalSecondHalf, 110,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1),
                apiSnapshot: MatchApiSnapshot("NORMAL_SECOND_HALF", 0, 0), blueScore: 0, yellowScore: 0) with
            {
                ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF",
                    TimeSpan.FromSeconds(-1), "END_GAME", 0, 0),
            },
            Observation(11, Referee.Types.Command.Stop, 21, Referee.Types.Stage.PostGame, 111,
                "Stop", "Stop", "POST_GAME", null));
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25), "RESUME_FROM_HALT"),
            ContinueState("Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1), "NEXT_STAGE"),
            ContinueState("Halt", "Halt", "NORMAL_HALF_TIME", halfTimeRemaining, "NEXT_STAGE"),
            ContinueState("NormalStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1), "STOP_GAME"),
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(-1), "END_GAME", 0, 0));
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
        Assert.Equal(RefereeMatchTerminationCause.ClockExpiry, result.Cause);
    }

    /// <summary>得点差の条件を満たし、最新の停止状態が一致したら、終了指令を一度だけ送って試合終了を確認すること。</summary>
    [Theory]
    [InlineData(10u, 8u, Referee.Types.Stage.NormalFirstHalf)]
    [InlineData(8u, 10u, Referee.Types.Stage.NormalFirstHalf)]
    [InlineData(10u, 0u, Referee.Types.Stage.NormalSecondHalf)]
    public async Task ContinueMatchEndsOnScoreDifferenceAfterFreshMatchedStop(
        uint blueScore,
        uint yellowScore,
        Referee.Types.Stage stage)
    {
        var stageName = stage == Referee.Types.Stage.NormalFirstHalf ? "NORMAL_FIRST_HALF" : "NORMAL_SECOND_HALF";
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 10,
            Stage: stage, PacketTimestamp: 100, BlueScore: blueScore == 0 ? 0 : blueScore - 1,
            YellowScore: yellowScore == 0 ? 0 : yellowScore - 1);
        var observations = new SequenceLifecycleObservationSource(
            ScoreDifferenceObservation(blueScore, yellowScore, 101, requestSequence: 1, stage: stage),
            ScoreDifferenceObservation(blueScore, yellowScore, 102, requestSequence: 2, stage: stage),
            ScoreDifferenceObservation(blueScore, yellowScore, 103, requestSequence: 3, stage: stage),
            Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                "Stop", "Stop", "POST_GAME", null));
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", stageName, TimeSpan.FromSeconds(20), "END_GAME", blueScore, yellowScore));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.PostGame, result.Kind);
        Assert.Equal(RefereeMatchTerminationCause.ScoreDifference, result.Cause);
        Assert.Equal(Referee.Types.Stage.PostGame, result.LastSnapshot.Stage);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
    }

    /// <summary>旧クライアントは送信直前に再判定できないため、許可を返す関数を渡しても送信しないこと。</summary>
    [Theory]
    [InlineData(GameControllerContinueAction.EndGame)]
    [InlineData(GameControllerContinueAction.ForceStart)]
    public async Task LegacyControlClientRequiresGuardApprovalBeforeSending(GameControllerContinueAction action)
    {
        var control = new LegacyControlClient();
        var validated = false;
        IGameControllerControlClient guarded = control;

        var sent = await guarded.SendContinueActionAsync(action, _ =>
        {
            validated = true;
            return Task.FromResult(true);
        }, CancellationToken.None);

        Assert.False(validated);
        Assert.False(sent);
        Assert.Empty(control.Actions);
    }

    /// <summary>旧クライアントに拒否を返す関数を渡しても、再判定や送信を行わないこと。</summary>
    [Theory]
    [InlineData(GameControllerContinueAction.EndGame)]
    [InlineData(GameControllerContinueAction.ForceStart)]
    public async Task LegacyControlClientDoesNotSendWhenGuardRejects(GameControllerContinueAction action)
    {
        var control = new LegacyControlClient();
        var validated = false;
        IGameControllerControlClient guarded = control;

        var sent = await guarded.SendContinueActionAsync(action, _ =>
        {
            validated = true;
            return Task.FromResult(false);
        }, CancellationToken.None);

        Assert.False(validated);
        Assert.False(sent);
        Assert.Empty(control.Actions);
    }

    /// <summary>送信直前に確認した情報が一つでも古ければ送信しないこと。</summary>
    [Theory]
    [InlineData(GameControllerContinueAction.EndGame, "udp")]
    [InlineData(GameControllerContinueAction.EndGame, "matchState")]
    [InlineData(GameControllerContinueAction.EndGame, "continuation")]
    [InlineData(GameControllerContinueAction.ForceStart, "udp")]
    [InlineData(GameControllerContinueAction.ForceStart, "matchState")]
    [InlineData(GameControllerContinueAction.ForceStart, "continuation")]
    public async Task ContinueMatchRejectsIndividuallyStaleEvidenceImmediatelyBeforeSend(
        GameControllerContinueAction action, string staleEvidence)
    {
        var clock = new MatchDeadlineClock();
        const long fresh = 0;
        const long stale = -5001;
        var udp = staleEvidence == "udp" ? stale : fresh;
        var match = staleEvidence == "matchState" ? stale : fresh;
        var continuationAt = staleEvidence == "continuation" ? stale : fresh;
        RefereeCommandSnapshot initial;
        IRefereeLifecycleObservationSource observations;
        GameControllerContinuationState continuation;
        if (action == GameControllerContinueAction.EndGame)
        {
            initial = ScoreMatchInitial();
            var first = WithEvidenceTimes(ScoreDifferenceObservation(10, 8, 101, requestSequence: 1), clock,
                fresh, fresh, fresh);
            var beforeSend = WithEvidenceTimes(ScoreDifferenceObservation(10, 8, 102, requestSequence: 2), clock,
                fresh, fresh, fresh);
            var boundary = WithEvidenceTimes(ScoreDifferenceObservation(10, 8, 103, requestSequence: 3), clock,
                udp, match, continuationAt);
            var postGame = Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                "Stop", "Stop", "POST_GAME", null);
            observations = new SequenceLifecycleObservationSource(first, beforeSend, boundary, postGame);
            continuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20),
                "END_GAME", 10, 8);
        }
        else
        {
            initial = new(Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
            var first = WithEvidenceTimes(ReadyForceStartGuardObservation(1, 51, 501, Referee.Types.Stage.NormalSecondHalf),
                clock, fresh, fresh, fresh);
            var boundary = WithEvidenceTimes(ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf),
                clock, udp, match, continuationAt);
            var postGame = Observation(3, Referee.Types.Command.Stop, 52, Referee.Types.Stage.PostGame, 503,
                "Stop", "Stop", "POST_GAME", null);
            observations = new SequenceLifecycleObservationSource(first, boundary, postGame);
            continuation = new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN");
        }
        var control = new GuardedLifecycleControlClient(continuation);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Empty(control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
    }

    /// <summary>Windows の送信直前の再判定で審判パケットの送信時刻を検査すること。</summary>
    [Theory]
    [InlineData(GameControllerContinueAction.EndGame, -6, false)]
    [InlineData(GameControllerContinueAction.EndGame, 0, true)]
    [InlineData(GameControllerContinueAction.EndGame, 6, false)]
    [InlineData(GameControllerContinueAction.ForceStart, -6, false)]
    [InlineData(GameControllerContinueAction.ForceStart, 0, true)]
    [InlineData(GameControllerContinueAction.ForceStart, 6, false)]
    public async Task ContinueMatchChecksWindowsPacketTimestampAtGuardedSend(
        GameControllerContinueAction action, int packetAgeSeconds, bool expectSend)
    {
        var clock = new MatchDeadlineClock();
        var packetTime = (ulong)(DateTimeOffset.UtcNow.AddSeconds(packetAgeSeconds).ToUnixTimeMilliseconds() * 1000);
        RefereeLifecycleObservation WindowsEvidence(RefereeLifecycleObservation observation) =>
            WithEvidenceTimes(observation, clock, 0, 0, 0) with
            {
                Udp = observation.Udp with { PacketTimestamp = packetTime + (ulong)observation.RequestSequence },
                RequiresFreshPacketTimestamp = true,
            };

        RefereeCommandSnapshot initial;
        IRefereeLifecycleObservationSource observations;
        GameControllerContinuationState continuation;
        if (action == GameControllerContinueAction.EndGame)
        {
            initial = ScoreMatchInitial();
            observations = new SequenceLifecycleObservationSource(
                WindowsEvidence(ScoreDifferenceObservation(10, 8, 101, requestSequence: 1)),
                WindowsEvidence(ScoreDifferenceObservation(10, 8, 102, requestSequence: 2)),
                WindowsEvidence(ScoreDifferenceObservation(10, 8, 103, requestSequence: 3)),
                Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, packetTime + 4,
                    "Stop", "Stop", "POST_GAME", null));
            continuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20),
                "END_GAME", 10, 8);
        }
        else
        {
            initial = new(Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: packetTime);
            var forceStartObservations = new List<RefereeLifecycleObservation>
            {
                WindowsEvidence(ReadyForceStartGuardObservation(1, 51, packetTime + 1,
                    Referee.Types.Stage.NormalSecondHalf)),
                WindowsEvidence(ReadyForceStartGuardObservation(2, 51, packetTime + 2,
                    Referee.Types.Stage.NormalSecondHalf)),
            };
            if (expectSend)
                forceStartObservations.Add(Observation(3, Referee.Types.Command.ForceStart, 52,
                    Referee.Types.Stage.NormalSecondHalf, packetTime + 3,
                    "Running", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17)));
            forceStartObservations.Add(Observation(expectSend ? 4 : 3, Referee.Types.Command.Stop,
                expectSend ? 53u : 52u, Referee.Types.Stage.PostGame, packetTime + (expectSend ? 4u : 3u),
                "Stop", "Stop", "POST_GAME", null));
            observations = new SequenceLifecycleObservationSource([.. forceStartObservations]);
            continuation = new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN");
        }

        var control = new GuardedLifecycleControlClient(continuation);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(expectSend ? new[] { action } : Array.Empty<GameControllerContinueAction>(), control.Actions);
        Assert.Equal(action == GameControllerContinueAction.ForceStart || expectSend,
            control.ValidatedAfterInitialOutput);
    }

    /// <summary>再判定の期限が過ぎていれば旧クライアントは送信しないこと。</summary>
    [Fact]
    public async Task LegacyControlClientDoesNotSendWhenGuardDeadlineHasExpired()
    {
        var control = new LegacyControlClient();
        var clock = new MatchDeadlineClock { Timestamp = 300_000 };
        var deadline = new RefereeMatchDeadline(clock, 0, TimeSpan.FromMinutes(5));
        IGameControllerControlClient guarded = control;

        var sent = await guarded.SendContinueActionAsync(GameControllerContinueAction.EndGame, _ =>
        {
            clock.Timestamp = 300_000;
            return Task.FromResult(deadline.Remaining > TimeSpan.Zero);
        }, CancellationToken.None);

        Assert.False(sent);
        Assert.Empty(control.Actions);
    }

    /// <summary>接続後の再判定中に試合の監視期限を超えたら送信しないこと。</summary>
    [Theory]
    [InlineData(GameControllerContinueAction.EndGame)]
    [InlineData(GameControllerContinueAction.ForceStart)]
    public async Task ContinueMatchDoesNotSendWhenSocketGuardCrossesAbsoluteDeadline(
        GameControllerContinueAction action)
    {
        var clock = new MatchDeadlineClock();
        var deadline = new RefereeMatchDeadline(clock, 0, TimeSpan.FromSeconds(1));
        var gateSequence = action == GameControllerContinueAction.EndGame ? 3 : 2;
        RefereeCommandSnapshot initial;
        IRefereeLifecycleObservationSource observations;
        GameControllerContinuationState continuation;
        RefereeLifecycleObservation terminal;
        if (action == GameControllerContinueAction.EndGame)
        {
            initial = ScoreMatchInitial();
            var first = ScoreDifferenceObservation(10, 8, 101, requestSequence: 1);
            var beforeSend = ScoreDifferenceObservation(10, 8, 102, requestSequence: 2);
            var socketBoundary = ScoreDifferenceObservation(10, 8, 103, requestSequence: 3);
            terminal = Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                "Stop", "Stop", "POST_GAME", null);
            observations = new SequenceLifecycleObservationSource(first, beforeSend, socketBoundary, terminal);
            continuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20),
                "END_GAME", 10, 8);
        }
        else
        {
            initial = new(Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
            var first = ReadyForceStartGuardObservation(1, 51, 501, Referee.Types.Stage.NormalSecondHalf);
            var socketBoundary = ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf);
            terminal = Observation(3, Referee.Types.Command.Stop, 52, Referee.Types.Stage.PostGame, 503,
                "Stop", "Stop", "POST_GAME", null);
            observations = new SequenceLifecycleObservationSource(first, socketBoundary, terminal);
            continuation = new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN");
        }
        var control = new GuardedLifecycleControlClient(continuation);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(2),
            CancellationToken.None, (sample, _) =>
            {
                if (sample.RequestSequence == gateSequence)
                    clock.Timestamp = 1000;
                return Task.CompletedTask;
            }, null, deadline);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
    }

    /// <summary>接続後の処理中に試合状態の観測が古くなったら送信しないこと。</summary>
    [Theory]
    [InlineData(GameControllerContinueAction.EndGame)]
    [InlineData(GameControllerContinueAction.ForceStart)]
    public async Task ContinueMatchDoesNotSendWhenSocketCallbackExpiresLifecycleEvidence(
        GameControllerContinueAction action)
    {
        var clock = new MatchDeadlineClock();
        RefereeLifecycleObservation Evidence(RefereeLifecycleObservation sample) =>
            WithEvidenceTimes(sample, clock, 0, 0, 0);
        RefereeCommandSnapshot initial;
        IRefereeLifecycleObservationSource observations;
        GameControllerContinuationState continuation;
        var callbackSequence = action == GameControllerContinueAction.EndGame ? 3 : 2;
        if (action == GameControllerContinueAction.EndGame)
        {
            initial = ScoreMatchInitial();
            observations = new SequenceLifecycleObservationSource(
                Evidence(ScoreDifferenceObservation(10, 8, 101, requestSequence: 1)),
                Evidence(ScoreDifferenceObservation(10, 8, 102, requestSequence: 2)),
                Evidence(ScoreDifferenceObservation(10, 8, 103, requestSequence: 3)),
                Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                    "Stop", "Stop", "POST_GAME", null));
            continuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20),
                "END_GAME", 10, 8);
        }
        else
        {
            initial = new(Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
            observations = new SequenceLifecycleObservationSource(
                Evidence(ReadyForceStartGuardObservation(1, 51, 501, Referee.Types.Stage.NormalSecondHalf)),
                Evidence(ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf)),
                Observation(3, Referee.Types.Command.Stop, 52, Referee.Types.Stage.PostGame, 503,
                    "Stop", "Stop", "POST_GAME", null));
            continuation = new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN");
        }
        var control = new GuardedLifecycleControlClient(continuation);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(10),
            CancellationToken.None, (sample, _) =>
            {
                if (sample.RequestSequence == callbackSequence)
                    clock.Timestamp = 5001;
                return Task.CompletedTask;
            });

        Assert.True(result.IsSuccess);
        Assert.Empty(control.Actions);
    }

    /// <summary>旧クライアントでも再判定を必要としない通常の操作は送れること。</summary>
    [Fact]
    public async Task LegacyControlClientStillSendsUnguardedActionsNormally()
    {
        var control = new LegacyControlClient();

        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);

        Assert.Equal([GameControllerContinueAction.NormalStart], control.Actions);
    }

    /// <summary>送信前後の確認で観測したボール配置指令を一度だけ通知すること。</summary>
    [Theory]
    [InlineData("pre-send")]
    [InlineData("websocket-guard")]
    public async Task ContinueMatchDeliversBoundaryBallPlacementObservationOnce(string boundary)
    {
        var observed = new List<long>();
        var initial = ScoreDifferenceObservation(10, 8, 101, requestSequence: 1);
        var continuation = ContinueState("BallPlacement", "BallPlacement", "NORMAL_SECOND_HALF",
            TimeSpan.FromSeconds(20), "END_GAME", 10, 8);
        var ballPlacement = Observation(boundary == "pre-send" ? 2 : 3,
            Referee.Types.Command.BallPlacementBlue, boundary == "pre-send" ? 12u : 13u,
            Referee.Types.Stage.NormalSecondHalf, boundary == "pre-send" ? 102ul : 103ul,
            "BallPlacement", "BallPlacement", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20),
            apiSnapshot: new(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
                "NORMAL_SECOND_HALF", BlueScore: 10, YellowScore: 8), blueScore: 10, yellowScore: 8)
            with { ApiContinuation = continuation };
        var postGame = Observation(boundary == "pre-send" ? 3 : 4,
            Referee.Types.Command.Stop, boundary == "pre-send" ? 13u : 14u,
            Referee.Types.Stage.PostGame, boundary == "pre-send" ? 103ul : 104ul,
            "Stop", "Stop", "POST_GAME", null, blueScore: 10, yellowScore: 8);
        var source = boundary == "pre-send"
            ? new SequenceLifecycleObservationSource(initial, ballPlacement, postGame)
            : new SequenceLifecycleObservationSource(initial,
                ScoreDifferenceObservation(10, 8, 102, requestSequence: 2), ballPlacement, postGame);
        var control = new SocketBoundaryControlClient();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, source);

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(), TimeSpan.FromSeconds(1),
            CancellationToken.None, (sample, _) =>
            {
                if (sample.Udp.Command == Referee.Types.Command.BallPlacementBlue)
                    observed.Add(sample.RequestSequence);
                return Task.CompletedTask;
            });

        Assert.True(result.IsSuccess);
        Assert.Equal([ballPlacement.RequestSequence], observed);
        Assert.Empty(control.Actions);
    }

    /// <summary>勝者の得点または点差が基準に届かない場合、得点差で試合を終了しないこと。</summary>
    [Theory]
    [InlineData(9u, 0u)]
    [InlineData(10u, 9u)]
    public async Task ContinueMatchDoesNotEndOnInsufficientScoreDifference(uint blueScore, uint yellowScore)
    {
        var control = new LifecycleControlClient();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(ScoreDifferenceObservation(blueScore, yellowScore, 101)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>得点の欠落、不一致、期限切れがあれば得点差による終了指令を送らないこと。</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("mismatch")]
    [InlineData("stale_udp")]
    public async Task ContinueMatchFailsClosedWhenScoreEvidenceIsMissingMismatchedOrStale(string failure)
    {
        var observation = failure == "stale_udp"
            ? ScoreDifferenceObservation(10, 8, 100)
            : ScoreDifferenceObservation(10, 8, 101,
                apiBlueScore: failure == "mismatch" ? 9u : 10u,
                apiYellowScore: failure == "missing" ? null : 8u,
                apiScoresMissing: failure == "missing");
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation,
                ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>初回の候補にない終了操作が後から現れても、その判定では終了しないこと。</summary>
    [Fact]
    public async Task ContinueMatchDoesNotEndWhenInitialEndGameCandidateIsAbsentButLaterAppears()
    {
        var observation = ScoreDifferenceObservation(10, 8, 101) with
        {
            ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF",
                TimeSpan.FromSeconds(20), "NEXT_STAGE", 10, 8),
        };
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>UDP にチーム情報や得点がない場合に 0 点とみなさないこと。</summary>
    [Theory]
    [InlineData(10u, 0u, false, true, true, true)]
    [InlineData(10u, 0u, true, false, true, true)]
    [InlineData(10u, 0u, true, true, true, false)]
    [InlineData(10u, 0u, true, true, false, true)]
    public async Task ContinueMatchDoesNotTreatMissingUdpTeamOrScoreAsZero(
        uint blueScore,
        uint yellowScore,
        bool hasBlueTeamInfo,
        bool hasYellowTeamInfo,
        bool hasBlueScore,
        bool hasYellowScore)
    {
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 0));
        var observation = ScoreDifferenceObservation(blueScore, yellowScore, 101,
            hasBlueTeamInfo: hasBlueTeamInfo, hasYellowTeamInfo: hasYellowTeamInfo,
            hasBlueScore: hasBlueScore, hasYellowScore: hasYellowScore);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>得点差による終了指令を送る直前に、両チームの得点を再確認すること。</summary>
    [Theory]
    [InlineData(null, 8u)]
    [InlineData(9u, 8u)]
    public async Task ContinueMatchRechecksBothScoresImmediatelyBeforeScoreEndGame(uint? apiBlueScore, uint? apiYellowScore)
    {
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME",
                apiBlueScore, apiYellowScore));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(ScoreDifferenceObservation(10, 8, 101)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>手動で実行でき、妨げとなる条件がない終了候補だけを使うこと。</summary>
    [Theory]
    [InlineData("END_GAME", "BLOCKED", false)]
    [InlineData("END_GAME", "READY_AUTO", false)]
    [InlineData("END_GAME", "READY_MANUAL", true)]
    [InlineData("NEXT_STAGE", "READY_MANUAL", false)]
    public async Task ContinueMatchRequiresUnblockedReadyManualEndGame(
        string actionType, string actionState, bool hasIssues)
    {
        var state = new GameControllerContinuationState("Stop", "Stop", "NORMAL_SECOND_HALF",
            TimeSpan.FromSeconds(20), [new(actionType, "UNKNOWN", actionState, hasIssues)],
            BlueScore: 10, YellowScore: 8);
        var control = new LifecycleControlClient(state);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(ScoreDifferenceObservation(10, 8, 101)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>試合状態がキックオフのままでも、実行可能な手動の終了候補を使えること。</summary>
    [Fact]
    public async Task ContinueMatchUsesReadyManualEndGameActionWhenMatchStateStillShowsKickoff()
    {
        var observation = ScoreDifferenceObservation(10, 8, 101);
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var latest = ScoreDifferenceObservation(10, 8, 102, requestSequence: 2);
        var boundary = ScoreDifferenceObservation(10, 8, 103, requestSequence: 3);
        var postGame = Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
            "Stop", "Stop", "POST_GAME", null);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation, latest, boundary, postGame));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.ScoreDifference, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
    }

    /// <summary>時計満了と得点差の条件が同時に成立したら時計満了を優先すること。</summary>
    [Fact]
    public async Task ContinueMatchPrefersClockExpiryWhenScoreConditionAlsoHolds()
    {
        var observation = Observation(1, Referee.Types.Command.Stop, 11, Referee.Types.Stage.NormalSecondHalf, 101,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
            apiSnapshot: MatchApiSnapshot("NORMAL_SECOND_HALF", 10, 8), blueScore: 10, yellowScore: 8) with
        {
            Udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 11,
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 101,
                BlueScore: 10, YellowScore: 8, StageTimeLeftMicroseconds: 0,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true),
            ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                "END_GAME", 10, 8),
        };
        var latest = Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.NormalSecondHalf, 102,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
            apiSnapshot: MatchApiSnapshot("NORMAL_SECOND_HALF", 10, 8), blueScore: 10, yellowScore: 8) with
        {
            Udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12,
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 102,
                BlueScore: 10, YellowScore: 8, StageTimeLeftMicroseconds: 0,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true),
            ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                "END_GAME", 10, 8),
        };
        var boundary = latest with
        {
            RequestSequence = 3,
            Udp = latest.Udp with { CommandCounter = 13, PacketTimestamp = 103 },
        };
        var postGame = Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
            "Stop", "Stop", "POST_GAME", null);
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero, "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation, latest, boundary, postGame));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.ClockExpiry, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
    }

    /// <summary>得点差による終了指令を送っても試合終了を観測しなければ成功にしないこと。</summary>
    [Fact]
    public async Task ContinueMatchDoesNotTreatScoreEndGameSendAsSuccessWithoutPostGame()
    {
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new BlockingAfterFirstLifecycleObservationSource(
                ScoreDifferenceObservation(10, 8, 101, requestSequence: 1),
                ScoreDifferenceObservation(10, 8, 102, requestSequence: 2),
                ScoreDifferenceObservation(10, 8, 103, requestSequence: 3)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.False(result.IsSuccess);
        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
    }

    /// <summary>API 読み取り中に UDP の得点が変われば得点差で終了しないこと。</summary>
    [Fact]
    public async Task ContinueMatchRejectsScoreEndGameWhenUdpScoreChangesDuringApiRead()
    {
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(
                ScoreDifferenceObservation(10, 8, 101, requestSequence: 1),
                ScoreDifferenceObservation(9, 8, 102, requestSequence: 2)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>起動診断を閉じた後、10対8の終了指令と再確認での見送りを区別し、記録の有無で送信・判定を変えないこと。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ScoreEndEvidenceMatchesTheGuardedSocket(bool record, bool scoreStillMatches)
    {
        var diagnostics = new WindowsMatchStartDiagnostics("score-run");
        diagnostics.Finish("clock_verified");
        using var state = new RecordingWebSocket(
            """
            {"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":"UNKNOWN"},
              "stage":"NORMAL_SECOND_HALF","stageTimeLeft":"20s","teamState":{"BLUE":{"goals":10},"YELLOW":{"goals":8}},
              "nextCommand":{"type":"KICKOFF","forTeam":"BLUE"}},
             "gcState":{"continueActions":[{"type":"END_GAME","forTeam":"UNKNOWN","state":"READY_MANUAL","continuationIssues":[]}]}}
            """);
        using var send = new RecordingWebSocket("initial output");
        var sockets = new Queue<WebSocket>([state, send]);
        var wire = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult(sockets.Dequeue()), diagnostics.RecordSendMilestone);
        List<WindowsMatchGuardedSend>? sends = record ? [] : null;
        var control = new Duck.Testing.AppHost.RecordingGameControllerControlClient(wire, diagnostics, sends);
        var finalBlueScore = scoreStillMatches ? 10u : 11u;
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(
                ScoreDifferenceObservation(10, 8, 101, requestSequence: 1),
                ScoreDifferenceObservation(10, 8, 102, requestSequence: 2),
                ScoreDifferenceObservation(finalBlueScore, 8, 103, requestSequence: 3),
                Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                    "Stop", "Stop", "POST_GAME", null, blueScore: finalBlueScore, yellowScore: 8)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(Referee.Types.Stage.PostGame, result.LastSnapshot.Stage);
        Assert.Equal(finalBlueScore, result.LastSnapshot.BlueScore);
        Assert.Equal(8u, result.LastSnapshot.YellowScore);
        Assert.Equal(scoreStillMatches ? RefereeMatchTerminationCause.ScoreDifference : RefereeMatchTerminationCause.Unknown,
            result.Cause);
        Assert.Equal(0, state.SendCalls);
        Assert.Equal(scoreStillMatches ? 1 : 0, send.SendCalls);
        if (scoreStillMatches)
            Assert.Equal("""{"continue_action":{"type":"END_GAME","for_team":"UNKNOWN"}}""",
                System.Text.Encoding.UTF8.GetString(send.SentBytes));
        Assert.Empty(diagnostics.Snapshot());
        var options = JsonSerializerOptions.Web;
        var ordinary = JsonSerializer.Serialize(new { runId = "score-run", termination = result }, options);
        var json = PostGameTransport.WithEvidence(ordinary, null, options, sends);
        if (!record)
        {
            Assert.Equal(ordinary, json);
            return;
        }
        using var document = JsonDocument.Parse(json);
        var entry = Assert.Single(document.RootElement.GetProperty("guardedSends").EnumerateArray());
        Assert.Equal("END_GAME", entry.GetProperty("commandName").GetString());
        Assert.Equal(scoreStillMatches ? "send_completed_locally" : "send_skipped_after_socket_recheck",
            entry.GetProperty("localSendOutcome").GetString());
        Assert.False(document.RootElement.TryGetProperty("postGameTransportEvidence", out _));
    }

    /// <summary>再確認後に送信が失敗または中断した場合、例外を保ったまま試合中の全操作の結果不明を残すこと。</summary>
    [Fact]
    public async Task FailedGuardedSendsRemainUnknownWithoutRetryOrDeduplication()
    {
        var sends = new List<WindowsMatchGuardedSend>();
        var diagnostics = new WindowsMatchStartDiagnostics();
        diagnostics.Finish("clock_verified");
        foreach (var action in new[] { GameControllerContinueAction.ForceStart, GameControllerContinueAction.EndGame })
        {
            Exception error = action == GameControllerContinueAction.EndGame
                ? new WebSocketException() : new OperationCanceledException();
            using var socket = new RecordingWebSocket("initial output", beforeSend: () => throw error);
            var wire = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
                (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
            var control = new Duck.Testing.AppHost.RecordingGameControllerControlClient(wire, diagnostics, sends);

            var thrown = await Record.ExceptionAsync(() =>
                control.SendContinueActionAsync(action, _ => Task.FromResult(true), CancellationToken.None));

            Assert.Same(error, thrown);
            Assert.Equal(1, socket.SendCalls);
        }
        Assert.Equal(["FORCE_START", "END_GAME"], sends.Select(item => item.CommandName));
        Assert.Equal(["send_canceled_outcome_unknown", "send_failed_outcome_unknown"],
            sends.Select(item => item.LocalSendOutcome));
    }

    /// <summary>初回の WebSocket 応答後、終了指令を送る前に得点が変わっていないか再確認すること。</summary>
    [Theory]
    [InlineData(11u, 8u, 10u, 8u, false)]
    [InlineData(10u, 8u, 11u, 8u, false)]
    [InlineData(11u, 8u, 11u, 8u, true)]
    public async Task ContinueMatchRechecksScoreIdentityAfterWebSocketInitialOutputBeforeEndGameSend(
        uint selectedBlueScore,
        uint selectedYellowScore,
        uint latestBlueScore,
        uint latestYellowScore,
        bool expectSend)
    {
        var observations = new SequenceLifecycleObservationSource(
            ScoreDifferenceObservation(selectedBlueScore, selectedYellowScore, 101, requestSequence: 1),
            ScoreDifferenceObservation(selectedBlueScore, selectedYellowScore, 102, requestSequence: 2),
            ScoreDifferenceObservation(latestBlueScore, latestYellowScore, 103, requestSequence: 3),
            Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                "Stop", "Stop", "POST_GAME", null));
        var control = new SocketBoundaryControlClient(selectedBlueScore, selectedYellowScore);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(100), CancellationToken.None);

        Assert.Equal(expectSend
            ? RefereeMatchTerminationCause.ScoreDifference
            : RefereeMatchTerminationCause.Unknown, result.Cause);
        Assert.True(control.InitialOutputWasReceived);
        Assert.Equal(expectSend ? [GameControllerContinueAction.EndGame] : [], control.Actions);
    }

    /// <summary>得点確認の実際の製品ガードから拒否分岐と採用サンプルが届き、送信数と一致することを確認します。</summary>
    [Theory]
    [InlineData("stale", "lifecycle_stale")]
    [InlineData("same_packet", "snapshot_not_newer")]
    [InlineData("api_stage", "lifecycle_misaligned")]
    [InlineData("no_continuation", "continuation_missing")]
    [InlineData("phase", "continuation_misaligned")]
    [InlineData("score_changed", "selected_score_changed")]
    [InlineData("reported_score", "score_conflict")]
    [InlineData("continuation_score", "continuation_score_conflict")]
    [InlineData("missing_offer", "action_changed")]
    [InlineData("pass", null)]
    public async Task VerificationCapturesActualProductEndGameDecision(string scenario, string? reason)
    {
        var latest = ScoreDifferenceObservation(10, 8, 103, requestSequence: 3);
        latest = scenario switch
        {
            "stale" => latest with { ObservationClock = TimeProvider.System },
            "same_packet" => latest with { Udp = latest.Udp with { PacketTimestamp = 102 } },
            "api_stage" => latest with { ApiStage = "NORMAL_FIRST_HALF" },
            "no_continuation" => latest with { ApiContinuation = null },
            "phase" => latest with { ApiContinuation = latest.ApiContinuation! with { Phase = "Halt" } },
            "score_changed" => ScoreDifferenceObservation(11, 8, 103, requestSequence: 3),
            "reported_score" => latest with { Udp = latest.Udp with { StageTimeLeftMicroseconds = 0 },
                ApiSnapshot = latest.ApiSnapshot! with { BlueScore = 9 } },
            "continuation_score" => latest with { ApiContinuation = latest.ApiContinuation! with { BlueScore = 9 } },
            "missing_offer" => latest with { ApiContinuation = latest.ApiContinuation! with { ContinueActions = [] } },
            _ => latest
        };
        var inner = new SocketBoundaryControlClient();
        var trace = new WindowsScoreGuardTrace();
        var control = new WindowsScoreVerificationControl(inner, _ => Task.FromResult(true),
            _ => Task.FromResult<bool?>(false), trace);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(ScoreDifferenceObservation(10, 8, 101, requestSequence: 1),
                ScoreDifferenceObservation(10, 8, 102, requestSequence: 2), latest,
                Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                    "Stop", "Stop", "POST_GAME", null, blueScore: latest.Udp.BlueScore, yellowScore: 8)));
        await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(), TimeSpan.FromSeconds(5),
            CancellationToken.None, null, null, null, onEndGameDecision: trace.ObserveProduct);

        Assert.Equal(reason is null ? 1 : 0, inner.Actions.Count);
        Assert.Equal(reason, trace.Rejection?.Reason);
        Assert.Same(latest, trace.ProductSample);
        if (reason is not null)
        {
            Assert.Equal("product_recheck", trace.Rejection!.Stage);
            Assert.Equal(latest.Udp.PacketTimestamp, trace.Rejection.UdpTimestamp);
            Assert.Equal(latest.Udp.BlueScore, trace.Rejection.UdpBlue);
            Assert.Equal(latest.ApiSnapshot?.BlueScore, trace.Rejection.ApiBlue);
        }
    }

    /// <summary>送信直前に新しい試合終了を確認したら、重ねて終了指令を送らないこと。</summary>
    [Fact]
    public async Task ContinueMatchReturnsFreshPostGameObservedAtSocketBoundaryWithoutSendingAgain()
    {
        var postGame = Observation(3, Referee.Types.Command.Stop, 13, Referee.Types.Stage.PostGame, 103,
            "Stop", "Stop", "POST_GAME", null);
        var control = new SocketBoundaryControlClient();
        var records = new List<RefereeLoopDecisionRecord>();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(
                WithBoundaryTestTimes(ScoreDifferenceObservation(10, 8, 101, requestSequence: 1)),
                WithBoundaryTestTimes(ScoreDifferenceObservation(10, 8, 102, requestSequence: 2)),
                WithBoundaryTestTimes(postGame)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(1), CancellationToken.None, onLoopDecision: records.Add);

        Assert.True(result.IsSuccess);
        Assert.Equal(Referee.Types.Stage.PostGame, result.LastSnapshot.Stage);
        Assert.Equal(RefereeMatchTerminationCause.Unknown, result.Cause);
        Assert.True(control.InitialOutputWasReceived);
        Assert.Empty(control.Actions);
        var record = Assert.Single(records);
        Assert.Equal("socket_post_game_confirmed_no_send", record.Decision);
        Assert.Equal(1, record.LifecycleObservation?.RequestSequence);
        Assert.Equal(Referee.Types.Stage.NormalSecondHalf, record.LifecycleObservation?.Udp.Stage);
        Assert.Equal(BoundaryTestEpoch.AddSeconds(1), record.LifecycleTimestamps?.UdpReceivedAtUtc);
        var preSend = Assert.IsType<RefereeLoopBoundaryEvidence>(record.PreSendBoundary);
        Assert.Equal("validated", preSend.Reason);
        Assert.Equal(2, preSend.RequestSequence);
        Assert.Equal(BoundaryTestEpoch.AddSeconds(2), preSend.Timestamps.UdpReceivedAtUtc);
        Assert.Equal(BoundaryTestEpoch.AddSeconds(2).AddMilliseconds(10), preSend.Timestamps.ApiAcquiredAtUtc);
        var boundary = Assert.IsType<RefereeLoopBoundaryEvidence>(record.SocketBoundary);
        Assert.Equal("post_game_confirmed_no_send", boundary.Reason);
        Assert.Equal(3, boundary.RequestSequence);
        Assert.Equal(103ul, boundary.PacketTimestamp);
        Assert.Equal("PostGame", boundary.Stage);
        Assert.Equal("POST_GAME", boundary.ApiStage);
        Assert.Equal(BoundaryTestEpoch.AddSeconds(3), boundary.Timestamps.UdpReceivedAtUtc);
        Assert.Equal(BoundaryTestEpoch.AddSeconds(3).AddMilliseconds(10), boundary.Timestamps.ApiAcquiredAtUtc);
        Assert.DoesNotContain(record.ActionEvidence!, x => x.EventName == "send_result" && x.Outcome == "completed_locally");
        await AssertBoundaryRoundTripAsync(record);
    }

    /// <summary>接続前に試合終了を受け取った場合、終了理由を推測しないこと。</summary>
    [Fact]
    public async Task ContinueMatchDoesNotInferEndGameCauseFromPostGameBeforeSocketConnect()
    {
        var postGame = Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.PostGame, 102,
            "Stop", "Stop", "POST_GAME", null);
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var records = new List<RefereeLoopDecisionRecord>();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(WithBoundaryTestTimes(ScoreDifferenceObservation(10, 8, 101)),
                WithBoundaryTestTimes(postGame)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(1), CancellationToken.None, onLoopDecision: records.Add);

        Assert.True(result.IsSuccess);
        Assert.Equal(RefereeMatchTerminationCause.Unknown, result.Cause);
        Assert.Empty(control.Actions);
        var record = Assert.Single(records);
        Assert.Equal("pre_send_post_game_confirmed_no_send", record.Decision);
        Assert.Equal(1, record.LifecycleObservation?.RequestSequence);
        Assert.Equal(BoundaryTestEpoch.AddSeconds(1), record.LifecycleTimestamps?.UdpReceivedAtUtc);
        var boundary = Assert.IsType<RefereeLoopBoundaryEvidence>(record.PreSendBoundary);
        Assert.Equal("post_game_confirmed_no_send", boundary.Reason);
        Assert.Equal(2, boundary.RequestSequence);
        Assert.Equal("PostGame", boundary.Stage);
        Assert.Equal(BoundaryTestEpoch.AddSeconds(2), boundary.Timestamps.UdpReceivedAtUtc);
        Assert.Null(record.SocketBoundary);
        Assert.Equal(BoundaryTestEpoch.AddSeconds(2), RuntimeMatchLoopDiagnosticSender.GetObservedAtUtc(record));
    }

    private static readonly DateTimeOffset BoundaryTestEpoch = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static RefereeLifecycleObservation WithBoundaryTestTimes(RefereeLifecycleObservation sample) => sample with
    {
        Udp = sample.Udp with { ReceivedAtUtc = BoundaryTestEpoch.AddSeconds(sample.RequestSequence) },
        ApiAcquiredAtUtc = BoundaryTestEpoch.AddSeconds(sample.RequestSequence).AddMilliseconds(10),
    };

    private static async Task AssertBoundaryRoundTripAsync(RefereeLoopDecisionRecord record)
    {
        const string runId = "boundary-regression";
        using var handler = new BoundaryCaptureHandler(runId);
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), runId, "test-token", client);
        Assert.True(sender.TryEnqueue(record));
        await sender.CompleteAsync(TimeSpan.FromSeconds(3), "match_completed");
        var bytes = Assert.IsType<byte[]>(handler.LoopPayload);
        Assert.InRange(bytes.Length, 1, 8 * 1024);
        using var envelope = JsonDocument.Parse(bytes);
        var timestamp = envelope.RootElement.GetProperty("observedAtUtc").GetDateTimeOffset();
        Assert.Equal(BoundaryTestEpoch.AddSeconds(3), timestamp);
        var directory = Directory.CreateTempSubdirectory("duck-match-boundary-");
        try
        {
            using var writer = new McapDiagnosticsLoggerProvider(directory.FullName, matchLoopRunId: runId);
            Assert.Equal(MatchLoopRecordWriteResult.Written, writer.TryWriteMatchLoopRecord(
                new(runId, record.LoopName, record.Iteration), bytes, timestamp));
            writer.Complete();
            var path = Assert.Single(directory.GetFiles("*.mcap")).FullName;
            var saved = Assert.Single(new McapReaderFactory(path).ReadMessages(
                new McapMessageFilter { Topic = "/duck/match/loop_diagnostic" }));
            Assert.Equal((ulong)(timestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100, saved.LogTime);
            using var decoded = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(saved.Data));
            var savedRecord = decoded.RootElement.GetProperty("record");
            Assert.Equal(1, savedRecord.GetProperty("lifecycleObservation").GetProperty("requestSequence").GetInt64());
            Assert.Equal(2, savedRecord.GetProperty("preSendBoundary").GetProperty("requestSequence").GetInt64());
            var decisionBoundary = savedRecord.GetProperty("socketBoundary");
            Assert.Equal(3, decisionBoundary.GetProperty("requestSequence").GetInt64());
            Assert.Equal("post_game_confirmed_no_send", decisionBoundary.GetProperty("reason").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class BoundaryCaptureHandler(string runId) : HttpMessageHandler
    {
        public byte[]? LoopPayload { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { runId, writerGeneration = "test-generation" })),
                };
            var data = await request.Content!.ReadAsByteArrayAsync(token);
            using var payload = JsonDocument.Parse(data);
            if (payload.RootElement.GetProperty("kind").GetString() == "loop") LoopPayload = data;
            return new(HttpStatusCode.Accepted);
        }
    }

    /// <summary>送信直前に新しい UDP を取得できなければ得点差による終了指令を送らないこと。</summary>
    [Fact]
    public async Task ContinueMatchDoesNotSendScoreEndGameWhenFreshPreSendUdpIsUnavailable()
    {
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new BlockingAfterFirstLifecycleObservationSource(ScoreDifferenceObservation(10, 8, 101)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>同じ UDP パケットの再受信を根拠に得点差による終了指令を送らないこと。</summary>
    [Fact]
    public async Task ContinueMatchDoesNotSendScoreEndGameWithRepeatedPreSendUdpPacket()
    {
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(
                ScoreDifferenceObservation(10, 8, 101, requestSequence: 1),
                ScoreDifferenceObservation(10, 8, 101, requestSequence: 2)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>API の残り時間が丸めで 0 でも、UDP のマイクロ秒単位の残り時間を使うこと。</summary>
    [Fact]
    public async Task ContinueMatchUsesUdpMicrosecondsWhenApiRoundsLiveClockToZero()
    {
        var initial = ScoreDifferenceObservation(10, 8, 101, stageTimeLeft: TimeSpan.Zero,
            requestSequence: 1) with
        {
            Udp = ScoreDifferenceObservation(10, 8, 101).Udp with { StageTimeLeftMicroseconds = 400_000 },
        };
        var latest = ScoreDifferenceObservation(10, 8, 102, stageTimeLeft: TimeSpan.Zero,
            requestSequence: 2) with
        {
            Udp = ScoreDifferenceObservation(10, 8, 102).Udp with { StageTimeLeftMicroseconds = 400_000 },
        };
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero, "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(initial, latest,
                ScoreDifferenceObservation(10, 8, 103, requestSequence: 3) with
                {
                    ApiStageTimeLeft = TimeSpan.Zero,
                    Udp = ScoreDifferenceObservation(10, 8, 103, requestSequence: 3).Udp with
                    { StageTimeLeftMicroseconds = 400_000 },
                    ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                        "END_GAME", 10, 8),
                },
                Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                    "Stop", "Stop", "POST_GAME", null)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.ScoreDifference, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
    }

    /// <summary>API と UDP の残り時間がともに 0 なら時計満了とすること。</summary>
    [Fact]
    public async Task ContinueMatchKeepsRoundedZeroAsClockExpiryWhenUdpClockIsZero()
    {
        var initial = ScoreDifferenceObservation(10, 8, 101, stageTimeLeft: TimeSpan.Zero,
            requestSequence: 1) with
        {
            Udp = ScoreDifferenceObservation(10, 8, 101).Udp with { StageTimeLeftMicroseconds = 0 },
        };
        var latest = ScoreDifferenceObservation(10, 8, 102, stageTimeLeft: TimeSpan.Zero,
            requestSequence: 2) with
        {
            Udp = ScoreDifferenceObservation(10, 8, 102).Udp with { StageTimeLeftMicroseconds = 0 },
        };
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero, "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(initial, latest,
                ScoreDifferenceObservation(10, 8, 103, stageTimeLeft: TimeSpan.Zero,
                    requestSequence: 3) with
                {
                    Udp = ScoreDifferenceObservation(10, 8, 103, stageTimeLeft: TimeSpan.Zero,
                        requestSequence: 3).Udp with { StageTimeLeftMicroseconds = 0 },
                    ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                        "END_GAME", 10, 8),
                },
                Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
                    "Stop", "Stop", "POST_GAME", null)));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.ClockExpiry, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
    }

    /// <summary>UDP の得点がなくても、時計の満了を実測できたら終了理由を時計満了とすること。</summary>
    [Fact]
    public async Task ContinueMatchKeepsMeasuredClockExpiryWhenUdpScoresAreMissing()
    {
        var initial = ScoreDifferenceObservation(0, 0, 101, apiScoresMissing: true,
            hasBlueTeamInfo: false, hasYellowTeamInfo: false, hasBlueScore: false, hasYellowScore: false,
            stageTimeLeft: TimeSpan.Zero, requestSequence: 1) with
        {
            Udp = ScoreDifferenceObservation(0, 0, 101).Udp with
            {
                StageTimeLeftMicroseconds = 0,
                HasBlueTeamInfo = false,
                HasYellowTeamInfo = false,
                HasBlueScore = false,
                HasYellowScore = false,
            },
        };
        var latest = initial with
        {
            RequestSequence = 2,
            Udp = initial.Udp with { CommandCounter = 12, PacketTimestamp = 102 },
        };
        var boundary = latest with { RequestSequence = 3, Udp = latest.Udp with { CommandCounter = 13, PacketTimestamp = 103 } };
        var postGame = Observation(4, Referee.Types.Command.Stop, 14, Referee.Types.Stage.PostGame, 104,
            "Stop", "Stop", "POST_GAME", TimeSpan.Zero);
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero, "END_GAME"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(initial, latest, boundary, postGame));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.ClockExpiry, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
    }

    /// <summary>UDP の時計が欠けているときは API の丸めた 0 だけで満了としないこと。</summary>
    [Fact]
    public async Task ContinueMatchDoesNotTreatApiRoundedZeroAsExpiryWhenUdpClockIsMissing()
    {
        var observation = ScoreDifferenceObservation(10, 8, 101, stageTimeLeft: TimeSpan.Zero,
            requestSequence: 1);
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero, "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(observation));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>API の時計が丸めで 0 になり得点も食い違う場合、得点差で終了しないこと。</summary>
    [Fact]
    public async Task ContinueMatchRejectsRoundedZeroScoreEndGameWhenApiScoresDisagree()
    {
        var initial = ScoreDifferenceObservation(10, 8, 101, apiBlueScore: 9,
            stageTimeLeft: TimeSpan.Zero) with
        {
            Udp = ScoreDifferenceObservation(10, 8, 101).Udp with { StageTimeLeftMicroseconds = 400_000 },
        };
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero, "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(initial));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    private static RefereeCommandSnapshot ScoreMatchInitial() =>
        new(Referee.Types.Command.NormalStart, 10, Stage: Referee.Types.Stage.NormalSecondHalf,
            PacketTimestamp: 100, BlueScore: 9, YellowScore: 8,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true);

    private static RefereeLifecycleObservation ScoreDifferenceObservation(
        uint blueScore,
        uint yellowScore,
        ulong packetTimestamp,
        uint? apiBlueScore = null,
        uint? apiYellowScore = null,
        bool apiScoresMissing = false,
        bool hasBlueTeamInfo = true,
        bool hasYellowTeamInfo = true,
        bool hasBlueScore = true,
        bool hasYellowScore = true,
        long requestSequence = 1,
        TimeSpan? stageTimeLeft = null,
        Referee.Types.Stage stage = Referee.Types.Stage.NormalSecondHalf)
    {
        var stageName = stage switch
        {
            Referee.Types.Stage.NormalFirstHalf => "NORMAL_FIRST_HALF",
            Referee.Types.Stage.NormalSecondHalf => "NORMAL_SECOND_HALF",
            _ => throw new ArgumentOutOfRangeException(nameof(stage)),
        };
        var commandCounter = checked((uint)(10 + requestSequence));
        var remaining = stageTimeLeft ?? TimeSpan.FromSeconds(20);
        return Observation(requestSequence, Referee.Types.Command.Stop, commandCounter,
            stage, packetTimestamp, "Stop", "Stop", stageName, remaining,
            apiSnapshot: MatchApiSnapshot(stageName, apiBlueScore ?? blueScore, apiYellowScore ?? yellowScore,
                apiScoresMissing), blueScore: blueScore, yellowScore: yellowScore) with
        {
            Udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, commandCounter,
                Stage: stage, PacketTimestamp: packetTimestamp,
                BlueScore: blueScore, YellowScore: yellowScore,
                HasBlueTeamInfo: hasBlueTeamInfo, HasYellowTeamInfo: hasYellowTeamInfo,
                HasBlueScore: hasBlueScore, HasYellowScore: hasYellowScore),
            ApiContinuation = ContinueState("Stop", "Stop", stageName, remaining, "END_GAME",
                apiScoresMissing ? null : blueScore, apiScoresMissing ? null : yellowScore),
        };
    }

    private static GameControllerMatchSnapshot MatchApiSnapshot(
        string stage,
        uint blueScore,
        uint yellowScore,
        bool scoresMissing = false) =>
        new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, stage,
            TimeSpan.FromSeconds(20), NextCommand: "KICKOFF", NextCommandForTeam: "BLUE",
            BlueScore: scoresMissing ? null : blueScore, YellowScore: scoresMissing ? null : yellowScore);

    /// <summary>HALT の解除後に同じ前半で番号が進んだ STOP を受け入れ、再開要求を繰り返さず時間上限まで監視することを確認します。</summary>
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

    /// <summary>試合中の最初の STOP では監視を終えず、通常開始に戻っても時間上限への到達は成功としないことを確認します。</summary>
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

    /// <summary>直接フリーキックからプレーを再開して再び STOP になっても、制御操作を送らず時間上限まで監視することを確認します。</summary>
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

    /// <summary>HALT の解除後に同じ前半で番号が進んだ青の配置指示を受け入れ、追加の制御操作をせず時間上限まで監視することを確認します。</summary>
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

    /// <summary>HALT の解除後に API の配置先チームが不明な黄配置や、配置ではない直接フリーキックを受け入れないことを確認します。</summary>
    [Theory]
    [InlineData(Referee.Types.Command.BallPlacementYellow, "BallPlacement", "BallPlacement")]
    [InlineData(Referee.Types.Command.DirectFreeYellow, "Direct", "FreeKick")]
    public async Task ContinueMatchRejectsUnrelatedFreshStateAfterResumeFromHalt(
        Referee.Types.Command command, string apiCommand, string apiPhase)
    {
        var stage = Referee.Types.Stage.NormalFirstHalf;
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.NormalStart, 30, Stage: stage, PacketTimestamp: 300);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Halt, 31, stage, 301,
                "Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)),
            Observation(2, command, 32, stage, 302,
                apiCommand, apiPhase, "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25)));
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(25), "RESUME_FROM_HALT"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.Contains("did not produce its required fresh state", failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    /// <summary>後半の HALT 解除で一瞬の STOP を見逃しても、黄の公式配置から試合終了まで監視を続けることを確認します。</summary>
    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(3u, 2u)]
    public async Task ContinueMatchAcceptsYellowPlacementWhenStopWasMissedAfterResumeFromHalt(uint blueScore, uint yellowScore)
    {
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(36), "RESUME_FROM_HALT"));

        var result = await ResumeWithYellowPlacementAsync(control, YellowPlacementAfterHalt(blueScore, yellowScore));

        Assert.Equal(RefereeMatchTerminationKind.PostGame, result.Kind);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    /// <summary>古い黄配置、別のハーフ、指令番号の据え置き、UDP と API の不一致を再開の根拠に使わないことを確認します。</summary>
    [Theory]
    [InlineData("counter")]
    [InlineData("packet")]
    [InlineData("udpAge")]
    [InlineData("apiAge")]
    [InlineData("half")]
    [InlineData("apiStage")]
    [InlineData("apiPhase")]
    [InlineData("commandTeam")]
    [InlineData("phaseTeam")]
    [InlineData("missingBlueScore")]
    [InlineData("missingYellowScore")]
    [InlineData("missingBothScores")]
    [InlineData("missingApiScore")]
    [InlineData("differentScore")]
    public async Task ContinueMatchRejectsUnconfirmedYellowPlacementAfterResumeFromHalt(string mismatch)
    {
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(36), "RESUME_FROM_HALT"));
        var placement = YellowPlacementAfterHalt();
        var udp = placement.Udp;
        var api = placement.ApiSnapshot!;
        var invalid = mismatch switch
        {
            "counter" => placement with { Udp = udp with { CommandCounter = 38 } },
            "packet" => placement with { Udp = udp with { PacketTimestamp = 380 } },
            "udpAge" => placement with { UdpReceivedAtTimestamp = 0 },
            "apiAge" => placement with { ApiMatchStateParsedAtTimestamp = 0 },
            "half" => placement with
            {
                Udp = udp with { Stage = Referee.Types.Stage.NormalFirstHalf },
                ApiStage = "NORMAL_FIRST_HALF",
                ApiSnapshot = api with { Stage = "NORMAL_FIRST_HALF" },
            },
            "apiStage" => placement with { ApiSnapshot = api with { Stage = "NORMAL_FIRST_HALF" } },
            "apiPhase" => placement with { ApiPhase = "Stop" },
            "commandTeam" => placement with { ApiSnapshot = api with { CommandForTeam = "BLUE" } },
            "phaseTeam" => placement with { ApiSnapshot = api with { PhaseForTeam = "BLUE" } },
            "missingBlueScore" => placement with { Udp = udp with { HasBlueScore = false } },
            "missingYellowScore" => placement with { Udp = udp with { HasYellowScore = false } },
            "missingBothScores" => placement with { Udp = udp with { HasBlueScore = false, HasYellowScore = false } },
            "missingApiScore" => placement with { ApiSnapshot = api with { BlueScore = null } },
            "differentScore" => placement with { ApiSnapshot = api with { YellowScore = 1 } },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch)),
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ResumeWithYellowPlacementAsync(control, invalid));

        Assert.Contains("did not produce its required fresh state", failure.Message, StringComparison.Ordinal);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
    }

    /// <summary>黄配置の得点が欠けたか一致しない間は得点待ちを記録し、完全な得点が届けば再送せずに監視を続けることを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinueMatchWaitsForCompleteYellowPlacementScoresWithoutResending(bool scoresDiffer)
    {
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(36), "RESUME_FROM_HALT"));
        var placement = YellowPlacementAfterHalt();
        var unconfirmed = scoresDiffer
            ? placement with { ApiSnapshot = placement.ApiSnapshot! with { YellowScore = 1 } }
            : placement with { Udp = placement.Udp with { HasBlueScore = false } };
        var complete = placement with { RequestSequence = 3, Udp = placement.Udp with { PacketTimestamp = 401 } };
        var decisions = new List<RefereeLoopDecisionRecord>();

        var result = await ResumeWithYellowPlacementAsync(control, null, decisions.Add, unconfirmed, complete);

        Assert.Equal(RefereeMatchTerminationKind.PostGame, result.Kind);
        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
        var waiting = Assert.Single(decisions, item => item.LifecycleObservation?.RequestSequence == unconfirmed.RequestSequence);
        Assert.Equal("continue_yellow_placement_scores_not_confirmed", waiting.Decision);
        Assert.Null(waiting.FailureType);
    }

    /// <summary>得点未確認の黄配置より新しくないパケットは無視したと記録し、新しい完全な黄配置だけで監視を続けることを確認します。</summary>
    [Theory]
    [InlineData(40u, 399ul, false)]
    [InlineData(39u, 401ul, false)]
    [InlineData(40u, 400ul, false)]
    [InlineData(40u, 399ul, true)]
    [InlineData(39u, 401ul, true)]
    [InlineData(40u, 400ul, true)]
    public async Task ContinueMatchIgnoresReorderedYellowPlacementWhileWaitingForScores(
        uint commandCounter, ulong packetTimestamp, bool hasFreshReplacement)
    {
        var control = new LifecycleControlClient(
            ContinueState("Halt", "Halt", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(36), "RESUME_FROM_HALT"));
        var placement = YellowPlacementAfterHalt();
        var incomplete = placement with { Udp = placement.Udp with { HasBlueScore = false } };
        var reordered = placement with
        {
            RequestSequence = 3,
            Udp = placement.Udp with { CommandCounter = commandCounter, PacketTimestamp = packetTimestamp },
        };
        var complete = placement with { RequestSequence = 4, Udp = placement.Udp with { PacketTimestamp = 401 } };
        var observed = new List<RefereeCommandSnapshot>();
        var decisions = new List<RefereeLoopDecisionRecord>();
        Task Observe(RefereeLifecycleObservation observation, CancellationToken cancellationToken)
        {
            observed.Add(observation.Udp);
            return Task.CompletedTask;
        }

        if (hasFreshReplacement)
        {
            var result = await ResumeWithYellowPlacementAsync(control, Observe, decisions.Add, incomplete, reordered, complete);
            Assert.Equal(RefereeMatchTerminationKind.PostGame, result.Kind);
            Assert.Equal(complete.Udp, Assert.Single(observed, item => item.Command == Referee.Types.Command.BallPlacementYellow));
        }
        else
        {
            // The next real state is a direct free kick. It cannot confirm this resume without the placement.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ResumeWithYellowPlacementAsync(control, Observe, decisions.Add, incomplete, reordered));
            Assert.DoesNotContain(observed, item => item.Command == Referee.Types.Command.BallPlacementYellow);
        }

        Assert.Equal([GameControllerContinueAction.ResumeFromHalt], control.Actions);
        var ignored = Assert.Single(decisions, item => item.LifecycleObservation?.RequestSequence == reordered.RequestSequence);
        Assert.Equal("continue_yellow_placement_observation_not_newer", ignored.Decision);
        Assert.Null(ignored.FailureType);
    }

    private static RefereeLifecycleObservation YellowPlacementAfterHalt(uint blueScore = 0, uint yellowScore = 0)
    {
        var remaining = TimeSpan.FromSeconds(36);
        var placement = Observation(2, Referee.Types.Command.BallPlacementYellow, 40,
            Referee.Types.Stage.NormalSecondHalf, 400, "BallPlacement", "BallPlacement", "NORMAL_SECOND_HALF",
            remaining, Referee.Types.Command.DirectFreeYellow,
            new(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
                "NORMAL_SECOND_HALF", remaining, "DIRECT", "YELLOW", CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW",
                BlueScore: blueScore, YellowScore: yellowScore), blueScore, yellowScore);
        return WithEvidenceTimes(placement, new MatchDeadlineClock { Timestamp = 6000 }, 6000, 6000, 6000);
    }

    private static Task<RefereeMatchTerminationResult> ResumeWithYellowPlacementAsync(
        LifecycleControlClient control, params RefereeLifecycleObservation[] placements) =>
        ResumeWithYellowPlacementAsync(control, null, null, placements);

    private static Task<RefereeMatchTerminationResult> ResumeWithYellowPlacementAsync(
        LifecycleControlClient control, Func<RefereeLifecycleObservation, CancellationToken, Task>? onObservation,
        Action<RefereeLoopDecisionRecord>? onLoopDecision, params RefereeLifecycleObservation[] placements)
    {
        var stage = Referee.Types.Stage.NormalSecondHalf;
        var remaining = TimeSpan.FromSeconds(36);
        var observations = new ExhaustingLifecycleObservationSource([
            Observation(1, Referee.Types.Command.Halt, 38, stage, 380,
                "Halt", "Halt", "NORMAL_SECOND_HALF", remaining, Referee.Types.Command.DirectFreeYellow),
            // STOP (39) passed between observations.
            .. placements,
            Observation(2 + placements.Length, Referee.Types.Command.DirectFreeYellow, 41, stage, 410,
                "Direct", "Running", "NORMAL_SECOND_HALF", remaining),
            Observation(3 + placements.Length, Referee.Types.Command.Stop, 42, Referee.Types.Stage.PostGame, 420,
                "Stop", "Stop", "POST_GAME", null)]);
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        return fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 37, Stage: stage, PacketTimestamp: 370),
            TimeSpan.FromSeconds(1), CancellationToken.None, onObservation, onLoopDecision: onLoopDecision);
    }

    /// <summary>HALT の解除後に青の配置指示が届いても、指令番号が進んでいなければ再開後の状態として認めないことを確認します。</summary>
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

    /// <summary>同じ指令番号の HALT が続く間、時間上限までに再開要求を一度しか送らないことを確認します。</summary>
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

    /// <summary>時計が残っていても、停止中の次の指令が実行可能な強制開始なら送信すること。</summary>
    [Fact]
    public async Task ContinueMatchIssuesReadyManualForceStartForStoppedNextCommandEvenWhileClockHasTimeLeft()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf),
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
        var sent = Assert.Single(loopRecords, record => record.Decision == "continue_action_sent");
        Assert.Equal(1, sent.LifecycleObservation?.RequestSequence);
        Assert.Contains(sent.ActionEvidence!, evidence => evidence.EventName == "socket_boundary_validation" &&
            evidence.Action == nameof(GameControllerContinueAction.ForceStart) && evidence.Outcome == "approved");
        // The main path consumes observation 2 before sending. Only observation 3 can be an observed effect.
        var effect = Assert.Single(loopRecords, record => record.ActionEvidence!.Any(evidence =>
            evidence.EventName == "pending_effect" && evidence.Outcome == "observed"));
        Assert.Equal(3, effect.LifecycleObservation?.RequestSequence);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T00:00:00Z"), sent.ContinuationReadAtUtc);
    }

    /// <summary>実行可能な手動候補が強制開始だけなら通常どおり強制開始すること。</summary>
    [Fact]
    public async Task ContinueMatchKeepsNormalForceStartWhenItIsTheOnlyReadyManualOffer()
    {
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 50,
            Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500, BlueScore: 9, YellowScore: 8,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true);
        var first = Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart,
            ForceStartApiSnapshot() with { BlueScore = 10, YellowScore = 8 },
            blueScore: 10, yellowScore: 8) with
        {
            ApiContinuation = new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN", 10, 8),
        };
        var next = Observation(2, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalSecondHalf, 502,
            "ForceStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "FORCE_START", "UNKNOWN", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new BlockingAfterFirstLifecycleObservationSource(first,
                ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf),
                next with { RequestSequence = 3, Udp = next.Udp with { CommandCounter = 52, PacketTimestamp = 503 } }));

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial,
            TimeSpan.FromMilliseconds(150), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal([GameControllerContinueAction.ForceStart], control.Actions);
    }

    /// <summary>強制開始の送信例外を記録し、審判が受信したとはみなさないこと。</summary>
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
            new SequenceLifecycleObservationSource(observation,
                ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf)));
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

    /// <summary>同じ観測に対する呼び出し元の処理と API 再読み取りで生じた入出力エラーを区別することを確認します。</summary>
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

    /// <summary>強制開始を送信できても新たな指令を受信しなければ反映未確認と記録すること。</summary>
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
            new BlockingAfterFirstLifecycleObservationSource(observation,
                ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf)));
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromMilliseconds(150),
            CancellationToken.None, onDiagnostic: diagnostics.Add);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_returned");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_not_observed_at_timeout" &&
            item.Reason == "no_fresh_force_start_before_match_timeout" && item.RelatedCommandCounter == 51);
        Assert.DoesNotContain(diagnostics, item => item.EventName == "force_start_observed");
    }

    /// <summary>再確認の結果、次のステージへの移行を選ぶと、送信が例外になっても強制開始は未選択と記録し、強制開始の送信履歴は残さないことを確認します。</summary>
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

    /// <summary>再確認で次の段階への移行から強制開始に変わった場合、強制開始を記録すること。</summary>
    [Fact]
    public async Task ContinueMatchRecordsForceStartWhenRecheckChangesNextStageToForceStart()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500);
        var observations = new BlockingAfterFirstLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalFirstHalf, 501,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.Zero,
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot(stage: "NORMAL_FIRST_HALF", stageTimeLeft: TimeSpan.Zero)),
            ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalFirstHalf),
            Observation(3, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalFirstHalf, 503,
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
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_started");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_returned");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_observed");
    }

    /// <summary>UDP が強制開始、API がキックオフを示す場合、強制開始を拒否すること。</summary>
    [Fact]
    public async Task ContinueMatchRejectsForceStartWhenUdpForceStartDisagreesWithApiKickoff()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500);
        var observations = new BlockingAfterFirstLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalFirstHalf, 501,
                "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.Zero,
                Referee.Types.Command.ForceStart,
                ForceStartApiSnapshot(nextCommand: "KICKOFF", stage: "NORMAL_FIRST_HALF", stageTimeLeft: TimeSpan.Zero)));
        var control = new LifecycleControlClient(new GameControllerContinuationState(
            "Stop", "Stop", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(17),
            [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            "KICKOFF", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial, TimeSpan.FromMilliseconds(150),
            CancellationToken.None, onDiagnostic: diagnostics.Add);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_context_mismatch_observed" &&
            item.Reason == "api_force_start_context_mismatch_after_recheck");
        Assert.DoesNotContain(diagnostics, item => item.EventName == "force_start_send_started");
    }

    /// <summary>再確認で UDP と API の次の指令が一致しなければ強制開始を拒否すること。</summary>
    [Fact]
    public async Task ContinueMatchRejectsRecheckedForceStartWhenUdpAndApiNextCommandsDisagree()
    {
        var initial = ScoreMatchInitial();
        var first = ScoreDifferenceObservation(10, 8, 101, requestSequence: 1);
        var latest = Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.NormalSecondHalf, 102,
            "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
            Referee.Types.Command.ForceStart,
            ForceStartApiSnapshot(nextCommand: "KICKOFF", stageTimeLeft: TimeSpan.FromSeconds(17)),
            blueScore: 10, yellowScore: 8) with
        {
            ApiContinuation = new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "KICKOFF", "UNKNOWN", 10, 8),
        };
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(first, latest));

        var result = await fixture.ContinueMatchUntilPostGameAsync(initial,
            TimeSpan.FromMilliseconds(75), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
    }

    /// <summary>強制開始の後に終了指令を送り、試合終了を確認できること。</summary>
    [Fact]
    public async Task ContinueMatchForceStartProgressesThroughEndGameToPostGame()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf),
            Observation(3, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalSecondHalf, 503,
                "ForceStart", "Running", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17)),
            Observation(4, Referee.Types.Command.Stop, 53, Referee.Types.Stage.NormalSecondHalf, 504,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero) with
            {
                Udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 53,
                    Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 504,
                    StageTimeLeftMicroseconds: 0, HasBlueTeamInfo: true, HasYellowTeamInfo: true,
                    HasBlueScore: true, HasYellowScore: true),
            },
            Observation(5, Referee.Types.Command.Stop, 54, Referee.Types.Stage.NormalSecondHalf, 505,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                apiSnapshot: MatchApiSnapshot("NORMAL_SECOND_HALF", 0, 0), blueScore: 0, yellowScore: 0) with
            {
                Udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 54,
                    Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 505,
                    StageTimeLeftMicroseconds: 0, HasBlueTeamInfo: true, HasYellowTeamInfo: true,
                    HasBlueScore: true, HasYellowScore: true),
                ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                    "END_GAME", 0, 0),
            },
            Observation(6, Referee.Types.Command.Stop, 55, Referee.Types.Stage.NormalSecondHalf, 506,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                apiSnapshot: MatchApiSnapshot("NORMAL_SECOND_HALF", 0, 0), blueScore: 0, yellowScore: 0) with
            {
                Udp = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 55,
                    Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 506,
                    StageTimeLeftMicroseconds: 0, HasBlueTeamInfo: true, HasYellowTeamInfo: true,
                    HasBlueScore: true, HasYellowScore: true),
                ApiContinuation = ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                    "END_GAME", 0, 0),
            },
            Observation(7, Referee.Types.Command.Stop, 56, Referee.Types.Stage.PostGame, 507,
                "Stop", "Stop", "POST_GAME", TimeSpan.Zero));
        var control = new LifecycleControlClient(
            new GameControllerContinuationState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN"),
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero, "END_GAME", 0, 0));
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

    /// <summary>強制開始に対して想定外の審判指令が返った場合に失敗とすること。</summary>
    [Fact]
    public async Task ContinueMatchFailsWhenForceStartProducesAnUnexpectedRefereeEffect()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf),
            Observation(3, Referee.Types.Command.NormalStart, 52, Referee.Types.Stage.NormalSecondHalf, 503,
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

    /// <summary>手動操作後に古い状態へ戻った強制開始の結果を拒否すること。</summary>
    [Fact]
    public async Task ContinueMatchRejectsRegressingForceStartEffectAfterManualAction()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf),
            Observation(3, Referee.Types.Command.ForceStart, 50, Referee.Types.Stage.NormalSecondHalf, 500,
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

    /// <summary>別の試合段階で観測した強制開始を今回の操作結果にしないこと。</summary>
    [Fact]
    public async Task ContinueMatchRejectsForceStartEffectForDifferentStage()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 50, Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 500);
        var observations = new SequenceLifecycleObservationSource(
            Observation(1, Referee.Types.Command.Stop, 51, Referee.Types.Stage.NormalSecondHalf, 501,
                "Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(17),
                Referee.Types.Command.ForceStart, ForceStartApiSnapshot()),
            ReadyForceStartGuardObservation(2, 51, 502, Referee.Types.Stage.NormalSecondHalf),
            Observation(3, Referee.Types.Command.ForceStart, 52, Referee.Types.Stage.NormalFirstHalf, 503,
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

    /// <summary>観測した API の次指令や対象チームが強制開始の条件に合わなければ、不一致を記録し操作せず時間上限まで待つことを確認します。</summary>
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

    /// <summary>送信直前に読み取った次指令や対象チームが観測時の API と一致しない場合は、強制開始を送らず時間上限まで待つことを確認します。</summary>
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

    /// <summary>送信前の再確認で前半の状態や HALT が返り、観測した後半の STOP と食い違う場合は強制開始を送らないことを確認します。</summary>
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

    /// <summary>強制開始が禁止・自動実行可または続行上の問題を伴う手動実行可なら、見送った理由を記録し操作せず待つことを確認します。</summary>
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

    /// <summary>手動で強制開始できるとの通知があっても、観測に対応する API の状態が欠けていれば送信せず時間上限まで待つことを確認します。</summary>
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

    /// <summary>HALT の解除が無効で続行上の問題もある場合は、操作せず時間上限まで待つことを確認します。</summary>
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

    /// <summary>前半の残り時間がゼロで次のステージと次の指令の両方が提示されると、次のステージへの移行だけを要求することを確認します。</summary>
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

    /// <summary>制御状態の読み取り中または操作の送信中に時間上限を迎えると、最後の HALT とその指令番号を結果に残すことを確認します。</summary>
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

    /// <summary>制御状態の読み取り中に呼び出し元がキャンセルした場合は、時間上限の結果に変えずキャンセル例外を返すことを確認します。</summary>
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
        GameControllerMatchSnapshot? apiSnapshot = null,
        uint blueScore = 0,
        uint yellowScore = 0) =>
        new(sequence, new(command, counter, Stage: stage, PacketTimestamp: packetTimestamp,
                NextCommand: nextCommand, BlueScore: blueScore, YellowScore: yellowScore,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true),
            apiCommand, apiPhase, apiStage, stageTimeLeft,
            apiSnapshot ?? (stage == Referee.Types.Stage.PostGame
                ? new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, apiStage,
                    BlueScore: blueScore, YellowScore: yellowScore)
                : null));

    private static RefereeLifecycleObservation WithEvidenceTimes(
        RefereeLifecycleObservation observation,
        TimeProvider clock,
        long udpReceivedAt,
        long matchStateParsedAt,
        long continuationParsedAt) => observation with
        {
            UdpReceivedAtTimestamp = udpReceivedAt,
            ApiParsedAtTimestamp = Math.Max(matchStateParsedAt, continuationParsedAt),
            ApiMatchStateParsedAtTimestamp = matchStateParsedAt,
            ApiContinuationParsedAtTimestamp = continuationParsedAt,
            ObservationClock = clock,
        };

    private static GameControllerMatchSnapshot ForceStartApiSnapshot(
        string? nextCommand = "FORCE_START",
        string? nextCommandForTeam = "UNKNOWN",
        string stage = "NORMAL_SECOND_HALF",
        TimeSpan? stageTimeLeft = null) =>
        new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, stage,
            stageTimeLeft ?? TimeSpan.FromSeconds(17), nextCommand, nextCommandForTeam);

    private static RefereeLifecycleObservation ReadyForceStartGuardObservation(
        long sequence, uint counter, ulong packetTimestamp, Referee.Types.Stage stage)
    {
        var stageName = stage == Referee.Types.Stage.NormalFirstHalf ? "NORMAL_FIRST_HALF" : "NORMAL_SECOND_HALF";
        var timeLeft = TimeSpan.FromSeconds(17);
        return Observation(sequence, Referee.Types.Command.Stop, counter, stage, packetTimestamp,
            "Stop", "Stop", stageName, timeLeft, Referee.Types.Command.ForceStart,
            ForceStartApiSnapshot(stage: stageName, stageTimeLeft: timeLeft)) with
        {
            ApiContinuation = new("Stop", "Stop", stageName, timeLeft,
                [new("FORCE_START", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
                "FORCE_START", "UNKNOWN"),
        };
    }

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
        string action,
        uint? blueScore = null,
        uint? yellowScore = null) =>
        new(command, phase, stage, stageTimeLeft,
            [new(action, "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            NextCommand: action == "END_GAME" ? "KICKOFF" : null,
            NextCommandForTeam: action == "END_GAME" ? "BLUE" : null,
            BlueScore: blueScore, YellowScore: yellowScore);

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

        public async Task<bool> SendContinueActionAsync(
            GameControllerContinueAction action,
            Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await validateAfterInitialOutput(cancellationToken).ConfigureAwait(false))
                return false;
            await SendContinueActionAsync(action, cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    // Models an older pseudo client that implements only the original, unguarded send member.
    private sealed class LegacyControlClient : IGameControllerControlClient
    {
        public List<GameControllerContinueAction> Actions { get; } = [];

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            Task.FromResult<GameControllerContinuationState?>(null);

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class GuardedLifecycleControlClient(GameControllerContinuationState state)
        : IGameControllerControlClient
    {
        public List<GameControllerContinueAction> Actions { get; } = [];
        public bool ValidatedAfterInitialOutput { get; private set; }

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            Task.FromResult<GameControllerContinuationState?>(state);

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
            if (!await validateAfterInitialOutput(cancellationToken).ConfigureAwait(false))
                return false;
            Actions.Add(action);
            return true;
        }
    }

    private sealed class SocketBoundaryControlClient(uint blueScore = 10, uint yellowScore = 8)
        : IGameControllerControlClient
    {
        public List<GameControllerContinueAction> Actions { get; } = [];
        public bool InitialOutputWasReceived { get; private set; }

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            Task.FromResult<GameControllerContinuationState?>(
                ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20),
                    "END_GAME", blueScore, yellowScore));

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }

        public async Task<bool> SendContinueActionAsync(
            GameControllerContinueAction action,
            Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
            CancellationToken cancellationToken)
        {
            // This override models the production transport after connect and the first Output message.
            InitialOutputWasReceived = true;
            if (!await validateAfterInitialOutput(cancellationToken))
                return false;
            Actions.Add(action);
            return true;
        }
    }

    private sealed class WebSocketSequenceControlClient(TimeProvider clock, params WebSocket[] sockets)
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
            }, timeProvider: clock).ReadContinuationStateWithTimingAsync(cancellationToken);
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
