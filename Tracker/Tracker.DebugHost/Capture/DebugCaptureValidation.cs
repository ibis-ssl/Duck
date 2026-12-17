using System.Text.Json;
using Fizzy.McapSharp;

namespace Tracker.DebugHost.Capture;

/// <summary>一時ファイルを閉じた後、保存時点の契約に照らして完成名への変更可否を判定します。</summary>
internal static class DebugCaptureValidation
{
    internal static void Check(string file, string id, IReadOnlyDictionary<string, int> expected, JsonElement expectedSettings)
    {
        var reader = new McapReaderFactory(file);
        _ = reader.Validate(); // 全体走査。データ部と要約部双方の CRC を含む。
        var kinds = DebugCaptureArchive.DataKinds;
        var declared = reader.ReadChannels().Select(c => c.Topic).Order(StringComparer.Ordinal).ToArray();
        Require(declared.SequenceEqual(kinds.Prepend("manifest").Select(k => DebugCaptureArchive.Prefix + k).Order(StringComparer.Ordinal)));
        var counts = kinds.ToDictionary(name => name, _ => 0);
        int next = 0;
        var samples = new Dictionary<int, (int Index, DateTimeOffset Time)>();
        var rendered = new HashSet<int>();
        var trackers = new Dictionary<int, (string Key, DateTimeOffset Time)>();
        var start = default(DateTimeOffset);
        bool complete = false;
        foreach (var message in reader.ReadMessages(new McapMessageFilter()))
        {
            using var json = JsonDocument.Parse(message.Data);
            var row = json.RootElement;
            var kind = message.Channel.Topic[DebugCaptureArchive.Prefix.Length..];
            var data = row.GetProperty("data");
            int n = next++;
            var utc = row.GetProperty("utc").GetDateTimeOffset();
            Require(!complete && row.GetProperty("recordingId").GetString() == id &&
                row.GetProperty("sequence").GetInt32() == n && utc.Offset == TimeSpan.Zero);
            if (n == 0) Require(kind == "manifest");
            if (n == 1) Require(kind == "settings");
            if (kind == "manifest")
            {
                Require(data.GetProperty("schemaVersion").GetInt32() == 1);
                if (n == 0)
                {
                    Require(data.GetProperty("phase").GetString() == "start");
                    start = data.GetProperty("startedAt").GetDateTimeOffset();
                }
                else
                {
                    Require(n >= 2 && data.GetProperty("phase").GetString() == "complete" &&
                        data.GetProperty("result").GetString() == "complete" &&
                        data.GetProperty("startedAt").GetDateTimeOffset() == start &&
                        data.GetProperty("stoppedAt").GetDateTimeOffset() >= start);
                    foreach (var k in kinds)
                        Require(data.GetProperty("counts").GetProperty(k).GetInt32() == counts[k] &&
                            expected[k] == counts[k] && data.GetProperty("skipped").GetProperty(k).GetInt32() == 0 &&
                            data.GetProperty("errors").GetProperty(k).GetInt32() == 0);
                    complete = true;
                }
            }
            else
            {
                counts[kind]++;
                if (kind == "settings")
                {
                    Require(n == 1 && JsonElement.DeepEquals(data, expectedSettings));
                    CheckSettings(data);
                }
                if (kind == "sample")
                {
                    int index = data.GetProperty("sampleIndex").GetInt32();
                    Require(index == counts["sample"] - 1 && data.GetProperty("sampleReceivedAt").GetDateTimeOffset() == utc);
                    samples.Add(n, (index, utc));
                }
                if (kind == "tracker")
                {
                    string Read(string key) => data.GetProperty(key).GetString() ?? string.Empty;
                    var key = DebugCaptureArchive.Key(Read("sourceRole"), Read("sourceUuid"), Read("sourceLabel"), Read("sourceName"), Read("remoteEndpoint"));
                    Require(data.GetProperty("receivedAt").GetDateTimeOffset() == utc);
                    trackers.Add(n, (key, utc));
                }
                if (kind is "render" or "alignment")
                {
                    int sample = data.GetProperty("sampleSequence").GetInt32();
                    Require(samples.TryGetValue(sample, out var target) && target.Index == data.GetProperty("sampleIndex").GetInt32() && target.Time == utc);
                    if (kind == "render") Require(rendered.Add(sample));
                    else
                    {
                        var reference = data.GetProperty("trackerSequence");
                        var rule = data.GetProperty("rule").GetString();
                        var delta = data.GetProperty("deltaTicks");
                        if (reference.ValueKind == JsonValueKind.Null)
                            Require(rule == "no-recorded-match" && delta.ValueKind == JsonValueKind.Null);
                        else
                            Require(rule == "exact-render-source-packet" && trackers.TryGetValue(reference.GetInt32(), out var packet) &&
                                data.GetProperty("sourceKey").GetString() == packet.Key && delta.GetInt64() == (utc - packet.Time).Ticks);
                    }
                }
            }
        }
        Require(complete && counts["settings"] == 1 && counts["sample"] == counts["render"]);
    }

    internal static void CheckSettings(JsonElement s)
    {
        var profile = s.GetProperty("appliedProfile").GetString();
        Require(!string.IsNullOrWhiteSpace(profile) && s.GetProperty("profiles").EnumerateObject()
            .Any(p => string.Equals(p.Name, profile, StringComparison.OrdinalIgnoreCase)));
        foreach (var name in new[]{"units", "runtimeOverrides", "engine", "effective", "visionReceive", "trackerReceive", "publish"})
            Require(s.GetProperty(name).ValueKind == JsonValueKind.Object);
        foreach (var name in new[]{"trackingEnabled", "visionReceiveEnabled", "trackerReceiveEnabled"}) _ = s.GetProperty(name).GetBoolean();
        foreach (var name in new[]{"visionReceive", "trackerReceive", "publish"})
            Require(s.GetProperty(name).GetProperty("port").GetInt32() is > 0 and <= 65535);
        var engine = s.GetProperty("engine");
        Require(engine.GetProperty("profileName").GetString() == profile &&
            engine.GetProperty("reorderWindowNs").GetInt64() >= 0 && engine.GetProperty("mergeWindowNs").GetInt64() >= 0 &&
            engine.GetProperty("geometryResetFieldLengthThresholdMm").GetInt32() >= 0 &&
            engine.GetProperty("geometryResetFieldWidthThresholdMm").GetInt32() >= 0);
        foreach (var name in new[]{"robotTracker","ballTracker","kickDetector"})
            Require(engine.GetProperty(name).ValueKind == JsonValueKind.Object);
        var region = s.GetProperty("observationRegion");
        if (region.ValueKind != JsonValueKind.Null)
        {
            double Bounds(string field) => region.GetProperty(field).GetDouble();
            Require(double.IsFinite(Bounds("minXMm")) && double.IsFinite(Bounds("maxXMm")) && Bounds("minXMm") < Bounds("maxXMm") &&
                double.IsFinite(Bounds("minYMm")) && double.IsFinite(Bounds("maxYMm")) && Bounds("minYMm") < Bounds("maxYMm"));
        }
        var effective = s.GetProperty("effective");
        foreach (var p in effective.EnumerateObject())
            Require(p.Name == "ballTrackLifetimeNs" && p.Value.ValueKind == JsonValueKind.Null ||
                p.Value.TryGetDouble(out double value) && double.IsFinite(value) && value >= 0);
        var interval = s.GetProperty("sampleIntervalMilliseconds").GetDouble();
        var distance = s.GetProperty("ballDistanceGateMeters").GetDouble();
        Require(double.IsFinite(interval) && interval > 0 && double.IsFinite(distance) && distance >= 0);
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("録画の設定、件数または参照が保存契約に一致しません。完成名には変更しません。");
    }
}
