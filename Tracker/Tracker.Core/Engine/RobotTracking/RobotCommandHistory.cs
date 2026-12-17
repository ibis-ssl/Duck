namespace Tracker.Core.Robots;

// 同じ機体の複数カメラ候補が読み取る。照会では指令を消費せず、観測で確定した状態から計算し直す。
internal sealed class RobotCommandHistory
{
    private const long LifetimeNs = 20_000_000;
    // simulator-cli の ibis 既定値（mm/s²）。各軸ではなく平面上の速度差に適用する。
    private const double SpeedUp = 4_000;
    private const double Brake = 6_000;
    private const long ResponseNs = 80_000_000;

    internal readonly record struct Velocity(double Vx, double Vy, double Limit)
    {
        internal bool IsStop => Vx == 0 && Vy == 0;
    }

    // 速度ゼロ（制動）と、指令が途絶えたときの惰性走行を区別する。
    private readonly List<(long TimeNs, Velocity? Goal, long StartedNs)> commands = [];
    private readonly Queue<RobotSample> recent = new();
    private RobotSample? anchor;
    private long lastSeenNs;

    internal void Clear()
    {
        commands.Clear();
        recent.Clear();
        anchor = null;
        lastSeenNs = 0;
    }

    // 4 m/s² なら 80 ms で 12.8 mm 動く。同じカメラの実測が 12 mm（主カメラの 3σ）以内なら、
    // 壁に当たった場合などを想定し、同じ指令だけで動き続けていると推定しない。
    // 有効な移動指令がある間、最近の指令軸上の移動がないとこの判定を解除しない。
    internal void Observe(RobotSample sample)
    {
        if (anchor is { } first && sample.SourceNs - lastSeenNs < ResponseNs)
        {
            if (sample.Camera != first.Camera || sample.SourceNs <= lastSeenNs)
            {
                return;
            }
            Remember(sample);
            if (double.Hypot(sample.Value.X - first.Value.X, sample.Value.Y - first.Value.Y) > 12
                && CanResetStillAnchor(sample))
            {
                anchor = sample;
            }
        }
        else
        {
            anchor = sample;
            recent.Clear();
            Remember(sample);
        }
        lastSeenNs = sample.SourceNs;
    }

    private void Remember(RobotSample sample)
    {
        while (recent.TryPeek(out var first) && (sample.SourceNs - first.SourceNs > ResponseNs || recent.Count == 64))
        {
            recent.Dequeue();
        }
        recent.Enqueue(sample);
    }

    private bool CanResetStillAnchor(RobotSample sample)
    {
        var first = recent.Peek();
        var seconds = (sample.SourceNs - first.SourceNs) * 1e-9;
        if (seconds == 0) return true;
        var dx = sample.Value.X - first.Value.X;
        var dy = sample.Value.Y - first.Value.Y;
        if (double.Hypot(dx, dy) >= 200 * seconds) return true;

        // 古い変位や、受信済みでも撮影より先の指令は判定に使わない。
        for (var i = commands.Count - 1; i >= 0; i--)
        {
            var (timeNs, goal, _) = commands[i];
            if (timeNs > sample.SourceNs) continue;
            if (sample.SourceNs - timeNs < LifetimeNs && goal is { IsStop: false } target)
            {
                var speed = double.Hypot(target.Vx, target.Vy);
                var since = timeNs;
                // 30 度以上の指令方向の変更や指令の途切れをまたがない。
                for (var j = i - 1; j >= 0 && since > first.SourceNs; j--)
                {
                    var (time, previous, _) = commands[j];
                    if (since - time >= LifetimeNs || previous is not { IsStop: false } prior
                        || prior.Vx * target.Vx + prior.Vy * target.Vy < Math.Sqrt(.75) * speed * double.Hypot(prior.Vx, prior.Vy))
                    {
                        break;
                    }
                    since = time;
                }

                foreach (var seen in recent)
                {
                    if (seen.SourceNs < since) continue;
                    var duration = (sample.SourceNs - seen.SourceNs) * 1e-9;
                    if (duration < .02) return false;
                    // 指令軸上の押し戻しは横ずれではない。起点を長く取り残さない。
                    var along = (sample.Value.X - seen.Value.X) * target.Vx + (sample.Value.Y - seen.Value.Y) * target.Vy;
                    return Math.Abs(along) / speed >= 40 * duration;
                }
                return false;
            }
            break;
        }
        return true;
    }

    internal bool TryAdd(long timeNs, Velocity? goal)
    {
        if (timeNs <= 0 || (commands.Count > 0 && timeNs <= commands[^1].TimeNs))
        {
            return false;
        }
        if (goal is { } target && (!double.IsFinite(target.Vx) || !double.IsFinite(target.Vy)
            || !double.IsFinite(target.Limit) || target.Limit < 0 || double.Hypot(target.Vx, target.Vy) > 32_767))
        {
            return false;
        }

        // 安定候補の最長保持時間は 1 秒。1 kHz の CM4 出力を残しつつ、撮影停止中も上限を設ける。
        if (commands.Count == 2048)
        {
            commands.RemoveRange(0, 1024);
        }
        // 連続した移動指令は、向きが変わっても同じ発進とみなす。
        var started = timeNs;
        if (commands.Count > 0 && timeNs - commands[^1].TimeNs < LifetimeNs
            && commands[^1].Goal is { } old && goal is { } next && old.IsStop == next.IsStop)
        {
            started = commands[^1].StartedNs;
        }
        commands.Add((timeNs, goal, started));
        return true;
    }

    internal Adjustment? Project(long fromNs, long targetNs, double vx, double vy)
    {
        if (targetNs <= fromNs || commands.Count == 0 || commands[0].TimeNs >= targetNs)
        {
            return null;
        }

        var stationary = anchor is { } point && lastSeenNs - point.SourceNs >= ResponseNs;
        var first = commands.Count - 1;
        while (first > 0 && commands[first].TimeNs > fromNs)
        {
            first--;
        }

        // 指令が切り替わる時刻で区切る。ER-Force と同じく、区間末で 20 ms 以上古い指令は使わない。
        // 観測が途切れた場合も 80 ms を超えて指令だけで加減速しない。
        double dx = 0, dy = 0, dvx = 0, dvy = 0;
        var used = false;
        for (var i = first; i < commands.Count && commands[i].TimeNs < targetNs; i++)
        {
            var (timeNs, goal, started) = commands[i];
            var until = i + 1 < commands.Count ? Math.Min(targetNs, commands[i + 1].TimeNs) : targetNs;
            if (goal is not { } command || until - timeNs >= LifetimeNs
                || until - fromNs > ResponseNs || (stationary && timeNs - started >= ResponseNs))
            {
                continue;
            }

            var dt = (until - Math.Max(timeNs, fromNs)) * 1e-9;
            var previousX = vx + dvx;
            var previousY = vy + dvy;
            var defaultLimit = double.Hypot(command.Vx, command.Vy) < double.Hypot(previousX, previousY) ? Brake : SpeedUp;
            var limit = command.Limit > 0 ? Math.Min(defaultLimit, command.Limit) : defaultLimit;
            var errorX = command.Vx - previousX;
            var errorY = command.Vy - previousY;
            // 目標までの時間を最低 10 ms とし、指令の加速度上限と目標速度の両方を超えない。
            var scale = dt / Math.Max(Math.Max(0.01, dt), double.Hypot(errorX, errorY) / limit);
            // 発進が観測できない間は移動指令の効果を徐々に下げ、80 ms でゼロにする。
            if (stationary)
            {
                scale *= 1 - (double)(timeNs - started) / ResponseNs;
            }
            var dvX = errorX * scale;
            var dvY = errorY * scale;
            // 区間中は等加速度。その後も、その区間で増減した分の速度で進む。
            var remaining = dt / 2 + (targetNs - until) * 1e-9;
            dx += dvX * remaining;
            dy += dvY * remaining;
            dvx += dvX;
            dvy += dvY;
            used = true;
        }
        return used ? new Adjustment(dx, dy, dvx, dvy) : null;
    }

    internal readonly record struct Adjustment(double X, double Y, double Vx, double Vy)
    {
        internal MotionEstimate ApplyTo(MotionEstimate value) => value with
        {
            X = value.X with { Position = value.X.Position + X, Velocity = value.X.Velocity + Vx },
            Y = value.Y with { Position = value.Y.Position + Y, Velocity = value.Y.Velocity + Vy },
        };
    }
}
