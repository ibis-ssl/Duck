namespace Tracker.Core.Robots;

/// <summary>世界照会で選ばれた機体候補の過去観測予測と現在予測（SSL座標・mm・rad）。</summary>
/// <param name="Past">最後の観測直前の予測キャッシュ。</param>
/// <param name="Future">補正基点から照会時刻へ進めた非永久予測。</param>
/// <param name="CameraId">選択候補の主カメラ。</param>
/// <param name="ObservationCount">主カメラで受理した観測数。</param>
/// <param name="LastNs">最後に適用した観測時刻（ns）。</param>
internal readonly record struct RobotPoseQuery(Kinematics Past, Kinematics Future, int CameraId, int ObservationCount, long LastNs);

/// <summary>比較専用の機体観測受付と時刻診断を区別する。</summary>
internal enum WorldRobotObservationAcceptance
{
    /// <summary>同じカメラの受理時計に対して古い、または別パケットの同時刻である。</summary>
    RejectedCameraClock,
    /// <summary>候補に未来の観測がない状態で受理する。</summary>
    Accepted,
    /// <summary>候補に新しい確定・待機観測がある状態でも、固定元の到着順に従って受理する。</summary>
    AcceptedReferenceReversal,
}

/// <summary>一機体ごとのカメラ別候補、観測関連付けと出力選択を管理する。</summary>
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
    private readonly Dictionary<int, CameraSamples> latestByCamera = [];
    private readonly List<ErForceCandidate> candidates = [];

    internal RobotTrackingPipeline CopyForReplay()
    {
        var copy = new RobotTrackingPipeline(blocks, trace, tape, startNs, keepHistory, preferFreshCamera,
            rememberPublishedPositions)
        {
            productStarted = productStarted,
            handoff = handoff,
            lastFilterId = lastFilterId,
        };
        foreach (var (camera, samples) in latestByCamera)
        {
            copy.latestByCamera.Add(camera, samples);
        }
        foreach (var candidate in candidates)
        {
            copy.candidates.Add(candidate.CopyForReplay());
        }
        return copy;
    }

    private static bool InDifferentMotion(ErForceCandidate old, ErForceCandidate fresh, long timeNs)
    {
        var a = old.Peek(timeNs);
        var b = fresh.Peek(timeNs);
        return double.Hypot(a.Vx - b.Vx, a.Vy - b.Vy) > MotionDisagreementMmPerS
            || double.Hypot(a.X - b.X, a.Y - b.Y) > PositionDisagreementMm;
    }

    private const long StableLifetimeNs = 1_000_000_000;
    private const long InitialLifetimeNs = 200_000_000;

    internal Kinematics? Project(long nowNs, int? desiredCamera = null)
    {
        if (blocks.UsesCandidates && candidates.Count == 1 && handoff is null &&
            candidates[0] is { Count: >= 5 } c && !c.View.HasFuture && nowNs >= c.LastNs)
            return nowNs - c.LastNs <= StableLifetimeNs ? c.Peek(nowNs) : null;

        // 複数候補・未処理観測・カメラ移行は通常の選別を使うが、次の観測に予測結果を戻さない。
        var copy = CopyForReplay();
        copy.Expire(nowNs);
        // 周期出力では希望カメラの候補を読んでも、受信側の候補順序は変更しない。
        if (desiredCamera is int camera)
        {
            var preferred = copy.candidates.Find(c => c.Camera == camera &&
                (nowNs - copy.startNs <= 500_000_000 || c.Count >= 5));
            if (preferred is not null)
                return preferred.Drain(nowNs).Item1;
        }
        return copy.Step(nowNs, null, []).Result;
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
            var lifetimeNs = candidates.Count == 1 && candidate.Count >= 5 ? StableLifetimeNs : InitialLifetimeNs;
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

    /// <summary>通常の観測関連付け、候補選択、出力照会を一度進める。</summary>
    internal (Kinematics? Result, IReadOnlyList<Correction> Updates) Step(
        long nowNs, RobotSample? sample, IReadOnlyList<RobotSample> duckObservations)
    {
        var useEr = blocks.UsesCandidates;
        var (cameraSamples, previousNs) = Associate(nowNs, sample, duckObservations);
        var visible = candidates.Find(c => !useEr || nowNs - startNs <= 500_000_000 || c.Count >= 5);
        // Duck 独自: 先着カメラだけが古く、同じ観測の関連付けから分かれた別候補との予測が大きく違う場合に切替を早める。
        ErForceCandidate? source = null;
        if (preferFreshCamera && visible is not null && visible.LastPrimaryNs > 0
            && nowNs - visible.LastPrimaryNs > PrimaryStaleNs
            && sample is { } latest && latest.SourceNs > previousNs && latest.Camera != visible.Camera)
        {
            var fresh = candidates.Where(c => c.Camera == latest.Camera && c.Count >= 5
                && c.AssociationOriginId == visible.AssociationOriginId
                && c.LastPrimaryNs > 0 && nowNs - c.LastPrimaryNs <= AlternativeFreshNs).Take(2).ToArray();
            if (fresh.Length == 1 && CanTrustHandoff(visible, fresh[0], cameraSamples, latest)
                && InDifferentMotion(visible, fresh[0], nowNs))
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

    /// <summary>観測候補の関連付けと待ち行列への追加を、出力候補の選択から分離する。</summary>
    private (CameraSamples Previous, long PreviousNs) Associate(long nowNs, RobotSample? sample, IReadOnlyList<RobotSample> duckObservations, bool samePacketRepeat = false)
    {
        var useEr = blocks.UsesCandidates;
        if (startNs == 0)
        {
            startNs = nowNs;
        }

        var cameraSamples = sample is { } packet ? latestByCamera.GetValueOrDefault(packet.Camera) : default;
        var previousNs = cameraSamples.Latest.SourceNs;
        if (useEr && sample is { } incoming && (incoming.SourceNs > previousNs || samePacketRepeat && incoming.SourceNs == previousNs))
        {
            latestByCamera[incoming.Camera] = new CameraSamples(incoming, cameraSamples.Latest);
            foreach (var candidate in candidates)
            {
                candidate.AdvanceTo(incoming.SourceNs);
            }
        }

        var input = new ObservationInput(sample, previousNs, lastFilterId + 1, productStarted,
            useEr ? candidates.Select(c => c.View).ToArray() : null, duckObservations);
        var assignments = samePacketRepeat && blocks.Observation is ErForceObservation er
            ? er.Run(input, true) : blocks.Observation.Run(input);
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

        return (cameraSamples, previousNs);
    }

    /// <summary>比較専用の機体観測をカメラ別受理時計で検査し、固定元の到着順を保って関連付ける。</summary>
    internal WorldRobotObservationAcceptance ObserveForWorld(RobotSample sample, bool samePacketRepeat = false)
    {
        var previousNs = latestByCamera.GetValueOrDefault(sample.Camera).Latest.SourceNs;
        if (sample.SourceNs < previousNs || !samePacketRepeat && sample.SourceNs == previousNs)
            return WorldRobotObservationAcceptance.RejectedCameraClock;

        var reversesCandidateClock = candidates.Any(candidate => candidate.HasObservationAfter(sample.SourceNs));
        Associate(sample.SourceNs, sample, [], samePacketRepeat);
        return reversesCandidateClock ? WorldRobotObservationAcceptance.AcceptedReferenceReversal
            : WorldRobotObservationAcceptance.Accepted;
    }

    /// <summary>成熟条件を満たす希望カメラの候補、なければ成熟条件を満たす既存の先頭候補を選ぶ。世界公開時は候補の確定時刻が照会時刻より新しい場合に除外する。選んだ候補を先頭に移して照会する。</summary>
    internal (RobotPoseQuery? Pose, bool Reversed) QueryForWorld(long queryNs, int? preferredCamera, int minimumObservations, bool publish)
    {
        var eligible = candidates.Where(candidate => candidate.Count >= minimumObservations);
        var candidate = preferredCamera is int camera ? eligible.FirstOrDefault(c => c.Camera == camera) : null;
        candidate ??= eligible.FirstOrDefault();
        if (candidate is null) return (null, false);
        if (publish && candidate.LastNs > queryNs) return (null, true);
        if (candidates[0] != candidate)
        {
            candidates.Remove(candidate);
            candidates.Insert(0, candidate);
        }
        return (candidate.QueryRobotPose(queryNs, publish), false);
    }

    private static bool CanTrustHandoff(ErForceCandidate current, ErForceCandidate next,
        CameraSamples samples, RobotSample latest)
    {
        // 現候補が位置と速度の両方で生観測と合うなら、副候補だけの補正による食い違いと扱う。
        var old = current.Peek(latest.SourceNs);
        var oldFits = double.Hypot(latest.Value.X - old.X, latest.Value.Y - old.Y) <= PositionDisagreementMm
            && SupportsMotion(samples, latest, old, MotionDisagreementMmPerS);
        return !oldFits && SupportsMotion(samples, latest, next.Peek(latest.SourceNs),
            PositionDisagreementMm * 1e9 / HandoffDurationNs);
    }

    private static bool SupportsMotion(CameraSamples samples, RobotSample latest, Kinematics estimate, double toleranceMmPerSecond)
    {
        // 直近の連続した撮影2区間で、候補の速度が示す移動と実測の移動が整合することを確認する。
        return samples.Previous.SourceNs > 0 && SupportsSegment(samples.Previous, samples.Latest)
            && SupportsSegment(samples.Latest, latest);

        bool SupportsSegment(RobotSample from, RobotSample to)
        {
            var elapsed = to.SourceNs - from.SourceNs;
            if (elapsed <= 0 || elapsed >= HandoffDurationNs)
            {
                return false;
            }

            var seconds = elapsed / 1e9;
            var moveError = double.Hypot(to.Value.X - from.Value.X - estimate.Vx * seconds,
                to.Value.Y - from.Value.Y - estimate.Vy * seconds);
            return moveError <= toleranceMmPerSecond * seconds;
        }
    }

    private readonly record struct CameraSamples(RobotSample Latest, RobotSample Previous);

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
