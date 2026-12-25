using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.DebugHost.Components.Pages;
using Tracker.DebugHost.Tracking;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>選択設定の監視と可視性未提供の診断境界を検証する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>設定の読取障害と相異設定でも旧適用値・配信identity・周期が継続する。</summary>
    [Theory]
    [InlineData("host-bind")]
    [InlineData("host-validation")]
    [InlineData("tracker-bind")]
    [InlineData("tracker-validation")]
    [InlineData("changed")]
    [InlineData("tracker-changed")]
    public async Task SelectedLifecycleContinuesOnInvalidOrChangedMonitor(string kind)
    {
        var clock = new Clock();
        var options = SelectedOptions(false);
        var store = new TrackedSnapshotStore();
        var coordinator = CreateCoordinator(options, clock, store, new Sink(false));
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var validHost = new RuntimeHostOptions { TrackingWorld = TrackerWorldMode.ErForce };
        var validTracker = new RuntimeTrackerOptions
        {
            PublishUdp = false, SourceName = "duck", Uuid = "selected-test",
            Profiles = new() { ["default"] = new()
            {
                Publish = new() { MulticastAddress = "127.0.0.1", Port = 11010 },
                ErForceBallModel = new() { RollingDeceleration = kind == "tracker-changed" ? .26 : .33, XyDamping = .60, ZDamping = .70 }
            } }
        };
        Exception Validation<T>() => new OptionsValidationException("default", typeof(T), ["invalid"]);
        var monitor = new ReviewMonitor<RuntimeTrackerOptions>(validTracker, kind switch
        {
            "tracker-bind" => new InvalidOperationException("invalid binding"),
            "tracker-validation" => Validation<RuntimeTrackerOptions>(),
            _ => null
        });
        var host = new ReviewMonitor<RuntimeHostOptions>(kind == "changed" ? new RuntimeHostOptions { TrackingWorld = TrackerWorldMode.ErForce, OperationLoopIntervalMilliseconds = 20 } : validHost,
            kind switch
            {
                "host-bind" => new InvalidOperationException("invalid binding"),
                "host-validation" => Validation<RuntimeHostOptions>(),
                _ => null
            });
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, null, monitor, clock, host);
        var ticks = new ReviewTicks();
        using var service = new RuntimeHostLifecycleService(buffer, ticks, loop,
            NullLogger<RuntimeHostLifecycleService>.Instance, new McapHostExecutionFailure());
        await service.StartAsync(CancellationToken.None);
        try
        {
            buffer.StorePacket(Geometry(), clock.GetUtcNow());
            buffer.StorePacket(Packet(1, 100), clock.GetUtcNow());
            clock.Advance(10_000_000);
            ticks.Advance();
            await WaitForPeriod(1);
            var first = store.GetSnapshot().LatestSelectedOutput!;
            Assert.Equal(SelectedPublicationOutcome.UdpDisabled, first.Outcome);
            Assert.True(loop.SelectedSettingsReloadRequiresRestart);
            Assert.Equal(options.SelectedWorld, loop.AppliedOptions.SelectedWorld);
            Assert.Equal("duck", first.ReadPacket()!.SourceName);
            buffer.StorePacket(Packet(2, 100.01), clock.GetUtcNow());
            clock.Advance(10_000_000);
            ticks.Advance();
            await WaitForPeriod(2);
            var second = store.GetSnapshot().LatestSelectedOutput!;
            Assert.Equal(SelectedPublicationOutcome.UdpDisabled, second.Outcome);
            Assert.Equal(first.FrameNumber!.Value + 1, second.FrameNumber);
            Assert.Equal(first.ReadPacket()!.Uuid, second.ReadPacket()!.Uuid);
        }
        finally { await service.StopAsync(CancellationToken.None); }

        async Task WaitForPeriod(long period)
        {
            for (var i = 0; i < 100 && store.GetSnapshot().LatestSelectedOutput?.PeriodSequence != period; i++)
                await Task.Delay(5);
            Assert.Equal(period, store.GetSnapshot().LatestSelectedOutput?.PeriodSequence);
        }
    }

    /// <summary>可視性未提供・明示0・従来の未記録区分をField表示で区別する。</summary>
    [Fact]
    public void SelectedVisibilityPresenceIsPreservedInDiagnostics()
    {
        var packet = new TrackerWrapperPacket { Uuid = "test", SourceName = "duck", TrackedFrame = new TrackedFrame { FrameNumber = 1, Timestamp = 100 } };
        packet.TrackedFrame.Balls.Add(new TrackedBall { Pos = new Vector3 { X = 0, Y = 0, Z = 0 } });
        packet.TrackedFrame.Balls.Add(new TrackedBall { Pos = new Vector3 { X = 1, Y = 0, Z = 0 }, Visibility = 0 });
        packet.TrackedFrame.Robots.Add(new TrackedRobot { RobotId = new RobotId { Id = 1, Team = Team.Blue }, Pos = new Vector2 { X = 0, Y = 0 }, Orientation = 0 });
        packet.TrackedFrame.Robots.Add(new TrackedRobot { RobotId = new RobotId { Id = 2, Team = Team.Blue }, Pos = new Vector2 { X = 1, Y = 0 }, Orientation = 0, Visibility = 0 });
        var summary = TrackerPacketSnapshotSemanticSummary.FromPacket(packet,"source","duck");
        var balls = DiagnosticsFieldViewFactory.CreateTrackerSourceBalls(summary);
        var robots = DiagnosticsFieldViewFactory.CreateTrackerSourceBlueRobots(summary);
        Assert.Equal(2, balls.Count); Assert.Equal(2, robots.Count);
        Assert.False(balls[0].HasConfidence); Assert.True(balls[1].HasConfidence); Assert.Equal(0, balls[1].Confidence);
        Assert.False(robots[0].HasConfidence); Assert.True(robots[1].HasConfidence); Assert.Equal(0, robots[1].Confidence);
        Assert.Equal(0, balls[0].X); Assert.Equal(0, robots[0].X);
        var legacy = summary with { Balls = [summary.Balls[0] with { VisibilityProvided = null }] };
        Assert.True(Assert.Single(DiagnosticsFieldViewFactory.CreateTrackerSourceBalls(legacy)).HasConfidence);
    }

    /// <summary>設定取得の異常を注入する監視値。</summary>
    private sealed class ReviewMonitor<T>(T value, Exception? failure) : IOptionsMonitor<T>
    {
        /// <summary>取得時に異常を発生させる設定。</summary>
        public T CurrentValue => failure is null ? value : throw failure;
        /// <summary>名前付き設定の取得。</summary>
        public T Get(string? name) => CurrentValue;
        /// <summary>監視通知の登録。</summary>
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// <summary>ホストの周期通知を決定的に進める。</summary>
    private sealed class ReviewTicks : IRuntimeHostTickSource
    {
        private readonly Channel<bool> ticks = Channel.CreateUnbounded<bool>();
        /// <summary>次の周期通知を待つ。</summary>
        public ValueTask<bool> WaitForNextTickAsync(CancellationToken cancellationToken) => ticks.Reader.ReadAsync(cancellationToken);
        /// <summary>一周期を進める。</summary>
        internal void Advance() => ticks.Writer.TryWrite(true);
    }
}
