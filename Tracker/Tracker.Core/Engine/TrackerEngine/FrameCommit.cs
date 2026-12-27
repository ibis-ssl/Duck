namespace Tracker.Core;

/// <summary>
/// Core tracker engine の責務別 partial 実装。
/// </summary>
public sealed partial class TrackerEngine
{
    /// <summary>
    /// reorder window と merge window から publish 可能な detection group を確定し、world frame に変換する。
    /// </summary>
    private List<TrackerFrame> FlushCommittedFrames(
        TrackerEngineSettings settings,
        List<TrackerEvent> emittedEvents,
        bool forceFlushBufferedGroups)
    {
        if (maxSeenDetectionTimestampNs is null || pendingDetections.Count == 0)
        {
            return [];
        }

        var bufferedGroups = OrderedGroups(settings.MergeWindowNs);

        var flushableGroupCount = forceFlushBufferedGroups ? bufferedGroups.Count : 0;
        if (!forceFlushBufferedGroups)
        {
            // max seen event time から ReorderWindow を引いた時刻までの group だけを flush する。
            var flushCutoffTimestampNs = maxSeenDetectionTimestampNs.Value - settings.ReorderWindowNs;
            while (flushableGroupCount < bufferedGroups.Count
                && bufferedGroups[flushableGroupCount].CloseTimestampNs <= flushCutoffTimestampNs)
            {
                flushableGroupCount++;
            }
        }

        if (flushableGroupCount == 0)
        {
            return [];
        }

        pendingDetections.Clear();
        foreach (var group in bufferedGroups.Skip(flushableGroupCount))
        {
            pendingDetections.AddRange(group.Detections);
        }

        var committedFrames = new List<TrackerFrame>();
        foreach (var group in bufferedGroups.Take(flushableGroupCount))
        {
            CommitGroup(group, settings, committedFrames, emittedEvents);
        }

        return committedFrames;
    }

    /// <summary>
    /// profile switch や geometry reset 時に pending state を clear し、late packet cutoff を前へ進める。
    /// </summary>
    /// <param name="mergeWindowNs">既存のフレーム確定境界を更新する期間（ns）。</param>
    /// <param name="resetComparison">設定変更時に比較も初期化する。通常の幾何リセットとは分ける。</param>
    private void ClearPendingStateAndAdvanceLateCutoff(long mergeWindowNs, bool resetComparison = true)
    {
        if (pendingDetections.Count > 0)
        {
            var latestBufferedGroupCloseTimestampNs = OrderedGroups(cameraUpdates ? 0 : mergeWindowNs)[^1].CloseTimestampNs;

            lastCommittedGroupCloseTimestampNs = lastCommittedGroupCloseTimestampNs is null
                ? latestBufferedGroupCloseTimestampNs
                : Math.Max(lastCommittedGroupCloseTimestampNs.Value, latestBufferedGroupCloseTimestampNs);
        }

        pendingDetections.Clear();
        maxSeenDetectionTimestampNs = null;
        lastAnnouncedBallFrame = null;
        pendingPrimaryBallId = null;
        periodicRobots = null;
        periodicDetections.Clear();
        periodicCameraTimes.Clear();
        if (resetComparison) worldComparison?.Reset();
        cameraBallTrackStates.Clear();
        latestBallContactStates.Clear();
        contactCamera = null;
        latestBallLeftFieldStates.Clear();
        mergedBallIdentityStates.Clear();
        robotSession.Clear();
        activeKickState = null;
        lastCommittedPrimaryBall = null;
        kickBelowStillMovingThresholdFrameCount = 0;
        nextCameraBallTrackId = 1;
        nextMergedBallTrackId = 1;
    }

    /// <summary>
    /// 1 つの merge group から tracked world frame と関連 event を組み立てる。
    /// </summary>
    private void CommitGroup(
        BufferedDetectionGroup group,
        TrackerEngineSettings settings,
        List<TrackerFrame> committedFrames,
        List<TrackerEvent> emittedEvents,
        bool advanceOnly = false,
        BufferedDetection? arrival = null)
    {
        var orderedDetections = group.Detections;
        var trackingDetections = ApplyObservationRegion(orderedDetections, settings.ObservationRegion);
        var frameTimestampNs = group.AnchorTimestampNs;
        var processedAtNs = GetCurrentUnixTimeNanoseconds();

        var balls = new List<TrackedBallState>();
        var robots = new List<TrackedRobotState>();
        var previousPrimaryBall = lastCommittedPrimaryBall;
        var (observed, predicted) = UpdateCameraBallTrackStates(settings, trackingDetections, frameTimestampNs);
        var mergedBalls = CollectMergedBallStates(settings, observed, predicted, frameTimestampNs);
        var ballCandidates = AssignMergedBallIdentity(settings, mergedBalls, frameTimestampNs)
            .Where(ballEntry => PassesOutputVisibility(ballEntry.Visibility, GetBallOutputVisibilityThreshold(settings)))
            .Select(ballEntry => new BallOutputCandidate(ballEntry, CreateTrackedBall(ballEntry)))
            .ToList();
        // 前回 primary ball の継続を secondary sort より先に優先する。
        ballCandidates.Sort(
            (left, right) =>
            {
                var leftPrimaryComparison = IsFreshPreviousPrimaryBall(left, previousPrimaryBall)
                    .CompareTo(IsFreshPreviousPrimaryBall(right, previousPrimaryBall));
                return leftPrimaryComparison != 0
                    ? -leftPrimaryComparison
                    : TrackedBallComparer.Instance.Compare(left.TrackedBall, right.TrackedBall);
            });

        if (cameraUpdates)
        {
            SelectCameraPrimaryBall(ballCandidates, previousPrimaryBall);
        }
        for (var index = 0; index < ballCandidates.Count; index++)
        {
            var ballCandidate = ballCandidates[index];
            if (index > 0
                && (!ballCandidate.MergedBall.HasFreshObservation
                    || ballCandidate.MergedBall.ObservationCount < BallGrownUpObservationCount))
            {
                continue;
            }

            balls.Add(ballCandidate.TrackedBall);
        }

        var observingCameras = robotSession.Update(this, settings, trackingDetections, frameTimestampNs, robots);
        robots.Sort(TrackedRobotComparer.Instance);

        var primaryBall = balls.FirstOrDefault();
        var previousContactState = primaryBall is not null
            && latestBallContactStates.TryGetValue(primaryBall.InternalTrackId, out var currentPrimaryContactState)
            ? currentPrimaryContactState
            : null;
        var previousLeftFieldState = primaryBall is not null
            && latestBallLeftFieldStates.TryGetValue(primaryBall.InternalTrackId, out var currentPrimaryLeftFieldState)
            ? currentPrimaryLeftFieldState
            : null;
        var contactState = previousContactState;
        var ballLeftFieldState = previousLeftFieldState;
        var kickDetected = false;
        // 位置は先行出力するが、取り消せない出来事は後着期限を過ぎた観測だけで判定する。
        if (replayArrivalOrder is null)
        {
            contactState = CreateBallContactState(settings, primaryBall, robots, observingCameras, trackingDetections,
                frameTimestampNs, previousContactState);
            UpdateLatestBallContactState(primaryBall, contactState);
            PruneLatestBallContactStates(balls);
            ballLeftFieldState = CreateBallLeftFieldState(primaryBall, previousPrimaryBall, geometrySnapshot, previousLeftFieldState);
            UpdateLatestBallLeftFieldState(primaryBall, ballLeftFieldState);
            PruneLatestBallLeftFieldStates(balls);

            (activeKickState, kickDetected) = UpdateKickState(settings, primaryBall, previousPrimaryBall, previousContactState, contactState, frameTimestampNs);
        }
        lastCommittedPrimaryBall = primaryBall;
        lastCommittedGroupCloseTimestampNs = group.CloseTimestampNs;
        if (advanceOnly)
        {
            return;
        }

        var committedFrame = new TrackerFrame
        {
            FrameNumber = nextCommittedFrameNumber++,
            DataTimestampNs = frameTimestampNs,
            ProcessedAtNs = processedAtNs,
            GeometrySnapshot = geometrySnapshot,
            Balls = balls,
            PrimaryBallTrackId = balls.Count > 0 ? balls[0].InternalTrackId : null,
            Robots = ApplyBallContactFlags(robots, contactState),
            KickedBall = activeKickState?.BallTrackId == primaryBall?.InternalTrackId ? activeKickState : null,
            LatestContact = contactState,
            BallLeftField = ballLeftFieldState,
            Metadata = new TrackerFrameMetadata
            {
                ProfileName = activeProfileName,
            },
            // 先行出力では同じ撮影を補正のたびに新規の観測として数えない。
            SourceDetections = CreateSourceDetectionFrames(arrival is null ? orderedDetections : [arrival]),
        };

        committedFrames.Add(committedFrame);
        emittedEvents.Add(new TrackerEvent
        {
            Kind = TrackerEventKind.WorldFrameCommitted,
            FrameNumber = committedFrame.FrameNumber,
            ProfileName = activeProfileName,
        });
        if (arrival is null)
        {
            NotifyBallChanges(committedFrame, previousContactState, previousLeftFieldState, kickDetected, emittedEvents);
        }
    }

    private void NotifyBallChanges(
        TrackerFrame committedFrame,
        BallContactState? previousContactState,
        BallLeftFieldState? previousLeftFieldState,
        bool kickDetected,
        List<TrackerEvent> emittedEvents)
    {
        if (kickDetected)
        {
            emittedEvents.Add(new TrackerEvent
            {
                Kind = TrackerEventKind.KickDetected,
                FrameNumber = committedFrame.FrameNumber,
                ProfileName = activeProfileName,
            });
        }

        if (DidBallContactChange(previousContactState, committedFrame.LatestContact))
        {
            emittedEvents.Add(new TrackerEvent
            {
                Kind = TrackerEventKind.ContactChanged,
                FrameNumber = committedFrame.FrameNumber,
                ProfileName = activeProfileName,
            });
        }

        if (DidBallLeaveField(previousLeftFieldState, committedFrame.BallLeftField))
        {
            emittedEvents.Add(new TrackerEvent
            {
                Kind = TrackerEventKind.BallLeftField,
                FrameNumber = committedFrame.FrameNumber,
                ProfileName = activeProfileName,
            });
        }
    }

    /// <summary>
    /// 追跡処理に渡す検出だけを領域内へ絞る。元の検出 snapshot は記録用にそのまま保持する。
    /// </summary>
    private static IReadOnlyList<BufferedDetection> ApplyObservationRegion(
        IReadOnlyList<BufferedDetection> detections,
        TrackerObservationRegion? region)
    {
        if (region is null)
        {
            return detections;
        }

        return detections
            .Select(
                detection => detection with
                {
                    Balls = detection.Balls.Where(ball => region.Contains(ball.X, ball.Y)).ToArray(),
                    RobotsYellow = detection.RobotsYellow.Where(robot => region.Contains(robot.X, robot.Y)).ToArray(),
                    RobotsBlue = detection.RobotsBlue.Where(robot => region.Contains(robot.X, robot.Y)).ToArray(),
                })
            .ToArray();
    }
}
