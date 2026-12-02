using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using Duck.Testing.RefereeDriver;
using Tracker.Diagnostics.Mcap;

namespace Duck.Testing.AppHost;

/// <summary>Queues loop diagnostics without waiting on HTTP or file I/O on the match thread.</summary>
internal sealed class RuntimeMatchLoopDiagnosticSender : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan TailDeliveryReserve = TimeSpan.FromSeconds(7);
    private readonly Uri endpoint;
    private readonly string runId;
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly CancellationTokenSource deliveryCancellation = new();
    private readonly object tailGate = new();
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
    private bool hasLatestAttempt;
    private TailRecord? latestAttempt;
    private bool latestAttemptUnsendable;
    private bool hasLatestValidObservation;
    private TailRecord? latestValidObservation;
    private bool latestValidObservationUnsendable;

    internal RuntimeMatchLoopDiagnosticSender(Uri endpoint, string runId, string token, HttpClient? httpClient = null)
    {
        if (!endpoint.IsLoopback) throw new ArgumentException("RuntimeHost diagnostics must use loopback.", nameof(endpoint));
        this.endpoint = new UriBuilder(endpoint) { Path = "/diagnostics/match-loop" }.Uri;
        this.runId = runId;
        ownsHttpClient = httpClient is null;
        this.httpClient = httpClient ?? new HttpClient { Timeout = RequestTimeout };
        this.httpClient.Timeout = RequestTimeout;
        this.httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        this.httpClient.DefaultRequestHeaders.Add("X-Duck-RunId", runId);
        pump = PumpAsync();
    }

    internal bool TryEnqueue(RefereeLoopDecisionRecord record)
    {
        lock (tailGate)
        {
            if (completed != 0) return Reject();

            var currentObservation = HasCurrentObservation(record);
            byte[]? bytes = null;
            try
            {
                var eventPayload = new RuntimeMatchLoopDiagnosticEvent(1, "loop", runId, record.LoopName,
                    record.Iteration, "in_progress", GetObservedAtUtc(record), record);
                bytes = JsonSerializer.SerializeToUtf8Bytes(eventPayload, JsonOptions);
            }
            catch
            {
                SetTail(record, null, currentObservation, unsendable: true);
                return Reject();
            }

            var fitsPayloadLimit = bytes.Length <= 8 * 1024;
            SetTail(record, fitsPayloadLimit ? bytes : null, currentObservation, unsendable: !fitsPayloadLimit);
            if (!fitsPayloadLimit || !queue.Writer.TryWrite(bytes)) return Reject();
            Interlocked.Increment(ref enqueued);
            return true;
        }
    }

    internal async Task CompleteAsync(TimeSpan drainTimeout, string matchOutcome)
    {
        using var completionDeadline = new CancellationTokenSource(drainTimeout);
        lock (tailGate)
        {
            if (Interlocked.Exchange(ref completed, 1) == 0) queue.Writer.TryComplete();
        }

        // Keep enough of the caller's single deadline for the three terminal writes.
        // Ordinary queued diagnostics can use only the earlier portion of the budget.
        var queueDrainBudget = drainTimeout > TailDeliveryReserve
            ? drainTimeout - TailDeliveryReserve
            : TimeSpan.Zero;
        if (!pump.IsCompleted && queueDrainBudget > TimeSpan.Zero)
        {
            try { await pump.WaitAsync(queueDrainBudget).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }

        if (!pump.IsCompleted)
        {
            Interlocked.Increment(ref deliveryFailures);
            deliveryCancellation.Cancel();
        }

        TailRecord? finalAttempt;
        TailRecord? finalValidObservation;
        bool finalAttemptMissing;
        bool finalValidObservationMissing;
        lock (tailGate)
        {
            finalAttempt = latestAttempt;
            finalValidObservation = latestValidObservation;
            finalAttemptMissing = hasLatestAttempt && latestAttemptUnsendable;
            finalValidObservationMissing = hasLatestValidObservation && latestValidObservationUnsendable;
        }

        if (finalValidObservationMissing) Interlocked.Increment(ref deliveryFailures);
        else if (finalValidObservation is not null &&
            !await SendTailPayloadAsync(finalValidObservation.Payload, completionDeadline.Token).ConfigureAwait(false))
            Interlocked.Increment(ref deliveryFailures);

        if (finalAttemptMissing) Interlocked.Increment(ref deliveryFailures);
        else if (finalAttempt is not null && !SameTail(finalAttempt, finalValidObservation) &&
            !await SendTailPayloadAsync(finalAttempt.Payload, completionDeadline.Token).ConfigureAwait(false))
            Interlocked.Increment(ref deliveryFailures);

        if (matchOutcome is "match_completed" or "match_start_failed" or "match_failed" or "match_canceled")
        {
            var outcome = new RuntimeMatchLoopDiagnosticEvent(1, "match_outcome", runId, null, null,
                matchOutcome, DateTimeOffset.UtcNow, null);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(outcome, JsonOptions);
            if (!await SendTailPayloadAsync(bytes, completionDeadline.Token).ConfigureAwait(false))
                Interlocked.Increment(ref deliveryFailures);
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
        if (ownsHttpClient) httpClient.Dispose();
    }

    private async Task PumpAsync()
    {
        await foreach (var payload in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                var statusCode = await SendPayloadAsync(payload, deliveryCancellation.Token).ConfigureAwait(false);
                if (!IsSuccessStatusCode(statusCode))
                    Interlocked.Increment(ref deliveryFailures);
            }
            catch
            {
                Interlocked.Increment(ref deliveryFailures);
            }
        }
    }

    private async Task<HttpStatusCode?> SendPayloadAsync(byte[] payload, CancellationToken cancellationToken)
    {
        try
        {
            using var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await httpClient.PostAsync(endpoint, content, cancellationToken).ConfigureAwait(false);
            return response.StatusCode;
        }
        catch { return null; }
    }

    private async Task<bool> SendTailPayloadAsync(byte[] payload, CancellationToken deadlineToken)
    {
        while (!deadlineToken.IsCancellationRequested)
        {
            var statusCode = await SendPayloadAsync(payload, deadlineToken).ConfigureAwait(false);
            if (IsSuccessStatusCode(statusCode)) return true;
            if (statusCode != HttpStatusCode.ServiceUnavailable) return false;

            try { await Task.Delay(RetryDelay, deadlineToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }

        return false;
    }

    private static bool IsSuccessStatusCode(HttpStatusCode? statusCode) =>
        statusCode is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices;

    private void SetTail(RefereeLoopDecisionRecord record, byte[]? payload, bool currentObservation, bool unsendable)
    {
        var tail = payload is null ? null : new TailRecord(
            new MatchLoopRecordId(runId, record.LoopName, record.Iteration), payload);
        hasLatestAttempt = true;
        latestAttempt = tail;
        latestAttemptUnsendable = unsendable;
        if (!currentObservation) return;
        hasLatestValidObservation = true;
        latestValidObservation = tail;
        latestValidObservationUnsendable = unsendable;
    }

    private static bool HasCurrentObservation(RefereeLoopDecisionRecord record) =>
        record.ObservedSnapshot is not null || record.LifecycleObservation is not null ||
        record.ContinuationState is not null;

    private static bool SameTail(TailRecord left, TailRecord? right) => right is not null &&
        left.Id == right.Id && left.Payload.AsSpan().SequenceEqual(right.Payload);

    internal static DateTimeOffset GetObservedAtUtc(RefereeLoopDecisionRecord record) =>
        record.ObservedTimestamps?.UdpReceivedAtUtc ??
        record.ObservedTimestamps?.ApiAcquiredAtUtc ??
        record.LifecycleTimestamps?.UdpReceivedAtUtc ??
        record.LifecycleTimestamps?.ApiAcquiredAtUtc ??
        record.ContinuationReadAtUtc ??
        record.ContinuationReadFailureAtUtc ??
        record.Operations?.LastOrDefault()?.CompletedAtUtc ??
        record.ActionEvidence?.LastOrDefault()?.AtUtc ??
        record.CompletedAtUtc;

    private sealed record RuntimeMatchLoopDiagnosticEvent(
        int SchemaVersion,
        string Kind,
        string RunId,
        string? LoopName,
        long? Iteration,
        string MatchOutcome,
        DateTimeOffset ObservedAtUtc,
        RefereeLoopDecisionRecord? Record);

    private sealed record TailRecord(MatchLoopRecordId Id, byte[] Payload);

    private bool Reject()
    {
        Interlocked.Increment(ref rejected);
        return false;
    }
}
