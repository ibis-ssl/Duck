using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Protobuf;

namespace Duck.Testing.RefereeDriver;

internal sealed record BallPlacementFixtureEvent(
    string Status,
    uint BlueScore,
    uint YellowScore,
    uint CommandCounter,
    long ObservationSequence,
    string? SimulatorContainerId,
    string? RunId,
    string? Reason,
    SimulatorPlacementDispatchEvidence? DispatchEvidence = null,
    bool? RestartProgressionObserved = null,
    string? PlacementKind = null,
    string? PlacementActor = null,
    GameControllerContinuationState? ContinuationAtDecision = null);

internal sealed record BallPlacementModes(bool GoalCenter, bool OfficialPlacement, bool PenaltySetup = false)
{
    internal static BallPlacementModes ExistingHost { get; } = new(true, true, true);
    internal static BallPlacementModes WindowsDefault { get; } = new(true, false, true);
}

internal class BallPlacementFixtureCore(
    RefereeDriverFixture driver,
    Func<CancellationToken, Task<bool>> isCurrentSimulator,
    Func<CancellationToken, Task<bool>> waitForFreshSimulator,
    Func<float, float, CancellationToken, Task> sendBall,
    Func<bool, CancellationToken, Task> sendInitialSetup,
    string? containerId,
    string? runId,
    RefereeCommandSnapshot baselineSnapshot,
    BallPlacementModes modes,
    bool includeOtherFixtures,
    Func<long, CancellationToken, Task<RefereeLifecycleObservation>>? freshBeforeDispatch = null,
    Func<CancellationToken, Task<PenaltyPlacementTrackerBallSample?>>? freshPenaltyTrackerBall = null,
    double? penaltyPlacementRequiredDistanceMeters = null,
    uint? initialTrackerFrameNumber = null,
    double? initialTrackerTimestampSeconds = null)
{
    private static readonly Regex ContinuationIssueMeasurement = new(
        @"(?<![\p{L}\p{N}])[-+]?\d+(?:[.,]\d+)?(?=\s*(?:mm|cm|m)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static byte[] CreateBallPlacementCommand(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y))
            throw new ArgumentOutOfRangeException(nameof(x), "Ball placement coordinates must be finite.");
        return new SimulatorCommand
        {
            Control = new SimulatorControl
            {
                TeleportBall = new TeleportBall
                {
                    X = x,
                    Y = y,
                    Vx = 0,
                    Vy = 0,
                },
            },
        }.ToByteArray();
    }

    private WindowsGoalEpisode? windowsGoal;
    private uint handledBlueScore = baselineSnapshot.BlueScore;
    private uint handledYellowScore = baselineSnapshot.YellowScore;
    private PendingPlacement? pending;
    private RefereeLifecycleObservation? previousObservation;
    private (uint Blue, uint Yellow)? pendingSecondHalfKickoff;
    private readonly HashSet<(uint Blue, uint Yellow, Referee.Types.Stage? Stage)> reportedNotSent = [];
    private readonly HashSet<(uint Counter, Referee.Types.Command Command)> handledOfficialPlacements = [];
    private readonly HashSet<(uint Counter, Referee.Types.Command NextCommand)> handledPenaltySetups = [];

    private readonly HashSet<string> diagnosticContexts = [];

    private void TraceFixture(string point, RefereeLifecycleObservation observation, object? detail = null)
    {
        if (point is "observation" or "pending_confirmation_enter" or "pending_confirmation_return" or
            "confirmation_wait_progression" or "confirmation_identity_enter" or "confirmation_identity_return" or
            "confirmation_control_enter" or "confirmation_control_return")
            return;

        var udp = observation.Udp;
        var api = observation.ApiSnapshot;
        var key = $"{point}:{udp.CommandCounter}:{api?.Command}:{api?.Phase}:{api?.Stage}:{udp.BlueScore}:{udp.YellowScore}:{api?.NextCommand}:{api?.NextCommandForTeam}:{api?.PlacementX}:{api?.PlacementY}:{pending?.Event.CommandCounter}";
        if (!diagnosticContexts.Add(key))
            return;
        try
        {
            Console.WriteLine("MATCH_BALL_FIXTURE " + JsonSerializer.Serialize(new
            {
                Point = point,
                ObservedAtUtc = DateTimeOffset.UtcNow,
                observation.RequestSequence,
                Command = udp.Command.ToString(),
                udp.CommandCounter,
                udp.PacketTimestamp,
                Stage = udp.Stage?.ToString(),
                udp.BlueScore,
                udp.YellowScore,
                NextCommand = udp.NextCommand?.ToString(),
                udp.DesignatedPositionX,
                udp.DesignatedPositionY,
                Api = api,
                Pending = pending?.Event,
                Detail = detail,
            }));
        }
        catch (Exception exception) when (exception is IOException or JsonException or ArgumentException or NotSupportedException)
        {
            // Diagnostic output must not change placement eligibility or stop the match.
        }
    }

    internal List<BallPlacementFixtureEvent> Events { get; } = [];
    internal bool HasUnconfirmedPlacement => pending is not null;

    internal async Task SendInitialOwnHalfSetupAsync(CancellationToken cancellationToken)
    {
        if (!await isCurrentSimulator(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Simulator identity changed before the initial own-half setup.");

        var blueTeamOnPositiveHalf = baselineSnapshot.BlueTeamOnPositiveHalf
            ?? throw new InvalidOperationException(
                "The initial referee STOP packet did not declare which half belongs to the blue team.");

        await sendInitialSetup(blueTeamOnPositiveHalf, cancellationToken).ConfigureAwait(false);

        if (!await waitForFreshSimulator(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Simulator identity changed while sending the initial own-half setup.");

        Events.Add(new("initial_setup_sent_unconfirmed", baselineSnapshot.BlueScore, baselineSnapshot.YellowScore,
            baselineSnapshot.CommandCounter, 0, containerId, runId,
            $"Sent one centered stationary ball and 22 own-half robot teleports using blueTeamOnPositiveHalf={blueTeamOnPositiveHalf}; simulator application is not confirmed by UDP send."));
    }

    internal async Task ObserveAsync(RefereeLifecycleObservation observation, CancellationToken cancellationToken)
    {
        var previous = previousObservation;
        previousObservation = observation;
        TraceFixture("observation", observation);

        if (includeOtherFixtures && previous is not null && IsObservedSecondHalfKickoff(previous, observation))
            pendingSecondHalfKickoff = (observation.Udp.BlueScore, observation.Udp.YellowScore);

        var secondHalfEpisodeStillActive = pendingSecondHalfKickoff is { } kickoffScore &&
            observation.Udp.Stage == Referee.Types.Stage.NormalSecondHalfPre &&
            observation.Udp.BlueScore == kickoffScore.Blue && observation.Udp.YellowScore == kickoffScore.Yellow;
        if (pendingSecondHalfKickoff is not null && !secondHalfEpisodeStillActive)
            pendingSecondHalfKickoff = null;
        var isPendingSecondHalfKickoff = secondHalfEpisodeStillActive &&
            observation.Udp.NextCommand == Referee.Types.Command.PrepareKickoffBlue;

        var udp = observation.Udp;
        // A lingering BALL_PLACEMENT command is not an active request after POST_GAME.
        // Preserve the existing Linux fixture behavior.
        if (!includeOtherFixtures && udp.Stage == Referee.Types.Stage.PostGame)
        {
            windowsGoal = null;
            return;
        }

        // Windows consumes every observed score transition, even if the goal STOP was missed
        // or the controller naturally left it. Only the precise scored STOP episode may send.
        if (!includeOtherFixtures)
        {
            if (udp.BlueScore != handledBlueScore || udp.YellowScore != handledYellowScore)
            {
                var expected = udp.BlueScore > handledBlueScore && udp.YellowScore == handledYellowScore ? "YELLOW" :
                    udp.YellowScore > handledYellowScore && udp.BlueScore == handledBlueScore ? "BLUE" : null;
                windowsGoal = expected is not null && IsWindowsGoalStop(observation, expected)
                    ? new(handledBlueScore, handledYellowScore, udp, expected) : null;
                handledBlueScore = udp.BlueScore;
                handledYellowScore = udp.YellowScore;
            }
            if (windowsGoal is { } goal)
            {
                if (goal.Stop.Stage != udp.Stage || !IsWindowsGoalStop(observation, goal.Team))
                    windowsGoal = null;
                else if (goal.Stop.CommandCounter != udp.CommandCounter || goal.Stop.Command != udp.Command)
                {
                    // A scored HALT may be followed by the controller's adjacent STOP.
                    // Transfer only this observed episode, never an unrelated later STOP.
                    windowsGoal = IsAdjacentScoredHaltToStop(goal.Stop, previous, observation)
                        ? goal with { Stop = udp } : null;
                }
            }
        }

        PendingPlacement? superseded = null;
        if (pending is { } outstanding)
        {
            if (!includeOtherFixtures && IsNewWindowsPenaltyRequest(observation, outstanding))
            {
                ReplacePendingEvent(outstanding, observation, "unconfirmed_closed",
                    "A fresh matching STOP/PENALTY request with a new command counter closed the previous placement; success was not observed.");
                pending = null;
            }
            else
            {
                TraceFixture("pending_confirmation_enter", observation);
                await ConfirmPlacementAsync(observation, outstanding, cancellationToken).ConfigureAwait(false);
                TraceFixture("pending_confirmation_return", observation);
                if (!includeOtherFixtures && pending is not null && IsNewWindowsPlacementContext(observation, outstanding))
                {
                    ReplacePendingEvent(outstanding, observation, "unconfirmed_closed",
                        "A later fresh placement/score/stage context closed the previous placement; success was not observed.");
                    pending = null;
                }
                else if (pending is null || !IsNewOfficialPlacementEpisode(observation, outstanding))
                    return;

                // GC may fail/cancel a placement and select a different restart. A later official
                // request must still pass the full UDP/API/control and simulator-identity checks below.
                // Do not pretend that the earlier placement succeeded.
                if (pending is not null) superseded = outstanding;
            }
        }

        if (udp.BlueScore < handledBlueScore || udp.YellowScore < handledYellowScore)
        {
            handledBlueScore = udp.BlueScore;
            handledYellowScore = udp.YellowScore;
            return;
        }

        var hasScoreIncrease = includeOtherFixtures
            ? udp.BlueScore > handledBlueScore || udp.YellowScore > handledYellowScore
            : windowsGoal is not null;
        var isOfficialPlacement = TryGetPlacementTeam(udp.Command, out var placementTeam);
        string? penaltyTeam = null;
        var isPenaltySetup = (includeOtherFixtures || modes.PenaltySetup) && TryGetPenaltyTeam(udp.NextCommand, out penaltyTeam) &&
            udp.Command == Referee.Types.Command.Stop &&
            udp.Stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf;
        if (!hasScoreIncrease && !isPendingSecondHalfKickoff && !isOfficialPlacement && !isPenaltySetup)
            return;
        if (isOfficialPlacement && handledOfficialPlacements.Contains((udp.CommandCounter, udp.Command)))
            return;
        if (isPenaltySetup && handledPenaltySetups.Contains((udp.CommandCounter, udp.NextCommand!.Value)))
            return;

        var placementKind = isOfficialPlacement ? "official" : isPenaltySetup ? "penalty" :
            isPendingSecondHalfKickoff ? "second_half" : "goal_center";
        if ((isOfficialPlacement && !modes.OfficialPlacement) ||
            (placementKind == "goal_center" && !modes.GoalCenter))
        {
            if (isOfficialPlacement)
                handledOfficialPlacements.Add((udp.CommandCounter, udp.Command));
            else
            {
                handledBlueScore = udp.BlueScore;
                handledYellowScore = udp.YellowScore;
                windowsGoal = null;
            }
            Events.Add(new("disabled", udp.BlueScore, udp.YellowScore, udp.CommandCounter,
                observation.RequestSequence, containerId, runId, "Placement assistance disabled.",
                PlacementKind: placementKind, PlacementActor: "none"));
            return;
        }

        // Keep looking at the same score while the controller settles into its stopped restart context.
        var api = observation.ApiSnapshot;
        var action = await driver.ReadContinuationStateAsync(cancellationToken).ConfigureAwait(false);
        float placementX;
        float placementY;
        string reason;
        string[] penaltyIssueKinds = [];
        string? restartTeam = null;
        var eligible = isOfficialPlacement
            ? IsEligibleOfficialPlacement(udp, api, action, placementTeam!, out placementX, out placementY,
                out restartTeam, out reason)
            : isPenaltySetup
                ? IsEligiblePenaltySetup(udp, api, action, out placementX, out placementY,
                    out penaltyTeam, out penaltyIssueKinds, out reason)
                : IsEligiblePlacement(udp, api, action, windowsGoal?.PreviousBlueScore ?? handledBlueScore,
                    windowsGoal?.PreviousYellowScore ?? handledYellowScore, isPendingSecondHalfKickoff, out placementX, out placementY, out reason);
        // On Windows the scored HALT is evidence of an episode, not authority to place.
        // Wait for the matching STOP even if the API has already advanced to STOP.
        if (!includeOtherFixtures && !isOfficialPlacement && udp.Command != Referee.Types.Command.Stop && eligible)
        {
            eligible = false;
            reason = "Waiting for the scored STOP rather than sending from HALT.";
        }
        if (!eligible)
        {
            if (!includeOtherFixtures && placementKind == "goal_center" && windowsGoal is { } scored &&
                IsNaturallyReady(observation, action, scored.Team))
                windowsGoal = null;
            TraceFixture("not_sent", observation, reason);
            if (reportedNotSent.Add((udp.BlueScore, udp.YellowScore, udp.Stage)))
                Events.Add(new("not_sent", udp.BlueScore, udp.YellowScore, udp.CommandCounter,
                    observation.RequestSequence, containerId, runId, reason,
                    PlacementKind: placementKind, PlacementActor: "none", ContinuationAtDecision: action));
            return;
        }

        bool identityBeforeSend;
        try { identityBeforeSend = await isCurrentSimulator(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception)
        {
            if (!includeOtherFixtures)
                Events.Add(new("identity_unconfirmed_before_send", udp.BlueScore, udp.YellowScore, udp.CommandCounter,
                    observation.RequestSequence, containerId, runId,
                    $"No dispatch: identity check interrupted ({exception.GetType().Name}).",
                    PlacementKind: placementKind, PlacementActor: "none", ContinuationAtDecision: action));
            throw;
        }
        if (!identityBeforeSend)
        {
            if (!includeOtherFixtures || reportedNotSent.Add((udp.BlueScore, udp.YellowScore, udp.Stage)))
                Events.Add(new(includeOtherFixtures ? "not_sent" : "identity_lost_before_send", udp.BlueScore, udp.YellowScore, udp.CommandCounter,
                    observation.RequestSequence, containerId, runId,
                    "Simulator identity changed or is no longer Running.",
                    PlacementKind: placementKind, PlacementActor: "none", ContinuationAtDecision: action));
            if (!includeOtherFixtures)
                throw new InvalidOperationException("Verified simulator placement target identity changed before dispatch.");
            return;
        }

        // Windows reads a fresh aligned referee/API sample after the identity preflight.
        // Never send based on the preflight's earlier stopped context.
        if (!includeOtherFixtures && freshBeforeDispatch is not null)
        {
            var refreshed = await freshBeforeDispatch(observation.RequestSequence, cancellationToken).ConfigureAwait(false);
            var freshUdp = refreshed.Udp;
            var freshApi = refreshed.ApiSnapshot;
            var freshAction = await driver.ReadContinuationStateAsync(cancellationToken).ConfigureAwait(false);
            var freshObservation = refreshed.RequestSequence > observation.RequestSequence &&
                udp.PacketTimestamp is { } before && freshUdp.PacketTimestamp is { } after && after > before;
            var sameEpisode = freshUdp.CommandCounter == udp.CommandCounter && freshUdp.Command == udp.Command &&
                freshUdp.Stage == udp.Stage && freshUdp.BlueScore == udp.BlueScore && freshUdp.YellowScore == udp.YellowScore &&
                freshUdp.NextCommand == udp.NextCommand;
            var sameContext = freshObservation && sameEpisode &&
                freshUdp.Stage != Referee.Types.Stage.PostGame &&
                freshUdp.DesignatedPositionX == udp.DesignatedPositionX &&
                freshUdp.DesignatedPositionY == udp.DesignatedPositionY;
            float freshX = 0, freshY = 0;
            string? freshRestart = null;
            string? freshPenaltyTeam = null;
            string[] freshPenaltyIssueKinds = [];
            var stillEligible = sameContext && (isOfficialPlacement
                ? IsEligibleOfficialPlacement(freshUdp, freshApi, freshAction, placementTeam!, out freshX, out freshY,
                    out freshRestart, out _)
                : isPenaltySetup
                    ? IsEligiblePenaltySetup(freshUdp, freshApi, freshAction, out freshX, out freshY,
                        out freshPenaltyTeam, out freshPenaltyIssueKinds, out _)
                    : IsEligiblePlacement(freshUdp, freshApi, freshAction, windowsGoal?.PreviousBlueScore ?? handledBlueScore,
                        windowsGoal?.PreviousYellowScore ?? handledYellowScore, false, out freshX, out freshY, out _));
            if (!stillEligible || freshX != placementX || freshY != placementY ||
                (isOfficialPlacement && freshRestart != restartTeam) ||
                (isPenaltySetup && (freshPenaltyTeam != penaltyTeam ||
                    !freshPenaltyIssueKinds.SequenceEqual(penaltyIssueKinds, StringComparer.Ordinal))))
            {
                Events.Add(new("stale_before_send", udp.BlueScore, udp.YellowScore, udp.CommandCounter,
                    refreshed.RequestSequence, containerId, runId,
                    "No dispatch: referee context or placement eligibility changed during preflight.",
                    PlacementKind: placementKind, PlacementActor: "none", ContinuationAtDecision: freshAction));
                if (!sameContext || (placementKind == "goal_center" && windowsGoal is { } scored &&
                    IsNaturallyReady(refreshed, freshAction, scored.Team)))
                    windowsGoal = null;
                // An updated designated position in the same official episode is not a
                // dispatched request. Re-evaluate it from the next fresh observation;
                // only proven progression retires an unsent episode. Actual sends still
                // consume the command key below, including subsequent target changes.
                if (freshObservation && !sameEpisode && isOfficialPlacement)
                    handledOfficialPlacements.Add((udp.CommandCounter, udp.Command));
                return;
            }
            observation = refreshed;
            udp = freshUdp;
            api = freshApi;
            action = freshAction;
        }

        // Independently sample the selected Tracker after the matched UDP/API preflight. This
        // catches a stale distance blocker when the ball has already reached the target; it
        // does not claim that Game Controller WebSocket outputs share an atomic revision.
        if (!includeOtherFixtures && isPenaltySetup)
        {
            var trackerBall = freshPenaltyTrackerBall is null
                ? null
                : await freshPenaltyTrackerBall(cancellationToken).ConfigureAwait(false);
            if (!IsFreshPenaltyTrackerBall(trackerBall, action, placementX, placementY,
                penaltyPlacementRequiredDistanceMeters, initialTrackerFrameNumber,
                initialTrackerTimestampSeconds, DateTimeOffset.UtcNow))
            {
                Events.Add(new("stale_before_send", udp.BlueScore, udp.YellowScore, udp.CommandCounter,
                    observation.RequestSequence, containerId, runId,
                    "No dispatch: a fresh frame from the Game Controller-selected Tracker did not confirm that the ball remains beyond its configured penalty placement distance.",
                    PlacementKind: placementKind, PlacementActor: "none", ContinuationAtDecision: action));
                return;
            }

            // Reading Tracker can block while a relay frame arrives. Re-observe the
            // referee/API context and the GC-selected source after that wait, then make
            // sure the frame still belongs to the same STOP/PENALTY request and selected
            // source. The WebSocket's split state outputs still are not an atomic snapshot.
            var afterBall = freshBeforeDispatch is null
                ? null
                : await freshBeforeDispatch(observation.RequestSequence, cancellationToken).ConfigureAwait(false);
            var afterBallAction = await driver.ReadSettledContinuationStateAsync(cancellationToken).ConfigureAwait(false);
            var settledRequestSequence = afterBall?.RequestSequence;
            if (afterBall is not null && freshBeforeDispatch is not null)
            {
                // A new referee/API observation may arrive while the bounded WebSocket
                // settling read is in progress. Sample the matched pair once more after
                // that read so a command that advanced during the quiet window cannot
                // authorize the old STOP request.
                afterBall = await freshBeforeDispatch(settledRequestSequence!.Value, cancellationToken)
                    .ConfigureAwait(false);
            }
            var afterBallUdp = afterBall?.Udp;
            var afterBallIsFresh = afterBall is not null &&
                settledRequestSequence is { } previousSettledSequence &&
                afterBall.RequestSequence > previousSettledSequence &&
                udp.PacketTimestamp is { } previousPacketTimestamp &&
                afterBallUdp!.PacketTimestamp is { } afterBallPacketTimestamp &&
                afterBallPacketTimestamp >= previousPacketTimestamp;
            var afterBallSameRequest = afterBallIsFresh &&
                afterBallUdp!.CommandCounter == udp.CommandCounter &&
                afterBallUdp.Command == Referee.Types.Command.Stop &&
                afterBallUdp.Stage == udp.Stage &&
                afterBallUdp.BlueScore == udp.BlueScore &&
                afterBallUdp.YellowScore == udp.YellowScore &&
                afterBallUdp.NextCommand == udp.NextCommand &&
                afterBallUdp.DesignatedPositionX == udp.DesignatedPositionX &&
                afterBallUdp.DesignatedPositionY == udp.DesignatedPositionY;
            var afterBallEligible = afterBallSameRequest && afterBallAction is { } currentAction &&
                afterBall!.ApiSnapshot is { } afterBallApi &&
                IsEligiblePenaltySetup(afterBallUdp!, afterBallApi, currentAction,
                    out var afterBallX, out var afterBallY, out var afterBallTeam, out var afterBallIssues, out _) &&
                afterBallX == placementX && afterBallY == placementY && afterBallTeam == penaltyTeam &&
                afterBallIssues.SequenceEqual(penaltyIssueKinds, StringComparer.Ordinal) &&
                trackerBall is { } currentTrackerBall &&
                currentTrackerBall.Uuid == currentAction.SelectedTrackerUuid &&
                currentTrackerBall.SourceName == currentAction.SelectedTrackerSourceName &&
                IsFreshPenaltyTrackerBall(currentTrackerBall, currentAction, placementX, placementY,
                    penaltyPlacementRequiredDistanceMeters, initialTrackerFrameNumber,
                    initialTrackerTimestampSeconds, DateTimeOffset.UtcNow);
            if (!afterBallEligible)
            {
                Events.Add(new("stale_before_send", udp.BlueScore, udp.YellowScore, udp.CommandCounter,
                    afterBall?.RequestSequence ?? observation.RequestSequence, containerId, runId,
                    "No dispatch: the selected Tracker frame or STOP/PENALTY context changed while waiting for ball evidence.",
                    PlacementKind: placementKind, PlacementActor: "none", ContinuationAtDecision: afterBallAction));
                return;
            }
            observation = afterBall!;
            udp = afterBallUdp!;
            api = observation.ApiSnapshot;
            action = afterBallAction;
        }
        cancellationToken.ThrowIfCancellationRequested();

        handledBlueScore = udp.BlueScore;
        handledYellowScore = udp.YellowScore;
        pendingSecondHalfKickoff = null;
        windowsGoal = null;
        if (isOfficialPlacement)
            handledOfficialPlacements.Add((udp.CommandCounter, udp.Command));
        if (isPenaltySetup)
            handledPenaltySetups.Add((udp.CommandCounter, udp.NextCommand!.Value));
        TraceFixture("placement_send_enter", observation, new { X = placementX, Y = placementY });
        var sendStartedAtUtc = DateTimeOffset.UtcNow;
        DateTimeOffset? sendCompletedAtUtc = null;
        var dispatch = new SimulatorPlacementDispatchEvidence(
            runId, observation.RequestSequence, sendStartedAtUtc, null,
            udp.Command.ToString(), udp.CommandCounter, udp.PacketTimestamp, udp.Stage?.ToString(),
            udp.NextCommand?.ToString(), udp.BlueScore, udp.YellowScore,
            api!.Command.ToString(), api.Phase.ToString(), api.Stage, api.NextCommand, api.NextCommandForTeam,
            api.CommandForTeam, api.BlueScore, api.YellowScore, placementX, placementY);
        var started = new BallPlacementFixtureEvent("send_started", udp.BlueScore, udp.YellowScore,
            udp.CommandCounter, observation.RequestSequence, containerId, runId, "Ball-only dispatch started.",
            dispatch, PlacementKind: placementKind, PlacementActor: "simulator_fixture", ContinuationAtDecision: action);
        var dispatchIndex = Events.Count;
        if (!includeOtherFixtures) Events.Add(started);
        try
        {
            await sendBall(placementX, placementY, cancellationToken).ConfigureAwait(false);
            sendCompletedAtUtc = DateTimeOffset.UtcNow;
            TraceFixture("placement_send_return", observation, new { X = placementX, Y = placementY });
            if (!includeOtherFixtures) Events[dispatchIndex] = started with
            {
                Status = "sent_unconfirmed",
                Reason = "Local send completed; delivery and simulator identity after send are not yet confirmed.",
                DispatchEvidence = dispatch with { SendCompletedAtUtc = sendCompletedAtUtc },
            };
        }
        catch (Exception exception)
        {
            if (!includeOtherFixtures) Events[dispatchIndex] = started with
            {
                Status = "send_outcome_unknown",
                Reason = $"Dispatch interrupted ({exception.GetType().Name}); application is not established.",
            };
            throw;
        }
        bool current;
        try { current = await isCurrentSimulator(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception)
        {
            if (!includeOtherFixtures) Events[dispatchIndex] = Events[dispatchIndex] with
            {
                Status = "identity_unconfirmed",
                Reason = $"Local send completed, post-send identity could not be checked ({exception.GetType().Name}).",
            };
            throw;
        }
        if (!current)
        {
            if (!includeOtherFixtures) Events[dispatchIndex] = Events[dispatchIndex] with
            {
                Status = "identity_lost",
                Reason = "Local send completed, but verified simulator/transfer namespace identity changed.",
            };
            throw new InvalidOperationException("Simulator identity changed while sending the official ball-placement fixture.");
        }

        if (superseded is not null)
        {
            var index = Events.FindLastIndex(item => item.Status == "sent_unconfirmed" &&
                item.CommandCounter == superseded.Event.CommandCounter);
            if (index >= 0)
                Events[index] = superseded.Event with
                {
                    Status = "superseded",
                    ObservationSequence = observation.RequestSequence,
                    Reason = "A newer fresh matched official placement replaced the earlier unconfirmed episode; earlier placement success is not established.",
                };
            TraceFixture("placement_superseded", observation);
        }

        var sent = new BallPlacementFixtureEvent("sent_unconfirmed", udp.BlueScore, udp.YellowScore,
            udp.CommandCounter, observation.RequestSequence, containerId,
            runId,
            $"Sent ball-only TeleportBall({placementX.ToString(CultureInfo.InvariantCulture)},{placementY.ToString(CultureInfo.InvariantCulture)}) on simulator SSL control port 10300.",
            dispatch with { SendCompletedAtUtc = sendCompletedAtUtc }, PlacementKind: placementKind,
            PlacementActor: "simulator_fixture", ContinuationAtDecision: action);
        if (includeOtherFixtures) Events.Add(sent);
        else Events[dispatchIndex] = sent;
        pending = new(sent, observation.ApiSnapshot, observation.RequestSequence, placementX, placementY,
            isOfficialPlacement ? placementTeam : null,
            isPenaltySetup ? penaltyTeam : restartTeam, udp.PacketTimestamp, isPenaltySetup);
    }

    private static bool IsFreshPenaltyTrackerBall(
        PenaltyPlacementTrackerBallSample? sample,
        GameControllerContinuationState? continuation,
        float placementX,
        float placementY,
        double? requiredDistanceMeters,
        uint? initialFrameNumber,
        double? initialTimestampSeconds,
        DateTimeOffset now)
    {
        if (sample is null || continuation?.SelectedTrackerUuid is not { Length: > 0 } selectedUuid ||
            continuation.SelectedTrackerSourceName is not { Length: > 0 } selectedSource ||
            sample.Uuid != selectedUuid || sample.SourceName != selectedSource ||
            sample.FrameNumber is not { } frameNumber || initialFrameNumber is not { } baselineFrame ||
            frameNumber <= baselineFrame || sample.TimestampSeconds is not { } timestamp ||
            !double.IsFinite(timestamp) || initialTimestampSeconds is not { } baselineTimestamp ||
            timestamp <= baselineTimestamp || sample.X is not { } ballX || sample.Y is not { } ballY ||
            !float.IsFinite(ballX) || !float.IsFinite(ballY) ||
            requiredDistanceMeters is not { } requiredDistance || !double.IsFinite(requiredDistance) ||
            requiredDistance <= 0 || !float.IsFinite(placementX) || !float.IsFinite(placementY))
            return false;

        var age = now - sample.ReceivedAtUtc;
        if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(2))
            return false;

        // The UDP receive timestamp alone does not make Tracker data fresh: producers can
        // retransmit a newly received frame whose own Unix timestamp is stale. The GC drops
        // an active Tracker source after one second, so require the Tracker timestamp to be
        // comparable to both this datagram's UTC receive time and the current UTC send
        // decision within that same source lifetime.
        var receivedAtUnixSeconds = sample.ReceivedAtUtc.ToUnixTimeMilliseconds() / 1000d;
        var nowUnixSeconds = now.ToUnixTimeMilliseconds() / 1000d;
        if (Math.Abs(receivedAtUnixSeconds - timestamp) > 1d || Math.Abs(nowUnixSeconds - timestamp) > 1d ||
            sample.Visibility is not { } visibility || !float.IsFinite(visibility) || visibility <= 0)
            return false;

        var distance = Math.Sqrt(Math.Pow((double)ballX - placementX, 2) +
            Math.Pow((double)ballY - placementY, 2));
        return double.IsFinite(distance) && distance > requiredDistance;
    }

    private sealed record WindowsGoalEpisode(uint PreviousBlueScore, uint PreviousYellowScore,
        RefereeCommandSnapshot Stop, string Team);

    private static bool IsWindowsGoalStop(RefereeLifecycleObservation observation, string team)
    {
        var udp = observation.Udp;
        return udp.Stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf &&
            udp.Command is Referee.Types.Command.Stop or Referee.Types.Command.Halt &&
            udp.NextCommand == (team == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow);
    }

    internal static bool IsAdjacentScoredHaltToStop(RefereeCommandSnapshot halt,
        RefereeLifecycleObservation? previous, RefereeLifecycleObservation current)
    {
        var stop = current.Udp;
        return previous is { } prior && prior.RequestSequence < current.RequestSequence &&
            halt.Command == Referee.Types.Command.Halt && stop.Command == Referee.Types.Command.Stop &&
            halt.CommandCounter < uint.MaxValue && stop.CommandCounter == halt.CommandCounter + 1 &&
            prior.Udp.Command == Referee.Types.Command.Halt && prior.Udp.CommandCounter == halt.CommandCounter &&
            prior.Udp.Stage == halt.Stage && stop.Stage == halt.Stage &&
            prior.Udp.BlueScore == halt.BlueScore && prior.Udp.YellowScore == halt.YellowScore &&
            stop.BlueScore == halt.BlueScore && stop.YellowScore == halt.YellowScore &&
            prior.Udp.NextCommand == halt.NextCommand && stop.NextCommand == halt.NextCommand &&
            halt.PacketTimestamp is { } first && prior.Udp.PacketTimestamp is { } latest &&
            stop.PacketTimestamp is { } after && latest >= first && after > latest;
    }

    private static bool IsNaturallyReady(RefereeLifecycleObservation observation, GameControllerContinuationState? state, string team) =>
        observation.Udp.Command == Referee.Types.Command.Stop &&
        observation.ApiSnapshot?.Command == GameControllerCommandKind.Stop &&
        state is { Command: "Stop", Phase: "Stop", NextCommand: "KICKOFF" } &&
        state.Stage == observation.ApiSnapshot?.Stage && state.NextCommandForTeam == team &&
        state.BlueScore == observation.Udp.BlueScore && state.YellowScore == observation.Udp.YellowScore &&
        state.ContinueActions.Any(action => action.Type == "NEXT_COMMAND" && action.ForTeam == team &&
            action.State is "READY_AUTO" or "READY_MANUAL" && !action.HasContinuationIssues);

    private static bool IsNewWindowsPlacementContext(RefereeLifecycleObservation observation, PendingPlacement outstanding)
    {
        var udp = observation.Udp;
        var api = observation.ApiSnapshot;
        return observation.RequestSequence > outstanding.RequestSequence &&
            udp.CommandCounter > outstanding.Event.CommandCounter &&
            outstanding.PacketTimestamp is { } before && udp.PacketTimestamp is { } after && after > before &&
            api is not null && GameControllerStateMapping.MatchesUdpCommand(api, udp) &&
            GameControllerStateMapping.TryParseStage(api.Stage, out var stage) && stage == udp.Stage &&
            api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore &&
            (IsNewWindowsPenaltyRequest(observation, outstanding) ||
                udp.BlueScore != outstanding.Event.BlueScore || udp.YellowScore != outstanding.Event.YellowScore ||
                api.Stage != outstanding.ApiSnapshot?.Stage ||
                (outstanding.PlacementTeam is null && TryGetPlacementTeam(udp.Command, out _)));
    }

    private static bool IsNewWindowsPenaltyRequest(
        RefereeLifecycleObservation observation, PendingPlacement outstanding)
    {
        var udp = observation.Udp;
        var api = observation.ApiSnapshot;
        if (observation.RequestSequence <= outstanding.RequestSequence ||
            udp.CommandCounter <= outstanding.Event.CommandCounter ||
            outstanding.PacketTimestamp is not { } before || udp.PacketTimestamp is not { } after || after <= before ||
            udp.Command != Referee.Types.Command.Stop ||
            outstanding.ApiSnapshot is not { } previousApi ||
            !GameControllerStateMapping.TryParseStage(previousApi.Stage, out var previousStage) ||
            udp.Stage != previousStage ||
            udp.BlueScore != outstanding.Event.BlueScore || udp.YellowScore != outstanding.Event.YellowScore ||
            !TryGetPenaltyTeam(udp.NextCommand, out var penaltyTeam) ||
            api is null || api.Command != GameControllerCommandKind.Stop || api.Phase != GameControllerMatchPhase.Stop ||
            !GameControllerStateMapping.MatchesUdpCommand(api, udp) ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) || apiStage != udp.Stage ||
            api.CommandForTeam is not (null or "UNKNOWN") || api.PhaseForTeam is not (null or "UNKNOWN") ||
            api.NextCommand != "PENALTY" || api.NextCommandForTeam != penaltyTeam ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            udp.DesignatedPositionX is not { } udpX || udp.DesignatedPositionY is not { } udpY ||
            api.PlacementX is not { } apiX || api.PlacementY is not { } apiY ||
            !float.IsFinite(udpX) || !float.IsFinite(udpY) || !float.IsFinite(apiX) || !float.IsFinite(apiY) ||
            Math.Abs(apiX - udpX / 1000f) > 0.001f || Math.Abs(apiY - udpY / 1000f) > 0.001f)
            return false;

        return true;
    }

    private void ReplacePendingEvent(PendingPlacement outstanding, RefereeLifecycleObservation observation,
        string status, string reason)
    {
        var index = Events.FindLastIndex(item => item.Status == "sent_unconfirmed" &&
            item.CommandCounter == outstanding.Event.CommandCounter);
        if (index >= 0) Events[index] = outstanding.Event with
        {
            Status = status, ObservationSequence = observation.RequestSequence, Reason = reason,
        };
    }

    internal static bool IsEligibleGoalPlacement(
        RefereeCommandSnapshot udp,
        GameControllerMatchSnapshot? api,
        GameControllerContinuationState? continuation,
        uint previousBlueScore,
        uint previousYellowScore,
        out string reason) =>
        IsEligiblePlacement(udp, api, continuation, previousBlueScore, previousYellowScore,
            observedSecondHalfKickoff: false, out reason);

    internal static bool IsEligiblePlacement(
        RefereeCommandSnapshot udp,
        GameControllerMatchSnapshot? api,
        GameControllerContinuationState? continuation,
        uint previousBlueScore,
        uint previousYellowScore,
        bool observedSecondHalfKickoff,
        out string reason) =>
        IsEligiblePlacement(udp, api, continuation, previousBlueScore, previousYellowScore,
            observedSecondHalfKickoff, out _, out _, out reason);

    internal static bool IsEligiblePlacement(
        RefereeCommandSnapshot udp,
        GameControllerMatchSnapshot? api,
        GameControllerContinuationState? continuation,
        uint previousBlueScore,
        uint previousYellowScore,
        bool observedSecondHalfKickoff,
        out float placementX,
        out float placementY,
        out string reason)
    {
        placementX = 0;
        placementY = 0;
        var blueIncreased = udp.BlueScore > previousBlueScore;
        var yellowIncreased = udp.YellowScore > previousYellowScore;
        var unchangedScore = udp.BlueScore == previousBlueScore && udp.YellowScore == previousYellowScore;
        if ((!blueIncreased && !yellowIncreased && !(observedSecondHalfKickoff && unchangedScore)) ||
            (blueIncreased && yellowIncreased) || udp.BlueScore < previousBlueScore || udp.YellowScore < previousYellowScore)
        {
            reason = "No accepted score increase or observed score-invariant second-half kickoff is present.";
            return false;
        }

        if (observedSecondHalfKickoff &&
            (udp.Stage != Referee.Types.Stage.NormalSecondHalfPre ||
             udp.NextCommand != Referee.Types.Command.PrepareKickoffBlue))
        {
            reason = "The score-invariant placement is not the observed normal second-half BLUE kickoff.";
            return false;
        }

        if (udp.Command is not (Referee.Types.Command.Stop or Referee.Types.Command.Halt) ||
            udp.NextCommand is not (Referee.Types.Command.PrepareKickoffBlue or Referee.Types.Command.PrepareKickoffYellow))
        {
            reason = "Score changed without a stopped referee state and next kickoff command.";
            return false;
        }

        var expectedTeam = udp.NextCommand == Referee.Types.Command.PrepareKickoffYellow ? "YELLOW" : "BLUE";
        if (api is null || api.Command != GameControllerCommandKind.Stop || api.Phase != GameControllerMatchPhase.Stop ||
            api.NextCommand != "KICKOFF" || api.NextCommandForTeam != expectedTeam ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) || udp.Stage != apiStage ||
            (observedSecondHalfKickoff && api.Stage != "NORMAL_SECOND_HALF_PRE") ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            api.PlacementX is not { } x || api.PlacementY is not { } y || !float.IsFinite(x) || !float.IsFinite(y) || Math.Abs(x) > 0.001f || Math.Abs(y) > 0.001f)
        {
            reason = "Fresh UDP and Game Controller API do not agree on the stopped center-kickoff state.";
            return false;
        }

        if (continuation is null || continuation.Command != nameof(GameControllerCommandKind.Stop) ||
            continuation.Phase != nameof(GameControllerMatchPhase.Stop) ||
            continuation.Stage != api.Stage ||
            continuation.NextCommand != api.NextCommand || continuation.NextCommandForTeam != expectedTeam ||
            continuation.BlueScore != udp.BlueScore || continuation.YellowScore != udp.YellowScore ||
            continuation.PlacementX is not { } continuationX || continuation.PlacementY is not { } continuationY ||
            !float.IsFinite(continuationX) || !float.IsFinite(continuationY) ||
            Math.Abs(continuationX - x) > 0.001f || Math.Abs(continuationY - y) > 0.001f)
        {
            reason = "A fresh control API read did not match the current UDP/API kickoff snapshot.";
            return false;
        }

        var next = continuation.ContinueActions.SingleOrDefault(action =>
            action.Type == "NEXT_COMMAND" && action.ForTeam == expectedTeam);
        if (next is null || next.State != "BLOCKED" ||
            next.ContinuationIssues is not { } issues ||
            !issues.Any(issue => issue.Contains("away from placement pos", StringComparison.OrdinalIgnoreCase)))
        {
            reason = "GC NEXT_COMMAND is not blocked specifically because the ball is away from placement position.";
            return false;
        }

        reason = observedSecondHalfKickoff
            ? "Observed NORMAL_HALF_TIME to NORMAL_SECOND_HALF_PRE transition; current BLUE kickoff is blocked by ball-placement distance."
            : "Accepted score increment; current STOP/KICKOFF state is blocked by ball-placement distance.";
        return true;
    }

    internal static bool IsEligibleOfficialPlacement(
        RefereeCommandSnapshot udp,
        GameControllerMatchSnapshot? api,
        GameControllerContinuationState? continuation,
        string expectedTeam,
        out float placementX,
        out float placementY,
        out string? expectedRestartTeam,
        out string reason)
    {
        placementX = 0;
        placementY = 0;
        expectedRestartTeam = null;
        if (!TryGetPlacementTeam(udp.Command, out var udpTeam) || udpTeam != expectedTeam ||
            api is null || api.Command != GameControllerCommandKind.BallPlacement ||
            api.Phase != GameControllerMatchPhase.BallPlacement || api.CommandForTeam != expectedTeam ||
            api.PhaseForTeam != expectedTeam ||
            !GameControllerStateMapping.MatchesUdpCommand(api, udp) ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) || udp.Stage != apiStage ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            !((api.NextCommand == "DIRECT" && api.NextCommandForTeam is "BLUE" or "YELLOW" &&
                udp.NextCommand == (api.NextCommandForTeam == "BLUE"
                    ? Referee.Types.Command.DirectFreeBlue : Referee.Types.Command.DirectFreeYellow)) ||
              (api.NextCommand == "FORCE_START" && api.NextCommandForTeam == "UNKNOWN" &&
                udp.NextCommand == Referee.Types.Command.ForceStart)) ||
            udp.DesignatedPositionX is not { } udpX || udp.DesignatedPositionY is not { } udpY ||
            api.PlacementX is not { } apiX || api.PlacementY is not { } apiY ||
            !float.IsFinite(udpX) || !float.IsFinite(udpY) || !float.IsFinite(apiX) || !float.IsFinite(apiY) ||
            Math.Abs(apiX - udpX / 1000f) > 0.001f || Math.Abs(apiY - udpY / 1000f) > 0.001f)
        {
            reason = "Fresh UDP and Game Controller API do not agree on the official team and designated ball-placement position.";
            return false;
        }

        if (continuation is null || continuation.Command != nameof(GameControllerCommandKind.BallPlacement) ||
            continuation.Phase != nameof(GameControllerMatchPhase.BallPlacement) ||
            continuation.Stage != api.Stage || continuation.NextCommand != api.NextCommand ||
            continuation.NextCommandForTeam != api.NextCommandForTeam ||
            continuation.BlueScore != udp.BlueScore || continuation.YellowScore != udp.YellowScore ||
            continuation.PlacementX is not { } continuationX || continuation.PlacementY is not { } continuationY ||
            Math.Abs(continuationX - apiX) > 0.001f || Math.Abs(continuationY - apiY) > 0.001f)
        {
            reason = "A fresh control API read did not match the current UDP/API designated placement.";
            return false;
        }

        placementX = apiX;
        placementY = apiY;
        expectedRestartTeam = api.NextCommandForTeam;
        reason = $"Fresh official {expectedTeam} BALL_PLACEMENT designated position matches the current GC state.";
        return true;
    }

    internal static bool IsEligiblePenaltySetup(
        RefereeCommandSnapshot udp,
        GameControllerMatchSnapshot? api,
        GameControllerContinuationState? continuation,
        out float placementX,
        out float placementY,
        out string? penaltyTeam,
        out string[] continuationIssueKinds,
        out string reason)
    {
        placementX = 0;
        placementY = 0;
        penaltyTeam = null;
        continuationIssueKinds = [];
        if (udp.Command != Referee.Types.Command.Stop ||
            udp.Stage is not (Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf) ||
            !TryGetPenaltyTeam(udp.NextCommand, out penaltyTeam) ||
            api is null || api.Command != GameControllerCommandKind.Stop || api.Phase != GameControllerMatchPhase.Stop ||
            !GameControllerStateMapping.MatchesUdpCommand(api, udp) ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) || apiStage != udp.Stage ||
            api.CommandForTeam is not (null or "UNKNOWN") || api.PhaseForTeam is not (null or "UNKNOWN") ||
            api.NextCommand != "PENALTY" || api.NextCommandForTeam != penaltyTeam ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            udp.DesignatedPositionX is not { } udpX || udp.DesignatedPositionY is not { } udpY ||
            api.PlacementX is not { } apiX || api.PlacementY is not { } apiY ||
            !float.IsFinite(udpX) || !float.IsFinite(udpY) || !float.IsFinite(apiX) || !float.IsFinite(apiY) ||
            Math.Abs(apiX - udpX / 1000f) > 0.001f || Math.Abs(apiY - udpY / 1000f) > 0.001f)
        {
            reason = "Fresh UDP and Game Controller API do not agree on the stopped penalty team and official target.";
            return false;
        }

        if (continuation is null || continuation.Command != nameof(GameControllerCommandKind.Stop) ||
            continuation.Phase != nameof(GameControllerMatchPhase.Stop) || continuation.Stage != api.Stage ||
            continuation.NextCommand != "PENALTY" || continuation.NextCommandForTeam != penaltyTeam ||
            continuation.BlueScore != udp.BlueScore || continuation.YellowScore != udp.YellowScore ||
            continuation.PlacementX is not { } continuationX || continuation.PlacementY is not { } continuationY ||
            Math.Abs(continuationX - apiX) > 0.001f || Math.Abs(continuationY - apiY) > 0.001f)
        {
            reason = "A fresh control API read did not match the current UDP/API penalty target.";
            return false;
        }

        if (!TryGetPenaltyContinuationIssueKinds(continuation, penaltyTeam!, out continuationIssueKinds))
        {
            reason = "GC NEXT_COMMAND is not blocked because the ball is away from the official penalty target.";
            return false;
        }

        placementX = apiX;
        placementY = apiY;
        reason = $"Fresh STOP/NEXT_PENALTY/{penaltyTeam} target matches UDP millimeters and GC API meters; NEXT_COMMAND is distance-blocked.";
        return true;
    }

    private static bool TryGetPenaltyContinuationIssueKinds(
        GameControllerContinuationState continuation, string expectedTeam, out string[] issueKinds)
    {
        issueKinds = [];
        var next = continuation.ContinueActions.SingleOrDefault(action =>
            action.Type == "NEXT_COMMAND" && action.ForTeam == expectedTeam);
        if (next is not { State: "BLOCKED", HasContinuationIssues: true } ||
            next.ContinuationIssues is not { } issues ||
            !issues.Any(issue => issue.Contains("away from placement pos", StringComparison.OrdinalIgnoreCase)))
            return false;

        issueKinds = issues.Select(GetPenaltyContinuationIssueKind)
            .OrderBy(kind => kind, StringComparer.Ordinal).ToArray();
        return issueKinds.Contains("ball-away-from-placement-pos", StringComparer.Ordinal);
    }

    private static string GetPenaltyContinuationIssueKind(string issue)
    {
        var normalized = ContinuationIssueMeasurement.Replace(issue, "#").Trim().ToLowerInvariant();
        normalized = Regex.Replace(normalized, @"\s+", " ", RegexOptions.CultureInvariant);
        return normalized.StartsWith("ball is ", StringComparison.Ordinal) &&
            normalized.EndsWith("away from placement pos", StringComparison.Ordinal)
            ? "ball-away-from-placement-pos"
            : normalized;
    }

    private static bool TryGetPenaltyTeam(Referee.Types.Command? command, out string? team)
    {
        team = command switch
        {
            Referee.Types.Command.PreparePenaltyBlue => "BLUE",
            Referee.Types.Command.PreparePenaltyYellow => "YELLOW",
            _ => null,
        };
        return team is not null;
    }
    private static bool TryGetPlacementTeam(Referee.Types.Command command, out string? team)
    {
        team = command switch
        {
            Referee.Types.Command.BallPlacementBlue => "BLUE",
            Referee.Types.Command.BallPlacementYellow => "YELLOW",
            _ => null,
        };
        return team is not null;
    }

    internal static bool IsObservedSecondHalfKickoff(
        RefereeLifecycleObservation previous,
        RefereeLifecycleObservation current) =>
        current.RequestSequence > previous.RequestSequence &&
        previous.Udp.PacketTimestamp is { } previousPacketTimestamp &&
        current.Udp.PacketTimestamp is { } currentPacketTimestamp &&
        currentPacketTimestamp > previousPacketTimestamp &&
        previous.ApiSnapshot is { Stage: "NORMAL_HALF_TIME" } previousApi &&
        current.ApiSnapshot is { Stage: "NORMAL_SECOND_HALF_PRE" } currentApi &&
        previous.Udp.Stage == Referee.Types.Stage.NormalHalfTime &&
        current.Udp.Stage == Referee.Types.Stage.NormalSecondHalfPre &&
        previous.Udp.BlueScore == current.Udp.BlueScore &&
        previous.Udp.YellowScore == current.Udp.YellowScore &&
        previousApi.BlueScore == previous.Udp.BlueScore &&
        previousApi.YellowScore == previous.Udp.YellowScore &&
        currentApi.BlueScore == current.Udp.BlueScore &&
        currentApi.YellowScore == current.Udp.YellowScore;

    private static bool IsNewOfficialPlacementEpisode(
        RefereeLifecycleObservation observation, PendingPlacement outstanding) =>
        outstanding.PlacementTeam is not null && !outstanding.IsPenaltySetup &&
        observation.RequestSequence > outstanding.RequestSequence &&
        observation.Udp.CommandCounter > outstanding.Event.CommandCounter &&
        outstanding.PacketTimestamp is { } before &&
        observation.Udp.PacketTimestamp is { } after && after > before &&
        TryGetPlacementTeam(observation.Udp.Command, out _) &&
        GameControllerStateMapping.TryParseStage(outstanding.ApiSnapshot?.Stage, out var expectedStage) &&
        observation.Udp.Stage == expectedStage &&
        observation.ApiSnapshot?.Stage == outstanding.ApiSnapshot?.Stage &&
        observation.Udp.BlueScore == outstanding.Event.BlueScore &&
        observation.Udp.YellowScore == outstanding.Event.YellowScore;

    private async Task ConfirmPlacementAsync(
        RefereeLifecycleObservation observation,
        PendingPlacement outstanding,
        CancellationToken cancellationToken)
    {
        var advancesKickoffStage = observation.ApiSnapshot is { } currentApi &&
            IsExpectedKickoffStageAdvance(outstanding, currentApi, observation.Udp);
        if (observation.RequestSequence <= outstanding.RequestSequence ||
            observation.ApiSnapshot is not { } api ||
            api.BlueScore != outstanding.Event.BlueScore || api.YellowScore != outstanding.Event.YellowScore ||
            (api.Stage != outstanding.ApiSnapshot?.Stage && !advancesKickoffStage) ||
            !GameControllerStateMapping.MatchesUdpCommand(api, observation.Udp))
        {
            TraceFixture("confirmation_context_mismatch", observation);
            return;
        }

        var expectedTeam = outstanding.RestartTeam ?? outstanding.ApiSnapshot?.NextCommandForTeam;
        var neutralOfficialRestart = outstanding.PlacementTeam is not null && !outstanding.IsPenaltySetup &&
            outstanding.ApiSnapshot?.NextCommand == "FORCE_START" && expectedTeam == "UNKNOWN";
        if ((expectedTeam is not ("BLUE" or "YELLOW") && !neutralOfficialRestart) ||
            observation.Udp.BlueScore != outstanding.Event.BlueScore ||
            observation.Udp.YellowScore != outstanding.Event.YellowScore ||
            !GameControllerStateMapping.TryParseStage(outstanding.ApiSnapshot?.Stage, out var expectedStage) ||
            (observation.Udp.Stage != expectedStage && !advancesKickoffStage))
        {
            TraceFixture("confirmation_team_stage_mismatch", observation);
            return;
        }

        var legacyKickoffPlacement = outstanding.RestartTeam is null;
        var stoppedPlacement = legacyKickoffPlacement && api.Command == GameControllerCommandKind.Stop &&
            api.Phase == GameControllerMatchPhase.Stop &&
            api.NextCommand == outstanding.ApiSnapshot?.NextCommand &&
            api.NextCommandForTeam == expectedTeam &&
            api.PlacementX is { } placementX && api.PlacementY is { } placementY &&
            Math.Abs(placementX) <= 0.001f && Math.Abs(placementY) <= 0.001f &&
            observation.Udp.Command is Referee.Types.Command.Stop or Referee.Types.Command.Halt &&
            observation.Udp.NextCommand == (expectedTeam == "YELLOW"
                ? Referee.Types.Command.PrepareKickoffYellow
                : Referee.Types.Command.PrepareKickoffBlue);

        var stoppedPenaltyPlacement = outstanding.IsPenaltySetup &&
            (includeOtherFixtures || observation.Udp.CommandCounter == outstanding.Event.CommandCounter) &&
            outstanding.PacketTimestamp is { } penaltyPriorTimestamp &&
            observation.Udp.PacketTimestamp is { } penaltyNewTimestamp &&
            penaltyNewTimestamp > penaltyPriorTimestamp &&
            api.Command == GameControllerCommandKind.Stop && api.Phase == GameControllerMatchPhase.Stop &&
            api.NextCommand == "PENALTY" && api.NextCommandForTeam == expectedTeam &&
            api.PlacementX is { } penaltyX && api.PlacementY is { } penaltyY &&
            Math.Abs(penaltyX - outstanding.PlacementX) <= 0.001f &&
            Math.Abs(penaltyY - outstanding.PlacementY) <= 0.001f &&
            observation.Udp.DesignatedPositionX is { } currentPenaltyTargetX &&
            observation.Udp.DesignatedPositionY is { } currentPenaltyTargetY &&
            float.IsFinite(currentPenaltyTargetX) && float.IsFinite(currentPenaltyTargetY) &&
            Math.Abs(currentPenaltyTargetX / 1000f - outstanding.PlacementX) <= 0.001f &&
            Math.Abs(currentPenaltyTargetY / 1000f - outstanding.PlacementY) <= 0.001f &&
            observation.Udp.Command == Referee.Types.Command.Stop &&
            observation.Udp.NextCommand == (expectedTeam == "BLUE"
                ? Referee.Types.Command.PreparePenaltyBlue
                : Referee.Types.Command.PreparePenaltyYellow);

        var progressedPenaltyPlacement = outstanding.IsPenaltySetup &&
            (includeOtherFixtures
                ? outstanding.Event.CommandCounter < observation.Udp.CommandCounter
                : outstanding.Event.CommandCounter != uint.MaxValue &&
                    observation.Udp.CommandCounter == outstanding.Event.CommandCounter + 1) &&
            outstanding.PacketTimestamp is { } priorPenaltyTimestamp &&
            observation.Udp.PacketTimestamp is { } newPenaltyTimestamp &&
            newPenaltyTimestamp > priorPenaltyTimestamp &&
            api.Phase == GameControllerMatchPhase.Penalty && api.PhaseForTeam == expectedTeam &&
            ((api.Command == GameControllerCommandKind.Penalty && api.CommandForTeam == expectedTeam &&
                observation.Udp.Command == (expectedTeam == "BLUE"
                    ? Referee.Types.Command.PreparePenaltyBlue
                    : Referee.Types.Command.PreparePenaltyYellow)) ||
             (api.Command == GameControllerCommandKind.NormalStart &&
                api.CommandForTeam is null or "UNKNOWN" &&
                observation.Udp.Command == Referee.Types.Command.NormalStart));

        var progressedKickoff = legacyKickoffPlacement &&
            outstanding.Event.CommandCounter < observation.Udp.CommandCounter &&
            outstanding.PacketTimestamp is { } kickoffPriorTimestamp &&
            observation.Udp.PacketTimestamp is { } kickoffNewTimestamp &&
            kickoffNewTimestamp > kickoffPriorTimestamp &&
            IsExpectedKickoffProgression(api, observation.Udp, expectedTeam);
        var progressedOfficialPlacement = !outstanding.IsPenaltySetup && outstanding.RestartTeam is { } restartTeam &&
            outstanding.Event.CommandCounter < observation.Udp.CommandCounter &&
            outstanding.PacketTimestamp is { } priorTimestamp && observation.Udp.PacketTimestamp is { } newTimestamp &&
            newTimestamp > priorTimestamp && IsExpectedOfficialPlacementProgression(
                api, observation.Udp, restartTeam, neutralOfficialRestart);
        if (!stoppedPlacement && !stoppedPenaltyPlacement && !progressedKickoff &&
            !progressedOfficialPlacement && !progressedPenaltyPlacement)
        {
            TraceFixture("confirmation_wait_progression", observation);
            return;
        }

        TraceFixture("confirmation_identity_enter", observation);
        if (!await isCurrentSimulator(cancellationToken).ConfigureAwait(false))
        {
            if (!includeOtherFixtures)
                ReplacePendingEvent(outstanding, observation, "identity_lost", "Simulator identity changed before placement confirmation.");
            throw new InvalidOperationException("Simulator identity changed before the fresh placement confirmation.");
        }
        TraceFixture("confirmation_identity_return", observation);
        TraceFixture("confirmation_control_enter", observation);
        var continuation = await driver.ReadContinuationStateAsync(cancellationToken).ConfigureAwait(false);
        TraceFixture("confirmation_control_return", observation, continuation);
        if (continuation is null || continuation.Command != api.Command.ToString() ||
            continuation.Phase != api.Phase.ToString() ||
            continuation.NextCommand != api.NextCommand ||
            continuation.NextCommandForTeam != api.NextCommandForTeam ||
            continuation.Stage != api.Stage ||
            continuation.BlueScore != api.BlueScore || continuation.YellowScore != api.YellowScore ||
            (stoppedPlacement &&
                (continuation.PlacementX is not { } continuationX || continuation.PlacementY is not { } continuationY ||
                 Math.Abs(continuationX) > 0.001f || Math.Abs(continuationY) > 0.001f)) ||
            (stoppedPenaltyPlacement &&
                (continuation.PlacementX is not { } penaltyContinuationX ||
                 continuation.PlacementY is not { } penaltyContinuationY ||
                 Math.Abs(penaltyContinuationX - outstanding.PlacementX) > 0.001f ||
                 Math.Abs(penaltyContinuationY - outstanding.PlacementY) > 0.001f)))
        {
            TraceFixture("confirmation_control_mismatch", observation, continuation);
            return;
        }

        if (stoppedPlacement || stoppedPenaltyPlacement)
        {
            var next = continuation.ContinueActions.SingleOrDefault(action =>
                action.Type == "NEXT_COMMAND" && action.ForTeam == expectedTeam);
            var ready = stoppedPenaltyPlacement
                ? next is { State: "READY_AUTO", HasContinuationIssues: false }
                : next is { HasContinuationIssues: false } && next.State is "READY_AUTO" or "READY_MANUAL";
            if (!ready)
            {
                TraceFixture("confirmation_not_ready", observation, continuation);
                return;
            }
        }

        if (!await isCurrentSimulator(cancellationToken).ConfigureAwait(false))
        {
            if (!includeOtherFixtures)
                ReplacePendingEvent(outstanding, observation, "identity_lost", "Simulator identity changed while confirming placement.");
            throw new InvalidOperationException("Simulator identity changed while confirming ball placement.");
        }

        var index = Events.FindLastIndex(item => item.Status == "sent_unconfirmed" &&
            item.CommandCounter == outstanding.Event.CommandCounter);
        if (index >= 0)
            Events[index] = outstanding.Event with
            {
                Status = "confirmed",
                ObservationSequence = observation.RequestSequence,
                Reason = stoppedPlacement
                    ? outstanding.ApiSnapshot?.Stage == "NORMAL_SECOND_HALF_PRE"
                        ? "Observed NORMAL_HALF_TIME to NORMAL_SECOND_HALF_PRE transition; fresh matched observation reports BLUE kickoff NEXT_COMMAND ready after ball-only placement."
                        : "Fresh matched UDP/API observation reports the same kickoff NEXT_COMMAND ready after ball-only placement."
                    : stoppedPenaltyPlacement
                        ? "Fresh matched STOP/penalty observation reports the same-team NEXT_COMMAND ready (READY_AUTO) after ball-only placement."
                    : progressedPenaltyPlacement
                        ? "Fresh matched UDP/API observation advanced through the captured team's penalty restart after ball-only designated-position placement."
                    : progressedOfficialPlacement
                        ? neutralOfficialRestart
                            ? "Fresh matched UDP/API observation advanced from official BALL_PLACEMENT to the captured GC-selected neutral restart after ball-only designated-position placement."
                            : "Fresh matched UDP/API observation advanced from the same-team BALL_PLACEMENT to DIRECT/FREE_KICK after ball-only designated-position placement."
                        : "Fresh matched UDP/API observation progressed through the same scored kickoff after ball-only placement.",
                RestartProgressionObserved = progressedKickoff || progressedOfficialPlacement || progressedPenaltyPlacement,
            };
        TraceFixture("confirmed", observation);
        pending = null;
    }

    private static bool IsExpectedKickoffStageAdvance(
        PendingPlacement outstanding,
        GameControllerMatchSnapshot api,
        RefereeCommandSnapshot udp)
    {
        if (outstanding.RestartTeam is not null || outstanding.IsPenaltySetup ||
            outstanding.ApiSnapshot?.NextCommandForTeam is not ("BLUE" or "YELLOW") ||
            api.Command != GameControllerCommandKind.NormalStart ||
            api.CommandForTeam is not (null or "UNKNOWN") ||
            api.Phase != GameControllerMatchPhase.Kickoff ||
            api.PhaseForTeam != outstanding.ApiSnapshot.NextCommandForTeam ||
            udp.Command != Referee.Types.Command.NormalStart ||
            udp.CommandCounter <= outstanding.Event.CommandCounter ||
            outstanding.PacketTimestamp is not { } before ||
            udp.PacketTimestamp is not { } after || after <= before)
            return false;

        return (outstanding.ApiSnapshot.Stage, api.Stage, udp.Stage) is
            ("NORMAL_FIRST_HALF_PRE", "NORMAL_FIRST_HALF", Referee.Types.Stage.NormalFirstHalf) or
            ("NORMAL_SECOND_HALF_PRE", "NORMAL_SECOND_HALF", Referee.Types.Stage.NormalSecondHalf);
    }

    private static bool IsExpectedKickoffProgression(
        GameControllerMatchSnapshot api,
        RefereeCommandSnapshot udp,
        string expectedTeam)
    {
        if (api.Command == GameControllerCommandKind.Kickoff &&
            api.Phase == GameControllerMatchPhase.Kickoff)
        {
            var expectedPrepareCommand = expectedTeam == "YELLOW"
                ? Referee.Types.Command.PrepareKickoffYellow
                : Referee.Types.Command.PrepareKickoffBlue;
            var normalStartNext = api.NextCommand == "NORMAL_START" &&
                udp.NextCommand == Referee.Types.Command.NormalStart;
            var capturedKickoffNext = api.NextCommand == "KICKOFF" &&
                api.NextCommandForTeam == expectedTeam && api.PhaseForTeam == expectedTeam &&
                udp.NextCommand == expectedPrepareCommand;
            return api.CommandForTeam == expectedTeam && udp.Command == expectedPrepareCommand &&
                (normalStartNext || capturedKickoffNext);
        }

        return api.Command == GameControllerCommandKind.NormalStart &&
            api.Phase == GameControllerMatchPhase.Kickoff &&
            api.PhaseForTeam == expectedTeam &&
            udp.Command == Referee.Types.Command.NormalStart;
    }

    private static bool IsExpectedOfficialPlacementProgression(
        GameControllerMatchSnapshot api,
        RefereeCommandSnapshot udp,
        string expectedTeam,
        bool neutralRestart)
    {
        if (neutralRestart)
            return api.Command == GameControllerCommandKind.ForceStart &&
                api.Phase == GameControllerMatchPhase.Running &&
                api.CommandForTeam is null or "UNKNOWN" && api.PhaseForTeam is null or "UNKNOWN" &&
                udp.Command == Referee.Types.Command.ForceStart &&
                api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore &&
                GameControllerStateMapping.TryParseStage(api.Stage, out var neutralStage) && udp.Stage == neutralStage;

        var expectedUdp = expectedTeam == "YELLOW"
            ? Referee.Types.Command.DirectFreeYellow
            : Referee.Types.Command.DirectFreeBlue;
        return api.Command == GameControllerCommandKind.Direct &&
            api.Phase is GameControllerMatchPhase.FreeKick or GameControllerMatchPhase.Running &&
            api.CommandForTeam == expectedTeam && udp.Command == expectedUdp &&
            api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore &&
            GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) && udp.Stage == apiStage;
    }

    private sealed record PendingPlacement(
        BallPlacementFixtureEvent Event,
        GameControllerMatchSnapshot? ApiSnapshot,
        long RequestSequence,
        float PlacementX,
        float PlacementY,
        string? PlacementTeam,
        string? RestartTeam,
        ulong? PacketTimestamp,
        bool IsPenaltySetup);
}
