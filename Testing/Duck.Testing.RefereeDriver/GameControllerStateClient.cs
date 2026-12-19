using System.Net.WebSockets;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Duck.Testing.RefereeDriver;

public enum GameControllerStateReadDiagnosticKind
{
    InternalDeadlineExceeded,
    MalformedJson,
    ExternalCancellation,
}

internal sealed record GameControllerStateReadDiagnostic(GameControllerStateReadDiagnosticKind Kind,
    DateTimeOffset ObservedAtUtc);

internal sealed record GameControllerMatchStateReadResult(
    GameControllerMatchSnapshot? Snapshot, DateTimeOffset? AcquiredAtUtc,
    GameControllerStateReadDiagnosticKind? DiagnosticKind = null,
    DateTimeOffset? FailureObservedAtUtc = null);

/// <summary>注入された内部接続先から試合状態だけを読む観測専用clientの境界。</summary>
internal sealed class GameControllerStateClient
{
    private const string ReadDiagnosticExceptionDataKey = "Duck.GameControllerStateReadDiagnostic";
    private static readonly Regex GoDurationPart = new(
        @"(?<value>\d+(?:\.\d+)?)(?<unit>ns|us|µs|ms|s|m|h)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly Uri endpoint;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> connect;
    private readonly GameControllerStateReadOptions options;
    private readonly TimeProvider clock;
    private readonly Action<GameControllerStateReadDiagnostic>? onReadDiagnostic;

    internal GameControllerStateClient(
        Uri endpoint,
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        GameControllerStateReadOptions? options = null,
        TimeProvider? timeProvider = null,
        Action<GameControllerStateReadDiagnostic>? onReadDiagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(connect);
        this.endpoint = endpoint;
        this.connect = connect;
        this.options = options ?? new();
        clock = timeProvider ?? TimeProvider.System;
        this.onReadDiagnostic = onReadDiagnostic;
    }

    /// <summary>接続と受信に同じ有限期限を適用し、初期Outputの後に対応済みの公開状態を観測する。呼出取消は伝播する。</summary>
    internal async Task<GameControllerMatchSnapshot?> ReadMatchStateAsync(CancellationToken cancellationToken)
        => (await ReadMatchStateWithTimingAsync(cancellationToken).ConfigureAwait(false)).Snapshot;

    /// <summary>公開状態の取得確定時刻を記録し、WebSocket close 待ちの前に呼出元へ引き渡す。</summary>
    internal async Task<GameControllerMatchStateReadResult> ReadMatchStateWithTimingAsync(CancellationToken cancellationToken)
    {
        ThrowIfAlreadyCancelled(cancellationToken);
        if (options.MaximumMessageBytes <= 0 || options.Timeout <= TimeSpan.Zero ||
            options.Timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            return new(null, null);
        var started = clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(options.Timeout, clock);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var operationToken = operation.Token;
        WebSocket? socket = null;
        try
        {
            socket = await connect(endpoint, operationToken).ConfigureAwait(false);
            using var message = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                operationToken.ThrowIfCancellationRequested();
                if (ReadWindowExpired(started))
                    return InternalDeadlineReadResult();
                var received = await socket.ReceiveAsync(buffer.AsMemory(), operationToken).ConfigureAwait(false);
                operationToken.ThrowIfCancellationRequested();
                if (ReadWindowExpired(started)) return InternalDeadlineReadResult();
                if (received.MessageType != WebSocketMessageType.Text)
                    return new(null, null);
                if (message.Length + received.Count > options.MaximumMessageBytes)
                    return new(null, null);
                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage)
                    continue;

                using var output = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                if (output.RootElement.ValueKind != JsonValueKind.Object)
                    return MatchFailure(GameControllerStateReadDiagnosticKind.MalformedJson);
                if (!output.RootElement.TryGetProperty("matchState", out var matchState) ||
                    matchState.ValueKind == JsonValueKind.Null)
                {
                    message.SetLength(0);
                    continue;
                }
                if (matchState.ValueKind != JsonValueKind.Object)
                    return MatchFailure(GameControllerStateReadDiagnosticKind.MalformedJson);

                var normalized = GameControllerStateMapping.Normalize(matchState);
                operationToken.ThrowIfCancellationRequested();
                if (ReadWindowExpired(started)) return InternalDeadlineReadResult();
                return new(normalized, normalized is null ? null : clock.GetUtcNow());
            }
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
        {
            var observedAtUtc = clock.GetUtcNow();
            var callerCancellationWon = cancellationToken.IsCancellationRequested;
            var kind = callerCancellationWon
                ? GameControllerStateReadDiagnosticKind.ExternalCancellation
                : GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded;
            var diagnostic = ReportReadDiagnostic(kind, observedAtUtc);
            if (callerCancellationWon)
            {
                try { cancellationToken.ThrowIfCancellationRequested(); }
                catch (OperationCanceledException callerCancellation)
                {
                    callerCancellation.Data[ReadDiagnosticExceptionDataKey] = diagnostic;
                    throw;
                }
            }
            return new(null, null, diagnostic.Kind, diagnostic.ObservedAtUtc);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            exception.Data[ReadDiagnosticExceptionDataKey] = ReportReadDiagnostic(
                GameControllerStateReadDiagnosticKind.ExternalCancellation);
            throw;
        }
        catch (JsonException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                var diagnostic = ReportReadDiagnostic(GameControllerStateReadDiagnosticKind.ExternalCancellation);
                try { cancellationToken.ThrowIfCancellationRequested(); }
                catch (OperationCanceledException callerCancellation)
                {
                    callerCancellation.Data[ReadDiagnosticExceptionDataKey] = diagnostic;
                    throw;
                }
            }
            return MatchFailure(GameControllerStateReadDiagnosticKind.MalformedJson);
        }
        catch (WebSocketException) when (cancellationToken.IsCancellationRequested)
        {
            var diagnostic = ReportReadDiagnostic(GameControllerStateReadDiagnosticKind.ExternalCancellation);
            try { cancellationToken.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException callerCancellation)
            {
                callerCancellation.Data[ReadDiagnosticExceptionDataKey] = diagnostic;
                throw;
            }
            return new(null, null);
        }
        catch (WebSocketException) when (deadline.IsCancellationRequested)
        {
            return InternalDeadlineReadResult();
        }
        catch (WebSocketException)
        {
            return new(null, null);
        }
        finally
        {
            if (socket is not null)
            {
                await GameControllerWebSocketTransportOperations.CloseOutputGracefullyAsync(socket).ConfigureAwait(false);
                socket.Dispose();
            }
        }
    }

    private GameControllerStateReadDiagnostic ReportReadDiagnostic(GameControllerStateReadDiagnosticKind kind)
        => ReportReadDiagnostic(kind, clock.GetUtcNow());

    private GameControllerStateReadDiagnostic ReportReadDiagnostic(
        GameControllerStateReadDiagnosticKind kind, DateTimeOffset observedAtUtc)
    {
        var diagnostic = new GameControllerStateReadDiagnostic(kind, observedAtUtc);
        try { onReadDiagnostic?.Invoke(diagnostic); }
        catch { /* Diagnostic observation must not change the API read result. */ }
        return diagnostic;
    }

    internal static bool TryGetReadDiagnostic(Exception exception, out GameControllerStateReadDiagnostic? diagnostic)
    {
        diagnostic = exception.Data[ReadDiagnosticExceptionDataKey] as GameControllerStateReadDiagnostic;
        return diagnostic is not null;
    }

    private GameControllerMatchStateReadResult InternalDeadlineReadResult()
    {
        var diagnostic = ReportReadDiagnostic(GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded);
        return new(null, null, diagnostic.Kind, diagnostic.ObservedAtUtc);
    }

    private GameControllerMatchStateReadResult MatchFailure(GameControllerStateReadDiagnosticKind kind)
    {
        var diagnostic = ReportReadDiagnostic(kind);
        return new(null, null, diagnostic.Kind, diagnostic.ObservedAtUtc);
    }

    private void ThrowIfAlreadyCancelled(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
            return;
        var diagnostic = ReportReadDiagnostic(GameControllerStateReadDiagnosticKind.ExternalCancellation);
        try { cancellationToken.ThrowIfCancellationRequested(); }
        catch (OperationCanceledException exception)
        {
            exception.Data[ReadDiagnosticExceptionDataKey] = diagnostic;
            throw;
        }
    }

    /// <summary>読取開始からの単調経過で期限到達と時計逆行を拒否し、遅い正常応答も成功にしない。</summary>
    /// <summary>Reads current match state and the controller's explicitly offered continue actions.</summary>
    internal async Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
        => (await ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false)).State;

    internal async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(CancellationToken cancellationToken)
    {
        ThrowIfAlreadyCancelled(cancellationToken);
        if (options.MaximumMessageBytes <= 0 || options.Timeout <= TimeSpan.Zero ||
            options.Timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            return new(null, null);

        var started = clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(options.Timeout, clock);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        WebSocket? socket = null;
        try
        {
            socket = await connect(endpoint, operation.Token).ConfigureAwait(false);
            GameControllerMatchSnapshot? match = null;
            IReadOnlyList<GameControllerContinueActionStatus>? actions = null;
            var buffer = new byte[4096];
            while (true)
            {
                operation.Token.ThrowIfCancellationRequested();
                if (ReadWindowExpired(started))
                    return ContinuationFailure(GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded);
                using var message = new MemoryStream();
                while (true)
                {
                    var received = await socket.ReceiveAsync(buffer.AsMemory(), operation.Token).ConfigureAwait(false);
                    operation.Token.ThrowIfCancellationRequested();
                    var readWindowExpired = ReadWindowExpired(started);
                    if (readWindowExpired || received.MessageType != WebSocketMessageType.Text ||
                        message.Length + received.Count > options.MaximumMessageBytes)
                        return readWindowExpired
                            ? ContinuationFailure(GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded)
                            : new(null, null);
                    message.Write(buffer, 0, received.Count);
                    if (received.EndOfMessage)
                        break;
                }

                using var output = JsonDocument.Parse(message.GetBuffer().AsMemory(0, checked((int)message.Length)));
                if (output.RootElement.ValueKind != JsonValueKind.Object)
                    return ContinuationFailure(GameControllerStateReadDiagnosticKind.MalformedJson);
                if (output.RootElement.TryGetProperty("matchState", out var matchState) &&
                    matchState.ValueKind == JsonValueKind.Object)
                    match = GameControllerStateMapping.Normalize(matchState);
                if (output.RootElement.TryGetProperty("gcState", out var gcState) &&
                    gcState.ValueKind == JsonValueKind.Object)
                    actions = ReadContinueActions(gcState);

                if (match is not null && actions is not null)
                {
                    operation.Token.ThrowIfCancellationRequested();
                    if (ReadWindowExpired(started))
                        return ContinuationFailure(GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded);
                    var acquiredAtUtc = clock.GetUtcNow();
                    return new(new GameControllerContinuationState(match.Command.ToString(), match.Phase.ToString(), match.Stage,
                        match.StageTimeLeft, actions, match.NextCommand, match.NextCommandForTeam,
                        match.BlueScore, match.YellowScore, match.PlacementX, match.PlacementY), acquiredAtUtc);
                }
            }
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
        {
            var observedAtUtc = clock.GetUtcNow();
            var callerCancellationWon = cancellationToken.IsCancellationRequested;
            var kind = callerCancellationWon
                ? GameControllerStateReadDiagnosticKind.ExternalCancellation
                : GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded;
            var diagnostic = ReportReadDiagnostic(kind, observedAtUtc);
            if (callerCancellationWon)
            {
                try { cancellationToken.ThrowIfCancellationRequested(); }
                catch (OperationCanceledException callerCancellation)
                {
                    callerCancellation.Data[ReadDiagnosticExceptionDataKey] = diagnostic;
                    throw;
                }
            }
            return new(null, null, diagnostic.Kind, diagnostic.ObservedAtUtc);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            exception.Data[ReadDiagnosticExceptionDataKey] = ReportReadDiagnostic(
                GameControllerStateReadDiagnosticKind.ExternalCancellation);
            throw;
        }
        catch (JsonException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                var diagnostic = ReportReadDiagnostic(GameControllerStateReadDiagnosticKind.ExternalCancellation);
                try { cancellationToken.ThrowIfCancellationRequested(); }
                catch (OperationCanceledException callerCancellation)
                {
                    callerCancellation.Data[ReadDiagnosticExceptionDataKey] = diagnostic;
                    throw;
                }
            }
            return ContinuationFailure(GameControllerStateReadDiagnosticKind.MalformedJson);
        }
        catch (WebSocketException) when (cancellationToken.IsCancellationRequested)
        {
            var diagnostic = ReportReadDiagnostic(GameControllerStateReadDiagnosticKind.ExternalCancellation);
            try { cancellationToken.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException callerCancellation)
            {
                callerCancellation.Data[ReadDiagnosticExceptionDataKey] = diagnostic;
                throw;
            }
            return new(null, null);
        }
        catch (WebSocketException) when (deadline.IsCancellationRequested)
        {
            return ContinuationFailure(GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded);
        }
        catch (WebSocketException)
        {
            return new(null, null);
        }
        finally
        {
            if (socket is not null)
            {
                await GameControllerWebSocketTransportOperations.CloseOutputGracefullyAsync(socket).ConfigureAwait(false);
                socket.Dispose();
            }
        }
    }

    private GameControllerContinuationStateReadResult ContinuationFailure(
        GameControllerStateReadDiagnosticKind kind)
    {
        var diagnostic = ReportReadDiagnostic(kind);
        return new(null, null, diagnostic.Kind, diagnostic.ObservedAtUtc);
    }

    private static IReadOnlyList<GameControllerContinueActionStatus>? ReadContinueActions(JsonElement gcState)
    {
        if (!gcState.TryGetProperty("continueActions", out var actions) ||
            actions.ValueKind != JsonValueKind.Array)
            return null;

        var result = new List<GameControllerContinueActionStatus>();
        foreach (var action in actions.EnumerateArray())
        {
            if (action.ValueKind != JsonValueKind.Object)
                return null;
            var type = ReadString(action, "type");
            var forTeam = ReadString(action, "forTeam");
            var state = ReadString(action, "state");
            if (type is null || forTeam is null || state is null)
                return null;
            var issueTexts = new List<string>();
            if (!action.TryGetProperty("continuationIssues", out var issues) || issues.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var issue in issues.EnumerateArray())
                issueTexts.Add(issue.ValueKind == JsonValueKind.String ? issue.GetString() ?? string.Empty : issue.GetRawText());
            result.Add(new(type, forTeam, state, issueTexts.Count != 0, issueTexts));
        }
        return result;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private bool ReadWindowExpired(long started)
    {
        var elapsed = clock.GetElapsedTime(started, clock.GetTimestamp());
        return elapsed < TimeSpan.Zero || elapsed >= options.Timeout;
    }
}

/// <summary>APIの数値列挙やUDPの整数値を直接使わない、明示的な指令区分。</summary>
public enum GameControllerCommandKind
{
    Unknown,
    Halt,
    Stop,
    Kickoff,
    NormalStart,
    ForceStart,
    BallPlacement,
    Direct,
    Penalty,
}

/// <summary>公開matchStateから正規化する試合状態。未確認は成功状態にしない。</summary>
public enum GameControllerMatchPhase
{
    Unknown,
    Halt,
    Stop,
    Kickoff,
    Running,
    BallPlacement,
    FreeKick,
    Penalty,
}

/// <summary>API公開状態の正規化結果。UDP件数・受信時刻・所有証明は含めない。</summary>
public sealed record GameControllerMatchSnapshot(
    GameControllerCommandKind Command,
    GameControllerMatchPhase Phase,
    string? Stage = null,
    TimeSpan? StageTimeLeft = null,
    string? NextCommand = null,
    string? NextCommandForTeam = null,
    uint? BlueScore = null,
    uint? YellowScore = null,
    float? PlacementX = null,
    float? PlacementY = null,
    string? CommandForTeam = null,
    string? PhaseForTeam = null,
    bool? BlueTeamOnPositiveHalf = null);

/// <summary>一回の状態読取に明示注入する有限窓と、完成message全体のbyte上限。</summary>
internal sealed record GameControllerStateReadOptions
{
    // GC outputs include cumulative event history; bound the whole logical message, not each fragment.
    internal int MaximumMessageBytes { get; init; } = 1024 * 1024;
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);
}
