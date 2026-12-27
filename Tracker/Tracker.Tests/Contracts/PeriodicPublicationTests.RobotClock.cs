using Tracker.Core;
using static Tracker.Tests.Contracts.TrackerContractTestData;

namespace Tracker.Tests.Contracts;

public sealed partial class PeriodicPublicationTests
{
    /// <summary>周期出力の速度を、受信時刻から処理時間を引いた観測列で駆動した参照エンジンと照合する。</summary>
    [Fact]
    public void PeriodicRobotVelocityUsesReceptionMinusVisionProcessingTime()
    {
        var (tracker, output, _, clock) = Create(true);
        var reference = Create(false);
        float? oldVelocity = null;
        var old = Create(false);
        for (uint i = 0; i < 16; i++)
        {
            var capture = 4 + i * .02;
            var processing = (i % 2 == 0 ? 10 : 15) / 1000d;
            var reception = 123 + capture + processing + (i % 3) * .004;
            var pos = 13 * i + i * i;
            var packet = CreateDetectionPacket(i, balls: [CreateBall(pos)], robotsYellow: [CreateRobot(3, pos)],
                captureTimeSeconds: capture, sentTimeSeconds: capture + processing);
            clock.At(DateTimeOffset.UnixEpoch.AddTicks((long)Math.Round(reception * TimeSpan.TicksPerSecond)));
            var result = tracker.ProcessPacket(packet, clock.GetUtcNow(), monotonicReceivedTimestamp: clock.GetTimestamp());
            tracker.PublishPeriodic();

            // 単調時計から得た受信時刻で C++ の sourceTime = R − (S − P) を直接計算する。
            var observed = reception - processing;
            var expectedPacket = CreateDetectionPacket(i, robotsYellow: [CreateRobot(3, pos)],
                captureTimeSeconds: observed, sentTimeSeconds: observed);
            reference.Coordinator.ProcessPacket(expectedPacket, clock.GetUtcNow());
            old.Coordinator.ProcessPacket(packet, clock.GetUtcNow());
            var expected = Assert.Single(reference.Output.Frames[^1].Robots);
            var actual = Assert.Single(output.Frames[^1].Robots);
            Assert.InRange(Math.Abs(actual.Vel.X - expected.Vel.X), 0, 0.00001);
            var snapshot = Assert.Single(result.CommittedFrames);
            Assert.Equal((long)Math.Round(capture * 1e9), snapshot.DataTimestampNs);
            Assert.Equal(Assert.Single(old.Output.Frames[^1].Robots).Vel.X, (float)(Assert.Single(snapshot.Robots).VXMmPerS / 1000), 6);
            oldVelocity = Assert.Single(old.Output.Frames[^1].Robots).Vel.X;
        }
        Assert.True(Math.Abs(Assert.Single(output.Frames[^1].Robots).Vel.X - oldVelocity!.Value) > .001);
    }

    /// <summary>同じカメラの復元時刻が同値または逆行した観測だけを飛ばし、別カメラの観測は受け付ける。</summary>
    [Theory]
    [InlineData(20)]
    [InlineData(30)]
    public void PeriodicRobotClockRejectsStaleInputPerCamera(int processingMs)
    {
        var (tracker, output, _, clock) = Create(true);
        Send(0, 1, 10, 200, 10);
        Send(0, 2, 11, 210, processingMs);
        Send(1, 3, 12, 211, processingMs);
        tracker.PublishPeriodic();
        var ids = output.Frames[^1].Robots.Select(r => r.RobotId.Id).Order().ToArray();
        Assert.Equal(new uint[] { 1, 3 }, ids);
        if (processingMs == 30)
            Assert.Equal(0f, output.Frames[^1].Robots.Single(r => r.RobotId.Id == 1).Pos.X);

        void Send(uint camera, uint robot, int captureMs, int receptionMs, int delayMs)
        {
            var capture = 4 + captureMs / 1000d;
            clock.At(DateTimeOffset.UnixEpoch.AddMilliseconds(receptionMs));
            tracker.ProcessPacket(CreateDetectionPacket(robot, camera,
                robotsYellow: camera == 1 ? [CreateRobot(robot), CreateRobot(1, 200)] : [CreateRobot(robot)],
                captureTimeSeconds: capture, sentTimeSeconds: capture + delayMs / 1000d), clock.GetUtcNow());
        }
    }

    /// <summary>別カメラから遅れて届いた同じ機体の観測で、先行カメラの軌道を巻き戻さない。</summary>
    [Theory]
    [InlineData(250)]
    [InlineData(650)]
    public void DelayedCameraDoesNotEraseMovingRobot(int delayMs)
    {
        var live = Create(true);
        var control = Create(true);
        for (var i = 0; i < 36; i++)
            Send(0, 10_000 + i * 20, 10_010 + i * 20);

        Send(1, 10_719 - delayMs, 10_719, late: true);
        Send(0, 10_720, 10_730);
        var expected = Assert.Single(control.Output.Frames[^1].Robots);
        var actual = Assert.Single(live.Output.Frames[^1].Robots);
        Assert.Equal(expected.Pos.X, actual.Pos.X);
        Assert.Equal(expected.Vel.X, actual.Vel.X);

        void Send(uint camera, int captureMs, int receiveMs, bool late = false)
        {
            var packet = CreateDetectionPacket((uint)receiveMs, camera,
                robotsYellow: [CreateRobot(8, (captureMs - 10_000) * .15f)],
                captureTimeSeconds: captureMs / 1000d, sentTimeSeconds: receiveMs / 1000d);
            foreach (var run in new[] { live, control })
            {
                run.Clock.At(DateTimeOffset.UnixEpoch.AddMilliseconds(receiveMs));
                if (!late || ReferenceEquals(run.Coordinator, live.Coordinator))
                    run.Coordinator.ProcessPacket(packet, run.Clock.GetUtcNow());
                run.Coordinator.PublishPeriodic();
            }
        }
    }

    /// <summary>失効時刻を過ぎてから届いた観測は以前の候補を再使用せず、5回の再検出で再公開する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PeriodicRobotDoesNotReuseExpiredCandidate(bool publishDuringGap)
    {
        var (tracker, output, _, clock) = Create(true);
        for (var i = 0; i < 36; i++) Send(10_000 + i * 20, 10_010 + i * 20);

        if (publishDuringGap)
        {
            clock.At(DateTimeOffset.UnixEpoch.AddMilliseconds(11_709));
            tracker.PublishPeriodic();
            Assert.Empty(output.Frames[^1].Robots);
        }
        Send(11_610, 11_719);
        Assert.Empty(output.Frames[^1].Robots);
        for (var i = 1; i <= 4; i++)
        {
            Send(11_709 + 20 * i, 11_719 + 20 * i);
            if (i < 4) Assert.Empty(output.Frames[^1].Robots);
        }
        Assert.Single(output.Frames[^1].Robots);

        void Send(int captureMs, int receiveMs)
        {
            clock.At(DateTimeOffset.UnixEpoch.AddMilliseconds(receiveMs));
            tracker.ProcessPacket(CreateDetectionPacket((uint)receiveMs, robotsYellow:
                [CreateRobot(8, (captureMs - 10_000) * .15f)], captureTimeSeconds: captureMs / 1000d,
                sentTimeSeconds: receiveMs / 1000d), clock.GetUtcNow());
            tracker.PublishPeriodic();
        }
    }

    /// <summary>受信後に同じパケットや検出を使い回しても、周期側は受信時の両チームの観測を使う。</summary>
    [Fact]
    public void PeriodicQueuedRobotsOwnTheirReceivedDetections()
    {
        var live = Create(true);
        var reference = Create(true);
        var packet = CreateDetectionPacket(0);
        for (var i = 0; i < 25; i++)
        {
            var capture = 10 + i * .02;
            packet.Detection.FrameNumber = (uint)i;
            packet.Detection.TCapture = capture;
            packet.Detection.TSent = capture + .01;
            packet.Detection.RobotsYellow.Clear();
            packet.Detection.RobotsBlue.Clear();
            packet.Detection.RobotsYellow.Add(CreateRobot(8, 3 * i));
            packet.Detection.RobotsBlue.Add(CreateRobot(3, 1000 - 5 * i));
            var time = Receive(capture);
            live.Clock.At(time);
            reference.Clock.At(time);
            live.Coordinator.ProcessPacket(packet, time);
            reference.Coordinator.ProcessPacket(packet.Clone(), time);

            packet.Detection.RobotsYellow[0].X = 9999;
            packet.Detection.RobotsBlue[0].Orientation = 3;
            if (i % 2 == 1)
            {
                packet.Detection.RobotsYellow.Clear();
                packet.Detection.RobotsBlue.Clear();
            }

            live.Coordinator.PublishPeriodic();
            reference.Coordinator.PublishPeriodic();
            Assert.Equal(2, live.Output.Frames[^1].Robots.Count);
            Assert.Equal(reference.Output.Frames[^1], live.Output.Frames[^1]);
        }
    }
}
