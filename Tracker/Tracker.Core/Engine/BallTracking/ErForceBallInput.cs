namespace Tracker.Core.Balls;

/// <summary>ER-Force 内部座標の平面位置。単位はメートルまたはメートル毎秒。</summary>
/// <param name="X">内部座標の X 成分。</param>
/// <param name="Y">内部座標の Y 成分。</param>
internal readonly record struct BallVector(float X, float Y)
{
    /// <summary>二つの平面ベクトルの和を求める。</summary>
    /// <param name="a">左辺。</param>
    /// <param name="b">右辺。</param>
    /// <returns>和。</returns>
    public static BallVector operator +(BallVector a, BallVector b) => new(a.X + b.X, a.Y + b.Y);
    /// <summary>二つの平面ベクトルの差を求める。</summary>
    /// <param name="a">左辺。</param>
    /// <param name="b">右辺。</param>
    /// <returns>差。</returns>
    public static BallVector operator -(BallVector a, BallVector b) => new(a.X - b.X, a.Y - b.Y);
    /// <summary>平面ベクトルを定数倍する。</summary>
    /// <param name="a">ベクトル。</param>
    /// <param name="b">倍率。</param>
    /// <returns>変換結果。</returns>
    public static BallVector operator *(BallVector a, float b) => new(a.X * b, a.Y * b);
    /// <summary>平面ベクトルを定数で割る。</summary>
    /// <param name="a">ベクトル。</param>
    /// <param name="b">除数。</param>
    /// <returns>変換結果。</returns>
    public static BallVector operator /(BallVector a, float b) => new(a.X / b, a.Y / b);

    /// <summary>二つのベクトルの内積を求める。</summary>
    /// <param name="other">もう一方のベクトル。</param>
    /// <returns>内積。</returns>
    internal float Dot(BallVector other) => X * other.X + Y * other.Y;
    /// <summary>ベクトルのユークリッド長を求める。</summary>
    /// <returns>成分と同じ単位の長さ。</returns>
    internal float Length() => MathF.Sqrt(Dot(this));
    /// <summary>非零ベクトルを長さ 1 にし、零ベクトルはそのまま返す。</summary>
    /// <returns>正規化したベクトル。</returns>
    internal BallVector Unit()
    {
        var square = Dot(this);
        return square > 0 ? this / MathF.Sqrt(square) : this;
    }

    /// <summary>ベクトルを時計回りに 90 度回転する。</summary>
    /// <returns>元と同じ長さの直交ベクトル。</returns>
    internal BallVector Perpendicular() => new(Y, -X);
}

/// <summary>カメラを内部三次元座標と焦点距離で表す校正値。</summary>
/// <param name="X">内部 X 座標（m）。</param>
/// <param name="Y">内部 Y 座標（m）。</param>
/// <param name="Z">高さ（m）。</param>
/// <param name="FocalLength">Vision の焦点距離（画素）。</param>
internal readonly record struct BallCamera(float X, float Y, float Z, float FocalLength);

/// <summary>チームと番号で機体を識別する。</summary>
/// <param name="Team">機体の所属チーム。</param>
/// <param name="RobotId">チーム内のロボット番号。</param>
internal readonly record struct BallRobotIdentity(TrackerTeam Team, uint RobotId);

/// <summary>ロボット追跡側が観測時刻または世界照会時刻に決定した姿勢。</summary>
/// <param name="Identity">機体識別子。近傍機体なしの番兵は null。</param>
/// <param name="Position">現在照会の中心位置（m）。</param>
/// <param name="Dribbler">現在照会のドリブラー位置（m）。</param>
/// <param name="PastPosition">補正基点の中心位置（m）。</param>
/// <param name="PastDribbler">補正基点のドリブラー位置（m）。</param>
/// <param name="Velocity">機体の平面速度（m/s）。</param>
/// <param name="AngularVelocity">機体の角速度（rad/s）。</param>
/// <param name="ChipCommand">浮き球指令の有無。データなしは null。</param>
/// <param name="LinearCommand">平面キック指令の有無。データなしは null。</param>
/// <param name="DribblerActive">ドリブラー活動状態。データなしは null。</param>
/// <param name="KickPower">キック強度の入力値。データなしは null。</param>
internal readonly record struct BallRobotPose(
    BallRobotIdentity? Identity, BallVector Position, BallVector Dribbler,
    BallVector PastPosition, BallVector PastDribbler,
    BallVector Velocity = default, float AngularVelocity = 0,
    bool? ChipCommand = null, bool? LinearCommand = null,
    bool? DribblerActive = null, float? KickPower = null)
{
    /// <summary>機体の中心とドリブラーを過去の補正姿勢へ置き換える。</summary>
    /// <returns>過去姿勢にした機体状態。</returns>
    internal BallRobotPose AtPast() => this with { Position = PastPosition, Dribbler = PastDribbler };
    /// <summary>原版で近傍機体が見つからない場合のゼロ値に対応する番兵。</summary>
    internal static BallRobotPose NoNearestRobot => new(null, default, default, default, default);
}

/// <summary>生Visionの mm 座標を保つ。近傍数の境界はmm単精度で評価する。</summary>
/// <param name="RawXmm">Vision の X 座標（mm）。</param>
/// <param name="RawYmm">Vision の Y 座標（mm）。</param>
/// <param name="Area">Vision の検出面積。省略時は 0。</param>
internal readonly record struct BallDetection(float RawXmm, float RawYmm, uint Area)
{
    /// <summary>生 Vision 座標を回転し内部のメートル座標へ変換した位置。</summary>
    internal BallVector Position => new(-RawYmm / 1000f, RawXmm / 1000f);
}

/// <summary>受信側で復元した時刻と、到着時に複製した生球観測。</summary>
/// <param name="CameraId">観測カメラ番号。</param>
/// <param name="FrameNumber">Vision のフレーム番号。</param>
/// <param name="SourceNs">受信時計に復元した観測時刻（ns）。</param>
/// <param name="CaptureNs">Vision の元撮影時刻（ns）。不明時は null。</param>
/// <param name="ProcessingDelayNs">Vision 内の処理遅延（ns）。</param>
/// <param name="Detections">受信時に複製した球検出列。</param>
/// <param name="Region">受信時の観測領域。null は全領域。</param>
internal sealed record BallPacket(int CameraId, uint FrameNumber, long SourceNs, long? CaptureNs,
    long ProcessingDelayNs, IReadOnlyList<BallDetection> Detections, TrackerObservationRegion? Region = null);

/// <summary>関連付け可能な球検出と、その観測時刻の近傍機体状態。</summary>
/// <param name="SourceNs">復元した観測時刻（ns）。</param>
/// <param name="CaptureNs">元撮影時刻（ns）。不明時は null。</param>
/// <param name="ProcessingDelayNs">Vision 内の処理遅延（ns）。</param>
/// <param name="CameraId">観測カメラ番号。</param>
/// <param name="Area">元の検出面積。</param>
/// <param name="Position">内部の平面位置（m）。</param>
/// <param name="NearestRobot">ドリブラーが最も近い機体。見つからなければ null。</param>
internal readonly record struct BallObservation(long SourceNs, long? CaptureNs, long ProcessingDelayNs,
    int CameraId, uint Area, BallVector Position, BallRobotPose? NearestRobot);

/// <summary>全比較候補が参照するカメラ校正の最新値を保持する。</summary>
internal sealed class BallCameraRegistry
{
    private readonly Dictionary<int, BallCamera> cameras = [];

    /// <summary>完全な三次元位置を持つカメラ校正だけを反映する。</summary>
    /// <param name="geometry">Vision の Geometry パケット。</param>
    internal void Update(SSL_GeometryData geometry)
    {
        foreach (var calibration in geometry.Calib)
        {
            if (calibration.CameraId > int.MaxValue || !calibration.HasDerivedCameraWorldTx ||
                !calibration.HasDerivedCameraWorldTy || !calibration.HasDerivedCameraWorldTz)
            {
                continue;
            }

            cameras[(int)calibration.CameraId] = new BallCamera(-calibration.DerivedCameraWorldTy / 1000f,
                calibration.DerivedCameraWorldTx / 1000f, calibration.DerivedCameraWorldTz / 1000f,
                calibration.FocalLength);
        }
    }

    /// <summary>指定カメラの校正が登録済みかを確認する。</summary>
    /// <param name="camera">カメラ番号。</param>
    /// <param name="value">登録済みの校正値。</param>
    /// <returns>校正が存在する場合は真。</returns>
    internal bool TryGet(int camera, out BallCamera value) => cameras.TryGetValue(camera, out value);
    /// <summary>登録済みカメラの最新校正を取得する。</summary>
    /// <param name="camera">登録済みのカメラ番号。</param>
    /// <returns>対応する校正値。</returns>
    internal BallCamera Get(int camera) => cameras[camera];
    /// <summary>リセット時に全カメラの校正を破棄する。</summary>
    internal void Clear() => cameras.Clear();
}

/// <summary>内部の比較入口。撮影時刻の復元は既存の受信時計の担当とする。</summary>
internal static class BallInput
{
    /// <summary>受信時の生球検出を値として複製し、二つの観測時刻を保持する。</summary>
    /// <param name="frame">受信した Vision フレーム。</param>
    /// <param name="sourceNs">復元した観測時刻（ns）。</param>
    /// <param name="processingDelayNs">Vision 内の処理遅延（ns）。</param>
    /// <returns>比較入力として保持する球パケット。</returns>
    internal static BallPacket Capture(SSL_DetectionFrame frame, long sourceNs, long processingDelayNs)
    {
        var camera = checked((int)frame.CameraId);
        long? capture = double.IsFinite(frame.TCapture) && frame.TCapture > 0 && frame.TCapture < long.MaxValue / 1e9
            ? (long)(frame.TCapture * 1e9)
            : null;
        return new BallPacket(camera, frame.FrameNumber, sourceNs, capture, processingDelayNs,
            frame.Balls.Select(ball => new BallDetection(ball.X, ball.Y, ball.Area)).ToArray());
    }

    /// <summary>観測領域と生検出の密集条件を適用し、有限距離で最も近い機体を個別に割り当てる。</summary>
    /// <param name="packet">複製済み球パケット。</param>
    /// <param name="robots">観測時刻の機体列。</param>
    /// <param name="inRegion">観測領域の条件。null は全領域。</param>
    /// <returns>候補関連付けに使用する観測列。</returns>
    internal static BallObservation[] Observations(BallPacket packet, IReadOnlyList<BallRobotPose> robots,
        Predicate<BallDetection>? inRegion)
    {
        var eligible = new List<BallObservation>();
        foreach (var detection in packet.Detections)
        {
            if (inRegion is not null && !inRegion(detection)) continue;
            var near = packet.Detections.Count(other =>
                new BallVector(detection.RawXmm - other.RawXmm, detection.RawYmm - other.RawYmm).Length() < 500f);
            if (near > 3) continue;
            var position = detection.Position;
            BallRobotPose? nearest = null;
            var minimum = float.MaxValue;
            foreach (var robot in robots)
            {
                var distance = (position - robot.Dribbler).Length();
                if (distance < minimum)
                {
                    minimum = distance;
                    nearest = robot;
                }
            }
            eligible.Add(new BallObservation(packet.SourceNs, packet.CaptureNs, packet.ProcessingDelayNs,
                packet.CameraId, detection.Area, position, nearest));
        }
        return [.. eligible];
    }
}
