using System.Text.Json;
using Tracker.Core;
using Xunit.Abstractions;

namespace Tracker.Tests;

/// <summary>時刻付き並進速度を実際のトラッカーに入力し、指令の有無で出力を比較する。</summary>
/// <param name="output">同じ撮影列の比較数値の出力先。</param>
public sealed class RobotCommandPredictionTests(ITestOutputHelper output)
{
    private static readonly TrackerEngineSettings Immediate = new() { ReorderWindowNs = 0, MergeWindowNs = 0 };
    private const TrackerTeam Blue = TrackerTeam.Blue;

    /// <summary>実測のない機体は作らず、登録した色と番号だけで指令の有効区間を外挿する。</summary>
    [Fact]
    public void OnlyConfirmedOwnRobotMovesAfterTheCommandBecomesEffective()
    {
        var engine = new TrackerEngine(Blue);
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, 100_000_000, 500, 500));
        var initial = Frame(100);
        initial.Detection.RobotsBlue.Add(new SSL_DetectionRobot { RobotId = 1, X = -800, Y = 0, Orientation = 0 });
        initial.Detection.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = 0, X = 800, Y = 0, Orientation = 0 });
        initial.Detection.Balls.Add(new SSL_DetectionBall { X = 1000, Y = 1500, Confidence = 1 });
        var reference = new TrackerEngine();
        reference.Update(initial, Immediate);
        engine.Update(initial, Immediate);
        Assert.True(engine.TryQueueRobotVelocity(Blue, 0, 110_000_000, 1000, -1000));
        Assert.False(engine.TryQueueRobotVelocity(TrackerTeam.Yellow, 0, 110_000_000, 1000, -1000));
        Assert.False(engine.TryQueueRobotVelocity(Blue, 2, 110_000_000, 1000, -1000));
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, 110_000_000, 0, 0));
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, 109_000_000, 0, 0));
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, 111_000_000, double.NaN, 0));
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, 111_000_000, 0, double.PositiveInfinity));
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, long.MaxValue, 1000, 0));
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, 111_000_000, double.MaxValue, 0));
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, 111_000_000, 1000, 0, -1));
        foreach (var time in new[] { 108, 110, 115, 120, 130, 145 })
        {
            var packet = Frame(time, missing: true);
            packet.Detection.Balls.Add(initial.Detection.Balls[0].Clone());
            var frame = Assert.Single(engine.Update(packet, Immediate).CommittedFrames);
            var other = Assert.Single(reference.Update(packet, Immediate).CommittedFrames);
            Assert.Equal(JsonSerializer.Serialize(other.Balls), JsonSerializer.Serialize(frame.Balls));
            Assert.Equal(3, frame.Robots.Count);
            foreach (var robot in frame.Robots)
            {
                if (robot.Team == Blue && robot.RobotId == 0 && time is 115 or 120)
                {
                    var seconds = (time - 110) / 1000d;
                    Assert.Equal(2000 / Math.Sqrt(2) * seconds * seconds, robot.XMm, 5);
                    Assert.Equal(-robot.XMm, robot.YMm, 5);
                    Assert.Equal(4_000 / Math.Sqrt(2) * seconds, robot.VXMmPerS, 5);
                    Assert.Equal(-robot.VXMmPerS, robot.VYMmPerS, 5);
                }
                else
                {
                    var original = Assert.Single(other.Robots, r => robot.Team == r.Team && robot.RobotId == r.RobotId);
                    Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(robot));
                }
            }
        }
    }

    /// <summary>指令を複数回切り替えても、途中の外挿で指令を消費せず、次の撮影で補正する。</summary>
    [Fact]
    public void CommandIntervalsApplyOnceAndVisionStillCorrectsThePosition()
    {
        var engine = new TrackerEngine(Blue);
        engine.Update(Frame(100), Immediate);
        Assert.True(engine.TryQueueRobotVelocity(Blue, 0, 100_000_000, 1000, 0));
        Assert.True(engine.TryQueueRobotVelocity(Blue, 0, 110_000_000, 0, 0));
        var peek = Read(engine, Frame(115, missing: true));
        Assert.Equal(0.35, peek.XMm, 5);
        Assert.Equal(20, peek.VXMmPerS, 5);
        var actual = Read(engine, Frame(120, 0.4f));
        Assert.Equal(0.4, actual.XMm, 4);
        Assert.Equal(0, actual.VXMmPerS, 3);
        Assert.True(engine.TryQueueRobotVelocity(Blue, 0, 120_000_000, 1000, 0));
        var corrected = Read(engine, Frame(130, -5));
        Assert.True(corrected.XMm < 1);
        Assert.False(engine.TryQueueRobotVelocity(Blue, 0, 129_000_000, 1000, 0));
    }

    /// <summary>既定起動、指令なし、期限切れ、プロファイル切替では指令履歴を適用しない。</summary>
    [Fact]
    public void DisabledExpiredAndResetInputsUseObservationOnly()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TrackerEngine(TrackerTeam.Unknown));
        var original = new TrackerEngine();
        var engine = new TrackerEngine(Blue);
        foreach (var time in new[] { 100, 120, 140, 160, 180 })
        {
            var frame = Frame(time, time - 100);
            var change = time == 160 ? new TrackerProfileSwitchRequest
            {
                ProfileName = "second", ResolvedBaseSettings = Immediate,
            } : null;
            var expected = Assert.Single(original.Update(frame, Immediate, change).CommittedFrames);
            var actual = Assert.Single(engine.Update(frame, Immediate, change).CommittedFrames);
            Assert.Equal(JsonSerializer.Serialize(expected.Robots), JsonSerializer.Serialize(actual.Robots));
            if (time == 100)
            {
                Assert.False(original.TryQueueRobotVelocity(Blue, 0, 105_000_000, 2500, 0));
                Assert.True(engine.TryQueueRobotVelocity(Blue, 0, 100_000_000, 2500, 0));
            }
            if (time == 140)
            {
                Assert.True(engine.TryQueueRobotVelocity(Blue, 0, 170_000_000, -2500, 0));
            }
        }
    }

    /// <summary>失効した機体と同じ番号が再登場しても、前の機体に予約した指令を使わない。</summary>
    [Fact]
    public void ReacquisitionDropsScheduledCommandsForAnExpiredTrack()
    {
        var engine = new TrackerEngine(Blue);
        Read(engine, Frame(100));
        Assert.True(engine.TryQueueRobotVelocity(Blue, 0, 350_000_000, 1500, 0));
        Read(engine, Frame(350));
        Assert.Equal(0, Read(engine, Frame(360, missing: true)).VXMmPerS);
    }

    /// <summary>壁に阻まれた機体の先読みを打ち切り、発進を観測すると指令を再び使う。</summary>
    [Fact]
    public void ABlockedRobotStopsAcceleratingUntilMotionIsObserved()
    {
        var engine = new TrackerEngine(Blue);
        for (var ms = 100; ms <= 2600; ms += 10)
        {
            var sample = Read(engine, Frame(ms));
            Assert.InRange(Math.Abs(sample.XMm), 0, 2);
            Assert.InRange(Math.Abs(sample.VXMmPerS), 0, 100);
            if (ms >= 500)
            {
                Assert.InRange(Math.Abs(sample.VXMmPerS), 0, 1);
            }
            if (ms >= 200)
            {
                for (var i = 0; i < 10; i++)
                {
                    Assert.True(engine.TryQueueRobotVelocity(Blue, 0, (ms + i) * 1_000_000L, 1000, 0));
                }
            }
        }
        var moving = Read(engine, Frame(2610, 20));
        Assert.True(engine.TryQueueRobotVelocity(Blue, 0, 2_610_000_000, 1000, 0));
        var projected = Read(engine, Frame(2620, missing: true));
        Assert.Equal(40, projected.VXMmPerS - moving.VXMmPerS, 3);
    }

    /// <summary>静止中に 1 枚だけ横へずれて戻っても、指令だけで前進速度を増やし続けない。</summary>
    /// <param name="cameras">交互に撮影するカメラの台数。</param>
    /// <param name="periodMs">指令を出す間隔（ms）。各撮影の 1 ms 前にも有効な指令を出す。</param>
    /// <param name="offset">1 番カメラに固有の X 座標のずれ（mm）。</param>
    [Theory]
    [InlineData(1, 1, 0f)]
    [InlineData(2, 1, 0f)]
    [InlineData(1, 10, 0f)]
    [InlineData(2, 10, 0f)]
    [InlineData(2, 1, 4f)]
    public void ReturningFromOneSidewaysOutlierLimitsFalseForwardSpeed(int cameras, int periodMs, float offset)
    {
        var engine = ObserveSidewaysOutlier(cameras, periodMs, otherX: offset);
        var peak = 0d;
        for (var ms = 1410; ms <= 1800; ms += 10)
        {
            var camera = (uint)((ms / 10) % cameras);
            var packet = Frame(ms, camera == 1 ? offset : 0);
            packet.Detection.CameraId = camera;
            peak = Math.Max(peak, Math.Abs(Read(engine, packet).VXMmPerS));
            QueueForward(engine, ms, periodMs);
        }

        Assert.InRange(peak, 0, 80);
    }

    /// <summary>次の撮影でも元の範囲を外れるか、指令方向へ動いていれば、加速を妨げない。</summary>
    /// <param name="x">次の撮影での前進距離（mm）。</param>
    /// <param name="y">次の撮影での横ずれ（mm）。</param>
    [Theory]
    [InlineData(0f, 13f)]
    [InlineData(4f, 0f)]
    public void ContinuedMotionStillUsesTheCommand(float x, float y)
    {
        var engine = ObserveSidewaysOutlier(1);
        var observed = Read(engine, Frame(1410, x, y));
        QueueForward(engine, 1410);
        var projected = Read(engine, Frame(1420, missing: true));

        Assert.InRange(projected.VXMmPerS - observed.VXMmPerS, 35, 40.001);
    }

    /// <summary>最初の静止位置が 4 mm 前にずれていても、戻った位置からの発進に追従する。</summary>
    [Fact]
    public void LaunchAfterReturnIsNotHeldUntilTheRobotPassesTheFirstMeasurement()
    {
        var engine = ObserveSidewaysOutlier(1, initialX: 4);
        for (var elapsed = 0; elapsed < 50; elapsed += 10)
        {
            Read(engine, Frame(1410 + elapsed, 0.002f * elapsed * elapsed));
            QueueForward(engine, 1410 + elapsed);
        }
        var moved = Read(engine, Frame(1460, 5));

        // 4,000 mm/s² で 50 ms 加速し、5 mm 進んだときの真値は 200 mm/s。
        Assert.InRange(Math.Abs(moved.VXMmPerS - 200), 0, 80);
    }

    /// <summary>復帰を確認したカメラが欠けたときも、別のカメラに映る発進に追従する。</summary>
    /// <param name="offset">1 番カメラに固有の X 座標のずれ（mm）。</param>
    /// <param name="thirdCamera">0 番の代わりに 2 番が撮影する場合は true。</param>
    [Theory]
    [InlineData(0f, false)]
    [InlineData(-4f, false)]
    [InlineData(0f, true)]
    public void LaunchOnAnotherCameraIsNotHeldByTheLastStationaryFrame(float offset, bool thirdCamera)
    {
        var engine = ObserveSidewaysOutlier(2, otherX: offset);
        var before = Frame(1410, offset);
        before.Detection.CameraId = 1;
        Read(engine, before);
        QueueForward(engine, 1410);
        Read(engine, Frame(1420));
        QueueForward(engine, 1420);

        // 0 番が途絶え、1 番だけが 20 ms ごとに届くか、1 番と 2 番が交互に届く。
        for (var elapsed = 10; elapsed <= 90; elapsed += 10)
        {
            if (elapsed % 20 != 0 || thirdCamera)
            {
                var packet = Frame(1420 + elapsed, offset + 0.002f * elapsed * elapsed);
                packet.Detection.CameraId = elapsed % 20 != 0 ? 1U : 2U;
                var moved = Read(engine, packet);
                Assert.InRange(Math.Abs(moved.VXMmPerS - 4 * elapsed), 0, 80);
            }
            QueueForward(engine, 1420 + elapsed);
        }
    }

    /// <summary>復帰から 80 ms の境界をまたぐ指令は、境界後の時間だけ加速させる。</summary>
    [Fact]
    public void ACommandSpanningTheHoldBoundaryAcceleratesOnlyAfterIt()
    {
        var engine = ObserveSidewaysOutlier(1);
        for (var ms = 1410; ms < 1480; ms += 10)
        {
            Read(engine, Frame(ms));
            QueueForward(engine, ms);
        }
        var last = Read(engine, Frame(1480));
        QueueForward(engine, 1480);

        // 復帰は 1410 ms。最後の指令（1489 ms）は、1508 ms でもまだ有効。
        var projected = Read(engine, Frame(1508, missing: true));
        var added = double.Hypot(projected.VXMmPerS - last.VXMmPerS, projected.VYMmPerS - last.VYMmPerS);
        Assert.Equal(72, added, 3); // 4,000 mm/s² × (1508 − 1490) ms。
    }

    /// <summary>横方向だけが交互にずれる撮影から、静止中の進行方向に大きな速度を足さない。</summary>
    /// <param name="cameras">撮影に使うカメラの数。</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void SidewaysNoiseDoesNotReviveASustainedForwardCommand(int cameras)
    {
        var engine = new TrackerEngine(Blue);
        for (var t = 0; t <= 680; t += 10)
        {
            var output = Read(engine, FrameWithLateralNoise(t, cameras, 0));
            if (t >= 400)
            {
                Assert.InRange(Math.Abs(output.VXMmPerS), 0, 80);
            }
            if (t >= 100)
            {
                QueueForward(engine, 1000 + t);
            }
        }
    }

    /// <summary>全カメラで機体を見失っても、再検出後は撮影で確認できた発進に追従する。</summary>
    /// <param name="cameras">撮影に使うカメラの数。</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ARealLaunchCatchesUpAfterAllCamerasRegainTheRobot(int cameras)
    {
        const int launch = 500;
        const int missingFor = 60;
        var engine = new TrackerEngine(Blue);
        var firstHalf = -1;
        var error2 = 0d;
        var count = 0;
        for (var t = 0; t <= launch + 180; t += 10)
        {
            var elapsed = Math.Max(t - launch, 0);
            var x = 0.002f * elapsed * elapsed;
            var packet = t > launch && t <= launch + missingFor
                ? Frame(1000 + t, missing: true)
                : FrameWithLateralNoise(t, cameras, x);
            var output = Read(engine, packet);
            if (elapsed > missingFor)
            {
                // 4,000 mm/s² で 1,000 mm/s を指令した場合、500 mm/s に達するのは発進の 125 ms 後。
                if (firstHalf < 0 && output.VXMmPerS >= 500)
                {
                    firstHalf = elapsed;
                }
                var error = output.VXMmPerS - 4 * elapsed;
                error2 += error * error;
                count++;
            }
            if (t >= 100)
            {
                QueueForward(engine, 1000 + t);
            }
        }

        Assert.InRange(firstHalf, 120, 135);
        Assert.InRange(Math.Sqrt(error2 / count), 0, 60);
    }

    /// <summary>欠測の間に一枚だけ前方へずれても、移動指令からの加速を再開しない。</summary>
    [Fact]
    public void OneNoisyReacquisitionDoesNotResumeAccelerationDuringTheNextGap()
    {
        var engine = new TrackerEngine(Blue);
        for (var t = 0; t <= 560; t += 10)
        {
            Read(engine, Frame(1000 + t, missing: t > 500));
            if (t >= 100)
            {
                QueueForward(engine, 1000 + t);
            }
        }

        var isolated = Read(engine, Frame(1570, x: 10));
        QueueForward(engine, 1570);
        for (var t = 580; t <= 630; t += 10)
        {
            var projection = Read(engine, Frame(1000 + t, missing: true));
            Assert.Equal(isolated.VXMmPerS, projection.VXMmPerS, 3);
            QueueForward(engine, 1000 + t);
        }
    }


    /// <summary>欠測前に座標が変わっても、再検出後に位置が変わらなければ発進としない。</summary>
    /// <param name="loseAgain">再検出の次から再び見失う場合は真。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MotionBeforeTheGapDoesNotCountAsMotionAfterIt(bool loseAgain)
    {
        var engine = new TrackerEngine(Blue);
        TrackedRobotState? result = null;
        for (var t = 0; t <= 610; t += 10)
        {
            var missing = (t > 500 && t < 570) || (loseAgain && t > 570);
            result = Read(engine, Frame(1000 + t, x: t <= 480 ? -12 : 0, missing: missing));
            if (t >= 100)
            {
                QueueForward(engine, 1000 + t);
            }
        }

        Assert.NotNull(result);
        Assert.InRange(Math.Abs(result.VXMmPerS), 0, 80);
    }


    private static SSL_WrapperPacket FrameWithLateralNoise(int relativeMs, int cameras, float xMm)
    {
        var frame = relativeMs / 10;
        var camera = frame % cameras;
        var y = frame / cameras % 2 == 0 ? -9f : 9f;
        var packet = Frame(1000 + relativeMs, xMm + 4 * camera, y);
        packet.Detection.CameraId = (uint)camera;
        packet.Detection.RobotsBlue[0].Confidence = 1;
        return packet;
    }


    private static TrackerEngine ObserveSidewaysOutlier(
        int cameras, int periodMs = 1, float initialX = 0, float otherX = 0)
    {
        var engine = new TrackerEngine(Blue);
        for (var ms = 1000; ms <= 1400; ms += 10)
        {
            var camera = (uint)((ms / 10) % cameras);
            var x = camera == 1 ? otherX : ms == 1000 ? initialX : 0;
            var packet = Frame(ms, x, y: ms == 1400 ? 13 : 0);
            packet.Detection.CameraId = camera;
            Read(engine, packet);
            if (ms >= 1100)
            {
                QueueForward(engine, ms, periodMs);
            }
        }
        return engine;
    }

    private static void QueueForward(TrackerEngine engine, int ms, int periodMs = 1)
    {
        for (var i = periodMs - 1; i < 10; i += periodMs)
        {
            Assert.True(engine.TryQueueRobotVelocity(Blue, 0, (ms + i) * 1_000_000L, 1000, 0));
        }
    }

    /// <summary>実測が途切れた後に新しい指令が続いても、加速し続けることはない。</summary>
    [Fact]
    public void MissingObservationsBoundHowLongNewCommandsCanAccelerate()
    {
        var engine = new TrackerEngine(Blue);
        for (var ms = 100; ms <= 200; ms += 10)
        {
            Read(engine, Frame(ms, ms - 100));
        }
        for (var ms = 200; ms < 350; ms++)
        {
            Assert.True(engine.TryQueueRobotVelocity(Blue, 0, ms * 1_000_000L, 3000, 0));
        }
        var first = Read(engine, Frame(300, missing: true));
        var second = Read(engine, Frame(350, missing: true));
        Assert.Equal(first.VXMmPerS, second.VXMmPerS, 3);
        Assert.Equal(first.VXMmPerS * 0.05, second.XMm - first.XMm, 3);
    }

    /// <summary>発進、停止、直角旋回で、視覚だけの場合と比べて追従のずれ、位置誤差、移動誤差を測る。</summary>
    /// <param name="beforeX">切替前の X 速度（mm/s）。</param>
    /// <param name="afterX">切替後の X 速度（mm/s）。</param>
    /// <param name="afterY">切替後の Y 速度（mm/s）。</param>
    /// <param name="acceleration">模擬機体の加速度の大きさ（mm/s²）。</param>
    [Theory]
    [InlineData(0, 1200, 0, 4000)]
    [InlineData(1200, 0, 0, 6000)]
    [InlineData(1200, 0, 1200, 4000)]
    [InlineData(0, 1200, 0, 3200)]
    [InlineData(0, 1200, 0, 5000)]
    [InlineData(1200, 0, 0, 5000)]
    [InlineData(1200, 0, 0, 7200)]
    [InlineData(1200, 0, 1200, 3500)]
    [InlineData(1200, 0, 1200, 5000)]
    public void SameVisionAndClockWithAndWithoutInputs(double beforeX, double afterX, double afterY, double acceleration)
    {
        var baseline = new TrackerEngine();
        var controlled = new TrackerEngine(Blue);
        var a = new Score();
        var b = new Score();
        var dx = afterX - beforeX;
        var length = double.Hypot(dx, afterY);
        var duration = length / acceleration;
        for (var ms = -400; ms <= 800; ms += 16)
        {
            var seconds = ms / 1000d;
            var t = Math.Clamp(seconds, 0, duration);
            var travel = t * t / (2 * duration) + Math.Max(seconds - duration, 0);
            var x = beforeX * seconds + dx * travel;
            var y = afterY * travel;
            var packet = Frame(1000 + ms, (float)x, (float)y);
            var plain = Read(baseline, packet);
            var predicted = Read(controlled, packet);
            if (ms >= 0)
            {
                Measure(a, plain);
                Measure(b, predicted);
            }
            for (var i = 0; i < 16; i++)
            {
                Assert.True(controlled.TryQueueRobotVelocity(Blue, 0, (1000 + ms + i) * 1_000_000L,
                    ms < 0 ? beforeX : afterX, ms < 0 ? 0 : afterY));
            }

            void Measure(Score score, TrackedRobotState robot)
            {
                var progress = ((robot.VXMmPerS - beforeX) * dx + robot.VYMmPerS * afterY) / (length * length);
                score.Add(ms, progress, robot.XMm - x, robot.YMm - y, duration);
            }
        }
        output.WriteLine($"Vision: {a}; command: {b}");
        Assert.True(Math.Abs(b.Delay) < Math.Abs(a.Delay));
        Assert.True(b.Rms < a.Rms);
        Assert.True(b.MaxJump < a.MaxJump);
        Assert.True(b.MaxAfter < a.MaxAfter);
    }

    private sealed class Score
    {
        private int count;
        private double sum;
        private double lastX, lastY;
        internal double Delay { get; private set; } = double.NaN;
        internal double Rms => Math.Sqrt(sum / count);
        internal double MaxJump { get; private set; }
        internal double MaxAfter { get; private set; }

        internal void Add(int ms, double progress, double x, double y, double duration)
        {
            if (progress >= 0.5 && double.IsNaN(Delay))
            {
                Delay = ms - duration * 500;
            }
            if (count > 0)
            {
                MaxJump = Math.Max(MaxJump, double.Hypot(x - lastX, y - lastY));
            }
            if (ms >= duration * 1000)
            {
                MaxAfter = Math.Max(MaxAfter, double.Hypot(x, y));
            }
            (lastX, lastY) = (x, y);
            sum += x * x + y * y;
            count++;
        }

        /// <summary>速度半到達の時刻差と位置・移動・到達後の誤差を記録する。</summary>
        public override string ToString() => FormattableString.Invariant(
            $"N={count} delay_ms={Delay:F3} rms_mm={Rms:F3} max_move_error_mm={MaxJump:F3} max_after_mm={MaxAfter:F3}");
    }

    private static TrackedRobotState Read(TrackerEngine engine, SSL_WrapperPacket packet) =>
        Assert.Single(Assert.Single(engine.Update(packet, Immediate).CommittedFrames).Robots);

    private static SSL_WrapperPacket Frame(int timeMs, float x = 0, float y = 0, bool missing = false)
    {
        var frame = new SSL_DetectionFrame { CameraId = 0, TCapture = timeMs / 1000d, TSent = timeMs / 1000d };
        if (!missing)
        {
            frame.RobotsBlue.Add(new SSL_DetectionRobot { RobotId = 0, X = x, Y = y, Orientation = 0, Confidence = 1 });
        }
        return new SSL_WrapperPacket { Detection = frame };
    }
}
