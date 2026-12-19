using System.Globalization;
using Microsoft.Extensions.Configuration;
using Tracker.Core;

namespace Tracker.RuntimeHost;

/// <summary>
/// RuntimeHost の tracker appsettings schema から Core runtime 設定を解決する。
/// </summary>
public static class RuntimeTrackerConfigurationResolver
{
    internal const string ObservationRegionKey = RuntimeTrackerOptions.SectionName + ":ObservationRegion";

    /// <summary>
    /// RuntimeHost tracker options を `TrackerCoordinator` が使う resolved options に変換する。
    /// </summary>
    /// <param name="options">RuntimeHost の tracker 設定。</param>
    /// <returns>coordinator に適用する解決済み runtime 設定。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> が <see langword="null"/> の場合。</exception>
    /// <exception cref="InvalidOperationException">プロファイルまたはロボット追跡方式が不正な場合。</exception>
    public static TrackerRuntimeResolvedOptions Resolve(RuntimeTrackerOptions options) => Resolve(options, null);

    internal static TrackerRuntimeResolvedOptions Resolve(RuntimeTrackerOptions options, TrackerObservationRegion? region)
    {
        ArgumentNullException.ThrowIfNull(options);

        var profileName = string.IsNullOrWhiteSpace(options.ActiveProfileName)
            ? "default"
            : options.ActiveProfileName;
        var profile = ResolveProfile(options, profileName);

        return new TrackerRuntimeResolvedOptions
        {
            Enabled = options.Enabled,
            EngineSettings = new TrackerEngineSettings
            {
                ProfileName = profileName,
                ObservationRegion = region,
                ErForceNearbyIdRejection = options.ErForceNearbyIdRejection,
                RobotTrackingMode = options.RobotTrackingMode switch
                {
                    nameof(RobotTrackingMode.ErForce) => RobotTrackingMode.ErForce,
                    _ => throw new InvalidOperationException("Tracker:RobotTrackingMode には ErForce を指定してください。"),
                },
                PublishOnCameraArrival = profile.Engine.PublishOnCameraArrival,
                ReorderWindowNs = profile.Engine.ReorderWindowNs,
                MergeWindowNs = profile.Engine.MergeWindowNs,
                GeometryResetFieldLengthThresholdMm = profile.Engine.GeometryResetFieldLengthThresholdMm,
                GeometryResetFieldWidthThresholdMm = profile.Engine.GeometryResetFieldWidthThresholdMm,
                KalmanInitialVelocityVariance = profile.Engine.KalmanInitialVelocityVariance,
                KalmanProcessNoiseScale = profile.Engine.KalmanProcessNoiseScale,
                MeasurementNoiseVarianceScale = profile.Engine.MeasurementNoiseVarianceScale,
                RobotTracker = profile.RobotTracker,
                BallTracker = profile.BallTracker,
                KickDetector = profile.KickDetector,
            },
            PublisherOptions = new TrackerPublisherOptions
            {
                PublishUdp = options.PublishUdp,
                MulticastAddress = profile.Publish.MulticastAddress,
                Port = profile.Publish.Port,
                InterfaceName = profile.Publish.InterfaceName,
                SourceName = options.SourceName,
                Uuid = options.Uuid,
            },
        };
    }

    // 再読込対象の RuntimeTrackerOptions とは分け、起動時の矩形だけを全プロファイルで使う。
    internal static TrackerObservationRegion? ReadStartupRegion(IConfiguration configuration)
    {
        const string key = ObservationRegionKey;
        var section = configuration.GetSection(key);
        if (section.Value is not null)
        {
            throw new InvalidDataException($"{key} には矩形を指定してください。");
        }

        var bounds = section.GetChildren().ToDictionary(field => field.Key, StringComparer.OrdinalIgnoreCase);
        if (bounds.Count == 0)
        {
            return null;
        }
        if (bounds.Count != 4 || bounds.Values.Any(field => field.GetChildren().Any()))
        {
            throw new InvalidDataException($"{key} には X、Y の上下限を指定してください。");
        }
        double Read(string name) =>
            bounds.TryGetValue(name, out var field)
                && double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value : throw new InvalidDataException($"{key}:{name} には数値を指定してください。");

        return new TrackerObservationRegion(Read("MinXMm"), Read("MaxXMm"), Read("MinYMm"), Read("MaxYMm"));
    }

    private static RuntimeTrackerProfileOptions ResolveProfile(
        RuntimeTrackerOptions options,
        string profileName)
    {
        if (options.Profiles.TryGetValue(profileName, out var profile))
        {
            return profile;
        }

        throw new InvalidOperationException(
            $"Tracker active profile '{profileName}' was not found in Tracker:Profiles.");
    }
}
