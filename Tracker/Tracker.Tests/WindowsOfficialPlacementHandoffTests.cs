using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracker.Tests;

public sealed class WindowsOfficialPlacementHandoffTests
{
    [Fact]
    public async Task FailedBluePlacementAllowsOneFreshYellowCommandForTheSameOutAndTarget()
    {
        // 2026-12-13: Blue #8, then Yellow #10 after PLACEMENT_FAILED. The
        // original out and target survive, while the official restart team changes.
        const string outId = "1e4387b7-dd67-4f2e-a2f2-62b1d3230de4";
        const float xMm = -1099.4668f;
        const float yMm = 2800;
        var blue = Packet(Referee.Types.Command.BallPlacementBlue, 8, 800);
        blue.GameEvents.Add(new GameEvent
        {
            Id = outId, Type = GameEvent.Types.Type.BallLeftFieldTouchLine,
            BallLeftFieldTouchLine = new() { ByTeam = Team.Yellow },
        });
        var yellow = blue.Clone();
        yellow.Command = Referee.Types.Command.BallPlacementYellow;
        yellow.CommandCounter = 10;
        yellow.CommandTimestamp = yellow.PacketTimestamp = 1000;
        yellow.NextCommand = Referee.Types.Command.DirectFreeYellow;
        yellow.GameEvents.Add(new GameEvent
        {
            Id = "failed-blue", Type = GameEvent.Types.Type.PlacementFailed,
            Origin = { "Engine" }, PlacementFailed = new() { ByTeam = Team.Blue },
        });

        using var source = new UdpRefereeCommandSource(
            new Packets(blue.ToByteArray(), yellow.ToByteArray()), observeOfficialPlacement: true);
        var blueUdp = await source.WaitForChangeAsync(null, CancellationToken.None);
        var yellowUdp = await source.WaitForChangeAsync(blueUdp.CommandCounter, CancellationToken.None);
        var active = Observation(1, blueUdp, "BLUE");
        var ownershipChecks = 0;
        var freshReads = 0;
        var sent = new List<SimulatorCommand>();
        var archive = new WindowsMatchMcapArchiveEvidence();
        var placement = new WindowsOfficialOutPlacement(blueUdp,
            _ => { ownershipChecks++; return Task.FromResult("owned-transfer"); },
            _ => Task.FromResult<GameControllerContinuationState?>(new(
                "BallPlacement", "BallPlacement", active.ApiStage, null, [],
                "DIRECT", active.ApiSnapshot!.NextCommandForTeam, 0, 0, xMm / 1000, yMm / 1000)),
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

        await ObserveTwice();
        Assert.Single(sent);
        await placement.ObserveAsync(active with
        {
            RequestSequence = 3,
            Udp = blueUdp with { Command = Referee.Types.Command.Stop, CommandCounter = 9, PacketTimestamp = 900 },
        }, CancellationToken.None);
        active = Observation(4, yellowUdp, "YELLOW");
        await ObserveTwice();

        Assert.Equal(2, ownershipChecks);
        Assert.Equal(2, freshReads);
        Assert.Equal(2, sent.Count);
        Assert.All(sent, command =>
        {
            Assert.Empty(command.Control.TeleportRobot);
            Assert.Equal(xMm / 1000, command.Control.TeleportBall.X);
            Assert.Equal(yMm / 1000, command.Control.TeleportBall.Y);
        });
        var sends = archive.Snapshot().PlacementSends;
        Assert.Equal(new uint[] { 8, 10 }, sends.Select(s => s.Counter));
        Assert.Equal(new[] { "BLUE", "YELLOW" }, sends.Select(s => s.Team));
        Assert.NotEqual(sends[0].Episode, sends[1].Episode);

        async Task ObserveTwice()
        {
            await placement.ObserveAsync(active, CancellationToken.None);
            await placement.ObserveAsync(active with
            {
                RequestSequence = active.RequestSequence + 2,
                Udp = active.Udp with { PacketTimestamp = active.Udp.PacketTimestamp + 2 },
            }, CancellationToken.None);
        }

        Referee Packet(Referee.Types.Command command, uint counter, ulong timestamp) => new()
        {
            PacketTimestamp = timestamp, CommandTimestamp = timestamp, Command = command, CommandCounter = counter,
            Stage = Referee.Types.Stage.NormalFirstHalf, StageTimeLeft = 30_000_000,
            NextCommand = Referee.Types.Command.DirectFreeBlue, SourceIdentifier = "same-gc",
            DesignatedPosition = new() { X = xMm, Y = yMm },
            Blue = TeamInfo("Blue"), Yellow = TeamInfo("Yellow"),
        };

        RefereeLifecycleObservation Observation(long sequence, RefereeCommandSnapshot udp, string team) =>
            new(sequence, udp, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(30),
                new(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
                    Stage: "NORMAL_FIRST_HALF", NextCommand: "DIRECT", NextCommandForTeam: team,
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
        public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(remaining.Dequeue());
    }
}
