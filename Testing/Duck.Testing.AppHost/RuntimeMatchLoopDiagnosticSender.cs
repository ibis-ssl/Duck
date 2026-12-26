using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Duck.Testing.RefereeDriver;
using Tracker.Diagnostics.Mcap;

namespace Duck.Testing.AppHost;

/// <summary>試合の判断を内部 HTTP で送り、応答を試合進行側では待たない送信器です。</summary>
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
    private readonly SemaphoreSlim writerGenerationGate = new(1, 1);
    private readonly Dictionary<MatchLoopRecordId, DeliveryEntry> deliveryLedger = new();
    private readonly Dictionary<string, long> generatedLastIterations = new(StringComparer.Ordinal);
    private readonly Dictionary<DeliveryConflictKey, MatchLoopDeliveryConflict> deliveryConflicts = new();
    private readonly Channel<PendingPayload> queue = Channel.CreateBounded<PendingPayload>(new BoundedChannelOptions(64)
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
    private int disposed;
    private bool hasLatestAttempt;
    private TailRecord? latestAttempt;
    private bool latestAttemptUnsendable;
    private bool hasLatestValidObservation;
    private TailRecord? latestValidObservation;
    private bool latestValidObservationUnsendable;
    private string? writerGeneration;

    /// <summary>一つの試合の診断送信と書き込み世代の確認を開始します。</summary>
    /// <param name="endpoint">同じホスト内の RuntimeHost 診断接続先。</param>
    /// <param name="runId">今回の試合 ID。</param>
    /// <param name="token">今回の試合専用の認証値。</param>
    /// <param name="httpClient">指定時は使い回す HTTP クライアント。省略時はこの送信器で作成します。</param>
    /// <exception cref="ArgumentException">診断接続先がループバックでないとき。</exception>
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

    /// <summary>試合進行を待たせず周回の診断を受け取り、通常の送信枠に入れます。</summary>
    /// <param name="record">一周回分の、確定した審判の判断と入力。</param>
    /// <returns>送信待ちに入ったか、同じ ID と本文が登録済みの場合は true。HTTP の受理は示しません。</returns>
    internal bool TryEnqueue(RefereeLoopDecisionRecord record)
    {
        lock (tailGate)
        {
            generatedLastIterations[record.LoopName] = Math.Max(record.Iteration,
                generatedLastIterations.GetValueOrDefault(record.LoopName));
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
                var failedPayloadRegistration = RegisterDelivery(record, null);
                if (failedPayloadRegistration != DeliveryRegistration.Conflict)
                    SetTail(record, null, currentObservation, unsendable: true);
                return Reject();
            }

            var fitsPayloadLimit = bytes.Length <= 8 * 1024;
            var registration = RegisterDelivery(record, bytes);
            if (registration == DeliveryRegistration.Conflict) return Reject();
            SetTail(record, fitsPayloadLimit ? bytes : null, currentObservation, unsendable: !fitsPayloadLimit);
            if (registration == DeliveryRegistration.Duplicate) return true;
            if (!fitsPayloadLimit || !queue.Writer.TryWrite(new PendingPayload(bytes,
                    new MatchLoopRecordId(runId, record.LoopName, record.Iteration)))) return Reject();
            Interlocked.Increment(ref enqueued);
            return true;
        }
    }

    /// <summary>新しい周回の受け付けを閉じ、期限内に末尾と試合結果を優先して送ります。</summary>
    /// <param name="drainTimeout">通常キューの排出、末尾の送信、受理の照合に使う共通の期限。</param>
    /// <param name="matchOutcome">送る試合の最終結果。</param>
    /// <returns>終了時の診断送信と照合が終わるタスク。</returns>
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
            !await SendTailPayloadAsync(finalValidObservation.Payload, finalValidObservation.Id,
                completionDeadline.Token).ConfigureAwait(false))
            Interlocked.Increment(ref deliveryFailures);

        if (finalAttemptMissing) Interlocked.Increment(ref deliveryFailures);
        else if (finalAttempt is not null && !SameTail(finalAttempt, finalValidObservation) &&
            !await SendTailPayloadAsync(finalAttempt.Payload, finalAttempt.Id, completionDeadline.Token).ConfigureAwait(false))
            Interlocked.Increment(ref deliveryFailures);

        if (matchOutcome is "match_completed" or "match_start_failed" or "match_failed" or "match_canceled")
        {
            var outcome = new RuntimeMatchLoopDiagnosticEvent(1, "match_outcome", runId, null, null,
                matchOutcome, DateTimeOffset.UtcNow, null);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(outcome, JsonOptions);
            if (!await SendTailPayloadAsync(bytes, null, completionDeadline.Token).ConfigureAwait(false))
                Interlocked.Increment(ref deliveryFailures);
        }

        await ReconcileUnknownEntriesAsync(completionDeadline.Token).ConfigureAwait(false);
    }

    /// <summary>診断送信で現在までに数えた件数を読み取ります。</summary>
    /// <returns>送信待ちに入れた件数、受け付けなかった件数、送信処理の失敗件数の順。</returns>
    internal (long Enqueued, long Rejected, long DeliveryFailures) Snapshot() =>
        (Interlocked.Read(ref enqueued), Interlocked.Read(ref rejected), Interlocked.Read(ref deliveryFailures));

    /// <summary>通常送信待ちの受け付けを閉じ、残っている通常の診断送信を取り消します。</summary>
    internal void CancelPendingDiagnostics()
    {
        lock (tailGate)
        {
            if (Interlocked.Exchange(ref completed, 1) == 0) queue.Writer.TryComplete();
        }

        try { deliveryCancellation.Cancel(); }
        catch { }
    }

    /// <summary>試合結果に残すために、送信台帳と末尾の状態を取り出します。</summary>
    /// <returns>書き込み世代、ID ごとの送信結果、照合に使う末尾の情報。</returns>
    internal MatchLoopDeliverySnapshot DeliverySnapshot()
    {
        lock (tailGate)
        {
            return new(writerGeneration, Interlocked.Read(ref enqueued), Interlocked.Read(ref rejected),
                Interlocked.Read(ref deliveryFailures), new Dictionary<string, long>(generatedLastIterations, StringComparer.Ordinal),
                deliveryLedger.Values
                    .OrderBy(entry => entry.Id.LoopName, StringComparer.Ordinal)
                    .ThenBy(entry => entry.Id.Iteration)
                    .Select(entry => new MatchLoopDeliveryRecord(entry.Id.RunId, entry.Id.LoopName,
                        entry.Id.Iteration, entry.PayloadSha256, entry.State, entry.Attempts,
                        entry.LastHttpStatus, entry.Resolution))
                    .ToArray(), deliveryConflicts.Values.ToArray(),
                ToSnapshotTail(latestAttempt), ToSnapshotTail(latestValidObservation),
                hasLatestAttempt, hasLatestValidObservation,
                latestAttemptUnsendable, latestValidObservationUnsendable);
        }
    }

    /// <summary>未終了なら取り消しとして送信を終え、送信器が所有する通信資源を解放します。</summary>
    /// <returns>診断の終了と資源の解放を待つ処理。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            if (Volatile.Read(ref completed) == 0)
                await CompleteAsync(TimeSpan.FromSeconds(15), "match_canceled").ConfigureAwait(false);
            else if (!pump.IsCompleted)
                deliveryCancellation.Cancel();
        }
        finally
        {
            deliveryCancellation.Dispose();
            if (ownsHttpClient) httpClient.Dispose();
        }
    }

    private async Task PumpAsync()
    {
        var cancellationToken = deliveryCancellation.Token;
        try
        {
            var generation = await EnsureWriterGenerationAsync(cancellationToken).ConfigureAwait(false);
            // Process startup does not guarantee that the diagnostics endpoint can identify its writer yet.
            if (generation is null && await queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                generation = await WaitForWriterGenerationAsync(cancellationToken).ConfigureAwait(false);
            if (generation is null) return;

            await foreach (var pending in queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (cancellationToken.IsCancellationRequested) break;
                try
                {
                    if (pending.Id is { } id)
                        await SendRecordAsync(pending.Payload, id, cancellationToken).ConfigureAwait(false);
                    else
                    {
                        var statusCode = await SendPayloadAsync(pending.Payload, generation, cancellationToken)
                            .ConfigureAwait(false);
                        if (!IsSuccessStatusCode(statusCode)) Interlocked.Increment(ref deliveryFailures);
                    }

                    if (pending.Id is { } sentId && GetEntryState(sentId) != "accepted")
                        Interlocked.Increment(ref deliveryFailures);
                }
                catch { Interlocked.Increment(ref deliveryFailures); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { Interlocked.Increment(ref deliveryFailures); }
    }

    private async Task<HttpStatusCode?> SendPayloadAsync(byte[] payload, string generation,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Add("X-Duck-Writer-Generation", generation);
            request.Content = new ByteArrayContent(payload);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.StatusCode;
        }
        catch { return null; }
    }

    private async Task<HttpStatusCode?> SendRecordAsync(byte[] payload, MatchLoopRecordId id,
        CancellationToken cancellationToken)
    {
        if (GetEntryState(id) == "accepted") return HttpStatusCode.Accepted;
        var generation = await EnsureWriterGenerationAsync(cancellationToken).ConfigureAwait(false);
        if (generation is null) return null;

        UpdateEntry(id, entry =>
        {
            entry.Attempts++;
            entry.State = "unknown";
            entry.Resolution = "awaiting_response";
        });
        var statusCode = await SendPayloadAsync(payload, generation, cancellationToken).ConfigureAwait(false);
        UpdateEntry(id, entry =>
        {
            entry.LastHttpStatus = statusCode is null ? null : (int)statusCode.Value;
            if (statusCode == HttpStatusCode.Accepted)
            {
                entry.State = "accepted";
                entry.Resolution = "http_accepted";
            }
            else if (statusCode is not null && statusCode != HttpStatusCode.ServiceUnavailable &&
                statusCode != HttpStatusCode.PreconditionFailed)
            {
                entry.State = "rejected";
                entry.Resolution = $"http_{(int)statusCode.Value}";
            }
            else if (statusCode == HttpStatusCode.ServiceUnavailable)
            {
                if (entry.State != "unknown") entry.State = "rejected";
                entry.Resolution = "temporary_unavailable";
            }
            else
            {
                entry.State = "unknown";
                entry.Resolution = statusCode == HttpStatusCode.PreconditionFailed
                    ? "writer_generation_mismatch"
                    : "response_unknown";
            }
        });
        return statusCode;
    }

    private async Task<string?> WaitForWriterGenerationAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (await EnsureWriterGenerationAsync(cancellationToken).ConfigureAwait(false) is { } generation)
                    return generation;
                await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        return null;
    }

    private async Task<string?> EnsureWriterGenerationAsync(CancellationToken cancellationToken)
    {
        lock (tailGate)
        {
            if (!string.IsNullOrWhiteSpace(writerGeneration)) return writerGeneration;
        }

        try { await writerGenerationGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return null; }
        catch (ObjectDisposedException) { return null; }
        try
        {
            lock (tailGate)
            {
                if (!string.IsNullOrWhiteSpace(writerGeneration)) return writerGeneration;
            }

            try
            {
                var sessionUri = new UriBuilder(endpoint) { Path = "/diagnostics/match-loop/session" }.Uri;
                using var response = await httpClient.GetAsync(sessionUri, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK) return null;
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (!string.Equals(document.RootElement.GetProperty("runId").GetString(), runId, StringComparison.Ordinal))
                    return null;
                var value = document.RootElement.GetProperty("writerGeneration").GetString();
                if (string.IsNullOrWhiteSpace(value)) return null;
                lock (tailGate) writerGeneration = value;
                return value;
            }
            catch { return null; }
        }
        finally { writerGenerationGate.Release(); }
    }

    private string? GetEntryState(MatchLoopRecordId id)
    {
        lock (tailGate) return deliveryLedger.TryGetValue(id, out var entry) ? entry.State : null;
    }

    private void UpdateEntry(MatchLoopRecordId id, Action<DeliveryEntry> update)
    {
        lock (tailGate)
        {
            if (deliveryLedger.TryGetValue(id, out var entry))
            {
                update(entry);
                entry.Version++;
            }
        }
    }

    private bool IsUnknownAtVersion(MatchLoopRecordId id, long version)
    {
        lock (tailGate)
            return deliveryLedger.TryGetValue(id, out var entry) && entry.State == "unknown" &&
                entry.Version == version;
    }

    private bool UpdateUnknownAtVersion(MatchLoopRecordId id, long version, Action<DeliveryEntry> update)
    {
        lock (tailGate)
        {
            if (!deliveryLedger.TryGetValue(id, out var entry) || entry.State != "unknown" ||
                entry.Version != version)
                return false;
            update(entry);
            entry.Version++;
            return true;
        }
    }

    private DeliveryRegistration RegisterDelivery(RefereeLoopDecisionRecord record, byte[]? payload)
    {
        var id = new MatchLoopRecordId(runId, record.LoopName, record.Iteration);
        var hash = payload is null ? null : Convert.ToHexStringLower(SHA256.HashData(payload));
        if (deliveryLedger.TryGetValue(id, out var existing))
        {
            if (string.Equals(existing.PayloadSha256, hash, StringComparison.Ordinal))
                return DeliveryRegistration.Duplicate;
            var conflictKey = new DeliveryConflictKey(id, hash);
            deliveryConflicts.TryAdd(conflictKey, new MatchLoopDeliveryConflict(id.RunId, id.LoopName,
                id.Iteration, hash, "rejected", "local_id_payload_conflict"));
            Interlocked.Increment(ref deliveryFailures);
            return DeliveryRegistration.Conflict;
        }

        deliveryLedger.Add(id, new DeliveryEntry(id, hash));
        return DeliveryRegistration.New;
    }

    /// <summary>結果が不明の送信を、同じ書き込み世代の受理記録と照合します。</summary>
    /// <param name="cancellationToken">受理記録を確認できる残りの期限を通知するトークン。</param>
    /// <returns>照合が終わるタスク。期限内に分からない記録は結果不明のままです。</returns>
    internal async Task ReconcileUnknownEntriesAsync(CancellationToken cancellationToken)
    {
        UnknownDeliveryCandidate[] unknown;
        lock (tailGate)
        {
            unknown = deliveryLedger.Values.Where(entry => entry.State == "unknown" &&
                    !string.IsNullOrWhiteSpace(entry.PayloadSha256))
                .Select(entry => new UnknownDeliveryCandidate(entry.Id, entry.PayloadSha256!, entry.Version))
                .ToArray();
        }

        foreach (var entry in unknown)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (!IsUnknownAtVersion(entry.Id, entry.Version)) continue;
            var result = await QueryReceiptAsync(entry.Id, entry.PayloadSha256, cancellationToken).ConfigureAwait(false);
            if (result == ReceiptResolution.Accepted)
                UpdateUnknownAtVersion(entry.Id, entry.Version, current =>
                {
                    current.State = "accepted";
                    current.Resolution = "same_generation_receipt";
                });
            else if (result == ReceiptResolution.NotFound)
            {
                UpdateUnknownAtVersion(entry.Id, entry.Version, current =>
                {
                    current.State = "unknown";
                    current.Resolution = "same_generation_not_found_pending_final_readback";
                });
                var tailPayload = FindTailPayload(entry.Id);
                if (tailPayload is not null && CanRetryUnknownTail(entry.Id, tailPayload))
                {
                    await SendTailPayloadAsync(tailPayload, entry.Id, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (result == ReceiptResolution.TemporaryUnavailable)
            {
                UpdateUnknownAtVersion(entry.Id, entry.Version, current =>
                    current.Resolution = "receipt_temporary_unavailable");
                var tailPayload = FindTailPayload(entry.Id);
                if (tailPayload is not null && CanRetryUnknownTail(entry.Id, tailPayload))
                    await SendTailPayloadAsync(tailPayload, entry.Id, cancellationToken).ConfigureAwait(false);
            }
            else
                UpdateUnknownAtVersion(entry.Id, entry.Version, current =>
                {
                    current.State = "unknown";
                    current.Resolution = result.ToString().ToLowerInvariant();
                });
        }
    }

    private byte[]? FindTailPayload(MatchLoopRecordId id)
    {
        lock (tailGate)
        {
            if (latestValidObservation?.Id == id) return latestValidObservation.Payload;
            if (latestAttempt?.Id == id) return latestAttempt.Payload;
            return null;
        }
    }

    private sealed record UnknownDeliveryCandidate(MatchLoopRecordId Id, string PayloadSha256, long Version);

    private async Task<ReceiptResolution> QueryReceiptAsync(MatchLoopRecordId id, string payloadSha256,
        CancellationToken cancellationToken)
    {
        var generation = await EnsureWriterGenerationAsync(cancellationToken).ConfigureAwait(false);
        if (generation is null) return ReceiptResolution.Unknown;
        var receiptUri = new UriBuilder(endpoint)
        {
            Path = "/diagnostics/match-loop/receipt",
            Query = $"loopName={Uri.EscapeDataString(id.LoopName)}&iteration={id.Iteration}&payloadSha256={payloadSha256}",
        }.Uri;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, receiptUri);
            request.Headers.Add("X-Duck-Writer-Generation", generation);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return ReceiptResolution.NotFound;
            if (response.StatusCode == HttpStatusCode.PreconditionFailed) return ReceiptResolution.GenerationMismatch;
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                return ReceiptResolution.TemporaryUnavailable;
            if (response.StatusCode != HttpStatusCode.OK) return ReceiptResolution.Unknown;
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var actualHash = document.RootElement.GetProperty("payloadSha256").GetString();
            return string.Equals(actualHash, payloadSha256, StringComparison.OrdinalIgnoreCase)
                ? ReceiptResolution.Accepted
                : ReceiptResolution.PayloadMismatch;
        }
        catch { return ReceiptResolution.Unknown; }
    }

    private async Task<bool> SendTailPayloadAsync(byte[] payload, MatchLoopRecordId? id,
        CancellationToken deadlineToken)
    {
        var generation = await WaitForWriterGenerationAsync(deadlineToken).ConfigureAwait(false);
        if (generation is null) return false;

        if (id is { } recordId)
        {
            var existingState = GetEntryState(recordId);
            if (existingState == "accepted") return true;
            if (existingState == "rejected") return false;
            if (existingState == "unknown" && !CanRetryUnknownTail(recordId, payload)) return false;
        }

        while (!deadlineToken.IsCancellationRequested)
        {
            var statusCode = id is { } matchLoopId
                ? await SendRecordAsync(payload, matchLoopId, deadlineToken).ConfigureAwait(false)
                : await SendPayloadAsync(payload, generation, deadlineToken).ConfigureAwait(false);
            if (IsSuccessStatusCode(statusCode)) return true;
            if (statusCode != HttpStatusCode.ServiceUnavailable) return false;

            try { await Task.Delay(RetryDelay, deadlineToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }

        return false;
    }

    private bool CanRetryUnknownTail(MatchLoopRecordId id, byte[] payload)
    {
        var payloadSha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        lock (tailGate)
        {
            return deliveryLedger.TryGetValue(id, out var entry) && entry.State == "unknown" &&
                entry.LastHttpStatus == (int)HttpStatusCode.ServiceUnavailable &&
                string.Equals(entry.PayloadSha256, payloadSha256, StringComparison.Ordinal);
        }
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

    private static MatchLoopDeliveryTail? ToSnapshotTail(TailRecord? tail) => tail is null
        ? null
        : new MatchLoopDeliveryTail(tail.Id.RunId, tail.Id.LoopName, tail.Id.Iteration,
            Convert.ToHexStringLower(SHA256.HashData(tail.Payload)));

    /// <summary>現在の判断に使った観測時刻を優先し、なければ失敗や処理の時刻を使います。</summary>
    /// <param name="record">MCAP の観測時刻を決める対象の周回。</param>
    /// <returns>型付き診断に記録する元の UTC 時刻。</returns>
    internal static DateTimeOffset GetObservedAtUtc(RefereeLoopDecisionRecord record)
    {
        if ((record.SocketBoundary ?? record.PreSendBoundary) is { } boundary)
            return boundary.Timestamps.UdpReceivedAtUtc ?? boundary.Timestamps.ApiAcquiredAtUtc ?? record.CompletedAtUtc;

        return record.ObservedTimestamps?.UdpReceivedAtUtc ??
            record.ObservedTimestamps?.ApiAcquiredAtUtc ??
            record.LifecycleTimestamps?.UdpReceivedAtUtc ??
            record.LifecycleTimestamps?.ApiAcquiredAtUtc ??
            record.ContinuationReadAtUtc ??
            record.ContinuationReadFailureAtUtc ??
            record.Operations?.LastOrDefault()?.CompletedAtUtc ??
            record.ActionEvidence?.LastOrDefault()?.AtUtc ??
            record.CompletedAtUtc;
    }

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

    private enum DeliveryRegistration { New, Duplicate, Conflict }
    private enum ReceiptResolution { Accepted, NotFound, GenerationMismatch, PayloadMismatch, TemporaryUnavailable, Unknown }

    private sealed record PendingPayload(byte[] Payload, MatchLoopRecordId? Id);

    private sealed class DeliveryEntry(MatchLoopRecordId id, string? payloadSha256)
    {
        public MatchLoopRecordId Id { get; } = id;
        public string? PayloadSha256 { get; } = payloadSha256;
        public long Version { get; set; }
        public string State { get; set; } = "unsent";
        public int Attempts { get; set; }
        public int? LastHttpStatus { get; set; }
        public string? Resolution { get; set; }
    }

    /// <summary>一つの周回を送信した経過と、最後に確認した状態です。</summary>
    /// <param name="RunId">診断が属する試合 ID。</param>
    /// <param name="LoopName">判断するループの名前。</param>
    /// <param name="Iteration">同じループ内の 1 始まりの周回番号。</param>
    /// <param name="PayloadSha256">送信対象の UTF-8 本文の SHA-256。本文を作れなかった場合は null。</param>
    /// <param name="State">未送信、受理、拒否、結果不明のいずれか。</param>
    /// <param name="Attempts">POST を試みた回数。</param>
    /// <param name="LastHttpStatus">直近の POST の HTTP 状態コード。応答を得られなければ null。</param>
    /// <param name="Resolution">最後の送信または照会で判定した理由。</param>
    internal sealed record MatchLoopDeliveryRecord(string RunId, string LoopName, long Iteration,
        string? PayloadSha256, string State, int Attempts, int? LastHttpStatus, string? Resolution);

    /// <summary>試合結果に添える診断の送信台帳と末尾の情報です。</summary>
    /// <param name="WriterGeneration">送信先として固定した書き込み世代。取得できていなければ null。</param>
    /// <param name="Enqueued">通常の送信待ちに入れた件数。</param>
    /// <param name="Rejected">送信待ちへの登録を受け付けなかった件数。</param>
    /// <param name="DeliveryFailures">送信処理で失敗と数えた件数。</param>
    /// <param name="GeneratedLastIterations">送信可否とは別に記録した、ループ名ごとの最後の生成番号。</param>
    /// <param name="Records">周回 ID ごとの送信結果。</param>
    /// <param name="Conflicts">同じ周回 ID で内容が異なった記録。</param>
    /// <param name="LatestAttempt">終端の照合に使う最終試行。</param>
    /// <param name="LatestValidObservation">終端の照合に使う最終有効観測。</param>
    /// <param name="HasLatestAttempt">周回の試行が一度でもあったか。</param>
    /// <param name="HasLatestValidObservation">有効な現在値を観測した周回が一度でもあったか。</param>
    /// <param name="LatestAttemptUnsendable">最終試行の本文を作れなかったか、送信サイズの上限を超えたか。</param>
    /// <param name="LatestValidObservationUnsendable">最終有効観測の本文を作れなかったか、送信サイズの上限を超えたか。</param>
    internal sealed record MatchLoopDeliverySnapshot(string? WriterGeneration, long Enqueued, long Rejected,
        long DeliveryFailures, IReadOnlyDictionary<string, long> GeneratedLastIterations,
        IReadOnlyList<MatchLoopDeliveryRecord> Records,
        IReadOnlyCollection<MatchLoopDeliveryConflict> Conflicts,
        MatchLoopDeliveryTail? LatestAttempt, MatchLoopDeliveryTail? LatestValidObservation,
        bool HasLatestAttempt, bool HasLatestValidObservation,
        bool LatestAttemptUnsendable, bool LatestValidObservationUnsendable);

    /// <summary>最終試行または最終有効観測を完成 MCAP と照合する情報です。</summary>
    /// <param name="RunId">診断が属する試合 ID。</param>
    /// <param name="LoopName">判断するループの名前。</param>
    /// <param name="Iteration">同じループ内の 1 始まりの周回番号。</param>
    /// <param name="PayloadSha256">読み戻した本文と照合する SHA-256。</param>
    internal sealed record MatchLoopDeliveryTail(string RunId, string LoopName, long Iteration, string PayloadSha256);

    /// <summary>同じ周回 ID への異なる内容を送信せず、競合として別に記録した結果です。</summary>
    /// <param name="RunId">診断が属する試合 ID。</param>
    /// <param name="LoopName">判断するループの名前。</param>
    /// <param name="Iteration">同じループ内の 1 始まりの周回番号。</param>
    /// <param name="PayloadSha256">送信対象の UTF-8 本文の SHA-256。本文を作れなかった場合は null。</param>
    /// <param name="State">競合した本文の送信状態。</param>
    /// <param name="Resolution">競合として記録した理由。</param>
    internal sealed record MatchLoopDeliveryConflict(string RunId, string LoopName, long Iteration,
        string? PayloadSha256, string State, string Resolution);

    private readonly record struct DeliveryConflictKey(MatchLoopRecordId Id, string? PayloadSha256);

    private bool Reject()
    {
        Interlocked.Increment(ref rejected);
        return false;
    }
}
