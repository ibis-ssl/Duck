using System.Globalization;
using Tracker.CaptureReplay;
using Tracker.Core;

namespace Tracker.Tests;

/// <summary>実際の TrackerEngine.Update と単体比較が同じロボット処理を使うことを検証する。</summary>
public sealed class RobotComparisonEngineTests
{
    private static readonly TrackerEngineSettings Immediate = new() { ReorderWindowNs = 0, MergeWindowNs = 0 };

    /// <summary>全撮影を採用する 1 カメラの停止例で、64 構成の各計算結果を両入口から比較する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedBlocksProduceEqualResultsWithTheSameObservationStream(bool alignNoise)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "RobotComparison", "input.tsv");
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var status = CaptureReplayCommand.Run(
            ["compare-robots", file, "--parts", "matrix", "--parameters", alignNoise ? "aligned" : "native"],
            output, errors);
        Assert.True(status == 0, errors.ToString());
        var frames = File.ReadLines(file).Where(row => row.StartsWith("brake\t", StringComparison.Ordinal))
            .Select(row => row.Split('\t')).ToArray();
        var matrix = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(row => row.Split('\t')).Where(row => row[2] == "brake" && row[9] == "out")
            .ToDictionary(row => (row[0], row[3]));

        Assert.Equal(12, frames.Length);
        for (var i = 0; i <= (int)RobotTrackingParts.ErForce; i++)
        {
            var parts = (RobotTrackingParts)i;
            var engine = TrackerEngine.ForRobotComparison(parts, alignNoise);
            // 比較コマンドの標準製品は 100 ms 待つ。ここでは両方が全撮影を採用した列だけを比べる。
            var label = new RobotComparisonMode(parts | RobotTrackingParts.Observation, alignNoise).Label;
            foreach (var row in frames)
            {
                var packet = Frame(long.Parse(row[2], CultureInfo.InvariantCulture), float.Parse(row[7], CultureInfo.InvariantCulture),
                    float.Parse(row[8], CultureInfo.InvariantCulture));
                var frame = Assert.Single(engine.Update(packet, Immediate).CommittedFrames);
                var robot = Assert.Single(frame.Robots);
                var expected = matrix[(label, row[1])].Skip(10).Select(v => double.Parse(v, CultureInfo.InvariantCulture));
                Assert.Equal(expected, [robot.XMm, robot.YMm, robot.VXMmPerS, robot.VYMmPerS,
                    robot.OrientationRad, robot.AngularVelocityRadPerS]);
            }
        }
    }

    /// <summary>同じ時刻の 2 カメラを待つと本家の組末尾と一致し、即時確定時は 2 枚目が後着になる。</summary>
    [Theory]
    [InlineData(0, "overlap", 1, 1)]
    [InlineData(1, "overlap", 2, 0)]
    [InlineData(1, "overlap_reverse", 2, 0)]
    public void CameraWindowControlsWhichNativeStepIsVisible(long waitNs, string sample, int expectedStep, int drops)
    {
        var settings = new TrackerEngineSettings { ReorderWindowNs = waitNs, MergeWindowNs = 0 };
        var engine = TrackerEngine.ForRobotComparison(RobotTrackingParts.ErForce);
        var camera0 = Frame(100_000_000, -20);
        var camera1 = Frame(100_000_000, 20);
        camera1.Detection.CameraId = 1;
        var reversed = sample == "overlap_reverse";
        var first = engine.Update(reversed ? camera1 : camera0, settings);
        var second = engine.Update(reversed ? camera0 : camera1, settings);
        Assert.Equal(drops, second.Diagnostics.LatePacketDropCount);
        var next = engine.Update(Frame(116_000_000, -4), settings);
        var group = Assert.Single((waitNs == 0 ? first : next).CommittedFrames);
        var actual = Assert.Single(group.Robots);
        if (waitNs != 0)
        {
            Assert.Equal(new uint[] { 0, 1 }, group.SourceDetections.Select(d => d.CameraId));
        }
        var expected = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "RobotComparison", "expected.tsv"))
            .Select(line => line.Split('\t')).Single(fields => fields[0] == sample
                && fields[1] == expectedStep.ToString(CultureInfo.InvariantCulture) && fields[7] == "out");
        Assert.InRange(Math.Abs(actual.XMm - double.Parse(expected[8], CultureInfo.InvariantCulture)), 0, 0.001);
    }

    /// <summary>同じ ID の黄と青を混ぜず、観測が途切れた候補を期限後に出力しない。</summary>
    [Fact]
    public void TeamsRemainIndependentAndStaleTracksDisappear()
    {
        var engine = TrackerEngine.ForRobotComparison(RobotTrackingParts.ErForce);
        var first = Frame(100_000_000, 300);
        first.Detection.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = 0, X = -200, Y = 0, Orientation = 0 });
        var robots = Assert.Single(engine.Update(first, Immediate).CommittedFrames).Robots;
        Assert.Equal(2, robots.Count);
        Assert.True(robots.Single(r => r.Team == TrackerTeam.Yellow).XMm < 0);
        Assert.True(robots.Single(r => r.Team == TrackerTeam.Blue).XMm > 0);

        var next = Assert.Single(engine.Update(Frame(310_000_000, 310), Immediate).CommittedFrames);
        Assert.Equal(TrackerTeam.Blue, Assert.Single(next.Robots).Team);
    }

    /// <summary>プロファイルを変更すると比較候補も初期化され、以前のフィルターが残らない。</summary>
    [Fact]
    public void ProfileChangeClearsAlternateState()
    {
        var engine = TrackerEngine.ForRobotComparison(RobotTrackingParts.ErForce);
        engine.Update(Frame(100_000_000, 0), Immediate);
        engine.Update(Frame(116_000_000, 30), Immediate);
        var current = engine.Update(Frame(132_000_000, 100), Immediate,
            new TrackerProfileSwitchRequest { ProfileName = "second", ResolvedBaseSettings = Immediate });
        var robot = Assert.Single(Assert.Single(current.CommittedFrames).Robots);
        Assert.Equal(0, robot.VXMmPerS);
        Assert.Equal(100, robot.XMm, 3);
    }

    /// <summary>未定義ビットを通常起動と解釈して運転を始めない。</summary>
    [Fact]
    public void UnsupportedPartsFailBeforeAnyPacketIsApplied() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TrackerEngine.ForRobotComparison((RobotTrackingParts)64));

    private static SSL_WrapperPacket Frame(long timeNs, float x, float y = 0) => new()
    {
        Detection = new SSL_DetectionFrame
        {
            CameraId = 0,
            TCapture = timeNs / 1e9,
            TSent = timeNs / 1e9,
            RobotsBlue = { new SSL_DetectionRobot { RobotId = 0, X = x, Y = y, Orientation = 0, Confidence = 1 } },
        },
    };
}
