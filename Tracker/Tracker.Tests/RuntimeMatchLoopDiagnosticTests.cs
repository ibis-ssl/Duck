using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Duck.Testing.RefereeDriver;
using Duck.Testing.AppHost;
using Fizzy.McapSharp;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

public sealed class RuntimeMatchLoopDiagnosticTests
{
    /// <summary>MCAP で表せない診断時刻だけを拒み、通常の診断は保存できることを確認します。</summary>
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

    /// <summary>型付き周回と試合結果を、同じ MCAP から読み戻せることを確認します。</summary>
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

    /// <summary>完成した MCAP の試合終了と送信台帳を照合できることを確認します。</summary>
    [Theory]
    [InlineData("passed", "match_completed")]
    [InlineData("start_failed", "match_start_failed")]
    public void CompletedMatchMcapReadbackVerifiesOutcomeAndLedger(string status, string expectedOutcome)
    {
        using var fixture = CreateMatchRecordingFixture(status, writeLoopRecord: true, finalIteration: 1,
            intermediateDeliveryState: "accepted", writeIntermediateRecord: true, earlierLoopLastIteration: 1,
            intermediateLoopName: "first_kickoff_offer");
        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.True(result.Passed, string.Join("; ", result.Errors));
        Assert.Equal(2, result.VerifiedLoopRecords);
        Assert.Equal(1, result.VerifiedOutcomeRecords);
        Assert.Equal(expectedOutcome, fixture.ExpectedOutcome);
    }

    /// <summary>後半 STOP の引渡しを境に開始失敗と試合中の失敗を分け、MCAP と保存結果を相互に照合する。</summary>
    [Theory]
    [InlineData(false, "match_start_failed", "score_only")]
    [InlineData(true, "match_failed", "score_only")]
    [InlineData(true, "match_failed", "score_and_post_game_transport")]
    public void ScoreVerificationOutcomeUsesAcceptedHandoff(bool accepted, string expected, string scope)
    {
        const string status = "transport_failed";
        Assert.Equal(expected, WindowsDevelopmentMatch.ClassifyLoopMatchOutcome(status, kickoffObtained: false, scoreHandoffAccepted: accepted));
        using var fixture = CreateMatchRecordingFixture(status, writeLoopRecord: true, terminalOutcome: expected);
        var json = WindowsDevelopmentMatch.SerializeMatchResult(fixture.Result.RootElement.GetRawText(), true,
            baselinePacketTimestamp: 42, verifyPostGameTransport: scope == "score_and_post_game_transport", scoreHandoffAccepted: accepted);
        using var result = JsonDocument.Parse(json);
        Assert.True(MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, result.RootElement, fixture.RunId, fixture.McapFileName).Passed);
        var swapped = JsonNode.Parse(json)!.AsObject();
        swapped["scoreHandoffAccepted"] = !accepted;
        using var wrong = JsonDocument.Parse(swapped.ToJsonString());
        Assert.False(MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, wrong.RootElement, fixture.RunId, fixture.McapFileName).Passed);
    }

    /// <summary>別の試合 ID の MCAP を、今の試合の証拠として採用しないことを確認します。</summary>
    [Fact]
    public void CompletedMcapFromDifferentRunIsNotAcceptedAsEvidence()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            mcapRunId: "different-run");

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("runId", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>別の書き込み世代の MCAP を、今の試合の証拠として採用しないことを確認します。</summary>
    [Fact]
    public void CompletedMcapFromDifferentWriterGenerationIsNotAcceptedAsEvidence()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            deliveryWriterGeneration: "different-writer-generation");

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("writer generation", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>必要な末尾が欠けた完成 MCAP を、診断成功として採用しないことを確認します。</summary>
    [Fact]
    public void CompletedMcapMissingRequiredTailIsNotAcceptedAsEvidence()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: false);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("missing accepted ledger record", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains("latestAttempt", StringComparison.Ordinal));
    }

    /// <summary>有効観測が一度もない場合と、あるはずの有効観測が欠けている場合を区別します。</summary>
    [Fact]
    public void NoValidObservationIsDistinctFromMissingDeclaredObservationTail()
    {
        using var noObservation = CreateMatchRecordingFixture("start_failed", writeLoopRecord: true,
            includeLatestValidObservationTail: false, hasLatestValidObservation: false);
        var noObservationResult = MatchLoopRecordingVerifier.Verify(noObservation.DirectoryPath,
            noObservation.Result.RootElement, noObservation.RunId, noObservation.McapFileName);
        Assert.True(noObservationResult.Passed, string.Join("; ", noObservationResult.Errors));

        using var missingTail = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            includeLatestValidObservationTail: false, hasLatestValidObservation: true);
        var missingTailResult = MatchLoopRecordingVerifier.Verify(missingTail.DirectoryPath,
            missingTail.Result.RootElement, missingTail.RunId, missingTail.McapFileName);
        Assert.False(missingTailResult.Passed);
        Assert.Contains(missingTailResult.Errors, error => error.Contains("latestValidObservation", StringComparison.Ordinal));
    }

    /// <summary>周回の試行がない場合と、あるはずの最終試行が欠けている場合を区別します。</summary>
    [Fact]
    public void NoLoopAttemptIsDistinctFromMissingLatestAttemptTail()
    {
        using var noAttempt = CreateMatchRecordingFixture("start_failed", writeLoopRecord: false,
            noLoopAttempts: true);
        var noAttemptResult = MatchLoopRecordingVerifier.Verify(noAttempt.DirectoryPath,
            noAttempt.Result.RootElement, noAttempt.RunId, noAttempt.McapFileName);
        Assert.True(noAttemptResult.Passed, string.Join("; ", noAttemptResult.Errors));

        using var missingTail = CreateMatchRecordingFixture("start_failed", writeLoopRecord: true,
            includeLatestAttemptTail: false, hasLatestAttempt: true);
        var missingTailResult = MatchLoopRecordingVerifier.Verify(missingTail.DirectoryPath,
            missingTail.Result.RootElement, missingTail.RunId, missingTail.McapFileName);
        Assert.False(missingTailResult.Passed);
        Assert.Contains(missingTailResult.Errors, error => error.Contains("latestAttempt", StringComparison.Ordinal));
    }

    /// <summary>周回が存在するのに最終試行なしとする不整合を拒否することを確認します。</summary>
    [Fact]
    public void NullLatestAttemptWithFalsePresenceIsRejectedWhenLoopRecordExists()
    {
        using var fixture = CreateMatchRecordingFixture("start_failed", writeLoopRecord: true,
            includeLatestAttemptTail: false, hasLatestAttempt: false);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("latestAttempt tail is null", StringComparison.Ordinal));
    }

    /// <summary>形の違う送信台帳の行を、例外でなく診断失敗として返すことを確認します。</summary>
    [Fact]
    public void MalformedLedgerRowsReturnDiagnosticFailureInsteadOfThrowing()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true, malformedLedgerRow: true);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("delivery-ledger row", StringComparison.Ordinal));
    }

    /// <summary>送信台帳の項目の型が不正なら、例外でなく診断失敗として返すことを確認します。</summary>
    [Fact]
    public void MalformedLedgerFieldTypeReturnsDiagnosticFailureInsteadOfThrowing()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            malformedLedgerFieldType: true);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("invalid ID, runId, state, or payload hash", StringComparison.Ordinal));
    }

    /// <summary>送信元で同じ ID の内容が競合した場合は、録画の照合を失敗にすることを確認します。</summary>
    [Fact]
    public void LocalIdPayloadConflictFailsRecordingVerification()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            localIdPayloadConflict: true);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("local ID/payload conflict", StringComparison.Ordinal));
    }

    /// <summary>配信台帳と実際の録画の組み合わせから、記録の完全・一部欠落・不整合を判定する。</summary>
    [Theory]
    [InlineData("passed", "accepted", true, "complete", true)]
    [InlineData("passed", "accepted", false, "failed", false)]
    [InlineData("passed", "unknown", true, "complete", true)]
    [InlineData("passed", "unknown", false, "partial", false)]
    [InlineData("passed", "unsent", true, "failed", false)]
    [InlineData("passed", "unsent", false, "partial", false)]
    [InlineData("passed", "rejected", true, "failed", false)]
    [InlineData("passed", "rejected", false, "partial", false)]
    [InlineData("start_failed", "accepted", true, "complete", true)]
    [InlineData("start_failed", "accepted", false, "failed", false)]
    [InlineData("start_failed", "unknown", true, "complete", true)]
    [InlineData("start_failed", "unknown", false, "partial", false)]
    [InlineData("start_failed", "unsent", true, "failed", false)]
    [InlineData("start_failed", "unsent", false, "partial", false)]
    [InlineData("start_failed", "rejected", true, "failed", false)]
    [InlineData("start_failed", "rejected", false, "partial", false)]
    public void DeliveryStateAndMcapPresenceHaveConsistentReadbackVerdict(
        string matchStatus, string deliveryState, bool mcapContainsRecord, string expectedStatus, bool expectedPassed)
    {
        using var fixture = CreateMatchRecordingFixture(matchStatus, writeLoopRecord: true,
            intermediateDeliveryState: deliveryState, writeIntermediateRecord: mcapContainsRecord);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.Equal(expectedPassed, result.Passed);
        Assert.Equal(expectedStatus, result.Status);
        if ((deliveryState is "unsent" or "rejected") && mcapContainsRecord)
            Assert.Contains(result.Errors, error => error.Contains($"marked {deliveryState}", StringComparison.Ordinal));
        if ((deliveryState is "unknown" or "unsent" or "rejected") && !mcapContainsRecord)
            Assert.Contains(result.Errors, error => error.Contains("intermediate records are missing", StringComparison.Ordinal)
                && error.Contains("continuation/1", StringComparison.Ordinal));
    }

    /// <summary>書き手が同じ周回IDの内容不一致を検出したら、録画の有無にかかわらず失敗とする。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedPayloadConflictIsNotAnOrdinaryGap(bool mcapContainsRecord)
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            intermediateDeliveryState: "rejected", writeIntermediateRecord: mcapContainsRecord, rejectedHttpStatus: 409);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Equal("failed", result.Status);
        Assert.Contains(result.Errors, error => error.Contains("ID/payload conflict for 'continuation/1'", StringComparison.Ordinal));
    }

    /// <summary>読み戻す完成ファイルを、起動時に決めた名前だけで特定することを確認します。</summary>
    [Fact]
    public void ReadbackUsesTheLaunchTimeCompletedFileName()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, "duck-match-loop-other-run.mcap");

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("expected completed MCAP file", StringComparison.Ordinal));
    }

    /// <summary>試合結果の終了記録が欠けた完成 MCAP を、診断成功として採用しないことを確認します。</summary>
    [Fact]
    public void CompletedMcapMissingTerminalOutcomeIsNotAcceptedAsEvidence()
    {
        using var fixture = CreateMatchRecordingFixture("start_failed", writeLoopRecord: true,
            writeOutcomeRecord: false);

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);

        Assert.False(result.Passed);
        Assert.Contains(result.Errors, error => error.Contains("terminal outcome", StringComparison.Ordinal));
    }

    /// <summary>二つの記録で同じ周回が欠けても、生成された各ループの範囲と一致しなければ失敗とします。</summary>
    [Theory]
    [InlineData("prefix")]
    [InlineData("middle")]
    [InlineData("suffix")]
    [InlineData("whole_loop")]
    public void ReadbackRejectsUnexplainedGapsInGeneratedRanges(string absent)
    {
        var hasEarlierRow = absent is "middle" or "suffix";
        var finalIteration = absent switch { "prefix" => 7L, "middle" => 3L, _ => 1L };
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            finalIteration: finalIteration,
            intermediateDeliveryState: hasEarlierRow ? "accepted" : null,
            writeIntermediateRecord: hasEarlierRow,
            earlierLoopLastIteration: absent == "suffix" ? 2 : absent == "whole_loop" ? 1 : null,
            intermediateLoopName: absent == "suffix" ? "first_kickoff_offer" : "continuation");

        var result = MatchLoopRecordingVerifier.Verify(fixture.DirectoryPath, fixture.Result.RootElement,
            fixture.RunId, fixture.McapFileName);
        Assert.False(result.Passed);
        Assert.Equal("failed", result.Status);
        Assert.Contains(result.Errors, error => error.Contains(absent is "prefix" or "middle"
            ? "Generated loop range 'continuation'" : "Generated loop range 'first_kickoff_offer'", StringComparison.Ordinal));
    }

    /// <summary>実際の検証コマンドが未確定の補助録画を拒否し、元の試合結果は保つことを確認します。</summary>
    [Theory]
    [InlineData("complete", 0)]
    [InlineData("missing_prefix", 1)]
    [InlineData("skip", 1)]
    [InlineData("missing_record", 1)]
    [InlineData("malformed_record", 1)]
    [InlineData("malformed_loop_name", 1)]
    [InlineData("malformed_iteration", 1)]
    [InlineData("trailing_bytes", 1)]
    [InlineData("interrupted_file", 1)]
    public async Task ReadbackCommandRequiresCompleteRecordingAndPreservesMatchResult(string example, int expectedExit)
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            finalIteration: example == "missing_prefix" ? 7 : null,
            intermediateDeliveryState: example == "skip" ? "unsent" : null,
            editOutcome: example switch
            {
                "missing_record" => outcome => outcome.Remove("record"),
                "malformed_record" => outcome => outcome["record"] = new JsonObject(),
                "malformed_loop_name" => outcome => outcome["loopName"] = "continuation",
                "malformed_iteration" => outcome => outcome["iteration"] = 1,
                _ => null,
            });
        var mcapPath = Path.Combine(fixture.DirectoryPath, fixture.McapFileName);
        if (example is "trailing_bytes" or "interrupted_file") RewriteCompletedTail(mcapPath, example);
        var originalMcap = File.ReadAllBytes(mcapPath);
        var resultPath = Path.Combine(fixture.DirectoryPath, "windows-match-result.json");
        await File.WriteAllTextAsync(resultPath, fixture.Result.RootElement.GetRawText());
        var testAssembly = typeof(RuntimeMatchLoopDiagnosticTests).Assembly.Location;
        var appHost = typeof(WindowsDevelopmentMatch).Assembly.Location;
        var command = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
                "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"),
                appHost, "--verify-match-loop-recording", fixture.DirectoryPath, resultPath, fixture.RunId, fixture.McapFileName })
            command.ArgumentList.Add(argument);
        using var process = Process.Start(command)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        var diagnostic = await stdout;
        Assert.True(process.ExitCode == expectedExit, $"Expected exit {expectedExit}; actual {process.ExitCode}: {diagnostic} {await stderr}");
        using var report = JsonDocument.Parse(diagnostic);
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(resultPath))!.AsObject();
        Assert.True(JsonNode.DeepEquals(saved["loopDiagnosticRecording"], JsonNode.Parse(diagnostic)));
        Assert.Equal(example == "complete" ? "complete" : example == "skip" ? "partial" : "failed",
            report.RootElement.GetProperty("status").GetString());
        saved.Remove("loopDiagnosticRecording");
        Assert.True(JsonNode.DeepEquals(saved, JsonNode.Parse(fixture.Result.RootElement.GetRawText())));
        Assert.Equal(originalMcap, File.ReadAllBytes(mcapPath));
    }

    private static void RewriteCompletedTail(string mcapPath, string example)
    {
        using var stream = File.Open(mcapPath, FileMode.Open, FileAccess.Write);
        if (example == "trailing_bytes")
        {
            stream.Seek(0, SeekOrigin.End);
            stream.Write("stale bytes"u8);
        }
        else stream.SetLength(stream.Length - 8);
    }

    /// <summary>読み戻し結果を専用欄に追加し、既存の試合結果を維持することを確認します。</summary>
    [Fact]
    public async Task LauncherReadbackAddsSeparateVerdictAndPreservesMatchStatus()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true);
        var resultPath = Path.Combine(fixture.DirectoryPath, "windows-match-result.json");
        await File.WriteAllBytesAsync(resultPath, JsonSerializer.SerializeToUtf8Bytes(fixture.Result.RootElement));

        var report = await MatchLoopRecordingVerifier.VerifyAndPersistAsync(
            fixture.DirectoryPath, resultPath, fixture.RunId, fixture.McapFileName);

        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
        Assert.True(report.Passed, string.Join("; ", report.Errors));
        Assert.Equal("passed", saved.RootElement.GetProperty("status").GetString());
        Assert.True(saved.RootElement.GetProperty("loopDiagnosticRecording").GetProperty("passed").GetBoolean());
    }

    /// <summary>
    /// 検証結果を保存できない場合は失敗として返し、既存の試合結果 JSON は書き換えないことを確認する。
    /// </summary>
    [Fact]
    public async Task LauncherReadbackPreservesExistingResultWhenVerdictCannotBeSaved()
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true);
        var resultPath = Path.Combine(fixture.DirectoryPath, "windows-match-result.json");
        var originalResult = JsonSerializer.SerializeToUtf8Bytes(fixture.Result.RootElement);
        await File.WriteAllBytesAsync(resultPath, originalResult);
        Directory.CreateDirectory($"{resultPath}.loop-diagnostic.tmp");

        var report = await MatchLoopRecordingVerifier.VerifyAndPersistAsync(
            fixture.DirectoryPath, resultPath, fixture.RunId, fixture.McapFileName);

        Assert.False(report.Passed);
        Assert.Equal("complete", report.Status);
        Assert.Contains(report.Errors,
            error => error.Contains("could not be added to the existing match result", StringComparison.Ordinal));
        Assert.Equal(originalResult, await File.ReadAllBytesAsync(resultPath));
    }

    /// <summary>
    /// 結果 JSON の観測参照が欠落した場合、検証理由が保存エラーで失われないことを確認する。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LauncherReadbackPreservesMissingObservationReference(bool blockPersistence)
    {
        using var fixture = CreateMatchRecordingFixture("passed", writeLoopRecord: true,
            includeLatestValidObservationTail: false, hasLatestValidObservation: true);
        var resultPath = Path.Combine(fixture.DirectoryPath, "windows-match-result.json");
        var originalResult = JsonSerializer.SerializeToUtf8Bytes(fixture.Result.RootElement);
        await File.WriteAllBytesAsync(resultPath, originalResult);
        if (blockPersistence)
            Directory.CreateDirectory(resultPath + ".loop-diagnostic.tmp");

        var report = await MatchLoopRecordingVerifier.VerifyAndPersistAsync(
            fixture.DirectoryPath, resultPath, fixture.RunId, fixture.McapFileName);

        Assert.False(report.Passed);
        Assert.Contains("latestValidObservation", report.Errors[0], StringComparison.Ordinal);
        if (blockPersistence)
        {
            Assert.Contains("could not be added", report.Errors[^1], StringComparison.Ordinal);
            Assert.Equal(originalResult, await File.ReadAllBytesAsync(resultPath));
        }
        else
        {
            using var saved = JsonDocument.Parse(await File.ReadAllBytesAsync(resultPath));
            var savedErrors = saved.RootElement.GetProperty("loopDiagnosticRecording").GetProperty("errors");
            Assert.Equal(report.Errors.ToArray(), savedErrors.EnumerateArray().Select(error => error.GetString()).ToArray());
        }
    }

    /// <summary>既存の診断を同じ録画から読み戻し、標準試合だけに自動審判を収録する。別試合・別世代や未確定・分断した録画は混ぜない。</summary>
    [Theory]
    [InlineData("passed")]
    [InlineData("kickoff_preparation_failed")]
    [InlineData("foreign_run")]
    [InlineData("foreign_generation")]
    [InlineData("missing_runtime")]
    [InlineData("locked_runtime")]
    [InlineData("corrupt_runtime")]
    [InlineData("missing_prefix")]
    [InlineData("terminal_missing_record")]
    [InlineData("trailing_bytes")]
    [InlineData("interrupted_file")]
    [InlineData("disappears_while_writing")]
    [InlineData("replaced_while_writing")]
    [InlineData("autoref")]
    [InlineData("autoref_locked")]
    [InlineData("autoref_diagnostic")]
    [InlineData("invalid_capture")]
    [InlineData("partial_capture")]
    [InlineData("partial_capture_with_stop")]
    [InlineData("restart")]
    [InlineData("score_verification")]
    public async Task StandardMatchCaptureJoinsOnlyVerifiedRuntimeLoopsWithItsKickoffEvidence(string scenario)
    {
        var status = scenario == "kickoff_preparation_failed" ? scenario : "passed";
        using var runtime = CreateMatchRecordingFixture(status, true,
            mcapRunId: scenario == "foreign_run" ? "other-run" : null,
            deliveryWriterGeneration: scenario == "foreign_generation" ? "other-writer" : null,
            finalIteration: scenario == "missing_prefix" ? 7 : null,
            editOutcome: scenario == "terminal_missing_record" ? outcome => outcome.Remove("record") : null);
        var match = Directory.CreateTempSubdirectory("duck-combined-match-");
        try
        {
            var runtimeDir = Directory.CreateDirectory(Path.Combine(match.FullName, "loop-diagnostics"));
            var originalPath = Path.Combine(runtimeDir.FullName, runtime.McapFileName);
            File.Copy(Path.Combine(runtime.DirectoryPath, runtime.McapFileName), originalPath);
            var original = new McapReaderFactory(originalPath).ReadMessages(new McapMessageFilter { Topic = "/duck/match/loop_diagnostic" }).ToArray();
            var verifyScore = scenario == "score_verification";
            if (verifyScore) File.WriteAllText(Path.Combine(match.FullName, "windows-match-result.json"), "{}");
            var matchResultPath = Path.Combine(match.FullName, verifyScore ? "windows-score-verification-result.json" : "windows-match-result.json");
            var matchResult = runtime.Result.RootElement.GetRawText();
            File.WriteAllText(matchResultPath, matchResult);
            if (scenario == "missing_runtime") File.Delete(originalPath);
            if (scenario == "corrupt_runtime") File.WriteAllBytes(originalPath, [0, 1, 2, 3]);
            if (scenario is "trailing_bytes" or "interrupted_file") RewriteCompletedTail(originalPath, scenario);
            using var runtimeLock = scenario == "locked_runtime"
                ? new FileStream(originalPath, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            var evidence = new WindowsMatchMcapArchiveEvidence { VerifyScore = verifyScore };
            var now = DateTimeOffset.UtcNow;
            var first = now.AddSeconds(-3);
            var gcTimelinePath = Path.Combine(match.FullName, "state-store.json.stream");
            var gcTime = first.AddMilliseconds(100);
            if (scenario is "autoref" or "autoref_locked" or "autoref_diagnostic")
                File.WriteAllLines(gcTimelinePath, [JsonSerializer.Serialize(new
                {
                    timestamp = gcTime,
                    change = new
                    {
                        addPassiveGameEventChange = new
                        {
                            gameEvent = new { type = "BALL_LEFT_FIELD_TOUCH_LINE", origin = new[] { "ER-Force" } }
                        }
                    }
                })]);
            using var gcLock = scenario == "autoref_locked"
                ? new FileStream(gcTimelinePath, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            var calls = 0;
            var visionPayload = new SSL_WrapperPacket { Detection = new SSL_DetectionFrame
                { FrameNumber = 73, CameraId = 1, TCapture = 12.5, TSent = 12.6 } }.ToByteArray();
            var refereePayload = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 7,
                PacketTimestamp = 1234, NextCommand = Referee.Types.Command.PrepareKickoffYellow }.ToByteArray();
            var refs = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 7, PacketTimestamp: 1234,
                NextCommand: Referee.Types.Command.PrepareKickoffYellow) { ReceivedAtTimestamp = 4567 };
            var decisions = new List<RefereeLoopDecisionRecord>();
            var diagnostics = new WindowsMatchStartDiagnostics();
            diagnostics.SetLoopDecisionSink(row => { decisions.Add(row); return true; });
            var error = await Record.ExceptionAsync(() => WindowsDevelopmentMatch.WaitForFirstKickoffOfferAsync(
                (ct, report, _) =>
                {
                    if (++calls == 2 && status != "passed") throw new IOException("read fixture");
                    var state = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE", null,
                        [new("NEXT_COMMAND", "YELLOW", calls == 2 ? "READY_AUTO" : "BLOCKED", false)], "KICKOFF", "YELLOW");
                    report!("received");
                    return Task.FromResult<GameControllerLifecycleApiState?>(new(
                        new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop), state)
                        { ParsedAtUtc = first.AddMilliseconds(calls) });
                }, refs, diagnostics, evidence, CancellationToken.None));
            Assert.Equal(2, calls);
            Assert.Equal(2, decisions.Count);
            if (status == "passed") Assert.Null(error); else Assert.IsType<IOException>(error);
            evidence.RecordOutcome(status, "prepare_kickoff", DateTimeOffset.UtcNow);
            using var replacement = scenario == "replaced_while_writing"
                ? CreateMatchRecordingFixture("kickoff_preparation_failed", true) : null;
            var changedWhileWriting = scenario is "disappears_while_writing" or "replaced_while_writing";
            var changed = false;
            if (changedWhileWriting)
            {
                evidence.AddKickoffOffer(new(3, now, null, new SourceChangeDuringCapture(() =>
                {
                    if (replacement is null) File.Delete(originalPath);
                    else File.Copy(Path.Combine(replacement.DirectoryPath, replacement.McapFileName), originalPath, overwrite: true);
                    changed = true;
                }), false));
            }
            var partial = scenario is "partial_capture" or "partial_capture_with_stop";
            string? partialPath = null;
            byte[]? partialBytes = null;
            var runtimeBytes = partial ? File.ReadAllBytes(originalPath) : null;
            for (var i = 0; i < (scenario == "restart" ? 2 : 1); i++)
            {
                var dir = Directory.CreateDirectory(Path.Combine(match.FullName, "recording", $"segment-{i}"));
                var rows = new List<string> { JsonSerializer.Serialize(new { kind = "observer_started", utc = first }) };
                foreach (var (kind, source) in new[] { ("vision", "ssl-vision"), ("tracker_unparsed", "ibis"),
                    ("tracker_unparsed", "tigers"), ("tracker_unparsed", "er-force"), ("referee", "game-controller") })
                    rows.Add(JsonSerializer.Serialize(new { kind, source, receivedUtc = first.AddMilliseconds(1),
                        payloadBase64 = Convert.ToBase64String(kind == "vision" ? visionPayload : kind == "referee" ? refereePayload : new byte[]{1,2,3}) }));
                if (scenario is not ("invalid_capture" or "partial_capture"))
                    rows.Add(JsonSerializer.Serialize(new { kind = "observer_stopped", utc = now, allReceived = true }));
                var sourcePath = Path.Combine(dir.FullName, partial ? "match-capture.jsonl.partial" : "match-capture.jsonl");
                File.WriteAllLines(sourcePath, rows);
                if (partial)
                {
                    if (scenario == "partial_capture") File.AppendAllText(sourcePath, "{");
                    partialPath = sourcePath;
                    partialBytes = File.ReadAllBytes(sourcePath);
                }
            }
            var completed = scenario is "autoref" or "autoref_locked"
                ? WindowsMatchMcapArchive.FinalizeRequiredCapture(match.FullName, evidence, runtime.RunId,
                    recordErForceRefereeEvents: true)
                : WindowsMatchMcapArchive.FinalizeRequiredCapture(match.FullName, evidence, runtime.RunId);
            Assert.Equal(!partial && scenario is not ("restart" or "invalid_capture"), completed);
            Assert.Equal(changedWhileWriting, changed);
            Assert.Equal(matchResult, File.ReadAllText(matchResultPath));
            using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(match.FullName, "windows-match-recording-result.json")));
            var joined = (scenario is "passed" or "score_verification" or "kickoff_preparation_failed" or "autoref" or "autoref_locked" or "autoref_diagnostic")
                || changedWhileWriting;
            Assert.Equal(runtime.RunId, result.RootElement.GetProperty("runId").GetString());
            var archives = Directory.GetFiles(Path.Combine(match.FullName, "recording"), "*.mcap", SearchOption.AllDirectories);
            if (scenario == "invalid_capture")
            {
                Assert.Equal("finalization_failed", result.RootElement.GetProperty("status").GetString());
                Assert.Equal("not_archived", result.RootElement.GetProperty("runtimeLoopJoin").GetString());
                Assert.Empty(archives);
                return;
            }
            Assert.Equal(joined ? "verified" : scenario == "restart" ? "capture_restarted" : "not_verified",
                result.RootElement.GetProperty("runtimeLoopJoin").GetString());
            Assert.Equal(scenario == "restart" ? 2 : 1, archives.Length);
            if (partial)
            {
                Assert.Equal("incomplete", result.RootElement.GetProperty("status").GetString());
                Assert.Equal("match-capture.incomplete.mcap", Path.GetFileName(Assert.Single(archives)));
                Assert.Equal(partialBytes, File.ReadAllBytes(partialPath!));
                Assert.Equal(runtimeBytes, File.ReadAllBytes(originalPath));
            }
            foreach (var path in archives)
            {
                var messages = new McapReaderFactory(path).ReadMessages().ToArray();
                if (partial || scenario == "restart")
                {
                    var message = Assert.Single(messages, item => item.Channel.Topic == "/match/manifest");
                    using var manifest = JsonDocument.Parse(message.Data);
                    Assert.Equal("incomplete", manifest.RootElement.GetProperty("completionStatus").GetString());
                }
                byte[] Packet(string topic)
                {
                    var packet = Assert.Single(messages, item => item.Channel.Topic == topic);
                    Assert.Equal(first.AddMilliseconds(1), FromMcapTime(packet.LogTime));
                    return JsonSerializer.Deserialize<JsonElement>(packet.Data.ToArray()).GetProperty("payloadBase64").GetBytesFromBase64();
                }
                var vision = SSL_WrapperPacket.Parser.ParseFrom(Packet("/match/vision"));
                Assert.Equal((73u, 1u), (vision.Detection.FrameNumber, vision.Detection.CameraId));
                var referee = Referee.Parser.ParseFrom(Packet("/match/referee"));
                Assert.Equal((7u, 1234UL, Referee.Types.Command.PrepareKickoffYellow),
                    (referee.CommandCounter, referee.PacketTimestamp, referee.NextCommand));
                var autoRef = messages.Where(m => m.Channel.Topic == "/match/gc/autoref-event").ToArray();
                if (scenario == "autoref")
                {
                    var observed = Assert.Single(autoRef);
                    Assert.Equal((ushort)11, observed.Channel.Id);
                    Assert.Equal(gcTime, FromMcapTime(observed.LogTime));
                    using var observation = JsonDocument.Parse(observed.Data);
                    Assert.Equal("logged", observation.RootElement.GetProperty("decision").GetString());
                    Assert.Equal("ER-Force", observation.RootElement.GetProperty("origins")[0].GetString());
                }
                else Assert.Empty(autoRef);
                var copy = messages.Where(m => m.Channel.Topic == WindowsMatchMcapArchive.RuntimeLoopTopic).ToArray();
                if (joined)
                {
                    Assert.Equal(2, original.Length);
                    Assert.Equal(original.Length, copy.Length);
                    Assert.All(copy, record => Assert.Equal((ushort)10, record.Channel.Id));
                    for (var i = 0; i < original.Length; i++)
                    {
                        Assert.Equal(original[i].Sequence, copy[i].Sequence);
                        Assert.Equal(original[i].LogTime, copy[i].LogTime);
                        Assert.Equal(original[i].PublishTime, copy[i].PublishTime);
                        Assert.Equal(original[i].Data.ToArray(), copy[i].Data.ToArray());
                    }
                }
                else Assert.Empty(copy);
                if (scenario == "restart") continue;
                var kickoff = messages.Where(m => m.Channel.Topic == "/duck/match/loop_diagnostic").ToArray();
                Assert.All(kickoff, record => Assert.Equal((ushort)9, record.Channel.Id));
                var decisionsInArchive = kickoff.Select(m => JsonSerializer.Deserialize<JsonElement>(m.Data.ToArray())).ToArray();
                Assert.Equal(changedWhileWriting ? 4 : 3, decisionsInArchive.Length);
                Assert.All(decisionsInArchive, m => Assert.Equal(runtime.RunId, m.GetProperty("runId").GetString()));
                Assert.Equal("continue_offer_not_ready", decisionsInArchive[0].GetProperty("record").GetProperty("decision").GetString());
                var last = decisionsInArchive[1].GetProperty("record");
                if (status == "passed") Assert.Equal("offer_ready", last.GetProperty("decision").GetString());
                else Assert.Equal("read_continuation_state", last.GetProperty("failureStage").GetString());
                Assert.Equal(status, decisionsInArchive[^1].GetProperty("matchOutcome").GetString());
            }
        }
        finally { match.Delete(recursive: true); }
    }

    private sealed class SourceChangeDuringCapture(Action change)
    {
        public bool Changed
        {
            get { change(); return true; }
        }
    }

    private static MatchRecordingFixture CreateMatchRecordingFixture(string status, bool writeLoopRecord,
        string? mcapRunId = null, bool writeOutcomeRecord = true, string? deliveryWriterGeneration = null,
        bool includeLatestAttemptTail = true, bool hasLatestAttempt = true,
        bool includeLatestValidObservationTail = true, bool hasLatestValidObservation = true,
        string? intermediateDeliveryState = null, bool localIdPayloadConflict = false,
        bool writeIntermediateRecord = false,
        bool malformedLedgerRow = false, bool malformedLedgerFieldType = false,
        bool noLoopAttempts = false, int rejectedHttpStatus = 507, long? finalIteration = null,
        long? earlierLoopLastIteration = null, Action<JsonObject>? editOutcome = null,
        string intermediateLoopName = "continuation", string? terminalOutcome = null)
    {
        var directory = Directory.CreateTempSubdirectory("duck-loop-verification-");
        var runId = "expected-loop-verification-run";
        var mcapFileName = MatchLoopRecordingVerifier.ExpectedMcapFileName(runId);
        var writerRunId = mcapRunId ?? runId;
        var provider = new McapDiagnosticsLoggerProvider(directory.FullName, matchLoopRunId: writerRunId,
            completedFileName: mcapFileName);
        var observedAt = DateTimeOffset.UtcNow.AddSeconds(-2);
        var iteration = finalIteration ?? (intermediateDeliveryState is null ? 1L : 2L);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            kind = "loop",
            runId = writerRunId,
            loopName = "continuation",
            iteration,
            matchOutcome = "in_progress",
            observedAtUtc = observedAt,
            record = new { loopName = "continuation", iteration, decision = "continue_no_action_selected" },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (writeLoopRecord)
            Assert.True(provider.TryWriteMatchLoopDiagnostic(payload, observedAt));
        byte[]? intermediatePayload = null;
        var intermediateObservedAt = observedAt.AddMilliseconds(-20);
        if (intermediateDeliveryState is not null)
        {
            intermediatePayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                kind = "loop",
                runId = writerRunId,
                loopName = intermediateLoopName,
                iteration = 1,
                matchOutcome = "in_progress",
                observedAtUtc = intermediateObservedAt,
                record = new { loopName = intermediateLoopName, iteration = 1, decision = "unconfirmed_intermediate" },
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (writeIntermediateRecord)
                Assert.True(provider.TryWriteMatchLoopDiagnostic(intermediatePayload, intermediateObservedAt));
        }
        var expectedOutcome = terminalOutcome ?? (status == "passed" ? "match_completed" : "match_start_failed");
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
        if (editOutcome is not null)
        {
            var outcome = JsonNode.Parse(outcomeBytes)!.AsObject();
            editOutcome(outcome);
            outcomeBytes = JsonSerializer.SerializeToUtf8Bytes(outcome);
        }
        if (writeOutcomeRecord)
            Assert.True(provider.TryWriteMatchLoopDiagnostic(outcomeBytes, outcomeObservedAt));
        provider.Complete(hostSucceeded: true);

        var recordHash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var ledgerRecords = new List<object>();
        if (!noLoopAttempts)
            ledgerRecords.Add(new { runId, loopName = "continuation", iteration,
                payloadSha256 = recordHash, state = "accepted", attempts = 1,
                lastHttpStatus = 202, resolution = (string?)null });
        if (intermediateDeliveryState is { } intermediateState)
        {
            var intermediateHash = Convert.ToHexStringLower(SHA256.HashData(intermediatePayload!));
            if (intermediateState == "unsent")
                ledgerRecords.Add(new { runId, loopName = intermediateLoopName, iteration = 1L,
                    payloadSha256 = intermediateHash, state = intermediateState,
                    attempts = 0, lastHttpStatus = (int?)null, resolution = (string?)null });
            else
                ledgerRecords.Add(new { runId, loopName = intermediateLoopName, iteration = 1L,
                    payloadSha256 = intermediateHash, state = intermediateState,
                    attempts = 1, lastHttpStatus = intermediateState switch { "accepted" => 202, "rejected" => rejectedHttpStatus, _ => 503 },
                    resolution = intermediateState switch { "accepted" => "http_accepted", "rejected" => $"http_{rejectedHttpStatus}", _ => "response_unknown" } });
        }
        if (malformedLedgerRow) ledgerRecords.Add("malformed-ledger-row");
        if (malformedLedgerFieldType) ledgerRecords.Add(new { runId, loopName = "malformed",
            iteration = "not-an-integer", payloadSha256 = new string('a', 64), state = "unknown",
            attempts = 1, lastHttpStatus = 503, resolution = "response_unknown" });
        var tail = new { runId, loopName = "continuation", iteration, payloadSha256 = recordHash };
        var generatedLastIterations = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!noLoopAttempts) generatedLastIterations.Add("continuation", iteration);
        if (earlierLoopLastIteration is { } earlier)
            generatedLastIterations.Add("first_kickoff_offer", earlier);
        var resultJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            status,
            runId,
            expectedLoopDiagnosticMcapFile = mcapFileName,
            kickoff = status == "passed" ? new { atUtc = observedAt } : null,
            loopDiagnosticDelivery = new
            {
                writerGeneration = deliveryWriterGeneration ?? provider.WriterGeneration,
                enqueued = 1,
                rejected = 0,
                deliveryFailures = 0,
                generatedLastIterations,
                records = ledgerRecords,
                conflicts = localIdPayloadConflict
                    ? new object[] { new { runId, loopName = "continuation", iteration,
                        payloadSha256 = new string('a', 64), state = "rejected", resolution = "local_id_payload_conflict" } }
                    : Array.Empty<object>(),
                latestAttempt = !noLoopAttempts && includeLatestAttemptTail ? tail : null,
                latestValidObservation = !noLoopAttempts && includeLatestValidObservationTail ? tail : null,
                hasLatestAttempt = !noLoopAttempts && hasLatestAttempt,
                hasLatestValidObservation = !noLoopAttempts && hasLatestValidObservation,
                latestAttemptUnsendable = false,
                latestValidObservationUnsendable = false,
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new MatchRecordingFixture(directory, JsonDocument.Parse(resultJson), runId, expectedOutcome, mcapFileName);
    }

    private sealed class MatchRecordingFixture(DirectoryInfo directory, JsonDocument result, string runId,
        string expectedOutcome, string mcapFileName) : IDisposable
    {
        public string DirectoryPath { get; } = directory.FullName;
        public JsonDocument Result { get; } = result;
        public string RunId { get; } = runId;
        public string ExpectedOutcome { get; } = expectedOutcome;
        public string McapFileName { get; } = mcapFileName;

        public void Dispose()
        {
            Result.Dispose();
            directory.Delete(recursive: true);
        }
    }

    /// <summary>台帳の上限を超える型付き記録だけを拒み、通常の診断は保存できることを確認します。</summary>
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
