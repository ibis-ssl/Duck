using System.Net.WebSockets;
using System.Text;
using Duck.Testing.RefereeDriver;

namespace Tracker.Tests;

public sealed class GameControllerStateClientTests
{
    /// <summary>状態の取得時刻に WebSocket を閉じる待ち時間を含めないことを確認します。</summary>
    [Fact]
    public async Task ReadTimingIsCapturedBeforeWebSocketCloseCompletes()
    {
        var clock = new ReadDiagnosticClock();
        using var socket = new RecordingWebSocket(clock.AdvanceOnClose,
            """{"matchState":{"command":{"type":"HALT","forTeam":"UNKNOWN"},"gameState":{"type":"HALT"}}}""");
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, _) => Task.FromResult<WebSocket>(socket), timeProvider: clock);

        var result = await client.ReadMatchStateWithTimingAsync(CancellationToken.None);

        Assert.NotNull(result.Snapshot);
        Assert.NotNull(result.AcquiredAtUtc);
        Assert.NotNull(socket.CloseCompletedAtUtc);
        Assert.True(result.AcquiredAtUtc < socket.CloseCompletedAtUtc);
    }

    /// <summary>試合状態と継続操作を取得し終えた時刻を、接続を閉じる前に記録することを確認します。</summary>
    [Fact]
    public async Task ContinuationTimestampIsCapturedAfterMatchAndActionsBeforeCloseCompletes()
    {
        var clock = new ReadDiagnosticClock();
        using var socket = new RecordingWebSocket(clock.AdvanceOnClose,
            """{"matchState":{"command":{"type":"HALT","forTeam":"UNKNOWN"},"gameState":{"type":"HALT"}}}""",
            """{"gcState":{"continueActions":[]}}""");
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, _) => Task.FromResult<WebSocket>(socket), timeProvider: clock);

        var result = await client.ReadContinuationStateWithTimingAsync(CancellationToken.None);

        Assert.NotNull(result.State);
        Assert.NotNull(result.AcquiredAtUtc);
        Assert.NotNull(socket.CloseCompletedAtUtc);
        Assert.True(result.AcquiredAtUtc < socket.CloseCompletedAtUtc);
    }

    /// <summary>継続状態の読み取り失敗時刻を、遅延する接続終了より前の時刻で記録することを確認します。</summary>
    [Fact]
    public async Task ContinuationFailureDiagnosticIsCapturedBeforeDelayedClose()
    {
        var clock = new ReadDiagnosticClock();
        using var socket = new RecordingWebSocket(clock.AdvanceOnClose, "{");
        var diagnostics = new List<GameControllerStateReadDiagnostic>();
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, _) => Task.FromResult<WebSocket>(socket), timeProvider: clock, onReadDiagnostic: diagnostics.Add);

        var result = await client.ReadContinuationStateWithTimingAsync(CancellationToken.None);

        Assert.Null(result.State);
        Assert.Null(result.AcquiredAtUtc);
        var failure = Assert.Single(diagnostics);
        Assert.Equal(GameControllerStateReadDiagnosticKind.MalformedJson, failure.Kind);
        Assert.NotNull(socket.CloseCompletedAtUtc);
        Assert.True(failure.ObservedAtUtc < socket.CloseCompletedAtUtc);
    }

    /// <summary>解釈できない試合状態を取得済みとみなさず、取得時刻を付けないことを確認します。</summary>
    [Fact]
    public async Task UnknownMatchStateHasNoAcquisitionTimestamp()
    {
        var clock = new ReadDiagnosticClock();
        using var socket = new RecordingWebSocket(clock.AdvanceOnClose,
            """{"matchState":{"command":{"type":"UNKNOWN"},"gameState":{"type":"HALT"}}}""");
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, _) => Task.FromResult<WebSocket>(socket), timeProvider: clock);

        var result = await client.ReadMatchStateWithTimingAsync(CancellationToken.None);

        Assert.Null(result.Snapshot);
        Assert.Null(result.AcquiredAtUtc);
        Assert.NotNull(socket.CloseCompletedAtUtc);
    }

    /// <summary>初期の別Outputを成功にせず、内部URIでHALTのmatchStateまで読み、書込みは行わない。</summary>
    [Fact]
    public async Task ReadsMatchStateAfterInitialNonMatchOutputsWithoutWriting()
    {
        var endpoint = new Uri("ws://game-controller:8082/api/control");
        var socket = new RecordingWebSocket(
            """{"gcState":{}}""",
            """{"config":{}}""",
            """{"matchState":{"command":{"type":"HALT","forTeam":"UNKNOWN"},"gameState":{"type":"HALT"}}}""",
            """{"protocol":{"delta":false}}""");
        var connections = new List<Uri>();
        var client = new GameControllerStateClient(endpoint, (uri, token) =>
        {
            token.ThrowIfCancellationRequested();
            connections.Add(uri);
            return Task.FromResult<WebSocket>(socket);
        });

        try
        {
            var observed = await client.ReadMatchStateAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(observed);
            Assert.Equal(GameControllerCommandKind.Halt, observed.Command);
            Assert.Equal(GameControllerMatchPhase.Halt, observed.Phase);
            Assert.Equal(endpoint, Assert.Single(connections));
            Assert.Equal(3, socket.ReceiveCalls);
            Assert.Equal(new[] { "gcState", "config", "matchState" }, socket.ReceivedOutputNames);
            Assert.Equal(1, socket.RemainingMessages);
            Assert.Equal(0, socket.SendCalls);
            Assert.Equal(1, socket.DisposeCalls);
        }
        finally
        {
            socket.Dispose();
        }
    }

    internal sealed class ReadDiagnosticClock : TimeProvider
    {
        private DateTimeOffset utc = DateTimeOffset.UnixEpoch.AddHours(1);
        public override DateTimeOffset GetUtcNow() => utc;
        public DateTimeOffset AdvanceOnClose() => utc = utc.AddSeconds(1);
    }

    internal sealed class RecordingWebSocket : WebSocket
    {
        private readonly Queue<byte[]> messages;
        private readonly Func<DateTimeOffset>? advanceCloseTime;
        private WebSocketState state = WebSocketState.Open;
        private bool disposed;

        public RecordingWebSocket(params string[] messages) : this(null, messages) { }
        public RecordingWebSocket(Func<DateTimeOffset>? advanceCloseTime, params string[] messages)
        {
            this.advanceCloseTime = advanceCloseTime;
            this.messages = new(messages.Select(Encoding.UTF8.GetBytes));
        }

        public int ReceiveCalls { get; private set; }
        public int SendCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public DateTimeOffset? CloseCompletedAtUtc { get; private set; }
        public int RemainingMessages => messages.Count;
        public List<string> ReceivedOutputNames { get; } = [];
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => null;

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (messages.Count == 0)
                throw new InvalidOperationException("固定fixtureのOutputを最後まで読み終えた。");
            var payload = messages.Dequeue();
            if (payload.Length > buffer.Count)
                throw new InvalidOperationException("先行fixtureの正常Outputを収める領域が不足した。");
            payload.AsSpan().CopyTo(buffer.AsSpan());
            ReceiveCalls++;
            using var json = System.Text.Json.JsonDocument.Parse(payload);
            ReceivedOutputNames.Add(json.RootElement.EnumerateObject().First().Name);
            return Task.FromResult(new WebSocketReceiveResult(payload.Length, WebSocketMessageType.Text, true));
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SendCalls++;
            return Task.CompletedTask;
        }

        public override void Abort() => state = WebSocketState.Aborted;

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override async Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            await CloseAsync(closeStatus, statusDescription, cancellationToken);
            CloseCompletedAtUtc = advanceCloseTime?.Invoke() ?? DateTimeOffset.UtcNow;
        }

        public override void Dispose()
        {
            if (!disposed)
            {
                disposed = true;
                state = WebSocketState.Closed;
                DisposeCalls++;
            }
        }
    }
}
