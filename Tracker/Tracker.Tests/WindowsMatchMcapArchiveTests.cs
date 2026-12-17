using System.Text;
using System.Text.Json;
using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using Tracker.Diagnostics.Mcap;
using RefCommand = Referee.Types.Command;

namespace Tracker.Tests;

/// <summary>Windows での試合録画の確定、再生用データと設定の保存、不完全な録画の扱いを検証します。</summary>
public sealed class WindowsMatchMcapArchiveTests
{
    /// <summary>得点後の送信、中央の観測、キックオフ、時計の再進行はそれぞれ録画で確認できた時刻だけを残します。</summary>
    [Theory]
    [InlineData("restart", 30, true, true, false)]
    [InlineData("retry", 30, true, true, false)]
    [InlineData("clock_paused", 30, true, false, false)]
    [InlineData("still_outside", null, true, true, false)]
    [InlineData("repeated_capture", null, true, true, false)]
    [InlineData("other_camera", null, true, true, false)]
    [InlineData("official_placement", 30, false, false, false)]
    [InlineData("wrong_team", 30, false, false, false)]
    [InlineData("no_restart", 30, false, false, false)]
    [InlineData("start_before_center", null, true, true, false)]
    [InlineData("start_before_center", null, true, true, true)]
    [InlineData("start_after_center", 30, true, true, false)]
    [InlineData("start_after_center", 30, true, true, true)]
    [InlineData("start_at_center", null, true, true, false)]
    [InlineData("start_at_center", null, true, true, true)]
    [InlineData("placement_before_center", null, false, false, false)]
    [InlineData("placement_before_center", null, false, false, true)]
    [InlineData("old_capture", null, true, true, false)]
    [InlineData("old_capture", null, true, true, true)]
    [InlineData("recovers_after_old_capture", 32, true, true, false)]
    [InlineData("recovers_after_old_capture", 32, true, true, true)]
    public void GoalCenterEvidenceSeparatesPositionAndRestart(
        string scenario, int? centerAt, bool restarted, bool advancing, bool swapRows)
    {
        var directory = Directory.CreateTempSubdirectory("duck-match-goal");
        try
        {
            var sent = DateTimeOffset.Parse("2026-12-12T00:13:38.151Z");
            var capture = Path.Combine(directory.FullName, "capture.jsonl");
            var output = Path.Combine(directory.FullName, "capture.mcap");
            var stop = new RefereeCommandSnapshot(RefCommand.Stop, 21, "Crane", Referee.Types.Stage.NormalFirstHalf,
                1000, 1, 0, RefCommand.PrepareKickoffYellow, 0, 0, CommandTimestamp: 900, BlueTeamName: "Blue", SourceIdentifier: "gc");
            var evidence = new WindowsMatchMcapArchiveEvidence();
            evidence.RecordPlacementSend(new("goal:gc:21:900", 21, "GOAL_CENTER", 0, 0,
                "local_send_completed", sent, 15, 0) { GoalStop = stop });
            if (scenario == "retry")
                evidence.RecordPlacementSend(new("goal:gc:21:900", 21, "GOAL_CENTER", 0, 0,
                    "local_send_completed", sent.AddMilliseconds(22), 15, 0) { GoalStop = stop with { PacketTimestamp = 1020 } });
            var packets = new List<(string Kind, int Milliseconds, string Row)>();
            var oldCapture = scenario is "old_capture" or "recovers_after_old_capture";
            var startAt = scenario switch
            {
                "start_before_center" => 29, "start_at_center" => 30, "start_after_center" => 31, _ => 50,
            };
            var prepareAt = startAt < 50 ? 20 : 40;
            Vision(-1, 0, oldCapture ? 100 : 39, 0);
            Command(10, RefCommand.Stop, 21);
            Vision(15, 0, oldCapture ? 97 : 40, 3000);
            Vision(30, scenario == "other_camera" ? 1u : 0u, oldCapture ? 98 : scenario == "repeated_capture" ? 40 : 41,
                scenario == "still_outside" ? 151 : 150);
            if (oldCapture) Vision(31, 0, 101, 149);
            if (scenario == "recovers_after_old_capture") Vision(32, 0, 102, 149);
            if (scenario == "official_placement") Command(35, RefCommand.BallPlacementBlue, 22);
            if (scenario == "placement_before_center") Command(29, RefCommand.BallPlacementBlue, 22);
            if (scenario != "no_restart")
            {
                Command(prepareAt, scenario == "wrong_team" ? RefCommand.PrepareKickoffBlue : RefCommand.PrepareKickoffYellow, 22);
                Command(startAt, RefCommand.NormalStart, 23);
                Command(60, RefCommand.NormalStart, 23, scenario == "clock_paused" ? 5_000_000 : 4_990_000);
            }
            Vision(70, 0, 42, 0);
            var ordered = packets.OrderBy(p => p.Milliseconds).ToArray();
            if (swapRows)
            {
                var indices = oldCapture ? (("vision", -1), ("vision", 15)) :
                    (("vision", 30), ("referee", scenario == "placement_before_center" ? 29 : startAt));
                var first = Find(indices.Item1);
                var second = Find(indices.Item2);
                (ordered[first], ordered[second]) = (ordered[second], ordered[first]);
            }
            File.WriteAllLines(capture,
            [
                JsonSerializer.Serialize(new { kind = "observer_started", utc = sent.AddSeconds(-1) }),
                .. ordered.Select(p => p.Row),
                JsonSerializer.Serialize(new { kind = "observer_stopped", utc = sent.AddSeconds(1), allReceived = true }),
            ]);
            WindowsMatchMcapArchive.Write(directory.FullName, capture, output, evidence);
            var bytes = File.ReadAllBytes(output);
            Assert.Equal(ordered.Select(packet => packet.Row),
                ReadMessages(bytes).Where(message => message.Channel is 2 or 6)
                    .Select(message => Encoding.UTF8.GetString(message.Payload)));
            using var attachment = JsonDocument.Parse(ReadAttachment(bytes, "goal-center-observations.json"));
            var goal = Assert.Single(attachment.RootElement.EnumerateArray());
            Assert.Equal(sent, goal.GetProperty("sentAtUtc").GetDateTimeOffset());
            Assert.Equal(scenario == "retry" ? new[] { sent, sent.AddMilliseconds(22) } : [sent],
                goal.GetProperty("sendTimesUtc").EnumerateArray().Select(t => t.GetDateTimeOffset()));
            var position = goal.GetProperty("centerObserved");
            Assert.Equal(centerAt.HasValue, position.ValueKind == JsonValueKind.Object);
            if (centerAt is { } ms) Assert.Equal(sent.AddMilliseconds(ms), position.GetProperty("receivedAtUtc").GetDateTimeOffset());
            AssertTime("prepareKickoffAtUtc", restarted, prepareAt);
            AssertTime("normalStartAtUtc", restarted, startAt);
            AssertTime("clockAdvancedAtUtc", advancing, 60);

            int Find((string Kind, int Milliseconds) key) =>
                Array.FindIndex(ordered, packet => (packet.Kind, packet.Milliseconds) == key);
            void AssertTime(string field, bool observed, int ms)
            {
                if (observed) Assert.Equal(sent.AddMilliseconds(ms), goal.GetProperty(field).GetDateTimeOffset());
                else Assert.Equal(JsonValueKind.Null, goal.GetProperty(field).ValueKind);
            }
            void Add(string kind, IMessage packet, int ms) => packets.Add((kind, ms, JsonSerializer.Serialize(WindowsMatchRecording.Decode(
                WindowsMatchRecording.Feeds.Single(f => f.Kind == kind), packet.ToByteArray(), sent.AddMilliseconds(ms)))));
            void Vision(int ms, uint camera, double time, float x) => Add("vision", new SSL_WrapperPacket
            {
                Detection = new() { CameraId = camera, FrameNumber = (uint)time, TCapture = time,
                    Balls = { new SSL_DetectionBall { X = x, Y = 0 } } },
            }, ms);
            void Command(int ms, RefCommand command, uint counter, long left = 5_000_000) => Add("referee", new Referee
            {
                SourceIdentifier = "gc", Stage = Referee.Types.Stage.NormalFirstHalf, StageTimeLeft = left,
                PacketTimestamp = 1000 + (ulong)ms, Command = command, CommandCounter = counter,
                CommandTimestamp = counter == 21 ? 900UL : 1000 + (ulong)counter, NextCommand = RefCommand.PrepareKickoffYellow,
                Blue = new() { Name = "Blue", Score = 1 }, Yellow = new() { Name = "Crane", Score = 0 },
            }, ms);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>配置指令や開始が送信完了より先に届いても、その後の中央観測は含めません。</summary>
    [Theory]
    [InlineData(-2, "current", null)]
    [InlineData(0, "current", null)]
    [InlineData(1, "current", null)]
    [InlineData(22, "current", 21)]
    [InlineData(-2, "older_packet", 21)]
    [InlineData(-2, "older_counter", 21)]
    [InlineData(-2, "older_command_time", 21)]
    [InlineData(-2, "other_controller", 21)]
    [InlineData(-2, "normal_start", null)]
    [InlineData(0, "normal_start", null)]
    [InlineData(1, "normal_start", null)]
    [InlineData(22, "normal_start", 21)]
    public void GoalCenterEvidenceUsesTheStopSnapshotBeforeLocalSendCompletion(
        int boundaryAt, string scenario, int? centerAt)
    {
        var directory = Directory.CreateTempSubdirectory("duck-match-goal-boundary");
        try
        {
            var sent = DateTimeOffset.Parse("2026-12-12T00:13:38.151Z");
            var stop = new RefereeCommandSnapshot(RefCommand.Stop, 21, "Crane", Referee.Types.Stage.NormalFirstHalf,
                1000, 1, 0, RefCommand.PrepareKickoffYellow, 0, 0, CommandTimestamp: 900, BlueTeamName: "Blue", SourceIdentifier: "gc");
            var evidence = new WindowsMatchMcapArchiveEvidence();
            evidence.RecordPlacementSend(new("goal:gc:21:900", 21, "GOAL_CENTER", 0, 0,
                "local_send_completed", sent, 15, 0) { GoalStop = stop });
            var starts = scenario == "normal_start";
            var boundary = starts ? RefCommand.NormalStart : RefCommand.BallPlacementBlue;
            var counter = starts ? 23u : 22u;
            List<(int Milliseconds, string Row)> packets =
            [
                (-80, Command(-80, RefCommand.Stop, 21, 1000, 900)),
                (-5, Vision(-5, 39, 0f)),
                (-3, Vision(-3, 40, 0f)),
                (boundaryAt, Command(boundaryAt, boundary, scenario == "older_counter" ? 20u : counter,
                    scenario == "older_packet" ? 999UL : 1100UL,
                    scenario == "older_command_time" ? 899UL : 1050UL,
                    scenario == "other_controller" ? "other-gc" : "gc")),
                (4, Vision(4, 41, 200f)),
                (21, Vision(21, 42, 150f)),
                (50, Command(50, boundary, counter, 1150, 1050, timeLeft: 4_990_000)),
            ];
            if (starts)
                packets.Add((-40, Command(-40, RefCommand.PrepareKickoffYellow, 22, 1040, 1010)));
            var ordered = packets.OrderBy(packet => packet.Milliseconds).Select(packet => packet.Row).ToArray();
            foreach (var reverseRows in new[] { false, true })
            {
                var capture = Path.Combine(directory.FullName, $"capture-{reverseRows}.jsonl");
                var output = Path.Combine(directory.FullName, $"capture-{reverseRows}.mcap");
                File.WriteAllLines(capture,
                [
                    JsonSerializer.Serialize(new { kind = "observer_started", utc = sent.AddSeconds(-1) }),
                    .. (reverseRows ? ordered.Reverse() : ordered),
                    JsonSerializer.Serialize(new { kind = "observer_stopped", utc = sent.AddSeconds(1), allReceived = true }),
                ]);
                WindowsMatchMcapArchive.Write(directory.FullName, capture, output, evidence);
                using var attachment = JsonDocument.Parse(ReadAttachment(File.ReadAllBytes(output), "goal-center-observations.json"));
                var goal = Assert.Single(attachment.RootElement.EnumerateArray());
                var position = goal.GetProperty("centerObserved");
                if (centerAt is { } ms)
                    Assert.Equal(sent.AddMilliseconds(ms), position.GetProperty("receivedAtUtc").GetDateTimeOffset());
                else
                    Assert.Equal(JsonValueKind.Null, position.ValueKind);
                if (starts)
                {
                    Assert.Equal(sent.AddMilliseconds(-40), goal.GetProperty("prepareKickoffAtUtc").GetDateTimeOffset());
                    Assert.Equal(sent.AddMilliseconds(boundaryAt), goal.GetProperty("normalStartAtUtc").GetDateTimeOffset());
                    Assert.Equal(sent.AddMilliseconds(50), goal.GetProperty("clockAdvancedAtUtc").GetDateTimeOffset());
                }
                else Assert.Equal(JsonValueKind.Null, goal.GetProperty("normalStartAtUtc").ValueKind);
            }

            string Encode(string kind, IMessage packet, int ms) => JsonSerializer.Serialize(WindowsMatchRecording.Decode(
                WindowsMatchRecording.Feeds.Single(f => f.Kind == kind), packet.ToByteArray(), sent.AddMilliseconds(ms)));
            string Vision(int ms, uint frame, float x) => Encode("vision", new SSL_WrapperPacket
            {
                Detection = new() { CameraId = 0, FrameNumber = frame, TCapture = frame,
                    Balls = { new SSL_DetectionBall { X = x, Y = 0 } } },
            }, ms);
            string Command(int ms, RefCommand command, uint counter, ulong packetTime, ulong commandTime,
                string source = "gc", long timeLeft = 5_000_000) =>
                Encode("referee", new Referee
                {
                    SourceIdentifier = source, Stage = Referee.Types.Stage.NormalFirstHalf, StageTimeLeft = timeLeft,
                    PacketTimestamp = packetTime, Command = command, CommandCounter = counter, CommandTimestamp = commandTime,
                    NextCommand = RefCommand.PrepareKickoffYellow,
                    Blue = new() { Name = "Blue", Score = 1 }, Yellow = new() { Name = "Crane", Score = 0 },
                }, ms);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>再生用の記録と試合設定を MCAP に保存し、配置指示の送信を観測しても配置の効果は未確認として区別することを確認します。</summary>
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

    /// <summary>配置監視を開始して送信記録がなければ未観測と記録し、監視自体を始めていなければ項目を省くことを確認します。</summary>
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

    /// <summary>異常停止時には元の未完了ファイルを残して中断理由と受信件数を含む未完了の MCAP を作り、通常再生は拒否することを確認します。</summary>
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

    /// <summary>必須の試合録画の有無や中断・確定失敗を結果ファイルに区別して記録し、完全な録画の場合だけ成功を返すことを確認します。</summary>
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

    private static List<(ushort Channel, byte[] Payload)> ReadMessages(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new BinaryReader(stream);
        stream.Position = 8;
        var messages = new List<(ushort Channel, byte[] Payload)>();
        while (stream.Position < bytes.Length - 8)
        {
            var opcode = reader.ReadByte();
            var length = checked((long)reader.ReadUInt64());
            var next = stream.Position + length;
            if (opcode == 5)
            {
                var channel = reader.ReadUInt16();
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt64();
                _ = reader.ReadUInt64();
                messages.Add((channel, reader.ReadBytes(checked((int)length - 22))));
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
