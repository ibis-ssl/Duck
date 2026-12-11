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
    ResourceNotificationService notifications,
    IHostApplicationLifetime lifetime,
    ILogger<WindowsDevelopmentMatch> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(5);
    private readonly IComposeCommandRunner runner = new DockerComposeCommandRunner();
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

            var control = new RecordingGameControllerControlClient(
                new GameControllerWebSocketControlClient(endpoint, ConnectAsync, startDiagnostics.RecordSendMilestone), startDiagnostics);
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
            var setupDatagram = SimulatorKickoffFixture.CreateOwnHalfSetupCommand(bluePositive);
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

            var separateClockDeadline = stack.WindowsMatchEngineId is not null;
            var officialOutPlacement = stack.WindowsMatchEngineId is not null
                ? new WindowsOfficialOutPlacement(initial.Udp,
                    token => VerifyOfficialPlacementTargetAsync(imageEvidence, token),
                    token => gcState.ReadContinuationStateAsync(token), observation.WaitForNextAsync,
                    SendOfficialPlacementAsync, stack.RunId, logger)
                : null;
            var autoContinueEnabled = false;
            async Task EnableAutoContinueAsync(CancellationToken token)
            {
                if (autoContinueEnabled)
                    return;
                if (!await driver.SetAutoContinueAsync(true, token))
                    throw new InvalidOperationException("The Game Controller did not confirm autoContinue after kickoff.");
                autoContinueEnabled = true;
            }

            async Task ObserveInitialPlacementAsync(RefereeLifecycleObservation sample, CancellationToken token)
            {
                if (sample.Udp.Command == Referee.Types.Command.Stop)
                {
                    if (sample.Udp.SuccessfulTouchLinePlacementTeam is not null)
                    {
                        await EnableAutoContinueAsync(token);
                        return;
                    }

                    var current = await gcState.ReadContinuationStateAsync(token);
                    if (CanStartOpeningPlacement(sample.ApiSnapshot!, current))
                        await EnableAutoContinueAsync(token);
                    return;
                }

                // Keep the controller at the placement-result STOP until its official success is observed.
                if (autoContinueEnabled)
                {
                    if (!await driver.SetAutoContinueAsync(false, token))
                        throw new InvalidOperationException("The Game Controller did not pause automatic continuation during opening placement.");
                    autoContinueEnabled = false;
                }
                await officialOutPlacement!.ObserveAsync(sample, token);
            }

            RefereeMatchDeadline? matchDeadline = null;
            RefereeLifecycleObservation? confirmedKickoff = null;
            stage = separateClockDeadline ? "confirm_kickoff" : "start";
            using (var start = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                var confirmationBegan = TimeProvider.System.GetTimestamp();
                startDiagnostics.StartWindow(StartTimeout);
                start.CancelAfter(StartTimeout);
                try
                {
                    if (separateClockDeadline)
                        TryLog(() => logger.LogInformation("WINDOWS_MATCH_KICKOFF_DEADLINE run={RunId} stage=confirm_kickoff basis=first_kickoff_offer budget_seconds={Budget}",
                            stack.RunId, StartTimeout.TotalSeconds));
                    kickoff = await driver.DriveToActiveAsync(start.Token);
                    if (separateClockDeadline)
                    {
                        confirmedKickoff = await ConfirmInitialKickoffAsync(initial.Udp, kickoff, observation.WaitForNextAsync, start.Token);
                        kickoff = confirmedKickoff.Udp;
                    }
                    start.Token.ThrowIfCancellationRequested();
                    if (separateClockDeadline && TimeProvider.System.GetElapsedTime(confirmationBegan) >= StartTimeout)
                        throw new InitialKickoffDeadlineException();
                    stage = "start";
                    matchDeadline = await WaitForInitialClockAsync(kickoff, progress, observation.WaitForNextAsync, startDiagnostics,
                        separateClockDeadline ? stoppingToken : start.Token, separateClockDeadline,
                        onOpeningPlacement: officialOutPlacement is null ? null : ObserveInitialPlacementAsync,
                        confirmedKickoff: confirmedKickoff);
                    startDiagnostics.Finish("clock_verified");
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested &&
                    exception is OperationCanceledException or InitialKickoffDeadlineException)
                {
                    var confirmationTimeout = stage == "confirm_kickoff";
                    startDiagnostics.Finish(confirmationTimeout ? "kickoff_confirmation_timeout" : "start_timeout");
                    if (separateClockDeadline)
                        TryLog(() => logger.LogWarning("WINDOWS_MATCH_KICKOFF_TIMEOUT run={RunId} stage={Stage} basis={Basis} budget_seconds={Budget}",
                            stack.RunId, stage, confirmationTimeout ? "first_kickoff_offer" : startDiagnostics.ClockDeadlineBasis,
                            (confirmationTimeout ? StartTimeout : startDiagnostics.ClockDeadlineBudget).TotalSeconds));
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
                        ? "Initial kickoff did not reach a verified referee NORMAL_START within ten seconds of the kickoff offer."
                        : separateClockDeadline
                            ? "The match did not verify an advancing stage clock within the applicable kickoff or restart deadline."
                            : "Initial kickoff did not reach RUNNING with a decreasing stage clock within ten seconds.", exception);
                }
                finally
                {
                    (postSetupVisionTask, postSetupVision) = SchedulePostSetupVisionObservation(after,
                        simulatorSetup?.SendCompletedAtUtc);
                }
            }

            stage = "match";
            logger.LogInformation("Windows match is in play and the stage clock is advancing.");
            using var match = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var remainingMatchDuration = matchDeadline?.Remaining ?? MaximumDuration;
            if (remainingMatchDuration <= TimeSpan.Zero)
                throw new TimeoutException("The match duration elapsed before POST_GAME.");
            match.CancelAfter(remainingMatchDuration);
            await EnableAutoContinueAsync(match.Token);
            termination = await driver.ContinueMatchUntilPostGameAsync(kickoff, MaximumDuration, stoppingToken,
                async (sample, token) =>
                {
                    if (officialOutPlacement is not null)
                        await officialOutPlacement.ObserveAsync(sample, token);
                    await udp.PrepareSecondHalfAsync(sample.Udp, token);
                }, diagnostic => continuationDiagnostics.Add(diagnostic with { RunId = stack.RunId }), matchDeadline);
            if (!termination.IsSuccess)
                throw new TimeoutException("The match duration elapsed before POST_GAME.");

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
                    runningImages = imageEvidence, trackerTransport,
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

    internal static bool CanStartOpeningPlacement(
        GameControllerMatchSnapshot api, GameControllerContinuationState? current) =>
        api is { Command: GameControllerCommandKind.Stop, Phase: GameControllerMatchPhase.Stop,
            PlacementX: not null, PlacementY: not null } &&
        current is { Command: "Stop", Phase: "Stop" } &&
        current.Stage == api.Stage && current.BlueScore == api.BlueScore && current.YellowScore == api.YellowScore &&
        current.NextCommand == api.NextCommand && current.NextCommandForTeam == api.NextCommandForTeam &&
        current.PlacementX == api.PlacementX && current.PlacementY == api.PlacementY &&
        current.ContinueActions.Any(action => action is
        {
            Type: "BALL_PLACEMENT_START", State: "READY_AUTO", ForTeam: "BLUE" or "YELLOW", HasContinuationIssues: false,
        });

    internal static async Task<RefereeLifecycleObservation> ConfirmInitialKickoffAsync(
        RefereeCommandSnapshot initial, RefereeCommandSnapshot rawKickoff,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext, CancellationToken token)
    {
        var cursor = 0L;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var sample = await waitForNext(cursor, token);
            cursor = sample.RequestSequence;
            var udp = sample.Udp;
            if (udp.CommandCounter > rawKickoff.CommandCounter)
                throw new InvalidOperationException("The referee command advanced before the Game Controller confirmed NORMAL_START.");
            if (udp.CommandCounter == rawKickoff.CommandCounter &&
                udp.Command == Referee.Types.Command.NormalStart &&
                udp.Stage is Referee.Types.Stage.NormalFirstHalfPre or Referee.Types.Stage.NormalFirstHalf &&
                rawKickoff.PacketTimestamp is > 0 and var rawTimestamp &&
                udp.PacketTimestamp >= rawTimestamp &&
                udp.BlueTeamName == initial.BlueTeamName && udp.YellowTeamName == initial.YellowTeamName &&
                udp.SourceIdentifier == initial.SourceIdentifier && udp.SourceIdentifier == rawKickoff.SourceIdentifier &&
                !string.IsNullOrWhiteSpace(udp.BlueTeamName) && !string.IsNullOrWhiteSpace(udp.YellowTeamName) &&
                sample.ApiSnapshot is { Command: GameControllerCommandKind.NormalStart } api &&
                api.BlueTeamName == udp.BlueTeamName && api.YellowTeamName == udp.YellowTeamName &&
                api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore &&
                GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) && apiStage == udp.Stage)
                return sample;
        }
    }

    internal static async Task<RefereeMatchDeadline?> WaitForInitialClockAsync(
        RefereeCommandSnapshot kickoff, RefereeMatchProgress progress,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext,
        WindowsMatchStartDiagnostics diagnostics, CancellationToken cancellationToken,
        bool separateClockDeadline, TimeProvider? timeProvider = null,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? onOpeningPlacement = null,
        RefereeLifecycleObservation? confirmedKickoff = null)
    {
        if (separateClockDeadline && kickoff.PacketTimestamp is not > 0)
            throw new InvalidOperationException("The confirmed NORMAL_START is missing its referee packet timestamp.");

        var time = timeProvider ?? TimeProvider.System;
        var began = time.GetTimestamp();
        using var deadline = separateClockDeadline ? new CancellationTokenSource(StartTimeout, time) : null;
        using var linked = deadline is null ? null :
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked?.Token ?? cancellationToken;
        if (separateClockDeadline)
            diagnostics.StartClockWindow(StartTimeout, kickoff);

        var cursor = confirmedKickoff?.RequestSequence ?? 0L;
        var latestOpeningPacket = kickoff.PacketTimestamp;
        var sawRunning = confirmedKickoff is
        {
            Udp.Stage: Referee.Types.Stage.NormalFirstHalf,
            ApiSnapshot.Phase: GameControllerMatchPhase.Running,
        };
        string? openingEpisode = null;
        Referee.Types.Command? restart = null;
        uint? placementCounter = null;
        string? openingPlacementTeam = null;
        (float? X, float? Y) openingPlacementPosition = default;
        var placementSucceeded = false;
        long? openingPlacementBegan = null;
        long? restartClockBegan = null;
        CancellationTokenSource? openingPlacementDeadline = null;
        CancellationTokenSource? openingPlacementWait = null;
        CancellationTokenSource? restartDeadline = null;
        CancellationTokenSource? restartWait = null;
        try
        {
            while (progress.Evidence is null)
            {
                token.ThrowIfCancellationRequested();
                var sample = await waitForNext(cursor, token);
                cancellationToken.ThrowIfCancellationRequested();
                var checkedAt = time.GetTimestamp();
                bool? withinDeadline = deadline is null ? null :
                    (openingPlacementBegan is not { } placementBegan ||
                        time.GetElapsedTime(placementBegan, checkedAt) < MaximumDuration) &&
                    (restartClockBegan is { } restartBegan
                        ? time.GetElapsedTime(restartBegan, checkedAt) < StartTimeout
                        : openingPlacementBegan is not null || time.GetElapsedTime(began, checkedAt) < StartTimeout);
                DateTimeOffset? checkedAtUtc = separateClockDeadline ? time.GetUtcNow() : null;
                if (withinDeadline == false)
                {
                    diagnostics.RecordClockSample(sample, verified: false, withinDeadline, checkedAtUtc);
                    throw new InitialKickoffDeadlineException();
                }
                // The wait timer cannot invalidate a sample already judged against the deadline.
                cancellationToken.ThrowIfCancellationRequested();
                cursor = sample.RequestSequence;
                var udp = sample.Udp;
                if (onOpeningPlacement is null && udp.CommandCounter != kickoff.CommandCounter)
                    throw new InvalidOperationException("The initial kickoff ended before in-play clock progress was verified.");
                if (separateClockDeadline &&
                    (udp.PacketTimestamp is not { } packetTimestamp || packetTimestamp <= kickoff.PacketTimestamp ||
                        udp.SourceIdentifier != kickoff.SourceIdentifier ||
                        udp.BlueTeamName != kickoff.BlueTeamName || udp.YellowTeamName != kickoff.YellowTeamName))
                    continue;

                if (onOpeningPlacement is not null)
                {
                    if (udp.PacketTimestamp <= latestOpeningPacket || udp.CommandCounter < kickoff.CommandCounter)
                        continue;
                    latestOpeningPacket = udp.PacketTimestamp;
                    var api = sample.ApiSnapshot;
                    var matchesMatch = udp.Stage == Referee.Types.Stage.NormalFirstHalf &&
                        udp.BlueScore == kickoff.BlueScore && udp.YellowScore == kickoff.YellowScore &&
                        api is not null && api.Stage == "NORMAL_FIRST_HALF" &&
                        api.BlueTeamName == udp.BlueTeamName && api.YellowTeamName == udp.YellowTeamName &&
                        api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore &&
                        GameControllerStateMapping.MatchesUdpCommand(api, udp);

                    if (udp.CommandCounter == kickoff.CommandCounter && openingEpisode is null)
                    {
                        if (!matchesMatch || udp.Command != Referee.Types.Command.NormalStart)
                            continue;
                        sawRunning |= api!.Phase == GameControllerMatchPhase.Running;
                    }
                    else
                    {
                        if (!sawRunning)
                            throw new InvalidOperationException("The initial kickoff ended before RUNNING was verified.");
                        if (!matchesMatch)
                            continue;

                        var isStop = udp.Command == Referee.Types.Command.Stop;
                        var isPlacement = OfficialBallPlacement.TryGetPlacementTeam(udp.Command, out var placementTeam);
                        var matchesRestart = api!.NextCommand == "DIRECT" &&
                            (api.NextCommandForTeam, udp.NextCommand) is
                                (("BLUE", Referee.Types.Command.DirectFreeBlue) or ("YELLOW", Referee.Types.Command.DirectFreeYellow)) &&
                            (restart is null || restart == udp.NextCommand);
                        var matchesPosition = udp.DesignatedPositionX is { } udpX && udp.DesignatedPositionY is { } udpY &&
                            api.PlacementX is { } gcX && api.PlacementY is { } gcY &&
                            float.IsFinite(udpX) && float.IsFinite(udpY) && float.IsFinite(gcX) && float.IsFinite(gcY) &&
                            Math.Abs(udpX / 1000f - gcX) <= 0.001f && Math.Abs(udpY / 1000f - gcY) <= 0.001f;

                        // GC issues STOP on placement success before its scheduled DIRECT restart.
                        if (placementCounter is { } placementAt && udp.CommandCounter == placementAt + 1 && isStop)
                        {
                            placementSucceeded = udp.TouchLineRestartEventId == openingEpisode &&
                                (udp.SuccessfulTouchLinePlacementTeam, openingPlacementTeam) is
                                    ((Team.Blue, "BLUE") or (Team.Yellow, "YELLOW")) &&
                                matchesPosition && (api.PlacementX, api.PlacementY) == openingPlacementPosition && matchesRestart;
                            if (placementSucceeded)
                                await onOpeningPlacement(sample, token);
                            continue;
                        }

                        if (placementSucceeded && placementCounter is { } placedAt && udp.CommandCounter == placedAt + 2 &&
                            udp.Command == restart && api!.Phase == GameControllerMatchPhase.Running)
                        {
                            if (restartClockBegan is null)
                            {
                                restartClockBegan = checkedAt;
                                restartDeadline = new CancellationTokenSource(StartTimeout, time);
                                restartWait = CancellationTokenSource.CreateLinkedTokenSource(openingPlacementWait!.Token, restartDeadline.Token);
                                token = restartWait.Token;
                                diagnostics.StartClockWindow(StartTimeout, udp, "verified_direct_restart");
                            }
                            progress.Observe(sample, allowDirectRestart: true);
                            diagnostics.RecordClockSample(sample, progress.Evidence is not null, withinDeadline, checkedAtUtc);
                            continue;
                        }

                        if (restartClockBegan is not null && udp.CommandCounter > placementCounter!.Value + 2)
                            throw new InvalidOperationException("The opening restart ended before in-play clock progress was verified.");

                        if (restartClockBegan is not null || (!isStop && !isPlacement) || udp.TouchLineRestartEventId is not { } episode ||
                            (openingEpisode is not null && episode != openingEpisode) ||
                            udp.CommandCounter != kickoff.CommandCounter + (isStop ? 1u : 2u) ||
                            (placementCounter is not null && isStop) || !matchesRestart || !matchesPosition ||
                            udp.SuccessfulTouchLinePlacementTeam is not null ||
                            (isPlacement && (udp.OfficialPlacementEventId != episode || api.PhaseForTeam != placementTeam)))
                            continue;

                        openingEpisode = episode;
                        restart = udp.NextCommand;
                        if (isPlacement && openingPlacementBegan is null)
                        {
                            placementCounter = udp.CommandCounter;
                            openingPlacementTeam = placementTeam;
                            openingPlacementPosition = (api.PlacementX, api.PlacementY);
                            openingPlacementBegan = checkedAt;
                            openingPlacementDeadline = new CancellationTokenSource(MaximumDuration, time);
                            openingPlacementWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, openingPlacementDeadline.Token);
                            token = openingPlacementWait.Token;
                            diagnostics.StartClockWindow(MaximumDuration, udp, "verified_opening_placement");
                        }
                        await onOpeningPlacement(sample, token);
                        continue;
                    }
                }
                progress.Observe(sample);
                diagnostics.RecordClockSample(sample, progress.Evidence is not null, withinDeadline, checkedAtUtc);
            }
            return openingPlacementBegan is { } matchBegan ? new(time, matchBegan, MaximumDuration) : null;
        }
        finally
        {
            restartWait?.Dispose();
            restartDeadline?.Dispose();
            openingPlacementWait?.Dispose();
            openingPlacementDeadline?.Dispose();
        }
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

    private static async Task<WindowsMatchVisionSample> ReadLinuxVisionAsync(ComposeMatchUdp udp, CancellationToken token)
    {
        while (true)
        {
            var datagram = await udp.ObserveAsync("vision", token);
            if (SSL_WrapperPacket.Parser.ParseFrom(datagram).Detection is { } detection)
                return new(detection.FrameNumber, detection.CameraId, detection.TCapture);
        }
    }

    private async Task<string> VerifyOfficialPlacementTargetAsync(
        IReadOnlyList<WindowsMatchRunningImageEvidence> images, CancellationToken token)
    {
        string? sharedNamespace = null;
        string? transferId = null;
        foreach (var service in new[] { ComposeSimulationStack.OwnerServiceName, "simulator", "game-controller", "development-udp-transfer" })
        {
            var expected = images.Single(item => item.Service == service && item.VerificationStatus == "verified");
            if (expected.ContainerId is not { } id || await ComposeAsync(token, "ps", "--quiet", service) != id)
                throw new InvalidOperationException($"The owned {service} container changed before official ball placement.");

            await stack.VerifyWindowsMatchEngineAsync(runner, token);
            var json = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                ["inspect", "--type", "container", "--format", "{{json .}}", id], token);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!HasOwnedContainerLabels(root, service) || ReadInspectString(root, "Image") != expected.RuntimeImage)
                throw new InvalidOperationException($"The owned {service} identity changed before official ball placement.");

            var network = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                ["exec", id, "readlink", "/proc/self/ns/net"], token);
            if (!Regex.IsMatch(network, @"\Anet:\[[0-9]+\]\z", RegexOptions.CultureInvariant) ||
                sharedNamespace is not null && network != sharedNamespace)
                throw new InvalidOperationException($"The owned {service} does not share the match network namespace.");
            sharedNamespace = network;
            if (service == "development-udp-transfer")
                transferId = id;
        }

        await stack.VerifyWindowsMatchEngineAsync(runner, token);
        return transferId!;
    }

    private Task SendOfficialPlacementAsync(string transferId, byte[] datagram, CancellationToken token) =>
        WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
            ["exec", transferId, "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                "--send-simulator-control", Convert.ToBase64String(datagram)], token);

    private async Task VerifyRunningImagesAsync(List<WindowsMatchRunningImageEvidence> evidence, CancellationToken token)
    {
        foreach (var service in stack.Services)
        {
            var expected = preflight.Images.SingleOrDefault(candidate => candidate.Service == service.ServiceName);
            var item = WindowsMatchRunningImageEvidence.Begin(service.ServiceName, expected, service.Image is not null);
            var evidenceIndex = StoreImageEvidence(evidence, -1, item, logger);
            try
            {
                if (!HasRequiredPreflightImage(service.Image is not null, expected))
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
                    requirePlatformManifest: stack.WindowsMatchEngineId is not null && service.Image is not null,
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

    private bool HasOwnedContainerLabels(JsonElement root, string serviceName)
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
        new((token, arguments) => ComposeAsync(stack, runner, token, arguments));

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
internal sealed record WindowsMatchVisionSample(uint FrameNumber, uint CameraId, double CaptureTime);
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

    internal void StartWindow(TimeSpan budget)
    {
        windowStarted = time.GetTimestamp();
        window = budget;
    }

    internal string ClockDeadlineBasis { get; private set; } = "referee_normal_start";
    internal TimeSpan ClockDeadlineBudget { get; private set; } = TimeSpan.FromSeconds(10);

    internal void StartClockWindow(TimeSpan budget, RefereeCommandSnapshot kickoff, string basis = "referee_normal_start")
    {
        ClockDeadlineBasis = basis;
        ClockDeadlineBudget = budget;
        if (logger is not null)
            WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
                "WINDOWS_MATCH_KICKOFF_DEADLINE run={RunId} stage=start basis={Basis} counter={Counter} packet_us={Packet} budget_seconds={Budget}",
                runId, basis, kickoff.CommandCounter, kickoff.PacketTimestamp, budget.TotalSeconds));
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

    internal void RecordMatchConsistentReferee(RefereeCommandSnapshot snapshot, GameControllerMatchSnapshot target)
    {
        lock (gate)
        {
            if (isFrozen || !WithinWindow || actions.Count == 0) return;
            var action = actions[^1];
            if (action.MatchConsistentReferee is not null || action.SendCompletedAtUtc is null ||
                action.LatestRefereeBeforeSend is not { } before ||
                snapshot.BlueTeamName != target.BlueTeamName || snapshot.YellowTeamName != target.YellowTeamName ||
                !MatchesAction(action.Action, before.Snapshot, snapshot))
                return;

            var observed = new WindowsMatchTimedRefereeSnapshot(snapshot, time.GetUtcNow());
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
            CompleteAction(error, instant, now);
            return;
        }

        lock (gate)
        {
            if (isFrozen || inFlight is null) return;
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

    public async Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
    {
        if (!diagnostics.BeginAction(action))
        {
            await inner.SendContinueActionAsync(action, cancellationToken);
            return;
        }
        try
        {
            await inner.SendContinueActionAsync(action, cancellationToken);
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
    Func<string, byte[], CancellationToken, Task> send,
    string runId,
    ILogger logger)
{
    private readonly HashSet<string> dispatched = new(StringComparer.Ordinal);

    internal async Task ObserveAsync(RefereeLifecycleObservation observation, CancellationToken token)
    {
        var udp = observation.Udp;
        if (udp.OfficialPlacementEventId is not { } eventId || dispatched.Contains(eventId) ||
            udp.Stage is not (Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf) ||
            !OfficialBallPlacement.TryGetPlacementTeam(udp.Command, out var placementTeam) ||
            observation.ApiSnapshot is not { NextCommand: "DIRECT" } api ||
            api.BlueTeamName != udp.BlueTeamName || api.YellowTeamName != udp.YellowTeamName ||
            string.IsNullOrWhiteSpace(initial.BlueTeamName) || string.IsNullOrWhiteSpace(initial.YellowTeamName) ||
            udp.BlueTeamName != initial.BlueTeamName || udp.YellowTeamName != initial.YellowTeamName ||
            udp.SourceIdentifier != initial.SourceIdentifier)
            return;

        var transferId = await verifyTarget(token);
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(token);
        refresh.CancelAfter(TimeSpan.FromSeconds(3));
        GameControllerContinuationState? current;
        RefereeLifecycleObservation latest;
        try
        {
            current = await readCurrentState(refresh.Token);
            if (current is not { Command: "BallPlacement", Phase: "BallPlacement" })
                return;

            // Read the matched referee/API pair last, after the potentially slow Docker checks.
            latest = await readLatestObservation(observation.RequestSequence, refresh.Token);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Ambiguous or unobserved placement: leave the match to the Game Controller.
            return;
        }

        var freshUdp = latest.Udp;
        var freshApi = latest.ApiSnapshot;
        if (latest.RequestSequence <= observation.RequestSequence ||
            udp.PacketTimestamp is not { } previousTimestamp || freshUdp.PacketTimestamp is not { } timestamp ||
            timestamp <= previousTimestamp ||
            freshUdp.OfficialPlacementEventId != eventId ||
            freshUdp.CommandCounter != udp.CommandCounter || freshUdp.Command != udp.Command ||
            freshUdp.Stage != udp.Stage || freshUdp.SourceIdentifier != udp.SourceIdentifier ||
            freshUdp.BlueTeamName != udp.BlueTeamName || freshUdp.YellowTeamName != udp.YellowTeamName ||
            freshUdp.BlueScore != udp.BlueScore || freshUdp.YellowScore != udp.YellowScore ||
            freshUdp.DesignatedPositionX != udp.DesignatedPositionX ||
            freshUdp.DesignatedPositionY != udp.DesignatedPositionY ||
            freshApi is null || freshApi.BlueTeamName != freshUdp.BlueTeamName || freshApi.YellowTeamName != freshUdp.YellowTeamName ||
            freshApi.NextCommand != "DIRECT" ||
            !OfficialBallPlacement.IsEligibleOfficialPlacement(freshUdp, freshApi, current, placementTeam!,
                out var x, out var y, out _, out _))
            return;

        token.ThrowIfCancellationRequested();
        if (refresh.IsCancellationRequested || !dispatched.Add(eventId))
            return;

        var result = "local_send_not_confirmed";
        try
        {
            await send(transferId, OfficialBallPlacement.CreateBallPlacementCommand(x, y), token);
            result = "local_send_completed";
        }
        finally
        {
            WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
                "WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND run={RunId} episode={Episode} counter={Counter} team={Team} result={Result}",
                runId, eventId, freshUdp.CommandCounter, placementTeam, result));
        }
    }
}

internal sealed class ComposeMatchUdp(Func<CancellationToken, string[], Task<string>> compose)
    : IRefereePacketReceiver
{
    private static readonly string[] TransferExecutable =
        ["exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll"];

    private bool secondHalfSetup;

    internal async Task PrepareSecondHalfAsync(RefereeCommandSnapshot sample, CancellationToken token)
    {
        // Centre the existing fixture again during second-half preparation.
        if (sample.Stage == Referee.Types.Stage.NormalSecondHalfPre &&
            sample.Command is Referee.Types.Command.Stop or Referee.Types.Command.PrepareKickoffBlue or Referee.Types.Command.PrepareKickoffYellow &&
            !secondHalfSetup && sample.BlueTeamOnPositiveHalf is { } bluePositive)
        {
            await SendSimulatorControlAsync(SimulatorKickoffFixture.CreateOwnHalfSetupCommand(bluePositive), token);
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
    Action<RefereeCommandSnapshot, GameControllerMatchSnapshot>? observeMatch = null) : IRefereeLifecycleObservationSource
{
    private long sequence;
    private ulong? previousPacketTimestamp;

    public async Task<RefereeLifecycleObservation> WaitForNextAsync(
        long previousRequestSequence, CancellationToken cancellationToken)
    {
        while (true)
        {
            var udp = await referee.WaitForChangeAsync(null, cancellationToken);
            var state = await api.ReadMatchStateAsync(cancellationToken);
            if (udp.YellowTeamName == yellowTeam && udp.PacketTimestamp is { } timestamp &&
                (previousPacketTimestamp is not { } previous || timestamp > previous) &&
                state is not null && GameControllerStateMapping.TryParseStage(state.Stage, out var stage) &&
                stage == udp.Stage && GameControllerStateMapping.MatchesUdpCommand(state, udp) &&
                state.BlueScore == udp.BlueScore && state.YellowScore == udp.YellowScore)
            {
                observeMatch?.Invoke(udp, state);
                previousPacketTimestamp = timestamp;
                sequence = checked(Math.Max(sequence, previousRequestSequence) + 1);
                return new(sequence, udp, state.Command.ToString(), state.Phase.ToString(), state.Stage,
                    state.StageTimeLeft, state);
            }

            await Task.Delay(100, cancellationToken);
        }
    }
}
