using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>従来の通常v2録画を生成して互換読取を検証するためだけのテスト構成。製品の起動設定には公開しない。</summary>
internal static class HistoricalRuntimeHostFixture
{
    /// <summary>現在の共通サービスに過去のエンジンと最新カメラ受信束をテスト用に接続する。</summary>
    internal static IServiceCollection AddHistoricalRuntimeHost(this IServiceCollection services, IConfiguration configuration,
        bool periodicPublication = true)
    {
        services.AddRuntimeHost(configuration);
        var region = RuntimeTrackerConfigurationResolver.ReadStartupRegion(configuration);
        services.AddSingleton(provider => RuntimeTrackerConfigurationResolver.ResolveHistorical(
            provider.GetRequiredService<IOptions<RuntimeTrackerOptions>>().Value, region));
        services.AddSingleton(provider => new RuntimeVisionPacketBuffer(provider.GetRequiredService<TimeProvider>(), false,
            provider.GetRequiredService<IOptions<RuntimeHostOptions>>().Value.OperationLoopIntervalMilliseconds));
        services.AddSingleton(provider => new TrackerCoordinator(provider.GetRequiredService<ITrackerEngine>(),
            provider.GetRequiredService<TrackerPacketGenerator>(), provider.GetRequiredService<TrackerRuntimeResolvedOptions>(),
            provider.GetRequiredService<TrackedSnapshotStore>(), provider.GetRequiredService<ITrackerPacketPublisher>(),
            provider.GetServices<ITrackerObserver>(), periodicPublication, provider.GetRequiredService<TimeProvider>()));
        return services;
    }
}
