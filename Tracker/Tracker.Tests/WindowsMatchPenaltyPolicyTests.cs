using Duck.Testing.AppHost;
using Duck.Testing.RefereeDriver;
using UdpRefereeCommand = global::Referee.Types.Command;
using UdpRefereeStage = global::Referee.Types.Stage;

namespace Tracker.Tests;

public sealed class WindowsMatchPenaltyPolicyTests
{
    private static readonly RefereeCommandSnapshot Kickoff = new(
        UdpRefereeCommand.NormalStart, 3, Stage: UdpRefereeStage.NormalFirstHalf, PacketTimestamp: 100);

    [Theory]
    [InlineData(UdpRefereeCommand.Stop, UdpRefereeCommand.PreparePenaltyBlue, "BLUE", "next_command")]
    [InlineData(UdpRefereeCommand.BallPlacementYellow, UdpRefereeCommand.PreparePenaltyYellow, "YELLOW", "next_command")]
    [InlineData(UdpRefereeCommand.PreparePenaltyBlue, null, "BLUE", "prepare_penalty")]
    [InlineData(UdpRefereeCommand.PreparePenaltyYellow, null, "YELLOW", "prepare_penalty")]
    public void ConfirmsCurrentOrUpcomingPenalty(UdpRefereeCommand current, UdpRefereeCommand? next, string team, string expected)
    {
        var decision = WindowsMatchPenaltyPolicy.Detect(true, Kickoff, Sample(current, next, team));
        Assert.NotNull(decision);
        Assert.Equal(team, decision.Team);
        Assert.Equal(expected, decision.DetectedAt);
    }

    [Fact]
    public void RejectsOrdinaryPlayAndUnconfirmedPenalty()
    {
        var sample = Sample(UdpRefereeCommand.Stop, UdpRefereeCommand.PreparePenaltyBlue, "BLUE");
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(false, Kickoff, sample));
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(true, Kickoff,
            sample with { Udp = sample.Udp with { PacketTimestamp = Kickoff.PacketTimestamp } }));
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(true, Kickoff,
            sample with { Udp = sample.Udp with { CommandCounter = Kickoff.CommandCounter } }));
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(true, Kickoff,
            sample with { ApiSnapshot = sample.ApiSnapshot! with { NextCommandForTeam = "YELLOW" } }));
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(true, Kickoff,
            sample with { ApiSnapshot = sample.ApiSnapshot! with { Stage = "NORMAL_SECOND_HALF" } }));
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(true, Kickoff,
            sample with { ApiSnapshot = sample.ApiSnapshot! with { BlueScore = 1 } }));
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(true, Kickoff, sample with { ApiSnapshot = null }));
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(true, Kickoff,
            sample with { Udp = sample.Udp with { NextCommand = UdpRefereeCommand.DirectFreeBlue } }));
        Assert.Null(WindowsMatchPenaltyPolicy.Detect(true, Kickoff,
            sample with { ApiSnapshot = sample.ApiSnapshot! with { NextCommand = "DIRECT" } }));
    }

    private static RefereeLifecycleObservation Sample(UdpRefereeCommand current, UdpRefereeCommand? next, string team)
    {
        var (command, phase) = current switch
        {
            UdpRefereeCommand.Stop => (GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop),
            UdpRefereeCommand.BallPlacementYellow => (GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement),
            _ => (GameControllerCommandKind.Penalty, GameControllerMatchPhase.Penalty)
        };
        var api = new GameControllerMatchSnapshot(command, phase, "NORMAL_FIRST_HALF",
            NextCommand: next is null ? null : "PENALTY", NextCommandForTeam: next is null ? null : team,
            BlueScore: 0, YellowScore: 0, CommandForTeam: team, PhaseForTeam: team);
        return new(5, new(current, 4, Stage: UdpRefereeStage.NormalFirstHalf, PacketTimestamp: 102, NextCommand: next),
            command.ToString(), phase.ToString(), api.Stage, null, api);
    }
}
