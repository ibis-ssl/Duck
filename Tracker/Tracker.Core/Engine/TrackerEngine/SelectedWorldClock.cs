namespace Tracker.Core;

/// <summary>選択世界の独立内部時計と、持続的な時計断絶の確認状態。</summary>
internal sealed class SelectedWorldClock
{
    private const long ThresholdNs = 100_000_000;
    private const long ConfirmationNs = 250_000_000;
    private long? pendingOrigin;
    private long pendingSince;
    private long pendingLast;
    private int pendingSamples;
    private readonly Dictionary<uint, (long Capture, long Sent)> pendingCameras = [];

    /// <summary>受理済みの内部時計原点（送信ns−受信経過ns）。</summary>
    internal long? OriginNs { get; private set; }

    /// <summary>プロセス最初の内部原点。公開時計用にリセット後も維持する。</summary>
    internal long? PublicOriginNs { get; private set; }

    /// <summary>直近検出の時計不採用理由。正常受理ではnull。</summary>
    internal string? RejectionReason { get; private set; }

    /// <summary>検出時刻を整数nsで検査し、時刻の受理と確定した断絶を区別する。</summary>
    internal bool TryObserve(SSL_DetectionFrame frame, long elapsed, out long sent, out long processing, out bool reset)
    {
        sent = processing = 0;
        reset = false;
        RejectionReason = "erforce-invalid-detection-clock";
        if (frame.CameraId > int.MaxValue || elapsed < 0 || !TryNs(frame.TCapture, out var capture)
            || !TryNs(frame.TSent, out sent) || frame.TSent < frame.TCapture || sent < capture) return false;
        processing = sent - capture;
        var origin = (Int128)sent - elapsed;
        if (origin < long.MinValue || origin > long.MaxValue) return false;
        var observed = (long)origin;
        if (OriginNs is not long current)
        {
            OriginNs = observed;
            PublicOriginNs ??= observed;
            RejectionReason = null;
            return true;
        }

        var diff = (Int128)observed - current;
        if (pendingOrigin is not null && (Int128)elapsed - pendingLast > ConfirmationNs) ClearPending();
        RejectionReason = "erforce-clock-discontinuity-pending";
        if (Int128.Abs(diff) < ThresholdNs)
        {
            ClearPending();
            if (!FitsSource(elapsed, current, processing))
            {
                RejectionReason = "erforce-restored-source-out-of-range";
                return false;
            }
            RejectionReason = null;
            return true;
        }

        if (pendingCameras.TryGetValue(frame.CameraId, out var seen) && (capture == seen.Capture && sent == seen.Sent)) return false;

        if (pendingOrigin is not long candidate || (((Int128)candidate - current) < 0) != (diff < 0)
            || Int128.Abs((Int128)observed - candidate) >= ThresholdNs
            || elapsed < pendingLast || (Int128)elapsed - pendingLast > ConfirmationNs)
        {
            ClearPending();
            pendingOrigin = observed;
            pendingSince = elapsed;
        }

        if (pendingCameras.TryGetValue(frame.CameraId, out var previous)
            && (capture <= previous.Capture || sent <= previous.Sent)) return false;
        pendingCameras[frame.CameraId] = (capture, sent);
        pendingLast = elapsed;
        pendingSamples++;
        if (pendingSamples < 3 || (Int128)elapsed - pendingSince < ConfirmationNs) return false;
        OriginNs = observed;
        ClearPending();
        reset = true;
        RejectionReason = null;
        return true;
    }

    /// <summary>断絶確認の候補を消去する。</summary>
    private void ClearPending()
    {
        pendingOrigin = null;
        pendingSamples = 0;
        pendingCameras.Clear();
    }

    /// <summary>内側原点を新しい有効検出で決め直せる状態にする。</summary>
    internal void Reset()
    {
        OriginNs = null;
        ClearPending();
    }

    /// <summary>正の有限Vision秒値をlongのnsへ変換する。</summary>
    private static bool TryNs(double seconds, out long ns)
    {
        ns = 0;
        if (!(seconds > 0) || !double.IsFinite(seconds)) return false;
        var rounded = Math.Round(seconds * 1e9, MidpointRounding.AwayFromZero);
        if (!(rounded >= 1) || rounded >= (double)long.MaxValue) return false;
        ns = (long)rounded;
        return true;
    }

    /// <summary>内部復元時刻が整数ns範囲に収まるか確認する。</summary>
    private static bool FitsSource(long elapsed, long origin, long processing) =>
        (Int128)elapsed + origin >= long.MinValue && (Int128)elapsed + origin <= long.MaxValue
        && (Int128)elapsed + origin - processing > 0 && (Int128)elapsed + origin - processing <= long.MaxValue;
}
