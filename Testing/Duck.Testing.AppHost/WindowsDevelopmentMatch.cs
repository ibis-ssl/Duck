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
using Duck.Testing.Diagnostics;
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
    TimeSpan maximumDuration,
    WindowsMatchMcapArchiveEvidence mcapArchiveEvidence,
    bool goalCenterPlacement,
    bool officialBallPlacement,
    ResourceNotificationService notifications,
    IHostApplicationLifetime lifetime,
    ILogger<WindowsDevelopmentMatch> logger,
    string loopDiagnosticToken,
    string expectedLoopDiagnosticMcapFile) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InitialKickoffPreparationTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan NormalStartConfirmationTimeout = TimeSpan.FromSeconds(5);
    private readonly IComposeCommandRunner runner = new DockerComposeCommandRunner();
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(2) };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var standardWindowsMatch = stack.WindowsMatchEngineId is not null;
        var verifyScore = PostGameTransport.Enabled(standardWindowsMatch, Environment.GetEnvironmentVariable("DUCK237_SCORE_VERIFICATION"));
        var observePostGame = PostGameTransport.Enabled(standardWindowsMatch, Environment.GetEnvironmentVariable("DUCK237_POST_GAME_TRANSPORT"));
        ulong? scoreVerificationBaselinePacketTimestamp = null;
        var scoreHandoffAccepted = false;
        var scoreGuardTrace = verifyScore ? new WindowsScoreGuardTrace() : null;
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
        PostGameTransportEvidence? postGameTransport = null;
        List<WindowsMatchGuardedSend>? guardedSends = null;
        RefereeCommandSnapshot? kickoff = null;
        RefereeMatchTerminationResult? termination = null;
        GameControllerContinuationState? continuationAtFailure = null;
        var startDiagnostics = new WindowsMatchStartDiagnostics(stack.RunId, logger);
        string? postDeadlineControllerRead = null;
        var continuationDiagnostics = new List<RefereeContinuationDiagnostic>();
        RuntimeMatchLoopDiagnosticSender? loopDiagnosticSender = null;
        WindowsMatchSimulatorSetupEvidence? simulatorSetup = null;
        Task<WindowsMatchVisionObservationEvidence>? postSetupVisionTask = null;
        WindowsMatchVisionObservationEvidence? postSetupVision = null;
        string? failure = null;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            startup.CancelAfter(StartupTimeout);
            await notifications.WaitForResourceAsync(runtimeResourceName, KnownResourceStates.Running, startup.Token);
            var diagnosticsEndpoint = await visionHealth.GetValueAsync(startup.Token)
                ?? throw new InvalidOperationException("The RuntimeHost diagnostic endpoint has not been allocated.");
            var diagnosticsUri = new Uri(diagnosticsEndpoint);
            loopDiagnosticSender = new RuntimeMatchLoopDiagnosticSender(diagnosticsUri, stack.RunId, loopDiagnosticToken);
            startDiagnostics.SetLoopDecisionSink(loopDiagnosticSender.TryEnqueue);
            await VerifyRunningImagesAsync(imageEvidence, startup.Token);
            var officialPlacementTransferId = stack.WindowsMatchEngineId is not null
                ? await VerifyOfficialPlacementTargetAsync(stack, runner, imageEvidence, startup.Token)
                : null;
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

            if (verifyScore || observePostGame)
                guardedSends = [];
            var wireControl = new GameControllerWebSocketControlClient(endpoint, ConnectAsync, startDiagnostics.RecordSendMilestone);
            var control = new RecordingGameControllerControlClient(wireControl, startDiagnostics, guardedSends);
            var udp = CreateMatchUdp(stack, runner);
            await using var scoreReader = verifyScore
                ? await WindowsScoreRefereeSession.OpenAsync(stack, runner, officialPlacementTransferId!, startup.Token) : null;
            using var referee = new UdpRefereeCommandSource((IRefereePacketReceiver?)scoreReader ?? udp, observeOfficialPlacement: stack.WindowsMatchEngineId is not null);
            var recordedReferee = new RecordingRefereeCommandSource(referee, startDiagnostics);
            var gcState = new GameControllerStateClient(endpoint, ConnectAsync,
                verifyScore ? new GameControllerStateReadOptions { Timeout = TimeSpan.FromSeconds(1) } : null);
            var observation = new ComposeRefereeObservation(recordedReferee, gcState, yellowTeam,
                startDiagnostics.RecordMatchConsistentReferee, requireFreshPacketTimestamp: true);
            var driver = new RefereeDriverFixture(recordedReferee, control, observation);
            RefereeLifecycleObservation? terminalObservation = null;
            if (verifyScore)
            {
                stage = "verification_handoff";
                var controlBinding = await ComposeAsync(startup.Token, "port", "--protocol", "tcp",
                    ComposeSimulationStack.OwnerServiceName, "8082");
                if (controlBinding != $"127.0.0.1:{endpoint.Port}")
                    throw new InvalidDataException("The referee API does not match the owned loopback binding.");

                var initialVerification = await observation.WaitForNextAsync(0, startup.Token);
                if (initialVerification.Udp is not { Stage: Referee.Types.Stage.NormalFirstHalfPre,
                    Command: Referee.Types.Command.Stop, HasBlueScore: true, HasYellowScore: true,
                    BlueScore: 0, YellowScore: 0, PacketTimestamp: { } baseline } ||
                    !WindowsScoreVerification.IsFresh(baseline, DateTimeOffset.UtcNow) ||
                    await driver.ReadAutoContinueAsync(startup.Token) != false)
                    throw new InvalidDataException("Expected a fresh owned PRE/STOP with manual continuation.");

                var containers = VerificationContainers(imageEvidence);
                if (containers.Length != 3 || containers.Any(item => item.ContainerId is null || item.RuntimeImage is null))
                    throw new InvalidDataException("The verification requires three pinned containers.");
                var ready = Path.Combine(resultDirectory, "final-transport-ready.json");
                await File.WriteAllTextAsync(ready + ".tmp", JsonSerializer.Serialize(new
                {
                    stack.RunId, sourceCommit, packetTimestamp = baseline, controlBinding, trackerBinding = trackerTransport, containers
                }, JsonOptions), startup.Token);
                File.Move(ready + ".tmp", ready);
                var handoffPath = Path.Combine(resultDirectory, "score-preparation-complete.json");
                while (!File.Exists(handoffPath))
                    await Task.Delay(50, startup.Token);
                var handoff = JsonSerializer.Deserialize<WindowsScoreVerificationHandoff>(
                    await File.ReadAllTextAsync(handoffPath, startup.Token), JsonOptions)
                    ?? throw new InvalidDataException("Missing score preparation handoff.");
                await VerifyVerificationOwnershipAsync(startup.Token);
                if (await driver.ReadAutoContinueAsync(startup.Token) != false)
                    throw new InvalidDataException("The owned Game Controller is not in manual mode.");
                var scoredStop = await observation.WaitForNextAsync(initialVerification.RequestSequence, startup.Token);
                scoreVerificationBaselinePacketTimestamp = scoredStop.Udp.PacketTimestamp;
                if (!WindowsScoreVerification.CanContinue(stack.RunId, sourceCommit, baseline, handoff, scoredStop,
                    DateTimeOffset.UtcNow))
                    throw new InvalidDataException("The score preparation handoff or live referee state does not match.");

                var preparedIdentity = observePostGame
                    ? PostGameTransport.CapturePreparedScore(scoredStop, yellowTeam) ?? throw new InvalidDataException("The prepared score lacks a fresh referee identity.")
                    : null;
                stage = "verification_score_termination";
                var verificationDriver = new RefereeDriverFixture(recordedReferee,
                    new WindowsScoreVerificationControl(control, async token =>
                    {
                        await VerifyVerificationOwnershipAsync(token);
                        return await WindowsScoreVerification.RecheckAsync(stack.RunId, sourceCommit, baseline,
                            handoff, driver.ReadAutoContinueAsync, ct => observation.WaitForNextAsync(0, ct), token, scoreGuardTrace);
                    }, driver.ReadAutoContinueAsync, scoreGuardTrace), observation);
                scoreHandoffAccepted = true;
                termination = await verificationDriver.ContinueMatchUntilPostGameAsync(scoredStop.Udp, maximumDuration, startup.Token,
                    (sample, _) => { if (sample.Udp.Stage == Referee.Types.Stage.PostGame) terminalObservation = sample; return Task.CompletedTask; },
                    onDiagnostic: diagnostic => continuationDiagnostics.Add(diagnostic with { RunId = stack.RunId }),
                    absoluteDeadline: null, onLoopDecision: startDiagnostics.RecordLoopDecision,
                    onEndGameDecision: scoreGuardTrace!.ObserveProduct);
                WindowsScoreVerification.RequireTermination(scoredStop.Udp, termination, guardedSends!,
                    DateTimeOffset.UtcNow);
                if (observePostGame)
                {
                    await RunPostGameTransportAsync(value => stage = value, async () =>
                    {
                        var refereeEvidence = PostGameTransport.RequirePostGame(termination, preparedIdentity, terminalObservation);
                        await VerifyVerificationOwnershipAsync(startup.Token);
                        using var verifiedTransport = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        verifiedTransport.CancelAfter(TimeSpan.FromSeconds(25));
                        await ReadPostGameAsync(refereeEvidence, verifiedTransport.Token);
                    });
                }
                outcome = "passed";
                return;

                /// <summary>準備完了後も対象コンテナとループバックのポート公開先が変わっていないことを確認します。</summary>
                async Task VerifyVerificationOwnershipAsync(CancellationToken token)
                {
                    var current = new List<WindowsMatchRunningImageEvidence>();
                    await VerifyRunningImagesAsync(current, token);
                    if (!containers.SequenceEqual(VerificationContainers(current)) ||
                        controlBinding != await ComposeAsync(token, "port", "--protocol", "tcp",
                            ComposeSimulationStack.OwnerServiceName, "8082") ||
                        trackerTransport != await ComposeAsync(token, "port", "--protocol", "udp",
                            ComposeSimulationStack.OwnerServiceName, UdpTransfer.LinuxTrackerTransportPort.ToString(CultureInfo.InvariantCulture)))
                        throw new InvalidDataException("The verification containers or loopback bindings changed.");
                }
            }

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
            await WaitForFirstKickoffOfferAsync(gcState.ReadLifecycleStateAsync, initial.Udp, startDiagnostics,
                mcapArchiveEvidence, startup.Token);
            logger.LogInformation("Windows match transport passed; starting the initial kickoff.");

            PostGameRefereeIdentity? kickoffIdentity = null;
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
                                    () => wireControl.SendInitialNormalStartAsync(prepared, sendToken)), token,
                                startDiagnostics.RecordLoopDecision),
                            observation.WaitForNextAsync, startDiagnostics, stoppingToken);
                        stage = "start";
                        var running = await WaitForVerifiedRunningAsync(initial.Udp, confirmed, observation.WaitForNextAsync,
                            startDiagnostics, stoppingToken);
                        kickoff = running.Udp;
                        if (observePostGame)
                            kickoffIdentity = PostGameTransport.CaptureKickoff(running, yellowTeam);
                        matchDeadline = new(TimeProvider.System, running.MatchedAtTimestamp!.Value, maximumDuration);
                        progress.RecordInitialRunning(running);
                        logger.LogInformation("WINDOWS_MATCH_RUNNING_VERIFIED run={RunId} counter={Counter} packet_us={Packet}",
                            stack.RunId, kickoff.CommandCounter, kickoff.PacketTimestamp);
                    }
                    else
                    {
                        startDiagnostics.StartWindow(StartTimeout);
                        start.CancelAfter(StartTimeout);
                        kickoff = await driver.DriveToActiveAsync(start.Token, onLoopDecision: startDiagnostics.RecordLoopDecision);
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
                            (confirmationTimeout ? startDiagnostics.KickoffDeadlineBasis switch
                            {
                                "normal_start_local_send" => NormalStartConfirmationTimeout,
                                "first_kickoff_offer" => InitialKickoffPreparationTimeout,
                                _ => StartTimeout,
                            } : StartTimeout).TotalSeconds));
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
                            : "The initial kickoff did not send NORMAL_START within fifteen seconds of the kickoff offer."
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
            var remainingMatchDuration = matchDeadline?.Remaining ?? maximumDuration;
            if (remainingMatchDuration <= TimeSpan.Zero)
                throw new TimeoutException("The match duration elapsed before POST_GAME.");
            match.CancelAfter(remainingMatchDuration);
            if (!await driver.SetAutoContinueAsync(true, match.Token))
                throw new InvalidOperationException("The Game Controller did not confirm autoContinue after kickoff.");
            logger.LogInformation("Windows match autoContinue confirmed for run {RunId}.", stack.RunId);
            var officialOutPlacement = officialPlacementTransferId is not null
                ? new WindowsOfficialOutPlacement(initial.Udp,
                    _ => Task.FromResult(officialPlacementTransferId),
                    token => gcState.ReadContinuationStateAsync(token), observation.WaitForNextAsync,
                    (id, data, token) => SendOfficialPlacementAsync(stack, runner, id, data, logger, token),
                    stack.RunId, logger, mcapArchiveEvidence, goalCenterPlacement ? new WindowsGoalCenter(kickoff) : null,
                    officialBallPlacement)
                : null;
            if (officialOutPlacement is not null)
                mcapArchiveEvidence.MarkOfficialPlacementMonitoringStarted();
            termination = await driver.ContinueMatchUntilPostGameAsync(kickoff, maximumDuration, stoppingToken,
                onObservation: null,
                onDiagnostic: diagnostic => continuationDiagnostics.Add(diagnostic with { RunId = stack.RunId }),
                absoluteDeadline: matchDeadline,
                onLoopDecision: startDiagnostics.RecordLoopDecision,
                onLoopObservation: async (sample, capture, token) =>
                {
                    if (observePostGame && sample.Udp.Stage == Referee.Types.Stage.PostGame)
                        terminalObservation = sample;
                    if (matchDeadline is not null && progress.Evidence is null &&
                        ObserveContinuedClock(kickoff, progress, sample, startDiagnostics))
                    {
                        startDiagnostics.Finish("clock_verified");
                        logger.LogInformation("WINDOWS_MATCH_CLOCK_VERIFIED run={RunId} counter={Counter} packet_us={Packet}",
                            stack.RunId, sample.Udp.CommandCounter, sample.Udp.PacketTimestamp);
                    }
                    if (officialOutPlacement is not null)
                        await officialOutPlacement.ObserveAsync(sample, token);
                    await udp.PrepareSecondHalfAsync(sample.Udp, token, capture);
                });
            EnsureMatchCompleted(termination, progress);

            stage = "final_transport";
            using var final = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            if (observePostGame)
            {
                await RunPostGameTransportAsync(value => stage = value, () =>
                {
                    final.CancelAfter(TimeSpan.FromSeconds(25));
                    return ReadPostGameAsync(PostGameTransport.RequirePostGame(termination, kickoffIdentity, terminalObservation), final.Token);
                });
            }
            else
            {
                final.CancelAfter(TimeSpan.FromSeconds(15));
                var finalBaseline = await WaitForVisionAsync(after, final.Token);
                finalTracker = await ReadFinalTrackerAsync();
                finalWorldModel = await WaitForCraneTrackerAsync(final.Token);
                after = await WaitForVisionAsync(finalBaseline, final.Token);
            }
            outcome = "passed";

            async Task<WindowsMatchTrackerSample> ReadFinalTrackerAsync()
            {
                var sample = await ReadLinuxTrackerAsync(udp, final.Token);
                if (sample.FrameNumber <= firstTracker.FrameNumber || sample.Timestamp <= firstTracker.Timestamp)
                    throw new InvalidDataException("The Linux Tracker sample did not advance across the match.");
                return sample;
            }

            /// <summary>終了後に Vision、Tracker、Crane が同じ試行のデータを更新し続けることを照合します。</summary>
            async Task ReadPostGameAsync(PostGameRefereeEvidence refereeEvidence, CancellationToken token)
            {
                await RequireOriginalReceiversAsync(token);

                var visionBoundary = DateTimeOffset.UtcNow;
                var vision = await WaitForVisionAsync(after, token, visionBoundary);
                var trackerBaseline = await ReadLinuxTrackerAsync(udp, token);
                finalTracker = await ReadLinuxTrackerAsync(udp, token);
                if (firstTracker is not null && (finalTracker.FrameNumber <= firstTracker.FrameNumber || finalTracker.Timestamp <= firstTracker.Timestamp))
                    throw new InvalidDataException("The Linux Tracker sample did not advance across the match.");

                var lower = await PostGameTransport.ReadCraneClockAsync(ComposeAsync, token);
                var crane = await WaitForCraneTrackerAsync(token, new PostGameCraneBoundary(lower, refereeEvidence.Teams));
                var upper = await PostGameTransport.ReadCraneClockAsync(ComposeAsync, token);
                finalWorldModel = crane.Message;
                var subsequentBoundary = DateTimeOffset.UtcNow;
                after = await WaitForVisionAsync(vision, token, subsequentBoundary);
                await RequireOriginalReceiversAsync(token);
                postGameTransport = PostGameTransport.Confirm(refereeEvidence, visionBoundary, vision, trackerBaseline, finalTracker, lower,
                    crane.Receipt ?? throw new InvalidDataException("Missing Crane checkpoints."), upper, subsequentBoundary, after);
            }

            /// <summary>終了後の受信先が終了前と同じ Compose コンテナであることを確認します。</summary>
            async Task RequireOriginalReceiversAsync(CancellationToken token)
            {
                foreach (var service in new[] { "development-udp-transfer", "crane" })
                {
                    var expected = imageEvidence.Single(item => item.Service == service && item.VerificationStatus == "verified");
                    if (expected.ContainerId is null || await ComposeAsync(token, "ps", "--quiet", service) != expected.ContainerId)
                        throw new InvalidDataException($"The verified {service} container changed during post-game observation.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            outcome = "cancelled";
        }
        catch (Exception exception)
        {
            failure = exception.Message;
            outcome = ClassifyFailureOutcome(stage, exception);
            LogFailureStage(stage, exception, logger);
        }
        finally
        {
            TryLog(() => mcapArchiveEvidence.RecordOutcome(outcome, stage, DateTimeOffset.UtcNow));
            startDiagnostics.Finish(outcome);
            if (simulatorSetup is not null && postSetupVisionTask is null && postSetupVision is null)
                (postSetupVisionTask, postSetupVision) = SchedulePostSetupVisionObservation(after,
                    simulatorSetup?.SendCompletedAtUtc);
            if (postSetupVisionTask is not null)
                postSetupVision = await postSetupVisionTask;
            JsonElement? loopDiagnosticDelivery = null;
            if (loopDiagnosticSender is not null)
            {
                // `outcome` is the match result that will be persisted below. A later shutdown signal
                // must not rewrite a confirmed start failure as a cancellation in the MCAP terminal record.
                var loopMatchOutcome = ClassifyLoopMatchOutcome(outcome, kickoff is not null, scoreHandoffAccepted);
                loopDiagnosticDelivery = await CompleteLoopDiagnosticsBestEffortAsync(loopDiagnosticSender,
                    TimeSpan.FromSeconds(15), loopMatchOutcome, logger, loopDiagnosticSender.DeliverySnapshot);
            }
            outcome = await PersistResultAndStopAsync(
                Path.Combine(resultDirectory, WindowsMatchResult.FileName(verifyScore)),
                outcome,
                () => SerializeMatchResult(PostGameTransport.WithEvidence(JsonSerializer.Serialize(new
                {
                    status = outcome, stage, failure, sourceCommit, stack.RunId, stack.ProjectName, preflight,
                    runningImages = imageEvidence, trackerTransport, goalCenterPlacement, officialBallPlacement,
                    visionBefore = before, visionAfter = after, firstVision, firstTracker, finalTracker, firstWorldModel, finalWorldModel,
                    kickoff, inPlayProgress = progress.Evidence, termination, continuationAtFailure, postDeadlineControllerRead, kickoffSummary = startDiagnostics.Summary,
                    startDiagnostics = startDiagnostics.Snapshot(), lateKickoffActions = startDiagnostics.LateSnapshot(), continuationDiagnostics, simulatorSetup, postSetupVision,
                    expectedLoopDiagnosticMcapFile,
                    loopDiagnosticDelivery,
                }, JsonOptions), postGameTransport, JsonOptions, guardedSends), verifyScore, scoreVerificationBaselinePacketTimestamp,
                    observePostGame, outcome == "passed" && postGameTransport is not null, scoreGuardTrace?.Rejection, scoreHandoffAccepted),
                new { actions = startDiagnostics.Snapshot(), lateKickoffActions = startDiagnostics.LateSnapshot(), kickoffSummary = startDiagnostics.Summary, postDeadlineControllerRead, simulatorSetup, postSetupVision },
                logger,
                AppHostTerminationState.MarkFailed,
                lifetime.StopApplication);
        }
    }

    /// <summary>得点検証に必要な三つのコンテナの ID と実行イメージをサービス順に取り出します。</summary>
    private static WindowsVerificationContainer[] VerificationContainers(IEnumerable<WindowsMatchRunningImageEvidence> images) =>
        images.Where(item => item.Service is "game-controller" or "development-udp-transfer" or "cm4-sim")
            .Select(item => new WindowsVerificationContainer(item.Service, item.ContainerId, item.RuntimeImage))
            .OrderBy(item => item.Service, StringComparer.Ordinal).ToArray();

    /// <summary>標準試合の結果を保ち、得点検証では検証範囲と別途必要な片付け証拠を記録します。</summary>
    internal static string SerializeMatchResult(string result, bool verifyScore, ulong? baselinePacketTimestamp = null,
        bool verifyPostGameTransport = false, bool passed = false, WindowsScoreGuardRejection? rejection = null,
        bool scoreHandoffAccepted = false)
    {
        if (!verifyScore)
            return result;

        var json = System.Text.Json.Nodes.JsonNode.Parse(result)!.AsObject();
        json.Remove("finalTransport");
        json["verificationScope"] = verifyPostGameTransport ? "score_and_post_game_transport" : "score_only";
        json["postGameTransport"] = verifyPostGameTransport && passed ? "verified" : "not_verified";
        if (json["postGameTransportEvidence"]?["referee"] is System.Text.Json.Nodes.JsonObject referee &&
            referee.Remove("kickoffPacketTimestamp", out var preparedStamp))
            referee["preparedStopPacketTimestamp"] = preparedStamp;
        if (rejection is not null)
            json["scoreGuardRejection"] = JsonSerializer.SerializeToNode(rejection, JsonOptions);
        json["cleanupEvidenceRequired"] = true;
        json["scoreVerificationBaselinePacketTimestamp"] = baselinePacketTimestamp;
        json["scoreHandoffAccepted"] = scoreHandoffAccepted;
        return json.ToJsonString(JsonOptions);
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
        using (var sendDeadline = new CancellationTokenSource(InitialKickoffPreparationTimeout, time))
        using (var send = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sendDeadline.Token))
        {
            diagnostics.StartWindow(InitialKickoffPreparationTimeout, enforceSendDeadline: true, startedAt: began);
            send.Token.ThrowIfCancellationRequested();
            if (time.GetElapsedTime(began) >= InitialKickoffPreparationTimeout)
                throw new InitialKickoffDeadlineException();
            preparation = await sendInitialKickoff(send.Token);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (preparation is null)
            throw new InvalidOperationException("The Game Controller advanced before a local NORMAL_START send.");

        var sentAt = diagnostics.StartNormalStartConfirmation(NormalStartConfirmationTimeout)
            ?? throw new InitialKickoffDeadlineException();
        return await WaitForKickoffObservationAsync(initial, preparation, waitForNext, sentAt,
            NormalStartConfirmationTimeout, time, cancellationToken, onLoopDecision: diagnostics.RecordLoopDecision);
    }

    private static async Task<RefereeLifecycleObservation> WaitForKickoffObservationAsync(
        RefereeCommandSnapshot initial, RefereeCommandSnapshot rawKickoff,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext, long began, TimeSpan budget,
        TimeProvider time, CancellationToken cancellationToken, RefereeLifecycleObservation? confirmedKickoff = null,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var remaining = budget - time.GetElapsedTime(began);
        if (remaining <= TimeSpan.Zero)
            throw new InitialKickoffDeadlineException();

        using var deadline = new CancellationTokenSource(remaining, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var confirmed = await ConfirmInitialKickoffAsync(initial, rawKickoff, waitForNext, wait.Token, confirmedKickoff, onLoopDecision);
        cancellationToken.ThrowIfCancellationRequested();
        if (confirmed.MatchedAtTimestamp is not { } matchedAt || matchedAt < began ||
            time.GetElapsedTime(began, matchedAt) >= budget)
            throw new InitialKickoffDeadlineException();
        return confirmed;
    }

    internal static async Task<RefereeLifecycleObservation> ConfirmInitialKickoffAsync(
        RefereeCommandSnapshot initial, RefereeCommandSnapshot rawKickoff,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext, CancellationToken token,
        RefereeLifecycleObservation? confirmedKickoff = null,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null)
    {
        var cursor = confirmedKickoff?.RequestSequence ?? 0L;
        var afterPreparation = rawKickoff.Command != Referee.Types.Command.NormalStart;
        var counter = afterPreparation ? unchecked(rawKickoff.CommandCounter + 1) : rawKickoff.CommandCounter;
        long iteration = 0;
        while (true)
        {
            var capture = new RefereeLoopDecisionCapture(confirmedKickoff is null ? "confirm_normal_start" : "confirm_running", ++iteration, cursor, rawKickoff);
            try
            {
                token.ThrowIfCancellationRequested();
                var sample = await waitForNext(cursor, token);
                capture.Observed(sample);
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
            {
                capture.Decision = "kickoff_confirmation_matched";
                return sample;
            }
            }
            catch (Exception exception)
            {
                capture.Failure(exception);
                throw;
            }
            finally
            {
                capture.Decision ??= "continue_kickoff_evidence_not_matched";
                capture.Emit(onLoopDecision);
            }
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
            StartTimeout, timeProvider ?? TimeProvider.System, cancellationToken, confirmed, diagnostics.RecordLoopDecision);
    }

    private static async Task WaitForInitialClockAsync(
        RefereeCommandSnapshot kickoff, RefereeMatchProgress progress,
        Func<long, CancellationToken, Task<RefereeLifecycleObservation>> waitForNext,
        WindowsMatchStartDiagnostics diagnostics, CancellationToken cancellationToken)
    {
        var cursor = 0L;
        long iteration = 0;
        while (progress.Evidence is null)
        {
            var capture = new RefereeLoopDecisionCapture("initial_clock_progress", ++iteration, cursor, kickoff);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sample = await waitForNext(cursor, cancellationToken);
                capture.Observed(sample);
                cancellationToken.ThrowIfCancellationRequested();
                cursor = sample.RequestSequence;
                EnsureKickoffCounterUnchanged(kickoff, sample, capture);
                capture.ComparedRunningSample(progress.FirstSample);
                var rejection = progress.Observe(sample);
                diagnostics.RecordClockSample(sample, progress.Evidence is not null);
                capture.Decision = progress.Evidence is null ? $"continue_{rejection ?? "clock_progress_not_confirmed"}" : "clock_decreased_progress_confirmed";
            }
            catch (Exception exception)
            {
                capture.Failure(exception);
                throw;
            }
            finally
            {
                capture.Emit(diagnostics.RecordLoopDecision);
            }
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

    /// <summary>終了判定を確認した後、終了後通信の照合へ入ったことを記録してから観測します。</summary>
    /// <param name="enterStage">結果・録画・ログで共有する段階を更新する処理。</param>
    /// <param name="observe">終了後通信の照合処理。</param>
    internal static Task RunPostGameTransportAsync(Action<string> enterStage, Func<Task> observe)
    {
        enterStage("post_game_transport");
        return observe();
    }

    /// <summary>保存する結果と同じ失敗段階をログに残します。</summary>
    /// <param name="stage">失敗した処理の段階。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="logger">失敗を記録するログ出力先。</param>
    internal static void LogFailureStage(string stage, Exception exception, ILogger logger) =>
        logger.LogError(exception, "Windows development match failed during {Stage}.", stage);

    /// <summary>試合進行で失敗した段階と例外の種類から、保存する結果を分類します。</summary>
    /// <param name="stage">試合進行のどの段階で失敗したか。</param>
    /// <param name="exception">試合進行で発生した例外。</param>
    /// <returns>試合結果に保存する失敗の分類名。</returns>
    internal static string ClassifyFailureOutcome(string stage, Exception exception) => stage switch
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

    /// <summary>保存する試合結果を型付き診断の終了区分に変換します。</summary>
    /// <param name="resolvedMatchOutcome">試合の確定結果。</param>
    /// <param name="kickoffObtained">初回キックオフを観測できたか。</param>
    /// <param name="scoreHandoffAccepted">得点検証で確認済みの後半 STOP を試合継続処理へ渡したか。</param>
    /// <returns>完走、開始失敗、試合中の失敗、または取り消しを示す区分名。</returns>
    internal static string ClassifyLoopMatchOutcome(string resolvedMatchOutcome, bool kickoffObtained, bool scoreHandoffAccepted = false)
    {
        if (resolvedMatchOutcome == "passed") return "match_completed";
        if (resolvedMatchOutcome == "cancelled") return "match_canceled";
        if (resolvedMatchOutcome is "start_timeout" or "start_failed" || !(kickoffObtained || scoreHandoffAccepted))
            return "match_start_failed";
        return "match_failed";
    }

    /// <summary>試合結果の保存を妨げずに診断送信を終え、残せる送信台帳を用意します。</summary>
    /// <param name="sender">試合中の診断を送った送信器。</param>
    /// <param name="timeout">診断の残り送信と照合に使う期限。</param>
    /// <param name="matchOutcome">型付き診断の終了区分。</param>
    /// <param name="logger">診断送信や台帳の取得が失敗した場合の通知先。</param>
    /// <param name="captureDeliverySnapshot">結果に残す送信台帳を取り出す処理。</param>
    /// <returns>保存用の送信台帳。取得または符号化に失敗した場合は null。</returns>
    internal static async Task<JsonElement?> CompleteLoopDiagnosticsBestEffortAsync(
        RuntimeMatchLoopDiagnosticSender sender,
        TimeSpan timeout,
        string matchOutcome,
        ILogger logger,
        Func<RuntimeMatchLoopDiagnosticSender.MatchLoopDeliverySnapshot?> captureDeliverySnapshot)
    {
        try { await sender.CompleteAsync(timeout, matchOutcome).ConfigureAwait(false); }
        catch (Exception exception)
        {
            try { sender.CancelPendingDiagnostics(); }
            catch { }
            TryLogDiagnosticFailure(logger, exception,
                "Match loop diagnostics did not complete before result persistence.");
        }

        try { await sender.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception)
        {
            TryLogDiagnosticFailure(logger, exception, "Match loop diagnostic sender disposal failed.");
        }

        try
        {
            var snapshot = captureDeliverySnapshot();
            return snapshot is null ? null : JsonSerializer.SerializeToElement(snapshot, JsonOptions);
        }
        catch (Exception exception)
        {
            TryLogDiagnosticFailure(logger, exception, "Match loop delivery snapshot could not be captured.");
            return null;
        }
    }

    private static void TryLogDiagnosticFailure(ILogger logger, Exception exception, string message)
    {
        try { logger.LogDebug(exception, message); }
        catch { }
    }

    internal static async Task<string> PersistResultAndStopAsync(
        string resultPath,
        string outcome,
        Func<string> serializeResult,
        object startDiagnostics,
        ILogger<WindowsDevelopmentMatch> logger,
        Action markFailed,
        Action stopApplication)
    {
        try
        {
            TryLog(() => logger.LogInformation("WINDOWS_MATCH_START_DIAGNOSTICS {Evidence}",
                JsonSerializer.Serialize(startDiagnostics, JsonOptions)));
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

    /// <summary>初回キックオフの指令が、時計の進みを確認する前に変わっていないかを確かめます。</summary>
    /// <param name="kickoff">確認済みの初回キックオフの審判パケット。</param>
    /// <param name="observation">時計の進みを判定する最新の観測。</param>
    /// <param name="capture">指令番号が変わった理由を残す周回の記録。</param>
    /// <exception cref="InvalidOperationException">初回キックオフと現在の指令番号が異なるとき。</exception>
    internal static void EnsureKickoffCounterUnchanged(
        RefereeCommandSnapshot kickoff,
        RefereeLifecycleObservation observation,
        RefereeLoopDecisionCapture capture)
    {
        if (observation.Udp.CommandCounter == kickoff.CommandCounter)
            return;

        capture.Decision = "kickoff_command_counter_changed";
        throw new InvalidOperationException("The initial kickoff ended before in-play clock progress was verified.");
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

    /// <summary>審判の初回キックオフに対応する操作が、Game Controller に提示されるまで待ちます。読み取りだけを行います。</summary>
    /// <param name="control">操作の提示状態を読み取るクライアント。</param>
    /// <param name="initialReferee">初回キックオフの予告を含む審判パケット。</param>
    /// <param name="token">呼び出し元の取り消しを通知するトークン。</param>
    /// <param name="onLoopDecision">各周回の確定した判断を受け取る処理。</param>
    /// <returns>初回キックオフを提示できるまで待つタスク。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が待機または送信を取り消したとき。</exception>
    internal static Task WaitForFirstKickoffOfferAsync(IGameControllerControlClient control,
        RefereeCommandSnapshot initialReferee, CancellationToken token,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null) =>
        WaitForFirstKickoffOfferCoreAsync(async (ct, _) => control is ITimedGameControllerControlClient timed
            ? await timed.ReadContinuationStateWithTimingAsync(ct).ConfigureAwait(false)
            : new GameControllerContinuationStateReadResult(
                await control.ReadContinuationStateAsync(ct).ConfigureAwait(false), DateTimeOffset.UtcNow),
            initialReferee, token, onLoopDecision, null);

    /// <summary>初回キックオフの提示待ちを行い、判断と開始待ちの表示用記録を残します。</summary>
    /// <param name="read">Game Controller の最新の試合状態と操作の提示を時刻付きで読む処理。</param>
    /// <param name="initialReferee">初回キックオフの予告を含む審判パケット。</param>
    /// <param name="diagnostics">判断および管理 API の試行結果を受け取る診断。</param>
    /// <param name="archive">主録画に残す開始待ちの表示用記録の保存先。</param>
    /// <param name="token">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>初回キックオフを提示できるまで待つタスク。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が待機または送信を取り消したとき。</exception>
    internal static Task WaitForFirstKickoffOfferAsync(
        Func<CancellationToken, Action<string>?, Action<GameControllerStateReadDiagnostic>?, Task<GameControllerLifecycleApiState?>> read,
        RefereeCommandSnapshot initialReferee, WindowsMatchStartDiagnostics diagnostics,
        WindowsMatchMcapArchiveEvidence archive, CancellationToken token) =>
        WaitForFirstKickoffOfferCoreAsync(async (ct, reportStatus) =>
        {
            GameControllerStateReadDiagnostic? failure = null;
            var sample = await read(ct, reportStatus, item => failure = item).ConfigureAwait(false);
            diagnostics.RecordControllerState(sample?.Continuation);
            return new(sample?.Continuation, sample?.ParsedAtUtc, failure?.Kind, failure?.ObservedAtUtc);
        }, initialReferee, token, diagnostics.RecordLoopDecision, archive);

    private static async Task WaitForFirstKickoffOfferCoreAsync(
        Func<CancellationToken, Action<string>, Task<GameControllerContinuationStateReadResult>> readState,
        RefereeCommandSnapshot initialReferee, CancellationToken token,
        Action<RefereeLoopDecisionRecord>? onLoopDecision, WindowsMatchMcapArchiveEvidence? archive)
    {
        for (long iteration = 1; ; iteration++)
        {
            var capture = new RefereeLoopDecisionCapture("first_kickoff_offer", iteration, null, initialReferee);
            GameControllerContinuationStateReadResult? read = null;
            DateTimeOffset? readEnded = null, failedAt = null;
            string? readStatus = null, archiveDecision = null, failureStage = null, errorType = null;
            var start = DateTimeOffset.UtcNow;
            try
            {
                capture.SetOperation("read_continuation_state");
                read = await readState(token, status => readStatus = status).ConfigureAwait(false);
                readEnded = DateTimeOffset.UtcNow;
                capture.ContinuationRead(read);
                capture.SetOperation(null);
                var evaluation = EvaluateFirstKickoffOffer(read.State, initialReferee.NextCommand);
                capture.FirstRejectionReason = evaluation.FirstRejectionReason;
                capture.Decision = archiveDecision = evaluation.IsReady ? "offer_ready" : "continue_offer_not_ready";
                if (evaluation.IsReady) return;
                capture.SetOperation("wait_before_retry");
                await Task.Delay(250, token);
                capture.SetOperation(null);
            }
            catch (Exception exception)
            {
                failedAt = DateTimeOffset.UtcNow;
                failureStage = capture.OperationName ?? "evaluate_offer";
                errorType = exception.GetType().Name;
                capture.Failure(exception);
                throw;
            }
            finally
            {
                capture.Emit(onLoopDecision);
                if (archive is not null)
                    TryLog(() => archive.RecordKickoffOffer(iteration, start, initialReferee, read,
                        readEnded, readStatus, archiveDecision, capture.FirstRejectionReason, failureStage, errorType, failedAt));
            }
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
        => EvaluateFirstKickoffOffer(state, nextRefereeCommand).IsReady;

    /// <summary>初回キックオフの操作が提示されたかを示す判定です。</summary>
    /// <param name="IsReady">必要な操作を実行できる場合は true。</param>
    /// <param name="FirstRejectionReason">最初に成立しなかった条件。提示成立なら null。</param>
    internal sealed record FirstKickoffOfferEvaluation(bool IsReady, string? FirstRejectionReason);

    /// <summary>審判の予告と管理 API の前半準備状態を照合し、初回キックオフに必要な操作を選べるかを判定します。</summary>
    /// <param name="state">管理 API の試合状態と実行できる操作。取得できなければ null。</param>
    /// <param name="nextRefereeCommand">審判が予告した次の指令。</param>
    /// <returns>操作を実行できるかと、成立しなかった場合の最初の理由。</returns>
    internal static FirstKickoffOfferEvaluation EvaluateFirstKickoffOffer(
        GameControllerContinuationState? state, Referee.Types.Command? nextRefereeCommand)
    {
        var nextTeam = nextRefereeCommand switch
        {
            Referee.Types.Command.PrepareKickoffBlue => "BLUE",
            Referee.Types.Command.PrepareKickoffYellow => "YELLOW",
            _ => null,
        };
        if (nextTeam is null) return new(false, "referee_next_command_not_kickoff");
        if (state is null) return new(false, "controller_state_unavailable");
        if (state.Command != nameof(GameControllerCommandKind.Stop)) return new(false, "controller_command_not_stop");
        if (state.Phase != nameof(GameControllerMatchPhase.Stop)) return new(false, "controller_phase_not_stop");
        if (state.Stage != "NORMAL_FIRST_HALF_PRE") return new(false, "controller_stage_not_first_half_pre");
        if (state.NextCommand != "KICKOFF") return new(false, "controller_next_command_not_kickoff");
        if (state.NextCommandForTeam != nextTeam) return new(false, "controller_next_team_mismatch");
        if (!state.ContinueActions.Any(action =>
                action is { Type: "NEXT_COMMAND", State: "READY_AUTO", HasContinuationIssues: false } &&
                action.ForTeam == nextTeam))
            return new(false, "matching_next_command_action_not_ready_auto_or_has_issues");
        return new(true, null);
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

    internal static async Task<string> VerifyOfficialPlacementTargetAsync(ComposeSimulationStack stack,
        IComposeCommandRunner runner, IReadOnlyList<WindowsMatchRunningImageEvidence> images, CancellationToken token)
    {
        string? sharedNamespace = null;
        string? transferId = null;
        foreach (var service in new[] { ComposeSimulationStack.OwnerServiceName, "simulator", "game-controller", "development-udp-transfer" })
        {
            var expected = images.Single(item => item.Service == service && item.VerificationStatus == "verified");
            if (expected.ContainerId is not { } id ||
                !Regex.IsMatch(id, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant) ||
                await ComposeAsync(stack, runner, token, ["ps", "--quiet", service]) != id)
                throw new InvalidOperationException($"The owned {service} container changed before official ball placement.");

            await stack.VerifyWindowsMatchEngineAsync(runner, token);
            var json = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                ["inspect", "--type", "container", "--format", "{{json .}}", id], token);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!HasOwnedContainerLabels(stack, root, service) || ReadInspectString(root, "Image") != expected.RuntimeImage)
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

    internal static async Task<SimulatorControlSendEvidence> SendOfficialPlacementAsync(
        ComposeSimulationStack stack, IComposeCommandRunner runner, string transferId, byte[] datagram,
        ILogger logger, CancellationToken token, TimeProvider? timeProvider = null)
    {
        token.ThrowIfCancellationRequested();
        var command = CreateOfficialPlacementCommand(transferId, datagram);
        ComposeCommandResult result;
        try
        {
            // The startup check pins this local endpoint and the full container ID. A context
            // edit or container replacement must never redirect an in-flight match's send.
            result = await runner.RunAsync(stack.DockerExecutable,
                ["--host", FixedMatchDocker.LocalDockerDesktopEndpoint, .. command], token).ConfigureAwait(false);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            await DiagnoseFailureAsync();
            throw;
        }
        if (result.ExitCode != 0)
            await DiagnoseFailureAsync();
        return ResolveSimulatorControlSendResult(result, datagram.Length);

        async Task DiagnoseFailureAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), timeProvider ?? TimeProvider.System);
            using var diagnostic = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            var status = "unavailable";
            try
            {
                var inspectionTask = runner.RunAsync(stack.DockerExecutable,
                    ["--host", FixedMatchDocker.LocalDockerDesktopEndpoint, "inspect", "--type", "container",
                        "--format", "{{.State.Running}}", transferId], diagnostic.Token);
                _ = inspectionTask.ContinueWith(static completed => _ = completed.Exception,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                var cancellation = Task.Delay(Timeout.InfiniteTimeSpan, diagnostic.Token);
                if (await Task.WhenAny(inspectionTask, cancellation).ConfigureAwait(false) != inspectionTask)
                {
                    status = "cancelled_or_timeout";
                }
                else
                {
                    var inspection = await inspectionTask.ConfigureAwait(false);
                    status = inspection.ExitCode == 0 ? inspection.StandardOutput.Trim() switch
                    {
                        "true" => "running",
                        "false" => "stopped",
                        _ => "unavailable",
                    } : "unavailable";
                }
            }
            catch (OperationCanceledException) { status = "cancelled_or_timeout"; }
            catch (Exception) { /* Diagnostics must preserve the original send outcome. */ }
            TryLog(() => logger.LogWarning(
                "WINDOWS_MATCH_OFFICIAL_PLACEMENT_FAILURE_DIAGNOSTIC run={RunId} transfer={TransferId} state={State} retry=false",
                stack.RunId, transferId, status));
        }
    }

    internal static string[] CreateOfficialPlacementCommand(string transferId, byte[] datagram) =>
        ["exec", transferId, "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
            SimulatorControlDatagramSender.EvidenceSendOption, Convert.ToBase64String(datagram)];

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

    /// <summary>時刻の順序と送信サイズがそろった、シミュレーターへの送信完了記録かを確かめます。</summary>
    /// <param name="evidence">ローカル送信の結果と観測時刻。</param>
    /// <param name="expectedPayloadBytes">送る予定だった本文のバイト数。</param>
    /// <returns>観測がローカルの送信完了を示す場合は true。シミュレーターでの適用は確認しません。</returns>
    internal static bool IsValidSimulatorControlSendEvidence(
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
                item = CaptureRuntimeImageAfterOwnershipCheck(item, HasOwnedContainerLabels(stack, root, service.ServiceName), () =>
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
        CancellationToken token, DateTimeOffset? receivedAfter = null)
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
                    if (current is not null && IsFreshTransport(current, previous) &&
                        (receivedAfter is null || PostGameTransport.IsNewVision(current, receivedAfter.Value, DateTimeOffset.UtcNow)))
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

    private async Task<string> WaitForCraneTrackerAsync(CancellationToken token) =>
        (await WaitForCraneTrackerAsync(token, null)).Message;

    private async Task<(string Message, PostGameReceipt? Receipt)> WaitForCraneTrackerAsync(
        CancellationToken token, PostGameCraneBoundary? boundary)
    {
        const string echo = "source /root/ibis_ws/install/setup.bash && exec ros2 topic echo --qos-durability volatile --once /world_model";
        while (true)
        {
            var result = await stack.RunComposeAsync(runner, token,
                "exec", "-T", "crane", "timeout", "8s", "bash", "-lc",
                boundary is null ? echo : "readlink /proc/self/ns/time && " + echo);
            if (result.ExitCode == 0 && HasCraneTracker(result.StandardOutput))
            {
                if (boundary is null)
                    return (result.StandardOutput, null);
                if (PostGameTransport.ReadReceipt(result.StandardOutput, boundary) is { } receipt)
                    return (result.StandardOutput[(result.StandardOutput.IndexOf('\n') + 1)..], receipt);
            }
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
    string runId = "", ILogger? logger = null, TimeProvider? timeProvider = null,
    Func<RefereeLoopDecisionRecord, bool>? loopDecisionSink = null)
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
    private Func<RefereeLoopDecisionRecord, bool>? diagnosticSink = loopDecisionSink;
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

    /// <summary>周回の判断を診断送信先へ渡します。通知の失敗は試合進行に反映しません。</summary>
    /// <param name="decision">審判の入力と判断を含む一周回分の確定記録。</param>
    internal void RecordLoopDecision(RefereeLoopDecisionRecord decision)
    {
        try { diagnosticSink?.Invoke(decision); }
        catch { /* A diagnostic sink cannot change match progression. */ }
    }

    /// <summary>試合の各周回で確定した判断の通知先を設定します。</summary>
    /// <param name="sink">周回記録を受け取る処理。返した受け付け結果は試合進行に使いません。</param>
    internal void SetLoopDecisionSink(Func<RefereeLoopDecisionRecord, bool> sink) => diagnosticSink = sink;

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

/// <summary>再照合付き命令送信のローカルで確定した結果です。</summary>
/// <param name="CommandName">送信を試みた審判命令名。</param>
/// <param name="LocalSendOutcome">ローカル送信の成否または結果不明の区分。</param>
/// <param name="ResultAtUtc">ローカル送信の結果を記録した UTC 時刻。</param>
/// <param name="ErrorType">送信時の例外型。成功時は null。</param>
internal sealed record WindowsMatchGuardedSend(
    string CommandName, string LocalSendOutcome, DateTimeOffset ResultAtUtc, string? ErrorType = null);

internal sealed class RecordingGameControllerControlClient(
    IGameControllerControlClient inner, WindowsMatchStartDiagnostics diagnostics,
    List<WindowsMatchGuardedSend>? guardedSends = null) : IGameControllerControlClient, ITimedGameControllerControlClient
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

    /// <inheritdoc/>
    public async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
        CancellationToken cancellationToken)
    {
        var read = inner is ITimedGameControllerControlClient timed
            ? await timed.ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false)
            : new GameControllerContinuationStateReadResult(
                await inner.ReadContinuationStateAsync(cancellationToken).ConfigureAwait(false), DateTimeOffset.UtcNow);
        diagnostics.RecordControllerState(read.State);
        return read;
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

    public Task<bool> SendContinueActionAsync(
        GameControllerContinueAction action,
        Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
        CancellationToken cancellationToken)
    {
        if (guardedSends is null)
            return inner.SendContinueActionAsync(action, validateAfterInitialOutput, cancellationToken);

        return ObserveAsync();

        async Task<bool> ObserveAsync()
        {
            var command = GameControllerWebSocketControlClient.GetContinueActionName(action);
            bool sent;
            try
            {
                sent = await inner.SendContinueActionAsync(action, validateAfterInitialOutput, cancellationToken);
            }
            catch (Exception error)
            {
                var outcome = error is OperationCanceledException
                    ? "send_canceled_outcome_unknown" : "send_failed_outcome_unknown";
                guardedSends.Add(new(command, outcome, DateTimeOffset.UtcNow, error.GetType().Name));
                throw;
            }
            guardedSends.Add(new(command, sent ? "send_completed_locally" : "send_skipped_after_socket_recheck",
                DateTimeOffset.UtcNow));
            return sent;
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
    WindowsMatchMcapArchiveEvidence mcapArchiveEvidence,
    WindowsGoalCenter? goalCenter = null,
    bool officialBallPlacement = true)
{
    private readonly Dictionary<string, PlacementEpisode> observedEpisodes = new(StringComparer.Ordinal);
    private readonly HashSet<string> initialDispatchAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> handoffDispatchAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<(string Source, uint Counter, ulong IssuedAt)> dispatchedManual = [];

    internal async Task ObserveAsync(RefereeLifecycleObservation observation, CancellationToken token)
    {
        var udp = observation.Udp;
        if (goalCenter?.TakeCenterRequest(observation) == true)
        {
            var centerTransferId = await verifyTarget(token);
            token.ThrowIfCancellationRequested();
            if (await DispatchAsync(centerTransferId, $"goal:{udp.SourceIdentifier}:{udp.CommandCounter}:{udp.CommandTimestamp}",
                    udp, "GOAL_CENTER", 0, 0, token))
                goalCenter.ConfirmSend(observation.ObservationClock!);
            return;
        }
        if (udp.Command == Referee.Types.Command.Stop)
        {
            if (ManualBallPlacement.FromObservation(observation) is { } request)
                await PlaceManuallyAsync(observation, request, token);
            return;
        }
        if (!officialBallPlacement || udp.OfficialPlacementEventId is not { } eventId ||
            udp.Stage is not (Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf) ||
            !OfficialBallPlacement.TryGetPlacementTeam(udp.Command, out var placementTeam) ||
            observation.ApiSnapshot is not { NextCommand: "DIRECT" } api ||
            api.BlueTeamName != udp.BlueTeamName || api.YellowTeamName != udp.YellowTeamName ||
            string.IsNullOrWhiteSpace(initial.BlueTeamName) || string.IsNullOrWhiteSpace(initial.YellowTeamName) ||
            udp.BlueTeamName != initial.BlueTeamName || udp.YellowTeamName != initial.YellowTeamName ||
            udp.SourceIdentifier != initial.SourceIdentifier)
            return;

        if (!OfficialBallPlacement.IsObservedOfficialPlacement(udp, api, placementTeam!,
                out var observedX, out var observedY, out _, out _) ||
            udp.PacketTimestamp is not { } observedPacketTimestamp ||
            string.IsNullOrWhiteSpace(udp.SourceIdentifier))
            return;

        var isHandoff = udp.OfficialPlacementHandoff is not null;
        if (!observedEpisodes.TryGetValue(eventId, out var episode))
        {
            if (isHandoff)
                return;

            episode = new PlacementEpisode(
                udp.CommandCounter, observedPacketTimestamp, udp.CommandTimestamp,
                udp.SourceIdentifier!, udp.BlueTeamName!, udp.YellowTeamName!, placementTeam!,
                udp.BlueScore, udp.YellowScore, observedX, observedY);
            if (!observedEpisodes.TryAdd(eventId, episode))
                return;
        }
        else if (isHandoff)
        {
            if (handoffDispatchAttempts.Contains(eventId) ||
                !IsEligibleHandoff(episode, udp, placementTeam!, observedX, observedY))
                return;
        }
        else if (handoffDispatchAttempts.Contains(eventId) || initialDispatchAttempts.Contains(eventId) ||
                 !IsSameInitialPlacementObservation(episode, udp, placementTeam!, observedX, observedY))
        {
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
                return;

            // Read the matched referee/API pair last, immediately before dispatch eligibility.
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
            freshUdp.OfficialPlacementHandoff != udp.OfficialPlacementHandoff ||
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

        if (isHandoff &&
            (!IsEligibleHandoff(episode, udp, placementTeam!, x, y) ||
             !IsEligibleHandoff(episode, freshUdp, placementTeam!, x, y)))
            return;

        token.ThrowIfCancellationRequested();
        if (refresh.IsCancellationRequested)
            return;

        var dispatchAttempts = isHandoff ? handoffDispatchAttempts : initialDispatchAttempts;
        if (!dispatchAttempts.Add(eventId))
            return;

        await DispatchAsync(transferId, eventId, freshUdp, placementTeam!, x, y, token);
    }

    private async Task PlaceManuallyAsync(RefereeLifecycleObservation sample, ManualBallPlacement request, CancellationToken token)
    {
        var stop = sample.Udp;
        var key = (request.Source, request.Counter, request.IssuedAt);
        if (dispatchedManual.Contains(key) || stop.SourceIdentifier != initial.SourceIdentifier ||
            string.IsNullOrWhiteSpace(initial.BlueTeamName) || string.IsNullOrWhiteSpace(initial.YellowTeamName) ||
            stop.BlueTeamName != initial.BlueTeamName || stop.YellowTeamName != initial.YellowTeamName)
            return;

        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(token);
        refresh.CancelAfter(TimeSpan.FromSeconds(3));
        string transferId;
        RefereeLifecycleObservation latest;
        try
        {
            transferId = await verifyTarget(refresh.Token);
            latest = await readLatestObservation(sample.RequestSequence, refresh.Token);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return;
        }

        var fresh = latest.Udp;
        if (latest.RequestSequence <= sample.RequestSequence || !(fresh.PacketTimestamp > stop.PacketTimestamp) ||
            fresh.CommandCounter != stop.CommandCounter || fresh.CommandTimestamp != stop.CommandTimestamp ||
            fresh.NextCommand != stop.NextCommand ||
            fresh.Stage != stop.Stage || fresh.SourceIdentifier != stop.SourceIdentifier ||
            fresh.BlueTeamName != stop.BlueTeamName || fresh.YellowTeamName != stop.YellowTeamName ||
            fresh.BlueScore != stop.BlueScore || fresh.YellowScore != stop.YellowScore ||
            fresh.DesignatedPositionX != stop.DesignatedPositionX || fresh.DesignatedPositionY != stop.DesignatedPositionY ||
            ManualBallPlacement.FromObservation(latest) != request || refresh.IsCancellationRequested)
            return;

        token.ThrowIfCancellationRequested();
        if (dispatchedManual.Add(key)) // Consume before sending, including ambiguous transport failures.
            await DispatchAsync(transferId, $"manual:{request.Source}:{request.Counter}:{request.IssuedAt}",
                fresh, "MANUAL", request.X, request.Y, token);
    }

    private async Task<bool> DispatchAsync(string transferId, string eventId, RefereeCommandSnapshot freshUdp,
        string placementTeam, float x, float y, CancellationToken token)
    {
        SimulatorControlSendEvidence? sendEvidence = null;
        var result = "local_send_not_confirmed";
        var evidenceSource = "none";
        try
        {
            var command = OfficialBallPlacement.CreateBallPlacementCommand(x, y);
            sendEvidence = await send(transferId, command, token);
            result = sendEvidence.Result;
            if (sendEvidence.SendStartedAtUtc is not null && sendEvidence.SendReturnedAtUtc is not null &&
                sendEvidence.SentBytes is not null)
                evidenceSource = "udp_socket_send";
            if (result != "local_send_completed")
                throw WindowsDevelopmentMatchInputs.CreateDockerFailureException("exec",
                    sendEvidence.DockerExitCode ?? 1, sendEvidence.DockerStandardError ?? "");
            return WindowsDevelopmentMatch.IsValidSimulatorControlSendEvidence(sendEvidence, command.Length);
        }
        finally
        {
            WindowsDevelopmentMatch.TryLog(() => mcapArchiveEvidence.RecordPlacementSend(new WindowsMatchPlacementSendRecord(
                eventId, freshUdp.CommandCounter, placementTeam!, x, y, result,
                sendEvidence?.Result == "local_send_completed" ? sendEvidence.SendReturnedAtUtc : null,
                sendEvidence?.SentBytes, sendEvidence?.DockerExitCode)
            {
                GoalStop = placementTeam == "GOAL_CENTER" ? freshUdp : null,
            }));
            WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
                "WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND run={RunId} episode={Episode} counter={Counter} team={Team} x_m={X} y_m={Y} send_started_at_utc={SendStartedAtUtc:O} send_returned_at_utc={SendReturnedAtUtc:O} sent_bytes={SentBytes} docker_exit={DockerExitCode} stderr_present={StderrPresent} result={Result} evidence={EvidenceSource} effect=unconfirmed",
                runId, eventId, freshUdp.CommandCounter, placementTeam, x, y,
                sendEvidence?.SendStartedAtUtc, sendEvidence?.SendReturnedAtUtc,
                sendEvidence?.SentBytes, sendEvidence?.DockerExitCode,
                !string.IsNullOrWhiteSpace(sendEvidence?.DockerStandardError), result, evidenceSource));
        }
    }

    private static bool IsSameInitialPlacementObservation(
        PlacementEpisode episode, RefereeCommandSnapshot udp, string placementTeam, float x, float y)
    {
        return placementTeam == episode.PlacementTeam &&
            OfficialBallPlacement.TryGetPlacementTeam(udp.Command, out var commandTeam) &&
            commandTeam == episode.PlacementTeam &&
            udp.CommandCounter == episode.InitialCommandCounter &&
            udp.PacketTimestamp is { } packetTimestamp && packetTimestamp >= episode.InitialPacketTimestamp &&
            udp.CommandTimestamp == episode.InitialCommandTimestamp &&
            udp.SourceIdentifier == episode.SourceIdentifier &&
            udp.BlueTeamName == episode.BlueTeamName && udp.YellowTeamName == episode.YellowTeamName &&
            udp.BlueScore == episode.BlueScore && udp.YellowScore == episode.YellowScore &&
            udp.DesignatedPositionX is { } targetX && udp.DesignatedPositionY is { } targetY &&
            Math.Abs(x - episode.PlacementX) <= 0.001f && Math.Abs(y - episode.PlacementY) <= 0.001f &&
            Math.Abs(targetX / 1000f - episode.PlacementX) <= 0.001f &&
            Math.Abs(targetY / 1000f - episode.PlacementY) <= 0.001f;
    }

    private static bool IsEligibleHandoff(
        PlacementEpisode episode, RefereeCommandSnapshot udp, string placementTeam, float x, float y)
    {
        var handoff = udp.OfficialPlacementHandoff;
        if (handoff is null || string.IsNullOrWhiteSpace(handoff.FailureEventId) ||
            string.IsNullOrWhiteSpace(episode.SourceIdentifier) ||
            handoff.FailedBy.ToString().ToUpperInvariant() != episode.PlacementTeam ||
            placementTeam != OppositeTeam(episode.PlacementTeam) ||
            udp.CommandCounter <= episode.InitialCommandCounter ||
            udp.PacketTimestamp is not { } packetTimestamp || packetTimestamp <= episode.InitialPacketTimestamp ||
            episode.InitialCommandTimestamp is not { } initialCommandTimestamp ||
            udp.CommandTimestamp is not { } commandTimestamp || commandTimestamp <= initialCommandTimestamp ||
            udp.SourceIdentifier != episode.SourceIdentifier ||
            udp.BlueTeamName != episode.BlueTeamName || udp.YellowTeamName != episode.YellowTeamName ||
            udp.BlueScore != episode.BlueScore || udp.YellowScore != episode.YellowScore ||
            udp.DesignatedPositionX is not { } targetX || udp.DesignatedPositionY is not { } targetY ||
            Math.Abs(x - episode.PlacementX) > 0.001f || Math.Abs(y - episode.PlacementY) > 0.001f ||
            Math.Abs(targetX / 1000f - episode.PlacementX) > 0.001f ||
            Math.Abs(targetY / 1000f - episode.PlacementY) > 0.001f)
            return false;

        return handoff.FailureTimestamp > initialCommandTimestamp;
    }

    private static string OppositeTeam(string team) => team == "BLUE" ? "YELLOW" : "BLUE";

    private sealed class PlacementEpisode(
        uint initialCommandCounter, ulong initialPacketTimestamp, ulong? initialCommandTimestamp,
        string sourceIdentifier, string blueTeamName, string yellowTeamName, string placementTeam,
        uint blueScore, uint yellowScore, float placementX, float placementY)
    {
        internal uint InitialCommandCounter { get; } = initialCommandCounter;
        internal ulong InitialPacketTimestamp { get; } = initialPacketTimestamp;
        internal ulong? InitialCommandTimestamp { get; } = initialCommandTimestamp;
        internal string SourceIdentifier { get; } = sourceIdentifier;
        internal string BlueTeamName { get; } = blueTeamName;
        internal string YellowTeamName { get; } = yellowTeamName;
        internal string PlacementTeam { get; } = placementTeam;
        internal uint BlueScore { get; } = blueScore;
        internal uint YellowScore { get; } = yellowScore;
        internal float PlacementX { get; } = placementX;
        internal float PlacementY { get; } = placementY;
    }
}

internal sealed class ComposeMatchUdp(Func<CancellationToken, string[], Task<string>> compose, bool ballOnlyKickoff = false)
    : IRefereePacketReceiver, IRefereeTimestampedPacketReceiver
{
    private static readonly string[] TransferExecutable =
        ["exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll"];

    private bool secondHalfSetup;

    internal byte[] CreateKickoffSetupCommand(bool blueTeamOnPositiveHalf) => ballOnlyKickoff
        ? SimulatorKickoffFixture.CreateBallOnlySetupCommand()
        : SimulatorKickoffFixture.CreateOwnHalfSetupCommand(blueTeamOnPositiveHalf);

    /// <summary>後半準備の条件がそろった最初の観測で、シミュレーターのキックオフ配置を一度準備します。</summary>
    /// <param name="sample">審判の指令、進行段階、チームのサイドを含む観測。</param>
    /// <param name="token">呼び出し元の取り消しを通知するトークン。</param>
    /// <param name="capture">後半準備の判断と送信結果を残す任意の周回記録。</param>
    /// <returns>必要な準備の送信または不要との判定が終わるタスク。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が待機または送信を取り消したとき。</exception>
    internal async Task PrepareSecondHalfAsync(RefereeCommandSnapshot sample, CancellationToken token,
        RefereeLoopDecisionCapture? capture = null)
    {
        capture?.SetFixturePreparation("second_half_setup", secondHalfSetup,
            secondHalfSetup ? "already_completed" : "not_required");
        // Apply the same kickoff setup policy once during second-half preparation.
        if (sample.Stage == Referee.Types.Stage.NormalSecondHalfPre &&
            sample.Command is Referee.Types.Command.Stop or Referee.Types.Command.PrepareKickoffBlue or Referee.Types.Command.PrepareKickoffYellow &&
            !secondHalfSetup && sample.BlueTeamOnPositiveHalf is { } bluePositive)
        {
            capture?.SetFixturePreparation("second_half_setup", false, "send_in_progress");
            try
            {
                await SendSimulatorControlAsync(CreateKickoffSetupCommand(bluePositive), token);
                secondHalfSetup = true;
                capture?.SetFixturePreparation("second_half_setup", true, "send_completed_locally");
            }
            catch
            {
                capture?.SetFixturePreparation("second_half_setup", false, "send_outcome_unknown");
                throw;
            }
        }
    }

    /// <summary>試走の UDP 転送から審判パケットの本文を受け取ります。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>審判パケットの本文。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) =>
        (await ReceiveWithTimestampAsync(cancellationToken).ConfigureAwait(false)).Payload;

    /// <summary>試走の UDP 転送から審判パケットと元の受信時刻を読み取ります。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>審判パケットと受信 UTC。時刻を復元できない場合も、パケットを理由付きで返します。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    /// <exception cref="FormatException">パケットの本文を復号できない形式で受け取ったとき。</exception>
    public async ValueTask<RefereePacketReceiveResult> ReceiveWithTimestampAsync(CancellationToken cancellationToken)
    {
        var response = await compose(cancellationToken, [.. TransferExecutable, "--observe", "referee"])
            .ConfigureAwait(false);
        try { return DecodeRefereeObservation(response); }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The Linux referee observer returned an invalid datagram.", exception);
        }
    }

    /// <summary>転送した審判の受信 UTC ticks と Base64 本文を分離し、欠落や不正な時刻を識別します。</summary>
    internal static RefereePacketReceiveResult DecodeRefereeObservation(string response)
    {
        var separator = response.IndexOf(':');
        var payloadText = separator < 0 ? response.Trim() : response[(separator + 1)..].Trim();
        DateTimeOffset? receivedAtUtc = null;
        string? timestampDiagnostic = null;
        if (separator < 0)
            timestampDiagnostic = "timestamp_missing";
        else if (long.TryParse(response.AsSpan(0, separator), NumberStyles.None,
                     CultureInfo.InvariantCulture, out var utcTicks) &&
                 utcTicks >= DateTime.MinValue.Ticks && utcTicks <= DateTime.MaxValue.Ticks)
            receivedAtUtc = new DateTimeOffset(utcTicks, TimeSpan.Zero);
        else
            timestampDiagnostic = "timestamp_invalid";
        return new(Convert.FromBase64String(payloadText), receivedAtUtc, timestampDiagnostic);
    }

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
    Action<RefereeCommandSnapshot, GameControllerMatchSnapshot, long, DateTimeOffset>? observeMatch = null,
    TimeProvider? timeProvider = null,
    bool requireFreshPacketTimestamp = true) : IRefereeLifecycleObservationSource
{
    private long sequence;
    private ulong? previousPacketTimestamp;
    private TimeProvider Clock { get; } = timeProvider ?? api.TimeProvider;

    /// <summary>新しい審判パケットと、それに整合する管理 API の試合状態を読み取ります。</summary>
    /// <param name="previousRequestSequence">前回までの観測要求番号。</param>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>同じ周回で扱える新しい審判パケットと管理 API の状態。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    public async Task<RefereeLifecycleObservation> WaitForNextAsync(
        long previousRequestSequence, CancellationToken cancellationToken)
    {
        while (true)
        {
            var udp = await referee.WaitForChangeAsync(null, cancellationToken);
            var udpReceivedAtTimestamp = udp.ReceivedAtTimestamp ?? Clock.GetTimestamp();
            if (!IsFreshUdp(udpReceivedAtTimestamp))
            {
                await Task.Delay(100, cancellationToken);
                continue;
            }
            GameControllerLifecycleApiState? lifecycle = null;
            GameControllerMatchSnapshot? state;
            long matchedAtTimestamp;
            DateTimeOffset matchedAtUtc;
            if (udp.Command == Referee.Types.Command.Stop || udp.Stage == Referee.Types.Stage.PostGame)
            {
                // Keep the offered actions paired with a UDP update, then discard that pre-wait API
                // candidate and read again. The second API parse must postdate the UDP acquisition.
                var initialPacketTimestamp = udp.PacketTimestamp;
                _ = await api.ReadLifecycleStateAsync(cancellationToken);
                udp = await referee.WaitForChangeAsync(null, cancellationToken);
                udpReceivedAtTimestamp = udp.ReceivedAtTimestamp ?? Clock.GetTimestamp();
                if (initialPacketTimestamp is not { } initialTimestamp ||
                    udp.PacketTimestamp is not { } nextTimestamp || nextTimestamp <= initialTimestamp ||
                    !IsFreshUdp(udpReceivedAtTimestamp))
                {
                    await Task.Delay(100, cancellationToken);
                    continue;
                }
                lifecycle = await api.ReadLifecycleStateAsync(cancellationToken);
                if (lifecycle is null ||
                    lifecycle.MatchStateParsedAtTimestamp < udpReceivedAtTimestamp ||
                    lifecycle.ContinuationParsedAtTimestamp < udpReceivedAtTimestamp ||
                    !IsFreshApi(lifecycle.MatchStateParsedAtTimestamp) ||
                    !IsFreshApi(lifecycle.ContinuationParsedAtTimestamp))
                {
                    await Task.Delay(100, cancellationToken);
                    continue;
                }
                state = lifecycle.MatchState;
                (matchedAtTimestamp, matchedAtUtc) = (lifecycle.ParsedAtTimestamp, lifecycle.ParsedAtUtc);
            }
            else
            {
                // Retain the kickoff and placement path: parsed API evidence follows the received UDP.
                var read = await api.ReadTimedMatchStateAsync(cancellationToken);
                if (read is null)
                {
                    await Task.Delay(100, cancellationToken);
                    continue;
                }
                state = read.Snapshot;
                (matchedAtTimestamp, matchedAtUtc) = (read.ParsedAtTimestamp, read.ParsedAtUtc);
                if (matchedAtTimestamp < udpReceivedAtTimestamp || !IsFreshApi(matchedAtTimestamp))
                {
                    await Task.Delay(100, cancellationToken);
                    continue;
                }
            }
            var scorePresenceComplete = udp.HasBlueTeamInfo && udp.HasYellowTeamInfo &&
                udp.HasBlueScore && udp.HasYellowScore && state?.BlueScore is not null && state.YellowScore is not null;
            var scoresMatch = scorePresenceComplete &&
                state!.BlueScore == udp.BlueScore && state.YellowScore == udp.YellowScore;
            var scoreConflict = state is not null &&
                ((udp.HasBlueTeamInfo && udp.HasBlueScore &&
                  state.BlueScore is { } blueScore && blueScore != udp.BlueScore) ||
                 (udp.HasYellowTeamInfo && udp.HasYellowScore &&
                  state.YellowScore is { } yellowScore && yellowScore != udp.YellowScore));
            var clockExpiryWithoutCompleteScores = !scorePresenceComplete && !scoreConflict &&
                IsReadyManualEndGame(lifecycle?.Continuation) &&
                udp.Command == Referee.Types.Command.Stop &&
                udp.Stage == Referee.Types.Stage.NormalSecondHalf &&
                udp.StageTimeLeftMicroseconds is <= 0 &&
                state?.Command == GameControllerCommandKind.Stop &&
                state.Phase == GameControllerMatchPhase.Stop &&
                state.Stage == "NORMAL_SECOND_HALF";
            var scoresAllowObservation = udp.Stage == Referee.Types.Stage.PostGame
                ? GameControllerStateMapping.MatchesPostGame(state, udp, allowMissingScores: true)
                : udp.Command == Referee.Types.Command.Stop
                    ? scoresMatch || clockExpiryWithoutCompleteScores
                    : state?.BlueScore == udp.BlueScore && state.YellowScore == udp.YellowScore;
            if (udp.YellowTeamName == yellowTeam && udp.PacketTimestamp is { } timestamp &&
                (previousPacketTimestamp is not { } previous || timestamp > previous) &&
                state is not null && GameControllerStateMapping.TryParseStage(state.Stage, out var stage) &&
                stage == udp.Stage && GameControllerStateMapping.MatchesUdpCommand(state, udp) &&
                scoresAllowObservation)
            {
                observeMatch?.Invoke(udp, state, matchedAtTimestamp, matchedAtUtc);
                previousPacketTimestamp = timestamp;
                sequence = checked(Math.Max(sequence, previousRequestSequence) + 1);
                return new(sequence, udp, state.Command.ToString(), state.Phase.ToString(), state.Stage,
                    state.StageTimeLeft, state, lifecycle?.Continuation,
                    lifecycle?.ParsedAtUtc ?? matchedAtUtc)
                {
                    MatchedAtTimestamp = matchedAtTimestamp,
                    UdpReceivedAtTimestamp = udpReceivedAtTimestamp,
                    ApiParsedAtTimestamp = lifecycle?.ParsedAtTimestamp ?? matchedAtTimestamp,
                    ApiMatchStateParsedAtTimestamp = lifecycle?.MatchStateParsedAtTimestamp ?? matchedAtTimestamp,
                    ApiContinuationParsedAtTimestamp = lifecycle?.ContinuationParsedAtTimestamp,
                    ObservationClock = Clock,
                    RequiresFreshPacketTimestamp = requireFreshPacketTimestamp,
                };
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    private bool IsFreshUdp(long timestamp)
    {
        var age = Clock.GetElapsedTime(timestamp, Clock.GetTimestamp());
        return age >= TimeSpan.Zero && age <= ServiceReceiveDiagnostics.FreshnessWindow;
    }

    private bool IsFreshApi(long timestamp)
    {
        var age = Clock.GetElapsedTime(timestamp, Clock.GetTimestamp());
        return age >= TimeSpan.Zero && age <= ServiceReceiveDiagnostics.FreshnessWindow;
    }

    private static bool IsReadyManualEndGame(GameControllerContinuationState? continuation) =>
        continuation?.ContinueActions.Any(action =>
            action.Type == "END_GAME" && action.ForTeam == "UNKNOWN" &&
            action.State == "READY_MANUAL" && !action.HasContinuationIssues) == true;
}
