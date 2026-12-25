using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;
using Duck.Testing.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tracker.RuntimeHost;

/// <summary>
/// Tracker.RuntimeHost の headless host 用 service 登録。
/// </summary>
public static class RuntimeHostServiceCollectionExtensions
{
    /// <summary>
    /// RuntimeHost scaffold に必要な options と hosted service を登録する。
    /// </summary>
    public static IServiceCollection AddRuntimeHost(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<RuntimeHostOptions>()
            .Bind(configuration.GetSection(RuntimeHostOptions.SectionName))
            .Validate(
                options => options.OperationLoopIntervalMilliseconds > 0,
                "RuntimeHost:OperationLoopIntervalMilliseconds must be greater than 0.")
            .Validate(options => Enum.IsDefined(options.PublicationMode), "Unknown RuntimeHost:PublicationMode.")
            .Validate(options => Enum.IsDefined(options.TrackingWorld) && (options.TrackingWorld != TrackerWorldMode.ErForce || options.PublicationMode == TrackerPublicationMode.Periodic), "ER-Force世界には定期周期が必要です。")
            .ValidateOnStart();
        services
            .AddOptions<RuntimeVisionReceiverOptions>()
            .Bind(configuration.GetSection(RuntimeVisionReceiverOptions.SectionName))
            .Validate(
                options => options.Port > 0,
                "VisionReceiver:Port must be greater than 0.")
            .ValidateOnStart();
        services
            .AddOptions<RuntimeTrackerOptions>()
            .Bind(configuration.GetSection(RuntimeTrackerOptions.SectionName))
            .ValidateOnStart();
        services
            .AddOptions<RuntimeTrackerReceiveOptions>()
            .Bind(configuration.GetSection(RuntimeTrackerReceiveOptions.SectionName))
            .Validate(options => !options.Enabled || (options.Port > 0 && options.Port <= 65535),
                "Tracker:Receive:Port must be a valid UDP port.")
            .ValidateOnStart();
        services
            .AddOptions<RuntimeMatchRecordingOptions>()
            .Bind(configuration.GetSection(RuntimeMatchRecordingOptions.SectionName));

        var startupRegion = RuntimeTrackerConfigurationResolver.ReadStartupRegion(configuration);
        services.AddSingleton(serviceProvider =>
            RuntimeTrackerConfigurationResolver.Resolve(
                serviceProvider.GetRequiredService<IOptions<RuntimeTrackerOptions>>().Value, startupRegion,
                serviceProvider.GetRequiredService<IOptions<RuntimeHostOptions>>().Value));
        services.AddSingleton(serviceProvider =>
        {
            var resolvedOptions = serviceProvider.GetRequiredService<TrackerRuntimeResolvedOptions>();
            return new TrackerPacketGenerator(
                resolvedOptions.PublisherOptions.SourceName,
                resolvedOptions.PublisherOptions.Uuid);
        });
        services.AddSingleton<ITrackerEngine, TrackerEngine>();
        services.AddSingleton(serviceProvider =>
        {
            var resolvedOptions = serviceProvider.GetRequiredService<TrackerRuntimeResolvedOptions>();
            return new TrackedSnapshotStore(resolvedOptions.EngineSettings.ProfileName);
        });
        services.AddSingleton<ITrackerPacketPublisher>(serviceProvider =>
        {
            var resolvedOptions = serviceProvider.GetRequiredService<TrackerRuntimeResolvedOptions>();
            return new UdpTrackerPacketPublisher(resolvedOptions.PublisherOptions);
        });
        services.AddSingleton(sp => new TrackerCoordinator(
            sp.GetRequiredService<ITrackerEngine>(), sp.GetRequiredService<TrackerPacketGenerator>(),
            sp.GetRequiredService<TrackerRuntimeResolvedOptions>(), sp.GetRequiredService<TrackedSnapshotStore>(),
            sp.GetRequiredService<ITrackerPacketPublisher>(), sp.GetServices<ITrackerObserver>(),
            periodicPublication: sp.GetRequiredService<IOptions<RuntimeHostOptions>>().Value.PublicationMode == TrackerPublicationMode.Periodic,
            clock: sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(serviceProvider => new ServiceReceiveDiagnostics(
            ServiceReceiveDiagnostics.ParseIdentity(
                configuration["Testing:Diagnostics:RunId"], configuration["Testing:Diagnostics:ResourceId"],
                configuration["Testing:Diagnostics:ContainerId"], configuration["Testing:Diagnostics:Generation"]),
            serviceProvider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<RuntimeVisionReceiverDiagnostics>();
        services.AddSingleton(sp => new RuntimeVisionPacketBuffer(sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<TrackerRuntimeResolvedOptions>().SelectedWorld is not null,
            sp.GetRequiredService<IOptions<RuntimeHostOptions>>().Value.OperationLoopIntervalMilliseconds));
        services.AddSingleton(serviceProvider => new RuntimeHostOperationLoop(
            serviceProvider.GetRequiredService<RuntimeVisionPacketBuffer>(),
            serviceProvider.GetRequiredService<TrackerCoordinator>(),
            serviceProvider.GetRequiredService<TrackerRuntimeResolvedOptions>(),
            serviceProvider.GetRequiredService<RuntimeMatchRecordingSession>(),
            serviceProvider.GetRequiredService<IOptionsMonitor<RuntimeTrackerOptions>>(),
            serviceProvider.GetRequiredService<TimeProvider>(),
            serviceProvider.GetRequiredService<IOptionsMonitor<RuntimeHostOptions>>()));
        services.AddSingleton<IRuntimeHostTickSource, RuntimeHostPeriodicTickSource>();
        services.AddSingleton<McapHostExecutionFailure>();
        services.AddSingleton<RuntimeMatchRecordingSession>();
        services.AddHostedService<RuntimeMatchRecordingHostedService>();
        services.AddHostedService<RuntimeVisionReceiverService>();
        services.AddHostedService<RuntimeTrackerReceiverService>();
        services.AddHostedService<RuntimeHostLifecycleService>();
        services.AddHostedService<RuntimeIdentityControlHostedService>();

        return services;
    }
}
