using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Aspire.Hosting;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;
using Fizzy.McapSharp;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

public sealed class WindowsDevelopmentMatchTests
{
    [Fact]
    public void CustomNormalHalfDurationKeepsOvertimeAndOriginalFixture()
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-match-");
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        var originalPath = Path.Combine(root, "ssl-game-controller-match.yaml");
        var original = File.ReadAllBytes(originalPath);
        try
        {
            WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane", 60);
            var actual = File.ReadAllText(Path.Combine(output.FullName, "ssl-game-controller.yaml"));
            Assert.Contains("half-duration: 60s", actual);
            Assert.Contains("half-duration: 30s", actual);
            Assert.DoesNotContain("half-duration: 45s", actual);
            Assert.Equal(original, File.ReadAllBytes(originalPath));
            Assert.Throws<ArgumentOutOfRangeException>(() => WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane", 149));
        }
        finally { output.Delete(recursive: true); }
    }

    private const string SimulatorReference = "ghcr.io/ibis-ssl/framework-simulatorcli:a52b6bd";
    private const string SimulatorDefaultImageId = "sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79";
    private const string SimulatorPlatformImageId = "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554";

    [Fact]
    public async Task ImagePreflightKeepsDefaultImageIdSeparateFromSelectedPlatformImageId()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-image-preflight-");
        try
        {
            var dockerfileDirectory = Path.Combine(temporary.FullName, "transfer");
            Directory.CreateDirectory(dockerfileDirectory);
            await File.WriteAllTextAsync(Path.Combine(dockerfileDirectory, "Dockerfile"),
                "FROM mcr.microsoft.com/dotnet/runtime@sha256:" + new string('a', 64) + "\n");
            var builder = DistributedApplication.CreateBuilder([]);
            var stack = new ComposeSimulationStack("image-preflight", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName,
                "ghcr.io/ibis-ssl/orion-cm4-sim:fixed", isOwner: true);
            stack.AddService(builder, "simulator", "simulator", SimulatorReference);
            stack.AddService(builder, "game-controller", "game-controller", "robocupssl/ssl-game-controller:3.20.3");
            stack.AddService(builder, "crane", "crane", "ghcr.io/ibis-ssl/crane:fixed");
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", image: null,
                buildContext: dockerfileDirectory);
            var runner = new ImageInspectionRunner(SimulatorReference, SimulatorDefaultImageId, SimulatorPlatformImageId);

            var preflight = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None);

            var simulator = Assert.Single(preflight.Images, image => image.Service == "simulator");
            Assert.Equal(SimulatorDefaultImageId, simulator.DefaultImageId);
            Assert.Equal(SimulatorPlatformImageId, simulator.PlatformImageId);
            Assert.Equal("linux/amd64", simulator.Platform);
            var simulatorCalls = runner.Calls.Where(call => call[^1] == SimulatorReference).ToArray();
            Assert.Equal(2, simulatorCalls.Length);
            Assert.Contains(simulatorCalls, call => !call.Contains("--platform", StringComparer.Ordinal));
            Assert.Contains(simulatorCalls, call => call.Contains("--platform", StringComparer.Ordinal));

            var observedRuntime = WindowsMatchRunningImageEvidence.Begin("simulator", simulator, requiresPreflightImage: true)
                .WithRuntimeImage(SimulatorDefaultImageId, SimulatorReference);
            Assert.Equal("captured", observedRuntime.VerificationStatus);
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(observedRuntime, "simulator");
            var differentImage = WindowsMatchRunningImageEvidence.Begin("simulator", simulator, requiresPreflightImage: true)
                .WithRuntimeImage($"sha256:{new string('9', 64)}", SimulatorReference);
            Assert.Equal("image_mismatch", differentImage.VerificationStatus);
            Assert.Throws<InvalidOperationException>(() =>
                WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(differentImage, "simulator"));
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProgressRequiresRunningAndALaterFreshRefereePacketWithALowerClock()
    {
        var progress = new RefereeMatchProgress();
        progress.Observe(Sample(100, 45, "Kickoff"));
        progress.Observe(Sample(101, 44));
        progress.Observe(Sample(101, 43)); // Same referee datagram.
        progress.Observe(Sample(102, 44)); // Same clock.
        progress.Observe(Sample(103, 43, stage: "NORMAL_SECOND_HALF"));
        Assert.Null(progress.Evidence);

        progress.Observe(Sample(104, 43));
        Assert.Equal(TimeSpan.FromSeconds(44), progress.Evidence!.First.StageTimeLeft);
        Assert.Equal(TimeSpan.FromSeconds(43), progress.Evidence.Later.StageTimeLeft);
        Assert.Equal(104ul, progress.Evidence.Later.PacketTimestamp);
    }

    [Fact]
    public void InitialClockProgressStartTimeoutIsClassifiedAsAStartFailureOnTheMatchLoopPath()
    {
        var progress = new RefereeMatchProgress();
        Assert.Null(progress.Evidence);

        var status = WindowsDevelopmentMatch.ClassifyFailureOutcome("start",
            new TimeoutException("Initial clock progress did not arrive."));
        var typedOutcome = WindowsDevelopmentMatch.ClassifyLoopMatchOutcome(status, kickoffObtained: true);

        Assert.Equal("start_timeout", status);
        Assert.Equal("match_start_failed", typedOutcome);
    }

    [Theory]
    [InlineData("start_timeout", "match_start_failed")]
    [InlineData("cancelled", "match_canceled")]
    public async Task TypedTerminalClassificationUsesPersistedResultAcrossLateShutdown(
        string resolvedResult, string expectedTypedOutcome)
    {
        var directory = Directory.CreateTempSubdirectory("duck-match-terminal-result-");
        var resultPath = Path.Combine(directory.FullName, "windows-match-result.json");
        var shutdownRequested = false;
        try
        {
            var returnedResult = await WindowsDevelopmentMatch.PersistResultAndStopAsync(
                resultPath,
                resolvedResult,
                () => JsonSerializer.Serialize(new { status = resolvedResult }),
                new { },
                new RecordingLogger<WindowsDevelopmentMatch>(),
                markFailed: () => { },
                stopApplication: () => shutdownRequested = true);

            Assert.Equal(resolvedResult, returnedResult);
            Assert.True(shutdownRequested);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            var persistedResult = document.RootElement.GetProperty("status").GetString();
            Assert.Equal(resolvedResult, persistedResult);

            Assert.Equal(expectedTypedOutcome,
                WindowsDevelopmentMatch.ClassifyLoopMatchOutcome(persistedResult!, kickoffObtained: true));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void LoopDiagnosticTimeUsesCurrentObservationOrFailureTimeInsteadOfComparisonBaseline()
    {
        var baselineAt = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        var observedAt = baselineAt.AddSeconds(5);
        var comparison = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 1, ReceivedAtUtc: baselineAt);
        var state = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE",
            TimeSpan.FromSeconds(45), [], "KICKOFF", "BLUE");

        var observedCapture = new RefereeLoopDecisionCapture("initial_clock_progress", 1, 0, comparison);
        observedCapture.Observed(new RefereeCommandSnapshot(Referee.Types.Command.Stop, 2,
            ReceivedAtUtc: observedAt));
        var observedRecords = new List<RefereeLoopDecisionRecord>();
        observedCapture.Emit(observedRecords.Add);
        Assert.Equal(observedAt, RuntimeMatchLoopDiagnosticSender.GetObservedAtUtc(Assert.Single(observedRecords)));

        var acquiredCapture = new RefereeLoopDecisionCapture("normal_start_readiness", 2, 1, comparison);
        acquiredCapture.ContinuationRead(state, observedAt);
        var acquiredRecords = new List<RefereeLoopDecisionRecord>();
        acquiredCapture.Emit(acquiredRecords.Add);
        Assert.Equal(observedAt, RuntimeMatchLoopDiagnosticSender.GetObservedAtUtc(Assert.Single(acquiredRecords)));

        var failedCapture = new RefereeLoopDecisionCapture("normal_start_readiness", 3, 1, comparison);
        var failureAt = observedAt.AddSeconds(1);
        failedCapture.ContinuationRead(new GameControllerContinuationStateReadResult(null, null,
            GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded, failureAt));
        var failedRecords = new List<RefereeLoopDecisionRecord>();
        failedCapture.Emit(failedRecords.Add);
        Assert.Equal(failureAt, RuntimeMatchLoopDiagnosticSender.GetObservedAtUtc(Assert.Single(failedRecords)));
    }

    [Theory]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffBlue)]
    [InlineData("YELLOW", "BLUE", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("BLUE", "YELLOW", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "UNKNOWN", "READY_AUTO", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "BLOCKED", false, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", true, Referee.Types.Command.PrepareKickoffYellow)]
    [InlineData("YELLOW", "YELLOW", "READY_AUTO", false, null)]
    public void FirstKickoffRejectsMissingOrMismatchedTeamAndBlockedActions(
        string nextTeam, string actionTeam, string actionState, bool hasIssues, Referee.Types.Command? udpNext)
    {
        var offer = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE", TimeSpan.FromSeconds(45),
            [new("NEXT_COMMAND", actionTeam, actionState, hasIssues)], "KICKOFF", nextTeam);
        Assert.False(WindowsDevelopmentMatch.HasFirstKickoffOffer(offer, udpNext));
    }

    [Fact]
    public void FirstKickoffEvaluationPreservesTheFirstUnmetCondition()
    {
        var evaluation = WindowsDevelopmentMatch.EvaluateFirstKickoffOffer(
            new("Halt", "Stop", "WRONG_STAGE", TimeSpan.Zero, []),
            Referee.Types.Command.PrepareKickoffBlue);
        Assert.False(evaluation.IsReady);
        Assert.Equal("controller_command_not_stop", evaluation.FirstRejectionReason);
    }

    [Fact]
    public async Task KickoffOfferLoopDistinguishesApiReadFailureFromRetryWaitCancellation()
    {
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 4,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var readRecords = new List<RefereeLoopDecisionRecord>();
        await Assert.ThrowsAsync<IOException>(() => WindowsDevelopmentMatch.WaitForFirstKickoffOfferAsync(
            new FirstOfferControlClient(null, new IOException("read failed")), initial,
            CancellationToken.None, readRecords.Add));
        var readFailure = Assert.Single(readRecords);
        Assert.Equal("read_continuation_state", readFailure.OperationName);
        Assert.Equal("failed", Assert.Single(readFailure.Operations!).Outcome);

        var waitRecords = new List<RefereeLoopDecisionRecord>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsDevelopmentMatch.WaitForFirstKickoffOfferAsync(
            new FirstOfferControlClient(null), initial, new CancellationToken(canceled: true), waitRecords.Add));
        var waitFailure = Assert.Single(waitRecords);
        Assert.Equal("wait_before_retry", waitFailure.OperationName);
        Assert.Equal("controller_state_unavailable", waitFailure.FirstRejectionReason);
        Assert.Equal(new[] { "read_continuation_state", "wait_before_retry" },
            waitFailure.Operations!.Select(operation => operation.Name));
        Assert.Equal("completed", waitFailure.Operations[0].Outcome);
        Assert.Equal("cancelled", waitFailure.Operations[1].Outcome);
    }

    [Fact]
    public async Task KickoffLoopKeepsAdapterAcquisitionTimeInsteadOfRecordingAfterClose()
    {
        var acquiredAt = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        var state = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE",
            TimeSpan.FromSeconds(45), [new("NEXT_COMMAND", "BLUE", "READY_AUTO", false)], "KICKOFF", "BLUE");
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 4,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var records = new List<RefereeLoopDecisionRecord>();

        await WindowsDevelopmentMatch.WaitForFirstKickoffOfferAsync(
            new FirstOfferControlClient(state, acquiredAtUtc: acquiredAt), initial, CancellationToken.None, records.Add);

        var record = Assert.Single(records);
        Assert.Equal(acquiredAt, record.ContinuationReadAtUtc);
        Assert.Equal("offer_ready", record.Decision);
    }

    [Theory]
    [InlineData("internal_deadline", GameControllerStateReadDiagnosticKind.InternalDeadlineExceeded)]
    [InlineData("malformed_json", GameControllerStateReadDiagnosticKind.MalformedJson)]
    public async Task FirstKickoffOfferLoopCarriesWebSocketFailureKindAndBoundaryTime(
        string failureMode, GameControllerStateReadDiagnosticKind expectedKind)
    {
        const string matchState =
            """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_FIRST_HALF_PRE","nextCommand":{"type":"KICKOFF","forTeam":"BLUE"}}}""";
        const string actions =
            """{"gcState":{"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"READY_AUTO","continuationIssues":[]}]}}""";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedSocket = failureMode == "internal_deadline"
            ? new GameControllerStateTransportTests.ScriptedSocket(TimeSpan.FromMilliseconds(100),
                new GameControllerStateTransportTests.Frame(Encoding.UTF8.GetBytes(matchState), Release: release.Task))
            : new GameControllerStateTransportTests.ScriptedSocket(TimeSpan.FromMilliseconds(100),
                new GameControllerStateTransportTests.Frame(Encoding.UTF8.GetBytes("{")));
        var readySocket = new GameControllerStateTransportTests.ScriptedSocket(TimeSpan.FromMilliseconds(100),
            new GameControllerStateTransportTests.Frame(Encoding.UTF8.GetBytes(matchState)),
            new GameControllerStateTransportTests.Frame(Encoding.UTF8.GetBytes(actions)));
        var control = new WebSocketFirstOfferControlClient(failedSocket, readySocket,
            new GameControllerStateReadOptions { Timeout = TimeSpan.FromMilliseconds(30) });
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 4,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var records = new List<RefereeLoopDecisionRecord>();

        try
        {
            await WindowsDevelopmentMatch.WaitForFirstKickoffOfferAsync(control, initial,
                CancellationToken.None, records.Add).WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(2, control.ReadCount);
            Assert.Equal(["controller_state_unavailable", null], records.Select(item => item.FirstRejectionReason));
            var failed = Assert.Single(records, item => item.Iteration == 1);
            Assert.Null(failed.ContinuationState);
            Assert.Null(failed.ContinuationReadAtUtc);
            Assert.Equal(expectedKind, failed.ContinuationReadDiagnosticKind);
            Assert.NotNull(failed.ContinuationReadFailureAtUtc);
            Assert.NotNull(failedSocket.CloseCompletedAtUtc);
            Assert.True(failed.ContinuationReadFailureAtUtc < failedSocket.CloseCompletedAtUtc);
            var ready = Assert.Single(records, item => item.Iteration == 2);
            Assert.Equal("offer_ready", ready.Decision);
            Assert.Null(ready.ContinuationReadFailureAtUtc);
            Assert.Null(ready.ContinuationReadDiagnosticKind);
            Assert.NotNull(ready.ContinuationReadAtUtc);
            Assert.NotNull(readySocket.CloseCompletedAtUtc);
            Assert.True(ready.ContinuationReadAtUtc < readySocket.CloseCompletedAtUtc);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task FirstKickoffOfferLoopPreservesExternalCancellationDiagnosticBeforeDelayedClose()
    {
        const string matchState =
            """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_FIRST_HALF_PRE","nextCommand":{"type":"KICKOFF","forTeam":"BLUE"}}}""";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledSocket = new GameControllerStateTransportTests.ScriptedSocket(TimeSpan.FromMilliseconds(100),
            new GameControllerStateTransportTests.Frame(Encoding.UTF8.GetBytes(matchState), Release: release.Task));
        var unusedSocket = new GameControllerStateTransportTests.ScriptedSocket(
            new GameControllerStateTransportTests.Frame(Encoding.UTF8.GetBytes(matchState)));
        var control = new WebSocketFirstOfferControlClient(canceledSocket, unusedSocket,
            new GameControllerStateReadOptions { Timeout = TimeSpan.FromSeconds(5) });
        using var cancellation = new CancellationTokenSource();
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 4,
            NextCommand: Referee.Types.Command.PrepareKickoffBlue);
        var records = new List<RefereeLoopDecisionRecord>();
        var wait = WindowsDevelopmentMatch.WaitForFirstKickoffOfferAsync(control, initial,
            cancellation.Token, records.Add);

        try
        {
            await canceledSocket.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);

            var failed = Assert.Single(records);
            Assert.Equal(GameControllerStateReadDiagnosticKind.ExternalCancellation,
                failed.ContinuationReadDiagnosticKind);
            Assert.NotNull(failed.ContinuationReadFailureAtUtc);
            Assert.Null(failed.ContinuationReadAtUtc);
            Assert.NotNull(canceledSocket.CloseCompletedAtUtc);
            Assert.True(failed.ContinuationReadFailureAtUtc < canceledSocket.CloseCompletedAtUtc);
            Assert.Equal("cancelled", Assert.Single(failed.Operations!).Outcome);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await wait.WaitAsync(TimeSpan.FromSeconds(2)));
        }
    }

    [Fact]
    public void MeasuredTimestampsStayOutOfExistingResultObjects()
    {
        var received = DateTimeOffset.UtcNow;
        var apiAt = received.AddMilliseconds(5);
        var serialized = JsonSerializer.Serialize(new
        {
            kickoff = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 1, ReceivedAtUtc: received),
            inPlayProgress = new RefereeRunningSample(1, 1, "NORMAL_FIRST_HALF", "NormalStart", "Running",
                TimeSpan.FromSeconds(1), "NormalStart", 1, received, apiAt),
            termination = new RefereeLifecycleObservation(1,
                new RefereeCommandSnapshot(Referee.Types.Command.Stop, 2, ReceivedAtUtc: received),
                "Stop", "Stop", null, null, ApiAcquiredAtUtc: apiAt),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("receivedAtUtc", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apiAcquiredAtUtc", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PendingActionComparisonTimeSurvivesSerializationSeparatelyFromPriorLoopUdpTime()
    {
        var priorLoopTime = DateTimeOffset.Parse("2026-12-01T00:00:01Z");
        var sendBeforeTime = DateTimeOffset.Parse("2026-12-01T00:00:02Z");
        var priorLoop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 21, ReceivedAtUtc: priorLoopTime);
        var sendBefore = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 21, ReceivedAtUtc: sendBeforeTime);
        var capture = new RefereeLoopDecisionCapture("continuation", 2, 5, priorLoop,
            "ForceStart", sendBefore, "NORMAL_SECOND_HALF");
        var record = Assert.Single(Capture(capture));

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(record,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var priorTime = json.RootElement.GetProperty("comparisonTimestamps").GetProperty("udpReceivedAtUtc").GetDateTimeOffset();
        var sendBeforeEvidence = json.RootElement.GetProperty("pendingActionBeforeTimestamps");
        var sendTime = sendBeforeEvidence.GetProperty("udpReceivedAtUtc").GetDateTimeOffset();

        Assert.Equal(priorLoopTime, priorTime);
        Assert.Equal(sendBeforeTime, sendTime);
        Assert.NotEqual(priorTime, sendTime);
    }

    [Fact]
    public void TransportUsesFreshDetectionAndTrackerDeltasRatherThanHostReadiness()
    {
        var initial = Health(3, 2);
        Assert.True(WindowsDevelopmentMatch.IsFreshTransport(initial, null));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(3, 4), initial));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 2), initial));
        Assert.False(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 4, ageSeconds: 6), initial));
        Assert.True(WindowsDevelopmentMatch.IsFreshTransport(Health(6, 4), initial));
    }

    [Theory]
    [InlineData("ball_info:\n  tracker_detected: true\nrobot_info_ours:\n- id: 0\n  available_tracker: true\n", true)]
    [InlineData("ball_info:\n  tracker_detected: true\nrobot_info_ours:\n- id: 0\n  available_tracker: false\n", false)]
    [InlineData("ball_info:\n  tracker_detected: false\nrobot_info_ours:\n- id: 0\n  available_tracker: true\n", false)]
    public void CraneProbeRequiresBothTrackerFlags(string output, bool expected) =>
        Assert.Equal(expected, WindowsDevelopmentMatch.HasCraneTracker(output));

    [Fact]
    public void RunningImageEvidencePreservesSuccessAndMismatchValuesInJsonAndLogs()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();

        var verified = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('a', 64))
            .WithRuntimeImage("sha256:preflight", "registry/simulator:unexpected-tag") with
            {
                VerificationStatus = "verified",
            };
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, verified, logger);
        WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(verified, "simulator");
        var mismatch = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('b', 64))
            .WithRuntimeImage("sha256:runtime", "registry/simulator:fixed");
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, mismatch, logger);
        Assert.Contains("differs from preflight", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(mismatch, "simulator")).Message, StringComparison.Ordinal);

        var serialized = JsonSerializer.Serialize(new { runningImages = evidence }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(serialized);
        var entries = document.RootElement.GetProperty("runningImages").EnumerateArray().ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("verified", entries[0].GetProperty("verificationStatus").GetString());
        Assert.Equal("registry/simulator:fixed", entries[0].GetProperty("preflightReference").GetString());
        Assert.Equal("sha256:preflight", entries[0].GetProperty("preflightImageId").GetString());
        Assert.Equal("sha256:platform-image", entries[0].GetProperty("platformImageId").GetString());
        Assert.Equal("registry/simulator:unexpected-tag", entries[0].GetProperty("runtimeConfigImage").GetString());
        Assert.Equal("linux/amd64", entries[0].GetProperty("selectedPlatform").GetString());
        Assert.Equal(new string('a', 64), entries[0].GetProperty("containerId").GetString());
        Assert.Equal("image_mismatch", entries[1].GetProperty("verificationStatus").GetString());
        Assert.Equal("sha256:runtime", entries[1].GetProperty("runtimeImage").GetString());
        Assert.Equal("registry/simulator:fixed", entries[1].GetProperty("runtimeConfigImage").GetString());
        Assert.Equal(new string('b', 64), entries[1].GetProperty("containerId").GetString());
        Assert.Contains(logger.Entries, entry => entry.Contains("sha256:runtime", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Contains("registry/simulator:fixed", StringComparison.Ordinal));
    }

    [Fact]
    public void PartialRunningImageFailureRetainsPreflightAndContainerEvidenceInJsonAndLogs()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var partial = WindowsMatchRunningImageEvidence.Begin("simulator", expected)
            .WithContainerId(new string('c', 64))
            .WithFailure("failed", "Docker inspect failed before returning container image data.");
        WindowsDevelopmentMatch.StoreImageEvidence(evidence, -1, partial, logger);
        Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(partial, "simulator"));

        var serialized = JsonSerializer.Serialize(new { runningImages = evidence }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(serialized);
        var saved = Assert.Single(document.RootElement.GetProperty("runningImages").EnumerateArray().ToArray());
        Assert.Equal("failed", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal("sha256:preflight", saved.GetProperty("preflightImageId").GetString());
        Assert.Equal("linux/amd64", saved.GetProperty("selectedPlatform").GetString());
        Assert.Equal(new string('c', 64), saved.GetProperty("containerId").GetString());
        Assert.False(saved.TryGetProperty("runtimeImage", out _));
        Assert.False(saved.TryGetProperty("runtimeConfigImage", out _));
        Assert.Contains(logger.Entries, entry => entry.Contains("Docker inspect failed", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Contains("sha256:preflight", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingRuntimeImageForLocalTransferIsARecordedFailure()
    {
        var evidence = WindowsMatchRunningImageEvidence.Begin("development-udp-transfer", null)
            .WithContainerId(new string('d', 64));
        var result = WindowsDevelopmentMatch.CaptureRuntimeImageAfterOwnershipCheck(evidence, true,
            () => (null, "duck-development-udp-transfer:local"));
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, result, logger);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var saved = Assert.Single(document.RootElement.EnumerateArray().ToArray());

        Assert.Equal("runtime_image_missing", result.VerificationStatus);
        Assert.Equal("Runtime Image is missing from container inspect.", result.Failure);
        Assert.Contains("image is missing", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(result, "development-udp-transfer")).Message,
            StringComparison.Ordinal);
        Assert.Null(result.RuntimeImage);
        Assert.Equal("duck-development-udp-transfer:local", result.RuntimeConfigImage);
        Assert.Equal("runtime_image_missing", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal(new string('d', 64), saved.GetProperty("containerId").GetString());
        Assert.Contains(logger.Entries, entry => entry.Contains("runtime_image_missing", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingPreflightImageIdForFixedServiceIsRejectedBeforeContainerVerification()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithFailure("preflight_image_id_missing", "The fixed image preflight ID is missing for simulator.");
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, evidence, logger);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var saved = Assert.Single(document.RootElement.EnumerateArray().ToArray());

        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true, expected));
        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true, null));
        Assert.True(WindowsDevelopmentMatch.HasRequiredPreflightImage(false, null));
        Assert.False(WindowsDevelopmentMatch.HasRequiredPreflightImage(true,
            new WindowsMatchImage("simulator", expected.Reference, "sha256:present", "linux/amd64",
                expected.RepoDigests, expected.PlatformDigest, "")));
        Assert.Contains("preflight image ID", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(evidence, "simulator")).Message,
            StringComparison.Ordinal);
        Assert.Equal("preflight_image_id_missing", evidence.VerificationStatus);
        Assert.Null(evidence.RuntimeImage);
        Assert.Equal("preflight_image_id_missing", saved.GetProperty("verificationStatus").GetString());
        Assert.Equal("registry/simulator:fixed", saved.GetProperty("preflightReference").GetString());
        Assert.False(saved.TryGetProperty("runtimeImage", out _));
        Assert.Contains(logger.Entries, entry => entry.Contains("registry/simulator:fixed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnosticLoggerFailureDoesNotPreventResultSaveOrApplicationStop()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-windows-match-result-");
        try
        {
            var resultPath = Path.Combine(temporary.FullName, "windows-match-result.json");
            var logger = new ThrowingLogger<WindowsDevelopmentMatch>();
            var markedFailed = false;
            var stopped = false;

            var outcome = await WindowsDevelopmentMatch.PersistResultAndStopAsync(
                resultPath,
                "passed",
                () => JsonSerializer.Serialize(new { status = "passed", runId = "run-128" }),
                new { actions = Array.Empty<object>() },
                logger,
                () => markedFailed = true,
                () => stopped = true);

            Assert.Equal("passed", outcome);
            Assert.True(File.Exists(resultPath));
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            Assert.Equal("passed", result.RootElement.GetProperty("status").GetString());
            Assert.Equal("run-128", result.RootElement.GetProperty("runId").GetString());
            Assert.False(markedFailed);
            Assert.True(stopped);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LoopDecisionWriterCanRejectRecordsWithoutAddingBodiesToLauncherLogs()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-windows-match-result-");
        try
        {
            var resultPath = Path.Combine(temporary.FullName, "windows-match-result.json");
            var invalid = float.NaN;
            var udp = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementBlue, 700,
                Stage: Referee.Types.Stage.NormalFirstHalf, DesignatedPositionX: invalid, DesignatedPositionY: invalid);
            var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement,
                GameControllerMatchPhase.BallPlacement, "NORMAL_FIRST_HALF", PlacementX: invalid, PlacementY: invalid);
            var observation = new RefereeLifecycleObservation(12, udp, "BallPlacement", "BallPlacement",
                "NORMAL_FIRST_HALF", null, api);
            var capture = new RefereeLoopDecisionCapture("continuation", 2, 11, udp);
            capture.Observed(observation);
            capture.Decision = "continue_no_action_selected";
            var record = Assert.Single(Capture(capture));
            var writerAttempts = 0;
            var diagnostics = new WindowsMatchStartDiagnostics(_ => { writerAttempts++; return false; });
            diagnostics.RecordLoopDecision(record);
            var logger = new RecordingLogger<WindowsDevelopmentMatch>();
            var outcome = await WindowsDevelopmentMatch.PersistResultAndStopAsync(resultPath, "passed",
                () => JsonSerializer.Serialize(new { status = "passed", stage = "match", exitCode = 0 }),
                new { actions = diagnostics.Snapshot() },
                logger, () => Assert.Fail("Successful result must not mark failure."), () => { });

            Assert.Equal("passed", outcome);
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            Assert.Equal("passed", result.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, result.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Equal(1, writerAttempts);
            Assert.False(result.RootElement.TryGetProperty("loopDecisions", out _));
            Assert.Contains(logger.Entries, entry => entry.StartsWith("WINDOWS_MATCH_START_DIAGNOSTICS ", StringComparison.Ordinal));
            Assert.All(logger.Entries, entry => Assert.DoesNotContain("loopDecisions", entry, StringComparison.Ordinal));
            Assert.All(logger.Entries, entry => Assert.DoesNotContain("NaN", entry, StringComparison.Ordinal));
        }
        finally { temporary.Delete(recursive: true); }
    }

    /// <summary>同じ継続不一致の各周回を MCAP に、境界診断を結果 JSON に保存し、コンソールには複写しないことを確認する。</summary>
    [Fact]
    public async Task RepeatedContinuationMismatchKeepsMcapAndResultWithoutCopyingTheBoundaryToLauncherLogs()
    {
        var directory = Directory.CreateTempSubdirectory("duck-continuation-diagnostics-");
        const string runId = "repeat-mismatch";
        const string mismatchReason = "udp_api_lifecycle_mismatch";
        const string mismatchDecision = "continue_lifecycle_alignment_mismatch";
        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var mcapName = MatchLoopRecordingVerifier.ExpectedMcapFileName(runId);
            var resultPath = Path.Combine(directory.FullName, "windows-match-result.json");
            using var mcap = new McapDiagnosticsLoggerProvider(directory.FullName,
                matchLoopRunId: runId, completedFileName: mcapName);
            using var client = new HttpClient(new MatchLoopMcapHandler(runId, mcap));
            await using var sender = new RuntimeMatchLoopDiagnosticSender(
                new Uri("http://127.0.0.1"), runId, "test-token", client);
            var startDiagnostics = new WindowsMatchStartDiagnostics(sender.TryEnqueue);
            var continuationDiagnostics = new List<RefereeContinuationDiagnostic>();
            var kickoff = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 1,
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 1);
            var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 2,
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 2,
                NextCommand: Referee.Types.Command.ForceStart);
            var mismatch = new RefereeLifecycleObservation(1, stop, "Stop", "Stop", "POST_GAME", null);
            var postGame = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 3,
                Stage: Referee.Types.Stage.PostGame, PacketTimestamp: 4);
            var observations = new LocalLifecycleObservationSource(
                mismatch,
                mismatch with { RequestSequence = 2, Udp = stop with { PacketTimestamp = 3 } },
                new(3, postGame, "Stop", "PostGame", "POST_GAME", null));
            var driver = new RefereeDriverFixture(new SingleRefereeCommandSource(kickoff),
                new NoopGameControllerClient(), observations);
            var termination = await driver.ContinueMatchUntilPostGameAsync(kickoff, TimeSpan.FromSeconds(5),
                CancellationToken.None,
                onDiagnostic: diagnostic => continuationDiagnostics.Add(diagnostic with { RunId = runId }),
                onLoopDecision: startDiagnostics.RecordLoopDecision);
            Assert.Equal(RefereeMatchTerminationKind.PostGame, termination.Kind);
            await sender.CompleteAsync(TimeSpan.FromSeconds(15), "match_completed");

            var logger = new RecordingLogger<WindowsDevelopmentMatch>();
            var outcome = await WindowsDevelopmentMatch.PersistResultAndStopAsync(resultPath, "passed",
                () => JsonSerializer.Serialize(new { runId, status = "passed", continuationDiagnostics }, options),
                new { actions = startDiagnostics.Snapshot() },
                logger, () => Assert.Fail("Successful result must not mark failure."), () => { });
            Assert.Equal("passed", outcome);
            mcap.Complete(hostSucceeded: true);

            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            var boundary = Assert.Single(result.RootElement.GetProperty("continuationDiagnostics").EnumerateArray());
            Assert.Equal(mismatchReason, boundary.GetProperty("reason").GetString());
            Assert.Equal(runId, boundary.GetProperty("runId").GetString());
            Assert.Equal(1L, boundary.GetProperty("requestSequence").GetInt64());

            var reader = new McapReaderFactory(Path.Combine(directory.FullName, mcapName));
            var records = reader.ReadMessages(new McapMessageFilter { Topic = "/duck/match/loop_diagnostic" })
                .Select(message => JsonSerializer.Deserialize<JsonElement>(message.Data)).ToArray();
            var loops = records.Where(record => record.GetProperty("kind").GetString() == "loop")
                .OrderBy(record => record.GetProperty("iteration").GetInt64()).ToArray();
            Assert.Equal(new[] { 1L, 2L, 3L }, loops.Select(record => record.GetProperty("iteration").GetInt64()));
            Assert.Equal(new[] { mismatchDecision, mismatchDecision, "post_game_termination" },
                loops.Select(record => record.GetProperty("record").GetProperty("decision").GetString()));
            var terminal = Assert.Single(records, record => record.GetProperty("kind").GetString() == "match_outcome");
            Assert.Equal("match_completed", terminal.GetProperty("matchOutcome").GetString());
            Assert.DoesNotContain(logger.Entries, entry => entry.Contains(mismatchReason, StringComparison.Ordinal));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task NaNPlacementObservationStillReachesPostGameAndSavesPassedResult()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-windows-match-result-");
        try
        {
            var resultPath = Path.Combine(temporary.FullName, "windows-match-result.json");
            var invalid = float.NaN;
            var placement = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementBlue, 31,
                Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 310,
                DesignatedPositionX: invalid, DesignatedPositionY: invalid);
            var postGame = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 32,
                Stage: Referee.Types.Stage.PostGame, PacketTimestamp: 320);
            var observations = new LocalLifecycleObservationSource(
                new(1, placement, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(4),
                    new(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
                        "NORMAL_FIRST_HALF", PlacementX: invalid, PlacementY: invalid)),
                new(2, postGame, "Stop", "Stop", "POST_GAME", null));
            var driver = new RefereeDriverFixture(new SingleRefereeCommandSource(placement),
                new NoopGameControllerClient(), observations);
            var writerAttempts = 0;
            var diagnostics = new WindowsMatchStartDiagnostics(_ => { writerAttempts++; return false; });
            var termination = await driver.ContinueMatchUntilPostGameAsync(
                new(Referee.Types.Command.NormalStart, 30, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 300),
                TimeSpan.FromSeconds(2), CancellationToken.None, onLoopDecision: diagnostics.RecordLoopDecision);

            Assert.Equal(RefereeMatchTerminationKind.PostGame, termination.Kind);
            Assert.Equal(Referee.Types.Stage.PostGame, termination.LastSnapshot.Stage);
            var logger = new RecordingLogger<WindowsDevelopmentMatch>();
            var outcome = await WindowsDevelopmentMatch.PersistResultAndStopAsync(resultPath,
                termination.Kind == RefereeMatchTerminationKind.PostGame ? "passed" : "failed",
                () => JsonSerializer.Serialize(new { status = "passed", exitCode = 0 }),
                new { actions = diagnostics.Snapshot() },
                logger, () => { }, () => { });

            Assert.Equal("passed", outcome);
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            Assert.Equal("passed", result.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, result.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Equal(2, writerAttempts);
            Assert.False(result.RootElement.TryGetProperty("loopDecisions", out _));
            Assert.All(logger.Entries, entry => Assert.DoesNotContain("loopDecisions", entry, StringComparison.Ordinal));
            Assert.All(logger.Entries, entry => Assert.DoesNotContain("NaN", entry, StringComparison.Ordinal));
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task LifecycleObservationSeparatesUdpReceiveAndDelayedApiAcquisitionTimes()
    {
        var receivedAt = DateTimeOffset.UtcNow.AddSeconds(-2);
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 700,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: 5, ReceivedAtUtc: receivedAt);
        var source = new SingleRefereeCommandSource(udp);
        var apiRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var apiCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.NormalStart,
            GameControllerMatchPhase.Running, "NORMAL_FIRST_HALF", BlueScore: 0, YellowScore: 0);
        var apiAcquiredAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var lifecycle = new ComposeRefereeObservation(source, async token =>
        {
            apiCallStarted.TrySetResult();
            await apiRelease.Task.WaitAsync(token);
            return new GameControllerMatchStateReadResult(api, apiAcquiredAt);
        }, "ibis");

        var pending = lifecycle.WaitForNextAsync(40, CancellationToken.None);
        await apiCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        apiRelease.SetResult();
        var observation = await pending;

        Assert.Equal(receivedAt, observation.Udp.ReceivedAtUtc);
        Assert.Equal(apiAcquiredAt, observation.ApiAcquiredAtUtc);
        Assert.Equal(41, observation.RequestSequence);
        Assert.Equal(700u, observation.Udp.CommandCounter);
        Assert.NotEqual((long)observation.Udp.CommandCounter, observation.RequestSequence);
    }

    [Fact]
    public async Task RepeatedSecondHalfPreparationObservationRecordsOneSendAndPerLoopResult()
    {
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 90,
            Stage: Referee.Types.Stage.NormalSecondHalfPre, BlueTeamOnPositiveHalf: true);
        var observation = new RefereeLifecycleObservation(6, udp, "PrepareKickoff", "PrepareKickoff",
            "NORMAL_SECOND_HALF_PRE", null);
        var records = new List<RefereeLoopDecisionRecord>();
        var sends = 0;
        Task Send(bool positive, CancellationToken _) { Assert.True(positive); sends++; return Task.CompletedTask; }

        var first = new RefereeLoopDecisionCapture("continuation", 1, 5, udp);
        var prepared = await WindowsDevelopmentMatch.PrepareSecondHalfFixtureAsync(observation, first,
            false, Send, CancellationToken.None);
        first.Emit(records.Add);
        var second = new RefereeLoopDecisionCapture("continuation", 2, 6, udp);
        prepared = await WindowsDevelopmentMatch.PrepareSecondHalfFixtureAsync(observation, second,
            prepared, Send, CancellationToken.None);
        second.Emit(records.Add);

        Assert.True(prepared);
        Assert.Equal(1, sends);
        Assert.Equal(["send_completed_locally", "already_completed"], records.Select(r => r.FixturePreparationSendOutcome));
        Assert.Equal([true, true], records.Select(r => r.FixturePreparationPerformed));
        Assert.Contains(records[0].ActionEvidence!, evidence => evidence.EventName == "fixture_preparation" && evidence.Outcome == "send_in_progress");
        Assert.Contains(records[0].ActionEvidence!, evidence => evidence.EventName == "fixture_preparation" && evidence.Outcome == "send_completed_locally");
        Assert.Contains(records[1].ActionEvidence!, evidence => evidence.EventName == "fixture_preparation" && evidence.Outcome == "already_completed");
    }

    [Fact]
    public void InitialKickoffCounterMismatchKeepsItsSpecificDecisionReason()
    {
        var kickoff = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 41,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 410);
        var later = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 42,
            Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 420);
        var observation = new RefereeLifecycleObservation(3, later, "NormalStart", "Running",
            "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(10));
        var capture = new RefereeLoopDecisionCapture("initial_clock_progress", 1, 2, kickoff);
        var records = new List<RefereeLoopDecisionRecord>();

        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            try { WindowsDevelopmentMatch.EnsureKickoffCounterUnchanged(kickoff, observation, capture); }
            catch (Exception exception)
            {
                capture.Failure(exception);
                throw;
            }
        });
        capture.Emit(records.Add);

        Assert.Contains("initial kickoff ended", error.Message, StringComparison.Ordinal);
        Assert.Equal("kickoff_command_counter_changed", Assert.Single(records).Decision);
    }

    [Fact]
    public void OwnershipMismatchTakesPrecedenceAndDoesNotReadOrStoreForeignImageFields()
    {
        var expected = new WindowsMatchImage("simulator", "registry/simulator:fixed", "sha256:preflight",
            "linux/amd64", ["registry/simulator@sha256:repo"], "sha256:platform", "sha256:platform-image");
        var evidence = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true)
            .WithContainerId(new string('e', 64));
        var readRuntimeFields = false;
        var result = WindowsDevelopmentMatch.CaptureRuntimeImageAfterOwnershipCheck(evidence, false, () =>
        {
            readRuntimeFields = true;
            return ("sha256:foreign-image", "foreign/simulator:tag");
        });
        var items = new List<WindowsMatchRunningImageEvidence>();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        WindowsDevelopmentMatch.StoreImageEvidence(items, -1, result, logger);

        Assert.False(readRuntimeFields);
        Assert.Equal("ownership_mismatch", result.VerificationStatus);
        Assert.Equal("Container ownership does not match the current run.", result.Failure);
        Assert.Contains("ownership", Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatch.EnsureImageVerificationSucceeded(result, "simulator")).Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.RuntimeImage);
        Assert.Null(result.RuntimeConfigImage);
        Assert.Equal("registry/simulator:fixed", result.PreflightReference);
        Assert.Equal("sha256:preflight", result.PreflightImageId);
        Assert.Equal("linux/amd64", result.SelectedPlatform);
        Assert.Equal(new string('e', 64), result.ContainerId);
        var serialized = JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("foreign-image", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign/simulator", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign-image", Assert.Single(logger.Entries), StringComparison.Ordinal);
        Assert.DoesNotContain("foreign/simulator", Assert.Single(logger.Entries), StringComparison.Ordinal);
    }

    [Fact]
    public void MatchOptionUsesTheExistingOwnedWindowsSession()
    {
        var match = Launcher.Options.Parse(["--play-match"]);
        Assert.True(match.HostRuntime);
        Assert.True(match.PlayMatch);
        Assert.False(Launcher.Options.Parse([]).PlayMatch);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--helper-free-compose"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--persistent"]));
    }

    [Fact]
    public async Task RefereeObserverParsesTheOwnedNamespaceUdpPacket()
    {
        var referee = new Referee
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 9,
            PacketTimestamp = 123,
            StageTimeLeft = 456789,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            Yellow = new() { Name = "crane" },
        };
        var receiver = new ComposeMatchUdp((_, arguments) =>
        {
            Assert.Equal(new[]
            {
                "exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                "--observe", "referee",
            }, arguments);
            return Task.FromResult($"{DateTimeOffset.UtcNow.UtcDateTime.Ticks}:{Convert.ToBase64String(referee.ToByteArray())}");
        });
        using var source = new UdpRefereeCommandSource(receiver);
        var sample = await source.WaitForChangeAsync(8, CancellationToken.None);
        Assert.Equal(9u, sample.CommandCounter);
        Assert.Equal(123ul, sample.PacketTimestamp);
        Assert.Equal(456789, sample.StageTimeLeftMicroseconds);
        Assert.Equal("crane", sample.YellowTeamName);
        Assert.InRange(sample.ReceivedAtUtc!.Value, DateTimeOffset.UtcNow.AddSeconds(-10), DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task RefereeObserverDistinguishesMissingStageTimeFromExplicitZero()
    {
        static async Task<long?> ObserveStageTimeAsync(Referee packet)
        {
            var source = new UdpRefereeCommandSource(new ComposeMatchUdp((_, _) =>
                Task.FromResult($"{DateTimeOffset.UtcNow.UtcDateTime.Ticks}:{Convert.ToBase64String(packet.ToByteArray())}")));
            return (await source.WaitForChangeAsync(null, CancellationToken.None)).StageTimeLeftMicroseconds;
        }

        var omitted = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 1 };
        var explicitZero = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 1, StageTimeLeft = 0 };

        Assert.False(omitted.HasStageTimeLeft);
        Assert.True(explicitZero.HasStageTimeLeft);
        Assert.Null(await ObserveStageTimeAsync(omitted));
        Assert.Equal(0L, await ObserveStageTimeAsync(explicitZero));
    }

    [Theory]
    [InlineData(null, "timestamp_missing")]
    [InlineData("not-a-tick-count", "timestamp_invalid")]
    public async Task RefereeObserverKeepsValidPacketWhenReceiveTimestampIsUnknown(
        string? timestampText, string expectedDiagnostic)
    {
        var packet = new Referee
        {
            Command = Referee.Types.Command.Stop,
            CommandCounter = 12,
            PacketTimestamp = 345,
            Stage = Referee.Types.Stage.NormalFirstHalf,
        };
        var encoded = Convert.ToBase64String(packet.ToByteArray());
        var response = timestampText is null ? encoded : $"{timestampText}:{encoded}";
        var udp = new ComposeMatchUdp((_, _) => Task.FromResult(response));
        using var source = new UdpRefereeCommandSource(udp);

        var observed = await source.WaitForChangeAsync(null, CancellationToken.None);

        Assert.Equal(12u, observed.CommandCounter);
        Assert.Equal(Referee.Types.Stage.NormalFirstHalf, observed.Stage);
        Assert.Null(observed.ReceivedAtUtc);
        Assert.Equal(expectedDiagnostic, observed.ReceivedAtUtcDiagnostic);
    }

    [Fact]
    public async Task StartDiagnosticsSeparatesLocalContinueSendFromControllerAndRefereeEvidence()
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var controllerState = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE",
            TimeSpan.FromMinutes(5), [new("NORMAL_START", "YELLOW", "READY_AUTO", false)],
            "KICKOFF", "YELLOW");
        var control = new RecordingGameControllerControlClient(new DiagnosticControlClient(controllerState), diagnostics);
        var refereeSnapshot = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 12, "crane",
            Referee.Types.Stage.NormalFirstHalfPre, 3456, 0, 0, Referee.Types.Command.NormalStart,
            StageTimeLeftMicroseconds: 300_000_000);
        var activeSnapshot = refereeSnapshot with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 13,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp = 4567,
            StageTimeLeftMicroseconds = 299_000_000,
        };
        var referee = new Duck.Testing.AppHost.RecordingRefereeCommandSource(
            new DiagnosticRefereeSource(refereeSnapshot, activeSnapshot), diagnostics);

        Assert.Equal(refereeSnapshot, await referee.WaitForChangeAsync(null, CancellationToken.None));
        Assert.Equal(controllerState, await control.ReadContinuationStateAsync(CancellationToken.None));
        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        Assert.Equal(activeSnapshot, await referee.WaitForChangeAsync(12, CancellationToken.None));
        await control.ReadContinuationStateAsync(CancellationToken.None);

        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Equal("NormalStart", action.Action);
        Assert.Equal("send_completed_locally", action.LocalSendOutcome);
        Assert.Equal("acknowledgement_not_provided_by_control_send", action.Acknowledgement);
        Assert.Equal("READY_AUTO", action.LatestControllerStateBeforeSend!.State!.ContinueActions[0].State);
        Assert.Equal(12u, action.LatestRefereeBeforeSend!.Snapshot.CommandCounter);
        Assert.Equal(300_000_000, action.LatestRefereeBeforeSend.Snapshot.StageTimeLeftMicroseconds);
        Assert.Equal(13u, action.LatestRefereeAfterSend!.Snapshot.CommandCounter);
        Assert.Equal(4567ul, action.LatestRefereeAfterSend.Snapshot.PacketTimestamp);
        Assert.Equal(299_000_000, action.LatestRefereeAfterSend.Snapshot.StageTimeLeftMicroseconds);
        Assert.Equal("NORMAL_FIRST_HALF_PRE", action.LatestControllerStateAfterSend!.State!.Stage);
        Assert.NotNull(action.SendCompletedAtUtc);
        Assert.True(action.SendCompletedAtUtc >= action.SendStartedAtUtc);
        diagnostics.Freeze();
        await control.SendContinueActionAsync(GameControllerContinueAction.NextCommand, CancellationToken.None);
        Assert.Single(diagnostics.Snapshot());
    }

    [Fact]
    public async Task StartDiagnosticsMarksCanceledContinueSendOutcomeUnknown()
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var control = new RecordingGameControllerControlClient(new DiagnosticControlClient(null, cancelSend: true), diagnostics);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            control.SendContinueActionAsync(GameControllerContinueAction.NextCommand, CancellationToken.None));

        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Equal("send_canceled_outcome_unknown", action.LocalSendOutcome);
        Assert.Null(action.SendCompletedAtUtc);
        Assert.Equal("OperationCanceledException", action.ErrorType);
        Assert.Equal("acknowledgement_not_provided_by_control_send", action.Acknowledgement);
    }

    [Fact]
    public void SetupAndPostSetupVisionEvidenceUsesFreshRuntimeDecodeWithoutClaimingRemoteReceipt()
    {
        var datagram = SimulatorKickoffFixture.CreateOwnHalfSetupCommand(false);
        var setup = WindowsDevelopmentMatch.CreateSimulatorSetupEvidence("run-128", new(
            Referee.Types.Command.Stop, 10, "crane", Referee.Types.Stage.NormalFirstHalfPre,
            456, 0, 0, Referee.Types.Command.PrepareKickoffYellow, StageTimeLeftMicroseconds: 300_000_000),
            datagram, DateTimeOffset.Parse("2026-11-26T00:00:00Z"), DateTimeOffset.Parse("2026-11-26T00:00:01Z"),
            "send_completed_locally", null);
        Assert.Equal(datagram.Length, setup.DatagramLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(datagram)).ToLowerInvariant(), setup.DatagramSha256);
        Assert.Equal("acknowledgement_not_provided_by_udp_send", setup.Acknowledgement);
        Assert.DoesNotContain(Convert.ToBase64String(datagram), JsonSerializer.Serialize(setup), StringComparison.Ordinal);

        var previous = Health(3, 2);
        var receivedAt = DateTimeOffset.Parse("2026-11-26T00:00:02Z");
        var setupCompletedAt = DateTimeOffset.Parse("2026-11-26T00:00:01Z");
        var current = Health(4, 3) with
        {
            Diagnostics = Health(4, 3).Diagnostics with { LastReceivedAt = receivedAt },
        };
        Assert.True(WindowsDevelopmentMatch.IsFreshVisionDecode(current, previous));
        var vision = WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.Parse("2026-11-26T00:00:01Z"), current, previous, setupCompletedAt);
        Assert.Equal("vision_decode_observed", vision.Outcome);
        Assert.Equal("received_after_setup_send_completed", vision.SetupTimingStatus);
        Assert.Equal(setupCompletedAt, vision.SimulatorSetupSendCompletedAtUtc);
        Assert.Equal(3, vision.BaselineDecodedCount);
        Assert.Equal(4, vision.ObservedDecodedCount);
        Assert.Equal(receivedAt, vision.LastReceivedAtUtc);
        Assert.Equal("127.0.0.1:12345", vision.RemoteEndpoint);
        Assert.False(WindowsDevelopmentMatch.IsFreshVisionDecode(previous, previous));
        var earlierReceive = current with
        {
            Diagnostics = current.Diagnostics with { LastReceivedAt = setupCompletedAt.AddTicks(-1) },
        };
        Assert.Equal("received_before_or_at_setup_send_completed", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, earlierReceive, previous, setupCompletedAt).SetupTimingStatus);
        Assert.Equal("unconfirmed_timing", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, current, previous, null).SetupTimingStatus);
        var noReceiveTime = current with { Diagnostics = current.Diagnostics with { LastReceivedAt = null } };
        Assert.Equal("unconfirmed_timing", WindowsDevelopmentMatch.CreatePostSetupVisionEvidence(
            DateTimeOffset.UtcNow, noReceiveTime, previous, setupCompletedAt).SetupTimingStatus);
        var timeout = WindowsDevelopmentMatch.CreatePostSetupVisionFailure(DateTimeOffset.UtcNow, previous,
            setupCompletedAt, "observation_timeout_or_canceled", "OperationCanceledException");
        Assert.Equal("observation_timeout_or_canceled", timeout.Outcome);
        Assert.Equal(3, timeout.BaselineDecodedCount);
        Assert.Null(timeout.ObservedDecodedCount);
        Assert.Equal("OperationCanceledException", timeout.ErrorType);
    }

    [Fact]
    public async Task SimulatorControlUsesTheOwnedTransferExecutableAndPreservesTheDatagram()
    {
        var packet = SimulatorKickoffFixture.CreateOwnHalfSetupCommand(false);
        var udp = new ComposeMatchUdp((_, arguments) =>
        {
            Assert.Equal(new[]
            {
                "exec", "-T", "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                "--send-simulator-control", Convert.ToBase64String(packet),
            }, arguments);
            return Task.FromResult(string.Empty);
        });
        await udp.SendSimulatorControlAsync(packet, CancellationToken.None);
    }

    [Fact]
    public void WindowsFixtureReusesShortMatchButSetsTheCurrentTeamAndKickoffTimeout()
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-match-");
        var fixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        try
        {
            var mounts = WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, fixtureRoot, "crane");
            Assert.Equal(3, mounts.Count);
            Assert.All(mounts, mount => Assert.StartsWith(output.FullName, mount.Source, StringComparison.Ordinal));
            var configuration = File.ReadAllText(Path.Combine(output.FullName, "ssl-game-controller.yaml"));
            Assert.Contains("half-duration: 45s", configuration, StringComparison.Ordinal);
            Assert.Contains("prepare-timeout: 3s", configuration, StringComparison.Ordinal);
            using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(output.FullName, "state-store.json.stream")));
            Assert.Equal("crane", state.RootElement.GetProperty("state").GetProperty("teamState").GetProperty("YELLOW")
                .GetProperty("name").GetString());
            Assert.Equal("NORMAL_FIRST_HALF_PRE", state.RootElement.GetProperty("state").GetProperty("stage").GetString());
        }
        finally
        {
            output.Delete(recursive: true);
        }
    }

    private static RefereeLifecycleObservation Sample(ulong packet, int seconds, string phase = "Running",
        string stage = "NORMAL_FIRST_HALF") =>
        new((long)packet,
            new(Referee.Types.Command.NormalStart, 5, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: packet),
            "NormalStart", phase, stage, TimeSpan.FromSeconds(seconds));

    private static IReadOnlyList<RefereeLoopDecisionRecord> Capture(RefereeLoopDecisionCapture capture)
    {
        var records = new List<RefereeLoopDecisionRecord>();
        capture.Emit(records.Add);
        return records;
    }

    private sealed class SingleRefereeCommandSource(RefereeCommandSnapshot snapshot) : IRefereeCommandSource
    {
        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(uint? previousCommandCounter,
            CancellationToken cancellationToken) => ValueTask.FromResult(snapshot);
    }

    private sealed class LocalLifecycleObservationSource(params RefereeLifecycleObservation[] observations)
        : IRefereeLifecycleObservationSource
    {
        private readonly Queue<RefereeLifecycleObservation> remaining = new(observations);
        public Task<RefereeLifecycleObservation> WaitForNextAsync(long previousRequestSequence,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(remaining.Dequeue());
        }
    }

    private sealed class MatchLoopMcapHandler(string runId, McapDiagnosticsLoggerProvider writer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get &&
                request.RequestUri?.AbsolutePath.EndsWith("/session", StringComparison.Ordinal) == true)
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { runId, writerGeneration = writer.WriterGeneration })),
                };

            Assert.Equal(HttpMethod.Post, request.Method);
            using var body = await request.Content!.ReadAsStreamAsync(cancellationToken);
            var result = await RuntimeVisionDiagnosticsHttpService.ReadAndWriteMatchLoopEventAsync(body,
                RuntimeVisionDiagnosticsHttpService.MaximumMatchLoopPayloadBytes, cancellationToken, runId, writer);
            return new(RuntimeVisionDiagnosticsHttpService.MatchLoopHttpStatusCode(result));
        }
    }

    private sealed class NoopGameControllerClient : IGameControllerControlClient
    {
        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            Task.FromResult<GameControllerContinuationState?>(null);
        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FirstOfferControlClient(GameControllerContinuationState? state, Exception? readException = null,
        DateTimeOffset? acquiredAtUtc = null) : IGameControllerControlClient, ITimedGameControllerControlClient
    {
        public Task<bool?> ReadAutoContinueAsync(CancellationToken cancellationToken) => Task.FromResult<bool?>(false);
        public Task<bool> SetAutoContinueAsync(bool enabled, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            readException is null ? Task.FromResult(state) : Task.FromException<GameControllerContinuationState?>(readException);
        public Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(CancellationToken cancellationToken) =>
            readException is null
                ? Task.FromResult(new GameControllerContinuationStateReadResult(state, acquiredAtUtc ?? DateTimeOffset.UtcNow))
                : Task.FromException<GameControllerContinuationStateReadResult>(readException);
        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class WebSocketFirstOfferControlClient(
        GameControllerStateTransportTests.ScriptedSocket first,
        GameControllerStateTransportTests.ScriptedSocket second,
        GameControllerStateReadOptions options) : IGameControllerControlClient, ITimedGameControllerControlClient
    {
        private static readonly Uri Endpoint = new("ws://game-controller:8082/api/control");
        private readonly Queue<GameControllerStateTransportTests.ScriptedSocket> sockets = new([first, second]);
        public int ReadCount { get; private set; }

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            ReadStateAsync(cancellationToken);

        private async Task<GameControllerContinuationState?> ReadStateAsync(CancellationToken cancellationToken) =>
            (await ReadContinuationStateWithTimingAsync(cancellationToken)).State;

        public async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sockets.TryDequeue(out var socket))
                throw new InvalidOperationException("No kickoff-offer fake WebSocket remains.");
            ReadCount++;
            var client = new GameControllerStateClient(Endpoint, (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult<WebSocket>(socket);
            }, options);
            return await client.ReadContinuationStateWithTimingAsync(cancellationToken);
        }

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static RuntimeVisionHealthResponse Health(long decoded, long sent, int ageSeconds = 1) =>
        new(decoded, false,
            new(null, "vision", 1, "", null, null, "127.0.0.1:12345", decoded, 0,
                DateTimeOffset.UtcNow, TimeSpan.FromSeconds(ageSeconds), DiagnosticDecodeStatus.Succeeded, false, "Unattributed"),
            []) { TrackerOutput = new("sim", sent, 0, (uint)sent, 1, 1, DateTimeOffset.UtcNow) };

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        internal List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add(formatter(state, exception));
    }

    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => throw new InvalidOperationException("synthetic logger failure");
    }

    private sealed class DiagnosticControlClient(GameControllerContinuationState? state, bool cancelSend = false)
        : IGameControllerControlClient
    {
        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(state);

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
            cancelSend ? Task.FromException(new OperationCanceledException()) : Task.CompletedTask;
    }

    private sealed class DiagnosticRefereeSource(params RefereeCommandSnapshot[] snapshots) : IRefereeCommandSource
    {
        private int index;

        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(uint? previousCommandCounter,
            CancellationToken cancellationToken) => ValueTask.FromResult(snapshots[Math.Min(index++, snapshots.Length - 1)]);
    }

    private sealed class ImageInspectionRunner(
        string simulatorReference, string simulatorDefaultId, string simulatorPlatformId) : IComposeCommandRunner
    {
        internal List<string[]> Calls { get; } = [];

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            var call = arguments.ToArray();
            Calls.Add(call);
            if (call.Contains("info", StringComparer.Ordinal))
                return Task.FromResult(new ComposeCommandResult(0, "engine-id|linux|x86_64|29.9.1|Docker Desktop", ""));

            var reference = call[^1];
            var platformInspection = call.Contains("--platform", StringComparer.Ordinal);
            var imageId = reference == simulatorReference
                ? platformInspection ? simulatorPlatformId : simulatorDefaultId
                : $"sha256:{new string('d', 64)}";
            var repository = reference.Split('@', 2)[0];
            var colon = repository.LastIndexOf(':');
            var slash = repository.LastIndexOf('/');
            if (colon > slash)
                repository = repository[..colon];
            var response = JsonSerializer.Serialize(new
            {
                Id = imageId,
                RepoDigests = new[] { $"{repository}@sha256:{new string('e', 64)}" },
                Os = "linux",
                Architecture = "amd64",
                Descriptor = new { digest = $"sha256:{new string('f', 64)}" },
            });
            return Task.FromResult(new ComposeCommandResult(0, response, ""));
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }
}
