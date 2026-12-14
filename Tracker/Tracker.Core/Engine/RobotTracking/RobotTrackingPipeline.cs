namespace Tracker.Core.Robots;

// 1 機体ごとに独立した状態を持つ。別カメラを主にした候補を並走させ、出力される候補の履歴だけを返す。
internal sealed class RobotTrackingPipeline(
    RobotTrackingBlocks blocks, Action<FilterTrace>? trace = null, IRobotBlockTrace? tape = null, long firstQueryNs = 0,
    bool keepHistory = true, bool rememberPublishedPositions = false)
{
    private bool productStarted;
    private long startNs = firstQueryNs;
    private int lastFilterId;
    private readonly Dictionary<int, long> latestByCamera = [];
    private readonly List<ErForceCandidate> candidates = [];

    internal bool HasCandidates => candidates.Count != 0;

    internal bool IsNearPublishedPosition(RobotSample sample)
    {
        foreach (var candidate in candidates)
        {
            if (candidate.IsNearPublishedPosition(sample))
            {
                return true;
            }
        }
        return false;
    }

    internal void Expire(long nowNs)
    {
        // 候補を一件ずつ除く。最後に残った安定候補だけ保持時間が延びる。
        for (var i = 0; blocks.UsesCandidates && i < candidates.Count;)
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
    }

    internal (Kinematics? Result, IReadOnlyList<Correction> Updates) Step(
        long nowNs, RobotSample? sample, IReadOnlyList<RobotSample> duckObservations)
    {
        var useEr = blocks.UsesCandidates;
        if (startNs == 0)
        {
            startNs = nowNs;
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
        var assignments = blocks.Observation.Run(input);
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
            tape?.Write("output", missing, blocks.Output.Run(missing));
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
            : new ErForceCandidate(assignment.Filter, incoming.Camera, incoming.SourceNs,
                MotionEstimate.Start(incoming.Value), blocks, trace, tape, keepHistory, rememberPublishedPositions);
        candidates.Add(candidate);
    }
}
