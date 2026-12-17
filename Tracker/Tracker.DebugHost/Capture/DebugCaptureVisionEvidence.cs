using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Tracker.Core;

namespace Tracker.DebugHost.Capture;

/// <summary>描画した追跡フレームの元観測を、先に保存された同じ生 Vision がある場合に照合します。</summary>
internal sealed class DebugCaptureVisionEvidence
{
    private readonly record struct DetectionKey(uint CameraId, uint FrameNumber, long EventTimeNs);

    private static readonly JsonSerializerOptions ObservationJson = new(DebugCaptureArchive.Json)
        { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private readonly Dictionary<DetectionKey, string> first = [];
    private readonly HashSet<(DetectionKey Key, string Fingerprint)> alternatives = [];

    internal void Observe(JsonElement data)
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
        var fingerprint = Fingerprint(detection.Balls, detection.RobotsYellow, detection.RobotsBlue);
        if (!first.TryAdd(key, fingerprint) && first[key] != fingerprint)
            alternatives.Add((key, fingerprint));
    }

    internal void Check(IReadOnlyList<TrackerSourceDetectionFrame> sources)
    {
        foreach (var source in sources)
        {
            var key = new DetectionKey(source.CameraId, source.SourceFrameNumber, source.EventTimestampNs);
            // 収録開始前に使った観測は、描画フレームだけに残る。別のパケットで補わない。
            if (!first.TryGetValue(key, out var recorded)) continue;
            var fingerprint = Fingerprint(source.Balls, source.RobotsYellow, source.RobotsBlue);
            if (fingerprint != recorded && !alternatives.Contains((key, fingerprint)))
                throw new InvalidDataException("生 Vision パケットと、追跡フレームの元観測が一致しません。");
        }
    }

    // 生パケット固有の未知フィールドは追跡フレームの JSON に載らないため、保存が契約する既知の値・存在フラグだけを照合する。
    private static string Fingerprint(IEnumerable<SSL_DetectionBall> balls, IEnumerable<SSL_DetectionRobot> robotsYellow,
        IEnumerable<SSL_DetectionRobot> robotsBlue) => Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { balls, robotsYellow, robotsBlue }, ObservationJson)));
}
