using Tracker.Core;

namespace Tracker.CaptureReplay;

/// <summary>
/// Tracker.DebugHost appsettings.json と capture metadata の両方を受ける replay settings root。
/// </summary>
internal sealed class ReplaySettingsFile
{
    /// <summary>
    /// appsettings.json の Tracker section を表す。
    /// </summary>
    public ReplaySettingsFile? Tracker { get; set; }

    /// <summary>
    /// capture metadata の TrackerOptions section を表す。
    /// </summary>
    public ReplaySettingsFile? TrackerOptions { get; set; }

    /// <summary>
    /// capture metadata に保存済みの解決済み tracker options を表す。
    /// </summary>
    public ReplayResolvedOptions? ResolvedTrackerOptions { get; set; }

    /// <summary>
    /// runtime profile switch で適用された override 値を表す。
    /// </summary>
    public TrackerRuntimeOverrides? RuntimeOverrides { get; set; }

    /// <summary>設定ファイルのロボット追跡方式。省略時は現行の ErForce を使う。</summary>
    public RobotTrackingMode? RobotTrackingMode { get; set; }
    /// <summary>追跡に使う観測矩形。省略時は全領域。</summary>
    public ReplayObservationRegion? ObservationRegion { get; set; }

    /// <summary>同じカメラで前回までに出力した別番号の近くにある検出を ER-Force 式で除く。省略時は除かない。</summary>
    public bool ErForceNearbyIdRejection { get; init; }

    /// <summary>
    /// profile 名から profile 設定への対応を表す。
    /// </summary>
    public Dictionary<string, TrackerProfileOptions>? Profiles { get; set; }
}

/// <summary>
/// Capture metadata 内の解決済み tracker settings を表す。
/// </summary>
internal sealed class ReplayResolvedOptions
{
    /// <summary>
    /// replay にそのまま使う engine settings。
    /// </summary>
    public System.Text.Json.JsonElement? EngineSettings { get; set; }
    /// <summary>周期録画に保存された ER-Force の球モデル。</summary>
    public ReplayErForceBallModel? SelectedWorld { get; set; }
}

/// <summary>
/// appsettings.json の profile 単位の tracker 設定を表す。
/// </summary>
internal sealed class TrackerProfileOptions
{
    /// <summary>ER-Force 周期計算の球モデルを明示指定する。</summary>
    public ReplayErForceBallModel? ErForceBallModel { get; set; }
    /// <summary>
    /// reorder / merge など engine 全体の設定。
    /// </summary>
    public TrackerEngineOptions? Engine { get; set; }

    /// <summary>
    /// robot tracker の profile 設定。
    /// </summary>
    public TrackerRobotTrackerOptions? RobotTracker { get; set; }

    /// <summary>
    /// ball tracker の profile 設定。
    /// </summary>
    public TrackerBallTrackerOptions? BallTracker { get; set; }

    /// <summary>
    /// kick detector の profile 設定。
    /// </summary>
    public TrackerKickDetectorOptions? KickDetector { get; set; }
}

/// <summary>明示した係数と省略値を区別する球モデル設定。</summary>
internal sealed class ReplayErForceBallModel
{
    /// <summary>地上減速度（m/s²）。</summary>
    public double? RollingDeceleration { get; set; }
    /// <summary>水平速度倍率。</summary>
    public double? XyDamping { get; set; }
    /// <summary>垂直速度倍率。</summary>
    public double? ZDamping { get; set; }
}

/// <summary>観測矩形の四境界を省略値と区別する。</summary>
internal sealed class ReplayObservationRegion
{
    /// <summary>X 最小値（mm）。</summary>
    public double? MinXMm { get; set; }
    /// <summary>X 最大値（mm）。</summary>
    public double? MaxXMm { get; set; }
    /// <summary>Y 最小値（mm）。</summary>
    public double? MinYMm { get; set; }
    /// <summary>Y 最大値（mm）。</summary>
    public double? MaxYMm { get; set; }
}

/// <summary>
/// appsettings.json の engine section を replay 用に読むための DTO。
/// </summary>
internal sealed class TrackerEngineOptions
{
    /// <summary>カメラごとの受信で位置を配信し、順序補正の範囲内で届いた観測も反映する。省略時は統合の確定を待つ。</summary>
    public bool PublishOnCameraArrival { get; set; }

    /// <summary>
    /// reorder buffer の待機幅を ns 単位で表す。
    /// </summary>
    public long? ReorderWindowNs { get; set; }

    /// <summary>
    /// merge 対象 frame の許容幅を ns 単位で表す。
    /// </summary>
    public long? MergeWindowNs { get; set; }

    /// <summary>
    /// geometry reset 判定で使う field length 差分のしきい値を mm 単位で表す。
    /// </summary>
    public int? GeometryResetFieldLengthThresholdMm { get; set; }

    /// <summary>
    /// geometry reset 判定で使う field width 差分のしきい値を mm 単位で表す。
    /// </summary>
    public int? GeometryResetFieldWidthThresholdMm { get; set; }

    /// <summary>
    /// Kalman state 初期化時の速度分散。
    /// </summary>
    public double? KalmanInitialVelocityVariance { get; set; }

    /// <summary>
    /// Kalman predict の process noise scale。
    /// </summary>
    public double? KalmanProcessNoiseScale { get; set; }

    /// <summary>
    /// measurement noise variance scale。
    /// </summary>
    public double? MeasurementNoiseVarianceScale { get; set; }
}

/// <summary>
/// robot / ball tracker の共通 profile option を表す。
/// </summary>
internal class TrackerRobotTrackerOptions
{
    /// <summary>
    /// Kalman filter の process noise。
    /// </summary>
    public double? ProcessNoise { get; set; }

    /// <summary>
    /// Kalman filter の measurement noise。
    /// </summary>
    public double? MeasurementNoise { get; set; }

    /// <summary>
    /// visibility 減衰の half-life を seconds 単位で表す。
    /// </summary>
    public double? VisibilityHalfLifeSeconds { get; set; }

    /// <summary>
    /// output へ出す visibility の下限。
    /// </summary>
    public double? OutputVisibilityThreshold { get; set; }

    /// <summary>
    /// tracker の association gate。
    /// </summary>
    public double? Gate { get; set; }

    /// <summary>
    /// outlier とみなす距離上限を mm 単位で表す。
    /// </summary>
    public double? OutlierLimitMm { get; set; }

    /// <summary>
    /// 既存別 ID track 近傍への sudden robot id switch を抑制する距離を mm 単位で表す。
    /// </summary>
    public double? IdentitySwitchDistanceMm { get; set; }

    /// <summary>
    /// robot 向き観測 noise を rad 単位で表す。
    /// </summary>
    public double? OrientationMeasurementNoiseRad { get; set; }

    /// <summary>
    /// robot 向き Kalman predict の process noise。
    /// </summary>
    public double? OrientationProcessNoise { get; set; }

    /// <summary>
    /// robot 向き Kalman state 初期化時の角速度分散。
    /// </summary>
    public double? InitialAngularVelocityVariance { get; set; }

    /// <summary>
    /// robot 角速度 clamp を rad/s 単位で表す。
    /// </summary>
    public double? AngularVelocityLimitRadPerS { get; set; }
}

/// <summary>
/// ball tracker 固有の profile option を表す。
/// </summary>
internal sealed class TrackerBallTrackerOptions : TrackerRobotTrackerOptions
{
    /// <summary>
    /// ball track の寿命を ns 単位で表す。
    /// </summary>
    public long? TrackLifetimeNs { get; set; }
}

/// <summary>
/// kick detector の profile option を表す。
/// </summary>
internal sealed class TrackerKickDetectorOptions
{
    /// <summary>
    /// kick 判定の速度しきい値を mm/s 単位で表す。
    /// </summary>
    public double? KickSpeedThresholdMmPerS { get; set; }

    /// <summary>
    /// chip kick 判定の高さしきい値を mm 単位で表す。
    /// </summary>
    public double? ChipHeightThresholdMm { get; set; }

    /// <summary>
    /// robot と ball の contact 判定 margin を mm 単位で表す。
    /// </summary>
    public double? ContactMarginMm { get; set; }
}

/// <summary>
/// Capture replay CLI が profile settings に重ねる一時 override 値。
/// </summary>
internal sealed record TrackerSettingOverrides(
    double? BallGate,
    double? BallOutlierLimitMm,
    double? BallOutputVisibility,
    long? BallTrackLifetimeNs,
    long? MergeWindowNs,
    long? ReorderWindowNs,
    bool? PublishOnCameraArrival = null);
