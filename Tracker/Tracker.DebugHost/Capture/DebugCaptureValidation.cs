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
    /// <summary>封印済み録画を開いて、書き手の識別子・件数・設定と実体を照合します。</summary>
    /// <param name="file">封印済み一時ファイルのパス。</param>
    /// <param name="id">期待する録画識別子。</param>
    /// <param name="expected">種別ごとの確定件数。</param>
    /// <param name="expectedSettings">録画時に固定した設定。</param>
    /// <exception cref="IOException">ファイルを開けないか、読み取れません。</exception>
    /// <exception cref="InvalidDataException">読み取った内容が録画契約に適合しません。</exception>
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

    /// <summary>入力を順番に一度読み、受理できる録画かを判定します。</summary>
    /// <param name="input">呼び出し元が所有する MCAP 入力。</param>
    /// <param name="visit">途中の行を受け取る処理。メソッドが正常終了するまで公開できません。</param>
    /// <exception cref="InvalidDataException">確定記録・件数・参照などが一致しません。</exception>
    internal static void Visit(Stream input, Action<string, int, DateTimeOffset, JsonElement> visit) =>
        VisitMessages(ReadValidatedMessages(McapReaderFactory.OpenRecords(input, leaveOpen: true,
            options: McapReaderOptions.Strict)), visit);

    /// <summary>全行を通し番号順に検査し、終了記録が一致するまで録画を確定しません。</summary>
    /// <param name="messages">ファイルから読む順序付きの行。</param>
    /// <param name="visit">検証途中の行を受け取る処理。</param>
    /// <param name="id">公開前検査で照合する録画識別子。</param>
    /// <param name="expected">公開前検査で照合する件数。</param>
    /// <param name="expectedSettings">公開前検査で照合する設定。</param>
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
        int version = 0;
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
                if (n == 0) version = data.GetProperty("schemaVersion").GetInt32();
                Require(version is 1 or 2 && data.GetProperty("schemaVersion").GetInt32() == version, "未対応の録画形式です。");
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
                    try { CheckSettings(data, version); }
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

    /// <summary>保存形式で必要な記録トピックの構成を照合します。</summary>
    /// <param name="declared">入力に宣言されたチャンネルのトピック。</param>
    private static void CheckChannels(IEnumerable<string> declared) => Require(declared.Order(StringComparer.Ordinal)
        .SequenceEqual(DebugCaptureArchive.DataKinds.Prepend("manifest").Select(k => DebugCaptureArchive.Prefix + k).Order(StringComparer.Ordinal)));

    /// <summary>完成記録を検査し、宣言済みチャンネルを取得します。</summary>
    /// <param name="scan">入力の記録を走査する読み取り元。</param>
    /// <returns>チャンネルのトピック一覧。</returns>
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
    /// <summary>同じ読み取りで構造とチャンネルを検査し、メッセージを列挙します。</summary>
    /// <param name="scan">単一の入力から読む記録列。</param>
    /// <returns>トピックと行の内容。終端まで列挙して初めて検査が完了します。</returns>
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
    /// <summary>データ部と要約部の検査値がそろった完成記録を列挙します。</summary>
    /// <param name="scan">MCAPの構造と検査値を確認する読み取り元。</param>
    /// <returns>記録の種別番号と内容。終端まで列挙すると検査が完了します。</returns>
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

    /// <summary>録画形式の必須設定と実効値の整合性を検査します。</summary>
    /// <param name="s">録画中の設定行。</param>
    /// <param name="version">設定を記録した形式の版。</param>
    /// <exception cref="InvalidDataException">設定値が録画の契約と一致しません。</exception>
    internal static void CheckSettings(JsonElement s, int version = 2)
    {
        if (version == 2)
        {
            Require(s.GetProperty("settingsScope").GetString() == "viewer");
            Require(!string.IsNullOrWhiteSpace(s.GetProperty("appliedProfile").GetString()));
            ReadExact<VisionReceiverResolvedOptions>(s.GetProperty("visionReceive"));
            ReadExact<TrackerReceiveEndpointOptions>(s.GetProperty("trackerReceive"));
            foreach (var endpoint in new[] { "visionReceive", "trackerReceive" })
                Require(s.GetProperty(endpoint).GetProperty("port").GetInt32() is > 0 and <= 65535);
            _ = s.GetProperty("trackerReceiveEnabled").GetBoolean();
            _ = s.GetProperty("ownSource").GetProperty("uuid").GetString();
            _ = s.GetProperty("ownSource").GetProperty("sourceName").GetString();
            _ = s.GetProperty("filePrefix").GetString();
            Require(s.GetProperty("externalTrackerSettings").ValueKind == JsonValueKind.Null);
            Require(double.IsFinite(s.GetProperty("ballDistanceGateMeters").GetDouble()) && s.GetProperty("ballDistanceGateMeters").GetDouble() >= 0);
            Require(double.IsFinite(s.GetProperty("sampleIntervalMilliseconds").GetDouble()) && s.GetProperty("sampleIntervalMilliseconds").GetDouble() > 0);
            return;
        }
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
        // 旧エンジンの値は当時の記録として読み、現在の RuntimeHost の計算設定から再生成しない。
        var effective = s.GetProperty("effective");
        foreach (var key in new[] { "publish", "robotTracker", "ballTracker", "kickDetector" })
            Require(s.GetProperty("runtimeOverrides").GetProperty(key).ValueKind == JsonValueKind.Object);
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

    /// <summary>全プロファイルで先行配信項目を持たない旧録画だけを旧既定値で解釈します。</summary>
    /// <param name="settings">保存された設定。</param>
    /// <returns>検査に用いる設定。元の録画は変更しません。</returns>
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

    /// <summary>記録行を復元し、再び同じ表現になることを照合します。</summary>
    /// <typeparam name="T">復元対象の型。</typeparam>
    /// <param name="row">保存された値。</param>
    /// <param name="restore">欠落と既定値を区別するなど、照合前に補う処理。</param>
    /// <returns>保存内容と照合できた値。</returns>
    /// <exception cref="InvalidDataException">復元結果と元の行が一致しません。</exception>
    internal static T ReadExact<T>(JsonElement row, Action<T, JsonElement>? restore = null)
    {
        var value = row.Deserialize<T>(DebugCaptureArchive.Json);
        if (value is not null) restore?.Invoke(value, row);
        Require(value is not null && JsonElement.DeepEquals(row, JsonSerializer.SerializeToElement(value, DebugCaptureArchive.Json)),
            $"録画の {typeof(T).Name} に欠落、未知の項目、または不正な値があります。");
        return value!;
    }

    /// <summary>保存契約の条件を検査し、不成立なら録画の検査を中断します。</summary>
    /// <param name="condition">成立すべき検査条件。</param>
    /// <param name="reason">条件不成立時の理由。</param>
    private static void Require(bool condition, string reason = "録画の設定、件数または参照が保存契約に一致しません。")
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}
