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
    internal IReadOnlyList<Sample> Samples { get; private init; } = [];
    internal double BallGate => Settings.GetProperty("ballDistanceGateMeters").GetDouble();

    internal sealed class Sample(DiagnosticsSampleRecord observation)
    {
        internal DiagnosticsSampleRecord Observation { get; } = observation;
        internal SSL_GeometryData? Geometry { get; set; }
        internal TrackerFrame? Frame { get; set; }
        internal List<Source> Sources { get; } = [];
    }

    internal sealed record Packet(TrackerPacketSnapshotSemanticSummary Summary, TrackedFrame? Frame);
    internal sealed record Source(string Key, string Label, int? Sequence, long? DeltaTicks, Packet? Packet);

    internal static DebugCaptureReplay Read(McapReaderFactory reader)
    {
        var samples = new List<Sample>();
        var capture = new DebugCaptureReplay { Samples = samples };
        var packets = new Dictionary<int, Packet>();
        DebugCaptureValidation.Visit(reader, (kind, sequence, data) =>
        {
            switch (kind)
            {
                case "settings":
                    capture.Settings = data.Clone();
                    break;
                case "tracker":
                    var snapshot = data.Deserialize<TrackerPacketSnapshotRecord>(DebugCaptureArchive.Json)!;
                    if (snapshot.SchemaVersion != 1 || !HasCoordinates(snapshot.SemanticSummary))
                        throw new InvalidDataException("比較元の追跡記録が不正です。");
                    var packet = TrackerWrapperPacket.Parser.ParseFrom(Convert.FromBase64String(snapshot.PayloadBase64));
                    packets.Add(sequence, new Packet(snapshot.SemanticSummary!, packet.TrackedFrame));
                    break;
                case "sample":
                    var obs = data.Deserialize<DiagnosticsSampleRecord>(DebugCaptureArchive.Json)!;
                    if (obs.SchemaVersion != 1 || obs.SampleKind != DiagnosticsSampleRecord.DiagnosticsSampleKind ||
                        !HasCoordinates(obs.RawSemanticSummary) || (obs.TrackedSemanticSummary is not null && !HasCoordinates(obs.TrackedSemanticSummary)) ||
                        obs.WorldFrameCommitted != (obs.TrackedSemanticSummary is not null))
                        throw new InvalidDataException("未対応の診断標本です。");
                    samples.Add(new Sample(obs));
                    break;
                case "render":
                    var sample = samples[data.GetProperty("sampleIndex").GetInt32()];
                    var savedGeometry = data.GetProperty("geometry");
                    sample.Geometry = savedGeometry.Deserialize<SSL_GeometryData>(GeometryJson);
                    if (sample.Geometry is not null) RestorePresence(sample.Geometry, savedGeometry);
                    sample.Frame = data.GetProperty("frame").Deserialize<TrackerFrame>(DebugCaptureArchive.Json);
                    if (sample.Observation.WorldFrameCommitted != (sample.Frame is not null) ||
                        (sample.Frame is { } frame && (frame.Balls is null || frame.Robots is null ||
                            frame.Balls.Any(b => b is null) || frame.Robots.Any(r => r is null))) ||
                        sample.Observation.RenderTickId != data.GetProperty("renderTickId").GetInt64() ||
                        sample.Observation.RenderFrameNumber != sample.Frame?.FrameNumber)
                        throw new InvalidDataException("診断標本と描画フレームが一致しません。");
                    break;
                case "alignment":
                    var reference = data.GetProperty("trackerSequence").Deserialize<int?>();
                    samples[data.GetProperty("sampleIndex").GetInt32()].Sources.Add(new Source(
                        data.GetProperty("sourceKey").GetString()!, data.GetProperty("sourceLabel").GetString()!,
                        reference, data.GetProperty("deltaTicks").Deserialize<long?>(),
                        reference is int n ? packets[n] : null));
                    break;
            }
        });
        return capture;
    }

    private static bool HasCoordinates(TrackerPacketSnapshotSemanticSummary? s) =>
        s is { Balls: not null, Robots: not null } && s.Balls.Count == s.BallCount && s.Robots.Count == s.RobotCount &&
        s.Balls.All(b => b is not null && double.IsFinite(b.XMm) && double.IsFinite(b.YMm)) &&
        s.Robots.All(r => r is not null && double.IsFinite(r.XMm) && double.IsFinite(r.YMm));

    // 記録側は protobuf の値と HasX を併記する。値だけをセットすると「未設定」が「明示的な 0」に変わる。
    private static void RestorePresence(IMessage message, JsonElement saved)
    {
        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            if (field.HasPresence && saved.TryGetProperty("has" + field.PropertyName, out var present) && !present.GetBoolean())
            {
                field.Accessor.Clear(message);
                continue;
            }
            if (field.FieldType != FieldType.Message || !saved.TryGetProperty(field.JsonName, out var child)) continue;
            var value = field.Accessor.GetValue(message);
            if (value is IMessage nested) RestorePresence(nested, child);
            else if (value is IList items)
                for (int i = 0; i < items.Count; i++) RestorePresence((IMessage)items[i]!, child[i]);
        }
    }
}
