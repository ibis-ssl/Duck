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
        // 球は同じ時間幅で統合し、機体は逆順補正を通さない単独計算とも照合する。
        var immediate = new TrackerEngine();
        var perShot = new TrackerEngineSettings { PublishOnCameraArrival = true };
        for (var i = 0; i < 20; i++)
        {
            var a = Packet(16 * i + 7, 0, 10 * i);
            var b = Packet(16 * i, 1, 15 * i);
            var early = Output(live, a);
            var corrected = Output(live, b);
            Assert.Equal(early.DataTimestampNs, corrected.DataTimestampNs);
            Assert.Equal(2, corrected.Robots.Count);
            Output(ordered, b);
            SamePacket(Output(ordered, a), corrected);
            immediate.Update(b, perShot);
            var robotReference = Assert.Single(immediate.Update(a, perShot).CommittedFrames);
            var writer = new TrackerPacketGenerator("ibis", "ibis");
            Assert.Equal(writer.Generate(robotReference).TrackedFrame.Robots, writer.Generate(corrected).TrackedFrame.Robots);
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

    /// <summary>片側だけの遠方誤検出で主球を替えず、二台の一致または単眼での再観測なら実際の再配置に追従する。</summary>
    /// <param name="pair">移動後に二台目も同じ場所で球を観測するか。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARemoteOutlierCannotStealThePrimaryBallButPlacementIsAccepted(bool pair)
    {
        var engine = new TrackerEngine();
        var writer = new TrackerPacketGenerator("ibis", "ibis");
        for (uint i = 0; i < 11; i++)
        {
            var t = 1 + 0.016 * i;
            var a = Output(engine, CreateDetectionPacket(i, 0,
                balls: [CreateBall(i == 4 ? 3000 : i >= 7 ? -3000 : 0)], captureTimeSeconds: t));
            if (i < 7)
            {
                Assert.Equal(1, a.PrimaryBallTrackId);
                Assert.Equal(0f, writer.Generate(a).TrackedFrame.Balls[0].Pos.X);
            }
            if (i < 7 || pair)
            {
                var b = Output(engine, CreateDetectionPacket(i, 1,
                    balls: [CreateBall(i >= 7 ? -3000 : 0)], captureTimeSeconds: t));
                Assert.Equal(i >= 7 ? -3f : 0f, writer.Generate(b).TrackedFrame.Balls[0].Pos.X);
            }
            if (i >= 7)
            {
                // 単眼では二回目（i = 8）の組に別カメラが加われなくなる 20 ms 超まで待つ。
                var moved = i >= (pair ? 8 : 10);
                Assert.Equal(moved ? -3f : 0f, writer.Generate(a).TrackedFrame.Balls[0].Pos.X);
            }
        }
    }

    /// <summary>別カメラが後から訂正できる撮影は、単眼での再配置を裏付ける二度目の証拠にしない。</summary>
    /// <param name="warmup">二台で静止球を観測してから外れ値を与えるまでの組数。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void ASecondObservationIsNotEvidenceUntilItsGroupCloses(int warmup)
    {
        var engine = new TrackerEngine();
        var writer = new TrackerPacketGenerator("ibis", "ibis");
        for (var i = -warmup; i <= 0; i++)
        {
            Check(i * 16, 0, 0);
            Check(i * 16, 1, 0);
        }
        Check(16, 0, 3000);
        Check(32, 0, 3000);
        Check(48, 0, 0);
        Check(39, 1, 0); // 9 ms 前の撮影が 32 ms の組を訂正する。
        Check(64, 0, 0);

        void Check(int timeMs, uint camera, float x)
        {
            var packet = CreateDetectionPacket((uint)(timeMs + warmup * 16), camera,
                balls: [CreateBall(x)], captureTimeSeconds: 1 + timeMs / 1000.0);
            var frame = Output(engine, packet);
            Assert.Equal(0f, writer.Generate(frame).TrackedFrame.Balls[0].Pos.X);
            Assert.Equal(1, frame.PrimaryBallTrackId);
        }
    }

    /// <summary>撮影の早い側が毎回後着しても、撮影順の間に挟まる別の球を連続観測と誤認して主球を入れ替えない。</summary>
    [Fact]
    public void EarlierCameraCanDisproveAProvisionalBallReplacement()
    {
        var engine = new TrackerEngine();
        for (uint i = 0; i < 12; i++)
        {
            var t = 1 + 0.016 * i;
            var a = Output(engine, CreateDetectionPacket(i, 0,
                balls: [CreateBall(i >= 3 ? 3000 : 0)], captureTimeSeconds: t));
            var b = Output(engine, CreateDetectionPacket(i, 1,
                balls: [CreateBall()], captureTimeSeconds: t - 0.005));
            Assert.Equal(0, a.Balls[0].XMm);
            Assert.Equal(0, b.Balls[0].XMm);
            Assert.Equal(a.PrimaryBallTrackId, b.PrimaryBallTrackId);
        }
    }

    /// <summary>ボールが写らなかったときも、別カメラの撮影時刻を次の速度計算の起点にしない。</summary>
    [Fact]
    public void AnotherCameraCannotMoveTheVelocityReferenceOfAMissedBall()
    {
        var one = new TrackerEngine();
        var two = new TrackerEngine();
        var writer = new TrackerPacketGenerator("ibis", "ibis");
        for (uint i = 0; i < 4; i++)
        {
            var t = 1 + 0.016 * i;
            var a = CreateDetectionPacket(i, 0, balls: i == 2 ? [] : [CreateBall(i == 3 ? 2 : 0)], captureTimeSeconds: t);
            var expected = writer.Generate(Output(one, a)).TrackedFrame;
            var actual = writer.Generate(Output(two, a)).TrackedFrame;
            Assert.Equal(Assert.Single(expected.Balls).Vel.X, Assert.Single(actual.Balls).Vel.X);
            Output(two, CreateDetectionPacket(i, 1, captureTimeSeconds: t + 0.007));
        }
    }

    /// <summary>未着側の球を予測しても速度はそのカメラの観測間隔で測り、微小な移動をキックと誤認しない。</summary>
    /// <param name="offset">球を撮ったカメラと先着側の撮影時刻差（秒）。</param>
    [Theory]
    [InlineData(0.0001)]
    [InlineData(0.005)]
    public void PredictedBallIsNotASecondMeasurement(double offset)
    {
        var engine = new TrackerEngine();
        var reference = new TrackerEngine();
        var writer = new TrackerPacketGenerator("ibis", "ibis");
        var ball = new TrackerBallTrackerOverrides { MeasurementNoise = 100, ProcessNoise = 0.1 };
        var live = new TrackerEngineSettings { PublishOnCameraArrival = true, ReorderWindowNs = 10_000_000, BallTracker = ball };
        var single = new TrackerEngineSettings { BallTracker = ball };
        for (uint i = 0; i < 12; i++)
        {
            var t = 1 + 0.016 * i;
            var early = engine.Update(CreateDetectionPacket(i, 0, captureTimeSeconds: t), live);
            var b = CreateDetectionPacket(i, 1, balls: [CreateBall(i == 0 ? 0 : 2)],
                robotsYellow: [CreateRobot(4, 115)], captureTimeSeconds: t + offset);
            var expected = Assert.Single(reference.Update(b, single).CommittedFrames);
            var actual = engine.Update(b, live);
            var corrected = Assert.Single(actual.CommittedFrames);
            var output = writer.Generate(corrected).TrackedFrame;
            Assert.Equal(Assert.Single(writer.Generate(expected).TrackedFrame.Balls).Vel.X, Assert.Single(output.Balls).Vel.X);
            Assert.Equal(expected.PrimaryBallTrackId, corrected.PrimaryBallTrackId);
            Assert.Null(output.KickedBall);
            Assert.DoesNotContain(early.EmittedEvents.Concat(actual.EmittedEvents), e => e.Kind == TrackerEventKind.KickDetected);
            if (i > 0)
            {
                Assert.InRange(Assert.Single(Assert.Single(early.CommittedFrames).Balls).XMm, 0, 5);
            }
        }
    }

    /// <summary>片方にしか映らない接触を、もう片方が先に届くたびに解除しない。観測終了後は一度だけ解除する。</summary>
    /// <param name="offset">接触を撮ったカメラと先着側の撮影時刻差（秒）。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(0.0001)]
    [InlineData(0.007)]
    public void MissingCameraIsNotAContactRelease(double offset)
    {
        var engine = new TrackerEngine();
        var changes = new List<bool>();
        for (uint i = 0; i < 20; i++)
        {
            var t = 1 + 0.016 * i;
            var a = CreateDetectionPacket(i, 0, captureTimeSeconds: t);
            var b = CreateDetectionPacket(i, 1, balls: [CreateBall()], robotsYellow: i < 15 ? [CreateRobot(4, 115)] : [],
                captureTimeSeconds: t + offset);
            foreach (var packet in new[] { a, b })
            {
                var update = engine.Update(packet, Live);
                var frame = Assert.Single(update.CommittedFrames);
                var touching = frame.LatestContact?.IsInContact == true;
                Assert.Equal(touching, frame.Robots.Any(robot => robot.HasBallContact));
                if (i is >= 2 and < 15)
                {
                    Assert.True(touching);
                }
                if (update.EmittedEvents.Any(e => e.Kind == TrackerEventKind.ContactChanged))
                {
                    changes.Add(touching);
                }
            }
        }
        Assert.Equal([true, false], changes);
    }

    /// <summary>境界の外を示した一枚だけで場外を通知せず、補正後も場外のときは一度通知する。</summary>
    /// <param name="offset">二台目の撮影時刻のずれ（秒）。</param>
    /// <param name="late">撮影時刻が新しい次の一枚が先に届くか。</param>
    [Theory]
    [InlineData(0, false)]
    [InlineData(0.007, false)]
    [InlineData(-0.007, false)]
    [InlineData(0.007, true)]
    public void OutsideObservationCorrectedInsideTheFieldDoesNotReportAnExit(double offset, bool late)
    {
        var engine = new TrackerEngine();
        engine.Update(CreateGeometryPacket(), Live);
        var exits = 0;
        for (uint i = 0; i < 18; i++)
        {
            var t = 1 + 0.016 * i;
            var a = CreateDetectionPacket(i, 0, balls: [CreateBall(6002)], captureTimeSeconds: t);
            var b = CreateDetectionPacket(i, 1, balls: [CreateBall(i < 9 ? 5995 : 6010)], captureTimeSeconds: t + offset);
            if (late)
            {
                if (i == 0)
                {
                    Output(engine, a);
                }
                a = CreateDetectionPacket(i + 1, 0, balls: [CreateBall(6002)], captureTimeSeconds: t + 0.016);
            }
            foreach (var packet in new[] { a, b })
            {
                var update = engine.Update(packet, Live);
                Assert.Equal(0, update.Diagnostics.LatePacketDropCount);
                exits += update.EmittedEvents.Count(e => e.Kind == TrackerEventKind.BallLeftField);
                if (i < 9)
                {
                    Assert.Null(Assert.Single(update.CommittedFrames).BallLeftField);
                    Assert.Equal(0, exits);
                }
            }
        }
        Assert.Equal(1, exits);
    }

    /// <summary>接触とキックは後着期限を過ぎてから一度だけ通知し、公式パケットにも未確定のキックを載せない。</summary>
    [Fact]
    public void ACorrectionDoesNotReportTheSameKickTwice()
    {
        var engine = new TrackerEngine();
        var writer = new TrackerPacketGenerator("ibis", "ibis");
        for (uint i = 0; i < 4; i++)
        {
            for (uint camera = 0; camera < 2; camera++)
            {
                var packet = CreateDetectionPacket(i, camera, balls: [CreateBall(i == 0 ? 0 : 110)],
                    robotsYellow: i == 0 ? [CreateRobot(4, 80)] : [], captureTimeSeconds: 1 + i * 0.1);
                var update = engine.Update(packet, Live);
                var frame = Assert.Single(update.CommittedFrames);
                Assert.Equal(i == 1, frame.LatestContact?.IsInContact == true);
                Assert.Equal(camera == 0 && i is 1 or 2, update.EmittedEvents.Any(e => e.Kind == TrackerEventKind.ContactChanged));
                Assert.Equal(camera == 0 && i == 2, update.EmittedEvents.Any(e => e.Kind == TrackerEventKind.KickDetected));
                Assert.Equal(i >= 2, writer.Generate(frame).TrackedFrame.KickedBall is not null);
            }
        }
    }

    /// <summary>三台目が暫定の主球交代を取り消したとき、同じ場外と継続中の接触を二度通知しない。</summary>
    /// <param name="established">三台目が以前から主球を観測していたか。</param>
    /// <param name="offset">三台目の撮影時刻のずれ（秒）。</param>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 0.001)]
    [InlineData(true, -0.001)]
    [InlineData(false, 0.001)]
    [InlineData(false, -0.001)]
    public void CorrectingThePreviewBallCannotRepeatAnExitOrContact(bool established, double offset)
    {
        var engine = new TrackerEngine();
        engine.Update(CreateGeometryPacket(), Live);
        var exits = new List<long>();
        var changes = new List<bool>();
        for (uint i = 0; i < 8; i++)
        {
            var count = established || i >= 4 ? 3 : 2;
            for (uint camera = 0; camera < count; camera++)
            {
                var packet = CreateDetectionPacket(i, camera, balls: [CreateBall(i == 4 && camera < 2 ? 0 : 6010)],
                    robotsYellow: [CreateRobot(4, 5895)], captureTimeSeconds: 1 + i * 0.016 + (camera == 2 ? offset : 0));
                var update = engine.Update(packet, Live);
                var frame = Assert.Single(update.CommittedFrames);
                if (established)
                {
                    Assert.Equal(6010, frame.Balls[0].XMm, 6);
                }
                foreach (var notification in update.EmittedEvents)
                {
                    if (notification.Kind == TrackerEventKind.BallLeftField)
                    {
                        exits.Add(frame.BallLeftField!.CrossingTimestampNs);
                    }
                    if (notification.Kind == TrackerEventKind.ContactChanged)
                    {
                        changes.Add(frame.LatestContact?.IsInContact == true);
                    }
                }
            }
        }

        var firstCapture = established && offset > 0 ? 1_001_000_000L : 1_000_000_000L;
        Assert.Equal([firstCapture], exits);
        Assert.Equal([true], changes);
    }

    /// <summary>主球が一時的に別の球へ移って戻っても、同じキックの通知は一回に限る。</summary>
    /// <param name="established">三台目が以前から主球を観測していたか。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CorrectingThePreviewBallCannotRepeatAKick(bool established)
    {
        var engine = new TrackerEngine();
        var kicks = new List<long>();
        for (uint i = 0; i < 18; i++)
        {
            var count = established || i >= 14 ? 3 : 2;
            for (uint camera = 0; camera < count; camera++)
            {
                var packet = CreateDetectionPacket(i, camera, balls: [CreateBall(i == 14 && camera < 2 ? 3000 : i * 70)],
                    robotsYellow: i == 0 ? [CreateRobot(4, 80)] : [], captureTimeSeconds: 1 + i * 0.016);
                var update = engine.Update(packet, Live);
                foreach (var notification in update.EmittedEvents.Where(e => e.Kind == TrackerEventKind.KickDetected))
                {
                    kicks.Add(Assert.Single(update.CommittedFrames).KickedBall!.StartTimestampNs);
                }
            }
        }

        Assert.Equal([1_000_000_000L], kicks);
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
