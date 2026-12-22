namespace Tracker.Core;

/// <summary>
/// TrackerCoordinator が保持する mutable option を外部参照から切り離す clone helper。
/// </summary>
internal static class TrackerRuntimeOptionsCloner
{
    /// <summary>
    /// 解決済み tracker runtime options を coordinator 内部保持用に複製する。
    /// </summary>
    /// <param name="options">複製元の解決済み設定。</param>
    /// <param name="generator">配信実績を表す場合のパケット生成元。省略時は指定された設定をそのまま複製します。</param>
    /// <returns>値を複製した解決済み設定。</returns>
    public static TrackerRuntimeResolvedOptions CloneResolvedOptions(TrackerRuntimeResolvedOptions options, TrackerPacketGenerator? generator = null)
    {
        return new TrackerRuntimeResolvedOptions
        {
            Enabled = options.Enabled,
            EngineSettings = CloneSettings(options.EngineSettings),
            PublisherOptions = ClonePublisherOptions(options.PublisherOptions, generator),
        };
    }

    /// <summary>
    /// engine settings を profile switch 適用時に独立した値として複製する。
    /// </summary>
    /// <param name="settings">複製元の engine 設定。</param>
    /// <returns>値を複製した engine 設定。</returns>
    public static TrackerEngineSettings CloneSettings(TrackerEngineSettings settings) =>
        CloneSettings(settings, settings.ObservationRegion);

    internal static TrackerEngineSettings CloneSettings(TrackerEngineSettings settings, TrackerObservationRegion? region)
    {
        return new TrackerEngineSettings
        {
            ProfileName = settings.ProfileName,
            RobotTrackingMode = settings.RobotTrackingMode,
            ErForceNearbyIdRejection = settings.ErForceNearbyIdRejection,
            ObservationRegion = region,
            PublishOnCameraArrival = settings.PublishOnCameraArrival,
            ReorderWindowNs = settings.ReorderWindowNs,
            MergeWindowNs = settings.MergeWindowNs,
            GeometryResetFieldLengthThresholdMm = settings.GeometryResetFieldLengthThresholdMm,
            GeometryResetFieldWidthThresholdMm = settings.GeometryResetFieldWidthThresholdMm,
            KalmanInitialVelocityVariance = settings.KalmanInitialVelocityVariance,
            KalmanProcessNoiseScale = settings.KalmanProcessNoiseScale,
            MeasurementNoiseVarianceScale = settings.MeasurementNoiseVarianceScale,
            RobotTracker = CloneRobotTracker(settings.RobotTracker),
            BallTracker = CloneBallTracker(settings.BallTracker),
            KickDetector = CloneKickDetector(settings.KickDetector),
        };
    }

    /// <summary>
    /// publisher options を publisher 適用時の独立した値として複製する。
    /// </summary>
    /// <param name="options">複製元の publisher 設定。</param>
    /// <param name="generator">実際のパケットに書き込む名前と識別子の取得先。省略時は配信設定の値を使用します。</param>
    /// <returns>値を複製した publisher 設定。</returns>
    public static TrackerPublisherOptions ClonePublisherOptions(TrackerPublisherOptions options, TrackerPacketGenerator? generator = null)
    {
        return new TrackerPublisherOptions
        {
            PublishUdp = options.PublishUdp,
            MulticastAddress = options.MulticastAddress,
            Port = options.Port,
            InterfaceName = options.InterfaceName,
            SourceName = generator?.SourceName ?? options.SourceName,
            Uuid = generator?.Uuid ?? options.Uuid,
        };
    }

    /// <summary>
    /// runtime overrides を pending / in-flight request 用に複製する。
    /// </summary>
    /// <param name="overrides">複製元の runtime override。</param>
    /// <returns>値を複製した runtime override。</returns>
    public static TrackerRuntimeOverrides CloneRuntimeOverrides(TrackerRuntimeOverrides overrides)
    {
        return new TrackerRuntimeOverrides
        {
            Publish = new TrackerPublishOverrides
            {
                MulticastAddress = overrides.Publish.MulticastAddress,
                Port = overrides.Publish.Port,
                SourceName = overrides.Publish.SourceName,
                Uuid = overrides.Publish.Uuid,
            },
            RobotTracker = CloneRobotTracker(overrides.RobotTracker),
            BallTracker = CloneBallTracker(overrides.BallTracker),
            KickDetector = CloneKickDetector(overrides.KickDetector),
        };
    }

    private static TrackerRobotTrackerOverrides CloneRobotTracker(TrackerRobotTrackerOverrides tracker)
    {
        return new TrackerRobotTrackerOverrides
        {
            ProcessNoise = tracker.ProcessNoise,
            MeasurementNoise = tracker.MeasurementNoise,
            VisibilityHalfLifeSeconds = tracker.VisibilityHalfLifeSeconds,
            OutputVisibilityThreshold = tracker.OutputVisibilityThreshold,
            Gate = tracker.Gate,
            OutlierLimitMm = tracker.OutlierLimitMm,
            IdentitySwitchDistanceMm = tracker.IdentitySwitchDistanceMm,
            OrientationMeasurementNoiseRad = tracker.OrientationMeasurementNoiseRad,
            OrientationProcessNoise = tracker.OrientationProcessNoise,
            InitialAngularVelocityVariance = tracker.InitialAngularVelocityVariance,
            AngularVelocityLimitRadPerS = tracker.AngularVelocityLimitRadPerS,
        };
    }

    private static TrackerBallTrackerOverrides CloneBallTracker(TrackerBallTrackerOverrides tracker)
    {
        return new TrackerBallTrackerOverrides
        {
            ProcessNoise = tracker.ProcessNoise,
            MeasurementNoise = tracker.MeasurementNoise,
            VisibilityHalfLifeSeconds = tracker.VisibilityHalfLifeSeconds,
            OutputVisibilityThreshold = tracker.OutputVisibilityThreshold,
            Gate = tracker.Gate,
            OutlierLimitMm = tracker.OutlierLimitMm,
            TrackLifetimeNs = tracker.TrackLifetimeNs,
        };
    }

    private static TrackerKickDetectorOverrides CloneKickDetector(TrackerKickDetectorOverrides detector)
    {
        return new TrackerKickDetectorOverrides
        {
            KickSpeedThresholdMmPerS = detector.KickSpeedThresholdMmPerS,
            ChipHeightThresholdMm = detector.ChipHeightThresholdMm,
            ContactMarginMm = detector.ContactMarginMm,
        };
    }
}
