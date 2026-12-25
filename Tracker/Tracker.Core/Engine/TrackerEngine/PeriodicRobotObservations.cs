namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    private readonly List<BufferedDetection> periodicDetections = [];

    // ER-Force tracker.cpp::process: 受信時計で撮影時刻を復元する。
    // 公式の伝送遅延の既定値は 0。Vision 時計から借りるのは最初の時刻原点だけ。
    /// <summary>同じ受信時刻と復元式で周期ロボットと比較世界へ、各受理時計に従う観測を保存する。</summary>
    internal void ObservePeriodicRobots(SSL_WrapperPacket packet, long elapsedNs, TrackerEngineSettings settings)
    {
        if (!cameraUpdates || packet.Detection is not { } frame || frame.CameraId > int.MaxValue) return;
        var capture = frame.TCapture;
        var sent = frame.TSent;
        var hasCapture = double.IsFinite(capture) && capture > 0 && capture < long.MaxValue / 1e9;
        var hasSent = double.IsFinite(sent) && sent > 0 && sent < long.MaxValue / 1e9;
        if ((!hasCapture && !hasSent) || (hasCapture && hasSent && sent < capture)) return;
        var visionSeconds = hasSent ? sent : capture;
        robotClockOriginNs ??= ConvertSecondsToNanoseconds(visionSeconds) - elapsedNs;
        var processingNs = hasCapture && hasSent ? (long)((sent - capture) * 1e9) : 0;
        if (worldComparison is not null && IsBallWorldWrapperInitialized(packet))
            worldComparison.EnqueueReceived(frame, elapsedNs, ConvertSecondsToNanoseconds(visionSeconds), processingNs, settings.ObservationRegion);
        var sourceNs = checked(elapsedNs + robotClockOriginNs.Value - processingNs);
        if (sourceNs <= periodicCameraTimes.GetValueOrDefault(frame.CameraId)) return;
        periodicCameraTimes[frame.CameraId] = sourceNs;

        periodicRobots ??= robotSession.ForReceivedFrames();
        var input = new BufferedDetection(frame.FrameNumber, frame.CameraId, sourceNs, [],
            frame.RobotsYellow.Clone(), frame.RobotsBlue.Clone(), periodicRobots.NextArrival());
        periodicDetections.AddRange(ApplyObservationRegion([input], settings.ObservationRegion));
    }

    /// <summary>現在の周期時計まで通常周期ロボットと独立比較世界を進める。</summary>
    internal void AdvancePeriodicRobots(long elapsedNs, TrackerEngineSettings settings)
    {
        if (periodicRobots is not null)
        {
            var queryNs = checked(elapsedNs + robotClockOriginNs!.Value);
            periodicRobots.Expire(queryNs);
            foreach (var input in periodicDetections)
                periodicRobots.Update(null, settings, [input], input.EventTimestampNs, null);
            periodicDetections.Clear();
        }
        worldComparison?.AdvanceReceivedCycle(elapsedNs);
    }
}
