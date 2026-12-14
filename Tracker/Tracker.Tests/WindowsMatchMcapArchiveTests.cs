using System.Text;
using System.Text.Json;
using Duck.Testing.AppHost;
using Tracker.Diagnostics.Mcap;

namespace Tracker.Tests;

public sealed class WindowsMatchMcapArchiveTests
{
    /// <summary>自動審判の記録・提案・採用が元の時刻で別系列に入り、審判指令が保たれることを確認する。</summary>
    [Fact]
    public void ArchiveMovesGcRefereeEventsToTheirRecordedTimes()
    {
        var directory = Directory.CreateTempSubdirectory("duck-gc-timeline");
        try
        {
            var d = directory.FullName;
            var capture = Path.Combine(d, "capture.jsonl");
            const string command = """{"kind":"referee","source":"game-controller","receivedUtc":"2026-12-12T00:00:01.100Z","command":"Stop","counter":1}""";
            var archive = Path.Combine(d, "capture.mcap");
            File.WriteAllLines(capture,
            [
                """{"kind":"observer_started","utc":"2026-12-12T00:00:00.000Z"}""",
                command,
                """{"kind":"observer_stopped","utc":"2026-12-12T00:00:02.000Z","allReceived":true}""",
            ]);
            File.WriteAllLines(Path.Combine(d, "state-store.json.stream"),
            [
                """{"timestamp":"2026-12-11T23:59:59Z","change":{"addPassiveGameEventChange":{"gameEvent":{"type":"GOAL","origin":["outside"]}}}}""",
                """{"timestamp":"2026-12-12T00:00:00.101123456Z","change":{"origin":"Engine","addPassiveGameEventChange":{"gameEvent":{"id":"first","type":"BALL_LEFT_FIELD_TOUCH_LINE","origin":["ER-Force"]}}}}""",
                """{"timestamp":"2026-12-12T00:00:00.400Z","change":{"addPassiveGameEventChange":{"gameEvent":{"type":"GOAL","origin":["\uD800"]}}}}""",
                """{"timestamp":"2026-12-12T00:00:00.700Z","state":{"proposalGroups":[{"id":"group","proposals":[{"gameEvent":{"id":"second","type":"BALL_LEFT_FIELD_TOUCH_LINE","origin":["TIGERs\u0020AutoRef"]}}]}]},"change":{"addProposalChange":{"proposal":{"gameEvent":{"id":"second","type":"BALL_LEFT_FIELD_TOUCH_LINE","origin":["TIGERs AutoRef"]}}}}}""",
                """{"timestamp":"2026-12-12T00:00:01.700Z","statePre":{"proposalGroups":[{"id":"group","proposals":[{"gameEvent":{"id":"second","type":"BALL_LEFT_FIELD_TOUCH_LINE","origin":["TIGERs AutoRef"]}},{"gameEvent":{"id":"third","type":"BALL_LEFT_FIELD_TOUCH_LINE","origin":["Other AutoRef"]}}]}]},"change":{"acceptProposalGroupChange":{"groupId":"group","acceptedBy":"Majority"}}}""",
                """{"timestamp":"2026-12-12T00:00:02.100Z","change":{"addPassiveGameEventChange":{"gameEvent":{"type":"GOAL","origin":["outside"]}}}}""",
                """{"partial":""",
            ]);
            WindowsMatchMcapArchive.Write(d, capture, archive, new WindowsMatchMcapArchiveEvidence());
            var bytes = File.ReadAllBytes(archive);
            Assert.Contains("/match/gc/autoref-event", ReadTopics(bytes));
            var messages = ReadMessages(bytes);
            Assert.Equal(command, Encoding.UTF8.GetString(Assert.Single(messages, row => row.Channel == 6).Payload));
            var timeline = messages.Where(row => row.Channel == 9).ToArray();
            var start = (ulong)new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds() * 1_000_000_000;
            Assert.Equal(new[] { start + 101_123_400, start + 700_000_000, start + 1_700_000_000 }, timeline.Select(row => row.LogTime));
            var events = timeline
                .Select(row => JsonSerializer.Deserialize<JsonElement>(row.Payload)).ToArray();
            Assert.Equal(new[] { "logged", "proposed", "accepted" },
                events.Select(row => row.GetProperty("decision").GetString()));
            Assert.Equal("2026-12-12T00:00:00.101123456Z", events[0].GetProperty("gcTimestamp").GetString());
            Assert.Equal("ER-Force", events[0].GetProperty("origins")[0].GetString());
            Assert.Equal("TIGERs AutoRef", events[1].GetProperty("origins")[0].GetString());
            Assert.Equal("group", events[1].GetProperty("groupId").GetString());
            Assert.Equal("Majority", events[2].GetProperty("acceptedBy").GetString());
            Assert.Equal(new[] { "TIGERs AutoRef", "Other AutoRef" },
                events[2].GetProperty("origins").EnumerateArray().Select(value => value.GetString()));
            Assert.Equal(JsonValueKind.Null, events[2].GetProperty("gameEvent").ValueKind);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ArchiveIncludesReplayChannelsAndTheRecordedSettings()
    {
        var directory = Directory.CreateTempSubdirectory("duck-windows-mcap");
        try
        {
            var d = directory.FullName;
            var file = Path.Combine(d, "capture.jsonl");
            var mcap = Path.Combine(d, "capture.mcap");
            File.WriteAllLines(file,
            [
                """{"kind":"observer_started","utc":"2026-12-12T00:00:00.000Z"}""",
                """{"kind":"tracker","source":"tigers","receivedUtc":"2026-12-12T00:00:01.000Z","frame":2,"robots":[{"team":"Blue","id":3,"x":1.2,"y":-0.4,"orientation":0.7}],"balls":[],"payloadBase64":"AA=="}""",
                """{"kind":"referee","source":"game-controller","receivedUtc":"2026-12-12T00:00:01.100Z","command":"Stop","counter":1,"stage":"NormalFirstHalf"}""",
                """{"kind":"observer_stopped","utc":"2026-12-12T00:00:02.000Z","allReceived":true}""",
            ]);
            File.WriteAllText(Path.Combine(d, "ssl-game-controller.yaml"), "game:\n  normal:\n    half-duration: 45s\n    half-time-duration: 2s\n");
            File.WriteAllText(Path.Combine(d, "ibis-vision-viewer.json"), """{"autoBallPlacementEnabled":false,"autoCenterAfterGoalEnabled":false}""");
            File.WriteAllText(Path.Combine(d, WindowsMatchVisionSettings.MetadataFileName),
                """{"camera_count":2,"vision_noise":true,"geometry":"Duck2020BTwoCameras","realism":"DuckVisionNoise"}""");
            var sendCompletedAt = DateTimeOffset.Parse("2026-12-12T00:00:01.999Z");
            var archiveEvidence = new WindowsMatchMcapArchiveEvidence();
            archiveEvidence.RecordPlacementSend(new WindowsMatchPlacementSendRecord(
                "out-4", 4, "BLUE", 1.25e-7, -2.5e-8, "local_send_completed", sendCompletedAt, 12, 0));
            archiveEvidence.RecordPlacementSend(new WindowsMatchPlacementSendRecord(
                "out-5", 5, "YELLOW", 4e-7, -8e-7, "local_send_completed", null, null, 0));
            var appHostLog = Path.Combine(d, "apphost-test.stdout-stderr.log");
            using (var log = new StreamWriter(new FileStream(appHostLog, FileMode.CreateNew, FileAccess.Write, FileShare.Read)))
            {
                // The final send line is still buffered by the launcher at AppHost shutdown.
                log.Write("WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND counter=4 team=BLUE x_m=1.25E-07");
                WindowsMatchMcapArchive.Write(d, file, mcap, archiveEvidence);
            }
            var bytes = File.ReadAllBytes(mcap);
            Assert.Equal(new byte[] { 0x89, 77, 67, 65, 80, 48, 13, 10 }, bytes[..8]);
            Assert.Equal(bytes[..8], bytes[^8..]);
            var topics = ReadTopics(bytes);
            Assert.Contains(WindowsMatchMcapArchive.ManifestTopic, topics);
            Assert.DoesNotContain("/recording/manifest", topics);
            using var stream = new MemoryStream(bytes);
            using var reader = new BinaryReader(stream);
            stream.Position = 8;
            var attachments = new Dictionary<string, byte[]>();
            List<(ushort Channel, ulong LogTime, byte[] Payload)> messages = [];
            while (stream.Position < bytes.Length - 8)
            {
                var opcode = reader.ReadByte();
                var length = checked((long)reader.ReadUInt64());
                var next = stream.Position + length;
                if (opcode == 9)
                {
                    _ = reader.ReadUInt64(); Assert.Equal(0UL, reader.ReadUInt64());
                    var name = ReadText(reader);
                    _ = ReadText(reader);
                    attachments[name] = reader.ReadBytes((int)reader.ReadUInt64());
                }
                if (opcode == 5)
                {
                    var channel = reader.ReadUInt16();
                    _ = reader.ReadUInt32();
                    var logTime = reader.ReadUInt64();
                    _ = reader.ReadUInt64();
                    var payload = reader.ReadBytes(checked((int)length - 22));
                    messages.Add((channel, logTime, payload));
                }
                stream.Position = next;
            }
            using var settings = JsonDocument.Parse(attachments["match-settings.json"]);
            var simulator = settings.RootElement.GetProperty("simulator");
            Assert.Equal(2, simulator.GetProperty("camera_count").GetInt32());
            Assert.True(simulator.GetProperty("vision_noise").GetBoolean());
            Assert.Equal(45, settings.RootElement.GetProperty("half_seconds").GetInt32());
            Assert.Equal(2, settings.RootElement.GetProperty("halftime_seconds").GetInt32());
            Assert.False(settings.RootElement.GetProperty("viewer_auto_placement").GetBoolean());
            Assert.Contains("half-duration: 45s", Encoding.UTF8.GetString(attachments["ssl-game-controller.yaml"]));
            Assert.Contains(messages, message => message.Channel == 4); // TIGERs.
            Assert.Contains(messages, message => message.Channel == 6); // Referee.
            var placement = Assert.Single(messages.Where(message => message.Channel == 8));
            Assert.Equal(McapTimestamp(sendCompletedAt), placement.LogTime);
            using var placementPayload = JsonDocument.Parse(placement.Payload);
            var placementJson = placementPayload.RootElement;
            Assert.Equal("PLACEMENT_SEND", placementJson.GetProperty("event").GetString());
            Assert.Equal(4u, placementJson.GetProperty("counter").GetUInt32());
            Assert.Equal("BLUE", placementJson.GetProperty("team").GetString());
            Assert.Equal("local_send_completed", placementJson.GetProperty("result").GetString());
            Assert.Equal(sendCompletedAt, placementJson.GetProperty("send_completed_at_utc").GetDateTimeOffset());
            Assert.Equal("unconfirmed", placementJson.GetProperty("effect").GetString());
            Assert.Equal(1.25e-7, placementJson.GetProperty("designated_xy_m")[0].GetDouble());
            Assert.Equal(-2.5e-8, placementJson.GetProperty("designated_xy_m")[1].GetDouble());

            var missingTime = Assert.Single(messages.Where(message =>
                HasKind(message.Payload, "placement_send_time_unknown")));
            Assert.Equal(McapTimestamp(DateTimeOffset.Parse("2026-12-12T00:00:02.000Z")), missingTime.LogTime);
            using var missingTimePayload = JsonDocument.Parse(missingTime.Payload);
            var missingTimeJson = missingTimePayload.RootElement;
            Assert.Equal("local_send_completed", missingTimeJson.GetProperty("result").GetString());
            Assert.Equal(JsonValueKind.Null, missingTimeJson.GetProperty("send_completed_at_utc").ValueKind);
            Assert.Equal("recording_end_fallback", missingTimeJson.GetProperty("timestamp_basis").GetString());
            Assert.Equal("unconfirmed", missingTimeJson.GetProperty("effect").GetString());
            Assert.Equal("send_observed", settings.RootElement.GetProperty("duck_placement").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void EmptyPlacementMonitorIsRecordedAsNotObservedButInactiveMonitorIsOmitted()
    {
        foreach (var monitoringStarted in new[] { false, true })
        {
            var directory = Directory.CreateTempSubdirectory("duck-windows-mcap-empty-placement");
            try
            {
                var d = directory.FullName;
                var capture = Path.Combine(d, "capture.jsonl");
                var output = Path.Combine(d, "capture.mcap");
                File.WriteAllLines(capture,
                [
                    """{"kind":"observer_started","utc":"2026-12-12T00:00:00.000Z"}""",
                    """{"kind":"observer_stopped","utc":"2026-12-12T00:00:01.000Z","allReceived":true}""",
                ]);
                File.WriteAllText(Path.Combine(d, "ibis-vision-viewer.json"), "{\"autoBallPlacementEnabled\":false}\n");
                var evidence = new WindowsMatchMcapArchiveEvidence();
                if (monitoringStarted) evidence.MarkOfficialPlacementMonitoringStarted();
                WindowsMatchMcapArchive.Write(d, capture, output, evidence);

                using var settings = JsonDocument.Parse(ReadAttachment(File.ReadAllBytes(output), "match-settings.json"));
                var placement = settings.RootElement.TryGetProperty("duck_placement", out var status);
                Assert.Equal(monitoringStarted, placement);
                if (monitoringStarted) Assert.Equal("not_observed", status.GetString());
            }
            finally { directory.Delete(recursive: true); }
        }
    }

    [Fact]
    public void AbnormalStopPublishesAnExplicitIncompleteArchiveAndPreservesInput()
    {
        var directory = Directory.CreateTempSubdirectory("duck-interrupted-match-mcap");
        try
        {
        var match = directory.FullName;
        var recording = Directory.CreateDirectory(Path.Combine(match, "recording")).FullName;
        var partial = Path.Combine(recording, "match-capture.jsonl.partial");
        File.WriteAllLines(partial,
        [
            """{"kind":"observer_started","utc":"2026-12-12T00:00:00.000Z","feeds":[{"kind":"vision","source":"ssl-vision"}]}""",
            """{"kind":"vision","source":"ssl-vision","receivedUtc":"2026-12-12T00:00:01.000Z","frame":101,"payloadBase64":"AQID"}""",
            """{"kind":"vision","source":"ssl-vision","receivedUtc":"2026-12-12T00:00:01.100Z","frame":202,"payloadBase64":"BAUG"}""",
            """{"kind":"observer_failed","utc":"2026-12-12T00:00:02.000Z","failureType":"IOException","error":"recording stopped during shutdown"}""",
        ]);
        File.WriteAllText(Path.Combine(match, "windows-match-result.json"), """{"status":"maximum_duration","failure":"POST_GAME timeout"}""");

        var incomplete = WindowsMatchMcapArchive.FinalizeJsonlCapture(match, new WindowsMatchMcapArchiveEvidence());

        Assert.Equal(Path.Combine(recording, "match-capture.incomplete.mcap"), incomplete);
        Assert.True(File.Exists(partial));
        Assert.False(File.Exists(Path.Combine(recording, "match-capture.jsonl")));
        var bytes = File.ReadAllBytes(incomplete!);
        Assert.Equal(new byte[] { 0x89, 77, 67, 65, 80, 48, 13, 10 }, bytes[..8]);
        Assert.Equal(bytes[..8], bytes[^8..]);
        var messages = ReadMessages(bytes);
        using var manifest = JsonDocument.Parse(Assert.Single(messages.Where(item => item.Channel == 1)).Payload);
        Assert.Equal("incomplete", manifest.RootElement.GetProperty("completionStatus").GetString());
        using var failure = JsonDocument.Parse(Assert.Single(messages.Where(item => HasKind(item.Payload, "observer_failed"))).Payload);
        Assert.Equal("recording stopped during shutdown", failure.RootElement.GetProperty("error").GetString());
        using var interruption = JsonDocument.Parse(Assert.Single(messages.Where(item => HasKind(item.Payload, "observer_interrupted"))).Payload);
        Assert.False(interruption.RootElement.GetProperty("allReceived").GetBoolean());
        Assert.Equal(2, interruption.RootElement.GetProperty("receivedCounts").GetProperty("vision/ssl-vision").GetInt32());
        Assert.Equal(0, interruption.RootElement.GetProperty("receivedCounts").GetProperty("tracker/ibis").GetInt32());
        Assert.Throws<InvalidDataException>(() => RecordingMcapReader.ReadForPlayback(incomplete!));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("missing", 0, false)]
    [InlineData("complete", 1, false)]
    [InlineData("complete", 1, false, true)]
    [InlineData("complete", 1, false, true, "unknown")]
    [InlineData("complete", 1, false, true, "outside")]
    [InlineData("incomplete", 1, true)]
    [InlineData("finalization_failed", 1, false)]
    [InlineData("incomplete", 2, false)]
    [InlineData("missing", 2, false)]
    [InlineData("finalization_failed", 2, false)]
    [InlineData("incomplete", 2, true)]
    public void RequiredCaptureReportsOutcome(string status, int segments, bool truncated, bool monitored = false, string? unassigned = null)
    {
        var root = Directory.CreateTempSubdirectory("duck-required-recording");
        try
        {
            for (var index = 0; index < segments; index++)
            {
                var segment = Directory.CreateDirectory(Path.Combine(root.FullName, "recording", $"segment-{index}"));
                if (status == "missing") continue;
                var partial = truncated && index == 0;
                var source = Path.Combine(segment.FullName, "match-capture.jsonl" + (partial ? ".partial" : ""));
                var rows = new List<string> { """{"kind":"observer_started","utc":"2026-12-12T00:00:00Z"}""" };
                foreach (var (kind, feed) in new[] { ("vision", "ssl-vision"), ("tracker_unparsed", "ibis"),
                             ("tracker_unparsed", "tigers"), ("tracker_unparsed", "er-force"), ("referee", "game-controller") })
                    rows.Add(JsonSerializer.Serialize(new { kind, source = feed, receivedUtc = $"2026-12-12T00:0{index}:01Z", payloadBase64 = "AQID" }));
                if (status == "finalization_failed") rows.Insert(2, "{");
                if (!partial) rows.Add("""{"kind":"observer_stopped","utc":"2026-12-12T00:00:02Z","allReceived":true}""");
                File.WriteAllLines(source, rows.Select(row => row.Replace("T00:00:", $"T00:0{index}:", StringComparison.Ordinal)));
                if (partial) File.AppendAllText(source, "{");
            }

            var evidence = new WindowsMatchMcapArchiveEvidence();
            if (monitored) evidence.MarkOfficialPlacementMonitoringStarted();
            if (unassigned is not null)
                evidence.RecordPlacementSend(new(unassigned, 7, "Blue", 1, 2, "local_send_completed",
                    unassigned == "outside" ? DateTimeOffset.Parse("2026-12-12T01:00:00Z") : null, 1, 0));
            if (segments == 2 && status == "incomplete")
            {
                var time = DateTimeOffset.Parse("2026-12-12T00:00:01Z");
                evidence.RecordPlacementSend(new("observed", 1, "Blue", 1, 2, "local_send_completed", time, 1, 0));
                evidence.RecordPlacementSend(new("outside", 2, "Blue", 1, 2, "local_send_completed", time.AddHours(1), 1, 0));
                evidence.RecordPlacementSend(new("unknown", 3, "Blue", 1, 2, "local_send_completed", null, 1, 0));
            }
            Assert.Equal(status == "complete", WindowsMatchMcapArchive.FinalizeRequiredCapture(
                root.FullName, evidence));
            using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "windows-match-recording-result.json")));
            Assert.Equal(status, result.RootElement.GetProperty("status").GetString());
            if (status == "complete")
            {
                var archive = Assert.Single(Directory.GetFiles(root.FullName, "*.mcap", SearchOption.AllDirectories));
                if (monitored && unassigned is null)
                {
                    using var settings = JsonDocument.Parse(ReadAttachment(File.ReadAllBytes(archive), "match-settings.json"));
                    Assert.Equal("not_observed", settings.RootElement.GetProperty("duck_placement").GetString());
                }
                else
                {
                    Assert.DoesNotContain("duck_placement", Encoding.UTF8.GetString(File.ReadAllBytes(archive)));
                    var sends = result.RootElement.GetProperty("unassignedPlacementSends").EnumerateArray();
                    if (unassigned is null)
                        Assert.Empty(sends);
                    else
                        Assert.Equal(unassigned, Assert.Single(sends).GetProperty("Episode").GetString());
                }
            }
            if (segments == 2 && status == "incomplete")
            {
                Assert.Equal("capture_restarted", result.RootElement.GetProperty("interruptionReason").GetString());
                Assert.Equal(2, result.RootElement.GetProperty("unassignedPlacementSends").GetArrayLength());
                var captures = Directory.GetFiles(root.FullName, "*.mcap", SearchOption.AllDirectories);
                Assert.Equal(2, captures.Length);
                Assert.Single(captures.SelectMany(path => ReadMessages(File.ReadAllBytes(path))), message => message.Channel == 8);
                Assert.Equal(truncated ? 1 : 2, result.RootElement.GetProperty("segments").EnumerateArray()
                    .Count(segment => segment.GetProperty("status").GetString() == "complete"));
                var manifests = captures.SelectMany(path => ReadMessages(File.ReadAllBytes(path)))
                    .Where(message => message.Channel == 1).Select(message => JsonSerializer.Deserialize<JsonElement>(message.Payload)).ToArray();
                Assert.All(manifests, manifest => Assert.Equal("incomplete", manifest.GetProperty("completionStatus").GetString()));
                Assert.Equal(truncated ? 1 : 2, manifests.Count(manifest => manifest.GetProperty("segmentCompletionStatus").GetString() == "complete"));
                foreach (var capture in captures.Where(path => Path.GetFileName(path) == "match-capture.mcap"))
                {
                    var messages = ReadMessages(File.ReadAllBytes(capture));
                    using var interruption = JsonDocument.Parse(Assert.Single(messages,
                        message => HasKind(message.Payload, "capture_incomplete")).Payload);
                    Assert.Equal("capture_restarted", interruption.RootElement.GetProperty("reason").GetString());
                    Assert.Equal("completed", interruption.RootElement.GetProperty("sourceState").GetString());
                }
                Assert.Equal(2, manifests.Select(manifest => manifest.GetProperty("recordingId").GetString()).Distinct().Count());
                Assert.All(manifests, manifest => Assert.Equal(root.Name, manifest.GetProperty("runId").GetString()));
            }
            if (truncated)
            {
                var archives = Directory.GetFiles(root.FullName, "*.incomplete.mcap", SearchOption.AllDirectories);
                Assert.Single(archives);
                foreach (var archive in archives)
                {
                    var messages = ReadMessages(File.ReadAllBytes(archive));
                    using var manifest = JsonDocument.Parse(Assert.Single(messages, message => message.Channel == 1).Payload);
                    Assert.Equal("incomplete", manifest.RootElement.GetProperty("completionStatus").GetString());
                    Assert.Equal("truncated_final_line",
                        manifest.RootElement.GetProperty("segmentInterruptionReason").GetString());
                    using var interrupted = JsonDocument.Parse(Assert.Single(messages, message => HasKind(message.Payload, "observer_interrupted")).Payload);
                    Assert.True(interrupted.RootElement.GetProperty("allReceived").GetBoolean());
                    Assert.Single(messages, message => message.Channel == 2);
                    using var captureStatus = JsonDocument.Parse(Assert.Single(messages,
                        message => message.Channel == 7 && HasKind(message.Payload, "capture_incomplete")).Payload);
                    Assert.Equal(manifest.RootElement.GetProperty("interruptionReason").GetString(),
                        captureStatus.RootElement.GetProperty("reason").GetString());
                }
                if (truncated)
                    Assert.EndsWith("{", File.ReadAllText(Assert.Single(Directory.GetFiles(
                        root.FullName, "*.jsonl.partial", SearchOption.AllDirectories))));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static string ReadText(BinaryReader reader) => Encoding.UTF8.GetString(reader.ReadBytes((int)reader.ReadUInt32()));
    private static HashSet<string> ReadTopics(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new BinaryReader(stream);
        stream.Position = 8;
        var topics = new HashSet<string>(StringComparer.Ordinal);
        while (stream.Position < bytes.Length - 8)
        {
            var opcode = reader.ReadByte();
            var length = checked((long)reader.ReadUInt64());
            var next = stream.Position + length;
            if (opcode == 4)
            {
                _ = reader.ReadUInt16();
                _ = reader.ReadUInt16();
                topics.Add(ReadText(reader));
            }
            stream.Position = next;
        }
        return topics;
    }

    private static List<(ushort Channel, byte[] Payload, ulong LogTime)> ReadMessages(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new BinaryReader(stream);
        stream.Position = 8;
        var messages = new List<(ushort Channel, byte[] Payload, ulong LogTime)>();
        while (stream.Position < bytes.Length - 8)
        {
            var opcode = reader.ReadByte();
            var length = checked((long)reader.ReadUInt64());
            var next = stream.Position + length;
            if (opcode == 5)
            {
                var channel = reader.ReadUInt16();
                _ = reader.ReadUInt32();
                var logTime = reader.ReadUInt64();
                _ = reader.ReadUInt64();
                messages.Add((channel, reader.ReadBytes(checked((int)length - 22)), logTime));
            }
            stream.Position = next;
        }
        return messages;
    }
    private static byte[] ReadAttachment(byte[] bytes, string expectedName)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new BinaryReader(stream);
        stream.Position = 8;
        while (stream.Position < bytes.Length - 8)
        {
            var opcode = reader.ReadByte();
            var length = checked((long)reader.ReadUInt64());
            var next = stream.Position + length;
            if (opcode == 9)
            {
                _ = reader.ReadUInt64(); _ = reader.ReadUInt64();
                var name = ReadText(reader);
                _ = ReadText(reader);
                var payload = reader.ReadBytes((int)reader.ReadUInt64());
                if (name == expectedName) return payload;
            }
            stream.Position = next;
        }
        throw new InvalidDataException($"Missing MCAP attachment {expectedName}.");
    }
    private static ulong McapTimestamp(DateTimeOffset utc) =>
        checked((ulong)(utc.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
    private static bool HasKind(byte[] payload, string expected)
    {
        if (payload.Length == 0) return false;
        using var json = JsonDocument.Parse(payload);
        return json.RootElement.TryGetProperty("kind", out var kind) && kind.GetString() == expected;
    }
}
