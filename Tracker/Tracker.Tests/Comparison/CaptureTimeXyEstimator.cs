namespace Tracker.Tests.Comparison;

/// <summary>
/// 対応付け済みのロボット 1 台の撮影時刻と位置から、平面上の位置と速度を推定する比較専用エンジン。
/// 向き、指令、外れ値判定、カメラ統合は扱わない。
/// </summary>
/// <remarks>
/// 参考条件: https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/robotfilter.cpp#L203-L249
/// 標準的な線形カルマンフィルター（Kalman, 1960, doi:10.1115/1.3662552）を軸ごとに適用する。
/// 両軸の観測時刻と雑音分散が同じで軸間の相関はないため、共分散行列は 1 組で足りる。
/// </remarks>
internal sealed class CaptureTimeXyEstimator
{
    private const double MeasurementVariance = 4 * 4; // mm²
    private const double AccelerationVariance = 4000 * 4000; // (mm/s²)²
    private const double InitialVariance = 1_000_000; // 位置は mm²、速度は (mm/s)²

    private long captureNs;
    private double x, y, vx, vy;
    private double positionVariance;
    private double crossCovariance;
    private double velocityVariance = InitialVariance;

    /// <summary>最初の撮影時刻（非負のナノ秒）と位置（mm）で追跡を開始する。初速は 0。</summary>
    public CaptureTimeXyEstimator(long captureNs, float xMm, float yMm)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(captureNs);
        ValidatePosition(xMm, yMm);
        this.captureNs = captureNs;
        x = xMm;
        y = yMm;
        // 初回も位置を 1 回観測した後の分散から始める。
        positionVariance = InitialVariance * MeasurementVariance / (InitialVariance + MeasurementVariance);
    }

    /// <summary>前回より新しい撮影時刻（ナノ秒）の位置（mm）で更新する。同時刻と逆順は例外にする。</summary>
    public void Observe(long nextCaptureNs, float xMm, float yMm)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(nextCaptureNs, captureNs);
        ValidatePosition(xMm, yMm);
        var prior = Predict(nextCaptureNs);
        var dt = (nextCaptureNs - captureNs) * 1e-9;

        // 等速遷移 F と、区間内で一定の加速度が働くときの G = [dt²/2, dt]。
        // 予測共分散は F P Fᵀ + G σ² Gᵀ。
        var halfDtSquared = 0.5 * dt * dt;
        var p = positionVariance + 2 * dt * crossCovariance + dt * dt * velocityVariance
            + halfDtSquared * halfDtSquared * AccelerationVariance;
        var c = crossCovariance + dt * velocityVariance + halfDtSquared * dt * AccelerationVariance;
        var w = velocityVariance + dt * dt * AccelerationVariance;
        var s = p + MeasurementVariance;
        var positionGain = p / s;
        var velocityGain = c / s;

        var dx = xMm - prior.XMm;
        var dy = yMm - prior.YMm;
        x = prior.XMm + positionGain * dx;
        y = prior.YMm + positionGain * dy;
        vx += velocityGain * dx;
        vy += velocityGain * dy;
        positionVariance = MeasurementVariance * positionGain;
        crossCovariance = MeasurementVariance * velocityGain;
        velocityVariance = w - velocityGain * c;
        captureNs = nextCaptureNs;
    }

    /// <summary>最後の撮影以降の指定時刻（ナノ秒）で位置（mm）と速度（mm/s）を返す。追跡状態と時刻は進めない。</summary>
    public (double XMm, double YMm, double VXMmPerS, double VYMmPerS) Predict(long timestampNs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timestampNs, captureNs);
        var dt = (timestampNs - captureNs) * 1e-9;
        return (x + vx * dt, y + vy * dt, vx, vy);
    }

    private static void ValidatePosition(float xMm, float yMm)
    {
        if (!float.IsFinite(xMm))
        {
            throw new ArgumentOutOfRangeException(nameof(xMm));
        }

        if (!float.IsFinite(yMm))
        {
            throw new ArgumentOutOfRangeException(nameof(yMm));
        }
    }
}
