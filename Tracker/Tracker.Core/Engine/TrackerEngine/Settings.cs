namespace Tracker.Core;

/// <summary>
/// Core tracker engine の責務別 partial 実装。
/// </summary>
public sealed partial class TrackerEngine
{
    /// <summary>録画の値を既定値に再依存させないため、エンジンが使用する下限・倍率適用後の値を返します。</summary>
    /// <param name="value">選択したプロファイルと実行時の上書きを解決した設定。</param>
    /// <returns>既定値、下限、倍率を反映した録画用の閾値です。</returns>
    public static TrackerEffectiveThresholds GetEffectiveThresholds(TrackerEngineSettings value) =>
        new(GetInitialVelocityVariance(value), GetKalmanProcessNoiseScale(value), GetMeasurementNoiseVarianceScale(value),
            GetRobotOutputVisibilityThreshold(value), GetBallProcessNoise(value), GetBallMeasurementNoise(value),
            GetBallVisibilityHalfLifeSeconds(value), GetBallOutputVisibilityThreshold(value),
            GetBallTrackMatchDistanceMm(value), GetBallMergeDistanceMm(value), GetBallTrackLifetimeNs(value),
            GetContactMarginMm(value), GetKickDetectionSpeedThresholdMmPerS(value), GetChipHeightThresholdMm(value));

    /// <summary>
    /// 2 点間の平面距離を mm 単位で求める。
    /// </summary>
    private static double GetDistanceMm(double x1, double y1, double x2, double y2)
    {
        return Math.Sqrt(Math.Pow(x2 - x1, 2) + Math.Pow(y2 - y1, 2));
    }

    /// <summary>
    /// ball camera-local track matching に使う gate 距離を profile / runtime override から解決する。
    /// </summary>
    private static double GetBallTrackMatchDistanceMm(TrackerEngineSettings settings)
    {
        var gatedDistanceMm = settings.BallTracker.Gate is null
            ? BallTrackMatchDistanceMm
            : BallTrackMatchDistanceMm * settings.BallTracker.Gate.Value;
        return settings.BallTracker.OutlierLimitMm is null
            ? gatedDistanceMm
            : Math.Min(settings.BallTracker.OutlierLimitMm.Value, gatedDistanceMm);
    }

    /// <summary>
    /// multi-camera ball merge に使う gate 距離を profile / runtime override から解決する。
    /// </summary>
    private static double GetBallMergeDistanceMm(TrackerEngineSettings settings)
    {
        var gatedDistanceMm = settings.BallTracker.Gate is null
            ? BallMergeDistanceMm
            : BallMergeDistanceMm * settings.BallTracker.Gate.Value;
        return settings.BallTracker.OutlierLimitMm is null
            ? gatedDistanceMm
            : Math.Min(settings.BallTracker.OutlierLimitMm.Value, gatedDistanceMm);
    }

    /// <summary>
    /// 欠測した ball track を保持できる寿命を ns 単位で返す。未指定時は無期限として null を返す。
    /// </summary>
    private static long? GetBallTrackLifetimeNs(TrackerEngineSettings settings)
    {
        return settings.BallTracker.TrackLifetimeNs;
    }

    /// <summary>
    /// ball Kalman update に使う measurement noise を下限付きで解決する。
    /// </summary>
    private static double GetBallMeasurementNoise(TrackerEngineSettings settings)
    {
        return Math.Max(0.001d, settings.BallTracker.MeasurementNoise ?? 1d);
    }

    /// <summary>
    /// ball Kalman predict に使う process noise を下限付きで解決する。
    /// </summary>
    private static double GetBallProcessNoise(TrackerEngineSettings settings)
    {
        return Math.Max(0.001d, settings.BallTracker.ProcessNoise ?? DefaultBallProcessNoise);
    }

    /// <summary>
    /// ball visibility decay に使う half-life 秒数を下限付きで解決する。
    /// </summary>
    private static double GetBallVisibilityHalfLifeSeconds(TrackerEngineSettings settings)
    {
        return Math.Max(0.001d, settings.BallTracker.VisibilityHalfLifeSeconds ?? DefaultVisibilityHalfLifeSeconds);
    }

    /// <summary>
    /// ball を出力対象に残す visibility threshold を 0 から 1 の範囲で解決する。
    /// </summary>
    private static double GetBallOutputVisibilityThreshold(TrackerEngineSettings settings)
    {
        return Math.Clamp(settings.BallTracker.OutputVisibilityThreshold ?? 0d, 0d, 1d);
    }

    /// <summary>
    /// robot を出力対象に残す visibility threshold を 0 から 1 の範囲で解決する。
    /// </summary>
    private static double GetRobotOutputVisibilityThreshold(TrackerEngineSettings settings)
    {
        return Math.Clamp(settings.RobotTracker.OutputVisibilityThreshold ?? 0d, 0d, 1d);
    }

    /// <summary>
    /// track visibility が出力 threshold を満たすか判定する。
    /// </summary>
    private static bool PassesOutputVisibility(float visibility, double threshold)
    {
        return visibility >= threshold;
    }

    /// <summary>
    /// 欠測時間と half-life から visibility を指数減衰させる。
    /// </summary>
    private static float ComputeDecayVisibility(float visibility, double deltaSeconds, double halfLifeSeconds)
    {
        var decay = Math.Pow(0.5d, deltaSeconds / halfLifeSeconds);
        return (float)(visibility * decay);
    }

    /// <summary>
    /// 欠測時間と half-life から quality を指数減衰させる。
    /// </summary>
    private static double ComputeDecayQuality(double quality, double deltaSeconds, double halfLifeSeconds)
    {
        var decay = Math.Pow(0.5d, deltaSeconds / halfLifeSeconds);
        return quality * decay;
    }

    /// <summary>
    /// raw ball confidence と tracker 設定から観測位置の不確かさを算出する。
    /// </summary>
    private static double GetObservedBallUncertaintyMm(TrackerEngineSettings settings, float confidence)
    {
        var measurementNoise = GetBallMeasurementNoise(settings) / Math.Max(0.001d, confidence);
        return measurementNoise * measurementNoise * GetMeasurementNoiseVarianceScale(settings);
    }

    /// <summary>
    /// Kalman state 初期化時の速度分散を下限付きで解決する。
    /// </summary>
    private static double GetInitialVelocityVariance(TrackerEngineSettings settings)
    {
        return Math.Max(0.001d, settings.KalmanInitialVelocityVariance);
    }

    /// <summary>
    /// Kalman process noise scale を下限付きで解決する。
    /// </summary>
    private static double GetKalmanProcessNoiseScale(TrackerEngineSettings settings)
    {
        return Math.Max(0.001d, settings.KalmanProcessNoiseScale);
    }

    /// <summary>
    /// Kalman measurement variance scale を下限付きで解決する。
    /// </summary>
    private static double GetMeasurementNoiseVarianceScale(TrackerEngineSettings settings)
    {
        return Math.Max(0.001d, settings.MeasurementNoiseVarianceScale);
    }

    /// <summary>
    /// ball contact 判定に使う余白距離を mm 単位で解決する。
    /// </summary>
    private static double GetContactMarginMm(TrackerEngineSettings settings)
    {
        return settings.KickDetector.ContactMarginMm ?? TrackerEngineSettings.DefaultContactMarginMm;
    }

    /// <summary>
    /// kick 検出に使う速度 threshold を mm/s 単位で解決する。
    /// </summary>
    private static double GetKickDetectionSpeedThresholdMmPerS(TrackerEngineSettings settings)
    {
        return settings.KickDetector.KickSpeedThresholdMmPerS ?? TrackerEngineSettings.DefaultKickDetectionSpeedThresholdMmPerS;
    }

    /// <summary>
    /// chip kick 判定に使う高さ threshold を mm 単位で解決する。
    /// </summary>
    private static double GetChipHeightThresholdMm(TrackerEngineSettings settings)
    {
        return settings.KickDetector.ChipHeightThresholdMm ?? TrackerEngineSettings.DefaultChipHeightThresholdMm;
    }

    /// <summary>
    /// 秒を tracker 内部の ns timestamp 差分へ変換する。
    /// </summary>
    private static long ConvertSecondsToNanoseconds(double seconds)
    {
        return (long)Math.Round(seconds * 1_000_000_000d, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// 現在時刻を tracker 内部の ns timestamp 形式で返す。
    /// </summary>
    private static long GetCurrentUnixTimeNanoseconds()
    {
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
    }
}


/// <summary>追跡エンジンが適用する距離・時間・閾値。ボール保持時間が未指定なら無期限です。</summary>
/// <param name="InitialVelocityVariance">追跡開始時に速度へ与える初期分散。</param>
/// <param name="KalmanProcessNoiseScale">予測時に使うプロセスノイズの倍率。</param>
/// <param name="MeasurementNoiseVarianceScale">観測ノイズの分散に掛ける倍率。</param>
/// <param name="RobotOutputVisibilityThreshold">ロボットの位置を出力に残す可視度の下限（0～1）。</param>
/// <param name="BallProcessNoise">ボールの動きの予測に用いるプロセスノイズ。</param>
/// <param name="BallMeasurementNoise">ボールの観測位置の不確かさを求める基準値。</param>
/// <param name="BallVisibilityHalfLifeSeconds">観測のないボールの可視度が半分になるまでの秒数。</param>
/// <param name="BallOutputVisibilityThreshold">ボールを出力に残す可視度の下限（0～1）。</param>
/// <param name="BallTrackMatchDistanceMm">同じカメラの観測を既存のボール軌跡に対応付ける距離の上限（mm）。</param>
/// <param name="BallMergeDistanceMm">複数カメラのボール軌跡を統合する距離の上限（mm）。</param>
/// <param name="BallTrackLifetimeNs">欠測した軌跡の保持時間（ns）。<see langword="null"/> なら無期限です。</param>
/// <param name="ContactMarginMm">ボールとロボットの接触を判定する距離の余裕（mm）。</param>
/// <param name="KickSpeedThresholdMmPerS">キックを検出するためのボール速度の閾値（mm/s）。</param>
/// <param name="ChipHeightThresholdMm">浮き球のキックと判定する高さの閾値（mm）。</param>
public sealed record TrackerEffectiveThresholds(double InitialVelocityVariance, double KalmanProcessNoiseScale,
    double MeasurementNoiseVarianceScale, double RobotOutputVisibilityThreshold, double BallProcessNoise,
    double BallMeasurementNoise, double BallVisibilityHalfLifeSeconds, double BallOutputVisibilityThreshold,
    double BallTrackMatchDistanceMm, double BallMergeDistanceMm, long? BallTrackLifetimeNs,
    double ContactMarginMm, double KickSpeedThresholdMmPerS, double ChipHeightThresholdMm);
