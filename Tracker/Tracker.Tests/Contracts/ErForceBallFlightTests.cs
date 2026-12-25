using Tracker.Core;
using Tracker.Core.Balls;

namespace Tracker.Tests.Contracts;

/// <summary>元飛行フィルタと照合した飛行・地上候補の契約を確認する。</summary>
public sealed class ErForceBallFlightTests
{
    private const long Start = 1_000_000_000;
    private const long Step = 10_000_000;
    private static readonly BallRobotPose Robot = new(new(TrackerTeam.Yellow, 1), new(.22f, .1f), new(.3f, .1f), new(.22f, .1f), new(.3f, .1f));

    /// <summary>単精度QRの階数と実解に使うピボット数が異なる場合を確認する。</summary>
    [Theory]
    [InlineData(3e-7f, 2, 3, 3333333.25f)]
    [InlineData(1e-7f, 2, 2, 0f)]
    public void QrKeepsRankAndSolveCutoffDistinct(float small, int rank, int pivots, float expected)
    {
        var matrix = new float[8, 3];
        matrix[0, 0] = 1; matrix[1, 1] = .3f; matrix[2, 2] = small;
        var result = ErForceFlightLeastSquares.Solve(matrix, Enumerable.Repeat(1f, 8).ToArray());
        Assert.Equal(rank, result.Rank);
        Assert.Equal(pivots, result.SolvePivots);
        Near(expected, result.Values[2]);
    }

    /// <summary>初期に同じ長さの重複列とゼロ列の固定元解を区別する。</summary>
    [Fact]
    public void QrRetainsTieAndNonfiniteBehavior()
    {
        var data = new float[8, 3];
        data[0, 0] = data[0, 1] = data[2, 2] = 1;
        var target = Enumerable.Repeat(1f, 8).ToArray();
        var result = ErForceFlightLeastSquares.Solve(data, target);
        Assert.Equal(new[] { 0, 2, 1 }, result.Permutation);
        Assert.Equal(new[] { 1f, 0, 1 }, result.Values);
        var zero = ErForceFlightLeastSquares.Solve(new float[8, 3], target);
        Assert.Equal(0, zero.Rank);
        Assert.Equal(3, zero.SolvePivots);
        Assert.True(float.IsNaN(zero.Values[0]));
        Assert.True(float.IsNaN(zero.Values[1]));
        Assert.True(float.IsPositiveInfinity(zero.Values[2]));
    }

    /// <summary>視覚の発射条件を経て浮き球が有効になり、観測した跳ねを履歴に保存する。</summary>
    [Fact]
    public void FlightStartsAndBouncesOnActualObservations()
    {
        var f = new ErForceBallFlight(Start, Cameras(), new(.33f));
        for (var i = 0; i <= 9; i++) f.Observe(Sample(i));
        Assert.False(f.Active);
        f.Observe(Sample(10));
        Assert.True(f.Active);
        var q = f.Query(Start + 10 * Step + 1_000_000);
        Near(.463798285f, q.Position.X); Near(.161144391f, q.Height); Near(2.90952349f, q.VerticalVelocity);
        Assert.False(q.Bouncing);
        var before = f.Snapshot;
        _ = f.Query(Start + 90 * Step);
        Assert.Equal(before.Arcs, f.Snapshot.Arcs);
        for (var i = 11; i <= 76; i++) f.Observe(Sample(i));
        Assert.Equal(2, f.Snapshot.Arcs.Count);
        q = f.Query(Start + 76 * Step + 1_000_000);
        Assert.True(q.Bouncing);
        Near(.0178431291f, q.Height); Near(2.37707567f, q.VerticalVelocity);
        for (var i = 77; i <= 124; i++) f.Observe(Sample(i));
        Assert.Equal(3, f.Snapshot.Arcs.Count);
    }

    /// <summary>発射窓の指令が線形のみになる条件と近傍発射条件を欠く球では飛行区間を作らない。</summary>
    [Theory]
    [InlineData(1, 1f, false)]
    [InlineData(2, .49f, false)]
    [InlineData(2, 1f, true)]
    public void CommandDoesNotBypassVisualGate(int command, float power, bool remote)
    {
        var f = new ErForceBallFlight(Start, Cameras(), new(.33f));
        for (var i = 0; i < 60; i++)
        {
            f.Observe(Sample(i, command: command, power: power, remote: remote));
            Assert.False(f.Active);
        }
    }

    /// <summary>低高度の機体近傍で角度を単精度へ丸める衝突判定が固定元と同じ発射終了を返す。</summary>
    [Theory]
    [InlineData(0.17836984992027283f, true)]
    [InlineData(0.17836885f, true)]
    [InlineData(0.17837085f, false)]
    public void CollisionThresholdUsesSinglePrecisionAngle(float y, bool ends)
    {
        var flight = new ErForceBallFlight(Start, Cameras(), new(.33f));
        for (var i = 0; i <= 8; i++) flight.Observe(Sample(i));
        Assert.Equal(5, flight.Snapshot.ShotCount);
        var position = new BallVector(0.525994062423706f, y);
        var robot = Robot with { Position = position, Dribbler = new(0.605994062f, y) };
        flight.Observe(Sample(9) with { Position = position, NearestRobot = robot });
        Assert.Equal(ends ? 0 : 6, flight.Snapshot.ShotCount);
        Assert.Equal(!ends, flight.Snapshot.Detected);
        Assert.False(flight.Active);
    }

    /// <summary>無拘束・方向拘束で共用する採用角度の単精度終点差により、0.7 radの両側を区別する。</summary>
    [Theory]
    [InlineData(1.9408315420150757f, false)]
    [InlineData(1.94082f, true)]
    public void ReconstructionAnglePreservesEndpointRounding(float vertical, bool accepted)
    {
        var center = new BallVector(3.200000047683716f, 2.0999999046325684f);
        var end = new BallVector(3.450000047683716f, 2.1999998092651367f);
        var direction = new BallVector(1.0359405279159546f, vertical);
        Assert.Equal(accepted, ErForceBallFlight.ReconstructionAngle(center, end, direction) < .7);
    }

    /// <summary>跳ね後の同一撮影時刻では区間を保持しつつ、非有限の位置・速度・着地点を比較診断として再現する。</summary>
    [Fact]
    public void EqualBounceCaptureTimeRetainsNonfiniteComparisonState()
    {
        var flight = new ErForceBallFlight(Start, Cameras(), new(.33f));
        for (var i = 0; i <= 77; i++) flight.Observe(Sample(i));
        Assert.Equal(2, flight.Snapshot.Arcs.Count);
        flight.Observe(Sample(78) with { CaptureNs = Start + 75 * Step });
        Assert.True(flight.Active);
        Assert.Equal(2, flight.Snapshot.Arcs.Count);
        var arc = flight.Snapshot.Arcs[^1];
        var result = flight.Query(Start + 78 * Step + 1_000_000);
        Assert.True(float.IsPositiveInfinity(arc.PlanarVelocity.X));
        Assert.True(float.IsPositiveInfinity(arc.PlanarVelocity.Y));
        Assert.True(float.IsPositiveInfinity(result.Position.X));
        Assert.True(float.IsPositiveInfinity(result.Position.Y));
        Assert.True(float.IsPositiveInfinity(result.Velocity.X));
        Assert.True(float.IsPositiveInfinity(result.Velocity.Y));
        Assert.True(float.IsPositiveInfinity(result.Touchdown.X));
        Assert.True(float.IsPositiveInfinity(result.Touchdown.Y));
        Assert.True(float.IsFinite(result.Height));
    }

    /// <summary>弱い指令の線形分類と浮き球指令を同じ発射窓で集約した場合は視覚判定を継続する。</summary>
    [Fact]
    public void MixedWeakAndChipCommandContinuesVisualReconstruction()
    {
        var flight = new ErForceBallFlight(Start, Cameras(), new(.33f));
        for (var i = 0; i <= 13; i++) flight.Observe(Sample(i, power: i == 4 ? .49f : 1));
        Assert.Equal(FlightCommand.Linear | FlightCommand.Chip, flight.Snapshot.Commands);
        Assert.True(flight.Active);
    }

    /// <summary>無指令でも観測から飛行を再構成し、撮影時計が欠ける観測は地上比較へ戻す。</summary>
    [Fact]
    public void FlightCanStartWithoutCommand()
    {
        var f = new ErForceBallFlight(Start, Cameras(), new(.33f));
        for (var i = 0; i <= 13; i++) f.Observe(Sample(i, command: 0, power: 0));
        Assert.True(f.Active);
        f.Observe(Sample(14) with { CaptureNs = null });
        Assert.False(f.Active);
        Assert.Equal(0, f.Snapshot.WindowCount);
    }

    /// <summary>飛行投影の観測受理を350mm未満に限定し、飛行優先と地上の代替選択を確認する。</summary>
    [Fact]
    public void FlightAssociationPrecedesGroundSelection()
    {
        var cameras = Cameras();
        var model = new BallMotionModel(.33f);
        var flight = new ErForceBallFlight(Start, cameras, model);
        var candidate = new ErForceBallGroundCandidate(1, Sample(0), cameras, model);
        for (var i = 0; i <= 20; i++)
        {
            var sample = Sample(i);
            flight.Observe(sample);
            candidate.Enqueue(sample);
            candidate.Apply(sample.SourceNs + 1);
        }
        Assert.True(candidate.IsFlying);
        var when = Sample(21).SourceNs;
        var estimate = flight.Query(when);
        var center = ErForceBallFlightFit.Project(estimate.Position, estimate.Height, cameras.Get(0)).Position;
        var raw = Sample(21);
        Assert.Equal(0, flight.Choose([raw with { Position = center + new BallVector(.349f, 0) }]));
        Assert.Equal(-1, flight.Choose([raw with { Position = center + new BallVector(.351f, 0) }]));
        var ground = candidate.Estimate.Position;
        Assert.Equal(0, candidate.ChooseGroundObservation([raw with { Position = ground }, raw with { Position = center }]));
        Assert.Equal(1, candidate.ChooseObservation([raw with { Position = ground }, raw with { Position = center }]));
        var away = (ground - center).Unit();
        var groundOnly = ground + away * .4f;
        Assert.Equal(-1, flight.Choose([raw with { Position = groundOnly }]));
        Assert.Equal(0, candidate.ChooseObservation([raw with { Position = groundOnly }]));
    }

    /// <summary>カメラ継承後に飛行履歴が独立し、有効飛行は不可視状態を無効にする。</summary>
    [Fact]
    public void FlightAndGroundCloneRemainIndependent()
    {
        var candidate = new ErForceBallGroundCandidate(1, Sample(0), Cameras(), new(.33f));
        for (var i = 0; i <= 19; i++)
        {
            var sample = Sample(i);
            candidate.Enqueue(sample); candidate.Apply(sample.SourceNs + 1);
        }
        var clone = candidate.Duplicate(2, 1);
        Assert.True(clone.IsFlying);
        Assert.False(clone.FeasiblyInvisible);
        Assert.Equal(0, clone.ObservationCount);
        Assert.Equal(0, clone.PendingCount);
        Assert.Equal(candidate.Flight.Arcs, clone.Flight.Arcs);
        var next = Sample(20, camera: 1);
        clone.Enqueue(next); clone.Apply(next.SourceNs + 1);
        Assert.True(candidate.IsFlying);
        Assert.False(clone.IsFlying);
        Assert.NotEqual(candidate.Flight.ShotCount, clone.Flight.ShotCount);
        candidate.CacheCameraDistance(primaryFlying: true);
        Near(candidate.Flight.StartDistance, Assert.IsType<float>(candidate.CameraDistance));
    }

    /// <summary>実セッションで飛行主球は地上空更新を進めず、厳密一秒の寿命を持つ。</summary>
    [Fact]
    public void WorldQueriesKeepFlightAndGroundClocksSeparate()
    {
        var session = new ErForceGroundBallSession(.33f);
        session.UpdateGeometry(Geometry());
        GroundBallWorldSnapshot snapshot = null!;
        for (var i = 0; i <= 24; i++) snapshot = Tick(session, Sample(i));
        Assert.NotNull(snapshot.PrimaryFlight);
        Assert.Null(snapshot.Primary);
        var last = snapshot.Candidates.Single();
        var t = Start + 25 * Step;
        var own = Sample(25) with { SourceNs = t - 3_000_000, CameraId = 0 };
        var other = own with { SourceNs = t - 1_000_000, CameraId = 1 };
        var ownEmpty = Tick(session, own, empty: true);
        var otherEmpty = Tick(session, other, empty: true);
        Assert.Equal(last.EmptyUpdates, ownEmpty.Candidates.Single().EmptyUpdates);
        Assert.Equal(last.EmptyUpdates, otherEmpty.Candidates.Single().EmptyUpdates);
        Assert.NotNull(otherEmpty.PrimaryFlight);
        var atLimit = session.Advance(last.LastNs + 1_000_000_000, _ => [], _ => []);
        Assert.NotNull(atLimit.PrimaryFlight);
        var afterLimit = session.Advance(last.LastNs + 1_000_000_001, _ => [], _ => []);
        Assert.Null(afterLimit.PrimaryFlight);
        Assert.Empty(afterLimit.Candidates);
    }

    /// <summary>有効飛行時も未来の別カメラ待機を子に継承せず、飛行選択と原時刻の観測順を維持する。</summary>
    [Fact]
    public void PendingFutureOtherCameraRetainsFlightAssociation()
    {
        var session=new ErForceGroundBallSession(.33f);
        session.UpdateGeometry(Geometry());
        var direct=new ErForceBallGroundCandidate(1,Sample(0),Cameras(),new(.33f));
        GroundBallWorldSnapshot snapshot=null!;
        for(var i=0;i<=34;i++)
        {
            var sample=Sample(i);
            snapshot=Tick(session,sample);
            direct.Enqueue(sample);
            direct.Apply(sample.SourceNs+1_000_000);
            if(direct.IsFlying) _=direct.QueryFlight(sample.SourceNs+1_000_000);
        }
        Assert.NotNull(snapshot.PrimaryFlight);
        var before=Assert.Single(snapshot.Candidates);
        var future=Sample(36,0);
        var earlier=Sample(35,1);
        direct.Enqueue(future);
        Assert.False(direct.BlocksClockAssociation(earlier.SourceNs,earlier.CameraId));
        direct.Apply(earlier.SourceNs);
        Assert.Equal(-1,direct.ChooseGroundObservation([earlier]));
        Assert.Equal(0,direct.ChooseObservation([earlier]));
        foreach(var sample in new[]{future,earlier})
        {
            var frame=new SSL_DetectionFrame{CameraId=(uint)sample.CameraId,TCapture=sample.CaptureNs!.Value*1e-9,TSent=sample.CaptureNs.Value*1e-9};
            frame.Balls.Add(new SSL_DetectionBall{X=sample.Position.Y*1000,Y=-sample.Position.X*1000,Confidence=1,PixelX=0,PixelY=0});
            session.Enqueue(new SSL_WrapperPacket{Detection=frame},sample.SourceNs,0);
        }
        snapshot=session.Advance(future.SourceNs+1_000_000,_=>[Robot],_=>[Robot],guardCrossCameraClock:true);
        Assert.Equal(0,session.SkippedBackwardsPackets);
        Assert.NotNull(snapshot.PrimaryFlight);
        var parent=snapshot.Candidates.Single(c=>c.CameraId==0);
        var child=snapshot.Candidates.Single(c=>c.CameraId==1);
        Assert.Equal(parent.LineageId,child.LineageId);
        Assert.Equal(1,child.ObservationCount);
        Assert.Equal(1,child.PendingCount);
        Assert.Equal(before.LastAppliedNs,child.LastAppliedNs);
        Assert.Equal(before.Flight.ShotCount,child.Flight.ShotCount);
        Assert.Equal(future.SourceNs,parent.LastAppliedNs);
        Assert.True(child.Flight.Arcs.Count>0);
    }

    /// <summary>軌道の着地時刻と跳ね後の係数は観測済み状態を変えずに計算する。</summary>
    [Fact]
    public void ArcBounceUsesStrictTimeAndModelCoefficients()
    {
        var arc = new FlightArc(new(.3f,.1f), 0, 0, new(2.2f,.7f), 3.5f, 0, 0);
        var model = new BallMotionModel(.33f) { XyDamping = .71f, ZDamping = .57f };
        Assert.False(arc.Ended(arc.Duration));
        Assert.True(arc.Ended(float.BitIncrement(arc.Duration)));
        var next = arc.Bounce(8, model);
        Near(3.5f * .57f, next.VerticalVelocity);
        Near(2.2f * .71f, next.PlanarVelocity.X);
        Assert.Equal(arc.Touchdown, next.Origin);
    }

    /// <summary>固定元との照合に用いた二眼の校正値を作る。</summary>
    private static SSL_GeometryData Geometry()
    {
        var geometry = new SSL_GeometryData();
        geometry.Calib.Add(new SSL_GeometryCameraCalibration { CameraId = 0, DerivedCameraWorldTx = -1000, DerivedCameraWorldTy = 2000, DerivedCameraWorldTz = 3000 });
        geometry.Calib.Add(new SSL_GeometryCameraCalibration { CameraId = 1, DerivedCameraWorldTx = 1400, DerivedCameraWorldTy = -2000, DerivedCameraWorldTz = 3200 });
        return geometry;
    }

    /// <summary>最新校正を登録した共有カメラ状態を作る。</summary>
    private static BallCameraRegistry Cameras()
    {
        var cameras = new BallCameraRegistry(); cameras.Update(Geometry()); return cameras;
    }

    /// <summary>独立に生成した三次元軌道を選択したカメラで地面へ投影して生観測を作る。</summary>
    private static BallObservation Sample(int i, int camera = 0, int command = 2, float power = 1, bool remote = false)
    {
        var elapsed = i * .01 - .04; double x = remote ? 2 : .3, y = remote ? 2 : .1, z = 0, vx = 2.2, vy = .7, vz = 3.5;
        if (elapsed > 0)
        {
            while (elapsed > 2 * vz / 9.81)
            {
                var segment = 2 * vz / 9.81; x += vx * segment; y += vy * segment; elapsed -= segment;
                vx *= .6; vy *= .6; vz *= .7;
            }
            x += vx * elapsed; y += vy * elapsed; z = elapsed * vz - .5 * 9.81 * elapsed * elapsed;
        }
        double cx = camera == 0 ? -2 : 2, cy = camera == 0 ? -1 : 1.4, cz = camera == 0 ? 3 : 3.2;
        var scale = cz / (cz - z);
        var observed = new BallVector((float)(cx + (x - cx) * scale), (float)(cy + (y - cy) * scale));
        var time = Start + i * Step;
        var robot = Robot with { LinearCommand = i <= 6 && (command & 1) != 0, ChipCommand = i <= 6 && (command & 2) != 0, KickPower = power };
        return new(time, time, 0, camera, 0, observed, robot);
    }

    /// <summary>生観測または空フレームを実セッションに渡して周期出力を確定する。</summary>
    private static GroundBallWorldSnapshot Tick(ErForceGroundBallSession session, BallObservation sample, bool empty = false)
    {
        var frame = new SSL_DetectionFrame { CameraId = (uint)sample.CameraId, TCapture = sample.CaptureNs!.Value * 1e-9, TSent = sample.CaptureNs.Value * 1e-9 };
        if (!empty) frame.Balls.Add(new SSL_DetectionBall { X = sample.Position.Y * 1000, Y = -sample.Position.X * 1000, Confidence = 1 });
        session.Enqueue(new SSL_WrapperPacket { Detection = frame }, sample.SourceNs, 0);
        var robot = sample.NearestRobot!.Value;
        return session.Advance(sample.SourceNs + 1_000_000, _ => [robot], _ => [robot]);
    }

    /// <summary>事前に定めた単精度の拡大相対許容で固定元数値を比較する。</summary>
    private static void Near(float expected, float actual) => Assert.True(MathF.Abs(expected - actual) / (1 + MathF.Abs(expected)) <= 2e-5f, $"expected={expected:G9}, actual={actual:G9}");
}
