using Tracker.Core;
using Tracker.Tests.Contracts;
using static Tracker.Tests.Contracts.TrackerContractTestData;

namespace Tracker.Tests;

/// <summary>
/// 同じ撮影での重複を機体番号で判定し、他の機体に影響させないことを検証する。
/// </summary>
public sealed class TrackerEngineCloseRobotDuplicateContractTests(TrackerContractFixture fixture) : IClassFixture<TrackerContractFixture>
{
    /// <summary>近い別番号は両方追跡し、同一番号の重複だけを欠測扱いにする。</summary>
    [Fact]
    public void Update_IgnoresOnlyAmbiguousIds()
    {
        var frame = TrackSingleDetection([CreateRobot(1), CreateRobot(2), CreateRobot(3), CreateRobot(3)]);
        Assert.Equal([1u, 2u], frame.Robots.Select(robot => robot.RobotId).Order());
    }

    /// <summary>信頼度は採否条件に使わず、座標と向きが有限の検出を残す。</summary>
    [Fact]
    public void Update_DoesNotRequireConfidence()
    {
        Assert.Equal(3u, Assert.Single(TrackSingleDetection([CreateRobot(3, confidence: float.NaN)]).Robots).RobotId);
    }

    /// <summary>
    /// 同じ確定フレームに近接観測が入っても、カメラまたはチームが違えば別 ID の観測が残ることを確認する。
    /// </summary>
    [Fact]
    public void Update_PreservesNearbyRobotsAcrossCamerasAndTeams()
    {
        var engine = fixture.CreateEngine();
        var settings = fixture.CreateSettings(reorderWindowNs: 50_000_000, mergeWindowNs: 20_000_000);
        _ = engine.Update(CreateDetectionPacket(
            frameNumber: 1,
            cameraId: 1,
            robotsYellow: [CreateRobot(robotId: 1)],
            robotsBlue: [CreateRobot(robotId: 2, x: 1)]), settings);
        _ = engine.Update(CreateDetectionPacket(
            frameNumber: 2,
            cameraId: 2,
            robotsYellow: [CreateRobot(robotId: 3, x: 2)],
            captureTimeSeconds: 1.010), settings);

        var result = engine.Update(CreateDetectionPacket(frameNumber: 3, captureTimeSeconds: 2.0), settings);

        var frame = Assert.Single(result.CommittedFrames);
        Assert.Equal(
            [(1u, TrackerTeam.Yellow), (2u, TrackerTeam.Blue), (3u, TrackerTeam.Yellow)],
            frame.Robots.OrderBy(robot => robot.RobotId).Select(robot => (robot.RobotId, robot.Team)));
    }

    /// <summary>
    /// 同じカメラの同じフレームに同じ機体が二重に写っても、順序や信頼度によらず
    /// 両方とも採用せず、直前の追跡値から予測することを確認する。
    /// </summary>
    [Theory]
    [InlineData(false, 1f, 1f)]
    [InlineData(true, 1f, 1f)]
    [InlineData(false, 1f, 0.9f)]
    [InlineData(true, 0.9f, 1f)]
    public void Update_PredictsForDuplicateIdInOneDetection(bool reverse, float nearConfidence, float farConfidence)
    {
        var engine = fixture.CreateEngine();
        var settings = fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);
        _ = engine.Update(CreateDetectionPacket(robotsBlue: [CreateRobot(robotId: 3, x: -1677)]), settings);

        var near = CreateRobot(robotId: 3, x: -1673, confidence: nearConfidence);
        var far = CreateRobot(robotId: 3, x: -3855, confidence: farConfidence);
        var result = engine.Update(CreateDetectionPacket(
            frameNumber: 2,
            robotsBlue: reverse ? [far, near] : [near, far],
            captureTimeSeconds: 1.016,
            sentTimeSeconds: 1.016), settings);

        var robot = Assert.Single(Assert.Single(result.CommittedFrames).Robots);
        Assert.Equal(TrackerTeam.Blue, robot.Team);
        Assert.Equal(3u, robot.RobotId);
        Assert.Equal(-1677d, robot.XMm, precision: 3);
    }


    /// <summary>
    /// 座標・向きのいずれかが有限でない観測は、単独でも採用せず、
    /// 同じ機体の有効な観測があれば入力順にかかわらずその観測を残すことを確認する。
    /// </summary>
    [Theory]
    [InlineData(float.NaN, 0f, 0f, 1f)]
    [InlineData(0f, float.NaN, 0f, 1f)]
    [InlineData(0f, 0f, float.NaN, 1f)]
    public void Update_IgnoresNonFiniteRobotObservations(float x, float y, float orientation, float confidence)
    {
        var invalid = CreateRobot(3, x, y, orientation, confidence);
        var valid = CreateRobot(robotId: 3, x: 100f, orientation: 0.5f);

        Assert.Empty(TrackSingleDetection([invalid]).Robots);
        foreach (var frame in new[] { TrackSingleDetection([invalid, valid]), TrackSingleDetection([valid, invalid]) })
        {
            var robot = Assert.Single(frame.Robots);
            Assert.Equal(3u, robot.RobotId);
            Assert.Equal(100d, robot.XMm, precision: 3);
            Assert.Equal(0.5d, robot.OrientationRad, precision: 5);
        }
    }

    private TrackerFrame TrackSingleDetection(SSL_DetectionRobot[] robots)
    {
        var engine = fixture.CreateEngine();
        var settings = fixture.CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);
        var result = engine.Update(CreateDetectionPacket(robotsYellow: robots), settings);
        return Assert.Single(result.CommittedFrames);
    }
}
