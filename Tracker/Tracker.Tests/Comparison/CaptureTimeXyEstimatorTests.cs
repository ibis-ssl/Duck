namespace Tracker.Tests.Comparison;

/// <summary>比較用 XY エンジンの撮影時刻、速度補正、出力予測の独立性を検証する。</summary>
public sealed class CaptureTimeXyEstimatorTests
{
    private const long Millisecond = 1_000_000;

    /// <summary>初回の 16 mm の残差を位置と速度へ別の係数で反映し、直交軸には漏らさない。</summary>
    [Fact]
    public void FirstUpdate_UsesDifferentPositionAndVelocityGains()
    {
        var engine = new CaptureTimeXyEstimator(0, 0, -30);
        engine.Observe(16 * Millisecond, 16, -30);
        var state = engine.Predict(16 * Millisecond);

        // 初期分散と 16 ms から得る予測位置分散は約 272.262、交差共分散は 16,032.768。
        Assert.Equal(15.111919, state.XMm, 6);
        Assert.Equal(889.900117, state.VXMmPerS, 6);
        Assert.Equal(-30, state.YMm);
        Assert.Equal(0, state.VYMmPerS);
    }

    /// <summary>間隔が一定でなくても撮影時刻から二軸の定速運動を復元する。</summary>
    [Fact]
    public void IrregularIntervals_TrackConstantVelocityInBothAxes()
    {
        const long origin = 1_700_000_000_000_000_000;
        var engine = new CaptureTimeXyEstimator(origin, 0, 0);
        var ms = 0;
        for (var i = 0; i < 80; i++)
        {
            ms += i % 2 == 0 ? 12 : 28;
            engine.Observe(origin + ms * Millisecond, ms, -ms / 2f);
        }

        var state = engine.Predict(origin + ms * Millisecond);
        Assert.Equal(ms, state.XMm, 3);
        Assert.Equal(-ms / 2d, state.YMm, 3);
        Assert.Equal(1000, state.VXMmPerS, 3);
        Assert.Equal(-500, state.VYMmPerS, 3);
    }

    /// <summary>毎秒 1 m の移動から急停止したとき、惰性で進む最大距離と 240 ms 後の残速を確認する。</summary>
    [Fact]
    public void SuddenStop_BoundsOvershootAndConverges()
    {
        var engine = new CaptureTimeXyEstimator(0, 0, 0);
        var peak = 0d;
        for (var i = 1; i <= 75; i++)
        {
            var t = i * 16 * Millisecond;
            engine.Observe(t, Math.Min(i, 60) * 16, 0);
            if (i >= 60)
            {
                peak = Math.Max(peak, Math.Abs(engine.Predict(t).XMm - 960));
            }
        }

        Assert.InRange(peak, 10, 11);
        Assert.InRange(Math.Abs(engine.Predict(1200 * Millisecond).VXMmPerS), 0, 1);
    }

    /// <summary>先の時刻まで何度出力しても、それ以前に撮影した次の観測の補正結果が変わらない。</summary>
    [Fact]
    public void Predict_DoesNotAdvanceTheObservationClockOrCovariance()
    {
        var engine = new CaptureTimeXyEstimator(0, 0, 0);
        var reference = new CaptureTimeXyEstimator(0, 0, 0);
        engine.Observe(16 * Millisecond, 16, -8);
        reference.Observe(16 * Millisecond, 16, -8);
        var now = engine.Predict(16 * Millisecond);
        var future = engine.Predict(66 * Millisecond);
        Assert.Equal(now.XMm + now.VXMmPerS * 0.05, future.XMm, 9);
        Assert.Equal(now.YMm + now.VYMmPerS * 0.05, future.YMm, 9);
        Assert.Equal(future, engine.Predict(66 * Millisecond));

        engine.Observe(32 * Millisecond, 24, -16);
        reference.Observe(32 * Millisecond, 24, -16);
        Assert.Equal(reference.Predict(32 * Millisecond), engine.Predict(32 * Millisecond));
    }

    /// <summary>負の時刻、重複、時刻逆転、非有限値を拒否し、直後の正常な観測は受け付ける。</summary>
    [Fact]
    public void InvalidInput_DoesNotCorruptState()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureTimeXyEstimator(-1, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureTimeXyEstimator(0, float.NaN, 0));
        var engine = new CaptureTimeXyEstimator(10, 1, 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Observe(10, 5, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Observe(9, 5, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Observe(11, 5, float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Predict(9));
        engine.Observe(11, 1, 2);
        Assert.Equal((1d, 2d, 0d, 0d), engine.Predict(11));
    }
}
