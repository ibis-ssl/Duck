namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    // 大きな順序補正幅や、時刻が進まない入力でも再計算の量を制限する。
    private const int CameraObservationLimit = 64;
    private bool cameraUpdates;
    private readonly long? replayArrivalOrder;
    private TrackerFrame? lastAnnouncedBallFrame;
    private int? pendingPrimaryBallId;

    private bool RejectCameraObservation(BufferedDetection arrival, TrackerEngineSettings settings)
    {
        if (maxSeenDetectionTimestampNs is not long latest)
        {
            return false;
        }

        return arrival.EventTimestampNs < latest - settings.ReorderWindowNs
            || pendingDetections.Any(d => d.CameraId == arrival.CameraId && d.EventTimestampNs == arrival.EventTimestampNs)
            || pendingDetections.Count >= CameraObservationLimit
                && arrival.EventTimestampNs <= pendingDetections.Min(d => d.EventTimestampNs);
    }

    // 撮影時刻がわずかにずれた別カメラも一つの球を見ている。同じカメラの次の撮影は
    // 必ず次の組にし、同時刻の観測は分割しない。位置は各組の最後の撮影時刻で出す。
    private List<BufferedDetectionGroup> CameraGroups(long spanNs)
    {
        var groups = new List<BufferedDetectionGroup>();
        var batch = new List<BufferedDetection>();
        foreach (var instant in OrderedDetections().GroupBy(d => d.EventTimestampNs))
        {
            if (batch.Count > 0 && (instant.Key - batch[0].EventTimestampNs > spanNs
                || batch.Count + instant.Count() > CameraObservationLimit
                || instant.Any(d => batch.Any(previous => previous.CameraId == d.CameraId))))
            {
                CloseBatch();
                batch = [];
            }
            batch.AddRange(instant);
        }
        CloseBatch();
        return groups;

        void CloseBatch()
        {
            var latest = batch[^1].EventTimestampNs;
            groups.Add(new BufferedDetectionGroup(latest, latest, batch));
        }
    }

    // 本体は後着期限を過ぎた時点の状態だけを持つ。期限内の観測を撮影順に複製上で再生し、
    // 途中の計算は配信しない。同時刻に別のカメラが届いても、球や接触を二度進めない。
    private List<TrackerFrame> PublishCameraUpdate(
        BufferedDetection? arrival,
        TrackerEngineSettings settings,
        List<TrackerEvent> events)
    {
        if (arrival is null)
        {
            return [];
        }

        var span = Math.Min(settings.ReorderWindowNs, settings.MergeWindowNs);
        var groups = CameraGroups(span);
        var cutoff = groups[^1].AnchorTimestampNs - settings.ReorderWindowNs;
        var frames = new List<TrackerFrame>(1);
        var retained = pendingDetections.Count;
        var start = 0;
        // 先着の期限だけで確定すると、まだ受理できる後着側を別の場外や接触と数えてしまう。
        while (start < groups.Count - 1
            && (cutoff - groups[start].Detections[0].EventTimestampNs > span || retained > CameraObservationLimit))
        {
            var group = groups[start++];
            CommitGroup(group, settings, frames, events, advanceOnly: true);
            retained -= group.Detections.Count;
        }
        if (start > 0)
        {
            pendingDetections.RemoveAll(d => d.EventTimestampNs <= lastCommittedGroupCloseTimestampNs);
            cameraCommands?.ForgetThrough(lastCommittedGroupCloseTimestampNs!.Value);
        }

        var current = new TrackerEngine(this, arrival.ArrivalOrder);
        for (var i = start; i < groups.Count - 1; i++)
        {
            current.CommitGroup(groups[i], settings, frames, events, advanceOnly: true);
        }
        current.CommitGroup(groups[^1], settings, frames, events, arrival: arrival);
        if (robotSession.UsesCommands) lastCameraRobots = current.robotSession;
        nextCommittedFrameNumber = current.nextCommittedFrameNumber;
        // 暫定の主球が確定済みの主球と異なる間は、通知も比較元の更新もしない。
        // 後から同じ場外やキックが再び見えても、別の出来事として扱わない。
        var frame = frames[0];
        if (frame.PrimaryBallTrackId == lastCommittedPrimaryBall?.InternalTrackId)
        {
            var kickDetected = frame.KickedBall is { } kick
                && lastAnnouncedBallFrame?.KickedBall?.StartTimestampNs != kick.StartTimestampNs;
            NotifyBallChanges(frame, lastAnnouncedBallFrame?.LatestContact, lastAnnouncedBallFrame?.BallLeftField,
                kickDetected, events);
            lastAnnouncedBallFrame = frame;
        }
        return frames;
    }

    // 未確定分は呼び出し元が再生する。確定済みの球の状態は不変、各機体の追跡履歴は独立させる。
    private TrackerEngine(TrackerEngine settled, long arrivalOrder)
    {
        cameraUpdates = true;
        replayArrivalOrder = arrivalOrder;
        OnRobotObservation = settled.OnRobotObservation;
        OnRobotOutputCamera = settled.OnRobotOutputCamera;
        cameraCommands = settled.cameraCommands;
        robotSession = settled.robotSession.CopyForReplay();
        cameraBallTrackStates = new(settled.cameraBallTrackStates);
        latestBallContactStates = settled.latestBallContactStates;
        latestBallLeftFieldStates = settled.latestBallLeftFieldStates;
        mergedBallIdentityStates = new(settled.mergedBallIdentityStates);
        geometrySnapshot = settled.geometrySnapshot;
        activeKickState = settled.activeKickState;
        lastCommittedPrimaryBall = settled.lastCommittedPrimaryBall;
        activeProfileName = settled.activeProfileName;
        nextCameraBallTrackId = settled.nextCameraBallTrackId;
        nextMergedBallTrackId = settled.nextMergedBallTrackId;
        nextCommittedFrameNumber = settled.nextCommittedFrameNumber;
    }
}
