using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;
using Duck.Testing.RefereeDriver;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracker.Tests;

public sealed class WindowsOfficialPlacementSafetyTests
{
    [Fact]
    public async Task DispatchCancellationConsumesTheCommandWithoutRetry()
    {
        var sample = Sample();
        var sends = 0;
        var placement = Placement(sample, () => sample, async (_, _, token) =>
        {
            Assert.True(token.CanBeCanceled);
            sends++;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The bounded dispatch must be cancelled.");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            placement.ObserveAsync(sample, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
        sample = sample with { RequestSequence = 3, Udp = sample.Udp with { PacketTimestamp = 104 } };
        await placement.ObserveAsync(sample, CancellationToken.None);
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData("DIRECT", 1)]
    [InlineData("FORCE_START", 1)]
    [InlineData("PENALTY", 0)]
    public async Task OfficialCommandsKeepTheExistingRestartAndPenaltyBoundary(string restart, int expected)
    {
        var sample = Sample();
        sample = sample with
        {
            Udp = sample.Udp with { NextCommand = restart switch
            {
                "FORCE_START" => Referee.Types.Command.ForceStart,
                "PENALTY" => Referee.Types.Command.PreparePenaltyYellow,
                _ => Referee.Types.Command.DirectFreeYellow,
            } },
            ApiSnapshot = sample.ApiSnapshot! with
            {
                NextCommand = restart, NextCommandForTeam = restart == "FORCE_START" ? "UNKNOWN" : "YELLOW",
            },
        };
        var sends = 0;
        var placement = Placement(sample, () => sample, (_, bytes, _) =>
        {
            sends++;
            return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed", null, null, bytes.Length, null));
        });
        await placement.ObserveAsync(sample, CancellationToken.None);
        Assert.Equal(expected, sends);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("unknown")]
    [InlineData("exception")]
    public async Task AnAttemptedCommandIsNeverSentAgainAfterStopOrTargetChange(string result)
    {
        var sample = Sample();
        var sends = 0;
        var placement = Placement(sample, () => sample, (_, bytes, _) =>
        {
            sends++;
            if (result == "exception") throw new IOException("Unknown send outcome.");
            return Task.FromResult(new SimulatorControlSendEvidence(
                result == "completed" ? "local_send_completed" : "local_send_not_confirmed",
                null, null, result == "completed" ? bytes.Length : null, null));
        });

        if (result == "completed") await placement.ObserveAsync(sample, CancellationToken.None);
        else await Assert.ThrowsAnyAsync<Exception>(() => placement.ObserveAsync(sample, CancellationToken.None));
        sample = sample with { RequestSequence = 3, Udp = sample.Udp with { PacketTimestamp = 104 } };
        await placement.ObserveAsync(sample, CancellationToken.None);
        sample = sample with { Udp = sample.Udp with { PacketTimestamp = 105, DesignatedPositionX = 2000 },
            ApiSnapshot = sample.ApiSnapshot! with { PlacementX = 2 } };
        await placement.ObserveAsync(sample, CancellationToken.None);
        await placement.ObserveAsync(sample with
        {
            Udp = sample.Udp with { CommandCounter = 9, PacketTimestamp = 106, Command = Referee.Types.Command.Stop },
        }, CancellationToken.None);
        await placement.ObserveAsync(sample with { Udp = sample.Udp with { PacketTimestamp = 107 } }, CancellationToken.None);
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("team")]
    [InlineData("target")]
    [InlineData("counter")]
    [InlineData("timestamp")]
    [InlineData("sequence")]
    [InlineData("restart")]
    [InlineData("post_game")]
    [InlineData("initial_counter")]
    [InlineData("initial_timestamp")]
    public async Task AChangedOrStaleFinalObservationCannotDispatch(string change)
    {
        var sample = Sample();
        var latest = sample;
        var sends = 0;
        var placement = Placement(sample, () => latest, (_, _, _) =>
        {
            sends++;
            throw new InvalidOperationException("A rejected observation must not send.");
        }, change);
        var observed = change switch
        {
            "initial_counter" => sample with { Udp = sample.Udp with { CommandCounter = 7, PacketTimestamp = 102,
                OfficialPlacementEventId = "7:BallPlacementYellow" } },
            "initial_timestamp" => sample with { Udp = sample.Udp with { PacketTimestamp = 99 } },
            _ => sample,
        };
        if (change is "initial_counter" or "initial_timestamp") latest = observed;
        await placement.ObserveAsync(observed, CancellationToken.None);
        Assert.Equal(0, sends);

        // A newer counter or terminal stage observed during recheck must also
        // prevent a later packet from reviving the original command.
        if (change is "counter" or "post_game")
        {
            sample = sample with { RequestSequence = 4, Udp = sample.Udp with { PacketTimestamp = 110 } };
            latest = sample;
            await placement.ObserveAsync(sample, CancellationToken.None);
            Assert.Equal(0, sends);
        }
    }

    private static WindowsOfficialOutPlacement Placement(RefereeLifecycleObservation initial,
        Func<RefereeLifecycleObservation> current,
        Func<string, byte[], CancellationToken, Task<SimulatorControlSendEvidence>> send,
        string? change = null)
    {
        var changePending = true;
        return new(initial.Udp, _ => Task.FromResult("owned-transfer"),
            _ => Task.FromResult<GameControllerContinuationState?>(new("BallPlacement", "BallPlacement",
                "NORMAL_FIRST_HALF", null, [], current().ApiSnapshot!.NextCommand,
                current().ApiSnapshot!.NextCommandForTeam, 0, 0, 1, 2)),
            (_, _) =>
            {
                var s = current();
                var next = s with { RequestSequence = s.RequestSequence + 1,
                    Udp = s.Udp with { PacketTimestamp = s.Udp.PacketTimestamp + 1 } };
                var appliedChange = changePending ? change : null;
                changePending = false;
                return Task.FromResult(appliedChange switch
                {
                    "source" => next with { Udp = next.Udp with { SourceIdentifier = "foreign-gc" } },
                    "team" => next with { Udp = next.Udp with { Command = Referee.Types.Command.BallPlacementBlue } },
                    "target" => next with { Udp = next.Udp with { DesignatedPositionX = 2000 } },
                    "counter" => next with { Udp = next.Udp with { CommandCounter = 10 } },
                    "timestamp" => next with { Udp = next.Udp with { PacketTimestamp = s.Udp.PacketTimestamp } },
                    "sequence" => next with { RequestSequence = s.RequestSequence },
                    "restart" => next with { Udp = next.Udp with { NextCommand = Referee.Types.Command.DirectFreeBlue } },
                    "post_game" => next with { Udp = next.Udp with { Stage = Referee.Types.Stage.PostGame } },
                    _ => next,
                });
            }, send, "safety-regression", NullLogger.Instance, new WindowsMatchMcapArchiveEvidence());
    }

    private static RefereeLifecycleObservation Sample() => new(1,
        new(Referee.Types.Command.BallPlacementYellow, 8, "Yellow", Referee.Types.Stage.NormalFirstHalf, 100,
            NextCommand: Referee.Types.Command.DirectFreeYellow, DesignatedPositionX: 1000, DesignatedPositionY: 2000,
            BlueTeamName: "Blue", SourceIdentifier: "same-gc") { OfficialPlacementEventId = "8:BallPlacementYellow" },
        "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(30),
        new(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
            "NORMAL_FIRST_HALF", NextCommand: "DIRECT", NextCommandForTeam: "YELLOW", BlueScore: 0, YellowScore: 0,
            PlacementX: 1, PlacementY: 2, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW",
            BlueTeamName: "Blue", YellowTeamName: "Yellow"));
}
