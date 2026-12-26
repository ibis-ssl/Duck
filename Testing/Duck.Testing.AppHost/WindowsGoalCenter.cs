using Duck.Testing.RefereeDriver;
using RefCommand = Referee.Types.Command;
using RefStage = Referee.Types.Stage;

namespace Duck.Testing.AppHost;

/// <summary>得点直後の同じ STOP で、審判が距離を理由に再開を待っている間だけボールを中央に戻します。</summary>
internal sealed class WindowsGoalCenter(RefereeCommandSnapshot baseline)
{
    private readonly RefereeCommandSnapshot initial = baseline;
    private RefereeCommandSnapshot? previous = baseline;
    private long lastSequence;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
    private ulong lastAttemptedStop;
    private long? confirmedAt;
    private string? kickoffTeam;
    private bool blocked;

    /// <summary>新しい観測を取り込み、得点直後の同じ停止が続く間に中央戻しを送るか判定します。</summary>
    /// <param name="sample">審判の得点・指令と、その時点の管理 API の観測。</param>
    /// <returns>中央戻しの送信に進む条件がそろった場合は true。</returns>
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
            if (udp.CommandTimestamp.Value <= lastAttemptedStop ||
                udp.CommandCounter < prior.CommandCounter || udp.CommandTimestamp < prior.CommandTimestamp)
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

        // 送信完了から間隔を空け、送信前・直後に得た「まだ遠い」を使い回さない。
        var stop = udp.CommandTimestamp.Value;
        if (stop < lastAttemptedStop) return Cancel();
        if (stop == lastAttemptedStop && !CanRetry(sample)) return false;

        // 通常の観測ループで再照合する。先読みで次の正式な配置指令を消費しない。
        blocked = gc.ContinueActions.Where(a => a.Type == "NEXT_COMMAND").ToArray() is [{ State: "BLOCKED" } next] &&
            next.ForTeam == kickoffTeam &&
            next.ContinuationIssues?.Any(issue => issue.Contains("away from placement pos", StringComparison.Ordinal)) == true;
        if (!blocked || !wasBlocked)
            return false;
        lastAttemptedStop = stop;
        confirmedAt = null;
        blocked = false;
        return true;
    }

    /// <summary>中央戻しのローカル送信完了を記録し、同じ停止で再送を検討できる時刻の基準にします。</summary>
    /// <param name="clock">観測時刻と同じ基準の単調時計。</param>
    internal void ConfirmSend(TimeProvider clock) => confirmedAt = clock.GetTimestamp();

    private bool CanRetry(RefereeLifecycleObservation sample)
    {
        if (confirmedAt is not { } sent || sample.ObservationClock is not { } clock) return false;
        return NewEnough(sample.UdpReceivedAtTimestamp) && NewEnough(sample.ApiMatchStateParsedAtTimestamp) &&
            NewEnough(sample.ApiContinuationParsedAtTimestamp);

        bool NewEnough(long? at) => at is { } timestamp && clock.GetElapsedTime(sent, timestamp) >= RetryInterval;
    }

    private bool Cancel()
    {
        kickoffTeam = null;
        return false;
    }
}
