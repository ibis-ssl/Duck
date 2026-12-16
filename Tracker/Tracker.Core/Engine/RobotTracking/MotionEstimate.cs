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
    double Position, double Velocity, double PositionVariance, double Cross, double VelocityVariance);

internal readonly record struct MotionEstimate(AxisEstimate X, AxisEstimate Y, AxisEstimate Heading)
{
    internal static MotionEstimate Start(Kinematics value) => new(
        new(value.X, 0, 1e6, 0, 1e6),
        new(value.Y, 0, 1e6, 0, 1e6),
        new(value.Angle, 0, 1, 0, 1));

    internal Kinematics Read() => new(
        X.Position, Y.Position, X.Velocity, Y.Velocity, Kinematics.Wrap(Heading.Position), Heading.Velocity);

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
}

// 位置、速度、分散のどれを換えても、測定値とその重みの前提は統一する。
internal readonly record struct MeasurementNoise(double Position, double Angle)
{
    internal const double PrimaryPositionMm = 4;

    internal static MeasurementNoise For(Prediction input, bool aligned) =>
        aligned || input.Sample.Camera == input.Primary ? new(PrimaryPositionMm, 0.01) : new(20, 0.03);

    internal Corrected After(Prediction input, MotionEstimate estimate) =>
        new(input.Filter, input.Primary, input.Sample.SourceNs, estimate, Position * Position, Angle * Angle);
}
