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
}
