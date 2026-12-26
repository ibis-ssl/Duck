using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Duck.Testing.Diagnostics;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>入出力側が停止要求に応じないときに、制御メッセージの中継が戻る条件を確認します。</summary>
public sealed class RuntimeIdentityControlNonCooperativeLivenessTests
{
    /// <summary>行の書き込みやバッファーの書き出しが同期的に止まっても、その解除を待たずに中継が終了することを確認します。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RelayReturnsWhenOutputCallBlocksSynchronously(bool blockWriteLine)
    {
        var runId = Guid.NewGuid().ToString("N");
        const string resourceId = "duck";
        var diagnostics = new RuntimeVisionReceiverDiagnostics(new ServiceReceiveDiagnostics());
        var socketPath = Path.Combine(Path.GetTempPath(), $"duck-identity-sync-output-{Guid.NewGuid():N}.sock");
        await using var server = new RuntimeIdentityControlServer(socketPath, diagnostics, runId, resourceId);
        await server.StartAsync(CancellationToken.None);
        var prepare = JsonSerializer.Serialize(new
        {
            type = "prepare", runId, resourceId, containerId = new string('a', 64), generation = 1,
        });
        using var input = new StringReader(prepare + "\n");
        var output = new SynchronousBlockingTextWriter(blockWriteLine);
        var clock = new ManualDeadlineClock();
        using var cleanup = new CancellationTokenSource();
        var relayTask = Task.Run(() => RuntimeIdentityControlRelay.RunAsync(
            input, output, socketPath, cleanup.Token, TimeSpan.FromMilliseconds(150), clock));
        Exception? testFailure = null;
        try
        {
            await output.Entered.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, clock.Advance(TimeSpan.FromMilliseconds(149)));
            Assert.False(relayTask.IsCompleted);
            Assert.Equal(1, clock.Advance(TimeSpan.FromMilliseconds(1)));
            // 実時間の上限はテストのハングを検出するためのもの。中継の期限は上の時計で決める。
            Assert.Equal(2, await relayTask.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        catch (Exception error)
        {
            testFailure = error;
            throw;
        }
        finally
        {
            output.Release();
            await ReapAsync(cleanup, relayTask, testFailure);
        }
    }

    /// <summary>バッファーの書き出しがキャンセルを無視しても、期限に達すると処理の解放を待たずに中継が終了することを確認します。</summary>
    [Fact]
    public async Task RelayReturnsWhenFlushIgnoresCancellationToken()
    {
        var runId = Guid.NewGuid().ToString("N");
        const string resourceId = "duck";
        var diagnostics = new RuntimeVisionReceiverDiagnostics(new ServiceReceiveDiagnostics());
        var socketPath = Path.Combine(Path.GetTempPath(), $"duck-identity-async-flush-{Guid.NewGuid():N}.sock");
        await using var server = new RuntimeIdentityControlServer(socketPath, diagnostics, runId, resourceId);
        await server.StartAsync(CancellationToken.None);
        var prepare = JsonSerializer.Serialize(new
        {
            type = "prepare", runId, resourceId, containerId = new string('b', 64), generation = 1,
        });
        using var input = new StringReader(prepare + "\n");
        var output = new NonCooperativeFlushTextWriter();
        var clock = new ManualDeadlineClock();
        using var cleanup = new CancellationTokenSource();
        var relayTask = Task.Run(() => RuntimeIdentityControlRelay.RunAsync(
            input, output, socketPath, cleanup.Token, TimeSpan.FromMilliseconds(150), clock));
        Exception? testFailure = null;
        try
        {
            Assert.True(await Task.WhenAny(output.Entered, Task.Delay(TimeSpan.FromSeconds(2))) == output.Entered,
                "The relay did not enter the output flush.");
            var result = await AssertDeadlineAsync(clock, relayTask, await output.Entered, () => output.IsReleased);
            Assert.NotEqual(130, result);
        }
        catch (Exception error)
        {
            testFailure = error;
            throw;
        }
        finally
        {
            output.Release();
            await ReapAsync(cleanup, relayTask, testFailure);
        }
    }

    /// <summary>入力の読み取りがキャンセルを無視しても、期限に達すると中継が終了コード2を返すことを確認します。</summary>
    [Fact]
    public async Task RelayReturnsWhenInputReadIgnoresCancellationToken()
    {
        var input = new NonCooperativeTextReader();
        using var output = new StringWriter();
        var clock = new ManualDeadlineClock();
        using var cleanup = new CancellationTokenSource();
        var relayTask = Task.Run(() => RuntimeIdentityControlRelay.RunAsync(
            input, output, Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.sock"),
            cleanup.Token, TimeSpan.FromMilliseconds(150), clock));
        Exception? testFailure = null;
        try
        {
            Assert.True(await Task.WhenAny(input.Entered, Task.Delay(TimeSpan.FromSeconds(2))) == input.Entered,
                "The relay did not enter the input read.");
            var result = await AssertDeadlineAsync(clock, relayTask, await input.Entered, () => input.IsReleased);
            Assert.Equal(2, result);
        }
        catch (Exception error)
        {
            testFailure = error;
            throw;
        }
        finally
        {
            input.Release();
            await ReapAsync(cleanup, relayTask, testFailure);
        }
    }

    private static async Task<int> AssertDeadlineAsync(
        ManualDeadlineClock clock, Task<int> relayTask, CancellationToken operationToken, Func<bool> isReleased)
    {
        clock.Advance(TimeSpan.FromMilliseconds(149));
        Assert.False(operationToken.IsCancellationRequested);
        Assert.False(relayTask.IsCompleted);
        Assert.False(isReleased());

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(operationToken.IsCancellationRequested, "The operation must receive cancellation at 150 ms.");
        Assert.True(await Task.WhenAny(relayTask, Task.Delay(TimeSpan.FromSeconds(1))) == relayTask,
            "The relay did not terminate after the operation deadline.");
        var result = await relayTask;
        Assert.False(isReleased(), "The non-cooperative operation must still be blocked when the relay exits.");
        return result;
    }

    private static async Task ReapAsync(CancellationTokenSource cleanup, Task<int> relayTask, Exception? testFailure)
    {
        var cancellationError = await Record.ExceptionAsync(() => cleanup.CancelAsync());
        var reapError = await Record.ExceptionAsync(async () =>
            await relayTask.WaitAsync(TimeSpan.FromSeconds(2)));

        // A late fault must still be observed if the bounded wait itself fails.
        if (reapError is TimeoutException)
            _ = relayTask.ContinueWith(static task => _ = task.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        var cleanupErrors = new[] { cancellationError, reapError }
            .Where(error => error is not null && !ReferenceEquals(error, testFailure))
            .Cast<Exception>().ToArray();
        if (cleanupErrors.Length == 0) return;

        if (testFailure is not null)
            throw new AggregateException("The test failed and relay cleanup also failed.", [testFailure, .. cleanupErrors]);

        throw new AggregateException("Relay cleanup failed.", cleanupErrors);
    }

    private sealed class SynchronousBlockingTextWriter(bool blockWriteLine) : TextWriter
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Encoding Encoding => Encoding.UTF8;
        public Task Entered => entered.Task;
        public void Release() => release.TrySetResult();

        public override Task WriteLineAsync(string? value)
        {
            if (!blockWriteLine) return Task.CompletedTask;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            if (blockWriteLine) return Task.CompletedTask;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class NonCooperativeFlushTextWriter : TextWriter
    {
        private readonly TaskCompletionSource<CancellationToken> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Encoding Encoding => Encoding.UTF8;
        public Task<CancellationToken> Entered => entered.Task;
        public bool IsReleased => release.Task.IsCompleted;
        public void Release() => release.TrySetResult();
        public override Task WriteLineAsync(string? value) => Task.CompletedTask;
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            entered.TrySetResult(cancellationToken);
            return release.Task;
        }
    }

    private sealed class NonCooperativeTextReader : TextReader
    {
        private readonly TaskCompletionSource<int> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<CancellationToken> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CancellationToken> Entered => entered.Task;
        public bool IsReleased => release.Task.IsCompleted;
        public void Release() => release.TrySetResult(0);
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult(cancellationToken);
            return new ValueTask<int>(release.Task);
        }
    }
}
