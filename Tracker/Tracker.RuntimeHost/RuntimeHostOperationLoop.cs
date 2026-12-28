using Microsoft.Extensions.Options;
using Tracker.Core;

namespace Tracker.RuntimeHost;

/// <summary>
/// 受信済みの SSL-Vision パケットをカメラごとにまとめて追跡へ渡す。
/// </summary>
public sealed partial class RuntimeHostOperationLoop
{
    private readonly RuntimeVisionPacketBuffer packetBuffer;
    private readonly TrackerCoordinator trackerCoordinator;
    private readonly TrackerRuntimeResolvedOptions resolvedOptions;
    private readonly RuntimeMatchRecordingSession? recordingSession;
    private readonly object gate = new();
    private SSL_GeometryData? lastAppliedGeometry;
    private readonly IOptionsMonitor<RuntimeTrackerOptions>? liveOptions;
    private readonly IOptionsMonitor<RuntimeHostOptions>? liveHostOptions;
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

    /// <summary>起動設定、受信・調停、録画と実行中設定の監視を関連付ける。</summary>
    internal RuntimeHostOperationLoop(
        RuntimeVisionPacketBuffer packetBuffer,
        TrackerCoordinator trackerCoordinator,
        TrackerRuntimeResolvedOptions resolvedOptions,
        RuntimeMatchRecordingSession? recordingSession,
        IOptionsMonitor<RuntimeTrackerOptions>? liveOptions = null,
        TimeProvider? timeProvider = null, IOptionsMonitor<RuntimeHostOptions>? liveHostOptions = null,
        bool recordingConfigured = false, RuntimeBallModelStartupValues? startupModels = null)
    {
        this.packetBuffer = packetBuffer;
        this.trackerCoordinator = trackerCoordinator;
        this.resolvedOptions = resolvedOptions;
        appliedOptions = resolvedOptions;
        this.recordingSession = recordingSession;
        this.liveOptions = liveOptions;
        this.timeProvider = timeProvider;
        this.liveHostOptions = liveHostOptions;
        this.recordingConfigured = recordingConfigured;
        effectiveRollingDeceleration = (float)(resolvedOptions.SelectedWorld?.RollingDeceleration ?? 0);
        if (startupModels is { DesignModel: { } design } && startupModels.ProfileName == resolvedOptions.EngineSettings.ProfileName
            && startupModels.StartupModel == resolvedOptions.SelectedWorld)
            DesignGroundRollingDeceleration = (float)design.RollingDeceleration;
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

            if (trackerCoordinator.UsesSelectedWorld) return RegisterSelectedBatch(packetBuffer.TakeSelectedBatch());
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

    /// <summary>有効な追跡世界の定期配信を実行する。</summary>
    internal void PublishPeriodic()
    {
        lock (gate)
        {
            if (resolvedOptions.Enabled)
            {
                if (trackerCoordinator.UsesSelectedWorld) PublishSelectedPeriodic();
                else trackerCoordinator.PublishPeriodic();
            }
        }
    }

    internal void RefreshSettings()
    {
        lock (gate)
        {
            ApplyLiveSettings();
        }
    }

    /// <summary>実行中の設定を確認し、起動時選択の変更は再起動の必要性を記録する。</summary>
    private void ApplyLiveSettings()
    {
        if (trackerCoordinator.UsesSelectedWorld)
        {
            CheckSelectedLiveSettings();
            return;
        }
        if (liveHostOptions is not null)
        {
            try
            {
                if (liveHostOptions.CurrentValue.OperationLoopIntervalMilliseconds != packetBuffer.SelectedIntervalMilliseconds)
                    selectedSettingsReloadRequiresRestart = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or OverflowException or OptionsValidationException)
            {
                selectedSettingsReloadRequiresRestart = true;
            }
        }
        var observed = liveOptions?.CurrentValue;
        if (observed is null || ReferenceEquals(observed, lastObservedOptions))
        {
            return;
        }

        lastObservedOptions = observed;
        var target = RuntimeTrackerConfigurationResolver.ResolveHistorical(observed, resolvedOptions.EngineSettings.ObservationRegion);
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
