namespace Tracker.Core.Robots;

internal sealed class DuckPrediction(bool alignNoise) : IRobotBlock<PredictionInput, Prediction>
{
    /// <summary>前回の位置と速度の相関を使わない予測を比較用の共通状態で行う。</summary>
    public Prediction Run(PredictionInput input) => ErForcePrediction.Estimate(input, alignNoise, carryCross: false);
}

internal sealed class DuckCorrection(bool alignNoise) : IRobotBlock<Prediction, Corrected>
{
    /// <summary>比較用の共通状態に位置と速度を同じ重みで反映する。</summary>
    public Corrected Run(Prediction input) => ErForceCorrection.Update(input, alignNoise, RobotTrackingParts.Control);
}

internal sealed class MixedCorrection(bool alignNoise, RobotTrackingParts part) : IRobotBlock<Prediction, Corrected>
{
    /// <summary>速度と分散の一方だけを ER-Force 方式に差し替える。</summary>
    public Corrected Run(Prediction input) => ErForceCorrection.Update(input, alignNoise, part);
}
