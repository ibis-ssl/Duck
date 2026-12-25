namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    // ER-Force tracker.cpp::process: 受信時計で撮影時刻を復元する。
    // 公式の伝送遅延の既定値は 0。Vision 時計から借りるのは最初の時刻原点だけ。
    internal void ObservePeriodicRobots(SSL_DetectionFrame frame, long elapsedNs, TrackerEngineSettings settings)
    {
        if (!cameraUpdates || frame.CameraId > int.MaxValue) return;
        var capture = frame.TCapture;
        var sent = frame.TSent;
        var hasCapture = double.IsFinite(capture) && capture > 0 && capture < long.MaxValue / 1e9;
        var hasSent = double.IsFinite(sent) && sent > 0 && sent < long.MaxValue / 1e9;
        if ((!hasCapture && !hasSent) || (hasCapture && hasSent && sent < capture)) return;
        robotClockOriginNs ??= ConvertSecondsToNanoseconds(hasSent ? sent : capture) - elapsedNs;
        var processingNs = hasCapture && hasSent ? (long)((sent - capture) * 1e9) : 0;
        var sourceNs = checked(elapsedNs + robotClockOriginNs.Value - processingNs);
        if (sourceNs <= periodicCameraTimes.GetValueOrDefault(frame.CameraId)) return;
        periodicCameraTimes[frame.CameraId] = sourceNs;

        periodicRobots ??= robotSession.ForReceivedFrames();
        var input = new BufferedDetection(frame.FrameNumber, frame.CameraId, sourceNs, [],
            frame.RobotsYellow, frame.RobotsBlue, periodicRobots.NextArrival());
        periodicRobots.Update(null, settings, ApplyObservationRegion([input], settings.ObservationRegion), sourceNs, null);
    }
}
