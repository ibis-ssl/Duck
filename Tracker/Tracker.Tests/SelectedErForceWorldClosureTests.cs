using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>通常設定監視と選択FIFO容量の限定レビュー残件を検証する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>追加されたhost監視のバインド異常でも通常世界の周期配信を継続する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryHostMonitorFailureDoesNotStopPeriodic(bool validation)
    {
        var clock = new Clock();
        var options = new TrackerRuntimeResolvedOptions
        {
            Enabled = true,
            EngineSettings = new() { PublishOnCameraArrival = true },
            PublisherOptions = new() { PublishUdp = true, SourceName = "duck", Uuid = "ordinary-test" }
        };
        var store = new TrackedSnapshotStore();
        var sink = new Sink(false);
        var coordinator = CreateCoordinator(options, clock, store, sink);
        var buffer = new RuntimeVisionPacketBuffer(clock, false, 10);
        Exception failure = validation
            ? new OptionsValidationException("default", typeof(RuntimeHostOptions), ["invalid"])
            : new InvalidOperationException("invalid binding");
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, null, null, clock,
            new ReviewMonitor<RuntimeHostOptions>(new RuntimeHostOptions(), failure));
        for (uint i = 0; i < 4; i++)
        {
            loop.RefreshSettings();
            buffer.StorePacket(Packet(i, 100+i*.01), clock.GetUtcNow());
            Assert.True(loop.ProcessLatestPacket());
            clock.Advance(10_000_000);
            loop.PublishPeriodic();
        }
        Assert.True(loop.SelectedSettingsReloadRequiresRestart);
        Assert.Null(loop.AppliedOptions.SelectedWorld);
        Assert.True(sink.Attempts > 0);
        Assert.Equal("ordinary-test", sink.Last!.Uuid);
    }

    /// <summary>容量超過を理由別に一度だけ数え、待機超過や実初期化を独立に記録する。</summary>
    [Fact]
    public void SelectedCapacityDiagnosticCountsDiscardedInputsExactlyOnce()
    {
        var clock = new Clock();
        var options = SelectedOptions(false);
        var store = new TrackedSnapshotStore();
        var coordinator = CreateCoordinator(options, clock, store, new Sink(false));
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options);
        var diag = new RuntimeVisionReceiverDiagnostics();
        var cfg = new ConfigurationBuilder().Build();
        RuntimeTrackerOutputHealth Health() => RuntimeVisionDiagnosticsHttpService.GetHealth(diag,cfg,store,buffer,loop).Response.TrackerOutput!;
        const string capacity = "erforce-queue-capacity-exceeded";
        const string age = "erforce-queue-age-exceeded";
        void Overflow()
        {
            for (uint i=0; i<65; i++)
                Assert.True(RuntimeVisionReceiverService.ProcessDatagram(Packet(i).ToByteArray(),clock.GetUtcNow(),
                    buffer,diag,NullLogger.Instance,receivedTimestamp:clock.GetTimestamp()));
        }
        Overflow();
        Assert.Equal(65L, Health().SelectedInput!.Rejections[capacity]);
        Assert.Equal(capacity, Health().SelectedInput!.LastRejection);
        clock.Advance(10_000_000); loop.PublishPeriodic();
        Assert.Equal(65L, Health().Queue!.DiscardedCount);
        Assert.Equal(65L, Health().SelectedInput!.Rejections[capacity]);
        Assert.Equal(1L, Health().SelectedInput!.Resets[capacity]);
        clock.Advance(10_000_000); loop.PublishPeriodic();
        Assert.Equal(65L, Health().SelectedInput!.Rejections[capacity]);
        buffer.StorePacket(Packet(99),clock.GetUtcNow());
        clock.Advance(251_000_000); loop.PublishPeriodic();
        Assert.Equal(66L, Health().Queue!.DiscardedCount);
        Assert.Equal(65L, Health().SelectedInput!.Rejections[capacity]);
        Assert.Equal(1L, Health().SelectedInput!.Rejections[age]);
        Assert.Equal(age, Health().SelectedInput!.LastRejection);
        coordinator.FaultSelectedWorld("fixture-fault");
        Overflow();
        clock.Advance(10_000_000); loop.PublishPeriodic();
        Assert.Equal(131L, Health().Queue!.DiscardedCount);
        Assert.Equal(130L, Health().SelectedInput!.Rejections[capacity]);
        Assert.Equal(1L, Health().SelectedInput!.Rejections[age]);
        Assert.Equal(1L, Health().SelectedInput!.Resets[capacity]);
        Assert.Equal(SelectedPublicationOutcome.Fault.ToString(), Health().SelectedOutcome);
        Assert.Equal(capacity, Health().SelectedInput!.LastRejection);
    }
}
