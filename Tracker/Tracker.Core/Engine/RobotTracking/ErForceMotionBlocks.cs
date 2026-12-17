namespace Tracker.Core.Robots;

internal sealed class ErForcePrediction(bool alignNoise, RobotCommandHistory? commands = null) : IRobotBlock<PredictionInput, Prediction>
{
    /// <summary>誤差の相関を引き継ぎ、撮影時刻まで予測する。</summary>
    public Prediction Run(PredictionInput input)
    {
        var seconds = (input.Sample.SourceNs - input.PreviousNs) * 1e-9;
        var switchNoise = input.Switched && !alignNoise;
        var noise = ProcessNoise.ForStep(seconds, 4000, switchNoise ? 20 : 0);
        var (prior, measurement) = Advance(input.Previous, input.PreviousNs, input.Sample.SourceNs, noise, switchNoise, commands)
            .Align(input.Sample.Value);
        return new Prediction(input.Filter, input.Primary, input.PreviousNs, input.Switched, input.Sample,
            input.Previous.Read(), prior, measurement, noise);
    }

    internal static MotionEstimate Advance(MotionEstimate state, long fromNs, long targetNs, ProcessNoise noise,
        bool switched, RobotCommandHistory? commands)
    {
        var seconds = (targetNs - fromNs) * 1e-9;
        // 起点から 20 ms 未満は本家の初期目標速度 0 が有効。角速度は正の方向だけ制限する。
        var initial = targetNs < 20_000_000;
        var angle = Predict(state.Heading, ProcessNoise.ForStep(seconds, 10, switched ? 0.05 : 0), initial ? 60 : 0);
        var adjustment = commands?.Project(fromNs, targetNs, state.X.Velocity, state.Y.Velocity);
        var brakeLimit = initial && adjustment is null ? 10_000 : 0;
        var predicted = new MotionEstimate(
            Predict(state.X, noise, brakeLimit),
            Predict(state.Y, noise, brakeLimit),
            angle with { Velocity = Math.Min(angle.Velocity, 10 * Math.Tau) });
        return adjustment?.ApplyTo(predicted) ?? predicted;

        AxisEstimate Predict(AxisEstimate axis, ProcessNoise q, double brakeLimit)
        {
            var brake = Math.Clamp(-axis.Velocity / Math.Max(0.01, seconds), -brakeLimit, brakeLimit);
            return new AxisEstimate(
                axis.Position + (axis.Velocity + brake * seconds / 2) * seconds,
                axis.Velocity + brake * seconds,
                axis.PositionVariance + seconds * (2 * axis.Cross + axis.VelocityVariance * seconds) + q.Position * q.Position,
                axis.Cross + seconds * axis.VelocityVariance + q.Position * q.Speed,
                axis.VelocityVariance + q.Speed * q.Speed);
        }
    }
}

internal sealed class ErForceCorrection(bool alignNoise) : IRobotBlock<Prediction, Corrected>
{
    /// <summary>位置とは別に、観測位置と速度の相関から速度の補正量を求める。</summary>
    public Corrected Run(Prediction input)
    {
        var noise = MeasurementNoise.For(input, alignNoise);
        return noise.After(input, new MotionEstimate(
            Correct(input.Prior.X, input.Measurement.X, noise.Position),
            Correct(input.Prior.Y, input.Measurement.Y, noise.Position),
            Correct(input.Prior.Heading, input.Measurement.Angle, noise.Angle)));
    }

    private static AxisEstimate Correct(AxisEstimate axis, double measurement, double sigma)
    {
        var residual = measurement - axis.Position;
        var innovation = axis.PositionVariance + sigma * sigma;
        var gain = axis.PositionVariance / innovation;
        var speedGain = axis.Cross / innovation;
        return new AxisEstimate(
            axis.Position + gain * residual,
            axis.Velocity + speedGain * residual,
            (1 - gain) * axis.PositionVariance,
            (1 - gain) * axis.Cross,
            axis.VelocityVariance - speedGain * axis.Cross);
    }
}

internal sealed class ErForceOutput(RobotCommandHistory? commands = null) : IRobotBlock<OutputInput, Kinematics?>
{
    /// <summary>補正後の状態を変更せず、照会時刻まで進めた値だけを取り出す。</summary>
    public Kinematics? Run(OutputInput input)
    {
        if (input.Track is not { } track)
        {
            return null;
        }

        var projected = ErForcePrediction.Advance(track.Estimate, track.UpdatedNs, input.QueryNs,
            default, false, commands);
        return projected.Read().ToWirePrecision();
    }
}
