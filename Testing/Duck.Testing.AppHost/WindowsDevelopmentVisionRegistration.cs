using System.Net;
using System.Net.Sockets;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Duck.Testing.AppHost;

/// <summary>Windows 開発構成の Vision 受信と UDP 中継を登録します。</summary>
internal static class WindowsDevelopmentVisionRegistration
{
    /// <summary>RuntimeHost の Vision 待受と中継の送信先を構成します。</summary>
    internal static void Configure(
        IResourceBuilder<ExecutableResource> runtime,
        IServiceCollection services,
        bool standardWindowsMatch,
        (string InterfaceName, IPAddress InterfaceAddress, EndpointAnnotation Endpoint)? transfer = null)
    {
        var destination = standardWindowsMatch && transfer is not null
            ? new IPEndPoint(IPAddress.Loopback, 39113)
            : null;
        var address = destination?.Address.ToString();
        var port = destination?.Port ?? 10020;
        runtime.WithEnvironment("VisionReceiver__MulticastAddress", address ?? "224.5.23.2")
            .WithEnvironment("VisionReceiver__ListenAddress", address ?? "0.0.0.0")
            .WithEndpoint(port: port, targetPort: port, name: "vision-udp", isProxied: false, protocol: ProtocolType.Udp);
        var vision = runtime.Resource.GetEndpoint("vision-udp");
        runtime.WithEnvironment(context =>
            context.EnvironmentVariables["VisionReceiver__Port"] = vision.Property(EndpointProperty.TargetPort));

        if (transfer is { } tracker)
        {
            if (destination is null)
                runtime.WithEnvironment("VisionReceiver__InterfaceAddress", IPAddress.Loopback.ToString());
            runtime.WithEnvironment("Tracker__Profiles__sim__Publish__InterfaceName", tracker.InterfaceName);
            services.AddHostedService(provider => new WindowsDevelopmentUdpTransfer(
                tracker.InterfaceAddress, tracker.Endpoint,
                provider.GetRequiredService<ILogger<WindowsDevelopmentUdpTransfer>>(),
                visionDestination: destination));
        }
    }
}
