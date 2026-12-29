using Tracker.Core;
using Tracker.Core.Balls;
using Tracker.Core.Robots;
using static Tracker.Tests.Contracts.TrackerContractTestData;

namespace Tracker.Tests.Contracts;

/// <summary>固定元の到着順の機体観測を比較専用入口で受理する契約を検証する。</summary>
public sealed class ErForceRobotObservationOrderTests
{
    private const long Start = 1_000_000_000;
    private const long Ms = 1_000_000;

    /// <summary>カメラ間の確定逆行、待機逆行、後続の正常観測を原関数から得た世界姿勢に照合する。</summary>
    [Fact]
    public void ReferenceArrivalOrderMatchesSignedCorrectionAndFollowingWorld()
    {
        var applied = new List<FilterTrace>();
        var tape = new CorrectedTape();
        var tracking = new RobotTrackingPipeline(RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false),
            applied.Add, tape, firstQueryNs: Start, keepHistory: false);
        Observe(10, 0, 100, 200, .2f);
        Query(10, 0);
        World(11, -.200000003f, .100000001f, 0, 0, 1.77079630f, 0, 1);
        Observe(20, 1, 102, 201, .21f);
        Query(20, 1);
        World(21, -.200244263f, .100488521f, -.019393895f, .038787644f, 1.77270758f, .091343619f, 1);
        Observe(40, 1, 104, 202, .22f);
        Query(40, 1);
        Observe(38, 0, 106, 203, .23f, WorldRobotObservationAcceptance.AcceptedReferenceReversal);
        Query(38, 0);
        World(50, -.204110920f, .108221859f, -.101393595f, .202787668f, 1.80692744f, .835904777f, 2);

        Observe(60, 1, 108, 204, .24f);
        Observe(58, 0, 109, 205, .25f, WorldRobotObservationAcceptance.AcceptedReferenceReversal);
        World(70, -.206168041f, .111353450f, -.101938874f, .183970124f, 1.82954311f, .954710126f, 3);
        Observe(80, 0, 110, 206, .26f);
        Query(80, 0);
        World(90, -.207192644f, .112305611f, -.082981043f, .132990062f, 1.84172738f, .823661625f, 4);

        var signed = applied.Where(a => a.Noise.Speed < 0).ToArray();
        Assert.Contains(signed, a => a.Update.Observation.SourceNs == Start + 38 * Ms);
        Assert.Contains(signed, a => a.Update.Observation.SourceNs == Start + 58 * Ms);
        Assert.All(tape.Estimates, AssertFiniteCovariance);

        // 復元時刻の生位置を指定カメラで受理する。
        void Observe(int relative, int camera, float x, float y, float phi,
            WorldRobotObservationAcceptance result = WorldRobotObservationAcceptance.Accepted)
        {
            Assert.Equal(result, tracking.ObserveForWorld(new RobotSample(Start + relative * Ms, camera,
                new Kinematics(x, y, 0, 0, phi, 0))));
        }

        // 既存の観測時照会。
        void Query(int relative, int camera) => tracking.QueryForWorld(Start + relative * Ms, camera, 0, false);

        // 原版の実Eigenで得た世界値を照合する。
        void World(int relative, float x, float y, float vx, float vy, float phi, float omega, int count)
        {
            var (candidate, reversed) = tracking.QueryForWorld(Start + relative * Ms, 0, 0, true);
            Assert.False(reversed);
            Assert.True(candidate.HasValue);
            var pose = candidate.Value;
            Assert.Equal(0, pose.CameraId);
            Assert.Equal(count, pose.ObservationCount);
            var referencePose = ErForceWorldRobotTracking.ConvertPose(new BallRobotIdentity(TrackerTeam.Blue, 11), pose);
            Close(x, referencePose.Position.X); Close(y, referencePose.Position.Y);
            Close(vx, referencePose.Velocity.X); Close(vy, referencePose.Velocity.Y);
            Close(phi, pose.Future.Angle + Math.PI / 2); Close(omega, referencePose.AngularVelocity);
        }
    }

    /// <summary>FIFO中間の未来観測は末尾が古い場合にも検出し、先頭から時刻条件を満たす順に適用する。</summary>
    [Fact]
    public void PendingMiddleFutureAndSignedDrainRetainFifo()
    {
        var applied = new List<FilterTrace>();
        var tape = new CorrectedTape();
        var start = new Kinematics(100, 200, 0, 0, .2, 0);
        var candidate = new ErForceCandidate(1, 0, Start, MotionEstimate.Start(start),
            RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false),
            applied.Add, tape, keepHistory: true, rememberPublishedPositions: false);
        candidate.Enqueue(new RobotSample(Start + 20 * Ms, 0, start), false);
        candidate.Enqueue(new RobotSample(Start + 40 * Ms, 1, start with { X = 109 }), false);
        candidate.Enqueue(new RobotSample(Start + 10 * Ms, 0, start with { X = 106 }), false);

        Assert.True(candidate.HasObservationAfter(Start + 30 * Ms));
        candidate.AdvanceTo(Start + 30 * Ms);
        Assert.Equal(Start + 20 * Ms, candidate.LastNs);
        Assert.True(candidate.View.HasFuture);
        Assert.Single(applied);
        var backwardsPose = candidate.QueryRobotPose(Start + 19 * Ms, false);
        Assert.Equal(Start + 20 * Ms, backwardsPose.LastNs);
        Assert.Equal(Start + 20 * Ms, candidate.LastNs);
        Assert.True(candidate.View.HasFuture);
        Assert.Single(applied);
        Assert.True(candidate.HasObservationAfter(Start + 30 * Ms));

        var pose = candidate.QueryRobotPose(Start + 50 * Ms, true);
        Assert.Equal(new[] { Start + 20 * Ms, Start + 40 * Ms, Start + 10 * Ms },
            applied.Select(a => a.Update.Observation.SourceNs));
        Assert.Equal(Start + 10 * Ms, pose.LastNs);
        Assert.False(candidate.HasObservationAfter(Start + 50 * Ms));
        Assert.False(candidate.View.HasFuture);
        Assert.True(applied[2].Noise.Speed < 0);
        Assert.True(double.IsFinite(pose.Future.X));
        Assert.True(double.IsFinite(pose.Future.Vx));
        Assert.All(tape.Estimates, AssertFiniteCovariance);
    }

    /// <summary>同一カメラの時刻検査を維持し、同一受理パケット内の重複検出のみ同時刻で許容する。</summary>
    [Fact]
    public void SameCameraRemainsMonotonicExceptSamePacketRepeat()
    {
        var track = new RobotTrackingPipeline(RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false),
            firstQueryNs: Start);
        var sample = new RobotSample(Start + 20 * Ms, 0, new Kinematics(100, 200, 0, 0, .2, 0));
        Assert.Equal(WorldRobotObservationAcceptance.Accepted, track.ObserveForWorld(sample));
        Assert.Equal(WorldRobotObservationAcceptance.RejectedCameraClock, track.ObserveForWorld(sample));
        Assert.Equal(WorldRobotObservationAcceptance.RejectedCameraClock,
            track.ObserveForWorld(sample with { SourceNs = sample.SourceNs - 1 }, samePacketRepeat: true));
        Assert.Equal(WorldRobotObservationAcceptance.Accepted, track.ObserveForWorld(sample, samePacketRepeat: true));
        Assert.Equal(2, track.QueryForWorld(Start + 30 * Ms, 0, 0, true).Pose!.Value.ObservationCount);
    }

    /// <summary>観測時の逆行照会は符号付き非永久予測を返し、確定状態と次の世界公開を変えない。</summary>
    [Fact]
    public void EarlierObservationQueryPredictsBackwardsWithoutChangingNextWorld()
    {
        var tape = new CorrectedTape();
        var track = new RobotTrackingPipeline(RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false),
            tape: tape, firstQueryNs: Start);
        var sample = new RobotSample(Start + 10 * Ms, 0, new Kinematics(100, 200, 0, 0, .2, 0));
        Assert.Equal(WorldRobotObservationAcceptance.Accepted, track.ObserveForWorld(sample));
        Assert.Equal(WorldRobotObservationAcceptance.Accepted, track.ObserveForWorld(sample with
        {
            SourceNs = Start + 20 * Ms,
            Value = sample.Value with { X = 110 }
        }));
        var committed = track.QueryForWorld(Start + 20 * Ms, 0, 0, false).Pose!.Value;
        Assert.True(committed.Future.Vx > 0);
        var control = track.CopyForReplay();
        var estimates = tape.Estimates.Count;

        var reversed = track.QueryForWorld(Start + 19 * Ms, 0, 0, false);
        Assert.False(reversed.Reversed);
        var pose = reversed.Pose!.Value;
        Close(committed.Future.X - committed.Future.Vx * .001, pose.Future.X);
        Assert.Equal(committed.Future.Vx, pose.Future.Vx);
        Assert.Equal(committed.Past, pose.Past);
        Assert.Equal(committed.LastNs, pose.LastNs);
        Assert.Equal(committed.ObservationCount, pose.ObservationCount);
        Assert.Equal(estimates, tape.Estimates.Count);
        Assert.All(tape.Estimates, AssertFiniteCovariance);
        Assert.Equal(control.QueryForWorld(Start + 30 * Ms, 0, 0, true),
            track.QueryForWorld(Start + 30 * Ms, 0, 0, true));
    }

    /// <summary>世界公開の逆行照会は引き続き分離し、確定状態と次の正常公開を維持する。</summary>
    [Fact]
    public void EarlierPublishedQueryRemainsIsolated()
    {
        var track = new RobotTrackingPipeline(RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false),
            firstQueryNs: Start);
        var sample = new RobotSample(Start + 20 * Ms, 0, new Kinematics(100, 200, 0, 0, .2, 0));
        Assert.Equal(WorldRobotObservationAcceptance.Accepted, track.ObserveForWorld(sample));
        Assert.NotNull(track.QueryForWorld(Start + 20 * Ms, 0, 0, false).Pose);
        var control = track.CopyForReplay();

        var reversed = track.QueryForWorld(Start + 19 * Ms, 0, 0, true);
        Assert.True(reversed.Reversed);
        Assert.Null(reversed.Pose);
        Assert.Equal(control.QueryForWorld(Start + 30 * Ms, 0, 0, true),
            track.QueryForWorld(Start + 30 * Ms, 0, 0, true));
    }

    /// <summary>他カメラの確定未来候補も観測時の希望カメラで選び、次の希望なし照会で先頭に残す。</summary>
    [Fact]
    public void EarlierObservationQueryRetainsPreferredCameraOrder()
    {
        var track = new RobotTrackingPipeline(RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false),
            firstQueryNs: Start);
        var a = new RobotSample(Start + 10 * Ms, 0, new Kinematics(100, 200, 0, 0, .2, 0));
        track.ObserveForWorld(a);
        Assert.Equal(0, track.QueryForWorld(a.SourceNs, 0, 0, false).Pose!.Value.CameraId);
        var b = a with { SourceNs = Start + 20 * Ms, Camera = 1, Value = a.Value with { X = 700 } };
        track.ObserveForWorld(b);
        Assert.Equal(1, track.QueryForWorld(b.SourceNs, 1, 0, false).Pose!.Value.CameraId);
        Assert.Equal(0, track.QueryForWorld(b.SourceNs, 0, 0, false).Pose!.Value.CameraId);

        var earlier = track.QueryForWorld(Start + 19 * Ms, 1, 0, false);
        Assert.False(earlier.Reversed);
        Assert.Equal(1, earlier.Pose!.Value.CameraId);
        Assert.Equal(b.SourceNs, earlier.Pose.Value.LastNs);
        Assert.Equal(1, track.QueryForWorld(Start + 30 * Ms, null, 0, true).Pose!.Value.CameraId);
    }

    /// <summary>比較世界で受理逆行・実拒否・照会逆行を区別し、診断を機体検出一件単位にする。</summary>
    [Fact]
    public void WorldSnapshotCountsReferenceReversalOnceAndKeepsOtherRobot()
    {
        var world = new ErForceWorldComparison(.33f, .60f, .70f);
        world.RememberCycle(Start);
        world.Enqueue(CreateDetectionPacket(1, 0, robotsYellow: [CreateRobot(8, 100)]).Detection, Start + 10 * Ms, 0, null);
        world.Advance(Start + 12 * Ms, 0);
        world.Enqueue(CreateDetectionPacket(2, 1, robotsYellow: [CreateRobot(8, 102)]).Detection, Start + 30 * Ms, 0, null);
        world.Enqueue(CreateDetectionPacket(3, 0, robotsYellow: [CreateRobot(8, 104), CreateRobot(9, 300)]).Detection, Start + 28 * Ms, 0, null);
        world.Advance(Start + 40 * Ms, 0);
        var snapshot = Assert.IsType<BallWorldComparisonSnapshot>(world.Latest);
        Assert.Equal(3, snapshot.RobotObservations);
        Assert.Equal(1, snapshot.AcceptedReferenceBackwardsRobotObservations);
        Assert.Equal(0, snapshot.BackwardsRobotObservations);
        Assert.Equal(0, snapshot.BackwardsRobotQueries);
        Assert.Equal(2, snapshot.Robots.Count);
        Assert.Null(world.Failure);
        world.Advance(Start + 50 * Ms, 0);
        Assert.Equal(0, world.Latest!.AcceptedReferenceBackwardsRobotObservations);
        Assert.Equal(2, world.Latest.Robots.Count);
    }

    /// <summary>同じ固定元の機体・地上球計算で得た、2カメラの機体近接球の公開値を照合する。</summary>
    [Theory]
    [InlineData(true, false, 1.20036626f, -.80957073f, 1.17768836f, -1.02707112f, 1.16762304f, -1.02180982f)]
    [InlineData(false, false, 1.2000571f, -.82966876f, 1.1779538f, -1.0346785f, 1.1677337f, -1.0305074f)]
    [InlineData(true, true, 1.14212847f, -1.76122141f, 1.14759004f, -1.08675623f, 1.15564787f, -.494182557f)]
    [InlineData(false, true, 1.14899588f, -1.67844152f, 1.14822412f, -1.22784603f, 1.15454996f, -.620167792f)]
    public void LocalRobotQueryPreservesBallShadowAndPublishedGroundState(bool reversed, bool moving,
        float x90, float vx90, float x100, float vx100, float x110, float vx110)
    {
        var world = new ErForceWorldComparison(.26f, .69f, .43f);
        var geometry = new SSL_GeometryData();
        for (uint camera = 0; camera <= 1; camera++)
        {
            geometry.Calib.Add(new SSL_GeometryCameraCalibration
            {
                CameraId = camera, DerivedCameraWorldTx = camera == 0 ? 3000 : -3000,
                DerivedCameraWorldTy = 500, DerivedCameraWorldTz = 3000, FocalLength = 1800
            });
        }
        world.UpdateGeometry(geometry);
        world.RememberCycle(0);
        var clock = new SelectedWorldClock();
        uint frame = 0;

        for (var cycle = 10; cycle <= 70; cycle += 10)
        {
            Feed(cycle - 2, cycle - 3, 0, true, null);
            Feed(cycle - 1, cycle - 2, 1, false, 1250);
            Tick(cycle);
        }

        Feed(87, 86, 0, true, null);
        Feed(89, reversed ? 84 : 88, 1, false, 1150);
        Check(90, x90, vx90);

        Feed(97, 96, 0, true, null);
        Feed(99, 98, 1, false, 1160);
        Check(100, x100, vx100);

        Feed(107, 106, 0, true, null);
        Feed(109, 108, 1, false, 1170);
        Check(110, x110, vx110);

        void Feed(int received, int source, uint camera, bool robot, float? ball)
        {
            var packet = CreateDetectionPacket(++frame, camera,
                balls: ball is { } x ? [new SSL_DetectionBall { X = x, Y = 500, Area = 10, Confidence = 1, PixelX = 0, PixelY = 0 }] : null,
                robotsBlue: robot ? [new SSL_DetectionRobot { RobotId = 11, X = 1000 + (moving ? source * .5f : 0), Y = 500, Orientation = 0, Confidence = 1, PixelX = 0, PixelY = 0 }] : null,
                captureTimeSeconds: (Start + source * Ms) / 1e9,
                sentTimeSeconds: (Start + received * Ms) / 1e9).Detection;
            Assert.True(clock.TryObserve(packet, received * Ms, out var sent, out var processing, out var reset));
            Assert.False(reset);
            Assert.Equal((received - source) * Ms, processing);
            Assert.True(world.EnqueueReceived(packet, received * Ms, sent, processing, null));
        }

        BallWorldComparisonSnapshot Tick(int cycle)
        {
            world.AdvanceReceivedCycle(cycle * Ms);
            Assert.Null(world.Failure);
            return Assert.IsType<BallWorldComparisonSnapshot>(world.Latest);
        }

        void Check(int cycle, float expectedX, float expectedVx)
        {
            var snapshot = Tick(cycle);
            var packet = ErForceBallComparisonOutput.CreatePacket(snapshot, (uint)cycle, "test", "uuid", selectedWorld: true);
            var ball = Assert.Single(packet.TrackedFrame.Balls);
            Close(expectedX, ball.Pos.X);
            Close(expectedVx, ball.Vel.X);
            Close(.5, ball.Pos.Y);
            Close(0, ball.Pos.Z); Close(0, ball.Vel.Y); Close(0, ball.Vel.Z);

            var candidate = Assert.Single(snapshot.Ball.Candidates);
            Assert.Equal(cycle == 90 ? 8 : cycle == 100 ? 9 : 10, candidate.ObservationCount);
            Assert.Equal(0, candidate.PendingCount);
            Assert.Equal(moving ? .003f : .02f, candidate.ObservationDeviation);
            Assert.False(candidate.Flight.Detected);
            Assert.Empty(candidate.Flight.Arcs);
            Assert.Null(candidate.Contact.Active);
            Assert.Equal(moving ? (cycle - 80) / 10 : 0, candidate.Contact.DribblerObservations);
            Assert.Equal(0, snapshot.BackwardsRobotQueries);
            Assert.Equal(0, snapshot.BackwardsBallCandidates);
            Assert.Equal(0, snapshot.SuppressedClockObservations);

            var local = Assert.Single(snapshot.ObservationQueries.Where(q => q.CameraId == 1));
            var nearest = Assert.Single(local.Robots).Pose;
            Assert.Equal(new BallRobotIdentity(TrackerTeam.Blue, 11), nearest.Identity);
            if (cycle == 90 && moving)
            {
                Close(reversed ? 1.041947007 : 1.0439441, nearest.Position.Y);
                Close(.4992623925, nearest.Velocity.Y);
                Close(1.0428819656, nearest.PastPosition.Y);
            }

            var publishedRobot = Assert.Single(packet.TrackedFrame.Robots);
            Close(moving ? cycle switch { 90 => 1.044942617, 100 => 1.049966, _ => 1.0549806 } : 1,
                publishedRobot.Pos.X);
            Close(.5, publishedRobot.Pos.Y);
        }
    }

    /// <summary>固定元の単精度出力と比較する際のメートルまたはラジアン系許容差を確認する。</summary>
    private static void Close(double expected, double actual) =>
        Assert.InRange(Math.Abs(expected - actual), 0, 0.00001);

    /// <summary>既存補正で得た各軸の分散・相関が有限で非負の軸行列式を持つことを確認する。</summary>
    private static void AssertFiniteCovariance(MotionEstimate motion)
    {
        foreach (var axis in new[] { motion.X, motion.Y, motion.Heading })
        {
            Assert.True(double.IsFinite(axis.PositionVariance));
            Assert.True(double.IsFinite(axis.Cross));
            Assert.True(double.IsFinite(axis.VelocityVariance));
            Assert.True(axis.PositionVariance >= 0);
            Assert.True(axis.VelocityVariance >= 0);
            Assert.True(axis.PositionVariance * axis.VelocityVariance - axis.Cross * axis.Cross >= 0);
        }
    }

    /// <summary>補正ブロックが返す数値を保存する検証用の記録先。</summary>
    private sealed class CorrectedTape : IRobotBlockTrace
    {
        /// <summary>受理した状態の分散・速度・位置。</summary>
        internal List<MotionEstimate> Estimates { get; } = [];

        /// <summary>ブロックの実戻り値から補正済み運動状態を取得する。</summary>
        public void Write<TInput, TResult>(string block, TInput input, TResult result)
        {
            if (result is Corrected corrected) Estimates.Add(corrected.Estimate);
        }
    }
}
