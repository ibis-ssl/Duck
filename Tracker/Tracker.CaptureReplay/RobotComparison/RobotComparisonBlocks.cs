namespace Tracker.CaptureReplay;

// 比較する境界はすべて SSL フィールド座標、mm・rad・秒。時刻だけは ns の整数。
// 位置と速度の相関を持つ状態は比較器専用で、製品の状態から作り上げない。
internal readonly record struct CandidateView(
    int Filter, int Primary, long LastPrimaryNs, bool HasFuture, Kinematics Anchor);

internal readonly record struct ObservationInput(
    RobotSample? Incoming, long PreviousCameraNs, int NextFilter, bool ProductStarted,
    CandidateView[]? Candidates, IReadOnlyList<RobotSample> Product);

internal readonly record struct Assignment(int Filter, int? Parent, bool Create, int? DispatchCamera, RobotSample Sample);

internal readonly record struct PredictionInput(
    int Filter, int Primary, long PreviousNs, bool Switched, MotionEstimate Previous, RobotSample Sample);

internal readonly record struct Prediction(
    int Filter, int Primary, long PreviousNs, bool Switched, RobotSample Sample,
    MotionEstimate Prior, Kinematics Measurement, ProcessNoise Noise);

internal readonly record struct Corrected(
    int Filter, int Primary, long UpdatedNs, MotionEstimate Estimate, double Variance, double AngleVariance);

internal readonly record struct OutputInput(long QueryNs, Corrected? Track, IReadOnlyList<RobotSample> Published);

// 各関数は入力に含まれる時刻と値だけで計算する。通常再生と一行だけの再生で同じ入口を通る。
internal static class RobotComparisonBlocks
{
    internal static Assignment[] Select(ObservationInput input, RobotComparisonMode mode)
    {
        if (!mode.Uses(RobotParts.Observation))
        {
            // ER からの単独差替えでは、製品が採用した観測を一つの独立した系列として扱う。
            return input.Product.Select((sample, i) =>
                new Assignment(1, null, !input.ProductStarted && i == 0, null, sample)).ToArray();
        }

        if (input.Candidates is null)
        {
            throw new InvalidDataException("製品の採用列だけから ER の候補履歴は復元できません。全 ER 構成で記録してください。");
        }

        if (input.Incoming is not { } incoming || incoming.SourceNs <= input.PreviousCameraNs)
        {
            return [];
        }

        var selected = new Dictionary<int, int>();
        int? nearest = null;
        var minimum = 0.5f;
        foreach (var candidate in input.Candidates)
        {
            if (incoming.Camera != candidate.Primary
                && incoming.SourceNs - candidate.LastPrimaryNs > 42_000_000)
            {
                continue;
            }

            var distance = DistanceMetres(incoming.Value, candidate.Anchor);
            if (distance > 0.5f)
            {
                continue;
            }

            if (distance < minimum)
            {
                nearest = candidate.Filter;
                minimum = distance;
            }

            // 本家の同一 ID の競合時の挙動。0 番は先頭、それ以外は末尾の適格候補を採る。
            if (candidate.Primary != 0 || !selected.ContainsKey(candidate.Primary))
            {
                selected[candidate.Primary] = candidate.Filter;
            }
        }

        var updates = new SortedDictionary<int, Assignment>();
        // 500 mm ちょうどはカメラ別の候補には残るが、全体の引継ぎ先にはならない。
        if (nearest is null || !selected.ContainsKey(incoming.Camera))
        {
            selected.Remove(incoming.Camera);
            updates[incoming.Camera] = new Assignment(input.NextFilter, nearest, true, incoming.Camera, incoming);
        }

        foreach (var (primary, filter) in selected)
        {
            updates[primary] = new Assignment(filter, null, false, primary, incoming);
        }

        return updates.Values.ToArray();
    }

    private static float DistanceMetres(Kinematics sample, Kinematics anchor)
    {
        // 距離境界はメートル系の単精度。mm 系の倍精度では 500 mm 付近の採否が変わる。
        var dx = (float)(sample.X / 1000) - (float)(anchor.X / 1000);
        var dy = (float)(sample.Y / 1000) - (float)(anchor.Y / 1000);
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    internal static Prediction Predict(PredictionInput input, RobotComparisonMode mode)
    {
        var seconds = (input.Sample.SourceNs - input.PreviousNs) * 1e-9;
        var switchNoise = input.Switched && !mode.Aligned;
        var noise = ProcessNoise.ForStep(seconds, 4000, switchNoise ? 20 : 0);
        var (prior, measurement) = input.Previous.Predict(seconds, noise, switchNoise, input.Sample.SourceNs,
            mode.Uses(RobotParts.Prediction)).Align(input.Sample.Value);
        return new Prediction(input.Filter, input.Primary, input.PreviousNs, input.Switched,
            input.Sample, prior, measurement, noise);
    }

    internal static Corrected Correct(Prediction input, RobotComparisonMode mode)
    {
        var seconds = (input.Sample.SourceNs - input.PreviousNs) * 1e-9;
        var primary = mode.Aligned || input.Sample.Camera == input.Primary;
        var sigma = primary ? 4d : 20d;
        var angleSigma = primary ? 0.01 : 0.03;
        var estimate = input.Prior.Correct(input.Measurement, sigma, angleSigma, seconds, mode);
        return new Corrected(input.Filter, input.Primary, input.Sample.SourceNs,
            estimate, sigma * sigma, angleSigma * angleSigma);
    }

    internal static Kinematics? Output(OutputInput input, RobotComparisonMode mode)
    {
        if (input.Track is not { } track)
        {
            return null;
        }

        var motion = mode.Uses(RobotParts.Output)
            ? track.Estimate.Predict((input.QueryNs - track.UpdatedNs) * 1e-9, default, false, input.QueryNs)
            : track.Estimate;
        return motion.Read().ToWirePrecision();
    }
}
