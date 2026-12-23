using XY = System.Numerics.Vector2;
using Tracker.Core;

namespace Tracker.CaptureReplay;

// 推定速度の誤差が一番小さくなる参照時刻のずれを求める。正なら遅れ。CPU 時間ではない。
internal sealed class Cm4MatchScores(bool cameraCoverage = false)
{
    private const int Zero = 36; // -144 ms ～ +96 ms の 4 ms 刻み
    private const int MinLag = -16;
    private const int MaxLag = 32;
    private readonly Pair all = new();
    private readonly Pair start = new();
    private readonly Pair brake = new();
    private readonly Pair turn = new();
    private readonly Pair stopped = new();
    private readonly Pair opposed = new();
    private readonly CoverageScore[]? byCamera = cameraCoverage
        ? Enum.GetValues<Cm4MatchCameraGaps.Phase>().Select(_ => new CoverageScore()).ToArray() : null;
    private readonly Pair firstOutputAtOnset = new();
    private readonly Pair? firstOutputAtOnsetWithMovingCommand = cameraCoverage ? new() : null;
    private int primaryMissingOnsets;
    private int primaryMissingOnsetsWithMovingCommand;
    private double alignedError;
    private double earlyError;
    private double unalignedError;
    private double motionEnergy;
    private int anchors;
    private int scored;
    private int scoredWithCommand;
    private int scoredWithCommandEffect;
    private int excluded;
    private int steps;
    private int stepsOver100Baseline;
    private int stepsOver100Controlled;
    private int slowMotionSamples;
    private long peakFalseMotionBaseline;
    private long peakFalseMotionControlled;

    internal readonly record struct Onsets(int Count, int WithMovingCommand);

    internal void CountOnsets(Onsets value)
    {
        primaryMissingOnsets += value.Count;
        primaryMissingOnsetsWithMovingCommand += value.WithMovingCommand;
    }

    internal sealed class Robot
    {
        internal SimulatorReference Reference { get; } = new();
        internal long PreviousNs;
        internal XY PreviousBaseline;
        internal XY PreviousControlled;
        internal long? StillSince;
        internal long? FalseMotionBaseline;
        internal long? FalseMotionControlled;
    }

    internal void Add(Robot robot, long at, double? goal, TrackedRobotState baseline, TrackedRobotState controlled,
        SSL_DetectionRobot? raw, Cm4MatchCameraGaps.Evidence evidence = default, Onsets onsets = default,
        bool commandBetweenOutputs = false)
    {
        var consecutive = robot.PreviousNs != 0 && at - robot.PreviousNs is > 0 and <= 40_000_000;
        var a = new Estimate(baseline, consecutive ? robot.PreviousBaseline : null);
        var b = new Estimate(controlled, consecutive ? robot.PreviousControlled : null);
        // 物理位置の欠測や実際の再配置で採点できない区間も含め、出力そのものの飛びを別に残す。
        if (consecutive)
        {
            steps++;
            if (XY.Distance(a.Position, robot.PreviousBaseline) > 100) stepsOver100Baseline++;
            if (XY.Distance(b.Position, robot.PreviousControlled) > 100) stepsOver100Controlled++;
        }
        (robot.PreviousNs, robot.PreviousBaseline, robot.PreviousControlled) = (at, a.Position, b.Position);

        var camera = byCamera?[(int)evidence.Phase];
        if (camera is not null)
        {
            camera.CountOutput(evidence);
        }

        Span<XY> window = stackalloc XY[61];
        if (!robot.Reference.Fill(at - Zero * 4_000_000L, window))
        {
            robot.StillSince = null;
            excluded++;
            return;
        }
        scored++;
        if (goal.HasValue) scoredWithCommand++;
        HasPairedCommand |= goal.HasValue || (consecutive && commandBetweenOutputs);
        // 同一撮影・設定に対し、速度指令だけが異なる対の実出力で判定する。
        // 指令が失効しても、すでに更新された推定状態には差が残る。
        var commandEffect = a.Position != b.Position || a.Velocity != b.Velocity;
        if (commandEffect) scoredWithCommandEffect++;
        var before = Velocity(window, Zero - 20);
        var after = Velocity(window, Zero + 20);
        var velocity = Velocity(window, Zero);
        var speed = velocity.Length();
        if (speed >= 300 && raw is not null)
        {
            // 速度推定を使わず、撮影位置と機体位置が同じ時計に載ったかを検査する。
            var seen = new XY(raw.X, raw.Y);
            alignedError += XY.DistanceSquared(seen, window[Zero]);
            earlyError += XY.DistanceSquared(seen, (window[Zero - 7] + window[Zero - 8]) / 2);
            motionEnergy += speed * speed;
            unalignedError += XY.DistanceSquared(seen, (window[Zero + 7] + window[Zero + 8]) / 2);
            anchors++;
        }
        var initialSpeed = before.Length();
        var finalSpeed = after.Length();
        all.Add(a, b, window);
        camera?.Add(a, b, window, initialSpeed < 100 && finalSpeed >= 250, goal, commandEffect);
        if (onsets.Count > 0 && evidence.Phase == Cm4MatchCameraGaps.Phase.PrimaryMissing)
        {
            firstOutputAtOnset.Add(a, b, window);
            if (onsets.WithMovingCommand > 0)
            {
                firstOutputAtOnsetWithMovingCommand?.Add(a, b, window);
                HasPairedCommand = true;
            }
        }
        if (initialSpeed < 100 && finalSpeed >= 250)
        {
            start.Add(a, b, window);
        }
        if (initialSpeed - finalSpeed >= 250)
        {
            brake.Add(a, b, window);
        }
        if (initialSpeed >= 200 && finalSpeed >= 200 && XY.Dot(before, after) < 0.8660254f * initialSpeed * finalSpeed)
        {
            turn.Add(a, b, window);
        }
        if (initialSpeed >= 200 && speed <= 60 && finalSpeed <= 60)
        {
            stopped.Add(a, b, window);
        }

        // 速度指令に反して実際に動いていない区間。接触による拘束とは断定しない。
        if (speed > 80 || goal is not >= 400)
        {
            robot.StillSince = null;
            return;
        }
        if (!consecutive || robot.StillSince is null)
        {
            robot.StillSince = at;
            robot.FalseMotionBaseline = robot.FalseMotionControlled = null;
        }
        slowMotionSamples++;
        MeasureError(a, ref robot.FalseMotionBaseline, ref peakFalseMotionBaseline);
        MeasureError(b, ref robot.FalseMotionControlled, ref peakFalseMotionControlled);
        if (at - robot.StillSince >= 120_000_000)
        {
            opposed.Add(a, b, window);
        }

        // 120 ms 未満の発進直後も含め、速度誤差が 80 mm/s を超え続けた観測幅（単発は 0）。
        void MeasureError(Estimate estimate, ref long? since, ref long peak)
        {
            if (XY.Distance(estimate.Velocity, velocity) <= 80)
            {
                since = null;
                return;
            }
            since ??= at;
            peak = Math.Max(peak, at - since.Value);
        }
    }

    internal void CountMissingControlled(Cm4MatchCameraGaps.Evidence evidence) =>
        byCamera?[(int)evidence.Phase].CountMissingControlled(evidence);

    internal void CountMissingBaseline(int count)
    {
        if (byCamera is { } entries)
        {
            // 基準の出力がなければ、その時点の主カメラは確認できない。
            entries[(int)Cm4MatchCameraGaps.Phase.Unknown].OnlyControlled += count;
        }
    }

    internal bool HasScoredCommandEffect => scoredWithCommandEffect > 0;

    // 指令付きの比較が成立したかは、二方式が異なる結果を出したかとは別。
    // 発進区間を覆った指令は、初回出力の時点では失効している場合もある。
    internal bool HasPairedCommand { get; private set; }

    // 動いている機体で前後 30 ms より今が近く、差が物理演算 1 周期未満であること。
    internal bool HasMotion => anchors >= 20 && alignedError < Math.Min(earlyError, unalignedError)
        && Math.Sqrt(alignedError / motionEnergy) < 0.008;

    internal object Result() => new
    {
        scored, scoredWithCommand, scoredWithCommandEffect, excluded, anchors,
        allOutputSteps = new { steps, over100Baseline = stepsOver100Baseline, over100Controlled = stepsOver100Controlled },
        slowDespiteCommand = new
        {
            samples = slowMotionSamples,
            longestBaselineErrorMs = slowMotionSamples == 0 ? (double?)null : Math.Round(peakFalseMotionBaseline / 1e6, 3),
            longestControlledErrorMs = slowMotionSamples == 0 ? (double?)null : Math.Round(peakFalseMotionControlled / 1e6, 3),
        },
        alignedRmsMm = anchors == 0 ? (double?)null : Math.Round(Math.Sqrt(alignedError / anchors), 3),
        equivalentTimeMs = anchors == 0 ? (double?)null : Math.Round(Math.Sqrt(alignedError / motionEnergy) * 1000, 3),
        earlyRmsMm = anchors == 0 ? (double?)null : Math.Round(Math.Sqrt(earlyError / anchors), 3),
        unalignedRmsMm = anchors == 0 ? (double?)null : Math.Round(Math.Sqrt(unalignedError / anchors), 3),
        all = all.Summary(), start = start.Summary(), brake = brake.Summary(), turn = turn.Summary(),
        stop = stopped.Summary(), opposed = opposed.Summary(),
    };

    internal object CameraResult()
    {
        var entries = byCamera!;
        return new
        {
            unknown = entries[(int)Cm4MatchCameraGaps.Phase.Unknown].Result(),
            bothFresh = entries[(int)Cm4MatchCameraGaps.Phase.BothFresh].Result(),
            primaryMissing = entries[(int)Cm4MatchCameraGaps.Phase.PrimaryMissing].Result(new
            {
                confirmed = primaryMissingOnsets,
                withMovingCommand = primaryMissingOnsetsWithMovingCommand,
                firstOutput = firstOutputAtOnset.Summary(),
                firstOutputWithMovingCommand = firstOutputAtOnsetWithMovingCommand!.Summary(),
            }),
            secondaryMissing = entries[(int)Cm4MatchCameraGaps.Phase.SecondaryMissing].Result(),
            bothMissing = entries[(int)Cm4MatchCameraGaps.Phase.BothMissing].Result(),
            primaryReturned = entries[(int)Cm4MatchCameraGaps.Phase.PrimaryReturned].Result(),
        };
    }

    private sealed class CoverageScore
    {
        private readonly Pair all = new();
        private readonly Pair start = new();
        private int paired;
        private int onlyBaseline;
        internal int OnlyControlled { get; set; }
        private int otherSelected;
        private int scoredWithFreshCommand;
        private int startsWithMovingCommand;
        private int scoredCommandEffect;
        private long? maxPrimaryAgeNs;
        private long? maxCorrectionAgeNs;

        internal void CountOutput(Cm4MatchCameraGaps.Evidence evidence)
        {
            paired++;
            CountSource(evidence);
        }

        internal void CountMissingControlled(Cm4MatchCameraGaps.Evidence evidence)
        {
            onlyBaseline++;
            CountSource(evidence);
        }

        private void CountSource(Cm4MatchCameraGaps.Evidence evidence)
        {
            if (evidence.OtherSelected)
            {
                otherSelected++;
            }
            maxPrimaryAgeNs = Max(maxPrimaryAgeNs, evidence.PrimaryAgeNs);
            maxCorrectionAgeNs = Max(maxCorrectionAgeNs, evidence.CorrectionAgeNs);

            static long? Max(long? previous, long? age) =>
                age.HasValue && (!previous.HasValue || age.Value > previous.Value) ? age : previous;
        }

        internal void Add(Estimate a, Estimate b, ReadOnlySpan<XY> window, bool starting, double? goal, bool commandEffect)
        {
            if (goal.HasValue) scoredWithFreshCommand++;
            if (commandEffect) scoredCommandEffect++;
            if (starting && goal is >= 400) startsWithMovingCommand++;
            all.Add(a, b, window);
            if (starting)
            {
                start.Add(a, b, window);
            }
        }

        internal object Result(object? onsets = null)
        {
            var result = new Dictionary<string, object?>
            {
                ["paired"] = paired, ["onlyBaseline"] = onlyBaseline, ["onlyControlled"] = OnlyControlled,
                ["otherSelected"] = otherSelected, ["scoredWithFreshCommand"] = scoredWithFreshCommand,
                ["startsWithMovingCommand"] = startsWithMovingCommand, ["scoredCommandEffect"] = scoredCommandEffect,
                ["maxSelectedPrimaryAgeMs"] = Milliseconds(maxPrimaryAgeNs),
                ["maxCorrectionAgeMs"] = Milliseconds(maxCorrectionAgeNs),
                ["all"] = all.Summary(), ["start"] = start.Summary(),
            };
            if (onsets is not null)
            {
                result["onsets"] = onsets;
            }
            return result;
        }

        private static double? Milliseconds(long? ns) => ns.HasValue ? Math.Round(ns.Value / 1e6, 3) : null;
    }

    private static XY Velocity(ReadOnlySpan<XY> window, int index) =>
        (window[index + 4] - window[index - 4]) / .032f;

    private readonly struct Estimate(TrackedRobotState robot, XY? previous)
    {
        internal readonly XY Position = new((float)robot.XMm, (float)robot.YMm);
        internal readonly XY Velocity = new((float)robot.VXMmPerS, (float)robot.VYMmPerS);
        internal readonly XY? Last = previous;
    }

    private sealed class Pair
    {
        internal readonly Score Baseline = new();
        internal readonly Score Controlled = new();
        private int count;

        internal void Add(Estimate a, Estimate b, ReadOnlySpan<XY> window)
        {
            count++;
            Baseline.MeasureStep(a);
            Controlled.MeasureStep(b);
            Baseline.Add(a, window);
            Controlled.Add(b, window);
        }

        internal object Summary() => new { count, baseline = Baseline.Summary(count), controlled = Controlled.Summary(count) };
    }

    private sealed class Score
    {
        private readonly double[] error = new double[MaxLag - MinLag + 1];
        private double positionError;
        private double peakSpeed;
        private double peakPositionError;
        private int jumps;
        private double maxStep;

        internal void MeasureStep(Estimate estimate)
        {
            if (estimate.Last is { } previous)
            {
                var step = XY.Distance(estimate.Position, previous);
                maxStep = Math.Max(maxStep, step);
                if (step > 100)
                {
                    jumps++;
                }
            }
        }

        internal void Add(Estimate estimate, ReadOnlySpan<XY> window)
        {
            var diff = XY.DistanceSquared(estimate.Position, window[Zero]);
            positionError += diff;
            peakPositionError = Math.Max(peakPositionError, Math.Sqrt(diff));
            peakSpeed = Math.Max(peakSpeed, estimate.Velocity.Length());
            for (var lag = MinLag; lag <= MaxLag; lag++)
            {
                error[lag - MinLag] += XY.DistanceSquared(estimate.Velocity, Velocity(window, Zero - lag));
            }
        }

        internal object? Summary(int n)
        {
            if (n == 0) return null;
            var min = error.Min();
            var lag = Array.IndexOf(error, min) + MinLag;
            // 1 mm/s の RMS 差では区別しない。等速時に丸めで最良点が移っても数値を出さない。
            var indistinguishableRms = Math.Sqrt(min / n) + 1;
            var limit = n * indistinguishableRms * indistinguishableRms;
            var distinct = lag != MinLag && lag != MaxLag && error.Count(e => e <= limit) == 1;
            return new
            {
                lagMs = distinct ? 4 * lag : (int?)null,
                rmsPositionMm = Math.Round(Math.Sqrt(positionError / n), 3),
                rmsVelocityMmS = Math.Round(Math.Sqrt(error[-MinLag] / n), 2),
                maxVelocityMmS = Math.Round(peakSpeed, 2), maxPositionMm = Math.Round(peakPositionError, 3),
                maxStepMm = Math.Round(maxStep, 3), jumps,
            };
        }
    }
}
