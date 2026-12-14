namespace Tracker.Core.Robots;

// 候補を複製するときは未処理の撮影と、まだ表示していない補正の履歴も引き継ぐ。
internal sealed class ErForceCandidate(int id, int camera, long timeNs, MotionEstimate estimate,
    RobotTrackingBlocks blocks, Action<FilterTrace>? trace, IRobotBlockTrace? tape, bool keepHistory)
{
    private readonly Queue<(RobotSample Sample, bool Switched)> waiting = [];
    private readonly List<Correction> pending = [];
    private Corrected current = new(id, camera, timeNs, estimate, 0, 0);
    private Kinematics associationPoint = estimate.Read();
    internal int Id => id;
    internal int Camera { get; private set; } = camera;
    internal CandidateView View => new(id, Camera, LastPrimaryNs, waiting.Count > 0, associationPoint);
    internal long LastNs { get; private set; } = timeNs;
    internal long LastPrimaryNs { get; private set; }
    internal int Count { get; private set; }

    internal ErForceCandidate Duplicate(int newId)
    {
        var child = new ErForceCandidate(newId, Camera, LastNs, current.Estimate, blocks, trace, tape, keepHistory)
        {
            Count = Count,
            LastPrimaryNs = LastPrimaryNs,
            associationPoint = associationPoint,
        };
        foreach (var entry in waiting)
        {
            child.waiting.Enqueue(entry);
        }
        child.pending.AddRange(pending);
        return child;
    }

    internal void Enqueue(RobotSample sample, bool switched)
    {
        if (!switched && sample.Camera == Camera)
        {
            Count++;
        }

        waiting.Enqueue((sample, switched));
    }

    // 非表示の候補は次の撮影が来るまで新しい観測を確定しない。失効判定は確定済み時刻を使う。
    internal void AdvanceTo(long cutoffNs)
    {
        while (waiting.TryPeek(out var next) && next.Sample.SourceNs <= cutoffNs)
        {
            waiting.Dequeue();
            Apply(next.Sample, next.Switched);
        }
    }

    private void Apply(RobotSample sample, bool switched)
    {
        // 主カメラの切替と時刻更新は、撮影を受けた時点ではなく実際に補正する時点で行う。
        if (switched)
        {
            Camera = sample.Camera;
        }

        if (Camera == sample.Camera)
        {
            LastPrimaryNs = sample.SourceNs;
        }

        var input = new PredictionInput(id, Camera, LastNs, switched, current.Estimate, sample);
        var prediction = blocks.Prediction.Run(input);
        tape?.Write("prediction", input, prediction);
        current = blocks.Correction.Run(prediction);
        tape?.Write("correction", prediction, current);
        associationPoint = prediction.Prior.Read();
        LastNs = sample.SourceNs;
        var measured = sample with { Value = prediction.Measurement.ToWirePrecision() };
        var correction = new Correction(measured, associationPoint, current.Estimate.Read());
        // 本体で必要なのは今回観測したかだけ。非表示候補に過去の診断行を蓄積しない。
        if (!keepHistory)
        {
            pending.Clear();
        }
        pending.Add(correction);
        trace?.Invoke(new FilterTrace(id, Camera, switched, current.Variance, prediction.Noise, correction));
    }

    // 確定済みの状態から照会時刻の出力を読む。保留中の観測や履歴を消費しない。
    internal Kinematics Peek(long nowNs) => blocks.Output.Run(new OutputInput(nowNs, current, []))!.Value;

    internal (Kinematics, IReadOnlyList<Correction>) Drain(long nowNs)
    {
        AdvanceTo(nowNs);
        var updates = pending.ToArray();
        pending.Clear();
        var input = new OutputInput(nowNs, current, tape is null ? [] : updates.Select(u => u.Observation).ToArray());
        var result = blocks.Output.Run(input);
        tape?.Write("output", input, result);
        return (result!.Value, updates);
    }
}
