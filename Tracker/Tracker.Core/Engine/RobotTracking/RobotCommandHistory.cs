using System.Collections.Immutable;

namespace Tracker.Core.Robots;

// 同じ機体の複数カメラ候補が読み取る。照会では指令を消費せず、観測で確定した状態から計算し直す。
internal sealed class RobotCommandHistory
{
    private const long LifetimeNs = 20_000_000;
    // simulator-cli の ibis 既定値（mm/s²）。各軸ではなく平面上の速度差に適用する。
    private const double SpeedUp = 4_000;
    private const double Brake = 6_000;
    private const long ResponseNs = 80_000_000;
    private const double StillRadiusMm = 12;
    private const double ResponseSeconds = ResponseNs * 1e-9;
    private const long SustainedCommandNs = 3 * ResponseNs;
    private const long DetectionGapNs = ResponseNs / 2;
    private const double ForwardEvidenceMm = StillRadiusMm / 4;
    // 80 ms 分の加速と、始点・終点にそれぞれ 12 mm の幅を見込んだ速度差（620 mm/s）。
    private const double LargeSpeedGap = SpeedUp * ResponseSeconds + 2 * StillRadiusMm / ResponseSeconds;

    internal readonly record struct Velocity(double Vx, double Vy, double Limit)
    {
        internal bool IsStop => Vx == 0 && Vy == 0;
    }

    // 速度ゼロ（制動）と、指令が途絶えたときの惰性走行を区別する。
    internal readonly record struct Input(long TimeNs, Velocity? Goal, long StartedNs);
    private ImmutableList<Input> commands = [];
    internal Input LatestInput => commands[^1];

    // 観測から得た状態は値で複製し、後着分の指令追加・失効を確定履歴に漏らさない。
    internal RobotCommandHistory CopyForReplay() => (RobotCommandHistory)MemberwiseClone();

    internal static void AppendBounded(List<Input> buffer, Input input)
    {
        if (buffer.Count == 2048) buffer.RemoveRange(0, 1024);
        buffer.Add(input);
    }

    internal void RestoreInput(Input input)
    {
        if (commands.Count == 0 || commands[^1].TimeNs < input.TimeNs)
        {
            if (commands.Count == 2048) commands = commands.RemoveRange(0, 1024);
            commands = commands.Add(input);
        }
    }
    private RobotSample? anchor;
    private long lastSeenNs;
    private Excursion? excursion;
    private MotionWitness? firstCameraMotion, secondCameraMotion;
    private bool moreThanTwoCameras;
    private long lastMotionNs, lastRecoveryNs;

    internal void Clear()
    {
        commands = [];
        anchor = null;
        excursion = null;
        lastSeenNs = 0;
        firstCameraMotion = secondCameraMotion = null;
        moreThanTwoCameras = false;
        lastMotionNs = lastRecoveryNs = 0;
    }

    // 4 m/s² なら 80 ms で 12.8 mm 動く。同じカメラの実測が 12 mm（主カメラの 3σ）以内なら、
    // 壁に当たった場合などを想定し、同じ指令だけで動き続けていると推定しない。
    internal void Observe(RobotSample sample)
    {
        if (sample.SourceNs >= lastMotionNs && !moreThanTwoCameras)
        {
            if (lastMotionNs != 0 && sample.SourceNs - lastMotionNs >= DetectionGapNs)
            {
                lastRecoveryNs = sample.SourceNs;
            }
            RememberMotion(Position.From(sample));
            lastMotionNs = sample.SourceNs;
        }
        if (anchor is { } first && sample.SourceNs - lastSeenNs < ResponseNs)
        {
            if (sample.SourceNs <= lastSeenNs)
            {
                return;
            }
            // 復帰の確認には同じカメラが必要。確認後は別カメラの観測でも発進を見落とさない。
            var before = excursion;
            excursion = before?.Observe(sample);
            if (before is { Return: null } && excursion is null)
            {
                // 1 枚だけの離脱ではなかった。離脱前の静止証拠を次の地点まで流用しない。
                firstCameraMotion = firstCameraMotion?.Forget();
                secondCameraMotion = secondCameraMotion?.Forget();
            }
            if (sample.Camera != first.Camera)
            {
                return;
            }
            if (double.Hypot(sample.Value.X - first.Value.X, sample.Value.Y - first.Value.Y) > StillRadiusMm)
            {
                // 加速から減速に転じる一瞬を拾わないよう、静止を 2 区間確認した場所だけを覚える。
                if (lastSeenNs - first.SourceNs >= 2 * ResponseNs)
                {
                    excursion = new Excursion(Position.From(first));
                }
                anchor = sample;
            }
        }
        else
        {
            anchor = sample;
            excursion = null;
        }
        lastSeenNs = sample.SourceNs;
    }

    private readonly record struct Position(long TimeNs, int Camera, double X, double Y)
    {
        internal bool AheadOf(Position origin, Velocity command)
            => (X - origin.X) * command.Vx + (Y - origin.Y) * command.Vy > 0;

        internal static Position From(RobotSample sample)
            => new(sample.SourceNs, sample.Camera, sample.Value.X, sample.Value.Y);
    }

    // 速度の指令に沿った移動を、カメラ間のずれを混ぜずに確かめる。
    private void RememberMotion(Position next)
    {
        if (firstCameraMotion is { } primary && primary.Raw.Camera == next.Camera)
        {
            firstCameraMotion = primary.Add(next);
        }
        else if (secondCameraMotion is { } secondary && secondary.Raw.Camera == next.Camera)
        {
            secondCameraMotion = secondary.Add(next);
        }
        else if (firstCameraMotion is null)
        {
            firstCameraMotion = new(next, next.TimeNs, next.TimeNs, next.X, next.Y, next.X, next.Y, null, null);
        }
        else if (secondCameraMotion is null)
        {
            secondCameraMotion = new(next, next.TimeNs, next.TimeNs, next.X, next.Y, next.X, next.Y, null, null);
        }
        else
        {
            moreThanTwoCameras = true;
        }
    }

    private readonly record struct MotionWitness(
        Position Raw, long SinceNs, long LastMovingNs, double FastX, double FastY, double SlowX, double SlowY,
        Position? Previous, Position? Earlier)
    {
        internal MotionWitness Add(Position next)
        {
            var elapsed = next.TimeNs - Raw.TimeNs;
            if (elapsed <= 0)
            {
                return this;
            }
            if (elapsed >= ResponseNs)
            {
                return new(next, next.TimeNs, next.TimeNs, next.X, next.Y, next.X, next.Y, null, null);
            }
            // 同じカメラの短い平均と長い平均の差を使う。長い平均は固定位置ずれも引き継ぐ。
            var fast = (double)elapsed / (elapsed + ResponseNs / 4);
            var slow = (double)elapsed / (elapsed + ResponseNs);
            var fastX = FastX + (next.X - FastX) * fast;
            var fastY = FastY + (next.Y - FastY) * fast;
            var slowX = SlowX + (next.X - SlowX) * slow;
            var slowY = SlowY + (next.Y - SlowY) * slow;
            var lastMoving = double.Hypot(fastX - slowX, fastY - slowY) > StillRadiusMm / 2
                ? next.TimeNs : LastMovingNs;
            return new(next, SinceNs, lastMoving, fastX, fastY, slowX, slowY, Raw, Previous);
        }

        internal MotionWitness Forget() => new(Raw, Raw.TimeNs, Raw.TimeNs, Raw.X, Raw.Y, Raw.X, Raw.Y, null, null);
        internal bool Fresh(long ns) => ns >= Raw.TimeNs && ns - Raw.TimeNs <= ResponseNs / 2;
        // 反転の途中で一瞬止まっても、直前まで移動していれば静止扱いにしない。
        internal bool WasMoving(long ns) => ns - LastMovingNs < ResponseNs;
        internal bool Ready => Raw.TimeNs - SinceNs >= 2 * ResponseNs;
        internal double Progress(Velocity command, double goalSpeed)
            => ((FastX - SlowX) * command.Vx + (FastY - SlowY) * command.Vy) / goalSpeed;

        internal bool ShowsRecovery(long recoveryNs, Velocity command, double goalSpeed)
        {
            // 復帰した 1 枚だけのずれを、本当の発進とみなさない。
            // 同じカメラで復帰後の 2 区間が続けて前進していることを確認する。
            return Previous is { } previous && Earlier is { } earlier && earlier.TimeNs >= recoveryNs
                && previous.AheadOf(earlier, command) && Raw.AheadOf(previous, command)
                && (Raw.X - earlier.X) * command.Vx + (Raw.Y - earlier.Y) * command.Vy >= ForwardEvidenceMm * goalSpeed
                && Progress(command, goalSpeed) >= ForwardEvidenceMm;
        }
    }

    private (double Progress, bool Steady, bool ConfirmedRecovery) ReadMotion(long ns, Velocity command, double goalSpeed)
    {
        if (moreThanTwoCameras)
        {
            return default;
        }
        var first = firstCameraMotion is { } a && a.Fresh(ns) ? a : (MotionWitness?)null;
        var second = secondCameraMotion is { } b && b.Fresh(ns) ? b : (MotionWitness?)null;
        var progress = Math.Max(first?.Progress(command, goalSpeed) ?? 0, second?.Progress(command, goalSpeed) ?? 0);
        var steady = (first?.Ready == true || second?.Ready == true)
            && first?.WasMoving(ns) != true && second?.WasMoving(ns) != true;
        var recovered = lastRecoveryNs != 0 && ns >= lastRecoveryNs && ns - lastRecoveryNs < ResponseNs
            && (first?.ShowsRecovery(lastRecoveryNs, command, goalSpeed) == true
                || second?.ShowsRecovery(lastRecoveryNs, command, goalSpeed) == true);
        return (progress, steady, recovered);
    }

    // 長く静止した地点から 1 枚だけ離れ、次の同一カメラの撮影で戻ったかを記憶する。
    private readonly record struct Excursion(
        Position Rest, Position? Return = null, Position Primary = default,
        Position? OtherStart = null, Position Latest = default)
    {
        internal Excursion? Observe(RobotSample sample)
        {
            var next = Position.From(sample);
            if (next.Camera != Rest.Camera)
            {
                // カメラ間の固定ずれを前進と誤らないよう、そのカメラの初回位置と比較する。
                if (OtherStart is { } other && other.Camera != next.Camera)
                {
                    // 3 台目で比較元を失う場合は、追加の加速抑制をやめる。
                    return null;
                }
                return this with { OtherStart = OtherStart ?? next, Latest = next };
            }
            if ((Return is { } first && next.TimeNs - first.TimeNs >= ResponseNs)
                || double.Hypot(next.X - Rest.X, next.Y - Rest.Y) > StillRadiusMm)
            {
                return null;
            }
            return this with { Return = Return ?? next, Latest = next, Primary = next };
        }

        // 静止の基準点が前方にずれていても、復帰後の前進を妨げない。
        internal bool HasAdvanced(Velocity command, Position origin)
            => Primary.AheadOf(Rest, command) || Primary.AheadOf(origin, command)
                || (OtherStart is { } other && Latest.Camera == other.Camera && Latest.AheadOf(other, command));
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
        // 連続した移動指令は、向きが変わっても同じ発進とみなす。
        var started = timeNs;
        if (commands.Count > 0 && timeNs - commands[^1].TimeNs < LifetimeNs
            && commands[^1].Goal is { } old && goal is { } next && old.IsStop == next.IsStop)
        {
            started = commands[^1].StartedNs;
        }
        RestoreInput(new(timeNs, goal, started));
        return true;
    }

    internal Adjustment? Project(long fromNs, long targetNs, double vx, double vy)
    {
        if (targetNs <= fromNs || commands.Count == 0 || commands[0].TimeNs >= targetNs)
        {
            return null;
        }

        var stationary = anchor is { } point && lastSeenNs - point.SourceNs >= ResponseNs;
        var speed = double.Hypot(vx, vy);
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
                || until - fromNs > ResponseNs)
            {
                continue;
            }

            // 観測前の指令も、観測後に効く区間だけで判定する。
            var start = Math.Max(timeNs, fromNs);
            var goalSpeed = double.Hypot(command.Vx, command.Vy);
            // 普通の発進とは分け、移動指令が長く続いても速度が上がらないときだけ補助を見直す。
            var support = start - started >= SustainedCommandNs && goalSpeed > speed + SpeedUp * ResponseSeconds
                ? ReadMotion(start, command, goalSpeed) : default;
            // 再検出後に前進を確認した区間だけ、静止時の抑制を早めに解除する。
            var confirmed = support.ConfirmedRecovery;
            if (stationary && !confirmed && timeNs - started >= ResponseNs)
            {
                continue;
            }
            if (!confirmed && excursion is { Return: { } origin } span && start >= span.Latest.TimeNs
                && start - origin.TimeNs < ResponseNs && start - started >= ResponseNs
                && !span.HasAdvanced(command, origin)
                && goalSpeed > speed + LargeSpeedGap)
            {
                // 指令方向への前進が見えない間だけ、大きな再加速を最長 80 ms 保留する。
                if (until - origin.TimeNs <= ResponseNs)
                {
                    continue;
                }
                start = origin.TimeNs + ResponseNs;
            }

            var dt = (until - start) * 1e-9;
            var previousX = vx + dvx;
            var previousY = vy + dvy;
            var defaultLimit = double.Hypot(command.Vx, command.Vy) < double.Hypot(previousX, previousY) ? Brake : SpeedUp;
            var limit = command.Limit > 0 ? Math.Min(defaultLimit, command.Limit) : defaultLimit;
            var errorX = command.Vx - previousX;
            var errorY = command.Vy - previousY;
            // 目標までの時間を最低 10 ms とし、指令の加速度上限と目標速度の両方を超えない。
            var scale = dt / Math.Max(Math.Max(0.01, dt), double.Hypot(errorX, errorY) / limit);
            // 発進が観測できない間は移動指令の効果を徐々に下げ、80 ms でゼロにする。
            if (stationary && !confirmed)
            {
                scale *= 1 - (double)(timeNs - started) / ResponseNs;
            }
            if (excursion is null && support.Steady)
            {
                // 1 枚だけずれて戻る場合の判定には、新しい減衰を重ねない。
                scale *= Math.Clamp(support.Progress / ForwardEvidenceMm, 0, 1);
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
