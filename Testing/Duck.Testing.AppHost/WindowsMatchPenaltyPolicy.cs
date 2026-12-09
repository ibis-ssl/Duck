using Duck.Testing.RefereeDriver;
using UdpRefereeCommand = global::Referee.Types.Command;
using UdpRefereeStage = global::Referee.Types.Stage;

namespace Duck.Testing.AppHost;

internal sealed record WindowsMatchPenaltyStop(
    string Team, string DetectedAt, long ObservationSequence, RefereeCommandSnapshot Udp,
    GameControllerMatchSnapshot Api);

/// <summary>Recognizes a confirmed penalty only from the owned Windows match's paired referee observation.</summary>
internal static class WindowsMatchPenaltyPolicy
{
    internal const string Status = "penalty_stopped";

    internal static WindowsMatchPenaltyStop? Detect(
        bool stopAtPenalty, RefereeCommandSnapshot kickoff, RefereeLifecycleObservation sample)
    {
        var udp = sample.Udp;
        if (!stopAtPenalty || sample.RequestSequence <= 0 ||
            kickoff.PacketTimestamp is not { } kickoffTimestamp || udp.PacketTimestamp is not { } timestamp ||
            timestamp <= kickoffTimestamp || udp.CommandCounter <= kickoff.CommandCounter ||
            udp.Stage is not (UdpRefereeStage.NormalFirstHalf or UdpRefereeStage.NormalSecondHalf) ||
            sample.ApiSnapshot is not { } api ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) || apiStage != udp.Stage ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            !GameControllerStateMapping.MatchesUdpCommand(api, udp))
            return null;

        var currentTeam = PenaltyTeam(udp.Command);
        if (currentTeam is not null)
            return new(currentTeam, "prepare_penalty", sample.RequestSequence, udp, api);

        if (udp.Command is not (UdpRefereeCommand.Stop or UdpRefereeCommand.BallPlacementBlue or UdpRefereeCommand.BallPlacementYellow) ||
            PenaltyTeam(udp.NextCommand) is not { } nextTeam ||
            api.NextCommand != "PENALTY" || api.NextCommandForTeam != nextTeam)
            return null;

        return new(nextTeam, "next_command", sample.RequestSequence, udp, api);
    }

    private static string? PenaltyTeam(UdpRefereeCommand? command) => command switch
    {
        UdpRefereeCommand.PreparePenaltyBlue => "BLUE",
        UdpRefereeCommand.PreparePenaltyYellow => "YELLOW",
        _ => null,
    };
}

internal sealed class WindowsMatchPenaltyStopException(WindowsMatchPenaltyStop evidence) : Exception
{
    internal WindowsMatchPenaltyStop Evidence { get; } = evidence;
}
