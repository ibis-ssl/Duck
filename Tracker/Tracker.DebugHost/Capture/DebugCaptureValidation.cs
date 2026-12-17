using System.Text.Json;
using Fizzy.McapSharp;
using Tracker.Core;
using Tracker.DebugHost.Tracking;

namespace Tracker.DebugHost.Capture;

/// <summary>一時ファイルを閉じた後、保存時点の契約に照らして完成名への変更可否を判定します。</summary>
internal static class DebugCaptureValidation
{
    internal static void Check(string file, string id, IReadOnlyDictionary<string, int> expected, JsonElement expectedSettings)
        => Visit(new McapReaderFactory(file), null, id, expected, expectedSettings);

    // 受け取った行は検査途中の仮データ。最後の確定記録を検証して戻るまでは画面に渡さない。
    internal static void Visit(McapReaderFactory reader, Action<string, int, JsonElement>? visit,
        string? id = null, IReadOnlyDictionary<string, int>? expected = null, JsonElement? expectedSettings = null)
    {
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
        var aligned = new HashSet<(int Sample, string Source)>();
        foreach (var message in reader.ReadMessages(new McapMessageFilter()))
        {
            using var json = JsonDocument.Parse(message.Data, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var row = json.RootElement;
            var kind = message.Channel.Topic[DebugCaptureArchive.Prefix.Length..];
            var data = row.GetProperty("data");
            int n = next++;
            var utc = row.GetProperty("utc").GetDateTimeOffset();
            var recordingId = row.GetProperty("recordingId").GetString();
            if (n == 0 && id is null) id = recordingId;
            Require(Guid.TryParseExact(id, "N", out _), "録画識別子が不正です。");
            Require(!complete && row.GetProperty("recordingId").GetString() == id &&
                row.GetProperty("sequence").GetInt32() == n && utc.Offset == TimeSpan.Zero);
            if (n == 0) Require(kind == "manifest");
            if (n == 1) Require(kind == "settings");
            if (kind == "manifest")
            {
                Require(data.GetProperty("schemaVersion").GetInt32() == 1, "未対応の録画形式です。");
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
                            (expected is null || expected[k] == counts[k]) && data.GetProperty("skipped").GetProperty(k).GetInt32() == 0 &&
                            data.GetProperty("errors").GetProperty(k).GetInt32() == 0, $"{k} の記録件数・省略数・失敗数が一致しません。");
                    complete = true;
                }
            }
            else
            {
                counts[kind]++;
                if (kind == "settings")
                {
                    Require(n == 1 && (expectedSettings is null || JsonElement.DeepEquals(data, expectedSettings.Value)), "設定記録が重複または変更されています。");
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
                        var key = data.GetProperty("sourceKey").GetString();
                        Require(!string.IsNullOrWhiteSpace(key) && aligned.Add((sample, key)), "同じ標本に比較元が重複しています。");
                        var reference = data.GetProperty("trackerSequence");
                        var rule = data.GetProperty("rule").GetString();
                        var delta = data.GetProperty("deltaTicks");
                        if (reference.ValueKind == JsonValueKind.Null)
                            Require(rule == "no-recorded-match" && delta.ValueKind == JsonValueKind.Null);
                        else
                            Require(rule == "exact-render-source-packet" && trackers.TryGetValue(reference.GetInt32(), out var packet) &&
                                key == packet.Key && delta.GetInt64() == (utc - packet.Time).Ticks, "比較元の記録番号・送信元・時刻差が一致しません。");
                    }
                }
            }
            visit?.Invoke(kind, n, data);
        }
        Require(complete && counts["settings"] == 1 && counts["sample"] == counts["render"], "確定記録・設定・描画標本が不足しています。");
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
        // version 1 は null も含めて全項目を書き出す。読取側の既定値による補完を認めない。
        CheckShape<TrackerEngineSettings>(engine);
        CheckShape<TrackerRuntimeOverrides>(s.GetProperty("runtimeOverrides"));
        foreach (var p in s.GetProperty("profiles").EnumerateObject()) CheckShape<TrackerProfileOptions>(p.Value);
        var effective = s.GetProperty("effective");
        CheckShape<TrackerEffectiveThresholds>(effective);
        CheckShape<TrackerPublisherOptions>(s.GetProperty("publish"));
        foreach (var p in effective.EnumerateObject())
            Require(p.Name == "ballTrackLifetimeNs" && p.Value.ValueKind == JsonValueKind.Null ||
                p.Value.TryGetDouble(out double value) && double.IsFinite(value) && value >= 0);
        var interval = s.GetProperty("sampleIntervalMilliseconds").GetDouble();
        var distance = s.GetProperty("ballDistanceGateMeters").GetDouble();
        Require(double.IsFinite(interval) && interval > 0 && double.IsFinite(distance) && distance >= 0);
    }

    private static void CheckShape<T>(JsonElement row)
    {
        var value = row.Deserialize<T>(DebugCaptureArchive.Json);
        Require(value is not null && JsonElement.DeepEquals(row, JsonSerializer.SerializeToElement(value, DebugCaptureArchive.Json)),
            $"録画の {typeof(T).Name} に欠落、未知の項目、または不正な値があります。");
    }

    private static void Require(bool condition, string reason = "録画の設定、件数または参照が保存契約に一致しません。")
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}
