using Microsoft.Extensions.Options;
using Tracker.Core;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// 画面と API からの設定切り替えを同じ入口で受け付け、先行する別経路の要求を守ります。
/// </summary>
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
    public bool RequestProfileSwitch(
        string profileName,
        DateTimeOffset? requestedAt = null,
        TrackerRuntimeOverrides? runtimeOverrides = null)
        => TrySwitch(profileName, null, requestedAt, runtimeOverrides);

    /// <summary>描画時点の設定がまだ有効な場合だけ画面の選択を受け付けます。</summary>
    internal bool RequestScreenProfileSwitch(string profileName, long displayedGeneration)
        => TrySwitch(profileName, displayedGeneration, null, null);

    internal bool CanEditBallOutputThreshold => options.Value.Enabled;

    internal TrackerBallOutputThresholdEdit? ReadBallOutputThreshold()
    {
        if (!CanEditBallOutputThreshold)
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
        return new(settings.ProfileName, applied.ProfileGeneration, BallOutputThreshold(settings));
    }

    internal bool RequestScreenBallOutputThreshold(TrackerBallOutputThresholdEdit edit)
        => TrySwitch(edit.ProfileName, edit.ProfileGeneration, null, null, edit.Value);

    private bool TrySwitch(
        string profileName,
        long? displayedGeneration,
        DateTimeOffset? requestedAt,
        TrackerRuntimeOverrides? runtimeOverrides,
        double? ballOutputThreshold = null)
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
            if (ballOutputThreshold is double value)
            {
                if (!configuration.Enabled || !double.IsFinite(value) || value is < 0 or > 1 ||
                    coordinator.CapturePublishedProfileConfiguration(waitForUpdate: true) is not { } applied ||
                    applied.ProfileGeneration != displayedGeneration ||
                    !string.Equals(applied.Options.EngineSettings.ProfileName, profileName, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (BallOutputThreshold(applied.Options.EngineSettings) == value)
                    return true;

                runtimeOverrides = WithBallOutputThreshold(applied.Overrides ?? configuration.RuntimeOverrides, value);
            }

            var resolved = TrackerConfigurationResolver.Resolve(configuration, profileName, runtimeOverrides);
            var transferred = permit;
            permit = null;
            var result = coordinator.RequestProfileSwitchWithResult(resolved, requestedAt ?? DateTimeOffset.UtcNow, runtimeOverrides ?? configuration.RuntimeOverrides, transferred);
            return ballOutputThreshold is null ||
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

    private static double BallOutputThreshold(TrackerEngineSettings settings)
        => TrackerEngine.GetEffectiveThresholds(settings).BallOutputVisibilityThreshold;

    private static TrackerRuntimeOverrides WithBallOutputThreshold(TrackerRuntimeOverrides current, double value)
        => new()
        {
            Publish = current.Publish,
            RobotTracker = current.RobotTracker,
            KickDetector = current.KickDetector,
            BallTracker = new()
            {
                ProcessNoise = current.BallTracker.ProcessNoise,
                MeasurementNoise = current.BallTracker.MeasurementNoise,
                VisibilityHalfLifeSeconds = current.BallTracker.VisibilityHalfLifeSeconds,
                OutputVisibilityThreshold = value,
                Gate = current.BallTracker.Gate,
                OutlierLimitMm = current.BallTracker.OutlierLimitMm,
                TrackLifetimeNs = current.BallTracker.TrackLifetimeNs,
            },
        };
}

internal sealed record TrackerBallOutputThresholdEdit(string ProfileName, long ProfileGeneration, double Value);
