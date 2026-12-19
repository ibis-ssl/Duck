using Tracker.Core;
using Xunit;

namespace Tracker.Tests;

/// <summary>同じフィールド情報の再送と、リセットが必要な寸法変更を区別する。</summary>
public sealed class TrackerUnchangedGeometryTests
{
    /// <summary>寸法の再送後も、確定した青は予測を続け、短い未確定の青は出力されない。</summary>
    [Fact]
    public void UnchangedGeometryDoesNotReopenStartupOrClearEstablishedBlue()
    {
        var engine = new TrackerEngine();
        var settings = new TrackerEngineSettings();
        engine.Update(Geometry(9000, 6000), settings);
        Observe(1, 1.00, 2);
        for (uint i = 0; i < 7; i++)
        {
            Observe(2 + i, 1.50 + 0.02 * i, 2);
        }

        engine.Update(Geometry(9000, 6000), settings);
        var first = Observe(9, 1.64, 8);
        Assert.Contains(first.Robots, r => r.Team == TrackerTeam.Blue && r.RobotId == 2);
        Assert.DoesNotContain(first.Robots, r => r.RobotId == 8);
        Assert.DoesNotContain(Observe(10, 1.66, 2, 8).Robots, r => r.RobotId == 8);
        Assert.DoesNotContain(Observe(11, 1.68, 2).Robots, r => r.RobotId == 8);

        // 先ほどの候補が失効した後、同じ低い信頼度でも連続して観測すれば採用する。
        for (uint i = 0; i < 4; i++)
        {
            Assert.DoesNotContain(Observe(12 + i, 2.00 + 0.02 * i, 8).Robots, r => r.RobotId == 8);
        }

        Assert.Contains(Observe(16, 2.08, 8).Robots, r => r.Team == TrackerTeam.Blue && r.RobotId == 8);
        Assert.Contains(Observe(17, 2.10).Robots, r => r.Team == TrackerTeam.Blue && r.RobotId == 8);

        TrackerFrame Observe(uint frame, double t, params uint[] ids)
        {
            var detection = new SSL_DetectionFrame { FrameNumber = frame, CameraId = 0, TCapture = t, TSent = t };
            foreach (var id in ids)
            {
                detection.RobotsBlue.Add(new SSL_DetectionRobot
                {
                    RobotId = id, X = id * 100, Y = 200, Orientation = 0.2f, Confidence = 0.22f,
                });
            }
            return Assert.Single(engine.Update(new SSL_WrapperPacket { Detection = detection }, settings).CommittedFrames);
        }
    }

    /// <summary>長さ・幅それぞれで、ゼロは最小の実寸変化を拾い、正のしきい値はちょうどで発火する。</summary>
    [Fact]
    public void FieldSizeResetThresholdIsInclusiveOnlyForAnActualChange()
    {
        foreach (var (before, after, threshold, expected) in new[]
        {
            (9000, 9000, 0, false), (9000, 9001, 0, true), (9000, 8999, 0, true),
            (9000, 9499, 500, false), (9000, 9500, 500, true),
        })
        {
            foreach (var width in new[] { false, true })
            {
                var engine = new TrackerEngine();
                var settings = new TrackerEngineSettings
                {
                    GeometryResetFieldLengthThresholdMm = width ? 500 : threshold,
                    GeometryResetFieldWidthThresholdMm = width ? threshold : 500,
                };
                engine.Update(width ? Geometry(9000, before) : Geometry(before, 6000), settings);
                var result = engine.Update(width ? Geometry(9000, after) : Geometry(after, 6000), settings);
                Assert.Equal(expected, result.EmittedEvents.Any(ev => ev.Kind == TrackerEventKind.GeometryReset));
            }
        }
    }

    private static SSL_WrapperPacket Geometry(int length, int width) => new()
    {
        Geometry = new SSL_GeometryData
        {
            Field = new SSL_GeometryFieldSize
            {
                FieldLength = length, FieldWidth = width, GoalWidth = 400, GoalDepth = 180, BoundaryWidth = 300,
            },
        },
    };
}
