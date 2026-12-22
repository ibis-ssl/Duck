using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Duck.Testing.AppHost;
using Duck.Testing.RefereeDriver;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracker.Tests;

public sealed class RuntimeMatchLoopDiagnosticSenderTests
{
    /// <summary>初回の世代取得に失敗しても、末尾だけでなく先に入れた診断も同じ試行・世代へ送ることを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialSessionReadFailureDoesNotDiscardQueuedDiagnostics(bool transportFailure)
    {
        var handler = new SessionBoundaryHandler((attempt, _) => attempt != 1
            ? Task.FromResult(MatchLoopSession())
            : transportFailure
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("listener not ready"))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("ordinary", 1)));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 2, observed: true)));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 3)));
        await sender.CompleteAsync(TimeSpan.FromSeconds(10), "match_completed");

        Assert.Equal(new long?[] { 1, 2, 3, null }, handler.Posts.Select(post => post.Iteration));
        Assert.All(handler.Posts, post => Assert.Equal(("tail-run", "test-generation", HttpStatusCode.Accepted),
            (post.RunId, post.Generation, post.Status)));
        Assert.All(sender.DeliverySnapshot().Records, row => Assert.Equal(("accepted", 1), (row.State, row.Attempts)));
    }

    /// <summary>通常送信を打ち切った後も、終了期限内に世代を取得できれば末尾と終了を同じ先へ送ることを確認します。</summary>
    [Fact]
    public async Task TerminalTailSurvivesOneUnavailableSessionReadAfterPumpCancellation()
    {
        var handler = new SessionBoundaryHandler(async (attempt, ct) =>
        {
            if (attempt == 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return attempt == 2 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : MatchLoopSession();
        });
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        await handler.FirstSessionRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 1, observed: true)));
        await sender.CompleteAsync(TimeSpan.FromSeconds(2), "match_completed");

        Assert.Equal(new long?[] { 1, null }, handler.Posts.Select(post => post.Iteration));
        Assert.All(handler.Posts, post => Assert.Equal(("tail-run", "test-generation", HttpStatusCode.Accepted),
            (post.RunId, post.Generation, post.Status)));
        var tail = Assert.Single(sender.DeliverySnapshot().Records);
        Assert.Equal(("accepted", 1), (tail.State, tail.Attempts));
    }

    /// <summary>同じ試行の世代を確認できない間は送信せず、待ち時間が尽きても受理済みにしないことを確認します。</summary>
    [Theory]
    [InlineData("different-run", "test-generation")]
    [InlineData(null, "test-generation")]
    [InlineData("tail-run", null)]
    public async Task UnmatchedSessionDoesNotReceiveDiagnosticPosts(string? runId, string? generation)
    {
        var handler = new SessionBoundaryHandler((_, _) => Task.FromResult(MatchLoopSession(runId, generation)));
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("tail", 1, observed: true)));
        await sender.CompleteAsync(TimeSpan.FromMilliseconds(350), "match_completed")
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(handler.Posts);
        var snapshot = sender.DeliverySnapshot();
        Assert.Null(snapshot.WriterGeneration);
        var tail = Assert.Single(snapshot.Records);
        Assert.Equal(("unsent", 0), (tail.State, tail.Attempts));
    }

    /// <summary>取得後に書込世代が切り替わっても、同じ試行の記録を新しい世代へ送り直さないことを確認します。</summary>
    [Fact]
    public async Task ReplacedWriterDoesNotReceiveRecordsFromThePinnedGeneration()
    {
        var handler = new SessionBoundaryHandler((_, _) => Task.FromResult(MatchLoopSession()),
            replaceWriterAfterFirstLoop: true);
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("ordinary", 1)));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 2, observed: true)));
        await sender.CompleteAsync(TimeSpan.FromSeconds(10), "match_completed");

        var accepted = Assert.Single(handler.Posts, post => post.Status == HttpStatusCode.Accepted);
        Assert.Equal(1L, accepted.Iteration);
        Assert.All(handler.Posts, post => Assert.Equal("test-generation", post.Generation));
        Assert.Single(handler.Posts, post => post.Iteration == 2 && post.Status == HttpStatusCode.PreconditionFailed);
        var snapshot = sender.DeliverySnapshot();
        Assert.Equal("test-generation", snapshot.WriterGeneration);
        Assert.Equal("unknown", Assert.Single(snapshot.Records, row => row.Iteration == 2).State);
    }

    /// <summary>送信処理が取り消しから戻る前でも、送信器を二度破棄できることを確認します。</summary>
    [Fact]
    public async Task DisposeAsyncCanBeCalledAgainWhileCancellationUnwinds()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new SessionBoundaryHandler(async (_, _) =>
        {
            await release.Task;
            return MatchLoopSession();
        });
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        try
        {
            Assert.True(sender.TryEnqueue(CreateRecord("tail", 1, observed: true)));
            await handler.FirstSessionRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            sender.CancelPendingDiagnostics();
            await sender.DisposeAsync();
            await sender.DisposeAsync();
            Assert.Empty(handler.Posts);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    /// <summary>送信待ちが満杯でも最後の有効観測と最後の試行が両方残ることを確認します。</summary>
    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public async Task CompleteAsyncPreservesLatestValidObservationAndFinalAttemptWhenQueueIsFull(string outcome)
    {
        var handler = new BlockingFirstRequestHandler();
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        var firstRecord = CreateRecord("ordinary", 1);
        Assert.True(sender.TryEnqueue(firstRecord));
        Assert.True(sender.TryEnqueue(firstRecord));
        await handler.FirstRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        for (var iteration = 2; iteration <= 65; iteration++)
            Assert.True(sender.TryEnqueue(CreateRecord("ordinary", iteration)));
        Assert.False(sender.TryEnqueue(CreateRecord("ordinary", 66)));

        var latestValid = CreateRecord("tail", 100, observed: true);
        var finalAttempt = CreateRecord("tail", 101);
        Assert.False(sender.TryEnqueue(latestValid));
        Assert.False(sender.TryEnqueue(finalAttempt));

        handler.ReleaseFirstRequest.TrySetResult();
        await sender.CompleteAsync(TimeSpan.FromSeconds(10), outcome);

        var events = handler.RequestBodies.Select(body => JsonDocument.Parse(body)).ToArray();
        try
        {
            var loopEvents = events.Where(doc => doc.RootElement.GetProperty("kind").GetString() == "loop").ToArray();
            Assert.Contains(loopEvents, doc => doc.RootElement.GetProperty("iteration").GetInt64() == 100);
            Assert.Contains(loopEvents, doc => doc.RootElement.GetProperty("iteration").GetInt64() == 101);
            Assert.Equal(1, loopEvents.Count(doc => doc.RootElement.GetProperty("iteration").GetInt64() == 100));
            Assert.Equal(1, loopEvents.Count(doc => doc.RootElement.GetProperty("iteration").GetInt64() == 101));
            Assert.Equal("match_outcome", events[^1].RootElement.GetProperty("kind").GetString());
            Assert.Equal(outcome, events[^1].RootElement.GetProperty("matchOutcome").GetString());
            Assert.Equal((65, 3, 0), sender.Snapshot());
            var generated = sender.DeliverySnapshot().GeneratedLastIterations;
            Assert.Equal(2, generated.Count);
            Assert.Equal(66L, generated["ordinary"]);
            Assert.Equal(101L, generated["tail"]);
            var duplicate = Assert.Single(sender.DeliverySnapshot().Records,
                record => record.Iteration == 1);
            Assert.Equal("accepted", duplicate.State);
            Assert.Equal(1, duplicate.Attempts);
            var undeliveredIntermediate = Assert.Single(sender.DeliverySnapshot().Records,
                record => record.Iteration == 66);
            Assert.Equal("unsent", undeliveredIntermediate.State);
        }
        finally
        {
            foreach (var document in events) document.Dispose();
        }
    }

    /// <summary>通常送信が止まっても、共通の期限内に末尾と試合終了の記録を送ることを確認します。</summary>
    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public async Task CompleteAsyncSendsTerminalRecordsWithinSharedDeadlineWhenNormalRequestStalls(string outcome)
    {
        var handler = new StallingNormalRequestHandler();
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("ordinary", 1)));
        await handler.NormalRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 100, observed: true)));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 101)));

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await sender.CompleteAsync(TimeSpan.FromSeconds(2), outcome);

            var events = handler.RequestBodies.Select(body => JsonDocument.Parse(body)).ToArray();
            try
            {
                var loopEvents = events.Where(doc => doc.RootElement.GetProperty("kind").GetString() == "loop").ToArray();
                Assert.Contains(loopEvents, doc => doc.RootElement.GetProperty("iteration").GetInt64() == 100);
                Assert.Contains(loopEvents, doc => doc.RootElement.GetProperty("iteration").GetInt64() == 101);
                Assert.Equal("match_outcome", events[^1].RootElement.GetProperty("kind").GetString());
                Assert.Equal(outcome, events[^1].RootElement.GetProperty("matchOutcome").GetString());
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
            }
            finally
            {
                foreach (var document in events) document.Dispose();
            }
        }
        finally
        {
            handler.ReleaseNormalRequest.TrySetResult();
        }
    }

    /// <summary>一時的な 503 の場合だけ、期限内に同じ本文を再送することを確認します。</summary>
    [Theory]
    [InlineData("match_completed", RetryScenario.RecoverFromServiceUnavailable)]
    [InlineData("match_start_failed", RetryScenario.RecoverFromServiceUnavailable)]
    [InlineData("match_completed", RetryScenario.DeadlineExpires)]
    [InlineData("match_start_failed", RetryScenario.DeadlineExpires)]
    [InlineData("match_completed", RetryScenario.LedgerCapacityExceeded)]
    [InlineData("match_start_failed", RetryScenario.LedgerCapacityExceeded)]
    public async Task CompleteAsyncRetriesOnly503WithSamePayloadUntilDeadline(string outcome, RetryScenario scenario)
    {
        var handler = new RetryScenarioHandler(scenario);
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("ordinary", 1)));
        await handler.OrdinaryRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 100, observed: true)));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 101)));

        var deadline = scenario == RetryScenario.DeadlineExpires
            ? TimeSpan.FromMilliseconds(350)
            : TimeSpan.FromSeconds(2);
        try
        {
            await sender.CompleteAsync(deadline, outcome);

            var events = handler.TerminalResponses.Select(response => JsonDocument.Parse(response.Body)).ToArray();
            try
            {
                var observations = events.Where(doc => doc.RootElement.GetProperty("kind").GetString() == "loop" &&
                    doc.RootElement.GetProperty("iteration").GetInt64() == 100).ToArray();
                var attempts = events.Where(doc => doc.RootElement.GetProperty("kind").GetString() == "loop" &&
                    doc.RootElement.GetProperty("iteration").GetInt64() == 101).ToArray();
                var outcomes = events.Where(doc => doc.RootElement.GetProperty("kind").GetString() == "match_outcome").ToArray();

                if (scenario == RetryScenario.RecoverFromServiceUnavailable)
                {
                    Assert.Equal(2, observations.Length);
                    Assert.Equal(2, attempts.Length);
                    Assert.Equal(2, outcomes.Length);
                    JsonDocumentAssertions.IdenticalBodies(observations);
                    JsonDocumentAssertions.IdenticalBodies(attempts);
                    JsonDocumentAssertions.IdenticalBodies(outcomes);
                    Assert.Equal(outcome, outcomes[^1].RootElement.GetProperty("matchOutcome").GetString());
                }
                else if (scenario == RetryScenario.DeadlineExpires)
                {
                    Assert.NotEmpty(observations);
                    Assert.All(observations, doc => Assert.Equal(observations[0].RootElement.GetRawText(), doc.RootElement.GetRawText()));
                    Assert.Empty(attempts);
                    Assert.Empty(outcomes);
                    Assert.True(observations.Length < 5);
                    var delivery = sender.DeliverySnapshot();
                    Assert.Equal("unknown", Assert.Single(delivery.Records, entry => entry.Iteration == 100).State);
                    Assert.Equal("unsent", Assert.Single(delivery.Records, entry => entry.Iteration == 101).State);
                }
                else
                {
                    Assert.Single(observations);
                    Assert.Single(attempts);
                    Assert.Single(outcomes);
                    Assert.Equal(outcome, outcomes[0].RootElement.GetProperty("matchOutcome").GetString());
                    var terminalResponses = handler.TerminalResponses;
                    Assert.All(terminalResponses.Where(response => response.Body.AsSpan().IndexOf("match_outcome"u8) < 0),
                        response => Assert.Equal(HttpStatusCode.InsufficientStorage, response.StatusCode));
                    Assert.Equal(HttpStatusCode.Accepted,
                        Assert.Single(terminalResponses, response =>
                            response.Body.AsSpan().IndexOf("match_outcome"u8) >= 0).StatusCode);
                    var delivery = sender.DeliverySnapshot();
                    Assert.Equal("rejected", Assert.Single(delivery.Records, entry => entry.Iteration == 100).State);
                    Assert.Equal("rejected", Assert.Single(delivery.Records, entry => entry.Iteration == 101).State);
                }
            }
            finally
            {
                foreach (var document in events) document.Dispose();
            }
        }
        finally
        {
            handler.ReleaseOrdinaryRequest.TrySetResult();
        }
    }

    /// <summary>送信結果が不明な記録を、固定した書き込み世代の受理記録で照合することを確認します。</summary>
    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public async Task CompleteAsyncReconcilesUnknownDeliveryAgainstThePinnedWriterGeneration(string outcome)
    {
        var handler = new UnknownDeliveryReceiptHandler();
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("tail", 100, observed: true)));
        await handler.UnknownPostCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 101)));
        await handler.FinalAttemptAccepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(25));

        await sender.CompleteAsync(TimeSpan.FromSeconds(2), outcome);

        var snapshot = sender.DeliverySnapshot();
        Assert.Equal("test-generation", snapshot.WriterGeneration);
        var reconciled = Assert.Single(snapshot.Records, entry => entry.Iteration == 100);
        Assert.Equal("accepted", reconciled.State);
        Assert.Equal("same_generation_receipt", reconciled.Resolution);
        Assert.Equal(1, reconciled.Attempts);
        Assert.Equal(1, handler.UnknownPostCount);
        Assert.Equal("test-generation", handler.ReceiptRequestGeneration);
        Assert.Equal(outcome, handler.MatchOutcome);
    }

    /// <summary>書き込み世代が取得できず期限が過ぎても、試合結果を保存して終了することを確認します。</summary>
    [Theory]
    [InlineData("start_timeout", "match_start_failed")]
    [InlineData("passed", "match_completed")]
    public async Task ExpiredWriterGenerationWaitDoesNotBlockMatchResultPersistenceOrStop(
        string matchResult, string loopOutcome)
    {
        var handler = new WriterGenerationWaitHandler();
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);
        var directory = Directory.CreateTempSubdirectory("duck-loop-generation-wait-");
        var resultPath = Path.Combine(directory.FullName, "windows-match-result.json");
        var stopRequested = false;
        try
        {
            await handler.FirstSessionRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await WindowsDevelopmentMatch.CompleteLoopDiagnosticsBestEffortAsync(sender,
                TimeSpan.FromMilliseconds(150), loopOutcome, NullLogger<WindowsDevelopmentMatch>.Instance,
                sender.DeliverySnapshot);
            var outcome = await WindowsDevelopmentMatch.PersistResultAndStopAsync(resultPath,
                matchResult, () => JsonSerializer.Serialize(new { status = matchResult }),
                new { }, NullLogger<WindowsDevelopmentMatch>.Instance,
                markFailed: () => { }, stopApplication: () => stopRequested = true);

            Assert.Equal(matchResult, outcome);
            Assert.True(stopRequested);
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            Assert.Equal(matchResult, result.RootElement.GetProperty("status").GetString());
        }
        finally
        {
            handler.ReleaseSessionRequests.TrySetResult();
            directory.Delete(recursive: true);
        }
    }

    /// <summary>同じ ID に異なる値が来たとき、最初の受理を残して競合を別に記録することを確認します。</summary>
    [Fact]
    public async Task ConflictingLocalIdKeepsFirstAcceptedReceiptAndIsRecordedSeparately()
    {
        var handler = new ConflictDeliveryHandler();
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);
        var original = CreateRecord("tail", 70, observed: true);
        Assert.True(sender.TryEnqueue(original));
        await handler.OriginalAccepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(sender.TryEnqueue(original with { Decision = "different_payload" }));

        await sender.CompleteAsync(TimeSpan.FromSeconds(2), "match_completed");

        var snapshot = sender.DeliverySnapshot();
        var originalDelivery = Assert.Single(snapshot.Records, entry => entry.Iteration == 70);
        var originalBody = Assert.Single(handler.LoopBodies);
        Assert.Equal("accepted", originalDelivery.State);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(originalBody)), originalDelivery.PayloadSha256);
        var conflict = Assert.Single(snapshot.Conflicts);
        Assert.Equal(("tail-run", "tail", 70L), (conflict.RunId, conflict.LoopName, conflict.Iteration));
        Assert.NotEqual(originalDelivery.PayloadSha256, conflict.PayloadSha256);
        Assert.Equal("rejected", conflict.State);
        Assert.Equal("local_id_payload_conflict", conflict.Resolution);
        Assert.Single(handler.LoopBodies);
    }

    /// <summary>受理記録に見つからない送信結果は、完成 MCAP を読み戻すまで不明のままにすることを確認します。</summary>
    [Fact]
    public async Task MissingReceiptKeepsUnknownDeliveryPendingFinalMcapReadback()
    {
        var handler = new UnknownDeliveryReceiptHandler(returnReceipt: false);
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("tail", 100, observed: true)));
        await handler.UnknownPostCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 101)));
        await handler.FinalAttemptAccepted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await sender.CompleteAsync(TimeSpan.FromSeconds(2), "match_start_failed");

        var unresolved = Assert.Single(sender.DeliverySnapshot().Records, entry => entry.Iteration == 100);
        Assert.Equal("unknown", unresolved.State);
        Assert.Equal("same_generation_not_found_pending_final_readback", unresolved.Resolution);
        Assert.Equal("match_start_failed", handler.MatchOutcome);
    }

    /// <summary>通常送信で 503 となった最新記録を、同じ本文と書き込み世代で再送することを確認します。</summary>
    [Fact]
    public async Task Queued503RecordRetriesAtTailWithSamePayloadAndWriterGeneration()
    {
        var handler = new Queued503TailRetryHandler();
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("ordinary", 1)));
        await handler.OrdinaryRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 100, observed: true)));
        Assert.True(sender.TryEnqueue(CreateRecord("tail", 101)));
        handler.ReleaseOrdinaryRequest.TrySetResult();
        await handler.FinalQueuedRecordEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForDeliveryStatesAsync(sender, 100, "unknown", 101, "accepted");

        await sender.CompleteAsync(TimeSpan.FromSeconds(2), "match_completed");

        var loop100 = handler.LoopRequests.Where(request => request.Iteration == 100).ToArray();
        Assert.Equal(2, loop100.Length);
        Assert.Equal(loop100[0].Payload, loop100[1].Payload);
        Assert.All(loop100, request => Assert.Equal("test-generation", request.WriterGeneration));
        var delivery = Assert.Single(sender.DeliverySnapshot().Records, entry => entry.Iteration == 100);
        Assert.Equal("accepted", delivery.State);
        Assert.Equal(2, delivery.Attempts);
        Assert.Equal("match_completed", handler.MatchOutcome);
    }

    /// <summary>受理を確認した後に届いた古い未登録応答で、受理済みの判定が戻らないことを確認します。</summary>
    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public async Task DelayedReceiptNotFoundCannotRegressACompletedAcceptance(string outcome)
    {
        var handler = new ReconciliationRaceHandler(HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("tail", 120, observed: true)));
        await handler.FirstLoopPostEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var reconciliationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var reconciliation = sender.ReconcileUnknownEntriesAsync(reconciliationDeadline.Token);
        await handler.ReceiptQueryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        handler.ReleaseFirstLoopResponse.TrySetResult();
        await WaitForDeliveryRecordAsync(sender, 120,
            record => record.State == "accepted" && record.LastHttpStatus == (int)HttpStatusCode.Accepted);
        handler.ReleaseReceiptQuery.TrySetResult();
        await reconciliation;
        await sender.CompleteAsync(TimeSpan.FromSeconds(3), outcome);

        var delivery = Assert.Single(sender.DeliverySnapshot().Records, record => record.Iteration == 120);
        Assert.Equal("accepted", delivery.State);
        Assert.Equal((int)HttpStatusCode.Accepted, delivery.LastHttpStatus);
        Assert.Equal(outcome, handler.MatchOutcome);
    }

    /// <summary>照合中に一時的な 503 を確認した末尾は、期限内に同じ本文で再送することを確認します。</summary>
    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public async Task ReconciliationRetriesAnObserved503WithinDeadlineWithSamePayload(string outcome)
    {
        var handler = new ReconciliationRaceHandler(HttpStatusCode.ServiceUnavailable);
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("tail", 121, observed: true)));
        await handler.FirstLoopPostEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var reconciliationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var reconciliation = sender.ReconcileUnknownEntriesAsync(reconciliationDeadline.Token);
        await handler.ReceiptQueryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        handler.ReleaseFirstLoopResponse.TrySetResult();
        await WaitForDeliveryRecordAsync(sender, 121,
            record => record.State == "unknown" &&
                record.LastHttpStatus == (int)HttpStatusCode.ServiceUnavailable);
        handler.ReleaseReceiptQuery.TrySetResult();
        await reconciliation;
        await sender.CompleteAsync(TimeSpan.FromSeconds(3), outcome);

        var retries = handler.LoopRequests.Where(request => request.Iteration == 121).ToArray();
        Assert.Equal(2, retries.Length);
        Assert.Equal(retries[0].Payload, retries[1].Payload);
        Assert.All(retries, request => Assert.Equal("test-generation", request.WriterGeneration));
        var delivery = Assert.Single(sender.DeliverySnapshot().Records, record => record.Iteration == 121);
        Assert.Equal("accepted", delivery.State);
        Assert.Equal(2, delivery.Attempts);
        Assert.Equal(outcome, handler.MatchOutcome);
    }

    /// <summary>受理記録の照会が一時的に失敗しても、復旧後は共通の期限内に末尾を再送できることを確認します。</summary>
    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public async Task Receipt503DuringReconciliationRetriesAfterRecoveryWithinSharedDeadline(string outcome)
    {
        var handler = new ReceiptResponseHandler(HttpStatusCode.ServiceUnavailable);
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("tail", 122, observed: true)));
        await handler.FirstLoopPostCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForDeliveryRecordAsync(sender, 122,
            record => record.State == "unknown" &&
                record.LastHttpStatus == (int)HttpStatusCode.ServiceUnavailable);

        using var reconciliationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await sender.ReconcileUnknownEntriesAsync(reconciliationDeadline.Token);

        var delivery = Assert.Single(sender.DeliverySnapshot().Records, record => record.Iteration == 122);
        Assert.Equal("accepted", delivery.State);
        Assert.Equal(2, delivery.Attempts);
        Assert.Collection(handler.LoopRequests,
            request => Assert.Equal(122, request.Iteration),
            request => Assert.Equal(122, request.Iteration));
        Assert.Equal(handler.LoopRequests[0].Payload, handler.LoopRequests[1].Payload);
        Assert.All(handler.LoopRequests, request => Assert.Equal("test-generation", request.WriterGeneration));

        await sender.CompleteAsync(TimeSpan.FromSeconds(3), outcome);
        Assert.Equal(outcome, handler.MatchOutcome);
    }

    /// <summary>書き込み世代の不一致や恒久的な照会拒否では、末尾を再送しないことを確認します。</summary>
    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task GenerationMismatchOrPermanentReceiptRefusalDoesNotTriggerReconciliationRetry(
        HttpStatusCode receiptStatus)
    {
        var handler = new ReceiptResponseHandler(receiptStatus);
        using var client = new HttpClient(handler);
        var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);
        try
        {
            Assert.True(sender.TryEnqueue(CreateRecord("tail", 123, observed: true)));
            await handler.FirstLoopPostCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForDeliveryRecordAsync(sender, 123,
                record => record.State == "unknown" &&
                    record.LastHttpStatus == (int)HttpStatusCode.ServiceUnavailable);

            using var reconciliationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await sender.ReconcileUnknownEntriesAsync(reconciliationDeadline.Token);

            Assert.Single(handler.LoopRequests);
            var delivery = Assert.Single(sender.DeliverySnapshot().Records, record => record.Iteration == 123);
            Assert.Equal("unknown", delivery.State);
            Assert.Equal(1, delivery.Attempts);
            Assert.Single(handler.LoopRequests);
        }
        finally
        {
            sender.CancelPendingDiagnostics();
            await sender.DisposeAsync();
        }
    }

    /// <summary>診断台帳を取得できなくても、試合結果を保存して終了することを確認します。</summary>
    [Theory]
    [InlineData("passed")]
    [InlineData("start_timeout")]
    public async Task DeliverySnapshotExceptionDoesNotBlockResultPersistenceOrStop(string outcome)
    {
        var handler = new ConflictDeliveryHandler();
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);
        var directory = Directory.CreateTempSubdirectory("duck-loop-snapshot-exception-");
        var resultPath = Path.Combine(directory.FullName, "windows-match-result.json");
        var stopRequested = false;
        try
        {
            var snapshot = await WindowsDevelopmentMatch.CompleteLoopDiagnosticsBestEffortAsync(sender,
                TimeSpan.FromSeconds(3),
                WindowsDevelopmentMatch.ClassifyLoopMatchOutcome(outcome, kickoffObtained: true),
                NullLogger<WindowsDevelopmentMatch>.Instance,
                () => throw new InvalidOperationException("simulated diagnostic snapshot failure"));

            var persisted = await WindowsDevelopmentMatch.PersistResultAndStopAsync(resultPath, outcome,
                () => JsonSerializer.Serialize(new { status = outcome, loopDiagnosticDelivery = snapshot }),
                new { }, NullLogger<WindowsDevelopmentMatch>.Instance,
                markFailed: () => { }, stopApplication: () => stopRequested = true);

            Assert.Null(snapshot);
            Assert.Equal(outcome, persisted);
            Assert.True(stopRequested);
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            Assert.Equal(outcome, result.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("loopDiagnosticDelivery").ValueKind);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task WaitForDeliveryRecordAsync(RuntimeMatchLoopDiagnosticSender sender,
        long iteration, Func<RuntimeMatchLoopDiagnosticSender.MatchLoopDeliveryRecord, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            var record = sender.DeliverySnapshot().Records.Single(entry => entry.Iteration == iteration);
            if (predicate(record)) return;
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        Assert.Fail("The delivery record did not reach the expected state.");
    }

    private static async Task WaitForDeliveryStatesAsync(RuntimeMatchLoopDiagnosticSender sender,
        long firstIteration, string firstState, long secondIteration, string secondState)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            var records = sender.DeliverySnapshot().Records;
            if (records.Any(entry => entry.Iteration == firstIteration && entry.State == firstState) &&
                records.Any(entry => entry.Iteration == secondIteration && entry.State == secondState))
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        Assert.Fail("The queued diagnostic records did not reach the expected delivery states.");
    }

    public enum RetryScenario
    {
        RecoverFromServiceUnavailable,
        DeadlineExpires,
        LedgerCapacityExceeded,
    }

    private static RefereeLoopDecisionRecord CreateRecord(string loopName, long iteration, bool observed = false)
    {
        var capture = new RefereeLoopDecisionCapture(loopName, iteration, null);
        if (observed)
            capture.Observed(new RefereeCommandSnapshot(Referee.Types.Command.Stop, (uint)iteration));
        capture.Decision = "test";
        RefereeLoopDecisionRecord? record = null;
        capture.Emit(value => record = value);
        return Assert.IsType<RefereeLoopDecisionRecord>(record);
    }

    private static HttpResponseMessage MatchLoopSession(string? runId = "tail-run", string? writerGeneration = "test-generation") =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { runId, writerGeneration })) };

    private sealed class SessionBoundaryHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> session,
        bool replaceWriterAfterFirstLoop = false) : HttpMessageHandler
    {
        private int sessions;
        private string activeGeneration = "test-generation";
        public TaskCompletionSource FirstSessionRequestEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<(long? Iteration, string? RunId, string Generation, HttpStatusCode Status)> Posts { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("tail-run", request.Headers.GetValues("X-Duck-RunId").Single());
            if (request.Method == HttpMethod.Get &&
                request.RequestUri?.AbsolutePath == "/diagnostics/match-loop/session")
            {
                var attempt = Interlocked.Increment(ref sessions);
                FirstSessionRequestEntered.TrySetResult();
                return await session(attempt, cancellationToken);
            }

            var generation = request.Headers.GetValues("X-Duck-Writer-Generation").Single();
            var matches = generation == Volatile.Read(ref activeGeneration);
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(matches ? HttpStatusCode.NotFound : HttpStatusCode.PreconditionFailed);

            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            var runId = json.RootElement.GetProperty("runId").GetString();
            var iteration = json.RootElement.GetProperty("iteration");
            long? number = iteration.ValueKind == JsonValueKind.Number ? iteration.GetInt64() : null;
            var status = matches && runId == "tail-run" ? HttpStatusCode.Accepted : HttpStatusCode.PreconditionFailed;
            Posts.Enqueue((number, runId, generation, status));
            if (replaceWriterAfterFirstLoop && status == HttpStatusCode.Accepted && number is not null)
                Volatile.Write(ref activeGeneration, "replacement-generation");
            return new HttpResponseMessage(status);
        }
    }

    private sealed class BlockingFirstRequestHandler : HttpMessageHandler
    {
        private int requestNumber;
        private readonly List<byte[]> requestBodies = [];
        public TaskCompletionSource FirstRequestEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<byte[]> RequestBodies
        {
            get { lock (requestBodies) return requestBodies.ToArray(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                };
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var number = Interlocked.Increment(ref requestNumber);
            lock (requestBodies) requestBodies.Add(body);
            if (number == 1)
            {
                FirstRequestEntered.TrySetResult();
                await ReleaseFirstRequest.Task.WaitAsync(cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class StallingNormalRequestHandler : HttpMessageHandler
    {
        private readonly List<byte[]> requestBodies = [];
        public TaskCompletionSource NormalRequestEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseNormalRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<byte[]> RequestBodies
        {
            get { lock (requestBodies) return requestBodies.ToArray(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri?.AbsolutePath.EndsWith("/session", StringComparison.Ordinal) == true)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                    };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var isOrdinaryLoop = false;
            using (var document = JsonDocument.Parse(body))
            {
                var root = document.RootElement;
                isOrdinaryLoop = root.GetProperty("kind").GetString() == "loop" &&
                    root.GetProperty("iteration").GetInt64() == 1;
            }

            lock (requestBodies) requestBodies.Add(body);
            if (isOrdinaryLoop)
            {
                NormalRequestEntered.TrySetResult();
                await ReleaseNormalRequest.Task;
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }
            else
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class RetryScenarioHandler(RetryScenario scenario) : HttpMessageHandler
    {
        private readonly List<(byte[] Body, HttpStatusCode StatusCode)> terminalResponses = [];
        private readonly Dictionary<string, int> requestCounts = new(StringComparer.Ordinal);
        public TaskCompletionSource OrdinaryRequestEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseOrdinaryRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<(byte[] Body, HttpStatusCode StatusCode)> TerminalResponses
        {
            get { lock (terminalResponses) return terminalResponses.ToArray(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri?.AbsolutePath.EndsWith("/session", StringComparison.Ordinal) == true)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                    };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var kind = root.GetProperty("kind").GetString();
            var isOrdinary = kind == "loop" && root.GetProperty("iteration").GetInt64() == 1;
            if (isOrdinary)
            {
                OrdinaryRequestEntered.TrySetResult();
                await ReleaseOrdinaryRequest.Task;
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var key = root.GetProperty("kind").GetString() + ":" +
                (root.TryGetProperty("iteration", out var iteration) && iteration.ValueKind == JsonValueKind.Number
                    ? iteration.GetInt64().ToString()
                    : "outcome");
            int count;
            lock (requestCounts)
            {
                requestCounts.TryGetValue(key, out count);
                requestCounts[key] = ++count;
            }

            var responseStatus = scenario switch
            {
                RetryScenario.RecoverFromServiceUnavailable =>
                    count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Accepted,
                RetryScenario.DeadlineExpires => HttpStatusCode.ServiceUnavailable,
                RetryScenario.LedgerCapacityExceeded => kind == "loop"
                    ? HttpStatusCode.InsufficientStorage
                    : HttpStatusCode.Accepted,
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            lock (terminalResponses) terminalResponses.Add((body, responseStatus));
            return new HttpResponseMessage(responseStatus);
        }
    }

    private sealed class UnknownDeliveryReceiptHandler : HttpMessageHandler
    {
        private readonly object gate = new();
        private readonly bool returnReceipt;
        private byte[]? acceptedUnknownPayload;
        private string? receiptRequestGeneration;
        private int unknownPostCount;

        public UnknownDeliveryReceiptHandler(bool returnReceipt = true) => this.returnReceipt = returnReceipt;

        public TaskCompletionSource UnknownPostCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinalAttemptAccepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int UnknownPostCount => Volatile.Read(ref unknownPostCount);
        public string? ReceiptRequestGeneration { get { lock (gate) return receiptRequestGeneration; } }
        public string? MatchOutcome { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri?.AbsolutePath.EndsWith("/session", StringComparison.Ordinal) == true)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                    };

                lock (gate) receiptRequestGeneration = request.Headers.GetValues("X-Duck-Writer-Generation").Single();
                byte[]? payload;
                lock (gate) payload = acceptedUnknownPayload;
                if (!returnReceipt || payload is null ||
                    request.RequestUri?.Query.Contains("iteration=100", StringComparison.Ordinal) != true)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        writerGeneration = "test-generation",
                        payloadSha256 = Convert.ToHexStringLower(SHA256.HashData(payload)),
                    })),
                };
            }

            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var kind = root.GetProperty("kind").GetString();
            if (kind == "match_outcome")
            {
                MatchOutcome = root.GetProperty("matchOutcome").GetString();
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var iteration = root.GetProperty("iteration").GetInt64();
            if (iteration == 100)
            {
                lock (gate) acceptedUnknownPayload = body;
                Interlocked.Increment(ref unknownPostCount);
                UnknownPostCompleted.TrySetResult();
                throw new HttpRequestException("The accepted response was lost.");
            }

            FinalAttemptAccepted.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class WriterGenerationWaitHandler : HttpMessageHandler
    {
        private int sessionRequestCount;
        public TaskCompletionSource FirstSessionRequestEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSessionRequests { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get &&
                request.RequestUri?.AbsolutePath.EndsWith("/session", StringComparison.Ordinal) == true)
            {
                if (Interlocked.Increment(ref sessionRequestCount) == 1)
                    FirstSessionRequestEntered.TrySetResult();
                await ReleaseSessionRequests.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class ConflictDeliveryHandler : HttpMessageHandler
    {
        private readonly List<byte[]> loopBodies = [];
        public TaskCompletionSource OriginalAccepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<byte[]> LoopBodies { get { lock (loopBodies) return loopBodies.ToArray(); } }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                };

            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.GetProperty("kind").GetString() == "loop")
            {
                lock (loopBodies) loopBodies.Add(body);
                OriginalAccepted.TrySetResult();
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class Queued503TailRetryHandler : HttpMessageHandler
    {
        private readonly object gate = new();
        private readonly List<(long Iteration, byte[] Payload, string? WriterGeneration)> loopRequests = [];
        private int iteration100Attempts;
        public TaskCompletionSource OrdinaryRequestEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseOrdinaryRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinalQueuedRecordEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<(long Iteration, byte[] Payload, string? WriterGeneration)> LoopRequests
        {
            get { lock (gate) return loopRequests.ToArray(); }
        }
        public string? MatchOutcome { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                };

            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var kind = root.GetProperty("kind").GetString();
            if (kind == "match_outcome")
            {
                MatchOutcome = root.GetProperty("matchOutcome").GetString();
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var iteration = root.GetProperty("iteration").GetInt64();
            lock (gate)
                loopRequests.Add((iteration, body,
                    request.Headers.GetValues("X-Duck-Writer-Generation").Single()));
            if (iteration == 1)
            {
                OrdinaryRequestEntered.TrySetResult();
                await ReleaseOrdinaryRequest.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            if (iteration == 100 && Interlocked.Increment(ref iteration100Attempts) == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (iteration == 101) FinalQueuedRecordEntered.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class ReconciliationRaceHandler(HttpStatusCode firstLoopPostStatus) : HttpMessageHandler
    {
        private readonly object gate = new();
        private readonly List<(long Iteration, byte[] Payload, string? WriterGeneration)> loopRequests = [];
        private int loopPostAttempts;
        public TaskCompletionSource FirstLoopPostEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstLoopResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReceiptQueryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseReceiptQuery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<(long Iteration, byte[] Payload, string? WriterGeneration)> LoopRequests
        {
            get { lock (gate) return loopRequests.ToArray(); }
        }
        public string? MatchOutcome { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri?.AbsolutePath.EndsWith("/session", StringComparison.Ordinal) == true)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                    };
                ReceiptQueryEntered.TrySetResult();
                await ReleaseReceiptQuery.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.GetProperty("kind").GetString() == "match_outcome")
            {
                MatchOutcome = root.GetProperty("matchOutcome").GetString();
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var iteration = root.GetProperty("iteration").GetInt64();
            lock (gate)
                loopRequests.Add((iteration, body,
                    request.Headers.GetValues("X-Duck-Writer-Generation").Single()));
            if (Interlocked.Increment(ref loopPostAttempts) == 1)
            {
                FirstLoopPostEntered.TrySetResult();
                await ReleaseFirstLoopResponse.Task;
                return new HttpResponseMessage(firstLoopPostStatus);
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class ReceiptResponseHandler(HttpStatusCode receiptStatus) : HttpMessageHandler
    {
        private readonly object gate = new();
        private readonly List<(long Iteration, byte[] Payload, string? WriterGeneration)> loopRequests = [];
        private int loopPostAttempts;
        public TaskCompletionSource FirstLoopPostCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<(long Iteration, byte[] Payload, string? WriterGeneration)> LoopRequests
        {
            get { lock (gate) return loopRequests.ToArray(); }
        }
        public string? MatchOutcome { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri?.AbsolutePath.EndsWith("/session", StringComparison.Ordinal) == true)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"runId\":\"tail-run\",\"writerGeneration\":\"test-generation\"}"),
                    };
                return new HttpResponseMessage(receiptStatus);
            }

            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.GetProperty("kind").GetString() == "match_outcome")
            {
                MatchOutcome = root.GetProperty("matchOutcome").GetString();
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var iteration = root.GetProperty("iteration").GetInt64();
            lock (gate)
                loopRequests.Add((iteration, body,
                    request.Headers.GetValues("X-Duck-Writer-Generation").Single()));
            if (Interlocked.Increment(ref loopPostAttempts) == 1)
            {
                FirstLoopPostCompleted.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}

internal static class JsonDocumentAssertions
{
    public static void IdenticalBodies(JsonDocument[] documents)
    {
        Assert.NotEmpty(documents);
        var expected = documents[0].RootElement.GetRawText();
        Assert.All(documents, document => Assert.Equal(expected, document.RootElement.GetRawText()));
    }
}
