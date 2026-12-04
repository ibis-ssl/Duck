using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using Aspire.Hosting.ApplicationModel;
using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;

namespace Duck.Tests;

public sealed class DevelopmentUdpTransferTests
{
    [Fact]
    public async Task WindowsAppHostSendFailureKeepsFailureExitCodeAndAddsTransferContext()
    {
        AppHostTerminationState.Reset();
        int inputPort;
        using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            inputPort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        var socketFailure = new SocketException((int)SocketError.NetworkUnreachable);
        ValueTask<int> FailSend(UdpClient output, ReadOnlyMemory<byte> payload, IPEndPoint target, CancellationToken token) =>
            ValueTask.FromException<int>(socketFailure);
        var transfer = new WindowsDevelopmentUdpTransfer(
            IPAddress.Loopback,
            new EndpointAnnotation(ProtocolType.Udp, "tracker-transport"),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WindowsDevelopmentUdpTransfer>.Instance,
            inputPort,
            FailSend);

        var execution = transfer.ExecuteTransferAsync(CancellationToken.None);
        await sender.SendAsync(new byte[] { 7 }, new IPEndPoint(IPAddress.Loopback, inputPort));

        var exception = await Assert.ThrowsAsync<UdpTransferSendException>(() => execution);

        Assert.Equal("Vision (Linux to Windows host)", exception.Direction);
        Assert.Equal(UdpTransfer.Vision, exception.Destination);
        Assert.Equal(socketFailure.NativeErrorCode, exception.NativeErrorCode);
        Assert.Equal(1, AppHostTerminationState.ExitCode);
    }

    [Fact]
    public async Task SendFailureReportsDirectionDestinationAndNativeSocketReasonWithoutFirstPacketNotification()
    {
        using var visionInput = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var visionSender = new UdpClient(AddressFamily.InterNetwork);
        using var visionOutput = new UdpClient(AddressFamily.InterNetwork);
        using var trackerInput = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var trackerOutput = new UdpClient(AddressFamily.InterNetwork);
        var destination = new IPEndPoint(IPAddress.Loopback, 10020);
        var firstPacketNotifications = new List<string>();
        using var cancellation = new CancellationTokenSource();

        var socketFailure = new SocketException((int)SocketError.NetworkUnreachable);
        ValueTask<int> FailSend(UdpClient output, ReadOnlyMemory<byte> payload, IPEndPoint target, CancellationToken token) =>
            ValueTask.FromException<int>(socketFailure);

        var forwarding = UdpTransfer.RunAsync(
            visionInput, visionOutput, () => destination,
            trackerInput, trackerOutput, () => new IPEndPoint(IPAddress.Loopback, 39111),
            firstPacketNotifications.Add, cancellation.Token, FailSend,
            "Vision (Linux to Windows host)", "Tracker (Windows host to Docker Linux)");
        var inputEndpoint = (IPEndPoint)visionInput.Client.LocalEndPoint!;
        await visionSender.SendAsync(new byte[] { 1, 2, 3 }, inputEndpoint);

        var exception = await Assert.ThrowsAsync<UdpTransferSendException>(() => forwarding);

        Assert.Equal("Vision (Linux to Windows host)", exception.Direction);
        Assert.Equal(destination, exception.Destination);
        Assert.Equal(socketFailure.NativeErrorCode, exception.NativeErrorCode);
        Assert.Contains("NetworkUnreachable", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"(native {socketFailure.NativeErrorCode})", exception.Message, StringComparison.Ordinal);
        Assert.IsType<SocketException>(exception.InnerException);
        Assert.Empty(firstPacketNotifications);
    }

    [Fact]
    public async Task SuccessfulBidirectionalForwardingKeepsDatagramsFirstPacketNotificationsAndCancellation()
    {
        using var visionInput = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var visionSender = new UdpClient(AddressFamily.InterNetwork);
        using var visionOutput = new UdpClient(AddressFamily.InterNetwork);
        using var visionReceiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var trackerInput = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var trackerSender = new UdpClient(AddressFamily.InterNetwork);
        using var trackerOutput = new UdpClient(AddressFamily.InterNetwork);
        using var trackerReceiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var cancellation = new CancellationTokenSource();
        var notifications = new ConcurrentQueue<string>();

        var forwarding = UdpTransfer.RunAsync(
            visionInput, visionOutput, () => (IPEndPoint)visionReceiver.Client.LocalEndPoint!,
            trackerInput, trackerOutput, () => (IPEndPoint)trackerReceiver.Client.LocalEndPoint!,
            notifications.Enqueue, cancellation.Token);
        await visionSender.SendAsync(new byte[] { 1, 2, 3 }, (IPEndPoint)visionInput.Client.LocalEndPoint!);
        await trackerSender.SendAsync(new byte[] { 4, 5 }, (IPEndPoint)trackerInput.Client.LocalEndPoint!);

        var visionDatagram = await visionReceiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var trackerDatagram = await trackerReceiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await cancellation.CancelAsync();
        await forwarding.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(new byte[] { 1, 2, 3 }, visionDatagram.Buffer);
        Assert.Equal(new byte[] { 4, 5 }, trackerDatagram.Buffer);
        Assert.Equal(new[] { "Tracker", "Vision" }, notifications.Order(StringComparer.Ordinal).ToArray());
    }
}
