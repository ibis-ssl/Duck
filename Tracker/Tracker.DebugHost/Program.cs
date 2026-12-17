using Tracker.DebugHost.Capture;
using Tracker.Core;
using Tracker.DebugHost;
using Duck.Testing.Diagnostics;
using Tracker.DebugHost.Components;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;
using Microsoft.Extensions.Options;
using TrackerConnectionLib;
using Tracker.Diagnostics.Mcap;

if (DebugHostIdentityControlProtocol.IsRelayCommand(args))
{
    using var relayCancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelRelay = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        relayCancellation.Cancel();
    };
    Console.CancelKeyPress += cancelRelay;
    try
    {
        return await DebugHostIdentityControlProtocol.RelayAsync(
            Console.In, Console.Out, DebugHostIdentityControlProtocol.SocketPath, relayCancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelRelay;
    }
}

var builder = WebApplication.CreateBuilder(args);
DebugHostHealthEndpoints.ConfigureInternalHttp(builder);
builder.Services.AddSingleton<McapHostExecutionFailure>();
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton(serviceProvider => new ServiceReceiveDiagnostics(
    ServiceReceiveDiagnostics.ParseIdentity(
        builder.Configuration["Testing:Diagnostics:RunId"], builder.Configuration["Testing:Diagnostics:ResourceId"],
        builder.Configuration["Testing:Diagnostics:ContainerId"], builder.Configuration["Testing:Diagnostics:Generation"]),
    serviceProvider.GetRequiredService<TimeProvider>()));

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.Configure<VisionReceiverOptions>(builder.Configuration.GetSection("VisionReceiver"));
builder.Services.Configure<TrackerOptions>(builder.Configuration.GetSection("Tracker"));
var replayOnly = builder.Configuration.GetValue<bool>("Testing:DebugHost:ReplayOnly");
if (replayOnly)
{
    DebugHostReplayOnlyConfiguration.Apply(builder.Configuration);
}
var startupTrackerOptions = builder.Configuration.GetSection("Tracker").Get<TrackerOptions>() ?? new TrackerOptions();
var resolvedTrackerOptions = TrackerConfigurationResolver.Resolve(startupTrackerOptions);
builder.Services.AddSingleton<DiagnosticTrackerDeserializer>();
if (!replayOnly && builder.Configuration.GetValue<bool>("Testing:IdentityControl:Enabled"))
    builder.Services.AddHostedService<DebugHostIdentityControlHostedService>();
builder.Services.AddSingleton(serviceProvider =>
{
    var trackerOptions = serviceProvider.GetRequiredService<IOptions<TrackerOptions>>().Value;
    var visionReceiverOptions = serviceProvider.GetRequiredService<IOptions<VisionReceiverOptions>>().Value;
    return new VisionReceiverRuntimeOptionsStore(
        VisionReceiverConfigurationResolver.Resolve(
            visionReceiverOptions,
            trackerOptions.ActiveProfileName));
});
builder.Services.AddSingleton(serviceProvider =>
    new VisionPacketCaptureRuntimeControl(
        serviceProvider.GetRequiredService<IOptions<VisionReceiverOptions>>().Value.PacketCapture.Enabled,
        allowEnable: !replayOnly, changeCapture: serviceProvider.GetRequiredService<DebugCaptureRecorder>().SetRecording));
builder.Services.AddSingleton<DebugCaptureRecorder>();
builder.Services.AddSingleton<IVisionCaptureInput>(sp => sp.GetRequiredService<DebugCaptureRecorder>());
builder.Services.AddSingleton<ISampleCaptureInput>(sp => sp.GetRequiredService<DebugCaptureRecorder>());
builder.Services.AddSingleton<ITrackerCaptureInput>(sp => sp.GetRequiredService<DebugCaptureRecorder>());
builder.Services.AddSingleton(resolvedTrackerOptions);
builder.Services.AddSingleton<TrackerRuntimeResolvedOptions>(serviceProvider =>
    serviceProvider.GetRequiredService<TrackerResolvedOptions>());
builder.Services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<TrackerResolvedOptions>().EngineSettings);
builder.Services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<TrackerResolvedOptions>().PublisherOptions);
builder.Services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<TrackerResolvedOptions>().Diagnostics);
builder.Services.AddSingleton<ITrackerEngine, TrackerEngine>();
builder.Services.AddSingleton(serviceProvider =>
    new TrackedSnapshotStore(
        serviceProvider.GetRequiredService<IOptions<TrackerOptions>>().Value.ActiveProfileName));
builder.Services.AddSingleton<ITrackerPacketPublisher, UdpTrackerPacketPublisher>();
builder.Services.AddSingleton<ITrackerObserver, VisionReceiverProfileSwitchObserver>();
builder.Services.AddSingleton<TrackerPacketGenerator>(serviceProvider =>
{
    var resolved = serviceProvider.GetRequiredService<TrackerResolvedOptions>();
    return new TrackerPacketGenerator(resolved.PublisherOptions.SourceName, resolved.PublisherOptions.Uuid);
});
builder.Services.AddSingleton<TrackerCoordinator>();
builder.Services.AddSingleton<TrackerDiagnosticsLogReader>();
builder.Services.AddSingleton<TrackerRenderSnapshotLogReader>();
builder.Services.AddSingleton<TrackerDiagnosticsComparisonViewStateReader>();
builder.Services.AddSingleton<TrackerProfileRequestService>();
builder.Services.AddSingleton<VisionPacketStore>();
builder.Services.AddSingleton<VisionLiveComparisonSnapshotComposer>();
builder.Services.AddSingleton<ExternalTrackerSnapshotStore>();
builder.Services.AddSingleton<VisionLiveDisplaySnapshotProvider>();
builder.Services.AddSingleton<DiagnosticsSampleCaptureLoop>();
builder.Services.AddHostedService<DiagnosticsSampleHostedService>();
builder.Services.AddSingleton(serviceProvider =>
{
    var publisherOptions = serviceProvider.GetRequiredService<TrackerPublisherOptions>();
    return new MultiTrackerManager<TrackerPacketAdapter>(
        publisherOptions.Uuid,
        publisherOptions.SourceName);
});
if (startupTrackerOptions.Receive.Enabled)
{
    builder.Services.AddSingleton(serviceProvider =>
    {
        var publisherOptions = serviceProvider.GetRequiredService<TrackerPublisherOptions>();
        var trackerOptions = serviceProvider.GetRequiredService<IOptions<TrackerOptions>>().Value;
        var receiveEndpoint = TrackerReceiveEndpointResolver.Resolve(
            trackerOptions.Receive,
            publisherOptions);
        return new UdpTrackerReceiver<TrackerPacketAdapter>(
            receiveEndpoint.Port,
            receiveEndpoint.MulticastAddress,
            serviceProvider.GetRequiredService<DiagnosticTrackerDeserializer>(),
            receiveEndpoint.InterfaceAddress);
    });
    builder.Services.AddSingleton<TrackerConnectionLibSnapshotRecorder>();
    builder.Services.AddHostedService<TrackerConnectionLibReceiverHostedService>();
}

if (!replayOnly)
{
    builder.Services.AddSingleton<VisionReceiverService>();
    builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<VisionReceiverService>());
}

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // コンテナ用の HTTP 待受は、以下で明示的な構成に応じて選択する。
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
DebugHostHealthEndpoints.UseTransportMiddleware(app);

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();
app.MapPost(
    "/api/tracker/profile-switch/{profileName}",
    (string profileName, TrackerProfileRequestService profileRequestService) =>
    {
        profileRequestService.RequestProfileSwitch(profileName);
        return Results.Accepted($"/api/tracker/profile-switch/{profileName}");
    });
app.MapGet(
    "/health/comparison",
    (ExternalTrackerSnapshotStore trackerSnapshots,
        VisionPacketStore visionPackets,
        IConfiguration configuration,
        ServiceReceiveDiagnostics diagnostics) =>
        DebugHostHealthEndpoints.GetComparisonHealthResult(trackerSnapshots, visionPackets, configuration, diagnostics));
app.MapGet("/health/vision", (ServiceReceiveDiagnostics diagnostics, IConfiguration configuration, VisionPacketStore packets) =>
    DebugHostHealthEndpoints.GetVisionHealthResult(diagnostics, configuration, packets));

var diagnosticsLogProvider = new McapDiagnosticsLoggerProvider(resolvedTrackerOptions.Diagnostics.DirectoryPath);
await McapDiagnosticsHostRunner.RunAsync(
    app.Services.GetRequiredService<ILoggerFactory>(),
    diagnosticsLogProvider,
    app.Services.GetRequiredService<McapHostExecutionFailure>(),
    () => app.RunAsync());

return 0;
