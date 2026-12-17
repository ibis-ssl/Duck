using System.Text.Json;
using System.Text.Json.Serialization;
using Fizzy.McapSharp;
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
                    if (snapshot.SchemaVersion != 1 || snapshot.SemanticSummary is null)
                        throw new InvalidDataException("比較元の追跡記録が不正です。");
                    var packet = TrackerWrapperPacket.Parser.ParseFrom(Convert.FromBase64String(snapshot.PayloadBase64));
                    packets.Add(sequence, new Packet(snapshot.SemanticSummary, packet.TrackedFrame));
                    break;
                case "sample":
                    var obs = data.Deserialize<DiagnosticsSampleRecord>(DebugCaptureArchive.Json)!;
                    if (obs.SchemaVersion != 1 || obs.SampleKind != DiagnosticsSampleRecord.DiagnosticsSampleKind)
                        throw new InvalidDataException("未対応の診断標本です。");
                    samples.Add(new Sample(obs));
                    break;
                case "render":
                    var sample = samples[data.GetProperty("sampleIndex").GetInt32()];
                    sample.Geometry = data.GetProperty("geometry").Deserialize<SSL_GeometryData>(GeometryJson);
                    sample.Frame = data.GetProperty("frame").Deserialize<TrackerFrame>(DebugCaptureArchive.Json);
                    if (sample.Observation.RenderTickId != data.GetProperty("renderTickId").GetInt64() ||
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
}
