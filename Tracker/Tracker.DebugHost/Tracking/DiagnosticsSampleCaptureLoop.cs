using Tracker.DebugHost.Vision;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// 画面の表示有無にかかわらず、録画中の診断標本を採取する処理です。
/// </summary>
public sealed class DiagnosticsSampleCaptureLoop
{
    private readonly VisionPacketCaptureRuntimeControl captureControl;
    private readonly VisionLiveDisplaySnapshotProvider snapshotProvider;
    private readonly Tracker.DebugHost.Capture.ISampleCaptureInput writer;

    /// <summary>
    /// capture toggle、read-side snapshot provider、sample writer を接続する。
    /// </summary>
    public DiagnosticsSampleCaptureLoop(
        VisionPacketCaptureRuntimeControl captureControl,
        VisionLiveDisplaySnapshotProvider snapshotProvider,
        Tracker.DebugHost.Capture.ISampleCaptureInput writer)
    {
        this.captureControl = captureControl;
        this.snapshotProvider = snapshotProvider;
        this.writer = writer;
    }

    /// <summary>
    /// 録画中は標本を一つ渡し、停止中は記録先へ停止状態を通知します。
    /// </summary>
    public void CaptureOnce()
    {
        if (!captureControl.Enabled)
        {
            writer.CaptureOff();
            return;
        }

        writer.CaptureSample(snapshotProvider.CaptureRenderTickSnapshot());
    }
}
