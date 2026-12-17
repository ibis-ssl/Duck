using Tracker.Core;

namespace Tracker.CaptureReplay;

// 基準側が選んだ主カメラを、同じ機体が2台に見えている時点で覚える。
// 見失ったあとに表示先が切り替わっても、欠測区間の主・副は入れ替えない。
internal sealed class Cm4MatchCameraGaps
{
    private const long FreshNs = 42_000_000;
    private const long RecoveryNs = 80_000_000;
    private readonly Robot[] robots = Enumerable.Range(0, Cm4VelocitySlot.Robots).Select(_ => new Robot()).ToArray();
    private readonly Dictionary<(uint RobotId, long At), TrackerEngine.RobotCameraOutput> outputs = [];

    internal enum Phase { Unknown, BothFresh, PrimaryMissing, SecondaryMissing, BothMissing, PrimaryReturned }

    internal readonly record struct Evidence(Phase Phase, long? PrimaryAgeNs, long? CorrectionAgeNs, bool OtherSelected);

    internal void BeginUpdate() => outputs.Clear();

    internal void CaptureOutput(TrackerEngine.RobotCameraOutput output)
    {
        if (output.Team == TrackerTeam.Yellow && output.RobotId < robots.Length)
        {
            outputs.Add((output.RobotId, output.At), output);
        }
    }

    internal void CaptureVision(IReadOnlyList<TrackerSourceDetectionFrame> frames)
    {
        foreach (var frame in frames)
        {
            if (frame.CameraId > int.MaxValue)
            {
                continue;
            }

            // 同じ番号が1枚に重複した場合は欠測扱い。撮影以外の時刻で鮮度を伸ばさない。
            foreach (var group in frame.RobotsYellow.Where(IsValid).GroupBy(robot => robot.RobotId))
            {
                if (group.Count() == 1)
                {
                    robots[group.Key].See((int)frame.CameraId, frame.EventTimestampNs);
                }
            }
        }

        static bool IsValid(SSL_DetectionRobot robot) =>
            robot.HasRobotId && robot.RobotId < Cm4VelocitySlot.Robots
            && robot.HasX && robot.HasY && robot.HasOrientation
            && float.IsFinite(robot.X) && float.IsFinite(robot.Y) && float.IsFinite(robot.Orientation);
    }

    internal Evidence Read(uint robotId, long at)
    {
        if (!outputs.TryGetValue((robotId, at), out var output))
        {
            return default;
        }

        var robot = robots[robotId];
        var phase = robot.Classify(at, output.Camera);
        return new(phase, output.PrimaryNs > 0 ? at - output.PrimaryNs : null,
            at - output.CorrectionNs, robot.UsesOther(output.Camera));
    }

    private sealed class Robot
    {
        private readonly Dictionary<int, long> latest = [];
        private (int Primary, int Secondary)? pair;
        private long lastOutput;
        private long recoveryUntil;
        private Phase phase;

        internal bool UsesOther(int camera) => pair is { } current && current.Primary != camera;

        internal void See(int camera, long at) => latest[camera] = Math.Max(latest.GetValueOrDefault(camera), at);

        internal Phase Classify(long at, int choice)
        {
            if (at - lastOutput > 2 * FreshNs)
            {
                (pair, recoveryUntil, phase) = (null, 0, Phase.Unknown);
            }
            lastOutput = at;

            var fresh = latest.Where(entry => at - entry.Value is >= 0 and <= FreshNs)
                .Select(entry => entry.Key).Take(3).ToArray();
            if (pair is { } saved && fresh.Any(camera => camera != saved.Primary && camera != saved.Secondary))
            {
                (pair, recoveryUntil, phase) = (null, 0, Phase.Unknown);
            }
            if (pair is null)
            {
                if (fresh.Length != 2 || !fresh.Contains(choice))
                {
                    return Phase.Unknown;
                }
                pair = (choice, fresh[0] == choice ? fresh[1] : fresh[0]);
            }

            var (primary, secondary) = pair.Value;
            var leadFresh = fresh.Contains(primary);
            var otherFresh = fresh.Contains(secondary);
            if (!leadFresh || !otherFresh)
            {
                recoveryUntil = 0;
                return phase = (leadFresh, otherFresh) switch
                {
                    (false, true) => Phase.PrimaryMissing,
                    (true, false) => Phase.SecondaryMissing,
                    _ => Phase.BothMissing,
                };
            }

            if (phase == Phase.PrimaryMissing)
            {
                recoveryUntil = latest[primary] + RecoveryNs;
            }
            if (at < recoveryUntil)
            {
                return phase = Phase.PrimaryReturned;
            }

            // 再び両側に観測が揃ってから、次の欠測に備えて現在の選択を覚える。
            if (choice == secondary)
            {
                pair = (secondary, primary);
            }
            return phase = Phase.BothFresh;
        }
    }
}
