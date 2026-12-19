using System.Text.Json;
using Duck.Testing.AppHost;
using Fizzy.McapSharp;

namespace Tracker.Tests;

/// <summary>初回キックオフの判断を、コンソールなしで確定MCAPから再読できることを確認します。</summary>
public sealed class InitialKickoffMcapTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>新しい判断欄のない旧形式は、期限切れにも送信成功にもならないことを確認します。</summary>
    [Fact]
    public void HistoricKickoffSummaryDoesNotProveExtensionOrExpiry()
    {
        Assert.Null(ReadArchive("""{"status":"passed","kickoffSummary":{"normalStartSend":"send_completed_locally"}}"""));
    }

    internal static InitialKickoffTrace? RoundTrip(WindowsMatchKickoffSummary? summary) =>
        ReadArchive(JsonSerializer.Serialize(new { kickoffSummary = summary }, Web));

    private static InitialKickoffTrace? ReadArchive(string result)
    {
        var dir = Directory.CreateTempSubdirectory("duck-kickoff-evidence-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "windows-match-result.json"), result);
            var capture = Path.Combine(dir, "capture.jsonl");
            File.WriteAllLines(capture, [
                """{"kind":"observer_started","utc":"2026-01-01T00:00:00Z"}""",
                """{"kind":"observer_stopped","utc":"2026-01-01T00:00:21Z","allReceived":true}""",
            ]);
            var mcap = Path.Combine(dir, "match-capture.mcap");
            WindowsMatchMcapArchive.Write(dir, capture, mcap, new WindowsMatchMcapArchiveEvidence());
            var attachments = new McapReaderFactory(mcap).ReadAttachments();
            var saved = Assert.Single(attachments.Where(item => item.Name == "windows-match-result.json"));
            using var json = JsonDocument.Parse(saved.Data);
            if (!json.RootElement.GetProperty("kickoffSummary").TryGetProperty("preparation", out var preparation))
                return null;
            var trace = preparation.Deserialize<InitialKickoffTrace>(Web);
            Assert.NotNull(trace);
            Assert.Equal(trace.Decision, preparation.GetProperty("decision").GetString());
            return trace;
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
