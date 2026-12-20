using System.Globalization;
using Tracker.CaptureReplay;

namespace Tracker.Tests;

/// <summary>録画再生コマンドからロボットの比較処理を呼び出し、採用順と各段階の値を検証する。</summary>
public sealed class RobotComparisonTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "RobotComparison", name);

    /// <summary>本家が公開した撮影、予測、補正、照会結果、出力なしの順番まで一致することを確認する。</summary>
    [Theory]
    [InlineData("input.tsv", "expected.tsv")]
    [InlineData("candidates.tsv", "published.tsv")]
    [InlineData("late.tsv", "late-published.tsv")]
    public void NativeTraceMatchesReferenceAtEveryStage(string input, string expected) =>
        VerifyRows(input, expected, internalTrace: false);

    /// <summary>出力されない候補も含め、実際の補正時刻、主カメラ、雑音、補正前後の値を本家と照合する。</summary>
    [Theory]
    [InlineData("candidates.tsv", "internal.tsv")]
    [InlineData("late.tsv", "late-internal.tsv")]
    public void HiddenCandidatesAreUpdatedInTheSameOrderAsTheOriginal(string input, string expected) =>
        VerifyRows(input, expected, internalTrace: true);

    private static void VerifyRows(string input, string expectedName, bool internalTrace)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        string[] flags = internalTrace ? ["--trace", "internal"] : [];
        var code = CaptureReplayCommand.Run(
            ["compare-robots", Fixture(input), "--parts", "er", "--parameters", "native", .. flags], output, errors);
        Assert.True(code == 0, errors.ToString());
        var expected = File.ReadAllLines(Fixture(expectedName));
        var actual = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected[0], actual[0]);
        Assert.Equal(expected.Length, actual.Length);

        var keys = internalTrace ? 10 : 8;
        double[] stateLimits = [0.001, 0.001, 0.01, 0.01, 1e-6, 1e-4];
        double[] limits = internalTrace ? [1e-6, 1e-6, 1e-6, 1e-6, .. stateLimits, .. stateLimits] : stateLimits;
        for (var i = 1; i < expected.Length; i++)
        {
            var reference = expected[i].Split('\t');
            var row = actual[i].Split('\t');
            Assert.Equal(keys + limits.Length, row.Length);
            Assert.Equal(reference[..keys], row[..keys]);
            for (var j = keys; j < row.Length; j++)
            {
                var delta = double.Parse(row[j], CultureInfo.InvariantCulture)
                    - double.Parse(reference[j], CultureInfo.InvariantCulture);
                var isAngle = internalTrace ? j is 18 or 24 : j == 12;
                var error = Math.Abs(isAngle ? Math.IEEERemainder(delta, Math.Tau) : delta);
                Assert.True(error <= limits[j - keys], $"行 {i + 1} 列 {j + 1}: 差 {error}。{actual[i]}");
            }
        }
    }
}
