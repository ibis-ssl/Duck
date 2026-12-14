namespace Tracker.Core.Robots;

// 1 機体ごとに独立した状態を持つ。別カメラを主にした候補を並走させ、出力される候補の履歴だけを返す。
internal sealed class RobotTrackingPipeline(
    RobotTrackingBlocks blocks, Action<FilterTrace>? trace = null, IRobotBlockTrace? tape = null, long firstQueryNs = 0,
    bool keepHistory = true, bool preferFreshCamera = false, bool rememberPublishedPositions = false)
{
    private const long PrimaryStaleNs = 55_000_000;
    private const long AlternativeFreshNs = 20_000_000;
    private const long HandoffDurationNs = 48_000_000;
    private const double MotionDisagreementMmPerS = 150;
    private const double PositionDisagreementMm = 55;
    private bool productStarted;
    private CameraHandoff? handoff;
    private long startNs = firstQueryNs;
    private int lastFilterId;
    private readonly Dictionary<int, long> latestByCamera = [];
    private readonly List<ErForceCandidate> candidates = [];

    private static bool InDifferentMotion(ErForceCandidate old, ErForceCandidate fresh, long timeNs)
    {
        var a = old.Peek(timeNs);
        var b = fresh.Peek(timeNs);
        return double.Hypot(a.Vx - b.Vx, a.Vy - b.Vy) > MotionDisagreementMmPerS
            || double.Hypot(a.X - b.X, a.Y - b.Y) > PositionDisagreementMm;
    }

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
        // Duck 独自: 先着カメラだけが古く、別候補との予測が大きく違う場合に切替を早める。
        ErForceCandidate? source = null;
        if (preferFreshCamera && visible is not null && visible.LastPrimaryNs > 0
            && nowNs - visible.LastPrimaryNs > PrimaryStaleNs
            && sample is { } latest && latest.SourceNs > previousNs && latest.Camera != visible.Camera)
        {
            var fresh = candidates.Where(c => c.Camera == latest.Camera && c.Count >= 5
                && c.LastPrimaryNs > 0 && nowNs - c.LastPrimaryNs <= AlternativeFreshNs).Take(2).ToArray();
            if (fresh.Length == 1 && InDifferentMotion(visible, fresh[0], nowNs))
            {
                source = visible;
                visible = fresh[0];
            }
        }

        if (visible is null)
        {
            handoff = null;
            var missing = new OutputInput(nowNs, null, []);
            tape?.Write("output", missing, blocks.Output.Run(missing));
            return (null, []);
        }

        if (candidates[0] != visible)
        {
            candidates.Remove(visible);
            candidates.Insert(0, visible);
        }

        var (result, updates) = visible.Drain(nowNs);
        if (source is not null)
        {
            var previous = source.Peek(nowNs);
            handoff = new CameraHandoff(visible.Id, nowNs,
                (previous.X - result.X) * (2.0 / 3), (previous.Y - result.Y) * (2.0 / 3));
        }
        // カメラ固有の座標差が一周期で出ないよう、同じ切替先の出力位置にだけ残差を加えて短時間で消す。
        // フィルター内部の状態・速度・直後に見失った機体の新規候補には持ち越さない。
        if (handoff is { } transition && transition.CandidateId == visible.Id && nowNs - transition.StartNs < HandoffDurationNs)
        {
            var weight = 1 - (nowNs - transition.StartNs) / (double)HandoffDurationNs;
            result = result with { X = result.X + weight * transition.OffsetX, Y = result.Y + weight * transition.OffsetY };
        }
        else
        {
            handoff = null;
        }
        return (result, updates);
    }

    private readonly record struct CameraHandoff(int CandidateId, long StartNs, double OffsetX, double OffsetY);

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
