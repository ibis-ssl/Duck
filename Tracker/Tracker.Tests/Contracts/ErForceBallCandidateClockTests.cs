using Tracker.Core.Balls;

namespace Tracker.Tests.Contracts;

/// <summary>球候補の待ち行列・確定時刻を区別した別カメラ継承の比較境界を確認する。</summary>
public sealed class ErForceBallCandidateClockTests
{
    /// <summary>別カメラだけに未来待機がある場合、固定元と同じ親子FIFO、寿命、信頼度を保持する。</summary>
    [Theory]
    [InlineData(false, 1000)]
    [InlineData(true, 2000)]
    public void OtherCameraFutureQueueDoesNotBlockSafeAssociation(bool existingLocal, int start)
    {
        var session = Session();
        for (var i = 0; i < 3; i++)
        {
            Send(session, 1, start + 10*i, 20*i);
            Advance(session, start + 10*i + 5);
        }

        if (existingLocal)
        {
            Send(session, 0, start + 30, 60);
            Advance(session, start + 32);
        }

        Send(session, 1, start + 40, 80);
        Send(session, 0, start + 35, 70);
        var current = Advance(session, start + 45);
        Assert.Equal(0, session.SkippedBackwardsPackets);
        Assert.Equal(0, session.SkippedBackwardsCandidates);
        Assert.Equal(0, session.SuppressedClockObservations);
        Assert.Equal(1, current.PrimaryId);
        Assert.Equal(1, current.DesiredRobotCamera);
        Assert.Equal(2, current.Candidates.Count);
        var parent = current.Candidates.Single(c => c.CameraId == 1);
        var child = current.Candidates.Single(c => c.CameraId == 0);
        Assert.Equal(parent.LineageId, child.LineageId);
        Assert.Equal(parent.InitialNs, child.InitialNs);
        Assert.Equal(4, parent.ObservationCount);
        Assert.Equal(Ns(start+40), parent.LastAppliedNs);
        Assert.Equal(Ns(start+45), parent.LastNs);
        Assert.Equal(0, parent.PendingCount);
        Assert.Equal(existingLocal?2:1, child.ObservationCount);
        Assert.Equal(Ns(start + (existingLocal?30:20)), child.LastAppliedNs);
        Assert.Equal(Ns(start+35), child.LastNs);
        Assert.Equal(1, child.PendingCount);
        Assert.Equal(existingLocal?0.094557619:0.096079203, child.Confidence, 9);
        Assert.Equal(existingLocal?0.074949619:0.076079203, parent.Confidence, 9);
        // 次のパケットで継承元の未来待機を引き継いでいないこと、子は自身の観測だけを順に適用することを確認。
        Send(session, 0, start+50, 100);
        var next=Advance(session,start+55);
        child=next.Candidates.Single(c=>c.CameraId==0);
        Assert.Equal(Ns(start+35),child.LastAppliedNs);
        Assert.Equal(existingLocal?3:2,child.ObservationCount);
        Assert.Equal(1,child.PendingCount);
        Assert.Equal(0,session.SkippedBackwardsPackets);
    }

    /// <summary>確定未来、生成未来、同カメラ待機未来を比較外とし、照会キャッシュのみ未来で別カメラの受理を妨げない。</summary>
    [Fact]
    public void ClockPredicateSeparatesPendingFromCommittedAndInitialTime()
    {
        var registry=new BallCameraRegistry();
        registry.Update(Geometry());
        var model=new BallMotionModel(.33f);
        var candidate=new ErForceBallGroundCandidate(1,new(Ns(1000),Ns(1000),0,1,1,new(0,0),null),registry,model);
        var observation=new BallObservation(Ns(1040),Ns(1040),0,1,1,new(0,0),null);
        candidate.Enqueue(observation);
        Assert.False(candidate.BlocksClockAssociation(Ns(1035),0));
        Assert.True(candidate.BlocksClockAssociation(Ns(1035),1));
        Assert.True(candidate.BlocksClockAssociation(Ns(999),0));
        candidate.Apply(Ns(1045));
        Assert.True(candidate.BlocksClockAssociation(Ns(1035),0));
        Assert.False(candidate.BlocksClockAssociation(Ns(1040),0));
    }

    /// <summary>確定未来の他カメラ候補が存在する部分比較で、正常同カメラの受理は維持し、未知の継承・新規生成を保留する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommittedFutureIsPartialAndOnlySafeLocalCanBeUpdated(bool existingLocal)
    {
        var session=Session();
        for(var i=0;i<3;i++)
        {
            Send(session,1,1000+10*i,20*i);
            Advance(session,1005+10*i);
        }

        if(existingLocal)
        {
            Send(session,0,1030,60);
            Advance(session,1032);
        }

        Send(session,1,1040,80);
        Advance(session,1045);
        Send(session,0,1035,70);
        var current=Advance(session,1050);
        Assert.Equal(1,session.SkippedBackwardsPackets);
        Assert.Equal(1,session.SkippedBackwardsCandidates);
        Assert.Equal(existingLocal?0:1,session.SuppressedClockObservations);
        Assert.Equal(existingLocal?2:1,current.Candidates.Count);
        var future=current.Candidates.Single(c=>c.CameraId==1);
        Assert.Equal(Ns(1040),future.LastAppliedNs);
        Assert.Equal(4,future.ObservationCount);
        if(existingLocal)
        {
            var local=current.Candidates.Single(c=>c.CameraId==0);
            Assert.Equal(2,local.ObservationCount);
            Assert.Equal(1,local.PendingCount);
            Assert.Equal(Ns(1035),local.LastNs);
        }
    }

    /// <summary>二眼の比較校正を生成する。</summary>
    private static SSL_GeometryData Geometry()
    {
        var geometry=new SSL_GeometryData();
        geometry.Calib.Add(new SSL_GeometryCameraCalibration{CameraId=0,DerivedCameraWorldTx=0,DerivedCameraWorldTy=-2000,DerivedCameraWorldTz=2000,FocalLength=900});
        geometry.Calib.Add(new SSL_GeometryCameraCalibration{CameraId=1,DerivedCameraWorldTx=0,DerivedCameraWorldTy=2000,DerivedCameraWorldTz=2000,FocalLength=900});
        return geometry;
    }

    /// <summary>無接触地上球の比較用セッションを起動する。</summary>
    private static ErForceGroundBallSession Session()
    {
        var session=new ErForceGroundBallSession(.33f);
        session.UpdateGeometry(Geometry());
        return session;
    }

    /// <summary>試験時刻のミリ秒をナノ秒へ変換する。</summary>
    private static long Ns(long ms)=>ms*1_000_000;

    /// <summary>内部X軸に沿う生球観測を受信順の待ち行列へ入力する。</summary>
    private static void Send(ErForceGroundBallSession session,int camera,long ms,float xMm)
    {
        var frame=new SSL_DetectionFrame{CameraId=(uint)camera,FrameNumber=(uint)ms,TCapture=ms/1000d,TSent=ms/1000d};
        frame.Balls.Add(new SSL_DetectionBall{X=0,Y=-xMm,Confidence=1,PixelX=0,PixelY=0});
        session.Enqueue(new SSL_WrapperPacket{Detection=frame},Ns(ms),0);
    }

    /// <summary>実際の比較世界と同じ時計境界で無接触の球候補を確定する。</summary>
    private static GroundBallWorldSnapshot Advance(ErForceGroundBallSession session,int ms)
        =>session.Advance(Ns(ms),_=>[],_=>[],guardCrossCameraClock:true);
}
