using System.Text.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Aspire.Hosting;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

public sealed class WindowsDevelopmentMatchTests
{
    [Theory]
    [InlineData("official", true)]
    [InlineData("double_touch", true)]
    [InlineData("double_touch_send_failure", true)]
    [InlineData("double_touch_wrong_position", false)]
    [InlineData("interference_appended", true)]
    [InlineData("too_fast_in_stop_appended", true)]
    [InlineData("earlier_episode_with_too_fast_in_stop", false)]
    [InlineData("earlier_episode_with_interference", false)]
    [InlineData("no_touch_line_event", false)]
    [InlineData("wrong_source", false)]
    [InlineData("wrong_teams", false)]
    [InlineData("wrong_position", false)]
    [InlineData("stale_gc", false)]
    [InlineData("resumed_during_ownership_check", false)]
    [InlineData("resumed_before_final_observation", false)]
    [InlineData("new_episode_during_ownership_check", false)]
    [InlineData("no_new_udp_packet", false)]
    [InlineData("penalty_next", false)]
    public async Task StandardWindowsOutPlacementSendsOnlyOneBallToTheOfficialPosition(string scenario, bool expected)
    {
        const string half = "NORMAL_FIRST_HALF";
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 2,
            "Crane", Referee.Types.Stage.NormalFirstHalf, 200, BlueTeamName: "TIGERs", SourceIdentifier: "gc");
        var udp = initial with
        {
            Command = Referee.Types.Command.BallPlacementYellow, CommandCounter = 3, PacketTimestamp = 210,
            NextCommand = Referee.Types.Command.DirectFreeYellow, DesignatedPositionX = 1000, DesignatedPositionY = 2000,
            OfficialPlacementEventId = "out-1",
        };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
            Stage: half, NextCommand: "DIRECT", NextCommandForTeam: "YELLOW", BlueScore: 0, YellowScore: 0,
            PlacementX: 1, PlacementY: 2, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW",
            BlueTeamName: "TIGERs", YellowTeamName: "Crane");
        var current = new GameControllerContinuationState("BallPlacement", "BallPlacement", half, null, [],
            "DIRECT", "YELLOW", 0, 0, 1, 2);
        if (scenario is "interference_appended" or "earlier_episode_with_interference" or
            "too_fast_in_stop_appended" or "earlier_episode_with_too_fast_in_stop")
        {
            var referee = new Referee { Command = udp.Command, NextCommand = udp.NextCommand!.Value };
            referee.GameEvents.Add(new GameEvent
            {
                Id = "out-1", BallLeftFieldTouchLine = new() { ByTeam = Team.Blue },
            });
            if (scenario == "earlier_episode_with_interference")
                referee.GameEvents.Add(new GameEvent { PlacementSucceeded = new() { ByTeam = Team.Yellow } });
            if (scenario == "earlier_episode_with_too_fast_in_stop")
                referee.GameEvents.Add(new GameEvent { PlacementFailed = new() { ByTeam = Team.Yellow } });
            referee.GameEvents.Add(new GameEvent { BotInterferedPlacement = new() { ByTeam = Team.Blue } });
            if (scenario is "too_fast_in_stop_appended" or "earlier_episode_with_too_fast_in_stop")
                referee.GameEvents.Add(new GameEvent { BotTooFastInStop = new() { ByTeam = Team.Blue } });
            udp = udp with { OfficialPlacementEventId = UdpRefereeCommandSource.GetOfficialPlacementEventId(referee) };
        }
        if (scenario.StartsWith("double_touch", StringComparison.Ordinal))
        {
            var referee = new Referee { Command = udp.Command, NextCommand = udp.NextCommand!.Value };
            referee.GameEvents.Add(new GameEvent
            {
                Id = "double-1",
                Type = GameEvent.Types.Type.AttackerDoubleTouchedBall,
                AttackerDoubleTouchedBall = new() { ByTeam = Team.Blue, Location = new() { X = 3, Y = 4 } },
            });
            udp = udp with { OfficialPlacementEventId = UdpRefereeCommandSource.GetOfficialPlacementEventId(referee) };
        }
        switch (scenario)
        {
            case "no_touch_line_event": udp = udp with { OfficialPlacementEventId = null }; break;
            case "wrong_source": udp = udp with { SourceIdentifier = "other" }; break;
            case "wrong_teams": api = api with { BlueTeamName = "other" }; break;
            case "double_touch_wrong_position":
            case "wrong_position": api = api with { PlacementX = 3 }; break;
            case "stale_gc": current = current with { PlacementY = 3 }; break;
            case "penalty_next": api = api with { NextCommand = "PENALTY" }; break;
        }

        var sent = new List<byte[]>();
        var logger = new RecordingLogger<WindowsOfficialOutPlacement>();
        var sendFails = scenario == "double_touch_send_failure";
        var sample = new RefereeLifecycleObservation(1, udp, "BallPlacement", "BallPlacement", half, null, api);
        var latest = sample with { RequestSequence = 2, Udp = udp with { PacketTimestamp = 215 } };
        var verified = false;
        var placement = new WindowsOfficialOutPlacement(initial,
            _ =>
            {
                verified = true;
                if (scenario == "resumed_during_ownership_check")
                {
                    current = current with { Command = "Direct", Phase = "Running" };
                    latest = latest with { Udp = latest.Udp with { Command = Referee.Types.Command.DirectFreeYellow } };
                }
                if (scenario == "new_episode_during_ownership_check")
                    latest = latest with { Udp = latest.Udp with { OfficialPlacementEventId = "out-2", CommandCounter = 4 } };
                if (scenario == "no_new_udp_packet")
                    latest = latest with { Udp = latest.Udp with { PacketTimestamp = udp.PacketTimestamp } };
                return Task.FromResult("owned-transfer");
            },
            _ =>
            {
                Assert.True(verified);
                return Task.FromResult<GameControllerContinuationState?>(current);
            },
            (_, _) => Task.FromResult(scenario == "resumed_before_final_observation"
                ? latest with { Udp = latest.Udp with { Command = Referee.Types.Command.DirectFreeYellow } }
                : latest),
            (target, payload, _) =>
            {
                Assert.Equal("owned-transfer", target);
                sent.Add(payload);
                return sendFails ? Task.FromException(new InvalidOperationException("transfer failed")) : Task.CompletedTask;
            }, "run-test", logger);
        if (sendFails)
            await Assert.ThrowsAsync<InvalidOperationException>(() => placement.ObserveAsync(sample, CancellationToken.None));
        else
            await placement.ObserveAsync(sample, CancellationToken.None);
        await placement.ObserveAsync(sample with
        {
            RequestSequence = 2, Udp = udp with { PacketTimestamp = 220, CommandCounter = 4 },
        }, CancellationToken.None);

        if (!expected)
        {
            Assert.Empty(sent);
            Assert.Empty(logger.Entries);
            return;
        }

        Assert.Equal(
            $"WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND run=run-test episode={udp.OfficialPlacementEventId} counter=3 team=YELLOW result={(sendFails ? "local_send_not_confirmed" : "local_send_completed")}",
            Assert.Single(logger.Entries));
        var command = SimulatorCommand.Parser.ParseFrom(Assert.Single(sent));
        Assert.Empty(command.Control.TeleportRobot);
        Assert.Equal(1, command.Control.TeleportBall.X);
        Assert.Equal(2, command.Control.TeleportBall.Y);
        Assert.Equal(0, command.Control.TeleportBall.Vx);
        Assert.Equal(0, command.Control.TeleportBall.Vy);
    }

    [Fact]
    public async Task TrackerObservationWaitsForDuckAfterOtherSources()
    {
        var datagrams = new Queue<string>([
            TrackerDatagram("TIGERs", "tigers"),
            TrackerDatagram("TIGERs", "ibis"),
            TrackerDatagram("ibis", "other"),
            TrackerDatagram("ibis", "ibis", hasFrame: false),
            TrackerDatagram("ibis", "ibis"),
        ]);
        var udp = new ComposeMatchUdp((_, args) =>
        {
            Assert.Equal("tracker", args[^1]);
            return Task.FromResult(datagrams.Dequeue());
        });

        var sample = await WindowsDevelopmentMatch.ReadLinuxTrackerAsync(udp, CancellationToken.None);
        Assert.Equal("ibis", sample.SourceName);
        Assert.Equal(42u, sample.FrameNumber);
        Assert.Empty(datagrams);
    }

    [Fact]
    public async Task TrackerObservationHonorsDeadlineAfterForeignFrame()
    {
        using var deadline = new CancellationTokenSource();
        var reads = 0;
        var udp = new ComposeMatchUdp(async (token, _) =>
        {
            Assert.Equal(deadline.Token, token);
            if (++reads == 1)
                return TrackerDatagram("TIGERs", "tigers");

            // Expire the caller's deadline while the next receive is pending.
            deadline.CancelAfter(TimeSpan.FromMilliseconds(20));
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WindowsDevelopmentMatch.ReadLinuxTrackerAsync(udp, deadline.Token));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task TrackerObservationRejectsFrameReturnedDuringCancellation()
    {
        using var stopping = new CancellationTokenSource();
        var udp = new ComposeMatchUdp((_, _) =>
        {
            stopping.Cancel();
            return Task.FromResult(TrackerDatagram("ibis", "ibis"));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WindowsDevelopmentMatch.ReadLinuxTrackerAsync(udp, stopping.Token));
    }

    private static string TrackerDatagram(string source, string uuid, bool hasFrame = true) =>
        Convert.ToBase64String(new TrackerWrapperPacket
        {
            SourceName = source,
            Uuid = uuid,
            TrackedFrame = hasFrame ? new TrackedFrame { FrameNumber = 42 } : null,
        }.ToByteArray());

    [Fact]
    public void VisionViewerUsesTheMatchNamespaceAndASeparateLoopbackEndpoint()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var stack = new ComposeSimulationStack("vision-viewer", Path.Combine(Path.GetTempPath(), "viewer-compose.yml"),
            "docker", WindowsDevelopmentMatchInputs.DockerContext);
        stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName, "cm4:test", isOwner: true);

        var output = Directory.CreateTempSubdirectory("duck-ibis-viewer-");
        try
        {
            VerifyVisionViewer(stack, builder, output.FullName);
        }
        finally { output.Delete(recursive: true); }
    }

    private static void VerifyVisionViewer(ComposeSimulationStack stack, IDistributedApplicationBuilder builder,
        string fixtureDirectory)
    {
        WindowsDevelopmentMatchInputs.AddVisionViewer(stack, builder, fixtureDirectory);

        var service = Assert.Single(stack.Services, item => item.ServiceName == "vision-viewer");
        Assert.Equal("ghcr.io/ibis-ssl/ssl-vision-client:develop", service.Image);
        Assert.True(service.SharesOwnerNamespace);
        var manifest = stack.RenderYaml();
        Assert.Contains("127.0.0.1::18082/tcp", manifest, StringComparison.Ordinal);
        Assert.Contains("target: \"/config.json\"\n        read_only: true", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("-visionAddress", manifest, StringComparison.Ordinal);
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "ibis-vision-viewer.json")));
        Assert.Equal(10020, config.RootElement.GetProperty("visionPort").GetInt32());
        Assert.Equal(11010, config.RootElement.GetProperty("trackedPort").GetInt32());
        Assert.Equal(11003, config.RootElement.GetProperty("refereePort").GetInt32());
        Assert.False(config.RootElement.GetProperty("autoBallPlacementEnabled").GetBoolean());
        Assert.False(config.RootElement.GetProperty("autoCenterAfterGoalEnabled").GetBoolean());
    }

    [Fact]
    public void PassiveMatchTrackersUseSeparateOutputsWithoutTakingOverRefereeing()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var stack = new ComposeSimulationStack("match-trackers", Path.Combine(Path.GetTempPath(), "tracker-compose.yml"),
            "docker", WindowsDevelopmentMatchInputs.DockerContext);
        stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName, "cm4:test", isOwner: true);
        WindowsDevelopmentMatchInputs.AddPassiveTrackers(stack, builder, AppContext.BaseDirectory);

        var tigers = Assert.Single(stack.Services, item => item.ServiceName == "tracker-tigers");
        var erForce = Assert.Single(stack.Services, item => item.ServiceName == "tracker-erforce");
        Assert.Equal("tigersmannheim/sumatra:latest", tigers.Image);
        Assert.Equal("roboticserlangen/autoref:2025.1.0", erForce.Image);
        Assert.True(tigers.SharesOwnerNamespace);
        Assert.True(erForce.SharesOwnerNamespace);
        var manifest = stack.RenderYaml();
        Assert.Contains("224.5.23.2:11011", manifest, StringComparison.Ordinal);
        Assert.Contains("11012", manifest, StringComparison.Ordinal);
        Assert.Contains("11033", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("--aiBlue", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("--aiYellow", manifest, StringComparison.Ordinal);
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImagePreflightKeepsDefaultImageIdSeparateFromSelectedPlatformImageId(bool prepareMissing)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-image-preflight-");
        try
        {
            var dockerfileDirectory = Path.Combine(temporary.FullName, "transfer");
            Directory.CreateDirectory(dockerfileDirectory);
            var transferBase = FixedMatchDocker.FixedImages.Single(image => image.Service == "transfer-base");
            await File.WriteAllTextAsync(Path.Combine(dockerfileDirectory, "Dockerfile"),
                $"FROM {transferBase.Reference}\nWORKDIR /app\n" +
                "COPY Duck.Testing.DevelopmentUdpTransfer.dll Duck.Testing.DevelopmentUdpTransfer.deps.json Duck.Testing.DevelopmentUdpTransfer.runtimeconfig.json ./\n" +
                "ENTRYPOINT [\"dotnet\", \"Duck.Testing.DevelopmentUdpTransfer.dll\"]\n");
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
            WindowsDevelopmentMatchInputs.AddVisionViewer(stack, builder, temporary.FullName);
            WindowsDevelopmentMatchInputs.AddPassiveTrackers(stack, builder, AppContext.BaseDirectory);
            var runner = new ImageInspectionRunner(SimulatorReference, SimulatorDefaultImageId, SimulatorPlatformImageId);

            var preflight = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None, prepareMissing);

            Assert.Equal(8, preflight.Images.Count);
            Assert.Contains(preflight.Images, image => image.Service == "tracker-tigers");
            Assert.Contains(preflight.Images, image => image.Service == "tracker-erforce");
            var viewer = Assert.Single(preflight.Images, image => image.Service == "vision-viewer");
            Assert.Equal("ghcr.io/ibis-ssl/ssl-vision-client:develop", viewer.Reference);
            Assert.Equal(2, runner.Calls.Count(call => call[^1] == viewer.Reference));

            var simulator = Assert.Single(preflight.Images, image => image.Service == "simulator");
            Assert.Equal(SimulatorDefaultImageId, simulator.DefaultImageId);
            Assert.Equal(SimulatorPlatformImageId, simulator.PlatformImageId);
            Assert.Equal("linux/amd64", simulator.Platform);
            var simulatorCalls = runner.Calls.Where(call => call[^1] == SimulatorReference).ToArray();
            Assert.Equal(prepareMissing ? 3 : 2, simulatorCalls.Length);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialClockUsesItsOwnDeadlineAfterObservedNormalStart(bool clockAdvances)
    {
        // Offsets from 11:28:09 UTC in FA780's integrated run. NORMAL_START was sent at
        // 7.223 s, the referee counter reached 2 at 8.911 s and RUNNING came at 10.227 s.
        var time = new KickoffTestClock { Microseconds = 8_911_000 };
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var diagnostics = new WindowsMatchStartDiagnostics("fa780-kickoff", logger, timeProvider: time);
        var progress = new RefereeMatchProgress();
        var kickoff = Sample(2, 45).Udp with { CommandCounter = 2 };
        var frames = new Queue<(long At, RefereeLifecycleObservation Observation)>(
        [
            (9_831_000, Sample(3, 45, "Kickoff")),
            (10_227_000, Sample(4, 45)),
            (11_000_000, Sample(5, clockAdvances ? 44 : 45)),
            (18_911_000, Sample(6, 43)), // Even a decreasing clock cannot pass at the deadline.
        ]);
        Task<RefereeLifecycleObservation> Read(long cursor, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var (at, observation) = frames.Dequeue();
            Assert.True(observation.RequestSequence > cursor);
            time.Microseconds = at;
            return Task.FromResult(observation with { Udp = observation.Udp with { CommandCounter = 2 } });
        }
        Task Verify() => WindowsDevelopmentMatch.WaitForInitialClockAsync(
            kickoff, progress, Read, diagnostics, CancellationToken.None, separateClockDeadline: true, timeProvider: time);

        if (clockAdvances)
        {
            await Verify();
            Assert.NotNull(progress.Evidence);
            Assert.Equal(11_000_000, time.Microseconds);
        }
        else
        {
            await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);
            Assert.Null(progress.Evidence);
        }

        diagnostics.Finish(clockAdvances ? "clock_verified" : "start_timeout");
        Assert.Equal(clockAdvances ? "within_deadline" : "after_deadline", diagnostics.Summary!.ClockCheckWindow);
        Assert.Equal(clockAdvances, diagnostics.Summary.ClockVerified);
    }

    [Fact]
    public async Task KickoffConfirmationRequiresMatchedGameControllerAndRefereeForTheSameTeams()
    {
        var raw = Sample(200, 45).Udp with
        {
            BlueTeamName = "TIGERs", YellowTeamName = "Crane", SourceIdentifier = "gc",
        };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running,
            Stage: "NORMAL_FIRST_HALF", BlueScore: 0, YellowScore: 0, BlueTeamName: "TIGERs", YellowTeamName: "Crane");
        var frames = new Queue<RefereeLifecycleObservation>(
        [
            Sample(200, 45) with { Udp = raw, ApiSnapshot = api with { BlueTeamName = "Other" } },
            Sample(201, 45) with { Udp = raw with { PacketTimestamp = 201, SourceIdentifier = "other" }, ApiSnapshot = api },
            Sample(202, 45) with { Udp = raw with { PacketTimestamp = 202 }, ApiSnapshot = api },
        ]);
        var confirmed = await WindowsDevelopmentMatch.ConfirmInitialKickoffAsync(
            raw, raw, (_, _) => Task.FromResult(frames.Dequeue()), CancellationToken.None);
        Assert.Equal(202ul, confirmed.Udp.PacketTimestamp);
        Assert.Empty(frames);
    }

    [Theory]
    [InlineData(9_999_999, true)]
    [InlineData(10_000_000, false)]
    public async Task ClockDeadlineUsesSameDecisionForProgressAndDiagnostics(long secondSampleAt, bool accepted)
    {
        var time = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: time);
        var progress = new RefereeMatchProgress();
        var frames = new Queue<(long At, RefereeLifecycleObservation Sample)>(
            [(1, Sample(201, 45)), (secondSampleAt, Sample(210, 44))]);
        Task<RefereeLifecycleObservation> Read(long _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var frame = frames.Dequeue();
            time.Microseconds = frame.At;
            return Task.FromResult(frame.Sample);
        }

        Task Verify() => WindowsDevelopmentMatch.WaitForInitialClockAsync(
            Sample(200, 45).Udp, progress, Read, diagnostics, CancellationToken.None, true, time);
        if (accepted)
            await Verify();
        else
            await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);

        diagnostics.Finish(accepted ? "clock_verified" : "start_timeout");
        Assert.Equal(accepted, progress.Evidence is not null);
        Assert.Equal(accepted, diagnostics.Summary!.ClockVerified);
        Assert.Equal(accepted ? "within_deadline" : "after_deadline", diagnostics.Summary.ClockCheckWindow);
    }

    [Fact]
    public async Task InitialClockRecordsInTimeSampleWhenWaitTimerFiresBeforeRecording()
    {
        var time = new KickoffTimerRaceClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: time);
        var progress = new RefereeMatchProgress();
        CancellationToken waitToken = default;
        Task<RefereeLifecycleObservation> Read(long cursor, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            waitToken = token;
            time.Microseconds = cursor == 0 ? 1 : 9_999_999;
            return Task.FromResult(cursor == 0 ? Sample(201, 45) : Sample(210, 44));
        }

        await WindowsDevelopmentMatch.WaitForInitialClockAsync(
            Sample(200, 45).Udp, progress, Read, diagnostics, CancellationToken.None, true, time);

        Assert.True(waitToken.IsCancellationRequested);
        Assert.Equal(210ul, progress.Evidence?.Later.PacketTimestamp);
        diagnostics.Finish("clock_verified");
        Assert.True(diagnostics.Summary!.ClockVerified);
        Assert.Equal("within_deadline", diagnostics.Summary.ClockCheckWindow);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(99_999_990), diagnostics.Summary.LastClockCheckAtUtc);
    }

    [Fact]
    public async Task OldAndEqualCounterPacketsCannotSeedClockProgressBeforeConfirmedNormalStart()
    {
        var time = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: time);
        var progress = new RefereeMatchProgress();
        var frames = new Queue<RefereeLifecycleObservation>(
            [Sample(150, 46) with { RequestSequence = 1 }, Sample(200, 46) with { RequestSequence = 2 },
                Sample(210, 45) with { RequestSequence = 3 }]);
        Task<RefereeLifecycleObservation> Read(long _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (frames.TryDequeue(out var sample))
                return Task.FromResult(sample);
            time.Microseconds = 10_000_000;
            return Task.FromResult(Sample(220, 45) with { RequestSequence = 4 });
        }

        await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(() =>
            WindowsDevelopmentMatch.WaitForInitialClockAsync(
                Sample(200, 45).Udp, progress, Read, diagnostics, CancellationToken.None, true, time));
        Assert.Null(progress.Evidence);
    }

    [Theory]
    [InlineData("ready", true)]
    [InlineData("no_placement", false)]
    [InlineData("not_ready", false)]
    [InlineData("unassigned", false)]
    [InlineData("position_changed", false)]
    [InlineData("score_changed", false)]
    public void OpeningStopRequiresAReadyOfficialPlacement(string scenario, bool expected)
    {
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_FIRST_HALF", NextCommand: "DIRECT", NextCommandForTeam: "BLUE", BlueScore: 0, YellowScore: 0,
            PlacementX: 1, PlacementY: 2);
        var offer = new GameControllerContinueActionStatus(
            scenario == "no_placement" ? "NEXT_COMMAND" : "BALL_PLACEMENT_START",
            scenario == "unassigned" ? "UNKNOWN" : "BLUE",
            scenario == "not_ready" ? "WAITING" : "READY_AUTO", false);
        var current = new GameControllerContinuationState("Stop", "Stop", api.Stage, null, [offer], "DIRECT", "BLUE",
            scenario == "score_changed" ? 1u : 0u, 0, 1, scenario == "position_changed" ? 3 : 2);

        Assert.Equal(expected, WindowsDevelopmentMatch.CanStartOpeningPlacement(api, current));
    }

    [Theory]
    [InlineData("opening_out")]
    [InlineData("confirmed_running_then_stop")]
    [InlineData("same_direct_unrelated_foul")]
    [InlineData("normal")]
    [InlineData("unseen_running")]
    [InlineData("stale_running")]
    [InlineData("wrong_gc")]
    [InlineData("no_clock_decrease")]
    [InlineData("placement_not_confirmed")]
    [InlineData("placement_timeout")]
    [InlineData("second_episode")]
    [InlineData("late_second_clock_sample")]
    public async Task InitialWindowsClockHandlesOnlyVerifiedOpeningPlacement(string scenario)
    {
        var time = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: time);
        var progress = new RefereeMatchProgress();
        var kickoff = Sample(200, 45).Udp with { BlueTeamName = "Blue", YellowTeamName = "Yellow", SourceIdentifier = "gc" };
        RefereeLifecycleObservation Frame(ulong packet, uint counter, Referee.Types.Command command,
            GameControllerCommandKind kind, GameControllerMatchPhase phase, int seconds, string? team = null)
        {
            var udp = kickoff with { Command = command, CommandCounter = counter, PacketTimestamp = packet };
            if (phase is GameControllerMatchPhase.Stop or GameControllerMatchPhase.BallPlacement)
            {
                udp = udp with
                {
                    TouchLineRestartEventId = "opening-out",
                    OfficialPlacementEventId = phase == GameControllerMatchPhase.BallPlacement ? "opening-out" : null,
                    NextCommand = Referee.Types.Command.DirectFreeBlue,
                    DesignatedPositionX = 1000, DesignatedPositionY = 2000,
                };
            }
            var api = new GameControllerMatchSnapshot(kind, phase, "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(seconds),
                "DIRECT", "BLUE", 0, 0, 1, 2, team, team, BlueTeamName: "Blue", YellowTeamName: "Yellow");
            return new((long)packet, udp, kind.ToString(), phase.ToString(), api.Stage, api.StageTimeLeft, api);
        }
        var frames = new Queue<RefereeLifecycleObservation>();
        if (scenario is not ("unseen_running" or "confirmed_running_then_stop"))
            frames.Enqueue(Frame(scenario == "stale_running" ? 199ul : 210ul, 5, kickoff.Command,
                GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running, 45));

        if (scenario == "normal")
            frames.Enqueue(Frame(220, 5, kickoff.Command, GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running, 44));
        else
        {
            var stop = Frame(220, 6, Referee.Types.Command.Stop, GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, 45);
            var placement = Frame(230, 7, Referee.Types.Command.BallPlacementBlue, GameControllerCommandKind.BallPlacement,
                GameControllerMatchPhase.BallPlacement, 45, "BLUE");
            if (scenario == "wrong_gc")
            {
                stop = stop with { ApiSnapshot = stop.ApiSnapshot! with { NextCommandForTeam = "YELLOW" } };
                placement = placement with { ApiSnapshot = placement.ApiSnapshot! with { PlacementY = 3 } };
            }
            frames.Enqueue(stop);
            if (scenario != "placement_not_confirmed")
                frames.Enqueue(placement);
            var placementResult = Frame(235, 8, Referee.Types.Command.Stop, GameControllerCommandKind.Stop,
                GameControllerMatchPhase.Stop, 45);
            frames.Enqueue(placementResult with
            {
                Udp = placementResult.Udp with
                {
                    SuccessfulTouchLinePlacementTeam = scenario == "same_direct_unrelated_foul" ? null : Team.Blue,
                    TouchLineRestartEventId = scenario == "same_direct_unrelated_foul" ? "unrelated" : "opening-out",
                },
            });
            frames.Enqueue(Frame(236, 9, Referee.Types.Command.DirectFreeBlue, GameControllerCommandKind.Direct,
                GameControllerMatchPhase.FreeKick, 45, "BLUE"));
            frames.Enqueue(Frame(240, 9, Referee.Types.Command.DirectFreeBlue, GameControllerCommandKind.Direct,
                GameControllerMatchPhase.Running, 44, "BLUE"));
            if (scenario == "second_episode")
            {
                frames.Enqueue(stop with
                {
                    Udp = stop.Udp with { CommandCounter = 10, PacketTimestamp = 245, TouchLineRestartEventId = "second-out" },
                });
            }
            frames.Enqueue(Frame(250, 9, Referee.Types.Command.DirectFreeBlue, GameControllerCommandKind.Direct,
                GameControllerMatchPhase.Running, scenario == "no_clock_decrease" ? 44 : 43, "BLUE"));
        }

        var assisted = new List<Referee.Types.Command>();
        Task<RefereeLifecycleObservation> Read(long _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (frames.TryDequeue(out var sample))
            {
                time.Microseconds = sample.Udp.PacketTimestamp switch
                {
                    210 => 2_000_000,
                    220 => 2_500_000,
                    230 => 3_000_000,
                    235 => 10_300_000, // GC placement succeeds about 7.8 seconds after the out.
                    236 => 10_600_000, // DIRECT is issued about 5 seconds before RUNNING.
                    240 => scenario == "placement_timeout" ? 303_000_000 : 15_600_000,
                    245 => 16_000_000,
                    250 => scenario == "late_second_clock_sample" ? 25_600_000 : 17_000_000,
                    _ => time.Microseconds,
                };
                return Task.FromResult(sample);
            }
            time.Microseconds = scenario == "same_direct_unrelated_foul" ? 303_000_000 : 25_600_000;
            return Task.FromResult(Frame(260, 5, kickoff.Command, GameControllerCommandKind.NormalStart,
                GameControllerMatchPhase.Running, 42));
        }
        var confirmed = scenario == "confirmed_running_then_stop"
            ? Frame(200, 5, kickoff.Command, GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running, 45)
            : null;
        Task<RefereeMatchDeadline?> Verify() => WindowsDevelopmentMatch.WaitForInitialClockAsync(kickoff, progress, Read, diagnostics,
            CancellationToken.None, true, time, (sample, _) =>
            {
                assisted.Add(sample.Udp.Command);
                return Task.CompletedTask;
            }, confirmed);

        if (scenario is "normal" or "opening_out" or "confirmed_running_then_stop")
        {
            var matchDeadline = await Verify();
            if (scenario == "normal")
                Assert.Null(matchDeadline);
            else
                Assert.Equal(TimeSpan.FromSeconds(286), matchDeadline!.Remaining);
            Assert.Equal(scenario == "normal" ? 5u : 9u, progress.Evidence?.First.CommandCounter);
        }
        else
        {
            if (scenario is "unseen_running" or "stale_running" or "second_episode")
                await Assert.ThrowsAsync<InvalidOperationException>(Verify);
            else
                await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);
            Assert.Null(progress.Evidence);
        }

        if (scenario is "opening_out" or "confirmed_running_then_stop" or "no_clock_decrease" or "placement_timeout" or "second_episode" or "late_second_clock_sample")
            Assert.Equal(new[] { Referee.Types.Command.Stop, Referee.Types.Command.BallPlacementBlue, Referee.Types.Command.Stop }, assisted);
        else if (scenario == "same_direct_unrelated_foul")
            Assert.Equal(new[] { Referee.Types.Command.Stop, Referee.Types.Command.BallPlacementBlue }, assisted);
        else if (scenario == "placement_not_confirmed")
            Assert.Equal(Referee.Types.Command.Stop, Assert.Single(assisted));
        else
            Assert.Empty(assisted);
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

    [Theory]
    [InlineData("index", "expected", "linux", "amd64", "captured")]
    [InlineData("manifest", "expected", "linux", "amd64", "captured")]
    [InlineData("index", "other", "linux", "amd64", "image_mismatch")]
    [InlineData("manifest", "other", "linux", "amd64", "image_mismatch")]
    [InlineData("index", "expected", "linux", "arm64", "image_mismatch")]
    [InlineData("index", "expected", "windows", "amd64", "image_mismatch")]
    [InlineData("index", null, null, null, "image_mismatch")]
    [InlineData("index", "expected", null, null, "image_mismatch")]
    [InlineData("other", "expected", "linux", "amd64", "image_mismatch")]
    [InlineData(null, "expected", "linux", "amd64", "runtime_image_missing")]
    [InlineData("index", "expected", "linux", "amd64", "image_mismatch", false)]
    public void StandardMatchVerifiesContainerImageIdAndSelectedManifest(
        string? imageKind, string? manifestKind, string? os, string? architecture, string status, bool hasPreflightManifest = true)
    {
        // Observed in the FA780 fresh-clone run for the Simulator image.
        const string indexId = "sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79";
        const string platformId = "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554";
        var otherDigest = "sha256:" + new string('1', 64);
        var expected = new WindowsMatchImage("simulator", SimulatorReference, indexId, "linux/amd64",
            [$"simulator@{indexId}"], hasPreflightManifest ? platformId : null, platformId);
        var evidence = WindowsMatchRunningImageEvidence.Begin("simulator", expected, requiresPreflightImage: true);
        var imageId = imageKind switch { "index" => indexId, "manifest" => platformId, "other" => otherDigest, _ => null };
        var manifestDigest = manifestKind switch { "expected" => platformId, "other" => otherDigest, _ => null };
        using var inspection = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            ImageManifestDescriptor = manifestDigest is null ? null : new { digest = manifestDigest, platform = new { os, architecture } },
        }));

        var result = WindowsDevelopmentMatch.CaptureRuntimeImageAfterOwnershipCheck(evidence, true,
            () => (imageId, expected.Reference), requirePlatformManifest: true, containerInspection: inspection.RootElement);

        Assert.Equal(status, result.VerificationStatus);
        Assert.Equal(manifestDigest, result.RuntimeManifestDigest);
        Assert.Equal(os is not null && architecture is not null ? $"{os}/{architecture}" : null, result.RuntimePlatform);
    }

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
                Array.Empty<object>(),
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
    public void WindowsMatchDiagnosticUsesTheExistingOwnedWindowsSession()
    {
        var match = Launcher.Options.Parse(["--windows-match-diagnostic"]);
        Assert.True(match.HostRuntime);
        Assert.True(match.WindowsMatchDiagnostic);
        Assert.False(match.DockerMatch);
        Assert.False(Launcher.Options.Parse([]).PlayMatch);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--helper-free-compose"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--persistent"]));
    }

    [Fact]
    public void PlayDockerMatchSelectsStandardTigersAndAutoRefMode()
    {
        var match = Launcher.Options.Parse(["--play-docker-match"]);
        Assert.False(match.PlayMatch);
        Assert.True(match.DockerMatch);
        Assert.False(match.HostRuntime);
        Assert.False(match.WindowsMatchDiagnostic);
        Assert.Contains("--Testing:Mode=match", FixedMatchDocker.ResolveStandardImageSettings(
            _ => null, standardMatch: match.DockerMatch).CreateAppHostArguments(match.DockerMatch));
        Assert.Contains(FixedMatchDocker.StandardMatchImages, image => image.Service == "tigers-blue");
        Assert.Contains(FixedMatchDocker.StandardMatchImages, image => image.Service == "autoref-tigers");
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
            return Task.FromResult(Convert.ToBase64String(referee.ToByteArray()));
        });
        using var source = new UdpRefereeCommandSource(receiver);
        var sample = await source.WaitForChangeAsync(8, CancellationToken.None);
        Assert.Equal(9u, sample.CommandCounter);
        Assert.Equal(123ul, sample.PacketTimestamp);
        Assert.Equal(456789, sample.StageTimeLeftMicroseconds);
        Assert.Equal("crane", sample.YellowTeamName);
    }

    [Fact]
    public async Task RefereeObserverDistinguishesMissingStageTimeFromExplicitZero()
    {
        static async Task<long?> ObserveStageTimeAsync(Referee packet)
        {
            var source = new UdpRefereeCommandSource(new ComposeMatchUdp((_, _) =>
                Task.FromResult(Convert.ToBase64String(packet.ToByteArray()))));
            return (await source.WaitForChangeAsync(null, CancellationToken.None)).StageTimeLeftMicroseconds;
        }

        var omitted = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 1 };
        var explicitZero = new Referee { Command = Referee.Types.Command.Stop, CommandCounter = 1, StageTimeLeft = 0 };

        Assert.False(omitted.HasStageTimeLeft);
        Assert.True(explicitZero.HasStageTimeLeft);
        Assert.Null(await ObserveStageTimeAsync(omitted));
        Assert.Equal(0L, await ObserveStageTimeAsync(explicitZero));
    }

    [Fact]
    public async Task StartDiagnosticsSeparatesLocalContinueSendFromControllerAndRefereeEvidence()
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        var controllerState = new GameControllerContinuationState("Stop", "Stop", "NORMAL_FIRST_HALF_PRE",
            TimeSpan.FromMinutes(5), [new("NORMAL_START", "YELLOW", "READY_AUTO", false)],
            "KICKOFF", "YELLOW");
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}");
        var control = new RecordingGameControllerControlClient(new DiagnosticControlClient(controllerState,
            new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
                (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone)), diagnostics);
        var refereeSnapshot = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 12, "crane",
            Referee.Types.Stage.NormalFirstHalfPre, 3456, 0, 0, Referee.Types.Command.NormalStart,
            StageTimeLeftMicroseconds: 300_000_000, CommandTimestamp: 3400, BlueTeamName: "blue", SourceIdentifier: "gc");
        var activeSnapshot = refereeSnapshot with
        {
            Command = Referee.Types.Command.NormalStart,
            CommandCounter = 13,
            Stage = Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp = 4567,
            CommandTimestamp = 4500,
            StageTimeLeftMicroseconds = 299_000_000,
        };
        var referee = new Duck.Testing.AppHost.RecordingRefereeCommandSource(
            new DiagnosticRefereeSource(refereeSnapshot, activeSnapshot), diagnostics);

        Assert.Equal(refereeSnapshot, await referee.WaitForChangeAsync(null, CancellationToken.None));
        Assert.Equal(controllerState, await control.ReadContinuationStateAsync(CancellationToken.None));
        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        clock.Microseconds = 1100;
        Assert.Equal(activeSnapshot, await referee.WaitForChangeAsync(12, CancellationToken.None));
        diagnostics.RecordMatchConsistentReferee(activeSnapshot,
            new(GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running,
                BlueTeamName: "blue", YellowTeamName: "crane"));
        await control.ReadContinuationStateAsync(CancellationToken.None);

        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Equal("NormalStart", action.Action);
        Assert.Equal("send_completed_locally", action.LocalSendOutcome);
        Assert.Equal("NORMAL_START", action.CommandName);
        Assert.Equal("initial_output_received", action.GcResponse);
        Assert.Equal(activeSnapshot, action.MatchConsistentReferee!.Snapshot);
        Assert.Contains("NORMAL_START", System.Text.Encoding.UTF8.GetString(socket.SentBytes));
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
        diagnostics.Finish("start_timeout");
        Assert.Equal("match_consistent_packet_observed", diagnostics.Summary!.Udp);
        Assert.Collection(logger.Entries,
            line => Assert.Contains("WINDOWS_MATCH_KICKOFF_SEND run=run-239 attempt=1 command=NORMAL_START", line),
            line => Assert.Contains("observed_counter=13", line),
            line => Assert.Contains("send=send_completed_locally gc=initial_output_received udp=match_consistent_packet_observed effect=unconfirmed", line));
    }

    [Theory]
    [InlineData("not_sent", "initial_output_cancelled")]
    [InlineData("send_failed_outcome_unknown", "initial_output_received")]
    [InlineData("send_completed_locally", "initial_output_received")]
    public async Task StartDiagnosticsDistinguishesUnsentFailedAndUnobserved(string expectedSend, string expectedGc)
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger);
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}",
            failSend: expectedSend == "send_failed_outcome_unknown");
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => expectedSend == "not_sent"
                ? Task.FromException<WebSocket>(new OperationCanceledException())
                : Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);
        var before = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffYellow, 12, "crane",
            Referee.Types.Stage.NormalFirstHalfPre, 3456);
        diagnostics.RecordReferee(before);
        var error = await Record.ExceptionAsync(() =>
            control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None));
        var active = before with { Command = Referee.Types.Command.NormalStart, CommandCounter = 13,
            Stage = Referee.Types.Stage.NormalFirstHalf, PacketTimestamp = 4567 };
        diagnostics.RecordReferee(active with { YellowTeamName = "different" });
        diagnostics.RecordReferee(active with { PacketTimestamp = 3456 });
        diagnostics.Finish("start_timeout");
        diagnostics.RecordReferee(active);

        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Equal(expectedSend, action.LocalSendOutcome);
        Assert.Equal(expectedGc, action.GcResponse);
        Assert.Equal("unverified_packet_observed", diagnostics.Summary!.Udp);
        Assert.Null(action.MatchConsistentReferee);
        Assert.Collection(logger.Entries,
            line => Assert.Contains($"status={expectedSend} gc={expectedGc}", line),
            line => Assert.Contains($"send={expectedSend} gc={expectedGc} udp=unverified_packet_observed", line));
        if (expectedSend == "send_completed_locally")
        {
            Assert.Null(error);
            Assert.NotNull(action.SendCompletedAtUtc);
        }
        else
        {
            Assert.NotNull(error);
            Assert.Null(action.SendCompletedAtUtc);
            Assert.Empty(socket.SentBytes);
        }
    }

    [Theory]
    [InlineData("correlated")]
    [InlineData("foreign_pair")]
    [InlineData("wall_step")]
    [InlineData("api_blue_missing")]
    [InlineData("api_yellow_missing")]
    [InlineData("replay")]
    [InlineData("blue")]
    [InlineData("source")]
    [InlineData("source_missing")]
    [InlineData("issuance_missing")]
    public async Task KickoffSeparatesMatchConsistentUdpFromUnverifiedPackets(string kind)
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}");
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);
        var baseline = new Referee
        {
            Command = Referee.Types.Command.PrepareKickoffYellow, CommandCounter = 12,
            Stage = Referee.Types.Stage.NormalFirstHalfPre, PacketTimestamp = 100,
            CommandTimestamp = 90, SourceIdentifier = "gc", Blue = new() { Name = "blue" },
            Yellow = new() { Name = "crane" },
        };
        if (kind == "foreign_pair")
        {
            baseline.Blue.Name = "Other Blue";
            baseline.SourceIdentifier = "foreign-gc";
        }
        if (kind == "wall_step") baseline.PacketTimestamp = 1100;
        var active = baseline.Clone();
        active.Command = Referee.Types.Command.NormalStart;
        active.CommandCounter++;
        active.Stage = Referee.Types.Stage.NormalFirstHalf;
        active.PacketTimestamp = kind == "wall_step" ? 1450UL : 280UL;
        active.CommandTimestamp = kind == "wall_step" ? 1270UL : kind == "replay" ? 95UL : 250UL;
        if (kind == "blue") active.Blue.Name = "other";
        if (kind == "source") active.SourceIdentifier = "other";
        if (kind == "source_missing") active.ClearSourceIdentifier();
        if (kind == "issuance_missing") active.ClearCommandTimestamp();
        var packets = new Queue<Referee>([baseline, active]);
        var receiver = new ComposeMatchUdp((_, _) =>
            Task.FromResult(Convert.ToBase64String(packets.Dequeue().ToByteArray())));
        using var udp = new UdpRefereeCommandSource(receiver);
        var source = new Duck.Testing.AppHost.RecordingRefereeCommandSource(udp, diagnostics);
        var output = JsonSerializer.Serialize(new
        {
            matchState = new
            {
                stage = "NORMAL_FIRST_HALF",
                command = new { type = "NORMAL_START", forTeam = "UNKNOWN" },
                gameState = new { type = "RUNNING" },
                teamState = new
                {
                    BLUE = new { name = kind == "api_blue_missing" ? null : "blue", goals = 0 },
                    YELLOW = new { name = kind == "api_yellow_missing" ? null : "crane", goals = 0 },
                },
            },
        });
        var api = new GameControllerStateClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(new RefereeDriverNetworkAdapterTests.RecordingWebSocket(output)));
        var observation = new ComposeRefereeObservation(source, api, "crane", diagnostics.RecordMatchConsistentReferee);

        var preparation = await source.WaitForChangeAsync(null, CancellationToken.None);
        Assert.Equal(baseline.Blue.Name, preparation.BlueTeamName);
        Assert.Equal(baseline.SourceIdentifier, preparation.SourceIdentifier);
        Assert.Equal(90ul, preparation.CommandTimestamp);
        clock.Microseconds = kind == "wall_step" ? 100 : 30;
        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        clock.Microseconds = kind == "wall_step" ? 300 : 180;
        await observation.WaitForNextAsync(0, CancellationToken.None);
        diagnostics.Finish("start_timeout");

        var matchConsistent = kind is "correlated" or "wall_step";
        Assert.Equal(matchConsistent, logger.Entries.Any(line =>
            line.Contains("status=match_consistent_packet_observed", StringComparison.Ordinal)));
        Assert.Contains(logger.Entries, line => line.Contains(matchConsistent
            ? "udp=match_consistent_packet_observed effect=unconfirmed"
            : "udp=unverified_packet_observed effect=unconfirmed", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, line => line.Contains("applied", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(9_999_999, 42, 31, true, "within_deadline")]
    [InlineData(10_000_000, 42, null, true, "after_deadline")]
    [InlineData(9_999_999, null, 31, false, "within_deadline")]
    public void KickoffClockSummaryShowsApiReadingAndDecisionWindow(
        long decidedAt, int? apiSeconds, int? udpSeconds, bool verified, string expectedWindow)
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        diagnostics.StartWindow(TimeSpan.FromSeconds(10));
        clock.Microseconds = decidedAt;
        diagnostics.RecordClockSample(new(2, new(Referee.Types.Command.NormalStart, 13,
                StageTimeLeftMicroseconds: udpSeconds * 1_000_000L), "NormalStart",
            "Running", "NORMAL_FIRST_HALF", apiSeconds is { } api ? TimeSpan.FromSeconds(api) : null), verified);
        clock.Microseconds = 10_100_000;

        diagnostics.Finish(verified ? "clock_verified" : "start_timeout");

        Assert.Equal(verified, diagnostics.Summary!.ClockVerified);
        Assert.Equal(verified ? DateTimeOffset.UnixEpoch.AddTicks(decidedAt * 10) : null,
            diagnostics.Summary.ClockVerifiedAtUtc);
        var summary = Assert.Single(logger.Entries);
        Assert.Contains($"clock_window={expectedWindow}", summary);
        Assert.Contains($"api_clock_us={ClockText(apiSeconds)}", summary);
        Assert.Contains($"udp_clock_us={ClockText(udpSeconds)}", summary);

        static string ClockText(int? seconds) => seconds is { } value ? (value * 1_000_000L).ToString() : "(null)";
    }

    [Theory]
    [InlineData("send_completed_locally", false, false)]
    [InlineData("send_failed_outcome_unknown", true, false)]
    [InlineData("not_sent", false, true)]
    public async Task KickoffReportsDefiniteSendOutcomeBeforeBlockedClose(
        string expectedOutcome, bool failSend, bool cancelBeforeWrite)
    {
        using var cancellation = new CancellationTokenSource();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}", failSend,
            afterReceive: cancelBeforeWrite ? cancellation.Cancel : null, closeOutput: () => releaseClose.Task);
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);
        diagnostics.StartWindow(TimeSpan.FromSeconds(10));
        clock.Microseconds = 9_900_000;

        var send = control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, cancellation.Token);
        Assert.False(send.IsCompleted);
        Assert.Equal(1, socket.CloseOutputCount);
        var beforeClose = logger.Entries.ToArray();
        clock.Microseconds = 10_100_000;
        releaseClose.SetResult();
        var error = await Record.ExceptionAsync(() => send);
        if (failSend)
            Assert.IsType<WebSocketException>(error);
        else if (cancelBeforeWrite)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.Null(error);

        diagnostics.Finish("start_timeout");
        Assert.Equal(expectedOutcome, diagnostics.Summary!.NormalStartSend);
        Assert.Equal(TimeSpan.FromMilliseconds(9900), Assert.Single(diagnostics.Snapshot()).SendResultElapsed);
        Assert.Empty(diagnostics.LateSnapshot());
        Assert.Equal(cancelBeforeWrite ? 0 : 1, socket.SendCalls);
        var result = Assert.Single(beforeClose);
        Assert.Contains("WINDOWS_MATCH_KICKOFF_SEND ", result);
        Assert.Contains($"status={expectedOutcome}", result);
        Assert.Single(logger.Entries, line => line.Contains("WINDOWS_MATCH_KICKOFF_SEND ", StringComparison.Ordinal));
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KickoffExcludesTransportMilestonesAfterDeadline(bool lateInitialOutput)
    {
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var clock = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger, clock);
        diagnostics.StartWindow(TimeSpan.FromSeconds(10));
        void Expire() => clock.Microseconds = 10_000_000;
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}",
            afterReceive: lateInitialOutput ? Expire : null, beforeSend: lateInitialOutput ? null : Expire);
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);

        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        diagnostics.Finish("start_timeout");

        Assert.Contains(logger.Entries, line => line.Contains("WINDOWS_MATCH_KICKOFF_SUMMARY", StringComparison.Ordinal) &&
            line.Contains(lateInitialOutput ? "send=not_sent gc=initial_output_timeout" :
                "send=send_in_progress gc=initial_output_received", StringComparison.Ordinal));
        var action = Assert.Single(diagnostics.Snapshot());
        Assert.Null(action.SendCompletedAtUtc);
        Assert.Equal(lateInitialOutput, action.InitialGcOutputAtUtc is null);
        var late = Assert.Single(diagnostics.LateSnapshot());
        Assert.Equal(action.Attempt, late.Attempt);
        Assert.NotNull(late.InitialGcOutputAtUtc);
        Assert.NotNull(late.SendCompletedAtUtc);
        Assert.Contains(logger.Entries, line => line.Contains("WINDOWS_MATCH_KICKOFF_LATE_SEND", StringComparison.Ordinal) &&
            line.Contains("status=send_completed_locally", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KickoffCancellationAfterInitialOutputDoesNotCallSocketSend()
    {
        using var cancelled = new CancellationTokenSource();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var diagnostics = new WindowsMatchStartDiagnostics("run-239", logger);
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket("{}", afterReceive: cancelled.Cancel);
        var inner = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(inner, diagnostics);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, cancelled.Token));
        diagnostics.Finish("cancelled");

        Assert.Equal(0, socket.SendCalls);
        Assert.Contains(logger.Entries, line => line.Contains("send=not_sent gc=initial_output_received", StringComparison.Ordinal));
    }

    [Fact]
    public void StartDiagnosticsSummarizesTimeoutBeforeAnyCommand()
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        diagnostics.Finish("start_timeout");
        Assert.Equal("not_sent", diagnostics.Summary!.NormalStartSend);
        Assert.Equal("not_requested", diagnostics.Summary.GcResponse);
        Assert.Equal("not_observed", diagnostics.Summary.Udp);
        Assert.Empty(diagnostics.Snapshot());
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

    [Theory]
    [InlineData("unchanged", "A", 2)]
    [InlineData("before-first-half", "A", 0)]
    [InlineData("before-second-half", "A", 1)]
    [InlineData("before-first-half", null, 2)] // Diagnostic uses its existing unguarded Compose path.
    public async Task MatchPlacementUsesTheVerifiedEngineInBothHalves(string change, string? expectedEngine, int expectedSends)
    {
        var stack = new ComposeSimulationStack("duck-match", "fixture.yml", "fake-docker", "desktop-linux",
            windowsMatchEngineId: expectedEngine);
        var runner = new PlacementComposeRunner();
        var udp = WindowsDevelopmentMatch.CreateMatchUdp(stack, runner);
        var firstHalfPacket = SimulatorKickoffFixture.CreateOwnHalfSetupCommand(false);
        var secondHalf = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 12, "crane",
            Referee.Types.Stage.NormalSecondHalfPre, 3456, 0, 0, Referee.Types.Command.PrepareKickoffBlue)
        {
            BlueTeamOnPositiveHalf = true
        };
        await stack.RunComposeAsync(runner, CancellationToken.None, "up");

        if (change == "before-first-half")
            runner.EngineId = "B";
        if (change == "before-first-half" && expectedEngine is not null)
            await Assert.ThrowsAsync<InvalidOperationException>(() => udp.SendSimulatorControlAsync(firstHalfPacket, CancellationToken.None));
        else
            await udp.SendSimulatorControlAsync(firstHalfPacket, CancellationToken.None);

        if (change == "before-second-half")
            runner.EngineId = "B";
        if (change != "unchanged" && expectedEngine is not null)
            await Assert.ThrowsAsync<InvalidOperationException>(() => udp.PrepareSecondHalfAsync(secondHalf, CancellationToken.None));
        else
        {
            await udp.PrepareSecondHalfAsync(secondHalf, CancellationToken.None);
            await udp.PrepareSecondHalfAsync(secondHalf, CancellationToken.None);
        }

        Assert.Equal(expectedSends, runner.Placements.Count);
        if (expectedEngine is not null)
            Assert.All(runner.Placements, call => Assert.Equal("A", call.EngineId));
        if (expectedSends >= 1)
            Assert.Equal(Convert.ToBase64String(firstHalfPacket), runner.Placements[0].Payload);
        if (expectedSends == 2)
            Assert.Equal(Convert.ToBase64String(SimulatorKickoffFixture.CreateOwnHalfSetupCommand(true)), runner.Placements[1].Payload);
    }

    private sealed class PlacementComposeRunner : IComposeCommandRunner
    {
        internal string EngineId { get; set; } = "A";
        internal List<(string EngineId, string Payload)> Placements { get; } = [];

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Assert.Equal("fake-docker", executable);
            Assert.Equal(new[] { "--context", "desktop-linux" }, arguments.Take(2));
            var output = arguments.Skip(2).ToArray() switch
            {
                ["context", "inspect", "--format", _, "desktop-linux"] => "npipe:////./pipe/dockerDesktopLinuxEngine",
                ["info", "--format", _] => $"{EngineId}|linux|amd64|29.1.0|Docker Desktop",
                ["compose", "--project-name", "duck-match", "--file", "fixture.yml", "up"] => "",
                ["compose", "--project-name", "duck-match", "--file", "fixture.yml", "exec", "-T",
                    "development-udp-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
                    "--send-simulator-control", var datagram] => RecordPlacement(datagram),
                _ => throw new NotSupportedException("Unexpected Docker CLI command in the placement test.")
            };
            return Task.FromResult(new ComposeCommandResult(0, output, ""));
        }

        private string RecordPlacement(string datagram)
        {
            Placements.Add((EngineId, datagram));
            return "";
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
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

    private class KickoffTestClock : TimeProvider
    {
        public long Microseconds { get; set; }
        public override long TimestampFrequency => 1_000_000;
        public override long GetTimestamp() => Microseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Microseconds * 10);
    }

    private sealed class KickoffTimerRaceClock : KickoffTestClock
    {
        private Action? expireWait;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            expireWait = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public override DateTimeOffset GetUtcNow()
        {
            var observedAt = base.GetUtcNow();
            if (Microseconds == 9_999_999)
            {
                Microseconds = 10_000_000;
                expireWait!();
            }
            return observedAt;
        }
    }

    private sealed class DiagnosticControlClient(GameControllerContinuationState? state, IGameControllerControlClient inner)
        : IGameControllerControlClient
    {
        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(state);

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
            inner.SendContinueActionAsync(action, cancellationToken);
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
            var transferBase = FixedMatchDocker.FixedImages.Single(image => image.Service == "transfer-base");
            var response = JsonSerializer.Serialize(new
            {
                Id = imageId,
                RepoDigests = new[] { reference == transferBase.Reference
                    ? transferBase.PinnedReference : $"{repository}@sha256:{new string('e', 64)}" },
                Os = "linux",
                Architecture = "amd64",
                Descriptor = new { digest = reference == transferBase.Reference
                    ? transferBase.PlatformDigest : $"sha256:{new string('f', 64)}" },
            });
            return Task.FromResult(new ComposeCommandResult(0, response, ""));
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }
}
