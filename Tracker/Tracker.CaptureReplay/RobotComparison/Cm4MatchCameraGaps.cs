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
        robot.SaveAnchor(at);
        return new(phase, output.PrimaryNs > 0 ? at - output.PrimaryNs : null,
            at - output.CorrectionNs, robot.UsesOther(output.Camera));
    }

    internal bool IsPrimaryMissingThroughout(uint robotId, long from, long to) =>
        robots[robotId].IsPrimaryMissingThroughout(from, to);

    private sealed class Robot
    {
        private readonly Dictionary<int, List<long>> observations = [];
        private readonly List<(long At, (int Primary, int Secondary)? Pair)> anchors = [];
        private (int Primary, int Secondary)? pair;
        private long lastOutput;
        private long recoveryUntil;
        private Phase phase;

        internal bool UsesOther(int camera) => pair is { } current && current.Primary != camera;

        internal void SaveAnchor(long at) => anchors.Add((at, pair));

        internal void See(int camera, long at)
        {
            if (!observations.TryGetValue(camera, out var times))
            {
                times = [];
                observations.Add(camera, times);
            }
            if (times.Count == 0 || times[^1] < at)
            {
                times.Add(at);
            }
        }

        internal bool IsPrimaryMissingThroughout(long from, long to)
        {
            var index = anchors.FindLastIndex(a => a.At <= from);
            if (index < 0 || from - anchors[index].At > 2 * FreshNs
                || anchors[index].Pair is not { } active)
            {
                return false;
            }
            // 主・副の定義が測定区間の内側で変わった場合は、開始区間を割り当てない。
            for (index++; index < anchors.Count && anchors[index].At <= to; index++)
            {
                if (anchors[index].Pair != active)
                {
                    return false;
                }
            }

            var main = observations[active.Primary];
            var mainAtStart = AtOrBefore(main, from);
            if (mainAtStart < 0 || from - main[mainAtStart] <= FreshNs
                || AtOrBefore(main, to) != mainAtStart)
            {
                return false;
            }

            var peer = observations[active.Secondary];
            var peerAtStart = AtOrBefore(peer, from);
            if (peerAtStart < 0 || from - peer[peerAtStart] > FreshNs)
            {
                return false;
            }
            var peerAtEnd = AtOrBefore(peer, to);
            for (var k = peerAtStart + 1; k <= peerAtEnd; k++)
            {
                if (peer[k] - peer[k - 1] > FreshNs)
                {
                    return false;
                }
            }
            if (to - peer[peerAtEnd] > FreshNs)
            {
                return false;
            }

            foreach (var (camera, times) in observations)
            {
                var other = AtOrBefore(times, to);
                if (camera != active.Primary && camera != active.Secondary
                    && other >= 0 && times[other] >= from - FreshNs)
                {
                    return false;
                }
            }
            return true;
        }

        private static int AtOrBefore(List<long> times, long value)
        {
            var index = times.BinarySearch(value);
            return index < 0 ? ~index - 1 : index;
        }

        internal Phase Classify(long at, int choice)
        {
            if (at - lastOutput > 2 * FreshNs)
            {
                (pair, recoveryUntil, phase) = (null, 0, Phase.Unknown);
            }
            lastOutput = at;

            var fresh = observations.Where(entry => at - entry.Value[^1] is >= 0 and <= FreshNs)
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
                recoveryUntil = observations[primary][^1] + RecoveryNs;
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
