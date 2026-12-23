using Tracker.Core.Robots;

namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    // 先行配信した状態で受理した指令だけを、未確定の撮影をやり直すたびに同じ場所で復元する。
    // 撮影は先行配信の最大 64 件、同じ撮影・機体の指令は通常の指令履歴と同じ上限に従う。
    private sealed class CameraRobotCommands
    {
        private readonly Dictionary<long, Dictionary<uint, List<RobotCommandHistory.Input>>> byFrame = [];

        internal void Remember(long frameNs, uint id, RobotCommandHistory.Input input)
        {
            if (!byFrame.TryGetValue(frameNs, out var robots)) byFrame.Add(frameNs, robots = []);
            if (!robots.TryGetValue(id, out var inputs)) robots.Add(id, inputs = []);
            RobotCommandHistory.AppendBounded(inputs, input);
        }

        internal void RestoreAfter(long frameNs, RobotTrackingSession session)
        {
            if (!byFrame.TryGetValue(frameNs, out var robots)) return;
            foreach (var (id, inputs) in robots) session.RestoreInputs(id, inputs);
        }

        internal void ForgetThrough(long cutoffNs)
        {
            foreach (var key in byFrame.Keys.Where(key => key <= cutoffNs).ToArray()) byFrame.Remove(key);
        }
    }
}
