using Google.Protobuf;
using Tracker.Core;
using Tracker.Core.Balls;
using Tracker.Core.Robots;
using static Tracker.Tests.Contracts.TrackerContractTestData;

namespace Tracker.Tests.Contracts;

/// <summary>実周期と同じ観測列で比較世界を進め、現行公開世界との隔離を確認する。</summary>
public sealed class ErForceWorldComparisonTests
{
    private const long Start = 1_000_000_000;
    private const long Ms = 1_000_000;

    /// <summary>初期周期からの厳密な100ms/500ms境界と、同じパケット内の同番号観測・黄青の識別を確認する。</summary>
    [Fact]
    public void RobotSelectionUsesSharedResetAndPacketOrder()
    {
        var world = new ErForceWorldRobotTracking();
        world.BeginCycle(Start, Start);
        var p = CreateDetectionPacket(1, 0, robotsYellow: [CreateRobot(8,100),CreateRobot(8,110)],
            robotsBlue: [CreateRobot(8,100)]).Detection;
        Assert.Equal((3,0,0,0), world.Observe(p,Start+10*Ms,null));
        var refs = world.Query(Start+100*Ms,0,false).Robots;
        Assert.Equal(2,refs.Count);
        Assert.Equal(TrackerTeam.Yellow,refs[0].Pose.Identity!.Value.Team);
        Assert.Equal(TrackerTeam.Blue,refs[1].Pose.Identity!.Value.Team);
        Assert.Equal(2,refs[0].ObservationCount);
        Assert.Equal(1,refs[1].ObservationCount);
        Assert.Equal((0,3,0,0),world.Observe(p,Start+10*Ms,null));
        Assert.Empty(world.Query(Start+100*Ms+1,0,false).Robots);
        Assert.Equal(2,world.Query(Start+500*Ms,null,true).Robots.Count);
        Assert.Empty(world.Query(Start+500*Ms+1,null,true).Robots);
    }

    /// <summary>待機中の未来観測を持つ候補にも到着順で比較観測を受理し、別番号の独立候補と診断を区別する。</summary>
    [Fact]
    public void CrossCameraQueuedReverseIsDiagnostic()
    {
        var world = new ErForceWorldRobotTracking();
        world.BeginCycle(Start,Start);
        Assert.Equal((1,0,0,0),world.Observe(CreateDetectionPacket(1,0,robotsYellow:[CreateRobot(8)]).Detection,Start+20*Ms,null));
        Assert.Equal((2,0,0,1),world.Observe(CreateDetectionPacket(2,1,robotsYellow:[CreateRobot(8),CreateRobot(9)]).Detection,Start+10*Ms,null));
        Assert.Equal(2,world.Query(Start+30*Ms,null,true).Robots.Count);
    }

    /// <summary>補正前と現在の位置を別に保ち、内部座標と前方80mmの回転を一度ずつ適用する。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3.141592653589793)]
    [InlineData(-3.141592653589793)]
    public void RobotInfoUsesPriorAndFutureInMetres(double angle)
    {
        var pose = ErForceWorldRobotTracking.ConvertPose(new(TrackerTeam.Yellow,8),
            new RobotPoseQuery(new Kinematics(1000,2000,0,0,angle,0),
                new Kinematics(1100,2100,300,-400,angle,1.5),0,5,Start));
        Assert.Equal(new BallVector(-2,1),pose.PastPosition);
        Assert.Equal(new BallVector(-2.1f,1.1f),pose.Position);
        Assert.Equal(new BallVector(.4f,.3f),pose.Velocity);
        Assert.Equal(1.5f,pose.AngularVelocity);
        Assert.InRange(Math.Abs(pose.Dribbler.X-pose.Position.X),0,0.000001f);
        Assert.InRange(Math.Abs(pose.Dribbler.Y-pose.Position.Y-.08f*Math.Cos(angle)),0,0.000001);
    }

    /// <summary>校正前も機体を取り込み、校正済みの空球パケットだけが観測時機体照会を進める。</summary>
    [Fact]
    public void CalibrationAndInputOwnershipFollowAcceptedPackets()
    {
        var world = new ErForceWorldComparison(.33f,.60f,.70f);
        world.RememberCycle(Start);
        var p = CreateDetectionPacket(1,0,robotsYellow:[CreateRobot(8,100)]).Detection;
        world.Enqueue(p,Start+Ms,0,null);
        p.RobotsYellow[0].X=9999;
        world.Advance(Start+2*Ms,0);
        var first = Assert.IsType<BallWorldComparisonSnapshot>(world.Latest);
        Assert.Equal(1,first.UncalibratedPackets);
        Assert.Empty(first.ObservationQueries);
        Assert.InRange(Assert.Single(first.Robots).Pose.Position.Y,.099f,.101f);
        var geometry = CreateGeometryPacket().Geometry;
        geometry.Calib.Add(new SSL_GeometryCameraCalibration{CameraId=0,DerivedCameraWorldTx=0,DerivedCameraWorldTy=0,DerivedCameraWorldTz=4000});
        world.UpdateGeometry(geometry);
        p.RobotsYellow[0].X=110;
        world.Enqueue(p,Start+3*Ms,0,null);
        world.Advance(Start+4*Ms,0);
        var second=Assert.IsType<BallWorldComparisonSnapshot>(world.Latest);
        Assert.Equal(0,second.UncalibratedPackets);
        Assert.Single(second.ObservationQueries);
        Assert.Empty(second.Ball.Candidates);
        world.Advance(Start+4*Ms,0);
        Assert.Same(second,world.Latest);
        world.Reset();
        Assert.Null(world.Latest);
    }

    /// <summary>真の原点・主球なし・負高さ・非有限値は別の分類になり、隔離プロトコルも原点を保つ。</summary>
    [Fact]
    public void ComparisonBoundarySeparatesOriginAbsenceAndInvalidFlight()
    {
        GroundBallWorldSnapshot Ground(BallGroundEstimate? b) => new(Start,b.HasValue?1:null,0,b,[],null);
        var ground=Ground(new(new(0,0),new(0,0)));
        var origin=ErForceBallComparisonOutput.Convert(ground);
        Assert.Equal(ComparisonBallOutputKind.Ground,origin.Kind);
        Assert.Equal(0,origin.Ball!.Pos.X);
        Assert.Equal(0,origin.Ball.Pos.Y);
        Assert.False(origin.Ball.HasVisibility);
        Assert.Equal(ComparisonBallOutputKind.Absent,ErForceBallComparisonOutput.Convert(Ground(null)).Kind);
        var flight=ground with{Primary=null,PrimaryFlight=new(new(1,2),-.1f,new(3,4),5,new(6,7),false)};
        Assert.Equal(ComparisonBallOutputKind.NegativeHeight,ErForceBallComparisonOutput.Convert(flight).Kind);
        flight=flight with{PrimaryFlight=flight.PrimaryFlight!.Value with{Height=.1f,Touchdown=new(float.PositiveInfinity,0)}};
        Assert.Equal(ComparisonBallOutputKind.Nonfinite,ErForceBallComparisonOutput.Convert(flight).Kind);
        var snapshot=new BallWorldComparisonSnapshot(Start,ground,[],[],0,0,0,0,0,0,0);
        var packet=ErForceBallComparisonOutput.CreatePacket(snapshot,1,"fixture","uuid");
        Assert.Single(packet.TrackedFrame.Balls);
        Assert.Equal(Capability.DetectFlyingBalls,Assert.Single(packet.TrackedFrame.Capabilities));
        Assert.Empty(ErForceBallComparisonOutput.CreatePacket(snapshot with{Ball=flight},2,"fixture","uuid").TrackedFrame.Balls);
    }

    /// <summary>固定Craneの球選択・有限位置・最終検出時刻の契約を隔離モデルで確認する。</summary>
    [Fact]
    public void ReceiverContractDistinguishesPracticeOriginAndMissingBall()
    {
        // Crane 5388b957 world_model_data_provider.cpp 1184–1196,1360–1455。受信契約を模した限定試験。
        var fixture=new TrackerContractFixture();
        var conventional=fixture.CreatePacketGenerator().Generate(fixture.CreateFrame(balls:[
            fixture.CreateTrackedBall(trackId:1,xMm:100,yMm:0),fixture.CreateTrackedBall(trackId:2,xMm:-5000,yMm:0)],primaryBallTrackId:1));
        Assert.Equal(2,conventional.TrackedFrame.Balls.Count);
        var receiver=new Receiver();
        receiver.Receive(conventional.TrackedFrame,1,false);
        Assert.Equal(.1f,receiver.X);
        receiver.Receive(conventional.TrackedFrame,2,true);
        Assert.Equal(-5f,receiver.X);
        var ground=new GroundBallWorldSnapshot(Start,1,0,new(new(0,0),new(0,0)),[],null);
        var snapshot=new BallWorldComparisonSnapshot(Start,ground,[],[],0,0,0,0,0,0,0);
        var isolated=ErForceBallComparisonOutput.CreatePacket(snapshot,1,"fixture","uuid");
        Assert.False(isolated.TrackedFrame.Balls[0].HasVisibility);
        receiver.Receive(isolated.TrackedFrame,3,false);
        Assert.Equal(0,receiver.X); Assert.Equal(3,receiver.Last);
        var missing=ErForceBallComparisonOutput.CreatePacket(snapshot with{Ball=ground with{Primary=null,PrimaryId=null}},2,"fixture","uuid");
        receiver.Receive(missing.TrackedFrame,4,false);
        Assert.Equal(3,receiver.Last);
        Assert.Equal(2.5f,receiver.Integrate(5,1,2.5f));
        var invalid=isolated.TrackedFrame.Clone(); invalid.Balls[0].Pos.X=float.NaN;
        receiver.Receive(invalid,6,false); Assert.Equal(3,receiver.Last);
    }

    /// <summary>固定Craneの受信選択・位置更新とタイムアウト時のVision選択を模す隔離模型。</summary>
    private sealed class Receiver
    {
        internal float X;
        internal long Last;
        internal void Receive(TrackedFrame frame,long now,bool practice)
        {
            if(frame.Balls.Count==0)return;
            var ball=practice&&frame.Balls.Count>1?frame.Balls.MinBy(b=>Math.Pow(b.Pos.X+6,2)+Math.Pow(b.Pos.Y,2))!:frame.Balls[0];
            if(!float.IsFinite(ball.Pos.X)||!float.IsFinite(ball.Pos.Y)||!float.IsFinite(ball.Pos.Z))return;
            X=ball.Pos.X; Last=now;
        }
        internal float Integrate(long now,long timeout,float vision)=>now-Last>timeout?vision:X;
    }

    /// <summary>比較有効・無効の実コーディネーターで公開パケットを同一入力から生成し、バイト一致を確認する。</summary>
    [Fact]
    public void CoordinatorPublicPacketsIgnoreComparisonState()
    {
        var plain=Create(false);
        var shadow=Create(true);
        foreach (var input in new[]{plain,shadow})
        {
            var g=CreateGeometryPacket();
            g.Geometry.Calib.Add(new SSL_GeometryCameraCalibration{CameraId=0,DerivedCameraWorldTx=0,DerivedCameraWorldTy=0,DerivedCameraWorldTz=4000});
            input.Coordinator.ProcessPacket(CompleteWireFixture(g),input.Clock.GetUtcNow());
        }
        for(uint i=0;i<30;i++)
        {
            foreach(var input in new[]{plain,shadow})
            {
                input.Clock.Elapsed=TimeSpan.FromMilliseconds(i*10);
                var t=10+i*.01;
                input.Coordinator.ProcessPacket(CompleteWireFixture(CreateDetectionPacket(i,0,balls:[CreateBall(i*10)],robotsYellow:[CreateRobot(8,i*10+80)],
                    captureTimeSeconds:t,sentTimeSeconds:t)),input.Clock.GetUtcNow(),monotonicReceivedTimestamp:input.Clock.GetTimestamp());
                input.Coordinator.PublishPeriodic();
            }
        }
        Assert.Null(plain.Engine.LatestBallWorldComparison);
        Assert.NotNull(shadow.Engine.LatestBallWorldComparison);
        Assert.Null(shadow.Engine.BallWorldComparisonFailure);
        Assert.NotEmpty(plain.Sink.Bytes);
        Assert.Equal(plain.Sink.Bytes.Select(Convert.ToHexString),shadow.Sink.Bytes.Select(Convert.ToHexString));
    }

    /// <summary>未適用候補が加わった後も比較世界を更新し、比較有無で既存配信が一致する。</summary>
    [Fact]
    public void UndefinedCandidateDistanceCannotStopPublication()
    {
        var plain=Create(false);
        var shadow=Create(true);
        foreach(var input in new[]{plain,shadow})
        {
            var g=CreateGeometryPacket();
            g.Geometry.Calib.Add(new SSL_GeometryCameraCalibration{CameraId=0,DerivedCameraWorldTx=0,DerivedCameraWorldTy=0,DerivedCameraWorldTz=4000});
            input.Coordinator.ProcessPacket(CompleteWireFixture(g),input.Clock.GetUtcNow());
            for(uint i=0;i<6;i++)
            {
                input.Clock.Elapsed=TimeSpan.FromMilliseconds(i*10);
                var t=10+i*.01;
                var balls=i==4?new[]{CreateBall(0),CreateBall(1500)}:new[]{CreateBall(0)};
                input.Coordinator.ProcessPacket(CompleteWireFixture(CreateDetectionPacket(i,0,balls:balls,captureTimeSeconds:t,sentTimeSeconds:t)),input.Clock.GetUtcNow(),monotonicReceivedTimestamp:input.Clock.GetTimestamp());
                input.Coordinator.PublishPeriodic();
            }
        }
        Assert.Null(shadow.Engine.BallWorldComparisonFailure);
        var snapshot = Assert.IsType<BallWorldComparisonSnapshot>(shadow.Engine.LatestBallWorldComparison);
        Assert.Equal(6, snapshot.Ball.Candidates.Single(c => c.Id == snapshot.Ball.PrimaryId).ObservationCount);
        Assert.Equal(plain.Sink.Bytes.Select(Convert.ToHexString),shadow.Sink.Bytes.Select(Convert.ToHexString));
        Assert.NotEmpty(shadow.Sink.Bytes);
    }

    /// <summary>必須フィールドを欠くwire wrapper全体の棄却と、明示0・任意項目不足の区別を確認する。</summary>
    [Theory]
    [InlineData("ball-x")]
    [InlineData("ball-pixel-y")]
    [InlineData("robot-confidence")]
    [InlineData("frame-camera")]
    [InlineData("geometry-length")]
    [InlineData("calib-camera")]
    public void RequiredFieldRejectionIsWholeWrapper(string missing)
    {
        var plain=Create(false);
        var compared=Create(true);
        foreach(var input in new[]{plain,compared})
        {
            for(uint i=0;i<5;i++)
            {
                input.Clock.Elapsed=TimeSpan.FromMilliseconds(i*10);
                var t=10+i*.01;
                var packet=CompleteWireFixture(CreateDetectionPacket(i,0,balls:[CreateBall(0,0)],
                    robotsYellow:[CreateRobot(8)],captureTimeSeconds:t,sentTimeSeconds:t));
                packet.Geometry=CompleteWireFixture(CalibratedGeometry()).Geometry;
                switch(missing)
                {
                    case "ball-x": packet.Detection.Balls[0].ClearX(); break;
                    case "ball-pixel-y": packet.Detection.Balls[0].ClearPixelY(); break;
                    case "robot-confidence": packet.Detection.RobotsYellow[0].ClearConfidence(); break;
                    case "frame-camera": packet.Detection.ClearCameraId(); break;
                    case "geometry-length": packet.Geometry.Field.ClearFieldLength(); break;
                    case "calib-camera": packet.Geometry.Calib[0].ClearCameraId(); break;
                }
                var wire=Roundtrip(packet);
                Assert.False(wire.IsInitialized());
                input.Coordinator.ProcessPacket(wire,input.Clock.GetUtcNow(),monotonicReceivedTimestamp:input.Clock.GetTimestamp());
                input.Coordinator.PublishPeriodic();
            }
        }
        Assert.Equal(5,compared.Engine.RejectedBallWorldWrappers);
        Assert.Null(compared.Engine.LatestBallWorldComparison);
        Assert.Null(compared.Engine.BallWorldComparisonFailure);
        Assert.Equal(plain.Sink.Bytes.Select(Convert.ToHexString),compared.Sink.Bytes.Select(Convert.ToHexString));

        // 欠落を埋めた最初の原点観測、任意の機体識別・方位の不足はwrapper棄却にならない。
        var geometry=Roundtrip(CompleteWireFixture(CalibratedGeometry()));
        compared.Coordinator.ProcessPacket(geometry,compared.Clock.GetUtcNow());
        for(uint i=5;i<10;i++)
        {
            compared.Clock.Elapsed=TimeSpan.FromMilliseconds(i*10);
            var t=10+i*.01;
            var good=CompleteWireFixture(CreateDetectionPacket(i,0,balls:[CreateBall(0,0)],
                robotsYellow:[CreateRobot(8)],captureTimeSeconds:t,sentTimeSeconds:t));
            good.Detection.RobotsYellow[0].ClearRobotId();
            good.Detection.RobotsYellow[0].ClearOrientation();
            var wire=Roundtrip(good);
            Assert.True(wire.IsInitialized());
            compared.Coordinator.ProcessPacket(wire,compared.Clock.GetUtcNow(),monotonicReceivedTimestamp:compared.Clock.GetTimestamp());
            compared.Coordinator.PublishPeriodic();
        }
        var final=Assert.IsType<BallWorldComparisonSnapshot>(compared.Engine.LatestBallWorldComparison);
        Assert.Equal(5,final.RejectedWrappers);
        Assert.Empty(final.Robots);
        Assert.Equal(5,Assert.Single(final.Ball.Candidates).ObservationCount);
        Assert.Equal(new BallVector(0,0),final.Ball.Primary!.Value.Position);
    }

    /// <summary>無効な先行wrapper・未来復元時刻・欠落Geometryによる通常リセットが比較の時計と失効を変えない。</summary>
    [Fact]
    public void InvalidWrapperCannotPoisonComparisonClockOrResetExistingCandidates()
    {
        var clean=Create(true);
        var withInvalid=Create(true);
        var plainInvalid=Create(false);
        var invalidFirst=CompleteWireFixture(CreateDetectionPacket(1,0,balls:[CreateBall()],
            captureTimeSeconds:1000,sentTimeSeconds:1000));
        invalidFirst.Detection.Balls[0].ClearX();
        foreach(var input in new[]{withInvalid,plainInvalid})
            input.Coordinator.ProcessPacket(Roundtrip(invalidFirst),input.Clock.GetUtcNow(),monotonicReceivedTimestamp:input.Clock.GetTimestamp());
        foreach(var input in new[]{clean,withInvalid,plainInvalid})
        {
            input.Coordinator.ProcessPacket(Roundtrip(CompleteWireFixture(CalibratedGeometry())),input.Clock.GetUtcNow());
            input.Coordinator.PublishPeriodic();
            for(uint i=0;i<5;i++)
            {
                input.Clock.Elapsed=TimeSpan.FromMilliseconds(10+i*10);
                var t=10+i*.01;
                var packet=Roundtrip(CompleteWireFixture(CreateDetectionPacket(2+i,0,balls:[CreateBall()],
                    captureTimeSeconds:t,sentTimeSeconds:t+.02)));
                input.Coordinator.ProcessPacket(packet,input.Clock.GetUtcNow(),monotonicReceivedTimestamp:input.Clock.GetTimestamp());
                input.Coordinator.PublishPeriodic();
            }
            input.Clock.Elapsed=TimeSpan.FromMilliseconds(60);
        }

        // 比較だけなら受理できる次の正常なカメラ受信より新しい復元時刻を持つ無効wrapper。
        var future=CompleteWireFixture(CreateDetectionPacket(7,0,balls:[CreateBall(5000)],
            captureTimeSeconds:10.06,sentTimeSeconds:10.06));
        future.Detection.Balls[0].ClearPixelY();
        foreach(var input in new[]{withInvalid,plainInvalid})
            input.Coordinator.ProcessPacket(Roundtrip(future),input.Clock.GetUtcNow(),monotonicReceivedTimestamp:input.Clock.GetTimestamp());
        clean.Coordinator.PublishPeriodic(); withInvalid.Coordinator.PublishPeriodic(); plainInvalid.Coordinator.PublishPeriodic();
        AssertEquivalentWorld(clean.Engine,withInvalid.Engine);

        foreach(var input in new[]{clean,withInvalid,plainInvalid})
        {
            input.Clock.Elapsed=TimeSpan.FromMilliseconds(70);
            var good=Roundtrip(CompleteWireFixture(CreateDetectionPacket(8,0,balls:[CreateBall()],
                captureTimeSeconds:10.05,sentTimeSeconds:10.08)));
            input.Coordinator.ProcessPacket(good,input.Clock.GetUtcNow(),monotonicReceivedTimestamp:input.Clock.GetTimestamp());
            input.Coordinator.PublishPeriodic();
        }
        AssertEquivalentWorld(clean.Engine,withInvalid.Engine);
        Assert.Equal(6,Assert.Single(withInvalid.Engine.LatestBallWorldComparison!.Ball.Candidates).ObservationCount);
        var observed=Assert.Single(withInvalid.Engine.LatestBallWorldComparison!.ObservationQueries);
        Assert.Equal(10_050_000_001L,observed.SourceNs);
        Assert.Equal(10_050_000_000L,observed.CaptureNs);

        // 欠落寸法が通常のリセットを起こしても、比較側は既存の校正と候補を維持して時計を進める。
        var badGeometry=CompleteWireFixture(CalibratedGeometry());
        badGeometry.Geometry.Field.ClearFieldLength();
        foreach(var input in new[]{clean,withInvalid,plainInvalid}) input.Clock.Elapsed=TimeSpan.FromMilliseconds(80);
        foreach(var input in new[]{withInvalid,plainInvalid})
            input.Coordinator.ProcessPacket(Roundtrip(badGeometry),input.Clock.GetUtcNow());
        clean.Coordinator.PublishPeriodic(); withInvalid.Coordinator.PublishPeriodic(); plainInvalid.Coordinator.PublishPeriodic();
        AssertEquivalentWorld(clean.Engine,withInvalid.Engine);
        Assert.Equal(3,withInvalid.Engine.RejectedBallWorldWrappers);
        // 通常側は無効寸法から正常寸法へ戻るが、比較側では同寸更新となる。
        foreach(var input in new[]{clean,withInvalid,plainInvalid})
        {
            input.Clock.Elapsed=TimeSpan.FromMilliseconds(90);
            input.Coordinator.ProcessPacket(Roundtrip(CompleteWireFixture(CalibratedGeometry())),input.Clock.GetUtcNow());
            input.Coordinator.PublishPeriodic();
        }
        AssertEquivalentWorld(clean.Engine,withInvalid.Engine);
        Assert.Equal(6,Assert.Single(withInvalid.Engine.LatestBallWorldComparison!.Ball.Candidates).ObservationCount);
        foreach(var input in new[]{clean,withInvalid,plainInvalid}) { input.Clock.Elapsed=TimeSpan.FromSeconds(20); input.Coordinator.PublishPeriodic(); }
        AssertEquivalentWorld(clean.Engine,withInvalid.Engine);
        Assert.Empty(withInvalid.Engine.LatestBallWorldComparison!.Ball.Candidates);
        // 失効後の正常候補から、実際に変わった有効寸法での比較リセットも確認する。
        foreach(var input in new[]{clean,withInvalid,plainInvalid})
        {
            input.Clock.Elapsed=TimeSpan.FromMilliseconds(20010);
            var good=Roundtrip(CompleteWireFixture(CreateDetectionPacket(9,0,balls:[CreateBall()],captureTimeSeconds:30,sentTimeSeconds:30)));
            input.Coordinator.ProcessPacket(good,input.Clock.GetUtcNow(),monotonicReceivedTimestamp:input.Clock.GetTimestamp());
            input.Coordinator.PublishPeriodic();
            if(input.Engine!=plainInvalid.Engine) Assert.Single(Assert.IsType<BallWorldComparisonSnapshot>(input.Engine.LatestBallWorldComparison).Ball.Candidates);
            input.Clock.Elapsed=TimeSpan.FromMilliseconds(20020);
            var changed=CompleteWireFixture(CalibratedGeometry()); changed.Geometry.Field.FieldLength=13000;
            input.Coordinator.ProcessPacket(Roundtrip(changed),input.Clock.GetUtcNow());
            input.Coordinator.PublishPeriodic();
            if(input.Engine!=plainInvalid.Engine) Assert.Empty(Assert.IsType<BallWorldComparisonSnapshot>(input.Engine.LatestBallWorldComparison).Ball.Candidates);
        }
        AssertEquivalentWorld(clean.Engine,withInvalid.Engine);
        Assert.Equal(plainInvalid.Sink.Bytes.Select(Convert.ToHexString),withInvalid.Sink.Bytes.Select(Convert.ToHexString));
        Assert.NotEmpty(withInvalid.Sink.Bytes);
    }

    /// <summary>不正検出と正規Geometryが同梱されても比較の校正へ反映されない。</summary>
    [Fact]
    public void InvalidDetectionCannotInstallCalibration()
    {
        var compared=Create(true);
        var invalid=CompleteWireFixture(CreateDetectionPacket(1,0,balls:[CreateBall()],
            captureTimeSeconds:10,sentTimeSeconds:10));
        invalid.Geometry=CompleteWireFixture(CalibratedGeometry()).Geometry;
        invalid.Detection.Balls[0].ClearPixelY();
        compared.Coordinator.ProcessPacket(Roundtrip(invalid),compared.Clock.GetUtcNow(),monotonicReceivedTimestamp:compared.Clock.GetTimestamp());
        compared.Coordinator.PublishPeriodic();
        compared.Clock.Elapsed=TimeSpan.FromMilliseconds(10);
        var good=Roundtrip(CompleteWireFixture(CreateDetectionPacket(2,0,balls:[CreateBall()],
            captureTimeSeconds:10.01,sentTimeSeconds:10.01)));
        compared.Coordinator.ProcessPacket(good,compared.Clock.GetUtcNow(),monotonicReceivedTimestamp:compared.Clock.GetTimestamp());
        compared.Coordinator.PublishPeriodic();
        var first=Assert.IsType<BallWorldComparisonSnapshot>(compared.Engine.LatestBallWorldComparison);
        Assert.Equal(1,first.UncalibratedPackets);
        Assert.Empty(first.Ball.Candidates);
        var incomplete=CompleteWireFixture(CalibratedGeometry());
        incomplete.Geometry.Calib[0].ClearDerivedCameraWorldTz();
        var optional=Roundtrip(incomplete);
        Assert.True(optional.IsInitialized());
        compared.Coordinator.ProcessPacket(optional,compared.Clock.GetUtcNow());
        Assert.Equal(1,compared.Engine.RejectedBallWorldWrappers);
        compared.Coordinator.ProcessPacket(Roundtrip(CompleteWireFixture(CalibratedGeometry())),compared.Clock.GetUtcNow());
        compared.Clock.Elapsed=TimeSpan.FromMilliseconds(20);
        good=Roundtrip(CompleteWireFixture(CreateDetectionPacket(3,0,balls:[CreateBall()],
            captureTimeSeconds:10.02,sentTimeSeconds:10.02)));
        compared.Coordinator.ProcessPacket(good,compared.Clock.GetUtcNow(),monotonicReceivedTimestamp:compared.Clock.GetTimestamp());
        compared.Coordinator.PublishPeriodic();
        Assert.Single(compared.Engine.LatestBallWorldComparison!.Ball.Candidates);
    }

    /// <summary>比較専用の受理時計・候補状態・観測消費・失効の同一性を照合する。</summary>
    private static void AssertEquivalentWorld(TrackerEngine clean,TrackerEngine compared)
    {
        var a=Assert.IsType<BallWorldComparisonSnapshot>(clean.LatestBallWorldComparison);
        var b=Assert.IsType<BallWorldComparisonSnapshot>(compared.LatestBallWorldComparison);
        Assert.Equal(a.QueryNs,b.QueryNs);
        Assert.Equal(a.Packets,b.Packets);
        Assert.Equal(a.UncalibratedPackets,b.UncalibratedPackets);
        Assert.Equal(a.Ball.Primary,b.Ball.Primary);
        Assert.Equal(a.Ball.DesiredRobotCamera,b.Ball.DesiredRobotCamera);
        Assert.Equal(a.Ball.PrimaryId,b.Ball.PrimaryId);
        Assert.Equal(a.Ball.Candidates.Select(c=>(c.Id,c.CameraId,c.InitialNs,c.LastNs,c.LastAppliedNs,c.ObservationCount,c.PendingCount,c.EmptyUpdates,c.Estimate)),
            b.Ball.Candidates.Select(c=>(c.Id,c.CameraId,c.InitialNs,c.LastNs,c.LastAppliedNs,c.ObservationCount,c.PendingCount,c.EmptyUpdates,c.Estimate)));
        Assert.Equal(a.ObservationQueries.Select(q=>(q.SourceNs,q.CaptureNs,q.CameraId)),b.ObservationQueries.Select(q=>(q.SourceNs,q.CaptureNs,q.CameraId)));
        Assert.Null(compared.BallWorldComparisonFailure);
    }

    /// <summary>比較用の単眼カメラ校正付きGeometryを生成する。</summary>
    private static SSL_WrapperPacket CalibratedGeometry()
    {
        var g=CreateGeometryPacket();
        g.Geometry.Calib.Add(new SSL_GeometryCameraCalibration{CameraId=0,DerivedCameraWorldTx=0,DerivedCameraWorldTy=0,DerivedCameraWorldTz=4000});
        return g;
    }

    /// <summary>比較のwire試験専用として、共通fixtureに省かれている必須画素値・校正値を明示する。</summary>
    private static SSL_WrapperPacket CompleteWireFixture(SSL_WrapperPacket packet)
    {
        if(packet.Detection is { } detection)
        {
            foreach(var ball in detection.Balls) { ball.PixelX=0; ball.PixelY=0; }
            foreach(var robot in detection.RobotsYellow.Concat(detection.RobotsBlue)) { robot.PixelX=0; robot.PixelY=0; }
        }
        if(packet.Geometry is { } geometry)
        {
            foreach(var calibration in geometry.Calib)
            {
                calibration.FocalLength=1000; calibration.PrincipalPointX=0; calibration.PrincipalPointY=0; calibration.Distortion=0;
                calibration.Q0=1; calibration.Q1=0; calibration.Q2=0; calibration.Q3=0;
                calibration.Tx=0; calibration.Ty=0; calibration.Tz=0;
            }
        }
        Assert.True(packet.IsInitialized());
        return packet;
    }

    /// <summary>実プロトコルのserializeとparseを通し、フィールド有無を保持したwrapperを返す。</summary>
    private static SSL_WrapperPacket Roundtrip(SSL_WrapperPacket packet)=>SSL_WrapperPacket.Parser.ParseFrom(packet.ToByteArray());

    /// <summary>既存コーディネーターの実周期を試験用の単調時計と収集先で起動する。</summary>
    private static (TrackerEngine Engine,TrackerCoordinator Coordinator,Clock Clock,Sink Sink) Create(bool compare)
    {
        var engine=new TrackerEngine();
        if(compare)engine.EnableBallWorldComparison(.33f,.60f,.70f);
        var clock=new Clock();
        var sink=new Sink();
        var coordinator=new TrackerCoordinator(engine,new("fixture","same-source"),
            new TrackerRuntimeResolvedOptions{Enabled=true,EngineSettings=new(){PublishOnCameraArrival=true}},
            new TrackedSnapshotStore(),sink,[],true,clock);
        return(engine,coordinator,clock,sink);
    }

    /// <summary>受信UTCと単調時計を試験の経過時間で同時に進める時計。</summary>
    private sealed class Clock:TimeProvider
    {
        /// <summary>試験開始からの経過時間。</summary>
        internal TimeSpan Elapsed=TimeSpan.Zero;
        /// <summary>受信時刻に使用する試験用UTCを返す。</summary>
        public override DateTimeOffset GetUtcNow()=>DateTimeOffset.UnixEpoch.AddSeconds(100)+Elapsed;
        /// <summary>単調時計の1秒当たりの刻み数を返す。</summary>
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        /// <summary>試験開始からの単調時計の刻み数を返す。</summary>
        public override long GetTimestamp()=>Elapsed.Ticks;
    }
    /// <summary>公開パケットを送信せず、受け取った順で直列化済みデータを保つ収集先。</summary>
    private sealed class Sink:ITrackerPacketPublisher
    {
        /// <summary>収集した各公開パケットのバイト列。</summary>
        internal List<byte[]> Bytes=[];
        /// <summary>ネットワーク配信を伴わない試験用の設定受付。</summary>
        public void ApplyConfiguration(TrackerPublisherOptions options){}
        /// <summary>公開パケットを直列化して収集する。</summary>
        public void Publish(TrackerWrapperPacket packet)=>Bytes.Add(packet.ToByteArray());
    }
}
