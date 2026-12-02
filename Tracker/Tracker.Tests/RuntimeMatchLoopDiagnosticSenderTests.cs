using System.Net;
using System.Text.Json;
using Duck.Testing.AppHost;
using Duck.Testing.RefereeDriver;

namespace Tracker.Tests;

public sealed class RuntimeMatchLoopDiagnosticSenderTests
{
    [Theory]
    [InlineData("match_completed")]
    [InlineData("match_start_failed")]
    public async Task CompleteAsyncPreservesLatestValidObservationAndFinalAttemptWhenQueueIsFull(string outcome)
    {
        var handler = new BlockingFirstRequestHandler();
        using var client = new HttpClient(handler);
        await using var sender = new RuntimeMatchLoopDiagnosticSender(
            new Uri("http://127.0.0.1:5000"), "tail-run", "test-token", client);

        Assert.True(sender.TryEnqueue(CreateRecord("ordinary", 1)));
        await handler.FirstRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        for (var iteration = 2; iteration <= 65; iteration++)
            Assert.True(sender.TryEnqueue(CreateRecord("ordinary", iteration)));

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
            Assert.Equal((65, 2, 0), sender.Snapshot());
        }
        finally
        {
            foreach (var document in events) document.Dispose();
        }
    }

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
