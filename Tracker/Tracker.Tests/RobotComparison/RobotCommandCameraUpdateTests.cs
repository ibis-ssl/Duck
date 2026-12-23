using Tracker.Core;

namespace Tracker.Tests;

/// <summary>カメラ到着ごとの再計算と自チーム指令を組み合わせ、初検出・後着・履歴確定を調べる。</summary>
public sealed class RobotCommandCameraUpdateTests
{
    private static readonly TrackerEngineSettings Live = new() { PublishOnCameraArrival = true, ReorderWindowNs = 10_000_000 };

    /// <summary>最初に見えた機体への指令が後着でも確定後でも一度だけ効き、通知は公開した出力ごとに一度になる。</summary>
    [Fact]
    public void QueuedCommandsSurviveLateCameraAndSettlementWithoutDoubleCounting()
    {
        var accepted = new List<long>();
        var origins = new List<long>();
        var engine = new TrackerEngine(TrackerTeam.Blue)
        {
            OnRobotObservation = sample => accepted.Add(sample.SourceNs),
            OnRobotOutputCamera = robot => origins.Add(robot.At),
        };
        Observe(engine, 100, true);
        Assert.False(engine.TryQueueRobotVelocity(TrackerTeam.Yellow, 0, 100_000_000, 1000, 0));
        Assert.False(engine.TryQueueRobotVelocity(TrackerTeam.Blue, 3, 100_000_000, 1000, 0));
        Assert.True(engine.TryQueueRobotVelocity(TrackerTeam.Blue, 0, 100_000_000, 1000, 0));
        Assert.True(engine.TryQueueRobotVelocity(TrackerTeam.Blue, 0, 110_000_000, 0, 0));
        var early = Assert.Single(Observe(engine, 105, false).Robots);
        Assert.Equal(0.05, early.XMm, 5);
        Assert.Equal(20.0, early.VXMmPerS, 5);
        var corrected = Assert.Single(Observe(engine, 102, false, camera: 1).Robots);
        Assert.Equal(early.XMm, corrected.XMm, 5);
        Assert.Equal(early.VXMmPerS, corrected.VXMmPerS, 5);
        var settled = Assert.Single(Observe(engine, 115, false).Robots);
        Assert.Equal(0.35, settled.XMm, 5);
        Assert.Equal(20.0, settled.VXMmPerS, 5);
        Assert.False(engine.TryQueueRobotVelocity(TrackerTeam.Blue, 0, 114_000_000, 1000, 0));
        Assert.True(engine.TryQueueRobotVelocity(TrackerTeam.Blue, 0, 115_000_000, 1000, 0));
        Assert.Equal(new long[] { 100_000_000 }, accepted);
        Assert.Equal(new long[] { 100_000_000, 105_000_000, 105_000_000, 115_000_000 }, origins);
    }

    /// <summary>長い欠測で機体が消えた後、同じ番号で再検出しても旧機体に予約した未来の指令は復元しない。</summary>
    [Fact]
    public void ReturnedIdDoesNotInheritACommandFromItsFormerTrack()
    {
        var engine = new TrackerEngine(TrackerTeam.Blue);
        Observe(engine, 100, true);
        Assert.True(engine.TryQueueRobotVelocity(TrackerTeam.Blue, 0, 340_000_000, 1000, 0));
        Assert.Empty(Observe(engine, 310, false).Robots);
        Assert.False(engine.TryQueueRobotVelocity(TrackerTeam.Blue, 0, 340_000_000, 1000, 0));
        Observe(engine, 335, true);
        var robot = Assert.Single(Observe(engine, 345, false).Robots);
        Assert.Equal(0, robot.XMm);
        Assert.Equal(0, robot.VXMmPerS);
    }

    private static TrackerFrame Observe(TrackerEngine engine, int ms, bool seen, uint camera = 0)
    {
        var detection = new SSL_DetectionFrame { CameraId = camera, TCapture = ms / 1000d, TSent = ms / 1000d };
        if (seen) detection.RobotsBlue.Add(new SSL_DetectionRobot { RobotId = 0, X = 0, Y = 0, Orientation = 0, Confidence = 1 });
        return Assert.Single(engine.Update(new SSL_WrapperPacket { Detection = detection }, Live).CommittedFrames);
    }
}
