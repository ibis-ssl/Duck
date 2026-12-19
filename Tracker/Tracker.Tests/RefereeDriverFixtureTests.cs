using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;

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

        var result = await fixture.DriveToActiveAsync(CancellationToken.None,
            observeLifecycle: (observation, _) =>
            {
                observed.Add(observation.Udp);
                return Task.CompletedTask;
            });

        Assert.Equal(Referee.Types.Command.NormalStart, result.Command);
        Assert.Equal([placement], observed);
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

        RefereeCommandSnapshot? stoppedAtCallback = null;
        await fixture.DriveToActiveAsync(CancellationToken.None, (stop, _) =>
        {
            stoppedAtCallback = stop;
            Assert.Equal([GameControllerContinueAction.ResumeFromHalt], client.Actions);
            return Task.CompletedTask;
        });

        Assert.Equal(11u, stoppedAtCallback?.CommandCounter);
        Assert.Equal(Referee.Types.Command.Stop, stoppedAtCallback?.Command);
        Assert.Equal(
            ["ResumeFromHalt", "NextCommand", "NormalStart"],
            client.Actions.Select(action => action.ToString()));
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

    /// <summary>同じ試合の準備待ちだけを通知し、開始可能になるまで指令を再送しないこと。</summary>
    [Theory]
    [InlineData("WAITING", "BLUE", 1)]
    [InlineData("WAITING", "YELLOW", 0)]
    [InlineData("BLOCKED", "BLUE", 0)]
    [InlineData("READY_MANUAL", "BLUE", 0)]
    public async Task InitialKickoffOnlyExtendsForMatchingWaitingAction(string state, string team, int expected)
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1, YellowTeamName: "ibis",
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100, NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var preparation = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 2,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 200,
            BlueScore: 0, YellowScore: 0, NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var observations = new SequenceLifecycleObservationSource(
            KickoffObservation(1, preparation with { PacketTimestamp = 201 }),
            KickoffObservation(2, preparation with { PacketTimestamp = 202 }));
        var client = new LifecycleControlClient(
            KickoffContinuation(preparation, state) with
            {
                NextCommandForTeam = team,
                ContinueActions = [new("NORMAL_START", "UNKNOWN", state, true, ["2 s left for preparation"])],
            },
            KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(stop, preparation), client, observations);
        var waits = 0;
        var ready = await fixture.SendInitialKickoffAsync(stop,
            (_, token) => client.SendContinueActionAsync(GameControllerContinueAction.NormalStart, token),
            () => waits++, CancellationToken.None);

        Assert.Equal(expected, waits);
        Assert.Equal(202ul, ready?.PacketTimestamp);
        Assert.Equal([GameControllerContinueAction.NextCommand, GameControllerContinueAction.NormalStart], client.Actions);
    }

    /// <summary>準備待ちの途中で審判が変わった場合は別の審判に開始指令を送らないこと。</summary>
    [Fact]
    public async Task InitialKickoffRejectsChangedRefereeAfterWaiting()
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1,
            Stage: Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp: 100, SourceIdentifier: "gc",
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var preparation = stop with
        {
            Command = Referee.Types.Command.PrepareKickoffBlue, CommandCounter = 2,
            PacketTimestamp = 200, NextCommand = Referee.Types.Command.PrepareKickoffBlue,
            BlueScore = 0, YellowScore = 0,
        };
        var observations = new SequenceLifecycleObservationSource(
            KickoffObservation(1, preparation with { PacketTimestamp = 201 }),
            KickoffObservation(2, preparation with { PacketTimestamp = 202, SourceIdentifier = "other" }));
        var client = new LifecycleControlClient(
            KickoffContinuation(preparation, "WAITING"), KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(stop, preparation), client, observations);
        var waits = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.SendInitialKickoffAsync(stop,
            (_, token) => client.SendContinueActionAsync(GameControllerContinueAction.NormalStart, token),
            () => waits++, CancellationToken.None));

        Assert.Equal(1, waits);
        Assert.Equal([GameControllerContinueAction.NextCommand], client.Actions);
    }

    /// <summary>準備から観測まで一貫していても、開始前と違う審判・チーム・得点なら待機も送信もしないこと。</summary>
    [Theory]
    [InlineData("source")]
    [InlineData("blue")]
    [InlineData("yellow")]
    [InlineData("score")]
    public async Task InitialKickoffRejectsForeignPreparation(string mismatch)
    {
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1, Stage: Referee.Types.Stage.NormalFirstHalfPre,
            PacketTimestamp: 100, BlueTeamName: "Blue", YellowTeamName: "Yellow", SourceIdentifier: "gc",
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var preparation = stop with
        {
            Command = Referee.Types.Command.PrepareKickoffBlue, CommandCounter = 2,
            PacketTimestamp = 200, NextCommand = Referee.Types.Command.PrepareKickoffBlue,
            SourceIdentifier = mismatch == "source" ? "other" : stop.SourceIdentifier,
            BlueTeamName = mismatch == "blue" ? "other" : stop.BlueTeamName,
            YellowTeamName = mismatch == "yellow" ? "other" : stop.YellowTeamName,
            BlueScore = mismatch == "score" ? 1u : 0u,
        };
        var client = new LifecycleControlClient(
            KickoffContinuation(preparation, "WAITING"), KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(stop, preparation), client,
            new ExhaustingLifecycleObservationSource(KickoffObservation(1, preparation), KickoffObservation(2, preparation)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.SendInitialKickoffAsync(stop,
            (_, _) => throw new Xunit.Sdk.XunitException("Unexpected NORMAL_START"),
            () => Assert.Fail("Unexpected extension"), CancellationToken.None));
        Assert.Equal(0, client.ReadCount);
        Assert.Equal([GameControllerContinueAction.NextCommand], client.Actions);
    }

    /// <summary>実際の期限タイマーを進め、同一試合の準備待ちだけが15秒を越え、20秒以降や結果不明時は再送しないこと。</summary>
    [Theory]
    [InlineData("ready", 17)]
    [InlineData("ready", 17, true)]
    [InlineData("changed_stop", 17, false)]
    [InlineData("changed_stop", 17, true)]
    [InlineData("changed_prepare", 17, false)]
    [InlineData("changed_prepare", 17, true)]
    [InlineData("deadline", 20)]
    [InlineData("never_ready", 20)]
    [InlineData("owner_cancel", 16)]
    [InlineData("unknown", 17)]
    [InlineData("stale_waiting", 17)]
    [InlineData("stale_ready", 19)]
    [InlineData("waiting_at_15", 17)]
    public async Task InitialKickoffObservesOneBoundedWindow(string scenario, int readyAt, bool yellow = false)
    {
        var clock = new ManualDeadlineClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: clock);
        var offered = yellow ? Referee.Types.Command.PrepareKickoffYellow : Referee.Types.Command.PrepareKickoffBlue;
        var opposite = yellow ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow;
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1, Stage: Referee.Types.Stage.NormalFirstHalfPre,
            PacketTimestamp: 100, BlueTeamName: "Blue", YellowTeamName: "Yellow", SourceIdentifier: "gc", NextCommand: offered);
        var latestStop = scenario == "changed_stop" ? stop with { NextCommand = opposite } : stop;
        var prepared = scenario == "changed_prepare" ? opposite : offered;
        var prep = stop with { Command = prepared, CommandCounter = 2, PacketTimestamp = 200, NextCommand = prepared };
        var waitingTime = TimeSpan.FromSeconds(scenario == "stale_waiting" ? 8 : 13).Ticks;
        var readyTime = TimeSpan.FromSeconds(scenario == "stale_ready" ? 13 : 14).Ticks;
        var observations = new ExhaustingLifecycleObservationSource(
            WithEvidenceTimes(KickoffObservation(1, prep with { PacketTimestamp = 201 }), clock, waitingTime, waitingTime, waitingTime),
            WithEvidenceTimes(KickoffObservation(2, prep with { PacketTimestamp = 202 }), clock, readyTime, readyTime, readyTime));
        using var ownerCancel = new CancellationTokenSource();
        var client = new LifecycleControlClient(KickoffContinuation(prep, "WAITING"), KickoffContinuation(prep, scenario == "never_ready" ? "WAITING" : "READY_AUTO"))
        {
            OnRead = read =>
            {
                clock.Advance(TimeSpan.FromSeconds(read == 1 ? scenario == "waiting_at_15" ? 15 : 14 : readyAt - 14));
                if (scenario == "owner_cancel" && read == 2) ownerCancel.Cancel();
            },
        };
        var driver = new RefereeDriverFixture(new FakeRefereeCommandSource(latestStop, prep), client, observations);
        var attempts = 0;
        Task Send(RefereeCommandSnapshot snapshot, CancellationToken token)
        {
            attempts++;
            Assert.Equal(202ul, snapshot.PacketTimestamp);
            Assert.True(diagnostics.BeginAction(GameControllerContinueAction.NormalStart));
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendStarted, null);
            IOException? error = scenario == "unknown" ? new IOException("socket closed") : null;
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendFinished, error);
            if (error is not null)
                throw error;
            return Task.CompletedTask;
        }

        var active = stop with
        {
            Command = Referee.Types.Command.NormalStart, CommandCounter = 3, Stage = Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp = 300, CommandTimestamp = 250,
        };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running,
            Stage: "NORMAL_FIRST_HALF", BlueScore: 0, YellowScore: 0, BlueTeamName: "Blue", YellowTeamName: "Yellow");
        Task<RefereeLifecycleObservation> Run() => WindowsDevelopmentMatch.SendAndConfirmInitialKickoffAsync(stop, driver, Send,
            (_, _) => Task.FromResult(new RefereeLifecycleObservation(3, active, "NormalStart", "Running",
                api.Stage, null, api) { MatchedAtTimestamp = clock.GetTimestamp() }), diagnostics, ownerCancel.Token, clock);

        if (scenario is "changed_stop" or "changed_prepare")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Run);
            Assert.Equal(0, client.ReadCount);
            Assert.Equal(TimeSpan.FromSeconds(15), diagnostics.PreparationBudget);
            Assert.Equal(0, attempts);
            if (scenario == "changed_stop")
                Assert.Empty(client.Actions);
            else
                Assert.Equal([GameControllerContinueAction.NextCommand], client.Actions);
            return;
        }

        if (scenario == "ready")
            Assert.Equal(active, (await Run()).Udp);
        else if (scenario == "unknown")
        {
            await Assert.ThrowsAsync<IOException>(Run);
            Assert.Equal("send_failed_outcome_unknown", Assert.Single(diagnostics.Snapshot()).LocalSendOutcome);
        }
        else if (scenario == "stale_ready")
            Assert.Contains("additional lifecycle", (await Assert.ThrowsAsync<InvalidOperationException>(Run)).Message);
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        Assert.Equal(TimeSpan.FromSeconds(scenario is "stale_waiting" or "waiting_at_15" ? 15 : 20), diagnostics.PreparationBudget);
        Assert.Equal(scenario is "ready" or "unknown" ? 1 : 0, attempts);
        Assert.Equal([GameControllerContinueAction.NextCommand], client.Actions);

        diagnostics.Finish(scenario == "ready" ? "passed" : "fixture_terminated");
        var trace = InitialKickoffMcapTests.RoundTrip(diagnostics.Summary);
        var expected = scenario switch
        {
            "ready" => "extended_sent_locally",
            "deadline" or "never_ready" => "extended_expired_without_send",
            "unknown" => "wire_outcome_unproven",
            "stale_waiting" or "waiting_at_15" => "expired_without_extension_or_send",
            _ => "preparation_outcome_unproven",
        };
        Assert.Equal(expected, trace!.Decision);
        Assert.Equal(offered.ToString(), trace.OfferedCommand);
        Assert.Equal(stop.CommandCounter, trace.OfferCounter);
        Assert.Equal(15000d, trace.OrdinaryLimitMs);
        Assert.Equal(scenario is "ready" or "unknown" ? prep.CommandCounter : (uint?)null, trace.PreparationCounter);
        Assert.Equal(attempts, trace.WireAttempts);
        Assert.Equal(scenario is "ready" or "unknown" ? 17000d : (double?)null, trace.ReadyMs);
        Assert.Equal(scenario == "ready" ? 17000d : (double?)null, trace.LocalSendCompletedMs);
        if (scenario is "ready" or "deadline" or "never_ready")
        {
            Assert.Equal(14000d, trace.FirstFreshWaitingMs);
            Assert.Equal(20000d, trace.EffectiveLimitMs);
            Assert.Equal(scenario == "ready" ? (double?)null : 20000d, trace.PreparationDeadlineObservedMs);
        }
        if (scenario == "owner_cancel") Assert.Null(trace.PreparationDeadlineObservedMs);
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
            KickoffObservation(2, preparation with { PacketTimestamp = 202 }));
        var client = new LifecycleControlClient(
            KickoffContinuation(preparation, "READY_MANUAL"),
            KickoffContinuation(preparation, "READY_AUTO"));
        var fixture = new RefereeDriverFixture(source, client, observations);

        var result = await fixture.DriveToActiveAsync(CancellationToken.None);

        Assert.Equal(Referee.Types.Command.NormalStart, result.Command);
        Assert.Equal(2, client.ReadCount);
        Assert.Equal([GameControllerContinueAction.NextCommand, GameControllerContinueAction.NormalStart],
            client.Actions);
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

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMinutes(5), CancellationToken.None, null, null, deadline);

        Assert.Equal(expected, result.IsSuccess);
        Assert.Equal(expected ? Referee.Types.Stage.PostGame : initial.Stage, result.LastSnapshot.Stage);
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

    /// <summary>送信直前に新しい試合終了を確認したら、重ねて終了指令を送らないこと。</summary>
    [Fact]
    public async Task ContinueMatchReturnsFreshPostGameObservedAtSocketBoundaryWithoutSendingAgain()
    {
        var postGame = Observation(3, Referee.Types.Command.Stop, 13, Referee.Types.Stage.PostGame, 103,
            "Stop", "Stop", "POST_GAME", null);
        var control = new SocketBoundaryControlClient();
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(
                ScoreDifferenceObservation(10, 8, 101, requestSequence: 1),
                ScoreDifferenceObservation(10, 8, 102, requestSequence: 2), postGame));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(Referee.Types.Stage.PostGame, result.LastSnapshot.Stage);
        Assert.Equal(RefereeMatchTerminationCause.Unknown, result.Cause);
        Assert.True(control.InitialOutputWasReceived);
        Assert.Empty(control.Actions);
    }

    /// <summary>接続前に試合終了を受け取った場合、終了理由を推測しないこと。</summary>
    [Fact]
    public async Task ContinueMatchDoesNotInferEndGameCauseFromPostGameBeforeSocketConnect()
    {
        var postGame = Observation(2, Referee.Types.Command.Stop, 12, Referee.Types.Stage.PostGame, 102,
            "Stop", "Stop", "POST_GAME", null);
        var control = new LifecycleControlClient(
            ContinueState("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.FromSeconds(20), "END_GAME", 10, 8));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control,
            new SequenceLifecycleObservationSource(ScoreDifferenceObservation(10, 8, 101), postGame));

        var result = await fixture.ContinueMatchUntilPostGameAsync(ScoreMatchInitial(),
            TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(RefereeMatchTerminationCause.Unknown, result.Cause);
        Assert.Empty(control.Actions);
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

    /// <summary>HALT の解除後に番号が進んだ黄の配置指示が届いても、必要な再開後の状態を確認できずに失敗することを確認します。</summary>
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
                "FORCE_START", "UNKNOWN"));
        var fixture = new RefereeDriverFixture(new FakeRefereeCommandSource(), control, observations);
        var diagnostics = new List<RefereeContinuationDiagnostic>();

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromMilliseconds(75), CancellationToken.None,
            onDiagnostic: diagnostics.Add);

        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Equal([GameControllerContinueAction.ForceStart], control.Actions);
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_started" &&
            item.Reason == "local_send_started" && item.Udp.CommandCounter == 51 &&
            item.ContinuationState?.ContinueActions.Single().State == "READY_MANUAL");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_returned" &&
            item.Reason == "local_send_completed_no_gc_ack");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_observed" &&
            item.Reason == "fresh_referee_force_start_received" && item.Udp.Command == Referee.Types.Command.ForceStart);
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

        await Assert.ThrowsAsync<IOException>(() => fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(1), CancellationToken.None, onDiagnostic: diagnostics.Add));

        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_started");
        Assert.Contains(diagnostics, item => item.EventName == "force_start_send_exception" &&
            item.Reason == "local_send_outcome_unknown" && item.ErrorType == nameof(IOException));
        Assert.DoesNotContain(diagnostics, item => item.EventName == "force_start_observed");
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

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            initial, TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(Referee.Types.Stage.PostGame, result.LastSnapshot.Stage);
        Assert.Equal([GameControllerContinueAction.ForceStart, GameControllerContinueAction.EndGame], control.Actions);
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

    private sealed class LifecycleControlClient(params GameControllerContinuationState[] states)
        : IGameControllerControlClient
    {
        private readonly Queue<GameControllerContinuationState> remaining = new(states);
        public List<GameControllerContinueAction> Actions { get; } = [];
        public int ReadCount { get; private set; }
        public Exception? SendException { get; init; }
        internal Action<int>? OnRead { get; init; }

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCount++;
            OnRead?.Invoke(ReadCount);
            return Task.FromResult<GameControllerContinuationState?>(
                remaining.TryDequeue(out var state) ? state : null);
        }

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(action);
            if (SendException is { } exception)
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
