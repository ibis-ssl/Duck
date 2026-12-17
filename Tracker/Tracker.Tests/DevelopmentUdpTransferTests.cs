using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Aspire.Hosting.ApplicationModel;
using Duck.Testing.AppHost;
using Duck.Testing.DevelopmentUdpTransfer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Duck.Tests;

/// <summary>開発用 UDP 中継の送信・診断・終了動作を検証します。</summary>
[Collection("Process environment")]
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

    private const string VisionDirection = "Vision (Linux to Windows host)";
    private const string TrackerDirection = "Tracker (Windows host to Docker Linux)";

    /// <summary>送信だけが失敗したとき、方向・実際の宛先・OS コードと元例外を重大ログから確認できます。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task WindowsAppHostSendFailureReportsDirectionAndKeepsFailureExitCode(bool tracker, bool standardMatch)
    {
        AppHostTerminationState.Reset();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var visionDestination = standardMatch ? new IPEndPoint(IPAddress.Loopback, 39113) : null;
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
            IPAddress.Loopback, trackerEndpoint, logger, visionPort, visionDestination);
        using var sender = tracker
            ? UdpTransfer.SendMulticast(IPAddress.Loopback)
            : new UdpClient(AddressFamily.InterNetwork);

        var execution = transfer.ExecuteTransferAsync(timeout.Token, FailSend);
        if (tracker)
            await sender.SendAsync(new byte[] { 7 }, UdpTransfer.Tracker);
        else
            await sender.SendAsync(new byte[] { 7 }, new IPEndPoint(IPAddress.Loopback, visionPort));

        var exception = await Assert.ThrowsAsync<UdpTransferSendException>(() => execution);

        var expectedTarget = tracker ? new IPEndPoint(IPAddress.Loopback, trackerPublishedPort)
            : visionDestination ?? UdpTransfer.Vision;
        var critical = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Critical);
        Assert.Same(socketFailure, exception.InnerException);
        Assert.Same(socketFailure, critical.Error);
        Assert.Contains(tracker ? TrackerDirection : VisionDirection, critical.Message);
        Assert.Contains(expectedTarget.ToString(), critical.Message);
        Assert.Contains(socketFailure.SocketErrorCode.ToString(), critical.Message);
        Assert.Contains($"native {socketFailure.NativeErrorCode}", critical.Message);
        Assert.Equal(1, AppHostTerminationState.ExitCode);
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("Sent first", StringComparison.Ordinal));
        AppHostTerminationState.Reset();
    }

    /// <summary>Linux 中継では送信時のソケット例外を包まずに返します。</summary>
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var forwarding = UdpTransfer.RunAsync(
            visionInput, visionOutput, () => UdpTransfer.Vision,
            trackerInput, trackerOutput, () => UdpTransfer.Tracker,
            _ => { }, timeout.Token, FailSend, includeSendDiagnostics: false);

        await sender.SendAsync(new byte[] { 1 }, (IPEndPoint)visionInput.Client.LocalEndPoint!);

        var exception = await Assert.ThrowsAsync<SocketException>(() => forwarding);
        Assert.Same(socketFailure, exception);
    }

    /// <summary>両方向でデータをそのまま送り、初回通知後に正常に停止します。</summary>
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

    /// <summary>Windows 中継の通常停止では重大ログも異常終了も発生しません。</summary>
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
        /// <summary>出力されたレベル、本文、例外を保持します。</summary>
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = new();

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
