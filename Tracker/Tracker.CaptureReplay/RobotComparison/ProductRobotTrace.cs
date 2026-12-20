using Tracker.Core;
using Tracker.Core.Robots;

namespace Tracker.CaptureReplay;

// 同じ単一機体の観測から、製品の採用列と確定済み出力を一度だけ得る。
// フィルター内部の比較とは別に保持し、制御実験を製品そのものと誤認させない。
internal sealed class ProductRobotTrace
{
    internal static readonly TrackerEngineSettings Settings = CreateSettings(publishOnArrival: true);

    internal static TrackerEngineSettings CreateSettings(bool publishOnArrival) => TrackerSettingsFactory.Create(
        "sim", null, new TrackerSettingOverrides(null, null, null, null, null,
            ReorderWindowNs: 10_000_000, PublishOnCameraArrival: publishOnArrival));

    private readonly List<RobotSample> accepted = [];
    private readonly TrackerEngine engine;
    private readonly Cm4CommandReplay? commands;
    private Kinematics? latest;
    private long? clockOriginNs;

    internal ProductRobotTrace(Cm4CommandReplay? commands = null)
    {
        this.commands = commands;
        engine = commands is null
            ? new TrackerEngine { OnRobotObservation = Record }
            : new TrackerEngine(commands.OwnTeam) { OnRobotObservation = Record };

        void Record(RobotSample sample) =>
            accepted.Add(sample with { SourceNs = checked(sample.SourceNs + clockOriginNs!.Value) });
    }

    internal (Kinematics? Result, IReadOnlyList<RobotSample> Accepted) Step(ComparisonStep step)
    {
        accepted.Clear();
        if (step.Sample is { } sample)
        {
            // UNIX 時刻をそのまま double 秒へ変換すると下位の ns が消える。
            // 1 日分の後着余地を残して製品入力の起点だけをずらし、採用通知で元に戻す。
            clockOriginNs ??= Math.Max(0, sample.SourceNs - TimeSpan.TicksPerDay * TimeSpan.NanosecondsPerTick);
            var relativeNs = sample.SourceNs - clockOriginNs.Value;
            var seconds = relativeNs / 1e9;
            if (relativeNs <= 0 || (long)Math.Round(seconds * 1e9, MidpointRounding.AwayFromZero) != relativeNs)
            {
                throw new InvalidDataException("製品比較で撮影時刻の ns を維持できません。入力の期間を短くしてください。");
            }

            var detection = new SSL_DetectionFrame
            {
                CameraId = (uint)sample.Camera,
                FrameNumber = (uint)step.Index,
                TCapture = seconds,
                TSent = (step.QueryNs - clockOriginNs.Value) / 1e9,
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
            commands?.QueueThrough(engine, step, sample, clockOriginNs.Value);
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
