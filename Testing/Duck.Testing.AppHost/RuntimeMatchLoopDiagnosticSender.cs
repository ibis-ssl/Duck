using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using Duck.Testing.RefereeDriver;

namespace Duck.Testing.AppHost;

/// <summary>Queues loop diagnostics without waiting on HTTP or file I/O on the match thread.</summary>
internal sealed class RuntimeMatchLoopDiagnosticSender : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Uri endpoint;
    private readonly string runId;
    private readonly HttpClient httpClient;
    private readonly CancellationTokenSource deliveryCancellation = new();
    private readonly Channel<byte[]> queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = true,
    });
    private readonly Task pump;
    private long enqueued;
    private long rejected;
    private long deliveryFailures;
    private int completed;

    internal RuntimeMatchLoopDiagnosticSender(Uri endpoint, string runId, string token)
    {
        if (!endpoint.IsLoopback) throw new ArgumentException("RuntimeHost diagnostics must use loopback.", nameof(endpoint));
        this.endpoint = new UriBuilder(endpoint) { Path = "/diagnostics/match-loop" }.Uri;
        this.runId = runId;
        httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        httpClient.DefaultRequestHeaders.Add("X-Duck-RunId", runId);
        pump = PumpAsync();
    }

    internal bool TryEnqueue(RefereeLoopDecisionRecord record)
    {
        if (Volatile.Read(ref completed) != 0) return Reject();
        try
        {
            var eventPayload = new RuntimeMatchLoopDiagnosticEvent(1, "loop", runId, record.LoopName,
                record.Iteration, "in_progress", GetObservedAtUtc(record), record);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(eventPayload, JsonOptions);
            if (bytes.Length > 8 * 1024 || !queue.Writer.TryWrite(bytes)) return Reject();
            Interlocked.Increment(ref enqueued);
            return true;
        }
        catch
        {
            return Reject();
        }
    }

    internal async Task CompleteAsync(TimeSpan drainTimeout, string matchOutcome)
    {
        if (Interlocked.Exchange(ref completed, 1) == 0) queue.Writer.TryComplete();
        try { await pump.WaitAsync(drainTimeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            Interlocked.Increment(ref deliveryFailures);
            deliveryCancellation.Cancel();
            try { await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { Interlocked.Increment(ref deliveryFailures); }
        }

        if (pump.IsCompleted && matchOutcome is "match_completed" or "match_start_failed" or "match_failed" or "match_canceled")
        {
            var outcome = new RuntimeMatchLoopDiagnosticEvent(1, "match_outcome", runId, null, null,
                matchOutcome, DateTimeOffset.UtcNow, null);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(outcome, JsonOptions);
            if (!await SendPayloadAsync(bytes).ConfigureAwait(false)) Interlocked.Increment(ref deliveryFailures);
        }
    }

    internal (long Enqueued, long Rejected, long DeliveryFailures) Snapshot() =>
        (Interlocked.Read(ref enqueued), Interlocked.Read(ref rejected), Interlocked.Read(ref deliveryFailures));

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref completed) == 0)
            await CompleteAsync(TimeSpan.FromSeconds(15), "match_canceled").ConfigureAwait(false);
        else if (!pump.IsCompleted)
            deliveryCancellation.Cancel();
        deliveryCancellation.Dispose();
        httpClient.Dispose();
    }

    private async Task PumpAsync()
    {
        await foreach (var payload in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (!await SendPayloadAsync(payload).ConfigureAwait(false))
                    Interlocked.Increment(ref deliveryFailures);
            }
            catch
            {
                Interlocked.Increment(ref deliveryFailures);
            }
        }
    }

    private async Task<bool> SendPayloadAsync(byte[] payload)
    {
        try
        {
            using var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await httpClient.PostAsync(endpoint, content, deliveryCancellation.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static DateTimeOffset GetObservedAtUtc(RefereeLoopDecisionRecord record) =>
        record.ObservedTimestamps?.UdpReceivedAtUtc ??
        record.ObservedTimestamps?.ApiAcquiredAtUtc ??
        record.LifecycleTimestamps?.UdpReceivedAtUtc ??
        record.LifecycleTimestamps?.ApiAcquiredAtUtc ??
        record.ComparisonTimestamps?.UdpReceivedAtUtc ??
        record.ComparisonTimestamps?.ApiAcquiredAtUtc ??
        record.RunningSampleTimestamps?.UdpReceivedAtUtc ??
        record.RunningSampleTimestamps?.ApiAcquiredAtUtc ??
        record.PendingActionBeforeTimestamps?.UdpReceivedAtUtc ??
        record.PendingActionBeforeTimestamps?.ApiAcquiredAtUtc ??
        record.StartedAtUtc;

    private sealed record RuntimeMatchLoopDiagnosticEvent(
        int SchemaVersion,
        string Kind,
        string RunId,
        string? LoopName,
        long? Iteration,
        string MatchOutcome,
        DateTimeOffset ObservedAtUtc,
        RefereeLoopDecisionRecord? Record);

    private bool Reject()
    {
        Interlocked.Increment(ref rejected);
        return false;
    }
}
