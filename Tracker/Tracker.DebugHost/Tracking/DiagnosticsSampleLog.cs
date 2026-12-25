using System.Text.Json;
using Tracker.Core;
using Tracker.DebugHost.Vision;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// diagnostics sample sidecar JSONL に保存する 1 render tick の固定 snapshot。
/// </summary>
public sealed record DiagnosticsSampleRecord(
    int SchemaVersion,
    int SampleIndex,
    DateTimeOffset SampleReceivedAt,
    string SampleKind,
    uint? RawFrameNumber,
    uint? RawCameraId,
    bool WorldFrameCommitted,
    uint? RenderFrameNumber,
    long? RenderTickId = null,
    DateTimeOffset? RawReceivedAt = null,
    DateTimeOffset? TrackedReceivedAt = null,
    uint? TrackedFrameNumber = null,
    long? TrackedFrameTimestampNs = null,
    TrackerPacketSnapshotSemanticSummary? RawSemanticSummary = null,
    TrackerPacketSnapshotSemanticSummary? TrackedSemanticSummary = null)
{
    /// <summary>
    /// diagnostics sample sidecar schema version。
    /// </summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// diagnostics sample timeline tick の種別名。
    /// </summary>
    public const string DiagnosticsSampleKind = "diagnostics-sample";

    /// <summary>
    /// R006 の fixed live display snapshot から sidecar record を作る。
    /// </summary>
    public static DiagnosticsSampleRecord FromRenderSnapshot(
        int sampleIndex,
        VisionLiveDisplayRenderSnapshot snapshot)
    {
        var rawFrameNumber = snapshot.RawSnapshot.Detection?.FrameNumber;
        var rawCameraId = snapshot.RawSnapshot.Detection?.CameraId;
        var trackedFrame = snapshot.TrackedSnapshot.LatestFrame;
        var trackedReceivedAt = snapshot.TrackedSnapshot.ReceivedAt?.ToUniversalTime();
        // Viewer の tracked 値は同じ render tick の公式受信結果を使う。
        var ownSources = snapshot.ExternalTrackerSnapshots
            .Where(source => source.SourceRole == "own" && source.Packet.TrackedFrame is not null).ToArray();
        var own = trackedFrame is null && ownSources.Length == 1 ? ownSources[0] : null;
        var ownFrame = own?.Packet.TrackedFrame;
        var ownSummary = own is null ? null : TrackerPacketSnapshotSemanticSummary.FromPacket(own.Packet, own.SourceRole, own.SourceLabel);
        return new DiagnosticsSampleRecord(
            SchemaVersion: CurrentSchemaVersion,
            SampleIndex: sampleIndex,
            SampleReceivedAt: snapshot.SampledAt.ToUniversalTime(),
            SampleKind: DiagnosticsSampleKind,
            RawFrameNumber: rawFrameNumber,
            RawCameraId: rawCameraId,
            WorldFrameCommitted: trackedFrame is not null || ownFrame is not null,
            RenderFrameNumber: trackedFrame?.FrameNumber ?? ownFrame?.FrameNumber,
            RenderTickId: snapshot.RenderTickId,
            RawReceivedAt: snapshot.RawSnapshot.ReceivedAt?.ToUniversalTime(),
            TrackedReceivedAt: trackedReceivedAt ?? own?.ReceivedAt?.ToUniversalTime(),
            TrackedFrameNumber: trackedFrame?.FrameNumber ?? ownFrame?.FrameNumber,
            TrackedFrameTimestampNs: trackedFrame?.DataTimestampNs ?? ownSummary?.TrackedFrameTimestampNs,
            RawSemanticSummary: CreateRawSemanticSummary(snapshot.RawSnapshot),
            TrackedSemanticSummary: trackedFrame is null ? ownSummary : CreateTrackedSemanticSummary(trackedFrame));
    }

    private static TrackerPacketSnapshotSemanticSummary CreateRawSemanticSummary(VisionPacketSnapshot snapshot)
    {
        var balls = snapshot.AggregateDetection.Balls
            .Select((ball, index) => new TrackerPacketSnapshotBallSummary(
                Index: index,
                XMm: ball.X,
                YMm: ball.Y,
                ZMm: ball.Z,
                Visibility: ball.Confidence))
            .ToArray();
        var yellowRobots = snapshot.AggregateDetection.RobotsYellow
            .Select(robot => CreateRobotSummary("Yellow", robot));
        var blueRobots = snapshot.AggregateDetection.RobotsBlue
            .Select(robot => CreateRobotSummary("Blue", robot));
        var robots = yellowRobots.Concat(blueRobots).ToArray();

        return new TrackerPacketSnapshotSemanticSummary(
            BallCount: balls.Length,
            RobotCount: robots.Length,
            TrackedFrameNumber: snapshot.Detection?.FrameNumber ?? 0,
            TrackedFrameTimestampNs: 0,
            SourceUuid: string.Empty,
            SourceName: "Vision Input",
            SourceRole: "vision-input",
            SourceLabel: "Vision Input",
            Balls: balls,
            Robots: robots);
    }

    /// <summary>描画フレームを診断標本の座標・単位に変換し、録画と再生で同じ基準を使います。</summary>
    /// <param name="frame">比較する自前の確定済み追跡フレーム。</param>
    /// <returns>診断標本に保存する意味情報。</returns>
    internal static TrackerPacketSnapshotSemanticSummary CreateTrackedSemanticSummary(TrackerFrame frame)
    {
        var balls = frame.Balls
            .Select((ball, index) => new TrackerPacketSnapshotBallSummary(
                Index: index,
                XMm: ball.XMm,
                YMm: ball.YMm,
                ZMm: ball.ZMm,
                Visibility: (float)ball.Visibility))
            .ToArray();
        var robots = frame.Robots
            .Select(robot => new TrackerPacketSnapshotRobotSummary(
                Team: robot.Team.ToString(),
                RobotId: robot.RobotId,
                XMm: robot.XMm,
                YMm: robot.YMm,
                OrientationRad: (float)robot.OrientationRad,
                Visibility: (float)robot.Visibility))
            .ToArray();

        return new TrackerPacketSnapshotSemanticSummary(
            BallCount: balls.Length,
            RobotCount: robots.Length,
            TrackedFrameNumber: frame.FrameNumber,
            TrackedFrameTimestampNs: frame.DataTimestampNs,
            SourceUuid: string.Empty,
            SourceName: "ibis tracker",
            SourceRole: "own",
            SourceLabel: "ibis tracker",
            Balls: balls,
            Robots: robots);
    }

    private static TrackerPacketSnapshotRobotSummary CreateRobotSummary(
        string team,
        SSL_DetectionRobot robot)
    {
        return new TrackerPacketSnapshotRobotSummary(
            Team: team,
            RobotId: robot.RobotId,
            XMm: robot.X,
            YMm: robot.Y,
            OrientationRad: robot.Orientation,
            Visibility: robot.Confidence);
    }
}

/// <summary>
/// diagnostics sample sidecar の record 件数と失敗件数。
/// </summary>
public sealed record DiagnosticsSampleLogMetadataSnapshot(
    int RecordCount,
    int SkippedRecordCount,
    int ErrorCount);

/// <summary>
/// diagnostics sample sidecar JSONL reader。
/// </summary>
public static class DiagnosticsSampleLogReader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// diagnostics sample sidecar JSONL を schema validation 付きで読み取る。
    /// </summary>
    public static IReadOnlyList<DiagnosticsSampleRecord> ReadRecords(string path)
    {
        var records = new List<DiagnosticsSampleRecord>();
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var record = JsonSerializer.Deserialize<DiagnosticsSampleRecord>(line, JsonOptions)
                ?? throw new InvalidDataException("Diagnostics sample record is empty.");
            if (record.SchemaVersion != DiagnosticsSampleRecord.CurrentSchemaVersion)
            {
                throw new InvalidDataException(
                    $"Unsupported diagnostics sample schema version '{record.SchemaVersion}'.");
            }

            records.Add(record with
            {
                SampleReceivedAt = record.SampleReceivedAt.ToUniversalTime(),
                SampleKind = string.IsNullOrWhiteSpace(record.SampleKind)
                    ? DiagnosticsSampleRecord.DiagnosticsSampleKind
                    : record.SampleKind,
                RawReceivedAt = record.RawReceivedAt?.ToUniversalTime(),
                TrackedReceivedAt = record.TrackedReceivedAt?.ToUniversalTime(),
            });
        }

        return records;
    }
}

/// <summary>
/// CaptureOn session folder の diagnostics sample sidecar JSONL へ diagnostics sample tick を追記する。
/// </summary>
public sealed class DiagnosticsSampleLogWriter : IDisposable, Tracker.DebugHost.Capture.ISampleCaptureInput
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object gate = new();
    private readonly VisionPacketCaptureSession session;
    private readonly ILogger<DiagnosticsSampleLogWriter> logger;
    private StreamWriter? writer;
    private string? capturePath;
    private bool writeFailed;
    private int recordCount;
    private int skippedRecordCount;
    private int errorCount;

    /// <summary>
    /// capture session と logger を受け取り、必要になるまで file writer を遅延初期化する。
    /// </summary>
    public DiagnosticsSampleLogWriter(
        VisionPacketCaptureSession session,
        ILogger<DiagnosticsSampleLogWriter> logger)
    {
        this.session = session;
        this.logger = logger;
    }

    /// <summary>
    /// 現在書き込み中の diagnostics sample sidecar path。未開始または停止後は null。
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
    /// sidecar に書き込めた sample record 数。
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

    /// <summary>標本を採取してから録画が有効か確認し、有効なら診断標本ファイルへの追記を試みます。</summary>
    /// <param name="acquire">録画の状態を確認する前に呼び出し、診断標本を一組取得する処理。</param>
    /// <remarks>採取の前後で録画が同じかどうかは照合しません。</remarks>
    /// <exception cref="InvalidOperationException">新しい記録ファイルを開こうとした時点で録画が無効になっていた場合。</exception>
    void Tracker.DebugHost.Capture.ISampleCaptureInput.CaptureSample(Func<VisionLiveDisplayRenderSnapshot> acquire) =>
        CaptureSample(acquire());

    /// <summary>
    /// fixed read-side snapshot を diagnostics sample sidecar に 1 record 追記する。
    /// </summary>
    /// <param name="snapshot">同じ表示時点の生観測と追跡結果を含む診断標本。</param>
    /// <remarks>録画を受け付けている間だけ書き込みます。録画の停止や確定は行いません。</remarks>
    public void CaptureSample(VisionLiveDisplayRenderSnapshot snapshot) => CaptureSample(() => snapshot);

    /// <summary>取得は停止を待たせず、同じ録画中に完了した標本だけを保存します。</summary>
    /// <param name="acquire">同じ表示時点の標本を取得する処理。</param>
    internal void CaptureSample(Func<VisionLiveDisplayRenderSnapshot> acquire)
    {
        if (session.RecordingEpoch is not long epoch)
            return;

        var snapshot = acquire();
        lock (gate)
        {
            // Stop もこのロックを使うため、閉鎖済みの録画から持ち越した標本は書き込めない。
            if (writeFailed || session.RecordingEpoch != epoch)
                return;

            try
            {
                if (!TryEnsureWriter(snapshot.SampledAt))
                    return;
                var record = DiagnosticsSampleRecord.FromRenderSnapshot(recordCount, snapshot);
                writer!.WriteLine(JsonSerializer.Serialize(record, JsonOptions));
                recordCount++;
                UpdateMetadata();
                if (session.FlushEachPacket)
                {
                    writer.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                writeFailed = true;
                session.RecordWriteFailure();
                skippedRecordCount++;
                errorCount++;
                UpdateMetadata();
                logger.LogWarning(ex, "Failed to write diagnostics sample sidecar {CapturePath}", capturePath);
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
    /// writer を停止して保持中の file handle を解放する。
    /// </summary>
    public void Dispose()
    {
        Stop();
    }

    /// <summary>
    /// diagnostics sample writer を停止し、次回 capture 時に新しい file を開始できる状態へ戻す。
    /// </summary>
    public void Stop()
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
        }
    }

    void Tracker.DebugHost.Capture.ISampleCaptureInput.CaptureOff() => Stop();

    private bool TryEnsureWriter(DateTimeOffset receivedAt)
    {
        if (writer is not null)
            return true;

        var sessionState = session.EnsureStarted(receivedAt);
        if (sessionState is null)
            return false;
        capturePath = sessionState.DiagnosticsSampleSidecarPath;
        var directory = Path.GetDirectoryName(capturePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        writer = new StreamWriter(new FileStream(capturePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        logger.LogInformation("Writing diagnostics samples to {CapturePath}", capturePath);
        return true;
    }

    private void UpdateMetadata()
    {
        session.UpdateDiagnosticsSampleLogMetadata(new DiagnosticsSampleLogMetadataSnapshot(
            RecordCount: recordCount,
            SkippedRecordCount: skippedRecordCount,
            ErrorCount: errorCount));
    }
}
