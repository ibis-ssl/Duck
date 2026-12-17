using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;
using Duck.Testing.RefereeDriver.Hosting;
using Google.Protobuf;
using Xunit;

namespace Tracker.Tests;

/// <summary>シミュレーターとの双方向の中継と、複数の呼び出し元が共有する停止処理を検証します。</summary>
public sealed class SimulationControlDatagramRelayTests
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);

    /// <summary>起動した中継がホストサービスと同一のインスタンスで、サービスプロバイダーの非同期破棄が時間内に終わることを確認します。</summary>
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
        Exception? testFailure = null;
        try
        {
            var relay = provider.GetRequiredService<SimulationControlDatagramRelay>();
            var hostedService = Assert.IsAssignableFrom<IHostedService>(
                Assert.Single(provider.GetServices<IHostedService>()));

            Assert.Same(relay, hostedService);
            await WaitWithinTimeoutAsync(relay.StartAsync(CancellationToken.None), "relay startup before DI provider disposal");
        }
        catch (Exception exception)
        {
            testFailure = exception;
            throw;
        }
        finally
        {
            try
            {
                await WaitWithinTimeoutAsync(
                    provider.DisposeAsync().AsTask(),
                    "DI provider asynchronous disposal");
            }
            catch when (testFailure is not null)
            {
                // Keep a failure from the test body as the primary failure.
            }
        }
    }

    /// <summary>1つの停止待ちを取り消しても、他の待機は継続し、停止処理の本体は繰り返し呼んでも1回だけ実行されることを確認します。</summary>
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

        using var cancelledWaiterSource = new CancellationTokenSource();
        Task? cancelledWaiter = null;
        Task[] stopWaiters = [];
        Task[] disposeWaiters = [];
        Exception? testFailure = null;
        try
        {
            await WaitWithinTimeoutAsync(relay.StartAsync(CancellationToken.None), "relay startup before shared shutdown");
            cancelledWaiter = relay.StopAsync(cancelledWaiterSource.Token);
            await WaitWithinTimeoutAsync(stopEntered.Task, "initial StopAsync entering shared shutdown");

            stopWaiters = Enumerable.Range(0, 3)
                .Select(_ => relay.StopAsync(CancellationToken.None))
                .ToArray();
            disposeWaiters = Enumerable.Range(0, 2)
                .Select(_ => relay.DisposeAsync().AsTask())
                .ToArray();

            Assert.Equal(1, stopCoreCalls);
            Assert.False(cancelledWaiter.IsCompleted, "The cancellable waiter should be pending at the shutdown gate.");
            for (var index = 0; index < stopWaiters.Length; index++)
            {
                Assert.False(stopWaiters[index].IsCompleted, $"StopAsync waiter {index} should be pending at the shutdown gate.");
            }
            for (var index = 0; index < disposeWaiters.Length; index++)
            {
                Assert.False(disposeWaiters[index].IsCompleted, $"DisposeAsync waiter {index} should be pending at the shutdown gate.");
            }

            cancelledWaiterSource.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => WaitWithinTimeoutAsync(cancelledWaiter, "cancelled StopAsync waiter completion"));
            Assert.Equal(1, stopCoreCalls);
            for (var index = 0; index < stopWaiters.Length; index++)
            {
                Assert.False(stopWaiters[index].IsCompleted, $"StopAsync waiter {index} should remain pending after another waiter's cancellation.");
            }
            for (var index = 0; index < disposeWaiters.Length; index++)
            {
                Assert.False(disposeWaiters[index].IsCompleted, $"DisposeAsync waiter {index} should remain pending after another waiter's cancellation.");
            }

            stopGate.TrySetResult();
            await WaitWithinTimeoutAsync(
                Task.WhenAll(stopWaiters.Concat(disposeWaiters)),
                "shared StopAsync and DisposeAsync waiters completing after gate release");
            await WaitWithinTimeoutAsync(relay.StopAsync(CancellationToken.None), "repeated StopAsync after shutdown");
            await WaitWithinTimeoutAsync(relay.DisposeAsync().AsTask(), "first repeated DisposeAsync after shutdown");
            await WaitWithinTimeoutAsync(relay.DisposeAsync().AsTask(), "second repeated DisposeAsync after shutdown");
            Assert.Equal(1, stopCoreCalls);
        }
        catch (Exception exception)
        {
            testFailure = exception;
            throw;
        }
        finally
        {
            stopGate.TrySetResult();
            var pendingWaiters = stopWaiters.Concat(disposeWaiters).ToList();
            if (cancelledWaiter is not null && !cancelledWaiter.IsCanceled)
            {
                pendingWaiters.Add(cancelledWaiter);
            }

            try
            {
                if (pendingWaiters.Count > 0)
                {
                    await WaitWithinTimeoutAsync(
                        Task.WhenAll(pendingWaiters),
                        "started shutdown waiters during cleanup");
                }
            }
            catch when (testFailure is not null)
            {
                // Preserve the test-body failure while still attempting relay disposal.
            }
            finally
            {
                try
                {
                    await WaitWithinTimeoutAsync(relay.DisposeAsync().AsTask(), "relay disposal during cleanup");
                }
                catch when (testFailure is not null)
                {
                    // Keep cleanup failures from replacing the test-body failure.
                }
            }
        }
    }

    private static async Task WaitWithinTimeoutAsync(Task task, string operation)
    {
        try
        {
            await task.WaitAsync(ShutdownTimeout);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"Timed out waiting for {operation}.", exception);
        }
    }

    /// <summary>ホストサービスを停止してサービスプロバイダーを破棄した後も、中継の停止と破棄を繰り返せることを確認します。</summary>
    [Fact]
    public async Task HostedStopThenServiceProviderDisposalOfBothRegistrationsIsSafe()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => new SimulationControlDatagramRelay(IPAddress.Loopback,
            controlListenPort: 0, blueListenPort: 0));
        services.AddHostedService(provider => provider.GetRequiredService<SimulationControlDatagramRelay>());
        var provider = services.BuildServiceProvider();
        var relay = provider.GetRequiredService<SimulationControlDatagramRelay>();
        var hosted = Assert.Single(provider.GetServices<IHostedService>());
        Assert.Same(relay, hosted);
        await hosted.StartAsync(CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();
        await relay.StopAsync(CancellationToken.None);
        await relay.DisposeAsync();
    }

    /// <summary>転送中に発生した例外が停止・破棄・再度の停止でいずれも同じ例外として伝わることを確認します。</summary>
    [Fact]
    public async Task RepeatedStopAndDisposePreserveUnexpectedForwardingFailure()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var logger = new FailingBlueLogger();
        var relay = new SimulationControlDatagramRelay(IPAddress.Loopback,
            controlListenPort: 0, blueListenPort: 0,
            blueSimulatorPort: ((IPEndPoint)simulator.Client.LocalEndPoint!).Port, logger: logger);
        await relay.StartAsync(CancellationToken.None);
        await client.SendAsync(new byte[] { 0x0a, 0x02, 0x08, 0x03 },
            new IPEndPoint(IPAddress.Loopback, relay.BlueListenPort));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await logger.Called.Task.WaitAsync(timeout.Token);
        var firstStop = relay.StopAsync(CancellationToken.None);
        var disposal = relay.DisposeAsync().AsTask();
        Assert.Same(logger.Expected, await Assert.ThrowsAsync<InvalidOperationException>(() => firstStop));
        Assert.Same(logger.Expected, await Assert.ThrowsAsync<InvalidOperationException>(() => disposal));
        Assert.Same(logger.Expected, await Assert.ThrowsAsync<InvalidOperationException>(() => relay.StopAsync(CancellationToken.None)));
    }

    private sealed class FailingBlueLogger : ILogger<SimulationControlDatagramRelay>
    {
        internal TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal InvalidOperationException Expected { get; } = new("unexpected forwarding diagnostic failure");
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("MATCH_BLUE_ROBOT_COMMAND ", StringComparison.Ordinal))
            {
                Called.TrySetResult();
                throw Expected;
            }
        }
    }

    /// <summary>青チームの指令と応答がどちらも元のバイト列のまま転送され、応答は青用の待受ポートから戻ることを確認します。</summary>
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

    /// <summary>シミュレーターの制御指令と応答が元のバイト列のまま転送され、応答は制御用の待受ポートから戻ることを確認します。</summary>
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
