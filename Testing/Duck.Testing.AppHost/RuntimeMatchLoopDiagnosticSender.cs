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
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
            if (bytes.Length > 8 * 1024 || !queue.Writer.TryWrite(bytes)) return Reject();
            Interlocked.Increment(ref enqueued);
            return true;
        }
        catch
        {
            return Reject();
        }
    }

    internal async Task CompleteAsync(TimeSpan drainTimeout)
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
    }

    internal (long Enqueued, long Rejected, long DeliveryFailures) Snapshot() =>
        (Interlocked.Read(ref enqueued), Interlocked.Read(ref rejected), Interlocked.Read(ref deliveryFailures));

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref completed) == 0)
            await CompleteAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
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
                using var content = new ByteArrayContent(payload);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var response = await httpClient.PostAsync(endpoint, content, deliveryCancellation.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) Interlocked.Increment(ref deliveryFailures);
            }
            catch
            {
                Interlocked.Increment(ref deliveryFailures);
            }
        }
    }

    private bool Reject()
    {
        Interlocked.Increment(ref rejected);
        return false;
    }
}
