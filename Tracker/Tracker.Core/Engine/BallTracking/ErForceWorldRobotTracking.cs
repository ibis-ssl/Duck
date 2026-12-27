using Tracker.Core.Robots;

namespace Tracker.Core.Balls;

/// <summary>選択された実候補由来の機体姿勢、SSL出力角度と候補診断。</summary>
/// <param name="Pose">比較内部の機体情報。</param>
/// <param name="Orientation">SSL座標の向き（rad）。</param>
/// <param name="CameraId">選択されたカメラ。</param>
/// <param name="ObservationCount">候補の主カメラ受理観測数。</param>
internal readonly record struct WorldRobotObservation(BallRobotPose Pose, float Orientation, int CameraId, int ObservationCount);

/// <summary>比較世界で同一候補の過去と現在の機体情報を供給する。</summary>
internal sealed class ErForceWorldRobotTracking
{
    private readonly Dictionary<BallRobotIdentity, RobotTrackingPipeline> tracks = [];
    private readonly RobotTrackingBlocks blocks = RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false);
    private long resetTimeNs;

    /// <summary>周期開始で失効を処理し、初回周期をリセット後の時間基点にする。</summary>
    internal void BeginCycle(long queryNs, long firstCycleNs)
    {
        if (resetTimeNs == 0) resetTimeNs = firstCycleNs;
        foreach (var (id, track) in tracks.ToArray())
        {
            track.Expire(queryNs);
            if (!track.HasCandidates) tracks.Remove(id);
        }
    }

    /// <summary>受信パケットの黄、青の順で機体観測を適用し、出力選択は行わない。</summary>
    internal (int Accepted, int Reversed, int Invalid, int ReferenceReversed) Observe(SSL_DetectionFrame frame, long sourceNs, TrackerObservationRegion? region)
    {
        var accepted = 0;
        var reversed = 0;
        var invalid = 0;
        var referenceReversed = 0;
        Read(frame.RobotsYellow, TrackerTeam.Yellow);
        Read(frame.RobotsBlue, TrackerTeam.Blue);
        return (accepted, reversed, invalid, referenceReversed);

        void Read(IReadOnlyList<SSL_DetectionRobot> detections, TrackerTeam team)
        {
            var seen = new HashSet<uint>();
            foreach (var raw in detections)
            {
                if (region is not null && !region.Contains(raw.X, raw.Y)) continue;
                if (!raw.HasRobotId || !raw.HasX || !raw.HasY || !raw.HasOrientation ||
                    !float.IsFinite(raw.X) || !float.IsFinite(raw.Y) || !float.IsFinite(raw.Orientation))
                {
                    invalid++;
                    continue;
                }
                var id = new BallRobotIdentity(team, raw.RobotId);
                if (!tracks.TryGetValue(id, out var track))
                {
                    track = new RobotTrackingPipeline(blocks, firstQueryNs: resetTimeNs, keepHistory: false);
                    tracks.Add(id, track);
                }
                var sample = new RobotSample(sourceNs, checked((int)frame.CameraId), new Kinematics(raw.X, raw.Y, 0, 0, raw.Orientation, 0));
                var repeated = seen.Contains(raw.RobotId);
                var result = track.ObserveForWorld(sample, repeated);
                if (result != WorldRobotObservationAcceptance.RejectedCameraClock)
                {
                    seen.Add(raw.RobotId);
                    accepted++;
                    if (result == WorldRobotObservationAcceptance.AcceptedReferenceReversal) referenceReversed++;
                }
                else reversed++;
            }
        }
    }

    /// <summary>観測時は100ms、世界照会時は500msのリセット猶予と希望カメラを適用する。</summary>
    internal (IReadOnlyList<WorldRobotObservation> Robots, int Reversed) Query(long timeNs, int? camera, bool publish)
    {
        int minimum = timeNs > resetTimeNs + (publish ? 500_000_000L : 100_000_000L) ? 5 : 0;
        int reversed = 0;
        var robots = new List<WorldRobotObservation>();
        foreach (var pair in tracks.OrderBy(entry => entry.Key.Team == TrackerTeam.Yellow ? 0 : 1).ThenBy(entry => entry.Key.RobotId))
        {
            var selected = pair.Value.QueryForWorld(timeNs, camera, minimum, publish);
            if (selected.Reversed) reversed++;
            if (selected.Pose is { } pose) robots.Add(new WorldRobotObservation(ConvertPose(pair.Key, pose),
                (float)(Kinematics.NormalizeWireAngle(pose.Future.Angle + Math.PI / 2) - Math.PI / 2), pose.CameraId, pose.ObservationCount));
        }
        return (Array.AsReadOnly(robots.ToArray()), reversed);
    }

    /// <summary>元の内部座標（-Y,X）とメートル単位に変換し、機体前方80mmの接触点を求める。</summary>
    internal static BallRobotPose ConvertPose(BallRobotIdentity id, RobotPoseQuery pose)
    {
        var current = ToInternal(pose.Future.X, pose.Future.Y);
        var past = ToInternal(pose.Past.X, pose.Past.Y);
        return new BallRobotPose(id, current, Dribbler(current, pose.Future.Angle), past, Dribbler(past, pose.Past.Angle),
            ToInternal(pose.Future.Vx, pose.Future.Vy), (float)pose.Future.Omega, false, false, false, 0);
    }

    /// <summary>SSL座標の平面成分を内部の単精度メートル系へ変換する。</summary>
    private static BallVector ToInternal(double x, double y) => new((float)(-y / 1000d), (float)(x / 1000d));

    /// <summary>内部の方位から機体前方のドリブラー中心を求める。</summary>
    private static BallVector Dribbler(BallVector center, double angle)
    {
        var phi = (float)Kinematics.Wrap(angle + Math.PI / 2);
        return center + new BallVector((float)Math.Cos(phi), (float)Math.Sin(phi)) * .08f;
    }
}
