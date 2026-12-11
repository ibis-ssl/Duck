using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Duck.Testing.AppHost;

/// <summary>Windowsの同時観測と実際に使用した試合設定を一つのMCAPへ確定する。</summary>
internal static class WindowsMatchMcapArchive
{
    private static readonly byte[] Magic = [0x89, 0x4d, 0x43, 0x41, 0x50, 0x30, 13, 10];
    private static readonly (string Kind, string Source, string Topic)[] Channels =
    [
        ("manifest", "", "/recording/manifest"),
        ("vision", "ssl-vision", "/match/vision"),
        ("tracker", "ibis", "/match/tracker/ibis"),
        ("tracker", "tigers", "/match/tracker/tigers"),
        ("tracker", "er-force", "/match/tracker/er-force"),
        ("referee", "game-controller", "/match/referee"),
        ("capture", "", "/match/capture-status"),
        ("placement", "", "/match/placement-send"),
    ];

    internal static void Write(string matchDirectory, string capturePath, string outputPath)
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
        encoder.Message(1, start, JsonSerializer.SerializeToUtf8Bytes(new
        {
            artifactKind = "recording", recordingId = run, schemaVersion = 2, startedAtUtc = start
        }));
        encoder.Message(7, start, Encoding.UTF8.GetBytes(rows.Current));
        DateTimeOffset last = start;
        bool finalizedCapture = false;
        while (rows.MoveNext())
        {
            if (string.IsNullOrWhiteSpace(rows.Current)) continue;
            using var payload = JsonDocument.Parse(rows.Current);
            var row = payload.RootElement;
            var kind = row.GetProperty("kind").GetString();
            if (kind == "observer_stopped")
            {
                last = row.GetProperty("utc").GetDateTimeOffset();
                encoder.Message(7, last, Encoding.UTF8.GetBytes(rows.Current));
                finalizedCapture = true;
                continue;
            }
            if (!row.TryGetProperty("receivedUtc", out var stamp) || !stamp.TryGetDateTimeOffset(out var at))
                continue;
            if (at > last) last = at;
            var source = row.TryGetProperty("source", out var src) ? src.GetString() : null;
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
        if (!finalizedCapture) throw new InvalidDataException("録画停止記録がありません。未確定のMCAPは完成扱いしません。");
        var settings = ReadSettings(matchDirectory, encoder, last);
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

    private static Dictionary<string, object> ReadSettings(string dir, Encoder encoder, DateTimeOffset recordedThrough)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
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
        var logs = Directory.EnumerateFiles(dir, "apphost-*.stdout-stderr.log").ToArray();
        if (logs.Length > 0)
        {
            var sent = false;
            var timed = false;
            foreach (var line in logs.SelectMany(ReadLiveLog))
            {
                if (!line.Contains("WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND", StringComparison.Ordinal) ||
                    !line.Contains("result=local_send_completed", StringComparison.Ordinal)) continue;
                sent = true;
                var m = Regex.Match(line, @"counter=(\d+) team=(BLUE|YELLOW) x_m=([-\d.]+) y_m=([-\d.]+).*send_returned_at_utc=(\S+)");
                if (m.Success && DateTimeOffset.TryParse(m.Groups[5].Value, out var time) &&
                    double.TryParse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture, out var x) &&
                    double.TryParse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture, out var y))
                {
                    timed = true;
                    encoder.Message(8, time, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        kind = "gc_event", @event = "PLACEMENT_SEND", team = m.Groups[2].Value,
                        designated_xy_m = new[] { x, y }, label = $"Duckの配置送信 #{m.Groups[1].Value}。適用結果ではありません。"
                    }));
                }
                else
                {
                    var counter = Regex.Match(line, @"counter=(\d+) team=(BLUE|YELLOW)");
                    encoder.Message(7, recordedThrough, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        kind = "placement_send_time_unknown",
                        counter = counter.Success ? counter.Groups[1].Value : null,
                        team = counter.Success ? counter.Groups[2].Value : null,
                        label = "配置送信の完了報告あり。送信時刻は記録されていません。このレコードの時刻は録画末尾の時刻です。"
                    }));
                }
            }
            values["duck_placement"] = timed ? "send_observed" : sent ? "send_reported_time_unknown" : "not_observed";
        }
        if (values.Count > 0) values["source"] = "同一試走の実効設定と配置指令ログ";
        return values;
    }

    private static IEnumerable<string> ReadLiveLog(string path)
    {
        // The launcher is still writing to this file until AppHost exits.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            yield return line;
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
