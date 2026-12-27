using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;

namespace Tracker.RuntimeHost;

/// <summary>RuntimeHost の一回分の試合録画を所有し、記録失敗を追跡処理から隔離する。</summary>
internal sealed partial class RuntimeMatchRecordingSession(ILogger<RuntimeMatchRecordingSession> logger, TimeProvider? timeProvider = null) : IDisposable
{
    private const string InitialGenerationId = "runtime-initial";
    private readonly object gate = new();
    private readonly object admissionGate = new();
    private RecordingMcapWriter? writer;
    private string? recordingId;
    private DateTimeOffset startedAtUtc;
    private DateTimeOffset lastResultAtUtc;
    private string configurationGenerationId = InitialGenerationId;
    private long engineUpdateOrder;
    private ulong nextSequence;
    private bool failed;

    internal bool DeferCompletion { get; set; }

    public bool IsRecording
    {
        get
        {
            lock (gate)
            {
                return writer is not null && !failed;
            }
        }
    }

    internal void RunAtAdmissionBoundary(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (admissionGate)
        {
            action();
        }
    }

    /// <summary>録画を開始し、実効設定と選択時の開始世代を記録する。</summary>
    /// <param name="directoryPath">録画先。</param>
    /// <param name="resolvedOptions">起動時の実効設定。</param>
    /// <param name="startedAtUtc">録画開始時のUTC。</param>
    /// <param name="initialGeometry">開始時の有効形状。未知ならnull。</param>
    /// <param name="worldGeneration">選択世界の開始世代。</param>
    /// <param name="receiveGeneration">選択受信開始世代。</param>
    /// <param name="processOriginTimestamp">選択時に必須の単調時計プロセス起点。</param>
    public void Start(
        string directoryPath,
        TrackerRuntimeResolvedOptions resolvedOptions,
        DateTimeOffset startedAtUtc,
        SSL_GeometryData? initialGeometry = null, long worldGeneration = 0, long receiveGeneration = 0, long? processOriginTimestamp = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentNullException.ThrowIfNull(resolvedOptions);
        if (!resolvedOptions.Enabled)
        {
            return;
        }

        lock (gate)
        {
            if (writer is not null)
            {
                throw new InvalidOperationException("RuntimeHost match recording is already active.");
            }

            var started = startedAtUtc.ToUniversalTime();
            selectedRecording = resolvedOptions.SelectedWorld is not null;
            if (selectedRecording && processOriginTimestamp is null) throw new ArgumentException("選択録画にはプロセス単調時計起点が必要です。", nameof(processOriginTimestamp));
            recordingStartTimestamp = RecordingClock.GetTimestamp();
            this.startedAtUtc = started;
            lastResultAtUtc = started;
            configurationGenerationId = InitialGenerationId;
            recordingId = Guid.NewGuid().ToString("N");
            engineUpdateOrder = 0;
            nextSequence = 0;
            failed = false;
            var completedPath = Path.Combine(
                directoryPath,
                $"match-{started:yyyyMMdd'T'HHmmssfff'Z'}-{recordingId}.mcap");
            try
            {
                writer = new RecordingMcapWriter(
                    completedPath,
                    recordingId,
                    started,
                    CreateEffectiveConfiguration(resolvedOptions.EngineSettings, resolvedOptions),
                    InitialGenerationId,
                    initialGeometry?.ToByteArray(), recordResults: true, selectedWorld: selectedRecording);
                if (selectedRecording) WriteSelectedStart(resolvedOptions, worldGeneration, receiveGeneration, processOriginTimestamp!.Value);
            }
            catch (Exception exception)
            {
                recordingId = null;
                if (writer is not null) { Fail(exception); writer = null; }
                logger.LogError(exception, "Could not start RuntimeHost match recording; tracking will continue without recording.");
            }
        }
    }

    /// <summary>受信原payloadと元UTC、選択時の単調受信・記録時刻を保存する。</summary>
    public RuntimeMatchRecordingPacket? WriteRaw(byte[] payload, DateTimeOffset receivedAtUtc, string source, long? receivedTimestamp = null)
    {
        lock (gate)
        {
            if (writer is null || failed)
            {
                return null;
            }

            // A datagram observed before the recording start boundary can wait on
            // admission while startup drains an older buffered packet. It remains
            // live input, but belongs outside this recording's timestamp interval.
            if (selectedRecording ? receivedTimestamp is null || receivedTimestamp < recordingStartTimestamp : receivedAtUtc.ToUniversalTime() < startedAtUtc)
            {
                return null;
            }

            var packetSequence = nextSequence++;
            try
            {
                if (selectedRecording) writer.WriteRawPacket(payload, receivedAtUtc, source, packetSequence,
                    SelectedMonotonicClock.ElapsedNs(RecordingClock, recordingStartTimestamp, receivedTimestamp!.Value), SelectedRecordingTime());
                else writer.WriteRawPacket(payload, receivedAtUtc, source, packetSequence);
                return new RuntimeMatchRecordingPacket(recordingId!, packetSequence, configurationGenerationId);
            }
            catch (Exception exception)
            {
                Fail(exception);
                return null;
            }
        }
    }

    /// <summary>不採用原入力の採否と理由を一回記録する。</summary>
    public void WriteUntracked(
        RuntimeMatchRecordingPacket? packet,
        bool decodeSucceeded,
        string reason,
        DateTimeOffset timestampUtc)
    {
        if (packet is null)
        {
            return;
        }

        lock (gate)
        {
            try
            {
                if (writer is null || failed || !string.Equals(recordingId, packet.RecordingId, StringComparison.Ordinal))
                {
                    return;
                }

                writer.WritePacketContext(
                    new RecordingMcapPacketContext(
                        packet.Sequence,
                        null,
                        packet.ConfigurationGenerationId,
                        decodeSucceeded,
                        false,
                        reason),
                    selectedRecording ? SelectedRecordingTime() : timestampUtc);
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }
    }

    /// <summary>原入力の登録結果、採否・制御・処理順を記録する。</summary>
    public void WriteProcessed(
        RuntimeMatchRecordingPacket? packetStamp,
        SSL_WrapperPacket packet,
        TrackerUpdateResult updateResult,
        DateTimeOffset receivedAtUtc,
        DateTimeOffset? processedAtUtc = null)
    {
        if (packetStamp is null)
        {
            return;
        }

        lock (gate)
        {
            try
            {
                if (writer is null || failed || !string.Equals(recordingId, packetStamp.RecordingId, StringComparison.Ordinal))
                {
                    return;
                }

                var order = checked(++engineUpdateOrder);
                var wasLateDropped = updateResult.Diagnostics.LatePacketDropCount > 0;
                var inputRecordTime = selectedRecording ? SelectedRecordingTime() : receivedAtUtc;
                ulong? controlPacketSequence = wasLateDropped ? null : packetStamp.Sequence;
                writer.WritePacketContext(
                    new RecordingMcapPacketContext(
                        packetStamp.Sequence,
                        order,
                        configurationGenerationId,
                        true,
                        !wasLateDropped,
                        wasLateDropped ? "tracker-late-input-dropped" : updateResult.Diagnostics.SelectedInput?.Reason),
                    inputRecordTime);

                if (packet.Geometry is { } geometry)
                {
                    writer.WriteControlEvent(
                        new RecordingMcapControlEvent(
                            order,
                            "geometry-updated",
                            controlPacketSequence,
                            configurationGenerationId,
                            wasLateDropped
                                ? JsonSerializer.SerializeToElement(new
                                {
                                    protobufBase64 = Convert.ToBase64String(geometry.ToByteArray()),
                                    sourcePacketSequence = packetStamp.Sequence,
                                })
                                : JsonSerializer.SerializeToElement(new { protobufBase64 = Convert.ToBase64String(geometry.ToByteArray()) })),
                        inputRecordTime);
                }

                WriteResult(order, updateResult, processedAtUtc ?? receivedAtUtc);

                if (updateResult.EmittedEvents.Any(item => item.Kind == TrackerEventKind.GeometryReset))
                {
                    var selectedReset = selectedRecording ? updateResult.Diagnostics.SelectedInput?.Resets.Single(x => x.Reason == "erforce-geometry-dimensions") : null;
                    writer.WriteControlEvent(
                        new RecordingMcapControlEvent(
                            order,
                            "geometry-reset",
                            controlPacketSequence,
                            configurationGenerationId,
                            selectedReset is not null
                                ? JsonSerializer.SerializeToElement(new { worldGeneration = selectedReset.Generation, previousWorldGeneration = selectedReset.PreviousGeneration })
                                : wasLateDropped
                                    ? JsonSerializer.SerializeToElement(new { sourcePacketSequence = packetStamp.Sequence })
                                    : JsonSerializer.SerializeToElement(new { })),
                        selectedRecording ? SelectedRecordingTime() : inputRecordTime);
                }
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }
    }

    public void WriteSettingsChange(TrackerEngineSettings settings, TrackerUpdateResult result, DateTimeOffset appliedAtUtc)
    {
        lock (gate)
        {
            if (writer is null || failed)
            {
                return;
            }

            try
            {
                var order = checked(++engineUpdateOrder);
                var generation = FormattableString.Invariant($"runtime-{order}");
                var recordedAt = RecordingTime(appliedAtUtc);
                writer.WriteEffectiveConfiguration(generation, CreateEffectiveConfiguration(settings), recordedAt);
                writer.WriteControlEvent(new RecordingMcapControlEvent(
                    order, "profile-switch-applied", null, generation,
                    JsonSerializer.SerializeToElement(new { profileName = settings.ProfileName })), recordedAt);
                WriteResult(order, result, recordedAt);
                configurationGenerationId = generation;
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }
    }

    /// <summary>通常の記録結果時刻または選択の連続単調録画時計を返す。</summary>
    private DateTimeOffset RecordingTime(DateTimeOffset timestamp) =>
        selectedRecording ? SelectedRecordingTime() : timestamp >= lastResultAtUtc ? timestamp.ToUniversalTime() : lastResultAtUtc;

    private void WriteResult(long order, TrackerUpdateResult result, DateTimeOffset timestamp)
    {
        lastResultAtUtc = RecordingTime(timestamp);
        writer!.WriteResult(new RecordingMcapResult(
            order, lastResultAtUtc, result.CommittedFrames, result.EmittedEvents));
    }

    public void Complete(DateTimeOffset stoppedAtUtc)
    {
        var pending = DetachPendingCompletion(stoppedAtUtc);
        try
        {
            Publish(pending);
        }
        finally
        {
            Discard(pending);
        }
    }

    internal PendingCompletion? DetachPendingCompletion(DateTimeOffset stoppedAtUtc)
    {
        lock (gate)
        {
            if (writer is null || failed)
            {
                return null;
            }

            var pending = new PendingCompletion(writer, RecordingTime(stoppedAtUtc));
            writer = null;
            recordingId = null;
            return pending;
        }
    }

    internal RecordingMcapWriter? DetachForIncompletePreservation()
    {
        lock (gate)
        {
            var current = writer;
            writer = null;
            recordingId = null;
            return current;
        }
    }

    internal bool Publish(PendingCompletion? pending)
    {
        if (pending is null)
        {
            return true;
        }

        try
        {
            pending.Writer.Complete(pending.StoppedAtUtc);
            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not complete RuntimeHost match recording; the partial file will not be published.");
            return false;
        }
    }

    internal void Discard(PendingCompletion? pending) => CloseWriter(pending?.Writer);

    public void Dispose()
    {
        lock (gate)
        {
            CloseWriter(writer);
            writer = null;
            recordingId = null;
        }
    }

    private void CloseWriter(RecordingMcapWriter? currentWriter)
    {
        try
        {
            currentWriter?.Dispose();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not close the RuntimeHost match recording writer.");
        }
    }

    internal sealed record PendingCompletion(RecordingMcapWriter Writer, DateTimeOffset StoppedAtUtc);

    /// <summary>実効追跡設定と選択時の明示モデル・配信identityを保存値に変換する。</summary>
    private static JsonElement CreateEffectiveConfiguration(TrackerEngineSettings settings, TrackerRuntimeResolvedOptions? resolvedOptions = null)
    {
        var properties = JsonSerializer.SerializeToElement(settings)
            .EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
        properties["AreaSelection"] = RecordingMcapSettingsValidator.WriteAreaSelection(settings.ObservationRegion);
        if (resolvedOptions?.SelectedWorld is { } model)
        {
            properties["TrackingWorld"] = JsonSerializer.SerializeToElement("ErForce");
            properties["ErForceBallModel"] = JsonSerializer.SerializeToElement(model);
            properties["PublisherSourceName"] = JsonSerializer.SerializeToElement(resolvedOptions.PublisherOptions.SourceName);
            properties["PublisherUuid"] = JsonSerializer.SerializeToElement(resolvedOptions.PublisherOptions.Uuid);
        }
        return JsonSerializer.SerializeToElement(properties);
    }

    private void Fail(Exception exception)
    {
        failed = true;
        logger.LogError(exception, "RuntimeHost match recording failed; tracking will continue without a completed recording.");
        try
        {
            writer?.Dispose();
        }
        catch (Exception cleanupException)
        {
            logger.LogWarning(cleanupException, "Could not close the failed RuntimeHost match recording writer.");
        }
    }
}

internal sealed record RuntimeMatchRecordingPacket(string RecordingId, ulong Sequence, string ConfigurationGenerationId);
