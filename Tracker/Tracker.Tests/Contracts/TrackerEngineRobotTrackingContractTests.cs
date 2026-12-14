using Tracker.Core;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>
/// 何を確認しているか: TrackerEngine の robot tracking、Kalman 更新、duplicate / outlier 抑制 contract を検証する。
/// </summary>
public class TrackerEngineRobotTrackingContractTests : TrackerEngineContractTestBase, IClassFixture<TrackerContractFixture>
{
    /// <summary>共通の試験環境を使う。</summary>
    public TrackerEngineRobotTrackingContractTests(TrackerContractFixture fixture)
        : base(fixture)
    {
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
        Assert.Equal(108.995, mergedRobot.XMm, precision: 3);
        Assert.Equal(208.995, mergedRobot.YMm, precision: 3);
        Assert.Equal(0.236, mergedRobot.OrientationRad, precision: 3);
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

        Assert.Equal(310.583, trackedRobot.VXMmPerS, precision: 3);
        Assert.Equal(414.110, trackedRobot.VYMmPerS, precision: 3);
        Assert.Equal(1.219, trackedRobot.AngularVelocityRadPerS, precision: 3);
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
    /// 何を確認しているか: 同じ速度で動く機体の追跡が継続することを確認する。
    /// </summary>
    [Fact]
    public void Update_ContinuesTrackingMovingRobot()
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);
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
            settings: settings);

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
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);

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
    /// 何を確認しているか: 欠測しても保持期間中の機体は可視性を維持する。
    /// </summary>
    [Fact]
    public void Update_KeepsRobotTrackAliveAcrossOneMissingFrameWithoutVisibilityDecay()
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
        Assert.Equal(1f, predictedRobot.Visibility);
        Assert.False(predictedRobot.HasBallContact);
    }

    /// <summary>保持期限ちょうどまで予測を出し、期限を越えたら出力しないことを検証する。</summary>
    /// <param name="count">同一カメラの連続観測数。</param>
    /// <param name="lifetimeMs">最後の観測からの保持時間（ミリ秒）。</param>
    [Theory]
    [InlineData(1, 200)]
    [InlineData(8, 1000)]
    public void Update_ExpiresUnobservedRobotAfterLifetime(int count, int lifetimeMs)
    {
        var engine = Fixture.CreateEngine();
        var settings = Fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);
        for (var i = 0; i < count; i++)
        {
            engine.Update(TrackerContractTestData.CreateDetectionPacket(
                frameNumber: (uint)i + 1, cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 2)],
                captureTimeSeconds: 1.0 + i * 0.016), settings);
        }

        var expiry = 1.0 + (count - 1) * 0.016 + lifetimeMs / 1000.0;
        var last = engine.Update(TrackerContractTestData.CreateDetectionPacket(
            frameNumber: 30, cameraId: 1, captureTimeSeconds: expiry), settings);
        var after = engine.Update(TrackerContractTestData.CreateDetectionPacket(
            frameNumber: 31, cameraId: 1, captureTimeSeconds: expiry + 0.001), settings);
        Assert.Single(Assert.Single(last.CommittedFrames).Robots);
        Assert.Empty(Assert.Single(after.CommittedFrames).Robots);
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

}
