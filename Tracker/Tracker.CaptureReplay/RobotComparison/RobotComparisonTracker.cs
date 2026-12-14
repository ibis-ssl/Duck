namespace Tracker.CaptureReplay;

internal readonly record struct RobotSample(long SourceNs, int Camera, Kinematics Value);

internal readonly record struct Correction(RobotSample Observation, Kinematics Prior, Kinematics Posterior);

internal readonly record struct FilterTrace(
    int Filter, int Primary, bool Switched, double Variance, ProcessNoise Noise, Correction Update);

// 1ケースにつき1台。別カメラを主にした候補を並走させ、出力される候補の履歴だけを返す。
internal sealed class RobotComparisonTracker(RobotComparisonMode mode, Action<FilterTrace>? trace, RobotBlockTape? tape)
{
    private bool productStarted;
    private long startNs;
    private int lastFilterId;
    private readonly Dictionary<int, long> latestByCamera = [];
    private readonly List<Candidate> candidates = [];

    internal (Kinematics? Result, IReadOnlyList<Correction> Updates) Step(
        long nowNs, RobotSample? sample, IReadOnlyList<RobotSample> duckObservations)
    {
        var useEr = mode.Uses(RobotParts.Observation);
        if (startNs == 0)
        {
            startNs = nowNs;
        }

        // 候補を一件ずつ除く。最後に残った安定候補だけ保持時間が延びる。
        for (var i = 0; useEr && i < candidates.Count;)
        {
            var candidate = candidates[i];
            var lifetimeNs = candidates.Count == 1 && candidate.Count >= 5 ? 1_000_000_000 : 200_000_000;
            if (nowNs - candidate.LastNs > lifetimeNs)
            {
                candidates.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }

        var previousNs = sample is { } packet ? latestByCamera.GetValueOrDefault(packet.Camera) : 0;
        if (useEr && sample is { } incoming && incoming.SourceNs > previousNs)
        {
            latestByCamera[incoming.Camera] = incoming.SourceNs;
            foreach (var candidate in candidates)
            {
                candidate.AdvanceTo(incoming.SourceNs);
            }
        }

        var input = new ObservationInput(sample, previousNs, lastFilterId + 1, productStarted,
            useEr ? candidates.Select(c => c.View).ToArray() : null, duckObservations);
        var assignments = RobotComparisonBlocks.Select(input, mode);
        tape?.Write("observation", input, assignments);
        productStarted |= duckObservations.Count > 0;
        // 先に複製してから、割当順に今回の撮影を加える。複製先へ今回分を二重に引き継がない。
        foreach (var assignment in assignments)
        {
            if (assignment.Create)
            {
                CreateCandidate(assignment);
            }
        }

        foreach (var assignment in assignments)
        {
            var target = candidates.First(c => c.Id == assignment.Filter);
            target.Enqueue(assignment.Sample, assignment.Parent.HasValue);
        }

        var visible = candidates.Find(c => !useEr || nowNs - startNs <= 500_000_000 || c.Count >= 5);
        if (visible is null)
        {
            var missing = new OutputInput(nowNs, null, []);
            tape?.Write("output", missing, RobotComparisonBlocks.Output(missing, mode));
            return (null, []);
        }

        if (candidates[0] != visible)
        {
            candidates.Remove(visible);
            candidates.Insert(0, visible);
        }

        return visible.Drain(nowNs);
    }

    private void CreateCandidate(Assignment assignment)
    {
        var incoming = assignment.Sample;
        lastFilterId = assignment.Filter;
        var candidate = assignment.Parent is { } parent
            ? candidates.First(c => c.Id == parent).Duplicate(assignment.Filter)
            : new Candidate(assignment.Filter, incoming.Camera, incoming.SourceNs,
                MotionEstimate.Start(incoming.Value), mode, trace, tape);
        candidates.Add(candidate);
    }

    private sealed class Candidate(int id, int camera, long timeNs, MotionEstimate estimate,
        RobotComparisonMode mode, Action<FilterTrace>? trace, RobotBlockTape? tape)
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

        internal Candidate Duplicate(int newId)
        {
            var child = new Candidate(newId, Camera, LastNs, current.Estimate, mode, trace, tape)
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
            var prediction = RobotComparisonBlocks.Predict(input, mode);
            tape?.Write("prediction", input, prediction);
            current = RobotComparisonBlocks.Correct(prediction, mode);
            tape?.Write("correction", prediction, current);
            associationPoint = prediction.Prior.Read();
            LastNs = sample.SourceNs;
            var measured = sample with { Value = prediction.Measurement.ToWirePrecision() };
            var correction = new Correction(measured, associationPoint, current.Estimate.Read());
            pending.Add(correction);
            trace?.Invoke(new FilterTrace(id, Camera, switched, current.Variance, prediction.Noise, correction));
        }

        internal (Kinematics, IReadOnlyList<Correction>) Drain(long nowNs)
        {
            AdvanceTo(nowNs);
            var updates = pending.ToArray();
            pending.Clear();
            var input = new OutputInput(nowNs, current, tape is null ? [] : updates.Select(u => u.Observation).ToArray());
            var result = RobotComparisonBlocks.Output(input, mode);
            tape?.Write("output", input, result);
            return (result!.Value, updates);
        }
    }
}
