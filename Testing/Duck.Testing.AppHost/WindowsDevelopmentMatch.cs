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
using Google.Protobuf;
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
    double penaltyPlacementRequiredDistanceMeters,
    WindowsMatchPreflight preflight,
    BallPlacementModes placementModes,
    ResourceNotificationService notifications,
    IHostApplicationLifetime lifetime,
    ILogger<WindowsDevelopmentMatch> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // Nonfinite telemetry is evidence of an invalid sample, not a reason to lose the result.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };
    internal static string SerializeMatchResult(object result) => JsonSerializer.Serialize(result, JsonOptions);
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
        var startDiagnostics = new WindowsMatchStartDiagnostics();
        var continuationDiagnostics = new List<RefereeContinuationDiagnostic>();
        WindowsMatchSimulatorSetupEvidence? simulatorSetup = null;
        Task<WindowsMatchVisionObservationEvidence>? postSetupVisionTask = null;
        WindowsMatchVisionObservationEvidence? postSetupVision = null;
        string? failure = null;
        BallPlacementFixtureCore? placementFixture = null;
        WindowsGoalPlacementObservation? goalObservation = null;
        WindowsMatchPlacementTarget? placementTarget = null;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            startup.CancelAfter(StartupTimeout);
            await notifications.WaitForResourceAsync(runtimeResourceName, KnownResourceStates.Running, startup.Token);
            await VerifyRunningImagesAsync(imageEvidence, startup.Token);
            placementTarget = await ReadCurrentPlacementTargetAsync(imageEvidence, startup.Token)
                ?? throw new InvalidOperationException("The owned simulator and transfer do not share the verified match network namespace.");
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
                new GameControllerWebSocketControlClient(endpoint), startDiagnostics);
            var udp = new ComposeMatchUdp(ComposeAsync);
            using var referee = new UdpRefereeCommandSource(udp);
            var recordedReferee = new RecordingRefereeCommandSource(referee, startDiagnostics);
            var observation = new ComposeRefereeObservation(recordedReferee, new GameControllerStateClient(endpoint, ConnectAsync), yellowTeam);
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
                await SendVerifiedSimulatorControlAsync(placementTarget, imageEvidence, setupDatagram, startup.Token);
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

            stage = "start";
            using (var start = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                start.CancelAfter(StartTimeout);
                try
                {
                    kickoff = await driver.DriveToActiveAsync(start.Token);
                    var cursor = 0L;
                    while (progress.Evidence is null)
                    {
                        var sample = await observation.WaitForNextAsync(cursor, start.Token);
                        cursor = sample.RequestSequence;
                        if (sample.Udp.CommandCounter != kickoff.CommandCounter)
                            throw new InvalidOperationException("The initial kickoff ended before in-play clock progress was verified.");
                        progress.Observe(sample);
                    }
                    startDiagnostics.Freeze();
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    using var diagnostics = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    diagnostics.CancelAfter(TimeSpan.FromSeconds(3));
                    try { continuationAtFailure = await driver.ReadContinuationStateAsync(diagnostics.Token); }
                    catch (OperationCanceledException) when (diagnostics.IsCancellationRequested) { }
                    throw new TimeoutException("Initial kickoff did not reach RUNNING with a decreasing stage clock within ten seconds.");
                }
                finally
                {
                    (postSetupVisionTask, postSetupVision) = SchedulePostSetupVisionObservation(after,
                        simulatorSetup?.SendCompletedAtUtc);
                }
            }


            placementFixture = new BallPlacementFixtureCore(driver,
                token => IsCurrentPlacementTargetAsync(placementTarget, imageEvidence, token),
                token => IsCurrentPlacementTargetAsync(placementTarget, imageEvidence, token),
                (x, y, token) => SendPinnedSimulatorControlAsync(placementTarget, BallPlacementFixtureCore.CreateBallPlacementCommand(x, y), token),
                (_, _) => throw new InvalidOperationException("Initial setup belongs to the Windows startup path."),
                placementTarget.Simulator.ContainerId, stack.RunId, initial.Udp, placementModes,
                includeOtherFixtures: false, freshBeforeDispatch: observation.WaitForNextAsync,
                freshPenaltyTrackerBall: token => ReadLinuxPenaltyTrackerBallAsync(udp, token),
                penaltyPlacementRequiredDistanceMeters: penaltyPlacementRequiredDistanceMeters,
                initialTrackerFrameNumber: firstTracker!.FrameNumber,
                initialTrackerTimestampSeconds: firstTracker.Timestamp,
                freshPenaltyBeforeDispatch: observation.WaitForNextWithContinuationAsync);

            goalObservation = new WindowsGoalPlacementObservation(initial.Udp);
            stage = "match";
            logger.LogInformation("Windows match is in play and the stage clock is advancing.");
            using var match = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            match.CancelAfter(MaximumDuration);
            if (!await driver.SetAutoContinueAsync(true, match.Token))
                throw new InvalidOperationException("The Game Controller did not confirm autoContinue after kickoff.");
            termination = await driver.ContinueMatchUntilPostGameAsync(kickoff, MaximumDuration, stoppingToken,
                async (sample, token) =>
                {
                    var newGoal = goalObservation.Observe(sample);
                    if (newGoal)
                        goalObservation.RecordBaseline(await TryReadBallVisionAsync(udp, token));
                    await placementFixture.ObserveAsync(sample, token);
                    if (goalObservation.NeedsCenterSample)
                        goalObservation.RecordCenterSample(await TryReadBallVisionAsync(udp, token));
                    // The shared continuation gate drives the normal stages. Centre the
                    // existing fixture again if the second-half preparation is blocked.
                    if (sample.Udp.Stage == Referee.Types.Stage.NormalSecondHalfPre &&
                        sample.Udp.Command is Referee.Types.Command.Stop or Referee.Types.Command.PrepareKickoffBlue or Referee.Types.Command.PrepareKickoffYellow &&
                        !secondHalfSetup && sample.Udp.BlueTeamOnPositiveHalf is { } secondHalfBluePositive)
                    {
                        await SendVerifiedSimulatorControlAsync(placementTarget, imageEvidence,
                            SimulatorKickoffFixture.CreateOwnHalfSetupCommand(secondHalfBluePositive), token);
                        secondHalfSetup = true;
                    }
                }, diagnostic => continuationDiagnostics.Add(diagnostic with { RunId = stack.RunId }));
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
            if (simulatorSetup is not null && postSetupVisionTask is null && postSetupVision is null)
                (postSetupVisionTask, postSetupVision) = SchedulePostSetupVisionObservation(after,
                    simulatorSetup?.SendCompletedAtUtc);
            if (postSetupVisionTask is not null)
                postSetupVision = await postSetupVisionTask;
            outcome = await PersistResultAndStopAsync(
                Path.Combine(resultDirectory, "windows-match-result.json"),
                outcome,
                () => SerializeMatchResult(new
                {
                    status = outcome, stage, failure, sourceCommit, stack.RunId, stack.ProjectName, preflight,
                    runningImages = imageEvidence, trackerTransport,
                    visionBefore = before, visionAfter = after, firstVision, firstTracker, finalTracker, firstWorldModel, finalWorldModel,
                    kickoff, inPlayProgress = progress.Evidence, termination, continuationAtFailure,
                    startDiagnostics = startDiagnostics.Snapshot(), continuationDiagnostics, simulatorSetup, postSetupVision,
                    placementModes, placementTarget, ballPlacementEvents = placementFixture?.Events,
                    goalPlacementObservations = goalObservation?.Events,
                }),
                new { actions = startDiagnostics.Snapshot(), simulatorSetup, postSetupVision },
                continuationDiagnostics,
                logger,
                AppHostTerminationState.MarkFailed,
                lifetime.StopApplication);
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

    private static void TryLog(Action writeLog)
    {
        try { writeLog(); }
        catch { /* Logging failure must not prevent result persistence or shutdown. */ }
    }

    private bool secondHalfSetup;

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

    private static async Task<WindowsMatchTrackerSample> ReadLinuxTrackerAsync(ComposeMatchUdp udp, CancellationToken token)
    {
        var datagram = await udp.ObserveAsync("tracker", token);
        var tracker = TrackerWrapperPacket.Parser.ParseFrom(datagram);
        if (tracker.SourceName != "ibis" || tracker.Uuid != "ibis" || tracker.TrackedFrame is null)
            throw new InvalidDataException("The owned Linux namespace did not receive the standard Duck Tracker frame.");
        return new(tracker.SourceName, tracker.Uuid, tracker.TrackedFrame.FrameNumber, tracker.TrackedFrame.Timestamp);
    }

    private static async Task<PenaltyPlacementTrackerBallSample?> ReadLinuxPenaltyTrackerBallAsync(
        ComposeMatchUdp udp, CancellationToken token)
    {
        WindowsMatchTrackerDatagram received;
        TrackerWrapperPacket tracker;
        try
        {
            received = await udp.ObserveTrackerEvidenceAsync(token);
            tracker = TrackerWrapperPacket.Parser.ParseFrom(received.Datagram);
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or JsonException or InvalidProtocolBufferException)
        {
            return null;
        }
        return ParseLinuxPenaltyTrackerBall(tracker, received.ReceivedAtUtc);
    }

    internal static PenaltyPlacementTrackerBallSample? ParseLinuxPenaltyTrackerBall(
        TrackerWrapperPacket tracker, DateTimeOffset receivedAtUtc)
    {
        var frame = tracker.TrackedFrame;
        var primaryBall = frame?.Balls.FirstOrDefault();
        if (frame is null || primaryBall?.Pos is not { HasX: true, HasY: true } position ||
            !float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
            !primaryBall.HasVisibility || !float.IsFinite(primaryBall.Visibility) || primaryBall.Visibility <= 0)
            return null;
        return new(tracker.SourceName, tracker.Uuid, frame.FrameNumber, frame.Timestamp,
            position.X, position.Y, receivedAtUtc, primaryBall.Visibility);
    }

    private static async Task<WindowsMatchVisionSample> ReadLinuxVisionAsync(ComposeMatchUdp udp, CancellationToken token)
    {
        while (true)
        {
            var datagram = await udp.ObserveAsync("vision", token);
            if (SSL_WrapperPacket.Parser.ParseFrom(datagram).Detection is { } detection)
                return new(detection.FrameNumber, detection.CameraId, detection.TCapture,
                    detection.Balls.Select(ball => new WindowsMatchBallPosition(ball.X, ball.Y)).ToArray());
        }
    }

    private static async Task<WindowsMatchVisionSample?> TryReadBallVisionAsync(ComposeMatchUdp udp, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try { return await ReadLinuxVisionAsync(udp, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or InvalidOperationException or Google.Protobuf.InvalidProtocolBufferException)
        { return null; }
    }

    private async Task<WindowsMatchPlacementTarget?> ReadCurrentPlacementTargetAsync(
        IReadOnlyList<WindowsMatchRunningImageEvidence> images, CancellationToken token)
    {
        var identities = new Dictionary<string, WindowsMatchPlacementIdentity>();
        foreach (var service in new[] { ComposeSimulationStack.OwnerServiceName, "simulator", "development-udp-transfer" })
        {
            var expected = images.SingleOrDefault(item => item.Service == service && item.VerificationStatus == "verified");
            if (expected?.ContainerId is not { Length: 64 } id || !id.All(Uri.IsHexDigit) || expected.RuntimeImage is null ||
                await ComposeAsync(token, "ps", "--quiet", service) != id)
                return null;
            var json = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                ["inspect", "--type", "container", "--format", "{{json .}}", id], token);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var identity = WindowsMatchPlacementIdentity.Read(root, expected, HasOwnedContainerLabels(root, service));
            if (identity is null) return null;
            // Read the kernel namespace from each exact container, not just Docker network metadata.
            var networkNamespace = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                ["exec", id, "readlink", "/proc/self/ns/net"], token);
            if (!UdpTransfer.MatchesNetworkNamespace(networkNamespace, networkNamespace)) return null;
            var processNamespace = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                ["exec", id, "readlink", "/proc/self/ns/pid"], token);
            if (!UdpTransfer.MatchesProcessNamespace(processNamespace, processNamespace)) return null;
            identity = identity with { NetworkNamespace = networkNamespace, ProcessNamespace = processNamespace };
            if (identity is null) return null;
            identities.Add(service, identity);
        }
        return WindowsMatchPlacementTarget.Create(identities[ComposeSimulationStack.OwnerServiceName],
            identities["simulator"], identities["development-udp-transfer"]);
    }

    private async Task<bool> IsCurrentPlacementTargetAsync(WindowsMatchPlacementTarget expected,
        IReadOnlyList<WindowsMatchRunningImageEvidence> images, CancellationToken token) =>
        await ReadCurrentPlacementTargetAsync(images, token) == expected;

    private Task SendPinnedSimulatorControlAsync(WindowsMatchPlacementTarget target, byte[] datagram, CancellationToken token) =>
        WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner, target.CreateSendArguments(datagram), token);

    private async Task SendVerifiedSimulatorControlAsync(WindowsMatchPlacementTarget target,
        IReadOnlyList<WindowsMatchRunningImageEvidence> images, byte[] datagram, CancellationToken token)
    {
        if (!await IsCurrentPlacementTargetAsync(target, images, token))
            throw new InvalidOperationException("Simulator control target identity changed before dispatch.");
        await SendPinnedSimulatorControlAsync(target, datagram, token);
        if (!await IsCurrentPlacementTargetAsync(target, images, token))
            throw new InvalidOperationException("Simulator control target identity changed after dispatch.");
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

                var json = await WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner,
                    ["inspect", "--type", "container", "--format", "{{json .}}", id], token);
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                item = CaptureRuntimeImageAfterOwnershipCheck(item, HasOwnedContainerLabels(root, service.ServiceName), () =>
                    (ReadInspectString(root, "Image"), ReadNestedInspectString(root, "Config", "Image")));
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
        Func<(string? Image, string? ConfigImage)> readRuntimeImage)
    {
        if (!ownershipMatches)
            return evidence.WithOwnershipFailure("Container ownership does not match the current run.");

        var (image, configImage) = readRuntimeImage();
        return evidence.WithRuntimeImage(image, configImage);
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
            var result = await runner.RunAsync(stack.DockerExecutable,
                stack.CreateComposeArguments("exec", "-T", "crane", "timeout", "8s", "bash", "-lc",
                    "source /root/ibis_ws/install/setup.bash && exec ros2 topic echo --qos-durability volatile --once /world_model"), token);
            if (result.ExitCode == 0 && HasCraneTracker(result.StandardOutput))
                return result.StandardOutput;
            await Task.Delay(250, token);
        }
    }

    internal static bool HasCraneTracker(string output) =>
        Regex.IsMatch(output, @"(?im)^\s*tracker_detected:\s*true\s*$") &&
        Regex.IsMatch(output, @"(?im)^\s*available_tracker:\s*true\s*$");

    private async Task<string> ComposeAsync(CancellationToken token, params string[] arguments)
    {
        var result = await runner.RunAsync(stack.DockerExecutable, stack.CreateComposeArguments(arguments), token);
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
        null);

    internal WindowsMatchRunningImageEvidence WithContainerId(string id) => this with { ContainerId = id };

    internal WindowsMatchRunningImageEvidence WithRuntimeImage(string? image, string? configImage)
    {
        var status = string.IsNullOrWhiteSpace(image)
            ? "runtime_image_missing"
            : RequiresPreflightImage && string.IsNullOrWhiteSpace(PreflightImageId)
                ? "preflight_image_id_missing"
                : PreflightImageId is not null && PreflightImageId != image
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

// The shared owner namespace and exact process identities are pinned, not just service names.
internal sealed record WindowsMatchPlacementIdentity(string ContainerId, string Image, string StartedAt, int Pid,
    string NetworkMode, string? SandboxKey, string? NetworkNamespace = null, string? ProcessNamespace = null, string? PidMode = null)
{
    internal static WindowsMatchPlacementIdentity? Read(JsonElement root, WindowsMatchRunningImageEvidence expected, bool owned)
    {
        static string? String(JsonElement value, string key) =>
            value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
        if (!owned || expected.ContainerId is not { Length: 64 } id || !id.All(Uri.IsHexDigit) ||
            String(root, "Id") != id || expected.RuntimeImage is not { } image || String(root, "Image") != image ||
            !root.TryGetProperty("State", out var state) || String(state, "Status") != "running" ||
            (state.TryGetProperty("Health", out var health) && String(health, "Status") == "unhealthy") ||
            String(state, "StartedAt") is not { Length: > 0 } started ||
            !state.TryGetProperty("Pid", out var pidValue) || !pidValue.TryGetInt32(out var pid) || pid <= 0 ||
            !root.TryGetProperty("HostConfig", out var host) || String(host, "NetworkMode") is not { Length: > 0 } mode ||
            !root.TryGetProperty("NetworkSettings", out var network))
            return null;
        return new(id, image, started, pid, mode, String(network, "SandboxKey"), PidMode: String(host, "PidMode"));
    }
}

internal sealed record WindowsMatchPlacementTarget(WindowsMatchPlacementIdentity Owner,
    WindowsMatchPlacementIdentity Simulator, WindowsMatchPlacementIdentity Transfer)
{
    internal static WindowsMatchPlacementTarget? Create(WindowsMatchPlacementIdentity owner,
        WindowsMatchPlacementIdentity simulator, WindowsMatchPlacementIdentity transfer)
    {
        var mode = "container:" + owner.ContainerId;
        return owner.ContainerId != simulator.ContainerId && owner.ContainerId != transfer.ContainerId &&
            simulator.ContainerId != transfer.ContainerId &&
            !string.IsNullOrWhiteSpace(owner.SandboxKey) && !owner.NetworkMode.StartsWith("container:", StringComparison.Ordinal) &&
            simulator.NetworkMode == mode && transfer.NetworkMode == mode &&
            UdpTransfer.MatchesNetworkNamespace(owner.NetworkNamespace, simulator.NetworkNamespace) &&
            UdpTransfer.MatchesNetworkNamespace(owner.NetworkNamespace, transfer.NetworkNamespace) &&
            transfer.PidMode == "container:" + simulator.ContainerId &&
            UdpTransfer.MatchesProcessNamespace(simulator.ProcessNamespace, transfer.ProcessNamespace) &&
            owner.ProcessNamespace != simulator.ProcessNamespace &&
            (string.IsNullOrEmpty(simulator.SandboxKey) || simulator.SandboxKey == owner.SandboxKey) &&
            (string.IsNullOrEmpty(transfer.SandboxKey) || transfer.SandboxKey == owner.SandboxKey)
            ? new(owner, simulator, transfer) : null;
    }

    internal string[] CreateSendArguments(byte[] datagram) =>
        ["exec", Transfer.ContainerId, "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
            "--send-simulator-control", Convert.ToBase64String(datagram), "--expected-netns", Owner.NetworkNamespace!, "--expected-pidns", Simulator.ProcessNamespace!];
}

internal sealed record WindowsMatchTrackerSample(string SourceName, string Uuid, uint FrameNumber, double Timestamp);
internal sealed record WindowsMatchBallPosition(float Xmm, float Ymm);
internal sealed record WindowsMatchVisionSample(uint FrameNumber, uint CameraId, double CaptureTime,
    IReadOnlyList<WindowsMatchBallPosition>? Balls = null);
internal sealed record WindowsGoalPlacementEvidence(uint BlueScore, uint YellowScore, string ExpectedTeam,
    RefereeCommandSnapshot? Stop, WindowsMatchVisionSample? Baseline = null,
    WindowsMatchVisionSample? Center = null, WindowsMatchVisionSample? LastBallSample = null, RefereeCommandSnapshot? Prepare = null,
    RefereeCommandSnapshot? NormalStart = null, RefereeCommandSnapshot? FirstScoreObservation = null);

/// <summary>Observational only: a measured center and the actual kickoff are independent evidence.</summary>
internal sealed class WindowsGoalPlacementObservation(RefereeCommandSnapshot baseline)
{
    private uint blue = baseline.BlueScore, yellow = baseline.YellowScore;
    private bool prepareArmed;
    private uint? promotedStopCounter;
    private RefereeLifecycleObservation? previousObservation;
    internal List<WindowsGoalPlacementEvidence> Events { get; } = [];
    private WindowsGoalPlacementEvidence? Current => Events.LastOrDefault();
    internal bool NeedsCenterSample { get; private set; }

    internal bool Observe(RefereeLifecycleObservation observation)
    {
        var previous = previousObservation;
        previousObservation = observation;
        var udp = observation.Udp;
        var api = observation.ApiSnapshot;
        var expectedTeam = udp.BlueScore > blue && udp.YellowScore == yellow ? "YELLOW" :
            udp.YellowScore > yellow && udp.BlueScore == blue ? "BLUE" : null;
        var changed = udp.BlueScore != blue || udp.YellowScore != yellow;
        if (changed)
        {
            blue = udp.BlueScore; yellow = udp.YellowScore;
            promotedStopCounter = null;
            prepareArmed = false;
            NeedsCenterSample = false;
            if (expectedTeam is not null)
                Events.Add(new(blue, yellow, expectedTeam, null, FirstScoreObservation: udp));
        }
        if (Current is not { } current || current.BlueScore != udp.BlueScore || current.YellowScore != udp.YellowScore ||
            current.FirstScoreObservation is not { } first || first.Stage != udp.Stage ||
            udp.PacketTimestamp is not { } stamp || first.PacketTimestamp is not { } prior || stamp < prior)
        {
            promotedStopCounter = null;
            NeedsCenterSample = false;
            prepareArmed = false;
            return false;
        }
        if (current.Stop is null && first.Command == Referee.Types.Command.Halt)
        {
            if (BallPlacementFixtureCore.IsAdjacentScoredHaltToStop(first, previous, observation))
                promotedStopCounter = udp.CommandCounter;
            else if (udp.Command != Referee.Types.Command.Stop || promotedStopCounter != udp.CommandCounter ||
                udp.NextCommand != first.NextCommand || previous is not { } previousStop ||
                previousStop.RequestSequence >= observation.RequestSequence ||
                previousStop.Udp.PacketTimestamp is not { } previousStamp || stamp <= previousStamp)
                promotedStopCounter = null;
        }
        var scoredStop = first.Command == Referee.Types.Command.Halt
            ? promotedStopCounter == udp.CommandCounter
            : first.CommandCounter == udp.CommandCounter;
        if (current.Stop is null && scoredStop && udp.Stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf &&
            udp.Command == Referee.Types.Command.Stop &&
            udp.NextCommand == (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow) &&
            api is { Command: GameControllerCommandKind.Stop, Phase: GameControllerMatchPhase.Stop, NextCommand: "KICKOFF" } &&
            api.NextCommandForTeam == current.ExpectedTeam && api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore &&
            api.PlacementX is { } x && api.PlacementY is { } y && float.IsFinite(x) && float.IsFinite(y) &&
            Math.Abs(x) <= 0.001f && Math.Abs(y) <= 0.001f)
        {
            Events[^1] = current with { Stop = udp };
            NeedsCenterSample = true;
            return true;
        }
        if (udp.Command == (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow) &&
            api?.Phase == GameControllerMatchPhase.Kickoff && api.PhaseForTeam == current.ExpectedTeam && (current.Stop is null || udp.CommandCounter > current.Stop.CommandCounter))
        {
            if (!prepareArmed) Events[^1] = current = current with { Prepare = udp };
            prepareArmed = true;
        }
        if (udp.Command == Referee.Types.Command.NormalStart && prepareArmed && current.NormalStart is null && current.Prepare is { } prepare &&
            udp.CommandCounter > prepare.CommandCounter && udp.PacketTimestamp > prepare.PacketTimestamp &&
            api?.Phase == GameControllerMatchPhase.Kickoff && api.PhaseForTeam == current.ExpectedTeam)
            Events[^1] = current = current with { NormalStart = udp };
        if (udp.Command != (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow))
            prepareArmed = false;
        NeedsCenterSample = current.Stop is not null && current.Center is null && (udp.Command == Referee.Types.Command.Stop &&
            udp.NextCommand == (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow) ||
            udp.Command == (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow));
        return false;
    }

    internal void RecordBaseline(WindowsMatchVisionSample? sample)
    {
        if (Current is { } current) Events[^1] = current with { Baseline = sample };
    }
    internal void RecordCenterSample(WindowsMatchVisionSample? sample)
    {
        if (NeedsCenterSample && Current is { } latest && sample is not null)
            Events[^1] = latest with { LastBallSample = sample };
        // GC fixture tolerance is 0.15 m; SSL Vision positions are mm.
        if (NeedsCenterSample && Current is { Baseline: { } baselineSample } current &&
            sample is { Balls.Count: 1 } && double.IsFinite(sample.CaptureTime) &&
            sample.CaptureTime > baselineSample.CaptureTime &&
            sample.Balls[0] is { } ball && float.IsFinite(ball.Xmm) && float.IsFinite(ball.Ymm) &&
            Math.Sqrt((double)ball.Xmm * ball.Xmm + (double)ball.Ymm * ball.Ymm) <= 150)
        {
            Events[^1] = current with { Center = sample };
            NeedsCenterSample = false;
        }
    }
}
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
    WindowsMatchTimedRefereeSnapshot? LatestRefereeAfterSend = null);

internal sealed class WindowsMatchStartDiagnostics
{
    private readonly object gate = new();
    private readonly List<WindowsMatchControlActionEvidence> actions = [];
    private WindowsMatchTimedControlState? latestController;
    private WindowsMatchTimedRefereeSnapshot? latestReferee;
    private bool isFrozen;

    internal void RecordControllerState(GameControllerContinuationState? state)
    {
        lock (gate)
        {
            if (isFrozen) return;
            latestController = new(state, DateTimeOffset.UtcNow);
            if (actions.Count > 0)
                actions[^1] = actions[^1] with { LatestControllerStateAfterSend = latestController };
        }
    }

    internal void RecordReferee(RefereeCommandSnapshot snapshot)
    {
        lock (gate)
        {
            if (isFrozen) return;
            latestReferee = new(snapshot, DateTimeOffset.UtcNow);
            if (actions.Count > 0)
                actions[^1] = actions[^1] with { LatestRefereeAfterSend = latestReferee };
        }
    }

    internal WindowsMatchControlActionEvidence? BeginAction(GameControllerContinueAction action)
    {
        lock (gate)
        {
            if (isFrozen) return null;
            return new(action.ToString(), DateTimeOffset.UtcNow, null, "send_in_progress",
                "acknowledgement_not_provided_by_control_send", latestController, latestReferee, null, null, null);
        }
    }

    internal void Freeze()
    {
        lock (gate) isFrozen = true;
    }

    internal void CompleteAction(WindowsMatchControlActionEvidence evidence, string outcome, string? errorType = null)
    {
        lock (gate)
        {
            if (isFrozen) return;
            actions.Add(evidence with
            {
                SendCompletedAtUtc = outcome == "send_completed_locally" ? DateTimeOffset.UtcNow : null,
                LocalSendOutcome = outcome,
                ErrorType = errorType,
            });
        }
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

    public async Task<GameControllerContinuationState?> ReadSettledContinuationStateAsync(CancellationToken cancellationToken)
    {
        var state = await inner.ReadSettledContinuationStateAsync(cancellationToken);
        diagnostics.RecordControllerState(state);
        return state;
    }

    public async Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
    {
        var evidence = diagnostics.BeginAction(action);
        if (evidence is null)
        {
            await inner.SendContinueActionAsync(action, cancellationToken);
            return;
        }
        try
        {
            await inner.SendContinueActionAsync(action, cancellationToken);
            diagnostics.CompleteAction(evidence, "send_completed_locally");
        }
        catch (OperationCanceledException exception)
        {
            diagnostics.CompleteAction(evidence, "send_canceled_outcome_unknown", exception.GetType().Name);
            throw;
        }
        catch (Exception exception)
        {
            diagnostics.CompleteAction(evidence, "send_failed_outcome_unknown", exception.GetType().Name);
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

internal sealed class ComposeMatchUdp(Func<CancellationToken, string[], Task<string>> compose)
    : IRefereePacketReceiver
{
    private static readonly string[] TransferExecutable =
        ["exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll"];

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) =>
        await ObserveAsync("referee", cancellationToken);

    internal async Task<byte[]> ObserveAsync(string stream, CancellationToken token) =>
        Convert.FromBase64String(await compose(token, [.. TransferExecutable, "--observe", stream]));

    internal async Task<WindowsMatchTrackerDatagram> ObserveTrackerEvidenceAsync(CancellationToken token)
    {
        using var json = JsonDocument.Parse(await compose(token, [.. TransferExecutable, "--observe-tracker-evidence"]));
        var root = json.RootElement;
        var receiver = root.TryGetProperty("receiver", out var receiverValue) &&
            receiverValue.ValueKind == JsonValueKind.String ? receiverValue.GetString() : null;
        var sender = root.TryGetProperty("sender", out var senderValue) &&
            senderValue.ValueKind == JsonValueKind.String ? senderValue.GetString() : null;
        var expectedSender = root.TryGetProperty("expectedSender", out var expectedSenderValue) &&
            expectedSenderValue.ValueKind == JsonValueKind.String ? expectedSenderValue.GetString() : null;
        IPEndPoint? senderEndpoint = null;
        IPEndPoint? expectedSenderEndpoint = null;
        var senderMatchesRelay = IPEndPoint.TryParse(sender ?? string.Empty, out senderEndpoint) &&
            IPEndPoint.TryParse(expectedSender ?? string.Empty, out expectedSenderEndpoint) &&
            senderEndpoint!.Equals(expectedSenderEndpoint);
        if (receiver != UdpTransfer.Tracker.ToString() ||
            !senderMatchesRelay ||
            !root.TryGetProperty("datagramBase64", out var payloadValue) ||
            payloadValue.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("receivedAtUtc", out var receivedAtValue) ||
            !receivedAtValue.TryGetDateTimeOffset(out var receivedAtUtc))
            throw new InvalidDataException("The owned Tracker relay returned incomplete source or receive-time evidence.");
        return new(Convert.FromBase64String(payloadValue.GetString()!), receivedAtUtc, receiver,
            senderEndpoint!.ToString(), expectedSenderEndpoint!.ToString());
    }

    internal Task SendSimulatorControlAsync(byte[] datagram, CancellationToken token) =>
        compose(token, [.. TransferExecutable, "--send-simulator-control", Convert.ToBase64String(datagram)]);
}

internal sealed record WindowsMatchTrackerDatagram(
    byte[] Datagram,
    DateTimeOffset ReceivedAtUtc,
    string Receiver,
    string Sender,
    string ExpectedSender);

/// <summary>Matches the owned controller API against fresh, actual referee packets from its shared Linux namespace.</summary>
internal sealed class ComposeRefereeObservation(
    IRefereeCommandSource referee,
    GameControllerStateClient api,
    string yellowTeam) : IRefereeLifecycleObservationSource
{
    private static readonly TimeSpan PenaltyFinalObservationTimeout = TimeSpan.FromSeconds(1);
    private long sequence;
    private ulong? previousPacketTimestamp;

    public Task<RefereeLifecycleObservation> WaitForNextAsync(
        long previousRequestSequence, CancellationToken cancellationToken) =>
        WaitForNextOrdinaryAsync(previousRequestSequence, cancellationToken);

    public async Task<RefereeLifecycleObservation?> WaitForNextWithContinuationAsync(
        long previousRequestSequence, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(PenaltyFinalObservationTimeout);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            // One owned UDP sample brackets the single settled WebSocket read. The
            // post-read sample is authoritative for the request key if GC advanced while
            // emitting gcState/config/matchState.
            var before = await referee.WaitForChangeAsync(null, operation.Token);
            if (!IsCurrentOwnedRefereeSample(before, previousPacketTimestamp))
                return null;

            var continuation = await api.ReadSettledPenaltyContinuationStateAsync(operation.Token);
            if (continuation is null)
                return null;

            var latest = await referee.WaitForChangeAsync(null, operation.Token);
            if (!IsCurrentOwnedRefereeSample(latest, before.PacketTimestamp))
                return null;
            if (!SamePenaltyRequestSample(before, latest))
                return null;

            var latestTimestamp = latest.PacketTimestamp!.Value;
            previousPacketTimestamp = latestTimestamp;
            sequence = checked(Math.Max(sequence, previousRequestSequence) + 1);
            var state = ToMatchSnapshot(continuation);
            return new(sequence, latest, state.Command.ToString(), state.Phase.ToString(), state.Stage,
                state.StageTimeLeft, state, continuation);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async Task<RefereeLifecycleObservation> WaitForNextOrdinaryAsync(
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
                previousPacketTimestamp = timestamp;
                sequence = checked(Math.Max(sequence, previousRequestSequence) + 1);
                return new(sequence, udp, state.Command.ToString(), state.Phase.ToString(), state.Stage,
                    state.StageTimeLeft, state);
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    private bool IsCurrentOwnedRefereeSample(RefereeCommandSnapshot udp, ulong? minimumPacketTimestamp) =>
        udp.YellowTeamName == yellowTeam && udp.PacketTimestamp is { } timestamp &&
        (previousPacketTimestamp is not { } previous || timestamp > previous) &&
        (minimumPacketTimestamp is not { } minimum || timestamp >= minimum);

    private static bool SamePenaltyRequestSample(RefereeCommandSnapshot before, RefereeCommandSnapshot after) =>
        before.Command == after.Command && before.CommandCounter == after.CommandCounter &&
        before.YellowTeamName == after.YellowTeamName && before.Stage == after.Stage &&
        before.BlueScore == after.BlueScore && before.YellowScore == after.YellowScore &&
        before.NextCommand == after.NextCommand &&
        before.DesignatedPositionX == after.DesignatedPositionX &&
        before.DesignatedPositionY == after.DesignatedPositionY;

    private static GameControllerMatchSnapshot ToMatchSnapshot(GameControllerContinuationState state) =>
        new(Enum.TryParse<GameControllerCommandKind>(state.Command, true, out var command)
                ? command : GameControllerCommandKind.Unknown,
            Enum.TryParse<GameControllerMatchPhase>(state.Phase, true, out var phase)
                ? phase : GameControllerMatchPhase.Unknown,
            state.Stage, state.StageTimeLeft, state.NextCommand, state.NextCommandForTeam,
            state.BlueScore, state.YellowScore, state.PlacementX, state.PlacementY,
            state.CommandForTeam, state.PhaseForTeam, state.BlueTeamOnPositiveHalf);
}
