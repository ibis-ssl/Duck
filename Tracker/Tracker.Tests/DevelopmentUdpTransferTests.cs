using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Aspire.Hosting.ApplicationModel;
using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;
using Microsoft.Extensions.Logging;

namespace Duck.Tests;

public sealed class DevelopmentUdpTransferTests
{
    private const string VisionDirection = "Vision (Linux to Windows host)";
    private const string TrackerDirection = "Tracker (Windows host to Docker Linux)";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsAppHostSendFailureReportsDirectionAndKeepsFailureExitCode(bool tracker)
    {
        AppHostTerminationState.Reset();
        var visionPort = ReserveLoopbackPort();
        const int trackerPublishedPort = 49111;
        var trackerEndpoint = new EndpointAnnotation(ProtocolType.Udp, "tracker-transport", targetPort: 39111);
        trackerEndpoint.AllocatedEndpoint = new AllocatedEndpoint(
            trackerEndpoint, "127.0.0.1", trackerPublishedPort, "39111");
        var socketFailure = new SocketException((int)SocketError.NetworkUnreachable);
        ValueTask<int> FailSend(UdpClient output, ReadOnlyMemory<byte> payload, IPEndPoint target, CancellationToken token) =>
            ValueTask.FromException<int>(socketFailure);
        var logger = new RecordingLogger<WindowsDevelopmentUdpTransfer>();
        var transfer = new WindowsDevelopmentUdpTransfer(
            IPAddress.Loopback, trackerEndpoint, logger, visionPort, FailSend);
        using var sender = tracker
            ? UdpTransfer.SendMulticast(IPAddress.Loopback)
            : new UdpClient(AddressFamily.InterNetwork);

        var execution = transfer.ExecuteTransferAsync(CancellationToken.None);
        if (tracker)
            await sender.SendAsync(new byte[] { 7 }, UdpTransfer.Tracker);
        else
            await sender.SendAsync(new byte[] { 7 }, new IPEndPoint(IPAddress.Loopback, visionPort));

        var exception = await Assert.ThrowsAsync<UdpTransferSendException>(() => execution);

        Assert.Equal(tracker ? TrackerDirection : VisionDirection, exception.Direction);
        Assert.Equal(tracker ? new IPEndPoint(IPAddress.Loopback, trackerPublishedPort) : UdpTransfer.Vision,
            exception.Destination);
        Assert.Equal(socketFailure.NativeErrorCode, exception.NativeErrorCode);
        Assert.Equal(1, AppHostTerminationState.ExitCode);
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("Sent first", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LinuxSharedRunAsyncPropagatesTheOriginalSocketException()
    {
        using var visionInput = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        using var visionOutput = new UdpClient(AddressFamily.InterNetwork);
        using var trackerInput = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var trackerOutput = new UdpClient(AddressFamily.InterNetwork);
        var socketFailure = new SocketException((int)SocketError.NetworkUnreachable);
        ValueTask<int> FailSend(UdpClient output, ReadOnlyMemory<byte> payload, IPEndPoint target, CancellationToken token) =>
            ValueTask.FromException<int>(socketFailure);
        var forwarding = UdpTransfer.RunAsync(
            visionInput, visionOutput, () => UdpTransfer.Vision,
            trackerInput, trackerOutput, () => UdpTransfer.Tracker,
            _ => { }, CancellationToken.None, FailSend, includeSendDiagnostics: false);

        await sender.SendAsync(new byte[] { 1 }, (IPEndPoint)visionInput.Client.LocalEndPoint!);

        var exception = await Assert.ThrowsAsync<SocketException>(() => forwarding);
        Assert.Same(socketFailure, exception);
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

    [Fact]
    public async Task WindowsNormalCancellationDoesNotLogCriticalOrMarkFailure()
    {
        AppHostTerminationState.Reset();
        using var cancellation = new CancellationTokenSource();
        var logger = new RecordingLogger<WindowsDevelopmentUdpTransfer>();
        var transfer = new WindowsDevelopmentUdpTransfer(
            IPAddress.Loopback,
            new EndpointAnnotation(ProtocolType.Udp, "tracker-transport", targetPort: 39111),
            logger,
            ReserveLoopbackPort());

        var execution = transfer.ExecuteTransferAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await execution.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Critical);
        Assert.Equal(0, AppHostTerminationState.ExitCode);
    }

    private static int ReserveLoopbackPort()
    {
        using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
