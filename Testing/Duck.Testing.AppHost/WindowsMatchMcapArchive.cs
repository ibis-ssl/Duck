using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Duck.Testing.AppHost;

/// <summary>Windowsの同時観測と実際に使用した試合設定を一つのMCAPへ確定する。</summary>
internal static class WindowsMatchMcapArchive
{
    internal const string ManifestTopic = "/match/manifest";
    private static readonly byte[] Magic = [0x89, 0x4d, 0x43, 0x41, 0x50, 0x30, 13, 10];
    private static readonly (string Kind, string Source, string Topic)[] Channels =
    [
        ("manifest", "", ManifestTopic),
        ("vision", "ssl-vision", "/match/vision"),
        ("tracker", "ibis", "/match/tracker/ibis"),
        ("tracker", "tigers", "/match/tracker/tigers"),
        ("tracker", "er-force", "/match/tracker/er-force"),
        ("referee", "game-controller", "/match/referee"),
        ("capture", "", "/match/capture-status"),
        ("placement", "", "/match/placement-send"),
    ];

    internal static void Write(
        string matchDirectory,
        string capturePath,
        string outputPath,
        WindowsMatchMcapArchiveEvidence evidence,
        bool incompleteCapture = false, string? interruptionReason = null, bool requireAllFeeds = false)
    {
        using var rows = File.ReadLines(capturePath).GetEnumerator();
        if (!rows.MoveNext()) throw new InvalidDataException("試合録画が空です。");
        using var head = JsonDocument.Parse(rows.Current);
        if (head.RootElement.GetProperty("kind").GetString() != "observer_started")
            throw new InvalidDataException("試合録画の開始行が見つかりません。");
        var start = head.RootElement.GetProperty("utc").GetDateTimeOffset();
        var run = new DirectoryInfo(matchDirectory).Name;
        using var dst = new BinaryWriter(new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read), Encoding.UTF8);
        var encoder = new Encoder(dst);
        dst.Write(Magic);
        encoder.Record(1, b => { Text(b, "duck-windows-match"); Text(b, "Duck .NET"); });
        for (ushort i = 0; i < Channels.Length; i++)
        {
            var channel = Channels[i];
            ushort id = (ushort)(i + 1);
            encoder.Record(4, b => { b.Write(id); b.Write((ushort)0); Text(b, channel.Topic); Text(b, "json"); b.Write(0u); });
        }
        encoder.Message(7, start, Encoding.UTF8.GetBytes(rows.Current));
        DateTimeOffset last = start;
        bool finalizedCapture = false;
        bool? feedsComplete = null;
        var receivedCounts = Channels.Where(channel => channel.Kind is "vision" or "tracker" or "referee")
            .ToDictionary(channel => $"{channel.Kind}/{channel.Source}", _ => 0, StringComparer.Ordinal);
        var unterminatedTail = incompleteCapture && capturePath.EndsWith(".partial", StringComparison.Ordinal) && HasUnterminatedTail(capturePath);
        while (rows.MoveNext())
        {
            if (string.IsNullOrWhiteSpace(rows.Current)) continue;
            var line = rows.Current;
            JsonDocument payload;
            try
            {
                payload = JsonDocument.Parse(line);
            }
            catch (JsonException) when (unterminatedTail && !rows.MoveNext())
            {
                interruptionReason ??= "truncated_final_line";
                break;
            }
            using var rowDocument = payload;
            var row = payload.RootElement;
            var kind = row.GetProperty("kind").GetString();
            if (kind == "observer_stopped")
            {
                last = row.GetProperty("utc").GetDateTimeOffset();
                feedsComplete = row.TryGetProperty("allReceived", out var allReceived) &&
                    allReceived.ValueKind == JsonValueKind.True;
                encoder.Message(7, last, Encoding.UTF8.GetBytes(rows.Current));
                finalizedCapture = true;
                continue;
            }
            if (!row.TryGetProperty("receivedUtc", out var stamp) || !stamp.TryGetDateTimeOffset(out var at))
            {
                if (row.TryGetProperty("utc", out var eventStamp) && eventStamp.TryGetDateTimeOffset(out var eventAt))
                {
                    if (eventAt > last) last = eventAt;
                    encoder.Message(7, eventAt, Encoding.UTF8.GetBytes(rows.Current));
                }
                continue;
            }
            if (at > last) last = at;
            var source = row.TryGetProperty("source", out var src) ? src.GetString() : null;
            if (source is not null && receivedCounts.TryGetValue($"{kind?.Replace("_unparsed", "", StringComparison.Ordinal)}/{source}", out var count))
                receivedCounts[$"{kind?.Replace("_unparsed", "", StringComparison.Ordinal)}/{source}"] = count + 1;
            var channelIndex = Array.FindIndex(Channels, c => c.Kind == kind && c.Source == source);
            if (channelIndex < 0)
            {
                encoder.Message(7, at, Encoding.UTF8.GetBytes(rows.Current));
                continue;
            }
            if (kind == "tracker")
            {
                var frame = new
                {
                    frameNumber = row.GetProperty("frame").GetUInt32(), sourceName = source,
                    robots = row.GetProperty("robots").EnumerateArray().Select(r => new
                    {
                        robotId = r.GetProperty("id").GetUInt32(),
                        team = r.GetProperty("team").GetString() is "Yellow" ? 1 : r.GetProperty("team").GetString() is "Blue" ? 2 : 0,
                        xMm = r.GetProperty("x").GetDouble() * 1000,
                        yMm = r.GetProperty("y").GetDouble() * 1000,
                        orientationRad = r.TryGetProperty("orientation", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDouble() : (double?)null,
                    }),
                    balls = row.GetProperty("balls").EnumerateArray().Where(ball =>
                        (!ball.TryGetProperty("visibility", out var visibility) || visibility.ValueKind == JsonValueKind.Null || visibility.GetDouble() > 0)).Select(ball => new
                    {
                        xMm = ball.GetProperty("x").GetDouble() * 1000, yMm = ball.GetProperty("y").GetDouble() * 1000
                    }),
                };
                encoder.Message((ushort)(channelIndex + 1), at, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    frames = new[] { frame }, payloadBase64 = row.GetProperty("payloadBase64").GetString()
                }));
            }
            else encoder.Message((ushort)(channelIndex + 1), at, Encoding.UTF8.GetBytes(rows.Current));
        }
        if (!finalizedCapture)
        {
            if (!incompleteCapture)
                throw new InvalidDataException("録画停止記録がありません。未確定のMCAPは完成扱いしません。");
            last = DateTimeOffset.UtcNow;
            var missing = receivedCounts.Where(pair => pair.Value == 0).Select(pair => pair.Key).ToArray();
            encoder.Message(7, last, JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "observer_interrupted", utc = last, allReceived = false,
                missingFeeds = missing, receivedCounts
            }));
            interruptionReason ??= "observer_stop_missing";
            feedsComplete = false;
        }
        if (!incompleteCapture && (feedsComplete != true || (requireAllFeeds && receivedCounts.Values.Any(count => count == 0))))
            throw new InvalidDataException("全記録系統が受信済みである確認がありません。録画は完成扱いしません。");
        if (incompleteCapture && feedsComplete == true)
        {
            encoder.Message(7, last, JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "observer_recording_failed_after_capture", utc = last,
                allReceived = true, reason = "The source remained partial; publication was not confirmed."
            }));
        }
        if (incompleteCapture)
            interruptionReason ??= feedsComplete == true ? "capture_publication_unconfirmed" : "required_feed_missing";
        encoder.Message(1, start, JsonSerializer.SerializeToUtf8Bytes(new
        {
            artifactKind = "recording", recordingId = run, schemaVersion = 2,
            completionStatus = incompleteCapture ? "incomplete" : "complete",
            interruptionReason,
            startedAtUtc = start
        }));
        if (incompleteCapture)
            encoder.Message(7, last, JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "capture_incomplete", utc = last, reason = interruptionReason,
            }));
        var settings = ReadSettings(matchDirectory, encoder, last, evidence);
        if (settings.Count > 0)
            encoder.Attachment("match-settings.json", "application/json", last, JsonSerializer.SerializeToUtf8Bytes(settings));
        foreach (var (name, mime) in new[]
        {
            ("ssl-game-controller.yaml","application/yaml"), ("ibis-vision-viewer.json","application/json"),
            ("match-engine.json","application/json"), ("windows-match-result.json","application/json")
        })
        {
            var file = new FileInfo(Path.Combine(matchDirectory, name));
            if (file.Exists && file.Length <= 4 * 1024 * 1024)
                encoder.Attachment(name, mime, last, File.ReadAllBytes(file.FullName));
        }
        encoder.Record(15, b => b.Write(0u)); // Unindexed, uncompressed; CRC fields are optional.
        encoder.Record(2, b => { b.Write(0UL); b.Write(0UL); b.Write(0u); });
        dst.Write(Magic);
        dst.Flush();
        dst.BaseStream.Flush();
    }

    private static bool HasUnterminatedTail(string path)
    {
        using var source = File.OpenRead(path);
        if (source.Length == 0) return false;
        source.Seek(-1, SeekOrigin.End);
        return source.ReadByte() != '\n';
    }

    internal static bool FinalizeRequiredCapture(string matchDirectory, WindowsMatchMcapArchiveEvidence evidence)
    {
        string? archive = null;
        var archives = new List<string>();
        string status;
        string? error = null;
        try
        {
            var directory = Path.Combine(matchDirectory, "recording");
            var segments = Directory.Exists(directory)
                ? Directory.GetDirectories(directory, "segment-*") : [];
            if (segments.Length > 1)
            {
                status = "incomplete";
                var failures = new List<string>();
                foreach (var segment in segments)
                {
                    try
                    {
                        var recovered = FinalizeJsonlCapture(matchDirectory, evidence, segment, forceIncomplete: true);
                        if (recovered is null)
                            failures.Add($"{Path.GetFileName(segment)}: missing capture");
                        else
                            archives.Add(Path.GetRelativePath(matchDirectory, recovered));
                    }
                    catch (Exception exception)
                    {
                        failures.Add($"{Path.GetFileName(segment)}: {exception.Message}");
                    }
                }
                error = failures.Count == 0 ? "capture_restarted" : string.Join("; ", failures);
            }
            else
            {
                archive = FinalizeJsonlCapture(matchDirectory, evidence, segments.SingleOrDefault());
                status = Path.GetFileName(archive) switch
                {
                    "match-capture.mcap" => "complete",
                    null => "missing",
                    _ => "incomplete",
                };
            }
        }
        catch (Exception exception)
        {
            status = "finalization_failed";
            error = exception.Message;
        }

        if (archive is not null)
            archives.Add(Path.GetRelativePath(matchDirectory, archive));
        File.WriteAllText(Path.Combine(matchDirectory, "windows-match-recording-result.json"),
            JsonSerializer.Serialize(new { status, archives, error }));
        if (status != "complete")
            Console.Error.WriteLine($"Required Windows match recording: {status}. {error}");
        return status == "complete";
    }

    internal static string? FinalizeJsonlCapture(
        string matchDirectory, WindowsMatchMcapArchiveEvidence evidence,
        string? segment = null, bool forceIncomplete = false)
    {
        var directory = segment ?? Path.Combine(matchDirectory, "recording");
        var completedCapture = Path.Combine(directory, "match-capture.jsonl");
        var partialCapture = completedCapture + ".partial";
        var complete = File.Exists(completedCapture);
        var source = complete ? completedCapture : partialCapture;
        if (!File.Exists(source)) return null;

        var output = Path.Combine(forceIncomplete ? directory : Path.Combine(matchDirectory, "recording"),
            complete && !forceIncomplete ? "match-capture.mcap" : "match-capture.incomplete.mcap");
        Write(matchDirectory, source, output + ".partial", evidence, incompleteCapture: !complete || forceIncomplete,
            interruptionReason: forceIncomplete ? "capture_restarted" : null, requireAllFeeds: true);
        File.Move(output + ".partial", output);
        return output;
    }

    private static Dictionary<string, object> ReadSettings(
        string dir,
        Encoder encoder,
        DateTimeOffset recordedThrough,
        WindowsMatchMcapArchiveEvidence evidence)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        var (monitoringStarted, placementSends) = evidence.Snapshot();
        var gc = Path.Combine(dir, "ssl-game-controller.yaml");
        if (File.Exists(gc))
        {
            var match = Regex.Match(File.ReadAllText(gc),
                @"(?m)^  normal:\s*\r?\n[ \t]+half-duration:[ \t]*([0-9]+)s[ \t]*\r?\n[ \t]+half-time-duration:[ \t]*([0-9]+)s");
            if (match.Success && int.TryParse(match.Groups[1].Value, out var half) && int.TryParse(match.Groups[2].Value, out var pause))
            {
                values["half_seconds"] = half;
                values["halftime_seconds"] = pause;
            }
        }
        var viewer = Path.Combine(dir, "ibis-vision-viewer.json");
        if (File.Exists(viewer))
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(viewer));
            foreach (var (k, output) in new[] { ("autoBallPlacementEnabled", "viewer_auto_placement"),
                ("autoCenterAfterGoalEnabled", "viewer_auto_center") })
                if (json.RootElement.TryGetProperty(k, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    values[output] = flag.GetBoolean();
        }
        if (monitoringStarted || placementSends.Count > 0)
        {
            var sent = false;
            var timed = false;
            foreach (var send in placementSends)
            {
                if (send.Result == "local_send_completed") sent = true;
                if (send.Result == "local_send_completed" && send.SendCompletedAtUtc is { } time)
                {
                    timed = true;
                    encoder.Message(8, time, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        kind = "gc_event", @event = "PLACEMENT_SEND", episode = send.Episode,
                        counter = send.Counter, team = send.Team,
                        designated_xy_m = new[] { send.XMetres, send.YMetres },
                        result = send.Result, send_completed_at_utc = time,
                        sent_bytes = send.SentBytes, docker_exit_code = send.DockerExitCode,
                        effect = "unconfirmed", label = $"Duckの配置送信 #{send.Counter}。適用結果ではありません。"
                    }));
                }
                else
                {
                    encoder.Message(7, recordedThrough, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        kind = send.Result == "local_send_completed" ? "placement_send_time_unknown" : "placement_send_unconfirmed",
                        episode = send.Episode, counter = send.Counter, team = send.Team,
                        designated_xy_m = new[] { send.XMetres, send.YMetres },
                        result = send.Result, send_completed_at_utc = (DateTimeOffset?)null,
                        sent_bytes = send.SentBytes, docker_exit_code = send.DockerExitCode,
                        timestamp_basis = "recording_end_fallback", effect = "unconfirmed",
                        label = send.Result == "local_send_completed"
                            ? "送信完了は報告されていますが、送信時刻は記録されていません。このレコードのMCAP時刻は録画末尾であり、審判への適用結果ではありません。"
                            : "配置送信の結果は確認できません。このレコードのMCAP時刻は録画末尾であり、審判への適用結果ではありません。"
                    }));
                }
            }
            values["duck_placement"] = timed ? "send_observed" : sent ? "send_reported_time_unknown" :
                placementSends.Count == 0 ? "not_observed" : "send_not_confirmed";
        }
        if (values.Count > 0) values["source"] = "同一試走の実効設定とAppHost構造化配置記録";
        return values;
    }

    private static void Text(BinaryWriter b, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        b.Write((uint)bytes.Length);
        b.Write(bytes);
    }
    private static ulong Timestamp(DateTimeOffset utc) => checked((ulong)(utc.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
    private sealed class Encoder(BinaryWriter destination)
    {
        internal void Record(byte op, Action<BinaryWriter> write)
        {
            using var memory = new MemoryStream();
            using var data = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true);
            write(data); data.Flush();
            Prefix(op, (ulong)memory.Length);
            memory.WriteTo(destination.BaseStream);
        }
        private void Prefix(byte op, ulong length){destination.Write(op);destination.Write(length);}
        internal void Message(ushort channel, DateTimeOffset utc, byte[] payload)
        {
            Prefix(5, (ulong)payload.Length + 22);
            destination.Write(channel); destination.Write(0u);
            var at = Timestamp(utc);
            destination.Write(at); destination.Write(at); destination.Write(payload);
        }
        internal void Attachment(string name, string type, DateTimeOffset utc, byte[] payload) =>
            Record(9, b =>
            {
                var at = Timestamp(utc);
                b.Write(at); b.Write(0UL); // Original creation time is unknown.
                Text(b, name); Text(b, type);
                b.Write((ulong)payload.Length); b.Write(payload); b.Write(0u);
            });
    }
}

internal sealed record WindowsMatchPlacementSendRecord(
    string Episode,
    uint Counter,
    string Team,
    double XMetres,
    double YMetres,
    string Result,
    DateTimeOffset? SendCompletedAtUtc,
    int? SentBytes,
    int? DockerExitCode);

internal sealed class WindowsMatchMcapArchiveEvidence
{
    private readonly object sync = new();
    private readonly List<WindowsMatchPlacementSendRecord> placementSends = [];
    private bool officialPlacementMonitoringStarted;

    internal void MarkOfficialPlacementMonitoringStarted()
    {
        lock (sync) officialPlacementMonitoringStarted = true;
    }

    internal void RecordPlacementSend(WindowsMatchPlacementSendRecord record)
    {
        lock (sync)
        {
            officialPlacementMonitoringStarted = true;
            placementSends.Add(record);
        }
    }

    internal (bool MonitoringStarted, IReadOnlyList<WindowsMatchPlacementSendRecord> PlacementSends) Snapshot()
    {
        lock (sync) return (officialPlacementMonitoringStarted, placementSends.ToArray());
    }
}
