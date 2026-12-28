namespace Tracker.Core.Balls;

/// <summary>地上減速度を実効モデルに設定した内部結果。前後が同値の場合は変更なし。</summary>
/// <param name="PreviousValue">設定前の実効減速度（m/s²）。</param>
/// <param name="Value">設定後の実効減速度（m/s²）。</param>
/// <param name="InternalCutoffNs">既存周期の内部時刻（ns）。原点なしで設定した場合は null。</param>
internal readonly record struct GroundRollingDecelerationApplication(float PreviousValue, float Value, long? InternalCutoffNs);

/// <summary>複製候補が共有する転がり減速度と跳ね返りの減衰モデル。</summary>
/// <param name="rollingDeceleration">転がり減速度の大きさ（m/s²）。</param>
internal sealed class BallMotionModel(float rollingDeceleration)
{
    private float initialRollingDeceleration = rollingDeceleration;
    private readonly List<(long CutoffNs, float Value)> changes = [];

    /// <summary>観測原点のない期間は初期値を、既存周期では過去の観測に旧値を残す境界値を設定する。</summary>
    internal GroundRollingDecelerationApplication? SetRollingDeceleration(float value, long? cutoffNs,
        CancellationToken receiverStopping, CancellationToken restorationRevoked = default)
    {
        var previous = changes.Count == 0 ? initialRollingDeceleration : changes[^1].Value;
        if (value != previous && cutoffNs.HasValue) changes.EnsureCapacity(checked(changes.Count + 1));
        // 調停ロック内で受信停止と復元の取消を読む確定点。受信停止は従来どおり元のトークンを直接読む。
        // 以降、待機・割当・通知を挟まず結果まで確定する。
        if (receiverStopping.IsCancellationRequested || restorationRevoked.IsCancellationRequested) return null;
        if (value == previous) return new GroundRollingDecelerationApplication(previous, previous, cutoffNs);
        if (cutoffNs is long cutoff) changes.Add((cutoff, value));
        else initialRollingDeceleration = value;
        return new GroundRollingDecelerationApplication(previous, value, cutoffNs);
    }

    /// <summary>元の時計と候補を破棄する既存の初期化後も、最後の実効値を新しい初期値とする。</summary>
    internal void ResetCutoffs()
    {
        if (changes.Count == 0) return;
        initialRollingDeceleration = changes[^1].Value;
        changes.Clear();
    }

    /// <summary>基点の係数と、照会区間の内側にある最初の切替境界の位置を取得する。</summary>
    internal (float Value, int? BoundaryIndex) GetRollingSegment(long fromNs, long toNs)
    {
        var low = 0;
        var high = changes.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (changes[middle].CutoffNs <= fromNs) low = middle + 1;
            else high = middle;
        }
        return (low == 0 ? initialRollingDeceleration : changes[low - 1].Value,
            low < changes.Count && changes[low].CutoffNs < toNs ? low : null);
    }

    /// <summary>区間で次に使う時刻を取得する。照会時刻以上の境界は現在区間に含めない。</summary>
    internal (long EndNs, float NextValue) GetRollingSegmentEnd(int boundaryIndex, long toNs) =>
        boundaryIndex < changes.Count && changes[boundaryIndex].CutoffNs < toNs
            ? changes[boundaryIndex]
            : (toNs, 0);
    /// <summary>飛行の跳ね返り後の平面速度倍率。</summary>
    internal float XyDamping { get; set; } = .60f;
    /// <summary>飛行の跳ね返り後の垂直速度倍率。</summary>
    internal float ZDamping { get; set; } = .70f;
}

/// <summary>地上運動の予測結果。</summary>
/// <param name="Position">平面位置（m）。</param>
/// <param name="Velocity">平面速度（m/s）。</param>
internal readonly record struct BallGroundEstimate(BallVector Position, BallVector Velocity);

/// <summary>一軸の補正基点・予測値と各二次元共分散の診断状態。</summary>
/// <param name="Position">補正位置（m）。</param>
/// <param name="Velocity">補正速度（m/s）。</param>
/// <param name="QueryPosition">照会位置（m）。</param>
/// <param name="QueryVelocity">照会速度（m/s）。</param>
/// <param name="P00">補正位置の分散。</param>
/// <param name="P01">補正位置と速度の共分散。</param>
/// <param name="P10">補正速度と位置の共分散。</param>
/// <param name="P11">補正速度の分散。</param>
/// <param name="QueryP00">予測位置の分散。</param>
/// <param name="QueryP01">予測位置と速度の共分散。</param>
/// <param name="QueryP10">予測速度と位置の共分散。</param>
/// <param name="QueryP11">予測速度の分散。</param>
internal readonly record struct BallAxisState(double Position, double Velocity,
    double QueryPosition, double QueryVelocity, double P00, double P01, double P10, double P11,
    double QueryP00, double QueryP01, double QueryP10, double QueryP11);

/// <summary>地上球の観測状態と非永久予測のキャッシュを別に持つ。</summary>
internal sealed class ErForceBallGroundMotion
{
    /// <summary>一軸の位置・速度を補正基点と予測キャッシュに分けて保持する。</summary>
    private sealed class Axis(double position)
    {
        internal double P = position, V, QueryP = position, QueryV;
        internal double C00 = 1, C01, C10, C11 = 1;
        internal double Q00 = 1, Q01, Q10, Q11 = 1;

        /// <summary>一軸の値状態を独立したインスタンスに複製する。</summary>
        internal Axis Duplicate() => (Axis)MemberwiseClone();
        /// <summary>一軸の補正・予測値と共分散をまとめた診断値。</summary>
        internal BallAxisState Snapshot => new(P, V, QueryP, QueryV, C00, C01, C10, C11, Q00, Q01, Q10, Q11);

        /// <summary>補正基点から経過秒と運動量を用いて予測状態・共分散を計算する。</summary>
        internal void Extrapolate(double dt, double displacement, double speedChange)
        {
            QueryP = P + dt * V + displacement;
            QueryV = V + speedChange;
            var positionNoise = dt * dt / 2 * 4;
            var speedNoise = dt * 4;
            var left00 = C00 + dt * C10;
            var left01 = C01 + dt * C11;
            Q00 = left00 + left01 * dt + positionNoise * positionNoise;
            Q01 = left01 + positionNoise * speedNoise;
            Q10 = C10 + C11 * dt + speedNoise * positionNoise;
            Q11 = C11 + speedNoise * speedNoise;
        }

        /// <summary>観測残差と観測分散を用いて補正基点・共分散を更新する。</summary>
        internal void Correct(double measured, double measurementVariance)
        {
            var innovation = measured - QueryP;
            var inverse = 1 / (Q00 + measurementVariance);
            var gainPosition = Q00 * inverse;
            var gainSpeed = Q10 * inverse;
            P = QueryP + gainPosition * innovation;
            V = QueryV + gainSpeed * innovation;
            C00 = (1 - gainPosition) * Q00;
            C01 = (1 - gainPosition) * Q01;
            C10 = -gainSpeed * Q00 + Q10;
            C11 = -gainSpeed * Q01 + Q11;
        }
    }

    private readonly BallMotionModel model;
    private Axis x, y, z;
    private double measurementVariance;

    /// <summary>指定の初期位置と時刻で地上球の運動を初期化する。</summary>
    /// <param name="timeNs">初期時刻（ns）。</param>
    /// <param name="position">初期位置（m）。</param>
    /// <param name="model">共有する転がり減速度モデル。</param>
    internal ErForceBallGroundMotion(long timeNs, BallVector position, BallMotionModel model)
    {
        this.model = model;
        x = new Axis(position.X);
        y = new Axis(position.Y);
        z = new Axis(0);
        LastObservationNs = timeNs;
        SetObservationDeviation(0.003f);
    }

    /// <summary>球モデルを共有し、各軸と補正時刻を独立に複製する。</summary>
    private ErForceBallGroundMotion(ErForceBallGroundMotion previous)
    {
        model = previous.model;
        x = previous.x.Duplicate();
        y = previous.y.Duplicate();
        z = previous.z.Duplicate();
        LastObservationNs = previous.LastObservationNs;
        measurementVariance = previous.measurementVariance;
    }

    /// <summary>補正基点を最後に更新した観測時刻（ns）。</summary>
    internal long LastObservationNs { get; private set; }
    /// <summary>予測キャッシュから得られる平面位置と速度。</summary>
    internal BallGroundEstimate Estimate => new(new BallVector((float)x.QueryP, (float)y.QueryP),
        new BallVector((float)x.QueryV, (float)y.QueryV));
    /// <summary>各軸の補正・予測と共分散の診断状態。</summary>
    internal (BallAxisState X, BallAxisState Y, BallAxisState Z) State => (x.Snapshot, y.Snapshot, z.Snapshot);
    /// <summary>同じ球モデルを参照する独立した地上運動を作る。</summary>
    /// <returns>補正・予測状態の複製。</returns>
    internal ErForceBallGroundMotion Duplicate() => new(this);

    /// <summary>指定時刻の位置から運動を再初期化し、観測偏差を既定値へ戻す。</summary>
    /// <param name="timeNs">再初期化時刻（ns）。</param>
    /// <param name="position">再初期化位置（m）。</param>
    internal void Reset(long timeNs, BallVector position)
    {
        x = new Axis(position.X);
        y = new Axis(position.Y);
        z = new Axis(0);
        LastObservationNs = timeNs;
        SetObservationDeviation(0.003f);
    }

    /// <summary>観測補正に用いる位置の標準偏差から分散を設定する。</summary>
    /// <param name="metres">標準偏差（m）。</param>
    internal void SetObservationDeviation(float metres) => measurementVariance = (double)metres * metres;

    /// <summary>接触後の速度初期化を予測キャッシュのみに反映する。</summary>
    /// <param name="velocity">設定する平面速度（m/s）。</param>
    internal void SetQueryVelocity(BallVector velocity)
    {
        x.QueryV = velocity.X;
        y.QueryV = velocity.Y;
    }

    /// <summary>観測時刻へ予測を進めて位置を補正し、補正時刻を更新する。</summary>
    /// <param name="timeNs">観測時刻（ns）。</param>
    /// <param name="position">地上観測位置（m）。</param>
    internal void Observe(long timeNs, BallVector position)
    {
        Query(timeNs);
        x.Correct(position.X, measurementVariance);
        y.Correct(position.Y, measurementVariance);
        z.Correct(0, 0);
        LastObservationNs = timeNs;
    }

    /// <summary>補正時刻より後の指定時刻へ、基点を保持したまま予測を更新する。</summary>
    /// <param name="timeNs">予測する時刻（ns）。</param>
    internal void Query(long timeNs)
    {
        if (timeNs == LastObservationNs) return;
        if (timeNs < LastObservationNs) throw new InvalidOperationException("球の補正時刻より前の予測は比較対象外です。");

        var dt = (timeNs - LastObservationNs) * 1e-9;
        var (coefficient, boundary) = model.GetRollingSegment(LastObservationNs, timeNs);
        var speed = Math.Sqrt(x.V * x.V + y.V * y.V);
        var angle = Math.Atan2(y.V, x.V);
        if (boundary is int index)
        {
            var segmentStart = LastObservationNs;
            var segmentSpeed = speed;
            double displacement = 0;
            while (segmentStart < timeNs)
            {
                var (end, nextCoefficient) = model.GetRollingSegmentEnd(index++, timeNs);
                var segmentDt = (end - segmentStart) * 1e-9;
                var loss = (float)(coefficient * segmentDt);
                displacement += segmentSpeed * segmentDt - Math.Min(segmentSpeed, loss) * segmentDt / 2;
                // 区分の末端にも既存の低速処理を適用し、補正基点・共分散は切替時刻で更新しない。
                segmentSpeed -= segmentSpeed < loss ? segmentSpeed / 2 : loss;
                segmentStart = end;
                coefficient = nextCoefficient;
            }

            var correction = displacement - speed * dt;
            var speedChange = segmentSpeed - speed;
            x.Extrapolate(dt, correction * Math.Cos(angle), speedChange * Math.Cos(angle));
            y.Extrapolate(dt, correction * Math.Sin(angle), speedChange * Math.Sin(angle));
        }
        else
        {
            var speedLoss = (float)(coefficient * dt);
            var slowsBelowZero = speed < speedLoss;
            var planarLoss = slowsBelowZero ? speed : speedLoss;
            var deltaX = -planarLoss * Math.Cos(angle);
            var deltaY = -planarLoss * Math.Sin(angle);
            x.Extrapolate(dt, deltaX * dt / 2, slowsBelowZero ? -x.V / 2 : deltaX);
            y.Extrapolate(dt, deltaY * dt / 2, slowsBelowZero ? -y.V / 2 : deltaY);
        }
        z.Extrapolate(dt, -z.P / 2, -z.V / 2);
    }

    /// <summary>予測位置から観測位置までの平面距離を求める。</summary>
    /// <param name="position">比較する位置（m）。</param>
    /// <returns>平面距離（m）。</returns>
    internal float DistanceTo(BallVector position) => (position - Estimate.Position).Length();
}
