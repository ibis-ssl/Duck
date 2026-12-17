using Tracker.DebugHost.Vision;
using Tracker.DebugHost;
using Microsoft.Extensions.Configuration;

namespace Tracker.Tests;

/// <summary>再生専用の構成と通常の構成で Vision の記録を切り替えられる条件を検証します。</summary>
public sealed class VisionPacketCaptureRuntimeControlTests
{
    /// <summary>再生専用の設定を適用すると、Vision の記録、トラッカーとその UDP 送受信が無効になることを確認します。</summary>
    [Fact]
    public void ReplayOnlyConfigurationDisablesCaptureAndEveryTrackerUdpDirection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["VisionReceiver:PacketCapture:Enabled"] = "true",
                ["Tracker:Enabled"] = "true",
                ["Tracker:PublishUdp"] = "true",
                ["Tracker:Receive:Enabled"] = "true",
            })
            .Build();

        DebugHostReplayOnlyConfiguration.Apply(configuration);

        Assert.Equal("false", configuration["VisionReceiver:PacketCapture:Enabled"]);
        Assert.Equal("false", configuration["Tracker:Enabled"]);
        Assert.Equal("false", configuration["Tracker:PublishUdp"]);
        Assert.Equal("false", configuration["Tracker:Receive:Enabled"]);
    }

    /// <summary>再生専用では記録の有効化を拒否し、無効のまま維持できることを確認します。</summary>
    [Fact]
    public void ReplayOnlyControlRejectsCaptureEnableAndLeavesCaptureOff()
    {
        var control = new VisionPacketCaptureRuntimeControl(initialEnabled: false, allowEnable: false);

        Assert.False(control.CanEnable);
        Assert.False(control.SetEnabled(true));
        Assert.False(control.Enabled);
        Assert.True(control.SetEnabled(false));
    }

    /// <summary>通常の構成では記録の有効化と無効化の両方が設定どおりに反映されることを確認します。</summary>
    [Fact]
    public void NormalControlPreservesCaptureOnAndCaptureOffBehavior()
    {
        var control = new VisionPacketCaptureRuntimeControl(initialEnabled: false);

        Assert.True(control.CanEnable);
        Assert.True(control.SetEnabled(true));
        Assert.True(control.Enabled);
        Assert.True(control.SetEnabled(false));
        Assert.False(control.Enabled);
    }
}
