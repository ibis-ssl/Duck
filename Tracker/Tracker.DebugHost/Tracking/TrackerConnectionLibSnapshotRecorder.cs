using TrackerConnectionLib;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// 外部トラッカーから届いたパケットの更新を録画の記録先へ渡します。
/// </summary>
public sealed class TrackerConnectionLibSnapshotRecorder : IDisposable
{
    private readonly MultiTrackerManager<TrackerPacketAdapter> manager;
    private readonly Tracker.DebugHost.Capture.ITrackerCaptureInput writer;

    /// <summary>
    /// live tracker manager と snapshot writer を接続し、以後の tracker 更新を保存対象にする。
    /// </summary>
    /// <param name="manager">追跡パケットの更新通知を購読する先。</param>
    /// <param name="writer">パケットと送信元の情報を渡す記録先。</param>
    public TrackerConnectionLibSnapshotRecorder(
        MultiTrackerManager<TrackerPacketAdapter> manager,
        Tracker.DebugHost.Capture.ITrackerCaptureInput writer)
    {
        this.manager = manager;
        this.writer = writer;
        this.manager.TrackerUpdated += CaptureTrackerUpdate;
    }

    /// <summary>
    /// manager からの購読を解除する。
    /// </summary>
    public void Dispose()
    {
        manager.TrackerUpdated -= CaptureTrackerUpdate;
    }

    private void CaptureTrackerUpdate(TrackerState<TrackerPacketAdapter> state)
    {
        if (state.LastPacket is null)
        {
            return;
        }

        writer.CapturePacket(
            state.LastPacket.Packet,
            state.ReceivedAt ?? DateTimeOffset.UtcNow,
            state.RemoteEndpoint?.ToString(),
            state.SourceRole,
            state.SourceLabel);
    }
}
