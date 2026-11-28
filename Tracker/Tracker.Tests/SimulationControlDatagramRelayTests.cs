using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Duck.Testing.RefereeDriver.Hosting;
using Google.Protobuf;
using Xunit;

namespace Tracker.Tests;

public sealed class SimulationControlDatagramRelayTests
{
    [Fact]
    public async Task SharedHostedServiceRegistrationCanBeStoppedAndDisposedByProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton(provider => new SimulationControlDatagramRelay(
            IPAddress.Loopback,
            controlListenPort: 0,
            blueListenPort: 0));
        services.AddHostedService(provider => provider.GetRequiredService<SimulationControlDatagramRelay>());

        var provider = services.BuildServiceProvider();
        var relay = provider.GetRequiredService<SimulationControlDatagramRelay>();
        var hostedService = Assert.IsAssignableFrom<IHostedService>(
            Assert.Single(provider.GetServices<IHostedService>()));

        Assert.Same(relay, hostedService);
        await relay.StartAsync(CancellationToken.None);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task CancelledWaiterDoesNotCancelSharedShutdownOrOtherWaiters()
    {
        var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCoreCalls = 0;
        var relay = new SimulationControlDatagramRelay(
            IPAddress.Loopback,
            controlListenPort: 0,
            blueListenPort: 0,
            stopCompletionGate: () =>
            {
                Interlocked.Increment(ref stopCoreCalls);
                stopEntered.TrySetResult();
                return stopGate.Task;
            });

        await relay.StartAsync(CancellationToken.None);
        using var cancelledWaiterSource = new CancellationTokenSource();
        var cancelledWaiter = relay.StopAsync(cancelledWaiterSource.Token);
        await stopEntered.Task;

        var stopWaiters = Enumerable.Range(0, 3)
            .Select(_ => relay.StopAsync(CancellationToken.None))
            .ToArray();
        var disposeWaiters = Enumerable.Range(0, 2)
            .Select(_ => relay.DisposeAsync().AsTask())
            .ToArray();

        Assert.Equal(1, stopCoreCalls);
        Assert.False(cancelledWaiter.IsCompleted);
        Assert.All(stopWaiters, waiter => Assert.False(waiter.IsCompleted));
        Assert.All(disposeWaiters, waiter => Assert.False(waiter.IsCompleted));

        cancelledWaiterSource.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);
        Assert.Equal(1, stopCoreCalls);
        Assert.All(stopWaiters, waiter => Assert.False(waiter.IsCompleted));
        Assert.All(disposeWaiters, waiter => Assert.False(waiter.IsCompleted));

        stopGate.SetResult();
        await Task.WhenAll(stopWaiters.Concat(disposeWaiters));
        await relay.StopAsync(CancellationToken.None);
        await relay.DisposeAsync();
        await relay.DisposeAsync();
        Assert.Equal(1, stopCoreCalls);
    }

    [Fact]
    public async Task BlueCommandAndSimulatorResponseAreForwardedByteForByte()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await using var relay = new SimulationControlDatagramRelay(
            IPAddress.Loopback,
            controlListenPort: 0,
            blueListenPort: 0,
            blueSimulatorPort: ((IPEndPoint)simulator.Client.LocalEndPoint!).Port);
        await relay.StartAsync(CancellationToken.None);

        var command = new byte[] { 0x0a, 0x02, 0x08, 0x03 };
        await client.SendAsync(command, new IPEndPoint(IPAddress.Loopback, relay.BlueListenPort));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var forwarded = await simulator.ReceiveAsync(timeout.Token);
        Assert.Equal(command, forwarded.Buffer);

        var response = new byte[] { 0x12, 0x02, 0x08, 0x03 };
        await simulator.SendAsync(response, forwarded.RemoteEndPoint);
        var returned = await client.ReceiveAsync(timeout.Token);
        Assert.Equal(response, returned.Buffer);
        Assert.Equal(relay.BlueListenPort, returned.RemoteEndPoint.Port);
    }

    [Fact]
    public async Task SimulatorControlPacketIsForwardedByteForByte()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await using var relay = new SimulationControlDatagramRelay(
            IPAddress.Loopback,
            controlListenPort: 0,
            blueListenPort: 0,
            controlSimulatorPort: ((IPEndPoint)simulator.Client.LocalEndPoint!).Port);
        await relay.StartAsync(CancellationToken.None);

        var command = new global::SimulatorCommand
        {
            Control = new global::SimulatorControl
            {
                TeleportBall = new global::TeleportBall { X = 0, Y = 0 },
            },
        }.ToByteArray();
        await client.SendAsync(command, new IPEndPoint(IPAddress.Loopback, relay.ControlListenPort));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var forwarded = await simulator.ReceiveAsync(timeout.Token);
        Assert.Equal(command, forwarded.Buffer);

        var response = new global::SimulatorResponse().ToByteArray();
        await simulator.SendAsync(response, forwarded.RemoteEndPoint);
        var returned = await client.ReceiveAsync(timeout.Token);
        Assert.Equal(response, returned.Buffer);
        Assert.Equal(relay.ControlListenPort, returned.RemoteEndPoint.Port);
    }
}
