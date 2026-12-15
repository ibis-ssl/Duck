using Duck.Testing.RefereeDriver;
using RefCommand = Referee.Types.Command;
using RefStage = Referee.Types.Stage;

namespace Duck.Testing.AppHost;

/// <summary>得点直後の同じ STOP で中央への配置待ちが続く間だけ、一度ボールを戻します。</summary>
internal sealed class WindowsGoalCenter(RefereeCommandSnapshot baseline)
{
    private readonly RefereeCommandSnapshot initial = baseline;
    private RefereeCommandSnapshot? previous = baseline;
    private long lastSequence;
    private ulong lastSentAt;
    private string? kickoffTeam;
    private bool blocked;

    internal bool TakeCenterRequest(RefereeLifecycleObservation sample)
    {
        var udp = sample.Udp;
        var prior = previous;
        previous = null;
        var wasBlocked = blocked;
        blocked = false;
        if (sample.RequestSequence <= lastSequence || prior is not null && !(udp.PacketTimestamp > prior.PacketTimestamp) ||
            string.IsNullOrWhiteSpace(initial.SourceIdentifier) || udp.SourceIdentifier != initial.SourceIdentifier ||
            string.IsNullOrWhiteSpace(initial.BlueTeamName) || string.IsNullOrWhiteSpace(initial.YellowTeamName) ||
            udp.BlueTeamName != initial.BlueTeamName || udp.YellowTeamName != initial.YellowTeamName ||
            !udp.HasBlueScore || !udp.HasYellowScore || !udp.HasCommandCounter ||
            udp.PacketTimestamp is not > 0 || udp.CommandTimestamp is not > 0 || udp.CommandTimestamp > udp.PacketTimestamp ||
            sample.ApiSnapshot is not { } api || api.BlueTeamName != udp.BlueTeamName || api.YellowTeamName != udp.YellowTeamName ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var stage) || udp.Stage != stage ||
            !GameControllerStateMapping.MatchesUdpCommand(api, udp) ||
            !sample.RequiresFreshPacketTimestamp || sample.ObservationClock is null || !RefereeDriverFixture.IsFreshLifecycleEvidence(sample))
            return Cancel();

        previous = udp;
        lastSequence = sample.RequestSequence;
        if (prior is not { HasBlueScore: true, HasYellowScore: true } || udp.Stage != prior.Stage ||
            stage is not (RefStage.NormalFirstHalf or RefStage.NormalSecondHalf) ||
            udp.StageTimeLeftMicroseconds is not > 0 || api.StageTimeLeft is null || api.StageTimeLeft <= TimeSpan.Zero ||
            udp.Command is not (RefCommand.Halt or RefCommand.Stop))
            return Cancel();

        // 得点の確定が HALT で届く場合と、最初に STOP で見える場合があります。
        if (udp.BlueScore != prior.BlueScore || udp.YellowScore != prior.YellowScore)
        {
            if (udp.CommandCounter < prior.CommandCounter || udp.CommandTimestamp < prior.CommandTimestamp)
                return Cancel();
            kickoffTeam = ((long)udp.BlueScore - prior.BlueScore, (long)udp.YellowScore - prior.YellowScore) switch
            {
                (1, 0) => "YELLOW",
                (0, 1) => "BLUE",
                _ => null,
            };
            wasBlocked = false;
        }
        else if (!(udp.Command == prior.Command && udp.CommandCounter == prior.CommandCounter && udp.CommandTimestamp == prior.CommandTimestamp ||
              prior.Command == RefCommand.Halt && udp.Command == RefCommand.Stop &&
              (long)udp.CommandCounter == (long)prior.CommandCounter + 1 && udp.CommandTimestamp > prior.CommandTimestamp))
            return Cancel();

        if (kickoffTeam is null || api.NextCommand != "KICKOFF" || api.NextCommandForTeam != kickoffTeam ||
            udp.NextCommand != (kickoffTeam == "BLUE" ? RefCommand.PrepareKickoffBlue : RefCommand.PrepareKickoffYellow))
            return Cancel();
        if (udp.Command == RefCommand.Halt)
            return false;
        if (udp.DesignatedPositionX != 0 || udp.DesignatedPositionY != 0 || api.PlacementX != 0 || api.PlacementY != 0 ||
            sample.ApiContinuation is not { Command: "Stop", Phase: "Stop", NextCommand: "KICKOFF", PlacementX: 0, PlacementY: 0 } gc ||
            gc.Stage != api.Stage || gc.BlueScore != udp.BlueScore || gc.YellowScore != udp.YellowScore ||
            gc.NextCommandForTeam != kickoffTeam || gc.ContinueActions.Any(a => a.Type == "BALL_PLACEMENT_START" ||
                a is { Type: "END_GAME", State: "READY_MANUAL" }))
            return Cancel();

        // 通常の観測ループで再照合する。先読みで次の正式な配置指令を消費しない。
        blocked = gc.ContinueActions.Where(a => a.Type == "NEXT_COMMAND").ToArray() is [{ State: "BLOCKED" } next] &&
            next.ForTeam == kickoffTeam &&
            next.ContinuationIssues?.Any(issue => issue.Contains("away from placement pos", StringComparison.Ordinal)) == true;
        if (!blocked || !wasBlocked || udp.CommandTimestamp.Value <= lastSentAt)
            return false;
        lastSentAt = udp.CommandTimestamp.Value;
        kickoffTeam = null;
        return true;
    }

    private bool Cancel()
    {
        kickoffTeam = null;
        return false;
    }
}
