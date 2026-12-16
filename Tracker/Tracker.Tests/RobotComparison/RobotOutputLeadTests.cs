using Tracker.Core;

namespace Tracker.Tests;

/// <summary>出力補正を明示した場合に限り、観測で裏付けた進行分だけを補うことを検証する。</summary>
public sealed class RobotOutputLeadTests
{
    private static readonly TrackerEngineSettings Settings = new() { ReorderWindowNs = 10_000_000, MergeWindowNs = 20_000_000 };

    /// <summary>等速、減速、急停止、直角旋回、反転、欠測で、同じ撮影を既定と実験用の両方に流す。</summary>
    [Theory]
    [InlineData("steady")]
    [InlineData("brake")]
    [InlineData("stop")]
    [InlineData("turn")]
    [InlineData("reverse")]
    [InlineData("drop")]
    public void MovingErrorFallsWithoutIncreasingPeakError(string action)
    {
        foreach (var speed in new[] { 300, 600, 800, 1000, 1250, 1450, 1800, 2700 })
        foreach (var noise in new[] { 0, 2, 4 })
        foreach (var offset in new[] { 0, 4, 8, 12, 16, 20, 24, 28 })
        foreach (var camera in new[] { 0, 1 })
        {
            var original = new TrackerEngine();
            var candidate = new TrackerEngine { EnableRobotOutputLead = true };
            var random = new Random(34817 + offset * 13 + camera * 7 + speed);
            var change = 1360 + offset;
            var before = new Errors();
            var after = new Errors();
            for (var t = 0; t < 2080; t += 16)
            {
                var truth = Position(action, t, change, speed);
                var missed = action == "drop" && Math.Abs(t - change) <= 55;
                var packet = missed ? Packet(t, (uint)camera, 0, 0) : Packet(t, (uint)camera, truth.X + Noise(), truth.Y + Noise());
                if (missed)
                {
                    packet.Detection.RobotsBlue.Clear();
                }

                var baseline = original.Update(packet, Settings).CommittedFrames;
                var trial = candidate.Update(packet, Settings).CommittedFrames;
                Assert.Equal(baseline.Count, trial.Count);
                foreach (var (oldFrame, newFrame) in baseline.Zip(trial))
                {
                    Assert.Equal(oldFrame.DataTimestampNs, newFrame.DataTimestampNs);
                    var oldRobot = Assert.Single(oldFrame.Robots);
                    var newRobot = Assert.Single(newFrame.Robots);
                    Assert.Equal(oldRobot.VXMmPerS, newRobot.VXMmPerS);
                    Assert.Equal(oldRobot.VYMmPerS, newRobot.VYMmPerS);
                    Assert.InRange(double.Hypot(newRobot.XMm - oldRobot.XMm, newRobot.YMm - oldRobot.YMm), 0, 8.000001);
                    before.Observe(oldRobot, t, change, truth);
                    after.Observe(newRobot, t, change, truth);
                    if (after.Step >= 120)
                    {
                        Assert.InRange(after.Step, 120, before.Step);
                    }
                }
            }

            var condition = $"{action}, {speed} mm/s, σ={noise} mm, +{offset} ms, camera={camera}";
            Assert.True(after.Peak <= before.Peak && after.AtChange <= before.AtChange && after.Late <= before.Late, condition);
            Assert.True(after.Moving <= before.Moving, condition);
            if (speed == 1000 && noise == 0)
            {
                Assert.True(after.Moving < before.Moving * 0.6, condition);
            }

            double Noise() => noise * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
        }
    }

    /// <summary>未確定の同一カメラ撮影で停止、欠測、重複、異常値を検出したら位置を進めない。</summary>
    [Theory]
    [InlineData("stop")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("invalid")]
    [InlineData("contact")]
    [InlineData("nearby")]
    [InlineData("region")]
    public void UncertainOrExcludedOutputMatchesDefault(string reason)
    {
        var settings = new TrackerEngineSettings
        {
            ReorderWindowNs = Settings.ReorderWindowNs,
            MergeWindowNs = Settings.MergeWindowNs,
            ErForceNearbyIdRejection = reason == "nearby",
            ObservationRegion = reason == "region" ? new TrackerObservationRegion(-3000, 3000, -1000, 1000) : null,
        };
        var original = new TrackerEngine();
        var candidate = new TrackerEngine { EnableRobotOutputLead = true };
        for (var t = 0; t <= 1280; t += 16)
        {
            var packet = Packet(t, 0, t, 0);
            if (reason == "contact")
            {
                packet.Detection.Balls.Add(new SSL_DetectionBall { X = 1404, Y = 0, PixelX = 0, PixelY = 0, Confidence = 1 });
            }
            if (t == 1280)
            {
                var robots = packet.Detection.RobotsBlue;
                switch (reason)
                {
                    case "stop": robots[0].X = 1264; break;
                    case "missing": robots.Clear(); break;
                    case "duplicate": robots.Add(robots[0].Clone()); break;
                    case "invalid": robots[0].X = float.NaN; break;
                }
            }

            var baseline = original.Update(packet, settings);
            var trial = candidate.Update(packet, settings);
            if (t == 1280)
            {
                var expected = Assert.Single(baseline.CommittedFrames);
                var actual = Assert.Single(trial.CommittedFrames);
                Assert.Equal(Assert.Single(expected.Robots).XMm, Assert.Single(actual.Robots).XMm);
                Assert.Equal(expected.LatestContact?.IsInContact, actual.LatestContact?.IsInContact);
                Assert.Equal(expected.SourceDetections.Count, actual.SourceDetections.Count);
            }
        }
    }

    private static (double X, double Y) Position(string action, int t, int change, int speed)
    {
        var s = speed / 1000d;
        var braking = Math.Clamp(t - change + speed / 5d, 0, speed / 5d);
        return action switch
        {
            "steady" => (s * t, 0),
            "turn" => (s * Math.Min(t, change), s * Math.Max(0, t - change)),
            "reverse" => (s * (t <= change ? t : 2 * change - t), 0),
            "brake" => (s * Math.Min(t, change) - 0.0025 * braking * braking, 0),
            _ => (s * Math.Min(t, change), 0),
        };
    }

    private static SSL_WrapperPacket Packet(int t, uint camera, double x, double y) => new()
    {
        Detection = new SSL_DetectionFrame
        {
            CameraId = camera, FrameNumber = (uint)(t / 16 + 1), TCapture = 10 + t * 0.001, TSent = 10 + t * 0.001,
            RobotsBlue =
            {
                new SSL_DetectionRobot { RobotId = 1, X = (float)x, Y = (float)y, Orientation = 0, Confidence = 1, PixelX = 0, PixelY = 0 },
            },
        },
    };

    private sealed class Errors
    {
        private TrackedRobotState? previous;
        internal double Peak, AtChange, Late, Step, Moving;

        internal void Observe(TrackedRobotState robot, int t, int change, (double X, double Y) truth)
        {
            if (t >= 320)
            {
                var error = double.Hypot(robot.XMm - truth.X, robot.YMm - truth.Y);
                Peak = Math.Max(Peak, error);
                if (t >= change && t < change + 100) AtChange = Math.Max(AtChange, error);
                if (t >= change + 150) Late = Math.Max(Late, error);
                if (t is >= 480 and < 800) Moving += error;
                if (previous is not null)
                {
                    Step = double.Hypot(robot.XMm - previous.XMm, robot.YMm - previous.YMm);
                }
            }
            previous = robot;
        }
    }
}
