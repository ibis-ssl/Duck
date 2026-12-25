using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Tracker.Core;

namespace Tracker.DebugHost.Capture;

/// <summary>描画した追跡フレームの元観測を、先に保存された同じ生 Vision がある場合に照合します。</summary>
internal sealed class DebugCaptureVisionEvidence
{
    /// <summary>旧録画の元観測を識別する情報。</summary>
    /// <param name="CameraId">観測したカメラ番号。</param>
    /// <param name="FrameNumber">観測フレーム番号。</param>
    /// <param name="EventTimeNs">観測イベント時刻（ナノ秒）。</param>
    private readonly record struct DetectionKey(uint CameraId, uint FrameNumber, long EventTimeNs);
    /// <summary>入力の内容と受信時刻を照合する情報。</summary>
    /// <param name="Fingerprint">既知の検出情報のハッシュ。</param>
    /// <param name="ReceivedAtMs">受信時刻（Unix時刻のミリ秒）。</param>
    private readonly record struct Receipt(string Fingerprint, long ReceivedAtMs);

    private static readonly JsonSerializerOptions ObservationJson = new(DebugCaptureArchive.Json)
        { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private readonly Dictionary<DetectionKey, Receipt> first = [];
    private readonly Dictionary<DetectionKey, List<Receipt>> alternatives = [];

    /// <summary>復号できる検出情報を蓄積し、後で元観測と照合できるようにします。</summary>
    /// <param name="data">受信時のデータグラムを含む記録行。</param>
    /// <param name="receivedAt">記録された受信時刻。</param>
    /// <exception cref="InvalidDataException">データグラムが欠落しているか、バイト列に戻せません。</exception>
    internal void Observe(JsonElement data, DateTimeOffset receivedAt)
    {
        if (!data.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.String ||
            !payload.TryGetBytesFromBase64(out var bytes))
            throw new InvalidDataException("録画中の生 Vision パケット本体がありません、または不正です。");

        SSL_DetectionFrame? detection;
        try { detection = SSL_WrapperPacket.Parser.ParseFrom(bytes).Detection; }
        catch (InvalidProtocolBufferException) { return; } // B2 は復号できなかった受信も生データに保存する。
        if (detection is null) return;

        // 録画版 1 の追跡と同じ基準時刻。カメラごとに番号が独立し、再起動などで同じ番号を使うことがある。
        double seconds = detection.TCapture > 0 ? detection.TCapture : detection.TSent;
        long timeNs = (long)Math.Round(seconds * 1_000_000_000d, MidpointRounding.AwayFromZero);
        var key = new DetectionKey(detection.CameraId, detection.FrameNumber, timeNs);
        var receipt = new Receipt(Fingerprint(detection.Balls, detection.RobotsYellow, detection.RobotsBlue),
            receivedAt.ToUnixTimeMilliseconds());
        if (first.TryAdd(key, receipt)) return;
        var previous = first[key];
        if (previous.Fingerprint == receipt.Fingerprint && previous.ReceivedAtMs <= receipt.ReceivedAtMs) return;
        if (!alternatives.TryGetValue(key, out var other))
            alternatives.Add(key, other = []);
        other.Add(receipt);
    }

    /// <summary>追跡フレームが使った元観測を、処理時刻以前に記録された同じ観測と照合します。</summary>
    /// <param name="frame">描画記録から復元した追跡フレーム。</param>
    /// <exception cref="InvalidDataException">比較可能な記録があり、どの入力とも一致しません。</exception>
    internal void Check(TrackerFrame frame)
    {
        // 確定時刻はミリ秒精度。後着は元入力でなく、同じミリ秒だけでは前後を断定できない。
        var processedAtMs = frame.ProcessedAtNs > 0 ? frame.ProcessedAtNs / 1_000_000L : long.MaxValue;
        foreach (var source in frame.SourceDetections)
        {
            var key = new DetectionKey(source.CameraId, source.SourceFrameNumber, source.EventTimestampNs);
            if (!first.TryGetValue(key, out var recorded)) continue;
            var fingerprint = Fingerprint(source.Balls, source.RobotsYellow, source.RobotsBlue);
            // 処理時点までに受信した同一内容だけを元観測として認める。
            bool Matches(Receipt r) => r.ReceivedAtMs <= processedAtMs && r.Fingerprint == fingerprint;
            var hasEarlier = recorded.ReceivedAtMs < processedAtMs;
            if (Matches(recorded)) continue;
            if (alternatives.TryGetValue(key, out var other))
            {
                if (other.Any(Matches)) continue;
                hasEarlier |= other.Any(r => r.ReceivedAtMs < processedAtMs);
            }

            // 収録開始前に使った観測など、時刻から照合できる入力がなければ記録した元観測を保つ。
            if (hasEarlier) throw new InvalidDataException("生 Vision パケットと、追跡フレームの元観測が一致しません。");
        }
    }

    // 生パケット固有の未知フィールドは追跡フレームの JSON に載らないため、保存が契約する既知の値・存在フラグだけを照合する。
    /// <summary>検出対象の既知の値と設定有無から照合用のハッシュを作ります。</summary>
    /// <param name="balls">検出したボール。</param>
    /// <param name="robotsYellow">検出した黄チームのロボット。</param>
    /// <param name="robotsBlue">検出した青チームのロボット。</param>
    /// <returns>検出情報のハッシュの16進表記。</returns>
    private static string Fingerprint(IEnumerable<SSL_DetectionBall> balls, IEnumerable<SSL_DetectionRobot> robotsYellow,
        IEnumerable<SSL_DetectionRobot> robotsBlue) => Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { balls, robotsYellow, robotsBlue }, ObservationJson)));
}
