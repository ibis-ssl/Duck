using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracker.Tests;

/// <summary>公式の場外配置が相手チームに引き継がれるときの送信条件を検証する。</summary>
public sealed class WindowsOfficialPlacementHandoffTests
{
    /// <summary>
    /// 同じアウトで配置に失敗し、相手チームに担当が替わったとき、同じ目標へのボール配置指令を一度だけ送ることを確認する。
    /// 初回の再照合が時間切れでも、正式な交代には対応し、古い指令や重複した通知では再送しない。
    /// </summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task FailedPlacementAllowsOneFreshOpposingCommandForTheSameOutAndTarget(
        bool firstBlue, bool preservingEventFollowsFailure, bool initialRefreshTimesOut)
    {
        // 2026-12-13: Blue #8, then Yellow #10 after PLACEMENT_FAILED. The
        // original out and target survive, while the official restart team changes.
        const string outId = "1e4387b7-dd67-4f2e-a2f2-62b1d3230de4";
        const float xMm = -1099.4668f;
        const float yMm = 2800;
        var firstTeam = firstBlue ? "BLUE" : "YELLOW";
        var secondTeam = firstBlue ? "YELLOW" : "BLUE";
        var firstCommand = firstBlue ? Referee.Types.Command.BallPlacementBlue : Referee.Types.Command.BallPlacementYellow;
        var secondCommand = firstBlue ? Referee.Types.Command.BallPlacementYellow : Referee.Types.Command.BallPlacementBlue;
        var first = Packet(firstCommand, 8, 800);
        first.GameEvents.Add(new GameEvent
        {
            Id = outId, Type = GameEvent.Types.Type.BallLeftFieldTouchLine,
            BallLeftFieldTouchLine = new() { ByTeam = firstBlue ? Team.Yellow : Team.Blue },
        });
        var second = first.Clone();
        second.Command = secondCommand;
        second.CommandCounter = 10;
        second.CommandTimestamp = second.PacketTimestamp = 1000;
        second.NextCommand = firstBlue ? Referee.Types.Command.DirectFreeYellow : Referee.Types.Command.DirectFreeBlue;
        second.GameEvents.Add(new GameEvent
        {
            Id = "failed-blue", CreatedTimestamp = 900, Type = GameEvent.Types.Type.PlacementFailed,
            Origin = { "Engine" }, PlacementFailed = new() { ByTeam = firstBlue ? Team.Blue : Team.Yellow },
        });
        if (preservingEventFollowsFailure)
            second.GameEvents.Add(new GameEvent
            {
                Id = "speed-1", CreatedTimestamp = 950, Type = GameEvent.Types.Type.BotTooFastInStop,
                BotTooFastInStop = new() { ByTeam = firstBlue ? Team.Blue : Team.Yellow },
            });
        var third = second.Clone();
        third.CommandCounter = 12;
        third.PacketTimestamp = 1200;
        third.CommandTimestamp = 1100;

        using var source = new UdpRefereeCommandSource(
            new Packets(first.ToByteArray(), second.ToByteArray(), third.ToByteArray()), observeOfficialPlacement: true);
        var blueUdp = await source.WaitForChangeAsync(null, CancellationToken.None);
        var secondUdp = await source.WaitForChangeAsync(blueUdp.CommandCounter, CancellationToken.None);
        var thirdUdp = await source.WaitForChangeAsync(secondUdp.CommandCounter, CancellationToken.None);
        var active = Observation(1, blueUdp, firstTeam);
        var ownershipChecks = 0;
        var freshReads = 0;
        var currentStateReads = 0;
        var verifyInputs = new List<string>();
        var observationLabel = "first";
        var sent = new List<SimulatorCommand>();
        var archive = new WindowsMatchMcapArchiveEvidence();
        var placement = new WindowsOfficialOutPlacement(blueUdp,
            _ =>
            {
                ownershipChecks++;
                verifyInputs.Add($"{observationLabel}:counter={active.Udp.CommandCounter}:command={active.Udp.Command}");
                return Task.FromResult("owned-transfer");
            },
            ReadCurrentState,
            (_, _) =>
            {
                freshReads++;
                return Task.FromResult(active with
                {
                    RequestSequence = active.RequestSequence + 1,
                    Udp = active.Udp with { PacketTimestamp = active.Udp.PacketTimestamp + 1 },
                });
            },
            (transfer, bytes, _) =>
            {
                Assert.Equal("owned-transfer", transfer);
                sent.Add(SimulatorCommand.Parser.ParseFrom(bytes));
                return Task.FromResult(new SimulatorControlSendEvidence(
                    "local_send_completed", null, null, bytes.Length, null));
            }, "handoff-regression", NullLogger.Instance, archive);

        if (initialRefreshTimesOut)
        {
            await placement.ObserveAsync(active, CancellationToken.None);
            Assert.Empty(sent);
        }
        else
        {
            await ObserveTwice();
            Assert.Single(sent);
        }
        await placement.ObserveAsync(active with
        {
            RequestSequence = 3,
            Udp = blueUdp with { Command = Referee.Types.Command.Stop, CommandCounter = 9, PacketTimestamp = 900 },
        }, CancellationToken.None);
        if (initialRefreshTimesOut)
        {
            active = Observation(4, secondUdp, secondTeam, secondTeam);
            await RejectCandidate(secondUdp with { SourceIdentifier = "other-gc" });
            await RejectCandidate(secondUdp with { OfficialPlacementEventId = "other-out" });
            var movedTarget = secondUdp with { DesignatedPositionX = xMm + 10 };
            await RejectCandidate(movedTarget, active.ApiSnapshot! with { PlacementX = xMm / 1000 + 0.01f });
            await RejectCandidate(secondUdp with
            {
                CommandCounter = 7, PacketTimestamp = 995, CommandTimestamp = 700,
            });
            Assert.Empty(sent);
        }
        active = Observation(4, secondUdp, secondTeam, secondTeam);
        await ObserveTwice();
        active = Observation(6, thirdUdp, secondTeam, secondTeam);
        await ObserveTwice();
        // A delayed first-team packet must not revive the placement after handoff.
        active = Observation(9, blueUdp, firstTeam);
        await placement.ObserveAsync(active, CancellationToken.None);

        Assert.True(ownershipChecks == 2, string.Join("; ", verifyInputs));
        Assert.Equal(initialRefreshTimesOut ? 1 : 2, freshReads);
        Assert.Equal(initialRefreshTimesOut ? 1 : 2, sent.Count);
        Assert.All(sent, command =>
        {
            Assert.Empty(command.Control.TeleportRobot);
            Assert.Equal(xMm / 1000, command.Control.TeleportBall.X);
            Assert.Equal(yMm / 1000, command.Control.TeleportBall.Y);
        });
        var sends = archive.Snapshot().PlacementSends;
        Assert.Equal(initialRefreshTimesOut ? new uint[] { 10 } : new uint[] { 8, 10 }, sends.Select(s => s.Counter));
        Assert.Equal(initialRefreshTimesOut ? new[] { secondTeam } : new[] { firstTeam, secondTeam }, sends.Select(s => s.Team));
        Assert.All(sends, sendRecord => Assert.Equal(outId, sendRecord.Episode));

        async Task ObserveTwice()
        {
            observationLabel = $"counter={active.Udp.CommandCounter}:first";
            await placement.ObserveAsync(active, CancellationToken.None);
            observationLabel = $"counter={active.Udp.CommandCounter}:duplicate";
            await placement.ObserveAsync(active with
            {
                RequestSequence = active.RequestSequence + 2,
                Udp = active.Udp with { PacketTimestamp = active.Udp.PacketTimestamp + 2 },
            }, CancellationToken.None);
        }

        async Task RejectCandidate(RefereeCommandSnapshot udp, GameControllerMatchSnapshot? api = null)
        {
            var candidate = Observation(4, udp, secondTeam, secondTeam);
            if (api is not null)
                candidate = candidate with { ApiSnapshot = api };
            await placement.ObserveAsync(candidate, CancellationToken.None);
        }

        async Task<GameControllerContinuationState?> ReadCurrentState(CancellationToken cancellationToken)
        {
            if (initialRefreshTimesOut && currentStateReads++ == 0)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            return new GameControllerContinuationState(
                "BallPlacement", "BallPlacement", active.ApiStage, null, [],
                "DIRECT", active.ApiSnapshot!.NextCommandForTeam, 0, 0, xMm / 1000, yMm / 1000);
        }

        Referee Packet(Referee.Types.Command command, uint counter, ulong timestamp) => new()
        {
            PacketTimestamp = timestamp, CommandTimestamp = timestamp, Command = command, CommandCounter = counter,
            Stage = Referee.Types.Stage.NormalFirstHalf, StageTimeLeft = 30_000_000,
            NextCommand = command == Referee.Types.Command.BallPlacementBlue
                ? Referee.Types.Command.DirectFreeBlue : Referee.Types.Command.DirectFreeYellow,
            SourceIdentifier = "same-gc",
            DesignatedPosition = new() { X = xMm, Y = yMm },
            Blue = TeamInfo("Blue"), Yellow = TeamInfo("Yellow"),
        };

        RefereeLifecycleObservation Observation(long sequence, RefereeCommandSnapshot udp, string team, string? nextTeam = null) =>
            new(sequence, udp, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(30),
                new(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
                    Stage: "NORMAL_FIRST_HALF", NextCommand: "DIRECT",
                    NextCommandForTeam: nextTeam ?? team,
                    BlueScore: 0, YellowScore: 0, PlacementX: xMm / 1000, PlacementY: yMm / 1000,
                    CommandForTeam: team, PhaseForTeam: team, BlueTeamName: "Blue", YellowTeamName: "Yellow"));
    }

    private static Referee.Types.TeamInfo TeamInfo(string name) => new()
    {
        Name = name, Score = 0, RedCards = 0, YellowCards = 0,
        Timeouts = 0, TimeoutTime = 0, Goalkeeper = 0,
    };

    private sealed class Packets(params byte[][] packets) : IRefereePacketReceiver
    {
        private readonly Queue<byte[]> remaining = new(packets);
        /// <summary>試験に登録した審判パケットを到着順に一つ返す。</summary>
        public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(remaining.Dequeue());
    }
}
