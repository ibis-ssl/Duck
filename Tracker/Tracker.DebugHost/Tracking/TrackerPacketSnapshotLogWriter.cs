using System.Text.Json;
using Google.Protobuf;
using Tracker.DebugHost.Vision;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// CaptureOn session folder の tracker packet snapshot sidecar JSONL へ official tracker packet を追記する。
/// </summary>
public sealed class TrackerPacketSnapshotLogWriter : IDisposable, Tracker.DebugHost.Capture.ITrackerCaptureInput
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object gate = new();
    private readonly VisionPacketCaptureSession session;
    private readonly ILogger<TrackerPacketSnapshotLogWriter> logger;
    private readonly Dictionary<string, TrackerPacketSnapshotSourceMetadata> sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackerPacketSnapshotIndexedRecord> latestSnapshotsBySource = new(StringComparer.Ordinal);
    private StreamWriter? writer;
    private string? capturePath;
    private bool writeFailed;
    private int recordCount;
    private int skippedRecordCount;
    private int errorCount;

    /// <summary>
    /// snapshot record を sidecar へ保存した後に通知する。
    /// </summary>
    public event Action<TrackerPacketSnapshotIndexedRecord>? SnapshotAppended;

    /// <summary>
    /// capture session と logger を受け取り、必要になるまで file writer を遅延初期化する。
    /// </summary>
    public TrackerPacketSnapshotLogWriter(
        VisionPacketCaptureSession session,
        ILogger<TrackerPacketSnapshotLogWriter> logger)
    {
        this.session = session;
        this.logger = logger;
    }

    /// <summary>
    /// 現在書き込み中の tracker packet snapshot sidecar path。未開始または停止後は null。
    /// </summary>
    public string? CapturePath
    {
        get
        {
            lock (gate)
            {
                return capturePath;
            }
        }
    }

    /// <summary>
    /// sidecar に書き込めた record 数。
    /// </summary>
    public int RecordCount
    {
        get
        {
            lock (gate)
            {
                return recordCount;
            }
        }
    }

    /// <summary>
    /// decode または書き込み失敗で sidecar record として保存しなかった packet 数。
    /// </summary>
    public int SkippedRecordCount
    {
        get
        {
            lock (gate)
            {
                return skippedRecordCount;
            }
        }
    }

    /// <summary>
    /// decode または書き込み失敗として記録した error 数。
    /// </summary>
    public int ErrorCount
    {
        get
        {
            lock (gate)
            {
                return errorCount;
            }
        }
    }

    /// <summary>
    /// official tracker packet を raw payload 付き snapshot record として追記する。
    /// </summary>
    /// <param name="packet">記録する追跡パケット。</param>
    /// <param name="receivedAt">パケットを受信した時刻。</param>
    /// <param name="remoteEndpoint">送信元のアドレスとポート。不明なら <see langword="null"/>。</param>
    /// <param name="sourceRole">自チームや外部などの比較元の区分。省略時は不明として扱います。</param>
    /// <param name="sourceLabel">比較元を識別する表示名。未指定ならパケットの情報などから補います。</param>
    public void CapturePacket(
        TrackerWrapperPacket packet,
        DateTimeOffset receivedAt,
        string? remoteEndpoint = null,
        string sourceRole = "unknown",
        string? sourceLabel = null)
    {
        if (session.RecordingEpoch is not long epoch)
            return;

        var record = TrackerPacketSnapshotRecord.FromPacket(
            packet,
            receivedAt,
            remoteEndpoint,
            sourceRole,
            sourceLabel);
        Append(record, epoch);
    }

    /// <summary>
    /// raw payload を official tracker packet として decode できる場合だけ snapshot record として追記する。
    /// </summary>
    /// <param name="payload">追跡パケットを含む受信データグラム。</param>
    /// <param name="receivedAt">データグラムを受信した時刻。</param>
    /// <param name="remoteEndpoint">送信元のアドレスとポート。不明なら <see langword="null"/>。</param>
    /// <param name="sourceRole">自チームや外部などの比較元の区分。</param>
    /// <param name="sourceLabel">比較元を識別する表示名。未指定ならパケットの情報などから補います。</param>
    /// <returns>解釈や後続処理から伝わった <see cref="InvalidProtocolBufferException"/> または <see cref="ArgumentException"/> をこのメソッドが捕捉した場合は <see langword="false"/>。それ以外で処理を終えた場合は <see langword="true"/>。保存の成否は示しません。</returns>
    public bool TryCapturePayload(
        ReadOnlySpan<byte> payload,
        DateTimeOffset receivedAt,
        string? remoteEndpoint = null,
        string sourceRole = "unknown",
        string? sourceLabel = null)
    {
        var epoch = session.RecordingEpoch;
        try
        {
            var packet = TrackerWrapperPacket.Parser.ParseFrom(payload);
            if (epoch is long activeEpoch)
                Append(TrackerPacketSnapshotRecord.FromPacket(packet, receivedAt, remoteEndpoint, sourceRole, sourceLabel), activeEpoch);
            return true;
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or ArgumentException)
        {
            lock (gate)
            {
                if (epoch.HasValue && session.RecordingEpoch == epoch && session.EnsureStarted(receivedAt) is not null)
                {
                    skippedRecordCount++;
                    errorCount++;
                    UpdateMetadata();
                }
            }

            logger.LogWarning(ex, "Skipped invalid tracker packet snapshot payload from {RemoteEndpoint}", remoteEndpoint);
            return false;
        }
    }

    /// <summary>
    /// 既に構築済みの snapshot record を sidecar に追記する。
    /// </summary>
    /// <param name="record">受信時刻と送信元を含む、構築済みの追跡パケットの記録。</param>
    /// <remarks>録画を受け付けている間だけ書き込みます。録画の停止や確定は行いません。</remarks>
    public void Append(TrackerPacketSnapshotRecord record)
    {
        if (session.RecordingEpoch is long epoch)
            Append(record, epoch);
    }

    private void Append(TrackerPacketSnapshotRecord record, long epoch)
    {
        lock (gate)
        {
            if (writeFailed || session.RecordingEpoch != epoch)
                return;

            try
            {
                if (!TryEnsureWriter(record.ReceivedAt))
                    return;
                var normalizedRecord = record.EnsureSemanticSummary();
                writer!.WriteLine(JsonSerializer.Serialize(normalizedRecord, JsonOptions));
                var recordIndex = recordCount;
                recordCount++;
                UpdateSource(normalizedRecord, recordIndex);
                UpdateMetadata();
                SnapshotAppended?.Invoke(new TrackerPacketSnapshotIndexedRecord(recordIndex, normalizedRecord));
                if (session.FlushEachPacket)
                {
                    writer.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidProtocolBufferException)
            {
                writeFailed = true;
                session.RecordWriteFailure();
                skippedRecordCount++;
                errorCount++;
                UpdateMetadata();
                logger.LogWarning(ex, "Failed to write tracker packet snapshot {CapturePath}", capturePath);
            }
        }
    }

    /// <summary>
    /// writer buffer と metadata を flush する。
    /// </summary>
    public void Flush()
    {
        lock (gate)
        {
            writer?.Flush();
            UpdateMetadata();
        }
    }

    /// <summary>
    /// source key ごとの最新 snapshot record を alignment writer に渡す。
    /// </summary>
    public IReadOnlyList<TrackerPacketSnapshotIndexedRecord> GetLatestSnapshotsBySource()
    {
        lock (gate)
        {
            return latestSnapshotsBySource.Values
                .OrderBy(snapshot => snapshot.Record.SourceRole, StringComparer.Ordinal)
                .ThenBy(snapshot => snapshot.Record.SourceLabel, StringComparer.Ordinal)
                .ThenBy(snapshot => snapshot.Record.RemoteEndpoint, StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <summary>
    /// writer を停止して保持中の file handle を解放する。
    /// </summary>
    public void Dispose()
    {
        Stop();
    }

    /// <summary>
    /// capture writer と session を停止し、次回 capture 時に新しい file を開始できる状態へ戻す。
    /// </summary>
    public void Stop() => Stop(closeSession: true);

    /// <summary>書き込みを終了し、この記録先のハンドルを閉じます。</summary>
    /// <param name="closeSession">この記録先と共に共通の録画セッションも停止する場合は真。</param>
    internal void Stop(bool closeSession)
    {
        lock (gate)
        {
            writer?.Dispose();
            writer = null;
            capturePath = null;
            writeFailed = false;
            recordCount = 0;
            skippedRecordCount = 0;
            errorCount = 0;
            sources.Clear();
            latestSnapshotsBySource.Clear();
            if (closeSession)
                session.Stop();
        }
    }

    private bool TryEnsureWriter(DateTimeOffset receivedAt)
    {
        if (writer is not null)
            return true;

        var sessionState = session.EnsureStarted(receivedAt);
        if (sessionState is null)
            return false;
        capturePath = sessionState.TrackerSnapshotSidecarPath;
        var directory = Path.GetDirectoryName(capturePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        writer = new StreamWriter(new FileStream(capturePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        logger.LogInformation("Writing tracker packet snapshots to {CapturePath}", capturePath);
        return true;
    }

    private void UpdateSource(TrackerPacketSnapshotRecord record, int recordIndex)
    {
        var key = string.Join(
            '\u001f',
            record.SourceUuid,
            record.SourceName,
            record.SourceRole,
            record.RemoteEndpoint);
        latestSnapshotsBySource[key] = new TrackerPacketSnapshotIndexedRecord(recordIndex, record);
        var source = sources.TryGetValue(key, out var existing)
            ? existing with
            {
                RecordCount = existing.RecordCount + 1,
                LastReceivedAt = record.ReceivedAt.ToUniversalTime(),
            }
            : new TrackerPacketSnapshotSourceMetadata(
                SourceUuid: record.SourceUuid,
                SourceName: record.SourceName,
                SourceRole: record.SourceRole,
                SourceLabel: record.SourceLabel,
                RemoteEndpoint: record.RemoteEndpoint,
                RecordCount: 1,
                LastReceivedAt: record.ReceivedAt.ToUniversalTime());
        sources[key] = source;
    }

    private void UpdateMetadata()
    {
        session.UpdateTrackerSnapshotLogMetadata(new TrackerPacketSnapshotLogMetadataSnapshot(
            RecordCount: recordCount,
            SkippedRecordCount: skippedRecordCount,
            ErrorCount: errorCount,
            Sources: sources.Values
                .OrderBy(source => source.SourceRole, StringComparer.Ordinal)
                .ThenBy(source => source.SourceLabel, StringComparer.Ordinal)
                .ThenBy(source => source.RemoteEndpoint, StringComparer.Ordinal)
                .ToArray()));
    }
}

/// <summary>
/// metadata に反映する tracker packet snapshot sidecar の集計。
/// </summary>
public sealed record TrackerPacketSnapshotLogMetadataSnapshot(
    int RecordCount,
    int SkippedRecordCount,
    int ErrorCount,
    IReadOnlyList<TrackerPacketSnapshotSourceMetadata> Sources);

/// <summary>
/// metadata に反映する tracker packet source ごとの集計。
/// </summary>
public sealed record TrackerPacketSnapshotSourceMetadata(
    string SourceUuid,
    string SourceName,
    string SourceRole,
    string SourceLabel,
    string RemoteEndpoint,
    int RecordCount,
    DateTimeOffset LastReceivedAt);
