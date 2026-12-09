using System.Net.WebSockets;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Duck.Testing.RefereeDriver;

/// <summary>注入された内部接続先から試合状態だけを読む観測専用clientの境界。</summary>
internal sealed class GameControllerStateClient
{
    internal static readonly TimeSpan SettledContinuationQuietWindow = TimeSpan.FromMilliseconds(50);
    private static readonly Regex GoDurationPart = new(
        @"(?<value>\d+(?:\.\d+)?)(?<unit>ns|us|µs|ms|s|m|h)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly Uri endpoint;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> connect;
    private readonly GameControllerStateReadOptions options;
    private readonly TimeProvider clock;

    internal GameControllerStateClient(
        Uri endpoint,
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        GameControllerStateReadOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(connect);
        this.endpoint = endpoint;
        this.connect = connect;
        this.options = options ?? new();
        clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>接続と受信に同じ有限期限を適用し、初期Outputの後に対応済みの公開状態を観測する。呼出取消は伝播する。</summary>
    internal async Task<GameControllerMatchSnapshot?> ReadMatchStateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options.MaximumMessageBytes <= 0 || options.Timeout <= TimeSpan.Zero ||
            options.Timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1) ||
            options.ContinuationQuietWindow < TimeSpan.Zero || options.ContinuationQuietWindow > options.Timeout)
            return null;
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
                    return null;
                var received = await socket.ReceiveAsync(buffer.AsMemory(), operationToken).ConfigureAwait(false);
                operationToken.ThrowIfCancellationRequested();
                if (ReadWindowExpired(started) || received.MessageType != WebSocketMessageType.Text)
                    return null;
                if (message.Length + received.Count > options.MaximumMessageBytes)
                    return null;
                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage)
                    continue;

                using var output = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                if (output.RootElement.ValueKind != JsonValueKind.Object)
                    return null;
                if (!output.RootElement.TryGetProperty("matchState", out var matchState) ||
                    matchState.ValueKind == JsonValueKind.Null)
                {
                    message.SetLength(0);
                    continue;
                }
                if (matchState.ValueKind != JsonValueKind.Object)
                    return null;

                var normalized = GameControllerStateMapping.Normalize(matchState);
                operationToken.ThrowIfCancellationRequested();
                return ReadWindowExpired(started) ? null : normalized;
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (WebSocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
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

    /// <summary>読取開始からの単調経過で期限到達と時計逆行を拒否し、遅い正常応答も成功にしない。</summary>
    /// <summary>Reads current match state and the controller's explicitly offered continue actions.</summary>
    internal async Task<GameControllerContinuationState?> ReadContinuationStateAsync(
        CancellationToken cancellationToken,
        Action<GameControllerContinuationState?>? observeIntermediateState = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
            string? selectedTrackerUuid = null;
            IReadOnlyDictionary<string, string>? trackerSources = null;
            var buffer = new byte[4096];
            while (true)
            {
                operation.Token.ThrowIfCancellationRequested();
                if (ReadWindowExpired(started))
                    return null;
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult received;
                if (match is not null && actions is not null && options.ContinuationQuietWindow > TimeSpan.Zero)
                {
                    using var settleDeadline = new CancellationTokenSource(options.ContinuationQuietWindow, clock);
                    using var receiveOperation = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, settleDeadline.Token);
                    try
                    {
                        received = await socket.ReceiveAsync(buffer.AsMemory(), receiveOperation.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (settleDeadline.IsCancellationRequested)
                    {
                        operation.Token.ThrowIfCancellationRequested();
                        if (!ReadWindowExpired(started) && match is not null && actions is not null)
                            return CreateContinuationState(match, actions, selectedTrackerUuid, trackerSources);
                        return null;
                    }
                }
                else
                {
                    received = await socket.ReceiveAsync(buffer.AsMemory(), operation.Token).ConfigureAwait(false);
                }
                operation.Token.ThrowIfCancellationRequested();
                if (ReadWindowExpired(started) || received.MessageType != WebSocketMessageType.Text ||
                    message.Length + received.Count > options.MaximumMessageBytes)
                    return null;
                message.Write(buffer, 0, received.Count);
                while (!received.EndOfMessage)
                {
                    received = await socket.ReceiveAsync(buffer.AsMemory(), operation.Token).ConfigureAwait(false);
                    operation.Token.ThrowIfCancellationRequested();
                    if (ReadWindowExpired(started) || received.MessageType != WebSocketMessageType.Text ||
                        message.Length + received.Count > options.MaximumMessageBytes)
                        return null;
                    message.Write(buffer, 0, received.Count);
                    if (received.EndOfMessage)
                        break;
                }

                using var output = JsonDocument.Parse(message.GetBuffer().AsMemory(0, checked((int)message.Length)));
                if (output.RootElement.ValueKind != JsonValueKind.Object)
                    return null;
                var invalidGcState = false;
                if (output.RootElement.TryGetProperty("matchState", out var matchState) &&
                    matchState.ValueKind == JsonValueKind.Object)
                    match = GameControllerStateMapping.Normalize(matchState);
                if (output.RootElement.TryGetProperty("gcState", out var gcState) &&
                    gcState.ValueKind != JsonValueKind.Null)
                {
                    if (gcState.ValueKind == JsonValueKind.Object)
                    {
                        actions = ReadContinueActions(gcState);
                        trackerSources = ReadTrackerSources(gcState);
                        invalidGcState = actions is null || trackerSources is null;
                    }
                    else
                    {
                        invalidGcState = true;
                    }
                }
                if (output.RootElement.TryGetProperty("config", out var config) &&
                    config.ValueKind == JsonValueKind.Object)
                    selectedTrackerUuid = ReadString(config, "activeTrackerSource");

                if (observeIntermediateState is not null)
                {
                    if (invalidGcState)
                        observeIntermediateState(null);
                    else if (match is not null && actions is not null)
                        observeIntermediateState(CreateContinuationState(match, actions, selectedTrackerUuid, trackerSources));
                }

                if (match is not null && actions is not null)
                {
                    operation.Token.ThrowIfCancellationRequested();
                    if (ReadWindowExpired(started))
                        return null;
                    if (options.ContinuationQuietWindow == TimeSpan.Zero)
                        return CreateContinuationState(match, actions, selectedTrackerUuid, trackerSources);
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (WebSocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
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

    /// <summary>Reads the API match state, blockers, and selected Tracker together on one bounded WebSocket read.</summary>
    internal Task<GameControllerContinuationState?> ReadSettledContinuationStateAsync(CancellationToken cancellationToken) =>
        new GameControllerStateClient(endpoint, connect,
            options with { ContinuationQuietWindow = SettledContinuationQuietWindow }, clock)
            .ReadContinuationStateAsync(cancellationToken);

    /// <summary>Reads the same finite settled window and vetoes any observed PK safety-state drift within it.</summary>
    internal async Task<GameControllerContinuationState?> ReadSettledPenaltyContinuationStateAsync(
        CancellationToken cancellationToken)
    {
        var history = new PenaltySafetyStateHistory();
        var state = await new GameControllerStateClient(endpoint, connect,
                options with { ContinuationQuietWindow = SettledContinuationQuietWindow }, clock)
            .ReadContinuationStateAsync(cancellationToken, history.Observe).ConfigureAwait(false);
        return history.IsStable ? state : null;
    }

    private sealed class PenaltySafetyStateHistory
    {
        private string? initialSignature;
        private bool sawInitialSignature;
        private bool changedOrUnknown;

        internal bool IsStable => sawInitialSignature && !changedOrUnknown;

        internal void Observe(GameControllerContinuationState? state)
        {
            var signature = state is null ? null : CreatePenaltySafetySignature(state);
            if (signature is null)
            {
                changedOrUnknown = true;
                return;
            }

            if (!sawInitialSignature)
            {
                initialSignature = signature;
                sawInitialSignature = true;
                return;
            }

            if (!StringComparer.Ordinal.Equals(initialSignature, signature))
                changedOrUnknown = true;
        }

        private static string? CreatePenaltySafetySignature(GameControllerContinuationState state)
        {
            if (state.Command != nameof(GameControllerCommandKind.Stop) ||
                state.Phase != nameof(GameControllerMatchPhase.Stop) ||
                state.Stage is not ("NORMAL_FIRST_HALF" or "NORMAL_SECOND_HALF") ||
                state.NextCommand != "PENALTY" || state.NextCommandForTeam is not ("BLUE" or "YELLOW") ||
                state.BlueScore is not { } blueScore || state.YellowScore is not { } yellowScore ||
                state.PlacementX is not { } x || state.PlacementY is not { } y ||
                !float.IsFinite(x) || !float.IsFinite(y) ||
                state.CommandForTeam is not (null or "UNKNOWN") ||
                state.PhaseForTeam is not (null or "UNKNOWN") ||
                string.IsNullOrWhiteSpace(state.SelectedTrackerUuid) ||
                string.IsNullOrWhiteSpace(state.SelectedTrackerSourceName))
                return null;

            var matchingActions = state.ContinueActions.Where(action =>
                action.Type == "NEXT_COMMAND" && action.ForTeam == state.NextCommandForTeam).ToArray();
            if (matchingActions.Length != 1 || matchingActions[0] is not
                { State: "BLOCKED", HasContinuationIssues: true, ContinuationIssues: { } issues } ||
                !issues.Any(issue => issue.Contains("away from placement pos", StringComparison.OrdinalIgnoreCase)))
                return null;

            var issueKinds = issues.Select(BallPlacementFixtureCore.NormalizePenaltyContinuationIssue)
                .OrderBy(issue => issue, StringComparer.Ordinal).ToArray();
            var fields = new List<string>
            {
                state.Command,
                state.Phase,
                state.Stage,
                state.NextCommand,
                state.NextCommandForTeam,
                state.CommandForTeam ?? "UNKNOWN",
                state.PhaseForTeam ?? "UNKNOWN",
                blueScore.ToString(CultureInfo.InvariantCulture),
                yellowScore.ToString(CultureInfo.InvariantCulture),
                x.ToString("R", CultureInfo.InvariantCulture),
                y.ToString("R", CultureInfo.InvariantCulture),
                state.SelectedTrackerUuid,
                state.SelectedTrackerSourceName,
                matchingActions[0].State,
                matchingActions[0].HasContinuationIssues ? "1" : "0",
            };
            fields.AddRange(issueKinds);
            return string.Join('\u001f', fields);
        }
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

    private static GameControllerContinuationState CreateContinuationState(
        GameControllerMatchSnapshot match,
        IReadOnlyList<GameControllerContinueActionStatus> actions,
        string? selectedTrackerUuid,
        IReadOnlyDictionary<string, string>? trackerSources) =>
        new(match.Command.ToString(), match.Phase.ToString(), match.Stage,
            match.StageTimeLeft, actions, match.NextCommand, match.NextCommandForTeam,
            match.BlueScore, match.YellowScore, match.PlacementX, match.PlacementY,
            selectedTrackerUuid,
            selectedTrackerUuid is not null && trackerSources is not null &&
                trackerSources.TryGetValue(selectedTrackerUuid, out var sourceName) ? sourceName : null,
            match.CommandForTeam, match.PhaseForTeam, match.BlueTeamOnPositiveHalf);

    private static IReadOnlyDictionary<string, string>? ReadTrackerSources(JsonElement gcState)
    {
        if (!gcState.TryGetProperty("trackers", out var trackers) || trackers.ValueKind != JsonValueKind.Object)
            return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tracker in trackers.EnumerateObject())
        {
            if (tracker.Value.ValueKind != JsonValueKind.String)
                return null;
            result.Add(tracker.Name, tracker.Value.GetString() ?? string.Empty);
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
    internal TimeSpan ContinuationQuietWindow { get; init; }
}
