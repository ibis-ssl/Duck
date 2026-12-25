using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Tracker.Core;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>方式選択なしの製品サービス構成で受信と周期公開の境界を確認する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>旧方式の指定を無視せず、設定の移行を求める。</summary>
    [Theory]
    [InlineData("TrackingWorld", "Current")]
    [InlineData("PublicationMode", "CameraArrival")]
    [InlineData("TrackingWorld", "ErForce")]
    [InlineData("PublicationMode", "Periodic")]
    public void RemovedProductionModeIsRejected(string name, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { [$"RuntimeHost:{name}"] = value }).Build();
        var error = Assert.Throws<InvalidDataException>(() => new ServiceCollection().AddRuntimeHost(config));
        Assert.Contains("設定から削除", error.Message);
    }

    /// <summary>方式の追加指定なしで、同じカメラの観測を全件登録し、周期だけで公開結果を確定する。</summary>
    [Fact]
    public void DefaultProductionServicesPublishOnlyTheErForceWorldOnTick()
    {
        var clock = new Clock();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Tracker:PublishUdp"] = "false" }).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(clock);
        services.AddRuntimeHost(config);
        using var provider = services.BuildServiceProvider();
        var loop = provider.GetRequiredService<RuntimeHostOperationLoop>();
        var buffer = provider.GetRequiredService<RuntimeVisionPacketBuffer>();
        var store = provider.GetRequiredService<TrackedSnapshotStore>();
        var diagnostics = provider.GetRequiredService<RuntimeVisionReceiverDiagnostics>();
        Assert.Equal(new ErForceBallModel(.26, .69, .43), loop.AppliedOptions.SelectedWorld);
        Assert.True(buffer.SelectedWorld);

        void Receive(SSL_WrapperPacket packet)
        {
            Assert.True(RuntimeVisionReceiverService.ProcessDatagram(packet.ToByteArray(), clock.GetUtcNow(),
                buffer, diagnostics, NullLogger.Instance));
            clock.Advance(10_000_000);
        }
        Receive(Geometry());
        Receive(Packet(1, 100));
        Receive(Packet(2, 100.01));
        Receive(Packet(3, 100.02));
        Receive(Packet(4, 100.03));
        Receive(Packet(5, 100.04));
        Assert.Null(store.GetSnapshot().LatestSelectedOutput);
        Assert.Equal(6, buffer.GetSelectedQueueHealth().Depth);
        loop.PublishPeriodic();
        var output = Assert.IsType<PublishedTrackerOutput>(store.GetSnapshot().LatestSelectedOutput);
        Assert.Equal(SelectedPublicationOutcome.UdpDisabled, output.Outcome);
        Assert.Null(store.GetSnapshot().LatestFrame);
        var frame = output.ReadPacket()!.TrackedFrame;
        Assert.Single(frame.Robots);
        Assert.Single(frame.Balls);
        Assert.Equal(0, buffer.GetSelectedQueueHealth().Depth);
        Assert.Equal(1u, frame.FrameNumber);
        loop.PublishPeriodic();
        Assert.Same(output, store.GetSnapshot().LatestSelectedOutput);
    }
}
