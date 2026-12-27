using System.Net.WebSockets;
using System.Text;
using Duck.Testing.RefereeDriver;

namespace Tracker.Tests;

/// <summary>試合制御の状態を WebSocket から読み取る際の分割受信、制限と接続の後片付けを検証します。</summary>
public sealed class GameControllerStateTransportTests
{
    private const string HaltJson =
        """{"matchState":{"command":{"type":"HALT","forTeam":"UNKNOWN"},"gameState":{"type":"HALT"}}}""";

    /// <summary>継続状態は取得時刻の有無にかかわらず、指定した接続で同じ審判状態を読む。</summary>
    [Fact]
    public async Task ControlClientUsesConfiguredConnectionForBothContinuationReads()
    {
        var endpoint = new Uri("ws://127.0.0.1:0/api/control");
        var calls = new List<Uri>();
        var client = new GameControllerWebSocketControlClient(endpoint, (uri, token) =>
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri);
            return Task.FromResult<WebSocket>(new ScriptedSocket(Text(HaltJson),
                Text("""{"gcState":{"continueActions":[]}}""")));
        }, (_, _) => { });

        var untimed = await client.ReadContinuationStateAsync(CancellationToken.None);
        var timed = await client.ReadContinuationStateWithTimingAsync(CancellationToken.None);

        Assert.Equal(new[] { endpoint, endpoint }, calls);
        Assert.NotNull(untimed);
        Assert.Equal("Halt", untimed.Command);
        Assert.Equal(untimed.Command, timed.State?.Command);
        Assert.Equal(untimed.Phase, timed.State?.Phase);
        Assert.NotNull(timed.AcquiredAtUtc);
    }

    /// <summary>UTF8文字の途中で分かれたTextも、完成messageを組み立ててから正規化する。</summary>
    [Fact]
    public async Task FragmentedUtf8MatchStateReturnsHalt()
    {
        var payload = Encoding.UTF8.GetBytes(HaltJson[..^1] + ""","note":"審判"}""");
        var cut = Array.IndexOf(payload, (byte)0xe5) + 1;
        Assert.True(cut > 0 && cut < payload.Length - 1);
        using var socket = new ScriptedSocket(
            new Frame(payload[..cut], End: false),
            new Frame(payload[cut..(cut + 1)], End: false),
            new Frame(payload[(cut + 1)..]));
        var client = CreateClient(socket);

        var observed = await client.ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Equal(GameControllerCommandKind.Halt, observed.Command);
        Assert.Equal(GameControllerMatchPhase.Halt, observed.Phase);
        Assert.Equal(3, socket.ReceiveCalls);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>分割された初期Outputの後も別messageとしてmatchStateを読み、前messageのbyteを混ぜない。</summary>
    [Fact]
    public async Task FragmentedInitialOutputDoesNotEndMatchStateRead()
    {
        using var socket = new ScriptedSocket(
            new Frame(Encoding.UTF8.GetBytes("""{"gcSta"""), End: false),
            new Frame(Encoding.UTF8.GetBytes("""te":{}}""")),
            Text(HaltJson));
        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observed);
        Assert.Equal(GameControllerCommandKind.Halt, observed.Command);
        Assert.Equal(3, socket.ReceiveCalls);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>不正JSONやOutputではない構造を成功にせず、通常の入力失敗として観測値なしを返す。</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("\"not-an-output\"")]
    [InlineData("{\"matchState\":[]}")]
    public async Task InvalidOutputReturnsNoObservation(string json)
    {
        using var socket = new ScriptedSocket(Text(json));
        GameControllerMatchSnapshot? observed = null;
        var error = await Record.ExceptionAsync(async () =>
            observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Null(error);
        Assert.Null(observed);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>Closeやbinaryを状態JSONと解釈しない。</summary>
    [Theory]
    [InlineData(WebSocketMessageType.Close)]
    [InlineData(WebSocketMessageType.Binary)]
    public async Task NonTextMessageReturnsNoObservation(WebSocketMessageType type)
    {
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Type: type));
        var observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(observed);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>受信中の切断を成功にせず、接続を破棄して観測値なしへ戻す。</summary>
    [Fact]
    public async Task ReceiveDisconnectReturnsNoObservation()
    {
        using var socket = new ScriptedSocket(new Frame(ReadOnlyMemory<byte>.Empty,
            Failure: new WebSocketException(WebSocketError.ConnectionClosedPrematurely)));
        GameControllerMatchSnapshot? observed = null;
        var error = await Record.ExceptionAsync(async () =>
            observed = await CreateClient(socket).ReadMatchStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Null(error);
        Assert.Null(observed);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>上限ちょうどの完成messageは受理し、正常JSONでも一byte超過すれば観測値を返さない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogicalMessageByteLimitHasAnInclusiveBoundary(bool oneByteOver)
    {
        var payload = Encoding.UTF8.GetBytes(HaltJson + (oneByteOver ? " " : ""));
        using var socket = new ScriptedSocket(new Frame(payload));
        var options = new GameControllerStateReadOptions
        {
            MaximumMessageBytes = Encoding.UTF8.GetByteCount(HaltJson),
            Timeout = TimeSpan.FromSeconds(2),
        };
        var observed = await CreateClient(socket, options).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        if (oneByteOver)
            Assert.Null(observed);
        else
        {
            Assert.NotNull(observed);
            Assert.Equal(GameControllerCommandKind.Halt, observed.Command);
        }
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>一fragmentごとではなく、完成messageの合計byte数で上限を確認する。</summary>
    [Fact]
    public async Task FragmentedMessageOverTotalByteLimitReturnsNoObservation()
    {
        var payload = Encoding.UTF8.GetBytes(HaltJson + " ");
        var split = payload.Length / 2;
        using var socket = new ScriptedSocket(new Frame(payload[..split], End: false), new Frame(payload[split..]));
        var options = new GameControllerStateReadOptions
        {
            MaximumMessageBytes = payload.Length - 1,
            Timeout = TimeSpan.FromSeconds(2),
        };
        var observed = await CreateClient(socket, options).ReadMatchStateAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(observed);
        AssertClosedWithoutWrites(socket);
    }

    /// <summary>明示した読取窓の満了後に解放された正常frameを、新しい成功にしない。</summary>
    [Fact]
    public async Task DeadlineRejectsValidFrameReleasedAtExpiry()
    {
        var clock = new ManualReadClock();
        var release = NewSignal();
        using var cancellation = new CancellationTokenSource();
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task));
        var options = new GameControllerStateReadOptions { Timeout = TimeSpan.FromSeconds(2) };
        var read = CreateClient(socket, options, clock).ReadMatchStateAsync(cancellation.Token);
        try
        {
            await socket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(options.Timeout);
            release.TrySetResult();
            GameControllerMatchSnapshot? observed = null;
            var error = await Record.ExceptionAsync(async () =>
                observed = await read.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Null(error);
            Assert.Null(observed);
            AssertClosedWithoutWrites(socket);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(read.IsCompleted, "期限fixtureの読取Taskを回収する。");
        }
    }

    /// <summary>呼出し元の明示取消は成功や通常の空観測に変換せず、読取と接続を終端する。</summary>
    [Fact]
    public async Task CallerCancellationDuringReceiveRemainsCancellation()
    {
        var release = NewSignal();
        using var cancellation = new CancellationTokenSource();
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task));
        var read = CreateClient(socket).ReadMatchStateAsync(cancellation.Token);
        try
        {
            await socket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            AssertClosedWithoutWrites(socket);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(read.IsCompleted, "取消fixtureの読取Taskを回収する。");
        }
    }

    /// <summary>状態読み取りの内部期限切れと JSON の不正を異なる診断として残すことを確認します。</summary>
    [Fact]
    public async Task ReadDiagnosticDistinguishesInternalDeadlineFromMalformedJson()
    {
        var clock = new ManualReadClock();
        var release = NewSignal();
        using var deadlineSocket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task));
        var timeoutOptions = new GameControllerStateReadOptions { Timeout = TimeSpan.FromSeconds(2) };
        var deadlineEvents = new List<GameControllerStateReadDiagnostic>();
        var read = CreateClient(deadlineSocket, timeoutOptions, clock, deadlineEvents.Add)
            .ReadMatchStateWithTimingAsync(CancellationToken.None);
        await deadlineSocket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(timeoutOptions.Timeout);
        release.TrySetResult();
        var timedOut = await read.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(timedOut.Snapshot);
        Assert.Equal(GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded, timedOut.DiagnosticKind);
        Assert.Equal(GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded, Assert.Single(deadlineEvents).Kind);
        AssertClosedWithoutWrites(deadlineSocket);

        var malformedEvents = new List<GameControllerStateReadDiagnostic>();
        using var malformedSocket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes("{")));
        var malformed = await CreateClient(malformedSocket, onReadDiagnostic: malformedEvents.Add)
            .ReadMatchStateWithTimingAsync(CancellationToken.None);
        Assert.Null(malformed.Snapshot);
        Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson, malformed.DiagnosticKind);
        Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson, Assert.Single(malformedEvents).Kind);
        AssertClosedWithoutWrites(malformedSocket);
    }

    /// <summary>呼び出し元の取り消しを内部期限切れと区別して記録することを確認します。</summary>
    [Fact]
    public async Task ReadDiagnosticDistinguishesExternalCancellation()
    {
        var release = NewSignal();
        using var cancellation = new CancellationTokenSource();
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task));
        var events = new List<GameControllerStateReadDiagnostic>();
        var read = CreateClient(socket, onReadDiagnostic: events.Add).ReadMatchStateWithTimingAsync(cancellation.Token);
        try
        {
            await socket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            Assert.Equal(GameControllerStateReadDiagnosticKind.ExternalCancellation, Assert.Single(events).Kind);
            AssertClosedWithoutWrites(socket);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(read.IsCompleted);
        }
    }

    /// <summary>時刻付きの読み取りで失敗したとき、期限と呼び出し元の取り消しの区別が再送出する例外に残ることを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedReadDeadlineAndCallerCancellationPreserveDiagnosticOnPropagatedException(bool continuation)
    {
        var clock = new ManualReadClock();
        var release = NewSignal();
        using var cancellation = new CancellationTokenSource();
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task,
            IgnoreCancellationUntilRelease: true));
        var timeout = TimeSpan.FromSeconds(2);
        var events = new List<GameControllerStateReadDiagnostic>();
        var read = StartTimedRead(CreateClient(socket,
            new GameControllerStateReadOptions { Timeout = timeout }, clock, events.Add), continuation,
            cancellation.Token);
        try
        {
            await socket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(timeout);
            await cancellation.CancelAsync();
            Assert.False(read.IsCompleted);
            release.TrySetResult();

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            var diagnostic = Assert.Single(events);
            Assert.Equal(GameControllerStateReadDiagnosticKind.ExternalCancellation, diagnostic.Kind);
            Assert.True(GameControllerStateClient.TryGetReadDiagnostic(exception, out var attached));
            Assert.Equal(diagnostic, attached);
            Assert.NotEqual(default, diagnostic.ObservedAtUtc);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(read.IsCompleted);
        }
    }

    /// <summary>内部期限より先に呼び出し元が取り消した場合は、外部取り消しを記録することを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedReadCallerCancellationBeforeDeadlineRemainsExternal(bool continuation)
    {
        var clock = new ManualReadClock();
        var release = NewSignal();
        using var cancellation = new CancellationTokenSource();
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task,
            IgnoreCancellationUntilRelease: true));
        var timeout = TimeSpan.FromSeconds(2);
        var events = new List<GameControllerStateReadDiagnostic>();
        var read = StartTimedRead(CreateClient(socket,
            new GameControllerStateReadOptions { Timeout = timeout }, clock, events.Add), continuation,
            cancellation.Token);
        try
        {
            await socket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            Assert.False(read.IsCompleted);
            clock.Advance(timeout);
            release.TrySetResult();

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            var diagnostic = Assert.Single(events);
            Assert.Equal(GameControllerStateReadDiagnosticKind.ExternalCancellation, diagnostic.Kind);
            Assert.True(GameControllerStateClient.TryGetReadDiagnostic(exception, out var attached));
            Assert.Equal(diagnostic, attached);
            Assert.Equal(1, clock.UtcNowCalls);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(read.IsCompleted);
        }
    }

    /// <summary>失敗時刻の取得中に取り消しが届く場合、外部取り消しを一度だけ診断することを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedReadCallerCancellationDuringBoundaryTimestampUsesExternalDecisionOnce(bool continuation)
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ManualReadClock(() => cancellation.Cancel());
        var release = NewSignal();
        using var socket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task));
        var timeout = TimeSpan.FromSeconds(2);
        var events = new List<GameControllerStateReadDiagnostic>();
        var read = StartTimedRead(CreateClient(socket,
            new GameControllerStateReadOptions { Timeout = timeout }, clock, events.Add), continuation,
            cancellation.Token);
        try
        {
            await socket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(timeout);

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            var diagnostic = Assert.Single(events);
            Assert.Equal(GameControllerStateReadDiagnosticKind.ExternalCancellation, diagnostic.Kind);
            Assert.True(GameControllerStateClient.TryGetReadDiagnostic(exception, out var attached));
            Assert.Equal(diagnostic, attached);
            Assert.Equal(1, clock.UtcNowCalls);
            Assert.Equal(clock.GetUtcNowValue, diagnostic.ObservedAtUtc);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(read.IsCompleted);
        }
    }

    /// <summary>WebSocket の初回読み取りと取り消しが重なっても、外部取り消しの診断が例外に残ることを確認します。</summary>
    [Fact]
    public async Task InitialReadCallerCancellationAtWebSocketFailurePreservesDiagnostic()
    {
        using var cancellation = new CancellationTokenSource();
        var events = new List<GameControllerStateReadDiagnostic>();
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, _) =>
            {
                cancellation.Cancel();
                return Task.FromException<WebSocket>(new WebSocketException("cancelled during connect failure"));
            }, onReadDiagnostic: events.Add);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await client.ReadMatchStateWithTimingAsync(cancellation.Token));

        var diagnostic = Assert.Single(events);
        Assert.Equal(GameControllerStateReadDiagnosticKind.ExternalCancellation, diagnostic.Kind);
        Assert.True(GameControllerStateClient.TryGetReadDiagnostic(exception, out var attached));
        Assert.Equal(diagnostic, attached);
    }

    /// <summary>継続状態を期限までに読み取れない場合、取得時刻ではなく内部期限切れを返すことを確認します。</summary>
    [Fact]
    public async Task ContinuationReadDiagnosticDistinguishesInternalDeadline()
    {
        var clock = new ManualReadClock();
        var release = NewSignal();
        using var deadlineSocket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: release.Task));
        var timeoutOptions = new GameControllerStateReadOptions { Timeout = TimeSpan.FromSeconds(2) };
        var deadlineEvents = new List<GameControllerStateReadDiagnostic>();
        var deadlineRead = CreateClient(deadlineSocket, timeoutOptions, clock, deadlineEvents.Add)
            .ReadContinuationStateWithTimingAsync(CancellationToken.None);
        await deadlineSocket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(timeoutOptions.Timeout);
        release.TrySetResult();
        var timedOut = await deadlineRead.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(timedOut.State);
        Assert.Equal(GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded,
            Assert.Single(deadlineEvents).Kind);
        AssertClosedWithoutWrites(deadlineSocket);
    }

    /// <summary>継続状態の壊れた JSON を正常受信とみなさず、不正データの診断を返すことを確認します。</summary>
    [Fact]
    public async Task ContinuationReadDiagnosticDistinguishesMalformedJson()
    {
        var malformedEvents = new List<GameControllerStateReadDiagnostic>();
        using var malformedSocket = new ScriptedSocket(new Frame(Encoding.UTF8.GetBytes("{")));
        var malformed = await CreateClient(malformedSocket, onReadDiagnostic: malformedEvents.Add)
            .ReadContinuationStateWithTimingAsync(CancellationToken.None);
        Assert.Null(malformed.State);
        Assert.Null(malformed.AcquiredAtUtc);
        Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson, malformed.DiagnosticKind);
        Assert.NotNull(malformed.FailureObservedAtUtc);
        Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson,
            Assert.Single(malformedEvents).Kind);
        AssertClosedWithoutWrites(malformedSocket);
    }

    /// <summary>継続状態の読み取り中に呼び出し元が取り消した場合、外部取り消しを伝えることを確認します。</summary>
    [Fact]
    public async Task ContinuationReadDiagnosticDistinguishesExternalCancellation()
    {
        var cancellationRelease = NewSignal();
        using var cancellation = new CancellationTokenSource();
        using var cancellationSocket = new ScriptedSocket(
            new Frame(Encoding.UTF8.GetBytes(HaltJson), Release: cancellationRelease.Task));
        var cancellationEvents = new List<GameControllerStateReadDiagnostic>();
        var cancellationRead = CreateClient(cancellationSocket, onReadDiagnostic: cancellationEvents.Add)
            .ReadContinuationStateWithTimingAsync(cancellation.Token);
        try
        {
            await cancellationSocket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancellationRead);
            var cancellationDiagnostic = Assert.Single(cancellationEvents);
            Assert.Equal(GameControllerStateReadDiagnosticKind.ExternalCancellation, cancellationDiagnostic.Kind);
            AssertClosedWithoutWrites(cancellationSocket);
        }
        finally
        {
            cancellationRelease.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await cancellationRead.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(cancellationRead.IsCompleted);
        }
    }

    /// <summary>読み取り開始前の取り消しも外部取り消しとして、その時点の診断を残すことを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreCanceledReadEntryReportsExternalCancellationBoundary(bool continuation)
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var connectCalls = 0;
        var diagnostics = new List<GameControllerStateReadDiagnostic>();
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, _) =>
            {
                connectCalls++;
                throw new InvalidOperationException("A canceled read must not connect.");
            }, onReadDiagnostic: diagnostics.Add);

        var error = await Record.ExceptionAsync(async () =>
        {
            if (continuation)
                _ = await client.ReadContinuationStateWithTimingAsync(cancellation.Token);
            else
                _ = await client.ReadMatchStateWithTimingAsync(cancellation.Token);
        });

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(0, connectCalls);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(GameControllerStateReadDiagnosticKind.ExternalCancellation, diagnostic.Kind);
        Assert.True(GameControllerStateClient.TryGetReadDiagnostic(error!, out var attached));
        Assert.Equal(diagnostic, attached);
    }

    /// <summary>構文が正しくても必要な試合状態の構造が不正なら、読み取り境界で不正データとして報告することを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructurallyInvalidJsonReportsMalformedPayloadAtReadBoundary(bool continuation)
    {
        using var socket = new ScriptedSocket(TimeSpan.FromMilliseconds(75), Text("[]"));
        var diagnostics = new List<GameControllerStateReadDiagnostic>();
        var client = CreateClient(socket, onReadDiagnostic: diagnostics.Add);

        if (continuation)
        {
            var result = await client.ReadContinuationStateWithTimingAsync(CancellationToken.None);
            Assert.Null(result.State);
            Assert.Null(result.AcquiredAtUtc);
            Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson, result.DiagnosticKind);
            Assert.NotNull(result.FailureObservedAtUtc);
        }
        else
        {
            var result = await client.ReadMatchStateWithTimingAsync(CancellationToken.None);
            Assert.Null(result.Snapshot);
            Assert.Null(result.AcquiredAtUtc);
            Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson, result.DiagnosticKind);
            Assert.NotNull(result.FailureObservedAtUtc);
        }

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson, diagnostic.Kind);
        Assert.NotNull(socket.CloseCompletedAtUtc);
        Assert.True(diagnostic.ObservedAtUtc < socket.CloseCompletedAtUtc);
    }

    /// <summary>32 KiB の注記を含む試合履歴を分割受信しても、既定の制限内で試合状態と続行状態のどちらからも HALT 指令を読み取り、何も送信せず接続を閉じることを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultBudgetReadsFragmentedMatchHistoryLargerThanFourKiB(bool continuation)
    {
        var json = HaltJson[..^2] + ",\"gameEvents\":[{\"note\":\"" + new string('x', 32 * 1024) + "\"}]}}";
        var payload = Encoding.UTF8.GetBytes(json);
        var parts = payload.Chunk(1024).ToArray();
        var frames = parts.Select((part, index) => new Frame(part, End: index == parts.Length - 1))
            .Append(Text("""{"gcState":{"continueActions":[]}}""")).ToArray();
        using var socket = new ScriptedSocket(frames);
        var client = CreateClient(socket);
        if (continuation)
        {
            var state = await client.ReadContinuationStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(state);
            Assert.Equal("Halt", state.Command);
        }
        else
        {
            var state = await client.ReadMatchStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(state);
            Assert.Equal(GameControllerCommandKind.Halt, state.Command);
        }
        AssertClosedWithoutWrites(socket);
    }

    private static GameControllerStateClient CreateClient(
        ScriptedSocket socket,
        GameControllerStateReadOptions? options = null,
        TimeProvider? clock = null,
        Action<GameControllerStateReadDiagnostic>? onReadDiagnostic = null) =>
        new(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult<WebSocket>(socket);
            }, options, clock, onReadDiagnostic);

    private static Task StartTimedRead(
        GameControllerStateClient client, bool continuation, CancellationToken cancellationToken) =>
        continuation
            ? client.ReadContinuationStateWithTimingAsync(cancellationToken)
            : client.ReadMatchStateWithTimingAsync(cancellationToken);

    private static Frame Text(string json) => new Frame(Encoding.UTF8.GetBytes(json));

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void AssertClosedWithoutWrites(ScriptedSocket socket)
    {
        Assert.Equal(0, socket.SendCalls);
        Assert.Equal(1, socket.DisposeCalls);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    internal sealed record Frame(
        ReadOnlyMemory<byte> Payload,
        WebSocketMessageType Type = WebSocketMessageType.Text,
        bool End = true,
        Task? Release = null,
        Exception? Failure = null,
        bool IgnoreCancellationUntilRelease = false);

    internal sealed class ScriptedSocket(params Frame[] frames) : WebSocket
    {
        private readonly TimeSpan closeDelay = TimeSpan.Zero;
        private readonly Queue<Frame> frames = new(frames);
        private WebSocketState state = WebSocketState.Open;
        private bool disposed;
        public int ReceiveCalls { get; private set; }
        public int SendCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public DateTimeOffset? CloseCompletedAtUtc { get; private set; }
        public TaskCompletionSource ReceiveEntered { get; } = NewSignal();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => null;

        public ScriptedSocket(TimeSpan closeDelay, params Frame[] frames) : this(frames) => this.closeDelay = closeDelay;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (frames.Count == 0)
                throw new InvalidOperationException("境界fixtureのframeを最後まで読み終えた。");
            var frame = frames.Dequeue();
            ReceiveCalls++;
            ReceiveEntered.TrySetResult();
            if (frame.Release is not null)
            {
                if (frame.IgnoreCancellationUntilRelease)
                    await frame.Release;
                else
                    await frame.Release.WaitAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.Failure is not null)
                throw frame.Failure;
            if (frame.Payload.Length > buffer.Count)
                throw new InvalidOperationException("境界fixtureのframeを収める領域が不足した。");
            frame.Payload.Span.CopyTo(buffer.AsSpan());
            return new(frame.Payload.Length, frame.Type, frame.End);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SendCalls++;
            return Task.CompletedTask;
        }

        public override void Abort() => state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken)
        {
            if (closeDelay > TimeSpan.Zero)
                await Task.Delay(closeDelay, cancellationToken);
            await CloseAsync(closeStatus, statusDescription, cancellationToken);
            CloseCompletedAtUtc = DateTimeOffset.UtcNow;
        }
        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            state = WebSocketState.Closed;
            DisposeCalls++;
        }
    }

    /// <summary>読取期限用の単発timerを実時間に依存せず進める。</summary>
    private sealed class ManualReadClock(Action? onGetUtcNow = null) : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ReadTimer> timers = [];
        private long timestamp;
        private int utcNowCalls;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (gate) return timestamp; }
        public int UtcNowCalls => Volatile.Read(ref utcNowCalls);
        public DateTimeOffset GetUtcNowValue =>
            new DateTimeOffset(2026, 10, 22, 0, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(GetTimestamp());
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref utcNowCalls);
            var value = GetUtcNowValue;
            onGetUtcNow?.Invoke();
            return value;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ReadTimer(this, callback, state);
            lock (gate) timers.Add(timer);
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
                        callbacks.Add(callback);
            }
            foreach (var callback in callbacks) callback();
        }

        private sealed class ReadTimer(ManualReadClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long due = long.MaxValue;
            private bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                    throw new NotSupportedException("読取期限fixtureは単発timerだけを使用する。");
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
}
