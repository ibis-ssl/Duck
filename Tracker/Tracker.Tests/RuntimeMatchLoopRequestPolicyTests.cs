using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

public sealed class RuntimeMatchLoopRequestPolicyTests
{
    /// <summary>書き込みの一時停止と台帳の容量不足に異なる HTTP 応答を返すことを確認します。</summary>
    [Theory]
    [InlineData("WriterUnavailable", HttpStatusCode.ServiceUnavailable)]
    [InlineData("CapacityExceeded", HttpStatusCode.InsufficientStorage)]
    public void MatchLoopHttpStatusSeparatesTemporaryWriterUnavailabilityFromFullLedger(string resultName, HttpStatusCode expected)
    {
        var result = Enum.Parse<RuntimeVisionDiagnosticsHttpService.MatchLoopWriteResult>(resultName);
        Assert.Equal(expected, RuntimeVisionDiagnosticsHttpService.MatchLoopHttpStatusCode(result));
    }

    /// <summary>本文の読み取り前に要求を取り消した場合、MCAP の書き込みを呼ばないことを確認します。</summary>
    [Fact]
    public async Task CancellationBeforeTheFirstBodyReadDoesNotCallTheTypedWriter()
    {
        var stream = new CountingReadStream(ValidLoopPayload());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var writer = new CountingWriter();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RuntimeVisionDiagnosticsHttpService.ReadAndWriteMatchLoopEventAsync(stream,
                RuntimeVisionDiagnosticsHttpService.MaximumMatchLoopPayloadBytes,
                cancellation.Token, "test-run", writer));

        Assert.Equal(0, stream.ReadCount);
        Assert.Equal(0, writer.WriteCount);
    }

    /// <summary>本文の終端に達した直後の取り消しでも、MCAP を書き始めないことを確認します。</summary>
    [Fact]
    public async Task CancellationImmediatelyAfterBodyEofDoesNotCallTheTypedWriter()
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new CancelOnEofStream(ValidLoopPayload(), cancellation);
        var writer = new CountingWriter();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RuntimeVisionDiagnosticsHttpService.ReadAndWriteMatchLoopEventAsync(stream,
                RuntimeVisionDiagnosticsHttpService.MaximumMatchLoopPayloadBytes,
                cancellation.Token, "test-run", writer));

        Assert.Equal(1, stream.EofCount);
        Assert.Equal(0, writer.WriteCount);
    }

    /// <summary>取り消しを無視する本文の読み取りを待たず、期限で入力を閉じることを確認します。</summary>
    [Fact]
    public async Task BodyDeadlineDisposesAStreamThatIgnoresCancellationWithoutWaitingForItsRead()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var stream = new NonCooperativeReadStream();
        var timer = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RuntimeVisionDiagnosticsHttpService.ReadRequestBodyAsync(
                stream, RuntimeVisionDiagnosticsHttpService.MaximumMatchLoopPayloadBytes, deadline.Token));

        Assert.True(stream.IsDisposed);
        Assert.False(stream.ReadCompleted);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1));
    }

    /// <summary>Windows の開発試合と空でない認証設定がそろう場合だけ、診断を書き込めることを確認します。</summary>
    [Fact]
    public void MatchLoopPostPolicyRequiresWindowsDevelopmentMatchAndNonemptyCredentials()
    {
        var settings = ValidSettings();
        Assert.True(RuntimeVisionDiagnosticsHttpService.IsMatchLoopEndpointEnabled(settings, isWindows: true));
        Assert.False(RuntimeVisionDiagnosticsHttpService.IsMatchLoopEndpointEnabled(settings, isWindows: false));

        Assert.False(RuntimeVisionDiagnosticsHttpService.IsMatchLoopEndpointEnabled(
            With(settings, "Testing:Diagnostics:MatchLoop:Token", ""), isWindows: true));
        Assert.False(RuntimeVisionDiagnosticsHttpService.IsMatchLoopEndpointEnabled(
            With(settings, "Testing:Diagnostics:MatchLoop:RunId", " "), isWindows: true));
        Assert.False(RuntimeVisionDiagnosticsHttpService.IsMatchLoopEndpointEnabled(
            With(settings, "Testing:ContainerMode", "true"), isWindows: true));
        Assert.False(RuntimeVisionDiagnosticsHttpService.IsMatchLoopEndpointEnabled(
            With(settings, "Testing:Mode", "match"), isWindows: true));
        Assert.False(RuntimeVisionDiagnosticsHttpService.IsMatchLoopEndpointEnabled(
            With(settings, "Testing:Diagnostics:Http:Port", "0"), isWindows: true));
    }

    /// <summary>周回番号が不正な要求を、MCAP の書き込み前に拒否することを確認します。</summary>
    [Theory]
    [InlineData("\"9\"")]
    [InlineData("[]")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("9223372036854775808")]
    public void MalformedIterationIsRejectedBeforeWriterDelivery(string iterationJson)
    {
        var observedAt = DateTimeOffset.UtcNow;
        var json = "{\"schemaVersion\":1,\"kind\":\"loop\",\"runId\":\"test-run\",\"loopName\":\"continuation\",\"iteration\":" +
            iterationJson + ",\"matchOutcome\":\"in_progress\",\"observedAtUtc\":\"" + observedAt.ToString("O") +
            "\",\"record\":{\"loopName\":\"continuation\",\"iteration\":" + iterationJson + "}}";
        using var document = JsonDocument.Parse(json);
        var writer = new CountingWriter();

        var result = RuntimeVisionDiagnosticsHttpService.WriteMatchLoopEvent(
            document.RootElement, "test-run", Encoding.UTF8.GetBytes(json), writer, out _);

        Assert.Equal(RuntimeVisionDiagnosticsHttpService.MatchLoopWriteResult.Invalid, result);
        Assert.Equal(0, writer.WriteCount);
    }

    private static IConfiguration ValidSettings() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Testing:Diagnostics:Http:Enabled"] = "true",
            ["Testing:Diagnostics:Http:Port"] = "39108",
            ["Testing:Diagnostics:MatchLoop:Enabled"] = "true",
            ["Testing:Diagnostics:MatchLoop:Token"] = "test-token",
            ["Testing:Diagnostics:MatchLoop:RunId"] = "test-run",
            ["Testing:Mode"] = "base",
            ["Testing:ContainerMode"] = "false",
        }).Build();

    private static byte[] ValidLoopPayload() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schemaVersion = 1,
        kind = "loop",
        runId = "test-run",
        loopName = "continuation",
        iteration = 1,
        matchOutcome = "in_progress",
        observedAtUtc = DateTimeOffset.UtcNow,
        record = new { loopName = "continuation", iteration = 1 },
    });

    private static IConfiguration With(IConfiguration settings, string key, string value)
    {
        var values = settings.AsEnumerable().Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private sealed class CountingWriter : IMatchLoopDiagnosticWriter
    {
        public string WriterGeneration { get; } = "test-generation";
        public int WriteCount { get; private set; }

        public bool TryWriteMatchLoopDiagnostic(ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc)
        {
            WriteCount++;
            return true;
        }

        public MatchLoopRecordWriteResult TryWriteMatchLoopRecord(MatchLoopRecordId recordId,
            ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc)
        {
            WriteCount++;
            return MatchLoopRecordWriteResult.Written;
        }

        public bool TryGetMatchLoopRecordReceipt(MatchLoopRecordId recordId, out string payloadSha256)
        {
            payloadSha256 = string.Empty;
            return false;
        }
    }

    private sealed class NonCooperativeReadStream : Stream
    {
        private readonly TaskCompletionSource<int> neverCompletes = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsDisposed { get; private set; }
        public bool ReadCompleted => neverCompletes.Task.IsCompleted;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(neverCompletes.Task);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class CountingReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int ReadCount { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class CancelOnEofStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes)
    {
        public int EofCount { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                EofCount++;
                await cancellation.CancelAsync();
            }
            return read;
        }
    }
}
