namespace Tracker.CaptureReplay;

// 量は mm、rad、秒。角度にも同じ二状態の更新式を使い、角度差だけを最短方向に丸める。
internal readonly record struct Kinematics(
    double X, double Y, double Vx, double Vy, double Angle, double Omega)
{
    internal static double Wrap(double radians) => Math.IEEERemainder(radians, Math.Tau);

    // 参照出力は m 系の単精度。方位はフィールド座標系へ変換してから単精度で受け渡される。
    internal Kinematics ToWirePrecision() => new(
        (float)(X / 1000) * 1000d, (float)(Y / 1000) * 1000d,
        (float)(Vx / 1000) * 1000d, (float)(Vy / 1000) * 1000d,
        Wrap((float)Wrap(Angle + Math.PI / 2) - Math.PI / 2), (float)Omega);
}

internal readonly record struct AxisEstimate(
    double Position, double Velocity, double PositionVariance, double Cross, double VelocityVariance)
{
    internal AxisEstimate Predict(double seconds, double accelerationSigma, double switchSigma, double brakeLimit)
    {
        var speedNoise = accelerationSigma * seconds;
        var positionNoise = speedNoise * seconds / 2 + switchSigma;
        var brake = Math.Clamp(-Velocity / Math.Max(0.01, seconds), -brakeLimit, brakeLimit);
        return new AxisEstimate(
            Position + (Velocity + brake * seconds / 2) * seconds,
            Velocity + brake * seconds,
            PositionVariance + seconds * (2 * Cross + VelocityVariance * seconds) + positionNoise * positionNoise,
            Cross + seconds * VelocityVariance + positionNoise * speedNoise,
            VelocityVariance + speedNoise * speedNoise);
    }

    internal AxisEstimate Correct(double residual, double sigma)
    {
        var innovation = PositionVariance + sigma * sigma;
        var weight = PositionVariance / innovation;
        var velocityWeight = Cross / innovation;
        return new AxisEstimate(
            Position + weight * residual,
            Velocity + velocityWeight * residual,
            (1 - weight) * PositionVariance,
            (1 - weight) * Cross,
            VelocityVariance - velocityWeight * Cross);
    }
}

internal readonly record struct MotionEstimate(AxisEstimate X, AxisEstimate Y, AxisEstimate Heading)
{
    internal static MotionEstimate Start(Kinematics value) => new(
        new(value.X, 0, 1e6, 0, 1e6),
        new(value.Y, 0, 1e6, 0, 1e6),
        new(value.Angle, 0, 1, 0, 1));

    internal Kinematics Read() => new(
        X.Position, Y.Position, X.Velocity, Y.Velocity, Kinematics.Wrap(Heading.Position), Heading.Velocity);

    internal MotionEstimate Predict(double seconds, bool switched, long targetNs)
    {
        // 絶対時刻の起点から 20 ms 未満だけ、本家の初期値（目標速度 0）が有効。
        // 正の角速度だけに上限がかかり、角度の計算には制限前の速度を使う。
        var initial = targetNs < 20_000_000;
        var angle = Heading.Predict(seconds, 10, switched ? 0.05 : 0, initial ? 60 : 0);
        return new MotionEstimate(
            X.Predict(seconds, 4000, switched ? 20 : 0, initial ? 10_000 : 0),
            Y.Predict(seconds, 4000, switched ? 20 : 0, initial ? 10_000 : 0),
            angle with { Velocity = Math.Min(angle.Velocity, 10 * Math.Tau) });
    }

    internal MotionEstimate Correct(Kinematics measurement, bool primary) => new(
        X.Correct(measurement.X - X.Position, primary ? 4 : 20),
        Y.Correct(measurement.Y - Y.Position, primary ? 4 : 20),
        Heading.Correct(Kinematics.Wrap(measurement.Angle - Heading.Position), primary ? 0.01 : 0.03));
}
