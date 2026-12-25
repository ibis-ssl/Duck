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

        void Send(uint camera, uint robot, int captureMs, int receptionMs, int delayMs)
        {
            var capture = 4 + captureMs / 1000d;
            clock.At(DateTimeOffset.UnixEpoch.AddMilliseconds(receptionMs));
            tracker.ProcessPacket(CreateDetectionPacket(robot, camera, robotsYellow: [CreateRobot(robot)],
                captureTimeSeconds: capture, sentTimeSeconds: capture + delayMs / 1000d), clock.GetUtcNow());
        }
    }
}
