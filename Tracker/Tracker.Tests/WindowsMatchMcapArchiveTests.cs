using System.Text;
using System.Text.Json;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

public sealed class WindowsMatchMcapArchiveTests
{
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
            WindowsMatchMcapArchive.Write(d, file, mcap);
            var bytes = File.ReadAllBytes(mcap);
            Assert.Equal(new byte[] { 0x89, 77, 67, 65, 80, 48, 13, 10 }, bytes[..8]);
            Assert.Equal(bytes[..8], bytes[^8..]);
            using var stream = new MemoryStream(bytes);
            using var reader = new BinaryReader(stream);
            stream.Position = 8;
            var attachments = new Dictionary<string, byte[]>();
            List<ushort> messages = [];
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
                    attachments[name] = reader.ReadBytes((int)reader.ReadUInt64());
                }
                if (opcode == 5) messages.Add(reader.ReadUInt16());
                stream.Position = next;
            }
            using var settings = JsonDocument.Parse(attachments["match-settings.json"]);
            Assert.Equal(45, settings.RootElement.GetProperty("half_seconds").GetInt32());
            Assert.Equal(2, settings.RootElement.GetProperty("halftime_seconds").GetInt32());
            Assert.False(settings.RootElement.GetProperty("viewer_auto_placement").GetBoolean());
            Assert.Contains("half-duration: 45s", Encoding.UTF8.GetString(attachments["ssl-game-controller.yaml"]));
            Assert.Contains((ushort)4, messages); // TIGERs.
            Assert.Contains((ushort)6, messages); // Referee.
        }
        finally { directory.Delete(recursive: true); }
    }
    private static string ReadText(BinaryReader reader) => Encoding.UTF8.GetString(reader.ReadBytes((int)reader.ReadUInt32()));
}
