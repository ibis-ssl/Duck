using Tracker.Core;

namespace Tracker.CaptureReplay;

// 同じ単一機体の観測から、製品の採用列と確定済み出力を一度だけ得る。
// フィルター内部の比較とは別に保持し、制御実験を製品そのものと誤認させない。
internal sealed class ProductRobotTrace
{
    private static readonly TrackerEngineSettings Settings = TrackerSettingsFactory.Create(
        "sim", null, new TrackerSettingOverrides(null, null, null, null, null, null));

    private readonly List<RobotSample> accepted = [];
    private readonly TrackerEngine engine;
    private Kinematics? latest;

    internal ProductRobotTrace()
    {
        engine = new TrackerEngine
        {
            OnRobotObservation = (_, _, camera, time, x, y, angle) =>
                accepted.Add(new RobotSample(time, checked((int)camera), new(x, y, 0, 0, angle, 0))),
        };
    }

    internal (Kinematics? Result, IReadOnlyList<RobotSample> Accepted) Step(ComparisonStep step)
    {
        accepted.Clear();
        if (step.Sample is { } sample)
        {
            var detection = new SSL_DetectionFrame
            {
                CameraId = (uint)sample.Camera,
                FrameNumber = (uint)step.Index,
                TCapture = sample.SourceNs * 1e-9,
                TSent = step.QueryNs * 1e-9,
            };
            var robots = step.Team == "B" ? detection.RobotsBlue : detection.RobotsYellow;
            robots.Add(new SSL_DetectionRobot
            {
                RobotId = step.Id,
                X = (float)sample.Value.X,
                Y = (float)sample.Value.Y,
                Orientation = (float)sample.Value.Angle,
                Confidence = 1,
            });
            var update = engine.Update(new SSL_WrapperPacket { Detection = detection }, Settings);
            foreach (var frame in update.CommittedFrames)
            {
                var robot = frame.Robots.SingleOrDefault();
                latest = robot is null ? null : new Kinematics(
                    robot.XMm, robot.YMm, robot.VXMmPerS, robot.VYMmPerS,
                    robot.OrientationRad, robot.AngularVelocityRadPerS);
            }
        }

        return (latest, accepted);
    }
}
