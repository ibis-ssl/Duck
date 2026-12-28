using Tracker.Core;

namespace Tracker.RuntimeHost;

/// <summary>選択世界の入力登録、定期世界確定、録画制御を分離する。</summary>
public sealed partial class RuntimeHostOperationLoop
{
    private volatile bool selectedSettingsReloadRequiresRestart;
    private readonly Dictionary<string, long> selectedRejections = [];
    private readonly Dictionary<string, long> selectedResetCounts = [];
    private string? lastSelectedRejection;
    private string? lastSelectedReset;

    /// <summary>選択済み設定が再起動を必要とするか示す。</summary>
    internal bool SelectedSettingsReloadRequiresRestart => selectedSettingsReloadRequiresRestart;

    /// <summary>選択設定の読取と解決を検査し、読取障害や変更時も起動設定を保持する。</summary>
    private void CheckSelectedLiveSettings()
    {
        try
        {
            var host = liveHostOptions?.CurrentValue;
            if (host is not null && host.OperationLoopIntervalMilliseconds != packetBuffer.SelectedIntervalMilliseconds)
                selectedSettingsReloadRequiresRestart = true;
            var tracker = liveOptions?.CurrentValue;
            if (tracker is null || ReferenceEquals(tracker, lastObservedOptions)) return;
            var target = RuntimeTrackerConfigurationResolver.Resolve(tracker, resolvedOptions.EngineSettings.ObservationRegion);
            selectedSettingsReloadRequiresRestart |= !TrackerRuntimeResolvedOptionsComparer.AreResolvedOptionsEquivalent(appliedOptions, target);
            lastObservedOptions = tracker;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or OverflowException or Microsoft.Extensions.Options.OptionsValidationException)
        {
            selectedSettingsReloadRequiresRestart = true;
        }
    }

    /// <summary>録画開始印に使う選択世界の現在世代。</summary>
    internal long SelectedWorldGeneration => trackerCoordinator.SelectedWorldGeneration;

    /// <summary>録画開始／終了境界に残った選択制御結果を消費する。</summary>
    internal void FlushSelectedRecordingResets()
    {
        if (trackerCoordinator.UsesSelectedWorld) recordingSession?.WriteSelectedControlResets(trackerCoordinator.TakeSelectedResets());
    }

    /// <summary>受信側で確定した過負荷世代。</summary>
    internal long SelectedReceiveGeneration => packetBuffer.ReceiveGeneration;

    /// <summary>録画の有無によらず、不採用理由と初期化の累計・直近理由を取得する。未取出の容量超過も含める。</summary>
    internal SelectedInputHealth GetSelectedInputHealth()
    {
        lock (gate)
        {
            var rejections = new Dictionary<string, long>(selectedRejections);
            var pending = packetBuffer.PendingCapacityDiscards;
            const string capacityReason = "erforce-queue-capacity-exceeded";
            if (pending > 0) rejections[capacityReason] = rejections.GetValueOrDefault(capacityReason) + pending;
            return new(rejections, new Dictionary<string, long>(selectedResetCounts), pending > 0 ? capacityReason : lastSelectedRejection, lastSelectedReset);
        }
    }

    /// <summary>選択入力の非採用理由と件数を記録する。0件は直近理由を変更しない。</summary>
    private void NoteRejection(string reason, long count = 1)
    {
        if (count <= 0) return;
        selectedRejections[reason] = selectedRejections.GetValueOrDefault(reason) + count;
        lastSelectedRejection = reason;
    }

    /// <summary>追跡状態の実初期化理由を記録する。</summary>
    private void NoteReset(string reason)
    {
        selectedResetCounts[reason] = selectedResetCounts.GetValueOrDefault(reason) + 1;
        lastSelectedReset = reason;
    }

    /// <summary>選択時計のプロセス開始timestamp。</summary>
    internal long SelectedProcessOriginTimestamp => trackerCoordinator.SelectedProcessOriginTimestamp;

    /// <summary>録画の制御境界と定期処理を同じ調停ロックで直列化する。</summary>
    internal void RunRecordingBoundary(Action action)
    {
        if (trackerCoordinator.UsesSelectedWorld) { lock (gate) action(); }
        else action();
    }

    /// <summary>取り出した束を順番に登録し、途中の世代変更では未開始入力を破棄する。</summary>
    private bool RegisterSelectedBatch(SelectedInputBatch batch)
    {
        NoteRejection("erforce-queue-capacity-exceeded", batch.CapacityDiscards);
        foreach (var reason in batch.ResetReasons)
        {
            var generation = trackerCoordinator.SelectedWorldGeneration;
            trackerCoordinator.ResetSelectedWorld(reason);
            if (trackerCoordinator.SelectedWorldGeneration != generation) NoteReset(reason);
            lastAppliedGeometry = null;
        }
        foreach (var item in batch.Dropped)
        {
            NoteRejection("erforce-queue-age-exceeded");
            recordingSession?.WriteUntracked(item.RecordingPacket, true, "erforce-queue-age-exceeded", item.ReceivedAt);
        }
        foreach (var item in batch.Packets)
        {
            if (!packetBuffer.TryBeginSelectedInput(batch.Generation))
            {
                NoteRejection("erforce-receive-generation-changed");
                recordingSession?.WriteUntracked(item.RecordingPacket, true, "erforce-receive-generation-changed", item.ReceivedAt);
                continue;
            }
            TrackerUpdateResult result;
            try
            {
                result = trackerCoordinator.ProcessPacket(item.Packet, item.ReceivedAt, monotonicReceivedTimestamp: item.MonotonicReceivedTimestamp);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArithmeticException or NotSupportedException or ArgumentException or KeyNotFoundException)
            {
                trackerCoordinator.FaultSelectedWorld("erforce-world-fault: " + ex.GetType().Name);
                lastAppliedGeometry = null;
                NoteRejection("erforce-world-fault");
                recordingSession?.WriteUntracked(item.RecordingPacket, true, "erforce-world-fault", item.ReceivedAt);
                continue;
            }
            var registered = result.Diagnostics.SelectedInput!;
            if (registered.Reason is { } rejection) NoteRejection(rejection);
            foreach (var reset in registered.Resets) NoteReset(reset.Reason);
            if (registered.Resets.Count > 0) lastAppliedGeometry = null;
            if (registered.Registered && item.Packet.Geometry is { } geometry) lastAppliedGeometry = geometry.Clone();
            if (registered.Registered && item.RecordingPacket is null && item.Packet.Geometry is { } unrecordedGeometry
                && result.EmittedEvents.Any(x => x.Kind == TrackerEventKind.GeometryReset))
                recordingSession?.WriteSelectedControlGeometry(unrecordedGeometry, result);
            if (!registered.Registered)
                recordingSession?.WriteUntracked(item.RecordingPacket, true, registered.Reason!, item.ReceivedAt);
            else
                recordingSession?.WriteProcessed(item.RecordingPacket, item.Packet, result, item.ReceivedAt,
                    timeProvider?.GetUtcNow());
        }
        return batch.Packets.Length > 0 || batch.Dropped.Length > 0 || batch.ResetReasons.Length > 0;
    }

    /// <summary>定期通知一回で選択世界を進め、実効値の設定と受信世代に従う送信を別々に確定する。</summary>
    private void PublishSelectedPeriodic()
    {
        var batch = packetBuffer.TakeSelectedBatch();
        RegisterSelectedBatch(batch);
        var pending = pendingRollingDeceleration;
        var lifetime = visionReceiverLifetime;
        var ready = pending.HasValue && (lifetime is not { IsCancellationRequested: false }
            || pending.Value.Restoration?.IsReadyForPeriodic() != false);
        var requested = ready && lifetime.HasValue ? pending?.Value : null;
        var prepared = trackerCoordinator.PrepareSelectedPeriodic(batch.QueryTimestamp, batch.Generation,
            requested, lifetime.GetValueOrDefault(), out var application, pending?.Restoration?.Revoked ?? default);
        if (prepared is null) return;
        if (ready && pending is { } completed && pendingRollingDeceleration == pending)
        {
            pendingRollingDeceleration = null;
            completed.Complete(CompleteRollingDeceleration(application, lifetime is not { IsCancellationRequested: false }));
        }
        var utc = packetBuffer.Clock.GetUtcNow();
        var output = packetBuffer.CommitSelected(batch.Generation,
            current => trackerCoordinator.CommitSelectedPeriodic(prepared, current, utc));
        recordingSession?.WriteSelectedPeriodic(output);
    }
}
