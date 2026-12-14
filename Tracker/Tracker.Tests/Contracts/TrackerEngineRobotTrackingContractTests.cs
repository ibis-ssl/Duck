using Tracker.Core;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>
/// 何を確認しているか: TrackerEngine の robot tracking、Kalman 更新、duplicate / outlier 抑制 contract を検証する。
/// </summary>
public class TrackerEngineRobotTrackingContractTests : TrackerEngineContractTestBase, IClassFixture<TrackerContractFixture>
{
    /// <summary>ロボット追跡の入出力を検証するため、共通のテスト環境を受け取る。</summary>
    public TrackerEngineRobotTrackingContractTests(TrackerContractFixture fixture)
        : base(fixture)
    {
    }

    /// <summary>
    /// 静止から一定方向に加速したとき、追跡位置が飛んだり速度がゼロに戻ったりしない。
    /// </summary>
    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(1, 0, 3000)]
    [InlineData(0, -1, 3000)]
    public void Update_TracksSustainedAccelerationWithoutJumping(int dx, int dy, double accelerationLimit)
    {
        // 32 ms 周期。5 m/s² で 0.6 秒加速し、その後は 3 m/s（1 回に 96 mm）で直進する。
        var engine = new TrackerEngine { MotionTrial = new(MaxAccelerationMmPerS2: accelerationLimit) };
        var previous = 0d;
        for (int frame = 0; frame <= 80; frame++)
        {
            var t = Math.Max(0, (frame - 40) * 0.032);
            var x = 2500 * Math.Pow(Math.Min(t, 0.6), 2) + 3000 * Math.Max(0, t - 0.6);
            var robot = ObserveRobot(engine, frame, 0.032, dx * x, dy * x);
            var position = dx * robot.XMm + dy * robot.YMm;
            var velocity = dx * robot.VXMmPerS + dy * robot.VYMmPerS;

            if (t > 0)
            {
                Assert.True(velocity > 0, $"frame {frame}: 直進中に速度が失われました。");
                Assert.InRange(position - previous, 0, 120);
                Assert.InRange(Math.Abs(position - x), 0, 60);
            }

            previous = position;
        }
    }

    /// <summary>
    /// 加速直後に急停止または直角に旋回したら、元の進行方向へ動き続けない。
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 3000)]
    [InlineData(true, 0)]
    [InlineData(true, 3000)]
    public void Update_SettlesAfterSuddenStopOrTurn(bool turn, double accelerationLimit)
    {
        var engine = new TrackerEngine { MotionTrial = new(MaxAccelerationMmPerS2: accelerationLimit) };
        for (int frame = 0; frame <= 150; frame++)
        {
            var t = Math.Max(0, (frame - 80) * 0.016);
            var x = 2500 * Math.Pow(Math.Min(t, 0.6), 2);
            var y = turn ? 3000 * Math.Max(0, t - 0.6) : 0;
            var robot = ObserveRobot(engine, frame, 0.016, x, y);
            Assert.True(robot.XMm <= 960, $"frame {frame}: 進行方向に 60 mm を超えて行き過ぎました。");
            if (t >= 0.8)
            {
                Assert.InRange(Math.Abs(robot.VXMmPerS), 0, 100);
                Assert.InRange(Math.Abs(robot.XMm - 900), 0, 10);
                if (turn)
                {
                    Assert.True(robot.VYMmPerS > 0);
                }
            }
        }
    }

    /// <summary>
    /// 単発のずれや欠測をまたぐ二つのずれを連続した移動と誤認せず、実際の置き直しには追従する。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3000)]
    public void Update_DistinguishesIsolatedOffsetsFromRelocation(double accelerationLimit)
    {
        var engine = new TrackerEngine { MotionTrial = new(MaxAccelerationMmPerS2: accelerationLimit) };
        for (int frame = 0; frame < 60; frame++)
        {
            ObserveRobot(engine, frame, 0.032, 0);
        }

        var isolated = ObserveRobot(engine, 60, 0.032, 80);
        Assert.InRange(Math.Abs(isolated.XMm), 0, 10);
        ObserveRobot(engine, 61, 0.032, null);
        var recovered = ObserveRobot(engine, 62, 0.032, 80);
        Assert.InRange(Math.Abs(recovered.XMm), 0, 15);

        var repositioned = ObserveRobot(engine, 63, 0.032, 1500);
        Assert.Equal(1500, repositioned.XMm, precision: 3);
        Assert.Equal(0, repositioned.VXMmPerS);
    }

    /// <summary>静止した機体の位置が 2 回同じだけずれても、通常の観測更新を超える移動や速度を作らない。</summary>
    [Theory]
    [InlineData(1f, 0)]
    [InlineData(1f, 3000)]
    [InlineData(0.1f, 0)]
    [InlineData(0.1f, 3000)]
    public void Update_RejectsRepeatedOffsetsWithoutObservedMotion(float confidence, double accelerationLimit)
    {
        var baseline = Fixture.CreateEngine();
        var trial = new TrackerEngine { MotionTrial = new(MaxAccelerationMmPerS2: accelerationLimit) };
        for (int frame = 1; frame <= 210; frame++)
        {
            var offset = frame is 185 or 186;
            var x = offset ? 80 : 0;
            var quality = offset ? confidence : 1f;
            var expected = ObserveRobot(baseline, frame, 0.016, x, confidence: quality);
            var actual = ObserveRobot(trial, frame, 0.016, x, confidence: quality);
            Assert.Equal(expected.XMm, actual.XMm, precision: 6);
            Assert.Equal(expected.VXMmPerS, actual.VXMmPerS, precision: 6);
        }
    }

    /// <summary>観測から求めた加速度は、4 点が新しく同じ方向に加速した 1 区間だけに使う。</summary>
    [Theory]
    [InlineData(16, 1f, 60, 0, 32, true)]  // 毎回 4 mm ずつ移動量が増える
    [InlineData(null, 1f, 60, 0, 32, false)] // 途中で見失う
    [InlineData(16, 0.1f, 60, 0, 32, false)] // 信頼度が低い
    [InlineData(16, 1f, 36, 0, 32, false)] // 停止
    [InlineData(16, 1f, 12, 0, 32, false)] // 反転
    [InlineData(16, 1f, 36, 24, 32, false)] // 直角に旋回
    [InlineData(16, 1f, 100, 0, 51, false)] // 50 ms を超えた
    [InlineData(16, 1f, 1500, 0, 32, false)] // 置き直しで初期化
    public void Update_BoundsAccelerationToFreshStraightMotion(
        int? firstX, float confidence, int lastX, int lastY, int lastIntervalMs, bool accelerating)
    {
        // 32 ms ごとに 0 → 16 → 36 → 60 mm と進むと、加速度は約 3.91 m/s²。
        TrackedRobotState Track(double limit)
        {
            var engine = new TrackerEngine { MotionTrial = new(MaxAccelerationMmPerS2: limit) };
            for (int frame = 0; frame < 181; frame++)
            {
                ObserveRobot(engine, frame, 0.032, 0);
            }

            ObserveRobot(engine, 181, 0.032, firstX, confidence: confidence);
            ObserveRobot(engine, 182, 0.032, 36);
            return ObserveRobot(engine, 183, 0.032, lastX, lastY, extraMs: lastIntervalMs - 32);
        }

        var reference = Track(0);
        var result = Track(3000);
        if (!accelerating)
        {
            Assert.Equal(reference.XMm, result.XMm);
            Assert.Equal(reference.VXMmPerS, result.VXMmPerS);
            return;
        }

        // 3 m/s² を 32 ms だけ加えた上限は位置 1.536 mm、速度 96 mm/s。
        Assert.InRange(result.XMm - reference.XMm, 0.01, 1.536);
        Assert.InRange(result.VXMmPerS - reference.VXMmPerS, 1, 96);
        Assert.InRange(Track(1500).XMm, reference.XMm + 0.01, result.XMm - 0.01);
    }

    /// <summary>加速を見込める直前に見失った場合、欠測中も復帰直後も過去の加速度を足さない。</summary>
    [Fact]
    public void Update_UsesConstantVelocityWhenMissingAndOnReacquisition()
    {
        var reference = new TrackerEngine { MotionTrial = new() };
        var trial = new TrackerEngine { MotionTrial = new(MaxAccelerationMmPerS2: 3000) };
        for (int frame = 0; frame <= 184; frame++)
        {
            double? x = frame switch { 181 => 16, 182 => 36, 183 => null, 184 => 88, _ => 0 };
            var expected = ObserveRobot(reference, frame, 0.032, x);
            var actual = ObserveRobot(trial, frame, 0.032, x);
            Assert.Equal(expected.XMm, actual.XMm);
            Assert.Equal(expected.VXMmPerS, actual.VXMmPerS);
        }
    }

    /// <summary>静止中に同じ位置ずれが 1〜2 回続いても、位置と速度を動かさない。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void MedianMotion_IgnoresBriefOffset(int length)
    {
        var engine = new TrackerEngine { MotionTrial = new(UseMedianMotion: true) };
        for (var i = 0; i < 24; i++)
        {
            var offset = i >= 10 && i < 10 + length;
            var robot = ObserveRobot(engine, i, 0.016, offset ? 80 : 0);
            Assert.Equal(0d, robot.XMm, 6);
            Assert.Equal(0d, robot.VXMmPerS, 6);
        }
    }

    /// <summary>撮影間隔が一定でなくても両軸の定速移動を再現し、停止後に速度を残さない。</summary>
    [Fact]
    public void MedianMotion_TracksConstantVelocityAndSettles()
    {
        var engine = new TrackerEngine { MotionTrial = new(UseMedianMotion: true) };
        for (var i = 0; i < 36; i++)
        {
            var ms = i * 24 + (i % 2) * 8;
            var x = Math.Clamp(ms - 240, 0, 240);
            var robot = ObserveRobot(engine, i, 0.024, x, -x, extraMs: ms - i * 24);
            if (i is >= 16 and <= 20 || i >= 26)
            {
                var speed = i <= 20 ? 1000d : 0d;
                Assert.Equal(x, robot.XMm, 4);
                Assert.Equal(-x, robot.YMm, 4);
                Assert.Equal(speed, robot.VXMmPerS, 3);
                Assert.Equal(-speed, robot.VYMmPerS, 3);
            }
        }
    }

    /// <summary>欠測を挟むと以前の観測を使わず、通常の補正から再開する。</summary>
    [Fact]
    public void MedianMotion_DropsHistoryAfterMissingObservation()
    {
        var trial = new TrackerEngine { MotionTrial = new(UseMedianMotion: true) };
        var baseline = Fixture.CreateEngine();
        for (var i = 0; i <= 12; i++)
        {
            double? x = i == 10 ? null : i > 10 ? 40 : 0;
            var expected = ObserveRobot(baseline, i, 0.032, x);
            var actual = ObserveRobot(trial, i, 0.032, x);
            Assert.Equal(expected.XMm, actual.XMm, 6);
            Assert.Equal(expected.VXMmPerS, actual.VXMmPerS, 6);
        }
    }

    private TrackedRobotState ObserveRobot(ITrackerEngine engine, int frame, double interval, double? x,
        double y = 0, float confidence = 1, int extraMs = 0)
    {
        var settings = Fixture.CreateSettings(
            reorderWindowNs: 0,
            mergeWindowNs: 0,
            robotTracker: new() { MeasurementNoise = 20, ProcessNoise = 0.1, OutlierLimitMm = 120 });
        var packet = TrackerContractTestData.CreateDetectionPacket(
            frameNumber: (uint)frame,
            captureTimeSeconds: 1 + frame * interval + extraMs / 1000d,
            robotsBlue: x.HasValue ? [TrackerContractTestData.CreateRobot(8, (float)x.Value, (float)y, confidence: confidence)] : []);

        return Assert.Single(Assert.Single(engine.Update(packet, settings).CommittedFrames).Robots);
    }

    /// <summary>
    /// 何を確認しているか: 複数 camera の同一 team / robot ID 観測が 1 つの tracked robot に統合されることを確認する。
    /// </summary>
    [Fact]
    public void Update_MergesSameRobotAcrossCamerasIntoSingleTrackedRobot()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 50_000_000, mergeWindowNs: 20_000_000);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 4, x: 100, y: 200, orientation: 0.2f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 11,
                cameraId: 2,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 4, x: 140, y: 240, orientation: 0.4f)],
                captureTimeSeconds: 1.010),
            settings: settings);

        var flushResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 8, x: 400, y: 500, orientation: 1.0f)],
                captureTimeSeconds: 2.000),
            settings: settings);

        var mergedFrame = flushResult.CommittedFrames[0];
        var mergedRobot = Assert.Single(mergedFrame.Robots);

        Assert.Equal(TrackerTeam.Yellow, mergedRobot.Team);
        Assert.Equal((uint)4, mergedRobot.RobotId);
        Assert.Equal(120, mergedRobot.XMm, precision: 3);
        Assert.Equal(220, mergedRobot.YMm, precision: 3);
        Assert.Equal(0.3, mergedRobot.OrientationRad, precision: 3);
    }

    /// <summary>
    /// 何を確認しているか: 連続 frame から robot の並進速度と unwrap 済み角速度が算出されることを確認する。
    /// </summary>
    [Fact]
    public void Update_TracksRobotVelocityAndUnwrappedAngularVelocityAcrossFrames()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 100, y: 200, orientation: 3.10f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        var secondResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 130, y: 240, orientation: -3.08f)],
                captureTimeSeconds: 1.100),
            settings: settings);

        var trackedRobot = Assert.Single(Assert.Single(secondResult.CommittedFrames).Robots);

        Assert.InRange(trackedRobot.VXMmPerS, 290, 310);
        Assert.InRange(trackedRobot.VYMmPerS, 385, 415);
        Assert.InRange(trackedRobot.AngularVelocityRadPerS, 0.9, 1.2);
    }

    /// <summary>
    /// 何を確認しているか: 停止中に近い robot の measurement jitter が表示位置へそのまま出ないことを確認する。
    /// </summary>
    [Fact]
    public void Update_DampsStationaryRobotMeasurementJitter()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);

        // 停止している robot の raw detection が小さく揺れても、tracked 出力が同じ幅で振動しないことを確認する。
        TrackerUpdateResult result = new();
        for (var frameIndex = 0; frameIndex < 12; frameIndex++)
        {
            var jitterXMm = frameIndex % 2 == 0 ? 8 : -8;
            result = engine.Update(
                packet: TrackerContractTestData.CreateDetectionPacket(
                    frameNumber: (uint)(10 + frameIndex),
                    cameraId: 1,
                    robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: jitterXMm, y: 0, orientation: 0)],
                    captureTimeSeconds: 1.000 + (frameIndex * 0.016)),
                settings: settings);
        }

        var trackedRobot = Assert.Single(Assert.Single(result.CommittedFrames).Robots);
        Assert.InRange(Math.Abs(trackedRobot.XMm), 0, 5);
        Assert.InRange(Math.Abs(trackedRobot.VXMmPerS), 0, 600);
    }

    /// <summary>
    /// 何を確認しているか: 停止中の robot の小さな orientation jitter が過大な首振り角速度へ増幅されないことを確認する。
    /// </summary>
    [Fact]
    public void Update_DampsStationaryRobotOrientationJitter()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);
        var orientations = new[]
        {
            -1.000f,
            -1.584f,
            -1.561f,
            -1.572f,
            -1.555f,
            -1.559f,
            -1.556f,
            -1.57f,
            -1.569f,
            -1.574f,
            -1.564f,
            -1.58f,
            -1.573f,
        };

        TrackerUpdateResult result = new();
        for (var frameIndex = 0; frameIndex < orientations.Length; frameIndex++)
        {
            result = engine.Update(
                packet: TrackerContractTestData.CreateDetectionPacket(
                    frameNumber: (uint)(3_475 + frameIndex),
                    cameraId: 2,
                    robotsYellow:
                    [
                        TrackerContractTestData.CreateRobot(
                            robotId: 8,
                            x: -3_438,
                            y: -4_309,
                            orientation: orientations[frameIndex]),
                    ],
                    captureTimeSeconds: 1.000 + (frameIndex * 0.016)),
                settings: settings);
        }

        var trackedRobot = Assert.Single(Assert.Single(result.CommittedFrames).Robots);
        Assert.Equal(TrackerTeam.Yellow, trackedRobot.Team);
        Assert.Equal((uint)8, trackedRobot.RobotId);
        Assert.InRange(trackedRobot.OrientationRad, -1.62, -1.52);
        Assert.InRange(Math.Abs(trackedRobot.AngularVelocityRadPerS), 0, 1.5);
    }

    /// <summary>
    /// 何を確認しているか: robot orientation filter でも profile の measurement noise variance scale が反映されることを確認する。
    /// </summary>
    [Fact]
    public void Update_AppliesMeasurementNoiseScaleToRobotOrientationFilter()
    {
        var lowNoiseEngine = Fixture.CreateEngine();
        var highNoiseEngine = Fixture.CreateEngine();
        var lowNoiseSettings = Fixture.CreateSettings(
            reorderWindowNs: 0,
            mergeWindowNs: 0,
            measurementNoiseVarianceScale: TrackerEngineSettings.DefaultMeasurementNoiseVarianceScale);
        var highNoiseSettings = Fixture.CreateSettings(
            reorderWindowNs: 0,
            mergeWindowNs: 0,
            measurementNoiseVarianceScale: TrackerEngineSettings.DefaultMeasurementNoiseVarianceScale * 10_000d);

        _ = lowNoiseEngine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 8, orientation: 0.0f)],
                captureTimeSeconds: 1.000),
            settings: lowNoiseSettings);
        _ = highNoiseEngine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 8, orientation: 0.0f)],
                captureTimeSeconds: 1.000),
            settings: highNoiseSettings);

        var lowNoiseResult = lowNoiseEngine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 8, orientation: 1.0f)],
                captureTimeSeconds: 1.100),
            settings: lowNoiseSettings);
        var highNoiseResult = highNoiseEngine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 8, orientation: 1.0f)],
                captureTimeSeconds: 1.100),
            settings: highNoiseSettings);

        var lowNoiseRobot = Assert.Single(Assert.Single(lowNoiseResult.CommittedFrames).Robots);
        var highNoiseRobot = Assert.Single(Assert.Single(highNoiseResult.CommittedFrames).Robots);
        Assert.True(lowNoiseRobot.OrientationRad > highNoiseRobot.OrientationRad);
    }

    /// <summary>
    /// 何を確認しているか: angular velocity clamp が正常な高速回転追従を過度に潰さないことを確認する。
    /// </summary>
    [Fact]
    public void Update_TracksFastRobotAngularVelocityWithinClamp()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 8, orientation: 0.0f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        var secondResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 8, orientation: 3.0f)],
                captureTimeSeconds: 1.500),
            settings: settings);

        var trackedRobot = Assert.Single(Assert.Single(secondResult.CommittedFrames).Robots);
        Assert.InRange(trackedRobot.AngularVelocityRadPerS, 5.5, Math.PI * 2d);
    }

    /// <summary>
    /// 何を確認しているか: 速度学習後の robot gate が前回観測ではなく predicted position を基準にすることを確認する。
    /// </summary>
    [Fact]
    public void Update_UsesPredictedRobotPositionForGateAfterVelocityIsLearned()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);
        var narrowGateSettings = Fixture.CreateSettings(
            reorderWindowNs: 0,
            mergeWindowNs: 0,
            robotTracker: new TrackerRobotTrackerOverrides
            {
                OutlierLimitMm = 50d,
            });

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 0, y: 0, orientation: 0.0f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 100, y: 0, orientation: 0.0f)],
                captureTimeSeconds: 1.100),
            settings: settings);

        var thirdResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 30,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 200, y: 0, orientation: 0.0f)],
                captureTimeSeconds: 1.200),
            settings: narrowGateSettings);

        var trackedRobot = Assert.Single(Assert.Single(thirdResult.CommittedFrames).Robots);

        Assert.True(trackedRobot.VXMmPerS > 500);
    }

    /// <summary>
    /// 何を確認しているか: robot の measurement noise が Kalman 更新へ反映され、観測値で状態を直接上書きしないことを確認する。
    /// </summary>
    [Fact]
    public void Update_AppliesRobotKalmanMeasurementNoiseInsteadOfOverwritingObservation()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(
            reorderWindowNs: 0,
            mergeWindowNs: 0,
            robotTracker: new TrackerRobotTrackerOverrides
            {
                MeasurementNoise = 1_000_000d,
            });

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 100, y: 200, orientation: 0.1f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        var secondResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 180, y: 260, orientation: 0.9f)],
                captureTimeSeconds: 1.100),
            settings: settings);

        var trackedRobot = Assert.Single(Assert.Single(secondResult.CommittedFrames).Robots);

        Assert.True(trackedRobot.XMm > 100.0);
        Assert.True(trackedRobot.XMm < 180.0);
        Assert.True(trackedRobot.YMm > 200.0);
        Assert.True(trackedRobot.YMm < 260.0);
        Assert.True(trackedRobot.OrientationRad > 0.1);
        Assert.True(trackedRobot.OrientationRad < 0.9);
    }

    /// <summary>
    /// 何を確認しているか: RobotOutlierLimit の設定が速度導出時の外れ値抑制に効くことを確認する。
    /// </summary>
    [Fact]
    public void Update_UsesConfiguredRobotOutlierLimitWhenDerivingVelocity()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(
            reorderWindowNs: 0,
            mergeWindowNs: 0,
            robotTracker: new TrackerRobotTrackerOverrides
            {
                OutlierLimitMm = 50d,
            });

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 100, y: 200, orientation: 0.0f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        var secondResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 220, y: 200, orientation: 0.0f)],
                captureTimeSeconds: 1.100),
            settings: settings);

        var trackedRobot = Assert.Single(Assert.Single(secondResult.CommittedFrames).Robots);

        Assert.Equal(220, trackedRobot.XMm, precision: 3);
        Assert.Equal(0, trackedRobot.VXMmPerS, precision: 3);
        Assert.Equal(0, trackedRobot.VYMmPerS, precision: 3);
        Assert.Equal(0, trackedRobot.AngularVelocityRadPerS, precision: 3);
    }

    /// <summary>
    /// 何を確認しているか: 別 camera に正常な同一 robot ID 観測がある場合、遠方 outlier を merge に混ぜないことを確認する。
    /// </summary>
    [Fact]
    public void Update_DropsFarCameraRobotOutlierWhenAnotherCameraHasSameRobotNearTrack()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 20_000_000);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 0,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 1, x: 5160, y: -2000, orientation: 2.9f)],
                captureTimeSeconds: 1.000),
            settings: settings);
        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 11,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 1, x: 5162, y: -1998, orientation: 2.9f)],
                captureTimeSeconds: 1.005),
            settings: settings);

        // 別 camera に正常な同一 robot ID 観測がある場合、遠方の誤 ID 観測で merged robot が瞬間移動しないことを確認する。
        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 0,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 1, x: -5275, y: -2255, orientation: 3.2f)],
                captureTimeSeconds: 1.100),
            settings: settings);
        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 21,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 1, x: 5161, y: -1997, orientation: 2.9f)],
                captureTimeSeconds: 1.105),
            settings: settings);
        var result = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 30,
                cameraId: 1,
                balls: [TrackerContractTestData.CreateBall()],
                captureTimeSeconds: 1.200),
            settings: settings);

        var trackedRobot = Assert.Single(Assert.Single(result.CommittedFrames).Robots);
        Assert.Equal(TrackerTeam.Yellow, trackedRobot.Team);
        Assert.Equal((uint)1, trackedRobot.RobotId);
        Assert.InRange(trackedRobot.XMm, 5100, 5200);
        Assert.InRange(trackedRobot.YMm, -2050, -1950);
    }

    /// <summary>
    /// 何を確認しているか: 既存別 ID track 近傍への突然の robot id 入れ替わり候補で tracked identity が瞬間移動しないことを確認する。
    /// </summary>
    [Fact]
    public void Update_PrefersExistingRobotIdentityOverSuddenNearbyIdSwitch()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(
            reorderWindowNs: 0,
            mergeWindowNs: 20_000_000);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsBlue:
                [
                    TrackerContractTestData.CreateRobot(robotId: 1, x: 5_540, y: -4_310, orientation: -1.56f),
                    TrackerContractTestData.CreateRobot(robotId: 10, x: 2_840, y: -4_310, orientation: 0.01f),
                ],
                captureTimeSeconds: 1.000),
            settings: settings);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 1, x: 5_541, y: -4_309, orientation: -1.55f)],
                captureTimeSeconds: 1.100),
            settings: settings);
        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 21,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 11, x: 5_540, y: -4_307, orientation: 0.0f)],
                captureTimeSeconds: 1.105),
            settings: settings);
        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 22,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 1, x: 2_841, y: -4_310, orientation: 0.01f)],
                captureTimeSeconds: 1.110),
            settings: settings);
        var flushResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 30,
                cameraId: 1,
                balls: [TrackerContractTestData.CreateBall()],
                captureTimeSeconds: 1.200),
            settings: settings);

        var trackedRobots = Assert.Single(flushResult.CommittedFrames).Robots
            .Where(robot => robot.Team == TrackerTeam.Blue)
            .ToDictionary(robot => robot.RobotId);

        Assert.True(trackedRobots.ContainsKey(1));
        Assert.True(trackedRobots.ContainsKey(10));
        Assert.False(trackedRobots.ContainsKey(11));
        Assert.InRange(trackedRobots[1].XMm, 5_500, 5_580);
        Assert.InRange(trackedRobots[10].XMm, 2_800, 2_880);
    }

    /// <summary>
    /// 何を確認しているか: 1 frame 欠測した robot track が visibility を減衰させながら短期保持されることを確認する。
    /// </summary>
    [Fact]
    public void Update_KeepsRobotTrackAliveAcrossOneMissingFrameWithDecayedVisibility()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);

        var firstResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2, x: 100, y: 200, orientation: 0.5f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        var secondResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                balls: [TrackerContractTestData.CreateBall(x: 300)],
                captureTimeSeconds: 1.200),
            settings: settings);

        var firstRobot = Assert.Single(Assert.Single(firstResult.CommittedFrames).Robots);
        var predictedRobot = Assert.Single(Assert.Single(secondResult.CommittedFrames).Robots);

        Assert.Equal((uint)2, predictedRobot.RobotId);
        Assert.Equal(firstRobot.XMm, predictedRobot.XMm, precision: 3);
        Assert.Equal(firstRobot.YMm, predictedRobot.YMm, precision: 3);
        Assert.True(predictedRobot.Visibility < firstRobot.Visibility);
        Assert.True(predictedRobot.Visibility > 0);
    }

    /// <summary>
    /// 何を確認しているか: robot の output visibility が閾値未満まで落ちたら tracked frame へ出さないことを確認する。
    /// </summary>
    [Fact]
    public void Update_DoesNotEmitRobotTrackAfterOutputVisibilityFallsBelowThreshold()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(
            reorderWindowNs: 0,
            mergeWindowNs: 0,
            robotTracker: new TrackerRobotTrackerOverrides
            {
                VisibilityHalfLifeSeconds = 1.0d,
                OutputVisibilityThreshold = 0.25d,
            });

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 11, x: 100, y: 200, orientation: 0.5f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        var secondResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                balls: [TrackerContractTestData.CreateBall(x: 300)],
                captureTimeSeconds: 3.100),
            settings: settings);

        Assert.Empty(Assert.Single(secondResult.CommittedFrames).Robots);
    }

    /// <summary>
    /// 何を確認しているか: 同一 camera / team の近接 duplicate robot ID を抑制し、重複表示を避けることを確認する。
    /// </summary>
    [Fact]
    public void Update_IgnoresCloseDuplicateRobotIdsFromSameCameraAndTeam()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);

        var result = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsYellow:
                [
                    TrackerContractTestData.CreateRobot(robotId: 1, x: -5539.6f, y: -4310.4f, orientation: -1.567f),
                    TrackerContractTestData.CreateRobot(robotId: 11, x: -5539.2f, y: -4310.4f, orientation: 0.013f),
                ],
                captureTimeSeconds: 1.000),
            settings: settings);

        var trackedRobot = Assert.Single(Assert.Single(result.CommittedFrames).Robots);
        Assert.Equal(TrackerTeam.Yellow, trackedRobot.Team);
        Assert.Equal((uint)1, trackedRobot.RobotId);
    }

    /// <summary>
    /// 何を確認しているか: duplicate 抑制が別 detection group の正当な robot 観測まで消さないことを確認する。
    /// </summary>
    [Fact]
    public void Update_DoesNotApplyCloseDuplicateRobotFilterAcrossDetections()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 50_000_000, mergeWindowNs: 20_000_000);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 1, x: 100, y: 100, orientation: 0.1f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 11,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 11, x: 101, y: 100, orientation: 0.2f)],
                captureTimeSeconds: 1.010),
            settings: settings);

        var flushResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 2,
                balls: [TrackerContractTestData.CreateBall(x: 0, y: 0)],
                captureTimeSeconds: 2.000),
            settings: settings);

        var robotIds = flushResult.CommittedFrames[0].Robots
            .Where(robot => robot.Team == TrackerTeam.Yellow)
            .Select(robot => robot.RobotId)
            .Order()
            .ToList();
        Assert.Equal([(uint)1, (uint)11], robotIds);
    }

    /// <summary>
    /// 何を確認しているか: fresh な別 camera 観測がある場合、stale camera prediction で robot 位置を引っ張らないことを確認する。
    /// </summary>
    [Fact]
    public void Update_DoesNotMergeStaleCameraPredictionWhenAnotherCameraHasFreshRobotObservation()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 50_000_000, mergeWindowNs: 20_000_000);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 4, x: 100, y: 200, orientation: 0.2f)],
                captureTimeSeconds: 1.000),
            settings: settings);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 11,
                cameraId: 2,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 4, x: 140, y: 240, orientation: 0.4f)],
                captureTimeSeconds: 1.010),
            settings: settings);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 8, x: 400, y: 500, orientation: 1.0f)],
                captureTimeSeconds: 2.000),
            settings: settings);

        _ = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 30,
                cameraId: 1,
                robotsYellow: [TrackerContractTestData.CreateRobot(robotId: 4, x: 130, y: 230, orientation: 0.3f)],
                captureTimeSeconds: 3.000),
            settings: settings);

        var flushResult = engine.Update(
            packet: TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 40,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 8, x: 410, y: 510, orientation: 1.1f)],
                captureTimeSeconds: 4.000),
            settings: settings);

        var trackedRobot = Assert.Single(
            Assert.Single(flushResult.CommittedFrames).Robots,
            robot => robot.Team == TrackerTeam.Yellow && robot.RobotId == 4);
        Assert.Equal(130, trackedRobot.XMm, precision: 3);
        Assert.Equal(230, trackedRobot.YMm, precision: 3);
        Assert.Equal(0.3, trackedRobot.OrientationRad, precision: 3);
    }
}
