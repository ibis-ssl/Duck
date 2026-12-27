using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Aspire.Hosting;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.DevelopmentUdpTransfer;
using Duck.Testing.RefereeDriver;
using Fizzy.McapSharp;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>Windows 開発試合の準備と開始条件、審判やトラッカーの観測、配置要求や診断結果の記録を検証します。</summary>
public sealed class WindowsDevelopmentMatchTests
{
    /// <summary>準備記録と現在の得点状態が一致する場合だけ既存の試合終了操作を使うことを確認します。</summary>
    [Theory]
    [InlineData("different_run", 0)]
    [InlineData("stale", 0)]
    [InlineData("mismatched_score", 0)]
    [InlineData("missing_offer", 0)]
    [InlineData("valid", 1)]
    public async Task ScoreVerificationHandoffUsesExistingEndGame(string scenario, int expectedSends)
    {
        var time = new KickoffTestClock { Microseconds = 10_000_000 };
        var now = time.GetUtcNow();
        const ulong stamp = 9_920_000;
        var udp = NormalSecondHalfStop(stamp, 10, 8, 400_000);
        var remaining = TimeSpan.FromMilliseconds(400);
        var continuation = EndGameContinuation(10, 8) with { StageTimeLeft = remaining };
        var prepared = new WindowsScoreVerificationHandoff("run", "commit", stamp - 1, stamp, udp.CommandCounter);
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_SECOND_HALF", remaining, BlueScore: 10, YellowScore: 8);
        var observation = new RefereeLifecycleObservation(1, udp, "Stop", "Stop", "NORMAL_SECOND_HALF",
            remaining, api, continuation);
        var control = new ComposeBoundaryControlClient(continuation);
        var evidence = new List<WindowsMatchGuardedSend>();

        if (scenario == "different_run")
            prepared = prepared with { RunId = "other" };
        if (scenario == "stale")
            now = now.AddSeconds(2);
        if (scenario == "mismatched_score")
            observation = observation with { ApiSnapshot = api with { BlueScore = 9 } };
        if (scenario == "missing_offer")
            observation = observation with { ApiContinuation = continuation with { ContinueActions = [] } };

        if (WindowsScoreVerification.CanContinue("run", "commit", stamp - 1, prepared, observation, now))
        {
            var referee = new QueueRefereeCommandSource(new List<string>(),
                NormalSecondHalfStop(stamp + 1, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 2, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 3, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 4, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 5, 10, 8, 400_000),
                NormalSecondHalfStop(stamp + 6, 10, 8, 400_000),
                PostGamePacket(stamp + 7, 10, 8), PostGamePacket(stamp + 8, 10, 8));
            var responses = new Queue<string>([
                LifecycleApiJson("NORMAL_SECOND_HALF", "0.4s", 10, 8),
                LifecycleApiJson("NORMAL_SECOND_HALF", "0.4s", 10, 8),
                LifecycleApiJson("NORMAL_SECOND_HALF", "0.4s", 10, 8),
                LifecycleApiJson("POST_GAME", "0s", 10, 8)
            ]);
            var lifecycle = new ComposeRefereeObservation(referee,
                CreateLifecycleClient(new List<string>(), responses, time), "ibis-yellow", timeProvider: time);
            var driver = new RefereeDriverFixture(new NoCommandSource(), new WindowsScoreVerificationControl(
                new RecordingGameControllerControlClient(control, new WindowsMatchStartDiagnostics(), evidence)), lifecycle);
            var result = await driver.ContinueMatchUntilPostGameAsync(udp, TimeSpan.FromSeconds(1),
                CancellationToken.None);
            WindowsScoreVerification.RequireTermination(udp, result, evidence, now);
        }

        Assert.Equal(expectedSends, control.Actions.Count);
        Assert.All(control.Actions, action => Assert.Equal(GameControllerContinueAction.EndGame, action));
    }

    /// <summary>送信直前に審判 UDP が古い場合は終了操作を送らないことを確認します。</summary>
    [Fact]
    public async Task ScoreVerificationStaleUdpAtSocketBoundarySendsNothing()
    {
        var stamp = (ulong)(DateTimeOffset.UtcNow.AddSeconds(-2).ToUnixTimeMilliseconds() * 1000);
        var udp = NormalSecondHalfStop(101, 10, 8, 400_000) with { PacketTimestamp = stamp };
        var remaining = TimeSpan.FromMilliseconds(400);
        var continuation = EndGameContinuation(10, 8) with { StageTimeLeft = remaining };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_SECOND_HALF", remaining, BlueScore: 10, YellowScore: 8);
        var observation = new RefereeLifecycleObservation(1, udp, "Stop", "Stop", "NORMAL_SECOND_HALF",
            remaining, api, continuation);
        var inner = new ComposeBoundaryControlClient(continuation);
        var control = new WindowsScoreVerificationControl(inner, token => WindowsScoreVerification.RecheckAsync(
            "run", "commit", stamp - 1, new("run", "commit", stamp - 1, stamp, udp.CommandCounter),
            _ => Task.FromResult<bool?>(false), _ => Task.FromResult(observation), token));
        Assert.False(await control.SendContinueActionAsync(GameControllerContinueAction.EndGame,
            _ => throw new InvalidOperationException("Stale UDP must prevent the product gate."), CancellationToken.None));
        Assert.Empty(inner.Actions);
    }

    /// <summary>送信直前に手動進行を確認できない場合は終了操作を送らないことを確認します。</summary>
    [Fact]
    public async Task ScoreVerificationRefusalAtSocketBoundarySendsNothing()
    {
        var inner = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var control = new WindowsScoreVerificationControl(inner, token => WindowsScoreVerification.RecheckAsync(
            "run", "commit", 100, new("run", "commit", 100, 101, 1), _ => Task.FromResult<bool?>(true),
            _ => throw new InvalidOperationException("No observation is allowed after autoContinue changed."), token));
        Assert.False(await control.SendContinueActionAsync(GameControllerContinueAction.EndGame,
            _ => throw new InvalidOperationException("The product gate must not run after refusal."), CancellationToken.None));
        Assert.Empty(inner.Actions);
    }

    /// <summary>得点終了の見送り段階を実際の送信数と照合し、通常結果と次の試行に影響しないことを確認します。</summary>
    [Theory]
    [InlineData("automatic", "initial_manual", "automatic", null)]
    [InlineData("stale", "score_sample", "udp_timestamp", 17)]
    [InlineData("counter", "score_sample", "udp_counter", 17)]
    [InlineData("api", "score_sample", "api_state", 17)]
    [InlineData("continuation", "score_sample", "continuation_state", 17)]
    [InlineData("offer_missing", "score_sample", "end_game_not_ready", 17)]
    [InlineData("observation_timeout", "score_sample", "deadline", null)]
    [InlineData("product_rejected", "product_recheck", "selected_score_changed", 18)]
    [InlineData("product_timeout", "product_recheck", "deadline", null)]
    [InlineData("final_unknown", "final_manual", "manual_unknown", 18)]
    [InlineData("pass", null, null, null)]
    public async Task ScoreGuardReportsOnlyTheRejectedBoundary(string scenario, string? stage, string? reason,
        int? sequence)
    {
        var stamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
        if (scenario == "stale") stamp -= 2_000_000;
        var remaining = TimeSpan.FromSeconds(45);
        var udp = NormalSecondHalfStop(3, 10, 8, 45_000_000) with { PacketTimestamp = stamp };
        var offers = EndGameContinuation(10, 8) with { StageTimeLeft = remaining };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop,
            "NORMAL_SECOND_HALF", remaining, BlueScore: 10, YellowScore: 8);
        var sample = new RefereeLifecycleObservation(17, udp, "Stop", "Stop", "NORMAL_SECOND_HALF", remaining, api,
            scenario == "offer_missing" ? offers with { ContinueActions = [] } : offers);
        if (scenario == "api") sample = sample with { ApiSnapshot = api with { BlueScore = 9 } };
        if (scenario == "continuation") sample = sample with { ApiContinuation = offers with { StageTimeLeft = null } };
        var inner = new ComposeBoundaryControlClient(offers);
        var trace = new WindowsScoreGuardTrace();
        var control = new WindowsScoreVerificationControl(inner, token => WindowsScoreVerification.RecheckAsync(
            "run", "commit", stamp - 1, new("run", "commit", stamp - 1, stamp, scenario == "counter" ? 4u : udp.CommandCounter),
            _ => Task.FromResult<bool?>(scenario == "automatic"), async ct =>
            {
                if (scenario == "observation_timeout") await Task.Delay(Timeout.Infinite, ct);
                return sample;
            }, token, trace), _ => Task.FromResult<bool?>(scenario == "final_unknown" ? null : false), trace);
        var sent = await control.SendContinueActionAsync(GameControllerContinueAction.EndGame, async ct =>
        {
            if (scenario == "product_timeout") await Task.Delay(Timeout.Infinite, ct);
            trace.ObserveProduct(scenario == "product_rejected" ? "selected_score_changed" : null, sample with { RequestSequence = 18 });
            return scenario != "product_rejected";
        }, CancellationToken.None);
        Assert.Equal(scenario == "pass", sent);
        Assert.Equal(sent ? 1 : 0, inner.Actions.Count);
        Assert.Throws<InvalidOperationException>(() => { _ = control.SendContinueActionAsync(
            GameControllerContinueAction.EndGame, _ => Task.FromResult(true), CancellationToken.None); });
        Assert.Equal(stage, trace.Rejection?.Stage);
        Assert.Equal(reason, trace.Rejection?.Reason);
        Assert.Equal((long?)sequence, trace.Rejection?.RequestSequence);
        if (trace.Rejection is { } rejection)
        {
            Assert.True(rejection.WindowElapsedMs >= 0);
            Assert.Equal(sequence.HasValue ? stamp : (ulong?)null, rejection.UdpTimestamp);
            Assert.Equal(sequence.HasValue ? scenario != "offer_missing" : (bool?)null, rejection.ReadyManualEndGame);
        }
        var result = WindowsDevelopmentMatch.SerializeMatchResult("{}", true, rejection: trace.Rejection);
        using var document = JsonDocument.Parse(result);
        Assert.Equal(!sent, document.RootElement.TryGetProperty("scoreGuardRejection", out _));
        Assert.Equal("{}", WindowsDevelopmentMatch.SerializeMatchResult("{}", false, rejection: trace.Rejection));
    }

    /// <summary>Engine ID が不一致または取得不能なら Compose を停止しないことを確認します。</summary>
    [Theory]
    [InlineData(0, "engine-id", true)]
    [InlineData(0, "substitute", false)]
    [InlineData(0, "", false)]
    [InlineData(1, "engine-id", false)]
    public async Task VerificationCleanupChecksActualEngineBeforeDown(int code, string id, bool shouldDown)
    {
        const string run = "verification-run";
        var stack = new ComposeSimulationStack(ComposeSimulationStackRegistration.RunProjectName(run, run),
            "fixture.compose.yaml", "docker", "desktop-linux", stackId: run, runId: run)
            { VerificationCleanupEngineId = "engine-id" };
        var runner = new CleanupBoundaryRunner(new(code, id, ""));
        var refusals = 0;
        if (shouldDown)
            await ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None, () => refusals++);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None, () => refusals++));
        Assert.Equal(new[] { "--context", "desktop-linux", "info", "--format", "{{.ID}}" }, runner.Calls[0]);
        Assert.Equal(shouldDown ? 1 : 0, runner.Calls.Count(args => args.Contains("down")));
        Assert.Equal(shouldDown ? 0 : 1, refusals);
        Assert.Equal(Launcher.VerificationEngineRefusedExitCode, AppHostTerminationState.VerificationEngineRefusedExitCode);
    }

    /// <summary>検証停止直前の Engine 照合失敗と Docker 停止自体の失敗を区別します。</summary>
    [Theory]
    [InlineData("success", false, 1)]
    [InlineData("second-info-throws", true, 0)]
    [InlineData("second-info-changed", true, 0)]
    [InlineData("final-endpoint-changed", true, 0)]
    [InlineData("final-info-throws", true, 0)]
    [InlineData("down-fails", false, 1)]
    [InlineData("down-throws", false, 1)]
    public async Task VerificationCleanupDistinguishesEngineRefusalFromDownFailure(string scenario, bool engineRefused, int downCount)
    {
        const string run = "verification-run";
        var stack = new ComposeSimulationStack(ComposeSimulationStackRegistration.RunProjectName(run, run),
            "fixture.compose.yaml", "docker", "desktop-linux", stackId: run, runId: run, windowsMatchEngineId: "engine-id")
            { VerificationCleanupEngineId = "engine-id" };
        var infoReads = 0;
        var runner = new CleanupBoundaryRunner(new(0, "engine-id", ""), args =>
        {
            if (args[2] == "info" && args[^1] == "{{.ID}}")
            {
                if (++infoReads == 2 && scenario == "second-info-throws")
                    throw new InvalidOperationException("second identity lookup failed");
                return infoReads == 2 && scenario == "second-info-changed" ? new(0, "other", "") : null;
            }
            if (args[2] == "info")
            {
                if (scenario == "final-info-throws")
                    throw new InvalidOperationException("final identity lookup failed");
                return new(0, "engine-id|linux|amd64|1|Docker Desktop", "");
            }
            if (args[2] == "context")
                return new(0, scenario == "final-endpoint-changed" ? "tcp://other:2375" :
                    "npipe:////./pipe/dockerDesktopLinuxEngine", "");
            if (args.Contains("down"))
            {
                if (scenario == "down-throws")
                    throw new InvalidOperationException("down threw");
                return scenario == "down-fails" ? new(15, "", "down failed") : new(0, "", "");
            }
            return null;
        });

        var exitCode = 0;
        var action = () => ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None,
            () => exitCode = AppHostTerminationState.VerificationEngineRefusedExitCode);
        if (scenario == "success")
            await action();
        else
            await Assert.ThrowsAnyAsync<InvalidOperationException>(action);
        Assert.Equal(engineRefused ? 42 : 0, exitCode);
        Assert.Equal(downCount, runner.Calls.Count(args => args.Contains("down")));
    }

    /// <summary>停止前の所有照合で、帰属が不明なコンテナまたはネットワークを拒否します。</summary>
    [Theory]
    [InlineData("owned", true)]
    [InlineData("other-run", false)]
    [InlineData("missing-labels", false)]
    [InlineData("inspect-error", false)]
    [InlineData("network-foreign", false)]
    public async Task VerificationCleanupRefusesUnownedComposeResources(string scenario, bool shouldDown)
    {
        const string run = "verification-run";
        var stack = new ComposeSimulationStack(ComposeSimulationStackRegistration.RunProjectName(run, run),
            "fixture.compose.yaml", "docker", "desktop-linux", stackId: run, runId: run)
            { VerificationCleanupEngineId = "engine-id" };
        var builder = Aspire.Hosting.DistributedApplication.CreateBuilder();
        _ = stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName, "cm4:locked", isOwner: true);
        var runner = new CleanupBoundaryRunner(new(0, "engine-id", ""), args =>
        {
            if (args[2] == "info") return null;
            if (args[2] == "ps")
            {
                Assert.Contains("--all", args);
                return new(0, "running-id\nstopped-id", "");
            }
            if (args[2] == "container")
            {
                var stopped = args[^1] == "stopped-id";
                if (stopped && scenario == "inspect-error") return new(1, "", "missing");
                return new(0, stopped && scenario == "missing-labels" ? "null" :
                    JsonSerializer.Serialize(Labels(stopped && scenario == "other-run" ? "other" : run)), "");
            }
            if (args[2] == "network" && args[3] == "ls") return new(0, "network-id", "");
            if (args[2] == "network") return new(0, JsonSerializer.Serialize(new
            {
                Name = stack.NetworkName,
                Labels = Labels(run),
                Containers = new Dictionary<string, object> { [scenario == "network-foreign" ? "foreign" : "running-id"] = new { } },
            }), "");
            return new(0, "", "");
        });
        if (shouldDown)
            await ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, ["--rmi", "local"], CancellationToken.None);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None));
        var changes = runner.Calls.Where(args => args.Contains("down")).ToArray();
        Assert.Equal(shouldDown ? 1 : 0, changes.Length);
        if (shouldDown)
        {
            Assert.DoesNotContain("--rmi", changes[0]);
            Assert.DoesNotContain("--volumes", changes[0]);
            Assert.Contains("--remove-orphans=false", changes[0]);
            Assert.DoesNotContain("--remove-orphans", changes[0]);
        }

        Dictionary<string, string> Labels(string ownerRun) => new()
        {
            ["duck.aspire.run"] = ownerRun, ["duck.aspire.stack"] = run, ["duck.aspire.owner"] = "duck-apphost",
            ["com.docker.compose.project"] = stack.ProjectName, ["com.docker.compose.service"] = ComposeSimulationStack.OwnerServiceName,
            ["duck.aspire.resource"] = "compose-cm4-sim", ["com.docker.compose.network"] = "duck-simulation",
        };
    }

    /// <summary>標準の Compose 停止で従来の孤立コンテナ削除を維持します。</summary>
    [Fact]
    public async Task StandardCleanupRetainsOrphanRemoval()
    {
        var stack = new ComposeSimulationStack("standard", "fixture.compose.yaml", "docker");
        var runner = new CleanupBoundaryRunner(new(0, "", ""));
        await ComposeSimulationStackOwner.RunCleanupCommandAsync(stack, runner, [], CancellationToken.None);
        var args = Assert.Single(runner.Calls);
        Assert.Contains("--remove-orphans", args);
        Assert.DoesNotContain("--remove-orphans=false", args);
    }

    /// <summary>Docker を呼ばずに Compose 停止の照会と変更を記録するテストランナーです。</summary>
    private sealed class CleanupBoundaryRunner(ComposeCommandResult info, Func<string[], ComposeCommandResult?>? read = null) : IComposeCommandRunner
    {
        /// <summary>実行を要求された Docker 引数を順番に保持します。</summary>
        public List<string[]> Calls { get; } = [];

        /// <summary>模擬照会と停止要求を受け取り、シナリオに応じた応答を返します。</summary>
        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            Calls.Add(arguments.ToArray());
            return Task.FromResult(read?.Invoke(arguments.ToArray()) ?? (arguments.Contains("info") ? info : new ComposeCommandResult(0, "", "")));
        }

        /// <summary>停止テストではログ購読を要求しないことを確認します。</summary>
        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }

    /// <summary>製品側で終了条件を照合した後に手動進行を再確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerificationReadsManualModeAgainAfterProductValidation(bool changesToAutomatic)
    {
        var inner = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var automatic = false;
        var reads = 0;
        var control = new WindowsScoreVerificationControl(inner, _ => Task.FromResult(!automatic), _ =>
        {
            reads++;
            return Task.FromResult<bool?>(automatic);
        });
        var sent = await control.SendContinueActionAsync(GameControllerContinueAction.EndGame, _ =>
        {
            automatic = changesToAutomatic;
            return Task.FromResult(true);
        }, CancellationToken.None);
        Assert.Equal(1, reads);
        Assert.Equal(!changesToAutomatic, sent);
        Assert.Equal(changesToAutomatic ? 0 : 1, inner.Actions.Count);
    }

    /// <summary>得点のみの検証では終了後通信を未確認として結果に記録します。</summary>
    [Fact]
    public void ScoreOnlyResultMarksPostGameTransportUnverified()
    {
        var result = new { status = "passed", finalTransport = (object?)null };
        using var score = JsonDocument.Parse(WindowsDevelopmentMatch.SerializeMatchResult(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)), true, 9750000));
        Assert.Equal("score_only", score.RootElement.GetProperty("verificationScope").GetString());
        Assert.Equal("not_verified", score.RootElement.GetProperty("postGameTransport").GetString());
        Assert.True(score.RootElement.GetProperty("cleanupEvidenceRequired").GetBoolean());
        Assert.Equal(9750000UL, score.RootElement.GetProperty("scoreVerificationBaselinePacketTimestamp").GetUInt64());
        Assert.False(score.RootElement.TryGetProperty("finalTransport", out _));
        using var standard = JsonDocument.Parse(WindowsDevelopmentMatch.SerializeMatchResult(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)), false));
        Assert.True(standard.RootElement.TryGetProperty("finalTransport", out _));
        Assert.False(standard.RootElement.TryGetProperty("verificationScope", out _));
    }

    /// <summary>得点のみでも新しい POST_GAME と確定した送信一件を要求します。</summary>
    [Theory]
    [InlineData("fresh")]
    [InlineData("older")]
    [InlineData("stale")]
    [InlineData("missing")]
    [InlineData("not-post-game")]
    [InlineData("wrong-cause")]
    [InlineData("zero-sends")]
    [InlineData("two-sends")]
    [InlineData("unknown-send")]
    public void ScoreOnlyRequiresNewPostGameAndExactlyOneKnownSend(string scenario)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(10);
        var before = NormalSecondHalfStop(9_750_000, 10, 8, 400_000);
        ulong? stamp = scenario switch
        {
            "older" => before.PacketTimestamp,
            "stale" => 8_000_000UL,
            "missing" => null,
            _ => 9_900_000UL,
        };
        if (scenario == "stale")
            before = before with { PacketTimestamp = 7_900_000 };
        var last = before with { Stage = scenario == "not-post-game" ? before.Stage : Referee.Types.Stage.PostGame,
            PacketTimestamp = stamp };
        var termination = new RefereeMatchTerminationResult(RefereeMatchTerminationKind.PostGame, last,
            scenario == "wrong-cause" ? RefereeMatchTerminationCause.ClockExpiry : RefereeMatchTerminationCause.ScoreDifference);
        var send = new WindowsMatchGuardedSend("END_GAME", "send_completed_locally", now);
        WindowsMatchGuardedSend[] actions = scenario switch
        {
            "zero-sends" => [],
            "two-sends" => [send, send],
            "unknown-send" => [send, send with { LocalSendOutcome = "send_failed_outcome_unknown" }],
            _ => [send],
        };
        if (scenario == "fresh")
            WindowsScoreVerification.RequireTermination(before, termination, actions, now);
        else
            Assert.Throws<InvalidDataException>(() => WindowsScoreVerification.RequireTermination(before, termination, actions, now));
    }

    /// <summary>得点終了判定の失敗と、終了後通信へ移行してからの失敗を結果 JSON・主録画・ログで区別します。</summary>
    [Theory]
    [InlineData(false, false, "verification_score_termination")]
    [InlineData(true, false, "post_game_transport")]
    [InlineData(true, true, "post_game_transport")]
    public async Task ScoreVerificationRecordsTheActualFailureStage(bool scoreValid, bool communicationSucceeds, string expectedStage)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(10);
        var before = NormalSecondHalfStop(9_750_000, 10, 8, 400_000);
        var last = before with { Stage = Referee.Types.Stage.PostGame, PacketTimestamp = 9_900_000 };
        var termination = new RefereeMatchTerminationResult(RefereeMatchTerminationKind.PostGame, last,
            RefereeMatchTerminationCause.ScoreDifference);
        WindowsMatchGuardedSend[] sends = scoreValid ? [new("END_GAME", "send_completed_locally", now)] : [];
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var stage = "verification_score_termination";
        var observed = false;
        var error = await Record.ExceptionAsync(async () =>
        {
            WindowsScoreVerification.RequireTermination(before, termination, sends, now);
            await WindowsDevelopmentMatch.RunPostGameTransportAsync(value => stage = value, () =>
            {
                observed = true;
                return communicationSucceeds ? Task.CompletedTask : Task.FromException(new IOException("Crane fixture failed."));
            });
        });
        Assert.Equal(scoreValid, observed);
        Assert.Equal(communicationSucceeds, error is null);
        var status = error is null ? "passed" : WindowsDevelopmentMatch.ClassifyFailureOutcome(stage, error);
        if (error is not null)
        {
            WindowsDevelopmentMatch.LogFailureStage(stage, error, logger);
            Assert.Equal("transport_failed", status);
            Assert.Contains(logger.Entries, entry => entry == $"Windows development match failed during {expectedStage}.");
        }
        else
            Assert.Empty(logger.Entries);
        Assert.Equal(expectedStage, stage);

        var directory = Directory.CreateTempSubdirectory("duck-score-stage");
        try
        {
            var resultPath = Path.Combine(directory.FullName, WindowsMatchResult.FileName(true));
            var failed = false;
            var stopped = false;
            await WindowsDevelopmentMatch.PersistResultAndStopAsync(resultPath, status,
                () => WindowsDevelopmentMatch.SerializeMatchResult(JsonSerializer.Serialize(new { status, stage }), true,
                    baselinePacketTimestamp: before.PacketTimestamp, verifyPostGameTransport: true,
                    passed: communicationSucceeds, scoreHandoffAccepted: true),
                new { }, logger, () => failed = true, () => stopped = true);
            Assert.Equal(!communicationSucceeds, failed);
            Assert.True(stopped);
            using var stored = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            Assert.Equal(expectedStage, stored.RootElement.GetProperty("stage").GetString());
            Assert.Equal(communicationSucceeds ? "verified" : "not_verified", stored.RootElement.GetProperty("postGameTransport").GetString());

            var capture = Path.Combine(directory.FullName, "capture.jsonl");
            await File.WriteAllLinesAsync(capture,
            [
                JsonSerializer.Serialize(new { kind = "observer_started", utc = now }),
                JsonSerializer.Serialize(new { kind = "observer_stopped", utc = now.AddSeconds(1), allReceived = true }),
            ]);
            var archive = new WindowsMatchMcapArchiveEvidence { VerifyScore = true };
            archive.RecordOutcome(status, stage, now);
            var mcap = Path.Combine(directory.FullName, "match.mcap");
            WindowsMatchMcapArchive.Write(directory.FullName, capture, mcap, archive);
            var reader = new McapReaderFactory(mcap);
            var row = Assert.Single(reader.ReadMessages(new McapMessageFilter { Topic = "/duck/match/loop_diagnostic" }));
            using var recorded = JsonDocument.Parse(row.Data);
            Assert.Equal(expectedStage, recorded.RootElement.GetProperty("stage").GetString());
            Assert.Equal(status, recorded.RootElement.GetProperty("matchOutcome").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>場外や二度触りに対する正式な配置条件が揃ったときだけ指定位置へボールだけを一度送信し、送信完了と失敗を区別して記録することを確認します。</summary>
    [Theory]
    [InlineData("official", true)]
    [InlineData("official_nonzero_score", true)]
    [InlineData("goal_line_corner", true)]
    [InlineData("goal_line_goal_kick", true)]
    [InlineData("goal_line_other_assigned_team", true)]
    [InlineData("goal_line_team_mismatch", false)]
    [InlineData("goal_line_scored_goal", false)]
    [InlineData("goal_line_type_mismatch", false)]
    [InlineData("goal_line_old_episode", false)]
    [InlineData("goal_line_penalty", false)]
    [InlineData("goal_line_other_match", false)]
    [InlineData("goal_line_wrong_restart_team", false)]
    [InlineData("goal_line_missing_location", false)]
    [InlineData("goal_line_position_mismatch", false)]
    [InlineData("same_episode_new_udp", true)]
    [InlineData("mismatched_touch_line_type", false)]
    [InlineData("double_touch", true)]
    [InlineData("double_touch_send_failure", true)]
    [InlineData("double_touch_docker_exec_failure", true)]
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
        var blueScore = scenario == "official_nonzero_score" ? 3u : 0u;
        var yellowScore = scenario == "official_nonzero_score" ? 2u : 0u;
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 2,
            "Crane", Referee.Types.Stage.NormalFirstHalf, 200, BlueScore: blueScore, YellowScore: yellowScore,
            BlueTeamName: "TIGERs", SourceIdentifier: "gc",
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true);
        var udp = initial with
        {
            Command = Referee.Types.Command.BallPlacementYellow, CommandCounter = 3, PacketTimestamp = 210,
            NextCommand = Referee.Types.Command.DirectFreeYellow, DesignatedPositionX = 1000, DesignatedPositionY = 2000,
            OfficialPlacementEventId = "out-1",
        };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
            Stage: half, NextCommand: "DIRECT", NextCommandForTeam: "YELLOW", BlueScore: blueScore, YellowScore: yellowScore,
            PlacementX: 1, PlacementY: 2, CommandForTeam: "YELLOW", PhaseForTeam: "YELLOW",
            BlueTeamName: "TIGERs", YellowTeamName: "Crane");
        var current = new GameControllerContinuationState("BallPlacement", "BallPlacement", half, null, [],
            "DIRECT", "YELLOW", blueScore, yellowScore, 1, 2);
        if (scenario is "interference_appended" or "earlier_episode_with_interference" or
            "too_fast_in_stop_appended" or "earlier_episode_with_too_fast_in_stop" or "mismatched_touch_line_type")
        {
            var referee = new Referee { Command = udp.Command, NextCommand = udp.NextCommand!.Value };
            var touchLine = new GameEvent { Id = "out-1", BallLeftFieldTouchLine = new() { ByTeam = Team.Blue } };
            if (scenario == "mismatched_touch_line_type")
                touchLine.Type = GameEvent.Types.Type.PlacementFailed;
            referee.GameEvents.Add(touchLine);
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
        if (scenario.StartsWith("goal_line_", StringComparison.Ordinal))
        {
            var isGoalKick = scenario == "goal_line_goal_kick";
            var referee = new Referee
            {
                Command = udp.Command,
                NextCommand = scenario switch
                {
                    "goal_line_penalty" => Referee.Types.Command.PreparePenaltyYellow,
                    "goal_line_wrong_restart_team" => Referee.Types.Command.DirectFreeBlue,
                    _ => udp.NextCommand!.Value,
                },
            };
            referee.GameEvents.Add(scenario == "goal_line_scored_goal"
                ? new GameEvent { Id = "goal-1", Type = GameEvent.Types.Type.Goal, Goal = new() { ByTeam = Team.Blue } }
                : new GameEvent
                {
                    Id = "goal-out-1",
                    Type = scenario == "goal_line_type_mismatch" ? GameEvent.Types.Type.Goal : GameEvent.Types.Type.BallLeftFieldGoalLine,
                    BallLeftFieldGoalLine = new()
                    {
                        ByTeam = Team.Blue,
                        Location = scenario == "goal_line_missing_location" ? null : new() { X = isGoalKick ? -6.1f : 6.1f, Y = 2 },
                    },
                });
            if (scenario == "goal_line_old_episode")
                referee.GameEvents.Add(new GameEvent { PlacementFailed = new() { ByTeam = Team.Yellow } });

            // Different official GC fixtures for a corner and a goal kick, both distinct from the raw exit point.
            var officialX = isGoalKick ? -5f : 5.8f;
            udp = udp with
            {
                OfficialPlacementEventId = UdpRefereeCommandSource.GetOfficialPlacementEventId(referee),
                NextCommand = referee.NextCommand,
                DesignatedPositionX = officialX * 1000,
                DesignatedPositionY = 4300,
                SourceIdentifier = scenario == "goal_line_other_match" ? "other-gc" : udp.SourceIdentifier,
                Command = scenario == "goal_line_other_assigned_team" ? Referee.Types.Command.BallPlacementBlue : udp.Command,
            };
            var assignedTeam = scenario is "goal_line_other_assigned_team" or "goal_line_team_mismatch" ? "BLUE" : "YELLOW";
            api = api with { PlacementX = officialX, PlacementY = 4.3f, CommandForTeam = assignedTeam, PhaseForTeam = assignedTeam };
            current = current with { PlacementX = officialX, PlacementY = scenario == "goal_line_position_mismatch" ? 3 : 4.3f };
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
        var dockerExecFails = scenario == "double_touch_docker_exec_failure";
        var sendStartedAtUtc = DateTimeOffset.Parse("2026-12-11T12:00:00.1234567+00:00");
        var sendReturnedAtUtc = DateTimeOffset.Parse("2026-12-11T12:00:00.2234567+00:00");
        var archiveEvidence = new WindowsMatchMcapArchiveEvidence();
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
                if (sendFails)
                    return Task.FromException<SimulatorControlSendEvidence>(
                        new SocketException((int)SocketError.MessageSize));
                if (dockerExecFails)
                    return Task.FromResult(new SimulatorControlSendEvidence(
                        "local_send_not_confirmed", null, null, null, null)
                    {
                        DockerExitCode = 23,
                        DockerStandardError = "docker exec failed token=private-value",
                    });
                return Task.FromResult(new SimulatorControlSendEvidence(
                    "local_send_completed", sendStartedAtUtc, sendReturnedAtUtc, payload.Length, null));
            }, "run-test", logger, archiveEvidence);
        if (sendFails)
            await Assert.ThrowsAsync<SocketException>(() => placement.ObserveAsync(sample, CancellationToken.None));
        else if (dockerExecFails)
            await Assert.ThrowsAsync<InvalidOperationException>(() => placement.ObserveAsync(sample, CancellationToken.None));
        else
            await placement.ObserveAsync(sample, CancellationToken.None);
        if (scenario is "same_episode_new_udp" or "goal_line_corner" or "goal_line_goal_kick")
        {
            // The second observation could send again if episode deduplication were absent.
            latest = sample with { RequestSequence = 4, Udp = udp with { PacketTimestamp = 225 } };
            await placement.ObserveAsync(sample with
            {
                RequestSequence = 3, Udp = udp with { PacketTimestamp = 220 },
            }, CancellationToken.None);
        }
        else
        {
            await placement.ObserveAsync(sample with
            {
                RequestSequence = 2, Udp = udp with { PacketTimestamp = 220, CommandCounter = 4 },
            }, CancellationToken.None);
        }

        if (!expected)
        {
            Assert.Empty(sent);
            Assert.Empty(logger.Entries);
            Assert.Empty(archiveEvidence.Snapshot().PlacementSends);
            return;
        }

        var command = SimulatorCommand.Parser.ParseFrom(Assert.Single(sent));
        Assert.Empty(command.Control.TeleportRobot);
        var expectedPosition = scenario switch
        {
            "goal_line_corner" or "goal_line_other_assigned_team" => (5.8f, 4.3f),
            "goal_line_goal_kick" => (-5f, 4.3f),
            _ => (1f, 2f),
        };
        Assert.Equal(
            sendFails || dockerExecFails
                ? $"WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND run=run-test episode={udp.OfficialPlacementEventId} counter=3 team={api.PhaseForTeam} x_m={expectedPosition.Item1} y_m={expectedPosition.Item2} send_started_at_utc=(null) send_returned_at_utc=(null) sent_bytes=(null) docker_exit={(dockerExecFails ? "23" : "(null)")} stderr_present={dockerExecFails} result=local_send_not_confirmed evidence=none effect=unconfirmed"
                : $"WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND run=run-test episode={udp.OfficialPlacementEventId} counter=3 team={api.PhaseForTeam} x_m={expectedPosition.Item1} y_m={expectedPosition.Item2} send_started_at_utc={sendStartedAtUtc:O} send_returned_at_utc={sendReturnedAtUtc:O} sent_bytes={sent[0].Length} docker_exit=(null) stderr_present=False result=local_send_completed evidence=udp_socket_send effect=unconfirmed",
            Assert.Single(logger.Entries));
        if (dockerExecFails)
            Assert.DoesNotContain("private-value", Assert.Single(logger.Entries));
        Assert.Equal(expectedPosition, (command.Control.TeleportBall.X, command.Control.TeleportBall.Y));
        Assert.Equal(0, command.Control.TeleportBall.Vx);
        Assert.Equal(0, command.Control.TeleportBall.Vy);
        var recorded = Assert.Single(archiveEvidence.Snapshot().PlacementSends);
        Assert.Equal(udp.OfficialPlacementEventId, recorded.Episode);
        Assert.Equal(3u, recorded.Counter);
        Assert.Equal(api.PhaseForTeam, recorded.Team);
        Assert.Equal(expectedPosition.Item1, recorded.XMetres);
        Assert.Equal(expectedPosition.Item2, recorded.YMetres);
        Assert.Equal(sendFails || dockerExecFails ? "local_send_not_confirmed" : "local_send_completed", recorded.Result);
        Assert.Equal(sendFails || dockerExecFails ? null : (DateTimeOffset?)sendReturnedAtUtc, recorded.SendCompletedAtUtc);
    }

    /// <summary>後半の独立した二つの場外で同じチームが指定されても、それぞれの位置へボールだけを一度ずつ送ることを確認します。</summary>
    [Fact]
    public async Task StandardWindowsOutPlacementSendsOnceForEachSeparateOutAssignedToSameTeam()
    {
        // 旧版 1b0e84c6 の同一試行から正式な青配置 #34・#38 を抜粋する。
        // WebSocket の応答は保存されていないため、GC の状態履歴を使って模擬する。
        var cases = new[]
        {
            (Counter: 34u, IssuedAt: 1_797_541_050_479_548UL, LeftUs: 8_785_457, Left: "8.785457s",
                XMillimetres: 2814.802f, YMillimetres: 2800f, XMetres: 2.814802f, YMetres: 2.8f),
            (Counter: 38u, IssuedAt: 1_797_541_062_756_683UL, LeftUs: 870_099, Left: "0.870099s",
                XMillimetres: -1479.9814f, YMillimetres: -2800f, XMetres: -1.4799814f, YMetres: -2.8f),
        };
        var packet = new Referee
        {
            Command = Referee.Types.Command.BallPlacementBlue, NextCommand = Referee.Types.Command.DirectFreeBlue,
            Stage = Referee.Types.Stage.NormalSecondHalf, SourceIdentifier = "same-gc",
            Blue = new() { Name = "Blue", Score = 1 }, Yellow = new() { Name = "crane", Score = 0 },
        };
        var clock = new KickoffTestClock { Microseconds = 10_000_000 };
        var apiSeed = string.Empty;
        const string noActions = """{"gcState":{"continueActions":[]}}""";
        using var source = new UdpRefereeCommandSource(new PlacementPackets(packet), true, clock);
        var api = new GameControllerStateClient(new Uri("ws://gc/api/control"),
            (_, _) => Task.FromResult<WebSocket>(new LifecycleFramesWebSocket([apiSeed, noActions])), timeProvider: clock);
        var reader = new ComposeRefereeObservation(source, api, "crane", timeProvider: clock);
        var archive = new WindowsMatchMcapArchiveEvidence();
        var sent = new List<SimulatorCommand>();
        WindowsOfficialOutPlacement? placement = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var bluePlacement = new { type = "BALL_PLACEMENT", forTeam = "BLUE" };

        foreach (var row in cases)
        {
            packet.CommandCounter = row.Counter;
            packet.CommandTimestamp = packet.PacketTimestamp = row.IssuedAt;
            packet.StageTimeLeft = row.LeftUs;
            packet.DesignatedPosition = new() { X = row.XMillimetres, Y = row.YMillimetres };
            packet.GameEvents.Clear();
            packet.GameEvents.Add(new GameEvent
            {
                Id = $"out-{row.Counter}", Type = GameEvent.Types.Type.BallLeftFieldTouchLine,
                BallLeftFieldTouchLine = new() { ByTeam = Team.Yellow },
            });
            apiSeed = JsonSerializer.Serialize(new
            {
                matchState = new
                {
                    command = bluePlacement, gameState = bluePlacement, stage = "NORMAL_SECOND_HALF",
                    stageTimeLeft = row.Left, teamState = new
                    {
                        BLUE = new { name = "Blue", goals = 1 }, YELLOW = new { name = "crane", goals = 0 },
                    },
                    nextCommand = new { type = "DIRECT", forTeam = "BLUE" },
                    placementPos = new { x = row.XMetres, y = row.YMetres },
                },
            });
            var observation = await reader.WaitForNextAsync(0, timeout.Token);
            placement ??= new WindowsOfficialOutPlacement(observation.Udp, _ => Task.FromResult("owned"),
                ct => api.ReadContinuationStateAsync(ct), reader.WaitForNextAsync,
                (_, bytes, _) =>
                {
                    sent.Add(SimulatorCommand.Parser.ParseFrom(bytes));
                    var now = clock.GetUtcNow();
                    return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed", now, now, bytes.Length, null));
                }, "historical-separate-outs", new RecordingLogger<WindowsOfficialOutPlacement>(), archive);
            await placement.ObserveAsync(observation, timeout.Token);
        }

        Assert.All(sent, command => Assert.Empty(command.Control.TeleportRobot));
        Assert.Equal(cases.Select(row => (row.XMetres, row.YMetres)),
            sent.Select(command => (command.Control.TeleportBall.X, command.Control.TeleportBall.Y)));
        Assert.Equal(new[] { ("out-34", 34u, "BLUE"), ("out-38", 38u, "BLUE") },
            archive.Snapshot().PlacementSends.Select(record => (record.Episode, record.Counter, record.Team)));
    }

    /// <summary>ループバックで受け取ったデータが送信内容と一致し、送信バイト数と順序の正しい開始・完了時刻が UTC で記録されることを確認します。</summary>
    [Fact]
    public async Task SimulatorControlSendEvidenceBracketsTheDatagramDeliveredToTheSocket()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
        byte[] payload = [1, 2, 3, 4];

        var sendTask = SimulatorControlDatagramSender.SendAsync(payload, endpoint, timeout.Token);
        var received = await receiver.ReceiveAsync(timeout.Token);
        var evidence = await sendTask;

        Assert.Equal("local_send_completed", evidence.Result);
        Assert.Equal(payload, received.Buffer);
        Assert.Equal(payload.Length, evidence.SentBytes);
        Assert.True(evidence.SendStartedAtUtc <= evidence.SendReturnedAtUtc);
        Assert.Equal(TimeSpan.Zero, evidence.SendStartedAtUtc!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, evidence.SendReturnedAtUtc!.Value.Offset);
        Assert.Null(evidence.ErrorType);
    }

    /// <summary>大きすぎる UDP データを送ると、ソケットの送信例外が呼び出し側まで伝わることを確認します。</summary>
    [Fact]
    public async Task SimulatorControlDatagramSenderRethrowsSocketSendFailure()
    {
        var oversizedDatagram = new byte[65_508];

        await Assert.ThrowsAsync<SocketException>(() => SimulatorControlDatagramSender.SendAsync(
            oversizedDatagram, new IPEndPoint(IPAddress.Loopback, 10300)));
    }

    /// <summary>Docker が正常終了すれば、補足情報が空または壊れていてもローカル送信完了とし、未確認の時刻や送信量は補わないことを確認します。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("{")]
    public void SuccessfulDockerExitContinuesWithoutUsableOptionalEvidence(string stdout)
    {
        var evidence = WindowsDevelopmentMatch.ResolveSimulatorControlSendResult(
            new ComposeCommandResult(0, stdout, "non-authoritative diagnostic"), 4);

        Assert.Equal("local_send_completed", evidence.Result);
        Assert.Null(evidence.SendStartedAtUtc);
        Assert.Null(evidence.SendReturnedAtUtc);
        Assert.Null(evidence.SentBytes);
        Assert.Equal(0, evidence.DockerExitCode);
        Assert.Equal("non-authoritative diagnostic", evidence.DockerStandardError);
    }

    /// <summary>Docker の正常終了と矛盾する送信結果や不正な補足情報があっても、完了の判定を維持して時刻と送信量は採用しないことを確認します。</summary>
    [Fact]
    public void SuccessfulDockerExitIgnoresContradictoryOrInvalidEvidence()
    {
        var utcStart = DateTimeOffset.Parse("2026-12-11T12:00:00.1234567+00:00");
        var utcReturn = DateTimeOffset.Parse("2026-12-11T12:00:00.2234567+00:00");
        var invalid = new[]
        {
            new SimulatorControlSendEvidence("local_send_failed", utcStart, utcReturn, null, "SocketException"),
            new SimulatorControlSendEvidence("local_send_completed", utcStart, utcReturn, 3, null),
            new SimulatorControlSendEvidence("local_send_completed", utcReturn, utcStart, 4, null),
            new SimulatorControlSendEvidence("local_send_completed", utcStart.ToOffset(TimeSpan.FromHours(1)), utcReturn.ToOffset(TimeSpan.FromHours(1)), 4, null),
            new SimulatorControlSendEvidence("local_send_completed", null, utcReturn, 4, null),
        };

        foreach (var item in invalid)
        {
            var stdout = JsonSerializer.Serialize(item, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var evidence = WindowsDevelopmentMatch.ResolveSimulatorControlSendResult(
                new ComposeCommandResult(0, stdout, ""), 4);

            Assert.Equal("local_send_completed", evidence.Result);
            Assert.Null(evidence.SendStartedAtUtc);
            Assert.Null(evidence.SendReturnedAtUtc);
            Assert.Null(evidence.SentBytes);
        }
    }

    /// <summary>Docker が正常終了し、送信時間帯が UTC で送信量も一致するときは、補足情報をそのまま読み取ることを確認します。</summary>
    [Fact]
    public void SuccessfulDockerExitAcceptsEvidenceOnlyForUtcWindowAndExactPayloadSize()
    {
        var expected = new SimulatorControlSendEvidence("local_send_completed",
            DateTimeOffset.Parse("2026-12-11T12:00:00.1234567+00:00"),
            DateTimeOffset.Parse("2026-12-11T12:00:00.2234567+00:00"), 4, null)
        {
            DockerExitCode = 0,
            DockerStandardError = "",
        };
        var stdout = JsonSerializer.Serialize(expected, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var actual = WindowsDevelopmentMatch.ResolveSimulatorControlSendResult(
            new ComposeCommandResult(0, stdout, ""), 4);

        Assert.Equal(expected, actual);
    }

    /// <summary>Docker の実行が失敗した場合は実際の終了値と標準エラーを残し、UDP 送信を完了扱いしないことを確認します。</summary>
    [Theory]
    [InlineData(23, "")]
    [InlineData(23, "{")]
    [InlineData(125, "{\"result\":\"local_send_completed\",\"sendStartedAtUtc\":\"2026-12-11T12:00:00+00:00\",\"sendReturnedAtUtc\":\"2026-12-11T12:00:01+00:00\",\"sentBytes\":4}")]
    public void FailedDockerExecPreservesActualExitAndStderrWithoutUdpEvidence(int exitCode, string stdout)
    {
        var evidence = WindowsDevelopmentMatch.ResolveSimulatorControlSendResult(
            new ComposeCommandResult(exitCode, stdout, "container disappeared\n"), 4);

        Assert.Equal("local_send_not_confirmed", evidence.Result);
        Assert.Null(evidence.SendStartedAtUtc);
        Assert.Null(evidence.SendReturnedAtUtc);
        Assert.Null(evidence.SentBytes);
        Assert.Equal(exitCode, evidence.DockerExitCode);
        Assert.Equal("container disappeared\n", evidence.DockerStandardError);
        var exception = WindowsDevelopmentMatchInputs.CreateDockerFailureException(
            "exec", evidence.DockerExitCode!.Value, evidence.DockerStandardError);
        Assert.Equal($"Docker exec failed ({exitCode}): container disappeared", exception.Message);
    }

    /// <summary>送信記録の書き出しに失敗しても、送信済みの結果を変えずに例外を抑えることを確認します。</summary>
    [Fact]
    public void EvidenceOutputFailureDoesNotChangeTheCompletedSendResult()
    {
        var evidence = new SimulatorControlSendEvidence("local_send_completed",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 4, null);

        var exception = Record.Exception(() => SimulatorControlDatagramSender.WriteEvidenceBestEffort(
            new FailingTextWriter(), evidence));

        Assert.Null(exception);
        Assert.Equal("local_send_completed", evidence.Result);
    }

    /// <summary>他の配信元、送信元の不一致やフレーム欠落を読み飛ばし、ibis の有効なフレームを取得することを確認します。</summary>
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

    /// <summary>別の配信元のフレームを読み飛ばした後も同じ期限で受信を待ち、キャンセルを呼び出し側へ伝えることを確認します。</summary>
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

    /// <summary>受信と同時にキャンセルされた場合は、ibis の有効なフレームが返っても採用しないことを確認します。</summary>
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

    /// <summary>Vision ビューアーが試合のネットワーク名前空間を共有し、専用のループバック接続先と読み取り専用設定で構成されることを確認します。</summary>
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

    /// <summary>同じ試合ネットワークで標準と隔離の審判入力だけを切り替え、座標の出力先とAI無効を維持する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PassiveMatchTrackersUseSeparateOutputsWithoutTakingOverRefereeing(bool recordErForceRefereeEvents)
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var stack = new ComposeSimulationStack("match-trackers", Path.Combine(Path.GetTempPath(), "tracker-compose.yml"),
            "docker", WindowsDevelopmentMatchInputs.DockerContext);
        stack.AddService(builder, "cm4-sim", ComposeSimulationStack.OwnerServiceName, "cm4:test", isOwner: true);
        WindowsDevelopmentMatchInputs.AddPassiveTrackers(stack, builder, AppContext.BaseDirectory,
            recordErForceRefereeEvents);

        var tigers = Assert.Single(stack.Services, item => item.ServiceName == "tracker-tigers");
        var erForce = Assert.Single(stack.Services, item => item.ServiceName == "tracker-erforce");
        Assert.Equal("tigersmannheim/sumatra:latest", tigers.Image);
        Assert.Equal("roboticserlangen/autoref:2025.1.0", erForce.Image);
        Assert.True(tigers.SharesOwnerNamespace);
        Assert.True(erForce.SharesOwnerNamespace);
        var manifest = stack.RenderYaml();
        Assert.Contains("224.5.23.2:11011", manifest, StringComparison.Ordinal);
        Assert.Contains("11012", manifest, StringComparison.Ordinal);
        Assert.Equal(new[] { "--vision-port", "10020", "--tracker-port", "11012", "--gc-port", recordErForceRefereeEvents ? "11003" : "11033" }, erForce.Command);
        Assert.DoesNotContain("--aiBlue", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("--aiYellow", manifest, StringComparison.Ordinal);
    }

    /// <summary>標準試合かどうかで青と黄の開始時の陣地を入れ替え、固定したチーム名を設定しても元の入力を書き換えないことを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsMatchFixtureSelectsInitialSidesWithoutChangingSource(bool standardMatch)
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-match-sides-");
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        var source = Path.Combine(root, "state-store-initial.json.stream");
        var original = File.ReadAllBytes(source);
        try
        {
            var mounts = WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane",
                reverseInitialSides: standardMatch);
            var stateMount = Assert.Single(mounts, mount => mount.Target == "/tmp/state-store.json.stream");
            using var state = JsonDocument.Parse(File.ReadAllBytes(stateMount.Source));
            var teams = state.RootElement.GetProperty("state").GetProperty("teamState");
            Assert.Equal(standardMatch, teams.GetProperty("BLUE").GetProperty("onPositiveHalf").GetBoolean());
            Assert.Equal(!standardMatch, teams.GetProperty("YELLOW").GetProperty("onPositiveHalf").GetBoolean());
            Assert.Equal("Blue", teams.GetProperty("BLUE").GetProperty("name").GetString());
            Assert.Equal("crane", teams.GetProperty("YELLOW").GetProperty("name").GetString());
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        finally { output.Delete(recursive: true); }
    }

    /// <summary>審判 API の読み取り後に UDP の状態を取り直すこと。</summary>
    [Fact]
    public async Task ComposeObservationReadsUdpAgainAfterControllerApi()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            new(Referee.Types.Command.Stop, 10, "ibis-yellow", Referee.Types.Stage.NormalSecondHalf, 100,
                BlueScore: 10, YellowScore: 8, StageTimeLeftMicroseconds: 500_000,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true),
            new(Referee.Types.Command.Stop, 11, "ibis-yellow", Referee.Types.Stage.NormalSecondHalf, 101,
                BlueScore: 9, YellowScore: 8, StageTimeLeftMicroseconds: 400_000,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true));
        const string staleApiJson = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_SECOND_HALF","stageTimeLeft":"0s","teamState":{"BLUE":{"goals":10},"YELLOW":{"goals":8}}},"gcState":{"continueActions":[{"type":"END_GAME","forTeam":"UNKNOWN","state":"READY_MANUAL","continuationIssues":[]}]}}""";
        const string freshApiJson = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_SECOND_HALF","stageTimeLeft":"0s","teamState":{"BLUE":{"goals":9},"YELLOW":{"goals":8}}},"gcState":{"continueActions":[{"type":"END_GAME","forTeam":"UNKNOWN","state":"READY_MANUAL","continuationIssues":[]}]}}""";
        var apiResponses = new Queue<string>([staleApiJson, freshApiJson]);
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"), (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            calls.Add("api");
            return Task.FromResult<WebSocket>(new LifecycleWebSocket(apiResponses.Dequeue()));
        });
        var source = new ComposeRefereeObservation(referee, client, "ibis-yellow", requireFreshPacketTimestamp: true);

        var observation = await source.WaitForNextAsync(0, CancellationToken.None);

        Assert.Equal(["udp:100", "api", "udp:101", "api"], calls);
        Assert.Equal((ulong)101, observation.Udp.PacketTimestamp);
        Assert.Equal((uint)9, observation.Udp.BlueScore);
        Assert.Equal((uint)8, observation.ApiSnapshot?.YellowScore);
        Assert.Equal((uint)9, observation.ApiSnapshot?.BlueScore);
        Assert.True(observation.ApiParsedAtTimestamp >= observation.UdpReceivedAtTimestamp);
        Assert.True(observation.RequiresFreshPacketTimestamp);
    }

    /// <summary>同一または遅延した UDP パケットでは観測番号を進めないこと。</summary>
    [Theory]
    [InlineData(100ul)]
    [InlineData(99ul)]
    public async Task ComposeObservationRejectsRepeatedOrDelayedUdpPacketInsteadOfAdvancingSequence(
        ulong secondTimestamp)
    {
        var calls = new List<string>();
        var repeated = NormalSecondHalfStop(100, 10, 8, 500_000);
        var later = NormalSecondHalfStop(secondTimestamp, 10, 8, 500_000);
        var referee = new QueueRefereeCommandSource(calls, repeated, later);
        var client = CreateLifecycleClient(calls,
            new Queue<string>([LifecycleApiJson("NORMAL_SECOND_HALF", "1s", 10, 8)]));
        var source = new ComposeRefereeObservation(referee, client, "ibis-yellow", requireFreshPacketTimestamp: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => source.WaitForNextAsync(0, timeout.Token));

        Assert.Equal(["udp:100", "api", $"udp:{secondTimestamp}"], calls);
    }

    /// <summary>受信時刻が前回より新しくても、期限を過ぎた UDP の観測を拒否すること。</summary>
    [Fact]
    public async Task ComposeObservationRejectsIncreasingButExpiredUdpReceiveEvidence()
    {
        var calls = new List<string>();
        var time = new ManualDeadlineClock();
        time.Advance(TimeSpan.FromSeconds(6));
        var first = NormalSecondHalfStop(100, 10, 8, 500_000) with { ReceivedAtTimestamp = 0 };
        var second = NormalSecondHalfStop(101, 10, 8, 400_000) with
        {
            ReceivedAtTimestamp = TimeSpan.FromMilliseconds(500).Ticks,
        };
        Assert.True(second.ReceivedAtTimestamp > first.ReceivedAtTimestamp);
        Assert.All(new[] { first, second }, packet =>
            Assert.True(time.GetElapsedTime(packet.ReceivedAtTimestamp!.Value) >
                ServiceReceiveDiagnostics.FreshnessWindow));
        using var completion = new CancellationTokenSource();
        var referee = new QueueRefereeCommandSource(calls, first, second) { CancelOnDrain = completion };
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add("api");
                return Task.FromResult<WebSocket>(new LifecycleWebSocket(
                    LifecycleApiJson("NORMAL_SECOND_HALF", "1s", 10, 8)));
            }, timeProvider: time);
        var source = new ComposeRefereeObservation(referee, client, "ibis-yellow", timeProvider: time,
            requireFreshPacketTimestamp: false);
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => source.WaitForNextAsync(0, completion.Token).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(completion.IsCancellationRequested);
            Assert.Equal(["udp:100", "udp:101"], calls);
        }
        finally
        {
            completion.Cancel();
        }
    }

    /// <summary>試合状態と続行候補の解析時刻をフレーム別に保持すること。</summary>
    [Fact]
    public async Task LifecycleReadRetainsSeparateFrameTimestampsForMatchAndContinuation()
    {
        var time = new ManualDeadlineClock();
        const string continuationFrame = """{"gcState":{"continueActions":[{"type":"END_GAME","forTeam":"UNKNOWN","state":"READY_MANUAL","continuationIssues":[]}]}}""";
        const string matchFrame = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_SECOND_HALF","stageTimeLeft":"1s","teamState":{"BLUE":{"goals":10},"YELLOW":{"goals":8}}}}""";
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"),
            (_, token) => Task.FromResult<WebSocket>(new LifecycleFramesWebSocket(
                [continuationFrame, matchFrame], frame =>
                {
                    if (frame == 1)
                        time.Advance(TimeSpan.FromSeconds(2));
                })),
            new GameControllerStateReadOptions { Timeout = TimeSpan.FromSeconds(3) }, time);

        var state = await client.ReadLifecycleStateAsync(CancellationToken.None);

        Assert.NotNull(state);
        Assert.True(state.HasFrameTimestamps);
        Assert.Equal(0, state.ContinuationParsedAtTimestamp);
        Assert.Equal(TimeSpan.FromSeconds(2).Ticks, state.MatchStateParsedAtTimestamp);
        Assert.True(state.ContinuationParsedAtTimestamp < state.MatchStateParsedAtTimestamp);
    }

    /// <summary>UDP 受信後の API 読み取りが時間切れなら、待機前の候補を使わないこと。</summary>
    [Fact]
    public async Task ComposeObservationDiscardsPreWaitApiCandidateWhenPostUdpApiReadTimesOut()
    {
        var calls = new List<string>();
        var time = new ManualDeadlineClock();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, 10, 8, 500_000), NormalSecondHalfStop(101, 10, 8, 400_000));
        const string apiJson = """{"matchState":{"command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP"},"stage":"NORMAL_SECOND_HALF","stageTimeLeft":"1s","teamState":{"BLUE":{"goals":10},"YELLOW":{"goals":8}}},"gcState":{"continueActions":[{"type":"END_GAME","forTeam":"UNKNOWN","state":"READY_MANUAL","continuationIssues":[]}]}}""";
        var reads = 0;
        var client = new GameControllerStateClient(new Uri("ws://game-controller:8082/api/control"), (_, token) =>
        {
            calls.Add("api");
            if (++reads == 2)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                token.ThrowIfCancellationRequested();
            }
            return Task.FromResult<WebSocket>(new LifecycleWebSocket(apiJson));
        }, new GameControllerStateReadOptions { Timeout = TimeSpan.FromSeconds(1) }, time);
        var source = new ComposeRefereeObservation(referee, client, "ibis-yellow", timeProvider: time,
            requireFreshPacketTimestamp: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => source.WaitForNextAsync(0, timeout.Token));

        Assert.Equal(["udp:100", "api", "udp:101", "api"], calls);
    }

    /// <summary>得点が欠けていても時計満了が確認でき、終了操作を選べる場合は送信すること。</summary>
    [Fact]
    public async Task ComposeObservationSendsClockExpiryWhenScoresAreMissingButEndGameIsReady()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, null, null, 0), NormalSecondHalfStop(101, null, null, 0),
            NormalSecondHalfStop(102, null, null, 0), NormalSecondHalfStop(103, null, null, 0),
            NormalSecondHalfStop(104, null, null, 0), NormalSecondHalfStop(105, null, null, 0),
            PostGamePacket(106, 10, 8), PostGamePacket(107, 10, 8));
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("POST_GAME", "0s", 10, 8),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow", requireFreshPacketTimestamp: false);
        var continuation = EndGameContinuation(blueScore: null, yellowScore: null);
        var control = new ComposeBoundaryControlClient(continuation);
        var fixture = new RefereeDriverFixture(
            new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(RefereeMatchTerminationCause.ClockExpiry, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
        Assert.Equal(8, calls.Count(call => call == "api"));
    }

    /// <summary>時計満了で送信した後は、新たに届いた一致する試合終了だけを確定すること。</summary>
    [Theory]
    [InlineData(null, null, "POST_GAME", 107, "ibis-yellow", true)]
    [InlineData(10u, 10u, "POST_GAME", 107, "ibis-yellow", true)]
    [InlineData(null, null, "POST_GAME", 105, "ibis-yellow", false)]
    [InlineData(null, null, "NORMAL_SECOND_HALF", 107, "ibis-yellow", false)]
    [InlineData(10u, 9u, "POST_GAME", 107, "ibis-yellow", false)]
    [InlineData(null, null, "POST_GAME", 107, "other-team", false)]
    public async Task ComposeObservationConfirmsSentClockExpiryOnlyWithFreshMatchingPostGame(
        uint? udpBlue, uint? apiBlue, string apiStage, ulong timestamp, string team, bool success)
    {
        var calls = new List<string>();
        var postGame = udpBlue is { } score ? PostGamePacket(timestamp, score, 8) : PostGameWithoutScores(timestamp);
        postGame = postGame with { YellowTeamName = team };
        var nextPostGame = postGame with
        {
            PacketTimestamp = timestamp + 1,
            CommandCounter = checked((uint)(timestamp + 1)),
        };
        var lastPrePostGamePacket = timestamp == 105 ? 110ul : 105ul;
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, null, null, 0), NormalSecondHalfStop(101, null, null, 0),
            NormalSecondHalfStop(102, null, null, 0), NormalSecondHalfStop(103, null, null, 0),
            NormalSecondHalfStop(104, null, null, 0), NormalSecondHalfStop(lastPrePostGamePacket, null, null, 0),
            postGame, nextPostGame);
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson(apiStage, "0s", apiBlue, apiBlue.HasValue ? 8u : null),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow", requireFreshPacketTimestamp: false);
        var control = new ComposeBoundaryControlClient(EndGameContinuation(null, null));
        var fixture = new RefereeDriverFixture(new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow",
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 99),
            TimeSpan.FromMilliseconds(500), CancellationToken.None);

        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(success ? RefereeMatchTerminationCause.ClockExpiry : RefereeMatchTerminationCause.MaximumDuration,
            result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
        Assert.Equal(8, calls.Count(call => call == "api"));
        if (success)
            Assert.Equal(timestamp + 1, result.LastSnapshot.PacketTimestamp);
    }

    /// <summary>終了指令の送信前に試合終了を受理するには得点が必要なこと。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposeObservationRequiresScoresForPostGameBeforeSendingEndGame(bool hasScores)
    {
        var calls = new List<string>();
        using var completion = new CancellationTokenSource();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, null, null, 400_000), NormalSecondHalfStop(101, null, null, 400_000),
            hasScores ? PostGamePacket(102, 10, 8) : PostGameWithoutScores(102),
            hasScores ? PostGamePacket(103, 10, 8) : PostGameWithoutScores(103)) { CancelOnDrain = completion };
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("POST_GAME", "0s", hasScores ? 10u : null, hasScores ? 8u : null),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow", requireFreshPacketTimestamp: false);
        var control = new ComposeBoundaryControlClient(EndGameContinuation(null, null));
        var fixture = new RefereeDriverFixture(new NoCommandSource(), control, observations);

        try
        {
            var termination = fixture.ContinueMatchUntilPostGameAsync(
                new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                    PacketTimestamp: 99), TimeSpan.FromMinutes(1), completion.Token);
            if (hasScores)
            {
                var result = await termination.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(result.IsSuccess);
                Assert.Equal(RefereeMatchTerminationCause.Unknown, result.Cause);
                Assert.Equal(103ul, result.LastSnapshot.PacketTimestamp);
                Assert.False(completion.IsCancellationRequested);
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => termination.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.True(completion.IsCancellationRequested);
            }

            Assert.Equal(["udp:100", "api", "udp:101", "api", "udp:102", "api", "udp:103", "api"], calls);
            Assert.Empty(control.Actions);
            Assert.False(control.ValidatedAfterInitialOutput);
        }
        finally
        {
            completion.Cancel();
        }
    }

    /// <summary>送信直前の再判定で得点のない試合終了を受理しないこと。</summary>
    [Fact]
    public async Task ComposeObservationDoesNotAcceptScorelessPostGameAtPreSendBoundary()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, null, null, 0), NormalSecondHalfStop(101, null, null, 0),
            NormalSecondHalfStop(102, null, null, 0), NormalSecondHalfStop(103, null, null, 0),
            PostGameWithoutScores(104), PostGameWithoutScores(105),
            PostGameWithoutScores(106), PostGameWithoutScores(107));
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", null, null),
            LifecycleApiJson("POST_GAME", "0s", null, null),
            LifecycleApiJson("POST_GAME", "0s", null, null),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow", requireFreshPacketTimestamp: false);
        var control = new ComposeBoundaryControlClient(EndGameContinuation(null, null));
        var fixture = new RefereeDriverFixture(new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromMilliseconds(300), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
    }

    /// <summary>UDP に残り時間がある場合、API の丸めた 0 を時計満了としないこと。</summary>
    [Fact]
    public async Task ComposeObservationDoesNotTreatRoundedZeroAsClockExpiryWhenUdpHasTimeLeft()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, 10, 8, 400_000), NormalSecondHalfStop(101, 10, 8, 400_000),
            NormalSecondHalfStop(102, 10, 8, 400_000), NormalSecondHalfStop(103, 10, 8, 400_000),
            NormalSecondHalfStop(104, 10, 8, 400_000), NormalSecondHalfStop(105, 10, 8, 400_000),
            PostGamePacket(106, 10, 8), PostGamePacket(107, 10, 8));
        var apiResponses = new Queue<string>([
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", 10, 8),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", 10, 8),
            LifecycleApiJson("NORMAL_SECOND_HALF", "0s", 10, 8),
            LifecycleApiJson("POST_GAME", "0s", 10, 8),
        ]);
        var client = CreateLifecycleClient(calls, apiResponses);
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow", requireFreshPacketTimestamp: false);
        var control = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var fixture = new RefereeDriverFixture(
            new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(RefereeMatchTerminationCause.ScoreDifference, result.Cause);
        Assert.Equal([GameControllerContinueAction.EndGame], control.Actions);
        Assert.True(control.ValidatedAfterInitialOutput);
    }

    /// <summary>時計満了時の得点欠落の例外を、得点の不一致に適用しないこと。</summary>
    [Fact]
    public async Task ComposeObservationDoesNotUseClockExceptionToBypassPresentScoreMismatch()
    {
        var calls = new List<string>();
        var referee = new QueueRefereeCommandSource(calls,
            NormalSecondHalfStop(100, 9, 8, 0), NormalSecondHalfStop(101, 9, 8, 0));
        var client = CreateLifecycleClient(calls,
            new Queue<string>([LifecycleApiJson("NORMAL_SECOND_HALF", "0s", 10, 8)]));
        var observations = new ComposeRefereeObservation(referee, client, "ibis-yellow", requireFreshPacketTimestamp: false);
        var control = new ComposeBoundaryControlClient(EndGameContinuation(10, 8));
        var fixture = new RefereeDriverFixture(
            new NoCommandSource(), control, observations);

        var result = await fixture.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 9, YellowTeamName: "ibis-yellow", Stage: Referee.Types.Stage.NormalSecondHalf,
                PacketTimestamp: 99), TimeSpan.FromMilliseconds(250), CancellationToken.None);

        Assert.Equal(RefereeMatchTerminationCause.MaximumDuration, result.Cause);
        Assert.Empty(control.Actions);
        Assert.False(control.ValidatedAfterInitialOutput);
    }

    /// <summary>ランチャーの指定を環境変数から読み、Game Controller に渡す通常戦の設定と実時間上限に反映することを確認します。</summary>
    [Theory]
    [InlineData("--play-match", 45, 2, 300)]
    [InlineData("--play-match --half-seconds 148 --half-time-seconds 4", 148, 4, 300)]
    [InlineData("--play-match --half-seconds 148 --half-time-seconds 5", 148, 5, 1800)]
    [InlineData("--play-match --half-seconds 149 --half-time-seconds 0", 149, 0, 1800)]
    [InlineData("--play-match --half-seconds 300 --half-time-seconds 0", 300, 0, 1800)]
    [InlineData("--windows-match-diagnostic --half-seconds 60", 60, 2, 300)]
    public async Task WindowsTimingReachesGameController(string args, int half, int pause, int limit)
    {
        var options = Launcher.Options.Parse(args.Split(' '));
        var environment = new Dictionary<string, string?>();
        options.SetMatchTiming(environment);
        var prefix = "DUCK_TIMING_" + Guid.NewGuid().ToString("N") + "_";
        using var configuration = new ConfigurationManager();
        try
        {
            foreach (var (key, value) in environment)
                Environment.SetEnvironmentVariable(prefix + key, value);
            configuration.AddEnvironmentVariables(prefix);
            await AppHostYaml.ConfigureAsync(configuration);
        }
        finally
        {
            foreach (var key in environment.Keys)
                Environment.SetEnvironmentVariable(prefix + key, null);
        }
        var timing = WindowsDevelopmentMatchInputs.ReadTiming(configuration);
        Assert.Equal((half, pause, TimeSpan.FromSeconds(limit)), timing);
        Assert.Equal("00:05:00", configuration["MatchController:MaximumDuration"]);
        var record = Launcher.BuildStartupModeLines(options, "session", "test", "run", DateTime.UtcNow, "commit");
        Assert.Contains($"match_half_seconds={half}", record);
        Assert.Contains($"match_half_time_seconds={pause}", record);
        Assert.Contains($"match_maximum_duration_seconds={limit}", record);

        var output = Directory.CreateTempSubdirectory();
        try
        {
            var mounts = WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, Path.Combine(AppContext.BaseDirectory, "Fixtures", "match"),
                "crane", timing.HalfSeconds, halfTimeSeconds: timing.HalfTimeSeconds);
            var mount = Assert.Single(mounts, candidate => candidate.Target == "/config/ssl-game-controller.yaml");
            Assert.True(mount.ReadOnly);
            var game = File.ReadAllText(mount.Source).ReplaceLineEndings("\n");
            Assert.Contains($"  normal:\n    half-duration: {half}s\n    half-time-duration: {pause}s", game);
            Assert.Contains("  overtime:\n    half-duration: 30s\n    half-time-duration: 2s", game);
        }
        finally { output.Delete(true); }

        var clock = new ManualDeadlineClock();
        var running = clock.GetTimestamp();
        clock.Advance(TimeSpan.FromSeconds(20));
        var deadline = new RefereeMatchDeadline(clock, running, timing.MaximumDuration);
        Assert.Equal(TimeSpan.FromSeconds(limit - 20), deadline.Remaining);
        clock.Advance(TimeSpan.FromSeconds(limit - 20));
        Assert.Equal(TimeSpan.Zero, deadline.Remaining);

        var calls = new List<string>();
        var observations = new ComposeRefereeObservation(new QueueRefereeCommandSource(calls),
            CreateLifecycleClient(calls, new Queue<string>()), "ibis-yellow", requireFreshPacketTimestamp: false);
        var driver = new RefereeDriverFixture(new NoCommandSource(), new ComposeBoundaryControlClient(EndGameContinuation(null, null)), observations);
        var result = await driver.ContinueMatchUntilPostGameAsync(new(Referee.Types.Command.NormalStart, 9),
            timing.MaximumDuration, CancellationToken.None, null, null, deadline);
        Assert.Equal(RefereeMatchTerminationKind.MaximumTimeReached, result.Kind);
        Assert.Empty(calls);
    }

    /// <summary>各半の秒数を通常戦の設定の複製にだけ反映し、延長戦と元ファイルを維持し、上限超過を拒否することを確認します。</summary>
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
            Assert.Throws<ArgumentOutOfRangeException>(() => WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane", 301));
        }
        finally { output.Delete(recursive: true); }
    }

    /// <summary>ER-Force の全判定が記録専用となり、既存の審判設定と原本が変わらないことを確認する。</summary>
    [Fact]
    public void WindowsMatchErForceEventsAreLoggedWithoutChangingExistingGameControllerPolicy()
    {
        var output = Directory.CreateTempSubdirectory("duck-windows-erforce-");
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        var originalPath = Path.Combine(root, "engine-config-initial.json");
        var original = File.ReadAllBytes(originalPath);
        try
        {
            WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane");
            var generated = Path.Combine(output.FullName, "match-engine.json");
            Assert.Equal(original, File.ReadAllBytes(generated));
            WindowsDevelopmentMatchInputs.PrepareFixture(output.FullName, root, "crane",
                recordErForceRefereeEvents: true);
            using var config = JsonDocument.Parse(File.ReadAllBytes(generated));
            Assert.False(config.RootElement.GetProperty("autoContinue").GetBoolean());
            Assert.False(config.RootElement.TryGetProperty("gameEventBehavior", out _));
            var autoRefs = config.RootElement.GetProperty("autoRefConfigs");
            var observer = Assert.Single(autoRefs.EnumerateObject());
            Assert.Equal("ER-Force", observer.Name);
            var behaviors = observer.Value.GetProperty("gameEventBehavior");
            var eventTypes = GameEvent.Descriptor.FindFieldByName("type").EnumType.Values;
            Assert.Equal(eventTypes.Count, behaviors.EnumerateObject().Count());
            foreach (var eventType in eventTypes)
                Assert.Equal("BEHAVIOR_LOG", behaviors.GetProperty(eventType.Name).GetString());
            Assert.Equal(original, File.ReadAllBytes(originalPath));
        }
        finally { output.Delete(recursive: true); }
    }

    private const string SimulatorReference = "ghcr.io/ibis-ssl/framework-simulatorcli:a52b6bd";
    private const string SimulatorDefaultImageId = "sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79";
    private const string SimulatorPlatformImageId = "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554";

    /// <summary>指定した観測を順に返し、全件を返した後の次の要求で待機する試験用の入力。</summary>
    private sealed class QueueRefereeCommandSource(List<string> calls, params RefereeCommandSnapshot[] snapshots)
        : IRefereeCommandSource
    {
        private readonly Queue<RefereeCommandSnapshot> remaining = new(snapshots);
        /// <summary>全件を返した後の次の要求で取り消す対象。既定値の null では外部からの取り消しを待つ。</summary>
        public CancellationTokenSource? CancelOnDrain { get; init; }

        /// <summary>次の観測を返す。残りがなければ設定された対象を取り消し、要求の取り消しを待つ。</summary>
        public async ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (remaining.Count == 0)
            {
                CancelOnDrain?.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            var snapshot = remaining.Dequeue();
            calls.Add($"udp:{snapshot.PacketTimestamp}");
            return snapshot;
        }
    }

    /// <summary>審判 API の応答と時刻を差し替えられる試験用クライアントを作ります。</summary>
    private static GameControllerStateClient CreateLifecycleClient(List<string> calls, Queue<string> apiResponses, TimeProvider? time = null)
    {
        var readCount = 0;
        string? currentResponse = null;
        return new(new Uri("ws://game-controller:8082/api/control"), (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            calls.Add("api");
            if (readCount++ % 2 == 0 && apiResponses.TryDequeue(out var nextResponse))
                currentResponse = nextResponse;
            if (currentResponse is null)
                throw new InvalidOperationException("A lifecycle API response must be configured before it is read.");
            return Task.FromResult<WebSocket>(new LifecycleWebSocket(currentResponse));
        }, timeProvider: time);
    }

    private static RefereeCommandSnapshot NormalSecondHalfStop(
        ulong timestamp, uint? blueScore, uint? yellowScore, long stageTimeLeftMicroseconds) =>
        new(Referee.Types.Command.Stop, checked((uint)timestamp), "ibis-yellow",
            Referee.Types.Stage.NormalSecondHalf, timestamp,
            blueScore ?? 0, yellowScore ?? 0, StageTimeLeftMicroseconds: stageTimeLeftMicroseconds,
            HasBlueTeamInfo: blueScore.HasValue, HasYellowTeamInfo: yellowScore.HasValue,
            HasBlueScore: blueScore.HasValue, HasYellowScore: yellowScore.HasValue);

    private static RefereeCommandSnapshot PostGamePacket(ulong timestamp, uint blueScore, uint yellowScore) =>
        new(Referee.Types.Command.Stop, checked((uint)timestamp), "ibis-yellow",
            Referee.Types.Stage.PostGame, timestamp, blueScore, yellowScore,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true);

    private static RefereeCommandSnapshot PostGameWithoutScores(ulong timestamp) =>
        new(Referee.Types.Command.Stop, checked((uint)timestamp), "ibis-yellow",
            Referee.Types.Stage.PostGame, timestamp);

    private static string LifecycleApiJson(string stage, string stageTimeLeft, uint? blueScore, uint? yellowScore)
    {
        var matchState = new Dictionary<string, object?>
        {
            ["command"] = new { type = "STOP", forTeam = "UNKNOWN" },
            ["gameState"] = new { type = "STOP" },
            ["stage"] = stage,
            ["stageTimeLeft"] = stageTimeLeft,
        };
        if (blueScore.HasValue || yellowScore.HasValue)
        {
            var teamState = new Dictionary<string, object>();
            if (blueScore is { } blue)
                teamState["BLUE"] = new { goals = blue };
            if (yellowScore is { } yellow)
                teamState["YELLOW"] = new { goals = yellow };
            matchState["teamState"] = teamState;
        }
        else
        {
            matchState["teamState"] = new
            {
                BLUE = new { goals = (uint?)null },
                YELLOW = new { goals = (uint?)null },
            };
        }

        return JsonSerializer.Serialize(new
        {
            matchState,
            gcState = new
            {
                continueActions = new[]
                {
                    new { type = "END_GAME", forTeam = "UNKNOWN", state = "READY_MANUAL", continuationIssues = Array.Empty<string>() },
                },
            },
        });
    }

    private static GameControllerContinuationState EndGameContinuation(uint? blueScore, uint? yellowScore) =>
        new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
            [new("END_GAME", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)],
            BlueScore: blueScore, YellowScore: yellowScore);

    private sealed class ComposeBoundaryControlClient(GameControllerContinuationState continuation)
        : IGameControllerControlClient
    {
        public List<GameControllerContinueAction> Actions { get; } = [];
        public bool ValidatedAfterInitialOutput { get; private set; }

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<GameControllerContinuationState?>(continuation);
        }

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(action);
            return Task.CompletedTask;
        }

        public async Task<bool> SendContinueActionAsync(
            GameControllerContinueAction action,
            Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
            CancellationToken cancellationToken)
        {
            ValidatedAfterInitialOutput = true;
            if (!await validateAfterInitialOutput(cancellationToken))
                return false;
            Actions.Add(action);
            return true;
        }
    }

    private sealed class NoCommandSource : IRefereeCommandSource
    {
        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter, CancellationToken cancellationToken) =>
            ValueTask.FromException<RefereeCommandSnapshot>(new InvalidOperationException("Unused by lifecycle fixture."));
    }

    private sealed class PlacementPackets(Referee packet) : IRefereePacketReceiver
    {
        /// <summary>同一指令で時刻だけ進めた審判パケットを再現する。</summary>
        public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken)
        {
            packet.PacketTimestamp++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(packet.ToByteArray());
        }
    }

    /// <summary>得点確定後の中央戻しと次の正式な場外配置を、UDP と GC 応答を使って独立に検証します。</summary>
    [Theory]
    [InlineData("blue_halt", true, true)]
    [InlineData("blue_halt", false, false)]
    [InlineData("blue_halt", true, true, false)]
    [InlineData("blue_halt", false, false, false)]
    [InlineData("second_half", true, true)]
    [InlineData("second_half", false, false, false)]
    [InlineData("yellow_stop", true, true)]
    [InlineData("official_instead", true, false)]
    [InlineData("no_score", true, false)]
    [InlineData("wrong_restart", true, false)]
    [InlineData("missing_x", true, false)]
    [InlineData("other_position", true, false)]
    [InlineData("different_source", true, false)]
    [InlineData("counter_changed", true, false)]
    [InlineData("ready", true, false)]
    [InlineData("not_distance", true, false)]
    [InlineData("no_time", true, false)]
    [InlineData("multiple_goals", true, false)]
    [InlineData("score_edit", true, true)]
    [InlineData("offered_placement", true, false)]
    [InlineData("end_game", true, false)]
    public async Task GoalCenterDoesNotOverrideOfficialPlacement(string scenario, bool center, bool expectCenter, bool official = true)
    {
        using var configuration = new ConfigurationManager();
        configuration.AddCommandLine(
            [$"--{AppHostYaml.GoalCenterPlacementKey}={center}", $"--{AppHostYaml.OfficialBallPlacementKey}={official}"]);
        await AppHostYaml.ConfigureAsync(configuration);
        var secondHalf = scenario == "second_half";
        var clock = new KickoffTestClock { Microseconds = 10_000_000 };
        var packet = new Referee
        {
            Stage = secondHalf ? Referee.Types.Stage.NormalSecondHalf : Referee.Types.Stage.NormalFirstHalf,
            StageTimeLeft = 5_000_000,
            SourceIdentifier = "gc", Command = Referee.Types.Command.NormalStart, CommandCounter = 4,
            PacketTimestamp = 9_000_000, CommandTimestamp = 8_000_000,
            Blue = new() { Name = "Blue", Score = 0 }, Yellow = new() { Name = "Crane", Score = 0 },
        };
        using var source = new UdpRefereeCommandSource(new PlacementPackets(packet), true, clock);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var initial = await source.WaitForChangeAsync(null, token);
        var restart = scenario is "yellow_stop" or "wrong_restart" ? "BLUE" : "YELLOW";
        const string blocked = "Ball is 4.5 m (>1.00 m) away from placement pos";
        var actionState = "BLOCKED";
        var api = new GameControllerStateClient(new Uri("ws://gc/api/control"),
            (_, _) => Task.FromResult<WebSocket>(new LifecycleWebSocket(State())), timeProvider: clock);
        var reader = new ComposeRefereeObservation(source, api, "Crane", timeProvider: clock);
        var archive = new WindowsMatchMcapArchiveEvidence();
        var sent = new List<SimulatorCommand>();
        var placement = new WindowsOfficialOutPlacement(initial, _ => Task.FromResult("startup-transfer-id"),
            ct => api.ReadContinuationStateAsync(ct), reader.WaitForNextAsync, (id, bytes, _) =>
            {
                Assert.Equal("startup-transfer-id", id);
                sent.Add(SimulatorCommand.Parser.ParseFrom(bytes));
                return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed", clock.GetUtcNow(), clock.GetUtcNow(), bytes.Length, null));
            }, "test", new RecordingLogger<WindowsOfficialOutPlacement>(), archive,
            WindowsDevelopmentMatchInputs.ReadGoalCenterPlacement(configuration, true) ? new WindowsGoalCenter(initial) : null,
            WindowsDevelopmentMatchInputs.ReadOfficialBallPlacement(configuration, true));

        // 既存試走の GC 履歴では無得点の HALT の途中で得点が確定し、次の STOP で中央待ちになった。
        if (scenario == "blue_halt")
            await Observe(Referee.Types.Command.Halt, 5);
        if (scenario == "yellow_stop") packet.Yellow.Score++;
        else if (scenario != "no_score") packet.Blue.Score++;
        if (scenario == "multiple_goals") packet.Blue.Score++;
        if (scenario == "no_time") packet.StageTimeLeft = 0;
        packet.DesignatedPosition = new() { X = 0, Y = 0 };
        packet.NextCommand = restart == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow;
        if (scenario == "blue_halt")
            await Observe(Referee.Types.Command.Halt, 5);
        await Observe(Referee.Types.Command.Stop, 6);
        Assert.Empty(sent);
        if (scenario == "missing_x") packet.DesignatedPosition.ClearX();
        if (scenario == "different_source") packet.SourceIdentifier = "other";
        if (scenario == "ready") actionState = "READY_AUTO";
        if (scenario != "official_instead")
        {
            await Observe(Referee.Types.Command.Stop, scenario == "counter_changed" ? 7u : 6u);
            await Observe(Referee.Types.Command.Stop, scenario == "counter_changed" ? 7u : 6u);
        }
        if (scenario == "score_edit")
        {
            packet.Blue.Score++;
            await Observe(Referee.Types.Command.Stop, 6);
            await Observe(Referee.Types.Command.Stop, 6);
        }
        packet.SourceIdentifier = "gc";
        packet.StageTimeLeft = 5_000_000;
        packet.DesignatedPosition = new() { X = -4300, Y = -2800 };
        packet.NextCommand = Referee.Types.Command.DirectFreeBlue;
        packet.GameEvents.Add(new GameEvent { Id = "next-out", Type = GameEvent.Types.Type.BallLeftFieldGoalLine,
            BallLeftFieldGoalLine = new() { ByTeam = Team.Yellow, Location = new() { X = -4500, Y = -2800 } } });
        await Observe(Referee.Types.Command.BallPlacementBlue, 8);
        await Observe(Referee.Types.Command.BallPlacementBlue, 8);

        var expected = new List<(string Team, float X, float Y)>();
        if (expectCenter) expected.Add(("GOAL_CENTER", 0, 0));
        if (official) expected.Add(("BLUE", -4.3f, -2.8f));
        Assert.Equal(expected, archive.Snapshot().PlacementSends.Select(r => (r.Team, (float)r.XMetres, (float)r.YMetres)));
        Assert.Equal(expectCenter ? 1 : 0, archive.Snapshot().PlacementSends.Count(r => r.GoalStop is { Command: Referee.Types.Command.Stop }));
        Assert.Equal(expected.Select(e => (e.X, e.Y)), sent.Select(s => (s.Control.TeleportBall.X, s.Control.TeleportBall.Y)));
        Assert.All(sent, command => Assert.Empty(command.Control.TeleportRobot));

        async Task Observe(Referee.Types.Command command, uint counter)
        {
            packet.Command = command;
            packet.CommandCounter = counter;
            packet.CommandTimestamp = 8_000_000 + counter;
            await placement.ObserveAsync(await reader.WaitForNextAsync(0, token), token);
        }

        string State()
        {
            var ballPlacement = packet.Command == Referee.Types.Command.BallPlacementBlue;
            var type = ballPlacement ? "BALL_PLACEMENT" : packet.Command == Referee.Types.Command.Halt ? "HALT" : "STOP";
            var state = new { type, forTeam = ballPlacement ? "BLUE" : "UNKNOWN" };
            var action = new { type = "NEXT_COMMAND", forTeam = restart, state = actionState,
                continuationIssues = new[] { scenario == "not_distance" ? "Robot too close" : blocked } };
            return JsonSerializer.Serialize(new
            {
                matchState = new
                {
                    command = state, gameState = state, stage = secondHalf ? "NORMAL_SECOND_HALF" : "NORMAL_FIRST_HALF",
                    stageTimeLeft = "5s", teamState = new { BLUE = new { goals = packet.Blue.Score, name = "Blue" }, YELLOW = new { goals = packet.Yellow.Score, name = "Crane" } },
                    nextCommand = new { type = ballPlacement ? "DIRECT" : "KICKOFF", forTeam = ballPlacement ? "BLUE" : restart },
                    placementPos = new { x = ballPlacement ? -4.3f : scenario == "other_position" ? 1f : 0f, y = ballPlacement ? -2.8f : 0f },
                },
                gcState = new { continueActions = scenario is "end_game" or "offered_placement"
                    ? new[] { action, new { type = scenario == "end_game" ? "END_GAME" : "BALL_PLACEMENT_START",
                        forTeam = "UNKNOWN", state = "READY_MANUAL", continuationIssues = Array.Empty<string>() } }
                    : new[] { action } },
            });
        }
    }

    /// <summary>GCの現行手動配置要求を再照合し、直前の経緯や初回送信に関係なく同じ指令で一度だけボールを送る。</summary>
    [Theory]
    [InlineData("both", 2)]
    [InlineData("one", 2)]
    [InlineData("same_team", 2)]
    [InlineData("duplicate_id", 2)]
    [InlineData("missing_hint", 1)]
    [InlineData("wrong_hint", 1)]
    [InlineData("non_position_block", 2)]
    [InlineData("waiting", 2)]
    [InlineData("different_event", 2)]
    [InlineData("different_target", 1)]
    [InlineData("stale", 1)]
    [InlineData("different_gc", 1)]
    [InlineData("new_command", 1)]
    [InlineData("withdrawn_hint", 1)]
    [InlineData("unknown_send", 2)]
    [InlineData("missing_initial", 1)]
    [InlineData("recorded_foul", 1)]
    [InlineData("force_start", 1)]
    [InlineData("force_start_withdrawn", 0)]
    [InlineData("force_start_wrong_api_team", 0)]
    [InlineData("force_start_replaced_by_direct", 0)]
    [InlineData("expired_half", 1)]
    [InlineData("changed_score", 1)]
    [InlineData("repeated_packet", 1)]
    [InlineData("next_team_changed", 1)]
    public async Task RecoversOnlyCurrentManualPlacementOnce(string scenario, int expected)
    {
        const string half = "NORMAL_FIRST_HALF";
        var clock = new KickoffTestClock { Microseconds = 10_000_000 };
        var start = new RefereeCommandSnapshot(Referee.Types.Command.BallPlacementBlue, 8,
            "Crane", Referee.Types.Stage.NormalFirstHalf, 400, NextCommand: Referee.Types.Command.DirectFreeBlue,
            DesignatedPositionX: -4300, DesignatedPositionY: -2800, BlueTeamName: "Blue", SourceIdentifier: "gc",
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true)
            { OfficialPlacementEventId = "out" };
        var api = new GameControllerMatchSnapshot(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
            half, null, "DIRECT", "BLUE", 0, 0, -4.3f, -2.8f, "BLUE", "BLUE", null, "Blue", "Crane");
        var action = new GameControllerContinuationState("BallPlacement", "BallPlacement", half, null, [],
            "DIRECT", "BLUE", 0, 0, -4.3f, -2.8f);
        var first = new RefereeLifecycleObservation(1, start, "BallPlacement", "BallPlacement", half, null, api);
        var latest = first with { RequestSequence = 2, Udp = start with { PacketTimestamp = 410 } };
        var sent = new List<SimulatorCommand>();
        var placement = new WindowsOfficialOutPlacement(start, _ => Task.FromResult("owned"),
            _ => Task.FromResult<GameControllerContinuationState?>(action), (_, _) => Task.FromResult(latest),
            (_, data, _) =>
            {
                sent.Add(SimulatorCommand.Parser.ParseFrom(data));
                if (sent.Count == 2 && scenario == "unknown_send")
                    throw new IOException("unknown");
                return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed",
                    clock.GetUtcNow(), clock.GetUtcNow(), data.Length, null));
            }, "test", new RecordingLogger<WindowsOfficialOutPlacement>(), new WindowsMatchMcapArchiveEvidence());
        var forceStart = scenario.StartsWith("force_start", StringComparison.Ordinal);
        if (scenario is not ("missing_initial" or "recorded_foul") && !forceStart)
            await placement.ObserveAsync(first, default);

        var packet = new Referee
        {
            Command = Referee.Types.Command.Stop, CommandCounter = 11, CommandTimestamp = 800,
            PacketTimestamp = scenario == "stale" ? 900UL : 9_000_000UL,
            Stage = Referee.Types.Stage.NormalFirstHalf, StageTimeLeft = 5_000_000,
            SourceIdentifier = scenario == "different_gc" ? "other" : "gc",
            Blue = new() { Name = "Blue", Score = 0 }, Yellow = new() { Name = "Crane", Score = 0 },
            DesignatedPosition = new() { X = -4300, Y = -2800 }, NextCommand = Referee.Types.Command.DirectFreeBlue,
            GameEvents =
            {
                new GameEvent { Id = "out", CreatedTimestamp = 300, Type = GameEvent.Types.Type.BallLeftFieldGoalLine,
                    BallLeftFieldGoalLine = new() { ByTeam = Team.Yellow } },
                new GameEvent { Id = "f1", CreatedTimestamp = 500, Type = GameEvent.Types.Type.PlacementFailed,
                    PlacementFailed = new() { ByTeam = Team.Blue } },
                new GameEvent { Id = "f2", CreatedTimestamp = 700, Type = GameEvent.Types.Type.PlacementFailed,
                    PlacementFailed = new() { ByTeam = Team.Yellow } },
            },
        };
        if (scenario == "expired_half") packet.StageTimeLeft = 0;
        if (scenario == "next_team_changed") packet.NextCommand = Referee.Types.Command.DirectFreeYellow;
        if (scenario == "one") packet.GameEvents.RemoveAt(2);
        if (scenario == "same_team") packet.GameEvents[2].PlacementFailed.ByTeam = Team.Blue;
        if (scenario == "duplicate_id") packet.GameEvents[2].Id = "f1";
        if (scenario == "recorded_foul")
        {
            // FA780 #271 の指令31の投影。時刻・識別子は試験用に置換し、イベント履歴は含めない。
            packet = new Referee
            {
                Command = Referee.Types.Command.Stop, CommandCounter = 31, CommandTimestamp = 8_999_000,
                PacketTimestamp = 9_000_000, Stage = Referee.Types.Stage.NormalSecondHalf, StageTimeLeft = 2_519_643,
                SourceIdentifier = "recorded-gc", Blue = new() { Name = "Blue", Score = 0 },
                Yellow = new() { Name = "Crane", Score = 0 }, NextCommand = Referee.Types.Command.DirectFreeBlue,
                DesignatedPosition = new() { X = -4147.286f, Y = -2000 },
            };
        }
        const string match = """
            {"matchState":{"command":{"type":"STOP"},"gameState":{"type":"STOP"},"stage":"NORMAL_FIRST_HALF",
              "stageTimeLeft":"5s","teamState":{"BLUE":{"goals":0,"name":"Blue"},"YELLOW":{"goals":0,"name":"Crane"}},
              "nextCommand":{"type":"DIRECT","forTeam":"BLUE"},"placementPos":{"x":-4.3,"y":-2.8},
              "gameEvents":[{"id":"out","type":"BALL_LEFT_FIELD_GOAL_LINE","ballLeftFieldGoalLine":{"byTeam":"YELLOW"}},
                {"id":"f1","type":"PLACEMENT_FAILED","placementFailed":{"byTeam":"BLUE"}},
                {"id":"f2","type":"PLACEMENT_FAILED","placementFailed":{"byTeam":"YELLOW"}}]}}
            """;
        const string gc = """
            {"gcState":{"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","state":"BLOCKED",
              "continuationIssues":["Ball is 1.19 m (>1.00 m) away from placement pos"]}],
              "continueHints":[{"message":"Manually place the ball at x: -4.30m, y: -2.80m"}]}}
            """;
        var state = scenario switch
        {
            "different_target" => match.Replace("-4.3", "4.3"),
            "different_event" => match.Replace("f1", "old"),
            _ => match,
        };
        var offer = scenario switch
        {
            "missing_hint" => gc.Replace("continueHints", "missing"),
            "wrong_hint" => gc.Replace("-4.30", "4.30"),
            "non_position_block" => gc.Replace("away from placement pos", "not steady"),
            "waiting" => gc.Replace("BLOCKED", "WAITING"),
            _ => gc,
        };
        if (forceStart)
        {
            // GC v3.20.3 が進展なしで出す、次が FORCE_START/UNKNOWN の手動配置案内。
            packet.NextCommand = Referee.Types.Command.ForceStart;
            packet.GameEvents.Clear();
            var nextTeam = scenario == "force_start_wrong_api_team" ? "BLUE" : "UNKNOWN";
            state = state.Replace("""{"type":"DIRECT","forTeam":"BLUE"}""",
                JsonSerializer.Serialize(new { type = "FORCE_START", forTeam = nextTeam }), StringComparison.Ordinal);
            offer = offer.Replace(""" "forTeam":"BLUE", """.Trim(), """ "forTeam":"UNKNOWN", """.Trim(), StringComparison.Ordinal);
        }
        if (scenario == "recorded_foul")
        {
            // 同じ試走から、判定に使う API 項目だけ抜粋。過去のイベント履歴は不要。
            state = """{"matchState":{"stage":"NORMAL_SECOND_HALF","command":{"type":"STOP","forTeam":"UNKNOWN"},"gameState":{"type":"STOP","forTeam":null},"stageTimeLeft":"3s","teamState":{"BLUE":{"name":"Blue","goals":0},"YELLOW":{"name":"Crane","goals":0}},"nextCommand":{"type":"DIRECT","forTeam":"BLUE"},"placementPos":{"x":-4.147286,"y":-2}},"gcState":{"continueHints":[{"message":"Manually place the ball at x: -4.15m, y: -2.00m"}],"continueActions":[{"type":"NEXT_COMMAND","forTeam":"BLUE","continuationIssues":["Ball is 7.83 m (>1.00 m) away from placement pos"],"readyAt":null,"state":"BLOCKED"}]}}""";
            offer = state;
            placement = new WindowsOfficialOutPlacement(start with
                { SourceIdentifier = packet.SourceIdentifier, BlueTeamName = packet.Blue.Name, YellowTeamName = packet.Yellow.Name },
                _ => Task.FromResult("owned"), _ => throw new InvalidOperationException("No initial placement is required."),
                (_, _) => Task.FromResult(latest), (_, data, _) =>
                {
                    sent.Add(SimulatorCommand.Parser.ParseFrom(data));
                    return Task.FromResult(new SimulatorControlSendEvidence("local_send_completed",
                        clock.GetUtcNow(), clock.GetUtcNow(), data.Length, null));
                }, "test", new RecordingLogger<WindowsOfficialOutPlacement>(), new WindowsMatchMcapArchiveEvidence());
        }
        using var udp = new UdpRefereeCommandSource(new PlacementPackets(packet), true, clock);
        var client = new GameControllerStateClient(new Uri("ws://gc/api/control"),
            (_, _) => Task.FromResult<WebSocket>(new LifecycleFramesWebSocket([offer, state])), timeProvider: clock);
        var reader = new ComposeRefereeObservation(udp, client, packet.Yellow.Name, timeProvider: clock);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var stop = await reader.WaitForNextAsync(2, timeout.Token);
        if (scenario is "withdrawn_hint" or "force_start_withdrawn")
            offer = offer.Replace("continueHints", "missing", StringComparison.Ordinal);
        if (scenario == "force_start_replaced_by_direct")
        {
            packet.NextCommand = Referee.Types.Command.DirectFreeBlue;
            state = match;
            offer = gc;
        }
        latest = await reader.WaitForNextAsync(stop.RequestSequence, timeout.Token);
        if (scenario == "new_command") latest = latest with { Udp = latest.Udp with { CommandCounter = 12 } };
        if (scenario == "changed_score") latest = latest with { Udp = latest.Udp with { BlueScore = 1 } };
        if (scenario == "repeated_packet") latest = latest with { Udp = latest.Udp with { PacketTimestamp = stop.Udp.PacketTimestamp } };
        if (scenario == "unknown_send")
            await Assert.ThrowsAsync<IOException>(() => placement.ObserveAsync(stop, timeout.Token));
        else
            await placement.ObserveAsync(stop, timeout.Token);
        await placement.ObserveAsync(stop, timeout.Token);
        Assert.Equal(expected, sent.Count);
        foreach (var cmd in sent)
        {
            Assert.Empty(cmd.Control.TeleportRobot);
            Assert.Equal(scenario == "recorded_foul" ? -4.147286f : -4.3f, cmd.Control.TeleportBall.X);
            Assert.Equal(scenario == "recorded_foul" ? -2f : -2.8f, cmd.Control.TeleportBall.Y);
        }
    }

    /// <summary>正式な配置と交代を検証し、送出直前の得点欠落や不正な交代では送信せず、手動配置は一度だけ送る。</summary>
    [Theory]
    [InlineData("field_out", true)]
    [InlineData("field_out_missing_blue_score_on_refresh", true)]
    [InlineData("field_out_missing_yellow_score_on_refresh", true)]
    [InlineData("field_out_initial_score_restored_on_refresh", true)]
    [InlineData("field_out", true, false)]
    [InlineData("field_out", true, false, false)]
    [InlineData("field_out_wrong_restart", false)]
    [InlineData("double_touch", true)]
    [InlineData("double_touch_with_field_out", true)]
    [InlineData("double_touch_wrong_restart", false)]
    [InlineData("double_touch_api_mismatch", false)]
    [InlineData("double_touch_stale_failure", false)]
    public async Task SendsEachOfficialAssignmentAndThenManualRecoveryOnce(
        string scenario, bool expectHandoff, bool center = true, bool official = true)
    {
        var doubleTouch = scenario.StartsWith("double_touch", StringComparison.Ordinal);
        var priorFieldOut = scenario == "double_touch_with_field_out";
        var eventId = doubleTouch ? "double-touch" : "out";
        var targetX = doubleTouch ? -1.1f : -4.3f;
        var targetY = doubleTouch ? 0.9f : -2.8f;
        var clock = new KickoffTestClock { Microseconds = 10_000_000 };
        var packet = new Referee
        {
            Stage = Referee.Types.Stage.NormalFirstHalf, StageTimeLeft = 5_000_000,
            SourceIdentifier = "gc", DesignatedPosition = new() { X = targetX * 1000, Y = targetY * 1000 },
            Blue = new() { Name = "Blue", Score = 0 }, Yellow = new() { Name = "Crane", Score = 0 },
            GameEvents =
            {
                doubleTouch ? new GameEvent
                {
                    Id = eventId, Type = GameEvent.Types.Type.AttackerDoubleTouchedBall,
                    AttackerDoubleTouchedBall = new() { ByTeam = Team.Yellow, Location = new() { X = targetX, Y = targetY } },
                } : new GameEvent
                {
                    Id = eventId, Type = GameEvent.Types.Type.BallLeftFieldGoalLine,
                    BallLeftFieldGoalLine = new() { ByTeam = Team.Yellow, Location = new() { X = -4500, Y = -2800 } },
                },
            },
        };
        if (priorFieldOut)
        {
            packet.GameEvents.Insert(0, new GameEvent
            {
                Id = "earlier-out", Type = GameEvent.Types.Type.BallLeftFieldTouchLine,
                BallLeftFieldTouchLine = new() { ByTeam = Team.Yellow, Location = new() { X = targetX, Y = 3 } },
            });
        }
        var manualPlacementHint = JsonSerializer.Serialize(new
        {
            gcState = new
            {
                continueActions = Array.Empty<object>(),
                continueHints = new[] { new { message = FormattableString.Invariant($"Manually place the ball at x: {targetX:F2}m, y: {targetY:F2}m") } },
            },
        });
        const string noManualPlacementHint = """{"gcState":{"continueActions":[]}}""";
        using var source = new UdpRefereeCommandSource(new PlacementPackets(packet), true, clock);
        var api = new GameControllerStateClient(new Uri("ws://gc/api/control"),
            (_, _) => Task.FromResult<WebSocket>(new LifecycleFramesWebSocket(
                [MatchState(), packet.Command == Referee.Types.Command.Stop ? manualPlacementHint : noManualPlacementHint])),
            timeProvider: clock);
        var reader = new ComposeRefereeObservation(source, api, "Crane", timeProvider: clock);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        SetCommand(Referee.Types.Command.BallPlacementBlue, 8, 9_000_000, Referee.Types.Command.DirectFreeBlue);
        var scoreRestoredByRefresh = scenario == "field_out_initial_score_restored_on_refresh";
        if (scoreRestoredByRefresh)
            packet.Blue.ClearScore();
        var first = await reader.WaitForNextAsync(0, token);
        if (scoreRestoredByRefresh)
        {
            Assert.False(first.Udp.HasBlueScore);
            packet.Blue.Score = 0;
        }
        var archive = new WindowsMatchMcapArchiveEvidence();
        var sent = new List<SimulatorCommand>();
        var placement = new WindowsOfficialOutPlacement(first.Udp, _ => Task.FromResult("owned"),
            ct => api.ReadContinuationStateAsync(ct), reader.WaitForNextAsync,
            (_, bytes, _) =>
            {
                sent.Add(SimulatorCommand.Parser.ParseFrom(bytes));
                return Task.FromResult(new SimulatorControlSendEvidence(
                    "local_send_completed", clock.GetUtcNow(), clock.GetUtcNow(), bytes.Length, null));
            },
            "official-and-manual-placement", new RecordingLogger<WindowsOfficialOutPlacement>(), archive,
            center ? new WindowsGoalCenter(first.Udp) : null, official);

        var missingScoreTeam = scenario switch
        {
            "field_out_missing_blue_score_on_refresh" => packet.Blue,
            "field_out_missing_yellow_score_on_refresh" => packet.Yellow,
            _ => null,
        };
        if (missingScoreTeam is not null)
        {
            missingScoreTeam.ClearScore();
            await placement.ObserveAsync(first, token);
            Assert.Empty(sent);
            Assert.Empty(archive.Snapshot().PlacementSends);
            missingScoreTeam.Score = 0;
        }

        await placement.ObserveAsync(first, token);
        RecordFailure(Team.Blue, scenario == "double_touch_stale_failure" ? 8_999_000UL : 9_005_000UL);
        // Div A の場外は DIRECT も黄へ移り、ダブルタッチは配置だけ黄へ移る。
        var restartBlue = doubleTouch && !priorFieldOut;
        if (scenario.EndsWith("_wrong_restart", StringComparison.Ordinal))
            restartBlue = !restartBlue;
        SetCommand(Referee.Types.Command.BallPlacementYellow, 10, 9_010_000,
            restartBlue ? Referee.Types.Command.DirectFreeBlue : Referee.Types.Command.DirectFreeYellow);
        var second = await reader.WaitForNextAsync(first.RequestSequence, token);
        await placement.ObserveAsync(second, token);
        await placement.ObserveAsync(await reader.WaitForNextAsync(second.RequestSequence, token), token);
        RecordFailure(Team.Yellow, 9_015_000);
        SetCommand(Referee.Types.Command.Stop, 11, 9_020_000, Referee.Types.Command.DirectFreeBlue);
        var stop = await reader.WaitForNextAsync(0, token);
        await placement.ObserveAsync(stop, token);
        await placement.ObserveAsync(await reader.WaitForNextAsync(stop.RequestSequence, token), token);

        Assert.All(sent, command =>
        {
            Assert.Empty(command.Control.TeleportRobot);
            Assert.Equal(targetX, command.Control.TeleportBall.X);
            Assert.Equal(targetY, command.Control.TeleportBall.Y);
        });
        var expectedSends = new List<(string Episode, uint Counter, string Team)>();
        if (official)
        {
            expectedSends.Add((eventId, 8, "BLUE"));
            if (expectHandoff)
                expectedSends.Add((eventId, 10, "YELLOW"));
        }
        expectedSends.Add(("manual:gc:11:9020000", 11, "MANUAL"));
        Assert.Equal(expectedSends.Count, sent.Count);
        Assert.Equal(expectedSends, archive.Snapshot().PlacementSends.Select(record => (record.Episode, record.Counter, record.Team)));

        void SetCommand(Referee.Types.Command command, uint counter, ulong timestamp, Referee.Types.Command restart)
        {
            packet.Command = command;
            packet.CommandCounter = counter;
            packet.CommandTimestamp = packet.PacketTimestamp = timestamp;
            packet.NextCommand = restart;
        }

        void RecordFailure(Team team, ulong timestamp) => packet.GameEvents.Add(new GameEvent
        {
            Id = $"failed-{team}", CreatedTimestamp = timestamp,
            Type = GameEvent.Types.Type.PlacementFailed, PlacementFailed = new() { ByTeam = team },
        });

        string MatchState()
        {
            var isStop = packet.Command == Referee.Types.Command.Stop;
            var type = isStop ? "STOP" : "BALL_PLACEMENT";
            var forTeam = isStop ? "UNKNOWN" : packet.Command == Referee.Types.Command.BallPlacementBlue ? "BLUE" : "YELLOW";
            var state = new { type, forTeam };
            var apiRestartTeam = packet.NextCommand == Referee.Types.Command.DirectFreeBlue ? "BLUE" : "YELLOW";
            if (scenario == "double_touch_api_mismatch" && packet.Command == Referee.Types.Command.BallPlacementYellow)
                apiRestartTeam = "YELLOW";
            return JsonSerializer.Serialize(new
            {
                matchState = new
                {
                    command = state, gameState = state, stage = "NORMAL_FIRST_HALF", stageTimeLeft = "5s",
                    teamState = new { BLUE = new { goals = 0, name = "Blue" }, YELLOW = new { goals = 0, name = "Crane" } },
                    nextCommand = new { type = "DIRECT", forTeam = apiRestartTeam },
                    placementPos = new { x = targetX, y = targetY },
                },
            });
        }
    }
    private sealed class LifecycleWebSocket(string json) : WebSocket
    {
        private readonly byte[] payload = Encoding.UTF8.GetBytes(json);
        private bool sent;
        private bool disposed;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sent)
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            sent = true;
            payload.AsSpan().CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(payload.Length, WebSocketMessageType.Text, true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("Observation fixture must remain read-only."));

        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() => disposed = true;
    }

    private sealed class LifecycleFramesWebSocket(IReadOnlyList<string> frames, Action<int>? afterFrame = null) : WebSocket
    {
        private readonly byte[][] payloads = frames.Select(Encoding.UTF8.GetBytes).ToArray();
        private int nextFrame;
        private bool disposed;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (nextFrame >= payloads.Length)
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            var frame = nextFrame++;
            var payload = payloads[frame];
            payload.AsSpan().CopyTo(buffer.AsSpan());
            afterFrame?.Invoke(frame);
            return Task.FromResult(new WebSocketReceiveResult(payload.Length, WebSocketMessageType.Text, true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("Observation fixture must remain read-only."));

        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() => disposed = true;
    }

    /// <summary>事前確認で既定のイメージ ID と linux/amd64 用の ID を区別して記録し、実行時に既定の ID と一致する場合は受け入れ、無関係な ID は拒否することを確認します。</summary>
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
                "COPY Duck.Testing.DevelopmentUdpTransfer.dll Duck.Testing.DevelopmentUdpTransfer.deps.json Duck.Testing.DevelopmentUdpTransfer.runtimeconfig.json SslProto.dll Google.Protobuf.dll ./\n" +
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

    /// <summary>準備中に通常開始の送信期限に達すれば送信に進まず、期限内に送信が完了した場合は別の確認期限を設けて応答の照合時点で判定することを確認します。</summary>
    [Theory]
    [InlineData("crosses_original_deadline")]
    [InlineData("send_budget_consumed_by_log")]
    [InlineData("preparation_ready_before_15_seconds")]
    [InlineData("preparation_ready_at_15_seconds")]
    [InlineData("matched_before_deadline_returned_after")]
    [InlineData("matched_after_deadline")]
    [InlineData("late_confirmation")]
    [InlineData("late_cleanup")]
    [InlineData("not_sent")]
    [InlineData("late_send_start")]
    [InlineData("late_send_end")]
    [InlineData("no_response")]
    [InlineData("stale_or_other_match")]
    public async Task NormalStartConfirmationHasASeparateDeadlineOnlyAfterLocalSend(string scenario)
    {
        var time = new KickoffDeadlineTestClock();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>(entry =>
        {
            if (scenario == "send_budget_consumed_by_log" && entry.Contains("basis=first_kickoff_offer", StringComparison.Ordinal))
                time.Microseconds = 15_000_000;
            if (scenario is "preparation_ready_before_15_seconds" or "preparation_ready_at_15_seconds" &&
                entry.Contains("basis=first_kickoff_offer", StringComparison.Ordinal))
                time.Microseconds = scenario == "preparation_ready_before_15_seconds" ? 14_999_999 : 15_000_000;
        });
        var diagnostics = new WindowsMatchStartDiagnostics("run-test", logger, timeProvider: time);
        var confirmed = WindowsRunningSample(202, 2, 45, Referee.Types.Command.NormalStart);
        confirmed = confirmed with { Udp = confirmed.Udp with { CommandTimestamp = 201 } };
        var preparation = confirmed.Udp with
        {
            Command = Referee.Types.Command.PrepareKickoffBlue, CommandCounter = 1, PacketTimestamp = 200,
        };
        var reads = 0;
        var sendAttempts = 0;
        Task<RefereeCommandSnapshot?> Send(CancellationToken token)
        {
            sendAttempts++;
            token.ThrowIfCancellationRequested();
            diagnostics.RecordReferee(preparation);
            if (scenario == "not_sent")
                return Task.FromResult<RefereeCommandSnapshot?>(preparation);
            Assert.True(diagnostics.BeginAction(GameControllerContinueAction.NormalStart));
            time.Microseconds = scenario switch
            {
                "late_send_start" => 15_000_000,
                "preparation_ready_before_15_seconds" => 14_999_999,
                _ => 7_783_000,
            };
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendStarted, null);
            time.Microseconds = scenario switch
            {
                "late_send_end" => 15_000_000,
                "preparation_ready_before_15_seconds" => 14_999_999,
                _ => 7_800_000,
            };
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendFinished, null);
            if (scenario == "late_cleanup")
                time.Microseconds = 12_800_000;
            return Task.FromResult<RefereeCommandSnapshot?>(preparation);
        }
        Task<RefereeLifecycleObservation> Read(long cursor, CancellationToken token)
        {
            reads++;
            Assert.False(token.IsCancellationRequested);
            time.Microseconds = scenario switch
            {
                "late_confirmation" => 12_800_000,
                "matched_after_deadline" => 12_800_001,
                "matched_before_deadline_returned_after" => 12_799_999,
                "preparation_ready_before_15_seconds" => 15_100_000,
                _ => 10_765_000,
            };
            if (scenario == "no_response" || scenario == "stale_or_other_match" && reads == 3)
            {
                // A raw NORMAL_START packet alone does not constitute a matched lifecycle observation.
                diagnostics.RecordReferee(confirmed.Udp);
                time.FireLatestDeadline();
                return Task.FromCanceled<RefereeLifecycleObservation>(token);
            }
            var sample = scenario == "stale_or_other_match"
                ? confirmed with
                {
                    RequestSequence = cursor + 1,
                    Udp = reads == 1
                        ? confirmed.Udp with { PacketTimestamp = preparation.PacketTimestamp }
                        : confirmed.Udp with { SourceIdentifier = "other-gc" },
                }
                : confirmed;
            var matchedAt = time.GetTimestamp();
            diagnostics.RecordMatchConsistentReferee(sample.Udp, sample.ApiSnapshot!, matchedAt, time.GetUtcNow());
            if (scenario == "matched_before_deadline_returned_after")
            {
                time.Microseconds = 12_800_001;
                time.FireLatestDeadline();
            }
            return Task.FromResult(sample with { MatchedAtTimestamp = matchedAt });
        }

        Task<RefereeLifecycleObservation> Verify() => WindowsDevelopmentMatch.SendAndConfirmInitialKickoffAsync(
            preparation, Send, Read, diagnostics, CancellationToken.None, time);

        if (scenario is "crosses_original_deadline" or "matched_before_deadline_returned_after" or "preparation_ready_before_15_seconds")
        {
            var result = await Verify();
            Assert.Equal(confirmed.Udp, result.Udp);
            Assert.Equal(scenario switch
            {
                "crosses_original_deadline" => 10_765_000L,
                "matched_before_deadline_returned_after" => 12_799_999L,
                _ => 15_100_000L,
            }, result.MatchedAtTimestamp);
            Assert.Equal(1, reads);
            Assert.Single(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_KICKOFF_SEND", StringComparison.Ordinal));
            Assert.Single(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_KICKOFF_UDP", StringComparison.Ordinal));
        }
        else if (scenario is "no_response" or "stale_or_other_match")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Verify);
            Assert.Equal(scenario == "stale_or_other_match" ? 3 : 1, reads);
        }
        else
        {
            await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);
            Assert.Equal(scenario is "late_confirmation" or "matched_after_deadline" ? 1 : 0, reads);
        }
        Assert.Equal(scenario is "send_budget_consumed_by_log" or "preparation_ready_at_15_seconds" ? 0 : 1, sendAttempts);
    }

    /// <summary>接続を閉じる時点で期限を過ぎても、キックオフの判定には API の解析時刻を使うこと。</summary>
    [Theory]
    [InlineData(false, -1, false)]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, false)]
    [InlineData(false, -1, true)]
    [InlineData(true, -1, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 1, false)]
    [InlineData(true, -1, true)]
    public async Task KickoffUsesParsedApiTimeEvenWhenSocketCloseCrossesDeadline(
        bool runningWindow, int deadlineOffset, bool cancelExternally)
    {
        const long began = 7_800_000;
        var budget = runningWindow ? 10_000_000L : 5_000_000L;
        var deadline = began + budget;
        var parsedAt = deadline + deadlineOffset;
        using var external = new CancellationTokenSource();
        var time = new KickoffDeadlineTestClock();
        var logger = new RecordingLogger<WindowsDevelopmentMatch>();
        var diagnostics = new WindowsMatchStartDiagnostics("run-close", logger, time);
        var active = WindowsRunningSample(202, 2, 45, Referee.Types.Command.NormalStart).Udp with
        {
            CommandTimestamp = 201,
        };
        var preparation = active with
        {
            Command = Referee.Types.Command.PrepareKickoffBlue,
            CommandCounter = 1,
            PacketTimestamp = 200,
        };
        const string output = """
            {"matchState":{"stage":"NORMAL_FIRST_HALF","command":{"type":"NORMAL_START"},"gameState":{"type":"RUNNING"},
                "teamState":{"BLUE":{"name":"Blue","goals":0},"YELLOW":{"name":"Yellow","goals":0}}}}
            """;
        var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket(output,
            afterReceive: () => time.Microseconds = parsedAt,
            closeOutput: () =>
            {
                time.Microseconds = deadline + 100_000;
                time.FireDeadline(TimeSpan.FromMicroseconds(runningWindow ? budget - 250_000 : budget));
                if (cancelExternally)
                    external.Cancel();
                return Task.CompletedTask;
            });
        var api = new GameControllerStateClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), timeProvider: time);
        var observation = new ComposeRefereeObservation(new DiagnosticRefereeSource(active), api, "Yellow",
            diagnostics.RecordMatchConsistentReferee, requireFreshPacketTimestamp: false);

        Task<RefereeCommandSnapshot?> Send(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            diagnostics.RecordReferee(preparation);
            Assert.True(diagnostics.BeginAction(GameControllerContinueAction.NormalStart));
            time.Microseconds = 7_783_000;
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendStarted, null);
            time.Microseconds = 7_800_000;
            diagnostics.RecordSendMilestone(GameControllerSendMilestone.SendFinished, null);
            return Task.FromResult<RefereeCommandSnapshot?>(preparation);
        }

        Task<RefereeLifecycleObservation> Read(long cursor, CancellationToken token)
        {
            time.Microseconds = deadline - 100_000;
            return observation.WaitForNextAsync(cursor, token);
        }
        Task<RefereeLifecycleObservation> Verify()
        {
            if (!runningWindow)
                return WindowsDevelopmentMatch.SendAndConfirmInitialKickoffAsync(
                    preparation, Send, Read, diagnostics, external.Token, time);

            // The earlier NORMAL_START match was returned only after its own socket close.
            time.Microseconds = began + 250_000;
            var prior = WindowsRunningSample(201, 2, 45, Referee.Types.Command.NormalStart);
            prior = prior with
            {
                MatchedAtTimestamp = began,
                ApiSnapshot = prior.ApiSnapshot! with { Phase = GameControllerMatchPhase.Kickoff },
            };
            return WindowsDevelopmentMatch.WaitForVerifiedRunningAsync(
                prior.Udp, prior, Read, diagnostics, external.Token, time);
        }

        if (cancelExternally)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(Verify);
            Assert.Equal(external.Token, error.CancellationToken);
        }
        else if (deadlineOffset < 0)
        {
            Assert.Equal(parsedAt, (await Verify()).MatchedAtTimestamp);
            if (!runningWindow)
                Assert.Single(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_KICKOFF_UDP", StringComparison.Ordinal));
        }
        else
        {
            await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);
            Assert.DoesNotContain(logger.Entries, entry => entry.Contains("WINDOWS_MATCH_KICKOFF_UDP", StringComparison.Ordinal));
        }
        Assert.Equal(1, socket.CloseOutputCount);
        Assert.Equal(deadline + 100_000, time.Microseconds);
    }

    /// <summary>送信する接続で試合状態を再確認し、準備が整った場合だけ通常開始を送り、既に開始済みか別の試合なら送らないことを確認します。</summary>
    [Theory]
    [InlineData("ready", true)]
    [InlineData("already_started", false)]
    [InlineData("foreign_match", false)]
    public async Task NormalStartRechecksMatchStateOnTheSendingConnection(string scenario, bool expected)
    {
        var time = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: time);
        diagnostics.StartWindow(TimeSpan.FromSeconds(10), enforceSendDeadline: true);
        var output = JsonSerializer.Serialize(new
        {
            matchState = new
            {
                stage = scenario == "already_started" ? "NORMAL_FIRST_HALF" : "NORMAL_FIRST_HALF_PRE",
                command = new { type = scenario == "already_started" ? "NORMAL_START" : "KICKOFF", forTeam = "BLUE" },
                gameState = new { type = scenario == "already_started" ? "RUNNING" : "KICKOFF", forTeam = "BLUE" },
                teamState = new
                {
                    BLUE = new { name = scenario == "foreign_match" ? "foreign" : "Blue", goals = 0 },
                    YELLOW = new { name = "Yellow", goals = 0 },
                },
            },
        });
        using var socket = new RefereeDriverNetworkAdapterTests.RecordingWebSocket(
            """{"gcState":{"continueActions":[]}}""", subsequentMessages: ["""{"config":{"autoContinue":false}}""", output]);
        var wire = new GameControllerWebSocketControlClient(GameControllerWebSocketControlClient.DefaultEndpoint,
            (_, _) => Task.FromResult<WebSocket>(socket), diagnostics.RecordSendMilestone);
        var control = new RecordingGameControllerControlClient(wire, diagnostics);
        var preparation = WindowsRunningSample(200, 1, 45, Referee.Types.Command.PrepareKickoffBlue).Udp with
        {
            Stage = Referee.Types.Stage.NormalFirstHalfPre,
        };
        Task Send() => control.RecordActionAsync(GameControllerContinueAction.NormalStart,
            () => wire.SendInitialNormalStartAsync(preparation, CancellationToken.None));

        if (expected)
            await Send();
        else
            await Assert.ThrowsAsync<InvalidOperationException>(Send);

        Assert.Equal(expected ? 1 : 0, socket.SendCalls);
        Assert.Equal(expected, diagnostics.StartNormalStartConfirmation(TimeSpan.FromSeconds(5)) is not null);
        Assert.Equal(expected ? "send_completed_locally" : "not_sent", Assert.Single(diagnostics.Snapshot()).LocalSendOutcome);
    }

    /// <summary>チームや配信元が異なる観測を読み飛ばし、同じ試合で API と審判の情報が揃ったパケットでキックオフを確認することを確認します。</summary>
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

    /// <summary>プレー中の状態を確認する独自の期限について、10秒の直前までは受け入れ、ちょうど10秒では期限切れとすることを確認します。</summary>
    [Theory]
    [InlineData(1_316_000, true)]
    [InlineData(9_999_999, true)]
    [InlineData(10_000_000, false)]
    public async Task RunningConfirmationKeepsItsOwnDeadline(long runningAt, bool accepted)
    {
        var time = new KickoffTestClock();
        var diagnostics = new WindowsMatchStartDiagnostics(timeProvider: time);
        var kickoff = WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart);
        var confirmed = kickoff with { MatchedAtTimestamp = 0, ApiSnapshot = kickoff.ApiSnapshot! with { Phase = GameControllerMatchPhase.Kickoff } };
        Task<RefereeLifecycleObservation> Read(long cursor, CancellationToken token)
        {
            Assert.Equal(200, cursor);
            token.ThrowIfCancellationRequested();
            time.Microseconds = runningAt;
            return Task.FromResult(WindowsRunningSample(210, 2, 45, Referee.Types.Command.NormalStart) with { MatchedAtTimestamp = runningAt });
        }
        Task<RefereeLifecycleObservation> Verify() => WindowsDevelopmentMatch.WaitForVerifiedRunningAsync(
            kickoff.Udp, confirmed, Read, diagnostics, CancellationToken.None, time);

        if (accepted)
            Assert.Equal(210ul, (await Verify()).Udp.PacketTimestamp);
        else
            await Assert.ThrowsAsync<WindowsDevelopmentMatch.InitialKickoffDeadlineException>(Verify);
    }

    /// <summary>既にプレー中と確認した観測は再取得せずに使い、プレー中と確認できないまま STOP が届いた場合は試合開始を認めないことを確認します。</summary>
    [Fact]
    public async Task ConfirmedRunningIsReusedAndAnUnverifiedStopDoesNotStartTheMatch()
    {
        var kickoff = WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart) with { MatchedAtTimestamp = 0 };
        var diagnostics = new WindowsMatchStartDiagnostics();
        Assert.Same(kickoff, await WindowsDevelopmentMatch.WaitForVerifiedRunningAsync(
            kickoff.Udp, kickoff, (_, _) => throw new InvalidOperationException("Unexpected referee read."),
            diagnostics, CancellationToken.None));

        var confirmed = kickoff with { MatchedAtTimestamp = 0, ApiSnapshot = kickoff.ApiSnapshot! with { Phase = GameControllerMatchPhase.Kickoff } };
        var stop = WindowsRunningSample(210, 3, 45, Referee.Types.Command.Stop);
        await Assert.ThrowsAsync<InvalidOperationException>(() => WindowsDevelopmentMatch.WaitForVerifiedRunningAsync(
            kickoff.Udp, confirmed, (_, _) => Task.FromResult(stop), diagnostics, CancellationToken.None, new KickoffTestClock()));
    }

    /// <summary>同じ試合の新しい観測2件でプレー中の残り時間が減った場合に進行を認め、古い観測や制御情報・配信元の不一致では認めないことを確認します。</summary>
    [Theory]
    [InlineData("normal", true)]
    [InlineData("opening_out_no_success_stop", true)]
    [InlineData("no_clock_decrease", false)]
    [InlineData("mismatched_gc", false)]
    [InlineData("stale_baseline", false)]
    [InlineData("mismatched_source", false)]
    public void ContinuedClockRequiresTwoFreshMatchingRunningObservations(string scenario, bool expected)
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var progress = new RefereeMatchProgress();
        var kickoff = WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart).Udp;
        progress.RecordInitialKickoff(kickoff);
        bool Observe(RefereeLifecycleObservation sample) =>
            WindowsDevelopmentMatch.ObserveContinuedClock(kickoff, progress, sample, diagnostics);

        if (scenario == "normal")
        {
            Assert.False(Observe(WindowsRunningSample(210, 2, 45, kickoff.Command)));
            Assert.True(Observe(WindowsRunningSample(220, 2, 44, kickoff.Command)));
            return;
        }

        Assert.False(Observe(WindowsRunningSample(210, 3, 45, Referee.Types.Command.Stop)));
        Assert.False(Observe(WindowsRunningSample(220, 4, 45, Referee.Types.Command.BallPlacementBlue)));
        var direct = Referee.Types.Command.DirectFreeBlue;
        var first = WindowsRunningSample(scenario == "stale_baseline" ? 199ul : 240ul, 6, 44, direct);
        if (scenario == "mismatched_gc")
            first = first with { ApiSnapshot = first.ApiSnapshot! with { CommandForTeam = "YELLOW" } };
        if (scenario == "mismatched_source")
            first = first with { Udp = first.Udp with { SourceIdentifier = "other" } };
        Assert.False(Observe(first));
        Assert.Equal(expected, Observe(WindowsRunningSample(250, 6, scenario == "no_clock_decrease" ? 44 : 43, direct)));
        Assert.Equal(expected, progress.Evidence is not null);
    }

    /// <summary>最初に確認したプレー中の観測を基準とし、同じ指令・同じハーフの新しいパケットで時計が減れば、直後に STOP が届いても進行の記録を保持することを確認します。</summary>
    [Theory]
    [InlineData("fresh_decrease", true)]
    [InlineData("no_initial_clock", false)]
    [InlineData("no_later_clock", false)]
    [InlineData("older_packet", false)]
    [InlineData("same_packet", false)]
    [InlineData("same_clock", false)]
    [InlineData("new_command", false)]
    [InlineData("new_half", false)]
    public void VerifiedInitialRunningSeedsClockProgressBeforeImmediateOut(string scenario, bool expected)
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var progress = new RefereeMatchProgress();
        var running = WindowsRunningSample(200, 2, 45, Referee.Types.Command.NormalStart);
        if (scenario == "no_initial_clock")
            running = running with { Udp = running.Udp with { StageTimeLeftMicroseconds = null } };

        progress.RecordInitialRunning(running);
        Assert.Null(progress.Evidence);

        var packet = scenario switch { "older_packet" => 199ul, "same_packet" => 200ul, _ => 210ul };
        var later = scenario == "new_command"
            ? WindowsRunningSample(packet, 3, 44, Referee.Types.Command.DirectFreeBlue)
            : WindowsRunningSample(packet, 2, scenario == "same_clock" ? 45 : 44, Referee.Types.Command.NormalStart);
        if (scenario == "no_later_clock")
            later = later with { Udp = later.Udp with { StageTimeLeftMicroseconds = null } };
        if (scenario == "new_half")
            later = later with
            {
                Udp = later.Udp with { Stage = Referee.Types.Stage.NormalSecondHalf },
                ApiStage = "NORMAL_SECOND_HALF",
                ApiSnapshot = later.ApiSnapshot! with { Stage = "NORMAL_SECOND_HALF" },
            };

        Assert.Equal(expected, WindowsDevelopmentMatch.ObserveContinuedClock(running.Udp, progress, later, diagnostics));
        var evidence = progress.Evidence;
        var stop = WindowsRunningSample(220, 4, 44, Referee.Types.Command.Stop);
        Assert.False(WindowsDevelopmentMatch.ObserveContinuedClock(running.Udp, progress, stop, diagnostics));
        Assert.Same(evidence, progress.Evidence);
        if (expected)
        {
            Assert.Equal(200ul, evidence!.First.PacketTimestamp);
            Assert.Equal(210ul, evidence.Later.PacketTimestamp);
        }
        else
        {
            Assert.Null(evidence);
        }
    }

    /// <summary>残り時間がゼロや負数の場合は、先に正の残り時間を観測していれば進行を認め、時刻の欠落はゼロとみなさないことを確認します。</summary>
    [Theory]
    [InlineData(0L, 1_000L, true)]
    [InlineData(-1L, 1_000L, true)]
    [InlineData(0L, null, false)]
    [InlineData(-1L, 0L, false)]
    [InlineData(null, 1_000L, false)]
    public void ExplicitZeroOrNegativeClockRequiresPositiveBaseline(long? laterClock, long? firstClock, bool expected)
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var progress = new RefereeMatchProgress();
        var first = WindowsRunningSample(200, 2, 1, Referee.Types.Command.NormalStart);
        var later = WindowsRunningSample(210, 2, 1, Referee.Types.Command.NormalStart);
        first = first with { Udp = first.Udp with { StageTimeLeftMicroseconds = firstClock } };
        later = later with { Udp = later.Udp with { StageTimeLeftMicroseconds = laterClock } };

        progress.RecordInitialRunning(first);
        Assert.Equal(expected, WindowsDevelopmentMatch.ObserveContinuedClock(first.Udp, progress, later, diagnostics));
        if (expected)
            Assert.Equal(TimeSpan.FromMicroseconds(laterClock!.Value), progress.Evidence!.Later.StageTimeLeft);
        else
            Assert.Null(progress.Evidence);
    }

    /// <summary>1秒のハーフで API の残り時間が変わらなくても、審判の時計が1秒から835,125マイクロ秒に減れば進行を認めることを確認します。</summary>
    [Fact]
    public void OneSecondHalfUsesRefereeClockWhenTheMatchedApiClockDoesNotChange()
    {
        var diagnostics = new WindowsMatchStartDiagnostics();
        var progress = new RefereeMatchProgress();
        var kickoff = WindowsRunningSample(200, 2, 1, Referee.Types.Command.NormalStart);
        var later = WindowsRunningSample(210, 2, 1, Referee.Types.Command.NormalStart);
        later = later with { Udp = later.Udp with { StageTimeLeftMicroseconds = 835_125 } };

        progress.RecordInitialRunning(kickoff);
        Assert.True(WindowsDevelopmentMatch.ObserveContinuedClock(kickoff.Udp, progress, later, diagnostics));
        Assert.Equal(TimeSpan.FromSeconds(1), progress.Evidence!.First.StageTimeLeft);
        Assert.Equal(TimeSpan.FromMicroseconds(835_125), progress.Evidence.Later.StageTimeLeft);
    }

    internal static RefereeLifecycleObservation WindowsRunningSample(ulong packet, uint counter, int seconds,
        Referee.Types.Command command)
    {
        var (kind, phase, team) = command switch
        {
            Referee.Types.Command.Stop => (GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, (string?)null),
            Referee.Types.Command.BallPlacementBlue => (GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement, "BLUE"),
            Referee.Types.Command.DirectFreeBlue => (GameControllerCommandKind.Direct, GameControllerMatchPhase.Running, "BLUE"),
            _ => (GameControllerCommandKind.NormalStart, GameControllerMatchPhase.Running, null),
        };
        var sample = Sample(packet, seconds, phase.ToString());
        var api = new GameControllerMatchSnapshot(kind, phase, sample.ApiStage, sample.ApiStageTimeLeft,
            BlueScore: 0, YellowScore: 0, CommandForTeam: team, PhaseForTeam: team,
            BlueTeamName: "Blue", YellowTeamName: "Yellow");
        return sample with
        {
            Udp = sample.Udp with { Command = command, CommandCounter = counter, SourceIdentifier = "gc",
                BlueTeamName = "Blue", YellowTeamName = "Yellow", StageTimeLeftMicroseconds = seconds * 1_000_000L },
            ApiCommand = kind.ToString(),
            ApiSnapshot = api,
        };
    }

    /// <summary>準備中・同一パケット・時計の不変・別ハーフでは進行とせず、プレー中の新しいパケットで残り時間が44秒から43秒に減ると進行とすることを確認します。</summary>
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

    /// <summary>開始後の時計が期限内に進まない場合、型付き診断でも開始失敗として扱うことを確認します。</summary>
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

    /// <summary>終了直前に停止通知が届いても、保存する試合結果に従って型付き終了記録を判定することを確認します。</summary>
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

    /// <summary>周回の時刻には比較元でなく、今回の観測時刻または失敗時刻を使うことを確認します。</summary>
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

    /// <summary>初回キックオフで UDP の次指令がない、対象チームが不明・不一致、または操作が禁止・問題ありの場合は開始候補から外すことを確認します。</summary>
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

    /// <summary>初回以降は検出とトラッカー両方の受信件数が増え、情報が古くない場合だけ通信の継続を認めることを確認します。</summary>
    [Fact]
    public void FirstKickoffEvaluationPreservesTheFirstUnmetCondition()
    {
        var evaluation = WindowsDevelopmentMatch.EvaluateFirstKickoffOffer(
            new("Halt", "Stop", "WRONG_STAGE", TimeSpan.Zero, []),
            Referee.Types.Command.PrepareKickoffBlue);
        Assert.False(evaluation.IsReady);
        Assert.Equal("controller_command_not_stop", evaluation.FirstRejectionReason);
    }

    /// <summary>初回キックオフの提示待ちで、API 読み取り失敗と再試行待ちの取り消しを区別することを確認します。</summary>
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

    /// <summary>キックオフ周回に、接続終了時刻でなく状態を取得した時刻を残すことを確認します。</summary>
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

    /// <summary>初回キックオフ待ちの周回に、WebSocket 読み取りの失敗種別と時刻を残すことを確認します。</summary>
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

    /// <summary>接続終了が遅れても、初回キックオフ待ちの外部取り消しの時刻が変わらないことを確認します。</summary>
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

    /// <summary>診断で計測した時刻を、従来の結果オブジェクトに混ぜないことを確認します。</summary>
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

    /// <summary>送信後の比較に使った時刻を、前周回の UDP 時刻と分けて JSON に残すことを確認します。</summary>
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

    /// <summary>Crane でボールの追跡検出と自チームのロボットの追跡利用可が両方とも真の場合にだけ追跡を確認できたとすることを確認します。</summary>
    [Theory]
    [InlineData("ball_info:\n  tracker_detected: true\nrobot_info_ours:\n- id: 0\n  available_tracker: true\n", true)]
    [InlineData("ball_info:\n  tracker_detected: true\nrobot_info_ours:\n- id: 0\n  available_tracker: false\n", false)]
    [InlineData("ball_info:\n  tracker_detected: false\nrobot_info_ours:\n- id: 0\n  available_tracker: true\n", false)]
    public void CraneProbeRequiresBothTrackerFlags(string output, bool expected) =>
        Assert.Equal(expected, WindowsDevelopmentMatch.HasCraneTracker(output));

    /// <summary>標準試合のイメージ ID と選択されたマニフェスト、OS・アーキテクチャーを照合し、実行時 ID の欠落と不一致を区別することを確認します。</summary>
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

    /// <summary>実行中のイメージの検証成功と不一致を区別し、照合に使った値を JSON とログに残すことを確認します。</summary>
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

    /// <summary>コンテナの調査に失敗しても事前確認の情報とコンテナ ID は JSON に残し、実行時イメージは補わずに失敗をログに出すことを確認します。</summary>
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

    /// <summary>ローカルの UDP 中継で実行時イメージを取得できなければ、対象コンテナ ID を保存してイメージの欠落を失敗として記録することを確認します。</summary>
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

    /// <summary>固定サービスの事前確認でイメージ ID が欠けていると、実行時イメージを記録せずに事前確認の不備を報告することを確認します。</summary>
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

    /// <summary>診断ログの出力が失敗しても、合格結果と実行 ID を保存して失敗扱いせずにアプリケーションを停止することを確認します。</summary>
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

    /// <summary>所有者が違うコンテナは所有権の不一致として扱い、そのイメージ情報を読み取らず JSON やログにも含めないことを確認します。</summary>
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
            var diagnostics = new WindowsMatchStartDiagnostics(loopDecisionSink: _ => { writerAttempts++; return false; });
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
            var startDiagnostics = new WindowsMatchStartDiagnostics(loopDecisionSink: sender.TryEnqueue);
            var continuationDiagnostics = new List<RefereeContinuationDiagnostic>();
            var kickoff = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 1,
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 1);
            var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 2,
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 2,
                NextCommand: Referee.Types.Command.ForceStart);
            var mismatch = new RefereeLifecycleObservation(1, stop, "Stop", "Stop", "POST_GAME", null);
            var postGame = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 3,
                Stage: Referee.Types.Stage.PostGame, PacketTimestamp: 4,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true);
            var observations = new LocalLifecycleObservationSource(
                mismatch,
                mismatch with { RequestSequence = 2, Udp = stop with { PacketTimestamp = 3 } },
                new(3, postGame, "Stop", "Stop", "POST_GAME", null,
                    new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "POST_GAME",
                        BlueScore: 0, YellowScore: 0)));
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

    /// <summary>配置の観測に NaN があっても、試合終了に達して成功結果を保存することを確認します。</summary>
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
                Stage: Referee.Types.Stage.PostGame, PacketTimestamp: 320,
                HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true);
            var observations = new LocalLifecycleObservationSource(
                new(1, placement, "BallPlacement", "BallPlacement", "NORMAL_FIRST_HALF", TimeSpan.FromSeconds(4),
                    new(GameControllerCommandKind.BallPlacement, GameControllerMatchPhase.BallPlacement,
                        "NORMAL_FIRST_HALF", PlacementX: invalid, PlacementY: invalid)),
                new(2, postGame, "Stop", "Stop", "POST_GAME", null,
                    new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "POST_GAME",
                        BlueScore: 0, YellowScore: 0)));
            var driver = new RefereeDriverFixture(new SingleRefereeCommandSource(placement),
                new NoopGameControllerClient(), observations);
            var writerAttempts = 0;
            var diagnostics = new WindowsMatchStartDiagnostics(loopDecisionSink: _ => { writerAttempts++; return false; });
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

    /// <summary>UDP の受信時刻と、それより遅い API の取得時刻を分けて観測することを確認します。</summary>
    [Fact]
    public async Task LifecycleObservationSeparatesUdpReceiveAndDelayedApiAcquisitionTimes()
    {
        var clock = new KickoffTestClock { Microseconds = 1_000_000 };
        var receivedAt = clock.GetUtcNow();
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 700,
            YellowTeamName: "ibis", Stage: Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: 5, ReceivedAtUtc: receivedAt) { ReceivedAtTimestamp = clock.GetTimestamp() };
        var source = new SingleRefereeCommandSource(udp);
        var apiRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var apiCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string response = """{"matchState":{"command":{"type":"NORMAL_START"},"gameState":{"type":"RUNNING"},"stage":"NORMAL_FIRST_HALF","teamState":{"BLUE":{"goals":0},"YELLOW":{"goals":0}}}}""";
        var client = new GameControllerStateClient(new Uri("ws://gc/api/control"), async (_, token) =>
        {
            apiCallStarted.TrySetResult();
            await apiRelease.Task.WaitAsync(token);
            return new LifecycleWebSocket(response);
        }, timeProvider: clock);
        var lifecycle = new ComposeRefereeObservation(source, client, "ibis");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = lifecycle.WaitForNextAsync(40, timeout.Token);
        await apiCallStarted.Task.WaitAsync(timeout.Token);
        clock.Microseconds += 25_000;
        var apiAcquiredAt = clock.GetUtcNow();
        apiRelease.SetResult();
        var observation = await pending;

        Assert.Equal(receivedAt, observation.Udp.ReceivedAtUtc);
        Assert.Equal(apiAcquiredAt, observation.ApiAcquiredAtUtc);
        Assert.Equal(41, observation.RequestSequence);
        Assert.Equal(700u, observation.Udp.CommandCounter);
        Assert.NotEqual((long)observation.Udp.CommandCounter, observation.RequestSequence);
    }

    /// <summary>後半の準備を繰り返し観測しても送信は一度で、判定は各周回に残ることを確認します。</summary>
    [Fact]
    public async Task RepeatedSecondHalfPreparationObservationRecordsOneSendAndPerLoopResult()
    {
        var udp = new RefereeCommandSnapshot(Referee.Types.Command.PrepareKickoffBlue, 90,
            Stage: Referee.Types.Stage.NormalSecondHalfPre, BlueTeamOnPositiveHalf: true);
        var records = new List<RefereeLoopDecisionRecord>();
        var sends = 0;
        var compose = new ComposeMatchUdp((_, arguments) =>
        {
            Assert.Contains("--send-simulator-control", arguments);
            sends++;
            return Task.FromResult(string.Empty);
        });

        var first = new RefereeLoopDecisionCapture("continuation", 1, 5, udp);
        await compose.PrepareSecondHalfAsync(udp, CancellationToken.None, first);
        first.Emit(records.Add);
        var second = new RefereeLoopDecisionCapture("continuation", 2, 6, udp);
        await compose.PrepareSecondHalfAsync(udp, CancellationToken.None, second);
        second.Emit(records.Add);

        Assert.Equal(1, sends);
        Assert.Equal(["send_completed_locally", "already_completed"], records.Select(r => r.FixturePreparationSendOutcome));
        Assert.Equal([true, true], records.Select(r => r.FixturePreparationPerformed));
        Assert.Contains(records[0].ActionEvidence!, evidence => evidence.EventName == "fixture_preparation" && evidence.Outcome == "send_in_progress");
        Assert.Contains(records[0].ActionEvidence!, evidence => evidence.EventName == "fixture_preparation" && evidence.Outcome == "send_completed_locally");
        Assert.Contains(records[1].ActionEvidence!, evidence => evidence.EventName == "fixture_preparation" && evidence.Outcome == "already_completed");
    }

    /// <summary>初回キックオフの指令番号が違う場合、汎用の失敗ではなく固有の理由を残すことを確認します。</summary>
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

    /// <summary>Windows 試合診断ではホスト実行を選び、通常の試合起動と補助なし Compose または常駐指定との併用は拒否することを確認します。</summary>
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

    /// <summary>Docker 試合の起動指定ではホスト実行や Windows 診断を選ばず、標準構成に青の TIGERs と TIGERs の自動審判を含めることを確認します。</summary>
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

    /// <summary>試験が管理するネットワーク名前空間の審判パケットから得点の有無を読み取ること。</summary>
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
            Yellow = new() { Name = "crane", Score = 0 },
            Blue = new() { Name = "ibis", Score = 10 },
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
        Assert.True(sample.HasBlueTeamInfo);
        Assert.True(sample.HasYellowTeamInfo);
        Assert.True(sample.HasBlueScore);
        Assert.True(sample.HasYellowScore);
        Assert.Equal(10u, sample.BlueScore);
        Assert.Equal(0u, sample.YellowScore);
        Assert.NotNull(sample.ReceivedAtTimestamp);
        Assert.InRange(sample.ReceivedAtUtc!.Value, DateTimeOffset.UtcNow.AddSeconds(-10), DateTimeOffset.UtcNow.AddSeconds(1));
    }

    /// <summary>審判から届いた残り時間が未指定なら null とし、明示されたゼロとは区別することを確認します。</summary>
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

    /// <summary>受信時刻が不明でも、正しい審判パケットを破棄しないことを確認します。</summary>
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

    /// <summary>通常開始のローカル送信完了、試合制御の初期出力、同一試合の審判通知を区別し、送信の効果は未確認と記録することを確認します。</summary>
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

    /// <summary>通常開始の未送信・送信失敗で結果不明・ローカル送信完了を区別し、照合できなかった審判通知は未検証と記録することを確認します。</summary>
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

    /// <summary>キックオフ時に試合と整合する UDP パケットと未確認のパケットを区別すること。</summary>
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
        using var udp = new UdpRefereeCommandSource(receiver, timeProvider: clock);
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
            (_, _) => Task.FromResult<WebSocket>(new RefereeDriverNetworkAdapterTests.RecordingWebSocket(output)), timeProvider: clock);
        var observation = new ComposeRefereeObservation(source, api, "crane", diagnostics.RecordMatchConsistentReferee,
            requireFreshPacketTimestamp: false);

        var preparation = await source.WaitForChangeAsync(null, CancellationToken.None);
        Assert.Equal(baseline.Blue.Name, preparation.BlueTeamName);
        Assert.Equal(baseline.SourceIdentifier, preparation.SourceIdentifier);
        Assert.Equal(90ul, preparation.CommandTimestamp);
        clock.Microseconds = kind == "wall_step" ? 100 : 30;
        await control.SendContinueActionAsync(GameControllerContinueAction.NormalStart, CancellationToken.None);
        clock.Microseconds = kind == "wall_step" ? 300 : 180;
        var matched = await observation.WaitForNextAsync(0, CancellationToken.None);
        Assert.Equal(clock.GetTimestamp(), matched.MatchedAtTimestamp);
        diagnostics.Finish("start_timeout");

        var matchConsistent = kind is "correlated" or "wall_step";
        Assert.Equal(matchConsistent, logger.Entries.Any(line =>
            line.Contains("status=match_consistent_packet_observed", StringComparison.Ordinal)));
        Assert.Contains(logger.Entries, line => line.Contains(matchConsistent
            ? "udp=match_consistent_packet_observed effect=unconfirmed"
            : "udp=unverified_packet_observed effect=unconfirmed", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, line => line.Contains("applied", StringComparison.Ordinal));
    }

    /// <summary>キックオフの判定が期限内かどうかと API・UDP の各残り時間を要約に出し、欠けた値は null と表示することを確認します。</summary>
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

    /// <summary>接続の終了処理が待たされても、その前に送信完了・失敗・未送信の別を一度だけ報告することを確認します。</summary>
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

    /// <summary>期限後に得た初期出力や送信完了の情報を期限時点の結果に含めず、同じ試行の遅延記録として残すことを確認します。</summary>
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

    /// <summary>試合制御の初期出力を受けてから書き込み前にキャンセルされると、ソケットで送信せず未送信と記録することを確認します。</summary>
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

    /// <summary>指令を送る前に期限が切れた場合は操作履歴を残さず、通常開始は未送信、制御側は未要求、審判通知は未観測と要約することを確認します。</summary>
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

    /// <summary>初期配置の送信を相手の受領とは扱わず、Vision の復号件数の増加、送信完了と受信の前後関係、観測失敗を区別することを確認します。</summary>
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

    /// <summary>標準試合の前後半で確認済みの Docker エンジンを使い、入れ替わった時点から配置を送らず、正常時はボールだけを中央に置くことを確認します。</summary>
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
        var firstHalfPacket = udp.CreateKickoffSetupCommand(false);
        var setup = SimulatorCommand.Parser.ParseFrom(firstHalfPacket).Control;
        Assert.Equal(expectedEngine is null ? 22 : 0, setup.TeleportRobot.Count);
        Assert.Equal(0f, setup.TeleportBall.X);
        Assert.Equal(0f, setup.TeleportBall.Y);
        Assert.Equal(0f, setup.TeleportBall.Z);
        Assert.Equal(0f, setup.TeleportBall.Vx);
        Assert.Equal(0f, setup.TeleportBall.Vy);
        Assert.Equal(0f, setup.TeleportBall.Vz);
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
        {
            var packet = SimulatorCommand.Parser.ParseFrom(Convert.FromBase64String(runner.Placements[1].Payload));
            Assert.Equal(expectedEngine is null ? 22 : 0, packet.Control.TeleportRobot.Count);
            Assert.Equal(0f, packet.Control.TeleportBall.X);
            Assert.Equal(0f, packet.Control.TeleportBall.Y);
            Assert.Equal(0f, packet.Control.TeleportBall.Z);
        }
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

    /// <summary>所有する UDP 中継の実行ファイルへシミュレーター制御用の引数と元のデータの Base64 表現を渡すことを確認します。</summary>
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

    /// <summary>正式なボール配置では通常の制御送信とは異なる記録用引数で指定された中継先へデータを渡すことを確認します。</summary>
    [Fact]
    public void OfficialPlacementUsesItsSeparateEvidenceArgument()
    {
        byte[] packet = [9, 8, 7];

        var arguments = WindowsDevelopmentMatch.CreateOfficialPlacementCommand("owned-transfer", packet);

        Assert.Equal(new[]
        {
            "exec", "owned-transfer", "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll",
            SimulatorControlDatagramSender.EvidenceSendOption, Convert.ToBase64String(packet),
        }, arguments);
        Assert.NotEqual("--send-simulator-control", SimulatorControlDatagramSender.EvidenceSendOption);
    }

    /// <summary>正式な配置では起動時の送信先を維持し、成功やキャンセルでは診断せず、送信失敗時だけ追加で診断することを確認します。</summary>
    [Theory]
    [InlineData("success", 1)]
    [InlineData("exit_failure", 2)]
    [InlineData("exception", 2)]
    [InlineData("diagnostic_failure", 2)]
    [InlineData("diagnostic_timeout", 2)]
    [InlineData("cancelled", 1)]
    public async Task OfficialPlacementKeepsTheStartupTargetAndOnlyDiagnosesFailure(string scenario, int calls)
    {
        var stack = new ComposeSimulationStack("original-match", "original.yml", "original-docker",
            "mutable-context", windowsMatchEngineId: "original-engine");
        var transferId = new string('a', 64);
        byte[] payload = [9, 8, 7];
        var logger = new RecordingLogger<WindowsOfficialOutPlacement>();
        using var cancellation = new CancellationTokenSource();
        var runner = new OfficialPlacementRunner(async (executable, arguments, token) =>
        {
            Assert.Equal("original-docker", executable);
            Assert.Equal(new[] { "--host", "npipe:////./pipe/dockerDesktopLinuxEngine" }, arguments.Take(2));
            if (arguments[2] == "exec")
            {
                Assert.Equal(WindowsDevelopmentMatch.CreateOfficialPlacementCommand(transferId, payload), arguments[2..]);
                if (scenario == "exception")
                    throw new IOException("send outcome unknown");
                if (scenario == "cancelled")
                {
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                return new(scenario == "success" ? 0 : 23, "", "private diagnostic detail");
            }
            Assert.Equal(new[] { "inspect", "--type", "container", "--format", "{{.State.Running}}", transferId }, arguments[2..]);
            Assert.True(token.CanBeCanceled);
            if (scenario == "diagnostic_timeout")
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (scenario == "diagnostic_failure")
                throw new IOException("private diagnostic detail");
            return new(0, "false", "");
        });

        Task<SimulatorControlSendEvidence> Send() => WindowsDevelopmentMatch.SendOfficialPlacementAsync(
            stack, runner, transferId, payload, logger, cancellation.Token);
        if (scenario == "exception")
            Assert.Equal("send outcome unknown", (await Assert.ThrowsAsync<IOException>(Send)).Message);
        else if (scenario == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Send);
        else
            Assert.Equal(scenario == "success" ? "local_send_completed" : "local_send_not_confirmed", (await Send()).Result);

        Assert.Equal(calls, runner.Calls);
        if (calls == 1)
            Assert.Empty(logger.Entries);
        else
            Assert.DoesNotContain("private diagnostic detail", Assert.Single(logger.Entries));
    }

    private sealed class OfficialPlacementRunner(
        Func<string, string[], CancellationToken, Task<ComposeCommandResult>> run) : IComposeCommandRunner
    {
        internal int Calls { get; private set; }

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            Calls++;
            return run(executable, arguments.ToArray(), token);
        }

        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }

    /// <summary>失敗後の診断が完了しなくても待ち続けず、診断をキャンセルして元の例外または終了値と標準エラーを返すことを確認します。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OfficialPlacementReturnsOriginalFailureWhenDiagnosticRunnerDoesNotReap(
        bool shortMatchDeadline, bool sendThrows)
    {
        var stack = new ComposeSimulationStack("original-match", "original.yml", "original-docker",
            "mutable-context", windowsMatchEngineId: "original-engine");
        var transferId = new string('a', 64);
        var diagnosticStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedDiagnostic = new TaskCompletionSource<ComposeCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualDeadlineClock();
        var matchTimeout = shortMatchDeadline ? TimeSpan.FromMilliseconds(150) : Timeout.InfiniteTimeSpan;
        using var matchDeadline = new CancellationTokenSource(matchTimeout, clock);
        var sendFailure = new IOException("original send exception");
        var watchdog = TimeSpan.FromSeconds(10);
        var runner = new OfficialPlacementRunner(async (_, arguments, token) =>
        {
            if (arguments[2] == "exec")
            {
                if (sendThrows)
                    throw sendFailure;
                return new ComposeCommandResult(23, "send output", "send stderr");
            }

            Assert.Equal("inspect", arguments[2]);
            diagnosticStarted.TrySetResult(token);
            return await delayedDiagnostic.Task;
        });

        var send = WindowsDevelopmentMatch.SendOfficialPlacementAsync(stack, runner, transferId,
            [9, 8, 7], new RecordingLogger<WindowsOfficialOutPlacement>(), matchDeadline.Token, clock);
        try
        {
            var diagnosticToken = await diagnosticStarted.Task.WaitAsync(watchdog);
            var deadline = shortMatchDeadline ? matchTimeout : TimeSpan.FromSeconds(2);
            var tick = TimeSpan.FromTicks(1);
            clock.Advance(deadline - tick);
            Assert.False(diagnosticToken.IsCancellationRequested);
            Assert.False(send.IsCompleted);

            clock.Advance(tick);
            Assert.True(diagnosticToken.IsCancellationRequested);
            Assert.False(delayedDiagnostic.Task.IsCompleted);

            if (sendThrows)
            {
                var exception = await Assert.ThrowsAsync<IOException>(() => send.WaitAsync(watchdog));
                Assert.Same(sendFailure, exception);
            }
            else
            {
                var result = await send.WaitAsync(watchdog);
                Assert.Equal("local_send_not_confirmed", result.Result);
                Assert.Equal(23, result.DockerExitCode);
                Assert.Equal("send stderr", result.DockerStandardError);
            }
            Assert.Equal(2, runner.Calls);
        }
        finally
        {
            delayedDiagnostic.TrySetException(new IOException("late diagnostic failure"));
        }
    }

    /// <summary>起動時に対象試合のコンテナと Docker 接続先を確認し、所有者やイメージ、ネットワーク名前空間、エンジンなどが異なる場合は拒否することを確認します。</summary>
    [Theory]
    [InlineData("valid")]
    [InlineData("short_id")]
    [InlineData("replaced_at_startup")]
    [InlineData("wrong_owner")]
    [InlineData("wrong_image")]
    [InlineData("wrong_namespace")]
    [InlineData("wrong_endpoint")]
    [InlineData("wrong_engine")]
    public async Task OfficialPlacementVerifiesTheOriginalMatchOnceAtStartup(string scenario)
    {
        var stack = new ComposeSimulationStack("original-match", "original.yml", "original-docker",
            "mutable-context", stackId: "original-stack", runId: "original-run", windowsMatchEngineId: "A");
        string[] roles = [ComposeSimulationStack.OwnerServiceName, "simulator", "game-controller", "development-udp-transfer"];
        var images = roles.Select((role, index) => new WindowsMatchRunningImageEvidence(role,
            scenario == "short_id" ? "short-id" : new string((char)('a' + index), 64),
            null, null, null, null, false, "sha256:original-image", null, "verified", null)).ToArray();
        var startupFinished = false;
        var runner = new OfficialPlacementRunner((executable, args, _) =>
        {
            Assert.Equal(stack.DockerExecutable, executable);
            if (startupFinished)
            {
                // Context now points elsewhere, the tag has been rebuilt and the Compose service
                // could have a replacement ID. No discovery may run; exec still uses the original ID.
                Assert.Equal(new[] { "--host", "npipe:////./pipe/dockerDesktopLinuxEngine" }, args.Take(2));
                Assert.Equal("exec", args[2]);
                Assert.Equal(images[^1].ContainerId, args[3]);
                return Task.FromResult(new ComposeCommandResult(0, "", ""));
            }
            Assert.Equal(new[] { "--context", "mutable-context" }, args.Take(2));
            var output = args[2..] switch
            {
                ["compose", "--project-name", "original-match", "--file", "original.yml", "ps", "--quiet", var role] =>
                    scenario == "replaced_at_startup" ? "replacement-id" : images.Single(image => image.Service == role).ContainerId!,
                ["context", "inspect", ..] => scenario == "wrong_endpoint" ? "tcp://other-engine:2375" :
                    "npipe:////./pipe/dockerDesktopLinuxEngine",
                ["info", ..] => $"{(scenario == "wrong_engine" ? "B" : "A")}|linux|amd64|29.1.0|Docker Desktop",
                ["inspect", "--type", "container", "--format", "{{json .}}", var id] => Inspect(id),
                ["exec", var id, "readlink", "/proc/self/ns/net"] =>
                    scenario == "wrong_namespace" && id == images[^1].ContainerId ? "net:[2]" : "net:[1]",
                _ => throw new NotSupportedException(),
            };
            return Task.FromResult(new ComposeCommandResult(0, output, ""));
        });
        Task<string> Verify() => WindowsDevelopmentMatch.VerifyOfficialPlacementTargetAsync(stack, runner, images, CancellationToken.None);
        if (scenario != "valid")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Verify);
            return;
        }

        var transferId = await Verify();
        Assert.Equal(images[^1].ContainerId, transferId);
        Assert.Equal(22, runner.Calls);
        startupFinished = true;
        await WindowsDevelopmentMatch.SendOfficialPlacementAsync(stack, runner, transferId, [9, 8, 7],
            new RecordingLogger<WindowsOfficialOutPlacement>(), CancellationToken.None);
        Assert.Equal(23, runner.Calls);

        string Inspect(string id) => JsonSerializer.Serialize(new
        {
            Id = id,
            Image = scenario == "wrong_image" ? "sha256:other-image" : "sha256:original-image",
            Config = new { Labels = new Dictionary<string, string>
            {
                [DockerContainerSpec.OwnerLabel] = DockerContainerSpec.OwnerValue,
                [DockerContainerSpec.StackLabel] = stack.StackId,
                [DockerContainerSpec.RunLabel] = scenario == "wrong_owner" ? "other-run" : stack.RunId,
                ["com.docker.compose.project"] = stack.ProjectName,
                ["com.docker.compose.service"] = images.Single(image => image.ContainerId == id).Service,
            } },
        });
    }

    /// <summary>従来の送信方法では標準出力を空に保ち、記録付きの送信方法ではローカル送信完了と送信バイト数を出力することを確認します。</summary>
    [Fact]
    public async Task LegacyControlOptionStaysSilentWhileEvidenceOptionWritesPlacementReceipt()
    {
        var payload = Convert.ToBase64String(new byte[] { 9, 8, 7 });
        var assembly = typeof(SimulatorControlDatagramSender).Assembly.Location;

        var legacy = await RunTransferCommandAsync(assembly, "--send-simulator-control", payload);
        var placement = await RunTransferCommandAsync(assembly,
            SimulatorControlDatagramSender.EvidenceSendOption, payload);

        Assert.Equal(0, legacy.ExitCode);
        Assert.Equal("", legacy.StandardOutput);
        Assert.Equal(0, placement.ExitCode);
        using var receipt = JsonDocument.Parse(placement.StandardOutput);
        Assert.Equal("local_send_completed", receipt.RootElement.GetProperty("result").GetString());
        Assert.Equal(3, receipt.RootElement.GetProperty("sentBytes").GetInt32());
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunTransferCommandAsync(
        string assembly, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(assembly);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start transfer CLI.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var standardOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var standardError = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await standardOutput, await standardError);
    }

    /// <summary>短縮試合の入力を出力先に用意し、前後半各45秒・準備の制限時間3秒・黄チーム名 crane・前半開始前の状態を設定することを確認します。</summary>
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

    private sealed class RecordingLogger<T>(Action<string>? onLog = null) : ILogger<T>
    {
        internal List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var entry = formatter(state, exception);
            Entries.Add(entry);
            onLog?.Invoke(entry);
        }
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

    private sealed class KickoffDeadlineTestClock : KickoffTestClock
    {
        private Action? fire;
        private readonly Dictionary<TimeSpan, Action> timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            fire = () => callback(state);
            timers[dueTime] = fire;
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        internal void FireLatestDeadline() => fire!();
        internal void FireDeadline(TimeSpan budget) => timers[budget]();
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

    private sealed class FailingTextWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("stdout is unavailable");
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
