using System.Text.Json;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;

namespace Tracker.Tests;

/// <summary>本体設定から選んだロボット追跡と、比較用ブロック、旧録画との対応を検証する。</summary>
public sealed class RuntimeRobotTrackingTests
{
    private static readonly TrackerEngineSettings Er = new() { RobotTrackingMode = RobotTrackingMode.ErForce };

    /// <summary>実行用の全 ER が比較入口の本家設定と同じ座標・速度を返し、球の結果は従来のままになる。</summary>
    [Fact]
    public void SelectedEngineUsesTheReferenceBlocksAndKeepsBallTracking()
    {
        var live = new TrackerEngine();
        var comparison = TrackerEngine.ForRobotComparison(RobotTrackingParts.ErForce);
        var legacy = new TrackerEngine();
        var different = false;
        for (var i = 0; i < 12; i++)
        {
            var packet = Packet(i);
            var actual = Assert.Single(live.Update(packet, Er).CommittedFrames);
            var expected = Assert.Single(comparison.Update(packet, new()).CommittedFrames);
            var previous = Assert.Single(legacy.Update(packet, new()).CommittedFrames);
            Assert.Equal(JsonSerializer.Serialize(expected.Robots), JsonSerializer.Serialize(actual.Robots));
            Assert.Single(actual.Balls);
            Assert.Equal(JsonSerializer.Serialize(previous.Balls), JsonSerializer.Serialize(actual.Balls));
            different |= Assert.Single(actual.Robots).VXMmPerS != Assert.Single(previous.Robots).VXMmPerS;
        }
        Assert.True(different);
    }

    /// <summary>番号・向きがない検出、非有限値、同じ機体の複数候補で他機体や球を失わず、比較時は不備を伝える。</summary>
    [Fact]
    public void AmbiguousDetectionDoesNotInvalidateOtherRobotsOrRawRecording()
    {
        var packet = Packet(0);
        packet.Detection.RobotsYellow.Add(new SSL_DetectionRobot { X = 10, Y = 0, Orientation = 0 });
        packet.Detection.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = 1, X = 0, Y = 0 });
        packet.Detection.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = 2, X = float.NaN, Y = 0, Orientation = 0 });
        foreach (var x in new[] { 50, 150, 600 })
        {
            packet.Detection.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = 3, X = x, Y = 0, Orientation = 0 });
        }

        var frame = Assert.Single(new TrackerEngine().Update(packet, Er).CommittedFrames);
        Assert.Single(frame.Balls);
        Assert.Equal(TrackerTeam.Blue, Assert.Single(frame.Robots).Team);
        Assert.Equal(6, Assert.Single(frame.SourceDetections).RobotsYellow.Count);
        var comparison = TrackerEngine.ForRobotComparison(RobotTrackingParts.ErForce);
        Assert.Throws<InvalidDataException>(() => comparison.Update(packet, Er));
    }

    /// <summary>方式未記録の MCAP は Duck で再計算し、未知の方式を勝手に Duck として再生しない。</summary>
    [Fact]
    public void ReplayDistinguishesAbsentModeFromInvalidMode()
    {
        var data = JsonSerializer.SerializeToNode(Er)!.AsObject();
        data["AreaSelection"] = JsonSerializer.SerializeToNode(new
        {
            Enabled = false, Scope = "all-field", CoordinateSystem = "ssl-field-center", Units = "mm",
        });
        TrackerEngineSettings Read() => RecordingMcapSettingsValidator.Read(
            new("initial", JsonSerializer.SerializeToElement(data), DateTimeOffset.UnixEpoch));

        Assert.Equal(RobotTrackingMode.ErForce, Read().RobotTrackingMode);
        Assert.True(data.Remove("RobotTrackingMode"));
        Assert.Equal(RobotTrackingMode.Duck, Read().RobotTrackingMode);
        data["RobotTrackingMode"] = "unknown";
        Assert.Throws<InvalidDataException>(Read);
        data["RobotTrackingMode"] = 1;
        Assert.Throws<InvalidDataException>(Read);
    }

    internal static SSL_WrapperPacket Packet(int i) => new()
    {
        Detection = new SSL_DetectionFrame
        {
            FrameNumber = (uint)i + 1,
            CameraId = 0,
            TCapture = (100 + 16 * i) / 1000d,
            TSent = (110 + 16 * i) / 1000d,
            RobotsBlue =
            {
                new SSL_DetectionRobot
                {
                    RobotId = 0, X = -400 + 16 * Math.Min(4, i), Y = 125 + 4 * Math.Min(4, i),
                    Orientation = 0, Confidence = 1, PixelX = 1, PixelY = 1,
                },
            },
            Balls = { new SSL_DetectionBall { X = 1800 + 4 * i, Y = 200, Confidence = 1, PixelX = 1, PixelY = 1 } },
        },
    };
}
