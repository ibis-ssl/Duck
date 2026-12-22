using System.Text.Json;
using Tracker.Core;
using Tracker.DebugHost.Vision;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// tracker render snapshot を capture session の sidecar JSONL gzip file へ書き出す writer。
/// </summary>
public sealed class TrackerRenderSnapshotCaptureWriter : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object gate = new();
    private readonly VisionPacketCaptureSession session;
    private readonly ILogger<TrackerRenderSnapshotCaptureWriter> logger;
    private StreamWriter? writer;
    private string? capturePath;
    private bool writeFailed;

    /// <summary>
    /// capture session と logger を受け取り、必要になるまで file writer を遅延初期化する。
    /// </summary>
    public TrackerRenderSnapshotCaptureWriter(
        VisionPacketCaptureSession session,
        ILogger<TrackerRenderSnapshotCaptureWriter> logger)
    {
        this.session = session;
        this.logger = logger;
    }

    /// <summary>
    /// 現在書き込み中の render snapshot capture path。未開始または停止後は null。
    /// </summary>
    public string? CapturePath
    {
        get
        {
            lock (gate)
            {
                return capturePath;
            }
        }
    }

    /// <summary>
    /// 録画中の frame を render snapshot record として追記する。録画の終了は停止操作で行う。
    /// </summary>
    /// <param name="frame">描画に使う追跡結果のフレーム。</param>
    /// <param name="receivedAt">描画フレームを受け取った時刻。UTCに変換して記録します。</param>
    public void CaptureFrame(TrackerFrame frame, DateTimeOffset receivedAt)
    {
        if (session.RecordingEpoch is not long epoch)
            return;

        lock (gate)
        {
            if (writeFailed || session.RecordingEpoch != epoch)
                return;

            try
            {
                if (!TryEnsureWriter(receivedAt))
                    return;
                var record = new TrackerRenderSnapshotRecord(
                    SchemaVersion: 1,
                    ReceivedAt: receivedAt.ToUniversalTime(),
                    Frame: frame);
                writer!.WriteLine(JsonSerializer.Serialize(record, JsonOptions));
                if (session.FlushEachPacket)
                {
                    writer.Flush();
                }
            }
            catch (Exception ex)
            {
                writeFailed = true;
                session.RecordWriteFailure();
                logger.LogWarning(ex, "Failed to write tracker render snapshot capture {CapturePath}", capturePath);
            }
        }
    }

    /// <summary>
    /// writer を停止して保持中の file handle を解放する。
    /// </summary>
    public void Dispose()
    {
        Stop();
    }

    /// <summary>
    /// capture writer と session を停止し、次回 capture 時に新しい file を開始できる状態へ戻す。
    /// </summary>
    public void Stop() => Stop(closeSession: true);

    /// <summary>書き込みを終了し、この記録先のハンドルを閉じます。</summary>
    /// <param name="closeSession">この記録先と共に共通の録画セッションも停止する場合は真。</param>
    internal void Stop(bool closeSession)
    {
        lock (gate)
        {
            writer?.Dispose();
            writer = null;
            capturePath = null;
            writeFailed = false;
            if (closeSession)
                session.Stop();
        }
    }

    private bool TryEnsureWriter(DateTimeOffset receivedAt)
    {
        if (writer is not null)
            return true;

        var sessionState = session.EnsureStarted(receivedAt);
        if (sessionState is null)
            return false;
        capturePath = sessionState.RenderSnapshotPath;
        writer = VisionPacketCaptureFile.CreateWriter(capturePath);
        logger.LogInformation("Writing tracker render snapshots to {CapturePath}", capturePath);
        return true;
    }

}

/// <summary>
/// tracker render snapshot capture の 1 行分の JSON record。
/// </summary>
/// <param name="SchemaVersion">record schema version。</param>
/// <param name="ReceivedAt">tracked frame を受信した UTC 時刻。</param>
/// <param name="Frame">capture した tracker frame。</param>
public sealed record TrackerRenderSnapshotRecord(
    int SchemaVersion,
    DateTimeOffset ReceivedAt,
    TrackerFrame Frame);
