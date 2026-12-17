using System.Diagnostics;
using Tracker.DebugHost.Tracking;
using Xunit.Abstractions;

namespace Tracker.Tests;

/// <summary>2 つの追跡結果でロボットとボールを対応付け、位置や速度の差を求める処理を検証します。</summary>
public sealed class TrackerDifferenceCalculatorTests(ITestOutputHelper output)
{
    private const int DenseBallCount = 48;

    /// <summary>同じチーム・ID のロボットでは位置・速度・角速度と ±π をまたぐ角度の差を求め、片方にしかいない機体の位置差は null になることを確認します。</summary>
    [Fact]
    public void Calculate_RobotsMatchesByTeamAndIdAndReportsMissingWithoutZeroDelta()
    {
        var reference = Frame(
            robots:
            [
                Robot(Team.Blue, 3, x: 1, y: 2, orientation: Math.PI - 0.01, vx: 3, vy: 4, angularVelocity: 0.5),
                Robot(Team.Yellow, 3, x: 10, y: 20),
            ]);
        var comparison = Frame(
            robots:
            [
                Robot(Team.Blue, 3, x: 4, y: 6, orientation: -Math.PI + 0.01, vx: 8, vy: 10, angularVelocity: 0.25),
                Robot(Team.Yellow, 4, x: 100, y: 200),
            ]);

        var result = TrackerDifferenceCalculator.Calculate(reference, comparison, ballDistanceGateMeters: 0.5);

        var matched = Assert.Single(result.Robots, item => item.Team == Team.Blue && item.RobotId == 3);
        Assert.Equal(TrackerRobotDifferenceStatus.Matched, matched.Status);
        Assert.Equal(new Vector2Difference(3, 4), matched.PositionDelta);
        Assert.Equal(new Vector2Difference(5, 6), matched.VelocityDelta);
        Assert.Equal(0.02, matched.OrientationDeltaRadians!.Value, 6);
        Assert.Equal(-0.25, matched.AngularVelocityDeltaRadiansPerSecond);

        var missing = Assert.Single(result.Robots, item => item.Team == Team.Yellow && item.RobotId == 3);
        Assert.Equal(TrackerRobotDifferenceStatus.MissingInComparison, missing.Status);
        Assert.Null(missing.PositionDelta);
        Assert.Null(missing.VelocityDelta);

        var unmatched = Assert.Single(result.Robots, item => item.Team == Team.Yellow && item.RobotId == 4);
        Assert.Equal(TrackerRobotDifferenceStatus.MissingInReference, unmatched.Status);
        Assert.Null(unmatched.PositionDelta);
    }

    /// <summary>ボールの組数を最大にしたうえで距離の合計が最小の組み合わせを選び、余ったボールは未対応として残すことを確認します。</summary>
    [Fact]
    public void Calculate_BallsMaximizesPairCountThenMinimizesTotalDistance()
    {
        var result = TrackerDifferenceCalculator.Calculate(
            Frame(balls: [Ball(0), Ball(4)]),
            Frame(balls: [Ball(3), Ball(7)]),
            ballDistanceGateMeters: 10);

        Assert.Equal([(0, 0), (1, 1)], result.Balls.Matches.Select(match => (match.ReferenceIndex, match.ComparisonIndex)));
        Assert.Equal([3d, 3d], result.Balls.Matches.Select(match => match.DistanceMeters));
        Assert.Empty(result.Balls.UnmatchedReferenceIndices);
        Assert.Empty(result.Balls.UnmatchedComparisonIndices);

        result = TrackerDifferenceCalculator.Calculate(
            Frame(balls: [Ball(0), Ball(5)]),
            Frame(balls: [Ball(0), Ball(-5)]),
            ballDistanceGateMeters: 5);
        Assert.Equal([(0, 1), (1, 0)], result.Balls.Matches.Select(match => (match.ReferenceIndex, match.ComparisonIndex)));

        result = TrackerDifferenceCalculator.Calculate(
            Frame(balls: [Ball(0), Ball(4)]),
            Frame(balls: [Ball(3)]),
            ballDistanceGateMeters: 10);
        Assert.Equal([(1, 0)], result.Balls.Matches.Select(match => (match.ReferenceIndex, match.ComparisonIndex)));
        Assert.Equal([0], result.Balls.UnmatchedReferenceIndices);

        result = TrackerDifferenceCalculator.Calculate(
            Frame(balls: [Ball(3)]),
            Frame(balls: [Ball(0), Ball(4)]),
            ballDistanceGateMeters: 10);
        Assert.Equal([(0, 1)], result.Balls.Matches.Select(match => (match.ReferenceIndex, match.ComparisonIndex)));
        Assert.Equal([0], result.Balls.UnmatchedComparisonIndices);
    }

    /// <summary>球数と総距離が同じ組み合わせが複数ある場合、ボールのインデックスの組が辞書順で最小になるものを選ぶことを確認します。</summary>
    [Fact]
    public void Calculate_BallEqualCostAssignmentsUseLexicographicallySmallestIndexPairs()
    {
        var result = TrackerDifferenceCalculator.Calculate(
            Frame(balls: [Ball(0), Ball(2)]),
            Frame(balls: [Ball(1), Ball(1)]),
            ballDistanceGateMeters: 2);

        Assert.Equal([(0, 0), (1, 1)], result.Balls.Matches.Select(match => (match.ReferenceIndex, match.ComparisonIndex)));
    }

    /// <summary>距離が上限と等しいボールは対応付け、上限を超える場合や座標が NaN の場合は未対応とすることを確認します。</summary>
    [Fact]
    public void Calculate_BallGateIsInclusiveAndNonFiniteCoordinatesAreUnmatched()
    {
        var result = TrackerDifferenceCalculator.Calculate(
            Frame(balls: [Ball(0), Ball(10), Ball(double.NaN)]),
            Frame(balls: [Ball(1), Ball(12)]),
            ballDistanceGateMeters: 1);

        Assert.Equal([(0, 0)], result.Balls.Matches.Select(match => (match.ReferenceIndex, match.ComparisonIndex)));
        Assert.Equal([1, 2], result.Balls.UnmatchedReferenceIndices);
        Assert.Equal([1], result.Balls.UnmatchedComparisonIndices);
    }

    /// <summary>両側とも最大 5 球の 100 通りの配置で、選ばれるボールの組が総当たりで求めた結果と一致することを確認します。</summary>
    [Fact]
    public void Calculate_BallAssignmentsMatchBruteForceOracleForSmallGraphs()
    {
        var random = new Random(90210);
        for (var sample = 0; sample < 100; sample++)
        {
            var referencePoints = Enumerable.Range(0, random.Next(0, 6))
                .Select(_ => (X: random.Next(-5, 6), Y: random.Next(-5, 6)))
                .ToArray();
            var comparisonPoints = Enumerable.Range(0, random.Next(0, 6))
                .Select(_ => (X: random.Next(-5, 6), Y: random.Next(-5, 6)))
                .ToArray();
            var gate = random.Next(0, 5);
            var result = TrackerDifferenceCalculator.Calculate(
                Frame(balls: referencePoints.Select(point => Ball(point.X, y: point.Y)).ToArray()),
                Frame(balls: comparisonPoints.Select(point => Ball(point.X, y: point.Y)).ToArray()),
                ballDistanceGateMeters: gate);

            Assert.Equal(
                BruteForceBallAssignments(referencePoints, comparisonPoints, gate),
                result.Balls.Matches.Select(match => (match.ReferenceIndex, match.ComparisonIndex)).ToArray());
        }
    }

    /// <summary>対応するボールの位置と速度について、比較側から基準側を引いた値が各軸の差になることを確認します。</summary>
    [Fact]
    public void Calculate_BallDifferencesContainPositionAndVelocityDelta()
    {
        var result = TrackerDifferenceCalculator.Calculate(
            Frame(balls: [Ball(1, y: 2, z: 3, vx: 4, vy: 5, vz: 6)]),
            Frame(balls: [Ball(2, y: 4, z: 6, vx: 8, vy: 10, vz: 12)]),
            ballDistanceGateMeters: 10);

        var match = Assert.Single(result.Balls.Matches);
        Assert.Equal(new Vector3Difference(1, 2, 3), match.PositionDelta);
        Assert.Equal(new Vector3Difference(4, 5, 6), match.VelocityDelta);
    }

    /// <summary>ロボットとボールの位置・速度やロボットの角速度について、1 億から小さな値を引いた差が丸められて 1 億に戻らないことを確認します。</summary>
    [Fact]
    public void Calculate_PreservesFloatSourcePrecisionWhenComputingNumericDeltas()
    {
        var reference = Frame(
            balls: [Ball(1, y: 2, z: 3, vx: 1, vy: 2, vz: 3)],
            robots: [Robot(Team.Blue, 1, x: 1, y: 2, vx: 1, vy: 2, angularVelocity: 1)]);
        var comparison = Frame(
            balls: [Ball(100_000_000, y: 100_000_000, z: 100_000_000, vx: 100_000_000, vy: 100_000_000, vz: 100_000_000)],
            robots: [Robot(Team.Blue, 1, x: 100_000_000, y: 100_000_000, vx: 100_000_000, vy: 100_000_000, angularVelocity: 100_000_000)]);

        var result = TrackerDifferenceCalculator.Calculate(reference, comparison, ballDistanceGateMeters: 200_000_000);

        var robot = Assert.Single(result.Robots);
        Assert.Equal(99_999_999d, robot.PositionDelta!.Value.X);
        Assert.Equal(99_999_998d, robot.PositionDelta.Value.Y);
        Assert.Equal(99_999_999d, robot.VelocityDelta!.Value.X);
        Assert.Equal(99_999_998d, robot.VelocityDelta.Value.Y);
        Assert.Equal(99_999_999d, robot.AngularVelocityDeltaRadiansPerSecond);

        var ball = Assert.Single(result.Balls.Matches);
        Assert.Equal(new Vector3Difference(99_999_999, 99_999_998, 99_999_997), ball.PositionDelta);
        Assert.Equal(new Vector3Difference(99_999_999, 99_999_998, 99_999_997), ball.VelocityDelta);
    }

    /// <summary>同じ位置にある 48 球ずつを比較すると、全て同じインデックス同士で対になり、処理時間は 5 秒未満、メモリ割り当ては 64 MiB 未満となることを確認します。</summary>
    [Fact]
    public void Calculate_DenseEqualCostBallMatrixPreservesLexicographicTieBreak()
    {
        var balls = Enumerable.Range(0, DenseBallCount).Select(_ => Ball(0)).ToArray();
        var reference = Frame(balls: balls);
        var comparison = Frame(balls: balls);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();

        var result = TrackerDifferenceCalculator.Calculate(reference, comparison, ballDistanceGateMeters: 0);

        stopwatch.Stop();
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        output.WriteLine(
            $"dense tie case: {DenseBallCount}x{DenseBallCount}, {DenseBallCount * DenseBallCount} candidate edges, " +
            $"elapsed {stopwatch.Elapsed.TotalMilliseconds:F1} ms, allocated {allocatedBytes:N0} bytes");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Dense matching took {stopwatch.Elapsed}.");
        Assert.True(allocatedBytes < 64 * 1024 * 1024, $"Dense matching allocated {allocatedBytes:N0} bytes.");
        Assert.Equal(
            Enumerable.Range(0, DenseBallCount).Select(index => (index, index)),
            result.Balls.Matches.Select(match => (match.ReferenceIndex, match.ComparisonIndex)));
        Assert.Empty(result.Balls.UnmatchedReferenceIndices);
        Assert.Empty(result.Balls.UnmatchedComparisonIndices);
    }

    private static TrackedFrame Frame(
        IReadOnlyList<TrackedBall>? balls = null,
        IReadOnlyList<TrackedRobot>? robots = null)
    {
        var frame = new TrackedFrame();
        if (balls is not null)
        {
            frame.Balls.Add(balls);
        }

        if (robots is not null)
        {
            frame.Robots.Add(robots);
        }

        return frame;
    }

    private static (int ReferenceIndex, int ComparisonIndex)[] BruteForceBallAssignments(
        IReadOnlyList<(int X, int Y)> referencePoints,
        IReadOnlyList<(int X, int Y)> comparisonPoints,
        double gate)
    {
        var usedComparison = new bool[comparisonPoints.Count];
        var current = new List<(int ReferenceIndex, int ComparisonIndex)>();
        var best = Array.Empty<(int ReferenceIndex, int ComparisonIndex)>();
        var bestDistance = double.PositiveInfinity;

        void Search(int referenceIndex, double totalDistance)
        {
            if (referenceIndex == referencePoints.Count)
            {
                var isBetter = current.Count > best.Length ||
                    (current.Count == best.Length && totalDistance < bestDistance) ||
                    (current.Count == best.Length && totalDistance == bestDistance && IsLexicographicallyBefore(current, best));
                if (isBetter)
                {
                    best = current.ToArray();
                    bestDistance = totalDistance;
                }

                return;
            }

            Search(referenceIndex + 1, totalDistance);
            for (var comparisonIndex = 0; comparisonIndex < comparisonPoints.Count; comparisonIndex++)
            {
                var dx = comparisonPoints[comparisonIndex].X - referencePoints[referenceIndex].X;
                var dy = comparisonPoints[comparisonIndex].Y - referencePoints[referenceIndex].Y;
                var distance = Math.Sqrt((dx * dx) + (dy * dy));
                if (usedComparison[comparisonIndex] || distance > gate)
                {
                    continue;
                }

                usedComparison[comparisonIndex] = true;
                current.Add((referenceIndex, comparisonIndex));
                Search(referenceIndex + 1, totalDistance + distance);
                current.RemoveAt(current.Count - 1);
                usedComparison[comparisonIndex] = false;
            }
        }

        Search(0, 0);
        return best;
    }

    private static bool IsLexicographicallyBefore(
        IReadOnlyList<(int ReferenceIndex, int ComparisonIndex)> candidate,
        IReadOnlyList<(int ReferenceIndex, int ComparisonIndex)> currentBest)
    {
        for (var index = 0; index < candidate.Count; index++)
        {
            var referenceComparison = candidate[index].ReferenceIndex.CompareTo(currentBest[index].ReferenceIndex);
            if (referenceComparison != 0)
            {
                return referenceComparison < 0;
            }

            var comparisonComparison = candidate[index].ComparisonIndex.CompareTo(currentBest[index].ComparisonIndex);
            if (comparisonComparison != 0)
            {
                return comparisonComparison < 0;
            }
        }

        return false;
    }

    private static TrackedBall Ball(double x, double y = 0, double z = 0, double vx = 0, double vy = 0, double vz = 0) =>
        new()
        {
            Pos = new Vector3 { X = (float)x, Y = (float)y, Z = (float)z },
            Vel = new Vector3 { X = (float)vx, Y = (float)vy, Z = (float)vz },
        };

    private static TrackedRobot Robot(
        Team team,
        uint id,
        double x,
        double y,
        double orientation = 0,
        double vx = 0,
        double vy = 0,
        double angularVelocity = 0) =>
        new()
        {
            RobotId = new RobotId { Team = team, Id = id },
            Pos = new Vector2 { X = (float)x, Y = (float)y },
            Orientation = (float)orientation,
            Vel = new Vector2 { X = (float)vx, Y = (float)vy },
            VelAngular = (float)angularVelocity,
        };
}
