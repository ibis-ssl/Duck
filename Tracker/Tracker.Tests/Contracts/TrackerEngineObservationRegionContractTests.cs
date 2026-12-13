using Tracker.Core;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>
/// 何を確認しているか: 観測領域が時系列確定後、追跡候補の近接抑制・外れ値除外・対応付けより前にだけ適用されることを検証する。
/// </summary>
public sealed class TrackerEngineObservationRegionContractTests : IClassFixture<TrackerContractFixture>
{
    private static readonly TrackerObservationRegion Region = new(-20, 20, -20, 20);
    private readonly TrackerContractFixture fixture;

    public TrackerEngineObservationRegionContractTests(TrackerContractFixture fixture)
    {
        this.fixture = fixture;
    }

    /// <summary>
    /// 同番号の領域外観測を候補選定前に除き、未加工入力の順番と識別情報を保持する。
    /// </summary>
    [Fact]
    public void Update_FiltersOutsideSameIdBeforeTrackingAndPreservesRawDetection()
    {
        var engine = fixture.CreateEngine();
        var settings = CreateSettings(observationRegion: Region);
        var packet = TrackerContractTestData.CreateDetectionPacket(
            frameNumber: 42,
            cameraId: 3,
            robotsYellow:
            [
                TrackerContractTestData.CreateRobot(robotId: 7, x: 200, confidence: 1f),
                TrackerContractTestData.CreateRobot(robotId: 7, x: 10, confidence: 0.5f),
            ],
            balls:
            [
                TrackerContractTestData.CreateBall(x: 200),
                TrackerContractTestData.CreateBall(x: 10),
            ],
            captureTimeSeconds: 1.25);

        var result = engine.Update(packet, settings);
        var frame = Assert.Single(result.CommittedFrames);

        Assert.Equal(10, Assert.Single(frame.Robots).XMm, precision: 3);
        Assert.Equal(10, Assert.Single(frame.Balls).XMm, precision: 3);
        var raw = Assert.Single(frame.SourceDetections);
        Assert.Equal((uint)42, raw.SourceFrameNumber);
        Assert.Equal((uint)3, raw.CameraId);
        Assert.Equal(1_250_000_000L, raw.EventTimestampNs);
        Assert.Equal([200f, 10f], raw.RobotsYellow.Select(robot => robot.X));
        Assert.Equal([200f, 10f], raw.Balls.Select(ball => ball.X));
    }

    /// <summary>
    /// 領域外の高信頼度・別 ID の近接ロボットが領域内候補を duplicate 判定で抑制しない。
    /// </summary>
    [Fact]
    public void Update_FiltersOutsideNearbyDifferentIdBeforeDuplicateSuppression()
    {
        var engine = fixture.CreateEngine();
        var settings = CreateSettings(observationRegion: Region);
        var result = engine.Update(
            TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 1,
                cameraId: 1,
                robotsYellow:
                [
                    TrackerContractTestData.CreateRobot(robotId: 1, x: 0, confidence: 0.5f),
                    TrackerContractTestData.CreateRobot(robotId: 2, x: 50, confidence: 1f),
                ]),
            settings);

        var frame = Assert.Single(result.CommittedFrames);
        Assert.Equal(1u, Assert.Single(frame.Robots).RobotId);
        Assert.Equal([0f, 50f], Assert.Single(frame.SourceDetections).RobotsYellow.Select(robot => robot.X));
    }

    /// <summary>
    /// マルチカメラの外側観測を除外してからロボットの外れ値判定とボール対応付けを行い、元の両カメラを記録する。
    /// </summary>
    [Fact]
    public void Update_FiltersOutsideObservationBeforeMultiCameraOutlierAndBallAssociation()
    {
        var engine = fixture.CreateEngine();
        var settings = CreateSettings(observationRegion: Region, reorderWindowNs: 50_000_000, mergeWindowNs: 20_000_000);

        _ = engine.Update(
            TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                cameraId: 1,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 5, x: 19)],
                balls: [TrackerContractTestData.CreateBall(x: 19)],
                captureTimeSeconds: 1.000),
            settings);
        _ = engine.Update(
            TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 11,
                cameraId: 2,
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 5, x: 20.1f)],
                balls: [TrackerContractTestData.CreateBall(x: 20.1f)],
                captureTimeSeconds: 1.010),
            settings);

        var flush = engine.Update(
            TrackerContractTestData.CreateDetectionPacket(frameNumber: 20, captureTimeSeconds: 2.000),
            settings);

        var frame = Assert.Single(flush.CommittedFrames);
        Assert.Equal(19, Assert.Single(frame.Robots).XMm, precision: 3);
        Assert.Equal(19, Assert.Single(frame.Balls).XMm, precision: 3);
        Assert.Equal([1u, 2u], frame.SourceDetections.Select(detection => detection.CameraId));
        Assert.Equal([10u, 11u], frame.SourceDetections.Select(detection => detection.SourceFrameNumber));
        Assert.Equal([19f, 20.1f], frame.SourceDetections.SelectMany(detection => detection.RobotsBlue).Select(robot => robot.X));
        Assert.Equal([19f, 20.1f], frame.SourceDetections.SelectMany(detection => detection.Balls).Select(ball => ball.X));
    }

    /// <summary>
    /// 四辺・角を含み、四辺の直外にある ball を候補から除く。
    /// </summary>
    [Theory]
    [InlineData(-20f, 0f, true)]
    [InlineData(20f, 0f, true)]
    [InlineData(0f, -20f, true)]
    [InlineData(0f, 20f, true)]
    [InlineData(-20f, -20f, true)]
    [InlineData(-20f, 20f, true)]
    [InlineData(20f, -20f, true)]
    [InlineData(20f, 20f, true)]
    [InlineData(-20.001f, 0f, false)]
    [InlineData(20.001f, 0f, false)]
    [InlineData(0f, -20.001f, false)]
    [InlineData(0f, 20.001f, false)]
    public void Update_IncludesRegionBoundaryAndExcludesJustOutside(float xMm, float yMm, bool expectedInside)
    {
        var engine = fixture.CreateEngine();
        var result = engine.Update(
            TrackerContractTestData.CreateDetectionPacket(balls: [TrackerContractTestData.CreateBall(x: xMm, y: yMm)]),
            CreateSettings(observationRegion: Region));

        var frame = Assert.Single(result.CommittedFrames);
        Assert.Equal(expectedInside, frame.Balls.Count == 1);
        Assert.Single(frame.SourceDetections);
        Assert.Single(Assert.Single(frame.SourceDetections).Balls);
    }

    /// <summary>
    /// 全観測が領域外でも時系列確定と未加工保存を続け、null 領域は従来どおり全域を追跡する。
    /// </summary>
    [Fact]
    public void Update_CommitsAllOutsideGroupAndNullRegionKeepsWholeFieldBehavior()
    {
        var filteredEngine = fixture.CreateEngine();
        var filteredSettings = CreateSettings(observationRegion: Region);
        _ = filteredEngine.Update(
            TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 69,
                balls: [TrackerContractTestData.CreateBall(x: 10)],
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 8, y: -10)],
                captureTimeSeconds: 0.9),
            filteredSettings);
        var filteredResult = filteredEngine.Update(
            TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 70,
                cameraId: 4,
                balls: [TrackerContractTestData.CreateBall(x: 200)],
                robotsBlue: [TrackerContractTestData.CreateRobot(robotId: 8, y: -200)],
                captureTimeSeconds: 1.0),
            filteredSettings);

        var filteredFrame = Assert.Single(filteredResult.CommittedFrames);
        Assert.Single(filteredFrame.Balls);
        Assert.Single(filteredFrame.Robots);
        Assert.InRange(filteredFrame.Balls[0].XMm, 0, 20);
        Assert.InRange(filteredFrame.Robots[0].YMm, -20, 0);
        Assert.True(filteredFrame.Balls[0].Visibility < 1f);
        Assert.True(filteredFrame.Robots[0].Visibility < 1f);
        Assert.Equal(1_000_000_000L, filteredFrame.DataTimestampNs);
        var retained = Assert.Single(filteredFrame.SourceDetections);
        Assert.Equal((uint)70, retained.SourceFrameNumber);
        Assert.Equal((uint)4, retained.CameraId);
        Assert.Single(retained.Balls);
        Assert.Single(retained.RobotsBlue);

        var unfilteredEngine = fixture.CreateEngine();
        var unfilteredResult = unfilteredEngine.Update(
            TrackerContractTestData.CreateDetectionPacket(balls: [TrackerContractTestData.CreateBall(x: 200)]),
            CreateSettings(observationRegion: null));

        Assert.Single(Assert.Single(unfilteredResult.CommittedFrames).Balls);
    }

    /// <summary>
    /// 領域を含む球の競技フィールド退出は従来どおり検出する。
    /// </summary>
    [Fact]
    public void Update_StillDetectsFieldExitWhenRegionContainsBallTrajectory()
    {
        var engine = fixture.CreateEngine();
        var settings = CreateSettings(
            observationRegion: new TrackerObservationRegion(-7_000, 7_000, -5_000, 5_000));
        _ = engine.Update(
            TrackerContractTestData.CreateGeometryPacket(fieldLength: 12_000, fieldWidth: 9_000),
            settings);
        _ = engine.Update(
            TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 10,
                balls: [TrackerContractTestData.CreateBall(x: 100, y: 4_450)],
                captureTimeSeconds: 1.0),
            settings);

        var result = engine.Update(
            TrackerContractTestData.CreateDetectionPacket(
                frameNumber: 20,
                balls: [TrackerContractTestData.CreateBall(x: 120, y: 4_550)],
                captureTimeSeconds: 1.1),
            settings);

        var frame = Assert.Single(result.CommittedFrames);
        var leftField = Assert.IsType<BallLeftFieldState>(frame.BallLeftField);
        Assert.True(leftField.IsOutOfField);
        Assert.Equal("touch-line", leftField.BoundaryName);
        Assert.Contains(TrackerEventKind.BallLeftField, result.EmittedEvents.Select(item => item.Kind));
    }

    /// <summary>
    /// 有限値でない矩形と軸の逆転を拒否する。
    /// </summary>
    [Fact]
    public void ObservationRegion_RejectsNonFiniteOrReversedBounds()
    {
        Assert.ThrowsAny<ArgumentException>(() => new TrackerObservationRegion(double.NaN, 20, -20, 20));
        Assert.ThrowsAny<ArgumentException>(() => new TrackerObservationRegion(20, -20, -20, 20));
        Assert.ThrowsAny<ArgumentException>(() => new TrackerObservationRegion(-20, 20, 20, -20));
    }

    private TrackerEngineSettings CreateSettings(
        TrackerObservationRegion? observationRegion,
        long reorderWindowNs = 0,
        long mergeWindowNs = 0)
    {
        return new TrackerEngineSettings
        {
            ReorderWindowNs = reorderWindowNs,
            MergeWindowNs = mergeWindowNs,
            ObservationRegion = observationRegion,
        };
    }
}
