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

    /// <summary>確定時刻より古い照会は従来の比較逆行として分離し、後の正常照会へ状態を保つ。</summary>
    [Fact]
    public void EarlierQueryRemainsIsolatedFromAcceptedObservations()
    {
        var track = new RobotTrackingPipeline(RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false),
            firstQueryNs: Start);
        var sample = new RobotSample(Start + 20 * Ms, 0, new Kinematics(100, 200, 0, 0, .2, 0));
        Assert.Equal(WorldRobotObservationAcceptance.Accepted, track.ObserveForWorld(sample));
        var committed = track.QueryForWorld(Start + 20 * Ms, 0, 0, true).Pose;
        Assert.True(committed.HasValue);
        var reversed = track.QueryForWorld(Start + 19 * Ms, 0, 0, false);
        Assert.True(reversed.Reversed);
        Assert.Null(reversed.Pose);
        var next = track.QueryForWorld(Start + 30 * Ms, 0, 0, true);
        Assert.False(next.Reversed);
        Assert.True(next.Pose.HasValue);
        Assert.Equal(committed.Value.LastNs, next.Pose.Value.LastNs);
        Assert.Equal(committed.Value.ObservationCount, next.Pose.Value.ObservationCount);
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
