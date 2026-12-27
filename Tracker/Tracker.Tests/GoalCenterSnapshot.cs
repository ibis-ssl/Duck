using System.Net;

namespace Tracker.Tests;

/// <summary>試走で固定した両チームの ID 0〜10 を、同じ撮影の生 Vision だけから読み取ります。</summary>
internal sealed class GoalCenterSnapshot
{
    private const int TeamSize = 11;
    // この閉域試走の観測条件であり、GC の規則ではありません。
    private const double ClearanceMm = 540;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromMilliseconds(100);

    private GoalCenterSnapshot(CameraFrame first, CameraFrame second, IEnumerable<Position> positions)
    {
        Capture = first.Frame.TCapture;
        Received = Math.Min(first.Received, second.Received);
        Completed = Math.Max(first.Received, second.Received);
        Positions = Array.AsReadOnly(positions.ToArray());
    }

    internal double Capture { get; }
    internal long Received { get; }
    internal long Completed { get; }
    internal IReadOnlyList<Position> Positions { get; }

    internal readonly record struct Position(bool Yellow, uint Id, uint Camera, float Xmm, float Ymm)
    {
        internal double Radius => Math.Sqrt((double)Xmm * Xmm + (double)Ymm * Ymm);
    }

    internal readonly record struct CameraFrame(IPEndPoint Source, SSL_DetectionFrame Frame, long Received);

    // 試走側が発信元と固定編成を保証する。2枚のうち中央に近いほうを採用し、予測や平均で隠さない。
    internal static GoalCenterSnapshot? Read(IPEndPoint owner, CameraFrame first, CameraFrame second)
    {
        var a = first.Frame;
        var b = second.Frame;
        if (!owner.Equals(first.Source) || !owner.Equals(second.Source) ||
            !a.HasCameraId || !b.HasCameraId || a.CameraId > 1 || b.CameraId > 1 || a.CameraId == b.CameraId ||
            !a.HasTCapture || !b.HasTCapture || !double.IsFinite(a.TCapture) || a.TCapture <= 0 ||
            a.TCapture != b.TCapture || !a.HasFrameNumber || !b.HasFrameNumber || a.FrameNumber != b.FrameNumber)
            return null;

        var positions = new Dictionary<(bool Yellow, uint Id), Position>();
        foreach (var frame in new[] { a, b })
        {
            if (!Observe(frame.RobotsBlue, false, frame.CameraId) || !Observe(frame.RobotsYellow, true, frame.CameraId))
                return null;
        }
        return positions.Count == 2 * TeamSize ? new(first, second, positions.Values) : null;

        bool Observe(IEnumerable<SSL_DetectionRobot> robots, bool yellow, uint camera)
        {
            var seen = new HashSet<uint>();
            foreach (var robot in robots)
            {
                if (!robot.HasRobotId || robot.RobotId >= TeamSize || !seen.Add(robot.RobotId) ||
                    !robot.HasX || !robot.HasY || !float.IsFinite(robot.X) || !float.IsFinite(robot.Y))
                    return false;
                var key = (yellow, robot.RobotId);
                var value = new Position(yellow, robot.RobotId, camera, robot.X, robot.Y);
                if (!positions.TryGetValue(key, out var prior) || value.Radius < prior.Radius)
                    positions[key] = value;
            }
            return true;
        }
    }

    // 撮影時刻の比較とローカルの受信順を分ける。同じ STOP の同定と送信回数は WindowsGoalCenter が担当する。
    internal bool IsClearAfter(double precedingCapture, long stopReceived, long newerStopReceived, TimeProvider clock)
    {
        var now = clock.GetTimestamp();
        var age = clock.GetElapsedTime(Received, now);
        return precedingCapture > 0 && Capture > precedingCapture &&
            Received > stopReceived && Completed < newerStopReceived && newerStopReceived <= now &&
            age >= TimeSpan.Zero && age <= MaximumAge && Positions.All(p => p.Radius > ClearanceMm);
    }
}
