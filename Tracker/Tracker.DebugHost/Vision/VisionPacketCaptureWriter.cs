using System.Net;

namespace Tracker.DebugHost.Vision;

/// <summary>録画が有効な間に受信した視覚パケットを、セッションの記録先に追記します。</summary>
public sealed class VisionPacketCaptureWriter : IDisposable, Tracker.DebugHost.Capture.IVisionCaptureInput
{
    private readonly object gate = new();
    private readonly VisionPacketCaptureSession session;
    private readonly ILogger<VisionPacketCaptureWriter> logger;
    private StreamWriter? writer;
    private string? capturePath;
    private bool writeFailed;

    public VisionPacketCaptureWriter(
        VisionPacketCaptureSession session,
        ILogger<VisionPacketCaptureWriter> logger)
    {
        this.session = session;
        this.logger = logger;
    }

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

    /// <inheritdoc/>
    public void Capture(ReadOnlySpan<byte> payload, EndPoint remoteEndpoint, DateTimeOffset receivedAt, CancellationToken receiverChanged = default)
    {
        if (session.RecordingEpoch is not long epoch)
            return;

        lock (gate)
        {
            if (receiverChanged.IsCancellationRequested || writeFailed || session.RecordingEpoch != epoch)
                return;

            try
            {
                if (!TryEnsureWriter(receivedAt))
                    return;
                VisionPacketCaptureFile.WriteRecord(writer!, receivedAt, remoteEndpoint, payload);
                if (session.FlushEachPacket)
                {
                    writer!.Flush();
                }
            }
            catch (Exception ex)
            {
                writeFailed = true;
                session.RecordWriteFailure();
                logger.LogWarning(ex, "Failed to write SSL-Vision packet capture {CapturePath}", capturePath);
            }
        }
    }

    public void Dispose()
    {
        Stop();
    }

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
        capturePath = sessionState.PacketPath;
        writer = VisionPacketCaptureFile.CreateWriter(capturePath);
        logger.LogInformation(
            "Writing SSL-Vision packet capture to {CapturePath} with metadata {MetadataPath}",
            capturePath,
            sessionState.MetadataPath);
        return true;
    }

}
