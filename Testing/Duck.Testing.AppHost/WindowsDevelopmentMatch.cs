using Microsoft.Extensions.Configuration;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Duck.Testing.DevelopmentUdpTransfer;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Duck.Testing.RefereeDriver;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tracker.RuntimeHost;

namespace Duck.Testing.AppHost;

/// <summary>Runs the existing referee fixture against the owned Windows development stack.</summary>
internal sealed class WindowsDevelopmentMatch(
    ComposeSimulationStack stack,
    EndpointReference gameController,
    string runtimeResourceName,
    EndpointReference visionHealth,
    string resultDirectory,
    string sourceCommit,
    string yellowTeam,
    WindowsMatchPreflight preflight,
    WindowsMatchMcapArchiveEvidence mcapArchiveEvidence,
    bool goalCenterEnabled,
    bool officialPlacementEnabled,
    ResourceNotificationService notifications,
    IHostApplicationLifetime lifetime,
    ILogger<WindowsDevelopmentMatch> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NormalStartConfirmationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(5);
    private readonly DockerComposeCommandRunner runner = new();
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(2) };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var progress = new RefereeMatchProgress();
        var stage = "transport";
        var outcome = "transport_failed";
        var imageEvidence = new List<WindowsMatchRunningImageEvidence>();
        string? trackerTransport = null;
        RuntimeVisionHealthResponse? before = null;
        RuntimeVisionHealthResponse? after = null;
        WindowsGoalPlacementObservation? goalObservation = null;
        WindowsMatchVisionSample? firstVision = null;
        string? firstWorldModel = null;
        string? finalWorldModel = null;
        WindowsMatchTrackerSample? firstTracker = null;
        WindowsMatchTrackerSample? finalTracker = null;
        RefereeCommandSnapshot? kickoff = null;
        RefereeMatchTerminationResult? termination = null;
        GameControllerContinuationState? continuationAtFailure = null;
        var startDiagnostics = new WindowsMatchStartDiagnostics(stack.RunId, logger);
        string? postDeadlineControllerRead = null;
        var continuationDiagnostics = new List<RefereeContinuationDiagnostic>();
        WindowsMatchSimulatorSetupEvidence? simulatorSetup = null;
        Task<WindowsMatchVisionObservationEvidence>? postSetupVisionTask = null;
        WindowsMatchVisionObservationEvidence? postSetupVision = null;
        string? failure = null;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            startup.CancelAfter(StartupTimeout);
            await notifications.WaitForResourceAsync(runtimeResourceName, KnownResourceStates.Running, startup.Token);
            await VerifyRunningImagesAsync(imageEvidence, startup.Token);
            EnsureGoalHelperUsesTransferImage(goalCenterEnabled, imageEvidence);
            trackerTransport = await ComposeAsync(startup.Token, "port", "--protocol", "udp",
                ComposeSimulationStack.OwnerServiceName,
                UdpTransfer.LinuxTrackerTransportPort.ToString(CultureInfo.InvariantCulture));
            if (!trackerTransport.StartsWith("127.0.0.1:", StringComparison.Ordinal))
                throw new InvalidOperationException("The owned Tracker ingress is not published on Windows loopback.");

            var endpoint = new UriBuilder(await gameController.GetValueAsync(startup.Token)
                ?? throw new InvalidOperationException("The Game Controller control endpoint has not been allocated."))
            {
                Scheme = "ws",
                Path = "/api/control",
            }.Uri;
            if (!endpoint.IsLoopback)
                throw new InvalidOperationException("The development match only drives the locally published Game Controller.");

            var wireControl = new GameControllerWebSocketControlClient(endpoint, ConnectAsync, startDiagnostics.RecordSendMilestone);
            var control = new RecordingGameControllerControlClient(wireControl, startDiagnostics);
            var udp = CreateMatchUdp(stack, runner);
            using var referee = new UdpRefereeCommandSource(udp, observeOfficialPlacement: stack.WindowsMatchEngineId is not null);
            var recordedReferee = new RecordingRefereeCommandSource(referee, startDiagnostics);
            var gcState = new GameControllerStateClient(endpoint, ConnectAsync);
            var observation = new ComposeRefereeObservation(recordedReferee, gcState, yellowTeam, startDiagnostics.RecordMatchConsistentReferee);
            var driver = new RefereeDriverFixture(recordedReferee, control, observation);
            before = await WaitForVisionAsync(null, startup.Token);
            firstVision = await ReadLinuxVisionAsync(udp, startup.Token);
            firstTracker = await ReadLinuxTrackerAsync(udp, startup.Token);
            firstWorldModel = await WaitForCraneTrackerAsync(startup.Token);
            after = await WaitForVisionAsync(before, startup.Token);
            stage = "prepare_kickoff";
            var initial = await observation.WaitForNextAsync(0, startup.Token);
            if (await driver.ReadAutoContinueAsync(startup.Token) != false ||
                initial.Udp.Stage != Referee.Types.Stage.NormalFirstHalfPre ||
                initial.Udp.Command != Referee.Types.Command.Stop ||
                initial.Udp.BlueTeamOnPositiveHalf is not { } bluePositive)
                throw new InvalidOperationException("The Game Controller did not start from the owned initial match fixture.");
            var setupDatagram = udp.CreateKickoffSetupCommand(bluePositive);
            var setupStartedAt = DateTimeOffset.UtcNow;
            try
            {
                await udp.SendSimulatorControlAsync(setupDatagram, startup.Token);
                simulatorSetup = CreateSimulatorSetupEvidence(stack.RunId, initial.Udp, setupDatagram,
                    setupStartedAt, DateTimeOffset.UtcNow, "send_completed_locally", null);
            }
            catch (Exception exception)
            {
                simulatorSetup = CreateSimulatorSetupEvidence(stack.RunId, initial.Udp, setupDatagram,
                    setupStartedAt, null, exception is OperationCanceledException ? "send_canceled_outcome_unknown" : "send_failed_outcome_unknown",
                    exception.GetType().Name);
                throw;
            }
            await WaitForFirstKickoffOfferAsync(control, initial.Udp.NextCommand, startup.Token);
            logger.LogInformation("Windows match transport passed; starting the initial kickoff.");

            var standardWindowsMatch = stack.WindowsMatchEngineId is not null;
            RefereeMatchDeadline? matchDeadline = null;
            stage = standardWindowsMatch ? "confirm_kickoff" : "start";
            using (var start = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                try
                {
                    if (standardWindowsMatch)
                    {
                        var confirmed = await SendAndConfirmInitialKickoffAsync(initial.Udp,
                            token => driver.SendInitialKickoffAsync((prepared, sendToken) =>
                                control.RecordActionAsync(GameControllerContinueAction.NormalStart,
                                    () => wireControl.SendInitialNormalStartAsync(prepared, sendToken)), token),
                            observation.WaitForNextAsync, startDiagnostics, stoppingToken);
                        stage = "start";
                        var running = await WaitForVerifiedRunningAsync(initial.Udp, confirmed, observation.WaitForNextAsync,
                            startDiagnostics, stoppingToken);
                        kickoff = running.Udp;
                        matchDeadline = new(TimeProvider.System, running.MatchedAtTimestamp!.Value, MaximumDuration);
                        progress.RecordInitialRunning(running);
                        logger.LogInformation("WINDOWS_MATCH_RUNNING_VERIFIED run={RunId} counter={Counter} packet_us={Packet}",
                            stack.RunId, kickoff.CommandCounter, kickoff.PacketTimestamp);
                    }
                    else
                    {
                        startDiagnostics.StartWindow(StartTimeout);
                        start.CancelAfter(StartTimeout);
                        kickoff = await driver.DriveToActiveAsync(start.Token);
                        start.Token.ThrowIfCancellationRequested();
                        await WaitForInitialClockAsync(kickoff, progress, observation.WaitForNextAsync, startDiagnostics, start.Token);
                        startDiagnostics.Finish("clock_verified");
                    }
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested &&
                    exception is OperationCanceledException or InitialKickoffDeadlineException)
                {
                    var confirmationTimeout = stage == "confirm_kickoff";
                    startDiagnostics.Finish(confirmationTimeout ? "kickoff_confirmation_timeout" : "start_timeout");
                    if (standardWindowsMatch)
                        TryLog(() => logger.LogWarning("WINDOWS_MATCH_KICKOFF_TIMEOUT run={RunId} stage={Stage} basis={Basis} budget_seconds={Budget}",
                            stack.RunId, stage, confirmationTimeout ? startDiagnostics.KickoffDeadlineBasis : "referee_normal_start",
                            (confirmationTimeout && startDiagnostics.KickoffDeadlineBasis == "normal_start_local_send"
                                ? NormalStartConfirmationTimeout : StartTimeout).TotalSeconds));
                    using var diagnostics = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    diagnostics.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        continuationAtFailure = await gcState.ReadContinuationStateAsync(diagnostics.Token,
                            status => postDeadlineControllerRead = status);
                    }
                    catch (OperationCanceledException) when (diagnostics.IsCancellationRequested)
                    {
                        postDeadlineControllerRead = stoppingToken.IsCancellationRequested ? "cancelled" : "timeout";
                    }
                    finally
                    {
                        TryLog(() => logger.LogInformation(
                            "WINDOWS_MATCH_KICKOFF_POST_DEADLINE run={RunId} gc={Response} command={Command} phase={Phase}",
                            stack.RunId, postDeadlineControllerRead, continuationAtFailure?.Command, continuationAtFailure?.Phase));
                    }
                    throw new TimeoutException(confirmationTimeout
                        ? startDiagnostics.KickoffDeadlineBasis == "normal_start_local_send"
                            ? "The referee and Game Controller did not confirm NORMAL_START within five seconds of local send completion."
                            : "The initial kickoff did not send NORMAL_START within ten seconds of the kickoff offer."
                        : standardWindowsMatch
                            ? "The Game Controller did not confirm RUNNING within ten seconds of observing referee NORMAL_START."
                            : "Initial kickoff did not reach RUNNING with a decreasing stage clock within ten seconds.", exception);
                }
                finally
                {
                    (postSetupVisionTask, postSetupVision) = SchedulePostSetupVisionObservation(after,
                        simulatorSetup?.SendCompletedAtUtc);
                }
            }

            stage = "match";
            using var match = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var remainingMatchDuration = matchDeadline?.Remaining ?? MaximumDuration;
            if (remainingMatchDuration <= TimeSpan.Zero)
                throw new TimeoutException("The match duration elapsed before POST_GAME.");
            match.CancelAfter(remainingMatchDuration);
            if (!await driver.SetAutoContinueAsync(true, match.Token))
                throw new InvalidOperationException("The Game Controller did not confirm autoContinue after kickoff.");
            goalObservation = new(initial.Udp);
            var goalTrace = new WindowsGoalCenterTrace(stack.RunId, logger);
            var officialOutPlacement = officialPlacementEnabled && stack.WindowsMatchEngineId is not null
                ? CreateOfficialPlacement(initial.Udp, observation,
                    token => VerifyOfficialPlacementTargetAsync(stack, runner, imageEvidence, token),
                    token => gcState.ReadContinuationStateAsync(token),
                    SendOfficialPlacementAsync, stack.RunId, logger, mcapArchiveEvidence)
                : null;
            if (officialOutPlacement is not null)
                mcapArchiveEvidence.MarkOfficialPlacementMonitoringStarted();
            termination = await driver.ContinueMatchUntilPostGameAsync(kickoff, MaximumDuration, stoppingToken,
                async (sample, token) =>
                {
                    if (matchDeadline is not null && progress.Evidence is null &&
                        ObserveContinuedClock(kickoff, progress, sample, startDiagnostics))
                    {
                        startDiagnostics.Finish("clock_verified");
                        logger.LogInformation("WINDOWS_MATCH_CLOCK_VERIFIED run={RunId} counter={Counter} packet_us={Packet}",
                            stack.RunId, sample.Udp.CommandCounter, sample.Udp.PacketTimestamp);
                    }
                    await ObserveMatchPlacementsAsync(sample, officialOutPlacement, goalCenterEnabled, ObserveGoalAsync, token, () => observation.HasPendingPostGame);
                    if (observation.HasPendingPostGame) return;
                    await udp.PrepareSecondHalfAsync(sample.Udp, token);
                }, diagnostic => continuationDiagnostics.Add(diagnostic with { RunId = stack.RunId }), matchDeadline);

            async Task ObserveGoalAsync(RefereeLifecycleObservation sample, CancellationToken token)
            {
                var scored = goalObservation.Observe(sample);
                if (scored && goalObservation.Current is { } scoredGoal)
                    goalTrace.Report(scoredGoal, "score_stop", "observed",
                        counter: sample.Udp.CommandCounter);

                async Task<bool> CheckInitialGoalState(WindowsGoalPlacementEvidence candidate)
                {
                    var state = await gcState.ReadContinuationStateAsync(token);
                    var eligible = WindowsGoalPlacementObservation.IsBlockedAtCenter(sample, state, candidate.ExpectedTeam);
                    goalTrace.ReportGc(candidate, "initial_gc", state, eligible);
                    return eligible;
                }
                if (scored)
                    goalObservation.RecordBaseline(await TryReadGoalVisionAsync(udp, token));
                var goal = await TryBeginGoalCenterAttemptAsync(goalObservation, initial.Udp, sample,
                    CheckInitialGoalState, token);
                if (goal is not null)
                {
                    var stop = goal.Stop!;
                    var phase = "ownership";
                    var permissionWriteStarted = false;
                    long? helperStartedAt = null;
                    var ownershipStarted = TimeProvider.System.GetTimestamp();
                    double OwnershipMs() => TimeProvider.System.GetElapsedTime(ownershipStarted).TotalMilliseconds;
                    try
                    {
                        var (target, deadline) = await VerifyGoalOwnershipAsync(
                            ct => VerifyGoalTargetAsync(imageEvidence, ct), TimeProvider.System, matchDeadline, token);
                        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(token);
                        refresh.CancelAfter(deadline.Remaining > TimeSpan.Zero ? deadline.Remaining : TimeSpan.Zero);
                        goalTrace.Report(goal, phase, "verified", elapsedMs: OwnershipMs());
                        phase = "recheck";
                        var fresh = await observation.PeekNextAsync(sample.RequestSequence, refresh.Token);
                        if (fresh.Udp.Stage == Referee.Types.Stage.PostGame)
                        {
                            goalTrace.Report(goal, phase, "post_game");
                            return;
                        }
                        var state = await gcState.ReadContinuationStateAsync(refresh.Token);
                        var eligible = WindowsGoalPlacementObservation.IsMatchingRecheck(sample, fresh, stop, goal, state);
                        goalTrace.ReportGc(goal, phase, state, eligible);
                        if (eligible)
                        {
                            phase = "send";
                            var datagram = SimulatorKickoffFixture.CreateBallOnlySetupCommand();
                            EnsurePlacementDispatchWindow(deadline, refresh.Token, matchDeadline);
                            var udpStop = fresh.Udp;
                            var guard = new GoalCenterDispatch(udpStop.PacketTimestamp!.Value,
                                udpStop.SourceIdentifier ?? "", udpStop.BlueTeamName ?? "", udpStop.YellowTeamName,
                                udpStop.BlueScore, udpStop.YellowScore, udpStop.Stage!.Value, udpStop.CommandCounter,
                                udpStop.CommandTimestamp, udpStop.NextCommand!.Value);
                            var result = await runner.RunAsync(stack.DockerExecutable,
                                ["--context", stack.DockerContextName!, .. target.CreateArguments(guard, datagram)],
                                refresh.Token, () => EnsurePlacementDispatchWindow(deadline, refresh.Token, matchDeadline),
                                started: () =>
                                {
                                    helperStartedAt = TimeProvider.System.GetTimestamp();
                                    goalTrace.Report(goal, "dispatch", "docker_exec_started", force: true);
                                }, (output, input, ct) => PermitGoalCenterAsync(output, input, deadline,
                                    matchDeadline, ct, () =>
                                    {
                                        permissionWriteStarted = true;
                                        goalObservation.RecordSend(new("local_send_not_confirmed", null, null, null, null));
                                        goalTrace.Report(goal, "permission", "write_started", force: true);
                                    }, helperStartedAt ?? TimeProvider.System.GetTimestamp(),
                                    (reason, elapsedMs, budgetMs) => goalTrace.Report(goal, "dispatch", reason,
                                        elapsedMs: elapsedMs, budgetMs: budgetMs, force: true)));
                            var send = ResolveGoalCenterSendResult(result, datagram.Length);
                            goalObservation.RecordSend(send with { DockerStandardError = null });
                            var resultReceivedMs = helperStartedAt is { } startedAt
                                ? TimeProvider.System.GetElapsedTime(startedAt).TotalMilliseconds : (double?)null;
                            goalTrace.Report(goal, "dispatch", "result_received",
                                elapsedMs: resultReceivedMs,
                                parentResultReceivedMs: resultReceivedMs,
                                refereeWaitMs: send.GoalCenterRefereeWaitMilliseconds,
                                udpSendProcessingMs: send.GoalCenterUdpSendProcessingMilliseconds,
                                force: true);
                            goalTrace.Report(goal, phase, send.Result, force: true);
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        if (phase == "send" && !permissionWriteStarted)
                        {
                            goalObservation.RecordSend(new("goal_center_permission_missing", null, null, null, null));
                            goalTrace.Report(goal, "permission", "not_issued", force: true);
                        }
                        goalTrace.Report(goal, phase, "timeout", elapsedMs: phase == "ownership" ? OwnershipMs() :
                            phase == "send" && helperStartedAt is { } dispatchStartedAt
                                ? TimeProvider.System.GetElapsedTime(dispatchStartedAt).TotalMilliseconds : null, force: true);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or IOException or JsonException or TimeoutException)
                    {
                        var reason = exception switch
                        {
                            TimeoutException => "deadline_expired",
                            GoalDispatchGenerationUnavailableException => "goal_helper_generation_unavailable",
                            _ => "operation_failed",
                        };
                        if (phase == "send" && !permissionWriteStarted)
                        {
                            goalObservation.RecordSend(new("goal_center_permission_missing", null, null, null, null));
                            goalTrace.Report(goal, "permission", "not_issued", force: true);
                        }
                        goalTrace.Report(goal, phase, reason, elapsedMs: phase == "ownership" ? OwnershipMs() :
                            phase == "send" && helperStartedAt is { } dispatchStartedAt
                                ? TimeProvider.System.GetElapsedTime(dispatchStartedAt).TotalMilliseconds : null,
                            force: phase == "send" || exception is TimeoutException);
                    }
                }
                if (goalObservation.NeedsCenterSample)
                    goalObservation.RecordCenterSample(await TryReadGoalVisionAsync(udp, token));
            }
            EnsureMatchCompleted(termination, progress);

            stage = "final_transport";
            using var final = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            final.CancelAfter(TimeSpan.FromSeconds(15));
            var finalBaseline = await WaitForVisionAsync(after, final.Token);
            finalTracker = await ReadLinuxTrackerAsync(udp, final.Token);
            if (finalTracker.FrameNumber <= firstTracker.FrameNumber || finalTracker.Timestamp <= firstTracker.Timestamp)
                throw new InvalidDataException("The Linux Tracker sample did not advance across the match.");
            finalWorldModel = await WaitForCraneTrackerAsync(final.Token);
            after = await WaitForVisionAsync(finalBaseline, final.Token);
            outcome = "passed";
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            outcome = "cancelled";
        }
        catch (Exception exception)
        {
            failure = exception.Message;
            outcome = stage switch
            {
                "confirm_kickoff" when exception is TimeoutException => "kickoff_confirmation_timeout",
                "confirm_kickoff" => "kickoff_confirmation_failed",
                "start" when exception is TimeoutException => "start_timeout",
                "start" => "start_failed",
                "prepare_kickoff" => "kickoff_preparation_failed",
                "match" when exception is TimeoutException or OperationCanceledException => "maximum_duration",
                "match" => "match_failed",
                _ => "transport_failed",
            };
            logger.LogError(exception, "Windows development match failed during {Stage}.", stage);
        }
        finally
        {
            startDiagnostics.Finish(outcome);
            if (simulatorSetup is not null && postSetupVisionTask is null && postSetupVision is null)
                (postSetupVisionTask, postSetupVision) = SchedulePostSetupVisionObservation(after,
                    simulatorSetup?.SendCompletedAtUtc);
            if (postSetupVisionTask is not null)
                postSetupVision = await postSetupVisionTask;
            outcome = await PersistResultAndStopAsync(
                Path.Combine(resultDirectory, "windows-match-result.json"),
                outcome,
                () => JsonSerializer.Serialize(new
                {
                    status = outcome, stage, failure, sourceCommit, stack.RunId, stack.ProjectName, preflight,
                    runningImages = imageEvidence, trackerTransport, goalCenterEnabled, officialPlacementEnabled = officialPlacementEnabled && stack.WindowsMatchEngineId is not null, goalPlacementObservations = goalObservation?.Events,
                    visionBefore = before, visionAfter = after, firstVision, firstTracker, finalTracker, firstWorldModel, finalWorldModel,
                    kickoff, inPlayProgress = progress.Evidence, termination, continuationAtFailure, postDeadlineControllerRead, kickoffSummary = startDiagnostics.Summary,
                    startDiagnostics = startDiagnostics.Snapshot(), lateKickoffActions = startDiagnostics.LateSnapshot(), continuationDiagnostics, simulatorSetup, postSetupVision,
                }, JsonOptions),
                new { actions = startDiagnostics.Snapshot(), lateKickoffActions = startDiagnostics.LateSnapshot(), kickoffSummary = startDiagnostics.Summary, postDeadlineControllerRead, simulatorSetup, postSetupVision },
                continuationDiagnostics,
                logger,
                AppHostTerminationState.MarkFailed,
                lifetime.StopApplication);
        }
    }

    internal sealed class InitialKickoffDeadlineException : TimeoutException;

    internal static async Task<RefereeLifecycleObservation> SendAndConfirmInitialKickoffAsync(
        RefereeCommandSnapshot initial, Func<CancellationToken, Task<RefereeCommandSnapshot?>> sendInitialKickoff,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext,
        WindowsMatchStartDiagnostics diagnostics, CancellationToken cancellationToken, TimeProvider? timeProvider = null)
    {
        var time = timeProvider ?? TimeProvider.System;
        var began = time.GetTimestamp();
        RefereeCommandSnapshot? preparation;
        using (var sendDeadline = new CancellationTokenSource(StartTimeout, time))
        using (var send = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sendDeadline.Token))
        {
            diagnostics.StartWindow(StartTimeout, enforceSendDeadline: true, startedAt: began);
            send.Token.ThrowIfCancellationRequested();
            if (time.GetElapsedTime(began) >= StartTimeout)
                throw new InitialKickoffDeadlineException();
            preparation = await sendInitialKickoff(send.Token);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (preparation is null)
            throw new InvalidOperationException("The Game Controller advanced before a local NORMAL_START send.");

        var sentAt = diagnostics.StartNormalStartConfirmation(NormalStartConfirmationTimeout)
            ?? throw new InitialKickoffDeadlineException();
        return await WaitForKickoffObservationAsync(initial, preparation, waitForNext, sentAt,
            NormalStartConfirmationTimeout, time, cancellationToken);
    }

    private static async Task<RefereeLifecycleObservation> WaitForKickoffObservationAsync(
        RefereeCommandSnapshot initial, RefereeCommandSnapshot rawKickoff,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext, long began, TimeSpan budget,
        TimeProvider time, CancellationToken cancellationToken, RefereeLifecycleObservation? confirmedKickoff = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var remaining = budget - time.GetElapsedTime(began);
        if (remaining <= TimeSpan.Zero)
            throw new InitialKickoffDeadlineException();

        using var deadline = new CancellationTokenSource(remaining, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var confirmed = await ConfirmInitialKickoffAsync(initial, rawKickoff, waitForNext, wait.Token, confirmedKickoff);
        cancellationToken.ThrowIfCancellationRequested();
        if (confirmed.MatchedAtTimestamp is not { } matchedAt || matchedAt < began ||
            time.GetElapsedTime(began, matchedAt) >= budget)
            throw new InitialKickoffDeadlineException();
        return confirmed;
    }

    internal static async Task<RefereeLifecycleObservation> ConfirmInitialKickoffAsync(
        RefereeCommandSnapshot initial, RefereeCommandSnapshot rawKickoff,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext, CancellationToken token,
        RefereeLifecycleObservation? confirmedKickoff = null)
    {
        var cursor = confirmedKickoff?.RequestSequence ?? 0L;
        var afterPreparation = rawKickoff.Command != Referee.Types.Command.NormalStart;
        var counter = afterPreparation ? unchecked(rawKickoff.CommandCounter + 1) : rawKickoff.CommandCounter;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var sample = await waitForNext(cursor, token);
            if (sample.RequestSequence <= cursor)
                throw new InvalidOperationException("The referee lifecycle observation sequence did not advance.");
            cursor = sample.RequestSequence;
            var udp = sample.Udp;
            if (udp.BlueTeamName != initial.BlueTeamName || udp.YellowTeamName != initial.YellowTeamName ||
                udp.SourceIdentifier != initial.SourceIdentifier || udp.SourceIdentifier != rawKickoff.SourceIdentifier ||
                udp.BlueScore != rawKickoff.BlueScore || udp.YellowScore != rawKickoff.YellowScore ||
                rawKickoff.PacketTimestamp is not { } rawTimestamp || rawTimestamp == 0 ||
                udp.PacketTimestamp is not { } packetTimestamp || packetTimestamp < rawTimestamp)
                continue;
            if (udp.CommandCounter > counter)
                throw new InvalidOperationException(confirmedKickoff is null
                    ? "The referee command advanced before the Game Controller confirmed NORMAL_START."
                    : "The referee command advanced before the Game Controller confirmed RUNNING.");
            if (udp.CommandCounter == counter &&
                (!afterPreparation || udp.CommandTimestamp is { } issued && issued > rawTimestamp && issued <= packetTimestamp) &&
                udp.Command == Referee.Types.Command.NormalStart &&
                udp.Stage is Referee.Types.Stage.NormalFirstHalfPre or Referee.Types.Stage.NormalFirstHalf &&
                (confirmedKickoff is null || udp.PacketTimestamp > confirmedKickoff.Udp.PacketTimestamp) &&
                !string.IsNullOrWhiteSpace(udp.BlueTeamName) && !string.IsNullOrWhiteSpace(udp.YellowTeamName) &&
                sample.ApiSnapshot is { Command: GameControllerCommandKind.NormalStart } api &&
                api.BlueTeamName == udp.BlueTeamName && api.YellowTeamName == udp.YellowTeamName &&
                api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore &&
                GameControllerStateMapping.MatchesUdpCommand(api, udp) &&
                GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) && apiStage == udp.Stage &&
                (confirmedKickoff is null || api.Phase == GameControllerMatchPhase.Running &&
                    udp.Stage == Referee.Types.Stage.NormalFirstHalf))
                return sample;
        }
    }

    internal static async Task<RefereeLifecycleObservation> WaitForVerifiedRunningAsync(
        RefereeCommandSnapshot initial, RefereeLifecycleObservation confirmed,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext,
        WindowsMatchStartDiagnostics diagnostics, CancellationToken cancellationToken, TimeProvider? timeProvider = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (confirmed.MatchedAtTimestamp is not { } confirmedAt)
            throw new InitialKickoffDeadlineException();
        if (confirmed is { Udp.Stage: Referee.Types.Stage.NormalFirstHalf, ApiSnapshot.Phase: GameControllerMatchPhase.Running })
            return confirmed;

        diagnostics.StartClockWindow(StartTimeout, confirmed.Udp);
        return await WaitForKickoffObservationAsync(initial, confirmed.Udp, waitForNext, confirmedAt,
            StartTimeout, timeProvider ?? TimeProvider.System, cancellationToken, confirmed);
    }

    private static async Task WaitForInitialClockAsync(
        RefereeCommandSnapshot kickoff, RefereeMatchProgress progress,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext,
        WindowsMatchStartDiagnostics diagnostics, CancellationToken cancellationToken)
    {
        var cursor = 0L;
        while (progress.Evidence is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sample = await waitForNext(cursor, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            cursor = sample.RequestSequence;
            if (sample.Udp.CommandCounter != kickoff.CommandCounter)
                throw new InvalidOperationException("The initial kickoff ended before in-play clock progress was verified.");
            progress.Observe(sample);
            diagnostics.RecordClockSample(sample, progress.Evidence is not null);
        }
    }

    internal static void EnsureMatchCompleted(RefereeMatchTerminationResult termination, RefereeMatchProgress progress)
    {
        if (!termination.IsSuccess)
            throw new TimeoutException("The match duration elapsed before POST_GAME.");
        if (progress.Evidence is null)
            throw new InvalidOperationException("The match reached POST_GAME without a verified decrease in the stage clock.");
    }

    internal static bool ObserveContinuedClock(RefereeCommandSnapshot kickoff, RefereeMatchProgress progress,
        RefereeLifecycleObservation sample, WindowsMatchStartDiagnostics diagnostics)
    {
        var udp = sample.Udp;
        if (udp.SourceIdentifier != kickoff.SourceIdentifier ||
            udp.BlueTeamName != kickoff.BlueTeamName || udp.YellowTeamName != kickoff.YellowTeamName ||
            sample.ApiSnapshot is not { } api || api.BlueTeamName != udp.BlueTeamName || api.YellowTeamName != udp.YellowTeamName ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            api.Phase != GameControllerMatchPhase.Running || api.Stage != sample.ApiStage ||
            !GameControllerStateMapping.MatchesUdpCommand(api, udp))
            return false;

        progress.ObserveAfterKickoff(sample, allowNormalMatchRestarts: true, useUdpClock: true);
        diagnostics.RecordClockSample(sample, progress.Evidence is not null, withinDeadline: true);
        return progress.Evidence is not null;
    }

    internal static async Task<string> PersistResultAndStopAsync(
        string resultPath,
        string outcome,
        Func<string> serializeResult,
        object startDiagnostics,
        object continuationDiagnostics,
        ILogger<WindowsDevelopmentMatch> logger,
        Action markFailed,
        Action stopApplication)
    {
        try
        {
            TryLog(() => logger.LogInformation("WINDOWS_MATCH_START_DIAGNOSTICS {Evidence}",
                JsonSerializer.Serialize(startDiagnostics, JsonOptions)));
            TryLog(() => logger.LogInformation("WINDOWS_MATCH_CONTINUATION_DIAGNOSTICS {Evidence}",
                JsonSerializer.Serialize(continuationDiagnostics, JsonOptions)));
            await File.WriteAllTextAsync(resultPath, serializeResult()).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            outcome = "evidence_failed";
            TryLog(() => logger.LogError(exception, "Could not write the Windows development match result."));
        }
        finally
        {
            try
            {
                if (outcome != "passed")
                    markFailed();
            }
            finally
            {
                stopApplication();
            }
        }

        return outcome;
    }

    internal static void TryLog(Action writeLog)
    {
        try { writeLog(); }
        catch { /* Logging failure must not prevent result persistence or shutdown. */ }
    }


    private (Task<WindowsMatchVisionObservationEvidence>? Task, WindowsMatchVisionObservationEvidence? Failure)
        SchedulePostSetupVisionObservation(RuntimeVisionHealthResponse? baseline, DateTimeOffset? setupSendCompletedAtUtc)
    {
        try
        {
            return (Task.Run(() => ObservePostSetupVisionAsync(baseline, setupSendCompletedAtUtc)), null);
        }
        catch (Exception exception)
        {
            var failedAt = DateTimeOffset.UtcNow;
            return (null, CreatePostSetupVisionFailure(failedAt, baseline, setupSendCompletedAtUtc, "observation_schedule_failed",
                exception.GetType().Name));
        }
    }

    private static async Task WaitForFirstKickoffOfferAsync(IGameControllerControlClient control,
        Referee.Types.Command? nextRefereeCommand, CancellationToken token)
    {
        while (true)
        {
            var state = await control.ReadContinuationStateAsync(token);
            if (HasFirstKickoffOffer(state, nextRefereeCommand))
                return;
            await Task.Delay(250, token);
        }
    }

    internal static WindowsMatchSimulatorSetupEvidence CreateSimulatorSetupEvidence(string runId,
        RefereeCommandSnapshot referee, byte[] datagram, DateTimeOffset startedAtUtc, DateTimeOffset? completedAtUtc,
        string outcome, string? errorType) => new(
        runId, startedAtUtc, completedAtUtc, outcome, "acknowledgement_not_provided_by_udp_send",
        "127.0.0.1:10300 (development-udp-transfer namespace)", datagram.Length,
        Convert.ToHexString(SHA256.HashData(datagram)).ToLowerInvariant(), referee.Command.ToString(),
        referee.Stage?.ToString(), referee.CommandCounter, referee.PacketTimestamp,
        referee.StageTimeLeftMicroseconds, referee.BlueScore, referee.YellowScore, errorType);

    private async Task<WindowsMatchVisionObservationEvidence> ObservePostSetupVisionAsync(
        RuntimeVisionHealthResponse? previous, DateTimeOffset? setupSendCompletedAtUtc)
    {
        var startedAtUtc = DateTimeOffset.UtcNow;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var current = await WaitForFreshVisionDecodeAsync(previous, timeout.Token);
            return CreatePostSetupVisionEvidence(startedAtUtc, current, previous, setupSendCompletedAtUtc);
        }
        catch (Exception exception)
        {
            return CreatePostSetupVisionFailure(startedAtUtc, previous, setupSendCompletedAtUtc,
                exception is OperationCanceledException ? "observation_timeout_or_canceled" : "observation_failed",
                exception.GetType().Name);
        }
    }

    private async Task<RuntimeVisionHealthResponse> WaitForFreshVisionDecodeAsync(
        RuntimeVisionHealthResponse? previous, CancellationToken token)
    {
        var uri = new UriBuilder(await visionHealth.GetValueAsync(token)
            ?? throw new InvalidOperationException("The RuntimeHost diagnostic endpoint has not been allocated."))
        {
            Path = "/health/vision",
        }.Uri;
        if (!uri.IsLoopback)
            throw new InvalidOperationException("The RuntimeHost diagnostics must be on loopback.");
        while (true)
        {
            try
            {
                using var response = await http.GetAsync(uri, token);
                if (response.IsSuccessStatusCode)
                {
                    await using var body = await response.Content.ReadAsStreamAsync(token);
                    var current = await JsonSerializer.DeserializeAsync<RuntimeVisionHealthResponse>(body, JsonOptions, token);
                    if (current is not null && IsFreshVisionDecode(current, previous))
                        return current;
                }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            await Task.Delay(250, token);
        }
    }

    internal static bool IsFreshVisionDecode(RuntimeVisionHealthResponse current, RuntimeVisionHealthResponse? previous) =>
        current.Diagnostics.SuccessfullyDecodedCount > (previous?.Diagnostics.SuccessfullyDecodedCount ?? 0) &&
        current.Diagnostics.DecodeStatus == Duck.Testing.Diagnostics.DiagnosticDecodeStatus.Succeeded &&
        current.Diagnostics.RemoteEndpoint is { } remoteEndpoint &&
        IPEndPoint.TryParse(remoteEndpoint, out var source) && source is not null &&
        IPAddress.IsLoopback(source.Address) &&
        current.Diagnostics.DecodeAgeUpperBound is { } age && age >= TimeSpan.Zero &&
        age <= Duck.Testing.Diagnostics.ServiceReceiveDiagnostics.FreshnessWindow &&
        current.Diagnostics.DecodeFailureCount == (previous?.Diagnostics.DecodeFailureCount ?? 0);

    internal static WindowsMatchVisionObservationEvidence CreatePostSetupVisionEvidence(DateTimeOffset startedAtUtc,
        RuntimeVisionHealthResponse current, RuntimeVisionHealthResponse? previous,
        DateTimeOffset? setupSendCompletedAtUtc)
    {
        var lastReceivedAtUtc = current.Diagnostics.LastReceivedAt;
        var timingStatus = setupSendCompletedAtUtc is not { } sendCompletedAtUtc ||
            lastReceivedAtUtc is not { } receivedAtUtc
                ? "unconfirmed_timing"
                : receivedAtUtc > sendCompletedAtUtc
                    ? "received_after_setup_send_completed"
                    : "received_before_or_at_setup_send_completed";
        return new(startedAtUtc, DateTimeOffset.UtcNow, "vision_decode_observed", timingStatus,
            setupSendCompletedAtUtc,
            previous?.Diagnostics.SuccessfullyDecodedCount ?? 0, current.Diagnostics.SuccessfullyDecodedCount,
            lastReceivedAtUtc, current.Diagnostics.RemoteEndpoint, null);
    }

    internal static WindowsMatchVisionObservationEvidence CreatePostSetupVisionFailure(DateTimeOffset startedAtUtc,
        RuntimeVisionHealthResponse? previous, DateTimeOffset? setupSendCompletedAtUtc, string outcome,
        string errorType) => new(
        startedAtUtc, DateTimeOffset.UtcNow, outcome, "unconfirmed_timing", setupSendCompletedAtUtc,
        previous?.Diagnostics.SuccessfullyDecodedCount, null, null, null, errorType);

    internal static bool HasFirstKickoffOffer(GameControllerContinuationState? state, Referee.Types.Command? nextRefereeCommand)
    {
        var nextTeam = nextRefereeCommand switch
        {
            Referee.Types.Command.PrepareKickoffBlue => "BLUE",
            Referee.Types.Command.PrepareKickoffYellow => "YELLOW",
            _ => null,
        };
        return nextTeam is not null &&
            state is { Command: nameof(GameControllerCommandKind.Stop), Phase: nameof(GameControllerMatchPhase.Stop),
                Stage: "NORMAL_FIRST_HALF_PRE", NextCommand: "KICKOFF" } &&
            state.NextCommandForTeam == nextTeam &&
            state.ContinueActions.Any(action =>
                action is { Type: "NEXT_COMMAND", State: "READY_AUTO", HasContinuationIssues: false } &&
                action.ForTeam == nextTeam);
    }

    internal static async Task<WindowsMatchTrackerSample> ReadLinuxTrackerAsync(ComposeMatchUdp udp, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var datagram = await udp.ObserveAsync("tracker", token);
            token.ThrowIfCancellationRequested();
            var tracker = TrackerWrapperPacket.Parser.ParseFrom(datagram);
            if (tracker.SourceName == "ibis" && tracker.Uuid == "ibis" && tracker.TrackedFrame is { } frame)
                return new(tracker.SourceName, tracker.Uuid, frame.FrameNumber, frame.Timestamp);
        }
    }

    internal static (bool Goal, bool Official) ReadPlacementSettings(
        Microsoft.Extensions.Configuration.IConfiguration configuration, bool standardWindowsMatch) =>
        (standardWindowsMatch && configuration.GetValue("Testing:WindowsMatch:GoalCenterPlacement", true),
            !standardWindowsMatch || configuration.GetValue("Testing:WindowsMatch:OfficialBallPlacement", true));

    internal static WindowsOfficialOutPlacement CreateOfficialPlacement(RefereeCommandSnapshot initial,
        ComposeRefereeObservation observation, Func<CancellationToken, Task<string>> verifyTarget,
        Func<CancellationToken, Task<GameControllerContinuationState?>> readCurrentState,
        Func<string, byte[], CancellationToken, Task<SimulatorControlSendEvidence>> send,
        string runId, ILogger logger, WindowsMatchMcapArchiveEvidence archive) =>
        new(initial, verifyTarget, readCurrentState,
            (sequence, token) => observation.ReadPlacementRecheckAsync(initial, sequence, token),
            send, runId, logger, archive);

    internal static async Task ObserveMatchPlacementsAsync(RefereeLifecycleObservation sample,
        WindowsOfficialOutPlacement? officialPlacement, bool goalCenterEnabled,
        Func<RefereeLifecycleObservation, CancellationToken, Task> observeGoal, CancellationToken token,
        Func<bool>? hasPendingPostGame = null)
    {
        if (officialPlacement is not null)
            await officialPlacement.ObserveAsync(sample, token);
        if (goalCenterEnabled && hasPendingPostGame?.Invoke() != true)
            await observeGoal(sample, token);
    }

    internal static async Task<WindowsGoalPlacementEvidence?> TryBeginGoalCenterAttemptAsync(
        WindowsGoalPlacementObservation observation, RefereeCommandSnapshot initial,
        RefereeLifecycleObservation sample,
        Func<WindowsGoalPlacementEvidence, Task<bool>> checkInitial,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (observation.Current is not { Stop: not null } goal ||
            !observation.CanAttemptCenter(goal, initial, sample) ||
            !await checkInitial(goal).ConfigureAwait(false))
            return null;

        token.ThrowIfCancellationRequested();
        return observation.TryBeginCenterAttempt(goal, initial, sample) ? goal : null;
    }

    private static async Task<WindowsMatchVisionSample> ReadLinuxVisionAsync(ComposeMatchUdp udp, CancellationToken token, bool includeBalls = false)
    {
        while (true)
        {
            var datagram = await udp.ObserveAsync("vision", token);
            if (SSL_WrapperPacket.Parser.ParseFrom(datagram).Detection is { } detection)
                return new(detection.FrameNumber, detection.CameraId, detection.TCapture,
                    includeBalls ? detection.Balls.Where(ball => float.IsFinite(ball.X) && float.IsFinite(ball.Y))
                        .Select(ball => new WindowsMatchBallPosition(ball.X, ball.Y)).ToArray() : null);
        }
    }

    private static async Task<WindowsMatchVisionSample?> TryReadGoalVisionAsync(ComposeMatchUdp udp, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try { return await ReadLinuxVisionAsync(udp, deadline.Token, includeBalls: true); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or InvalidOperationException or Google.Protobuf.InvalidProtocolBufferException)
        { return null; }
    }

    internal static async Task<(T Transfer, RefereeMatchDeadline Recheck)> VerifyGoalOwnershipAsync<T>(
        Func<CancellationToken, Task<T>> verify, TimeProvider clock, RefereeMatchDeadline? matchDeadline,
        CancellationToken token)
    {
        var ownership = new RefereeMatchDeadline(clock, clock.GetTimestamp(), TimeSpan.FromSeconds(3));
        EnsurePlacementDispatchWindow(ownership, token, matchDeadline);
        using var timer = new CancellationTokenSource(ownership.Duration, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token);
        var transfer = await verify(linked.Token);
        EnsurePlacementDispatchWindow(ownership, linked.Token, matchDeadline);
        return (transfer, new RefereeMatchDeadline(clock, clock.GetTimestamp(), TimeSpan.FromSeconds(1)));
    }

    internal static void EnsurePlacementDispatchWindow(RefereeMatchDeadline deadline, CancellationToken token,
        RefereeMatchDeadline? matchDeadline = null)
    {
        token.ThrowIfCancellationRequested();
        if (deadline.Remaining <= TimeSpan.Zero || matchDeadline?.Remaining <= TimeSpan.Zero)
            throw new TimeoutException("The goal placement dispatch deadline expired before Docker dispatch.");
    }

    private async Task<GoalCenterTarget> VerifyGoalTargetAsync(IReadOnlyList<WindowsMatchRunningImageEvidence> images,
        CancellationToken token)
    {
        if (stack.GoalDispatchRecoveryFailed)
            throw new GoalDispatchGenerationUnavailableException();
        var helper = await VerifyPlacementOwnershipAsync(stack, runner, images, token);
        var simulator = images.Single(image => image.Service == "simulator").ContainerId!;
        async Task<string> ReadPidAsync(string id) =>
            await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                ["exec", id, "readlink", "/proc/self/ns/pid"], token);
        var pidNamespace = await ReadPidAsync(simulator);
        if (!Regex.IsMatch(pidNamespace, @"\Apid:\[[0-9]+\]\z", RegexOptions.CultureInvariant) ||
            await ReadPidAsync(helper) != pidNamespace)
            throw new GoalDispatchGenerationUnavailableException();
        return new(helper, pidNamespace);
    }

    private sealed class GoalDispatchGenerationUnavailableException() :
        InvalidOperationException("The verified Simulator or goal helper generation is unavailable.");

    internal sealed record GoalCenterTarget(string ContainerId, string PidNamespace)
    {
        internal string[] CreateArguments(GoalCenterDispatch guard, byte[] datagram) =>
            ["exec", "-i", "--env", $"DUCK_GOAL_SIMULATOR_PID_NAMESPACE={PidNamespace}",
                ContainerId, "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                GoalCenterDispatch.Option,
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(guard)),
                Convert.ToBase64String(datagram)];
    }

    internal static Task<string> VerifyOfficialPlacementTargetAsync(ComposeSimulationStack stack,
        IComposeCommandRunner runner, IReadOnlyList<WindowsMatchRunningImageEvidence> images,
        CancellationToken token) =>
        VerifyPlacementOwnershipAsync(stack, runner, images, token, "development-udp-transfer");

    internal static Task<string> VerifyPlacementOwnershipAsync(ComposeSimulationStack stack,
        IComposeCommandRunner runner, IReadOnlyList<WindowsMatchRunningImageEvidence> images,
        CancellationToken token) =>
        VerifyPlacementOwnershipAsync(stack, runner, images, token, ComposeSimulationStack.GoalDispatchService);

    private static async Task<string> VerifyPlacementOwnershipAsync(ComposeSimulationStack stack,
        IComposeCommandRunner runner, IReadOnlyList<WindowsMatchRunningImageEvidence> images,
        CancellationToken token, string transferService)
    {
        var goalDispatch = transferService == ComposeSimulationStack.GoalDispatchService;
        await stack.VerifyWindowsMatchEngineAsync(runner, token);
        string[] services = [ComposeSimulationStack.OwnerServiceName, "simulator", "game-controller", transferService];
        var expectedImages = services.Select(service => images.Single(item =>
            item.Service == service && item.VerificationStatus == "verified")).ToArray();
        var idsByService = await ReadPlacementContainerIdsAsync(stack, runner, services, token);
        var ids = new string[services.Length];
        for (var index = 0; index < services.Length; index++)
        {
            var service = services[index];
            if (!idsByService.TryGetValue(service, out var id) ||
                expectedImages[index].ContainerId is not { Length: > 0 } expectedId || id != expectedId)
            {
                if (goalDispatch &&
                    (service is ComposeSimulationStack.GoalDispatchService or "simulator"))
                    throw new GoalDispatchGenerationUnavailableException();
                throw new InvalidOperationException(goalDispatch
                    ? $"The owned {service} container changed before goal placement."
                    : $"The owned {service} container changed before official ball placement.");
            }
            ids[index] = id;
        }

        var json = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
            ["inspect", "--type", "container", .. ids], token);
        using var document = JsonDocument.Parse(json);
        var results = document.RootElement;
        if (results.ValueKind != JsonValueKind.Array || results.GetArrayLength() != ids.Length)
            throw new InvalidOperationException("The placement ownership snapshot did not contain all required containers.");

        string? sharedNamespace = null;
        for (var index = 0; index < services.Length; index++)
        {
            var service = services[index];
            var id = ids[index];
            var matches = results.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object &&
                ReadInspectString(item, "Id") == id).ToArray();
            if (matches.Length != 1 || !HasOwnedContainerLabels(stack, matches[0], service) ||
                !TryReadComposeOneOff(matches[0], out var isOneOff) || isOneOff ||
                ReadInspectString(matches[0], "Image") != expectedImages[index].RuntimeImage ||
                !matches[0].TryGetProperty("State", out var state) || state.ValueKind != JsonValueKind.Object ||
                !state.TryGetProperty("Running", out var running) || running.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException($"The owned {service} identity or running state changed before official ball placement.");

            var network = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                ["exec", id, "readlink", "/proc/self/ns/net"], token);
            if (!Regex.IsMatch(network, @"\Anet:\[[0-9]+\]\z", RegexOptions.CultureInvariant) ||
                sharedNamespace is not null && network != sharedNamespace)
                throw new InvalidOperationException($"The owned {service} does not share the match network namespace.");
            sharedNamespace = network;
        }

        await stack.VerifyWindowsMatchEngineAsync(runner, token);
        return ids[^1];
    }

    private static async Task<Dictionary<string, string>> ReadPlacementContainerIdsAsync(
        ComposeSimulationStack stack, IComposeCommandRunner runner, IReadOnlyCollection<string> expectedServices,
        CancellationToken token)
    {
        // Read one fresh, run-scoped snapshot rather than starting one Compose CLI process per service.
        // The inspect and Engine checks below still validate every identity and runtime property.
        var output = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
            ["ps", "--all", "--no-trunc", "--filter", $"label={DockerContainerSpec.RunLabel}={stack.RunId}",
                "--filter", $"label=com.docker.compose.project={stack.ProjectName}",
                "--format", "{{.ID}}|{{.Label \"com.docker.compose.project\"}}|{{.Label \"com.docker.compose.service\"}}|{{.Label \"com.docker.compose.oneoff\"}}"], token);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var expected = expectedServices.ToHashSet(StringComparer.Ordinal);
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('|', 4);
            if (fields.Length != 4 || string.IsNullOrWhiteSpace(fields[0]))
                throw new InvalidOperationException("The placement ownership snapshot contained a malformed container row.");

            // Compose's normal `compose ps` view excludes one-off containers. This Docker `ps --all`
            // snapshot includes them, so preserve that service-container behavior explicitly. Ignore
            // rows outside this Compose project before validating their service-specific labels; a
            // same-run diagnostic container need not have Compose labels at all.
            if (!StringComparer.Ordinal.Equals(fields[1], stack.ProjectName)) continue;
            if (string.IsNullOrWhiteSpace(fields[2]) || !bool.TryParse(fields[3], out var oneOff))
                throw new InvalidOperationException("The placement ownership snapshot contained malformed Compose labels.");
            if (oneOff || !expected.Contains(fields[2])) continue;
            if (!ids.TryAdd(fields[2], fields[0]))
                throw new InvalidOperationException($"The placement ownership snapshot contained duplicate {fields[2]} containers.");
        }
        return ids;
    }

    private async Task<SimulatorControlSendEvidence> SendOfficialPlacementAsync(
        string transferId, byte[] datagram, CancellationToken token)
    {
        var command = CreateOfficialPlacementCommand(transferId, datagram);
        var result = await runner.RunAsync(stack.DockerExecutable,
            ["--context", stack.DockerContextName!, .. command], token).ConfigureAwait(false);
        return ResolveSimulatorControlSendResult(result, datagram.Length);
    }

    internal static string[] CreateOfficialPlacementCommand(string transferId, byte[] datagram) =>
        ["exec", transferId, "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
            SimulatorControlDatagramSender.EvidenceSendOption, Convert.ToBase64String(datagram)];

    internal static async Task PermitGoalCenterAsync(TextReader output, TextWriter input,
        RefereeMatchDeadline deadline, RefereeMatchDeadline? matchDeadline, CancellationToken token,
        Action permissionStarted, long processStartedAt,
        Action<string, double?, double?>? reportTiming = null)
    {
        if (await output.ReadLineAsync(token) != GoalCenterDispatch.Ready)
            throw new IOException("Goal-center transfer did not become ready.");

        var readyObservedAt = TimeProvider.System.GetTimestamp();
        EnsurePlacementDispatchWindow(deadline, token, matchDeadline);
        var remaining = deadline.Remaining;
        if (matchDeadline?.Remaining is { } matchRemaining && matchRemaining < remaining)
            remaining = matchRemaining;
        if (remaining <= TimeSpan.Zero)
            throw new TimeoutException("The goal placement dispatch deadline expired before permission.");

        reportTiming?.Invoke("ready_observed", TimeProvider.System.GetElapsedTime(processStartedAt, readyObservedAt).TotalMilliseconds, null);
        reportTiming?.Invoke("permission_budget", null, remaining.TotalMilliseconds);

        var frame = remaining.Ticks.ToString("D8", System.Globalization.CultureInfo.InvariantCulture) + "\n";
        token.ThrowIfCancellationRequested();
        // From the first write, a broken pipe or a lost result cannot establish no send.
        permissionStarted();
        await input.WriteAsync(frame.AsMemory(), token);
        await input.FlushAsync(token);
        reportTiming?.Invoke("permission_written", TimeProvider.System.GetElapsedTime(processStartedAt).TotalMilliseconds,
            remaining.TotalMilliseconds);
    }

    internal static SimulatorControlSendEvidence ResolveGoalCenterSendResult(
        ComposeCommandResult result, int expectedPayloadBytes)
    {
        if (result.ExitCode == 0)
        {
            try
            {
                var evidence = JsonSerializer.Deserialize<SimulatorControlSendEvidence>(result.StandardOutput, JsonOptions);
                if (IsValidSimulatorControlSendEvidence(evidence, expectedPayloadBytes) ||
                    evidence is { Result: "goal_center_referee_changed" or "goal_center_deadline_expired" or "goal_center_permission_missing",
                        SendStartedAtUtc: null, SendReturnedAtUtc: null, SentBytes: null, ErrorType: null })
                    return evidence!;
            }
            catch (JsonException)
            {
                // Missing or malformed output cannot prove that no send occurred.
            }
        }

        return new("local_send_not_confirmed", null, null, null, null);
    }

    internal static SimulatorControlSendEvidence ResolveSimulatorControlSendResult(
        ComposeCommandResult result, int expectedPayloadBytes)
    {
        SimulatorControlSendEvidence? evidence = null;
        if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            try
            {
                evidence = JsonSerializer.Deserialize<SimulatorControlSendEvidence>(result.StandardOutput,
                    JsonOptions);
            }
            catch (JsonException)
            {
                // The process exit status remains authoritative for match behavior.
            }
        }

        var hasUdpEvidence = result.ExitCode == 0 &&
            IsValidSimulatorControlSendEvidence(evidence, expectedPayloadBytes);
        return new SimulatorControlSendEvidence(
            result.ExitCode == 0 ? "local_send_completed" : "local_send_not_confirmed",
            hasUdpEvidence ? evidence!.SendStartedAtUtc : null,
            hasUdpEvidence ? evidence!.SendReturnedAtUtc : null,
            hasUdpEvidence ? evidence!.SentBytes : null,
            hasUdpEvidence ? evidence!.ErrorType : null)
        {
            DockerExitCode = result.ExitCode,
            DockerStandardError = result.StandardError,
        };
    }

    private static bool IsValidSimulatorControlSendEvidence(
        SimulatorControlSendEvidence? evidence, int expectedPayloadBytes)
    {
        if (evidence is null || evidence.Result != "local_send_completed" ||
            evidence.SendStartedAtUtc is not { Offset: var startOffset } startedAt || startOffset != TimeSpan.Zero ||
            evidence.SendReturnedAtUtc is not { Offset: var returnedOffset } returnedAt || returnedOffset != TimeSpan.Zero ||
            startedAt == default || returnedAt == default || startedAt > returnedAt)
            return false;

        return evidence.SentBytes == expectedPayloadBytes && evidence.ErrorType is null;
    }

    private async Task VerifyRunningImagesAsync(List<WindowsMatchRunningImageEvidence> evidence, CancellationToken token)
    {
        foreach (var service in stack.Services)
        {
            var expected = preflight.Images.SingleOrDefault(candidate => candidate.Service == service.ServiceName);
            var goalHelper = service.ServiceName == ComposeSimulationStack.GoalDispatchService;
            var requiresPreflight = service.Image is not null && !goalHelper;
            var item = WindowsMatchRunningImageEvidence.Begin(service.ServiceName, expected, requiresPreflight);
            var evidenceIndex = StoreImageEvidence(evidence, -1, item, logger);
            try
            {
                if (!HasRequiredPreflightImage(requiresPreflight, expected))
                {
                    item = item.WithFailure("preflight_image_id_missing",
                        $"The fixed image preflight ID is missing for {service.ServiceName}.");
                    StoreImageEvidence(evidence, evidenceIndex, item, logger);
                    EnsureImageVerificationSucceeded(item, service.ServiceName);
                }

                var id = await ComposeAsync(token, "ps", "--quiet", service.ServiceName);
                item = item.WithContainerId(id);
                StoreImageEvidence(evidence, evidenceIndex, item, logger);
                if (!Regex.IsMatch(id, "\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant))
                    throw new InvalidOperationException($"No single owned container for {service.ServiceName}.");

                await stack.VerifyWindowsMatchEngineAsync(runner, token);
                var json = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                    ["inspect", "--type", "container", "--format", "{{json .}}", id], token);
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                item = CaptureRuntimeImageAfterOwnershipCheck(item, HasOwnedContainerLabels(root, service.ServiceName), () =>
                    (ReadInspectString(root, "Image"), ReadNestedInspectString(root, "Config", "Image")),
                    requirePlatformManifest: stack.WindowsMatchEngineId is not null && requiresPreflight,
                    containerInspection: root);
                StoreImageEvidence(evidence, evidenceIndex, item, logger);
                EnsureImageVerificationSucceeded(item, service.ServiceName);

                item = item with { VerificationStatus = "verified" };
                StoreImageEvidence(evidence, evidenceIndex, item, logger);
            }
            catch (Exception exception)
            {
                item = evidence[evidenceIndex];
                if (item.VerificationStatus is "pending" or "inspecting" or "captured")
                {
                    item = item.WithFailure("failed", exception.Message);
                    StoreImageEvidence(evidence, evidenceIndex, item, logger);
                }
                throw;
            }
        }
    }

    internal static void EnsureGoalHelperUsesTransferImage(bool enabled, IReadOnlyList<WindowsMatchRunningImageEvidence> images)
    {
        if (!enabled)
            return;
        var helper = images.Single(item => item.Service == ComposeSimulationStack.GoalDispatchService);
        var transfer = images.Single(item => item.Service == "development-udp-transfer");
        if (helper.RuntimeImage is not { Length: > 0 } id || id != transfer.RuntimeImage)
            throw new InvalidOperationException("The goal helper did not use the verified local transfer image.");
    }

    internal static bool HasRequiredPreflightImage(bool required, WindowsMatchImage? expected) =>
        !required || expected is not null && !string.IsNullOrWhiteSpace(expected.DefaultImageId) &&
        !string.IsNullOrWhiteSpace(expected.PlatformImageId);

    internal static void EnsureImageVerificationSucceeded(WindowsMatchRunningImageEvidence evidence, string serviceName)
    {
        switch (evidence.VerificationStatus)
        {
            case "captured":
            case "verified":
                return;
            case "ownership_mismatch":
                throw new InvalidOperationException($"Container ownership does not match {serviceName}.");
            case "image_mismatch":
                throw new InvalidOperationException($"The running image for {serviceName} differs from preflight.");
            case "runtime_image_missing":
                throw new InvalidOperationException($"The running container image is missing for {serviceName}.");
            case "preflight_image_id_missing":
                throw new InvalidOperationException($"The preflight image ID for {serviceName} is missing.");
            default:
                throw new InvalidOperationException($"Image verification did not complete for {serviceName}.");
        }
    }

    internal static WindowsMatchRunningImageEvidence CaptureRuntimeImageAfterOwnershipCheck(
        WindowsMatchRunningImageEvidence evidence,
        bool ownershipMatches,
        Func<(string? Image, string? ConfigImage)> readRuntimeImage,
        bool requirePlatformManifest = false, JsonElement containerInspection = default)
    {
        if (!ownershipMatches)
            return evidence.WithOwnershipFailure("Container ownership does not match the current run.");

        var (image, configImage) = readRuntimeImage();
        if (!requirePlatformManifest)
            return evidence.WithRuntimeImage(image, configImage);

        var manifest = containerInspection.ValueKind == JsonValueKind.Object &&
            containerInspection.TryGetProperty("ImageManifestDescriptor", out var descriptor) &&
            descriptor.ValueKind == JsonValueKind.Object ? descriptor : default;
        var manifestDigest = manifest.ValueKind == JsonValueKind.Object ? ReadInspectString(manifest, "digest") : null;
        var os = manifest.ValueKind == JsonValueKind.Object ? ReadNestedInspectString(manifest, "platform", "os") : null;
        var architecture = manifest.ValueKind == JsonValueKind.Object
            ? ReadNestedInspectString(manifest, "platform", "architecture") : null;
        return evidence.WithRuntimePlatformImage(image, configImage, manifestDigest,
            os is not null && architecture is not null ? $"{os}/{architecture}" : null);
    }

    private bool HasOwnedContainerLabels(JsonElement root, string serviceName) =>
        HasOwnedContainerLabels(stack, root, serviceName);

    private static bool HasOwnedContainerLabels(ComposeSimulationStack stack, JsonElement root, string serviceName)
    {
        if (!root.TryGetProperty("Config", out var config) || config.ValueKind != JsonValueKind.Object ||
            !config.TryGetProperty("Labels", out var labels) || labels.ValueKind != JsonValueKind.Object)
            return false;
        return ReadLabel(labels, DockerContainerSpec.OwnerLabel) == DockerContainerSpec.OwnerValue &&
            ReadLabel(labels, DockerContainerSpec.StackLabel) == stack.StackId &&
            ReadLabel(labels, DockerContainerSpec.RunLabel) == stack.RunId &&
            ReadLabel(labels, "com.docker.compose.project") == stack.ProjectName &&
            ReadLabel(labels, "com.docker.compose.service") == serviceName;
    }

    private static string? ReadLabel(JsonElement labels, string name) =>
        labels.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryReadComposeOneOff(JsonElement root, out bool oneOff)
    {
        oneOff = false;
        return root.TryGetProperty("Config", out var config) && config.ValueKind == JsonValueKind.Object &&
            config.TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object &&
            bool.TryParse(ReadLabel(labels, "com.docker.compose.oneoff"), out oneOff);
    }

    private static string? ReadInspectString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadNestedInspectString(JsonElement root, string parentName, string name) =>
        root.TryGetProperty(parentName, out var parent) && parent.ValueKind == JsonValueKind.Object &&
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static int StoreImageEvidence(List<WindowsMatchRunningImageEvidence> evidence, int index,
        WindowsMatchRunningImageEvidence item, ILogger<WindowsDevelopmentMatch> logger)
    {
        if (index < 0)
        {
            index = evidence.Count;
            evidence.Add(item);
        }
        else
        {
            evidence[index] = item;
        }
        var serialized = JsonSerializer.Serialize(item, JsonOptions);
        if (item.VerificationStatus is not ("pending" or "inspecting" or "captured" or "verified"))
            logger.LogWarning("WINDOWS_MATCH_IMAGE_EVIDENCE {Evidence}", serialized);
        else
            logger.LogInformation("WINDOWS_MATCH_IMAGE_EVIDENCE {Evidence}", serialized);
        return index;
    }

    private async Task<RuntimeVisionHealthResponse> WaitForVisionAsync(RuntimeVisionHealthResponse? previous,
        CancellationToken token)
    {
        var uri = new UriBuilder(await visionHealth.GetValueAsync(token)
            ?? throw new InvalidOperationException("The RuntimeHost diagnostic endpoint has not been allocated."))
        {
            Path = "/health/vision",
        }.Uri;
        if (!uri.IsLoopback)
            throw new InvalidOperationException("The RuntimeHost diagnostics must be on loopback.");
        while (true)
        {
            try
            {
                using var response = await http.GetAsync(uri, token);
                if (response.IsSuccessStatusCode)
                {
                    await using var body = await response.Content.ReadAsStreamAsync(token);
                    var current = await JsonSerializer.DeserializeAsync<RuntimeVisionHealthResponse>(body, JsonOptions, token);
                    if (current is not null && IsFreshTransport(current, previous))
                        return current;
                }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            await Task.Delay(250, token);
        }
    }

    internal static bool IsFreshTransport(RuntimeVisionHealthResponse current, RuntimeVisionHealthResponse? previous) =>
        current.Diagnostics.SuccessfullyDecodedCount > (previous?.Diagnostics.SuccessfullyDecodedCount ?? 0) &&
        current.Diagnostics.DecodeStatus == Duck.Testing.Diagnostics.DiagnosticDecodeStatus.Succeeded &&
        IPEndPoint.TryParse(current.Diagnostics.RemoteEndpoint, out var source) && IPAddress.IsLoopback(source.Address) &&
        current.Diagnostics.DecodeAgeUpperBound is { } age && age >= TimeSpan.Zero &&
        age <= Duck.Testing.Diagnostics.ServiceReceiveDiagnostics.FreshnessWindow &&
        current.Diagnostics.DecodeFailureCount == (previous?.Diagnostics.DecodeFailureCount ?? 0) &&
        current.TrackerOutput is { ActiveProfileName: "sim" } tracker &&
        tracker.PublishSuccessCount > (previous?.TrackerOutput?.PublishSuccessCount ?? 0) &&
        tracker.PublishFailureCount == (previous?.TrackerOutput?.PublishFailureCount ?? 0);

    private async Task<string> WaitForCraneTrackerAsync(CancellationToken token)
    {
        while (true)
        {
            var result = await stack.RunComposeAsync(runner, token,
                "exec", "-T", "crane", "timeout", "8s", "bash", "-lc",
                "source /root/ibis_ws/install/setup.bash && exec ros2 topic echo --qos-durability volatile --once /world_model");
            if (result.ExitCode == 0 && HasCraneTracker(result.StandardOutput))
                return result.StandardOutput;
            await Task.Delay(250, token);
        }
    }

    internal static bool HasCraneTracker(string output) =>
        Regex.IsMatch(output, @"(?im)^\s*tracker_detected:\s*true\s*$") &&
        Regex.IsMatch(output, @"(?im)^\s*available_tracker:\s*true\s*$");

    internal static ComposeMatchUdp CreateMatchUdp(ComposeSimulationStack stack, IComposeCommandRunner runner) =>
        new((token, arguments) => ComposeAsync(stack, runner, token, arguments), ballOnlyKickoff: stack.WindowsMatchEngineId is not null);

    private Task<string> ComposeAsync(CancellationToken token, params string[] arguments) =>
        ComposeAsync(stack, runner, token, arguments);

    private static async Task<string> ComposeAsync(
        ComposeSimulationStack stack, IComposeCommandRunner runner, CancellationToken token, string[] arguments)
    {
        var result = await stack.RunComposeAsync(runner, token, arguments);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Owned Compose {arguments[0]} failed ({result.ExitCode}): {result.StandardError.Trim()}");
        return result.StandardOutput.Trim();
    }

    private static async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(uri, token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public override void Dispose()
    {
        http.Dispose();
        base.Dispose();
    }
}

internal sealed record WindowsMatchRunningImageEvidence(
    string Service,
    string? ContainerId,
    string? PreflightReference,
    string? PreflightImageId,
    string? PlatformImageId,
    string? SelectedPlatform,
    bool RequiresPreflightImage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RuntimeImage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RuntimeConfigImage,
    string VerificationStatus,
    string? Failure)
{
    public string? PreflightPlatformDigest { get; init; }
    public string? RuntimeManifestDigest { get; init; }
    public string? RuntimePlatform { get; init; }

    internal static WindowsMatchRunningImageEvidence Begin(string service, WindowsMatchImage? expected,
        bool requiresPreflightImage = false) => new(
        service,
        null,
        expected?.Reference,
        expected?.DefaultImageId,
        expected?.PlatformImageId,
        expected?.Platform,
        requiresPreflightImage,
        null,
        null,
        "pending",
        null) { PreflightPlatformDigest = expected?.PlatformDigest };

    internal WindowsMatchRunningImageEvidence WithContainerId(string id) => this with { ContainerId = id };

    internal WindowsMatchRunningImageEvidence WithRuntimeImage(string? image, string? configImage)
    {
        var expectedImageId = PreflightImageId;
        var status = string.IsNullOrWhiteSpace(image)
            ? "runtime_image_missing"
            : RequiresPreflightImage && string.IsNullOrWhiteSpace(expectedImageId)
                ? "preflight_image_id_missing"
                : expectedImageId is not null && expectedImageId != image
                    ? "image_mismatch"
                    : "captured";
        return this with
        {
            RuntimeImage = image,
            RuntimeConfigImage = configImage,
            VerificationStatus = status,
            Failure = status switch
            {
                "runtime_image_missing" => "Runtime Image is missing from container inspect.",
                "preflight_image_id_missing" => "The fixed service preflight image ID is missing.",
                "image_mismatch" => "Runtime Image does not match the preflight image ID.",
                _ => null,
            },
        };
    }

    internal WindowsMatchRunningImageEvidence WithRuntimePlatformImage(
        string? image, string? configImage, string? manifestDigest, string? platform)
    {
        var observed = this with
        {
            RuntimeImage = image,
            RuntimeConfigImage = configImage,
            RuntimeManifestDigest = manifestDigest,
            RuntimePlatform = platform,
        };
        if (string.IsNullOrWhiteSpace(image))
            return observed.WithFailure("runtime_image_missing", "Runtime Image is missing from container inspect.");

        // The containerd store can report the index ID in ContainerInspect.Image and
        // the selected manifest ID in platform-specific ImageInspect.Id. Require the
        // container's own manifest and platform before accepting either ID.
        if ((image != PreflightImageId && image != PlatformImageId) ||
            SelectedPlatform != FixedMatchDocker.WindowsMatchPlatform || platform != SelectedPlatform ||
            !WindowsDevelopmentMatchInputs.HasManifestDigest(PreflightPlatformDigest) ||
            manifestDigest != PreflightPlatformDigest)
        {
            return observed.WithFailure("image_mismatch",
                "Runtime image ID, manifest digest or platform does not match the platform-specific preflight evidence.");
        }

        return observed with { VerificationStatus = "captured", Failure = null };
    }

    internal WindowsMatchRunningImageEvidence WithOwnershipFailure(string failure) => this with
    {
        VerificationStatus = "ownership_mismatch",
        Failure = failure,
    };

    internal WindowsMatchRunningImageEvidence WithFailure(string status, string failure) => this with
    {
        VerificationStatus = status,
        Failure = failure,
    };
}

internal sealed record WindowsMatchTrackerSample(string SourceName, string Uuid, uint FrameNumber, double Timestamp);
internal sealed record WindowsMatchBallPosition(float Xmm, float Ymm);
internal sealed record WindowsMatchVisionSample(uint FrameNumber, uint CameraId, double CaptureTime,
    IReadOnlyList<WindowsMatchBallPosition>? Balls = null);
internal sealed record WindowsMatchSimulatorSetupEvidence(
    string RunId, DateTimeOffset SendStartedAtUtc, DateTimeOffset? SendCompletedAtUtc, string LocalSendOutcome,
    string Acknowledgement, string Destination, int DatagramLength, string DatagramSha256,
    string RefereeCommandBeforeSend, string? RefereeStageBeforeSend, uint RefereeCommandCounterBeforeSend,
    ulong? RefereePacketTimestampBeforeSend, long? RefereeStageTimeLeftMicrosecondsBeforeSend,
    uint BlueScoreBeforeSend, uint YellowScoreBeforeSend, string? ErrorType);
internal sealed record WindowsMatchVisionObservationEvidence(
    DateTimeOffset StartedAtUtc, DateTimeOffset CompletedAtUtc, string Outcome, string SetupTimingStatus,
    DateTimeOffset? SimulatorSetupSendCompletedAtUtc, long? BaselineDecodedCount, long? ObservedDecodedCount,
    DateTimeOffset? LastReceivedAtUtc, string? RemoteEndpoint, string? ErrorType);
internal sealed record WindowsMatchTimedControlState(GameControllerContinuationState? State, DateTimeOffset ObservedAtUtc);
internal sealed record WindowsMatchTimedRefereeSnapshot(RefereeCommandSnapshot Snapshot, DateTimeOffset ObservedAtUtc);

internal sealed record WindowsMatchControlActionEvidence(
    string Action, DateTimeOffset SendStartedAtUtc, DateTimeOffset? SendCompletedAtUtc, string LocalSendOutcome,
    string Acknowledgement, WindowsMatchTimedControlState? LatestControllerStateBeforeSend,
    WindowsMatchTimedRefereeSnapshot? LatestRefereeBeforeSend, string? ErrorType,
    WindowsMatchTimedControlState? LatestControllerStateAfterSend = null,
    WindowsMatchTimedRefereeSnapshot? LatestRefereeAfterSend = null,
    int Attempt = 0, string? CommandName = null, string? ForTeam = null,
    DateTimeOffset? InitialGcOutputAtUtc = null, DateTimeOffset? WireSendStartedAtUtc = null,
    string GcResponse = "awaiting_initial_output", WindowsMatchTimedRefereeSnapshot? MatchConsistentReferee = null,
    DateTimeOffset? SendResultAtUtc = null, TimeSpan? SendResultElapsed = null);

internal sealed record WindowsMatchKickoffSummary(
    string Outcome, string NormalStartSend, string GcResponse, string Udp, int? Attempt,
    string? LastAction, string? LastActionSend, bool ClockVerified, string? LastPhase,
    long? LastApiClockMicroseconds, long? LastUdpClockMicroseconds, string? ClockCheckWindow,
    DateTimeOffset? LastClockCheckAtUtc, DateTimeOffset? ClockVerifiedAtUtc);

internal sealed class WindowsMatchStartDiagnostics(
    string runId = "", ILogger? logger = null, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private TimeSpan? window;
    private long windowStarted;
    private WindowsMatchControlActionEvidence? inFlight;
    private WindowsMatchControlActionEvidence? actionAtDeadline;
    private bool beganAfterDeadline;
    private int attempt;
    private DateTimeOffset? clockVerifiedAtUtc;
    private RefereeLifecycleObservation? lastClockSample;
    private DateTimeOffset? lastClockCheckAtUtc;
    private string? clockCheckWindow;
    internal WindowsMatchKickoffSummary? Summary { get; private set; }

    private bool enforceSendDeadline;
    private long? initialNormalStartSentAt;
    internal string KickoffDeadlineBasis { get; private set; } = "first_kickoff_offer";

    internal void StartWindow(TimeSpan budget, bool enforceSendDeadline = false, long? startedAt = null)
    {
        windowStarted = startedAt ?? time.GetTimestamp();
        window = budget;
        this.enforceSendDeadline = enforceSendDeadline;
        if (enforceSendDeadline)
            EmitDeadline(KickoffDeadlineBasis, budget);
    }

    internal long? StartNormalStartConfirmation(TimeSpan budget)
    {
        lock (gate)
        {
            if (initialNormalStartSentAt is not { } sentAt)
                return null;
            enforceSendDeadline = false;
            windowStarted = sentAt;
            window = budget;
            KickoffDeadlineBasis = "normal_start_local_send";
            EmitDeadline(KickoffDeadlineBasis, budget);
            return sentAt;
        }
    }

    private void EmitDeadline(string basis, TimeSpan budget)
    {
        if (logger is not null)
            WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
                "WINDOWS_MATCH_KICKOFF_DEADLINE run={RunId} stage=confirm_kickoff basis={Basis} budget_seconds={Budget}",
                runId, basis, budget.TotalSeconds));
    }

    internal void StartClockWindow(TimeSpan budget, RefereeCommandSnapshot kickoff)
    {
        if (logger is not null)
            WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
                "WINDOWS_MATCH_KICKOFF_DEADLINE run={RunId} stage=start basis=referee_normal_start counter={Counter} packet_us={Packet} budget_seconds={Budget}",
                runId, kickoff.CommandCounter, kickoff.PacketTimestamp, budget.TotalSeconds));
    }

    private bool WithinWindow => IsWithinWindow(time.GetTimestamp());

    private bool IsWithinWindow(long instant) =>
        window is null || time.GetElapsedTime(windowStarted, instant) < window;
    private readonly object gate = new();
    private readonly List<WindowsMatchControlActionEvidence> actions = [];
    private readonly List<WindowsMatchControlActionEvidence> lateActions = [];
    private WindowsMatchTimedControlState? latestController;
    private WindowsMatchTimedRefereeSnapshot? latestReferee;
    private bool isFrozen;

    internal void RecordClockSample(RefereeLifecycleObservation sample, bool verified, bool? withinDeadline = null,
        DateTimeOffset? checkedAtUtc = null)
    {
        var withinClockDeadline = withinDeadline ?? IsWithinWindow(time.GetTimestamp());
        var observedAtUtc = checkedAtUtc ?? time.GetUtcNow();
        lock (gate)
        {
            if (isFrozen) return;
            lastClockSample = sample;
            lastClockCheckAtUtc = observedAtUtc;
            clockCheckWindow = withinClockDeadline ? "within_deadline" : "after_deadline";
            if (verified)
                clockVerifiedAtUtc ??= observedAtUtc;
        }
    }

    internal void RecordControllerState(GameControllerContinuationState? state)
    {
        lock (gate)
        {
            if (isFrozen || !WithinWindow) return;
            latestController = new(state, time.GetUtcNow());
            if (actions.Count > 0)
                actions[^1] = actions[^1] with { LatestControllerStateAfterSend = latestController };
        }
    }

    internal void RecordReferee(RefereeCommandSnapshot snapshot)
    {
        lock (gate)
        {
            if (isFrozen || !WithinWindow) return;
            latestReferee = new(snapshot, time.GetUtcNow());
            if (actions.Count > 0)
                actions[^1] = actions[^1] with { LatestRefereeAfterSend = latestReferee };
        }
    }

    internal void RecordMatchConsistentReferee(RefereeCommandSnapshot snapshot, GameControllerMatchSnapshot target) =>
        RecordMatchConsistentReferee(snapshot, target, time.GetTimestamp(), time.GetUtcNow());

    internal void RecordMatchConsistentReferee(RefereeCommandSnapshot snapshot, GameControllerMatchSnapshot target,
        long matchedAt, DateTimeOffset observedAt)
    {
        lock (gate)
        {
            if (isFrozen || !IsWithinWindow(matchedAt) || actions.Count == 0) return;
            var action = actions[^1];
            if (action.MatchConsistentReferee is not null || action.SendCompletedAtUtc is null ||
                action.LatestRefereeBeforeSend is not { } before ||
                snapshot.BlueTeamName != target.BlueTeamName || snapshot.YellowTeamName != target.YellowTeamName ||
                !MatchesAction(action.Action, before.Snapshot, snapshot))
                return;

            var observed = new WindowsMatchTimedRefereeSnapshot(snapshot, observedAt);
            action = action with { MatchConsistentReferee = observed };
            actions[^1] = action;
            Emit("WINDOWS_MATCH_KICKOFF_UDP", action, observed.ObservedAtUtc, "match_consistent_packet_observed");
        }
    }

    internal bool BeginAction(GameControllerContinueAction action)
    {
        lock (gate)
        {
            if (isFrozen) return false;
            beganAfterDeadline = !WithinWindow;
            actionAtDeadline = null;
            inFlight = new(action.ToString(), time.GetUtcNow(), null, "send_in_progress",
                "acknowledgement_not_provided_by_control_send", latestController, latestReferee, null,
                Attempt: ++attempt, CommandName: GameControllerWebSocketControlClient.GetContinueActionName(action),
                ForTeam: "UNKNOWN");
            return true;
        }
    }

    internal void RecordSendMilestone(GameControllerSendMilestone milestone, Exception? error)
    {
        var instant = time.GetTimestamp();
        var now = time.GetUtcNow();
        if (milestone == GameControllerSendMilestone.SendFinished)
        {
            lock (gate)
            {
                if (enforceSendDeadline && error is null && IsWithinWindow(instant) &&
                    inFlight is { CommandName: "NORMAL_START", WireSendStartedAtUtc: not null })
                    initialNormalStartSentAt = instant;
            }
            CompleteAction(error, instant, now);
            return;
        }

        lock (gate)
        {
            if (isFrozen || inFlight is null) return;
            if (enforceSendDeadline && milestone == GameControllerSendMilestone.SendStarted && !IsWithinWindow(instant))
                throw new WindowsDevelopmentMatch.InitialKickoffDeadlineException();
            if (!IsWithinWindow(instant))
                actionAtDeadline ??= AtDeadline(inFlight);
            inFlight = milestone switch
            {
                GameControllerSendMilestone.InitialOutputReceived =>
                    inFlight with { InitialGcOutputAtUtc = now, GcResponse = "initial_output_received" },
                GameControllerSendMilestone.SendStarted => inFlight with { WireSendStartedAtUtc = now },
                _ => inFlight,
            };
        }
    }

    // A connection failure never enters the socket exchange. An already recorded result
    // also takes this path after cleanup, where it must not be recorded a second time.
    internal void CompleteAction(Exception? error) => CompleteAction(error, time.GetTimestamp(), time.GetUtcNow());

    private void CompleteAction(Exception? error, long instant, DateTimeOffset now)
    {
        lock (gate)
        {
            if (inFlight is not { } action) return;
            var withinWindow = IsWithinWindow(instant);
            if (!withinWindow)
                actionAtDeadline ??= AtDeadline(action);

            var outcome = error is null ? "send_completed_locally" :
                action.WireSendStartedAtUtc is null ? "not_sent" :
                error is OperationCanceledException ? "send_canceled_outcome_unknown" : "send_failed_outcome_unknown";
            var response = action.GcResponse;
            if (action.InitialGcOutputAtUtc is null && error is not null)
                response = error is OperationCanceledException
                    ? (withinWindow ? "initial_output_cancelled" : "initial_output_timeout")
                    : "initial_output_failed";
            action = action with
            {
                SendCompletedAtUtc = error is null ? now : null,
                LocalSendOutcome = outcome,
                GcResponse = response,
                ErrorType = error?.GetType().Name,
                SendResultAtUtc = now,
                SendResultElapsed = window is null ? null : time.GetElapsedTime(windowStarted, instant),
            };
            if (actionAtDeadline is not { } deadline)
            {
                actions.Add(action);
                Emit("WINDOWS_MATCH_KICKOFF_SEND", action, now, outcome);
            }
            else
            {
                if (!beganAfterDeadline)
                    actions.Add(deadline);
                lateActions.Add(action);
                Emit("WINDOWS_MATCH_KICKOFF_LATE_SEND", action, now, outcome);
            }
            inFlight = null;
        }
    }

    private static WindowsMatchControlActionEvidence AtDeadline(WindowsMatchControlActionEvidence action) => action with
    {
        LocalSendOutcome = action.WireSendStartedAtUtc is not null ? "send_in_progress" : "not_sent",
        GcResponse = action.InitialGcOutputAtUtc is null ? "initial_output_timeout" : action.GcResponse,
    };

    internal void Finish(string outcome)
    {
        lock (gate)
        {
            if (Summary is not null) return;
            isFrozen = true;
            var normalStart = actions.FindLast(a => a.CommandName == "NORMAL_START");
            var lastAction = actions.LastOrDefault();
            Summary = new(outcome, normalStart?.LocalSendOutcome ?? "not_sent",
                normalStart?.GcResponse ?? "not_requested",
                normalStart?.MatchConsistentReferee is not null ? "match_consistent_packet_observed" :
                    normalStart?.LatestRefereeAfterSend is not null ? "unverified_packet_observed" : "not_observed",
                normalStart?.Attempt, lastAction?.CommandName, lastAction?.LocalSendOutcome, clockVerifiedAtUtc is not null,
                lastClockSample?.ApiPhase, lastClockSample?.ApiStageTimeLeft?.Ticks / 10,
                lastClockSample?.Udp.StageTimeLeftMicroseconds, clockCheckWindow, lastClockCheckAtUtc, clockVerifiedAtUtc);
            if (logger is not null)
                WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
                    "WINDOWS_MATCH_KICKOFF_SUMMARY run={RunId} outcome={Outcome} command=NORMAL_START attempt={Attempt} send={Send} gc={GcResponse} udp={Udp} effect=unconfirmed last={LastAction}/{LastSend} clock_verified={ClockVerified} phase={Phase} clock_window={ClockWindow} clock_checked_at={ClockCheckedAt:O} api_clock_us={ApiClockUs} udp_clock_us={UdpClockUs}",
                    runId, Summary.Outcome, Summary.Attempt, Summary.NormalStartSend, Summary.GcResponse,
                    Summary.Udp, Summary.LastAction, Summary.LastActionSend, Summary.ClockVerified,
                    Summary.LastPhase, Summary.ClockCheckWindow, Summary.LastClockCheckAtUtc,
                    Summary.LastApiClockMicroseconds, Summary.LastUdpClockMicroseconds));
        }
    }

    private void Emit(string name, WindowsMatchControlActionEvidence action, DateTimeOffset at, string status)
    {
        if (logger is null) return;
        var before = action.LatestRefereeBeforeSend?.Snapshot;
        var observed = action.MatchConsistentReferee?.Snapshot;
        WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
            "{Event} run={RunId} attempt={Attempt} command={Command} utc={At:O} status={Status} gc={GcResponse} ack={Ack} for_team={Team} next_team={NextTeam} yellow={Yellow} blue={Blue} source={Source} before_counter={BeforeCounter} observed_counter={ObservedCounter} issued_us={IssuedUs} error={Error}",
            name, runId, action.Attempt, action.CommandName, at, status, action.GcResponse,
            action.Acknowledgement, action.ForTeam, action.LatestControllerStateBeforeSend?.State?.NextCommandForTeam,
            before?.YellowTeamName, before?.BlueTeamName, before?.SourceIdentifier, before?.CommandCounter,
            observed?.CommandCounter, observed?.CommandTimestamp, action.ErrorType));
    }

    private static bool MatchesAction(string action, RefereeCommandSnapshot before, RefereeCommandSnapshot after) =>
        Known(before.YellowTeamName) && after.YellowTeamName == before.YellowTeamName &&
        Known(before.BlueTeamName) && after.BlueTeamName == before.BlueTeamName &&
        Known(before.SourceIdentifier) && after.SourceIdentifier == before.SourceIdentifier &&
        before.PacketTimestamp is { } baseline && after.PacketTimestamp is { } timestamp && timestamp > baseline &&
        after.CommandTimestamp is { } issued && issued > baseline && issued <= timestamp &&
        after.CommandCounter == unchecked(before.CommandCounter + 1) &&
        action switch
        {
            nameof(GameControllerContinueAction.ResumeFromHalt) => after.Command == Referee.Types.Command.Stop,
            nameof(GameControllerContinueAction.NextCommand) => before.NextCommand is { } next && after.Command == next,
            nameof(GameControllerContinueAction.NormalStart) =>
                after.Command == Referee.Types.Command.NormalStart && after.Stage == Referee.Types.Stage.NormalFirstHalf,
            _ => false,
        };

    private static bool Known(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase);

    internal IReadOnlyList<WindowsMatchControlActionEvidence> LateSnapshot()
    {
        lock (gate) return lateActions.ToArray();
    }

    internal IReadOnlyList<WindowsMatchControlActionEvidence> Snapshot()
    {
        lock (gate) return actions.ToArray();
    }
}

internal sealed class RecordingGameControllerControlClient(
    IGameControllerControlClient inner, WindowsMatchStartDiagnostics diagnostics) : IGameControllerControlClient
{
    public Task<bool?> ReadAutoContinueAsync(CancellationToken cancellationToken) =>
        inner.ReadAutoContinueAsync(cancellationToken);

    public Task<bool> SetAutoContinueAsync(bool enabled, CancellationToken cancellationToken) =>
        inner.SetAutoContinueAsync(enabled, cancellationToken);

    public async Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
    {
        var state = await inner.ReadContinuationStateAsync(cancellationToken);
        diagnostics.RecordControllerState(state);
        return state;
    }

    public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
        RecordActionAsync(action, () => inner.SendContinueActionAsync(action, cancellationToken));

    internal async Task RecordActionAsync(GameControllerContinueAction action, Func<Task> send)
    {
        if (!diagnostics.BeginAction(action))
        {
            await send();
            return;
        }
        try
        {
            await send();
            diagnostics.CompleteAction(null);
        }
        catch (Exception exception)
        {
            diagnostics.CompleteAction(exception);
            throw;
        }
    }
}

internal sealed class RecordingRefereeCommandSource(
    IRefereeCommandSource inner, WindowsMatchStartDiagnostics diagnostics) : IRefereeCommandSource
{
    public async ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(uint? previousCommandCounter,
        CancellationToken cancellationToken)
    {
        var snapshot = await inner.WaitForChangeAsync(previousCommandCounter, cancellationToken);
        diagnostics.RecordReferee(snapshot);
        return snapshot;
    }
}

internal sealed class WindowsOfficialOutPlacement(
    RefereeCommandSnapshot initial,
    Func<CancellationToken, Task<string>> verifyTarget,
    Func<CancellationToken, Task<GameControllerContinuationState?>> readCurrentState,
    Func<long, CancellationToken, Task<RefereeLifecycleObservation>> readLatestObservation,
    Func<string, byte[], CancellationToken, Task<SimulatorControlSendEvidence>> send,
    string runId,
    ILogger logger,
    WindowsMatchMcapArchiveEvidence mcapArchiveEvidence)
{
    private (string Id, float? X, float? Y)? currentPlacement;
    private bool dispatched;
    private ulong? lastPacketTimestamp;

    private (uint Counter, Referee.Types.Command Command, string Reason)? lastSkip;

    internal async Task ObserveAsync(RefereeLifecycleObservation observation, CancellationToken token)
    {
        var udp = observation.Udp;
        var isPlacement = OfficialBallPlacement.TryGetPlacementTeam(udp.Command, out var placementTeam);

        void Skip(string reason)
        {
            var key = (udp.CommandCounter, udp.Command, reason);
            if (lastSkip == key) return;
            lastSkip = key;
            WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
                "WINDOWS_MATCH_OFFICIAL_PLACEMENT_SKIPPED run={RunId} counter={Counter} team={Team} reason={Reason}",
                runId, udp.CommandCounter, placementTeam, reason));
        }

        if (udp.SourceIdentifier != initial.SourceIdentifier ||
            udp.BlueTeamName != initial.BlueTeamName || udp.YellowTeamName != initial.YellowTeamName ||
            udp.PacketTimestamp is not { } observedAt || observedAt <= lastPacketTimestamp)
        {
            if (isPlacement) Skip("referee_stream_or_timestamp_mismatch");
            return;
        }
        lastPacketTimestamp = observedAt;

        if (!isPlacement)
        {
            currentPlacement = null;
            dispatched = false;
            return;
        }

        if (udp.OfficialPlacementEventId is not { } eventId)
        {
            Skip("placement_identity_missing");
            return;
        }
        if (udp.Stage is not (Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf) ||
            observation.ApiSnapshot is not { } api ||
            api.BlueTeamName != udp.BlueTeamName || api.YellowTeamName != udp.YellowTeamName ||
            string.IsNullOrWhiteSpace(initial.BlueTeamName) || string.IsNullOrWhiteSpace(initial.YellowTeamName) ||
            udp.BlueTeamName != initial.BlueTeamName || udp.YellowTeamName != initial.YellowTeamName ||
            udp.SourceIdentifier != initial.SourceIdentifier)
        {
            Skip("initial_gc_udp_mismatch");
            return;
        }

        var placement = (eventId, udp.DesignatedPositionX, udp.DesignatedPositionY);
        if (currentPlacement != placement)
        {
            currentPlacement = placement;
            dispatched = false;
        }
        if (dispatched)
        {
            Skip("already_dispatched");
            return;
        }

        var transferId = await verifyTarget(token);
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(token);
        refresh.CancelAfter(TimeSpan.FromSeconds(3));
        GameControllerContinuationState? current;
        RefereeLifecycleObservation latest;
        try
        {
            current = await readCurrentState(refresh.Token);
            if (current is not { Command: "BallPlacement", Phase: "BallPlacement" })
            {
                Skip("gc_placement_ended");
                return;
            }

            // Read the matched referee/API pair last, after the potentially slow Docker checks.
            latest = await readLatestObservation(observation.RequestSequence, refresh.Token);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested && !token.IsCancellationRequested)
        {
            Skip("recheck_timeout");
            return;
        }

        var freshUdp = latest.Udp;
        var freshApi = latest.ApiSnapshot;
        if (latest.RequestSequence > observation.RequestSequence &&
            freshUdp.SourceIdentifier == initial.SourceIdentifier &&
            freshUdp.BlueTeamName == initial.BlueTeamName && freshUdp.YellowTeamName == initial.YellowTeamName &&
            freshUdp.PacketTimestamp is { } freshAt && freshAt > observedAt)
        {
            lastPacketTimestamp = freshAt;
            if (freshUdp.Command != udp.Command || freshUdp.Stage != udp.Stage)
            {
                currentPlacement = null;
                dispatched = false;
            }
        }

        if (latest.RequestSequence <= observation.RequestSequence ||
            udp.PacketTimestamp is not { } previousTimestamp || freshUdp.PacketTimestamp is not { } timestamp ||
            timestamp <= previousTimestamp ||
            freshUdp.OfficialPlacementEventId != eventId ||
            freshUdp.CommandCounter != udp.CommandCounter || freshUdp.Command != udp.Command ||
            freshUdp.NextCommand != udp.NextCommand ||
            freshUdp.Stage != udp.Stage || freshUdp.SourceIdentifier != udp.SourceIdentifier ||
            freshUdp.BlueTeamName != udp.BlueTeamName || freshUdp.YellowTeamName != udp.YellowTeamName ||
            freshUdp.BlueScore != udp.BlueScore || freshUdp.YellowScore != udp.YellowScore ||
            freshUdp.DesignatedPositionX != udp.DesignatedPositionX ||
            freshUdp.DesignatedPositionY != udp.DesignatedPositionY ||
            freshApi is null || freshApi.BlueTeamName != freshUdp.BlueTeamName || freshApi.YellowTeamName != freshUdp.YellowTeamName ||
            !OfficialBallPlacement.IsEligibleOfficialPlacement(freshUdp, freshApi, current, placementTeam!,
                out var x, out var y, out _, out _, allowExtendedRestartCommands: true))
        {
            Skip("fresh_gc_udp_mismatch");
            return;
        }

        token.ThrowIfCancellationRequested();
        if (refresh.IsCancellationRequested)
        {
            Skip("recheck_timeout");
            return;
        }
        dispatched = true;

        SimulatorControlSendEvidence? sendEvidence = null;
        var result = "local_send_not_confirmed";
        var evidenceSource = "none";
        try
        {
            sendEvidence = await send(transferId, OfficialBallPlacement.CreateBallPlacementCommand(x, y), token);
            result = sendEvidence.Result;
            if (sendEvidence.SendStartedAtUtc is not null && sendEvidence.SendReturnedAtUtc is not null &&
                sendEvidence.SentBytes is not null)
                evidenceSource = "udp_socket_send";
            if (result != "local_send_completed")
                throw WindowsDevelopmentMatchInputs.CreateDockerFailureException("exec",
                    sendEvidence.DockerExitCode ?? 1, sendEvidence.DockerStandardError ?? "");
        }
        finally
        {
            WindowsDevelopmentMatch.TryLog(() => mcapArchiveEvidence.RecordPlacementSend(new WindowsMatchPlacementSendRecord(
                eventId, freshUdp.CommandCounter, placementTeam!, x, y, result,
                sendEvidence?.Result == "local_send_completed" ? sendEvidence.SendReturnedAtUtc : null,
                sendEvidence?.SentBytes, sendEvidence?.DockerExitCode)));
            WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
                "WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND run={RunId} episode={Episode} counter={Counter} team={Team} x_m={X} y_m={Y} send_started_at_utc={SendStartedAtUtc:O} send_returned_at_utc={SendReturnedAtUtc:O} sent_bytes={SentBytes} docker_exit={DockerExitCode} stderr_present={StderrPresent} result={Result} evidence={EvidenceSource} effect=unconfirmed",
                runId, eventId, freshUdp.CommandCounter, placementTeam, x, y,
                sendEvidence?.SendStartedAtUtc, sendEvidence?.SendReturnedAtUtc,
                sendEvidence?.SentBytes, sendEvidence?.DockerExitCode,
                !string.IsNullOrWhiteSpace(sendEvidence?.DockerStandardError), result, evidenceSource));
        }
    }
}

internal sealed class ComposeMatchUdp(Func<CancellationToken, string[], Task<string>> compose, bool ballOnlyKickoff = false)
    : IRefereePacketReceiver
{
    private static readonly string[] TransferExecutable =
        ["exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll"];

    private bool secondHalfSetup;

    internal byte[] CreateKickoffSetupCommand(bool blueTeamOnPositiveHalf) => ballOnlyKickoff
        ? SimulatorKickoffFixture.CreateBallOnlySetupCommand()
        : SimulatorKickoffFixture.CreateOwnHalfSetupCommand(blueTeamOnPositiveHalf);

    internal async Task PrepareSecondHalfAsync(RefereeCommandSnapshot sample, CancellationToken token)
    {
        // Apply the same kickoff setup policy once during second-half preparation.
        if (sample.Stage == Referee.Types.Stage.NormalSecondHalfPre &&
            sample.Command is Referee.Types.Command.Stop or Referee.Types.Command.PrepareKickoffBlue or Referee.Types.Command.PrepareKickoffYellow &&
            !secondHalfSetup && sample.BlueTeamOnPositiveHalf is { } bluePositive)
        {
            await SendSimulatorControlAsync(CreateKickoffSetupCommand(bluePositive), token);
            secondHalfSetup = true;
        }
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) =>
        await ObserveAsync("referee", cancellationToken);

    internal async Task<byte[]> ObserveAsync(string stream, CancellationToken token) =>
        Convert.FromBase64String(await compose(token, [.. TransferExecutable, "--observe", stream]));

    internal Task SendSimulatorControlAsync(byte[] datagram, CancellationToken token) =>
        compose(token, [.. TransferExecutable, "--send-simulator-control", Convert.ToBase64String(datagram)]);
}

/// <summary>Matches the owned controller API against fresh, actual referee packets from its shared Linux namespace.</summary>
internal sealed class ComposeRefereeObservation(
    IRefereeCommandSource referee,
    GameControllerStateClient api,
    string yellowTeam,
    Action<RefereeCommandSnapshot, GameControllerMatchSnapshot, long, DateTimeOffset>? observeMatch = null) : IRefereeLifecycleObservationSource
{
    private long sequence;
    private ulong? previousPacketTimestamp;

    private RefereeLifecycleObservation? pending;

    internal bool HasPendingPostGame => pending?.Udp.Stage == Referee.Types.Stage.PostGame;

    internal async Task<RefereeLifecycleObservation> PeekNextAsync(long previousRequestSequence, CancellationToken token)
    {
        if (pending is { } cached && cached.RequestSequence > previousRequestSequence) return cached;
        return pending = await ReadNextAsync(previousRequestSequence, token);
    }

    internal async Task<RefereeLifecycleObservation> ReadPlacementRecheckAsync(
        RefereeCommandSnapshot initial, long previousRequestSequence, CancellationToken token)
    {
        var sample = await WaitForNextAsync(previousRequestSequence, token);
        if (sample.Udp.Stage == Referee.Types.Stage.PostGame &&
            sample.Udp.SourceIdentifier == initial.SourceIdentifier &&
            sample.Udp.BlueTeamName == initial.BlueTeamName && sample.Udp.YellowTeamName == initial.YellowTeamName &&
            sample.ApiSnapshot is { } state &&
            state.BlueTeamName == initial.BlueTeamName && state.YellowTeamName == initial.YellowTeamName)
            pending = sample;
        return sample;
    }

    public Task<RefereeLifecycleObservation> WaitForNextAsync(long previousRequestSequence, CancellationToken token)
    {
        var cached = pending;
        pending = null;
        if (cached is not null && cached.RequestSequence > previousRequestSequence)
            return Task.FromResult(cached);
        return ReadNextAsync(previousRequestSequence, token);
    }

    private async Task<RefereeLifecycleObservation> ReadNextAsync(
        long previousRequestSequence, CancellationToken cancellationToken)
    {
        while (true)
        {
            var udp = await referee.WaitForChangeAsync(null, cancellationToken);
            // The UDP packet is already available when the API read starts, so the parsed API
            // response is the later of the two evidence timestamps, before socket teardown.
            var read = await api.ReadTimedMatchStateAsync(cancellationToken);
            if (udp.YellowTeamName == yellowTeam && udp.PacketTimestamp is { } timestamp &&
                (previousPacketTimestamp is not { } previous || timestamp > previous) &&
                read is { Snapshot: var state } && GameControllerStateMapping.TryParseStage(state.Stage, out var stage) &&
                stage == udp.Stage && GameControllerStateMapping.MatchesUdpCommand(state, udp) &&
                state.BlueScore == udp.BlueScore && state.YellowScore == udp.YellowScore)
            {
                observeMatch?.Invoke(udp, state, read.ParsedAtTimestamp, read.ParsedAtUtc);
                previousPacketTimestamp = timestamp;
                sequence = checked(Math.Max(sequence, previousRequestSequence) + 1);
                return new(sequence, udp, state.Command.ToString(), state.Phase.ToString(), state.Stage,
                    state.StageTimeLeft, state) { MatchedAtTimestamp = read.ParsedAtTimestamp };
            }

            await Task.Delay(100, cancellationToken);
        }
    }
}
