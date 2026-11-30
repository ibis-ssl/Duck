using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Duck.Testing.RefereeDriver.Hosting;
using Google.Protobuf;

namespace Tracker.Tests;

public sealed class SimulatorInitialSetupResponseTests
{
    [Fact]
    public async Task InitialSetupReturnsBeforeResponseAndSendsExactlyOneUnchangedDatagram()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var sender = new SimulatorBallControlClient((IPEndPoint)simulator.Client.LocalEndPoint!, TimeSpan.FromMilliseconds(500));
        var receive = simulator.ReceiveAsync();

        var beforeSend = DateTimeOffset.UtcNow;
        await sender.SendInitialOwnHalfSetupAsync(true, CancellationToken.None, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        var afterSend = DateTimeOffset.UtcNow;
        var sent = await receive.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(SimulatorBallControlClient.CreateInitialOwnHalfSetupCommand(true), sent.Buffer);
        var responseSent = simulator.SendAsync(new SimulatorResponse().ToByteArray(), sent.RemoteEndPoint);
        var observation = await sender.CompleteInitialSetupObservationAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await responseSent;
        var expectedCommand = SimulatorBallControlClient.CreateInitialOwnHalfSetupCommand(true);
        var expectedResponse = new SimulatorResponse().ToByteArray();

        Assert.Equal("response_received", observation!.Status);
        Assert.Equal(expectedCommand.Length, observation.SentDatagramBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expectedCommand)), observation.SentDatagramSha256);
        Assert.Equal("127.0.0.1", observation.DestinationIp);
        Assert.Equal(((IPEndPoint)simulator.Client.LocalEndPoint!).Port, observation.DestinationPort);
        Assert.NotNull(observation.SendStartedAtUtc);
        Assert.NotNull(observation.SendCompletedAtUtc);
        Assert.InRange(observation.SendStartedAtUtc.Value, beforeSend, afterSend);
        Assert.InRange(observation.SendCompletedAtUtc.Value, observation.SendStartedAtUtc.Value, afterSend);
        Assert.NotNull(observation.ResponseReceivedAtUtc);
        Assert.Equal(expectedResponse.Length, observation.DatagramBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expectedResponse)), observation.ResponseDatagramSha256);
        Assert.Empty(observation.Errors);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendInitialOwnHalfSetupAsync(true, CancellationToken.None, CancellationToken.None));
        Assert.Equal(0, simulator.Available);
        Assert.Equal(observation, await sender.CompleteInitialSetupObservationAsync());
    }

    [Fact]
    public async Task CompletingInitialSetupWaitsForBoundedResponseDeadlineInsteadOfCancelingReceive()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var clock = new ManualDeadlineClock();
        var timeout = TimeSpan.FromMilliseconds(40);
        var sender = new SimulatorBallControlClient((IPEndPoint)simulator.Client.LocalEndPoint!, timeout, clock);
        var receive = simulator.ReceiveAsync();

        Task<SimulatorResponseObservation?>? completion = null;
        try
        {
            await sender.SendInitialOwnHalfSetupAsync(false, CancellationToken.None, CancellationToken.None);
            await receive.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal([timeout], clock.RegisteredDueTimes);
            Assert.Equal(0, clock.FiredCount);
            completion = sender.CompleteInitialSetupObservationAsync();
            Assert.False(completion.IsCompleted);
            clock.Advance(timeout - TimeSpan.FromTicks(1));
            Assert.Equal(0, clock.FiredCount);
            Assert.False(completion.IsCompleted);
            clock.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(1, clock.FiredCount);
            var observation = await completion.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal("no_response_observed", observation!.Status);
            Assert.Contains("within 0.04s", observation.Reason);
        }
        finally
        {
            await ReapObservationAsync(sender, clock, timeout, completion);
        }
    }

    [Fact]
    public async Task CompletingInitialSetupBeforeDeadlineStillObservesUdpResponse()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var clock = new ManualDeadlineClock();
        var timeout = TimeSpan.FromMilliseconds(40);
        var sender = new SimulatorBallControlClient((IPEndPoint)simulator.Client.LocalEndPoint!, timeout, clock);

        Task<SimulatorResponseObservation?>? completion = null;
        try
        {
            await sender.SendInitialOwnHalfSetupAsync(false, CancellationToken.None, CancellationToken.None);
            var sent = await simulator.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal([timeout], clock.RegisteredDueTimes);
            Assert.Equal(0, clock.FiredCount);
            completion = sender.CompleteInitialSetupObservationAsync();
            clock.Advance(timeout - TimeSpan.FromTicks(1));
            Assert.Equal(0, clock.FiredCount);

            var response = new SimulatorResponse().ToByteArray();
            await simulator.SendAsync(response, sent.RemoteEndPoint);
            var observation = await completion.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal("response_received", observation!.Status);
            Assert.Equal(response.Length, observation.DatagramBytes);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(response)), observation.ResponseDatagramSha256);
            Assert.Equal(0, clock.FiredCount);
        }
        finally
        {
            await ReapObservationAsync(sender, clock, timeout, completion);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletingInitialSetupKeepsTheDispatchResponseWindow(bool respondBeforeDeadline)
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var stopObservation = new CancellationTokenSource();
        var clock = new global::Tracker.Tests.ManualDeadlineClock();
        var window = TimeSpan.FromMilliseconds(40);
        var sender = new SimulatorBallControlClient((IPEndPoint)simulator.Client.LocalEndPoint!, window, clock);

        try
        {
            await sender.SendInitialOwnHalfSetupAsync(false, CancellationToken.None, stopObservation.Token);
            var sent = await simulator.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));

            // Spend half the dispatch window before requesting completion.
            Assert.Equal(0, clock.Advance(window / 2));
            var completion = sender.CompleteInitialSetupObservationAsync();
            var tick = TimeSpan.FromTicks(1);
            Assert.Equal(0, clock.Advance(window / 2 - tick));
            Assert.False(completion.IsCompleted);

            if (respondBeforeDeadline)
            {
                await simulator.SendAsync(new SimulatorResponse().ToByteArray(), sent.RemoteEndPoint);
                var response = await completion.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal("response_received", response!.Status);
            }
            else
            {
                Assert.Equal(1, clock.Advance(tick));
                var response = await completion.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal("no_response_observed", response!.Status);
                Assert.Contains($"within {window.TotalSeconds:g}s", response.Reason);
            }
        }
        finally
        {
            stopObservation.Cancel();
        }
    }

    private static async Task ReapObservationAsync(
        SimulatorBallControlClient sender,
        ManualDeadlineClock clock,
        TimeSpan timeout,
        Task<SimulatorResponseObservation?>? completion)
    {
        completion ??= sender.CompleteInitialSetupObservationAsync();
        if (clock.FiredCount == 0)
            clock.Advance(timeout);
        _ = await Record.ExceptionAsync(async () => await completion.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    /// <summary>観測期限用の単発timerを実時間に依存せず進める。</summary>
    private sealed class ManualDeadlineClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private readonly List<TimeSpan> registeredDueTimes = [];
        private long timestamp;
        private int firedCount;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (gate) return timestamp; }
        public IReadOnlyList<TimeSpan> RegisteredDueTimes { get { lock (gate) return registeredDueTimes.ToArray(); } }
        public int FiredCount { get { lock (gate) return firedCount; } }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (gate)
            {
                timers.Add(timer);
                registeredDueTimes.Add(dueTime);
            }
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            List<Action> callbacks = [];
            lock (gate)
            {
                timestamp += elapsed.Ticks;
                foreach (var timer in timers)
                    if (timer.TakeDueCallback(timestamp) is { } callback)
                    {
                        callbacks.Add(callback);
                        firedCount++;
                    }
            }
            foreach (var callback in callbacks) callback();
        }

        private sealed class ManualTimer(ManualDeadlineClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long due = long.MaxValue;
            private bool disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                    throw new NotSupportedException("観測期限fixtureは単発timerだけを使用する。");
                lock (clock.gate)
                {
                    if (disposed) return false;
                    due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.timestamp + dueTime.Ticks;
                    return true;
                }
            }

            public Action? TakeDueCallback(long now)
            {
                if (disposed || now < due) return null;
                due = long.MaxValue;
                return () => callback(state);
            }

            public void Dispose() { lock (clock.gate) { disposed = true; due = long.MaxValue; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturesEmptyOrErrorResponseAndClosesTheSocket(bool withError)
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var local = (IPEndPoint)socket.Client.LocalEndPoint!;
        await using var capture = new InitialSetupResponseCapture(socket,
            (IPEndPoint)simulator.Client.LocalEndPoint!, TimeSpan.FromSeconds(2), CancellationToken.None);
        var response = new SimulatorResponse();
        if (withError)
            response.Errors.Add(new SimulatorError { Code = "UNSUPPORTED", Message = "Unsupported teleport option" });
        var payload = response.ToByteArray();

        var beforeResponse = DateTimeOffset.UtcNow;
        await simulator.SendAsync(payload, local);
        var observation = await capture.Observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("response_received", observation.Status);
        Assert.NotNull(observation.ResponseReceivedAtUtc);
        Assert.InRange(observation.ResponseReceivedAtUtc.Value, beforeResponse, DateTimeOffset.UtcNow);
        Assert.Equal(payload.Length, observation.DatagramBytes);
        Assert.Equal(simulator.Client.LocalEndPoint!.ToString(), observation.RemoteEndpoint);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), observation.ResponseDatagramSha256);
        Assert.Equal(withError ? 1 : 0, observation.Errors.Count);
        if (withError)
            Assert.Equal(new("UNSUPPORTED", "Unsupported teleport option"), Assert.Single(observation.Errors));
        Assert.Throws<ObjectDisposedException>(() => socket.Send([1], 1, local));
    }

    [Fact]
    public async Task InvalidResponseIsDistinctFromSimulatorErrors()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var local = (IPEndPoint)socket.Client.LocalEndPoint!;
        await using var capture = new InitialSetupResponseCapture(socket,
            (IPEndPoint)simulator.Client.LocalEndPoint!, TimeSpan.FromSeconds(2), CancellationToken.None);

        var payload = new byte[] { 0x0a, 0xff };
        await simulator.SendAsync(payload, local);
        var observation = await capture.Observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("invalid_response", observation.Status);
        Assert.NotNull(observation.ResponseReceivedAtUtc);
        Assert.Equal(2, observation.DatagramBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), observation.ResponseDatagramSha256);
        Assert.Empty(observation.Errors);
    }

    [Fact]
    public async Task DeadlineRecordsNeutralMissingResponseAndClosesTheSocket()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var local = (IPEndPoint)socket.Client.LocalEndPoint!;
        await using var capture = new InitialSetupResponseCapture(socket,
            (IPEndPoint)simulator.Client.LocalEndPoint!, TimeSpan.FromMilliseconds(30), CancellationToken.None);

        var observation = await capture.Observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("no_response_observed", observation.Status);
        Assert.Contains("within 0.03s", observation.Reason);
        Assert.Contains("does not establish non-receipt or non-application", observation.Reason);
        Assert.Throws<ObjectDisposedException>(() => socket.Send([1], 1, local));
    }

    [Fact]
    public async Task StartCancellationStopsObservationAndCanBeDisposedRepeatedly()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var start = new CancellationTokenSource();
        var capture = new InitialSetupResponseCapture(socket,
            (IPEndPoint)simulator.Client.LocalEndPoint!, TimeSpan.FromSeconds(30), start.Token);

        start.Cancel();
        var observation = await capture.Observation.WaitAsync(TimeSpan.FromSeconds(2));
        await capture.DisposeAsync();
        await capture.DisposeAsync();

        Assert.Equal("no_response_observed", observation.Status);
        Assert.Contains("canceled", observation.Reason);
    }

    [Fact]
    public async Task CanceledObserverCannotDisposeSocketWhileSendOwnershipIsPending()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var local = (IPEndPoint)socket.Client.LocalEndPoint!;
        using var observerCanceled = new CancellationTokenSource();
        observerCanceled.Cancel();
        var sendCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var capture = new InitialSetupResponseCapture(socket,
            (IPEndPoint)simulator.Client.LocalEndPoint!, TimeSpan.FromSeconds(5), observerCanceled.Token,
            sendCompleted.Task);

        try
        {
            // A pre-canceled receive deterministically reaches cleanup before the send releases ownership.
            Assert.False(capture.Observation.IsCompleted);
            Assert.Equal(local, socket.Client.LocalEndPoint);
            Assert.Equal(0, simulator.Available);
        }
        finally
        {
            sendCompleted.TrySetResult();
        }

        var observation = await capture.Observation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("no_response_observed", observation.Status);
        Assert.Throws<ObjectDisposedException>(() => socket.Send([1], 1, local));
    }
    [Fact]
    public async Task ReceiveFailureIsRecordedWithoutThrowingIntoMatchProgression()
    {
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await using var capture = new InitialSetupResponseCapture(socket,
            (IPEndPoint)simulator.Client.LocalEndPoint!, TimeSpan.FromSeconds(2), CancellationToken.None);

        socket.Dispose();
        var observation = await capture.Observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("receive_error", observation.Status);
        Assert.Empty(observation.Errors);
        Assert.NotEmpty(observation.Reason);
    }
}
