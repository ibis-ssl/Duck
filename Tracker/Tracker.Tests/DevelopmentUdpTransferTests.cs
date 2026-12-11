using System.Net;
using System.Net.Sockets;
using Aspire.Hosting.ApplicationModel;
using Duck.Testing.AppHost;
using Microsoft.Extensions.Logging.Abstractions;

namespace Duck.Tests;

/// <summary>開発用 UDP 中継の Vision 転送を検証します。</summary>
public sealed class DevelopmentUdpTransferTests
{
    /// <summary>Windows 標準試合の Vision が専用ループバックポートで受信できることを確認します。</summary>
    [Fact]
    public async Task WindowsStandardVisionReachesRuntimeHostOnSeparateLoopbackPort()
    {
        var (receiver, joins) = Tracker.RuntimeHost.RuntimeVisionReceiverService.CreateUdpClient(
            new Tracker.RuntimeHost.RuntimeVisionReceiverOptions
            {
                MulticastAddress = "127.0.0.1",
                ListenAddress = "127.0.0.1",
                Port = 0,
            });
        using var runtime = receiver;
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var destination = (IPEndPoint)runtime.Client.LocalEndPoint!;
        var ingress = new IPEndPoint(IPAddress.Loopback, ReserveLoopbackPort());
        var tracker = new EndpointAnnotation(ProtocolType.Udp, "tracker-transport", targetPort: 39111);
        var transfer = new WindowsDevelopmentUdpTransfer(IPAddress.Loopback, tracker, NullLogger<WindowsDevelopmentUdpTransfer>.Instance,
            ingress.Port, visionDestination: destination);

        var execution = transfer.ExecuteTransferAsync(cancellation.Token);
        byte[] payload = [42, 5, 23];
        try
        {
            await sender.SendAsync(payload, ingress, cancellation.Token);
            var received = await runtime.ReceiveAsync(cancellation.Token);
            Assert.Equal(payload, received.Buffer);
            Assert.Equal(IPAddress.Loopback, received.RemoteEndPoint.Address);
            Assert.Empty(joins.JoinedInterfaces);
            Assert.Empty(joins.FailedInterfaces);
        }
        finally
        {
            await cancellation.CancelAsync();
            await execution.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    private static int ReserveLoopbackPort()
    {
        using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    }
}
