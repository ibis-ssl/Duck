using System.Net;
using static Tracker.Tests.GoalCenterSnapshot;

namespace Tracker.Tests;

/// <summary>同じ試走の生 Vision による、得点後の中央の空き確認を検証します。</summary>
public sealed class WindowsGoalCenterSnapshotTests
{
    private static readonly IPEndPoint Source = new(IPAddress.Loopback, 18500);

    /// <summary>近い機体、欠測、不正な ID、別カメラの別撮影、発信元の混入では中央を空きと判定しません。</summary>
    [Theory]
    [InlineData("valid", true)]
    [InlineData("reversed", true)]
    [InlineData("missing", false)]
    [InlineData("unexpected", false)]
    [InlineData("duplicate", false)]
    [InlineData("unidentified", false)]
    [InlineData("other_camera", false)]
    [InlineData("other_frame", false)]
    [InlineData("other_capture", false)]
    [InlineData("other_source", false)]
    [InlineData("non_finite", false)]
    [InlineData("missing_x", false)]
    [InlineData("boundary", false)]
    [InlineData("near_overlap", false)]
    [InlineData("far_overlap", true)]
    [InlineData("previous_stop", false)]
    [InlineData("stale", false)]
    [InlineData("before_pair", false)]
    [InlineData("same_capture", false)]
    [InlineData("missing_baseline", false)]
    [InlineData("missing_camera_id", false)]
    [InlineData("missing_frame_number", false)]
    [InlineData("invalid_capture", false)]
    [InlineData("future", false)]
    public void ObserveFixedRosterAcrossCameras(string scenario, bool clear)
    {
        var clock = new Clock();
        var a = new CameraFrame(Source, new() { FrameNumber = 11, CameraId = 0, TCapture = 1.1 }, 120);
        var b = new CameraFrame(Source, new() { FrameNumber = 11, CameraId = 1, TCapture = 1.1 }, 130);
        for (uint id = 0; id < 11; id++)
        {
            a.Frame.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = id, X = -600, Y = 0 });
            b.Frame.RobotsBlue.Add(new SSL_DetectionRobot { RobotId = id, X = 600, Y = 0 });
        }
        var yellow = a.Frame.RobotsYellow[5];
        switch (scenario)
        {
            case "reversed": (a, b) = (b, a); break;
            case "missing": a.Frame.RobotsYellow.RemoveAt(5); break;
            case "unexpected": yellow.RobotId = 11; break;
            case "duplicate": a.Frame.RobotsYellow.Add(yellow.Clone()); break;
            case "unidentified": yellow.ClearRobotId(); break;
            case "other_camera": b.Frame.CameraId = 0; break;
            case "other_frame": b.Frame.FrameNumber = 10; break;
            case "other_capture": b.Frame.TCapture = 1.0; break;
            case "other_source": b = b with { Source = new(IPAddress.Loopback, 18501) }; break;
            case "non_finite": yellow.Y = float.NaN; break;
            case "missing_x": yellow.ClearX(); break;
            case "boundary": yellow.X = -540; break;
            case "near_overlap": b.Frame.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = 5, X = -531, Y = 0 }); break;
            case "far_overlap": b.Frame.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = 5, X = -552, Y = 0 }); break;
            case "previous_stop": a = a with { Received = 100 }; break;
            case "stale": a = a with { Received = 101 }; break;
            case "before_pair": b = b with { Received = 191 }; break;
            case "missing_camera_id": a.Frame.ClearCameraId(); break;
            case "missing_frame_number": a.Frame.ClearFrameNumber(); break;
            case "invalid_capture": b.Frame.TCapture = a.Frame.TCapture = double.PositiveInfinity; break;
        }

        var snapshot = Read(Source, a, b);
        var preceding = scenario switch { "same_capture" => 1.1, "missing_baseline" => 0, _ => 1 };
        Assert.Equal(clear, snapshot?.IsClearAfter(preceding, 100, scenario == "future" ? 211 : 190, clock) == true);
        if (scenario == "far_overlap")
        {
            Assert.Equal(22, snapshot!.Positions.Count);
            Assert.Equal(552, snapshot.Positions.Single(x => x.Yellow && x.Id == 5).Radius);
        }
    }

    private sealed class Clock : TimeProvider
    {
        /// <summary>判定の前後関係をミリ秒単位で固定します。</summary>
        public override long TimestampFrequency => 1000;
        /// <summary>判定時刻を 210 ミリ秒とします。</summary>
        public override long GetTimestamp() => 210;
    }
}
