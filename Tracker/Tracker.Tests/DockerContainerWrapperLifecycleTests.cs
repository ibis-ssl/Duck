using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duck.Testing.AppHost;
using Google.Protobuf;

namespace Tracker.Tests;

/// <summary>模擬 Docker を使い、コンテナの所有確認、サービスごとの起動判定、復旧と終了処理を検証する。</summary>
public sealed class DockerContainerWrapperLifecycleTests
{
    private const string FullContainerId = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
    private const string AbbreviatedContainerId = "abcdef012345";
    private const string HealthPortLeasePath = "__duck_test_health_port_lease/";
    private const int HealthPortLeaseAttempts = 4;

    /// <summary>起動完了後に取り消すと、所有を確認したコンテナの完全な ID を指定して停止・削除し、15秒未満に正常終了することを確認する。</summary>
    [Fact]
    public async Task GracefulShutdownStopsAndRemovesOnlyTheVerifiedOwnedContainer()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        using var cancellation = new CancellationTokenSource();
        var options = fake.Options();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var run = DockerContainerWrapper.RunAsync(options, cancellation.Token);

        await WaitForReadyAsync(options.HealthPort);
        using var response = await new HttpClient().GetAsync($"http://127.0.0.1:{options.HealthPort}/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        cancellation.Cancel();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15), $"Graceful cleanup exceeded the DCP stop cap: {elapsed.Elapsed}.");

        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains("run --detach", commands);
        Assert.Contains("--network host", commands);
        Assert.Contains("--label duck.aspire.owner=duck-apphost", commands);
        Assert.Contains($"inspect --format {{{{json .}}}} {FullContainerId}", commands);
        Assert.Contains($"top {FullContainerId}", commands);
        Assert.Contains($"stop --time 3 {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
        Assert.DoesNotContain("rm --force -", commands);
    }

    /// <summary>作成中に取り消しても、実行ラベルでコンテナを探し、所有を確認して削除した後に正常終了することを確認する。</summary>
    [Fact]
    public async Task CancellationDuringCreateDiscoversAndCleansTheExactLabelOwner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: true, foreignImage: false);
        using var cancellation = new CancellationTokenSource();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var run = DockerContainerWrapper.RunAsync(fake.Options(), cancellation.Token);

        await WaitUntilAsync(() => File.Exists(fake.TracePath) && File.ReadAllText(fake.TracePath).Contains("run --detach", StringComparison.Ordinal));
        cancellation.Cancel();

        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15), $"Create cancellation cleanup exceeded the DCP stop cap: {elapsed.Elapsed}.");
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains("ps --all --quiet", commands);
        Assert.Contains("label=duck.aspire.run=run-17", commands);
        Assert.Contains($"inspect --format {{{{json .}}}} {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    /// <summary>作成を取り消した直後に対象が見つからなくても検索を繰り返し、確認した所有コンテナだけを一度削除することを確認する。</summary>
    [Fact]
    public async Task DelayedOwnerDiscoveryRetriesAndCleansOnlyTheExactOwner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(
            slowCreate: true, foreignImage: false, delayedDiscovery: true);
        using var cancellation = new CancellationTokenSource();
        var run = DockerContainerWrapper.RunAsync(fake.Options(), cancellation.Token);
        await WaitUntilAsync(() => File.Exists(fake.TracePath) &&
            File.ReadAllText(fake.TracePath).Contains("run --detach", StringComparison.Ordinal));
        cancellation.Cancel();

        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(8)));
        var commands = File.ReadAllLines(fake.TracePath);
        Assert.True(commands.Count(command => command.StartsWith("ps --all --quiet", StringComparison.Ordinal)) >= 2);
        Assert.Contains(commands, command => command.StartsWith("ps --all --quiet", StringComparison.Ordinal) &&
            command.Contains("label=duck.aspire.run=run-17", StringComparison.Ordinal));
        Assert.Equal(3, commands.Count(command => command.StartsWith($"inspect --format {{{{json .}}}}", StringComparison.Ordinal)));
        Assert.Contains($"inspect --format {{{{json .}}}} {AbbreviatedContainerId}", commands);
        Assert.Equal(1, commands.Count(command => command == $"rm --force {FullContainerId}"));
        Assert.DoesNotContain(commands, command => command.Contains("foreign", StringComparison.Ordinal));
    }

    /// <summary>起動時にコンテナのイメージが想定と違えば、そのコンテナを停止・削除せずに異常終了することを確認する。</summary>
    [Fact]
    public async Task OwnershipMismatchFailsReadinessAndLeavesTheForeignContainerUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: true);

        var exitCode = await DockerContainerWrapper.RunAsync(fake.Options()).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotEqual(0, exitCode);
        var commands = File.ReadAllText(fake.TracePath);
        Assert.DoesNotContain("stop --time", commands);
        Assert.DoesNotContain("rm --force", commands);
    }

    /// <summary>作成の取り消し後に見つけた候補の所有情報が一致しなければ、停止も削除もせずに終了コード1を返すことを確認する。</summary>
    [Fact]
    public async Task CancellationDuringCreateLeavesDiscoveredOwnershipMismatchUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: true, foreignImage: true);
        using var cancellation = new CancellationTokenSource();
        var run = DockerContainerWrapper.RunAsync(fake.Options(), cancellation.Token);
        await WaitUntilAsync(() => File.Exists(fake.TracePath) &&
            File.ReadAllText(fake.TracePath).Contains("run --detach", StringComparison.Ordinal));
        cancellation.Cancel();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(8)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"inspect --format {{{{json .}}}} {AbbreviatedContainerId}", commands);
        Assert.DoesNotContain("stop --time", commands);
        Assert.DoesNotContain("rm --force", commands);
    }

    /// <summary>作成の取り消し後に候補を調べる inspect が失敗したら、停止も削除もせずに終了コード1を返すことを確認する。</summary>
    [Fact]
    public async Task CancellationDuringCreateInspectFailureLeavesCandidateUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: true, foreignImage: false, inspectFailure: true);
        using var cancellation = new CancellationTokenSource();
        var run = DockerContainerWrapper.RunAsync(fake.Options(), cancellation.Token);
        await WaitUntilAsync(() => File.Exists(fake.TracePath) &&
            File.ReadAllText(fake.TracePath).Contains("run --detach", StringComparison.Ordinal));
        cancellation.Cancel();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(8)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"inspect --format {{{{json .}}}} {AbbreviatedContainerId}", commands);
        Assert.DoesNotContain("stop --time", commands);
        Assert.DoesNotContain("rm --force", commands);
    }

    /// <summary>コンテナの停止後に所有者が変わっていたら、削除せずに終了コード1を返すことを確認する。</summary>
    [Fact]
    public async Task OwnershipChangeAfterStopPreventsRemoval()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(
            slowCreate: false, foreignImage: false, changeOwnerOnStop: true);
        using var cancellation = new CancellationTokenSource();
        var options = fake.Options();
        var run = DockerContainerWrapper.RunAsync(options, cancellation.Token);
        await WaitForReadyAsync(options.HealthPort);
        cancellation.Cancel();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(8)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"stop --time 3 {FullContainerId}", commands);
        Assert.Contains($"inspect --format {{{{json .}}}} {FullContainerId}", commands);
        Assert.DoesNotContain($"rm --force {FullContainerId}", commands);
    }

    /// <summary>必要なサービスのプロセスが見つからなければ起動完了とせず、所有コンテナを削除して異常終了することを確認する。</summary>
    [Fact]
    public async Task MissingExpectedServiceProcessPreventsReadinessAndTriggersExactCleanup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        var options = fake.Options() with
        {
            ExpectedProcessName = "process-that-is-not-running",
            StartupTimeoutSeconds = 1,
        };

        var exitCode = await DockerContainerWrapper.RunAsync(options).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotEqual(0, exitCode);
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"top {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    /// <summary>Crane や cm4-sim のプロセスが存在してもサービス固有の確認が通らなければ、起動に失敗しコンテナを削除することを確認する。</summary>
    [Theory]
    [InlineData("crane", "ros2", "ros2 param get /world_model_publisher team_name")]
    [InlineData("cm4-sim", "cm4_sim", "exec " + FullContainerId + " sh -c")]
    public async Task ExpectedProcessWithoutServicePredicatePreventsReadiness(
        string profile,
        string processName,
        string probeCommand)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false, processName: processName);
        var options = fake.Options() with
        {
            ReadinessProfile = profile,
            StartupTimeoutSeconds = 1,
        };

        var exitCode = await DockerContainerWrapper.RunAsync(options).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotEqual(0, exitCode);
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"top {FullContainerId}", commands);
        Assert.Contains(probeCommand, commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    /// <summary>コンソールへの出力に失敗しても、秘密情報を伏せた診断ファイルからタイムアウトと再試行の成功を読み取れることを確認する。</summary>
    [Fact]
    public void CraneDiagnosticFileSurvivesLostConsoleAndRoundTrips()
    {
        var directory = Path.Combine(Path.GetTempPath(), "duck-crane-transport-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "artifacts", "aspire-full-stack", "crane-probe.jsonl");
        try
        {
            var state = new CraneProbeDiagnosticState();
            Action<string> lostConsole = _ => throw new IOException("simulated missing console transport");
            CraneProbeDiagnostics.WriteRecord(path, CraneProbeDiagnostics.SerializeAttemptStarted(1), lostConsole);
            var timeout = CraneProbeDiagnostics.Evaluate(124, "DUCK_CRANE_ROS_SETUP_OK\n", "password=FILE_SECRET_SENTINEL", TimeSpan.FromSeconds(10));
            CraneProbeDiagnostics.WriteRecord(path, CraneProbeDiagnostics.SerializeProgress(state.Record(timeout)!), lostConsole);
            CraneProbeDiagnostics.WriteRecord(path, CraneProbeDiagnostics.SerializeAttemptStarted(2), lostConsole);
            var ready = CraneProbeDiagnostics.Evaluate(0, "DUCK_CRANE_ROS_SETUP_OK\n/session_controller\n", "", TimeSpan.FromMilliseconds(25));
            CraneProbeDiagnostics.WriteRecord(path, CraneProbeDiagnostics.SerializeProgress(state.Record(ready)!), lostConsole);
            CraneProbeDiagnostics.WriteRecord(path, state.CreateFinalSummary(shutdownRequested: true), lostConsole);

            var lines = File.ReadAllLines(path);
            Assert.Equal(5, lines.Length);
            Assert.DoesNotContain("FILE_SECRET_SENTINEL", File.ReadAllText(path));
            Assert.Contains("[REDACTED]", File.ReadAllText(path));
            using var first = System.Text.Json.JsonDocument.Parse(lines[0]);
            Assert.Equal("duck_crane_probe_started", first.RootElement.GetProperty("event_name").GetString());
            Assert.False(first.RootElement.TryGetProperty("Outcome", out _));
            using var completed = System.Text.Json.JsonDocument.Parse(lines[1]);
            Assert.Equal("ros_graph_timeout", completed.RootElement.GetProperty("Outcome").GetProperty("Classification").GetString());
            using var final = System.Text.Json.JsonDocument.Parse(lines[4]);
            Assert.Equal(2, final.RootElement.GetProperty("completed_attempts").GetInt32());
            Assert.True(final.RootElement.GetProperty("shutdown_requested").GetBoolean());
            Assert.True(final.RootElement.GetProperty("latest").GetProperty("Ready").GetBoolean());

            // Optional local verification output, never evidence of a live Crane run.
            var retained = Environment.GetEnvironmentVariable("DUCK_CRANE_DIAGNOSTIC_TEST_OUTPUT");
            if (!string.IsNullOrWhiteSpace(retained))
            {
                Directory.CreateDirectory(retained);
                File.Copy(path, Path.Combine(retained, "crane-probe.jsonl"), overwrite: true);
                File.WriteAllText(Path.Combine(retained, "test-origin.txt"), "Synthetic unit-test probe records; not a live full-stack run.\n");
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>診断ファイルへ書き込めないとき、保存先を漏らさずに失敗を通知し、元の診断記録も出力することを確認する。</summary>
    [Fact]
    public void CraneDiagnosticWriteFailureDoesNotEscapeOrDiscloseThePath()
    {
        var parent = Path.Combine(Path.GetTempPath(), "duck-crane-sink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        var file = Path.Combine(parent, "blocked");
        File.WriteAllText(file, "not a directory");
        try
        {
            var messages = new List<string>();
            var record = CraneProbeDiagnostics.SerializeAttemptStarted(1);
            CraneProbeDiagnostics.WriteRecord(Path.Combine(file, "private-location.jsonl"), record, messages.Add);
            Assert.Equal(2, messages.Count);
            Assert.Contains("duck_crane_diagnostics_write_failed", messages[0]);
            Assert.Equal(record, messages[1]);
            Assert.DoesNotContain(parent, string.Join("\n", messages));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    /// <summary>Crane の起動確認には正常終了と正確なノード名 /session_controller が必要で、旧名や部分一致では通らないことを確認する。</summary>
    [Fact]
    public void PinnedCraneCoordinatorUsesSessionControllerGraphName()
    {
        // Crane 4063cd31: SessionCoordinatorComponent derives from Node("session_controller").
        // crane.launch.xml and crane_session_coordinator_node.cpp do not rename that node.
        var graph = "DUCK_CRANE_ROS_SETUP_OK\n/session_controller\n";
        Assert.True(CraneProbeDiagnostics.Evaluate(0, graph, "", TimeSpan.Zero).Ready);
        Assert.False(CraneProbeDiagnostics.Evaluate(124, graph, "", TimeSpan.Zero).Ready);
        Assert.False(CraneProbeDiagnostics.Evaluate(1, graph, "", TimeSpan.Zero).Ready);
        Assert.False(DockerServiceReadiness.CraneHasCoordinator("/crane_session_coordinator\n"));
        Assert.False(DockerServiceReadiness.CraneHasCoordinator("/other/session_controller\n"));
        Assert.False(DockerServiceReadiness.CraneHasCoordinator("/session_controller_extra\n"));
        Assert.False(DockerServiceReadiness.CraneHasCoordinator("process session_controller is running\n"));
    }

    /// <summary>終了コード137なら強制終了と判定し、準備中と ROS グラフ取得中を区別してどちらも起動未完了とすることを確認する。</summary>
    [Fact]
    public void CraneKilledProbeIsNotReportedAsAnOrdinaryNonzeroExit()
    {
        var setup = CraneProbeDiagnostics.Evaluate(137, "", "", TimeSpan.FromSeconds(12));
        var graph = CraneProbeDiagnostics.Evaluate(137, "DUCK_CRANE_ROS_SETUP_OK\n", "", TimeSpan.FromSeconds(12));
        Assert.Equal("setup_killed", setup.Classification);
        Assert.Equal("ros_graph_killed", graph.Classification);
        Assert.False(setup.Ready);
        Assert.False(graph.Ready);
    }

    /// <summary>Crane のノード、cm4-sim が所有する待受ポート、トラッカーの送信元、Vision の復号可否で各サービスの準備を判定することを確認する。</summary>
    [Fact]
    public void ServiceReadinessPredicatesRequireTheirServiceEvidence()
    {
        Assert.False(DockerServiceReadiness.CraneHasCoordinator("/other_node\n"));
        Assert.True(DockerServiceReadiness.CraneHasCoordinator("/session_controller\n"));
        Assert.False(DockerServiceReadiness.Cm4SimOwnsListener("port 12345 open"));
        Assert.False(DockerServiceReadiness.Cm4SimOwnsListener("UDP port 12345 is listening"));
        Assert.False(DockerServiceReadiness.Cm4SimOwnsListener("cm4_sim process found, but no owned UDP socket"));
        Assert.False(DockerServiceReadiness.Cm4SimOwnsListener("cm4_sim-listening-12346"));
        Assert.False(DockerServiceReadiness.Cm4SimOwnsListener(string.Empty));
        Assert.True(DockerServiceReadiness.Cm4SimOwnsListener("cm4_sim-listening-12345"));
        Assert.True(DockerServiceReadiness.TrackerPacketMatchesExpectedSource("TIGERs", "TIGERs"));
        Assert.False(DockerServiceReadiness.TrackerPacketMatchesExpectedSource("tigers", "TIGERs"));
        Assert.False(DockerServiceReadiness.TrackerPacketMatchesExpectedSource("ER-FORCE", "TIGERs"));
        Assert.True(DockerServiceReadiness.IsDecodableVisionPacket(new SSL_WrapperPacket
        {
            Detection = new SSL_DetectionFrame(),
        }.ToByteArray()));
        Assert.False(DockerServiceReadiness.IsDecodableVisionPacket([0xff]));
        Assert.False(DockerServiceReadiness.IsDecodableVisionPacket([]));
    }

    /// <summary>改行を LF に統一した後も、UDP ポート12345のソケットを cm4_sim が所有しているか調べる処理が残ることを確認する。</summary>
    [Fact]
    public void Cm4ListenerProbeNormalizesLineEndingsAndRetainsProcessOwnedSocketChecks()
    {
        var arguments = DockerServiceReadiness.CreateCm4SimListenerProbeArguments("container-id");
        var actualScript = arguments[^1];
        var lfScript = DockerServiceReadiness.NormalizeShellScriptLineEndings(
            DockerServiceReadiness.Cm4SimListenerScript);
        var crlfScript = lfScript.Replace("\n", "\r\n", StringComparison.Ordinal);

        Assert.Equal(["exec", "container-id", "sh", "-c"], arguments[..^1]);
        Assert.Equal(lfScript, actualScript);
        Assert.Equal(lfScript,
            DockerServiceReadiness.NormalizeShellScriptLineEndings(crlfScript));
        Assert.DoesNotContain('\r', actualScript);
        Assert.Contains("awk '$2 ~ /:3039$/", actualScript);
        Assert.Contains("= cm4_sim ]", actualScript);
        Assert.Contains("[ \"$link\" = \"socket:[$inode]\" ]", actualScript);
        Assert.Contains("echo cm4_sim-listening-12345", actualScript);
        Assert.EndsWith("exit 1", actualScript, StringComparison.Ordinal);
    }

    /// <summary>Crane の起動確認に10秒の制限とチーム名の照合を設け、診断の抜粋範囲外でも ROS 準備完了後の /session_controller を検出することを確認する。</summary>
    [Fact]
    public void CraneReadinessProbeIsBoundedAndRequiresTeamIdentityAndCoordinator()
    {
        var arguments = DockerServiceReadiness.CreateCraneReadinessProbeArguments("container-id", "crane");
        Assert.Equal(
            ["exec", "container-id", "timeout", "--signal=TERM", "--kill-after=2s", "10s", "bash", "-lc"],
            arguments[..^3]);
        Assert.Contains("DUCK_CRANE_ROS_SETUP_OK", arguments[^3]);
        Assert.Contains("ros2 param get /world_model_publisher team_name", arguments[^3]);
        Assert.Contains(
            "team_value=$(printf '%s\\n' \"$team_output\" | sed -n 's/^String value is: //p' | tail -n 1)",
            arguments[^3],
            StringComparison.Ordinal);
        Assert.Contains("if [ \"$team_value\" != \"$1\" ]; then", arguments[^3], StringComparison.Ordinal);
        Assert.Contains("DUCK_CRANE_TEAM_NAME_MISMATCH", arguments[^3]);
        Assert.Contains("exec ros2 node list", arguments[^3]);
        Assert.Equal(["bash", "crane"], arguments[^2..]);
        Assert.False(CraneProbeDiagnostics.Evaluate(124, "/session_controller\n", "", TimeSpan.FromSeconds(10)).Ready);
        Assert.False(CraneProbeDiagnostics.Evaluate(0, "/session_controller\n", "", TimeSpan.Zero).Ready);
        Assert.False(CraneProbeDiagnostics.Evaluate(0,
            "error DUCK_CRANE_ROS_SETUP_OK appears here\n/session_controller\n", "", TimeSpan.Zero).Ready);
        Assert.False(CraneProbeDiagnostics.Evaluate(0,
            "/session_controller\nDUCK_CRANE_ROS_SETUP_OK\n/other_node\n", "", TimeSpan.Zero).Ready);
        Assert.True(CraneProbeDiagnostics.Evaluate(0,
            "DUCK_CRANE_ROS_SETUP_OK\n/session_controller\n", "", TimeSpan.Zero).Ready);
        var beyondCap = "DUCK_CRANE_ROS_SETUP_OK\n" + new string('x', 600) + "\n/session_controller\n";
        var beyondCapResult = CraneProbeDiagnostics.Evaluate(0, beyondCap, "", TimeSpan.Zero);
        Assert.True(beyondCapResult.Ready);
        Assert.True(beyondCapResult.StandardOutputTruncated);
        Assert.DoesNotContain("session_controller", beyondCapResult.StandardOutputExcerpt);
    }

    /// <summary>共通の検証データどおりに秘密情報を伏せ、長い診断文を切り詰めても秘密鍵の一部が残らないことを確認する。</summary>
    [Fact]
    public void CraneProbeSanitizerMatchesSharedPythonFixturesBeforeApplyingExcerptLimit()
    {
        Assert.Equal("password=[REDACTED]\n", CraneProbeDiagnostics.Sanitize("password=CRANE_DIAGNOSTIC_SENTINEL\n"));
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "crane_probe_sanitizer_fixtures.json");
        using var fixtures = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fixturePath));
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            Assert.Equal(
                fixture.GetProperty("expected").GetString(),
                CraneProbeDiagnostics.Sanitize(fixture.GetProperty("input").GetString()!));
        }

        var privateKey = "-----BEGIN RSA PRIVATE KEY-----\n" + new string('x', 600) +
            "PRIVATE_KEY_SENTINEL\n-----END RSA PRIVATE KEY-----\n" + new string('z', 600);
        var result = CraneProbeDiagnostics.Evaluate(124, "", privateKey, TimeSpan.FromSeconds(10));
        Assert.True(result.StandardErrorTruncated);
        Assert.DoesNotContain("PRIVATE_KEY_SENTINEL", result.StandardErrorExcerpt);
        Assert.DoesNotContain("-----BEGIN", result.StandardErrorExcerpt);
    }

    /// <summary>同じ結果の進捗出力を抑えても試行回数はすべて数え、2秒経過時と起動完了への変化時に報告することを確認する。</summary>
    [Fact]
    public void CraneProbeProgressCountsEveryAttemptAndThrottlesUnchangedResults()
    {
        var state = new CraneProbeDiagnosticState();
        var failed = CraneProbeDiagnostics.Evaluate(124, "", "temporary", TimeSpan.FromSeconds(10));

        Assert.NotNull(state.Record(failed, TimeSpan.Zero));
        Assert.Null(state.Record(failed, TimeSpan.FromSeconds(1)));
        var heartbeat = state.Record(failed, TimeSpan.FromSeconds(2));
        Assert.NotNull(heartbeat);
        Assert.Equal(3, heartbeat!.Attempt);
        Assert.Equal(3, state.AttemptCount);
        Assert.Equal(failed, state.Latest);
        Assert.Contains("\"attempts\":3", state.CreateFinalSummary());

        var ready = CraneProbeDiagnostics.Evaluate(0,
            "DUCK_CRANE_ROS_SETUP_OK\n/session_controller\n", "", TimeSpan.FromMilliseconds(25));
        var transition = state.Record(ready, TimeSpan.FromMilliseconds(2100));
        Assert.NotNull(transition);
        Assert.Equal(4, transition!.Attempt);
        Assert.True(transition.Outcome.Ready);
    }

    /// <summary>Crane の確認が2回タイムアウトしても再試行し、起動完了後は秘密情報を伏せた経過を残して取り消し時にコンテナを削除することを確認する。</summary>
    [Fact]
    public async Task CraneReadinessRetriesTimeoutsUntilCoordinatorAppearsThenCleansUp()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(
            slowCreate: false,
            foreignImage: false,
            processName: "ros2",
            craneProbeTimeoutResponses: 2);
        using var cancellation = new CancellationTokenSource();
        var diagnostics = new List<string>();
        var options = fake.Options() with
        {
            ReadinessProfile = "crane",
            ExpectedProcessName = "ros2",
            StartupTimeoutSeconds = 10,
        };
        var run = DockerContainerWrapper.RunAsync(options, cancellation.Token, StopTestChildProcessAsync,
            diagnostics.Add);

        await WaitForReadyAsync(options.HealthPort);
        using var response = await new HttpClient().GetAsync($"http://127.0.0.1:{options.HealthPort}/health/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        cancellation.Cancel();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        var commands = File.ReadAllText(fake.TracePath);
        var craneProbeCount = commands.Split($"exec {FullContainerId} timeout --signal=TERM", StringSplitOptions.None).Length - 1;
        Assert.True(craneProbeCount >= 3, $"Expected two timed-out probes and one successful probe, found {craneProbeCount}.");
        Assert.Contains($"rm --force {FullContainerId}", commands);
        Assert.True(diagnostics.Count >= 2);
        Assert.DoesNotContain("CRANE_DIAGNOSTIC_SENTINEL", string.Join('\n', diagnostics));
        using var first = System.Text.Json.JsonDocument.Parse(diagnostics.First(line => line.Contains("duck_crane_probe_progress", StringComparison.Ordinal)));
        Assert.Equal("duck_crane_probe_progress", first.RootElement.GetProperty("event_name").GetString());
        Assert.Equal(1, first.RootElement.GetProperty("attempt").GetInt32());
        Assert.Equal("setup_timeout", first.RootElement.GetProperty("Outcome").GetProperty("Classification").GetString());
        Assert.Equal("password=[REDACTED]\n", first.RootElement.GetProperty("Outcome").GetProperty("StandardErrorExcerpt").GetString());
        using var ready = System.Text.Json.JsonDocument.Parse(diagnostics.First(line =>
            line.Contains("duck_crane_probe_progress", StringComparison.Ordinal) &&
            line.Contains("\"attempt\":3", StringComparison.Ordinal)));
        Assert.True(ready.RootElement.GetProperty("Outcome").GetProperty("Ready").GetBoolean());
    }

    /// <summary>Crane の確認が起動期限に間に合わないと、秘密情報を含まない最終診断を出して所有コンテナを削除し、異常終了することを確認する。</summary>
    [Fact]
    public async Task CraneTimeoutFinalDiagnosticRetainsLatestFailureAndCleansOwnedContainer()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(
            slowCreate: false,
            foreignImage: false,
            processName: "ros2",
            craneProbeTimeoutResponses: 100);
        var diagnostics = new List<string>();
        var options = fake.Options() with
        {
            ReadinessProfile = "crane",
            ExpectedProcessName = "ros2",
            StartupTimeoutSeconds = 1,
        };

        Assert.NotEqual(0, await DockerContainerWrapper.RunAsync(
            options, CancellationToken.None, StopTestChildProcessAsync, diagnostics.Add).WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.Contains($"rm --force {FullContainerId}", File.ReadAllText(fake.TracePath));
        Assert.Contains(diagnostics, line => line.Contains("duck_crane_probe_final", StringComparison.Ordinal));
        Assert.DoesNotContain("CRANE_DIAGNOSTIC_SENTINEL", string.Join('\n', diagnostics));
    }

    private static async Task<bool> StopTestChildProcessAsync(System.Diagnostics.Process process, TimeSpan wait)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }

        await process.WaitForExitAsync();
        process.Dispose();
        return true;
    }

    /// <summary>シミュレーターのプロセスが動作していても、復号できる Vision パケットが届かなければ起動に失敗することを確認する。</summary>
    [Fact]
    public async Task SimulatorProcessWithoutDecodedVisionDoesNotBecomeReady()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        var options = fake.Options() with
        {
            ReadinessProfile = "simulator",
            StartupTimeoutSeconds = 1,
        };

        var exitCode = await DockerContainerWrapper.RunAsync(options).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotEqual(0, exitCode);
        Assert.Contains($"top {FullContainerId}", File.ReadAllText(fake.TracePath));
    }

    /// <summary>候補ポートが先に使われても、実際のヘルス応答と終了後の確保解除まで確認する。</summary>
    [Fact]
    public async Task OccupiedHealthPortRetriesBeforeTheWrapperStartsAndReleasesTheLease()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var occupiedPort = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var firstCandidate = true;
        using var observer = new HttpListener();
        int healthPort;

        using (var fake = new FakeDockerClient(slowCreate: false, foreignImage: false))
        {
            var options = fake.Options(() =>
            {
                if (!firstCandidate)
                {
                    return ProposeHealthPort();
                }

                firstCandidate = false;
                return occupiedPort;
            });
            healthPort = options.HealthPort;
            Assert.NotEqual(occupiedPort, healthPort);
            using var competitor = new TcpListener(IPAddress.Loopback, healthPort);
            var bindFailure = Assert.Throws<SocketException>(() => competitor.Start());
            Assert.Equal(SocketError.AddressAlreadyInUse, bindFailure.SocketErrorCode);

            using var cancellation = new CancellationTokenSource();
            var run = DockerContainerWrapper.RunAsync(options, cancellation.Token);
            try
            {
                await WaitForReadyAsync(healthPort);
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
                using var response = await client.GetAsync($"http://127.0.0.1:{healthPort}/health/live").WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            finally
            {
                cancellation.Cancel();
                Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
            }

            Assert.Contains($"rm --force {FullContainerId}", File.ReadAllText(fake.TracePath));
            // 検証時のポート再取得で同じ競合を作らないよう、別の接頭辞でポートを保持する。
            observer.Prefixes.Add($"http://127.0.0.1:{healthPort}/__duck_test_observer/");
            observer.Start();
        }

        using var replacement = new HttpListener();
        replacement.Prefixes.Add($"http://127.0.0.1:{healthPort}/{HealthPortLeasePath}");
        replacement.Start();
    }

    /// <summary>候補がすべて使用中なら、回数を制限して元のポート競合を返す。</summary>
    [Fact]
    public void OccupiedHealthPortCandidatesStopAtTheRetryLimit()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var occupiedPort = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var attempts = 0;
        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        var error = Assert.Throws<HttpListenerException>(() => fake.Options(() =>
        {
            Assert.InRange(++attempts, 1, HealthPortLeaseAttempts);
            return occupiedPort;
        }));

        Assert.Equal(HealthPortLeaseAttempts, attempts);
        Assert.Equal(AddressAlreadyInUseErrorCode, error.ErrorCode);
    }

    /// <summary>コンテナの停止が1秒の終了期限を超えたら、DCP の停止上限15秒を待たずに終了コード1を返すことを確認する。</summary>
    [Fact]
    public async Task CleanupTimeoutReturnsFailureBeforeTheDcpStopCapAndReapsDockerChild()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false, slowStop: true);
        using var cancellation = new CancellationTokenSource();
        var options = fake.Options() with { ShutdownTimeoutSeconds = 1 };
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var run = DockerContainerWrapper.RunAsync(options, cancellation.Token);
        await WaitForReadyAsync(options.HealthPort);
        cancellation.Cancel();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15), $"Timeout path exceeded the DCP stop cap: {elapsed.Elapsed}.");
        Assert.Contains($"stop --time 3 {FullContainerId}", File.ReadAllText(fake.TracePath));
    }

    /// <summary>ログ追跡プロセスの終了待ちが時間切れになっても、コンテナを停止・削除して終了コード1を返すことを確認する。</summary>
    [Fact]
    public async Task LogFollowerReapTimeoutReturnsFailureAndStillCleansContainer()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        using var cancellation = new CancellationTokenSource();
        var options = fake.Options() with { LogFollowerReapTimeoutMilliseconds = 0 };
        var reapedTimeouts = new List<TimeSpan>();
        var run = DockerContainerWrapper.RunAsync(
            options, cancellation.Token,
            async (process, wait) =>
            {
                // 子プロセスは毎回回収し、タイムアウトの報告だけを固定する。
                await StopTestChildProcessAsync(process, wait);
                reapedTimeouts.Add(wait);
                return false;
            });
        await WaitForReadyAsync(options.HealthPort);
        cancellation.Cancel();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(TimeSpan.Zero, Assert.Single(reapedTimeouts));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"stop --time 3 {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    /// <summary>ログの読み切りを待っている間に期限を迎えた場合、実際の回収処理は失敗を返す。</summary>
    [Fact]
    public async Task LogFollowerReapDeadlineReportsFailureWhileOutputIsBlocked()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var start = new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("printf 'ready\\n'; exec sleep 120");
        using var process = System.Diagnostics.Process.Start(start)!;
        using var observer = System.Diagnostics.Process.GetProcessById(process.Id);
        var outputArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, output) =>
        {
            if (output.Data != "ready")
                return;
            outputArrived.TrySetResult();
            releaseOutput.Task.GetAwaiter().GetResult();
        };

        try
        {
            process.BeginOutputReadLine();
            await outputArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(process.HasExited);
            var reap = typeof(DockerContainerWrapper).GetMethod("StopChildProcessAsync",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(reap);
            var result = Assert.IsAssignableFrom<Task<bool>>(
                reap.Invoke(null, [process, TimeSpan.FromMilliseconds(20)]));
            Assert.False(await result.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            releaseOutput.TrySetResult();
            if (!observer.HasExited)
                observer.Kill(entireProcessTree: true);
            await observer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // この呼出しは通常の公開経路を使う。Console を共有するため、呼出し側のテストは非並列。
    internal static async Task VerifyPublicLogFollowerReapAsync()
    {
        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false, recordLogFollowerPid: true);
        using var cancellation = new CancellationTokenSource();
        using var diagnostics = new StringWriter();
        var options = fake.Options() with { LogFollowerReapTimeoutMilliseconds = 0 };
        var previousError = Console.Error;
        Task<int>? run = null;
        System.Diagnostics.Process? follower = null;
        try
        {
            Console.SetError(TextWriter.Synchronized(diagnostics));
            run = DockerContainerWrapper.RunAsync(options, cancellation.Token);
            await WaitForReadyAsync(options.HealthPort);
            var pid = 0;
            await WaitUntilAsync(() => File.Exists(fake.LogFollowerPidPath) &&
                int.TryParse(File.ReadAllText(fake.LogFollowerPidPath), out pid) && pid > 0);
            follower = System.Diagnostics.Process.GetProcessById(pid);

            cancellation.Cancel();
            var exitCode = await run.WaitAsync(TimeSpan.FromSeconds(5));
            var reportedDeadline = diagnostics.ToString().Contains(
                "Docker log follower exceeded its reap deadline.", StringComparison.Ordinal);
            // 0ms でも、先に回収できた子は失敗ではない。
            Assert.Equal(reportedDeadline ? 1 : 0, exitCode);
            var commands = File.ReadAllLines(fake.TracePath);
            Assert.Single(commands, line => line == $"stop --time 3 {FullContainerId}");
            Assert.Single(commands, line => line == $"rm --force {FullContainerId}");
            await follower.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            try
            {
                cancellation.Cancel();
                if (run is not null)
                    await run.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                Console.SetError(previousError);
                if (follower is not null)
                {
                    using (follower)
                    {
                        if (!follower.HasExited)
                            follower.Kill(entireProcessTree: true);
                        await follower.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
            }
        }
    }

    /// <summary>ログ追跡プロセスの強制停止と終了が競合した場合も、コンテナを停止・削除して終了コード1を返すことを確認する。</summary>
    [Fact]
    public async Task LogFollowerKillExitRaceStillCleansContainerAndReturnsFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        using var cancellation = new CancellationTokenSource();
        var options = fake.Options();
        var run = DockerContainerWrapper.RunAsync(
            options,
            cancellation.Token,
            async (process, _) =>
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new InvalidOperationException("Simulated process exit between HasExited and Kill.");
            });
        await WaitForReadyAsync(options.HealthPort);
        cancellation.Cancel();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"stop --time 3 {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    /// <summary>コンテナを削除するコマンドが失敗したら、正常終了とせずに終了コード1を返すことを確認する。</summary>
    [Fact]
    public async Task DockerRemoveFailureReturnsFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false, rejectRemove: true);
        using var cancellation = new CancellationTokenSource();
        var options = fake.Options();
        var run = DockerContainerWrapper.RunAsync(options, cancellation.Token);
        await WaitForReadyAsync(options.HealthPort);
        cancellation.Cancel();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains($"rm --force {FullContainerId}", File.ReadAllText(fake.TracePath));
    }

    /// <summary>作成の取り消し後に対象が見つからない場合、所有未確認のまま削除せず、15秒未満に終了コード1を返すことを確認する。</summary>
    [Fact]
    public async Task UnresolvedCreateCancellationFailsWithoutDeletingAnUnverifiedContainer()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDockerClient(slowCreate: true, foreignImage: false, emptyDiscovery: true);
        using var cancellation = new CancellationTokenSource();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var run = DockerContainerWrapper.RunAsync(fake.Options(), cancellation.Token);
        await WaitUntilAsync(() => File.Exists(fake.TracePath) && File.ReadAllText(fake.TracePath).Contains("run --detach", StringComparison.Ordinal));
        cancellation.Cancel();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains("ps --all --quiet", commands);
        Assert.DoesNotContain("inspect --format", commands);
        Assert.DoesNotContain("rm --force", commands);
    }

    /// <summary>黄チーム情報の欠落と名前の不一致が続いても稼働を保ち、正しい名前が届くと準備完了に戻って取り消し時に正常終了することを確認する。</summary>
    [Fact]
    public async Task RealGameControllerMonitorDrivesWrapperThroughMissingMismatchRecoveryAndCancellationCleanup()
    {
        if (OperatingSystem.IsWindows()) return;

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        using var cancellation = new CancellationTokenSource();
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(now);
        var packetTransport = new ScriptedRefereePacketTransport();
        var controlTransport = new RecordingYellowTeamTransport();
        var monitor = new GameControllerReadinessMonitor(
            (int)Referee.Types.Command.Halt,
            "crane",
            clock,
            packetTransport,
            controlTransport,
            _ => Task.FromResult(true));
        var options = fake.Options() with
        {
            ExpectedProcessName = string.Empty,
            ReadinessProfile = "game-controller",
            ExpectedCraneTeamName = "crane",
        };
        var run = DockerContainerWrapper.RunAsync(
            options, cancellation.Token, StopTestChildProcessAsync, _ => { }, _ => monitor);

        packetTransport.Publish(new global::Referee
        {
            Command = Referee.Types.Command.Halt,
            Yellow = new global::Referee.Types.TeamInfo { Name = "crane" },
        });
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.OK);

        packetTransport.Publish(new global::Referee { Command = Referee.Types.Command.Halt });
        Assert.Equal(
            GameControllerRuntimeReadiness.Recovering,
            await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
        Assert.Single(controlTransport.Messages);
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.ServiceUnavailable);
        using (var live = await new HttpClient().GetAsync($"http://127.0.0.1:{options.HealthPort}/health/live"))
        {
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        packetTransport.Publish(new global::Referee
        {
            Command = Referee.Types.Command.Halt,
            Yellow = new global::Referee.Types.TeamInfo { Name = "different" },
        });
        Assert.Equal(
            GameControllerRuntimeReadiness.Recovering,
            await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
        Assert.Equal(2, controlTransport.Messages.Count);

        packetTransport.Publish(new global::Referee
        {
            Command = Referee.Types.Command.Halt,
            Yellow = new global::Referee.Types.TeamInfo { Name = "crane" },
        });
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.OK);

        cancellation.Cancel();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(8)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"stop --time 3 {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    /// <summary>黄チーム名が一致しないままなら、再設定の送信を3回に抑えつつ9秒時点では復旧を待ち、10秒で失敗してコンテナを削除することを確認する。</summary>
    [Fact]
    public async Task RealGameControllerMonitorKeepsWrapperRecoveringUntilTenSecondDeadline()
    {
        if (OperatingSystem.IsWindows()) return;

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var packetTransport = new ScriptedRefereePacketTransport();
        var controlTransport = new RecordingYellowTeamTransport();
        var monitor = new GameControllerReadinessMonitor(
            (int)Referee.Types.Command.Halt,
            "crane",
            clock,
            packetTransport,
            controlTransport,
            _ => Task.FromResult(true));
        var options = fake.Options() with
        {
            ExpectedProcessName = string.Empty,
            ReadinessProfile = "game-controller",
            ExpectedCraneTeamName = "crane",
        };
        var run = DockerContainerWrapper.RunAsync(
            options, CancellationToken.None, StopTestChildProcessAsync, _ => { }, _ => monitor);

        packetTransport.Publish(new global::Referee
        {
            Command = Referee.Types.Command.Halt,
            Yellow = new global::Referee.Types.TeamInfo { Name = "crane" },
        });
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.OK);
        packetTransport.Publish(new global::Referee
        {
            Command = Referee.Types.Command.Halt,
            Yellow = new global::Referee.Types.TeamInfo { Name = "wrong" },
        });
        Assert.Equal(
            GameControllerRuntimeReadiness.Recovering,
            await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
        Assert.Single(controlTransport.Messages);
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.ServiceUnavailable);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(
            GameControllerRuntimeReadiness.Recovering,
            await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
        Assert.Equal(2, controlTransport.Messages.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(
            GameControllerRuntimeReadiness.Recovering,
            await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
        Assert.Equal(3, controlTransport.Messages.Count);

        clock.Advance(TimeSpan.FromSeconds(7));
        Assert.Equal(
            GameControllerRuntimeReadiness.Recovering,
            await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
        Assert.Equal(3, controlTransport.Messages.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(
            GameControllerRuntimeReadiness.Failed,
            await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"stop --time 3 {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    /// <summary>黄チームの復旧確認が9,999ミリ秒で成功すれば受け入れ、10,000ミリ秒ちょうどとその直後では失敗とすることを確認する。</summary>
    [Theory]
    [InlineData(9999, true)]
    [InlineData(10000, false)]
    [InlineData(10001, false)]
    public async Task RecoveryProbeSuccessIsRejectedAtOrAfterTheTenSecondDeadline(
        int elapsedMilliseconds,
        bool shouldBeHealthy)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var packetTransport = new ScriptedRefereePacketTransport();
        var controlTransport = new RecordingYellowTeamTransport();
        var advanceProbe = false;
        var monitor = new GameControllerReadinessMonitor(
            (int)Referee.Types.Command.Halt,
            "crane",
            clock,
            packetTransport,
            controlTransport,
            _ =>
            {
                if (advanceProbe)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(elapsedMilliseconds - 9000));
                    packetTransport.Publish(new global::Referee
                    {
                        Command = Referee.Types.Command.Halt,
                        Yellow = new global::Referee.Types.TeamInfo { Name = "crane" },
                    });
                }

                return Task.FromResult(true);
            });

        await using (monitor)
        {
            packetTransport.Publish(new global::Referee
            {
                Command = Referee.Types.Command.Halt,
                Yellow = new global::Referee.Types.TeamInfo { Name = "crane" },
            });
            Assert.Equal(
                GameControllerRuntimeReadiness.Healthy,
                await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));

            packetTransport.Publish(new global::Referee { Command = Referee.Types.Command.Halt });
            Assert.Equal(
                GameControllerRuntimeReadiness.Recovering,
                await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
            Assert.Single(controlTransport.Messages);

            clock.Advance(TimeSpan.FromSeconds(9));
            packetTransport.Publish(new global::Referee
            {
                Command = Referee.Types.Command.Halt,
                Yellow = new global::Referee.Types.TeamInfo { Name = "crane" },
            });
            advanceProbe = true;

            Assert.Equal(
                shouldBeHealthy ? GameControllerRuntimeReadiness.Healthy : GameControllerRuntimeReadiness.Failed,
                await ((IGameControllerReadinessMonitor)monitor).GetRuntimeReadinessAsync(CancellationToken.None));
        }
    }

    /// <summary>試合制御の監視結果が復旧中から正常に戻る状況を模擬し、稼働中のまま準備未完了から準備完了に戻ることを確認する。</summary>
    [Fact]
    public async Task GameControllerRuntimeReadinessRecoversAfterYellowTeamInformationReturns()
    {
        if (OperatingSystem.IsWindows()) return;

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        using var cancellation = new CancellationTokenSource();
        var monitor = new ScriptedGameControllerReadinessMonitor(
            GameControllerRuntimeReadiness.Recovering,
            GameControllerRuntimeReadiness.Healthy);
        var options = fake.Options() with
        {
            ExpectedProcessName = string.Empty,
            ReadinessProfile = "game-controller",
            ExpectedCraneTeamName = "crane",
        };
        var run = DockerContainerWrapper.RunAsync(
            options, cancellation.Token, StopTestChildProcessAsync, _ => { }, _ => monitor);

        await WaitForReadyAsync(options.HealthPort);
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.ServiceUnavailable);
        using (var live = await new HttpClient().GetAsync($"http://127.0.0.1:{options.HealthPort}/health/live"))
        {
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        }
        await WaitForReadyAsync(options.HealthPort);

        cancellation.Cancel();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(8)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"stop --time 3 {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    /// <summary>試合制御の監視が復旧中を3回返した後に失敗する状況を模擬し、復旧を待ってからコンテナを停止・削除し、異常終了することを確認する。</summary>
    [Fact]
    public async Task PersistentGameControllerTeamMismatchFailsOnlyAfterRuntimeRecoveryWindow()
    {
        if (OperatingSystem.IsWindows()) return;

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        var monitor = new ScriptedGameControllerReadinessMonitor(
            GameControllerRuntimeReadiness.Recovering,
            GameControllerRuntimeReadiness.Recovering,
            GameControllerRuntimeReadiness.Recovering,
            GameControllerRuntimeReadiness.Failed);
        var options = fake.Options() with
        {
            ExpectedProcessName = string.Empty,
            ReadinessProfile = "game-controller",
            ExpectedCraneTeamName = "crane",
        };
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var run = DockerContainerWrapper.RunAsync(
            options, CancellationToken.None, StopTestChildProcessAsync, _ => { }, _ => monitor);

        await WaitForReadyAsync(options.HealthPort);
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.ServiceUnavailable);
        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(2), $"Wrapper failed before its recovery checks: {elapsed.Elapsed}.");
        Assert.Contains($"stop --time 3 {FullContainerId}", File.ReadAllText(fake.TracePath));
        Assert.Contains($"rm --force {FullContainerId}", File.ReadAllText(fake.TracePath));
    }

    /// <summary>試合制御の復旧待ちに監視対象のプロセスが終了したら、コンテナを削除して異常終了することを確認する。</summary>
    [Fact]
    public async Task ExpectedProcessExitDuringGameControllerRecoveryStillFailsAndCleansUp()
    {
        if (OperatingSystem.IsWindows()) return;

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        var monitor = new ScriptedGameControllerReadinessMonitor(GameControllerRuntimeReadiness.Recovering);
        var options = fake.Options() with
        {
            ReadinessProfile = "game-controller",
            ExpectedCraneTeamName = "crane",
        };
        var run = DockerContainerWrapper.RunAsync(
            options, CancellationToken.None, StopTestChildProcessAsync, _ => { }, _ => monitor);

        await WaitForReadyAsync(options.HealthPort);
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.ServiceUnavailable);
        fake.MarkExpectedProcessExited();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains($"rm --force {FullContainerId}", File.ReadAllText(fake.TracePath));
    }

    /// <summary>試合制御の復旧待ちに所有者の不一致を検出したら、そのコンテナを停止・削除せずに異常終了することを確認する。</summary>
    [Fact]
    public async Task OwnerMismatchDuringGameControllerRecoveryFailsAndLeavesForeignContainerUntouched()
    {
        if (OperatingSystem.IsWindows()) return;

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        var monitor = new ScriptedGameControllerReadinessMonitor(GameControllerRuntimeReadiness.Recovering);
        var options = fake.Options() with
        {
            ExpectedProcessName = string.Empty,
            ReadinessProfile = "game-controller",
            ExpectedCraneTeamName = "crane",
        };
        var run = DockerContainerWrapper.RunAsync(
            options, CancellationToken.None, StopTestChildProcessAsync, _ => { }, _ => monitor);

        await WaitForReadyAsync(options.HealthPort);
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.ServiceUnavailable);
        fake.MarkContainerForeign();

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.DoesNotContain("stop --time", commands);
        Assert.DoesNotContain("rm --force", commands);
    }

    /// <summary>試合制御の復旧待ちに取り消しを受けたら、所有コンテナを停止・削除して正常終了することを確認する。</summary>
    [Fact]
    public async Task CancellationDuringGameControllerRecoveryCleansTheOwnedContainer()
    {
        if (OperatingSystem.IsWindows()) return;

        using var fake = new FakeDockerClient(slowCreate: false, foreignImage: false);
        using var cancellation = new CancellationTokenSource();
        var monitor = new ScriptedGameControllerReadinessMonitor(GameControllerRuntimeReadiness.Recovering);
        var options = fake.Options() with
        {
            ExpectedProcessName = string.Empty,
            ReadinessProfile = "game-controller",
            ExpectedCraneTeamName = "crane",
        };
        var run = DockerContainerWrapper.RunAsync(
            options, cancellation.Token, StopTestChildProcessAsync, _ => { }, _ => monitor);

        await WaitForReadyAsync(options.HealthPort);
        await WaitForHealthStatusAsync(options.HealthPort, HttpStatusCode.ServiceUnavailable);
        cancellation.Cancel();

        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(8)));
        var commands = File.ReadAllText(fake.TracePath);
        Assert.Contains($"stop --time 3 {FullContainerId}", commands);
        Assert.Contains($"rm --force {FullContainerId}", commands);
    }

    private static async Task WaitForReadyAsync(int port) =>
        await WaitUntilAsync(async () =>
        {
            try
            {
                using var response = await new HttpClient().GetAsync($"http://127.0.0.1:{port}/health/ready");
                return response.StatusCode == HttpStatusCode.OK;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        });

    private static async Task WaitForHealthStatusAsync(int port, HttpStatusCode expectedStatus) =>
        await WaitUntilAsync(async () =>
        {
            try
            {
                using var response = await new HttpClient().GetAsync($"http://127.0.0.1:{port}/health/ready");
                return response.StatusCode == expectedStatus;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        });

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        await WaitUntilAsync(() => Task.FromResult(predicate()));
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail("Condition was not met before its deadline.");
    }

    private static readonly int AddressAlreadyInUseErrorCode =
        new SocketException((int)SocketError.AddressAlreadyInUse).ErrorCode;

    private static int ProposeHealthPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static (HttpListener Listener, int Port) AcquireHealthPortLease(Func<int> proposePort)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = proposePort();
            var lease = new HttpListener();
            try
            {
                // 同一プロセスの Wrapper は同じソケットに / を登録するので、ポートを手放さず起動できる。
                lease.Prefixes.Add($"http://127.0.0.1:{port}/{HealthPortLeasePath}");
                lease.Start();
                return (lease, port);
            }
            catch (HttpListenerException error) when (
                error.ErrorCode == AddressAlreadyInUseErrorCode && attempt < HealthPortLeaseAttempts)
            {
                lease.Close();
            }
            catch
            {
                lease.Close();
                throw;
            }
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialTime) : TimeProvider
    {
        private DateTimeOffset currentTime = initialTime;
        public override DateTimeOffset GetUtcNow() => currentTime;
        public void Advance(TimeSpan amount) => currentTime += amount;
    }

    private sealed class ScriptedRefereePacketTransport : IGameControllerRefereePacketTransport
    {
        private Action<global::Referee, DateTimeOffset>? onPacket;
        private TimeProvider? timeProvider;

        public void Start(
            Action<global::Referee, DateTimeOffset> packetObserver,
            TimeProvider provider,
            CancellationToken cancellationToken)
        {
            onPacket = packetObserver;
            timeProvider = provider;
        }

        public void Publish(global::Referee referee) =>
            (onPacket ?? throw new InvalidOperationException("Packet transport has not started."))(
                referee,
                (timeProvider ?? throw new InvalidOperationException("Packet transport has not started.")).GetUtcNow());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingYellowTeamTransport : Duck.Testing.RefereeDriver.IGameControllerWebSocketTransport
    {
        public List<string> Messages { get; } = [];

        public Task<Duck.Testing.RefereeDriver.GameControllerContinuationState?> ReadContinuationStateAsync(
            Uri endpoint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Duck.Testing.RefereeDriver.GameControllerContinuationState?>(null);
        }

        public Task SendJsonAsync(Uri endpoint, string json, CancellationToken cancellationToken)
        {
            Messages.Add(json);
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedGameControllerReadinessMonitor(
        params GameControllerRuntimeReadiness[] runtimeStates) : IGameControllerReadinessMonitor
    {
        private readonly Queue<GameControllerRuntimeReadiness> states = new(runtimeStates);
        private GameControllerRuntimeReadiness lastState = GameControllerRuntimeReadiness.Healthy;

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<GameControllerRuntimeReadiness> GetRuntimeReadinessAsync(CancellationToken cancellationToken)
        {
            if (states.TryDequeue(out var nextState)) lastState = nextState;
            return Task.FromResult(lastState);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeDockerClient : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"duck-wrapper-test-{Guid.NewGuid():N}");
        private (HttpListener Listener, int Port)? healthPortLease;

        public FakeDockerClient(
            bool slowCreate,
            bool foreignImage,
            string processName = "simulator-cli",
            bool slowStop = false,
            bool emptyDiscovery = false,
            bool rejectRemove = false,
            bool delayedDiscovery = false,
            int craneProbeTimeoutResponses = 0,
            bool inspectFailure = false,
            bool changeOwnerOnStop = false,
            bool recordLogFollowerPid = false)
        {
            Directory.CreateDirectory(directory);
            LogFollowerPidPath = Path.Combine(directory, "log-follower.pid");
            TracePath = Path.Combine(directory, "docker-trace.log");
            var spec = CreateSpec();
            var inspection = new
            {
                Id = FullContainerId,
                Name = $"/{spec.ContainerName}",
                Config = new
                {
                    Image = foreignImage ? "foreign:image" : spec.Image,
                    Labels = new Dictionary<string, string>
                    {
                        [DockerContainerSpec.OwnerLabel] = DockerContainerSpec.OwnerValue,
                        [DockerContainerSpec.StackLabel] = spec.StackId,
                        [DockerContainerSpec.ResourceLabel] = spec.ResourceName,
                        [DockerContainerSpec.RunLabel] = spec.RunId,
                    },
                },
                HostConfig = new { NetworkMode = "host" },
                State = new { Running = true },
            };
            InspectionPath = Path.Combine(directory, "inspection.json");
            File.WriteAllText(InspectionPath, JsonSerializer.Serialize(inspection));
            ExpectedProcessExitedPath = Path.Combine(directory, "process-exited");
            var discoveryMarkerPath = Path.Combine(directory, "discovery-seen");
            var craneProbeCountPath = Path.Combine(directory, "crane-probe-count");
            var craneProbeCommand = craneProbeTimeoutResponses == 0
                ? "  exec) exit 9 ;;"
                : "  exec) count=$(cat '" + craneProbeCountPath + "' 2>/dev/null || echo 0); " +
                "count=$((count + 1)); echo \"$count\" > '" + craneProbeCountPath + "'; " +
                    "if [ \"$count\" -le " + craneProbeTimeoutResponses + " ]; then echo 'password=CRANE_DIAGNOSTIC_SENTINEL' >&2; exit 124; fi; " +
                    "printf 'DUCK_CRANE_ROS_SETUP_OK\\nDUCK_CRANE_TEAM_NAME_OK:crane\\n/session_controller\\n' ;;";
            ExecutablePath = Path.Combine(directory, "docker-fake");
            var createDelay = slowCreate ? "sleep 20" : ":";
            File.WriteAllText(ExecutablePath, string.Join('\n',
            [
                "#!/bin/sh",
                $"printf '%s\\n' \"$*\" >> '{TracePath}'",
                "case \"$1\" in",
                $"  run) {createDelay}; echo {FullContainerId} ;;",
                $"  ps) {(emptyDiscovery ? ":" : delayedDiscovery ? $"if [ -f '{discoveryMarkerPath}' ]; then echo {AbbreviatedContainerId}; else touch '{discoveryMarkerPath}'; fi" : $"echo {AbbreviatedContainerId}")} ;;",
                $"  inspect) {(inspectFailure ? "echo inspect rejected >&2; exit 9" : $"cat '{InspectionPath}'")} ;;",
                $"  top) echo 'PID USER COMMAND'; if [ -f '{ExpectedProcessExitedPath}' ]; then echo '1 root exited-process'; else echo '1 root {processName}'; fi ;;",
                craneProbeCommand,
                recordLogFollowerPid
                    ? $"  logs) printf '%s\\n' \"$$\" > '{LogFollowerPidPath}'; exec sleep 120 ;;"
                    : "  logs) exec sleep 120 ;;",
                $"  stop) {(slowStop ? "sleep 20" : ":")}; {(changeOwnerOnStop ? $"sed 's/run-17/foreign-run/' '{InspectionPath}' > '{InspectionPath}.tmp' && mv '{InspectionPath}.tmp' '{InspectionPath}'" : ":")}; exit 0 ;;",
                $"  rm) {(rejectRemove ? "echo remove rejected >&2; exit 7" : "exit 0")} ;;",
                "  *) exit 9 ;;",
                "esac",
            ]));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(ExecutablePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public string ExecutablePath { get; }

        public string TracePath { get; }

        public string LogFollowerPidPath { get; }

        private string InspectionPath { get; }

        private string ExpectedProcessExitedPath { get; }

        public void MarkExpectedProcessExited() => File.WriteAllText(ExpectedProcessExitedPath, "exited");

        public void MarkContainerForeign()
        {
            var inspection = JsonNode.Parse(File.ReadAllText(InspectionPath))?.AsObject()
                ?? throw new InvalidOperationException("Fake inspection did not contain an object.");
            var labels = inspection["Config"]?["Labels"]?.AsObject()
                ?? throw new InvalidOperationException("Fake inspection did not contain labels.");
            labels[DockerContainerSpec.RunLabel] = "foreign-run";
            File.WriteAllText(InspectionPath, inspection.ToJsonString());
        }

        public DockerWrapperLaunchOptions Options(Func<int>? proposePort = null)
        {
            var lease = healthPortLease ??= AcquireHealthPortLease(proposePort ?? ProposeHealthPort);
            return new(
                "simulator", "test/image:tag", ["tini", "--", "simulator"], new(), "stack-17", "run-17", lease.Port,
                ExecutablePath, "simulator-cli");
        }

        public void Dispose()
        {
            healthPortLease?.Listener.Close();
            Directory.Delete(directory, recursive: true);
        }

        private static DockerContainerSpec CreateSpec() =>
            new("simulator", "test/image:tag", ["tini", "--", "simulator"], new Dictionary<string, string>(), "stack-17", "run-17");
    }
}

/// <summary>AppHost の通常の停止操作と後始末を検証する。</summary>
[Collection("Process environment")]
public sealed class DockerContainerWrapperPublicShutdownTests
{
    /// <summary>通常の終了処理はログ回収の時間切れを終了値に反映し、所有コンテナとログ子を後始末する。</summary>
    [Fact]
    public Task PublicShutdownReportsObservedReapDeadlineAndCleansOwnedResources() =>
        OperatingSystem.IsWindows() ? Task.CompletedTask : DockerContainerWrapperLifecycleTests.VerifyPublicLogFollowerReapAsync();
}
