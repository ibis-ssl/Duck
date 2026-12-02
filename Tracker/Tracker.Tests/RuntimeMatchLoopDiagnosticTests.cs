using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Duck.Testing.RefereeDriver;
using Duck.Testing.AppHost;
using Fizzy.McapSharp;
using Microsoft.Extensions.Logging;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

public sealed class RuntimeMatchLoopDiagnosticTests
{
    [Fact]
    public void UnrepresentableTypedTimesAreRejectedWithoutBlockingOrdinaryMcapCompletion()
    {
        var directory = Directory.CreateTempSubdirectory("duck-loop-time-range-");
        var provider = new McapDiagnosticsLoggerProvider(directory.FullName);
        Assert.False(string.IsNullOrWhiteSpace(provider.WriterGeneration));
        try
        {
            var payload = Encoding.UTF8.GetBytes("{}");
            Assert.False(provider.TryWriteMatchLoopDiagnostic(payload, DateTimeOffset.MinValue));
            Assert.False(provider.TryWriteMatchLoopDiagnostic(payload, DateTimeOffset.MaxValue));

            provider.CreateLogger("RuntimeHost.Tests").LogInformation("ordinary diagnostic after rejected typed times");
            provider.Complete(hostSucceeded: true);

            var path = Assert.Single(Directory.GetFiles(directory.FullName, "*.mcap"));
            var reader = new McapReaderFactory(path);
            Assert.NotEmpty(reader.ReadMessages(new McapMessageFilter { Topic = "/diagnostics" }));
            Assert.Empty(reader.ReadMessages(new McapMessageFilter { Topic = "/duck/match/loop_diagnostic" }));
        }
        finally
        {
            provider.Dispose();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public void TypedLoopAndOutcomeRecordsReadBackFromOneMcap(string matchOutcome)
    {
        var directory = Directory.CreateTempSubdirectory("duck-loop-mcap-");
        const string runId = "loop-test-run";
        var observedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        var provider = new McapDiagnosticsLoggerProvider(directory.FullName);
        var record = JsonSerializer.Deserialize<RefereeLoopDecisionRecord>(
            $$"""{"loopName":"continuation","iteration":9,"startedAtUtc":"{{observedAtUtc:O}}","completedAtUtc":"{{observedAtUtc.AddMilliseconds(5):O}}","observedTimestamps":{"udpReceivedAtUtc":"{{observedAtUtc:O}}","apiAcquiredAtUtc":null},"decision":"continue_no_action_selected"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(record);

        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var loopEvent = new
            {
                schemaVersion = 1,
                kind = "loop",
                runId,
                loopName = record.LoopName,
                iteration = record.Iteration,
                matchOutcome = "in_progress",
                observedAtUtc,
                record,
            };
            var loopBytes = JsonSerializer.SerializeToUtf8Bytes(loopEvent, options);
            using var loopJson = JsonDocument.Parse(loopBytes);
            Assert.Equal(RuntimeVisionDiagnosticsHttpService.MatchLoopWriteResult.Written,
                RuntimeVisionDiagnosticsHttpService.WriteMatchLoopEvent(
                    loopJson.RootElement, runId, loopBytes, provider, out var capturedAt));
            Assert.Equal(observedAtUtc, capturedAt);
            Assert.Equal(RuntimeVisionDiagnosticsHttpService.MatchLoopWriteResult.Duplicate,
                RuntimeVisionDiagnosticsHttpService.WriteMatchLoopEvent(
                    loopJson.RootElement, runId, loopBytes, provider, out _));
            var receiptId = new MatchLoopRecordId(runId, record.LoopName, record.Iteration);
            Assert.True(provider.TryGetMatchLoopRecordReceipt(receiptId, out var acceptedPayloadSha256));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(loopBytes)), acceptedPayloadSha256);
            Assert.False(provider.TryGetMatchLoopRecordReceipt(
                receiptId with { Iteration = receiptId.Iteration + 1 }, out _));

            var conflictingLoopEvent = new
            {
                schemaVersion = 1,
                kind = "loop",
                runId,
                loopName = record.LoopName,
                iteration = record.Iteration,
                matchOutcome = "in_progress",
                observedAtUtc,
                record = record with { Decision = "conflicting_payload" },
            };
            var conflictingLoopBytes = JsonSerializer.SerializeToUtf8Bytes(conflictingLoopEvent, options);
            using var conflictingLoopJson = JsonDocument.Parse(conflictingLoopBytes);
            Assert.Equal(RuntimeVisionDiagnosticsHttpService.MatchLoopWriteResult.Conflict,
                RuntimeVisionDiagnosticsHttpService.WriteMatchLoopEvent(
                    conflictingLoopJson.RootElement, runId, conflictingLoopBytes, provider, out _));

            var outcomeEvent = new
            {
                schemaVersion = 1,
                kind = "match_outcome",
                runId,
                loopName = (string?)null,
                iteration = (long?)null,
                matchOutcome,
                observedAtUtc = DateTimeOffset.UtcNow,
                record = (object?)null,
            };
            var outcomeBytes = JsonSerializer.SerializeToUtf8Bytes(outcomeEvent, options);
            using var outcomeJson = JsonDocument.Parse(outcomeBytes);
            Assert.Equal(RuntimeVisionDiagnosticsHttpService.MatchLoopWriteResult.Written,
                RuntimeVisionDiagnosticsHttpService.WriteMatchLoopEvent(
                    outcomeJson.RootElement, runId, outcomeBytes, provider, out _));

            provider.CreateLogger("RuntimeHost.Tests").LogInformation("ordinary diagnostic log remains available");
            provider.Complete(hostSucceeded: true);

            var path = Assert.Single(Directory.GetFiles(directory.FullName, "*.mcap"));
            var reader = new McapReaderFactory(path);
            Assert.NotEmpty(reader.ReadMessages(new McapMessageFilter { Topic = "/diagnostics" }));
            var typedMessages = reader.ReadMessages(new McapMessageFilter { Topic = "/duck/match/loop_diagnostic" }).ToArray();
            Assert.Equal(2, typedMessages.Length);
            Assert.All(typedMessages, message => Assert.Equal("duck.match.LoopDiagnostic", message.Channel.Schema?.Name));

            var loopMessage = Assert.Single(typedMessages, message =>
            {
                using var candidate = JsonDocument.Parse(Encoding.UTF8.GetString(message.Data));
                return candidate.RootElement.GetProperty("kind").GetString() == "loop";
            });
            using var loopDocument = JsonDocument.Parse(Encoding.UTF8.GetString(loopMessage.Data));
            var loop = loopDocument.RootElement;
            Assert.Equal(runId, loop.GetProperty("runId").GetString());
            Assert.Equal("continuation", loop.GetProperty("loopName").GetString());
            Assert.Equal(9, loop.GetProperty("iteration").GetInt64());
            Assert.Equal(observedAtUtc, loop.GetProperty("observedAtUtc").GetDateTimeOffset());
            Assert.Equal(observedAtUtc, FromMcapTime(loopMessage.LogTime));
            Assert.True(loopMessage.PublishTime >= loopMessage.LogTime);
            Assert.Equal("in_progress", loop.GetProperty("matchOutcome").GetString());

            var outcomeMessage = Assert.Single(typedMessages, message =>
            {
                using var candidate = JsonDocument.Parse(Encoding.UTF8.GetString(message.Data));
                return candidate.RootElement.GetProperty("kind").GetString() == "match_outcome";
            });
            using var outcomeDocument = JsonDocument.Parse(Encoding.UTF8.GetString(outcomeMessage.Data));
            Assert.Equal(runId, outcomeDocument.RootElement.GetProperty("runId").GetString());
            Assert.Equal(matchOutcome, outcomeDocument.RootElement.GetProperty("matchOutcome").GetString());
        }
        finally
        {
            provider.Dispose();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("passed", "match_completed")]
    [InlineData("start_failed", "match_start_failed")]
    public void CompletedMatchMcapReadbackVerifiesOutcomeAndLedger(string status, string expectedOutcome)
    {
        using var fixture = CreateMatchRecordingFixture(status, writeLoopRecord: true);
        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId);

        Assert.True(result.Passed, string.Join("; ", result.Errors));
        Assert.Equal(1, result.VerifiedLoopRecords);
        Assert.Equal(1, result.VerifiedOutcomeRecords);
        Assert.Equal(expectedOutcome, fixture.ExpectedOutcome);
    }

    [Fact]
    public void CompletedMcapFromDifferentRunIsNotAcceptedAsEvidence()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            mcapRunId: "different-run");

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("runId", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CompletedMcapFromDifferentWriterGenerationIsNotAcceptedAsEvidence()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            deliveryWriterGeneration: "different-writer-generation");

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("writer generation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CompletedMcapMissingRequiredTailIsNotAcceptedAsEvidence()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: false);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("missing ledger record", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains("latestAttempt", StringComparison.Ordinal));
    }

    [Fact]
    public void CompletedMcapMissingTerminalOutcomeIsNotAcceptedAsEvidence()
    {
        using var fixture = CreateMatchRecordingFixture("start_failed", writeLoopRecord: true,
            writeOutcomeRecord: false);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("terminal outcome", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LauncherReadbackAddsSeparateVerdictAndPreservesMatchStatus()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true);
        var resultPath = Path.Combine(fixture.DirectoryPath, "windows-match-result.json");
        await File.WriteAllBytesAsync(resultPath, JsonSerializer.SerializeToUtf8Bytes(fixture.Result.RootElement));

        var report = await MatchLoopRecordingVerifier.VerifyAndPersistAsync(
            fixture.DirectoryPath, resultPath, fixture.RunId);

        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
        Assert.True(report.Passed, string.Join("; ", report.Errors));
        Assert.Equal("passed", saved.RootElement.GetProperty("status").GetString());
        Assert.True(saved.RootElement.GetProperty("loopDiagnosticRecording").GetProperty("passed").GetBoolean());
    }

    private static MatchRecordingFixture CreateMatchRecordingFixture(string status, bool writeLoopRecord,
        string? mcapRunId = null, bool writeOutcomeRecord = true, string? deliveryWriterGeneration = null)
    {
        var directory = Directory.CreateTempSubdirectory("duck-loop-verification-");
        var runId = "expected-loop-verification-run";
        var writerRunId = mcapRunId ?? runId;
        var provider = new McapDiagnosticsLoggerProvider(directory.FullName, matchLoopRunId: writerRunId);
        var observedAt = DateTimeOffset.UtcNow.AddSeconds(-2);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            kind = "loop",
            runId = writerRunId,
            loopName = "continuation",
            iteration = 7,
            matchOutcome = "in_progress",
            observedAtUtc = observedAt,
            record = new { decision = "continue_no_action_selected" },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (writeLoopRecord)
            Assert.True(provider.TryWriteMatchLoopDiagnostic(payload, observedAt));
        var expectedOutcome = status == "passed" ? "match_completed" : "match_start_failed";
        var outcomeObservedAt = DateTimeOffset.UtcNow;
        var outcomeBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            kind = "match_outcome",
            runId = writerRunId,
            loopName = (string?)null,
            iteration = (long?)null,
            matchOutcome = expectedOutcome,
            observedAtUtc = outcomeObservedAt,
            record = (object?)null,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (writeOutcomeRecord)
            Assert.True(provider.TryWriteMatchLoopDiagnostic(outcomeBytes, outcomeObservedAt));
        provider.Complete(hostSucceeded: true);

        var recordHash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var resultJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            status,
            runId,
            kickoff = status == "passed" ? new { atUtc = observedAt } : null,
            loopDiagnosticDelivery = new
            {
                writerGeneration = deliveryWriterGeneration ?? provider.WriterGeneration,
                enqueued = 1,
                rejected = 0,
                deliveryFailures = 0,
                records = new[]
                {
                    new { runId, loopName = "continuation", iteration = 7L,
                        payloadSha256 = recordHash, state = "accepted", attempts = 1,
                        lastHttpStatus = 200, resolution = (string?)null },
                },
                conflicts = Array.Empty<object>(),
                latestAttempt = new { runId, loopName = "continuation", iteration = 7L, payloadSha256 = recordHash },
                latestValidObservation = new { runId, loopName = "continuation", iteration = 7L, payloadSha256 = recordHash },
                latestAttemptUnsendable = false,
                latestValidObservationUnsendable = false,
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new MatchRecordingFixture(directory, JsonDocument.Parse(resultJson), runId, expectedOutcome);
    }

    private sealed class MatchRecordingFixture(DirectoryInfo directory, JsonDocument result, string runId,
        string expectedOutcome) : IDisposable
    {
        public string DirectoryPath { get; } = directory.FullName;
        public JsonDocument Result { get; } = result;
        public string RunId { get; } = runId;
        public string ExpectedOutcome { get; } = expectedOutcome;

        public void Dispose()
        {
            Result.Dispose();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void LedgerCapacityRefusesTheTypedRecordButKeepsOrdinaryDiagnosticsWritable()
    {
        var directory = Directory.CreateTempSubdirectory("duck-loop-ledger-capacity-");
        var provider = new McapDiagnosticsLoggerProvider(directory.FullName);
        try
        {
            var oversizedPayload = new byte[8 * 1024 * 1024 + 1];
            var result = provider.TryWriteMatchLoopRecord(
                new MatchLoopRecordId("capacity-test-run", "continuation", 1),
                oversizedPayload, DateTimeOffset.UtcNow);
            Assert.Equal(MatchLoopRecordWriteResult.CapacityExceeded, result);

            provider.CreateLogger("RuntimeHost.Tests").LogInformation("ordinary diagnostic after typed ledger limit");
            provider.Complete(hostSucceeded: true);

            var path = Assert.Single(Directory.GetFiles(directory.FullName, "*.mcap"));
            var reader = new McapReaderFactory(path);
            Assert.NotEmpty(reader.ReadMessages(new McapMessageFilter { Topic = "/diagnostics" }));
            Assert.Empty(reader.ReadMessages(new McapMessageFilter { Topic = "/duck/match/loop_diagnostic" }));
        }
        finally
        {
            provider.Dispose();
            directory.Delete(recursive: true);
        }
    }

    private static DateTimeOffset FromMcapTime(ulong nanoseconds) =>
        DateTimeOffset.UnixEpoch.AddTicks(checked((long)(nanoseconds / 100)));
}
