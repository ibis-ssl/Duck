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
    /// <param name="captureControl">採取時点で録画が有効かどうかを確認する先。</param>
    /// <param name="snapshotProvider">生観測と追跡結果を同じ表示時点で取得する先。</param>
    /// <param name="writer">採取処理または録画停止中の通知を受け取る記録先。</param>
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

        writer.CaptureSample(snapshotProvider.CaptureRenderTickSnapshot);
    }
}
