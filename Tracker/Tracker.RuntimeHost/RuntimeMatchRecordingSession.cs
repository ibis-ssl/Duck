using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;

namespace Tracker.RuntimeHost;

/// <summary>RuntimeHost の一回分の試合録画を所有し、記録失敗を追跡処理から隔離する。</summary>
internal sealed class RuntimeMatchRecordingSession(ILogger<RuntimeMatchRecordingSession> logger) : IDisposable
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

    public void Start(
        string directoryPath,
        TrackerRuntimeResolvedOptions resolvedOptions,
        DateTimeOffset startedAtUtc,
        SSL_GeometryData? initialGeometry = null)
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
                    CreateEffectiveConfiguration(resolvedOptions.EngineSettings),
                    InitialGenerationId,
                    initialGeometry?.ToByteArray(), recordResults: true);
            }
            catch (Exception exception)
            {
                recordingId = null;
                logger.LogError(exception, "Could not start RuntimeHost match recording; tracking will continue without recording.");
            }
        }
    }

    public RuntimeMatchRecordingPacket? WriteRaw(byte[] payload, DateTimeOffset receivedAtUtc, string source)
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
            if (receivedAtUtc.ToUniversalTime() < startedAtUtc)
            {
                return null;
            }

            var packetSequence = nextSequence++;
            try
            {
                writer.WriteRawPacket(payload, receivedAtUtc, source, packetSequence);
                return new RuntimeMatchRecordingPacket(recordingId!, packetSequence, configurationGenerationId);
            }
            catch (Exception exception)
            {
                Fail(exception);
                return null;
            }
        }
    }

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
                    timestampUtc);
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }
    }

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
                ulong? controlPacketSequence = wasLateDropped ? null : packetStamp.Sequence;
                writer.WritePacketContext(
                    new RecordingMcapPacketContext(
                        packetStamp.Sequence,
                        order,
                        configurationGenerationId,
                        true,
                        !wasLateDropped,
                        wasLateDropped ? "tracker-late-input-dropped" : null),
                    receivedAtUtc);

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
                        receivedAtUtc);
                }

                WriteResult(order, updateResult, processedAtUtc ?? receivedAtUtc);

                if (updateResult.EmittedEvents.Any(item => item.Kind == TrackerEventKind.GeometryReset))
                {
                    writer.WriteControlEvent(
                        new RecordingMcapControlEvent(
                            order,
                            "geometry-reset",
                            controlPacketSequence,
                            configurationGenerationId,
                            wasLateDropped
                                ? JsonSerializer.SerializeToElement(new { sourcePacketSequence = packetStamp.Sequence })
                                : JsonSerializer.SerializeToElement(new { })),
                        receivedAtUtc);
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

    private DateTimeOffset RecordingTime(DateTimeOffset timestamp) =>
        timestamp >= lastResultAtUtc ? timestamp.ToUniversalTime() : lastResultAtUtc;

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

    private static JsonElement CreateEffectiveConfiguration(TrackerEngineSettings settings)
    {
        var properties = JsonSerializer.SerializeToElement(settings)
            .EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
        properties["AreaSelection"] = JsonSerializer.SerializeToElement(new
        {
            Enabled = false,
            Scope = "all-field",
            CoordinateSystem = "ssl-field-center",
            Units = "mm",
        });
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
