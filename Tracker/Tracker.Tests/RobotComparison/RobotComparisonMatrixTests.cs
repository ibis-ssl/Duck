using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Tracker.CaptureReplay;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>各部位を切り替えたときに同じ撮影と時計を共有し、独立した状態で動くことを確かめる。</summary>
public sealed class RobotComparisonMatrixTests
{
    private static readonly string Input = Path.Combine(AppContext.BaseDirectory, "RobotComparison", "input.tsv");

    /// <summary>比較の製品列が配布 YAML の sim と同じ設定で追跡し、独自の待ち時間を加えないことを確認する。</summary>
    [Fact]
    public async Task ProductComparisonUsesShippedSimulationSettings()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Testing", Args = [],
        });
        using var configuration = (IDisposable)builder.Configuration;
        builder.Configuration.Sources.Clear();
        // テスト出力先の DebugHost 用 JSON で、配布 YAML の値を上書きしない。
        builder.Configuration.AddJsonFile(new NullFileProvider(), "appsettings.json", optional: true, reloadOnChange: false);
        await RuntimeHostYaml.ConfigureAsync(builder, []);
        var options = builder.Configuration.GetRequiredSection("Tracker").Get<RuntimeTrackerOptions>()!;
        var shipped = RuntimeTrackerConfigurationResolver.Resolve(options).EngineSettings;
        Assert.Equal("sim", shipped.ProfileName);
        Assert.Equivalent(shipped, ProductRobotTrace.Settings, strict: true);
    }

    /// <summary>全組合せで、製品と各構成を個別実行した場合の採用・補正・出力の並びが再現する。</summary>
    [Fact]
    public void MatrixMatchesEveryIsolatedRun()
    {
        var matrix = Run("matrix", "native").GroupBy(line => line.Split('\t')[0]).ToArray();
        Assert.Equal(65, matrix.Length);
        foreach (var group in matrix)
        {
            var profile = group.Key == "runtime" ? "sim" : "native";
            var prefix = $"{group.Key}\t{profile}\t";
            var expected = Run(group.Key, profile);
            Assert.Equal(expected, group.Select(line =>
            {
                Assert.StartsWith(prefix, line);
                return line[prefix.Length..];
            }));
        }
    }

    /// <summary>製品が先着から採用した撮影を対照側にも渡し、補正用の再計算を重複して数えない。</summary>
    [Fact]
    public void ObservationSwitchUsesActualProductDecisions()
    {
        var rows = Run("matrix", "aligned").Select(line => line.Split('\t')).ToArray();
        string[] Times(string name) => rows.Where(r => r[0] == name && r[2] == "brake" && r[9] == "obs")
            .Select(r => r[4]).ToArray();

        var captures = Enumerable.Range(0, 12).Select(i => (100_000_000 + i * 16_000_000).ToString(CultureInfo.InvariantCulture));
        Assert.Equal(captures, Times("runtime"));
        Assert.Equal("1", rows.First(r => r[0] == "runtime" && r[2] == "brake" && r[9] == "obs")[3]);
        Assert.Equal(Times("runtime"), Times("control"));
        Assert.Equal(Times("runtime"), Times("prediction,velocity,variance,output,position"));
        Assert.Equal(12, Times("observation").Length);
        Assert.Equal(Times("er"), Times("observation"));
    }

    /// <summary>出力の外挿だけを切り替えると、照会専用の行で表示が変わり、補正結果には影響しない。</summary>
    [Fact]
    public void ReadingAheadDoesNotChangeTheNextCorrection()
    {
        var rows = Run("matrix", "aligned").Select(line => line.Split('\t')).Where(r => r[2] == "predict").ToArray();
        string[] Values(string mode, string stage) => rows.Where(r => r[0] == mode && r[9] == stage)
            .Select(r => string.Join('\t', r[10..])).ToArray();

        const string held = "observation,prediction,velocity,variance,position";
        Assert.Equal(Values("er", "post"), Values(held, "post"));
        var moving = Values("er", "out");
        var stationary = Values(held, "out");
        Assert.NotEqual(moving[1], moving[2]);
        Assert.Equal(stationary[1], stationary[2]);
    }

    /// <summary>比較用の共通設定では主カメラと副カメラの観測分散差と切替時の追加雑音を無くす。</summary>
    [Fact]
    public void SharedParametersRemoveCameraOffsets()
    {
        var aligned = Run("er", "aligned", "--trace", "internal").Select(line => line.Split('\t')).ToArray();
        var native = Run("er", "native", "--trace", "internal").Select(line => line.Split('\t')).ToArray();
        Assert.Contains(native, row => row[10] == "400");
        Assert.All(aligned, row => Assert.Equal("16", row[10]));
        var switched = aligned.First(row => row[9] == "1");
        var original = native.Single(row => row[..10].SequenceEqual(switched[..10]));
        Assert.True(double.Parse(original[11], CultureInfo.InvariantCulture)
            > double.Parse(switched[11], CultureInfo.InvariantCulture));
    }

    /// <summary>部位名・設定名の誤りや意味のない二重指定を既定値に読み替えず失敗させる。</summary>
    [Theory]
    [InlineData("unknown", "native")]
    [InlineData("velocity,velocity", "aligned")]
    [InlineData("er", "sim")]
    [InlineData("runtime", "aligned")]
    [InlineData("duck", "sim")]
    public void InvalidCombinationFailsBeforeWritingOutput(string parts, string parameters)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var code = CaptureReplayCommand.Run(
            ["compare-robots", Input, "--parts", parts, "--parameters", parameters], output, errors);
        Assert.Equal(2, code);
        Assert.Empty(output.ToString());
        Assert.NotEmpty(errors.ToString());
    }

    private static string[] Run(string parts, string profile, params string[] flags)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var code = CaptureReplayCommand.Run(
            ["compare-robots", Input, "--parts", parts, "--parameters", profile, .. flags], output, errors);
        Assert.True(code == 0, errors.ToString());
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[1..];
    }
}
