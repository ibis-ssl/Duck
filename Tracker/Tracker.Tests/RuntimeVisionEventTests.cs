using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tracker.Core;
using Tracker.RuntimeHost;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>受信と設定確認の順番を変えて、追跡の起動条件と確定境界を確かめる。</summary>
public sealed class RuntimeVisionEventTests
{
    /// <summary>起動前の受信と処理中の集中受信を逃さず、カメラごとの最新撮影を受信順で処理する。</summary>
    [Fact]
    public async Task ReceivesBeforeStartupAndDuringProcessingWithoutWaitingForATick()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var engine = new ObservedEngine();
        using var host = BuildHost(engine, new ManualTicks());
        var buffer = host.Services.GetRequiredService<RuntimeVisionPacketBuffer>();
        engine.OnFirstPacket = () =>
        {
            for (uint i = 2; i <= 1000; i++)
            {
                Store(buffer, i);
            }

            Store(buffer, 1001, camera: 1);
            Store(buffer, 1002);
            Store(buffer, 1003, capture: 0.5); // 後着だが同じカメラの撮影 1002 より古い。
        };

        Store(buffer, 1);
        await host.StartAsync(limit.Token);
        Assert.Equal(1u, await engine.NextAsync(limit.Token));
        Assert.Equal(1001u, await engine.NextAsync(limit.Token));
        Assert.Equal(1002u, await engine.NextAsync(limit.Token));
        await host.StopAsync(limit.Token);
        Assert.False(engine.HasMore);
        Assert.False(buffer.TryTakeLatestBatch(out _));
    }

    /// <summary>設定確認が何度来ても確定待ちを早送りせず、次の受信だけで保留した撮影を配信する。</summary>
    [Fact]
    public async Task OnlyLaterInputAdvancesTheReorderWindow()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var engine = new ObservedEngine();
        var ticks = new ManualTicks();
        using var host = BuildHost(engine, ticks, publishOnArrival: false);
        var buffer = host.Services.GetRequiredService<RuntimeVisionPacketBuffer>();
        var store = host.Services.GetRequiredService<TrackedSnapshotStore>();
        await host.StartAsync(limit.Token);
        Store(buffer, 1);
        Assert.Equal(1u, await engine.NextAsync(limit.Token));
        await ticks.AdvanceTwiceAsync(limit.Token);
        Assert.Equal(0, store.GetSnapshot().PublishSuccessCount);
        Assert.Null(store.GetSnapshot().LatestFrame);

        Store(buffer, 2);
        Assert.Equal(2u, await engine.NextAsync(limit.Token));
        await ticks.AdvanceTwiceAsync(limit.Token);
        await host.StopAsync(limit.Token);
        var snapshot = store.GetSnapshot();
        // この実 RuntimeHost fixture では UDP を無効化している。観測確定は送信成功ではない。
        Assert.Equal(1, snapshot.PublishSuccessCount);
        Assert.Null(snapshot.LatestPublishedFrameNumber);
        Assert.Null(snapshot.LastPublishedAt);
        Assert.Equal(1u, Assert.Single(Assert.IsType<TrackerFrame>(snapshot.LatestFrame).SourceDetections).SourceFrameNumber);
        Assert.False(engine.HasMore);
    }

    /// <summary>無受信中も設定だけを反映し、待ち始めた後の受信通知を取り落とさず、待機中に終了できる。</summary>
    [Fact]
    public async Task IdleSettingsReloadKeepsThePendingReceiveWait()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var engine = new ObservedEngine();
        var ticks = new ManualTicks();
        using var host = BuildHost(engine, ticks);
        var loop = host.Services.GetRequiredService<RuntimeHostOperationLoop>();
        var config = host.Services.GetRequiredService<IConfiguration>();
        await host.StartAsync(limit.Token);
        Assert.False(loop.AppliedOptions.EngineSettings.ErForceNearbyIdRejection);
        config["Tracker:ErForceNearbyIdRejection"] = "true";
        ((IConfigurationRoot)config).Reload();
        await ticks.AdvanceTwiceAsync(limit.Token);
        Assert.True(loop.AppliedOptions.EngineSettings.ErForceNearbyIdRejection);
        Assert.False(engine.HasMore);
        Store(host.Services.GetRequiredService<RuntimeVisionPacketBuffer>(), 42);
        Assert.Equal(42u, await engine.NextAsync(limit.Token));
        await host.StopAsync(limit.Token);
    }

    /// <summary>受信時の設定変更が不正でも、設定を直せば新しい受信を待たずに残った撮影を一度だけ処理する。</summary>
    [Fact]
    public async Task PendingInputSurvivesRejectedSettingsReload()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var engine = new ObservedEngine();
        var ticks = new ManualTicks();
        var errors = new ReloadErrors();
        using var host = BuildHost(engine, ticks, errors);
        var config = (IConfigurationRoot)host.Services.GetRequiredService<IConfiguration>();
        await host.StartAsync(limit.Token);
        config["Tracker:RobotTrackingMode"] = "unknown";
        config.Reload();
        Store(host.Services.GetRequiredService<RuntimeVisionPacketBuffer>(), 42);
        Assert.IsType<InvalidOperationException>(await errors.Reported.Task.WaitAsync(limit.Token));
        Assert.False(engine.HasMore);

        config["Tracker:RobotTrackingMode"] = "ErForce";
        config.Reload();
        await ticks.AdvanceTwiceAsync(limit.Token);
        await host.StopAsync(limit.Token);
        Assert.True(engine.HasMore);
        Assert.Equal(42u, await engine.NextAsync(limit.Token));
        Assert.False(engine.HasMore);
    }

    private sealed class ReloadErrors : ILogger<RuntimeHostLifecycleService>
    {
        internal TaskCompletionSource<Exception?> Reported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>設定の失敗を検出するだけなのでスコープは使わない。</summary>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <summary>設定の反映に失敗したときだけテストへ知らせる。</summary>
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;

        /// <summary>設定を直す前に最初の失敗を待てるようにする。</summary>
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level))
            {
                Reported.TrySetResult(error);
            }
        }
    }

    private static IHost BuildHost(ObservedEngine engine, ManualTicks ticks, ReloadErrors? errors = null, bool publishOnArrival = true)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["RuntimeHost:PublicationMode"] = "CameraArrival";
        builder.Configuration["VisionReceiver:Enabled"] = "false";
        builder.Configuration["Tracker:Receive:Enabled"] = "false";
        builder.Configuration["Tracker:PublishUdp"] = "false";
        builder.Configuration["Tracker:Profiles:default:Engine:PublishOnCameraArrival"] = publishOnArrival.ToString();
        builder.Configuration["Tracker:Profiles:default:Engine:ReorderWindowNs"] = "10000000";
        builder.Configuration["Tracker:Profiles:default:Engine:MergeWindowNs"] = "0";
        builder.Services.AddRuntimeHost(builder.Configuration);
        if (errors is not null)
        {
            builder.Services.AddSingleton<ILogger<RuntimeHostLifecycleService>>(errors);
        }
        builder.Services.AddSingleton<ITrackerEngine>(engine);
        builder.Services.AddSingleton<IRuntimeHostTickSource>(ticks);
        return builder.Build();
    }

    private static void Store(RuntimeVisionPacketBuffer buffer, uint frame, uint camera = 0, double? capture = null)
    {
        var time = capture ?? frame;
        buffer.StorePacket(TrackerContractTestData.CreateDetectionPacket(frame, camera,
            captureTimeSeconds: time, sentTimeSeconds: time), DateTimeOffset.UnixEpoch.AddSeconds(frame));
    }

    private sealed class ManualTicks : IRuntimeHostTickSource
    {
        private readonly Channel<TaskCompletionSource<bool>> waits = Channel.CreateUnbounded<TaskCompletionSource<bool>>();

        /// <summary>設定確認の待機をテスト側に通知し、手動で進めるまで待つ。</summary>
        public ValueTask<bool> WaitForNextTickAsync(CancellationToken cancellationToken)
        {
            var tick = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waits.Writer.TryWrite(tick);
            return new(tick.Task.WaitAsync(cancellationToken));
        }

        internal async Task AdvanceTwiceAsync(CancellationToken token)
        {
            (await waits.Reader.ReadAsync(token)).SetResult(true);
            (await waits.Reader.ReadAsync(token)).SetResult(true);
            // 次回の待機に進んだので、遅くとも最初の設定確認は処理済み。
            await waits.Reader.WaitToReadAsync(token);
        }
    }

    private sealed class ObservedEngine : ITrackerEngine
    {
        private readonly TrackerEngine inner = new();
        private readonly Channel<uint> frames = Channel.CreateUnbounded<uint>();
        internal Action? OnFirstPacket { get; set; }
        internal bool HasMore => frames.Reader.TryPeek(out _);
        internal ValueTask<uint> NextAsync(CancellationToken token) => frames.Reader.ReadAsync(token);

        /// <summary>本物の追跡処理に渡した撮影番号だけをテスト側へ通知する。</summary>
        public TrackerUpdateResult Update(SSL_WrapperPacket? packet, TrackerEngineSettings settings,
            TrackerProfileSwitchRequest? profileSwitchRequest = null)
        {
            if (packet?.Detection is { } detection)
            {
                OnFirstPacket?.Invoke();
                OnFirstPacket = null;
                frames.Writer.TryWrite(detection.FrameNumber);
            }

            return inner.Update(packet, settings, profileSwitchRequest);
        }
    }
}
