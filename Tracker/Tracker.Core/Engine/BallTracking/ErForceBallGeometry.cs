namespace Tracker.Core.Balls;

/// <summary>球を遮る機体の円弧・ドリブラー面とカメラによる地上投影を扱う。</summary>
internal static class ErForceBallGeometry
{
    /// <summary>球の半径（m）。</summary>
    internal const float BallRadius = 0.0215f;
    /// <summary>機体の外周円半径（m）。</summary>
    internal const float RobotRadius = 0.09f;
    private const float RobotHeight = 0.15f;
    private const float VisibilityScale = 1.03f;

    /// <summary>カメラから球への視線上で指定高さの位置を求める。</summary>
    private static BallVector ProjectAtHeight(BallVector ball, BallCamera camera, float height)
    {
        var centre = new BallVector(camera.X, camera.Y);
        var portion = (camera.Z - height) / (camera.Z - BallRadius);
        return centre + (ball - centre) * portion;
    }

    /// <summary>球がカメラの機体影に近く、機体中心から離れているかを判定する。</summary>
    /// <param name="ball">球の平面位置（m）。</param>
    /// <param name="robot">機体の姿勢。</param>
    /// <param name="camera">カメラ校正。</param>
    /// <returns>観測偏差を広げる影の近接条件を満たす場合は真。</returns>
    internal static bool NearShadow(BallVector ball, BallRobotPose robot, BallCamera camera)
    {
        var projection = ProjectAtHeight(ball, camera, RobotHeight);
        var fromBall = (projection - ball).Unit();
        var startOffset = robot.Position - ball;
        var endOffset = robot.Position - projection;
        var distance = startOffset.Dot(fromBall) < 0 ? startOffset.Length()
            : endOffset.Dot(fromBall) > 0 ? endOffset.Length()
            : MathF.Abs(endOffset.X * fromBall.Y - endOffset.Y * fromBall.X);
        return distance - RobotRadius < 0.02f && startOffset.Length() > RobotRadius + 0.03f;
    }

    /// <summary>機体の過去姿勢を用いて球中心が遮られる可能性を判定する。</summary>
    /// <param name="pastBall">過去の球位置（m）。</param>
    /// <param name="robots">照会時の機体列。</param>
    /// <param name="camera">主カメラの校正。</param>
    /// <returns>少なくとも一つの機体が球を隠す場合は真。</returns>
    internal static bool FeasiblyInvisible(BallVector pastBall, IReadOnlyList<BallRobotPose> robots,
        BallCamera camera) => robots.Any(robot => !VisibleUnderRobot(pastBall, robot.AtPast(), camera));

    /// <summary>機体の前面と円弧を考慮して球中心の可視性を判定する。</summary>
    /// <param name="ball">球の平面位置（m）。</param>
    /// <param name="robot">評価対象の機体。</param>
    /// <param name="camera">カメラ校正。</param>
    /// <param name="visibilityScale">機体の可視性評価寸法の倍率。</param>
    /// <returns>球中心が機体に遮られず見える場合は真。</returns>
    internal static bool VisibleUnderRobot(BallVector ball, BallRobotPose robot, BallCamera camera, float visibilityScale = VisibilityScale)
    {
        var radius = RobotRadius * visibilityScale;
        var projected = ProjectAtHeight(ball, camera, RobotHeight * visibilityScale);
        var radiusCovered = (robot.Position - projected).Length() <= radius;
        var ahead = (projected - robot.Dribbler).Dot(robot.Dribbler - robot.Position) > 0;
        return (!radiusCovered || ahead) && !RobotCrossing(ball, projected, robot, radius, 0.98f).HasValue;
    }

    /// <summary>円弧とドリブラー前面で定義した拡縮機体の内部かを判定する。</summary>
    /// <param name="point">評価する位置（m）。</param>
    /// <param name="robot">機体の姿勢。</param>
    /// <param name="scale">機体サイズの倍率。</param>
    /// <returns>境界を含めて機体内側にある場合は真。</returns>
    internal static bool InsideRobot(BallVector point, BallRobotPose robot, float scale = 1f)
    {
        var dribblerVector = robot.Dribbler - robot.Position;
        return (point - robot.Position).Length() <= RobotRadius * scale &&
            (point - (robot.Position + dribblerVector * scale)).Dot(dribblerVector.Unit()) <= 0;
    }

    /// <summary>確定した境界交点と始点からの距離（m）。</summary>
    private readonly record struct BoundaryHit(BallVector Point, float Priority);

    /// <summary>線分と機体の境界交点を前面優先と距離の規則で選ぶ。</summary>
    /// <param name="start">線分始点（m）。</param>
    /// <param name="end">線分終点（m）。</param>
    /// <param name="robot">機体の姿勢。</param>
    /// <param name="radius">外周の基準半径（m）。</param>
    /// <param name="scale">機体サイズの倍率。</param>
    /// <returns>採用した交点。該当する交点がなければ null。</returns>
    internal static BallVector? RobotCrossing(BallVector start, BallVector end, BallRobotPose robot,
        float radius = RobotRadius, float scale = 1f)
    {
        var front = scale == 1f ? robot.Dribbler : robot.Position + (robot.Dribbler - robot.Position) * scale;
        var heading = (front - robot.Position).Unit();
        var scaledRadius = radius * scale;
        var advance = end - start;
        var onFront = FrontBoundaryHit(start, advance, front, heading, robot.Position, scaledRadius);
        var onArc = RearArcHit(start, end, robot.Position, front, heading, scaledRadius);

        // 前面から進入する場合は平面を優先する。それ以外は距離を比較し、同値は平面。
        if (onFront is { } flat && (start - front).Dot(heading) >= 0) return flat.Point;
        return (onArc, onFront) switch
        {
            (null, null) => null,
            ({ } arc, null) => arc.Point,
            (null, { } face) => face.Point,
            ({ } arc, { } face) => arc.Priority < face.Priority ? arc.Point : face.Point,
        };
    }

    /// <summary>ドリブラー面への線分の交点を区間と円の内側に限定する。</summary>
    private static BoundaryHit? FrontBoundaryHit(BallVector start, BallVector delta,
        BallVector front, BallVector heading, BallVector centre, float radius)
    {
        var longitudinal = heading.Dot(delta);
        if (MathF.Abs(longitudinal) / (heading.Length() * delta.Length()) < 0.0001) return null;
        var relative = front - start;
        var t = heading.Dot(relative) / longitudinal;
        if (!(t >= 0 && t <= 1)) return null;

        // 平面に沿う座標を反対向きの法線で解く。境界の丸めを保つため平面上の点として評価する。
        var lateral = heading.Perpendicular();
        var crossNormal = delta.Perpendicular();
        var s = crossNormal.Dot(start - front) / crossNormal.Dot(lateral);
        var point = front + lateral * s;
        return (point - centre).Length() > radius ? null : new BoundaryHit(point, (point - start).Length());
    }

    /// <summary>円の最初の区間内交点が機体の後方円弧にある場合だけ返す。</summary>
    private static BoundaryHit? RearArcHit(BallVector start, BallVector end, BallVector centre,
        BallVector front, BallVector heading, float radius)
    {
        // 円の最初の区間内交点だけで半円を判定する。
        var point = CircleCrossing(start, end, centre, radius);
        return point is { } hit && !((hit - front).Dot(heading) >= 0)
            ? new BoundaryHit(hit, (hit - start).Length()) : null;
    }

    /// <summary>過去位置が現在の機体内部なら、機体の並進に追従させた点を外周へ射影する。</summary>
    /// <param name="pastBall">球の過去位置（m）。</param>
    /// <param name="robot">現在と過去の機体姿勢。</param>
    /// <returns>現在の機体境界との交差判定に使用する始点（m）。</returns>
    internal static BallVector ContactTestOrigin(BallVector pastBall, BallRobotPose robot)
    {
        if (!InsideRobot(pastBall, robot, 1.01f)) return pastBall;
        var pastLocal = pastBall - robot.PastPosition;
        var carried = robot.Position + pastLocal;
        if (!InsideRobot(carried, robot, 1.01f)) return carried;
        var radialEndpoint = robot.Position + (carried - robot.Position).Unit();
        return RobotCrossing(carried, radialEndpoint, robot, RobotRadius, 1.05f) ?? carried;
    }

    /// <summary>線分上の円との最初の交点を求める。</summary>
    /// <param name="start">線分始点（m）。</param>
    /// <param name="end">線分終点（m）。</param>
    /// <param name="centre">円の中心（m）。</param>
    /// <param name="radius">円の半径（m）。</param>
    /// <returns>区間内で始点に最も近い交点。交点なしは null。</returns>
    internal static BallVector? CircleCrossing(BallVector start, BallVector end, BallVector centre, float radius)
    {
        var segment = end - start;
        var length = segment.Length();
        var unit = segment.Unit();
        var difference = start - centre;
        var a = unit.Dot(unit);
        var b = 2 * unit.Dot(difference);
        var c = difference.Dot(difference) - radius * radius;
        var discriminant = b * b - 4 * a * c;
        if (discriminant < 0) return null;
        if (discriminant < 0.00001)
        {
            var tangent = -b / (2 * a);
            return tangent >= 0 && tangent <= length ? start + unit * tangent : null;
        }
        var root = MathF.Sqrt(discriminant);
        var near = (-b - root) / (2 * a);
        var far = (-b + root) / (2 * a);
        if (near >= 0 && near <= length) return start + unit * near;
        return far >= 0 && far <= length ? start + unit * far : null;
    }

}
