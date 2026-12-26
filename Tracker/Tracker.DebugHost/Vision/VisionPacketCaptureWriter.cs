using System.Net;

namespace Tracker.DebugHost.Vision;

/// <summary>旧形式の生Vision記録先。正常・復号失敗の受信データを保存します。</summary>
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

    /// <summary>現在の受信世代に属する生Visionを旧形式の記録先へ渡します。</summary>
    /// <param name="payload">受信したUDPデータグラム。</param>
    /// <param name="remoteEndpoint">送信元のアドレスとポート。</param>
    /// <param name="receivedAt">パケットを受信した時刻。</param>
    /// <param name="changed">受信世代の終了を通知するトークン。</param>
    void Tracker.DebugHost.Capture.IVisionCaptureInput.Capture(ReadOnlySpan<byte> payload, EndPoint remoteEndpoint, DateTimeOffset receivedAt, CancellationToken changed)
    {
        if (!changed.IsCancellationRequested) Capture(payload, remoteEndpoint, receivedAt);
    }

    public void Capture(ReadOnlySpan<byte> payload, EndPoint remoteEndpoint, DateTimeOffset receivedAt)
    {
        if (!session.Enabled)
        {
            Stop();
            return;
        }

        if (writeFailed)
        {
            return;
        }

        lock (gate)
        {
            try
            {
                EnsureWriter(receivedAt);
                VisionPacketCaptureFile.WriteRecord(writer!, receivedAt, remoteEndpoint, payload);
                if (session.FlushEachPacket)
                {
                    writer!.Flush();
                }
            }
            catch (Exception ex)
            {
                writeFailed = true;
                logger.LogWarning(ex, "Failed to write SSL-Vision packet capture {CapturePath}", capturePath);
            }
        }
    }

    public void Dispose()
    {
        Stop();
    }

    public void Stop()
    {
        lock (gate)
        {
            writer?.Dispose();
            writer = null;
            capturePath = null;
            writeFailed = false;
            session.Stop();
        }
    }

    private void EnsureWriter(DateTimeOffset receivedAt)
    {
        if (writer is not null)
        {
            return;
        }

        var sessionState = session.EnsureStarted(receivedAt)
            ?? throw new InvalidOperationException("SSL-Vision packet capture session is disabled.");
        capturePath = sessionState.PacketPath;
        writer = VisionPacketCaptureFile.CreateWriter(capturePath);
        logger.LogInformation(
            "Writing SSL-Vision packet capture to {CapturePath} with metadata {MetadataPath}",
            capturePath,
            sessionState.MetadataPath);
    }

}
