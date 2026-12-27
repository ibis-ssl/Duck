namespace Tracker.Core.Balls;

/// <summary>飛行の検知と軌道区間の存在を区別した比較診断。</summary>
/// <param name="Detected">浮き球検知が成立したか。</param>
/// <param name="Commands">発射窓で集約した指令。</param>
/// <param name="WindowCount">発射前の滑動窓にある観測数。</param>
/// <param name="ShotCount">発射後の観測数。</param>
/// <param name="ShotStart">発射後観測列の初期採用添字。</param>
/// <param name="LastBounce">観測で検知した跳ね位置の観測添字。</param>
/// <param name="Bias">次回再構成に使う開始位置重み。</param>
/// <param name="Inserted">詳細方程式に追加済みの観測添字。</param>
/// <param name="StartDistance">飛行開始推定と生観測の平面距離（m）。</param>
/// <param name="Arcs">観測により確定した飛行区間の値コピー。</param>
internal sealed record FlightSnapshot(bool Detected, FlightCommand Commands, int WindowCount, int ShotCount,
    int ShotStart, int LastBounce, float Bias, int Inserted, float StartDistance, IReadOnlyList<FlightArc> Arcs);

/// <summary>候補ごとの発射検知、飛行再構成と跳ね履歴。地上フィルタと同じ受理観測を消費する。</summary>
/// <param name="initialNs">候補の初期観測時刻（ns）。</param>
/// <param name="cameras">全候補が共有する最新カメラ校正。</param>
/// <param name="model">全候補が共有する跳ね返りモデル。</param>
internal sealed class ErForceBallFlight(long initialNs, BallCameraRegistry cameras, BallMotionModel model)
{
    private readonly List<FlightSample> window = [];
    private readonly List<FlightSample> shot = [];
    private readonly List<FlightArc> arcs = [];
    private ErForceBallFlightFit fit = new();
    private FlightCommand commands;
    private bool detected;
    private int shotStart, lastBounce;
    private float startDistance;

    /// <summary>再構成済みの飛行区間の有無を示す。区間の数値の有限性は保証しない。</summary>
    internal bool Active => arcs.Count != 0;
    /// <summary>主球が飛行中の場合のカメラ選択用の初期位置距離（m）。</summary>
    internal float StartDistance => startDistance;
    /// <summary>後続照会から独立した現在の飛行診断。</summary>
    internal FlightSnapshot Snapshot => new(detected, commands, window.Count, shot.Count, shotStart, lastBounce,
        fit.Bias, fit.Inserted, startDistance, Array.AsReadOnly(arcs.ToArray()));

    /// <summary>観測履歴・軌道・方程式を別の候補へ値として継承する。</summary>
    internal ErForceBallFlight Duplicate()
    {
        var copy = new ErForceBallFlight(initialNs, cameras, model)
        {
            fit = fit.Duplicate(), commands = commands, detected = detected, shotStart = shotStart,
            lastBounce = lastBounce, startDistance = startDistance
        };
        copy.window.AddRange(window);
        copy.shot.AddRange(shot);
        copy.arcs.AddRange(arcs);
        return copy;
    }

    /// <summary>発射前後の観測窓を更新し、採用条件を満たす飛行区間を比較状態に保存する。</summary>
    /// <param name="observation">撮影・復元時計を持つ受理観測。</param>
    internal void Observe(BallObservation observation)
    {
        // 撮影時計が不明な観測は比較対象外。推定時刻を創作せず、地上経路へ戻す。
        if (observation.CaptureNs is not { } capture)
        {
            window.Clear();
            EndShot();
            return;
        }
        var sample = MakeSample(observation, capture);
        window.Add(sample);
        if (window.Count > 8) window.RemoveAt(0);
        if (shot.Count == 0 && IsLaunch()) BeginShot(sample);
        if (shot.Count == 0) return;
        // 固定元は新観測を追加する前の最後の発射観測で同一機体ドリブルを判定する。
        if (shot.Count > 10 && shot[^1].Robot.Identity == shot[0].Robot.Identity &&
            (shot[^1].Position - shot[^1].Robot.Position).Length() < .12f)
        {
            EndShot();
            return;
        }
        shot.Add(sample);
        if (NearCollision()) { EndShot(); return; }
        if (Active) AdvanceBounce(sample.Source);
        if (shot.Count == 0) return;
        if (arcs.Count < 2)
        {
            if (commands == FlightCommand.Linear) { EndShot(); return; }
            Reconstruct();
        }
        if ((!detected && shot.Count > 30) || shot.Count >= 200) EndShot();
    }

    /// <summary>飛行区間の投影位置から厳密350 mm未満の最も近い観測を選ぶ。</summary>
    internal int Choose(IReadOnlyList<BallObservation> observations)
    {
        if (!Active || observations.Count == 0) return -1;
        var estimate = Query(observations[0].SourceNs);
        var projection = ErForceBallFlightFit.Project(estimate.Position, estimate.Height, cameras.Get(observations[0].CameraId));
        var minimum = .35f;
        var index = -1;
        for (var i = 0; i < observations.Count; i++)
        {
            var planar = observations[i].Position - projection.Position;
            var distance = MathF.Sqrt(planar.Dot(planar) + projection.Height * projection.Height);
            if (distance < minimum) { minimum = distance; index = i; }
        }
        return index;
    }

    /// <summary>飛行履歴を変更せず、指定時刻の予測と次着地点を返す。</summary>
    internal BallFlightEstimate Query(long timeNs) => Predict(LocalSeconds(timeNs));

    /// <summary>復元または撮影時刻を初回観測基点の単精度秒に変換する。</summary>
    private float LocalSeconds(long timeNs) => (timeNs - initialNs) / 1_000_000_000f;

    /// <summary>直前観測との差と近傍機体から発射判定用観測を作る。</summary>
    private FlightSample MakeSample(BallObservation observation, long capture)
    {
        var robot = observation.NearestRobot ?? BallRobotPose.NoNearestRobot;
        var source = LocalSeconds(observation.SourceNs);
        var command = (robot.LinearCommand == true ? FlightCommand.Linear : FlightCommand.None) |
            (robot.ChipCommand == true ? FlightCommand.Chip : FlightCommand.None);
        if (robot.KickPower is > 0 and < .5f) command = FlightCommand.Linear;
        float speed = 0, away = 0;
        if (window.Count != 0)
        {
            var previous = window[^1];
            var elapsed = source - previous.Source;
            speed = (observation.Position - previous.Position).Length() / elapsed;
            away = ((observation.Position - robot.Dribbler).Length() - (previous.Position - previous.Robot.Dribbler).Length()) / elapsed;
        }
        return new(source, LocalSeconds(capture), observation.Position, robot, observation.CameraId, speed, away, command);
    }

    /// <summary>直近4観測の単調な離脱、速度増分、ドリブラー近接を一緒に判定する。</summary>
    private bool IsLaunch()
    {
        if (window.Count < 4) return false;
        var recent = window.GetRange(window.Count - 4, 4);
        var distances = recent.Select(s => (s.Position - recent[0].Robot.Dribbler).Length()).ToArray();
        var speed = (recent[3].Position - recent[1].Position).Length() / (recent[3].Source - recent[1].Source);
        return distances[0] < .1f && distances[3] - distances[0] > .06f &&
            distances[0] < distances[1] && distances[1] < distances[2] && distances[2] < distances[3] &&
            recent[1].AwaySpeed > .1f && recent[1].AwaySpeed > recent[0].AwaySpeed && speed > 1 &&
            recent[1].Speed - recent[0].Speed > .2f;
    }

    /// <summary>発射観測窓を軌道再構成用の履歴へ切り替える。</summary>
    private void BeginShot(FlightSample sample)
    {
        foreach (var item in window) commands |= item.Command;
        var split = window.Count - 4;
        shotStart = window[split].AwaySpeed > .1f ? 0 : 1;
        lastBounce = shotStart;
        shot.AddRange(window.GetRange(split, 3));
        window.Clear();
        window.Add(sample);
    }

    /// <summary>発射追跡を終了し、その後の発射検出に使う滑動窓は維持する。</summary>
    private void EndShot()
    {
        detected = false;
        commands = FlightCommand.None;
        shot.Clear();
        arcs.Clear();
        fit = new();
    }

    /// <summary>低い球で近傍機体との急な方向変更を判定する。</summary>
    private bool NearCollision()
    {
        if (shot.Count <= 5) return false;
        var middle = shot[^2].Position;
        var incoming = shot[^3].Position - middle;
        var outgoing = shot[^1].Position - middle;
        var turning = (float)Math.Abs(Math.Atan2(incoming.Y, incoming.X) - Math.Atan2(outgoing.Y, outgoing.X));
        return (turning < .86 * Math.PI || turning > 1.14 * Math.PI) &&
            (shot[^1].Position - shot[^1].Robot.Position).Length() < .18f &&
            (!Active || Predict(shot[^1].Source).Height < .15f);
    }

    /// <summary>発射検知後の単一区間の軌道を、二種類の再構成条件から更新する。</summary>
    private void Reconstruct()
    {
        var candidate = fit.FitUnconstrained(shot, shotStart, cameras);
        if (candidate is not { } arc) return;
        startDistance = (arc.Origin - shot[shotStart].Position).Length();
        detected |= commands == FlightCommand.Chip || SpeedEvidence() || HeightEvidence(arc);
        if (!detected) return;
        var best = SelectArc(arc);
        arcs.Clear();
        if (best is { } accepted) arcs.Add(accepted);
    }

    /// <summary>同じ終端カメラの観測速度の傾きから浮き球の根拠を計算する。</summary>
    private bool SpeedEvidence()
    {
        var camera = shot[^1].Camera;
        var speeds = new List<float>();
        for (var i = 1; i < shot.Count; i++)
            if (shot[i].Camera == camera)
                speeds.Add((shot[i].Position - shot[i - 1].Position).Length() / (shot[i].Capture - shot[i - 1].Capture));
        if (speeds.Count <= 15 || shot.Count(s => s.Camera == camera) <= 10) return false;
        var average = (float)(speeds.Sum(v => (double)v) / speeds.Count);
        float x = 0, xx = 0, y = 0, xy = 0;
        int count = 0;
        for (var i = 1; i < speeds.Count; i++)
        {
            if (speeds[i] > 1.4 * average) continue;
            count++;
            x += i; xx += i * i; y += speeds[i]; xy += i * speeds[i];
        }
        var slope = (count * xy - x * y) / (count * xx - x * x) / (y / count);
        return slope > .005;
    }

    /// <summary>高さ・速度・残差・飛行時間とカメラ変更から浮き球検知を判定する。</summary>
    private bool HeightEvidence(FlightArc arc) =>
        (shot[0].Camera == shot[^1].Camera || !(arc.Height < .5)) &&
        arc.VerticalVelocity is > 1 and < 10 && arc.Error < .003f && arc.PlanarVelocity.Length() > 1.5 &&
        shot[^1].Source - arc.SourceStart < arc.VerticalVelocity / FlightArc.Gravity * 2f &&
        arc.Height > .3f && shot.Count - shotStart > 8;

    /// <summary>無拘束解と機体方向拘束解を、それぞれの採用条件で判定する。</summary>
    private FlightArc? SelectArc(FlightArc arc)
    {
        var count = shot.Count - shotStart;
        var center = shot[0].Position;
        var endpoint = shot[^1].Position;
        var angle = ReconstructionAngle(center, endpoint, arc.PlanarVelocity);
        var ratio = Active ? 1f : 1.5f;
        if (arc.VerticalVelocity is > 1 and < 10 && (double.IsNaN(angle) || angle < .7) &&
            ((count > 5 && shot[shotStart].Speed > 1) || count > 10) &&
            ErForceBallFlightFit.GroundError(shot, shotStart + 2) > ErForceBallFlightFit.FlightError(shot, shotStart + 2, arc, cameras) * ratio)
            return arc;
        var first = shot[shotStart];
        var direction = first.Robot.Dribbler - first.Robot.Position;
        var constrained = ErForceBallFlightFit.FitDirection(shot, shotStart, first.Position, direction, first.Source, cameras);
        if (ReconstructionAngle(center, endpoint, direction) < .7 && count is > 5 and < 15 &&
            constrained.VerticalVelocity is > 1 and < 10 && constrained.PlanarVelocity.Length() < 10 && constrained.Height > .3f)
            return constrained with { SourceStart = constrained.SourceStart - .01f, CaptureStart = constrained.CaptureStart - .01f };
        return null;
    }

    /// <summary>観測方向と推定方向の角度（rad）を、両方の終点から単精度の始点差を取って求める。零方向は未定義値とする。</summary>
    /// <param name="center">共通の始点（m）。</param>
    /// <param name="endpoint">観測終点（m）。</param>
    /// <param name="direction">推定方向。</param>
    /// <returns>二方向の角度（rad）。</returns>
    internal static double ReconstructionAngle(BallVector center, BallVector endpoint, BallVector direction)
    {
        var observed = endpoint - center;
        var reconstructed = (center + direction) - center;
        return Math.Acos(observed.Dot(reconstructed) / (observed.Length() * reconstructed.Length()));
    }

    /// <summary>観測処理で着地時間と曲がりを確認し、跳ね後の区間を追加・補正する。</summary>
    private void AdvanceBounce(float time)
    {
        var elapsed = time - shot[shotStart].Source;
        var latest = arcs[^1];
        if (elapsed > .3f && latest.Ended(time))
        {
            var next = latest.Bounce(shot.Count - 1, model);
            arcs.Add(next);
            if (arcs.Count > 2 && (next.Origin - shot[^1].Position).Length() > .3f) { EndShot(); return; }
        }
        var observed = FindObservedBounce();
        if (observed >= 0)
        {
            while (arcs.Count > 1 && arcs[^1].FirstSample > observed - 20) arcs.RemoveAt(arcs.Count - 1);
            var from = arcs[^1].FirstSample;
            var first = shot[from];
            var last = shot[observed];
            var duration = last.Source - first.Source;
            var completed = new FlightArc(first.Position, first.Source, first.Capture, (last.Position - first.Position) / duration,
                FlightArc.Gravity * duration / 2f, from, 0);
            arcs[^1] = completed;
            arcs.Add(completed.Bounce(observed, model));
        }
        AdjustLatestBounce();
        if (elapsed > .5f && arcs[^1].VerticalVelocity < .5f) EndShot();
    }

    /// <summary>同じ終端カメラの片側への曲がりから観測された跳ねの位置を探す。</summary>
    private int FindObservedBounce()
    {
        if (shot.Count < 10 || shot[^1].Camera != shot[^7].Camera) return -1;
        var index = shot.Count - 3;
        var origin = shot[index].Position;
        var reference = shot[lastBounce].Camera == shot[^1].Camera ? lastBounce : shotStart;
        var perpendicular = (origin - shot[reference].Position).Unit().Perpendicular();
        float negative = 0, positive = 0;
        for (var i = lastBounce + 5; i < shot.Count; i++)
        {
            if (shot[i].Camera != shot[^1].Camera) continue;
            var side = (shot[i].Position - origin).Dot(perpendicular);
            if (side < negative) negative = side;
            if (side > positive) positive = side;
        }
        if (MathF.Max(-negative, positive) <= .03f || MathF.Min(-negative, positive) != 0) return -1;
        lastBounce = index;
        return index;
    }

    /// <summary>跳ね後の観測列を方向拘束または進行方向への速度投影で補正する。</summary>
    private void AdjustLatestBounce()
    {
        if (arcs.Count < 2) return;
        var arc = arcs[^1];
        var frames = shot.Count - 1 - arc.FirstSample;
        if (frames <= 0) return;
        var direction = arc.PlanarVelocity.Unit();
        var side = direction.Perpendicular();
        var curve = 0f;
        for (var i = arc.FirstSample; i < shot.Count; i++)
            curve = MathF.Max(curve, MathF.Abs((shot[i].Position - arc.Origin).Dot(side)));
        if (curve > .05f && frames > 4)
        {
            var previous = arcs[^2];
            var proposal = ErForceBallFlightFit.FitDirection(shot, arc.FirstSample, arc.Origin, arc.PlanarVelocity, arc.SourceStart, cameras);
            if (proposal.PlanarVelocity.Length() < previous.PlanarVelocity.Length() &&
                proposal.VerticalVelocity > 0 && proposal.VerticalVelocity < previous.VerticalVelocity) arcs[^1] = proposal;
            return;
        }
        var first = shot[arc.FirstSample];
        var distance = (shot[^1].Position - arc.Origin).Dot(direction) - (first.Position - arc.Origin).Dot(direction);
        arcs[^1] = arc with { PlanarVelocity = direction * (distance / (shot[^1].Capture - first.Capture)) };
    }

    /// <summary>観測済み区間の末尾を一時的に最大1回跳ねさせ、履歴変更なしで予測する。</summary>
    private BallFlightEstimate Predict(float time)
    {
        var arc = arcs[^1];
        if (arc.Ended(time)) arc = arc.Bounce(shot.Count - 1, model);
        return arc.At(time, arcs.Count > 1);
    }
}
