using Tracker.Core.Robots;

namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    /// <summary>
    /// 実験用。連続した撮影で移動を確認できた機体だけ、出力位置を確定待ちの範囲で最大 8 mm 進める。
    /// 既定は無効。比較用エンジン、観測領域の指定時、近接番号の除外時には適用しない。
    /// </summary>
    public bool EnableRobotOutputLead { get; init; }

    // Duck 独自の出力補正。推定状態、速度、撮影時刻には書き戻さない。
    private static Kinematics LeadRobotOutput(RobotKey key, Kinematics state,
        (RobotSample Previous, RobotSample Current) motion, BufferedDetection trigger,
        TrackedBallState? primaryBall, double contactMarginMm)
    {
        const double noiseMm = MeasurementNoise.PrimaryPositionMm;
        const double limitMm = 2 * noiseMm;
        var speed = double.Hypot(state.Vx, state.Vy);
        if (!double.IsFinite(speed) || speed is < 500 or > 1500)
        {
            return state;
        }

        // 補正前後のどちらでも接触し得る機体は動かさない。
        if (primaryBall is not null && GetDistanceMm(state.X, state.Y, primaryBall.XMm, primaryBall.YMm)
            <= RobotRadiusMm + BallRadiusMm + contactMarginMm + limitMm)
        {
            return state;
        }

        var (before, now) = motion;
        var elapsed = (now.SourceNs - before.SourceNs) / 1e9;
        var dx = now.Value.X - state.X;
        var dy = now.Value.Y - state.Y;
        var mx = now.Value.X - before.Value.X;
        var my = now.Value.Y - before.Value.Y;
        if (double.Hypot(dx, dy) > limitMm
            || double.Hypot(mx - state.Vx * elapsed, my - state.Vy * elapsed) > speed * elapsed / 2)
        {
            return state;
        }

        // 実際の移動から、推定が先行した分と主カメラの雑音 1σ を引く。
        var forward = ((mx + dx) * state.Vx + (my + dy) * state.Vy) / speed;
        var allowed = Math.Clamp(forward - noiseMm, 0, limitMm);
        if (trigger.CameraId == now.Camera)
        {
            // 到着済みだが未確定の撮影は、急停止時の進めすぎを抑えるためだけに使う。
            var observations = key.Team == TrackerTeam.Blue ? trigger.RobotsBlue : trigger.RobotsYellow;
            SSL_DetectionRobot? next = null;
            foreach (var observation in observations)
            {
                if (!observation.HasRobotId || observation.RobotId != key.RobotId)
                {
                    continue;
                }
                if (next is not null || !observation.HasX || !observation.HasY || !observation.HasOrientation
                    || !float.IsFinite(observation.X) || !float.IsFinite(observation.Y) || !float.IsFinite(observation.Orientation))
                {
                    return state;
                }
                next = observation;
            }
            if (next is null)
            {
                return state;
            }
            var ahead = ((next.X - state.X) * state.Vx + (next.Y - state.Y) * state.Vy) / speed;
            allowed = Math.Min(allowed, Math.Max(ahead - limitMm, 0));
        }

        var wait = (trigger.EventTimestampNs - now.SourceNs) / 1e9;
        var seconds = Math.Min(Math.Min(wait, elapsed), allowed / speed);
        return state with { X = state.X + state.Vx * seconds, Y = state.Y + state.Vy * seconds };
    }
}
