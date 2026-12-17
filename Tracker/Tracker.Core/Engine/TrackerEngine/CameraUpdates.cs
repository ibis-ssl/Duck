namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    // 大きな順序補正幅や、時刻が進まない入力でも再計算の量を制限する。
    private const int CameraObservationLimit = 64;
    private bool cameraUpdates;
    private readonly long? replayArrivalOrder;
    private TrackerFrame? previousCameraOutput;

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

        var groups = OrderedGroups(mergeWindowNs: 0);
        var cutoff = groups[^1].AnchorTimestampNs - settings.ReorderWindowNs;
        var frames = new List<TrackerFrame>(1);
        var retained = pendingDetections.Count;
        var start = 0;
        while (start < groups.Count - 1
            && (groups[start].AnchorTimestampNs < cutoff || retained > CameraObservationLimit))
        {
            var group = groups[start++];
            CommitGroup(group, settings, frames, events, advanceOnly: true);
            retained -= group.Detections.Count;
        }
        if (start > 0)
        {
            pendingDetections.RemoveAll(d => d.EventTimestampNs <= lastCommittedGroupCloseTimestampNs);
        }

        var current = new TrackerEngine(this, arrival.ArrivalOrder);
        for (var i = start; i < groups.Count - 1; i++)
        {
            current.CommitGroup(groups[i], settings, frames, events, advanceOnly: true);
        }
        current.CommitGroup(groups[^1], settings, frames, events, arrival: arrival);
        nextCommittedFrameNumber = current.nextCommittedFrameNumber;
        previousCameraOutput = frames[0];
        return frames;
    }

    // 未確定分は呼び出し元が再生する。確定済みの球の状態は不変、各機体の追跡履歴は独立させる。
    private TrackerEngine(TrackerEngine settled, long arrivalOrder)
    {
        cameraUpdates = true;
        replayArrivalOrder = arrivalOrder;
        OnRobotObservation = settled.OnRobotObservation;
        robotSession = settled.robotSession.CopyForReplay();
        cameraBallTrackStates = new(settled.cameraBallTrackStates);
        latestBallContactStates = new(settled.latestBallContactStates);
        latestBallLeftFieldStates = new(settled.latestBallLeftFieldStates);
        mergedBallIdentityStates = new(settled.mergedBallIdentityStates);
        geometrySnapshot = settled.geometrySnapshot;
        activeKickState = settled.activeKickState;
        lastCommittedPrimaryBall = settled.lastCommittedPrimaryBall;
        activeProfileName = settled.activeProfileName;
        kickBelowStillMovingThresholdFrameCount = settled.kickBelowStillMovingThresholdFrameCount;
        nextCameraBallTrackId = settled.nextCameraBallTrackId;
        nextMergedBallTrackId = settled.nextMergedBallTrackId;
        nextCommittedFrameNumber = settled.nextCommittedFrameNumber;
        previousCameraOutput = settled.previousCameraOutput;
    }
}
