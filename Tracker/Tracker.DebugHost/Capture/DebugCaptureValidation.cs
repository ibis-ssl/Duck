using System.Text.Json;
using System.Text.Json.Nodes;
using Fizzy.McapSharp;
using Tracker.Core;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;

namespace Tracker.DebugHost.Capture;

/// <summary>保存の確定と再生開始の両方で、録画の内容・件数・参照の整合性を検査します。</summary>
internal static class DebugCaptureValidation
{
    internal static void Check(string file, string id, IReadOnlyDictionary<string, int> expected, JsonElement expectedSettings)
    {
        // ライブラリにパスを渡すと、OS の読取り拒否も非構造化の Binding エラーに変わる。
        // 開く操作を .NET 側に置き、内容の検査は開いた同じファイルに対して行う。
        using var stream = File.OpenRead(file);
        CheckChannels(ReadValidatedChannels(McapReaderFactory.OpenRecords(stream, leaveOpen: true, options: McapReaderOptions.Strict)));
        stream.Position = 0;
        using var messages = McapReaderFactory.OpenMessages(stream, new McapMessageFilter(), leaveOpen: true);
        VisitMessages(messages.ReadMessages().Select(message => (message.Channel.Topic, message.Data)),
            DebugCaptureReplay.CreateValidator(), id, expected, expectedSettings);
    }

    // 受け取った行は検査途中の仮データ。最後の確定記録を検証して戻るまでは画面に渡さない。
    internal static void Visit(Stream input, Action<string, int, DateTimeOffset, JsonElement> visit) =>
        VisitMessages(ReadValidatedMessages(McapReaderFactory.OpenRecords(input, leaveOpen: true,
            options: McapReaderOptions.Strict)), visit);

    private static void VisitMessages(IEnumerable<(string Topic, byte[] Data)> messages,
        Action<string, int, DateTimeOffset, JsonElement> visit,
        string? id = null, IReadOnlyDictionary<string, int>? expected = null, JsonElement? expectedSettings = null)
    {
        var kinds = DebugCaptureArchive.DataKinds;
        var counts = kinds.ToDictionary(name => name, _ => 0);
        int next = 0;
        var samples = new Dictionary<int, (int Index, DateTimeOffset Time)>();
        var rendered = new HashSet<int>();
        var trackers = new Dictionary<int, (string Key, DateTimeOffset Time)>();
        var start = default(DateTimeOffset);
        bool complete = false;
        var aligned = new HashSet<(int Sample, string Source)>();
        foreach (var message in messages)
        {
            using var json = JsonDocument.Parse(message.Data, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var row = json.RootElement;
            var kind = message.Topic[DebugCaptureArchive.Prefix.Length..];
            var data = row.GetProperty("data");
            int n = next++;
            var utc = row.GetProperty("utc").GetDateTimeOffset();
            var recordingId = row.GetProperty("recordingId").GetString();
            if (n == 0)
            {
                id ??= recordingId;
                Require(Guid.TryParseExact(id, "N", out _), "録画識別子が不正です。");
            }
            Require(!complete && recordingId == id &&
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
                    try { CheckSettings(data); }
                    catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or JsonException or FormatException)
                    {
                        throw new InvalidDataException("録画設定の必須項目または型が不正です。", error);
                    }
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
            visit(kind, n, utc, data);
        }
        Require(complete && counts["settings"] == 1 && counts["sample"] == counts["render"], "確定記録・設定・描画標本が不足しています。");
    }

    private static void CheckChannels(IEnumerable<string> declared) => Require(declared.Order(StringComparer.Ordinal)
        .SequenceEqual(DebugCaptureArchive.DataKinds.Prepend("manifest").Select(k => DebugCaptureArchive.Prefix + k).Order(StringComparer.Ordinal)));

    private static IEnumerable<string> ReadValidatedChannels(McapChunkFlattener scan)
    {
        var channels = new Dictionary<ushort, string>();
        foreach (var row in ReadCompletedRecords(scan))
        {
            if (row.Opcode != (byte)McapOpcode.Channel) continue;
            var channel = (McapChannelRecord)McapRecords.Parse(row.Opcode, row.Data);
            channels.TryAdd(channel.Id, channel.Topic);
        }
        return channels.Values;
    }

    // 再生する行は厳密に検査した走査から取り出し、別の読取結果に差し替えない。
    private static IEnumerable<(string Topic, byte[] Data)> ReadValidatedMessages(McapChunkFlattener scan)
    {
        var channels = new Dictionary<ushort, string>();
        foreach (var row in ReadCompletedRecords(scan))
        {
            if (row.Opcode == (byte)McapOpcode.Channel)
            {
                var channel = (McapChannelRecord)McapRecords.Parse(row.Opcode, row.Data);
                channels.TryAdd(channel.Id, channel.Topic);
            }
            else if (row.Opcode == (byte)McapOpcode.Message)
            {
                var message = (McapMessageRecord)McapRecords.Parse(row.Opcode, row.Data);
                if (!channels.TryGetValue(message.Header.ChannelId, out var topic) ||
                    !topic.StartsWith(DebugCaptureArchive.Prefix, StringComparison.Ordinal))
                    throw new InvalidDataException("録画のチャンネル構成が一致しません。");
                yield return (topic, message.Data);
            }
        }
        CheckChannels(channels.Values);
    }

    // 通常の MCAP は CRC=0（検査なし）を許すが、完成した DebugHost 録画の v1 は両方を必須とする。
    private static IEnumerable<(byte Opcode, byte[] Data)> ReadCompletedRecords(McapChunkFlattener scan)
    {
        using (scan)
        {
            bool dataCrc = false, summaryCrc = false;
            foreach (var row in scan.ReadRecords())
            {
                if (row.Opcode == (byte)McapOpcode.DataEnd) dataCrc = ((McapDataEnd)McapRecords.Parse(row.Opcode, row.Data)).DataSectionCrc != 0;
                if (row.Opcode == (byte)McapOpcode.Footer) summaryCrc = ((McapFooter)McapRecords.Parse(row.Opcode, row.Data)).SummaryCrc != 0;
                yield return (row.Opcode, row.Data);
            }
            Require(scan.IsFullyValidated && dataCrc && summaryCrc, "録画のデータ部または要約部の検査値がありません。");
        }
    }

    internal static void CheckSettings(JsonElement s)
    {
        s = WithLegacyCameraArrival(s);
        var profile = s.GetProperty("appliedProfile").GetString();
        var profiles = s.GetProperty("profiles").EnumerateObject().ToArray();
        Require(!string.IsNullOrWhiteSpace(profile) && profiles.Count(p =>
            string.Equals(p.Name, profile, StringComparison.OrdinalIgnoreCase)) == 1, "適用したプロファイルを一意に特定できません。");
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
        // 旧形式の先行配信フラグを除き、null を含む全項目を録画から検証する。
        var recordedEngine = ReadExact<TrackerEngineSettings>(engine);
        var overrides = ReadExact<TrackerRuntimeOverrides>(s.GetProperty("runtimeOverrides"));
        Require(Enum.IsDefined(recordedEngine.RobotTrackingMode),
            "録画の追跡方式が不正です。");
        foreach (var p in profiles)
        {
            foreach (var key in new[] { "publish", "engine", "robotTracker", "ballTracker", "kickDetector" })
                Require(p.Value.GetProperty(key).ValueKind == JsonValueKind.Object, $"プロファイル {p.Name} の {key} が不正です。");
        }
        // 現在の端末設定で埋めず、録画内の定義と上書きだけでエンジン設定の二重記録を照合する。
        var recordedOptions = new TrackerOptions {
            Profiles = profiles.ToDictionary(p => p.Name, p => ReadExact<TrackerProfileOptions>(p.Value), StringComparer.OrdinalIgnoreCase),
            ErForceNearbyIdRejection = recordedEngine.ErForceNearbyIdRejection
        };
        var composed = TrackerConfigurationResolver.Resolve(recordedOptions, profile!, overrides).EngineSettings;
        Require(JsonElement.DeepEquals(engine, JsonSerializer.SerializeToElement(composed, DebugCaptureArchive.Json)),
            "録画のプロファイル・上書きから得る設定と、記録したエンジン設定が一致しません。");
        foreach (var key in new[] { "publish", "robotTracker", "ballTracker", "kickDetector" })
            Require(s.GetProperty("runtimeOverrides").GetProperty(key).ValueKind == JsonValueKind.Object, $"上書き設定の {key} が不正です。");
        var effective = s.GetProperty("effective");
        // v1 の書き手と同じ換算・上限処理で、保存した全実効値を照合する。表示には録画内の値を使う。
        Require(JsonElement.DeepEquals(effective, JsonSerializer.SerializeToElement(
            TrackerEngine.GetEffectiveThresholds(recordedEngine), DebugCaptureArchive.Json)),
            "実効しきい値が録画内のエンジン設定から得られる値と一致しません。");
        ReadExact<TrackerPublisherOptions>(s.GetProperty("publish"));
        ReadExact<VisionReceiverResolvedOptions>(s.GetProperty("visionReceive"));
        ReadExact<TrackerReceiveEndpointOptions>(s.GetProperty("trackerReceive"));
        var units = s.GetProperty("units");
        foreach (var (key, unit) in new[] { ("distance", "mm"), ("speed", "mm/s"), ("angle", "rad"),
            ("angularSpeed", "rad/s"), ("timeWindow", "ns"), ("visibilityHalfLife", "s"), ("sampleInterval", "ms"),
            ("comparisonDistance", "m"), ("gateMultiplier", "ratio"), ("visibility", "ratio") })
            Require(units.GetProperty(key).GetString() == unit, $"録画の {key} の単位が一致しません。");
        foreach (var p in effective.EnumerateObject())
            Require(p.Name == "ballTrackLifetimeNs" && p.Value.ValueKind == JsonValueKind.Null ||
                p.Value.TryGetDouble(out double value) && double.IsFinite(value) && value >= 0);
        var interval = s.GetProperty("sampleIntervalMilliseconds").GetDouble();
        var distance = s.GetProperty("ballDistanceGateMeters").GetDouble();
        Require(double.IsFinite(interval) && interval > 0 && double.IsFinite(distance) && distance >= 0);
    }

    private static JsonElement WithLegacyCameraArrival(JsonElement settings)
    {
        const string name = "publishOnCameraArrival";
        var recorded = settings.GetProperty("engine").TryGetProperty(name, out _);
        Require(settings.GetProperty("profiles").EnumerateObject().All(profile =>
            profile.Value.GetProperty("engine").TryGetProperty(name, out _) == recorded),
            "録画の先行配信の設定が一部にしかありません。");
        if (recorded) return settings;

        // 先行配信の導入前は常に確定後に配信した。照合用のコピーだけを補い、表示とファイルは変えない。
        var legacy = JsonNode.Parse(settings.GetRawText())!.AsObject();
        legacy["engine"]![name] = false;
        foreach (var profile in legacy["profiles"]!.AsObject())
            profile.Value!["engine"]![name] = false;
        return JsonSerializer.SerializeToElement(legacy, DebugCaptureArchive.Json);
    }

    internal static T ReadExact<T>(JsonElement row, Action<T, JsonElement>? restore = null)
    {
        var value = row.Deserialize<T>(DebugCaptureArchive.Json);
        if (value is not null) restore?.Invoke(value, row);
        Require(value is not null && JsonElement.DeepEquals(row, JsonSerializer.SerializeToElement(value, DebugCaptureArchive.Json)),
            $"録画の {typeof(T).Name} に欠落、未知の項目、または不正な値があります。");
        return value!;
    }

    private static void Require(bool condition, string reason = "録画の設定、件数または参照が保存契約に一致しません。")
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}
