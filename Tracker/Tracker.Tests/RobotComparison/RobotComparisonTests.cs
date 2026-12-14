using System.Globalization;
using Tracker.CaptureReplay;

namespace Tracker.Tests;

/// <summary>録画再生コマンドからロボットの比較処理を呼び出し、採用順と各段階の値を検証する。</summary>
public sealed class RobotComparisonTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "RobotComparison", name);

    /// <summary>本家の数値記録と、採用した撮影、予測、補正、照会結果、出力なしの順番まで一致することを確認する。</summary>
    [Fact]
    public void NativeTraceMatchesReferenceAtEveryStage()
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var code = CaptureReplayCommand.Run(
            ["compare-robots", Fixture("input.tsv"), "--parts", "er", "--parameters", "native"], output, errors);
        Assert.True(code == 0, errors.ToString());
        var expected = File.ReadAllLines(Fixture("expected.tsv"));
        var actual = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected[0], actual[0]);
        Assert.Equal(expected.Length, actual.Length);

        double[] limits = [0.001, 0.001, 0.01, 0.01, 1e-6, 1e-4];
        for (var i = 1; i < expected.Length; i++)
        {
            var reference = expected[i].Split('\t');
            var row = actual[i].Split('\t');
            Assert.Equal(14, row.Length);
            Assert.Equal(reference[..8], row[..8]);
            for (var j = 8; j < row.Length; j++)
            {
                var delta = double.Parse(row[j], CultureInfo.InvariantCulture)
                    - double.Parse(reference[j], CultureInfo.InvariantCulture);
                var error = Math.Abs(j == 12 ? Math.IEEERemainder(delta, Math.Tau) : delta);
                Assert.True(error <= limits[j - 8], $"行 {i + 1} 列 {j + 1}: 差 {error}。{actual[i]}");
            }
        }
    }
}
