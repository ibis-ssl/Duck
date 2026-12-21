using Microsoft.Extensions.Options;
using Tracker.Core;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// 画面と API からの設定切り替えを同じ入口で受け付け、先行する別経路の要求を守ります。
/// </summary>
/// <param name="options">利用できるプロファイルと既定の上書きを取得する先。</param>
/// <param name="coordinator">設定変更を要求し、適用済みの設定を取得する先。</param>
/// <param name="snapshots">画面に表示したプロファイルの世代を照合する先。</param>
/// <param name="capture">録画状態と競合しない設定変更の予約を取得する先。</param>
public sealed class TrackerProfileRequestService(
    IOptions<TrackerOptions> options,
    TrackerCoordinator coordinator,
    TrackedSnapshotStore snapshots,
    ITrackerProfileSwitchAdmission capture)
{
    private readonly Lock admission = new();
    private int activeApiRequests;
    private bool screenRequestActive;

    /// <summary>
    /// API からの設定切り替えを要求します。録画中や画面の切り替え中は待たずに偽を返します。
    /// </summary>
    /// <param name="profileName">切り替えるプロファイル名。</param>
    /// <param name="requestedAt">要求を受け付けた時刻。未指定なら現在のUTC時刻。</param>
    /// <param name="runtimeOverrides">適用する上書き。未指定なら構成の既定値を使用します。</param>
    /// <returns>要求を受け付けた場合は <see langword="true"/>。録画などと競合して拒否した場合は <see langword="false"/>。受け付けは反映完了を保証しません。</returns>
    /// <exception cref="InvalidOperationException">追跡方式の設定が無効か、指定したプロファイルが存在しない場合。</exception>
    public bool RequestProfileSwitch(
        string profileName,
        DateTimeOffset? requestedAt = null,
        TrackerRuntimeOverrides? runtimeOverrides = null)
        => TrySwitch(profileName, null, requestedAt, runtimeOverrides);

    /// <summary>描画時点の設定がまだ有効な場合だけ画面の選択を受け付けます。</summary>
    internal bool RequestScreenProfileSwitch(string profileName, long displayedGeneration)
        => TrySwitch(profileName, displayedGeneration, null, null);

    internal bool CanEditBallVisibility => options.Value.Enabled;

    internal BallVisibilitySettings? ReadBallVisibility()
    {
        if (!CanEditBallVisibility)
            return null;

        // 先着要求がまだ反映中なら、その完了を表示更新で待たない。
        lock (admission)
        {
            if (activeApiRequests != 0 || screenRequestActive)
                return null;
        }

        if (coordinator.CapturePublishedProfileConfiguration() is not { } applied)
            return null;

        var settings = applied.Options.EngineSettings;
        var effective = TrackerEngine.GetEffectiveThresholds(settings);
        return new(settings.ProfileName, applied.ProfileGeneration, effective.BallOutputVisibilityThreshold,
            effective.BallVisibilityHalfLifeSeconds, effective.BallProcessNoise, effective.KalmanProcessNoiseScale,
            effective.BallMeasurementNoise, effective.MeasurementNoiseVarianceScale);
    }

    internal bool RequestScreenBallVisibility(BallVisibilitySettings displayed, BallVisibilityChange change)
        => TrySwitch(displayed.ProfileName, displayed.ProfileGeneration, null, null, change);

    private bool TrySwitch(
        string profileName,
        long? displayedGeneration,
        DateTimeOffset? requestedAt,
        TrackerRuntimeOverrides? runtimeOverrides,
        BallVisibilityChange? ballVisibility = null)
    {
        // 受付だけを直列化する。追跡処理のロックを待たせると、競合した後着も順に適用されてしまう。
        ITrackerProfileSwitchPermit? permit;
        lock (admission)
        {
            if (screenRequestActive)
                return false;

            if (displayedGeneration is long generation &&
                (activeApiRequests != 0 || snapshots.GetSnapshot().ProfileGeneration != generation))
                return false;

            permit = capture.TryReserveProfileChange();
            if (permit is null) return false;

            if (displayedGeneration.HasValue)
            {
                screenRequestActive = true;
            }
            else
            {
                // API 同士の順序付けは従来どおり Coordinator に任せる。
                activeApiRequests++;
            }
        }

        try
        {
            var configuration = options.Value;
            if (ballVisibility is { } change)
            {
                if (!configuration.Enabled || !change.IsValid ||
                    coordinator.CapturePublishedProfileConfiguration(waitForUpdate: true) is not { } applied ||
                    applied.ProfileGeneration != displayedGeneration ||
                    !string.Equals(applied.Options.EngineSettings.ProfileName, profileName, StringComparison.OrdinalIgnoreCase))
                    return false;

                var old = TrackerEngine.GetEffectiveThresholds(applied.Options.EngineSettings);
                var previous = applied.Overrides ?? configuration.RuntimeOverrides;
                runtimeOverrides = WithBallVisibility(previous, change);
                var candidate = TrackerConfigurationResolver.Resolve(configuration, profileName, runtimeOverrides);
                var effective = TrackerEngine.GetEffectiveThresholds(candidate.EngineSettings);
                if (!new BallVisibilityChange(effective.BallOutputVisibilityThreshold, effective.BallVisibilityHalfLifeSeconds).IsValid ||
                    (change.ProcessNoise.HasValue && !BallVisibilityChange.CanPredict(effective.BallProcessNoise, effective.KalmanProcessNoiseScale)) ||
                    (change.MeasurementNoise.HasValue && !BallVisibilityChange.CanObserve(effective.BallMeasurementNoise, effective.MeasurementNoiseVarianceScale)))
                    return false;
                var processNoiseChanged = change.ProcessNoise.HasValue && old.BallProcessNoise != effective.BallProcessNoise;
                var measurementNoiseChanged = change.MeasurementNoise.HasValue && old.BallMeasurementNoise != effective.BallMeasurementNoise;
                if (old.BallOutputVisibilityThreshold == effective.BallOutputVisibilityThreshold &&
                    old.BallVisibilityHalfLifeSeconds == effective.BallVisibilityHalfLifeSeconds &&
                    !processNoiseChanged && !measurementNoiseChanged)
                    return true;

                // 同値の項目を設定由来から一時上書きに変えない。半減期の下限は追跡本体の実効値を使う。
                runtimeOverrides = WithBallVisibility(previous, new(
                    old.BallOutputVisibilityThreshold == effective.BallOutputVisibilityThreshold ? null : effective.BallOutputVisibilityThreshold,
                    old.BallVisibilityHalfLifeSeconds == effective.BallVisibilityHalfLifeSeconds ? null : effective.BallVisibilityHalfLifeSeconds,
                    processNoiseChanged ? effective.BallProcessNoise : null,
                    measurementNoiseChanged ? effective.BallMeasurementNoise : null));
            }

            var resolved = TrackerConfigurationResolver.Resolve(configuration, profileName, runtimeOverrides);
            var transferred = permit;
            permit = null;
            var result = coordinator.RequestProfileSwitchWithResult(resolved, requestedAt ?? DateTimeOffset.UtcNow, runtimeOverrides ?? configuration.RuntimeOverrides, transferred);
            return ballVisibility is null ||
                result?.EmittedEvents.Any(e => e.Kind == TrackerEventKind.ProfileSwitched) == true;
        }
        finally
        {
            permit?.Dispose();
            lock (admission)
            {
                if (displayedGeneration.HasValue)
                    screenRequestActive = false;
                else
                    activeApiRequests--;
            }
        }
    }

    private static TrackerRuntimeOverrides WithBallVisibility(TrackerRuntimeOverrides current, BallVisibilityChange change)
        => new()
        {
            Publish = current.Publish,
            RobotTracker = current.RobotTracker,
            KickDetector = current.KickDetector,
            BallTracker = new()
            {
                ProcessNoise = change.ProcessNoise ?? current.BallTracker.ProcessNoise,
                MeasurementNoise = change.MeasurementNoise ?? current.BallTracker.MeasurementNoise,
                VisibilityHalfLifeSeconds = change.HalfLifeSeconds ?? current.BallTracker.VisibilityHalfLifeSeconds,
                OutputVisibilityThreshold = change.OutputFloor ?? current.BallTracker.OutputVisibilityThreshold,
                Gate = current.BallTracker.Gate,
                OutlierLimitMm = current.BallTracker.OutlierLimitMm,
                TrackLifetimeNs = current.BallTracker.TrackLifetimeNs,
            },
        };
}

internal sealed record BallVisibilitySettings(string ProfileName, long ProfileGeneration, double OutputFloor, double HalfLifeSeconds,
    double ProcessNoise, double ProcessNoiseScale, double MeasurementNoise, double MeasurementVarianceScale);

// null はこの項目を変更しない。0 は出力下限として有効なので区別する。
internal readonly record struct BallVisibilityChange(double? OutputFloor = null, double? HalfLifeSeconds = null, double? ProcessNoise = null,
    double? MeasurementNoise = null)
{
    internal bool IsValid =>
        (OutputFloor is not { } floor || double.IsFinite(floor) && floor is >= 0 and <= 1) &&
        (HalfLifeSeconds is not { } seconds || double.IsFinite(seconds) && seconds > 0) &&
        (ProcessNoise is not { } noise || double.IsFinite(noise) && noise > 0) &&
        (MeasurementNoise is not { } measurement || double.IsFinite(measurement) && measurement > 0);

    internal static bool CanObserve(double effectiveNoise, double scale)
    {
        // 本体が用いる信頼度の下限で検査する。補正とカメラ間の合成では、2つの位置分散を足す。
        var worstNoise = effectiveNoise / 0.001d;
        var variance = worstNoise * worstNoise * scale;
        return double.IsFinite(variance + variance);
    }

    internal static bool CanPredict(double effectiveNoise, double scale)
    {
        // ノイズが速度分散に加わるのは時刻が進んだときだけ（最小1ns）。
        // 全期間の加算回数と時間差から位置分散への寄与を覆い、後続計算の桁あふれを防ぐ。
        const double maxSteps = long.MaxValue;
        const double maxSeconds = maxSteps / 1_000_000_000d;
        var variance = effectiveNoise * scale;
        return double.IsFinite(variance * (maxSteps + 1) * maxSeconds * maxSeconds);
    }
}
