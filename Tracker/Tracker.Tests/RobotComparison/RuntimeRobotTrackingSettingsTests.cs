using Microsoft.Extensions.Hosting;
using Tracker.Core;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>RuntimeHost の既定方式と、明示した方式の検証を行う。</summary>
public sealed class RuntimeRobotTrackingSettingsTests
{
    /// <summary>従来の YAML に新しい設定がなくても標準起動では ER 方式を使う。</summary>
    [Fact]
    public void MissingRuntimeSettingDefaultsToErForce()
    {
        var settings = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions()).EngineSettings;
        Assert.Equal(RobotTrackingMode.ErForce, settings.RobotTrackingMode);
    }

    /// <summary>方式のつづり違いや数値による暗黙の選択を起動前に検出する。</summary>
    /// <param name="mode">許可しない設定値。</param>
    [Theory]
    [InlineData("unknown")]
    [InlineData("0")]
    [InlineData("")]
    public async Task UnknownModeFailsBeforeStartingServices(string mode)
    {
        string[] args = [$"--Tracker:RobotTrackingMode={mode}"];
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Testing", Args = args,
        });
        using var configuration = (IDisposable)builder.Configuration;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RuntimeHostYaml.ConfigureAsync(builder, args));
        Assert.Contains("Tracker:RobotTrackingMode", error.Message);
    }
}
