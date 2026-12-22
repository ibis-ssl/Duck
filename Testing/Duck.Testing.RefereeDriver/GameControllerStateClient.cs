using System.Net.WebSockets;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Duck.Testing.RefereeDriver;

/// <summary>Game Controller の状態を取得できなかった理由を表します。</summary>
public enum GameControllerStateReadDiagnosticKind
{
    /// <summary>接続と読み取りを合わせた内部期限を超えました。</summary>
    InternalDeadlineExceeded,
    /// <summary>応答の JSON を状態として解釈できませんでした。</summary>
    MalformedJson,
    /// <summary>呼び出し元が処理を取り消しました。</summary>
    ExternalCancellation,
}

/// <summary>状態取得に失敗した理由と判定時刻です。</summary>
/// <param name="Kind">取得できなかった理由。</param>
/// <param name="ObservedAtUtc">失敗を検出した UTC 時刻。</param>
internal sealed record GameControllerStateReadDiagnostic(GameControllerStateReadDiagnosticKind Kind,
    DateTimeOffset ObservedAtUtc);

/// <summary>試合状態を取得した時刻、または取得できなかった理由を保持します。</summary>
/// <param name="Snapshot">取得した試合状態。取得できなければ null。</param>
/// <param name="AcquiredAtUtc">状態を取得した UTC 時刻。失敗時は null。</param>
/// <param name="DiagnosticKind">診断できた失敗の理由。</param>
/// <param name="FailureObservedAtUtc">失敗を検出した UTC 時刻。</param>
internal sealed record GameControllerMatchStateReadResult(
    GameControllerMatchSnapshot? Snapshot, DateTimeOffset? AcquiredAtUtc,
    GameControllerStateReadDiagnosticKind? DiagnosticKind = null,
    DateTimeOffset? FailureObservedAtUtc = null)
{
    /// <summary>試合状態を解釈した時点の単調時計の値です。</summary>
    internal long? ParsedAtTimestamp { get; init; }
}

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

    /// <summary>試合状態を観測する読み取り専用のクライアントを作成します。</summary>
    /// <param name="endpoint">Game Controller の WebSocket 接続先。</param>
    /// <param name="connect">接続を開始する処理。</param>
    /// <param name="options">読み取り期限と受信サイズの設定。省略時は既定値。</param>
    /// <param name="timeProvider">観測時刻に使う時計。省略時はシステムの時計。</param>
    /// <param name="onReadDiagnostic">状態を取得できなかった理由と時刻を受け取る処理。</param>
    /// <exception cref="ArgumentNullException">接続先または接続処理が null のとき。</exception>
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
    internal async Task<GameControllerMatchSnapshot?> ReadMatchStateAsync(CancellationToken cancellationToken) =>
        (await ReadTimedMatchStateAsync(cancellationToken).ConfigureAwait(false))?.Snapshot;

    /// <summary>取得できた試合状態を UTC と単調時計の時刻付きで返します。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>状態と時刻を取得できた場合はその値、取得できなければ null。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    internal async Task<GameControllerMatchStateRead?> ReadTimedMatchStateAsync(CancellationToken cancellationToken)
    {
        var read = await ReadMatchStateWithTimingAsync(cancellationToken).ConfigureAwait(false);
        return read.Snapshot is { } snapshot && read.ParsedAtTimestamp is { } timestamp && read.AcquiredAtUtc is { } utc
            ? new(snapshot, timestamp, utc) : null;
    }

    /// <summary>一つの接続から試合状態を取得し、接続の終了を待つ前に取得時刻を確定します。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>値がある場合は取得時刻、失敗した場合は取得できなかった理由と時刻を含む結果。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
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
                var parsedAt = clock.GetTimestamp();
                if (ReadWindowExpired(started, parsedAt)) return InternalDeadlineReadResult();
                return normalized is null ? new(null, null) : new(normalized, clock.GetUtcNow()) { ParsedAtTimestamp = parsedAt };
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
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

    /// <summary>読み取りの例外に保存された発生時刻と診断理由を取り出します。</summary>
    /// <param name="exception">読み取りで発生した例外。</param>
    /// <param name="diagnostic">診断が見つかればその値、なければ null。</param>
    /// <returns>診断が見つかった場合は true。</returns>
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

    /// <summary>一つの接続から試合状態と提示された継続操作を読み取ります。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <param name="reportStatus">読み取りの進行や失敗を通知する処理。</param>
    /// <param name="capture">理由と時刻を持つ失敗診断を受け取る処理。</param>
    /// <returns>有効な試合状態と継続操作。読み取れなければ null。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    internal async Task<GameControllerLifecycleApiState?> ReadLifecycleStateAsync(
        CancellationToken cancellationToken, Action<string>? reportStatus = null,
        Action<GameControllerStateReadDiagnostic>? capture = null)
    {
        ThrowIfAlreadyCancelled(cancellationToken);
        if (options.MaximumMessageBytes <= 0 || options.Timeout <= TimeSpan.Zero ||
            options.Timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            return null;

        var started = clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(options.Timeout, clock);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        WebSocket? socket = null;
        try
        {
            socket = await connect(endpoint, operation.Token).ConfigureAwait(false);
            GameControllerMatchSnapshot? match = null;
            IReadOnlyList<GameControllerContinueActionStatus>? actions = null;
            string? manualHint = null;
            long? matchStateParsedAt = null;
            long? continuationParsedAt = null;
            var buffer = new byte[4096];
            while (true)
            {
                operation.Token.ThrowIfCancellationRequested();
                if (ReadWindowExpired(started))
                    return Unavailable("timeout");
                using var message = new MemoryStream();
                while (true)
                {
                    var received = await socket.ReceiveAsync(buffer.AsMemory(), operation.Token).ConfigureAwait(false);
                    operation.Token.ThrowIfCancellationRequested();
                    if (ReadWindowExpired(started))
                        return Unavailable("timeout");
                    if (received.MessageType != WebSocketMessageType.Text ||
                        message.Length + received.Count > options.MaximumMessageBytes)
                        return Unavailable("invalid_output");
                    message.Write(buffer, 0, received.Count);
                    if (received.EndOfMessage)
                        break;
                }

                using var output = JsonDocument.Parse(message.GetBuffer().AsMemory(0, checked((int)message.Length)));
                if (output.RootElement.ValueKind != JsonValueKind.Object)
                    return Unavailable("invalid_output", GameControllerStateReadDiagnosticKind.MalformedJson);
                long? parsedFrameAt = null;
                if (output.RootElement.TryGetProperty("matchState", out var matchState) &&
                    matchState.ValueKind == JsonValueKind.Object)
                {
                    match = GameControllerStateMapping.Normalize(matchState);
                    parsedFrameAt = clock.GetTimestamp();
                    matchStateParsedAt = parsedFrameAt;
                }
                if (output.RootElement.TryGetProperty("gcState", out var gcState) &&
                    gcState.ValueKind == JsonValueKind.Object)
                {
                    actions = ReadContinueActions(gcState);
                    manualHint = gcState.TryGetProperty("continueHints", out var hints) &&
                        hints.ValueKind == JsonValueKind.Array && hints.GetArrayLength() == 1 &&
                        hints[0].ValueKind == JsonValueKind.Object ? ReadString(hints[0], "message") : null;
                    parsedFrameAt ??= clock.GetTimestamp();
                    continuationParsedAt = parsedFrameAt;
                }

                if (match is not null && actions is not null)
                {
                    operation.Token.ThrowIfCancellationRequested();
                    if (ReadWindowExpired(started))
                        return Unavailable("timeout");
                    reportStatus?.Invoke("received");
                    var continuation = new GameControllerContinuationState(
                        match.Command.ToString(), match.Phase.ToString(), match.Stage,
                        match.StageTimeLeft, actions, match.NextCommand, match.NextCommandForTeam,
                        match.BlueScore, match.YellowScore, match.PlacementX, match.PlacementY)
                    {
                        ManualPlacementHint = manualHint,
                    };
                    return new(match, continuation)
                    {
                        ParsedAtTimestamp = clock.GetTimestamp(),
                        ParsedAtUtc = clock.GetUtcNow(),
                        MatchStateParsedAtTimestamp = matchStateParsedAt!.Value,
                        ContinuationParsedAtTimestamp = continuationParsedAt!.Value,
                        HasFrameTimestamps = true,
                    };
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            var observedAtUtc = clock.GetUtcNow();
            if (cancellationToken.IsCancellationRequested)
            {
                var diagnostic = ReportReadDiagnostic(GameControllerStateReadDiagnosticKind.ExternalCancellation, observedAtUtc);
                try { cancellationToken.ThrowIfCancellationRequested(); }
                catch (OperationCanceledException callerCancellation)
                {
                    callerCancellation.Data[ReadDiagnosticExceptionDataKey] = diagnostic;
                    throw;
                }
            }
            return Unavailable("timeout", observedAtUtc: observedAtUtc);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            exception.Data[ReadDiagnosticExceptionDataKey] = ReportReadDiagnostic(GameControllerStateReadDiagnosticKind.ExternalCancellation);
            throw;
        }
        catch (JsonException)
        {
            ThrowIfAlreadyCancelled(cancellationToken);
            return Unavailable("invalid_output", GameControllerStateReadDiagnosticKind.MalformedJson);
        }
        catch (WebSocketException)
        {
            ThrowIfAlreadyCancelled(cancellationToken);
            return Unavailable("connection_failed");
        }
        finally
        {
            if (socket is not null)
            {
                await GameControllerWebSocketTransportOperations.CloseOutputGracefullyAsync(socket).ConfigureAwait(false);
                socket.Dispose();
            }
        }

        GameControllerLifecycleApiState? Unavailable(string status, GameControllerStateReadDiagnosticKind? kind = null, DateTimeOffset? observedAtUtc = null)
        {
            if (status == "timeout") kind = GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded;
            if (kind is { } diagnosticKind && (capture is not null || onReadDiagnostic is not null))
            {
                var failure = ReportReadDiagnostic(diagnosticKind, observedAtUtc ?? clock.GetUtcNow());
                capture?.Invoke(failure);
            }
            reportStatus?.Invoke(status);
            return null;
        }
    }

    /// <summary>Reads current match state and the controller's explicitly offered continue actions.</summary>
    internal async Task<GameControllerContinuationState?> ReadContinuationStateAsync(
        CancellationToken cancellationToken, Action<string>? reportStatus = null) =>
        (await ReadLifecycleStateAsync(cancellationToken, reportStatus).ConfigureAwait(false))?.Continuation;

    /// <summary>継続操作を含む試合状態の取得時刻を、接続を閉じる前に確定します。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>値がある場合は取得時刻、失敗した場合は取得できなかった理由と時刻を含む結果。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    internal async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(CancellationToken cancellationToken)
    {
        GameControllerStateReadDiagnostic? failure = null;
        var result = await ReadLifecycleStateAsync(cancellationToken, capture: item => failure = item).ConfigureAwait(false);
        return new(result?.Continuation, result?.ParsedAtUtc, failure?.Kind, failure?.ObservedAtUtc);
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

    internal (long Timestamp, DateTimeOffset Utc) GetObservationTime() =>
        (clock.GetTimestamp(), clock.GetUtcNow());

    internal TimeProvider TimeProvider => clock;

    private bool ReadWindowExpired(long started, long? checkedAt = null)
    {
        var elapsed = clock.GetElapsedTime(started, checkedAt ?? clock.GetTimestamp());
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

internal sealed record GameControllerMatchStateRead(
    GameControllerMatchSnapshot Snapshot, long ParsedAtTimestamp, DateTimeOffset ParsedAtUtc);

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
    bool? BlueTeamOnPositiveHalf = null,
    string? BlueTeamName = null,
    string? YellowTeamName = null);

internal sealed record GameControllerLifecycleApiState(
    GameControllerMatchSnapshot MatchState,
    GameControllerContinuationState? Continuation)
{
    internal long ParsedAtTimestamp { get; init; }
    internal DateTimeOffset ParsedAtUtc { get; init; }
    internal long MatchStateParsedAtTimestamp { get; init; }
    internal long ContinuationParsedAtTimestamp { get; init; }
    internal bool HasFrameTimestamps { get; init; }
}

/// <summary>一回の状態読取に明示注入する有限窓と、完成message全体のbyte上限。</summary>
internal sealed record GameControllerStateReadOptions
{
    // GC outputs include cumulative event history; bound the whole logical message, not each fragment.
    internal int MaximumMessageBytes { get; init; } = 1024 * 1024;
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);
}
