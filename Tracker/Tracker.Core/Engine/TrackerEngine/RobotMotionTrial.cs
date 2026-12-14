namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    /// <summary>
    /// 比較試験専用の設定。中央値を選ぶと加速度の試験は併用せず、観測がそろうまでは通常の補正を使う。
    /// </summary>
    internal sealed record RobotMotionTrial(
        double MaxAccelerationMmPerS2 = 0d,
        double MinIntervalSeconds = 0.010d,
        double MaxIntervalSeconds = 0.050d,
        double MinConfidence = 0.5d,
        double MinSpeedMmPerS = 500d,
        double MinDirectionCosine = 0.95d,
        bool UseMedianMotion = false)
    {
        internal bool Accepts(double interval, float confidence) =>
            interval > 0d && interval >= MinIntervalSeconds && interval <= MaxIntervalSeconds && confidence >= MinConfidence;
    }

    /// <summary>試験で明示した場合に限り有効。通常起動の設定や公開 API には追加しない。</summary>
    internal RobotMotionTrial? MotionTrial { get; init; }

    /// <summary>同じカメラの同じ機体について、補正前の予測との差と試験で必要な直近の観測だけを保持する。</summary>
    private sealed record RobotInnovation(
        RobotObservation Observation,
        double ErrorX,
        double ErrorY,
        double IntervalSeconds,
        RobotObservation? Previous,
        RobotObservation? Before)
    {
        /// <summary>中央値試験だけで保持する新しい順の観測。最新を含めて最大 6 点。</summary>
        public RobotObservation[] Samples { get; init; } = [];
    }

    /// <summary>
    /// 直近 5 区間の速度と、現在の撮影時刻にそろえた 5 点の位置を軸ごとの中央値で求める。
    /// 位置の単位は mm、速度は mm/s。通常の分散とカメラ間の重みは変えない。
    /// </summary>
    private static (KalmanAxisState X, KalmanAxisState Y) EstimateMedianMotion(
        KalmanAxisState x, KalmanAxisState y, RobotObservation[] samples)
    {
        if (samples.Length < 6)
        {
            return (x, y);
        }

        KalmanAxisState Estimate(KalmanAxisState axis, Func<RobotObservation, double> coordinate)
        {
            Span<double> values = stackalloc double[5];
            for (var i = 0; i < values.Length; i++)
            {
                var dt = GetPredictionDeltaSeconds(samples[i + 1].EventTimestampNs, samples[i].EventTimestampNs);
                values[i] = (coordinate(samples[i]) - coordinate(samples[i + 1])) / dt;
            }

            values.Sort();
            var velocity = values[2];
            for (var i = 0; i < values.Length; i++)
            {
                var age = (samples[0].EventTimestampNs - samples[i].EventTimestampNs) * 1e-9;
                values[i] = coordinate(samples[i]) + velocity * age;
            }

            values.Sort();
            return axis with { Position = values[2], Velocity = velocity };
        }

        return (Estimate(x, static sample => sample.XMm), Estimate(y, static sample => sample.YMm));
    }


    /// <summary>これまでの 3 点から求めた加速度を、今回の観測でも加速中のときだけ 1 区間使う。</summary>
    private static RobotTrackState PredictAcceleratingRobot(
        RobotMotionTrial trial,
        RobotTrackState predicted,
        RobotInnovation history,
        RobotObservation observation,
        double dt)
    {
        if (trial.MaxAccelerationMmPerS2 <= 0d || history.Before is not { } first || history.Previous is not { } middle)
        {
            return predicted;
        }

        static (double X, double Y) Velocity(RobotObservation from, RobotObservation to, double interval) =>
            ((to.XMm - from.XMm) / interval, (to.YMm - from.YMm) / interval);
        static double Dot((double X, double Y) a, (double X, double Y) b) => a.X * b.X + a.Y * b.Y;

        var firstDt = GetPredictionDeltaSeconds(first.EventTimestampNs, middle.EventTimestampNs);
        var previousDt = history.IntervalSeconds;
        var initial = Velocity(first, middle, firstDt);
        var previous = Velocity(middle, history.Observation, previousDt);
        var current = Velocity(history.Observation, observation, dt);
        var s0 = Math.Sqrt(Dot(initial, initial));
        var s1 = Math.Sqrt(Dot(previous, previous));
        var s2 = Math.Sqrt(Dot(current, current));
        if (s0 < trial.MinSpeedMmPerS || s1 <= s0 || s2 <= s1
            || Dot(initial, previous) < trial.MinDirectionCosine * s0 * s1
            || Dot(previous, current) < trial.MinDirectionCosine * s1 * s2)
        {
            return predicted;
        }

        // 進行方向の遅れが位置の標準偏差以内なら、測定の揺らぎと区別できない。
        var lag = Dot(previous, (observation.XMm - predicted.XMm, observation.YMm - predicted.YMm)) / s1;
        if (lag <= Math.Sqrt(predicted.PositionUncertaintyMm))
        {
            return predicted;
        }

        var acceleration = Math.Min(trial.MaxAccelerationMmPerS2, 2d * (s1 - s0) / (firstDt + previousDt));
        KalmanAxisState Advance(KalmanAxisState axis, double component)
        {
            var dv = acceleration * dt * component / s1;
            return axis with { Position = axis.Position + dv * dt / 2d, Velocity = axis.Velocity + dv };
        }

        return predicted with
        {
            XAxis = Advance(predicted.XAxis, previous.X),
            YAxis = Advance(predicted.YAxis, previous.Y),
        };
    }

    /// <summary>同方向のずれが繰り返され、観測移動が裏付けるときだけ追従を早める。</summary>
    private static (KalmanAxisState X, KalmanAxisState Y) CorrectRobotMotion(
        KalmanAxisState x,
        KalmanAxisState y,
        RobotTrackState predicted,
        RobotInnovation prior,
        RobotInnovation current,
        double gateMm,
        double measurementVariance)
    {
        var observation = current.Observation;
        var dt = current.IntervalSeconds;
        // 予測誤差の内積（mm²）が位置分散を上回るときだけ、同じ方向のずれが続いたと判断する。
        var alignment = prior.ErrorX * current.ErrorX + prior.ErrorY * current.ErrorY;
        var variance = predicted.PositionUncertaintyMm;
        var confidence = Math.Clamp(Math.Min(observation.Confidence, prior.Observation.Confidence), 0d, 1d);
        if (alignment <= variance || gateMm <= 0d)
        {
            return (x, y);
        }

        // 誤差が追跡範囲の半分に達しても、補うのは残りのずれの半分まで。今回だけ増えた分は割り引く。
        var errorSquared = current.ErrorX * current.ErrorX + current.ErrorY * current.ErrorY;
        var supported = Math.Min(1d, alignment / errorSquared);
        var correction = Math.Min(0.5d, 2d * alignment / (gateMm * gateMm)) * supported * confidence;

        // 実際の移動量と予測した移動量を同じ区間で比較する。
        var dx = observation.XMm - prior.Observation.XMm;
        var dy = observation.YMm - prior.Observation.YMm;
        var expectedX = predicted.VXMmPerS * dt;
        var expectedY = predicted.VYMmPerS * dt;
        var expectedSquared = expectedX * expectedX + expectedY * expectedY;
        var observedSquared = dx * dx + dy * dy;

        // 静止機の観測が 2 回続けて同じ場所へずれても、機体がそこまで動いたとは限らない。
        var ahead = current.ErrorX * expectedX + current.ErrorY * expectedY < 0d;
        if (!ahead)
        {
            if (prior.Previous is not { } earlier)
            {
                return (x, y);
            }

            var travel = current.ErrorX * dx + current.ErrorY * dy;
            var priorTravel = current.ErrorX * (prior.Observation.XMm - earlier.XMm)
                + current.ErrorY * (prior.Observation.YMm - earlier.YMm);
            if (travel <= 0d || 2d * travel * prior.IntervalSeconds < priorTravel * dt)
            {
                return (x, y);
            }
        }

        // 予測が先行し、実際の移動が予測の半分未満なら、急停止後まで速度を持ち越さない。
        var braking = 0d;
        if (ahead && expectedSquared > 4d * observedSquared)
        {
            braking = (1d - 4d * observedSquared / expectedSquared) * confidence;
        }

        var gain = variance / (variance + measurementVariance);
        var velocityGain = gain + correction * (0.5d - gain);
        var positionGain = Math.Max(correction, braking);
        var meanInterval = (dt + prior.IntervalSeconds) / 2d;

        // 位置のずれには前回の遅れも含まれる。すべてを速度差とせず、観測した移動量の差へ寄せる。
        // 直近 2 区間の平均周期で速度に換算し、カメラ間の重みを決める分散は変えない。
        KalmanAxisState Correct(KalmanAxisState axis, double measured, double velocity, double error, double motionError)
        {
            var adjustment = velocityGain * error;
            adjustment += correction * (motionError - adjustment);
            return axis with
            {
                Position = axis.Position + positionGain * (measured - axis.Position),
                Velocity = (1d - braking) * (velocity + adjustment / meanInterval),
            };
        }

        return (Correct(x, observation.XMm, predicted.VXMmPerS, current.ErrorX, dx - expectedX),
            Correct(y, observation.YMm, predicted.VYMmPerS, current.ErrorY, dy - expectedY));
    }
}
