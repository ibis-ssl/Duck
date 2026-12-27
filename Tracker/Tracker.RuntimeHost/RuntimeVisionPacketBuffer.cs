using System.Threading.Channels;

namespace Tracker.RuntimeHost;

/// <summary>
/// Vision の未処理分を保持し、受信時に追跡処理を起こす。
/// </summary>
public sealed partial class RuntimeVisionPacketBuffer(TimeProvider? timeProvider = null, bool selectedWorld = false, int operationIntervalMilliseconds = 10)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    // 通知は未処理分があるという合図だけ。受信側で追跡を実行せず、連続した通知は一つにまとめる。
    private readonly Channel<bool> available = Channel.CreateBounded<bool>(1);
    private readonly Dictionary<uint, RuntimeVisionPacket> latestDetectionPacketsByCamera = [];
    private RuntimeVisionPacket? latestNonDetectionPacket;

    internal ValueTask<bool> WaitForPacketAsync(CancellationToken cancellationToken) =>
        available.Reader.ReadAsync(cancellationToken);

    /// <summary>
    /// 取り出し前に同じカメラから複数届いた場合は新しい撮影を保存する。撮影時刻が不明・同値の場合や、
    /// 後着側に固有の形状がある場合、先着側と別の形状が混在する場合は後着を優先する。
    /// </summary>
    public void StorePacket(SSL_WrapperPacket packet, DateTimeOffset receivedAt)
    {
        if (SelectedWorld) StoreSelectedPacket(packet, receivedAt, null, clock.GetTimestamp());
        else _ = StorePacket(packet, receivedAt, recordingPacket: null);
    }

    internal RuntimeVisionPacket? StorePacket(
        SSL_WrapperPacket packet,
        DateTimeOffset receivedAt,
        RuntimeMatchRecordingPacket? recordingPacket)
    {
        ArgumentNullException.ThrowIfNull(packet);

        lock (gate)
        {
            var runtimePacket = new RuntimeVisionPacket(packet.Clone(), receivedAt, recordingPacket)
            {
                MonotonicReceivedTimestamp = clock.GetTimestamp(),
            };
            RuntimeVisionPacket? replacedPacket;
            if (packet.Detection is not null)
            {
                latestDetectionPacketsByCamera.TryGetValue(packet.Detection.CameraId, out replacedPacket);
                // 戻り値は録画に非採用として残すパケット。先着を維持するときは今回届いた側を返す。
                if (replacedPacket is not null && ShouldKeepBuffered(replacedPacket.Packet, packet))
                {
                    return runtimePacket;
                }

                latestDetectionPacketsByCamera[packet.Detection.CameraId] = runtimePacket;
            }
            else
            {
                replacedPacket = latestNonDetectionPacket;
                latestNonDetectionPacket = runtimePacket;
            }

            available.Writer.TryWrite(true);
            return replacedPacket;
        }
    }

    private bool ShouldKeepBuffered(SSL_WrapperPacket buffered, SSL_WrapperPacket incoming)
    {
        var current = buffered.Detection.TCapture;
        var candidate = incoming.Detection.TCapture;
        // 後着側に固有の形状がある場合は、形状更新を失わないよう従来の後着優先を維持する。
        return double.IsFinite(current) && current > 0 &&
            double.IsFinite(candidate) && candidate > 0 &&
            candidate < current &&
            (incoming.Geometry is null || incoming.Geometry.Equals(buffered.Geometry)) &&
            (buffered.Geometry is null || !HasDifferentGeometry(buffered.Geometry));
    }

    private bool HasDifferentGeometry(SSL_GeometryData geometry)
    {
        // A → B → A の先着を残すと最終形状が B に変わる。形状単独・別カメラの両方を確認する。
        return (latestNonDetectionPacket?.Packet.Geometry is { } standalone && !geometry.Equals(standalone)) ||
            latestDetectionPacketsByCamera.Values.Any(pending =>
                pending.Packet.Geometry is { } other && !geometry.Equals(other));
    }

    /// <summary>
    /// 未処理の camera ごとの latest packet があれば取り出し、buffer を空にする。
    /// </summary>
    public bool TryTakeLatestBatch(out IReadOnlyList<RuntimeVisionPacket> packets)
    {
        lock (gate)
        {
            if (latestDetectionPacketsByCamera.Count == 0 &&
                latestNonDetectionPacket is null)
            {
                packets = [];
                return false;
            }

            packets = latestDetectionPacketsByCamera.Values
                .Concat(latestNonDetectionPacket is null ? [] : [latestNonDetectionPacket])
                .OrderBy(packet => packet.ReceivedAt)
                .ToArray();
            // 通知の受け取りからここまでに届いた分も今回一緒に取り出す。
            available.Reader.TryRead(out _);
            latestDetectionPacketsByCamera.Clear();
            latestNonDetectionPacket = null;
            return true;
        }
    }
}

/// <summary>
/// RuntimeHost operation loop へ渡す SSL-Vision packet と受信時刻。
/// </summary>
public sealed class RuntimeVisionPacket
{
    /// <summary>
    /// packet と受信時刻を保持する DTO を作成する。
    /// </summary>
    public RuntimeVisionPacket(SSL_WrapperPacket packet, DateTimeOffset receivedAt)
        : this(packet, receivedAt, recordingPacket: null)
    {
    }

    internal RuntimeVisionPacket(
        SSL_WrapperPacket packet,
        DateTimeOffset receivedAt,
        RuntimeMatchRecordingPacket? recordingPacket)
    {
        Packet = packet;
        ReceivedAt = receivedAt;
        RecordingPacket = recordingPacket;
    }

    /// <summary>
    /// 受信済み SSL-Vision packet。
    /// </summary>
    public SSL_WrapperPacket Packet { get; }

    /// <summary>
    /// RuntimeHost receiver が packet を受信した時刻。
    /// </summary>
    public DateTimeOffset ReceivedAt { get; }

    // UTC は録画用。周期予測には受信から取り出しまでの待ちを含む単調時計を使う。
    internal long? MonotonicReceivedTimestamp { get; init; }

    internal RuntimeMatchRecordingPacket? RecordingPacket { get; }
}
