namespace Tracker.Core.Robots;

// TrackerEngine と単体再生で同じ部品を構成する。各ブロックに比較コマンドやファイルの知識を持たせない。
internal sealed record RobotTrackingBlocks(
    IRobotObservationBlock Observation,
    IRobotBlock<PredictionInput, Prediction> Prediction,
    IRobotBlock<Prediction, Corrected> Correction,
    IRobotBlock<OutputInput, Kinematics?> Output)
{
    internal bool UsesCandidates => Observation.UsesCandidates;

    internal static RobotTrackingBlocks Create(RobotTrackingParts parts, bool alignNoise)
    {
        if ((parts & ~RobotTrackingParts.ErForce) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parts), "未定義のロボット追跡処理です。");
        }
        const RobotTrackingParts correctionParts =
            RobotTrackingParts.Position | RobotTrackingParts.Velocity | RobotTrackingParts.Variance;
        var correction = parts & correctionParts;
        return new RobotTrackingBlocks(
            parts.HasFlag(RobotTrackingParts.Observation) ? new ErForceObservation() : new DuckObservation(),
            parts.HasFlag(RobotTrackingParts.Prediction) ? new ErForcePrediction(alignNoise) : new DuckPrediction(alignNoise),
            correction switch
            {
                RobotTrackingParts.Control => new DuckCorrection(alignNoise),
                correctionParts => new ErForceCorrection(alignNoise),
                _ => new MixedCorrection(alignNoise, correction),
            },
            parts.HasFlag(RobotTrackingParts.Output) ? new ErForceOutput() : new HoldOutput());
    }
}

internal sealed class DuckObservation : IRobotObservationBlock
{
    /// <summary>カメラごとの候補の引継ぎと失効が必要かどうかを返す。</summary>
    public bool UsesCandidates => false;

    /// <summary>製品が実際に採用した観測を、確定した順に 1 候補へ渡す。</summary>
    public Assignment[] Run(ObservationInput input) =>
        input.Product.Select((sample, i) =>
            new Assignment(1, null, !input.ProductStarted && i == 0, null, sample)).ToArray();
}

internal sealed class HoldOutput : IRobotBlock<OutputInput, Kinematics?>
{
    /// <summary>外挿を行わず、選ばれた候補の最新の補正値を返す。</summary>
    public Kinematics? Run(OutputInput input) => input.Track?.Estimate.Read().ToWirePrecision();
}
