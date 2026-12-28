using Tracker.Core;
using Tracker.Core.Balls;

namespace Tracker.RuntimeHost;

/// <summary>起動時の選択世界に限り受信順FIFOと世代境界を保持する。</summary>
public sealed partial class RuntimeVisionPacketBuffer
{
    private const int SelectedCapacity = 64;
    private readonly List<RuntimeVisionPacket> selectedPackets = [];
    private readonly List<string> resetReasons = [];
    private long receiveGeneration;
    private long discardedCount;
    private long pendingCapacityDiscards;
    private int peakDepth;
    private long maxWaitNs;

    /// <summary>選択FIFOを用いる起動設定。</summary>
    internal bool SelectedWorld => selectedWorld;

    /// <summary>起動時に固定した選択周期（ms）。</summary>
    internal int SelectedIntervalMilliseconds => operationIntervalMilliseconds;

    /// <summary>受信直後に採取する、調停と共通の単調時計。</summary>
    internal TimeProvider Clock => clock;

    /// <summary>選択世代（過負荷発生時に更新）。</summary>
    internal long ReceiveGeneration
    {
        get { lock (gate) return receiveGeneration; }
    }

    /// <summary>選択キューに原受信順で保存し、容量超過なら対象の全未処理入力を返す。</summary>
    internal IReadOnlyList<RuntimeVisionPacket> StoreSelectedPacket(SSL_WrapperPacket packet, DateTimeOffset receivedAt,
        RuntimeMatchRecordingPacket? recordingPacket, long receivedTimestamp)
    {
        ArgumentNullException.ThrowIfNull(packet);
        lock (gate)
        {
            var entry = new RuntimeVisionPacket(packet.Clone(), receivedAt, recordingPacket)
            {
                MonotonicReceivedTimestamp = receivedTimestamp
            };
            if (selectedPackets.Count >= SelectedCapacity)
            {
                var dropped = selectedPackets.Append(entry).ToArray();
                discardedCount += dropped.Length;
                pendingCapacityDiscards += dropped.Length;
                selectedPackets.Clear();
                receiveGeneration++;
                resetReasons.Add("erforce-queue-capacity-exceeded");
                available.Writer.TryWrite(true);
                return dropped;
            }
            selectedPackets.Add(entry);
            peakDepth = Math.Max(peakDepth, selectedPackets.Count);
            available.Writer.TryWrite(true);
            return [];
        }
    }

    /// <summary>未登録の検出が受信済みなら、通常周期に判断を任せて初期値操作で入力順を追い越さない。</summary>
    internal GroundRollingDecelerationApplication? TryBeforeQueuedDetection(Func<GroundRollingDecelerationApplication?> apply)
    {
        lock (gate)
            return selectedPackets.Exists(static packet => packet.Packet.Detection is not null) ? null : apply();
    }

    /// <summary>受信束を一度分離した直後の単調照会時刻と世代、破棄範囲を取得する。</summary>
    internal SelectedInputBatch TakeSelectedBatch()
    {
        lock (gate)
        {
            var packets = selectedPackets.ToArray();
            selectedPackets.Clear();
            var queryTimestamp = clock.GetTimestamp();
            if (packets.Length > 0) maxWaitNs = Math.Max(maxWaitNs, SelectedMonotonicClock.ElapsedNs(clock, packets[0].MonotonicReceivedTimestamp!.Value, queryTimestamp));
            var dropped = Array.Empty<RuntimeVisionPacket>();
            if (packets.Length > 0 && SelectedMonotonicClock.ElapsedNs(clock, packets[0].MonotonicReceivedTimestamp!.Value, queryTimestamp)
                > Math.Max(250L, 2L * operationIntervalMilliseconds) * 1_000_000)
            {
                dropped = packets;
                discardedCount += dropped.Length;
                packets = [];
                receiveGeneration++;
                resetReasons.Add("erforce-queue-age-exceeded");
            }
            var reasons = resetReasons.ToArray();
            resetReasons.Clear();
            var capacityDiscards = pendingCapacityDiscards;
            pendingCapacityDiscards = 0;
            available.Reader.TryRead(out _);
            return new(packets, dropped, reasons, receiveGeneration, queryTimestamp, capacityDiscards);
        }
    }

    /// <summary>入力登録開始の世代を確定する。</summary>
    internal bool TryBeginSelectedInput(long generation)
    {
        lock (gate) { if (generation == receiveGeneration) return true; discardedCount++; return false; }
    }

    /// <summary>次の束へ引き渡す容量超過の非採用件数。</summary>
    internal long PendingCapacityDiscards { get { lock (gate) return pendingCapacityDiscards; } }

    /// <summary>選択受信キューの測定値を一貫して取得する。</summary>
    internal SelectedQueueHealth GetSelectedQueueHealth()
    {
        lock (gate) return new(receiveGeneration, selectedPackets.Count, peakDepth, discardedCount, maxWaitNs);
    }

    /// <summary>受信世代と公開コミットの同期境界。</summary>
    internal T CommitSelected<T>(long generation, Func<bool, T> commit)
    {
        lock (gate) return commit(generation == receiveGeneration);
    }
}

/// <summary>一周期の分離済みFIFO、欠落入力、リセット理由と時計。</summary>
/// <param name="CapacityDiscards">この束に一度引き渡す容量超過非採用件数。受信の累計破棄に含まれる。</param>
internal sealed record SelectedInputBatch(RuntimeVisionPacket[] Packets, RuntimeVisionPacket[] Dropped,
    string[] ResetReasons, long Generation, long QueryTimestamp, long CapacityDiscards);

/// <summary>選択受信キューの世代・件数・破棄累計・最長待機ns。</summary>
/// <param name="ReceiveGeneration">過負荷切替後の受信世代。</param>
/// <param name="Depth">現在の待ち件数。</param>
/// <param name="PeakDepth">起動後の最大待ち件数。</param>
/// <param name="DiscardedCount">受信過負荷・待機超過の累計破棄件数。</param>
/// <param name="MaxWaitNs">最大の待機経過（ns）。</param>
public sealed record SelectedQueueHealth(long ReceiveGeneration, int Depth, int PeakDepth, long DiscardedCount, long MaxWaitNs);
