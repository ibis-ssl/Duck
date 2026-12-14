namespace Tracker.Core.Robots;

// 量は mm、rad、秒。角度にも同じ二状態の更新式を使い、角度差だけを最短方向に丸める。
internal readonly record struct Kinematics(
    double X, double Y, double Vx, double Vy, double Angle, double Omega)
{
    internal static double Wrap(double radians) => Math.IEEERemainder(radians, Math.Tau);

    internal static float NormalizeWireAngle(double radians) => (float)Wrap((float)radians);

    // 参照出力は m 系の単精度。方位はフィールド座標系へ変換してから単精度で受け渡される。
    internal Kinematics ToWirePrecision() => new(
        (float)(X / 1000) * 1000d, (float)(Y / 1000) * 1000d,
        (float)(Vx / 1000) * 1000d, (float)(Vy / 1000) * 1000d,
        Wrap(NormalizeWireAngle(Angle + Math.PI / 2) - Math.PI / 2), (float)Omega);
}

internal readonly record struct ProcessNoise(double Position, double Speed)
{
    internal static ProcessNoise ForStep(double seconds, double accelerationSigma, double switchSigma)
    {
        var speed = accelerationSigma * seconds;
        return new ProcessNoise(speed * seconds / 2 + switchSigma, speed);
    }
}

internal readonly record struct AxisEstimate(
    double Position, double Velocity, double PositionVariance, double Cross, double VelocityVariance)
{
    internal AxisEstimate Predict(double seconds, ProcessNoise noise, double brakeLimit, bool carryCross = true)
    {
        var cross = carryCross ? Cross : 0;
        var brake = Math.Clamp(-Velocity / Math.Max(0.01, seconds), -brakeLimit, brakeLimit);
        return new AxisEstimate(
            Position + (Velocity + brake * seconds / 2) * seconds,
            Velocity + brake * seconds,
            PositionVariance + seconds * (2 * cross + VelocityVariance * seconds) + noise.Position * noise.Position,
            cross + seconds * VelocityVariance + noise.Position * noise.Speed,
            VelocityVariance + noise.Speed * noise.Speed);
    }

    internal AxisEstimate Correct(double residual, double sigma, double seconds, RobotTrackingParts correction)
    {
        var innovation = PositionVariance + sigma * sigma;
        var weight = PositionVariance / innovation;
        // 制御側は位置残差を経過秒数で割って位置と同じ重みを掛ける。
        // 同時刻または過去の観測から差分速度は作らない。
        var velocityWeight = correction.HasFlag(RobotTrackingParts.Velocity)
            ? Cross / innovation
            : seconds > 0 ? weight / seconds : 0;
        var variance = correction.HasFlag(RobotTrackingParts.Variance)
            ? VelocityVariance - Cross / innovation * Cross
            : (1 - weight) * VelocityVariance;
        return new AxisEstimate(
            Position + weight * residual,
            Velocity + velocityWeight * residual,
            (1 - weight) * PositionVariance,
            (1 - weight) * Cross,
            variance);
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

    internal MotionEstimate Predict(double seconds, ProcessNoise noise, bool switched, long targetNs, bool carryCross = true)
    {
        // 絶対時刻の起点から 20 ms 未満だけ、本家の初期値（目標速度 0）が有効。
        // 正の角速度だけに上限がかかり、角度の計算には制限前の速度を使う。
        var initial = targetNs < 20_000_000;
        var angle = Heading.Predict(seconds, ProcessNoise.ForStep(seconds, 10, switched ? 0.05 : 0), initial ? 60 : 0, carryCross);
        return new MotionEstimate(
            X.Predict(seconds, noise, initial ? 10_000 : 0, carryCross),
            Y.Predict(seconds, noise, initial ? 10_000 : 0, carryCross),
            angle with { Velocity = Math.Min(angle.Velocity, 10 * Math.Tau) });
    }

    // 観測を予測に最も近い角度で表す。方位の単精度化を更新より後に回すと、
    // ±π をまたいだあとの角速度差が次の欠測時の外挿へ積み上がる。
    internal (MotionEstimate Prior, Kinematics Measurement) Align(Kinematics sample)
    {
        var prediction = (float)(Heading.Position + Math.PI / 2);
        var normalized = Kinematics.NormalizeWireAngle(prediction);
        var heading = prediction == normalized ? Heading : Heading with { Position = normalized - Math.PI / 2 };
        var angle = (float)(sample.Angle + Math.PI / 2);
        var nearest = normalized + Kinematics.NormalizeWireAngle(angle - normalized);
        return (this with { Heading = heading }, sample.ToWirePrecision() with { Angle = nearest - Math.PI / 2 });
    }

    internal MotionEstimate Correct(Kinematics measurement, double positionSigma, double angleSigma,
        double seconds, RobotTrackingParts correction) => new(
        X.Correct(measurement.X - X.Position, positionSigma, seconds, correction),
        Y.Correct(measurement.Y - Y.Position, positionSigma, seconds, correction),
        Heading.Correct(measurement.Angle - Heading.Position, angleSigma, seconds, correction));
}
