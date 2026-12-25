using FieldPoint = System.Numerics.Vector2;

namespace Tracker.Core.Robots;

/// <summary>機体候補の観測待ち行列・予測補正状態・表示履歴を管理する。</summary>
internal sealed class ErForceCandidate(int id, int camera, long timeNs, MotionEstimate estimate,
    RobotTrackingBlocks blocks, Action<FilterTrace>? trace, IRobotBlockTrace? tape, bool keepHistory,
    bool rememberPublishedPositions)
{
    // カメラごとに最後に出力された生位置。予測値や未出力の観測値は判定に使わない。
    private readonly Dictionary<int, FieldPoint>? published = rememberPublishedPositions ? [] : null;
    private readonly Queue<(RobotSample Sample, bool Switched)> waiting = [];
    private readonly List<Correction> pending = [];
    private Corrected current = new(id, camera, timeNs, estimate, 0, 0);
    private Kinematics associationPoint = estimate.Read();
    internal int Id { get; } = id;
    internal int AssociationOriginId { get; private init; } = id;
    internal int Camera { get; private set; } = camera;
    internal CandidateView View => new(Id, Camera, LastPrimaryNs, waiting.Count > 0, associationPoint);
    internal long LastNs { get; private set; } = timeNs;
    internal long LastPrimaryNs { get; private set; }
    internal int Count { get; private set; }

    internal bool IsNearPublishedPosition(RobotSample sample) =>
        published is not null && published.TryGetValue(sample.Camera, out var previous)
            && FieldPoint.Distance(previous, Metres(sample.Value)) < 0.135f;

    private static FieldPoint Metres(Kinematics value) => new((float)(value.X / 1000), (float)(value.Y / 1000));

    internal ErForceCandidate Duplicate(int newId)
    {
        var child = new ErForceCandidate(newId, Camera, LastNs, current.Estimate, blocks, trace, tape, keepHistory,
            rememberPublishedPositions)
        {
            AssociationOriginId = AssociationOriginId,
            Count = Count,
            LastPrimaryNs = LastPrimaryNs,
            associationPoint = associationPoint,
        };
        foreach (var entry in waiting)
        {
            child.waiting.Enqueue(entry);
        }
        child.pending.AddRange(pending);
        if (published is not null)
        {
            foreach (var (cameraId, position) in published)
            {
                child.published!.Add(cameraId, position);
            }
        }
        return child;
    }

    // 別候補の新規作成と違い、同じ候補を再計算するため分散などの補正結果も引き継ぐ。
    internal ErForceCandidate CopyForReplay()
    {
        var copy = Duplicate(Id);
        copy.current = current;
        return copy;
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

        var input = new PredictionInput(Id, Camera, LastNs, switched, current.Estimate, sample);
        var prediction = blocks.Prediction.Run(input);
        tape?.Write("prediction", input, prediction);
        current = blocks.Correction.Run(prediction);
        tape?.Write("correction", prediction, current);
        associationPoint = prediction.Prior.Read();
        LastNs = sample.SourceNs;
        var measured = sample with { Value = prediction.Measurement.ToWirePrecision() };
        var correction = new Correction(measured, associationPoint, current.Estimate.Read());
        // 本体は最新の一件だけを保持。近接判定時は、候補が表示された時に備えてカメラ別に一件残す。
        if (!keepHistory)
        {
            if (published is null)
            {
                pending.Clear();
            }
            else
            {
                for (var i = 0; i < pending.Count; i++)
                {
                    if (pending[i].Observation.Camera == sample.Camera)
                    {
                        pending.RemoveAt(i);
                        break;
                    }
                }
            }
        }
        pending.Add(correction);
        trace?.Invoke(new FilterTrace(Id, Camera, switched, current.Variance, prediction.Noise, correction));
    }

    /// <summary>候補が指定時刻より新しい確定または待機中の観測を持つかを確認する。</summary>
    internal bool HasObservationAfter(long timeNs) => LastNs > timeNs || waiting.Count > 0 && waiting.Last().Sample.SourceNs > timeNs;

    /// <summary>比較世界用の過去観測予測と現在予測を同じ候補から取得する。世界出力時のみ生観測履歴を確定する。</summary>
    internal RobotPoseQuery QueryRobotPose(long timeNs, bool publish)
    {
        AdvanceTo(timeNs);
        var future = ErForcePrediction.Advance(current.Estimate, (timeNs - current.UpdatedNs) * 1e-9,
            default, false, timeNs).Read();
        if (publish) Drain(timeNs);
        return new RobotPoseQuery(associationPoint, future, Camera, Count, LastNs);
    }
    // 確定済みの状態から照会時刻の出力を読む。保留中の観測や履歴を消費しない。
    internal Kinematics Peek(long nowNs) => blocks.Output.Run(new OutputInput(nowNs, current, []))!.Value;

    internal (Kinematics, IReadOnlyList<Correction>) Drain(long nowNs)
    {
        AdvanceTo(nowNs);
        var updates = pending.ToArray();
        pending.Clear();
        if (published is not null)
        {
            foreach (var update in updates)
            {
                published[update.Observation.Camera] = Metres(update.Observation.Value);
            }
        }
        var input = new OutputInput(nowNs, current, tape is null ? [] : updates.Select(u => u.Observation).ToArray());
        var result = blocks.Output.Run(input);
        tape?.Write("output", input, result);
        return (result!.Value, updates);
    }
}
