namespace Tracker.CaptureReplay;

internal readonly record struct RobotSample(long SourceNs, int Camera, Kinematics Value);

internal readonly record struct Correction(RobotSample Observation, Kinematics Prior, Kinematics Posterior);

// 1ケースにつき1台。別カメラを主にした候補を並走させ、出力される候補の履歴だけを返す。
internal sealed class RobotComparisonTracker(long startNs)
{
    private readonly Dictionary<int, long> latestByCamera = [];
    private readonly List<Candidate> candidates = [];

    internal (Kinematics? Result, IReadOnlyList<Correction> Updates) Step(long nowNs, RobotSample? sample)
    {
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
        return visible is null ? (null, []) : visible.Drain(nowNs);
    }

    private void Accept(RobotSample incoming)
    {
        var nearby = candidates.Where(c => c.Accepts(incoming)).ToArray();
        if (nearby.Length == 0)
        {
            var first = new Candidate(incoming.Camera, incoming.SourceNs, MotionEstimate.Start(incoming.Value));
            first.Apply(incoming, false);
            candidates.Add(first);
            return;
        }

        if (!nearby.Any(c => c.Camera == incoming.Camera))
        {
            // 自分が主カメラになる候補は、同じ観測を副カメラとして反映する前の状態から始める。
            var next = nearby[0].WithCamera(incoming.Camera);
            next.Apply(incoming, true);
            candidates.Add(next);
        }

        foreach (var candidate in nearby)
        {
            candidate.Apply(incoming, false);
        }
    }

    private sealed class Candidate(int camera, long timeNs, MotionEstimate estimate)
    {
        private readonly List<Correction> pending = [];
        private MotionEstimate current = estimate;
        private Kinematics associationPoint = estimate.Read();
        internal int Camera { get; } = camera;
        internal long LastNs { get; private set; } = timeNs;
        internal long LastPrimaryNs { get; private set; } = timeNs;
        internal int Count { get; private set; }

        internal bool Accepts(RobotSample sample)
        {
            if (sample.Camera != Camera && sample.SourceNs - LastPrimaryNs > 42_000_000)
            {
                return false;
            }

            var dx = sample.Value.X - associationPoint.X;
            var dy = sample.Value.Y - associationPoint.Y;
            return dx * dx + dy * dy < 500 * 500;
        }

        internal Candidate WithCamera(int cameraId) => new(cameraId, LastNs, current) { Count = Count };

        internal void Apply(RobotSample sample, bool switched)
        {
            if (sample.SourceNs < LastNs)
            {
                return;
            }

            var primary = sample.Camera == Camera;
            if (primary)
            {
                if (!switched)
                {
                    Count++;
                }

                LastPrimaryNs = sample.SourceNs;
            }

            var prior = current.Predict((sample.SourceNs - LastNs) * 1e-9, switched, sample.SourceNs);
            associationPoint = prior.Read();
            var measured = sample with { Value = sample.Value.ToWirePrecision() };
            current = prior.Correct(measured.Value, primary);
            LastNs = sample.SourceNs;
            pending.Add(new Correction(measured, associationPoint, current.Read()));
        }

        internal (Kinematics, IReadOnlyList<Correction>) Drain(long nowNs)
        {
            var result = current.Predict((nowNs - LastNs) * 1e-9, false, nowNs).Read().ToWirePrecision();
            var updates = pending.ToArray();
            pending.Clear();
            return (result, updates);
        }
    }
}
