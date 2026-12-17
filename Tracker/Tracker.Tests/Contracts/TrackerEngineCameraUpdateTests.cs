using Tracker.Core;
using static Tracker.Tests.Contracts.TrackerContractTestData;

namespace Tracker.Tests.Contracts;

/// <summary>先着時の予測と後着時の補正を、撮影順に一度ずつ計算した場合と照合する。</summary>
public sealed class TrackerEngineCameraUpdateTests
{
    private static readonly TrackerEngineSettings Live = new()
    {
        PublishOnCameraArrival = true,
        ReorderWindowNs = 10_000_000,
        MergeWindowNs = 20_000_000,
    };

    /// <summary>片側の未着時は直前の追跡状態から予測する。揃った後の位置・速度・球は一括処理と一致する。</summary>
    /// <param name="first">同じ撮影時刻で先に到着するカメラ番号。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FirstCameraPredictsAndSecondMatchesOneCombinedUpdate(int first)
    {
        var live = new TrackerEngine();
        var paired = new TrackerEngine();
        var wait = new TrackerEngineSettings { ReorderWindowNs = 1 };
        var flush = new TrackerEngineSettings();
        TrackerFrame? previous = null;
        for (var i = 0; i < 80; i++)
        {
            var x = i < 30 ? i * 12 : i < 45 ? 360 : 360 - (i - 45) * 12;
            var a = Packet(i * 16, first, x);
            var b = Packet(i * 16, 1 - first, x + 2);
            Assert.Empty(paired.Update(a, wait).CommittedFrames);
            var expected = Assert.Single(paired.Update(b, flush).CommittedFrames);

            var early = Output(live, a);
            Assert.Equal((uint)(2 * i + 1), early.FrameNumber);
            Assert.Equal((uint)first, Assert.Single(early.SourceDetections).CameraId);
            if (i == 20)
            {
                var id = (uint)(2 - first);
                var before = Assert.Single(previous!.Robots, robot => robot.RobotId == id);
                var predicted = Assert.Single(early.Robots, robot => robot.RobotId == id);
                Assert.True(predicted.XMm > before.XMm);
            }
            var corrected = Output(live, b);
            Assert.Equal((uint)(2 * i + 2), corrected.FrameNumber);
            Assert.Equal(early.DataTimestampNs, corrected.DataTimestampNs);
            Assert.Equal((uint)(1 - first), Assert.Single(corrected.SourceDetections).CameraId);
            SamePacket(expected, corrected);
            previous = corrected;
        }
    }

    /// <summary>撮影時刻が異なる入力の到着順が逆でも、期限内の観測を反映し、外部の時刻を巻き戻さない。</summary>
    [Fact]
    public void DelayedCameraCorrectsTheNewestTimestampWithoutMovingTimeBackwards()
    {
        var live = new TrackerEngine();
        var ordered = new TrackerEngine();
        for (var i = 0; i < 20; i++)
        {
            var a = Packet(16 * i + 7, 0, 10 * i);
            var b = Packet(16 * i, 1, 15 * i);
            var early = Output(live, a);
            var corrected = Output(live, b);
            Assert.Equal(early.DataTimestampNs, corrected.DataTimestampNs);
            Assert.Equal(2, corrected.Robots.Count);
            Assert.Single(ordered.Update(b, new()).CommittedFrames);
            SamePacket(Assert.Single(ordered.Update(a, new()).CommittedFrames), corrected);
        }
    }

    /// <summary>欠落時には残ったカメラだけで更新を続け、長く見えていない機体を消す。再検出時は新しい位置を使う。</summary>
    [Fact]
    public void MissingCameraDoesNotFreezeOutputOrKeepAStaleRobotAlive()
    {
        var engine = new TrackerEngine();
        for (var i = 0; i < 12; i++)
        {
            Output(engine, Packet(i * 16, 0, i));
            Output(engine, Packet(i * 16, 1, i));
        }
        var missing = Output(engine, Packet(192, 0, 12));
        Assert.Equal(2, missing.Robots.Count);
        for (var i = 13; i <= 80; i++)
        {
            missing = Output(engine, Packet(i * 16, 0, i));
        }
        Assert.Equal(1u, Assert.Single(missing.Robots).RobotId);
        for (var i = 81; i <= 86; i++)
        {
            missing = Output(engine, Packet(i * 16, 1, 2000));
        }
        Assert.Equal(2000, Assert.Single(missing.Robots, robot => robot.RobotId == 2).XMm, 3);
    }

    /// <summary>同じカメラの重複と期限超過は配信しない。期限ちょうどは補正対象に含む。</summary>
    [Fact]
    public void RejectsDuplicatesAndOldObservationsWithoutConsumingAnOutputNumber()
    {
        var engine = new TrackerEngine();
        Output(engine, Packet(20, 0, 1));
        foreach (var rejected in new[] { Packet(20, 0, 4000), Packet(9, 1, 4000) })
        {
            var result = engine.Update(rejected, Live);
            Assert.Equal(1, result.Diagnostics.LatePacketDropCount);
            Assert.Empty(result.CommittedFrames);
            Assert.Empty(result.EmittedEvents);
        }
        var latest = Output(engine, Packet(10, 1, 5));
        Assert.Equal(2u, latest.FrameNumber);
        Assert.Equal(1_020_000_000, latest.DataTimestampNs);
        Assert.All(latest.Robots, robot => Assert.InRange(robot.XMm, 0, 10));
        Assert.Empty(engine.Update(null, Live).CommittedFrames);
    }

    /// <summary>領域の大きな変更で補正用の履歴を破棄し、変更前と同じ撮影を再採用しない。</summary>
    [Fact]
    public void GeometryResetDropsOpenCameraHistory()
    {
        var engine = new TrackerEngine();
        engine.Update(CreateGeometryPacket(), Live);
        Output(engine, Packet(0, 1, 100));
        var reset = engine.Update(CreateGeometryPacket(fieldLength: 9000), Live);
        Assert.Contains(reset.EmittedEvents, e => e.Kind == TrackerEventKind.GeometryReset);
        Assert.Empty(engine.Update(Packet(0, 0, 0), Live).CommittedFrames);
        var next = Output(engine, Packet(16, 0, 50));
        Assert.Equal(2u, next.FrameNumber);
        Assert.Equal(1u, Assert.Single(next.Robots).RobotId);
    }

    /// <summary>同じ撮影の後着で接触やキックを二重通知しない。補正した位置の出力は省略しない。</summary>
    [Fact]
    public void ACorrectionDoesNotReportTheSameKickTwice()
    {
        var engine = new TrackerEngine();
        var contact = engine.Update(CreateDetectionPacket(1, 0, balls: [CreateBall(0, 0)],
            robotsYellow: [CreateRobot(4, 80, 0)], captureTimeSeconds: 1), Live);
        Assert.Contains(contact.EmittedEvents, e => e.Kind == TrackerEventKind.ContactChanged);
        var supplement = engine.Update(CreateDetectionPacket(1, 1, balls: [CreateBall(0, 0)],
            robotsYellow: [CreateRobot(4, 80, 0)], captureTimeSeconds: 1), Live);
        Assert.Equal(TrackerEventKind.WorldFrameCommitted, Assert.Single(supplement.EmittedEvents).Kind);

        var kick = engine.Update(CreateDetectionPacket(2, 0, balls: [CreateBall(110, 0)], captureTimeSeconds: 1.1), Live);
        Assert.Contains(kick.EmittedEvents, e => e.Kind == TrackerEventKind.KickDetected);
        var corrected = engine.Update(CreateDetectionPacket(2, 1, balls: [CreateBall(110, 0)], captureTimeSeconds: 1.1), Live);
        Assert.Equal(TrackerEventKind.WorldFrameCommitted, Assert.Single(corrected.EmittedEvents).Kind);
        Assert.NotNull(Assert.Single(corrected.CommittedFrames).KickedBall);
    }

    /// <summary>後着を許す時間幅を広く指定しても、保持上限で確定した撮影を再処理しない。</summary>
    [Fact]
    public void RejectsObservationsEvictedByTheReplayBound()
    {
        var engine = new TrackerEngine();
        var wide = new TrackerEngineSettings { PublishOnCameraArrival = true, ReorderWindowNs = 1_000_000_000 };
        for (var i = 0; i <= 64; i++)
        {
            Assert.Single(engine.Update(Packet(i, 0, i), wide).CommittedFrames);
        }
        var expired = engine.Update(Packet(0, 1, 999), wide);
        Assert.Empty(expired.CommittedFrames);
        Assert.Equal(1, expired.Diagnostics.LatePacketDropCount);
        var recent = Assert.Single(engine.Update(Packet(64, 1, 5), wide).CommittedFrames);
        Assert.Equal(66u, recent.FrameNumber);
        Assert.Equal(1_064_000_000, recent.DataTimestampNs);
    }

    /// <summary>出力方式の切り替え前に受理した観測を、切り替え後の配信に混ぜない。</summary>
    [Fact]
    public void SwitchingOutOfCameraUpdatesKeepsThePreviousCutoff()
    {
        var engine = new TrackerEngine();
        Output(engine, Packet(0, 1, 5));
        var batch = new TrackerEngineSettings { ReorderWindowNs = 1 };
        Assert.Empty(engine.Update(Packet(0, 0, 10), batch).CommittedFrames);
        Assert.Empty(engine.Update(Packet(16, 0, 20), batch).CommittedFrames);
        var next = Assert.Single(engine.Update(Packet(32, 0, 30), batch).CommittedFrames);
        Assert.Equal(1_016_000_000, next.DataTimestampNs);
        Assert.Equal(1u, Assert.Single(next.Robots).RobotId);
        var request = new TrackerProfileSwitchRequest
        {
            RequestVersion = 1, ProfileName = "sim", ResolvedBaseSettings = Live,
        };
        var reset = engine.Update(Packet(48, 1, 10), batch, request);
        Assert.Equal(TrackerEventKind.ProfileSwitched, reset.EmittedEvents[0].Kind);
        Assert.Equal(2u, Assert.Single(Assert.Single(reset.CommittedFrames).Robots).RobotId);
    }

    /// <summary>呼び出し側が受信したデータを再利用しても、補正に使う先着側の観測が書き換わらない。</summary>
    [Fact]
    public void LaterPacketReuseCannotRewriteEarlierMeasurements()
    {
        var actual = new TrackerEngine();
        var expected = new TrackerEngine();
        var first = Packet(0, 0, 200);
        Output(actual, first);
        Output(expected, first.Clone());
        first.Detection.RobotsBlue[0].X = 4000;
        first.Detection.Balls[0].X = 4000;
        var second = Packet(0, 1, 202);
        SamePacket(Output(expected, second), Output(actual, second));
    }

    private static TrackerFrame Output(TrackerEngine engine, SSL_WrapperPacket packet)
    {
        var result = engine.Update(packet, Live);
        Assert.Equal(0, result.Diagnostics.LatePacketDropCount);
        var output = Assert.Single(result.CommittedFrames);
        Assert.Equal(output.FrameNumber, Assert.Single(result.EmittedEvents,
            e => e.Kind == TrackerEventKind.WorldFrameCommitted).FrameNumber);
        return output;
    }

    private static SSL_WrapperPacket Packet(int milliseconds, int camera, float x) =>
        CreateDetectionPacket((uint)(milliseconds + 1), (uint)camera,
            balls: [CreateBall(x, 800)], robotsBlue: [CreateRobot((uint)(camera + 1), x, camera * 400)],
            captureTimeSeconds: 1 + milliseconds / 1000.0);

    private static void SamePacket(TrackerFrame expected, TrackerFrame actual)
    {
        var writer = new TrackerPacketGenerator("ibis", "ibis");
        var packet = writer.Generate(actual);
        packet.TrackedFrame.FrameNumber = expected.FrameNumber;
        Assert.Equal(writer.Generate(expected), packet);
    }
}
