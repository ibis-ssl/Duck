using Microsoft.Extensions.Options;
using Tracker.Core;

namespace Tracker.RuntimeHost;

/// <summary>
/// 受信済みの SSL-Vision パケットをカメラごとにまとめて追跡へ渡す。
/// </summary>
public sealed class RuntimeHostOperationLoop
{
    private readonly RuntimeVisionPacketBuffer packetBuffer;
    private readonly TrackerCoordinator trackerCoordinator;
    private readonly TrackerRuntimeResolvedOptions resolvedOptions;
    private readonly RuntimeMatchRecordingSession? recordingSession;
    private readonly object gate = new();
    private SSL_GeometryData? lastAppliedGeometry;
    private readonly IOptionsMonitor<RuntimeTrackerOptions>? liveOptions;
    private readonly TimeProvider? timeProvider;
    private RuntimeTrackerOptions? lastObservedOptions;
    private TrackerRuntimeResolvedOptions appliedOptions;

    internal TrackerRuntimeResolvedOptions AppliedOptions
    {
        get
        {
            lock (gate)
            {
                return appliedOptions;
            }
        }
    }

    internal SSL_GeometryData? LastAppliedGeometry
    {
        get
        {
            lock (gate)
            {
                return lastAppliedGeometry?.Clone();
            }
        }
    }

    /// <summary>
    /// packet buffer、coordinator、resolved options を受け取り operation loop を作成する。
    /// </summary>
    public RuntimeHostOperationLoop(
        RuntimeVisionPacketBuffer packetBuffer,
        TrackerCoordinator trackerCoordinator,
        TrackerRuntimeResolvedOptions resolvedOptions)
        : this(packetBuffer, trackerCoordinator, resolvedOptions, recordingSession: null)
    {
    }

    internal RuntimeHostOperationLoop(
        RuntimeVisionPacketBuffer packetBuffer,
        TrackerCoordinator trackerCoordinator,
        TrackerRuntimeResolvedOptions resolvedOptions,
        RuntimeMatchRecordingSession? recordingSession,
        IOptionsMonitor<RuntimeTrackerOptions>? liveOptions = null,
        TimeProvider? timeProvider = null)
    {
        this.packetBuffer = packetBuffer;
        this.trackerCoordinator = trackerCoordinator;
        this.resolvedOptions = resolvedOptions;
        appliedOptions = resolvedOptions;
        this.recordingSession = recordingSession;
        this.liveOptions = liveOptions;
        this.timeProvider = timeProvider;
    }

    /// <summary>
    /// 未処理の camera ごとの latest packet があれば tracker coordinator に渡し、処理したかどうかを返す。
    /// </summary>
    public bool ProcessLatestPacket()
    {
        lock (gate)
        {
            ApplyLiveSettings();
            if (!resolvedOptions.Enabled)
            {
                return false;
            }

            if (!packetBuffer.TryTakeLatestBatch(out var packets))
            {
                return false;
            }

            foreach (var packet in packets)
            {
                try
                {
                    var result = trackerCoordinator.ProcessPacket(packet.Packet, packet.ReceivedAt,
                        monotonicReceivedTimestamp: packet.MonotonicReceivedTimestamp);
                    if (packet.Packet.Geometry is { } geometry)
                    {
                        lastAppliedGeometry = geometry.Clone();
                    }

                    recordingSession?.WriteProcessed(packet.RecordingPacket, packet.Packet, result, packet.ReceivedAt,
                        timeProvider?.GetUtcNow());
                }
                catch
                {
                    recordingSession?.Dispose();
                    throw;
                }
            }

            return true;
        }
    }

    internal void PublishPeriodic()
    {
        lock (gate)
        {
            if (resolvedOptions.Enabled)
                trackerCoordinator.PublishPeriodic();
        }
    }

    internal void RefreshSettings()
    {
        lock (gate)
        {
            ApplyLiveSettings();
        }
    }

    private void ApplyLiveSettings()
    {
        var observed = liveOptions?.CurrentValue;
        if (observed is null || ReferenceEquals(observed, lastObservedOptions))
        {
            return;
        }

        lastObservedOptions = observed;
        var target = RuntimeTrackerConfigurationResolver.Resolve(observed, resolvedOptions.EngineSettings.ObservationRegion);
        // The tracking enable switch remains a startup constraint.
        target = new TrackerRuntimeResolvedOptions
        {
            Enabled = resolvedOptions.Enabled,
            EngineSettings = target.EngineSettings,
            PublisherOptions = target.PublisherOptions,
        };
        var appliedAt = timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        TrackerUpdateResult? result;
        try
        {
            result = trackerCoordinator.RequestProfileSwitchWithResult(target, appliedAt);
        }
        catch
        {
            recordingSession?.Dispose();
            throw;
        }

        if (result?.EmittedEvents.Any(item => item.Kind == TrackerEventKind.ProfileSwitched) == true)
        {
            appliedOptions = target;
            recordingSession?.WriteSettingsChange(target.EngineSettings, result, appliedAt);
        }
    }
}
