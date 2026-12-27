using System.Text.Json;
using System.Security.Cryptography;
using Fizzy.McapSharp;
using Microsoft.Extensions.Logging;

namespace Tracker.Diagnostics.Mcap;

/// <summary>
/// Foxglove Log と Duck match loop の型付き診断を一つの MCAP に保存する provider。
/// </summary>
public sealed class McapDiagnosticsLoggerProvider : ILoggerProvider, IMatchLoopDiagnosticWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int MaximumMatchLoopRecordCount = 8192;
    private const long MaximumMatchLoopPayloadBytes = 8L * 1024 * 1024;
    private readonly object gate = new();
    private readonly Dictionary<MatchLoopRecordId, MatchLoopReceipt> matchLoopReceipts = new();
    private McapWriter? writer;
    private readonly string partialPath;
    private readonly string completedPath;
    private ushort channelId;
    private ushort? matchLoopChannelId;
    private readonly TimeProvider timeProvider;
    private readonly string? matchLoopRunId;
    private readonly string? namedMatchLoopRunId;
    private readonly string writerGeneration = Guid.NewGuid().ToString("N");
    private readonly bool isFileOutput;
    private ulong sequence;
    private uint matchLoopSequence;
    private long matchLoopPayloadBytes;
    private Exception? writeFailure;
    private Exception? matchLoopChannelFailure;
    private bool completionAttempted;
    private bool ownsPartialPath;

    /// <summary>補助診断を予定した完成名に移せなかった試合の ID です。</summary>
    internal string? MatchLoopPublicationFailedRunId { get; private set; }
    /// <summary>予定した完成名に移せず、別名へ退避した補助診断のファイル名です。</summary>
    internal string? MatchLoopRecoveryMcapFileName { get; private set; }
    /// <summary>完成名と退避名のどちらにも移動できず、元の一時名に残した補助診断のファイル名です。</summary>
    internal string? MatchLoopRetainedPartialFileName =>
        MatchLoopPublicationFailedRunId is not null && ownsPartialPath && File.Exists(partialPath)
            ? Path.GetFileName(partialPath)
            : null;

    /// <summary>
    /// 起動ごとの一時 MCAP を作成し、正常な Complete 後だけ最終拡張子へ確定する。
    /// </summary>
    /// <param name="directoryPath">診断の保存先。相対パスはアプリの位置を基準にし、省略時は既定の診断用ディレクトリを使います。</param>
    /// <param name="timeProvider">記録時刻に使う時計。省略時はシステムの時計。</param>
    /// <param name="matchLoopRunId">型付き診断の帰属を識別する試合 ID。通常の診断だけでは未指定。</param>
    /// <param name="completedFileName">完成名。省略時は起動ごとの診断名を作ります。</param>
    /// <exception cref="ArgumentException">完成名にディレクトリを含むか、拡張子が .mcap でないとき。</exception>
    /// <exception cref="IOException">保存先に一時ファイルを確保できないとき。</exception>
    /// <exception cref="UnauthorizedAccessException">保存先を開く権限がないとき。</exception>
    public McapDiagnosticsLoggerProvider(string? directoryPath = null, TimeProvider? timeProvider = null,
        string? matchLoopRunId = null, string? completedFileName = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.matchLoopRunId = string.IsNullOrWhiteSpace(matchLoopRunId) ? null : matchLoopRunId;
        if (this.matchLoopRunId is { } runId &&
            runId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') &&
            string.Equals(completedFileName, $"duck-match-loop-{runId}.mcap", StringComparison.Ordinal))
        {
            namedMatchLoopRunId = runId;
        }
        var resolvedDirectory = string.IsNullOrWhiteSpace(directoryPath)
            ? Path.Combine(AppContext.BaseDirectory, "diagnostic-logs")
            : Path.IsPathRooted(directoryPath)
                ? directoryPath
                : Path.Combine(AppContext.BaseDirectory, directoryPath);
        var startedAt = this.timeProvider.GetUtcNow();
        if (completedFileName is not null && (!string.Equals(Path.GetFileName(completedFileName), completedFileName,
                StringComparison.Ordinal) || !string.Equals(Path.GetExtension(completedFileName), ".mcap",
                StringComparison.Ordinal)))
            throw new ArgumentException("CompletedFileName must be a .mcap base file name.", nameof(completedFileName));
        var baseName = $"duck-diagnostics-{startedAt:yyyyMMddTHHmmssfffZ}-{Environment.ProcessId}-{Guid.NewGuid():N}";
        completedPath = Path.Combine(resolvedDirectory, completedFileName ?? $"{baseName}.mcap");
        partialPath = $"{completedPath}.partial";
        isFileOutput = true;
        InitializeFileWriter(resolvedDirectory);
    }

    /// <inheritdoc/>
    public string WriterGeneration => writerGeneration;

    /// <summary>所有権境界の試験で明示パスへ排他的に出力する writer 境界。</summary>
    internal McapDiagnosticsLoggerProvider(string partialPath, string completedPath)
    {
        this.partialPath = partialPath;
        this.completedPath = completedPath;
        this.timeProvider = TimeProvider.System;
        isFileOutput = true;
        InitializeFileWriter(directoryPath: null);
    }

    private void InitializeFileWriter(string? directoryPath)
    {
        FileStream? output = null;
        try
        {
            if (directoryPath is not null)
            {
                Directory.CreateDirectory(directoryPath);
            }

            output = new FileStream(partialPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            ownsPartialPath = true;
            var createdWriter = new McapWriter(output, new McapWriterOptions
            {
                UseChunks = false,
                EmitSummaryRecords = true,
            });
            output = null;
            writer = createdWriter;

            channelId = RegisterDiagnosticsChannel(createdWriter);
            TryRegisterMatchLoopDiagnosticChannel(createdWriter);
            TryRegisterMatchLoopRecordingMetadata(createdWriter);
        }
        catch (Exception exception)
        {
            var streamFailure = TryDisposeStream(output);
            var disposeFailure = TryDisposeWriter();
            var cleanupFailure = TryDeletePartialPath();
            ReportSecondaryFailure("初期化中の stream 解放", streamFailure);
            ReportSecondaryFailure("初期化後始末", disposeFailure);
            ReportSecondaryFailure("初期化時の出力削除", cleanupFailure);
            ReportFailure("初期化", exception);
            throw;
        }
    }

    /// <summary>故障経路試験で書込エラーを注入する writer 境界。</summary>
    internal McapDiagnosticsLoggerProvider(
        string partialPath,
        string completedPath,
        Stream output,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.partialPath = partialPath;
        this.completedPath = completedPath;
        try
        {
            ownsPartialPath = true;
            var createdWriter = new McapWriter(output, new McapWriterOptions
            {
                UseChunks = false,
                EmitSummaryRecords = true,
            });
            writer = createdWriter;
            channelId = RegisterDiagnosticsChannel(createdWriter);
            TryRegisterMatchLoopDiagnosticChannel(createdWriter);
            TryRegisterMatchLoopRecordingMetadata(createdWriter);
        }
        catch (Exception exception)
        {
            var disposeFailure = TryDisposeWriter();
            var cleanupFailure = TryDeletePartialPath();
            ReportSecondaryFailure("初期化後始末", disposeFailure);
            ReportSecondaryFailure("初期化時の出力削除", cleanupFailure);
            ReportFailure("初期化", exception);
            throw;
        }
    }

    /// <summary>
    /// 以降の log 呼び出しで共通する category logger を返す。
    /// </summary>
    public ILogger CreateLogger(string categoryName) => new McapDiagnosticsLogger(this, categoryName);

    /// <inheritdoc/>
    public bool TryWriteMatchLoopDiagnostic(ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc)
    {
        if (payload.IsEmpty) return false;

        lock (gate)
        {
            return WriteMatchLoopDiagnosticLocked(payload.Span, observedAtUtc);
        }
    }

    /// <inheritdoc/>
    public MatchLoopRecordWriteResult TryWriteMatchLoopRecord(MatchLoopRecordId recordId,
        ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(recordId.RunId) || string.IsNullOrWhiteSpace(recordId.LoopName) ||
            recordId.Iteration < 1 || payload.IsEmpty)
            return MatchLoopRecordWriteResult.Failed;

        lock (gate)
        {
            if (completionAttempted || writeFailure is not null || matchLoopChannelFailure is not null ||
                matchLoopChannelId is null || writer is null)
                return MatchLoopRecordWriteResult.Failed;

            if (matchLoopReceipts.TryGetValue(recordId, out var existing))
            {
                if (!existing.IsAccepted) return MatchLoopRecordWriteResult.Failed;
                return payload.Span.SequenceEqual(existing.Payload)
                    ? MatchLoopRecordWriteResult.Duplicate
                    : MatchLoopRecordWriteResult.Conflict;
            }

            if (matchLoopReceipts.Count >= MaximumMatchLoopRecordCount ||
                payload.Length > MaximumMatchLoopPayloadBytes - matchLoopPayloadBytes)
                return MatchLoopRecordWriteResult.CapacityExceeded;

            // Copy and reserve before touching MCAP. The gate keeps this provisional entry private.
            var receipt = new MatchLoopReceipt(payload.ToArray());
            matchLoopReceipts.Add(recordId, receipt);
            matchLoopPayloadBytes += receipt.Payload.Length;
            if (!WriteMatchLoopDiagnosticLocked(receipt.Payload, observedAtUtc))
            {
                matchLoopReceipts.Remove(recordId);
                matchLoopPayloadBytes -= receipt.Payload.Length;
                return MatchLoopRecordWriteResult.Failed;
            }

            // No allocation is needed after the synchronous MCAP write succeeds.
            receipt.IsAccepted = true;
            return MatchLoopRecordWriteResult.Written;
        }
    }

    /// <inheritdoc/>
    public bool TryGetMatchLoopRecordReceipt(MatchLoopRecordId recordId, out string payloadSha256)
    {
        lock (gate)
        {
            if (matchLoopReceipts.TryGetValue(recordId, out var receipt) && receipt.IsAccepted)
            {
                payloadSha256 = receipt.PayloadSha256;
                return true;
            }
        }

        payloadSha256 = string.Empty;
        return false;
    }

    private bool WriteMatchLoopDiagnosticLocked(ReadOnlySpan<byte> payload, DateTimeOffset observedAtUtc)
    {
        if (payload.IsEmpty || completionAttempted || writeFailure is not null || matchLoopChannelFailure is not null ||
            matchLoopChannelId is not { } loopChannelId) return false;
        if (!TryToUnixNanoseconds(observedAtUtc, out var logTime) ||
            !TryToUnixNanoseconds(timeProvider.GetUtcNow(), out var publishTime))
            return false;

        try
        {
            var currentSequence = matchLoopSequence;
            matchLoopSequence = checked(matchLoopSequence + 1);
            var header = new McapMessageHeader(loopChannelId, currentSequence, logTime, publishTime);
            (writer ?? throw new ObjectDisposedException(nameof(McapDiagnosticsLoggerProvider)))
                .WriteToKnownChannel(in header, payload);
            return true;
        }
        catch (Exception exceptionDuringWrite)
        {
            writeFailure = exceptionDuringWrite;
            Console.Error.WriteLine($"Duck 試合ループ MCAP への書き込みに失敗しました。未完了ファイル: {partialPath}; error: {exceptionDuringWrite}");
            return false;
        }
    }

    private sealed class MatchLoopReceipt(byte[] payload)
    {
        public byte[] Payload { get; } = payload;
        public string PayloadSha256 { get; } = Convert.ToHexStringLower(SHA256.HashData(payload));
        public bool IsAccepted { get; set; }
    }

    /// <summary>
    /// MCAP の末尾を書き、永続化を要求して閉じてから最終ファイル名へ確定する。
    /// </summary>
    public void Complete() => Complete(hostSucceeded: true);

    /// <summary>
    /// MCAP を閉じる。正常終了の名前付き試合診断は、閉じた後に完成名へ移せなくても破棄しない。
    /// </summary>
    /// <param name="hostSucceeded">ホストが正常に終了し、診断を確定してよい場合はtrue。</param>
    public void Complete(bool hostSucceeded)
    {
        lock (gate)
        {
            if (completionAttempted)
            {
                return;
            }

            completionAttempted = true;
            if (!hostSucceeded)
            {
                var disposeFailure = TryDisposeWriter();
                var cleanupFailure = TryDeletePartialPath();
                if (disposeFailure is not null || cleanupFailure is not null)
                {
                    var failure = disposeFailure ?? cleanupFailure!;
                    ReportFailure("失敗したホストの後始末", failure);
                    throw new InvalidOperationException("失敗したホストの診断 MCAP 出力を片付けられませんでした。", failure);
                }

                return;
            }

            try
            {
                if (writeFailure is not null)
                {
                    throw new InvalidOperationException("診断 MCAP の書き込みに失敗しました。", writeFailure);
                }

                var currentWriter = writer ?? throw new ObjectDisposedException(nameof(McapDiagnosticsLoggerProvider));
                currentWriter.Complete();
                if (isFileOutput)
                {
                    currentWriter.FlushToDisk();
                }
                currentWriter.Dispose();
                writer = null;
            }
            catch (Exception exception)
            {
                writeFailure ??= exception;
                var disposeFailure = TryDisposeWriter();
                var cleanupFailure = TryDeletePartialPath();
                ReportFailure("最終化", exception);
                ReportSecondaryFailure("最終化後始末", disposeFailure);
                ReportSecondaryFailure("最終化時の出力削除", cleanupFailure);
                throw;
            }

            // 完全な末尾を書き、ディスクへ反映して閉じたファイルを、書込失敗時の削除経路に戻さない。
            if (isFileOutput)
            {
                PublishClosedFile();
            }
        }
    }

    /// <summary>
    /// 明示完了されていない出力を破棄し、完成名では公開しない。
    /// </summary>
    public void Dispose()
    {
        try
        {
            Complete(hostSucceeded: false);
        }
        catch (Exception exception)
        {
            ReportFailure("Dispose 時の後始末", exception);
        }
    }

    private void Log<TState>(
        string categoryName,
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.None)
        {
            return;
        }

        lock (gate)
        {
            if (completionAttempted || writeFailure is not null)
            {
                return;
            }

            try
            {
                var timestamp = timeProvider.GetUtcNow();
                var unixNanoseconds = ToUnixNanoseconds(timestamp);
                var message = formatter(state, exception);
                if (exception is not null)
                {
                    message = string.IsNullOrEmpty(message)
                        ? exception.ToString()
                        : $"{message}{Environment.NewLine}{exception}";
                }

                var payload = JsonSerializer.SerializeToUtf8Bytes(new FoxgloveLogMessage(
                    new FoxgloveTime(checked((long)(unixNanoseconds / 1_000_000_000)), (int)(unixNanoseconds % 1_000_000_000)),
                    ToFoxgloveLevel(logLevel),
                    message,
                    categoryName,
                    string.Empty,
                    0), JsonOptions);
                var header = new McapMessageHeader(channelId, checked((uint)sequence++), unixNanoseconds, unixNanoseconds);
                (writer ?? throw new ObjectDisposedException(nameof(McapDiagnosticsLoggerProvider)))
                    .WriteToKnownChannel(in header, payload);
            }
            catch (Exception exceptionDuringWrite)
            {
                writeFailure = exceptionDuringWrite;
                Console.Error.WriteLine($"Duck 診断 MCAP への書き込みに失敗しました。未完了ファイル: {partialPath}; error: {exceptionDuringWrite}");
            }
        }
    }

    private void PublishClosedFile()
    {
        try
        {
            File.Move(partialPath, completedPath);
            ownsPartialPath = false;
        }
        catch (Exception exception)
        {
            writeFailure ??= exception;
            if (namedMatchLoopRunId is { } runId)
            {
                MatchLoopPublicationFailedRunId = runId;
                if (exception is IOException or UnauthorizedAccessException)
                {
                    TryRecoverClosedMatchLoopFile();
                }
            }
            else
            {
                ReportSecondaryFailure("最終化時の出力削除", TryDeletePartialPath());
            }

            ReportFailure("完成名への確定", exception);
            throw;
        }
    }

    private void TryRecoverClosedMatchLoopFile()
    {
        // すでに作れた一時名より短くし、同じディレクトリの長さ制限を超えない。
        var recoveryName = $"r-{writerGeneration[..16]}.mcap";
        var recoveryPath = Path.Combine(Path.GetDirectoryName(completedPath)!, recoveryName);
        try
        {
            File.Move(partialPath, recoveryPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ReportSecondaryFailure("別名での退避", exception);
            return;
        }

        ownsPartialPath = false;
        MatchLoopRecoveryMcapFileName = recoveryName;
        Console.Error.WriteLine($"標準名を変更せず、今回の試合診断を回復ファイルに残しました: {recoveryPath}");
    }

    private Exception? TryDisposeWriter()
    {
        var currentWriter = writer;
        writer = null;
        if (currentWriter is null)
        {
            return null;
        }

        try
        {
            currentWriter.Dispose();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static Exception? TryDisposeStream(Stream? stream)
    {
        if (stream is null)
        {
            return null;
        }

        try
        {
            stream.Dispose();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private Exception? TryDeletePartialPath()
    {
        if (!ownsPartialPath)
        {
            return null;
        }

        try
        {
            File.Delete(partialPath);
            ownsPartialPath = false;
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void ReportFailure(string stage, Exception exception) =>
        Console.Error.WriteLine($"Duck 診断 MCAP の{stage}に失敗しました: {exception}");

    private static void ReportSecondaryFailure(string stage, Exception? exception)
    {
        if (exception is not null)
        {
            Console.Error.WriteLine($"Duck 診断 MCAP の{stage}にも失敗しました: {exception}");
        }
    }

    private static byte[] LoadSchema()
    {
        using var stream = typeof(McapDiagnosticsLoggerProvider).Assembly
            .GetManifestResourceStream("Tracker.Diagnostics.Mcap.FoxgloveLog.schema.json")
            ?? throw new InvalidOperationException("Foxglove Log schema が assembly にありません。");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static ushort RegisterDiagnosticsChannel(McapWriter writer)
    {
        var schemaId = writer.RegisterSchema("foxglove.Log", "jsonschema", LoadSchema());
        return writer.RegisterChannel("/diagnostics", "json", schemaId, null);
    }

    private static ushort RegisterMatchLoopDiagnosticChannel(McapWriter writer)
    {
        using var stream = typeof(McapDiagnosticsLoggerProvider).Assembly
            .GetManifestResourceStream("Tracker.Diagnostics.Mcap.MatchLoopDiagnostic.schema.json")
            ?? throw new InvalidOperationException("Match loop diagnostic schema が assembly にありません。");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var schemaId = writer.RegisterSchema("duck.match.LoopDiagnostic", "jsonschema", buffer.ToArray());
        return writer.RegisterChannel("/duck/match/loop_diagnostic", "json", schemaId, null);
    }

    private void TryRegisterMatchLoopDiagnosticChannel(McapWriter writer)
    {
        try { matchLoopChannelId = RegisterMatchLoopDiagnosticChannel(writer); }
        catch (Exception exception)
        {
            matchLoopChannelFailure = exception;
            Console.Error.WriteLine($"Duck 試合ループ MCAP channel の登録に失敗しました。通常診断の記録は継続します: {exception}");
        }
    }

    private void TryRegisterMatchLoopRecordingMetadata(McapWriter writer)
    {
        if (matchLoopRunId is null) return;
        try
        {
            writer.WriteMetadata(new McapMetadata("duck.match.loop_recording",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["runId"] = matchLoopRunId,
                    ["writerGeneration"] = writerGeneration,
                }));
        }
        catch (Exception exception)
        {
            matchLoopChannelFailure ??= exception;
            Console.Error.WriteLine($"Duck 試合ループ MCAP の帰属メタデータを記録できません。通常診断の記録は継続します: {exception}");
        }
    }

    private static ulong ToUnixNanoseconds(DateTimeOffset timestamp)
    {
        var ticks = timestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        if (ticks < 0)
        {
            throw new InvalidOperationException("MCAP のログ時刻に1970年より前の時刻は記録できません。");
        }

        return checked((ulong)ticks * 100);
    }

    private static bool TryToUnixNanoseconds(DateTimeOffset timestamp, out ulong nanoseconds)
    {
        var ticks = timestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        if (ticks < 0 || (ulong)ticks > ulong.MaxValue / 100)
        {
            nanoseconds = default;
            return false;
        }

        nanoseconds = (ulong)ticks * 100;
        return true;
    }

    private static int ToFoxgloveLevel(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace or LogLevel.Debug => 1,
        LogLevel.Information => 2,
        LogLevel.Warning => 3,
        LogLevel.Error => 4,
        LogLevel.Critical => 5,
        _ => 0,
    };

    private sealed class McapDiagnosticsLogger(McapDiagnosticsLoggerProvider provider, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            provider.Log(categoryName, logLevel, eventId, state, exception, formatter);
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new();
        public void Dispose() { }
    }

    private sealed record FoxgloveTime(long Sec, int Nsec);

    private sealed record FoxgloveLogMessage(
        FoxgloveTime Timestamp,
        int Level,
        string Message,
        string Name,
        string File,
        int Line);
}
