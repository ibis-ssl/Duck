namespace Tracker.Core.Balls;

/// <summary>浮き球の観測列に含める撮影・復元時刻と局所運動量。</summary>
/// <param name="Source">候補初期時刻からの復元秒。</param>
/// <param name="Capture">候補初期時刻からの撮影秒。</param>
/// <param name="Position">生観測の平面位置（m）。</param>
/// <param name="Robot">観測時点の近傍機体。</param>
/// <param name="Camera">観測カメラ番号。</param>
/// <param name="Speed">直前観測からの平面速度（m/s）。</param>
/// <param name="AwaySpeed">ドリブラーから離れる速度（m/s）。</param>
/// <param name="Command">発射観測の指令分類。</param>
internal readonly record struct FlightSample(float Source, float Capture, BallVector Position, BallRobotPose Robot,
    int Camera, float Speed, float AwaySpeed, FlightCommand Command);

/// <summary>観測窓で受けた発射指令の組合せ。</summary>
[Flags]
internal enum FlightCommand
{
    /// <summary>指令なし。</summary>
    None = 0,
    /// <summary>平面キック指令。</summary>
    Linear = 1,
    /// <summary>浮き球キック指令。</summary>
    Chip = 2
}

/// <summary>地面を離れて次に着地するまでの放物線一区間。</summary>
/// <param name="Origin">飛行開始位置（m）。</param>
/// <param name="SourceStart">復元時計での開始秒。</param>
/// <param name="CaptureStart">撮影時計での開始秒。</param>
/// <param name="PlanarVelocity">平面速度（m/s）。</param>
/// <param name="VerticalVelocity">開始点の垂直速度（m/s）。</param>
/// <param name="FirstSample">区間の先頭観測の添字。</param>
/// <param name="Error">再構成の残差指標。</param>
internal readonly record struct FlightArc(BallVector Origin, float SourceStart, float CaptureStart,
    BallVector PlanarVelocity, float VerticalVelocity, int FirstSample, float Error)
{
    /// <summary>飛行再構成で使用する重力加速度（m/s²）。</summary>
    internal const float Gravity = 9.81f;
    /// <summary>開始点から着地までの飛行秒。</summary>
    internal float Duration => 2 * VerticalVelocity / Gravity;
    /// <summary>最高到達高さ（m）。</summary>
    internal float Height => VerticalVelocity * (VerticalVelocity / Gravity) - Gravity * .5f * (VerticalVelocity / Gravity) * (VerticalVelocity / Gravity);
    /// <summary>地面に戻る平面位置（m）。</summary>
    internal BallVector Touchdown => Origin + PlanarVelocity * Duration;
    /// <summary>復元時計の照会秒が着地時刻を厳密に超えたかを判定する。</summary>
    internal bool Ended(float time) => time - SourceStart > Duration;
    /// <summary>着地した区間から平面・垂直速度の減衰倍率を用いて次区間を作る。</summary>
    internal FlightArc Bounce(int firstSample, BallMotionModel model) => new(Touchdown, SourceStart + Duration,
        CaptureStart + Duration, PlanarVelocity * model.XyDamping, VerticalVelocity * model.ZDamping, firstSample, Error);
    /// <summary>指定復元秒の位置・速度と着地点を求める。</summary>
    internal BallFlightEstimate At(float time, bool bouncing)
    {
        var elapsed = time - SourceStart;
        return new(Origin + PlanarVelocity * elapsed, elapsed * VerticalVelocity - .5f * Gravity * elapsed * elapsed,
            PlanarVelocity, VerticalVelocity - Gravity * elapsed, Touchdown, bouncing);
    }
}

/// <summary>飛行照会の三次元位置・速度・次着地点と観測済み跳ね状態。</summary>
/// <param name="Position">平面位置（m）。</param>
/// <param name="Height">垂直位置（m）。</param>
/// <param name="Velocity">平面速度（m/s）。</param>
/// <param name="VerticalVelocity">垂直速度（m/s）。</param>
/// <param name="Touchdown">次の着地位置（m）。</param>
/// <param name="Bouncing">観測処理で複数の飛行区間を保持しているか。</param>
internal readonly record struct BallFlightEstimate(BallVector Position, float Height, BallVector Velocity,
    float VerticalVelocity, BallVector Touchdown, bool Bouncing);

/// <summary>投影された球の観測方程式を、飛行または地上の運動へ再構成する。</summary>
internal sealed class ErForceBallFlightFit
{
    private readonly List<(float[] Row, float Value)> history = [];
    private int inserted;
    private float bias = .1f;

    /// <summary>次回再構成に引き継ぐ開始位置重み。</summary>
    internal float Bias => bias;
    /// <summary>過去の校正で作成した方程式の最終観測添字。</summary>
    internal int Inserted => inserted;

    /// <summary>別候補へ既存の観測方程式と重みを値として継承する。</summary>
    internal ErForceBallFlightFit Duplicate()
    {
        var result = new ErForceBallFlightFit { inserted = inserted, bias = bias };
        result.history.AddRange(history.Select(e => ((float[])e.Row.Clone(), e.Value)));
        return result;
    }

    /// <summary>新しい観測だけを最新校正で方程式化し、開始位置重みを調整して放物線を推定する。</summary>
    internal FlightArc? FitUnconstrained(IReadOnlyList<FlightSample> samples, int start, BallCameraRegistry cameras)
    {
        var first = samples[start];
        if (inserted == 0) inserted = start - 1;
        while (history.Count < (inserted + 1) * 2) history.Add((new float[6], 0));
        for (var i = inserted + 1; i < samples.Count; i++)
        {
            var sample = samples[i];
            var camera = cameras.Get(sample.Camera);
            var time = sample.Capture - first.Capture;
            var ray = (sample.Position - new BallVector(camera.X, camera.Y)) / camera.Z;
            var gravityTermX = (float)(.5 * FlightArc.Gravity * ray.X * time * time + sample.Position.X);
            var gravityTermY = (float)(.5 * FlightArc.Gravity * ray.Y * time * time + sample.Position.Y);
            history.Add(([ray.X, ray.X * time, 1, time, 0, 0], gravityTermX));
            history.Add(([ray.Y, ray.Y * time, 0, 0, 1, time], gravityTermY));
            inserted = i;
        }
        var matrix = new float[history.Count + 2, 6];
        var target = new float[history.Count + 2];
        for (var i = 0; i < history.Count; i++)
            SetRow(matrix, target, i + 2, history[i].Row, history[i].Value);
        float[] solution;
        while (true)
        {
            matrix[0, 2] = matrix[1, 4] = bias;
            target[0] = first.Position.X * bias;
            target[1] = first.Position.Y * bias;
            solution = ErForceFlightLeastSquares.Solve(matrix, target).Values;
            var discrepancy = (new BallVector(solution[2], solution[4]) - first.Position).Length();
            if (!(discrepancy > .03f))
            {
                if (bias > .1f) bias /= 1.2f;
                break;
            }
            bias *= 1.2f;
        }
        var discriminant = solution[1] * solution[1] + FlightArc.Gravity * solution[0] * 2;
        if (discriminant < 0) return null;
        var groundTime = (solution[1] - MathF.Sqrt(discriminant)) / FlightArc.Gravity;
        var movement = new BallVector(solution[3], solution[5]);
        return new(new BallVector(solution[2], solution[4]) + movement * groundTime,
            first.Source + groundTime, first.Capture + groundTime, movement,
            solution[1] - FlightArc.Gravity * groundTime, start,
            Residual(matrix, target, solution, false) / (samples.Count - start));
    }

    /// <summary>初期位置と平面方向を固定して、復元時計上の飛行速度を推定する。</summary>
    internal static FlightArc FitDirection(IReadOnlyList<FlightSample> samples, int start, BallVector origin,
        BallVector direction, float timeOrigin, BallCameraRegistry cameras)
    {
        direction = direction.Unit();
        var matrix = new float[(samples.Count - start + 1) * 2, 3];
        var target = new float[matrix.GetLength(0)];
        for (var i = start; i < samples.Count; i++)
        {
            var s = samples[i];
            var cam = cameras.Get(s.Camera);
            var t = s.Source - timeOrigin;
            var ray = (new BallVector(cam.X, cam.Y) - s.Position) / cam.Z;
            var row = (i - start) * 2;
            SetRow(matrix, target, row, [ray.X * t, -direction.X * t, ray.X],
                (float)(.5 * FlightArc.Gravity * ray.X * t * t + origin.X - s.Position.X));
            SetRow(matrix, target, row + 1, [ray.Y * t, -direction.Y * t, ray.Y],
                (float)(.5 * FlightArc.Gravity * ray.Y * t * t + origin.Y - s.Position.Y));
        }
        var fit = ErForceFlightLeastSquares.Solve(matrix, target).Values;
        return new(origin, timeOrigin, timeOrigin, direction.Unit() * fit[1], fit[0], start,
            Residual(matrix, target, fit, true) / (samples.Count - start));
    }

    /// <summary>同じ撮影時計の等速・減速地上軌道を比較し、観測位置の残差合計を求める。</summary>
    internal static float GroundError(IReadOnlyList<FlightSample> samples, int start)
    {
        var first = samples[start];
        var matrix = new float[(samples.Count - start + 1) * 2, 4];
        var target = new float[matrix.GetLength(0)];
        for (var i = start; i < samples.Count; i++)
        {
            var t = samples[i].Capture - first.Capture;
            var row = (i - start) * 2;
            SetRow(matrix, target, row, [1, 0, t, 0], samples[i].Position.X);
            SetRow(matrix, target, row + 1, [0, 1, 0, t], samples[i].Position.Y);
        }
        var linear = ErForceFlightLeastSquares.Solve(matrix, target).Values;
        var origin = new BallVector(linear[0], linear[1]);
        var velocity = new BallVector(linear[2], linear[3]);
        var direction = velocity.Unit();
        for (var i = start; i < samples.Count; i++)
        {
            var t = samples[i].Capture - first.Capture;
            var row = (i - start) * 2;
            SetRow(matrix, target, row, [1, 0, t * direction.X, -.5f * t * t * direction.X], samples[i].Position.X);
            SetRow(matrix, target, row + 1, [0, 1, t * direction.Y, -.5f * t * t * direction.Y], samples[i].Position.Y);
        }
        var decelerating = ErForceFlightLeastSquares.Solve(matrix, target).Values;
        if (decelerating[3] >= 0)
        {
            origin = new(decelerating[0], decelerating[1]);
            velocity = direction * decelerating[2];
        }
        var acceleration = direction * (decelerating[3] > 0 ? decelerating[3] : 0);
        float error = 0;
        for (var i = start; i < samples.Count; i++)
        {
            var t = samples[i].Capture - first.Capture;
            error += (origin + velocity * t - acceleration * (.5f * t * t) - samples[i].Position).Length();
        }
        return error;
    }

    /// <summary>採用判定用の飛行観測残差。固定元は最初の観測カメラを全誤差の投影に使う。</summary>
    internal static float FlightError(IReadOnlyList<FlightSample> samples, int start, FlightArc arc, BallCameraRegistry cameras)
    {
        var camera = cameras.Get(samples[0].Camera);
        float error = 0;
        for (var i = start; i < samples.Count; i++)
        {
            var elapsed = samples[i].Capture - arc.CaptureStart;
            var position = arc.Origin + arc.PlanarVelocity * elapsed;
            var z = arc.VerticalVelocity * elapsed - .5f * FlightArc.Gravity * elapsed * elapsed;
            error += (Project(position, z, camera).Position - samples[i].Position).Length();
        }
        return error;
    }

    /// <summary>カメラと三次元球位置を結ぶ視線を地面に投影する。</summary>
    internal static (BallVector Position, float Height) Project(BallVector position, float height, BallCamera camera)
    {
        var center = new BallVector(camera.X, camera.Y);
        var factor = -camera.Z / (camera.Z - height);
        return (center + (center - position) * factor, camera.Z + (camera.Z - height) * factor);
    }

    /// <summary>観測方程式の行と右辺を一緒に設定する。</summary>
    private static void SetRow(float[,] matrix, float[] target, int row, float[] values, float value)
    {
        for (var column = 0; column < values.Length; column++) matrix[row, column] = values[column];
        target[row] = value;
    }

    /// <summary>観測方程式の絶対残差和またはユークリッド残差長を求める。</summary>
    private static float Residual(float[,] matrix, float[] target, float[] solution, bool squared)
    {
        float sum = 0;
        for (var row = 0; row < target.Length; row++)
        {
            float value = 0;
            for (var column = 0; column < solution.Length; column++) value += matrix[row, column] * solution[column];
            var error = value - target[row];
            sum += squared ? error * error : MathF.Abs(error);
        }
        return squared ? MathF.Sqrt(sum) : sum;
    }
}
