using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;
using Duck.Testing.RefereeDriver;
using Microsoft.Extensions.Logging.Abstractions;
using RefCommand = Referee.Types.Command;

namespace Tracker.Tests;

/// <summary>同じ得点後の停止中に、距離が再びキックオフを妨げた時の配置補助を検証します。</summary>
public sealed class WindowsGoalCenterRetryTests
{
    /// <summary>二度の再離脱を回復し、中央にある間やキックオフ準備後にはボールを動かしません。</summary>
    [Fact]
    public async Task RepeatsForNewDistanceBlocksUntilTheRefereeAdvances()
    {
        var match = new Match();
        await match.Observe(0);
        await match.Observe(250);
        Assert.Equal(1, match.Sends);
        // 送信待ちを500 ms再現。間隔は最初の送信判断（250）ではなく完了（750）から。
        await match.Observe(1000, away: false);
        await match.Observe(1749);
        await match.Observe(1750);
        Assert.Equal(1, match.Sends);
        await match.Observe(2000);
        Assert.Equal(2, match.Sends);
        // 中央の瞬間を観測し損ねても、審判が改めて距離で止めていれば回復できる。
        await match.Observe(3499);
        await match.Observe(3500);
        Assert.Equal(2, match.Sends);
        await match.Observe(3750);
        Assert.Equal(3, match.Sends);
        await match.Observe(5400, away: false);
        await match.Observe(5650, away: false);
        await match.Observe(5900, transition: "prepare");
        await match.Observe(7200);
        await match.Observe(7450);
        Assert.Equal(3, match.Sends);
        var sends = match.Archive.Snapshot().PlacementSends;
        Assert.Single(sends.Select(s => s.Episode).Distinct());
        Assert.All(sends, s => Assert.Equal(("GOAL_CENTER", 0d, 0d), (s.Team, s.XMetres, s.YMetres)));
    }

    /// <summary>審判が配置・再開を変えたり証拠が一致しなくなった場合、前の得点で再送しません。</summary>
    [Theory]
    [InlineData("official")]
    [InlineData("other_stop")]
    [InlineData("retarget")]
    [InlineData("end")]
    [InlineData("source")]
    [InlineData("score_edit")]
    [InlineData("stale")]
    public async Task NeverReusesAnInvalidatedGoalStop(string transition)
    {
        var match = new Match();
        await match.Observe(0);
        await match.Observe(250);
        await match.Observe(2000);
        await match.Observe(2250, transition: transition);
        await match.Observe(2500);
        await match.Observe(2750);
        Assert.Equal(1, match.Sends);
    }

    /// <summary>ソケットの完了が不明な場合、同じ停止で新しい送信を重ねません。</summary>
    [Theory]
    [InlineData("partial")]
    [InlineData("no_receipt")]
    [InlineData("exception")]
    public async Task DoesNotRepeatAnUnconfirmedSend(string receipt)
    {
        var match = new Match(receipt);
        await match.Observe(0);
        if (receipt == "exception") await Assert.ThrowsAsync<IOException>(() => match.Observe(250));
        else await match.Observe(250);
        await match.Observe(2000);
        await match.Observe(2250);
        Assert.Equal(1, match.Sends);
    }

    private sealed class Match
    {
        private static readonly RefereeCommandSnapshot Baseline = new(RefCommand.NormalStart, 4, "Crane",
            Referee.Types.Stage.NormalFirstHalf, 9_000_000, StageTimeLeftMicroseconds: 5_000_000,
            CommandTimestamp: 8_000_000, BlueTeamName: "Blue", SourceIdentifier: "gc",
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true)
            { HasCommandCounter = true };
        private readonly Clock clock = new();
        private readonly WindowsOfficialOutPlacement placement;
        internal WindowsMatchMcapArchiveEvidence Archive { get; } = new();
        internal int Sends { get; private set; }

        internal Match(string receipt = "completed")
        {
            placement = new(Baseline, _ => Task.FromResult("owned"), _ => throw new InvalidOperationException(),
                (_, _) => throw new InvalidOperationException(), (_, bytes, _) =>
                {
                    Sends++;
                    var control = SimulatorCommand.Parser.ParseFrom(bytes).Control;
                    Assert.Empty(control.TeleportRobot);
                    Assert.Equal((0f, 0f), (control.TeleportBall.X, control.TeleportBall.Y));
                    var start = clock.GetUtcNow();
                    clock.Now += 500;
                    if (receipt == "exception") throw new IOException("send outcome unknown");
                    return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed", start,
                        receipt == "no_receipt" ? null : clock.GetUtcNow(),
                        receipt == "partial" ? bytes.Length - 1 : bytes.Length, null));
                }, "test", NullLogger<WindowsOfficialOutPlacement>.Instance, Archive, new WindowsGoalCenter(Baseline));
        }

        internal Task Observe(int elapsedMs, bool away = true, string? transition = null)
        {
            clock.Now = 10_000 + elapsedMs;
            var stop = Baseline with { Command = RefCommand.Stop, CommandCounter = transition == "other_stop" ? 7u : 6u,
                CommandTimestamp = 9_100_000, PacketTimestamp = (ulong)clock.Now * 1000,
                BlueScore = transition == "score_edit" ? 2u : 1u, NextCommand = RefCommand.PrepareKickoffYellow,
                DesignatedPositionX = 0, DesignatedPositionY = 0,
                SourceIdentifier = transition == "source" ? "other" : "gc" };
            var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
                "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(5), "KICKOFF", "YELLOW", stop.BlueScore, 0,
                transition == "retarget" ? 1 : 0, 0, BlueTeamName: "Blue", YellowTeamName: "Crane");
            if (transition == "prepare")
            {
                stop = stop with { Command = RefCommand.PrepareKickoffYellow, CommandCounter = 7, CommandTimestamp = stop.PacketTimestamp };
                api = api with { Command = GameControllerCommandKind.Kickoff, Phase = GameControllerMatchPhase.Kickoff,
                    CommandForTeam = "YELLOW", PhaseForTeam = "YELLOW" };
            }
            List<GameControllerContinueActionStatus> actions = [new("NEXT_COMMAND", "YELLOW", "BLOCKED", true,
                [away ? "Ball is 1.91 m (>1.00 m) away from placement pos" : "Robots too close to ball"])];
            if (transition == "official") actions.Add(new("BALL_PLACEMENT_START", "YELLOW", "READY_MANUAL", false));
            if (transition == "end") actions.Add(new("END_GAME", "UNKNOWN", "READY_MANUAL", false));
            var gc = new GameControllerContinuationState(api.Command.ToString(), api.Phase.ToString(), api.Stage,
                api.StageTimeLeft, actions, api.NextCommand, api.NextCommandForTeam, api.BlueScore, 0, api.PlacementX, 0);
            var sample = new RefereeLifecycleObservation(elapsedMs + 1, stop, gc.Command, gc.Phase, gc.Stage, gc.StageTimeLeft, api, gc)
            {
                ObservationClock = clock, RequiresFreshPacketTimestamp = true,
                UdpReceivedAtTimestamp = clock.Now, ApiMatchStateParsedAtTimestamp = clock.Now,
                ApiContinuationParsedAtTimestamp = transition == "stale" ? clock.Now - 6000 : clock.Now,
            };
            return placement.ObserveAsync(sample, CancellationToken.None);
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal long Now { get; set; }
        /// <summary>テスト時計の単位をミリ秒にします。</summary>
        public override long TimestampFrequency => 1000;
        /// <summary>設定した単調時刻を返します。</summary>
        public override long GetTimestamp() => Now;
        /// <summary>同じ単調時刻に対応するUTCを返します。</summary>
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Now);
    }
}
