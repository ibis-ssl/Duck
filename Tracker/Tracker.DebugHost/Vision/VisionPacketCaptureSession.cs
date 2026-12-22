using System.Text.Json;
using Microsoft.Extensions.Options;
using Tracker.DebugHost.Tracking;

namespace Tracker.DebugHost.Vision;

public sealed class VisionPacketCaptureSession
{
    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly object gate = new();
    private readonly VisionPacketCaptureOptions options;
    private readonly VisionPacketCaptureRuntimeControl runtimeControl;
    private readonly TrackerOptions trackerOptions;
    private readonly TrackerResolvedOptions resolvedTrackerOptions;
    private readonly ILogger<VisionPacketCaptureSession> logger;
    private VisionPacketCaptureSessionState? state;
    private TrackerPacketSnapshotLogMetadataSnapshot trackerSnapshotLogMetadata = new(
        RecordCount: 0,
        SkippedRecordCount: 0,
        ErrorCount: 0,
        Sources: []);
    private TrackerSnapshotAlignmentLogMetadataSnapshot trackerSnapshotAlignmentLogMetadata = new(
        RecordCount: 0,
        SkippedRecordCount: 0,
        ErrorCount: 0);
    private DiagnosticsSampleLogMetadataSnapshot diagnosticsSampleLogMetadata = new(
        RecordCount: 0,
        SkippedRecordCount: 0,
        ErrorCount: 0);
    private bool metadataWriteFailed;

    public VisionPacketCaptureSession(
        IOptions<VisionReceiverOptions> visionReceiverOptions,
        IOptions<TrackerOptions> trackerOptions,
        TrackerResolvedOptions resolvedTrackerOptions,
        ILogger<VisionPacketCaptureSession> logger,
        VisionPacketCaptureRuntimeControl? runtimeControl = null)
    {
        options = visionReceiverOptions.Value.PacketCapture;
        this.trackerOptions = trackerOptions.Value;
        this.resolvedTrackerOptions = resolvedTrackerOptions;
        this.logger = logger;
        this.runtimeControl = runtimeControl ?? new VisionPacketCaptureRuntimeControl(options.Enabled);
    }

    public bool Enabled => runtimeControl.Enabled;

    /// <summary>このセッションが受け付ける録画の世代。録画中でなければ null。</summary>
    internal long? RecordingEpoch => runtimeControl.RecordingEpoch;

    /// <summary>停止時に正常保存としないよう、現在の録画の書き込み失敗を通知します。</summary>
    internal void RecordWriteFailure() => runtimeControl.RecordWriteFailure();

    public bool FlushEachPacket => options.FlushEachPacket;

    public string DirectoryPath => VisionPacketCaptureFile.ResolveDirectoryPath(options.DirectoryPath);

    public VisionPacketCaptureSessionState? Current
    {
        get
        {
            lock (gate)
            {
                return state;
            }
        }
    }

    public VisionPacketCaptureSessionState? EnsureStarted(DateTimeOffset startedAt)
    {
        if (!runtimeControl.Enabled)
        {
            return null;
        }

        lock (gate)
        {
            if (state is not null)
            {
                return state;
            }

            var paths = VisionPacketCaptureFile.BuildCapturePaths(options, startedAt);
            state = new VisionPacketCaptureSessionState(
                startedAt.ToUniversalTime(),
                paths.SessionFolder,
                paths.PacketPath,
                paths.MetadataPath,
                paths.DiagnosticsLogPath,
                paths.RenderSnapshotPath,
                paths.TrackerSnapshotSidecarPath,
                paths.TrackerSnapshotAlignmentSidecarPath,
                paths.DiagnosticsSampleSidecarPath);
            WriteMetadata(state);
            return state;
        }
    }

    /// <summary>
    /// tracker packet snapshot sidecar の record 件数、skipped/error 件数、source 集計を metadata へ反映する。
    /// </summary>
    public void UpdateTrackerSnapshotLogMetadata(TrackerPacketSnapshotLogMetadataSnapshot metadata)
    {
        lock (gate)
        {
            trackerSnapshotLogMetadata = metadata;
            if (state is not null)
            {
                WriteMetadata(state);
            }
        }
    }

    /// <summary>
    /// tracker snapshot alignment sidecar の record 件数、skipped/error 件数を metadata へ反映する。
    /// </summary>
    public void UpdateTrackerSnapshotAlignmentLogMetadata(TrackerSnapshotAlignmentLogMetadataSnapshot metadata)
    {
        lock (gate)
        {
            trackerSnapshotAlignmentLogMetadata = metadata;
            if (state is not null)
            {
                WriteMetadata(state);
            }
        }
    }

    /// <summary>
    /// diagnostics sample sidecar の record 件数、skipped/error 件数を metadata へ反映する。
    /// </summary>
    public void UpdateDiagnosticsSampleLogMetadata(DiagnosticsSampleLogMetadataSnapshot metadata)
    {
        lock (gate)
        {
            diagnosticsSampleLogMetadata = metadata;
            if (state is not null)
            {
                WriteMetadata(state);
            }
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            state = null;
            trackerSnapshotLogMetadata = new TrackerPacketSnapshotLogMetadataSnapshot(
                RecordCount: 0,
                SkippedRecordCount: 0,
                ErrorCount: 0,
                Sources: []);
            trackerSnapshotAlignmentLogMetadata = new TrackerSnapshotAlignmentLogMetadataSnapshot(
                RecordCount: 0,
                SkippedRecordCount: 0,
                ErrorCount: 0);
            diagnosticsSampleLogMetadata = new DiagnosticsSampleLogMetadataSnapshot(
                RecordCount: 0,
                SkippedRecordCount: 0,
                ErrorCount: 0);
            metadataWriteFailed = false;
        }
    }

    private void WriteMetadata(VisionPacketCaptureSessionState sessionState)
    {
        if (metadataWriteFailed)
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(sessionState.MetadataPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var metadata = new VisionPacketCaptureMetadata
            {
                SchemaVersion = 1,
                StartedAt = sessionState.StartedAt,
                SessionFolder = sessionState.SessionFolder,
                PacketPath = ToCaptureDirectoryRelativePath(sessionState.PacketPath),
                MetadataPath = ToCaptureDirectoryRelativePath(sessionState.MetadataPath),
                DiagnosticsLogPath = ToCaptureDirectoryRelativePath(sessionState.DiagnosticsLogPath),
                RenderSnapshotPath = ToCaptureDirectoryRelativePath(sessionState.RenderSnapshotPath),
                TrackerSnapshotSidecarPath = ToCaptureDirectoryRelativePath(sessionState.TrackerSnapshotSidecarPath),
                TrackerSnapshotAlignmentPath = ToCaptureDirectoryRelativePath(sessionState.TrackerSnapshotAlignmentSidecarPath),
                DiagnosticsSampleSidecarPath = ToCaptureDirectoryRelativePath(sessionState.DiagnosticsSampleSidecarPath),
                TrackerSnapshotLog = new VisionPacketCaptureTrackerSnapshotLogMetadata
                {
                    Format = "jsonl",
                    IsCreated = File.Exists(sessionState.TrackerSnapshotSidecarPath),
                    RecordCount = trackerSnapshotLogMetadata.RecordCount,
                    SkippedRecordCount = trackerSnapshotLogMetadata.SkippedRecordCount,
                    ErrorCount = trackerSnapshotLogMetadata.ErrorCount,
                },
                TrackerSnapshotAlignmentLog = new VisionPacketCaptureTrackerSnapshotLogMetadata
                {
                    Format = "jsonl",
                    IsCreated = File.Exists(sessionState.TrackerSnapshotAlignmentSidecarPath),
                    RecordCount = trackerSnapshotAlignmentLogMetadata.RecordCount,
                    SkippedRecordCount = trackerSnapshotAlignmentLogMetadata.SkippedRecordCount,
                    ErrorCount = trackerSnapshotAlignmentLogMetadata.ErrorCount,
                },
                DiagnosticsSampleLog = new VisionPacketCaptureTrackerSnapshotLogMetadata
                {
                    Format = "jsonl",
                    IsCreated = File.Exists(sessionState.DiagnosticsSampleSidecarPath),
                    RecordCount = diagnosticsSampleLogMetadata.RecordCount,
                    SkippedRecordCount = diagnosticsSampleLogMetadata.SkippedRecordCount,
                    ErrorCount = diagnosticsSampleLogMetadata.ErrorCount,
                },
                TrackerSnapshotSources = trackerSnapshotLogMetadata.Sources
                    .Select(source => new VisionPacketCaptureTrackerSnapshotSourceMetadata
                    {
                        SourceUuid = source.SourceUuid,
                        SourceName = source.SourceName,
                        SourceRole = source.SourceRole,
                        SourceLabel = source.SourceLabel,
                        RemoteEndpoint = source.RemoteEndpoint,
                        RecordCount = source.RecordCount,
                        LastReceivedAt = source.LastReceivedAt,
                    })
                    .ToArray(),
                TrackerOptions = trackerOptions,
                ResolvedTrackerOptions = resolvedTrackerOptions,
            };
            File.WriteAllText(
                sessionState.MetadataPath,
                JsonSerializer.Serialize(metadata, MetadataJsonOptions));
        }
        catch (Exception ex)
        {
            metadataWriteFailed = true;
            RecordWriteFailure();
            logger.LogWarning(ex, "Failed to write SSL-Vision packet capture metadata {MetadataPath}", sessionState.MetadataPath);
        }
    }

    private string ToCaptureDirectoryRelativePath(string path)
    {
        return Path.GetRelativePath(DirectoryPath, path);
    }

    private sealed class VisionPacketCaptureMetadata
    {
        public int SchemaVersion { get; init; }

        public DateTimeOffset StartedAt { get; init; }

        public string SessionFolder { get; init; } = "";

        public string PacketPath { get; init; } = "";

        public string MetadataPath { get; init; } = "";

        public string DiagnosticsLogPath { get; init; } = "";

        public string RenderSnapshotPath { get; init; } = "";

        public string TrackerSnapshotSidecarPath { get; init; } = "";

        public string TrackerSnapshotAlignmentPath { get; init; } = "";

        public string DiagnosticsSampleSidecarPath { get; init; } = "";

        public VisionPacketCaptureTrackerSnapshotLogMetadata TrackerSnapshotLog { get; init; } = new();

        public VisionPacketCaptureTrackerSnapshotLogMetadata TrackerSnapshotAlignmentLog { get; init; } = new();

        public VisionPacketCaptureTrackerSnapshotLogMetadata DiagnosticsSampleLog { get; init; } = new();

        public IReadOnlyList<VisionPacketCaptureTrackerSnapshotSourceMetadata> TrackerSnapshotSources { get; init; } = [];

        public TrackerOptions TrackerOptions { get; init; } = new();

        public TrackerResolvedOptions ResolvedTrackerOptions { get; init; } = new();
    }

    private sealed class VisionPacketCaptureTrackerSnapshotLogMetadata
    {
        public string Format { get; init; } = "jsonl";

        public bool IsCreated { get; init; }

        public int RecordCount { get; init; }

        public int SkippedRecordCount { get; init; }

        public int ErrorCount { get; init; }
    }

    private sealed class VisionPacketCaptureTrackerSnapshotSourceMetadata
    {
        public string SourceUuid { get; init; } = "";

        public string SourceName { get; init; } = "";

        public string SourceRole { get; init; } = "";

        public string SourceLabel { get; init; } = "";

        public string RemoteEndpoint { get; init; } = "";

        public int RecordCount { get; init; }

        public DateTimeOffset LastReceivedAt { get; init; }
    }
}

public sealed record VisionPacketCaptureSessionState(
    DateTimeOffset StartedAt,
    string SessionFolder,
    string PacketPath,
    string MetadataPath,
    string DiagnosticsLogPath,
    string RenderSnapshotPath,
    string TrackerSnapshotSidecarPath,
    string TrackerSnapshotAlignmentSidecarPath,
    string DiagnosticsSampleSidecarPath);
