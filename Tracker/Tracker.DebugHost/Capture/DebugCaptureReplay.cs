using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fizzy.McapSharp;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Tracker.Core;
using Tracker.DebugHost.Tracking;

namespace Tracker.DebugHost.Capture;

/// <summary>検査に通った一つの録画。設定と座標は再生専用であり、稼働中のトラッカーに書き戻しません。</summary>
public sealed class DebugCaptureReplay
{
    private static readonly JsonSerializerOptions GeometryJson = new(DebugCaptureArchive.Json)
        { PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate };
    internal JsonElement Settings { get; private set; }
    private readonly List<Sample> samples = [];
    internal IReadOnlyList<Sample> Samples => samples;
    internal double BallGate => Settings.GetProperty("ballDistanceGateMeters").GetDouble();

    internal sealed class Sample(DiagnosticsSampleRecord observation)
    {
        internal DiagnosticsSampleRecord Observation { get; } = observation;
        internal SSL_GeometryData? Geometry { get; set; }
        internal TrackerFrame? Frame { get; set; }
        internal List<Source> Sources { get; } = [];
    }

    internal sealed record Packet(TrackerPacketSnapshotSemanticSummary Summary, TrackedFrame? Frame);
    internal sealed record Source(string Key, string DisplayName, int? Sequence, long? DeltaTicks, Packet? Packet)
    {
        internal string SelectionKey => Uri.EscapeDataString(Key);
    }

    internal static DebugCaptureReplay Read(McapReaderFactory reader)
    {
        var capture = new DebugCaptureReplay();
        DebugCaptureValidation.Visit(reader, CreateVisitor(capture));
        return capture;
    }

    internal static Action<string, int, DateTimeOffset, JsonElement> CreateValidator() => CreateVisitor(null);

    private static Action<string, int, DateTimeOffset, JsonElement> CreateVisitor(DebugCaptureReplay? capture)
    {
        var awaitingRender = new Dictionary<int, DiagnosticsSampleRecord>();
        var packets = new Dictionary<int, Packet>();
        var vision = new DebugCaptureVisionEvidence();
        return (kind, sequence, utc, data) =>
        {
            switch (kind)
            {
                case "settings":
                    if (capture is not null) capture.Settings = data.Clone();
                    break;
                case "vision":
                    vision.Observe(data, utc);
                    break;
                case "tracker":
                    var snapshot = DebugCaptureValidation.ReadExact<TrackerPacketSnapshotRecord>(data);
                    if (snapshot.SchemaVersion != 1 || !HasCoordinates(snapshot.SemanticSummary))
                        throw new InvalidDataException("比較元の追跡記録が不正です。");
                    var packet = TrackerWrapperPacket.Parser.ParseFrom(Convert.FromBase64String(snapshot.PayloadBase64));
                    var fromPacket = TrackerPacketSnapshotSemanticSummary.FromPacket(packet, snapshot.SourceRole, snapshot.SourceLabel);
                    if (snapshot.SourceName != fromPacket.SourceName || snapshot.SourceUuid != fromPacket.SourceUuid ||
                        snapshot.TrackedFrameNumber != fromPacket.TrackedFrameNumber || snapshot.TrackedFrameTimestampNs != fromPacket.TrackedFrameTimestampNs ||
                        !JsonElement.DeepEquals(data.GetProperty("semanticSummary"), JsonSerializer.SerializeToElement(fromPacket, DebugCaptureArchive.Json)))
                        throw new InvalidDataException("外部追跡の生パケットと保存された座標・送信元が一致しません。");
                    if (capture is not null) packets.Add(sequence, new Packet(fromPacket, packet.TrackedFrame));
                    break;
                case "sample":
                    var obs = DebugCaptureValidation.ReadExact<DiagnosticsSampleRecord>(data);
                    if (obs.SchemaVersion != 1 || obs.SampleKind != DiagnosticsSampleRecord.DiagnosticsSampleKind ||
                        !HasCoordinates(obs.RawSemanticSummary) || (obs.TrackedSemanticSummary is not null && !HasCoordinates(obs.TrackedSemanticSummary)) ||
                        obs.WorldFrameCommitted != (obs.TrackedSemanticSummary is not null))
                        throw new InvalidDataException("未対応の診断標本です。");
                    if (capture is null) awaitingRender.Add(obs.SampleIndex, obs);
                    else capture.samples.Add(new Sample(obs));
                    break;
                case "render":
                    var index = data.GetProperty("sampleIndex").GetInt32();
                    var sample = capture?.samples[index];
                    var observation = sample?.Observation ?? awaitingRender[index];
                    if (sample is null) awaitingRender.Remove(index);
                    var savedGeometry = data.GetProperty("geometry");
                    var geometry = savedGeometry.Deserialize<SSL_GeometryData>(GeometryJson);
                    if (geometry is not null)
                    {
                        RestorePresence(geometry, savedGeometry, allowMissingRequired: true);
                        if (!JsonElement.DeepEquals(savedGeometry, JsonSerializer.SerializeToElement(geometry, DebugCaptureArchive.Json)))
                            throw new InvalidDataException("録画したフィールド形状の項目が欠落または矛盾しています。");
                    }
                    var savedFrame = data.GetProperty("frame");
                    var frame = savedFrame.ValueKind == JsonValueKind.Null ? null :
                        DebugCaptureValidation.ReadExact<TrackerFrame>(savedFrame, RestoreFramePresence);
                    if (observation.WorldFrameCommitted != (frame is not null) ||
                        (frame is not null && (frame.Balls is null || frame.Robots is null ||
                            frame.Balls.Any(b => b is null) || frame.Robots.Any(r => r is null))) ||
                        observation.RenderTickId != data.GetProperty("renderTickId").GetInt64() ||
                        observation.RenderFrameNumber != frame?.FrameNumber)
                        throw new InvalidDataException("診断標本と描画フレームが一致しません。");
                    if (frame is not null)
                    {
                        if (!JsonElement.DeepEquals(
                            JsonSerializer.SerializeToElement(observation.TrackedSemanticSummary, DebugCaptureArchive.Json),
                            JsonSerializer.SerializeToElement(DiagnosticsSampleRecord.CreateTrackedSemanticSummary(frame), DebugCaptureArchive.Json)))
                            throw new InvalidDataException("自前の追跡標本の座標と、描画フレームが一致しません。");
                        vision.Check(frame);
                    }

                    if (sample is not null)
                    {
                        sample.Geometry = geometry;
                        sample.Frame = frame;
                    }
                    break;
                case "alignment":
                    var reference = data.GetProperty("trackerSequence").Deserialize<int?>();
                    var key = data.GetProperty("sourceKey").GetString()!;
                    var parts = key.Split(TrackerSourceIdentity.KeySeparator);
                    if (parts.Length != 4 || parts[0] != data.GetProperty("sourceRole").GetString() || parts[1] != data.GetProperty("sourceLabel").GetString())
                        throw new InvalidDataException("外部の表示元と対応表の識別子が一致しません。");
                    if (capture is not null)
                    {
                        var displayName = $"{parts[1]}（{parts[0]} / UUID: {parts[2]} / 送信元: {parts[3]}）";
                        capture.samples[data.GetProperty("sampleIndex").GetInt32()].Sources.Add(new Source(
                            key, displayName,
                            reference, data.GetProperty("deltaTicks").Deserialize<long?>(),
                            reference is int n ? packets[n] : null));
                    }
                    break;
            }
        };
    }

    private static bool HasCoordinates(TrackerPacketSnapshotSemanticSummary? s) =>
        s is { Balls: not null, Robots: not null } && s.Balls.Count == s.BallCount && s.Robots.Count == s.RobotCount &&
        s.Balls.All(b => b is not null && double.IsFinite(b.XMm) && double.IsFinite(b.YMm)) &&
        s.Robots.All(r => r is not null && double.IsFinite(r.XMm) && double.IsFinite(r.YMm));

    private static void RestoreFramePresence(TrackerFrame frame, JsonElement saved) =>
        RestoreArray(frame.SourceDetections, saved.GetProperty("sourceDetections"), (source, detection) =>
        {
            static void RestoreDetection(IMessage value, JsonElement data) =>
                RestorePresence(value, data, allowMissingRequired: false);
            RestoreArray(source.Balls, detection.GetProperty("balls"), RestoreDetection);
            RestoreArray(source.RobotsYellow, detection.GetProperty("robotsYellow"), RestoreDetection);
            RestoreArray(source.RobotsBlue, detection.GetProperty("robotsBlue"), RestoreDetection);
        });

    private static void RestoreArray<T>(IReadOnlyList<T> values, JsonElement saved, Action<T, JsonElement> restore) where T : class
    {
        if (values is null || saved.ValueKind != JsonValueKind.Array || values.Count != saved.GetArrayLength())
            throw new InvalidDataException("録画の追跡フレームに不正な検出一覧があります。");
        for (int i = 0; i < values.Count; i++)
        {
            var value = values[i] ?? throw new InvalidDataException("録画の追跡フレームに空の検出があります。");
            restore(value, saved[i]);
        }
    }

    // 記録側は protobuf の値と HasX を併記する。値だけをセットすると「未設定」が「明示的な 0」に変わる。
    private static void RestorePresence(IMessage message, JsonElement saved, bool allowMissingRequired)
    {
        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            if (field.HasPresence && saved.TryGetProperty("has" + field.PropertyName, out var present) && !present.GetBoolean())
            {
                if (!allowMissingRequired && field.IsRequired)
                    throw new InvalidDataException($"録画の元観測に必須項目 {field.JsonName} がありません。");
                field.Accessor.Clear(message);
                continue;
            }
            if (field.FieldType != FieldType.Message || !saved.TryGetProperty(field.JsonName, out var child)) continue;
            var value = field.Accessor.GetValue(message);
            if (value is IMessage nested) RestorePresence(nested, child, allowMissingRequired);
            else if (value is IList items)
                for (int i = 0; i < items.Count; i++) RestorePresence((IMessage)items[i]!, child[i], allowMissingRequired);
        }
    }
}
