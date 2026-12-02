using System.Text.Json.Serialization;

namespace Duck.Testing.RefereeDriver;

public sealed record RefereeCommandSnapshot(
    Referee.Types.Command Command,
    uint CommandCounter,
    string YellowTeamName = "",
    Referee.Types.Stage? Stage = null,
    ulong? PacketTimestamp = null,
    uint BlueScore = 0,
    uint YellowScore = 0,
    Referee.Types.Command? NextCommand = null,
    float? DesignatedPositionX = null,
    float? DesignatedPositionY = null,
    bool? BlueTeamOnPositiveHalf = null,
    long? StageTimeLeftMicroseconds = null,
    [property: JsonIgnore] DateTimeOffset? ReceivedAtUtc = null,
    [property: JsonIgnore] string? ReceivedAtUtcDiagnostic = null);

/// <summary>Send-time state needed to correlate one ball-only simulator placement with the SSL recording.</summary>
public sealed record SimulatorPlacementDispatchEvidence(
    string? RunId,
    long ObservationSequence,
    DateTimeOffset? SendStartedAtUtc,
    DateTimeOffset? SendCompletedAtUtc,
    string UdpCommand,
    uint CommandCounter,
    ulong? PacketTimestamp,
    string? UdpStage,
    string? UdpNextCommand,
    uint BlueScore,
    uint YellowScore,
    string ApiCommand,
    string ApiPhase,
    string? ApiStage,
    string? ApiNextCommand,
    string? ApiNextCommandForTeam,
    string? ApiCommandForTeam,
    uint? ApiBlueScore,
    uint? ApiYellowScore,
    float PlacementX,
    float PlacementY);

public enum GameControllerContinueAction
{
    ResumeFromHalt,
    NextCommand,
    ForceStart,
    NormalStart,
    StopGame,
    NextStage,
    EndGame,
}

public interface IRefereeCommandSource
{
    ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
        uint? previousCommandCounter,
        CancellationToken cancellationToken);
}

public sealed record RefereeLifecycleObservation(
    long RequestSequence,
    RefereeCommandSnapshot Udp,
    string ApiCommand,
    string ApiPhase,
    string? ApiStage,
    TimeSpan? ApiStageTimeLeft,
    GameControllerMatchSnapshot? ApiSnapshot = null,
    [property: JsonIgnore] DateTimeOffset? ApiAcquiredAtUtc = null);

public sealed record RefereeLoopTimeEvidence(DateTimeOffset? UdpReceivedAtUtc, DateTimeOffset? ApiAcquiredAtUtc,
    string? UdpTimestampStatus = null);
public sealed record RefereeLoopOperationEvidence(string Name, DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc, string? Outcome);
public sealed record RefereeLoopActionEvidence(string EventName, string? Action, DateTimeOffset AtUtc, string? Outcome);

/// <summary>Inputs and outcome captured for one existing decision-loop iteration.</summary>
public sealed record RefereeLoopDecisionRecord(
    string LoopName,
    long Iteration,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    long? PreviousRequestSequence,
    RefereeCommandSnapshot? ComparisonSnapshot,
    RefereeCommandSnapshot? ObservedSnapshot,
    RefereeRunningSample? ComparisonRunningSample,
    RefereeLifecycleObservation? LifecycleObservation,
    GameControllerContinuationState? ContinuationState,
    DateTimeOffset? ContinuationReadAtUtc,
    string? PendingAction,
    RefereeCommandSnapshot? PendingActionBeforeSnapshot,
    string? PendingActionStage,
    string Decision,
    string? FailureType,
    uint? PreviousCommandCounter,
    string? OperationName,
    string? CandidateAction,
    string? FixturePreparation,
    bool? FixturePreparationPerformed,
    string? FixturePreparationSendOutcome,
    RefereeLoopTimeEvidence? ComparisonTimestamps = null,
    RefereeLoopTimeEvidence? ObservedTimestamps = null,
    RefereeLoopTimeEvidence? LifecycleTimestamps = null,
    RefereeLoopTimeEvidence? RunningSampleTimestamps = null,
    IReadOnlyList<RefereeLoopOperationEvidence>? Operations = null,
    IReadOnlyList<RefereeLoopActionEvidence>? ActionEvidence = null,
    string? FirstRejectionReason = null,
    RefereeLoopTimeEvidence? PendingActionBeforeTimestamps = null,
    DateTimeOffset? ContinuationReadFailureAtUtc = null,
    GameControllerStateReadDiagnosticKind? ContinuationReadDiagnosticKind = null);

public sealed class RefereeLoopDecisionCapture(
    string loopName, long iteration, long? previousRequestSequence,
    RefereeCommandSnapshot? comparisonSnapshot = null,
    string? pendingAction = null,
    RefereeCommandSnapshot? pendingActionBeforeSnapshot = null,
    string? pendingActionStage = null)
{
    private readonly DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
    private long? priorRequestSequence = previousRequestSequence;
    private RefereeLifecycleObservation? lifecycleObservation;
    private RefereeCommandSnapshot? observedSnapshot;
    private RefereeRunningSample? comparisonRunningSample;
    private GameControllerContinuationState? continuationState;
    private DateTimeOffset? continuationReadAtUtc;
    private DateTimeOffset? continuationReadFailureAtUtc;
    private GameControllerStateReadDiagnosticKind? continuationReadDiagnosticKind;
    private string? failureType;
    private readonly List<RefereeLoopOperationEvidence> operations = [];
    private readonly List<RefereeLoopActionEvidence> actionEvidence = [];
    private int? activeOperationIndex;
    public string? Decision { get; set; }
    public string? OperationName { get; private set; }
    public string? CandidateAction { get; private set; }
    public string? FixturePreparation { get; private set; }
    public bool? FixturePreparationPerformed { get; private set; }
    public string? FixturePreparationSendOutcome { get; private set; }
    public string? FirstRejectionReason { get; set; }

    public void Observed(RefereeLifecycleObservation observation) => lifecycleObservation = observation;
    public void Observed(RefereeCommandSnapshot snapshot) => observedSnapshot = snapshot;
    public void ComparedRunningSample(RefereeRunningSample? sample) => comparisonRunningSample = sample;
    public void ContinuationRead(GameControllerContinuationState? state, DateTimeOffset? acquiredAtUtc = null)
    {
        continuationState = state;
        continuationReadAtUtc = state is null ? null : acquiredAtUtc;
        continuationReadFailureAtUtc = null;
        continuationReadDiagnosticKind = null;
    }
    public void ContinuationRead(GameControllerContinuationStateReadResult read)
    {
        continuationState = read.State;
        continuationReadAtUtc = read.State is null ? null : read.AcquiredAtUtc;
        continuationReadFailureAtUtc = read.State is null ? read.FailureObservedAtUtc : null;
        continuationReadDiagnosticKind = read.State is null ? read.DiagnosticKind : null;
    }
    public void SetOperation(string? operationName)
    {
        if (operationName is null)
        {
            CompleteOperation("completed");
            return;
        }
        CompleteOperation("completed");
        OperationName = operationName;
        operations.Add(new(operationName, DateTimeOffset.UtcNow, null, null));
        activeOperationIndex = operations.Count - 1;
    }
    public void SetPreviousRequestSequence(long? requestSequence) => priorRequestSequence = requestSequence;
    public void SetCandidateAction(GameControllerContinueAction? action, string eventName = "candidate_selected")
    {
        CandidateAction = action?.ToString();
        actionEvidence.Add(new(eventName, CandidateAction, DateTimeOffset.UtcNow, null));
    }
    public void RecordActionEvent(string eventName, GameControllerContinueAction? action, string? outcome = null) =>
        actionEvidence.Add(new(eventName, action?.ToString(), DateTimeOffset.UtcNow, outcome));
    public void SetFixturePreparation(string name, bool? performed, string? sendOutcome)
    {
        FixturePreparation = name;
        FixturePreparationPerformed = performed;
        FixturePreparationSendOutcome = sendOutcome;
        actionEvidence.Add(new("fixture_preparation", name, DateTimeOffset.UtcNow, sendOutcome));
    }
    public void Failure(Exception exception)
    {
        if (GameControllerStateClient.TryGetReadDiagnostic(exception, out var readDiagnostic))
        {
            continuationReadFailureAtUtc = readDiagnostic!.ObservedAtUtc;
            continuationReadDiagnosticKind = readDiagnostic.Kind;
        }
        if (Decision is not ("send_outcome_unknown" or "kickoff_command_counter_changed"))
            Decision = "failed";
        failureType = exception.GetType().Name;
        CompleteOperation(exception is OperationCanceledException ? "cancelled" : "failed");
    }
    private void CompleteOperation(string outcome)
    {
        if (activeOperationIndex is not { } index) return;
        operations[index] = operations[index] with { CompletedAtUtc = DateTimeOffset.UtcNow, Outcome = outcome };
        activeOperationIndex = null;
    }
    public void Emit(Action<RefereeLoopDecisionRecord>? observer)
    {
        if (observer is null) return;
        CompleteOperation("incomplete");
        try
        {
            static RefereeLoopTimeEvidence? Times(RefereeCommandSnapshot? udp, DateTimeOffset? api = null) =>
                udp?.ReceivedAtUtc is { } received || api is not null || udp?.ReceivedAtUtcDiagnostic is not null
                    ? new(udp?.ReceivedAtUtc, api, udp?.ReceivedAtUtcDiagnostic)
                    : null;
            observer(new(loopName, iteration, startedAtUtc, DateTimeOffset.UtcNow, priorRequestSequence, comparisonSnapshot,
                observedSnapshot, comparisonRunningSample,
                lifecycleObservation, continuationState, continuationReadAtUtc, pendingAction,
                pendingActionBeforeSnapshot, pendingActionStage, Decision ?? "incomplete", failureType,
                comparisonSnapshot?.CommandCounter, OperationName, CandidateAction, FixturePreparation,
                FixturePreparationPerformed, FixturePreparationSendOutcome,
                Times(comparisonSnapshot), Times(observedSnapshot),
                lifecycleObservation is null ? null : Times(lifecycleObservation.Udp, lifecycleObservation.ApiAcquiredAtUtc),
                comparisonRunningSample is null ? null : new(comparisonRunningSample.UdpReceivedAtUtc,
                    comparisonRunningSample.ApiAcquiredAtUtc), operations.ToArray(), actionEvidence.ToArray(), FirstRejectionReason,
                Times(pendingActionBeforeSnapshot), continuationReadFailureAtUtc,
                continuationReadDiagnosticKind));
        }
        catch { }
    }
}

/// <summary>Bounded diagnostics for one STOP/NEXT FORCE_START decision and its observed result.</summary>
public sealed record RefereeContinuationDiagnostic(
    string EventName,
    string Reason,
    DateTimeOffset ObservedAtUtc,
    long RequestSequence,
    RefereeCommandSnapshot Udp,
    string ApiCommand,
    string ApiPhase,
    string? ApiStage,
    TimeSpan? ApiStageTimeLeft,
    GameControllerMatchSnapshot? ApiSnapshot,
    GameControllerContinuationState? ContinuationState,
    string UdpCommandName,
    string? UdpStageName,
    string? UdpNextCommandName,
    string? Action,
    uint? RelatedCommandCounter = null,
    string? ErrorType = null,
    string? RunId = null);

/// <summary>Waits on the existing RefereeObservationWorker updates; it does not start another poller.</summary>
public interface IRefereeLifecycleObservationSource
{
    Task<RefereeLifecycleObservation> WaitForNextAsync(
        long previousRequestSequence,
        CancellationToken cancellationToken);
}

public sealed record GameControllerContinueActionStatus(
    string Type,
    string ForTeam,
    string State,
    bool HasContinuationIssues,
    IReadOnlyList<string>? ContinuationIssues = null);

public sealed record GameControllerContinuationState(
    string Command,
    string Phase,
    string? Stage,
    TimeSpan? StageTimeLeft,
    IReadOnlyList<GameControllerContinueActionStatus> ContinueActions,
    string? NextCommand = null,
    string? NextCommandForTeam = null,
    uint? BlueScore = null,
    uint? YellowScore = null,
    float? PlacementX = null,
    float? PlacementY = null);

public sealed record RefereeStateLossEvent(RefereeCommandSnapshot Snapshot)
{
    public const string ActiveCommandLostFailureReason = "REFEREE_STATE_LOSS";

    public string FailureReason => ActiveCommandLostFailureReason;

    public string ToFailureMessage() =>
        $"{FailureReason}: active referee command was lost during Yellow motion; " +
        $"observed {Snapshot.Command} at counter {Snapshot.CommandCounter}.";
}

public enum RefereeMatchTerminationKind
{
    PostGame,
    MaximumTimeReached,
}

public sealed record RefereeMatchTerminationResult(
    RefereeMatchTerminationKind Kind,
    RefereeCommandSnapshot LastSnapshot)
{
    public bool IsSuccess => Kind == RefereeMatchTerminationKind.PostGame;
}

public sealed class RefereeStateLostException(RefereeCommandSnapshot snapshot)
    : InvalidOperationException($"The referee left an active command: {snapshot.Command} ({snapshot.CommandCounter}).")
{
    public RefereeStateLossEvent StateLoss { get; } = new(snapshot);
}

public interface IGameControllerControlClient
{
    Task<bool?> ReadAutoContinueAsync(CancellationToken cancellationToken) =>
        Task.FromResult<bool?>(null);

    Task<bool> SetAutoContinueAsync(bool enabled, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken);

    Task SendContinueActionAsync(
        GameControllerContinueAction action,
        CancellationToken cancellationToken);
}

public sealed record GameControllerContinuationStateReadResult(
    GameControllerContinuationState? State, DateTimeOffset? AcquiredAtUtc,
    GameControllerStateReadDiagnosticKind? DiagnosticKind = null,
    DateTimeOffset? FailureObservedAtUtc = null);

public interface ITimedGameControllerControlClient
{
    Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
        CancellationToken cancellationToken);
}

public sealed class RefereeDriverFixture
{
    private readonly IRefereeCommandSource commandSource;
    private readonly IGameControllerControlClient controlClient;
    private readonly IRefereeLifecycleObservationSource? lifecycleObservations;

    public RefereeDriverFixture(
        IRefereeCommandSource commandSource,
        IGameControllerControlClient controlClient,
        IRefereeLifecycleObservationSource? lifecycleObservations = null)
    {
        this.commandSource = commandSource;
        this.controlClient = controlClient;
        this.lifecycleObservations = lifecycleObservations;
    }

    public Task<bool?> ReadAutoContinueAsync(CancellationToken cancellationToken) =>
        controlClient.ReadAutoContinueAsync(cancellationToken);

    public Task<bool> SetAutoContinueAsync(bool enabled, CancellationToken cancellationToken) =>
        controlClient.SetAutoContinueAsync(enabled, cancellationToken);

    public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
        controlClient.ReadContinuationStateAsync(cancellationToken);

    public async Task<RefereeCommandSnapshot> DriveToActiveAsync(
        CancellationToken cancellationToken,
        Func<RefereeCommandSnapshot, CancellationToken, Task>? beforeNextCommand = null,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? observeLifecycle = null,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null)
    {
        RefereeCommandSnapshot initial;
        var initialCapture = new RefereeLoopDecisionCapture("start_initial", 1, null);
        try
        {
            initial = await commandSource.WaitForChangeAsync(null, cancellationToken);
            initialCapture.Observed(initial);
            if (initial.Command is not (Referee.Types.Command.Halt or Referee.Types.Command.Stop))
                throw new InvalidOperationException(
                    $"Expected initial referee command HALT or STOP, but observed {initial.Command}.");
            initialCapture.Decision = initial.Command == Referee.Types.Command.Halt
                ? "initial_halt_received"
                : "initial_stop_received";
        }
        catch (Exception exception)
        {
            initialCapture.Failure(exception);
            throw;
        }
        finally
        {
            initialCapture.Emit(onLoopDecision);
        }
        var stop = initial;
        if (initial.Command == Referee.Types.Command.Halt)
        {
            var stopCapture = new RefereeLoopDecisionCapture("start_initial", 2, null, initial);
            stopCapture.SetCandidateAction(GameControllerContinueAction.ResumeFromHalt);
            stopCapture.SetOperation("send_continue_action");
            try
            {
                await controlClient.SendContinueActionAsync(
                    GameControllerContinueAction.ResumeFromHalt,
                    cancellationToken);
                stopCapture.Decision = "send_completed_locally";
                stopCapture.SetOperation(null);
            }
            catch (Exception exception)
            {
                stopCapture.Failure(exception);
                stopCapture.Decision = "send_outcome_unknown";
                throw;
            }
            finally
            {
                stopCapture.Emit(onLoopDecision);
            }

            stopCapture = new RefereeLoopDecisionCapture("start_initial", 3, null, initial);
            stopCapture.SetOperation("wait_for_referee_command");
            try
            {
                stop = await commandSource.WaitForChangeAsync(
                    initial.CommandCounter,
                    cancellationToken);
                stopCapture.SetOperation(null);
                stopCapture.Observed(stop);
                EnsureNewerSnapshot(initial, stop, "RESUME_FROM_HALT");
                if (stop.Command != Referee.Types.Command.Stop)
                    throw new InvalidOperationException(
                        $"Game Controller did not reach STOP after RESUME_FROM_HALT; observed {stop.Command}.");
                stopCapture.Decision = "stop_after_resume_from_halt";
            }
            catch (Exception exception)
            {
                stopCapture.Failure(exception);
                throw;
            }
            finally
            {
                stopCapture.Emit(onLoopDecision);
            }
        }

        if (beforeNextCommand is not null)
            await beforeNextCommand(stop, cancellationToken).ConfigureAwait(false);

        var nextCommandSend = new RefereeLoopDecisionCapture("next_command_send", 1, null, stop);
        nextCommandSend.SetCandidateAction(GameControllerContinueAction.NextCommand);
        nextCommandSend.SetOperation("send_continue_action");
        try
        {
            await controlClient.SendContinueActionAsync(
                GameControllerContinueAction.NextCommand,
                cancellationToken);
            nextCommandSend.Decision = "send_completed_locally";
            nextCommandSend.SetOperation(null);
        }
        catch (Exception exception)
        {
            nextCommandSend.Failure(exception);
            nextCommandSend.Decision = "send_outcome_unknown";
            throw;
        }
        finally
        {
            nextCommandSend.Emit(onLoopDecision);
        }

        var previous = stop;
        var lifecycleRequestSequence = 0L;
        RefereeCommandSnapshot preparation;
        long preparationIteration = 0;
        while (true)
        {
            preparationIteration++;
            var preparationCapture = new RefereeLoopDecisionCapture("start_preparation",
                preparationIteration, null, previous);
            try
            {
                preparationCapture.SetOperation("wait_for_referee_command");
                var next = await commandSource.WaitForChangeAsync(previous.CommandCounter, cancellationToken)
                    .ConfigureAwait(false);
                preparationCapture.SetOperation(null);
                preparationCapture.Observed(next);
                EnsureNewerSnapshot(previous, next, "NEXT_COMMAND");
                if (IsPreparation(next.Command))
                {
                    preparation = next;
                    preparationCapture.Decision = "preparation_received";
                    break;
                }

                if (!IsBallPlacement(next.Command) || observeLifecycle is null || lifecycleObservations is null)
                    throw new InvalidOperationException(
                        $"Game Controller did not reach a PREPARE_KICKOFF command after NEXT_COMMAND; observed {next.Command}.");

                preparationCapture.SetOperation("wait_for_lifecycle_observation");
                preparationCapture.SetPreviousRequestSequence(lifecycleRequestSequence);
                var observation = await lifecycleObservations.WaitForNextAsync(
                    lifecycleRequestSequence, cancellationToken).ConfigureAwait(false);
                preparationCapture.SetOperation(null);
                preparationCapture.Observed(observation);
                if (observation.RequestSequence <= lifecycleRequestSequence)
                    throw new InvalidOperationException(
                        "Game Controller lifecycle observation sequence did not advance while matching official ball placement after NEXT_COMMAND.");
                lifecycleRequestSequence = observation.RequestSequence;
                if (observation.Udp.CommandCounter != next.CommandCounter ||
                    observation.Udp.Command != next.Command ||
                    !IsAlignedLifecycleObservation(observation) ||
                    !GameControllerStateMapping.MatchesUdpCommand(observation.ApiSnapshot, observation.Udp))
                    throw new InvalidOperationException(
                        $"Could not match official {next.Command} counter {next.CommandCounter} to the current Game Controller lifecycle before continuing kickoff setup.");

                preparationCapture.SetOperation("observe_lifecycle_callback");
                await observeLifecycle(observation, cancellationToken).ConfigureAwait(false);
                preparationCapture.SetOperation(null);
                previous = next;
                preparationCapture.Decision = "continue_matched_ball_placement";
            }
            catch (Exception exception)
            {
                preparationCapture.Failure(exception);
                throw;
            }
            finally
            {
                preparationCapture.Emit(onLoopDecision);
            }
        }

        var alreadyStarted = await WaitForNormalStartReadinessAsync(
            preparation, lifecycleRequestSequence, cancellationToken, onLoopDecision).ConfigureAwait(false);

        if (!alreadyStarted)
        {
            var normalStartSend = new RefereeLoopDecisionCapture("normal_start_send", 1,
                lifecycleRequestSequence, preparation);
            normalStartSend.SetCandidateAction(GameControllerContinueAction.NormalStart);
            normalStartSend.SetOperation("send_continue_action");
            try
            {
                await controlClient.SendContinueActionAsync(
                    GameControllerContinueAction.NormalStart,
                    cancellationToken);
                normalStartSend.Decision = "send_completed_locally";
                normalStartSend.SetOperation(null);
            }
            catch (Exception exception)
            {
                normalStartSend.Failure(exception);
                normalStartSend.Decision = "send_outcome_unknown";
                throw;
            }
            finally
            {
                normalStartSend.Emit(onLoopDecision);
            }
        }

        var activeCapture = new RefereeLoopDecisionCapture("start_initial",
            initial.Command == Referee.Types.Command.Halt ? 4 : 2,
            null, preparation);
        try
        {
            var active = await commandSource.WaitForChangeAsync(
                preparation.CommandCounter,
                cancellationToken);
            activeCapture.Observed(active);
            EnsureNewerSnapshot(preparation, active, "NORMAL_START");
            if (active.Command != Referee.Types.Command.NormalStart)
                throw new InvalidOperationException(
                    $"Game Controller did not reach NORMAL_START after NORMAL_START; observed {active.Command}.");
            activeCapture.Decision = "normal_start_received";
            return active;
        }
        catch (Exception exception)
        {
            activeCapture.Failure(exception);
            throw;
        }
        finally
        {
            activeCapture.Emit(onLoopDecision);
        }
    }

    public async Task<RefereeCommandSnapshot> WaitForDirectFreeAfterStopAsync(
        RefereeCommandSnapshot stop,
        CancellationToken cancellationToken,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? observeLifecycle = null)
    {
        ArgumentNullException.ThrowIfNull(stop);
        if (stop.Command != Referee.Types.Command.Stop || !IsDirectFree(stop.NextCommand))
            throw new ArgumentException(
                "A fresh STOP snapshot with a direct-free next command is required before waiting for the official restart.",
                nameof(stop));
        if (lifecycleObservations is null)
            throw new InvalidOperationException(
                "A current Game Controller lifecycle observer is required before waiting for a restart after STOP.");

        long requestSequence = 0;
        while (true)
        {
            var observation = await lifecycleObservations.WaitForNextAsync(
                requestSequence, cancellationToken).ConfigureAwait(false);
            if (observation.RequestSequence <= requestSequence)
                throw new InvalidOperationException(
                    "Game Controller lifecycle observation sequence did not advance while waiting for a restart after STOP.");
            requestSequence = observation.RequestSequence;

            if (observation.Udp.CommandCounter <= stop.CommandCounter)
                continue;
            EnsureNonRegressingSnapshot(stop, observation.Udp);

            // Let a caller apply an existing, evidence-gated fixture to official
            // intermediate states (for example BALL_PLACEMENT) while this method
            // continues to wait for the referee's own direct-free transition.
            if (observeLifecycle is not null)
                await observeLifecycle(observation, cancellationToken).ConfigureAwait(false);

            if (observation.Udp.Stage == Referee.Types.Stage.PostGame)
                throw new InvalidOperationException(
                    "The referee reached POST_GAME before an active command resumed after STOP.");
            if (observation.Udp.Command != stop.NextCommand || !IsAlignedLifecycleObservation(observation))
                continue;

            if (!GameControllerStateMapping.MatchesUdpCommand(observation.ApiSnapshot, observation.Udp))
                continue;

            var continuationRead = await ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false);
            var continuation = continuationRead.State;
            if (!IsCurrentContinuationContext(continuation, observation) ||
                continuation!.Stage != observation.ApiStage ||
                continuation.BlueScore != observation.Udp.BlueScore ||
                continuation.YellowScore != observation.Udp.YellowScore)
                continue;

            return observation.Udp;
        }
    }

    private async Task<bool> WaitForNormalStartReadinessAsync(
        RefereeCommandSnapshot preparation,
        long previousRequestSequence,
        CancellationToken cancellationToken,
        Action<RefereeLoopDecisionRecord>? onLoopDecision)
    {
        if (lifecycleObservations is null)
            throw new InvalidOperationException(
                "A current Game Controller lifecycle observer is required before NORMAL_START.");

        var requestSequence = previousRequestSequence;
        long iteration = 0;
        while (true)
        {
            iteration++;
            var capture = new RefereeLoopDecisionCapture("normal_start_readiness", iteration, requestSequence, preparation);
            capture.SetCandidateAction(GameControllerContinueAction.NormalStart);
            try
            {
            capture.SetOperation("wait_for_lifecycle_observation");
            var observation = await lifecycleObservations.WaitForNextAsync(requestSequence, cancellationToken).ConfigureAwait(false);
            capture.SetOperation(null);
            capture.Observed(observation);
            if (observation.RequestSequence <= requestSequence)
                throw new InvalidOperationException(
                    "Game Controller lifecycle observation sequence did not advance before NORMAL_START.");
            requestSequence = observation.RequestSequence;

            if (IsAlreadyStartedAfterPreparation(preparation, observation))
            {
                capture.Decision = "already_started_after_preparation";
                return true;
            }

            EnsurePreparationContext(preparation, observation.Udp);
            if (!IsAlignedLifecycleObservation(observation) ||
                !IsKickoffLifecycleContext(preparation, observation))
            {
                capture.Decision = "continue_api_udp_or_kickoff_context_mismatch";
                continue;
            }

            capture.SetOperation("read_continuation_state");
            var continuationRead = await ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false);
            var current = continuationRead.State;
            capture.SetOperation(null);
            capture.ContinuationRead(continuationRead);
            if (!IsCurrentKickoffContinuationContext(preparation, observation, current))
            {
                capture.Decision = "continue_continuation_context_mismatch";
                continue;
            }

            if (current!.ContinueActions.Any(action =>
                    string.Equals(action.Type, "NORMAL_START", StringComparison.Ordinal) &&
                    string.Equals(action.ForTeam, "UNKNOWN", StringComparison.Ordinal) &&
                    string.Equals(action.State, "READY_AUTO", StringComparison.Ordinal) &&
                    !action.HasContinuationIssues))
            {
                capture.Decision = "normal_start_ready_auto";
                return false;
            }
            capture.Decision = "continue_normal_start_not_ready";
            }
            catch (Exception exception)
            {
                capture.Failure(exception);
                throw;
            }
            finally
            {
                capture.Emit(onLoopDecision);
            }
        }
    }

    private static bool IsAlreadyStartedAfterPreparation(
        RefereeCommandSnapshot preparation,
        RefereeLifecycleObservation observation)
    {
        var active = observation.Udp;
        var api = observation.ApiSnapshot;
        return active.Command == Referee.Types.Command.NormalStart &&
            active.CommandCounter == unchecked(preparation.CommandCounter + 1) &&
            active.Stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf &&
            active.YellowTeamName == preparation.YellowTeamName &&
            active.BlueScore == preparation.BlueScore && active.YellowScore == preparation.YellowScore &&
            (preparation.PacketTimestamp is not { } previousTimestamp ||
                active.PacketTimestamp is { } currentTimestamp && currentTimestamp > previousTimestamp) &&
            api is not null && api.Stage == observation.ApiStage &&
            GameControllerStateMapping.MatchesUdpCommand(api, active);
    }

    private async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
        CancellationToken cancellationToken)
    {
        if (controlClient is ITimedGameControllerControlClient timed)
            return await timed.ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false);
        var state = await controlClient.ReadContinuationStateAsync(cancellationToken).ConfigureAwait(false);
        return new(state, state is null ? null : DateTimeOffset.UtcNow);
    }

    private static void EnsurePreparationContext(
        RefereeCommandSnapshot preparation,
        RefereeCommandSnapshot current)
    {
        if (current.Command != preparation.Command || current.CommandCounter != preparation.CommandCounter ||
            current.Stage != preparation.Stage || current.YellowTeamName != preparation.YellowTeamName ||
            current.BlueScore != preparation.BlueScore || current.YellowScore != preparation.YellowScore ||
            current.NextCommand != preparation.NextCommand ||
            preparation.PacketTimestamp is { } previousTimestamp &&
                current.PacketTimestamp is { } currentTimestamp && currentTimestamp < previousTimestamp)
            throw new InvalidOperationException(
                "The referee preparation context changed before the Game Controller offered NORMAL_START.");
    }

    private static bool IsKickoffLifecycleContext(
        RefereeCommandSnapshot preparation,
        RefereeLifecycleObservation observation)
    {
        if (observation.ApiSnapshot is not { } api ||
            preparation.Command is not (Referee.Types.Command.PrepareKickoffBlue or Referee.Types.Command.PrepareKickoffYellow))
            return false;

        if (preparation.Stage is not (Referee.Types.Stage.NormalFirstHalfPre or Referee.Types.Stage.NormalSecondHalfPre))
            return false;

        var expectedTeam = preparation.Command == Referee.Types.Command.PrepareKickoffBlue ? "BLUE" : "YELLOW";
        // Desktop GC 3.20.3 emits the team-specific PREPARE_KICKOFF command here;
        // Linux match GC e267c58 overrides UDP next_command to NORMAL_START. Both
        // require the same fresh API KICKOFF/team context before starting.
        var validPreparationNextCommand = observation.Udp.NextCommand == preparation.Command ||
            observation.Udp.NextCommand == Referee.Types.Command.NormalStart;
        return api.Command == GameControllerCommandKind.Kickoff &&
            api.Phase == GameControllerMatchPhase.Kickoff &&
            api.Stage == observation.ApiStage &&
            validPreparationNextCommand &&
            api.NextCommand == "KICKOFF" && api.NextCommandForTeam == expectedTeam &&
            api.CommandForTeam == expectedTeam && api.PhaseForTeam == expectedTeam &&
            api.BlueScore == preparation.BlueScore && api.YellowScore == preparation.YellowScore;
    }

    private static bool IsCurrentKickoffContinuationContext(
        RefereeCommandSnapshot preparation,
        RefereeLifecycleObservation observation,
        GameControllerContinuationState? context)
    {
        if (context is null || !IsCurrentContinuationContext(context, observation) ||
            !IsKickoffLifecycleContext(preparation, observation))
            return false;

        var expectedTeam = preparation.Command == Referee.Types.Command.PrepareKickoffBlue ? "BLUE" : "YELLOW";
        return context.NextCommand == "KICKOFF" && context.NextCommandForTeam == expectedTeam &&
            context.BlueScore == preparation.BlueScore && context.YellowScore == preparation.YellowScore;
    }

    public static async Task<T> WaitForMotionWhileActiveAsync<T>(
        IRefereeCommandSource commandSource,
        RefereeCommandSnapshot activeSnapshot,
        TimeSpan motionTimeout,
        Func<CancellationToken, Task<T>> waitForMotionAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commandSource);
        ArgumentNullException.ThrowIfNull(activeSnapshot);
        ArgumentNullException.ThrowIfNull(waitForMotionAsync);
        if (motionTimeout <= TimeSpan.Zero || motionTimeout == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(motionTimeout));
        }

        if (!IsActive(activeSnapshot.Command))
        {
            throw new ArgumentException("The initial referee snapshot must be active.", nameof(activeSnapshot));
        }

        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var motionCancellation = CancellationTokenSource.CreateLinkedTokenSource(waitCancellation.Token);
        motionCancellation.CancelAfter(motionTimeout);
        var refereeLossTask = WaitForStateLossAsync(commandSource, activeSnapshot, waitCancellation.Token);
        var motionTask = RunMotionWaitAsync(waitForMotionAsync, motionCancellation.Token);

        try
        {
            var completed = await Task.WhenAny(motionTask, refereeLossTask);
            // Preserve a loss that was already observed when both waits finish concurrently.
            if (completed == refereeLossTask || refereeLossTask.IsCompleted)
            {
                var lostSnapshot = await refereeLossTask;
                throw new RefereeStateLostException(lostSnapshot);
            }

            return await motionTask;
        }
        finally
        {
            waitCancellation.Cancel();
            await ObserveCompletionAsync(motionTask);
            await ObserveCompletionAsync(refereeLossTask);
        }
    }

    public static async Task<RefereeMatchTerminationResult> WaitForMatchTerminationAsync(
        IRefereeCommandSource commandSource,
        RefereeCommandSnapshot latestSnapshot,
        TimeSpan maximumDuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commandSource);
        ArgumentNullException.ThrowIfNull(latestSnapshot);
        if (maximumDuration <= TimeSpan.Zero || maximumDuration == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDuration));
        }

        var lastSnapshot = latestSnapshot;
        if (lastSnapshot.Stage == Referee.Types.Stage.PostGame)
        {
            return new(RefereeMatchTerminationKind.PostGame, lastSnapshot);
        }

        using var maximumDurationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        maximumDurationCancellation.CancelAfter(maximumDuration);

        while (true)
        {
            RefereeCommandSnapshot next;
            try
            {
                next = await commandSource.WaitForChangeAsync(
                    lastSnapshot.CommandCounter,
                    maximumDurationCancellation.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
            }

            EnsureNewerSnapshot(lastSnapshot, next, "match termination");

            lastSnapshot = next;
            if (next.Stage == Referee.Types.Stage.PostGame)
            {
                return new(RefereeMatchTerminationKind.PostGame, next);
            }
        }
    }

    /// <summary>
    /// Continues only the READY_MANUAL actions required by a normal two-half match, using updates from the
    /// existing referee observation worker and the match's existing maximum-duration budget.
    /// </summary>
    public async Task<RefereeMatchTerminationResult> ContinueMatchUntilPostGameAsync(
        RefereeCommandSnapshot latestSnapshot,
        TimeSpan maximumDuration,
        CancellationToken cancellationToken,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? onObservation = null,
        Action<RefereeContinuationDiagnostic>? onDiagnostic = null,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null,
        Func<RefereeLifecycleObservation, RefereeLoopDecisionCapture, CancellationToken, Task>? onLoopObservation = null)
    {
        ArgumentNullException.ThrowIfNull(latestSnapshot);
        if (lifecycleObservations is null)
            throw new InvalidOperationException("A current Game Controller lifecycle observer is required to continue a match.");
        if (maximumDuration <= TimeSpan.Zero || maximumDuration == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(maximumDuration));

        var lastSnapshot = latestSnapshot;
        if (lastSnapshot.Stage == Referee.Types.Stage.PostGame)
            return new(RefereeMatchTerminationKind.PostGame, lastSnapshot);

        // MatchController calls this only after observing NORMAL_START. From that point,
        // ordinary stoppages and restarts remain part of the match's maximum-duration budget.
        using var maximumDurationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        maximumDurationCancellation.CancelAfter(maximumDuration);
        var attemptedActions = new HashSet<string>(StringComparer.Ordinal);
        long loopIteration = 0;
        var emittedForceStartStates = new HashSet<string>(StringComparer.Ordinal);
        long requestSequence = 0;
        RefereeLifecycleObservation? lastForceStartObservation = null;
        (GameControllerContinueAction Action, RefereeCommandSnapshot Before, string? Stage)? pendingAction = null;

        void Report(
            string eventName,
            string reason,
            RefereeLifecycleObservation observation,
            GameControllerContinuationState? continuationState = null,
            GameControllerContinueAction? action = null,
            uint? relatedCommandCounter = null,
            string? errorType = null,
            bool deduplicateState = false)
        {
            if (onDiagnostic is null)
                return;

            if (deduplicateState)
            {
                var api = observation.ApiSnapshot;
                var key = string.Join('|', eventName, reason, observation.Udp.CommandCounter,
                    observation.Udp.Stage, observation.Udp.BlueScore, observation.Udp.YellowScore,
                    observation.ApiCommand, observation.ApiPhase, observation.ApiStage,
                    api?.NextCommand, api?.NextCommandForTeam, api?.BlueScore, api?.YellowScore,
                    continuationState?.Command,
                    continuationState?.Phase, continuationState?.NextCommand,
                    continuationState?.NextCommandForTeam,
                    continuationState?.ContinueActions is null ? null : string.Join(',', continuationState.ContinueActions.Select(
                        status => $"{status.Type}:{status.ForTeam}:{status.State}:{status.HasContinuationIssues}")));
                if (!emittedForceStartStates.Add(key))
                    return;
            }

            try
            {
                onDiagnostic(new(eventName, reason, DateTimeOffset.UtcNow, observation.RequestSequence,
                    observation.Udp, observation.ApiCommand, observation.ApiPhase, observation.ApiStage,
                    observation.ApiStageTimeLeft, observation.ApiSnapshot, continuationState,
                    observation.Udp.Command.ToString(), observation.Udp.Stage?.ToString(),
                    observation.Udp.NextCommand?.ToString(),
                    action is { } selectedAction ? ToGameControllerActionName(selectedAction) : null,
                    relatedCommandCounter, errorType));
            }
            catch
            {
                // Diagnostic consumers must not change match progression.
            }
        }

        try
        {
            while (true)
            {
                loopIteration++;
                var pendingAtLoopStart = pendingAction;
                var loopCapture = new RefereeLoopDecisionCapture("continuation", loopIteration, requestSequence,
                    lastSnapshot, pendingAtLoopStart?.Action.ToString(), pendingAtLoopStart?.Before, pendingAtLoopStart?.Stage);
                try
                {
                loopCapture.SetOperation("wait_for_lifecycle_observation");
                var observation = await lifecycleObservations.WaitForNextAsync(
                    requestSequence, maximumDurationCancellation.Token).ConfigureAwait(false);
                loopCapture.SetOperation(null);
                loopCapture.Observed(observation);

            if (observation.RequestSequence <= requestSequence)
                throw new InvalidOperationException("Game Controller lifecycle observation sequence did not advance.");
            requestSequence = observation.RequestSequence;
            EnsureNonRegressingSnapshot(lastSnapshot, observation.Udp);

            var isForceStartBoundary = observation.Udp.Command == Referee.Types.Command.Stop &&
                observation.Udp.NextCommand == Referee.Types.Command.ForceStart;
            if (isForceStartBoundary)
                lastForceStartObservation = observation;

            if (onLoopObservation is not null)
            {
                loopCapture.SetOperation("invoke_loop_observation_callback");
                await onLoopObservation(observation, loopCapture, maximumDurationCancellation.Token).ConfigureAwait(false);
                loopCapture.SetOperation(null);
            }
            else if (onObservation is not null)
            {
                loopCapture.SetOperation("invoke_observation_callback");
                await onObservation(observation, maximumDurationCancellation.Token).ConfigureAwait(false);
                loopCapture.SetOperation(null);
            }
            if (pendingAction is { } pending)
            {
                if (IsExpectedContinueActionEffect(pending.Action, pending.Before, observation.Udp))
                {
                    loopCapture.RecordActionEvent("pending_effect", pending.Action, "observed");
                    loopCapture.Decision = "pending_action_effect_observed";
                    if (pending.Action == GameControllerContinueAction.ForceStart)
                        Report("force_start_observed", "fresh_referee_force_start_received", observation,
                            action: pending.Action, relatedCommandCounter: pending.Before.CommandCounter);
                    pendingAction = null;
                }
                else if (HasNewerRefereeState(pending.Before, observation.Udp))
                {
                    loopCapture.RecordActionEvent("pending_effect", pending.Action, "mismatch");
                    if (pending.Action == GameControllerContinueAction.ForceStart)
                        Report("force_start_observation_mismatch", "newer_referee_state_was_not_force_start",
                            observation, action: pending.Action, relatedCommandCounter: pending.Before.CommandCounter);
                    throw new InvalidOperationException(
                        $"Game Controller action {pending.Action} did not produce its required fresh state; " +
                        $"observed {observation.Udp.Command}/{observation.Udp.Stage} after {pending.Before.Command}/{pending.Stage}.");
                }
                else
                {
                    loopCapture.RecordActionEvent("pending_effect", pending.Action, "not_observed");
                    lastSnapshot = observation.Udp;
                    loopCapture.Decision = "continue_pending_action_effect_not_observed";
                    continue;
                }
            }

            if (observation.Udp.Stage == Referee.Types.Stage.PostGame)
            {
                EnsureNewerSnapshot(lastSnapshot, observation.Udp, "POST_GAME");
                loopCapture.Decision = "post_game_termination";
                return new(RefereeMatchTerminationKind.PostGame, observation.Udp);
            }

            lastSnapshot = observation.Udp;

            if (!IsAlignedLifecycleObservation(observation))
            {
                loopCapture.Decision = "continue_lifecycle_alignment_mismatch";
                if (isForceStartBoundary)
                    Report("force_start_blocked", "udp_api_lifecycle_mismatch", observation, deduplicateState: true);
                continue;
            }

            var candidate = SelectNormalMatchContinueAction(observation);
            loopCapture.SetCandidateAction(candidate, "initial_candidate_selected");
            if (candidate is null)
            {
                loopCapture.Decision = "continue_no_action_selected";
                if (isForceStartBoundary)
                    Report("force_start_blocked", "no_continue_action_selected", observation, deduplicateState: true);
                continue;
            }

            var initiallySelectedAction = candidate.Value;
            var initiallySelectedForceStart = isForceStartBoundary &&
                initiallySelectedAction == GameControllerContinueAction.ForceStart;

            GameControllerContinuationState? actionContext;
            try
            {
                loopCapture.SetOperation("read_continuation_state");
                var continuationRead = await ReadContinuationStateWithTimingAsync(
                    maximumDurationCancellation.Token).ConfigureAwait(false);
                actionContext = continuationRead.State;
                loopCapture.ContinuationRead(continuationRead);
                loopCapture.SetOperation(null);
            }
            catch (Exception exception)
            {
                if (isForceStartBoundary)
                    Report(initiallySelectedForceStart ? "force_start_blocked" : "continuation_action_blocked",
                        "continuation_state_read_failed", observation,
                        action: candidate, errorType: exception.GetType().Name, deduplicateState: true);
                throw;
            }
            if (!IsCurrentContinuationContext(actionContext, observation))
            {
                loopCapture.Decision = "continue_context_mismatch";
                if (isForceStartBoundary)
                Report(initiallySelectedForceStart ? "force_start_blocked" : "continuation_action_blocked",
                        "continuation_context_mismatch", observation, actionContext,
                        candidate, deduplicateState: true);
                continue;
            }

            if (candidate == GameControllerContinueAction.ForceStart &&
                !IsCurrentForceStartContext(actionContext!, observation))
            {
                loopCapture.RecordActionEvent("force_start_recheck", candidate, "context_mismatch_before_api_reselection");
                loopCapture.Decision = "continue_force_start_context_mismatch";
                if (isForceStartBoundary)
                    Report("force_start_blocked", "api_force_start_context_mismatch", observation, actionContext,
                        candidate, deduplicateState: true);
                continue;
            }

            candidate = SelectNormalMatchContinueAction(
                observation with { ApiStageTimeLeft = actionContext!.StageTimeLeft });
            loopCapture.SetCandidateAction(candidate, "api_reselected_candidate");
            if (candidate is null)
            {
                loopCapture.Decision = "continue_action_not_selected_after_reread";
                if (isForceStartBoundary)
                    Report("force_start_blocked", "action_not_selected_from_current_api_clock", observation,
                        actionContext, deduplicateState: true);
                continue;
            }
            var isForceStartAction = isForceStartBoundary &&
                candidate == GameControllerContinueAction.ForceStart;
            if (isForceStartBoundary && candidate.Value != initiallySelectedAction)
                Report("force_start_not_selected", $"post_read_selected:{candidate}", observation,
                    actionContext, candidate, deduplicateState: true);

            if (isForceStartAction && !IsCurrentForceStartContext(actionContext!, observation))
            {
                loopCapture.RecordActionEvent("force_start_recheck", candidate, "context_mismatch_after_api_reselection");
                loopCapture.Decision = "continue_force_start_context_mismatch_after_recheck";
                Report("force_start_context_mismatch_observed", "api_force_start_context_mismatch_after_recheck", observation,
                    actionContext, candidate, deduplicateState: true);
            }
            else if (isForceStartAction)
                loopCapture.RecordActionEvent("force_start_recheck", candidate, "context_confirmed_after_api_reselection");

            var actionName = ToGameControllerActionName(candidate.Value);
            if (!actionContext!.ContinueActions.Any(action =>
                    string.Equals(action.Type, actionName, StringComparison.Ordinal) &&
                    string.Equals(action.ForTeam, "UNKNOWN", StringComparison.Ordinal) &&
                    string.Equals(action.State, "READY_MANUAL", StringComparison.Ordinal) &&
                    !action.HasContinuationIssues))
            {
                loopCapture.Decision = "continue_action_not_ready_manual_or_has_issues";
                if (isForceStartBoundary)
                    Report(isForceStartAction ? "force_start_blocked" : "continuation_action_blocked",
                        isForceStartAction
                            ? "force_start_not_ready_manual_or_has_issues"
                            : "selected_action_not_ready_manual_or_has_issues", observation,
                        actionContext, candidate, deduplicateState: true);
                continue;
            }

            var attemptKey = $"{candidate}:{observation.Udp.CommandCounter}:{observation.ApiStage}";
            if (!attemptedActions.Add(attemptKey))
            {
                loopCapture.Decision = "continue_action_already_attempted";
                if (isForceStartBoundary)
                    Report(isForceStartAction ? "force_start_blocked" : "continuation_action_blocked",
                        "action_already_attempted_for_counter", observation,
                        actionContext, candidate, deduplicateState: true);
                continue;
            }

            if (isForceStartAction)
                Report("force_start_send_started", "local_send_started", observation, actionContext,
                    candidate, observation.Udp.CommandCounter);
            try
            {
                loopCapture.SetOperation("send_continue_action");
                await controlClient.SendContinueActionAsync(candidate.Value,
                    maximumDurationCancellation.Token).ConfigureAwait(false);
                loopCapture.Decision = "continue_action_sent";
                loopCapture.RecordActionEvent("send_result", candidate, "completed_locally");
                loopCapture.SetOperation(null);
                if (isForceStartAction)
                    Report("force_start_send_returned", "local_send_completed_no_gc_ack", observation,
                        actionContext, candidate, observation.Udp.CommandCounter);
            }
            catch (Exception exception)
            {
                loopCapture.Failure(exception);
                loopCapture.RecordActionEvent("send_result", candidate, "outcome_unknown");
                loopCapture.Decision = "send_outcome_unknown";
                if (isForceStartAction)
                    Report("force_start_send_exception", "local_send_outcome_unknown", observation,
                        actionContext, candidate, observation.Udp.CommandCounter, exception.GetType().Name);
                throw;
            }
                pendingAction = (candidate.Value, observation.Udp, observation.ApiStage);
            if (loopCapture.Decision is null) loopCapture.Decision = "continue_pending_effect_or_action_gate";
                }
                catch (Exception exception)
                {
                    loopCapture.Failure(exception);
                    throw;
                }
                finally
                {
                    loopCapture.Emit(onLoopDecision);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (pendingAction is { Action: GameControllerContinueAction.ForceStart } pending &&
                lastForceStartObservation is { } observed)
                Report("force_start_not_observed_at_timeout", "no_fresh_force_start_before_match_timeout",
                    observed, action: pending.Action, relatedCommandCounter: pending.Before.CommandCounter);
            return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
        }
    }

    private static bool IsAlignedLifecycleObservation(RefereeLifecycleObservation observation)
    {
        if (!GameControllerStateMapping.TryParseStage(observation.ApiStage, out var apiStage) ||
            apiStage != observation.Udp.Stage ||
            !Enum.TryParse<GameControllerCommandKind>(observation.ApiCommand, out var apiCommand) ||
            !Enum.TryParse<GameControllerMatchPhase>(observation.ApiPhase, out var apiPhase))
            return false;

        return GameControllerStateMapping.MatchesUdpCommand(
            new(apiCommand, apiPhase), observation.Udp.Command);
    }

    private static bool IsCurrentContinuationContext(
        GameControllerContinuationState? context,
        RefereeLifecycleObservation observation)
    {
        if (context is null || context.Stage != observation.ApiStage ||
            context.Command != observation.ApiCommand || context.Phase != observation.ApiPhase)
            return false;

        return Enum.TryParse<GameControllerCommandKind>(context.Command, out var command) &&
            Enum.TryParse<GameControllerMatchPhase>(context.Phase, out var phase) &&
            GameControllerStateMapping.MatchesUdpCommand(new(command, phase), observation.Udp.Command);
    }

    private static bool IsCurrentForceStartContext(
        GameControllerContinuationState context,
        RefereeLifecycleObservation observation)
    {
        var api = observation.ApiSnapshot;
        return observation.Udp.NextCommand == Referee.Types.Command.ForceStart &&
            api is not null && api.NextCommand == "FORCE_START" &&
            api.NextCommandForTeam == "UNKNOWN" &&
            context.NextCommand == api.NextCommand &&
            context.NextCommandForTeam == api.NextCommandForTeam;
    }

    private static GameControllerContinueAction? SelectNormalMatchContinueAction(
        RefereeLifecycleObservation observation)
    {
        var udp = observation.Udp;
        var stage = udp.Stage;

        // The pinned controller exposes NEXT_STAGE, not RESUME_FROM_HALT, during the
        // paused half-time stage. Wait for its clock to expire before advancing.
        if (stage == Referee.Types.Stage.NormalHalfTime)
        {
            return udp.Command is Referee.Types.Command.Stop or Referee.Types.Command.Halt &&
                observation.ApiStageTimeLeft is { } halfTimeRemaining && halfTimeRemaining <= TimeSpan.Zero
                    ? GameControllerContinueAction.NextStage
                    : null;
        }

        if (udp.Command == Referee.Types.Command.Halt && observation.ApiPhase == nameof(GameControllerMatchPhase.Halt))
            return GameControllerContinueAction.ResumeFromHalt;

        var stopped = udp.Command is Referee.Types.Command.Stop or Referee.Types.Command.Halt;
        if (stopped && observation.ApiStageTimeLeft is { } elapsedStageTime &&
            elapsedStageTime <= TimeSpan.Zero &&
            stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf)
        {
            return stage == Referee.Types.Stage.NormalFirstHalf
                ? GameControllerContinueAction.NextStage
                : GameControllerContinueAction.EndGame;
        }

        if (stopped && udp.NextCommand == Referee.Types.Command.ForceStart &&
            observation.ApiPhase == nameof(GameControllerMatchPhase.Stop))
            return GameControllerContinueAction.ForceStart;

        if (observation.ApiStageTimeLeft is not { } remaining)
            return null;

        if (stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf &&
            observation.ApiPhase == nameof(GameControllerMatchPhase.Running) && remaining < TimeSpan.Zero)
            return GameControllerContinueAction.StopGame;

        if (!stopped)
            return null;

        if (remaining > TimeSpan.Zero)
            return null;

        return stage switch
        {
            Referee.Types.Stage.NormalFirstHalf => GameControllerContinueAction.NextStage,
            Referee.Types.Stage.NormalSecondHalf => GameControllerContinueAction.EndGame,
            _ => null,
        };
    }

    private static string ToGameControllerActionName(GameControllerContinueAction action) => action switch
    {
        GameControllerContinueAction.ResumeFromHalt => "RESUME_FROM_HALT",
        GameControllerContinueAction.ForceStart => "FORCE_START",
        GameControllerContinueAction.StopGame => "STOP_GAME",
        GameControllerContinueAction.NextStage => "NEXT_STAGE",
        GameControllerContinueAction.EndGame => "END_GAME",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private static void EnsureNonRegressingSnapshot(
        RefereeCommandSnapshot previous,
        RefereeCommandSnapshot current)
    {
        var timestampRegressed = previous.PacketTimestamp is { } previousTimestamp &&
            current.PacketTimestamp is { } currentTimestamp && currentTimestamp < previousTimestamp;
        if (current.CommandCounter < previous.CommandCounter || timestampRegressed)
            throw new InvalidOperationException("Current referee lifecycle observation regressed in counter or packet timestamp.");
    }

    private static bool HasNewerRefereeState(
        RefereeCommandSnapshot previous,
        RefereeCommandSnapshot current) =>
        current.Command != previous.Command ||
        current.Stage != previous.Stage;

    private static bool IsExpectedContinueActionEffect(
        GameControllerContinueAction action,
        RefereeCommandSnapshot previous,
        RefereeCommandSnapshot current)
    {
        try { EnsureNewerSnapshot(previous, current, action.ToString()); }
        catch (InvalidOperationException) { return false; }
        return action switch
        {
            GameControllerContinueAction.ResumeFromHalt =>
                previous.Command == Referee.Types.Command.Halt &&
                current.CommandCounter > previous.CommandCounter &&
                (current.Command is Referee.Types.Command.Stop or Referee.Types.Command.BallPlacementBlue) &&
                current.Stage == previous.Stage,
            GameControllerContinueAction.ForceStart =>
                current.Command == Referee.Types.Command.ForceStart && current.Stage == previous.Stage,
            GameControllerContinueAction.StopGame =>
                current.Command is Referee.Types.Command.Stop or Referee.Types.Command.Halt && current.Stage == previous.Stage,
            GameControllerContinueAction.NextStage => previous.Stage switch
            {
                Referee.Types.Stage.NormalFirstHalf => current.Stage == Referee.Types.Stage.NormalHalfTime,
                Referee.Types.Stage.NormalHalfTime => current.Stage == Referee.Types.Stage.NormalSecondHalfPre,
                _ => false,
            },
            GameControllerContinueAction.EndGame => current.Stage == Referee.Types.Stage.PostGame,
            _ => false,
        };
    }

    private static async Task<T> RunMotionWaitAsync<T>(
        Func<CancellationToken, Task<T>> waitForMotionAsync,
        CancellationToken cancellationToken)
    {
        return await waitForMotionAsync(cancellationToken);
    }

    private static async Task<RefereeCommandSnapshot> WaitForStateLossAsync(
        IRefereeCommandSource commandSource,
        RefereeCommandSnapshot activeSnapshot,
        CancellationToken cancellationToken)
    {
        var previousCounter = activeSnapshot.CommandCounter;
        while (true)
        {
            var snapshot = await commandSource.WaitForChangeAsync(previousCounter, cancellationToken);
            previousCounter = snapshot.CommandCounter;
            if (!IsActive(snapshot.Command))
            {
                return snapshot;
            }
        }
    }

    private static async Task ObserveCompletionAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // The winning task determines the result; always observe the cancelled peer task.
        }
    }

    private static bool IsActive(Referee.Types.Command command)
    {
        return command is Referee.Types.Command.NormalStart or Referee.Types.Command.ForceStart or
            Referee.Types.Command.DirectFreeBlue or Referee.Types.Command.DirectFreeYellow;
    }

    private static bool IsDirectFree(Referee.Types.Command? command) =>
        command is Referee.Types.Command.DirectFreeBlue or Referee.Types.Command.DirectFreeYellow;

    private static bool IsPreparation(Referee.Types.Command command) =>
        command is Referee.Types.Command.PrepareKickoffYellow or
            Referee.Types.Command.PrepareKickoffBlue;

    private static bool IsBallPlacement(Referee.Types.Command command) =>
        command is Referee.Types.Command.BallPlacementBlue or
            Referee.Types.Command.BallPlacementYellow;

    private static void EnsureNewerSnapshot(
        RefereeCommandSnapshot previous,
        RefereeCommandSnapshot current,
        string transition)
    {
        var newer = previous.PacketTimestamp is { } previousTimestamp &&
            current.PacketTimestamp is { } currentTimestamp
                ? currentTimestamp > previousTimestamp
                : current.CommandCounter > previous.CommandCounter;
        if (!newer)
        {
            throw new InvalidOperationException(
                $"Referee evidence for {transition} was not newer; observed timestamp " +
                $"{current.PacketTimestamp?.ToString() ?? "unavailable"}, counter {current.CommandCounter} after " +
                $"timestamp {previous.PacketTimestamp?.ToString() ?? "unavailable"}, counter {previous.CommandCounter}.");
        }
    }
}
