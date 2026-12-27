namespace Tracker.Core.Balls;

/// <summary>不可視時に球と機体の接触関係を区別する。</summary>
internal enum GroundContactKind
{
    /// <summary>近接した未確定状態。</summary>
    Nearby,
    /// <summary>機体境界との交差で確定した状態。</summary>
    Intersection,
    /// <summary>連続ドリブル観測から旋回追従を選んだ状態。</summary>
    Rotation
}

/// <summary>不可視中の接触点と追従履歴を保持する値。</summary>
/// <param name="Robot">接触先のチーム別識別子。番兵は null。</param>
/// <param name="Kind">接触状態の種類。</param>
/// <param name="LocalOffset">機体前方向・横方向の局所座標（m）。</param>
/// <param name="PushedPosition">押し出し位置（m）。</param>
/// <param name="StoppedPosition">ドリブラー停止位置（m）。</param>
/// <param name="DribblerWasActive">不可視中にドリブラーが活動したか。</param>
internal readonly record struct GroundContactMemory(BallRobotIdentity? Robot, GroundContactKind Kind,
    BallVector LocalOffset, BallVector PushedPosition, BallVector StoppedPosition, bool DribblerWasActive);

/// <summary>接触、ボレー、最高速度の診断状態。</summary>
/// <param name="Active">不可視接触状態。</param>
/// <param name="RotationHint">最後の観測に基づく旋回追従候補。</param>
/// <param name="DribblerObservations">近接ドリブラー観測の連続数。</param>
/// <param name="PreviousIntersection">直近の観測で将来交差を検出したか。</param>
/// <param name="LastFreeSpeed">交差がなかった直近の球速度（m/s）。</param>
/// <param name="DecelerationFrames">大きな加速がない連続観測数。</param>
/// <param name="NearRobotDuringPeak">ピーク集計中の機体近傍判定。</param>
/// <param name="PeakSpeed">集計中の速度最大値（m/s）。</param>
/// <param name="MaximumSpeed">確定・平滑化した最高速度（m/s）。</param>
internal readonly record struct GroundContactSnapshot(GroundContactMemory? Active, GroundContactMemory? RotationHint,
    int DribblerObservations, bool PreviousIntersection, float LastFreeSpeed, int DecelerationFrames,
    bool NearRobotDuringPeak, float PeakSpeed, float MaximumSpeed);

/// <summary>地上運動の補正基点と区別して不可視接触・照会出力の補正を管理する。</summary>
internal sealed class ErForceBallContact
{
    private GroundContactMemory? active, rotationHint;
    private int dribblerObservations, decelerationFrames;
    private bool previousIntersection, nearRobotDuringPeak;
    private float lastFreeSpeed, peakSpeed, maximumSpeed;

    /// <summary>接触状態を値として取得する。</summary>
    internal GroundContactSnapshot Snapshot => new(active, rotationHint, dribblerObservations, previousIntersection,
        lastFreeSpeed, decelerationFrames, nearRobotDuringPeak, peakSpeed, maximumSpeed);

    /// <summary>観測関連付けに直前の報告位置を使用する状態かを取得する。</summary>
    internal bool UsesReportedPosition => active.HasValue;

    /// <summary>接触・速度履歴を別カメラ用に複製する。</summary>
    /// <returns>可変状態を共有しない接触履歴。</returns>
    internal ErForceBallContact Duplicate() => (ErForceBallContact)MemberwiseClone();

    /// <summary>地上運動の再初期化と速度ピーク集計の基点を同時に更新する。</summary>
    /// <param name="motion">地上運動。</param>
    /// <param name="timeNs">観測時刻（ns）。</param>
    /// <param name="position">初期化位置（m）。</param>
    internal void ResetMotion(ErForceBallGroundMotion motion, long timeNs, BallVector position)
    {
        motion.Reset(timeNs, position);
        decelerationFrames = 0;
        nearRobotDuringPeak = true;
    }

    /// <summary>接触状態が残る再捕捉時に、確定交差または6回以上の空更新で地上運動を再初期化する。</summary>
    /// <param name="observation">再捕捉した実観測。</param>
    /// <param name="emptyFrames">直前までの自カメラ空更新数。</param>
    /// <param name="motion">再初期化する地上運動。</param>
    internal void BeginObservation(BallObservation observation, int emptyFrames, ErForceBallGroundMotion motion)
    {
        if (active is { } contact && (contact.Kind == GroundContactKind.Intersection || emptyFrames > 5))
        {
            ResetMotion(motion, observation.SourceNs, observation.Position);
            var robot = observation.NearestRobot ?? BallRobotPose.NoNearestRobot;
            motion.SetQueryVelocity(AttachmentVelocity(contact.LocalOffset, robot));
        }
        active = null;
    }

    /// <summary>観測補正後にボレー遷移・ドリブル連続数・最高速度を評価する。</summary>
    /// <param name="observation">適用した観測。</param>
    /// <param name="previous">前の過去球状態。</param>
    /// <param name="motion">今回の補正・予測状態。</param>
    /// <param name="reset">ボレーによる地上運動の再初期化が発生したか。</param>
    /// <returns>観測直後に保持する過去球状態。</returns>
    internal BallGroundEstimate CompleteObservation(BallObservation observation, BallGroundEstimate previous,
        ErForceBallGroundMotion motion, out bool reset)
    {
        var robot = observation.NearestRobot ?? BallRobotPose.NoNearestRobot;
        var estimate = motion.Estimate;
        var speed = estimate.Velocity.Length();
        var intersects = ErForceBallGeometry.RobotCrossing(estimate.Position,
            estimate.Position + estimate.Velocity * (50 * 0.001f), robot,
            ErForceBallGeometry.RobotRadius, 1.05f).HasValue;
        var leavingFast = speed - robot.Velocity.Length() > 2f || lastFreeSpeed - robot.Velocity.Length() > 2f;
        reset = previousIntersection && !intersects && leavingFast;
        if (reset)
        {
            ResetMotion(motion, observation.SourceNs, observation.Position);
            motion.Observe(observation.SourceNs, observation.Position);
            motion.Query(checked(observation.SourceNs + 1));
            estimate = motion.Estimate;
        }
        if (!intersects) lastFreeSpeed = speed;
        previousIntersection = intersects;
        RecordDribblerObservation(observation.Position, robot);
        RecordPeak(previous, estimate, robot);
        return estimate;
    }

    /// <summary>ドリブラー近接と機体の継続性から旋回の準備状態を更新する。</summary>
    private void RecordDribblerObservation(BallVector observed, BallRobotPose robot)
    {
        var direction = (robot.Dribbler - robot.Position).Unit();
        var delta = observed - robot.Dribbler;
        var front = MathF.Abs(delta.Dot(direction));
        var side = MathF.Abs(delta.Dot(direction.Perpendicular()));
        var sameRobot = rotationHint is not { } hint || hint.Robot == robot.Identity;
        dribblerObservations = front < (float)(ErForceBallGeometry.BallRadius + 0.03) &&
            side < (float)(0.07f + 0.02) && sameRobot ? dribblerObservations + 1 : 0;
        rotationHint = Attach(observed, robot, GroundContactKind.Rotation);
    }

    /// <summary>大加速の区切りと機体近接を用いて最高速度を集計する。</summary>
    private void RecordPeak(BallGroundEstimate previous, BallGroundEstimate now, BallRobotPose robot)
    {
        var speed = now.Velocity.Length();
        decelerationFrames = speed - previous.Velocity.Length() > 0.2f ? 0 : decelerationFrames + 1;
        if (decelerationFrames <= 3)
        {
            nearRobotDuringPeak |= (robot.PastPosition - now.Position).Length() < 0.1f ||
                (robot.PastPosition - previous.Position).Length() < 0.1f;
            peakSpeed = MathF.Max(peakSpeed, speed);
        }
        if (decelerationFrames == 3)
        {
            if (nearRobotDuringPeak) maximumSpeed = peakSpeed;
            nearRobotDuringPeak = false;
            peakSpeed = 0;
        }
        if (speed > maximumSpeed) maximumSpeed += 0.5f * (speed - maximumSpeed);
    }

    /// <summary>空更新後に確定接触の追従、交差、旋回、近接の順で状態を更新する。</summary>
    /// <param name="previous">空更新直前の地上状態。</param>
    /// <param name="now">空更新直後の地上予測。</param>
    /// <param name="robots">世界照会で取得した機体列。</param>
    /// <param name="camera">主カメラ校正。</param>
    internal void AdvanceEmpty(BallGroundEstimate previous, BallGroundEstimate now,
        IReadOnlyList<BallRobotPose> robots, BallCamera camera)
    {
        if (active is { Kind: not GroundContactKind.Nearby } existing)
        {
            if (FindRobot(existing.Robot, robots) is { } attached)
                active = ExtendAttachment(existing, attached.AtPast());
            return;
        }

        BallRobotPose? lastNearby = null;
        foreach (var sample in robots)
        {
            var robot = sample.AtPast();
            if (ErForceBallGeometry.InsideRobot(now.Position, robot))
            {
                var boundary = ErForceBallGeometry.RobotCrossing(previous.Position, now.Position, robot)
                    ?? ErForceBallGeometry.RobotCrossing(robot.Position,
                        robot.Position + (now.Position - robot.Position).Unit(), robot);
                if (boundary is not { } point)
                    throw new NotSupportedException("比較対象の機体中心から外周への射影が定まりません。");
                active = Attach(point, robot, GroundContactKind.Intersection);
                return;
            }
            var delta = now.Position - robot.Position;
            var distance = delta.Length();
            var inFront = delta.Dot(robot.Dribbler - robot.Position) > 0;
            if (inFront && distance < ErForceBallGeometry.RobotRadius + ErForceBallGeometry.BallRadius &&
                (active is not { } old || distance < old.LocalOffset.Length()))
                lastNearby = robot;
        }
        if (rotationHint is { } rotation && dribblerObservations > 15 &&
            FindRobot(rotation.Robot, robots) is { } turning)
        {
            var past = turning.AtPast();
            if (!ErForceBallGeometry.VisibleUnderRobot(WorldPosition(rotation.LocalOffset, past), past, camera, 1f))
            {
                active = rotation;
                return;
            }
        }
        if (lastNearby is { } nearby && previous.Velocity.Length() < 0.1f)
            active = Attach(now.Position, nearby, GroundContactKind.Nearby);
    }

    /// <summary>接触先の過去姿勢へ球を再配置し、主カメラからの不可視性を評価する。</summary>
    /// <param name="pastBall">過去球位置（m）。</param>
    /// <param name="robots">世界照会時の機体列。</param>
    /// <param name="camera">主カメラ校正。</param>
    /// <returns>機体によって球が隠れ得る場合は真。</returns>
    internal bool FeasiblyInvisible(BallVector pastBall, IReadOnlyList<BallRobotPose> robots, BallCamera camera)
    {
        var position = active is { } contact && FindRobot(contact.Robot, robots) is { } robot
            ? WorldPosition(contact.LocalOffset, robot.AtPast()) : pastBall;
        return ErForceBallGeometry.FeasiblyInvisible(position, robots, camera);
    }

    /// <summary>世界出力の接触位置と速度を選び、地上運動の補正基点を保持する。</summary>
    /// <param name="ground">地上モデルの照会値。</param>
    /// <param name="past">過去球状態。</param>
    /// <param name="sinceObservationNs">最後の実観測からの経過時間（ns）。</param>
    /// <param name="robots">世界照会時の機体列。</param>
    /// <param name="camera">主カメラ校正。</param>
    /// <returns>接触条件に応じた報告位置と速度。</returns>
    internal BallGroundEstimate CorrectWorld(BallGroundEstimate ground, BallGroundEstimate past,
        long sinceObservationNs, IReadOnlyList<BallRobotPose> robots, BallCamera camera)
    {
        var replaceVelocity = sinceObservationNs / 1_000_000 > 150 ||
            active is { Kind: GroundContactKind.Rotation } || lastFreeSpeed < 2f;
        if (active is { } contact)
        {
            if (FindRobot(contact.Robot, robots) is not { } robot) return ground;
            var target = ResolveAttachment(contact, robot, robots, camera);
            return new(target.Position, replaceVelocity ? target.Velocity : ground.Velocity);
        }

        foreach (var robot in robots)
        {
            var start = ErForceBallGeometry.ContactTestOrigin(past.Position, robot);
            if (ErForceBallGeometry.RobotCrossing(start, ground.Position, robot) is not { } hit) continue;
            var velocity = replaceVelocity ? AttachmentVelocity(LocalPosition(hit, robot), robot) : ground.Velocity;
            return new(hit, velocity);
        }
        return ground;
    }

    /// <summary>保存した押出し・停止位置と機体姿勢から不可視の報告値を決める。</summary>
    private static BallGroundEstimate ResolveAttachment(GroundContactMemory contact, BallRobotPose robot,
        IReadOnlyList<BallRobotPose> robots, BallCamera camera)
    {
        var pushed = contact.PushedPosition;
        var occludedByOthers = robots.Any(other => other.Identity != robot.Identity &&
            !ErForceBallGeometry.VisibleUnderRobot(pushed, other, camera, 1f));
        var movesWithRobot = ErForceBallGeometry.VisibleUnderRobot(pushed, robot, camera) || occludedByOthers ||
            ErForceBallGeometry.InsideRobot(pushed, robot) || contact.Kind == GroundContactKind.Rotation;
        if (!movesWithRobot) return new(pushed, default);
        if (contact.DribblerWasActive && robot.DribblerActive != true)
            return new(contact.StoppedPosition, default);
        return new(WorldPosition(contact.LocalOffset, robot), AttachmentVelocity(contact.LocalOffset, robot));
    }

    /// <summary>過去の機体に押された位置と活動中のドリブラー停止位置を更新する。</summary>
    private static GroundContactMemory ExtendAttachment(GroundContactMemory contact, BallRobotPose pastRobot)
    {
        var current = WorldPosition(contact.LocalOffset, pastRobot);
        var moved = ErForceBallGeometry.InsideRobot(contact.PushedPosition, pastRobot);
        var dribbler = pastRobot.DribblerActive == true;
        return contact with
        {
            DribblerWasActive = contact.DribblerWasActive || dribbler,
            PushedPosition = moved ? current : contact.PushedPosition,
            StoppedPosition = moved || dribbler ? current : contact.StoppedPosition
        };
    }

    /// <summary>球の接触点を機体相対座標で保存する。</summary>
    private static GroundContactMemory Attach(BallVector point, BallRobotPose robot, GroundContactKind kind) =>
        new(robot.Identity, kind, LocalPosition(point, robot), point, point, false);

    /// <summary>チーム別識別子で機体を取得し、番兵は選択しない。</summary>
    private static BallRobotPose? FindRobot(BallRobotIdentity? id, IReadOnlyList<BallRobotPose> robots)
    {
        if (id is null) return null;
        foreach (var robot in robots)
            if (robot.Identity == id) return robot;
        return null;
    }

    /// <summary>球位置を機体前方向と横方向の局所座標へ射影する。</summary>
    private static BallVector LocalPosition(BallVector point, BallRobotPose robot)
    {
        var heading = (robot.Dribbler - robot.Position).Unit();
        var offset = point - robot.Position;
        return new(offset.Dot(heading), offset.Dot(heading.Perpendicular()));
    }

    /// <summary>機体局所位置を世界平面の位置へ戻す。</summary>
    private static BallVector WorldPosition(BallVector local, BallRobotPose robot)
    {
        var heading = (robot.Dribbler - robot.Position).Unit();
        return robot.Position + (heading * local.X + heading.Perpendicular() * local.Y);
    }

    /// <summary>機体並進速度と回転による接線速度から接触点の速度を求める。</summary>
    private static BallVector AttachmentVelocity(BallVector local, BallRobotPose robot)
    {
        var displacement = WorldPosition(local, robot) - robot.Position;
        var tangentialSpeed = robot.AngularVelocity * displacement.Length();
        return robot.Velocity - displacement.Unit().Perpendicular() * tangentialSpeed;
    }
}
