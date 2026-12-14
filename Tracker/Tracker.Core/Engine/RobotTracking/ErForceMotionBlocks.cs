namespace Tracker.Core.Robots;

internal sealed class ErForcePrediction(bool alignNoise) : IRobotBlock<PredictionInput, Prediction>
{
    /// <summary>相関を引き継ぎ、撮影時刻での予測と向きをそろえた測定値を求める。</summary>
    public Prediction Run(PredictionInput input) => Estimate(input, alignNoise, carryCross: true);

    internal static Prediction Estimate(PredictionInput input, bool alignNoise, bool carryCross)
    {
        var seconds = (input.Sample.SourceNs - input.PreviousNs) * 1e-9;
        var switchNoise = input.Switched && !alignNoise;
        var noise = ProcessNoise.ForStep(seconds, 4000, switchNoise ? 20 : 0);
        var (prior, measurement) = input.Previous.Predict(seconds, noise, switchNoise, input.Sample.SourceNs,
            carryCross).Align(input.Sample.Value);
        return new Prediction(input.Filter, input.Primary, input.PreviousNs, input.Switched,
            input.Sample, prior, measurement, noise);
    }
}

internal sealed class ErForceCorrection(bool alignNoise) : IRobotBlock<Prediction, Corrected>
{
    /// <summary>予測と観測のずれを、位置と速度で異なる重みで補正する。</summary>
    public Corrected Run(Prediction input) => Update(input, alignNoise, RobotTrackingParts.Velocity | RobotTrackingParts.Variance);

    internal static Corrected Update(Prediction input, bool alignNoise, RobotTrackingParts correction)
    {
        var seconds = (input.Sample.SourceNs - input.PreviousNs) * 1e-9;
        var primary = alignNoise || input.Sample.Camera == input.Primary;
        var sigma = primary ? 4d : 20d;
        var angleSigma = primary ? 0.01 : 0.03;
        var estimate = input.Prior.Correct(input.Measurement, sigma, angleSigma, seconds, correction);
        return new Corrected(input.Filter, input.Primary, input.Sample.SourceNs,
            estimate, sigma * sigma, angleSigma * angleSigma);
    }
}

internal sealed class ErForceOutput : IRobotBlock<OutputInput, Kinematics?>
{
    /// <summary>補正後の状態を変更せず、照会時刻まで進めた値だけを取り出す。</summary>
    public Kinematics? Run(OutputInput input)
    {
        if (input.Track is not { } track)
        {
            return null;
        }

        var projected = track.Estimate.Predict((input.QueryNs - track.UpdatedNs) * 1e-9, default, false, input.QueryNs);
        return projected.Read().ToWirePrecision();
    }
}
