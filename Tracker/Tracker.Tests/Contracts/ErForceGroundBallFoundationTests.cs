using Tracker.Core.Balls;

namespace Tracker.Tests.Contracts;

/// <summary>地上球比較の運動・候補・カメラ・照会境界の契約を確認する。</summary>
public sealed class ErForceGroundBallFoundationTests
{
    private const long Millisecond = 1_000_000;
    private static long Ns(long ms) => ms * Millisecond;
    private static readonly BallRobotPose[] NoRobots = [];

    /// <summary>固定元の補正・予測数値と複製の独立性を確認する。</summary>
    [Fact]
    public void GroundMotionMatchesFixedReferenceForObservationCorrectionAndQuery()
    {
        var motion = new ErForceBallGroundMotion(Ns(1000), new BallVector(0, 0), new BallMotionModel(0.33f));
        motion.Observe(Ns(1000), new BallVector(0, 0));
        motion.Query(Ns(1000) + 1);
        motion.Observe(Ns(1010), new BallVector(0.02f, -0.01f));
        motion.Query(Ns(1010) + 1);
        motion.Observe(Ns(1020), new BallVector(0.041f, -0.021f));
        motion.Query(Ns(1020) + 1);
        var corrected = motion.State;
        Assert.InRange(corrected.X.Position, 0.03995155051, 0.03995155052);
        Assert.InRange(corrected.Y.Velocity, -1.00446191138, -1.00446191137);
        motion.Query(Ns(1520));
        Assert.InRange(motion.State.X.QueryPosition, 0.98368413299, 0.98368413305);
        Assert.InRange(motion.State.Y.QueryVelocity, -0.92923630904, -0.92923630898);
        Assert.Equal(corrected.X.Position, motion.State.X.Position);
        Assert.Equal(Ns(1020), motion.LastObservationNs);
        var clone = motion.Duplicate();
        clone.SetObservationDeviation(0.02f);
        clone.Observe(Ns(1030), new BallVector(0.061f, -0.031f));
        Assert.Equal(Ns(1020), motion.LastObservationNs);
        Assert.Equal(Ns(1030), clone.LastObservationNs);
    }

    /// <summary>地上関連付けが厳密な450 mm未満の境界を使用することを確認する。</summary>
    [Theory]
    [InlineData(449, 1)]
    [InlineData(450, 2)]
    [InlineData(451, 2)]
    public void GroundAssociationUsesStrict450MillimetreBoundary(float displacementMm, int expectedCandidates)
    {
        var session = Session();
        Send(session, 0, 1000, 0);
        Advance(session, 1001);
        Send(session, 0, 1010, displacementMm);
        var snapshot = Advance(session, 1011);
        Assert.Equal(expectedCandidates, snapshot.Candidates.Count);
        if (expectedCandidates == 1) Assert.Equal(2, Assert.Single(snapshot.Candidates).ObservationCount);
    }

    /// <summary>完全な校正だけが適用され、受信観測を後から変更しても状態が変わらないことを確認する。</summary>
    [Fact]
    public void CameraRegistrationUsesCompleteUpdatesAndObservationInputOwnsRawValues()
    {
        var session = new ErForceGroundBallSession(0.33f);
        Send(session, 0, 1000, 0);
        Assert.Empty(Advance(session, 1001).Candidates);
        var incomplete = new SSL_GeometryCameraCalibration { CameraId = 0, DerivedCameraWorldTx = 4000 };
        session.UpdateGeometry(Geometry(incomplete));
        Send(session, 0, 1010, 0);
        Assert.Empty(Advance(session, 1011).Candidates);
        session.UpdateGeometry(Geometry(Camera(0, 2000)));
        var packet = Detect(0, 1020, 10);
        session.Enqueue(packet, Ns(1020), 0);
        packet.Detection.Balls[0].Y = -9000;
        session.UpdateGeometry(Geometry(incomplete));
        var candidate = Assert.Single(Advance(session, 1021).Candidates);
        Assert.Equal(new BallVector(0.01f, 0), candidate.Estimate.Position);
        session.Reset();
        Send(session, 0, 1030, 0);
        Assert.Empty(Advance(session, 1031).Candidates);
    }

    /// <summary>観測領域外の生検出も密集条件に数えることを確認する。</summary>
    [Fact]
    public void RawDetectionNeighbourCountIncludesObservationsOutsideTheRegion()
    {
        var packet = new BallPacket(0, 1, Ns(1000), Ns(1000), 0,
            [new BallDetection(0, 0, 1), new BallDetection(1, 0, 1), new BallDetection(2, 0, 1), new BallDetection(3, 0, 1)]);
        Assert.Empty(BallInput.Observations(packet, NoRobots, raw => raw.RawXmm == 0));
        var boundary = packet with { Detections = [new(0, 0, 1), new(0, 0, 1), new(0, 0, 1), new(500, 0, 1)] };
        Assert.Equal(3, BallInput.Observations(boundary, NoRobots, raw => raw.RawXmm == 0).Length);
    }

    /// <summary>カメラ継承で初回候補識別子と生成時刻を維持し、観測数は新規にすることを確認する。</summary>
    [Fact]
    public void CameraCloneStartsAtOneObservationAndSharesInitialCandidateIdentity()
    {
        var session = Session();
        GroundBallWorldSnapshot snapshot = null!;
        for (var i = 0; i < 5; i++)
        {
            Send(session, 0, 1000 + 10 * i, 20 * i);
            snapshot = Advance(session, 1005 + 10 * i);
        }
        Assert.Equal(1, snapshot.PrimaryId);
        Send(session, 1, 1050, 100);
        snapshot = Advance(session, 1055);
        var first = snapshot.Candidates.Single(c => c.CameraId == 0);
        var clone = snapshot.Candidates.Single(c => c.CameraId == 1);
        Assert.Equal(first.LineageId, clone.LineageId);
        Assert.Equal(first.InitialNs, clone.InitialNs);
        Assert.Equal(1, clone.ObservationCount);
        Assert.Equal(1, clone.PendingCount);
        Assert.Equal(1, snapshot.PrimaryId);
        for (var i = 1; i <= 9; i++)
        {
            Send(session, 1, 1050 + 10 * i, 100 + 20 * i);
            snapshot = Advance(session, 1055 + 10 * i);
        }
        Assert.Equal(2, snapshot.PrimaryId);
        Assert.Equal(1, snapshot.DesiredRobotCamera);
    }

    /// <summary>未適用の候補は受信順の位置に残り、観測を適用した周期から距離順に参加する。</summary>
    [Fact]
    public void NewCandidatesKeepSlotsUntilTheirFirstObservationIsApplied()
    {
        var session = Session();
        GroundBallWorldSnapshot Observe(uint camera, long ms, params int[] positions)
        {
            var packet = Detect(camera, ms);
            foreach (int x in positions)
                packet.Detection.Balls.Add(new SSL_DetectionBall { X = 0, Y = -x, Confidence = 1 });
            session.Enqueue(packet, Ns(ms), 0);
            return Advance(session, ms + 1);
        }
        Observe(0, 1000, 0);     // 候補1。カメラ0まで2 m
        Observe(1, 1010, -1300); // 候補2。カメラ1まで0 m
        var mixed = Observe(1, 1020, 4000, 5000, 0, -1300);
        // 新規3・4の後ろに、候補1から位置を継承した5（カメラ1まで1.3 m）が生じる。
        Assert.Equal(new[] { 2, 5, 3, 4, 1 }, mixed.Candidates.Select(c => c.Id));
        Assert.All(mixed.Candidates.Where(c => c.Id is 3 or 4),
            c => { Assert.Equal(0, c.LastAppliedNs); Assert.Equal(1, c.PendingCount); });
        var applied = Observe(1, 1030, 4000, 5000, 0, -1300);
        Assert.Equal(new[] { 2, 5, 1, 3, 4 }, applied.Candidates.Select(c => c.Id));
        Assert.All(applied.Candidates.TakeLast(2), c => Assert.Equal(Ns(1020), c.LastAppliedNs));
    }

    /// <summary>同じ観測を受理した同一カメラの二つの既存候補が更新されることを確認する。</summary>
    [Fact]
    public void OneRawObservationCanUpdateTwoExistingCandidates()
    {
        var session = Session();
        var frame = Detect(0, 1000, -200);
        frame.Detection.Balls.Add(new SSL_DetectionBall { X = 0, Y = -200 });
        session.Enqueue(frame, Ns(1000), 0);
        Assert.Equal(2, Advance(session, 1001).Candidates.Count);
        Send(session, 0, 1010, 0);
        var both = Advance(session, 1011).Candidates;
        Assert.Equal(2, both.Count);
        Assert.All(both, candidate => Assert.Equal(2, candidate.ObservationCount));
    }

    /// <summary>自カメラの空更新だけが空回数を進め、3回目に偏差を戻すことを確認する。</summary>
    [Fact]
    public void ShadowEmptyClockUsesOnlyTheSelectedCameraAndResetsOnThirdAdvance()
    {
        var session = Session();
        var robot = new BallRobotPose(new BallRobotIdentity(Tracker.Core.TrackerTeam.Yellow, 1), new(0.15f, 0), new(0.23f, 0), new(0.15f, 0), new(0.23f, 0));
        BallRobotPose[] robots = [robot];
        GroundBallWorldSnapshot snapshot = null!;
        for (var i = 0; i < 5; i++)
        {
            Send(session, 0, 1000 + 10 * i, 0);
            snapshot = Advance(session, 1005 + 10 * i, robots);
        }
        Assert.Equal(0.02f, Assert.Single(snapshot.Candidates).ObservationDeviation);
        Send(session, 1, 1050);
        snapshot = Advance(session, 1055, robots);
        Assert.Equal(0, Assert.Single(snapshot.Candidates).EmptyUpdates);
        Assert.Same(snapshot, Advance(session, 1055, robots));
        for (var i = 1; i <= 3; i++)
        {
            Send(session, 0, 1050 + 10 * i);
            snapshot = Advance(session, 1055 + 10 * i, robots);
            var candidate = Assert.Single(snapshot.Candidates);
            Assert.Equal(i, candidate.EmptyUpdates);
            Assert.True(candidate.FeasiblyInvisible);
            Assert.Equal(i < 3 ? 0.02f : 0.003f, candidate.ObservationDeviation);
        }
        var last = Assert.Single(snapshot.Candidates).LastNs;
        var exact = session.Advance(last + Ns(10_000), _ => NoRobots, _ => robots);
        Assert.Single(exact.Candidates);
        Assert.Empty(session.Advance(last + Ns(10_000) + 1, _ => NoRobots, _ => robots).Candidates);
    }

    /// <summary>パケット順に機体状態を照会し、同一周期の再照会で観測を二度消費しないことを確認する。</summary>
    [Fact]
    public void CycleReadsRobotsBeforeBallAndDoesNotConsumeSameTickTwice()
    {
        var session = Session();
        var observed = new List<int>();
        Send(session, 0, 1000, 0);
        Send(session, 1, 1001);
        IReadOnlyList<BallRobotPose> Read(BallPacket packet)
        {
            observed.Add(packet.CameraId);
            return NoRobots;
        }
        var first = session.Advance(Ns(1005), Read, _ => NoRobots);
        Assert.Equal(new[] { 0, 1 }, observed);
        Send(session, 0, 1006, 1);
        Assert.Same(first, session.Advance(Ns(1005), Read, _ => NoRobots));
        Assert.Equal(new[] { 0, 1 }, observed);
        session.Advance(Ns(1010), Read, _ => NoRobots);
        Assert.Equal(new[] { 0, 1, 0 }, observed);
    }

    /// <summary>非有限距離が有限の最近傍を上書きせず、全非有限なら候補なしになることを確認する。</summary>
    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void NearestRobotIgnoresNonFiniteDistances(float invalid)
    {
        var packet = new BallPacket(0, 1, Ns(1000), Ns(1000), 0, [new(0, 0, 1)]);
        var bad = new BallRobotPose(new(Tracker.Core.TrackerTeam.Blue, 1), default, new(invalid, 0), default, default);
        var good = new BallRobotPose(new(Tracker.Core.TrackerTeam.Blue, 2), default, new(.2f, 0), default, default);
        var other = good with { Identity = new(Tracker.Core.TrackerTeam.Yellow, 3) };
        Assert.Equal(good, Assert.Single(BallInput.Observations(packet, [good, bad], null)).NearestRobot);
        Assert.Equal(good, Assert.Single(BallInput.Observations(packet, [bad, good], null)).NearestRobot);
        Assert.Equal(good, Assert.Single(BallInput.Observations(packet, [good, other], null)).NearestRobot);
        Assert.Null(Assert.Single(BallInput.Observations(packet, [bad], null)).NearestRobot);
    }

    /// <summary>固定元の前面と後方円弧の交点・区間内条件を確認する。</summary>
    [Theory]
    [InlineData(.2f, 0f, -.2f, 0f, 1f, true, .08f, 0f)]
    [InlineData(-.2f, 0f, .2f, 0f, 1f, true, -.09f, 0f)]
    [InlineData(.2f, .11f, -.2f, .11f, 1f, false, 0f, 0f)]
    [InlineData(-.2f, .09f, .2f, .09f, 1f, true, 0f, .09f)]
    [InlineData(0f, 0f, .04f, 0f, 1f, false, 0f, 0f)]
    [InlineData(.08f, 0f, -.2f, 0f, 1f, true, .08f, 0f)]
    [InlineData(-.09f, 0f, .2f, 0f, 1f, true, -.09f, 0f)]
    [InlineData(0f, 0f, 0f, 0f, 1f, false, 0f, 0f)]
    [InlineData(.080001f, .1f, .079999f, -.1f, 1f, false, 0f, 0f)]
    [InlineData(.081f, .1f, .079f, -.1f, 1f, true, .08f, -.000000371074464f)]
    [InlineData(.2f, .03f, .082f, .03f, 1f, false, 0f, 0f)]
    [InlineData(.2f, .03f, -.2f, .03f, 1f, true, .08f, .03f)]
    [InlineData(.2f, .041231056f, -.2f, .041231056f, 1f, true, .08f, .0412310548f)]
    [InlineData(-.2f, .041231056f, .2f, .041231056f, 1f, true, -.08f, .0412310548f)]
    [InlineData(.2f, 0f, -.2f, 0f, 1.05f, true, .0839999914f, 0f)]
    [InlineData(-.2f, 0f, .2f, 0f, .98f, true, -.0882000029f, 0f)]
    [InlineData(-.0001f, .09f, .0001f, .09f, 1f, false, 0f, 0f)]
    [InlineData(.08f, 0f, .08f, 0f, 1f, false, 0f, 0f)]
    public void GroundRobotBoundaryPreservesFixedSegmentResults(float x0, float y0, float x1, float y1,
        float scale, bool expected, float x, float y)
    {
        var robot = new BallRobotPose(null, default, new(.08f, 0), default, new(.08f, 0));
        var hit = ErForceBallGeometry.RobotCrossing(new(x0, y0), new(x1, y1), robot, scale: scale);
        Assert.Equal(expected, hit.HasValue);
        if (hit is not { } point) return;
        Assert.InRange(point.X, x - 1e-7f, x + 1e-7f);
        Assert.InRange(point.Y, y - 1e-7f, y + 1e-7f);
    }

    /// <summary>退化した姿勢と移動・回転した機体の境界交点を固定元と比較する。</summary>
    [Fact]
    public void DegenerateAndTranslatedRobotBoundariesRetainReferenceBehavior()
    {
        var degenerate = new BallRobotPose(null, default, default, default, default);
        Assert.Null(ErForceBallGeometry.RobotCrossing(new(.2f, 0), new(-.2f, 0), degenerate));
        var robot = new BallRobotPose(null, new(1.3f, -4.1f), new(1.31f, -4.02f), new(1.2f, -4.12f), new(1.21f, -4.04f));
        var hit = ErForceBallGeometry.RobotCrossing(new(1.3f, -3.8f), new(1.3f, -4.3f), robot, scale: 1.05f);
        Assert.NotNull(hit);
        Assert.Equal(1.3f, hit.Value.X);
        Assert.InRange(hit.Value.Y, -4.014688f, -4.014687f);
    }

    /// <summary>過去の球位置が機体内部の場合だけ接触試験の始点を移動・射影することを確認する。</summary>
    [Fact]
    public void ContactTestStartsAtCurrentPoseBoundaryOnlyWhenNecessary()
    {
        var robot = new BallRobotPose(null, default, new(.08f, 0), new(.2f, 0), new(.28f, 0));
        Assert.Equal(new BallVector(-.2f, 0), ErForceBallGeometry.ContactTestOrigin(new(-.2f, 0), robot));
        Assert.Equal(new BallVector(-.2f, 0), ErForceBallGeometry.ContactTestOrigin(default, robot));
        var stationary = robot with { PastPosition = default, PastDribbler = new(.08f, 0) };
        var projected = ErForceBallGeometry.ContactTestOrigin(new(.04f, 0), stationary);
        Assert.InRange(projected.X, .0839999f, .0840001f);
        Assert.Equal(0f, projected.Y);
    }

    private static ErForceGroundBallSession Session()
    {
        var session = new ErForceGroundBallSession(0.33f);
        session.UpdateGeometry(Geometry(Camera(0, 2000), Camera(1, -1300)));
        return session;
    }

    private static SSL_GeometryCameraCalibration Camera(uint id, float xMetresMm) => new()
    {
        CameraId = id, DerivedCameraWorldTx = 0, DerivedCameraWorldTy = -xMetresMm,
        DerivedCameraWorldTz = 2000, FocalLength = 900
    };

    private static SSL_GeometryData Geometry(params SSL_GeometryCameraCalibration[] cameras)
    {
        var geometry = new SSL_GeometryData();
        geometry.Calib.Add(cameras);
        return geometry;
    }

    private static SSL_WrapperPacket Detect(uint camera, long ms, float? xMm = null)
    {
        var frame = new SSL_DetectionFrame { CameraId = camera, FrameNumber = (uint)ms, TCapture = ms / 1000d, TSent = ms / 1000d };
        if (xMm is { } x) frame.Balls.Add(new SSL_DetectionBall { X = 0, Y = -x, Confidence = 1 });
        return new SSL_WrapperPacket { Detection = frame };
    }

    private static void Send(ErForceGroundBallSession session, uint camera, long ms, float? xMm = null) =>
        session.Enqueue(Detect(camera, ms, xMm), Ns(ms), 0);

    private static GroundBallWorldSnapshot Advance(ErForceGroundBallSession session, long ms,
        BallRobotPose[]? robots = null) => session.Advance(Ns(ms), _ => robots ?? NoRobots, _ => robots ?? NoRobots);
}
