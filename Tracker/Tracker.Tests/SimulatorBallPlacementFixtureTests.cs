using Duck.Testing.RefereeDriver;
using Duck.Testing.RefereeDriver.Hosting;

namespace Tracker.Tests;

/// <summary>シミュレーターに初期配置やボールの再配置を指示し、審判の観測から結果を確かめる条件を検証します。</summary>
public sealed class SimulatorBallPlacementFixtureTests
{
    /// <summary>初期配置の送信後に古い稼働情報が届くと、同じシミュレーターの新しい情報を待ち、再送せず未確認として記録することを確認します。</summary>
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

    /// <summary>初期配置を送った後に識別情報・稼働状態・健全性のいずれかが不適切なら、再送もイベント記録もせずに失敗することを確認します。</summary>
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

    /// <summary>得点後の配置指示を1回だけ送り、次の指示が実行可能になると試合再開の観測とは区別して配置を確認済みにすることを確認します。</summary>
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

    /// <summary>同じ得点で後半開始前に移るだけでは配置を指示せず、青のキックオフ準備指示を観測して1回送り、次の観測で配置を確認済みにすることを確認します。</summary>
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

    /// <summary>後半開始前への遷移だけでは配置を認めず、キックオフの指示と対象チームの一致も必要になることを確認します。</summary>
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

    /// <summary>配置後の次の観測が既に予定チームのキックオフなら、再送せずに配置を確認済みにすることを確認します。</summary>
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

    /// <summary>通常開始まで進んでも、キックオフの対象チームが試合の段階情報から分かれば配置を確認済みにすることを確認します。</summary>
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

    /// <summary>通常開始を受けても、どちらのチームのキックオフか分からなければ配置は未確認のままになることを確認します。</summary>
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

    /// <summary>シミュレーターのコンテナまたは実行 ID が入れ替わると、配置指示を送らず、識別情報の変更を理由として記録することを確認します。</summary>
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

    /// <summary>得点が増え、センターからの距離を理由に次のキックオフが妨げられている場合に配置を認めることを確認します。</summary>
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

    /// <summary>停止理由が距離以外、配置先が中央以外、試合段階や指示が不一致、または得点増加なしなら得点後の配置を認めないことを確認します。</summary>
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

    /// <summary>既定の制御ポートは10300で、中央または指定位置にボールだけを水平速度ゼロで移す指示を生成することを確認します。</summary>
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

    /// <summary>青の陣地がどちらでもボールを中央に静止させ、各チームの ID 0 から10の11台をそれぞれ自陣に置く指示を生成することを確認します。</summary>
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

    /// <summary>明示された得点と指定位置が一致する場合だけ公式配置を送り、直接フリーキックへの進行を記録します。</summary>
    [Theory]
    [InlineData("complete", 0u, 0u)]
    [InlineData("complete", 3u, 2u)]
    [InlineData("missing_blue_score", 0u, 0u)]
    [InlineData("missing_yellow_score", 0u, 0u)]
    [InlineData("mismatched_position", 0u, 0u)]
    public async Task SendsOfficialBallPlacementToMatchedDesignatedPositionOnceAndConfirmsDirectRestart(
        string scenario, uint blueScore, uint yellowScore)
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
            "DIRECT", "BLUE", blueScore, yellowScore, 2.5f, -1.25f);
        var directState = new GameControllerContinuationState(
            "Direct", "FreeKick", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(-1), [],
            "NORMAL_START", "UNKNOWN", blueScore, yellowScore, 2.5f, -1.25f);
        var driver = new RefereeDriverFixture(new EmptyRefereeSource(),
            new SequenceControlClient(actionState, directState));
        var fixture = new SimulatorBallPlacementFixture(driver, readiness, sender, simulatorIdentity,
            new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 3,
                Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: blueScore, YellowScore: yellowScore));
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 4,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 400,
            BlueScore: blueScore, YellowScore: yellowScore, NextCommand: Referee.Types.Command.DirectFreeBlue,
            DesignatedPositionX: 2500, DesignatedPositionY: -1250, HasBlueTeamInfo: true, HasYellowTeamInfo: true,
            HasBlueScore: scenario != "missing_blue_score", HasYellowScore: scenario != "missing_yellow_score");
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF",
            NextCommand: "DIRECT", NextCommandForTeam: "BLUE", BlueScore: blueScore, YellowScore: yellowScore,
            PlacementX: scenario == "mismatched_position" ? 2.6f : 2.5f, PlacementY: -1.25f,
            CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");

        var observation = new RefereeLifecycleObservation(10, udp, "BallPlacement", "BallPlacement",
            "NORMAL_FIRST_HALF", null, api);
        await fixture.ObserveAsync(observation, CancellationToken.None);
        if (scenario != "complete")
        {
            Assert.Empty(sender.Placements);
            Assert.Equal("not_sent", Assert.Single(fixture.Events).Status);
            return;
        }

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
            BlueScore: blueScore, YellowScore: yellowScore, NextCommand: Referee.Types.Command.NormalStart);
        var prematureKickoffApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Kickoff,
            GameControllerMatchPhase.Kickoff, "NORMAL_FIRST_HALF", NextCommand: "NORMAL_START",
            NextCommandForTeam: "UNKNOWN", BlueScore: blueScore, YellowScore: yellowScore,
            CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(11, prematureKickoffUdp, "Kickoff", "Kickoff",
            "NORMAL_FIRST_HALF", null, prematureKickoffApi), CancellationToken.None);
        Assert.Equal("sent_unconfirmed", Assert.Single(fixture.Events).Status);

        var directUdp = new RefereeCommandSnapshot(Referee.Types.Command.DirectFreeBlue, 6,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 500, BlueScore: blueScore, YellowScore: yellowScore);
        var directApi = new GameControllerMatchSnapshot(GameControllerCommandKind.Direct,
            GameControllerMatchPhase.FreeKick, "NORMAL_FIRST_HALF", NextCommand: "NORMAL_START",
            NextCommandForTeam: "UNKNOWN", BlueScore: blueScore, YellowScore: yellowScore,
            CommandForTeam: "BLUE", PhaseForTeam: "BLUE");
        await fixture.ObserveAsync(new(12, directUdp, "Direct", "FreeKick", "NORMAL_FIRST_HALF", null,
            directApi), CancellationToken.None);
        Assert.Single(sender.Placements);
        Assert.Equal("confirmed", Assert.Single(fixture.Events).Status);
        Assert.True(Assert.Single(fixture.Events).RestartProgressionObserved);
    }

    /// <summary>直接フリーキックに配置先の指定がなくても初回を確認済みにし、次の異なる配置先への指示は1回だけ送ることを確認します。</summary>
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
            DesignatedPositionX: 0, DesignatedPositionY: 0, HasBlueTeamInfo: true, HasYellowTeamInfo: true,
            HasBlueScore: true, HasYellowScore: true);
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
            DesignatedPositionX: -1500, DesignatedPositionY: -2500, HasBlueTeamInfo: true, HasYellowTeamInfo: true,
            HasBlueScore: true, HasYellowScore: true);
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
    /// <summary>新しい指示の時刻・順序と試合状況・配置先が整合する場合だけ未確認の旧配置を置き換え、同じ新指示を重複送信しないことを確認します。</summary>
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
            NextCommand: Referee.Types.Command.DirectFreeBlue, DesignatedPositionX: 0, DesignatedPositionY: 0,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true);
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

    /// <summary>次の指示がチーム未指定の強制開始で一致した場合に公式配置を送り、強制開始に進むと確認済みにすることを確認します。</summary>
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
            DesignatedPositionX: -1500, DesignatedPositionY: 2500, HasBlueTeamInfo: true, HasYellowTeamInfo: true,
            HasBlueScore: true, HasYellowScore: true);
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

    /// <summary>審判の UDP と API で配置チームまたは指定位置が異なる場合、公式配置を認めないことを確認します。</summary>
    [Fact]
    public void RejectsOfficialPlacementWhenUdpTeamOrDesignatedPositionDiffers()
    {
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementYellow, 4,
            Stage: Referee.Types.Stage.NormalFirstHalf, BlueScore: 0, YellowScore: 0,
            DesignatedPositionX: 2500, DesignatedPositionY: -1250, HasBlueTeamInfo: true, HasYellowTeamInfo: true,
            HasBlueScore: true, HasYellowScore: true);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
            GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF",
            NextCommand: "DIRECT", NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: 2.5f, PlacementY: -1.25f,
            CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW");
        var continuation = new GameControllerContinuationState(
            "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", null,
            [new("BALL_PLACEMENT_CANCEL", "UNKNOWN", "READY_MANUAL", false)],
            "DIRECT", "BLUE",
            BlueScore: 0, YellowScore: 0, PlacementX: 2.5f, PlacementY: -1.25f);
        udp = udp with { NextCommand = Referee.Types.Command.DirectFreeBlue };

        Assert.True(SimulatorBallPlacementFixture.IsEligibleOfficialPlacement(
            udp, api, continuation, "YELLOW", out _, out _, out _, out _));
        Assert.False(SimulatorBallPlacementFixture.IsEligibleOfficialPlacement(
            udp with { Command = Referee.Types.Command.BallPlacementBlue }, api, continuation,
            "YELLOW", out _, out _, out _, out _));
        Assert.False(SimulatorBallPlacementFixture.IsEligibleOfficialPlacement(
            udp, api with { PlacementX = 2.4f }, continuation, "YELLOW", out _, out _, out _, out _));
    }

    /// <summary>ペナルティーの指定位置へ1回だけ送り、新しい観測で次の指示が実行可能になると配置を確認済みにすることを確認します。</summary>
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

    /// <summary>ペナルティーの準備段階を観測できずに通常開始まで進んでも、対象チームが一致すれば配置を確認済みにすることを確認します。</summary>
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

    /// <summary>配置指示の後に新しい UDP を受けても指定位置がなければ、ペナルティーの配置を再送せず未確認に保つことを確認します。</summary>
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

    /// <summary>ペナルティーの指定位置が UDP と試合状態では X 座標 −3.5 m でも、継続状態の API では −3.4 m なら配置を指示しないことを確認します。</summary>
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

    /// <summary>次の指示を妨げている理由がボールの場外だけなら、ペナルティーの配置指示を送らず未送信と記録することを確認します。</summary>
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

    /// <summary>後半の配置指示後にキックオフ準備または通常開始を観測すると配置を確認済みにすることを確認します。</summary>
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

    /// <summary>前後半・対象チーム・得点の不一致や、古い指示番号・時刻があれば、後半の配置を未確認に保つことを確認します。</summary>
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
