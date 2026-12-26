using Tracker.Core.Balls;

namespace Tracker.Tests.Contracts;

/// <summary>固定ER-Forceとの地上接触の観測・空フレーム・選択契約を確認する。</summary>
public sealed class ErForceGroundBallContactTests
{
    private const long Ms = 1_000_000;
    private static readonly BallRobotPose[] NoRobots = [];

    /// <summary>空観測による接触生成、ドリブラー開始・停止、機体欠落と再捕捉を確認する。</summary>
    [Fact]
    public void ContactTracksPushingDribblerAndReacquisition()
    {
        var candidate = Candidate(1000, .2f);
        var robot = Robot(0, 0);
        for (var i = 0; i < 5; i++) Observe(candidate, 1000 + i * 10, .2f, robot);
        candidate.QueryWorld(1041 * Ms, 1040 * Ms, [robot]);
        robot = Robot(.13f, .13f, velocity: .1f);
        var output = candidate.QueryWorld(1051 * Ms, 1040 * Ms, [robot]);
        Assert.Null(candidate.Contact.Active);
        Near(.21f, output.Position.X);
        Near(.1f, output.Velocity.X);
        candidate.QueryWorld(1061 * Ms, 1060 * Ms, [robot]);
        Assert.Equal(GroundContactKind.Intersection, candidate.Contact.Active?.Kind);

        robot = Robot(.28f, .24f, velocity: .3f, dribbler: true);
        output = candidate.QueryWorld(1071 * Ms, 1070 * Ms, [robot]);
        Near(.36f, output.Position.X);
        Near(.3f, output.Velocity.X);
        Assert.True(candidate.Contact.Active?.DribblerWasActive);
        robot = Robot(.34f, .31f, velocity: .3f, angular: 2f);
        output = candidate.QueryWorld(1081 * Ms, 1080 * Ms, [robot]);
        Near(.39f, output.Position.X);
        Assert.Equal(default, output.Velocity);
        output = candidate.QueryWorld(1091 * Ms, 1080 * Ms, NoRobots);
        Near(.2f, output.Position.X);

        Observe(candidate, 1100, .49f, Robot(.4f, .38f, velocity: .3f, angular: 2f));
        output = candidate.QueryWorld(1101 * Ms, 1100 * Ms, [Robot(.4f, .38f, velocity: .3f, angular: 2f)]);
        Assert.Null(candidate.Contact.Active);
        Near(.490299851f, output.Position.X);
        Near(.299708843f, output.Velocity.X);
        Near(.159844726f, output.Velocity.Y);
    }

    /// <summary>16回の近接観測から旋回へ遷移し、機体の回転とチーム変更を区別する。</summary>
    [Fact]
    public void RotationUsesObservationCountAndTeamIdentity()
    {
        var candidate = Candidate(2000, .1f);
        var robot = Robot(0, 0);
        for (var i = 0; i < 15; i++) Observe(candidate, 2000 + i * 10, .1f, robot);
        candidate.QueryWorld(2146 * Ms, 2145 * Ms, [robot]);
        Assert.NotEqual(GroundContactKind.Rotation, candidate.Contact.Active?.Kind);
        Observe(candidate, 2150, .1f, robot);
        Assert.Equal(16, candidate.Contact.DribblerObservations);
        candidate.QueryWorld(2161 * Ms, 2160 * Ms, [robot]);
        Assert.Equal(GroundContactKind.Rotation, candidate.Contact.Active?.Kind);
        var turned = robot with
        {
            Dribbler = new(0, .08f), PastDribbler = new(0, .08f),
            Velocity = new(.2f, .1f), AngularVelocity = 2, DribblerActive = true
        };
        var estimate = candidate.QueryWorld(2171 * Ms, 2170 * Ms, [turned]);
        Near(0, estimate.Position.X);
        Near(.1f, estimate.Position.Y);
        Near(0, estimate.Velocity.X);
        Near(.1f, estimate.Velocity.Y);
        var other = turned with { Identity = new(Tracker.Core.TrackerTeam.Blue, 8), DribblerActive = false };
        Observe(candidate, 2190, 0, other, .1f);
        Assert.Equal(0, candidate.Contact.DribblerObservations);
        Assert.Equal(other.Identity, candidate.Contact.RotationHint?.Robot);
    }

    /// <summary>近接状態が残る再捕捉では、空更新5回で補正履歴を維持し、6回で運動を再初期化する。</summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void NearbyReacquisitionDistinguishesShortAndLongAbsence(int emptyCount, bool reset)
    {
        var candidate = Candidate(3000, .1f, camera: 1);
        var robot = Robot(0, 0);
        Observe(candidate, 3000, .1f, robot);
        Observe(candidate, 3010, .1f, robot);
        candidate.QueryWorld(3021 * Ms, 3020 * Ms, [robot]);
        Assert.Equal(GroundContactKind.Nearby, candidate.Contact.Active?.Kind);
        Observe(candidate, 3030, .101f, robot);
        Assert.Null(candidate.Contact.Active);
        Near(.0354451686f, candidate.Contact.LastFreeSpeed);
        for (var i = 0; i < emptyCount; i++)
            candidate.QueryWorld((3041 + i * 10) * Ms, (3040 + i * 10) * Ms, [robot]);
        Assert.Equal(emptyCount, candidate.EmptyUpdates);
        Observe(candidate, 3040 + emptyCount * 10, .11f, robot);
        Assert.Null(candidate.Contact.Active);
        if (reset)
        {
            Near(0, candidate.Contact.LastFreeSpeed);
            Near(.11f, candidate.PastBall.Position.X);
        }
        else
        {
            Assert.True(candidate.Contact.LastFreeSpeed > .001f);
        }
    }

    /// <summary>高速ボレーの交差消失による補正リセットと最高速度の持続を確認する。</summary>
    [Fact]
    public void VolleyReleaseResetsMotionAndPreservesPeakHistory()
    {
        var candidate = Candidate(4000, -.5f);
        var robot = Robot(.2f, .2f);
        for (var i = 0; i < 10; i++) Observe(candidate, 4000 + i * 10, -.5f + i * .05f, robot);
        Assert.True(candidate.Contact.PreviousIntersection);
        Assert.True(candidate.Contact.MaximumSpeed > 4.9f);
        Observe(candidate, 4100, 0, Robot(4, 4), .03f);
        Assert.False(candidate.Contact.PreviousIntersection);
        Assert.Equal(default, candidate.PastBall.Velocity);
        Assert.True(candidate.Contact.MaximumSpeed > 4.9f);
    }

    /// <summary>高速球が機体に交差した位置を補正し、整数151msから機体速度を反映する。</summary>
    [Fact]
    public void ContactOutputChangesVelocityOnlyAfterInteger150Milliseconds()
    {
        var candidate = Candidate(6000, -.5f);
        var far = Robot(4, 4);
        for (var i = 0; i < 10; i++) Observe(candidate, 6000 + i * 10, -.5f + i * .05f, far);
        var robot = Robot(.4f, .4f, velocity: .1f, angular: 2);
        var at150 = candidate.QueryWorld(6240 * Ms, 6090 * Ms, [robot]);
        var almost151 = candidate.QueryWorld(6241 * Ms - 1, 6090 * Ms, [robot]);
        var at151 = candidate.QueryWorld(6241 * Ms, 6090 * Ms, [robot]);
        Near(.31f, at150.Position.X);
        Assert.True(at150.Velocity.X > 4.9f);
        Assert.True(almost151.Velocity.X > 4.9f);
        Near(.1f, at151.Velocity.X);
        Near(-.18f, at151.Velocity.Y);
        Near(.31f, at151.Position.X);
    }

    /// <summary>接触報告位置から厳密450mm未満の観測だけを受理することを確認する。</summary>
    [Theory]
    [InlineData(1.229f, 0)]
    [InlineData(1.230f, -1)]
    [InlineData(1.231f, -1)]
    public void GroundAssociationUsesReportedPositionDuringContact(float x, int choice)
    {
        var candidate = Candidate(7000, .2f);
        var robot = Robot(0, 0);
        for (var i = 0; i < 3; i++) Observe(candidate, 7000 + i * 10, .2f, robot);
        candidate.QueryWorld(7031 * Ms, 7030 * Ms, [Robot(.13f, .13f)]);
        candidate.QueryWorld(7041 * Ms, 7040 * Ms, [Robot(.7f, .68f, velocity: .5f, dribbler: true)]);
        Assert.NotNull(candidate.Contact.Active);
        Near(.78f, candidate.LastReported.X);
        Near(.2f, candidate.Estimate.Position.X);
        Assert.Equal(choice, candidate.ChooseGroundObservation([new(7050 * Ms, null, 0, 0, 0, new(x, 0), null)]));
    }

    /// <summary>報告位置で他カメラへ継承し、接触状態の独立性と候補の失効を確認する。</summary>
    [Fact]
    public void ContactAssociationClonesStateAndRetiresOriginalCandidate()
    {
        var session = Session();
        for (var i = 0; i < 5; i++) Tick(session, 0, 1000 + i * 10, .2f, Robot(0, 0));
        Tick(session, 0, 1050, null, Robot(.13f, .13f));
        var moving = Robot(.7f, .68f, velocity: .5f, dribbler: true);
        var moved = Tick(session, 0, 1060, null, moving);
        Near(.78f, moved.Primary!.Value.Position.X);
        var clone = Tick(session, 1, 1070, .8f, moving);
        var source = clone.Candidates.Single(c => c.CameraId == 0);
        var inherited = clone.Candidates.Single(c => c.CameraId == 1);
        Assert.Equal(source.LineageId, inherited.LineageId);
        Assert.Equal(source.Contact, inherited.Contact);
        Assert.Equal(1, inherited.ObservationCount);
        var next = Tick(session, 1, 1080, .82f, moving);
        Assert.NotNull(next.Candidates.Single(c => c.CameraId == 0).Contact.Active);
        Assert.Null(next.Candidates.Single(c => c.CameraId == 1).Contact.Active);
        Tick(session, 1, 1090, .84f, moving);
        var expired = Tick(session, 1, 1150, .86f, moving);
        Assert.Equal(2, expired.PrimaryId);
        Assert.Equal(1, expired.DesiredRobotCamera);
        Assert.Single(expired.Candidates);
    }

    /// <summary>不可視接触の成熟単一候補が厳密10秒の寿命を持つことを確認する。</summary>
    [Fact]
    public void SingleInvisibleContactLivesUntilStrictTenSecondBoundary()
    {
        var session = Session();
        for (var i = 0; i < 5; i++) Tick(session, 0, 2000 + i * 10, .2f, Robot(0, 0));
        var robot = Robot(.13f, .13f);
        var attached = Tick(session, 0, 2050, null, robot);
        var candidate = Assert.Single(attached.Candidates);
        Assert.True(candidate.FeasiblyInvisible);
        Assert.NotNull(candidate.Contact.Active);
        var expiry = candidate.LastNs + 10_000 * Ms;
        var exact = session.Advance(expiry, _ => [robot], _ => [robot]);
        Assert.NotNull(exact.Primary);
        var expired = session.Advance(expiry + 1, _ => [robot], _ => [robot]);
        Assert.Empty(expired.Candidates);
    }

    /// <summary>速度ピークを集計し、その後の減速で確定した最高速度が維持されることを確認する。</summary>
    [Fact]
    public void MaximumSpeedRemainsAfterPeakAndDeceleration()
    {
        var candidate = Candidate(5000, 0);
        var robot = new BallRobotPose(new(Tracker.Core.TrackerTeam.Yellow, 6), new(0, .08f), new(.08f, .08f),
            new(0, .08f), new(.08f, .08f));
        var position = 0d;
        for (var i = 0; i < 20; i++)
        {
            position += i < 6 ? i * .01 : .03;
            Observe(candidate, 5000 + 10 * i, (float)position, robot);
            candidate.QueryWorld((5001 + 10 * i) * Ms, (5000 + 10 * i) * Ms, [robot]);
        }
        Near(3.20488024f, candidate.Contact.MaximumSpeed);
        Near(2.98236823f, candidate.Contact.LastFreeSpeed);
        Assert.True(candidate.Contact.DecelerationFrames >= 3);
    }

    /// <summary>固定元の実数値の範囲で比較する。</summary>
    private static void Near(float expected, float actual) => Assert.InRange(actual, expected - .00001f, expected + .00001f);

    /// <summary>内部座標の前方を向いた機体の現在・過去姿勢を作る。</summary>
    private static BallRobotPose Robot(float x, float pastX, float velocity = 0, float angular = 0, bool dribbler = false) =>
        new(new(Tracker.Core.TrackerTeam.Yellow, 8), new(x, 0), new(x + .08f, 0),
            new(pastX, 0), new(pastX + .08f, 0), new(velocity, 0), angular, DribblerActive: dribbler);

    /// <summary>単眼 candidate に初期状態を与える。</summary>
    private static ErForceBallGroundCandidate Candidate(long timeMs, float x, int camera = 0)
    {
        var cameras = new BallCameraRegistry();
        cameras.Update(Geometry());
        return new(1, new(timeMs * Ms, null, 0, camera, 0, new(x, 0), null), cameras, new(.33f));
    }

    /// <summary>観測を受理して、指定時刻の直後まで適用する。</summary>
    private static void Observe(ErForceBallGroundCandidate candidate, long timeMs, float x, BallRobotPose robot, float y = 0)
    {
        candidate.Enqueue(new(timeMs * Ms, null, 0, candidate.PrimaryCamera, 0, new(x, y), robot));
        candidate.Apply((timeMs + 1) * Ms);
    }

    /// <summary>両カメラの校正値を作る。</summary>
    private static SSL_GeometryData Geometry()
    {
        var geometry = new SSL_GeometryData();
        geometry.Calib.Add(new SSL_GeometryCameraCalibration{CameraId=0,DerivedCameraWorldTx=0,DerivedCameraWorldTy=2000,DerivedCameraWorldTz=2000});
        geometry.Calib.Add(new SSL_GeometryCameraCalibration{CameraId=1,DerivedCameraWorldTx=0,DerivedCameraWorldTy=-2000,DerivedCameraWorldTz=2000});
        return geometry;
    }

    /// <summary>同じ校正で独立した地上比較セッションを作る。</summary>
    private static ErForceGroundBallSession Session()
    {
        var session = new ErForceGroundBallSession(.33f);
        session.UpdateGeometry(Geometry());
        return session;
    }

    /// <summary>観測または空フレームの受信から次周期の結果までを実セッションで取得する。</summary>
    private static GroundBallWorldSnapshot Tick(ErForceGroundBallSession session, uint camera, long timeMs, float? x, BallRobotPose robot)
    {
        var frame = new SSL_DetectionFrame{CameraId=camera,FrameNumber=(uint)timeMs,TCapture=timeMs/1000d,TSent=timeMs/1000d};
        if (x is { } pos) frame.Balls.Add(new SSL_DetectionBall{X=0,Y=-pos*1000f,Confidence=1});
        session.Enqueue(new SSL_WrapperPacket{Detection=frame},timeMs*Ms,0);
        return session.Advance((timeMs+1)*Ms,_=>[robot],_=>[robot]);
    }
}
