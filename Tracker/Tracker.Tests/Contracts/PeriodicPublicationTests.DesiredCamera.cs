using static Tracker.Tests.Contracts.TrackerContractTestData;

namespace Tracker.Tests.Contracts;

public sealed partial class PeriodicPublicationTests
{
    /// <summary>一意に球を追跡するカメラを変えると、同じ観測列でもそのカメラの成熟機体候補を照会する。</summary>
    [Fact]
    public void PeriodicChoosesStableRobotCandidateFromPrimaryBallCamera()
    {
        var cam0 = Create(true);
        var cam1 = Create(true);
        for (var i = 0; i < 100; i++)
        {
            var camera = (uint)(i % 2);
            SendCameraPreferenceObservation(cam0, i, camera, 0);
            SendCameraPreferenceObservation(cam1, i, camera, 1);
        }

        var zero = Assert.Single(cam0.Output.Frames[^1].Robots);
        var one = Assert.Single(cam1.Output.Frames[^1].Robots);
        Assert.Single(cam0.Output.Frames[^1].Balls);
        Assert.Single(cam1.Output.Frames[^1].Balls);
        Assert.Equal(cam0.Output.Frames[^1].Timestamp, cam1.Output.Frames[^1].Timestamp);
        Assert.InRange(zero.Pos.X, 1.005f, 1.006f);
        Assert.InRange(one.Pos.X, 1.097f, 1.098f);
        Assert.InRange(one.Vel.X, 1.022f, 1.023f);
    }

    /// <summary>球の失効後も希望カメラを保持し、候補が失効したら通常の候補へ戻る。</summary>
    [Fact]
    public void PeriodicCameraPreferenceSurvivesBallLossAndFallsBackOnRobotLoss()
    {
        var preferred = Create(true);
        var withoutBall = Create(true);
        for (var i = 0; i < 215; i++)
        {
            var camera = (uint)(i % 2);
            SendCameraPreferenceObservation(preferred, i, camera, i < 100 ? 1 : null);
            SendCameraPreferenceObservation(withoutBall, i, camera, null);
        }

        Assert.Empty(preferred.Output.Frames[^1].Balls);
        Assert.InRange(Assert.Single(preferred.Output.Frames[^1].Robots).Pos.X
            - Assert.Single(withoutBall.Output.Frames[^1].Robots).Pos.X, .09f, .094f);

        for (var i = 215; i < 260; i++)
        {
            SendCameraPreferenceObservation(preferred, i, 0, null);
            SendCameraPreferenceObservation(withoutBall, i, 0, null);
        }
        Assert.Equal(Assert.Single(withoutBall.Output.Frames[^1].Robots),
            Assert.Single(preferred.Output.Frames[^1].Robots));

        for (var i = 260; i < 460; i++)
        {
            var camera = (uint)(i % 2);
            SendCameraPreferenceObservation(preferred, i, camera, i < 360 ? 1 : 0);
            SendCameraPreferenceObservation(withoutBall, i, camera, null);
            if (i == 359)
                Assert.InRange(Assert.Single(preferred.Output.Frames[^1].Robots).Pos.X
                    - Assert.Single(withoutBall.Output.Frames[^1].Robots).Pos.X, .09f, .094f);
        }
        Assert.Equal(Assert.Single(withoutBall.Output.Frames[^1].Robots),
            Assert.Single(preferred.Output.Frames[^1].Robots));
    }

    /// <summary>主球に複数のカメラが寄与する時、直前の希望先を維持する。</summary>
    // 撮影順で一意になる100番の観測で0に変更し、続く101番は両カメラが寄与する。
    [Fact]
    public void PeriodicKeepsCameraPreferenceWhenPrimaryBallHasTwoSources()
    {
        var ambiguous = Create(true);
        var cameraZero = Create(true);
        for (var i = 0; i < 102; i++)
        {
            var camera = (uint)(i % 2);
            SendCameraPreferenceObservation(ambiguous, i, camera, i < 100 ? 1 : null, bothCameras: i >= 100);
            SendCameraPreferenceObservation(cameraZero, i, camera, 0);
        }
        var ball = Assert.Single(ambiguous.Store.GetSnapshot().LatestFrame!.Balls);
        Assert.Equal(new uint[] { 0, 1 }, ball.SourceCameraIds);
        Assert.Equal(Assert.Single(cameraZero.Output.Frames[^1].Robots),
            Assert.Single(ambiguous.Output.Frames[^1].Robots));
    }

    private static void SendCameraPreferenceObservation(
        (Tracker.Core.TrackerCoordinator Coordinator, Sink Output, Tracker.Core.TrackedSnapshotStore Store, Clock Clock) run,
        int frame, uint camera, int? ballCamera, bool bothCameras = false)
    {
        var captureMs = 10_000 + frame * 10;
        var received = DateTimeOffset.UnixEpoch.AddMilliseconds(captureMs + 10);
        run.Clock.At(received);
        var packet = CreateDetectionPacket((uint)frame, camera,
            balls: bothCameras || camera == ballCamera ? [CreateBall(0, 1500)] : [],
            robotsYellow: [CreateRobot(8, frame * 10 + (camera == 1 ? 100 : 0))],
            captureTimeSeconds: captureMs / 1000d, sentTimeSeconds: (captureMs + 10) / 1000d);
        run.Coordinator.ProcessPacket(packet, received);
        run.Coordinator.PublishPeriodic();
    }
}
