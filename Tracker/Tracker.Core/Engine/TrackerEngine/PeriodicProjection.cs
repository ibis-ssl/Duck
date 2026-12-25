namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    private readonly Dictionary<uint, long> periodicCameraTimes = [];
    private long? robotClockOriginNs;
    private RobotTrackingSession? periodicRobots;
    private int? periodicDesiredRobotCamera;

    internal TrackerFrame ProjectFrame(TrackerFrame observed, long queryNs, long elapsedNs, uint number, TrackerEngineSettings settings)
    {
        var balls = new List<TrackedBallState>(observed.Balls.Count);
        var dt = GetPredictionDeltaSeconds(observed.DataTimestampNs, queryNs);
        var halfLife = GetBallVisibilityHalfLifeSeconds(settings);
        foreach (var ball in observed.Balls)
        {
            if (GetBallTrackLifetimeNs(settings) is long lifetime && queryNs - ball.LastVisibleTimestampNs > lifetime)
                continue;
            var visibility = ComputeDecayVisibility(ball.Visibility, dt, halfLife);
            if (visibility <= .01f || !PassesOutputVisibility(visibility, GetBallOutputVisibilityThreshold(settings))) continue;
            balls.Add(new TrackedBallState
            {
                InternalTrackId = ball.InternalTrackId, XMm = ball.XMm + dt * ball.VXMmPerS,
                YMm = ball.YMm + dt * ball.VYMmPerS, ZMm = ball.ZMm + dt * ball.VZMmPerS,
                VXMmPerS = ball.VXMmPerS, VYMmPerS = ball.VYMmPerS, VZMmPerS = ball.VZMmPerS,
                Visibility = visibility, Quality = ComputeDecayQuality(ball.Quality, dt, halfLife),
                LastVisibleTimestampNs = ball.LastVisibleTimestampNs, SourceCameraIds = ball.SourceCameraIds,
                IsFlying = ball.IsFlying
            });
        }
        var primaryBall = balls.FirstOrDefault();
        // 主球に寄与するカメラが一意なら希望先を更新。無球や複数カメラの場合は直前の希望先を保持する。
        if (cameraUpdates && primaryBall?.SourceCameraIds is { Count: 1 } cameras && cameras[0] <= int.MaxValue)
            periodicDesiredRobotCamera = (int)cameras[0];
        var robots = cameraUpdates
            ? periodicRobots?.Project(checked(elapsedNs + robotClockOriginNs!.Value), settings, periodicDesiredRobotCamera) ?? []
            : robotSession.Project(queryNs, settings);
        var primary = primaryBall?.InternalTrackId;
        var retained = primary.HasValue && primary == observed.PrimaryBallTrackId;
        var contact = retained ? observed.LatestContact : null;
        if (contact is { IsInContact: true } && (queryNs - contact.LastContactTimestampNs > RecentContactWindowNs ||
            !robots.Any(r => r.Team == contact.ContactingTeam && r.RobotId == contact.ContactingRobotId &&
                GetDistanceMm(r.XMm, r.YMm, balls[0].XMm, balls[0].YMm) <= RobotRadiusMm + BallRadiusMm + GetContactMarginMm(settings))))
            contact = null;
        return new TrackerFrame
        {
            FrameNumber = number, DataTimestampNs = queryNs, ProcessedAtNs = GetCurrentUnixTimeNanoseconds(),
            GeometrySnapshot = observed.GeometrySnapshot, Metadata = observed.Metadata,
            Robots = contact?.IsInContact == true ? ApplyBallContactFlags(robots, contact) : robots,
            Balls = balls, PrimaryBallTrackId = primary, LatestContact = contact,
            KickedBall = retained ? observed.KickedBall : null, BallLeftField = retained ? observed.BallLeftField : null
        };
    }
}
