namespace Tracker.Core;

/// <summary>
/// raw vision packet を tracker engine に投入し、snapshot、publisher、observer へ反映する UI 非依存の runtime 調停役。
/// </summary>
public sealed partial class TrackerCoordinator
{
    private readonly object gate = new();
    private readonly bool periodicPublication;
    private readonly TimeProvider clock;
    private readonly long clockOrigin;
    private long? elapsedMinusVisionNs;
    private const long ClockChangeThresholdNs = 100_000_000;
    private const long ClockConfirmationNs = 250_000_000;
    private long? pendingClockOffsetNs;
    private long pendingClockSinceNs;
    private long pendingClockLatestNs;
    private int pendingClockSamples;
    private long? lastQueryNs;
    private uint periodicFrameNumber;
    private readonly ITrackerEngine engine;
    private readonly TrackerPacketGenerator packetGenerator;
    private readonly TrackedSnapshotStore snapshotStore;
    private readonly ITrackerPacketPublisher publisher;
    private readonly IReadOnlyList<ITrackerObserver> observers;
    private TrackerEngineSettings currentSettings;
    private TrackerPublisherOptions currentPublisherOptions;
    private TrackerRuntimeResolvedOptions appliedOptions;
    private TrackerRuntimeResolvedOptions desiredOptions;
    private TrackerRuntimeOverrides desiredRuntimeOverrides = new();
    private PendingProfileSwitchRequest? pendingRequest;
    private PendingProfileSwitchRequest? inFlightRequest;
    private int nextRequestVersion = 1;
    private bool isProcessingUpdate;

    /// <summary>
    /// tracker engine と配信先を受け取り、初期 publisher 設定を適用する。
    /// </summary>
    public TrackerCoordinator(
        ITrackerEngine engine,
        TrackerPacketGenerator packetGenerator,
        TrackerRuntimeResolvedOptions resolvedOptions,
        TrackedSnapshotStore snapshotStore,
        ITrackerPacketPublisher publisher,
        IEnumerable<ITrackerObserver> observers,
        bool periodicPublication = false,
        TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        clockOrigin = this.clock.GetTimestamp();
        this.periodicPublication = periodicPublication;
        this.engine = engine;
        if (periodicPublication && engine is not TrackerEngine)
            throw new ArgumentException("周期配信には現在時刻の照会に対応した TrackerEngine が必要です。", nameof(engine));
        this.packetGenerator = packetGenerator;
        currentSettings = TrackerRuntimeOptionsCloner.CloneSettings(resolvedOptions.EngineSettings);
        currentPublisherOptions = TrackerRuntimeOptionsCloner.ClonePublisherOptions(resolvedOptions.PublisherOptions);
        this.snapshotStore = snapshotStore;
        this.publisher = publisher;
        this.observers = observers.ToArray();
        appliedOptions = TrackerRuntimeOptionsCloner.CloneResolvedOptions(resolvedOptions);
        desiredOptions = TrackerRuntimeOptionsCloner.CloneResolvedOptions(appliedOptions);
        desiredRuntimeOverrides = new TrackerRuntimeOverrides();
        if (resolvedOptions.SelectedWorld is { } model)
        {
            if (!periodicPublication || engine is not TrackerEngine selectedTracker)
                throw new ArgumentException("ER-Force世界は定期周期のTrackerEngineを必要とします。", nameof(resolvedOptions));
            selectedTracker.EnableSelectedWorld(model);
        }
        publisher.ApplyConfiguration(currentPublisherOptions);
    }

    /// <summary>
    /// 受信 packet と任意の明示的 profile switch 要求を同じ lock 上で処理する。
    /// </summary>
    /// <param name="packet">追跡に使う Vision パケット。</param>
    /// <param name="receivedAt">記録と診断に残す受信 UTC。</param>
    /// <param name="profileSwitchRequest">同じ更新で反映するプロファイル変更。</param>
    /// <param name="monotonicReceivedTimestamp">同じ TimeProvider を使って受信時に採取した単調時刻。省略時は処理開始時刻。</param>
    /// <returns>観測で確定したフレームと通知。</returns>
    public TrackerUpdateResult ProcessPacket(
        SSL_WrapperPacket? packet,
        DateTimeOffset receivedAt,
        TrackerProfileSwitchRequest? profileSwitchRequest = null,
        long? monotonicReceivedTimestamp = null)
    {
        lock (gate)
        {
            if (UsesSelectedWorld)
            {
                if (profileSwitchRequest is not null) throw new InvalidOperationException("選択世界の設定変更には再起動が必要です。");
                return ProcessSelectedPacket(packet, receivedAt, monotonicReceivedTimestamp ?? clock.GetTimestamp());
            }
            return ExecuteUpdates(packet, receivedAt, profileSwitchRequest, monotonicReceivedTimestamp);
        }
    }

    private long ElapsedNs(long timestamp) => checked(clock.GetElapsedTime(clockOrigin, timestamp).Ticks * 100);

    /// <summary>起動時選択の追跡世界を定期周期で一回確定して配信する。</summary>
    public void PublishPeriodic()
    {
        lock (gate)
        {
            if (!periodicPublication || engine is not TrackerEngine tracker) return;
            if (UsesSelectedWorld)
            {
                if (PrepareSelectedPeriodic(clock.GetTimestamp(), 0) is { } prepared)
                    CommitSelectedPeriodic(prepared, true, clock.GetUtcNow());
                return;
            }
            var elapsed = ElapsedNs(clock.GetTimestamp());
            tracker.AdvancePeriodicRobots(elapsed, currentSettings);
            if (elapsedMinusVisionNs is not long offset || snapshotStore.GetSnapshot().LatestFrame is not { } observation) return;
            var query = checked(elapsed - offset);
            if (query < observation.DataTimestampNs || query <= lastQueryNs) return;
            var frame = tracker.ProjectFrame(observation, query, elapsed, ++periodicFrameNumber, currentSettings);
            lastQueryNs = query;
            PublishFrame(frame);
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

    /// <summary>通常世界の待機時にプロファイル切替を適用し実際の結果を返す。追跡世界の変更は再起動が必要。</summary>
    /// <param name="targetOptions">切替先の実効設定。</param>
    /// <param name="receivedAt">制御の受信時刻。</param>
    /// <param name="runtimeOverrides">実行時の上書き設定。未指定なら既定。</param>
    /// <returns>適用結果。未適用ならnull。</returns>
    public TrackerUpdateResult? RequestProfileSwitchWithResult(
        TrackerRuntimeResolvedOptions targetOptions,
        DateTimeOffset receivedAt,
        TrackerRuntimeOverrides? runtimeOverrides = null)
    {
        lock (gate)
        {
            if (UsesSelectedWorld || targetOptions.SelectedWorld is not null)
                throw new InvalidOperationException("追跡世界の設定変更には再起動が必要です。");
            var normalizedTarget = TrackerRuntimeOptionsCloner.CloneResolvedOptions(targetOptions);
            var normalizedRuntimeOverrides = runtimeOverrides is null
                ? new TrackerRuntimeOverrides()
                : TrackerRuntimeOptionsCloner.CloneRuntimeOverrides(runtimeOverrides);
            if (TrackerRuntimeResolvedOptionsComparer.AreResolvedOptionsEquivalent(desiredOptions, normalizedTarget) &&
                TrackerRuntimeResolvedOptionsComparer.AreRuntimeOverridesEquivalent(desiredRuntimeOverrides, normalizedRuntimeOverrides) &&
                pendingRequest is null &&
                inFlightRequest is null)
            {
                return null;
            }

            desiredOptions = normalizedTarget;
            desiredRuntimeOverrides = normalizedRuntimeOverrides;
            pendingRequest = new PendingProfileSwitchRequest(
                nextRequestVersion++,
                normalizedTarget,
                normalizedRuntimeOverrides);

            if (isProcessingUpdate)
            {
                return null;
            }

            return ExecuteUpdates(packet: null, receivedAt, explicitProfileSwitchRequest: null);
        }
    }

    private void ObserveVisionClock(SSL_DetectionFrame detection, long receptionNs, bool committed)
    {
        var sent = detection.TSent >= detection.TCapture && detection.TSent > 0 && double.IsFinite(detection.TSent)
            ? detection.TSent : detection.TCapture;
        if (!double.IsFinite(sent) || sent <= 0 || sent >= long.MaxValue / 1e9) return;
        var offset = receptionNs - (long)Math.Round(sent * 1e9, MidpointRounding.AwayFromZero);
        if (elapsedMinusVisionNs is not long current || offset - current < ClockChangeThresholdNs)
        {
            if (committed) elapsedMinusVisionNs = Math.Min(elapsedMinusVisionNs ?? offset, offset);
            pendingClockOffsetNs = null;
            return;
        }

        // 送信時計が戻った期間は Core が後着と判定する。時計差だけを独立に観測する。
        // 一枚の遅着や別カメラの正常な時計によって旧対応を捨てない。
        if (pendingClockOffsetNs is not long candidate ||
            Math.Abs(offset - candidate) >= ClockChangeThresholdNs ||
            receptionNs - pendingClockLatestNs > ClockConfirmationNs)
        {
            pendingClockOffsetNs = offset;
            pendingClockSinceNs = receptionNs;
            pendingClockLatestNs = receptionNs;
            pendingClockSamples = 1;
            return;
        }

        pendingClockOffsetNs = Math.Min(candidate, offset);
        pendingClockLatestNs = receptionNs;
        pendingClockSamples++;
        if (pendingClockSamples >= 3 && receptionNs - pendingClockSinceNs >= ClockConfirmationNs)
        {
            elapsedMinusVisionNs = pendingClockOffsetNs;
            pendingClockOffsetNs = null;
        }
    }

    private TrackerUpdateResult ExecuteUpdates(
        SSL_WrapperPacket? packet,
        DateTimeOffset receivedAt,
        TrackerProfileSwitchRequest? explicitProfileSwitchRequest,
        long? monotonicReceivedTimestamp = null)
    {
        var reception = periodicPublication ? monotonicReceivedTimestamp ?? clock.GetTimestamp() : 0;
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
                if (periodicPublication && updatePacket?.Detection is { } detection)
                {
                    var elapsed = ElapsedNs(reception);
                    ObserveVisionClock(detection, elapsed, result.CommittedFrames.Count > 0);
                    ((TrackerEngine)engine).ObservePeriodicRobots(updatePacket, elapsed,
                        switchRequest?.ResolvedBaseSettings ?? currentSettings);
                }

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
        finally
        {
            isProcessingUpdate = false;
        }
    }
}
