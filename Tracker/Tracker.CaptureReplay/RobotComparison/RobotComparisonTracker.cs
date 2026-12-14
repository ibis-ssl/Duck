namespace Tracker.CaptureReplay;

internal readonly record struct RobotSample(long SourceNs, int Camera, Kinematics Value);

internal readonly record struct Correction(RobotSample Observation, Kinematics Prior, Kinematics Posterior);

internal readonly record struct FilterTrace(
    int Filter, int Primary, bool Switched, double Variance, ProcessNoise Noise, Correction Update);

// 1ケースにつき1台。別カメラを主にした候補を並走させ、出力される候補の履歴だけを返す。
internal sealed class RobotComparisonTracker(RobotComparisonMode mode, Action<FilterTrace>? trace)
{
    private Candidate? single;
    private long startNs;
    private int lastFilterId;
    private readonly Dictionary<int, long> latestByCamera = [];
    private readonly List<Candidate> candidates = [];

    internal (Kinematics? Result, IReadOnlyList<Correction> Updates) Step(
        long nowNs, RobotSample? sample, IReadOnlyList<RobotSample> duckObservations)
    {
        if (!mode.Uses(RobotParts.Observation))
        {
            // 同じ製品の採用列を各構成に一度ずつ渡す。ここで再選別しない。
            foreach (var observation in duckObservations)
            {
                single ??= NewTrack(observation);
                single.Enqueue(observation, false);
            }

            return single is null ? (null, []) : single.Drain(nowNs);
        }

        if (startNs == 0)
        {
            startNs = nowNs;
        }

        // 候補を一件ずつ除く。最後に残った安定候補だけ保持時間が延びる。
        for (var i = 0; i < candidates.Count;)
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

        if (sample is { } incoming && incoming.SourceNs > latestByCamera.GetValueOrDefault(incoming.Camera))
        {
            latestByCamera[incoming.Camera] = incoming.SourceNs;
            Accept(incoming);
        }

        var visible = candidates.Find(c => nowNs - startNs <= 500_000_000 || c.Count >= 5);
        if (visible is null)
        {
            return (null, []);
        }

        if (candidates[0] != visible)
        {
            candidates.Remove(visible);
            candidates.Insert(0, visible);
        }

        return visible.Drain(nowNs);
    }

    private Candidate NewTrack(RobotSample sample) => new(
        ++lastFilterId, sample.Camera, sample.SourceNs, MotionEstimate.Start(sample.Value), mode, trace);

    private void Accept(RobotSample incoming)
    {
        // カメラごとに一候補を更新する。主カメラがまだなければ最も近い候補を引き継ぐ。
        var selected = new Dictionary<int, Candidate>();
        Candidate? nearest = null;
        var minimum = 0.5f;
        foreach (var candidate in candidates)
        {
            candidate.AdvanceTo(incoming.SourceNs);
            var distance = candidate.DistanceMetres(incoming);
            if (distance > 0.5f || !candidate.AcceptsCamera(incoming))
            {
                continue;
            }

            if (distance < minimum)
            {
                nearest = candidate;
                minimum = distance;
            }

            // 本家の同一 ID の競合時の挙動。0 番は先頭、それ以外は末尾の適格候補を採る。
            if (candidate.Camera != 0 || !selected.ContainsKey(candidate.Camera))
            {
                selected[candidate.Camera] = candidate;
            }
        }

        // 500 mm ちょうどはカメラ別の候補には残るが、全体の引継ぎ先にはならない。
        if (nearest is null || !selected.ContainsKey(incoming.Camera))
        {
            selected.Remove(incoming.Camera);
            var candidate = nearest is null ? NewTrack(incoming) : nearest.WithCamera(++lastFilterId, incoming.Camera);
            candidate.Enqueue(incoming, nearest is not null);
            candidates.Add(candidate);
        }

        foreach (var candidate in selected.Values)
        {
            candidate.Enqueue(incoming, false);
        }
    }

    private sealed class Candidate(int id, int camera, long timeNs, MotionEstimate estimate,
        RobotComparisonMode mode, Action<FilterTrace>? trace)
    {
        private readonly Queue<(RobotSample Sample, bool Switched)> waiting = [];
        private readonly List<Correction> pending = [];
        private MotionEstimate current = estimate;
        private Kinematics associationPoint = estimate.Read();
        internal int Camera { get; } = camera;
        internal long LastNs { get; private set; } = timeNs;
        internal long LastPrimaryNs { get; private set; } = timeNs;
        internal int Count { get; private set; }

        internal bool AcceptsCamera(RobotSample sample) =>
            waiting.Count == 0 && (sample.Camera == Camera || sample.SourceNs - LastPrimaryNs <= 42_000_000);

        internal float DistanceMetres(RobotSample sample)
        {
            // 距離判定はメートル系の単精度で行う。500 mm 近傍で mm 系の倍精度と判定が変わる。
            var dx = (float)(sample.Value.X / 1000) - (float)(associationPoint.X / 1000);
            var dy = (float)(sample.Value.Y / 1000) - (float)(associationPoint.Y / 1000);
            return MathF.Sqrt(dx * dx + dy * dy);
        }

        internal Candidate WithCamera(int newId, int cameraId)
        {
            var child = new Candidate(newId, cameraId, LastNs, current, mode, trace) { Count = Count };
            child.pending.AddRange(pending);
            return child;
        }

        internal void Enqueue(RobotSample sample, bool switched)
        {
            if (sample.Camera == Camera)
            {
                if (!switched)
                {
                    Count++;
                }

                LastPrimaryNs = sample.SourceNs;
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
            var seconds = (sample.SourceNs - LastNs) * 1e-9;
            var switchNoise = switched && !mode.Aligned;
            var noise = ProcessNoise.ForStep(seconds, 4000, switchNoise ? 20 : 0);
            var (prior, measurement) = current.Predict(seconds, noise, switchNoise, sample.SourceNs,
                mode.Uses(RobotParts.Prediction)).Align(sample.Value);
            associationPoint = prior.Read();
            var measured = sample with { Value = measurement.ToWirePrecision() };
            var primary = mode.Aligned || sample.Camera == Camera;
            var sigma = primary ? 4d : 20d;
            current = prior.Correct(measurement, sigma, primary ? 0.01 : 0.03, seconds, mode);
            LastNs = sample.SourceNs;
            var correction = new Correction(measured, associationPoint, current.Read());
            pending.Add(correction);
            trace?.Invoke(new FilterTrace(id, Camera, switched, sigma * sigma, noise, correction));
        }

        internal (Kinematics, IReadOnlyList<Correction>) Drain(long nowNs)
        {
            AdvanceTo(nowNs);
            var output = mode.Uses(RobotParts.Output)
                ? current.Predict((nowNs - LastNs) * 1e-9, default, false, nowNs)
                : current;
            var result = output.Read().ToWirePrecision();
            var updates = pending.ToArray();
            pending.Clear();
            return (result, updates);
        }
    }
}
