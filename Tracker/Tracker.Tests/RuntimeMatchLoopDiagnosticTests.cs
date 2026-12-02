using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;
using Fizzy.McapSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

public sealed class RuntimeMatchLoopDiagnosticTests
{
    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public async Task RuntimeHostWritesLoopRecordIntoItsMcapAndReadsItBack(string decision)
    {
        var directory = Directory.CreateTempSubdirectory("duck-loop-mcap-");
        var port = ReservePort();
        const string token = "test-only-loop-token";
        const string runId = "loop-test-run";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Testing:Mode"] = "base",
            ["Testing:ContainerMode"] = "false",
            ["Testing:Diagnostics:Http:Port"] = port.ToString(),
            ["Testing:Diagnostics:MatchLoop:Enabled"] = "true",
            ["Testing:Diagnostics:MatchLoop:Token"] = token,
            ["Testing:Diagnostics:MatchLoop:RunId"] = runId,
        }).Build();
        var provider = new McapDiagnosticsLoggerProvider(directory.FullName);
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(provider));
        var service = new RuntimeVisionDiagnosticsHttpService(
            new RuntimeVisionReceiverDiagnostics(), new TrackedSnapshotStore(), configuration,
            loggerFactory.CreateLogger<RuntimeVisionDiagnosticsHttpService>(), new McapHostExecutionFailure());

        try
        {
            await service.StartAsync(CancellationToken.None);
            using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var healthUri = new Uri($"http://127.0.0.1:{port}/health/vision");
            await WaitForHealthAsync(probe, healthUri);

            var record = JsonSerializer.Deserialize<RefereeLoopDecisionRecord>(
                $$"""{"loopName":"continuation","iteration":9,"decision":"{{decision}}"}""",
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(record);
            await using (var sender = new RuntimeMatchLoopDiagnosticSender(
                             new Uri($"http://127.0.0.1:{port}/"), runId, token))
            {
                Assert.True(sender.TryEnqueue(record));
                await sender.CompleteAsync(TimeSpan.FromSeconds(5));
                Assert.Equal((1L, 0L, 0L), sender.Snapshot());
            }

            // The match outcome is independent from RuntimeHost's successful MCAP completion.
            await service.StopAsync(CancellationToken.None);
            provider.Complete(hostSucceeded: true);

            var path = Assert.Single(Directory.GetFiles(directory.FullName, "*.mcap"));
            var messages = new McapReaderFactory(path).ReadMessages(
                new McapMessageFilter { Topic = "/diagnostics" });
            var loopMessage = Assert.Single(messages.Select(message =>
            {
                using var candidate = JsonDocument.Parse(Encoding.UTF8.GetString(message.Data));
                var text = candidate.RootElement.GetProperty("message").GetString() ?? string.Empty;
                return (Message: message, Text: text);
            }), item => item.Text.Contains("MATCH_LOOP_DIAGNOSTIC", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(loopMessage.Message.Data));
            var text = document.RootElement.GetProperty("message").GetString();
            Assert.Contains("MATCH_LOOP_DIAGNOSTIC", text, StringComparison.Ordinal);
            Assert.Contains("\"loopName\":\"continuation\"", text, StringComparison.Ordinal);
            Assert.Contains("\"iteration\":9", text, StringComparison.Ordinal);
            Assert.Contains(decision, text, StringComparison.Ordinal);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            provider.Dispose();
            directory.Delete(recursive: true);
        }
    }

    private static async Task WaitForHealthAsync(HttpClient client, Uri uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                using var response = await client.GetAsync(uri, timeout.Token);
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(25, timeout.Token);
        }
    }

    private static int ReservePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}
