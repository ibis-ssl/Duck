namespace Tracker.Core;

/// <summary>
/// raw vision packet を tracker engine に投入し、snapshot、publisher、observer へ反映する UI 非依存の runtime 調停役。
/// </summary>
public sealed partial class TrackerCoordinator
{
    private readonly object gate = new();
    private readonly ITrackerEngine engine;
    private readonly TrackerPacketGenerator packetGenerator;
    private readonly TrackedSnapshotStore snapshotStore;
    private readonly ITrackerPacketPublisher publisher;
    private readonly IReadOnlyList<ITrackerObserver> observers;
    private TrackerEngineSettings currentSettings;
    private TrackerPublisherOptions currentPublisherOptions;
    private TrackerRuntimeResolvedOptions appliedOptions;
    private TrackerRuntimeResolvedOptions desiredOptions;
    private TrackerRuntimeOverrides? appliedRuntimeOverrides;
    private long appliedRevision;
    private bool appliedSettingsKnown = true;

    /// <summary>適用済みの設定だけを同一時点で複製します。要求中の設定は含みません。</summary>
    /// <returns>適用世代、解決済み設定の複製、適用済み上書きの複製。上書きがないときは3番目が <see langword="null"/> です。</returns>
    /// <exception cref="InvalidOperationException">適用済みの設定を特定できない場合。</exception>
    public (long Revision, TrackerRuntimeResolvedOptions Options, TrackerRuntimeOverrides? Overrides) CaptureAppliedConfiguration()
    {
        lock (gate)
        {
            if (!appliedSettingsKnown)
                throw new InvalidOperationException("適用された設定を特定できないため、録画を確定できません。");
            return CloneAppliedConfiguration();
        }
    }

    /// <summary>最新の表示世代と、その世代に反映できた設定を一緒に返します。</summary>
    /// <param name="waitForUpdate">受付済みの編集で現在の処理完了を待つ場合は真。表示用の読み取りは偽。</param>
    /// <returns>表示世代と実効設定、上書きの複製。設定が確認できないか、待たない読み取りで処理中の場合は <see langword="null"/> です。</returns>
    public (long ProfileGeneration, TrackerRuntimeResolvedOptions Options, TrackerRuntimeOverrides? Overrides)? CapturePublishedProfileConfiguration(
        bool waitForUpdate = false)
    {
        if (waitForUpdate)
            Monitor.Enter(gate);
        else if (!Monitor.TryEnter(gate))
            return null;

        try
        {
            if (!appliedSettingsKnown || guardedSwitchNeedsRecovery ||
                isProcessingUpdate || inFlightRequest is not null || pendingRequest is not null)
                return null;

            var displayed = snapshotStore.GetSnapshot();
            if (!string.Equals(displayed.ActiveProfileName, appliedOptions.EngineSettings.ProfileName, StringComparison.OrdinalIgnoreCase))
                return null;

            var (_, options, overrides) = CloneAppliedConfiguration();
            return (displayed.ProfileGeneration, options, overrides);
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    private (long Revision, TrackerRuntimeResolvedOptions Options, TrackerRuntimeOverrides? Overrides) CloneAppliedConfiguration() =>
        (appliedRevision, TrackerRuntimeOptionsCloner.CloneResolvedOptions(appliedOptions, packetGenerator),
            appliedRuntimeOverrides is null ? null : TrackerRuntimeOptionsCloner.CloneRuntimeOverrides(appliedRuntimeOverrides));

    private TrackerRuntimeOverrides desiredRuntimeOverrides = new();
    private PendingProfileSwitchRequest? pendingRequest;
    private PendingProfileSwitchRequest? inFlightRequest;
    private int nextRequestVersion = 1;
    private bool isProcessingUpdate;
    private bool guardedSwitchNeedsRecovery;

    /// <summary>
    /// tracker engine と配信先を受け取り、初期 publisher 設定を適用する。
    /// </summary>
    public TrackerCoordinator(
        ITrackerEngine engine,
        TrackerPacketGenerator packetGenerator,
        TrackerRuntimeResolvedOptions resolvedOptions,
        TrackedSnapshotStore snapshotStore,
        ITrackerPacketPublisher publisher,
        IEnumerable<ITrackerObserver> observers)
    {
        this.engine = engine;
        this.packetGenerator = packetGenerator;
        currentSettings = TrackerRuntimeOptionsCloner.CloneSettings(resolvedOptions.EngineSettings);
        currentPublisherOptions = TrackerRuntimeOptionsCloner.ClonePublisherOptions(resolvedOptions.PublisherOptions);
        this.snapshotStore = snapshotStore;
        this.publisher = publisher;
        this.observers = observers.ToArray();
        appliedOptions = TrackerRuntimeOptionsCloner.CloneResolvedOptions(resolvedOptions);
        desiredOptions = TrackerRuntimeOptionsCloner.CloneResolvedOptions(appliedOptions);
        desiredRuntimeOverrides = new TrackerRuntimeOverrides();
        publisher.ApplyConfiguration(currentPublisherOptions);
    }

    /// <summary>
    /// 受信 packet と任意の明示的 profile switch 要求を同じ lock 上で処理する。
    /// </summary>
    public TrackerUpdateResult ProcessPacket(
        SSL_WrapperPacket? packet,
        DateTimeOffset receivedAt,
        TrackerProfileSwitchRequest? profileSwitchRequest = null)
    {
        lock (gate)
        {
            return ExecuteUpdates(packet, receivedAt, profileSwitchRequest);
        }
    }

    /// <summary>
    /// UI などから要求された profile switch を pending に積み、処理中でなければ control-only update を即時 drain する。
    /// </summary>
    public void RequestProfileSwitch(
        TrackerRuntimeResolvedOptions targetOptions,
        DateTimeOffset receivedAt,
        TrackerRuntimeOverrides? runtimeOverrides = null)
    {
        _ = RequestProfileSwitchWithResult(targetOptions, receivedAt, runtimeOverrides);
    }

    /// <summary>処理中でなければ設定を直ちに反映し、エンジンの結果を返します。</summary>
    /// <param name="targetOptions">切り替え先の解決済み追跡設定と配信設定。</param>
    /// <param name="receivedAt">要求を受け取った時刻。直ちに更新する場合、出力の受信時刻として使います。</param>
    /// <param name="runtimeOverrides">保持する実行時の上書き。未指定なら空の上書きとして扱います。</param>
    /// <returns>直ちに処理した場合は出力とイベント。待機キューに入れた場合や、同じ設定で更新不要の場合は <see langword="null"/>。</returns>
    public TrackerUpdateResult? RequestProfileSwitchWithResult(
        TrackerRuntimeResolvedOptions targetOptions,
        DateTimeOffset receivedAt,
        TrackerRuntimeOverrides? runtimeOverrides = null)
        => RequestProfileSwitchWithResult(targetOptions, receivedAt, runtimeOverrides, null);

    /// <summary>任意の予約を未処理の要求と一緒に保持し、適用・置換・破棄の際に解放します。</summary>
    /// <param name="targetOptions">切り替え先の解決済み追跡設定と配信設定。</param>
    /// <param name="receivedAt">要求を受け取った時刻。直ちに更新する場合、出力の受信時刻として使います。</param>
    /// <param name="runtimeOverrides">保持する実行時の上書き。<see langword="null"/> なら空の上書きとして扱います。</param>
    /// <param name="permit">反映直前の許可を確認する予約。<see langword="null"/> なら予約なし。指定した予約は追跡側が解放します。</param>
    /// <returns>直ちに処理した場合は出力とイベント。待機キューに入れた場合や、同じ設定で更新不要の場合は <see langword="null"/>。結果の有無だけでは反映の成否を示しません。</returns>
    public TrackerUpdateResult? RequestProfileSwitchWithResult(
        TrackerRuntimeResolvedOptions targetOptions,
        DateTimeOffset receivedAt,
        TrackerRuntimeOverrides? runtimeOverrides,
        ITrackerProfileSwitchPermit? permit)
    {
        lock (gate)
        {
            try
            {
                var normalizedTarget = TrackerRuntimeOptionsCloner.CloneResolvedOptions(targetOptions);
                var normalizedRuntimeOverrides = runtimeOverrides is null
                    ? new TrackerRuntimeOverrides()
                    : TrackerRuntimeOptionsCloner.CloneRuntimeOverrides(runtimeOverrides);
                if (!guardedSwitchNeedsRecovery &&
                    TrackerRuntimeResolvedOptionsComparer.AreResolvedOptionsEquivalent(desiredOptions, normalizedTarget) &&
                    TrackerRuntimeResolvedOptionsComparer.AreRuntimeOverridesEquivalent(desiredRuntimeOverrides, normalizedRuntimeOverrides) &&
                    pendingRequest is null &&
                    inFlightRequest is null)
                {
                    return null;
                }

                pendingRequest?.Permit?.Dispose();
                pendingRequest = new PendingProfileSwitchRequest(
                    nextRequestVersion++,
                    normalizedTarget,
                    normalizedRuntimeOverrides,
                    permit);
                permit = null;

                if (isProcessingUpdate)
                {
                    return null;
                }

                return ExecuteUpdates(packet: null, receivedAt, explicitProfileSwitchRequest: null);
            }
            finally
            {
                // 同値または検証失敗でキューに所有権を渡さなかった予約だけ戻す。
                permit?.Dispose();
            }
        }
    }

    private TrackerUpdateResult ExecuteUpdates(
        SSL_WrapperPacket? packet,
        DateTimeOffset receivedAt,
        TrackerProfileSwitchRequest? explicitProfileSwitchRequest)
    {
        isProcessingUpdate = true;
        try
        {
            var committedFrames = new List<TrackerFrame>();
            var emittedEvents = new List<TrackerEvent>();
            var latePacketDropCount = 0;
            var firstIteration = true;

            do
            {
                var updatePacket = firstIteration ? packet : null;
                var switchRequest = explicitProfileSwitchRequest ?? PromotePendingRequest();
                var result = engine.Update(updatePacket, currentSettings, switchRequest);
                DispatchResult(result, receivedAt);

                committedFrames.AddRange(result.CommittedFrames);
                emittedEvents.AddRange(result.EmittedEvents);
                latePacketDropCount += result.Diagnostics.LatePacketDropCount;
                firstIteration = false;
                explicitProfileSwitchRequest = null;
            }
            while (pendingRequest is not null);

            return new TrackerUpdateResult
            {
                CommittedFrames = committedFrames,
                EmittedEvents = emittedEvents,
                Diagnostics = new TrackerEngineDiagnostics
                {
                    LatePacketDropCount = latePacketDropCount,
                },
            };
        }
        catch
        {
            if (inFlightRequest?.Permit is { } activePermit)
            {
                inFlightRequest = null;
                RecordGuardedSwitchResult(activePermit, completed: false);
                activePermit.Dispose();
            }
            if (pendingRequest?.Permit is { } pendingPermit)
            {
                pendingRequest = null;
                pendingPermit.Dispose();
            }
            throw;
        }
        finally
        {
            isProcessingUpdate = false;
        }
    }
}
