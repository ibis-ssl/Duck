namespace Tracker.Core.Robots;

internal sealed class DuckPrediction(bool alignNoise) : IRobotBlock<PredictionInput, Prediction>
{
    /// <summary>比較対照として球追跡と共通の 1 軸の予測を共通の雑音条件で使う。</summary>
    public Prediction Run(PredictionInput input)
    {
        var seconds = (input.Sample.SourceNs - input.PreviousNs) * 1e-9;
        var switched = input.Switched && !alignNoise;
        var noise = ProcessNoise.ForStep(seconds, 4000, switched ? 20 : 0);
        var (prior, measurement) = new MotionEstimate(
            Predict(input.Previous.X, noise),
            Predict(input.Previous.Y, noise),
            Predict(input.Previous.Heading, ProcessNoise.ForStep(seconds, 10, switched ? 0.05 : 0)))
            .Align(input.Sample.Value);
        return new Prediction(input.Filter, input.Primary, input.PreviousNs, input.Switched, input.Sample,
            input.Previous.Read(), prior, measurement, noise);

        AxisEstimate Predict(AxisEstimate axis, ProcessNoise q)
        {
            if (seconds <= 0)
            {
                return axis with { Cross = 0 };
            }
            var predicted = TrackerEngine.PredictKalmanAxisWithNoise(
                new(axis.Position, axis.Velocity, axis.PositionVariance, axis.VelocityVariance), seconds,
                q.Position * q.Position, q.Speed * q.Speed);
            // 対照の計算では前回の相関を保持しない。ER の補正と組み合わせるときのため、この区間で生じた分だけを持つ。
            var cross = seconds * axis.VelocityVariance + q.Position * q.Speed;
            return new AxisEstimate(predicted.Position, predicted.Velocity, predicted.PositionVariance,
                cross, predicted.VelocityVariance);
        }
    }
}

internal sealed class DuckCorrection(bool alignNoise) : IRobotBlock<Prediction, Corrected>
{
    /// <summary>比較対照として球追跡と共通の 1 軸の補正を使い、観測速度を前回位置から計算する。</summary>
    public Corrected Run(Prediction input)
    {
        var noise = MeasurementNoise.For(input, alignNoise);
        var seconds = (input.Sample.SourceNs - input.PreviousNs) * 1e-9;
        var previousAngle = input.Measurement.Angle + Kinematics.Wrap(input.Previous.Angle - input.Measurement.Angle);
        return noise.After(input, new MotionEstimate(
            Correct(input.Prior.X, input.Previous.X, input.Measurement.X, noise.Position),
            Correct(input.Prior.Y, input.Previous.Y, input.Measurement.Y, noise.Position),
            Correct(input.Prior.Heading, previousAngle, input.Measurement.Angle, noise.Angle)));

        AxisEstimate Correct(AxisEstimate axis, double previous, double measurement, double sigma)
        {
            var state = TrackerEngine.UpdateKalmanAxis(
                new(axis.Position, axis.Velocity, axis.PositionVariance, axis.VelocityVariance),
                previous, measurement, seconds, sigma * sigma);
            return new AxisEstimate(state.Position, state.Velocity, state.PositionVariance, 0, state.VelocityVariance);
        }
    }
}

internal sealed class MixedCorrection(bool alignNoise, RobotTrackingParts parts) : IRobotBlock<Prediction, Corrected>
{
    private readonly DuckCorrection duck = new(alignNoise);
    private readonly ErForceCorrection er = new(alignNoise);

    /// <summary>同じ補正前状態と観測に両方式を適用し、位置、速度、共分散を個別に選ぶ。</summary>
    public Corrected Run(Prediction input)
    {
        var left = duck.Run(input);
        var right = er.Run(input);
        return left with
        {
            Estimate = new(
                Pick(left.Estimate.X, right.Estimate.X),
                Pick(left.Estimate.Y, right.Estimate.Y),
                Pick(left.Estimate.Heading, right.Estimate.Heading)),
        };
    }

    private AxisEstimate Pick(AxisEstimate duckAxis, AxisEstimate erAxis) =>
        (parts.HasFlag(RobotTrackingParts.Variance) ? erAxis : duckAxis) with
        {
            Position = parts.HasFlag(RobotTrackingParts.Position) ? erAxis.Position : duckAxis.Position,
            Velocity = parts.HasFlag(RobotTrackingParts.Velocity) ? erAxis.Velocity : duckAxis.Velocity,
        };
}
