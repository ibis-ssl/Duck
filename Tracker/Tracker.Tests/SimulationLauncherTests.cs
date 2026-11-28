namespace Tracker.Tests;

/// <summary>起動ランチャーの既定値、引数の組み合わせと永続スタックの停止条件を検証します。</summary>
public sealed class SimulationLauncherTests
{
    [Theory]
    [InlineData("1")]
    [InlineData("60")]
    [InlineData("148")]
    public void MatchHalfSecondsAcceptsValidValues(string value)
    {
        var options = Launcher.Options.Parse(["--play-match", "--half-seconds", value]);
        Assert.Equal(int.Parse(value), options.HalfSeconds);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("149")]
    [InlineData("abc")]
    public void MatchHalfSecondsRejectsInvalidValues(string value) =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds", value]));

    [Fact]
    public void MatchHalfSecondsDefaultsAndRejectsDuplicateOrMissingValue()
    {
        Assert.Equal(45, Launcher.Options.Parse(["--play-match"]).HalfSeconds);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds", "45", "--half-seconds", "60"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--helper-free-compose", "--half-seconds", "60"]));
    }

    [Fact]
    public void StandardMatchEntryInvokesSharedInputPreparationAndOnlyExplicitOptionGrantsFetch()
    {
        var standard = Launcher.BuildMatchPreparationArguments("/repo", Launcher.Options.Parse(["--play-match"]), allowFetch: false);
        Assert.Equal(new[] { "run", "--file", Path.Combine("/repo", "scripts", "prepare-match-inputs.cs"), "--", "--windows-match",
            "--output", Path.Combine("/repo", "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0") }, standard);

        var approved = Launcher.BuildMatchPreparationArguments("/repo",
            Launcher.Options.Parse(["--play-match"]), allowFetch: true);
        Assert.Equal([.. standard, "--allow-fetch"], approved);
        var scoped = Launcher.BuildMatchPreparationArguments("/repo", Launcher.Options.Parse(["--play-match"]),
            allowFetch: true, approvedPlanFingerprint: new string('a', 64));
        Assert.Equal([.. standard, "--allow-fetch", "--approved-plan-sha256", new string('a', 64)], scoped);
        Assert.Empty(Launcher.BuildMatchPreparationArguments("/repo", Launcher.Options.Parse([]), allowFetch: true));
    }

    [Fact]
    public void DcpContextGuardAllowsTheActiveContextButRejectsASeparateContextBeforePreparation()
    {
        Launcher.EnsureDcpContextMatchesActiveCli("default", "default");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            Launcher.EnsureDcpContextMatchesActiveCli("desktop-linux", "default"));

        Assert.Contains("cannot set a Docker context separately for DCP", failure.Message, StringComparison.Ordinal);
        Assert.Contains("No fetch, generation, checkout, or match startup", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DcpPreflightUsesTheSameResolvedCliContextAndEffectiveEngine()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-cli-identity-");
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "selected")).FullName;
        var decoyDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "decoy")).FullName;
        var selectedCli = Path.Combine(selectedDirectory, "docker.exe");
        File.WriteAllText(selectedCli, "selected Docker CLI");
        File.WriteAllText(Path.Combine(decoyDirectory, "docker.exe"), "decoy Docker CLI");
        var calls = new List<(string Executable, IReadOnlyList<string> Arguments)>();

        var engineId = await Launcher.VerifyDcpDockerIdentityAsync(
            selectedCli,
            "default",
            "engine-123",
            (executable, arguments) =>
            {
                calls.Add((executable, arguments));
                var output = arguments.SequenceEqual(["context", "show"]) ? "default\n" : "engine-123\n";
                return Task.FromResult((0, output, string.Empty));
            },
            processPath: string.Join(';', decoyDirectory, selectedDirectory),
            isWindows: true);

        Assert.Equal("engine-123", engineId);
        Assert.Equal(3, calls.Count);
        Assert.All(calls, call => Assert.Equal(Path.GetFullPath(selectedCli), call.Executable));
        Assert.Equal(new[] { "context", "show" }, calls[0].Arguments);
        Assert.Equal(new[] { "--context", "default", "info", "--format", "{{.ID}}" }, calls[1].Arguments);
        Assert.Equal(new[] { "info", "--format", "{{.ID}}" }, calls[2].Arguments);
    }

    [Fact]
    public async Task DcpIdentityChecksPassTheResolvedProcessContextToEveryCapture()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-process-context-");
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "selected")).FullName;
        var decoyDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "decoy")).FullName;
        var workingDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "work")).FullName;
        var docker = Path.Combine(selectedDirectory, "docker.exe");
        File.WriteAllText(docker, "selected Docker CLI");
        File.WriteAllText(Path.Combine(decoyDirectory, "docker.exe"), "decoy Docker CLI");
        var processPath = string.Join(';', decoyDirectory, selectedDirectory);
        var selectedPath = Launcher.PrependExecutableDirectoryToPath(docker, processPath, isWindows: true);
        var processEnvironment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["PATH"] = selectedPath,
            ["PATHEXT"] = ".CMD;.EXE",
            ["NoDefaultCurrentDirectoryInExePath"] = "1",
            ["DOCKER_CONFIG"] = Path.Combine(sandbox.Path, "docker-config"),
        };
        var captures = new List<(string Executable, string[] Arguments, string WorkingDirectory,
            Dictionary<string, string?>? Environment)>();
        Task<(int ExitCode, string Stdout, string Stderr)> CaptureWithContext(string executable,
            IReadOnlyList<string> arguments, string cwd, IReadOnlyDictionary<string, string?>? environment)
        {
            captures.Add((executable, arguments.ToArray(), cwd,
                environment?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)));
            var output = arguments.SequenceEqual(["context", "show"]) ? "default\n" : "engine-context\n";
            return Task.FromResult((0, output, string.Empty));
        }

        var approved = await Launcher.ReadDockerEngineIdForDcpAsync(docker, "default",
            processPath: processPath, pathExt: ".CMD;.EXE", isWindows: true,
            workingDirectory: workingDirectory, skipCurrentDirectory: true,
            processEnvironment: processEnvironment, captureWithProcessContext: CaptureWithContext);
        var afterApproval = await Launcher.VerifyDcpDockerIdentityAsync(docker, "default", approved,
            processPath: processPath, pathExt: ".CMD;.EXE", isWindows: true,
            workingDirectory: workingDirectory, skipCurrentDirectory: true,
            processEnvironment: processEnvironment, captureWithProcessContext: CaptureWithContext);
        var appHostHandoff = await Launcher.VerifyDcpDockerIdentityAsync(docker, "default", approved,
            processPath: processPath, pathExt: ".CMD;.EXE", isWindows: true,
            workingDirectory: workingDirectory, skipCurrentDirectory: true,
            processEnvironment: processEnvironment, captureWithProcessContext: CaptureWithContext);

        Assert.Equal("engine-context", approved);
        Assert.Equal(approved, afterApproval);
        Assert.Equal(approved, appHostHandoff);
        Assert.Equal(9, captures.Count);
        Assert.All(captures, capture =>
        {
            Assert.Equal(Path.GetFullPath(docker), capture.Executable);
            Assert.Equal(workingDirectory, capture.WorkingDirectory);
            Assert.True(capture.Arguments.SequenceEqual(["context", "show"]) ||
                capture.Arguments.SequenceEqual(["--context", "default", "info", "--format", "{{.ID}}"] ) ||
                capture.Arguments.SequenceEqual(["info", "--format", "{{.ID}}"]));
            Assert.Equal(selectedPath, capture.Environment!["PATH"]);
            Assert.Equal(".CMD;.EXE", capture.Environment["PATHEXT"]);
            Assert.Equal("1", capture.Environment["NoDefaultCurrentDirectoryInExePath"]);
            Assert.Equal(Path.Combine(sandbox.Path, "docker-config"), capture.Environment["DOCKER_CONFIG"]);
        });
        Assert.Equal(new[] { "context", "show" }, captures[0].Arguments);
        Assert.Equal(new[] { "--context", "default", "info", "--format", "{{.ID}}" }, captures[1].Arguments);
        Assert.Equal(new[] { "info", "--format", "{{.ID}}" }, captures[2].Arguments);
        Assert.Equal(captures.Take(3).Select(call => string.Join(' ', call.Arguments)),
            captures.Skip(3).Take(3).Select(call => string.Join(' ', call.Arguments)));
        Assert.Equal(captures.Take(3).Select(call => string.Join(' ', call.Arguments)),
            captures.Skip(6).Take(3).Select(call => string.Join(' ', call.Arguments)));
    }

    [Fact]
    public async Task DcpPreflightRejectsCliAliasBeforeAnyDockerReadOrPreparation()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-cli-alias-");
        var directory = sandbox.Path;
        var alias = Path.Combine(directory, "docker-alt.exe");
        File.WriteAllText(alias, "selected alias");
        File.WriteAllText(Path.Combine(directory, "docker.exe"), "DCP's actual Docker CLI");
        var calls = 0;
        var preparationStarted = false;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await Launcher.ReadDockerEngineIdForDcpAsync(alias, "default",
                (_, _) => { calls++; return Task.FromResult((0, "engine-123", string.Empty)); },
                processPath: directory, isWindows: true);
            preparationStarted = true;
        });

        Assert.Contains("differs from the executable DCP resolves", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
        Assert.False(preparationStarted);
    }

    [Fact]
    public async Task DcpPreflightRejectsCurrentDirectoryShadowBeforeAnyDockerReadOrPreparation()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-cwd-shadow-");
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "selected")).FullName;
        var selectedCli = Path.Combine(selectedDirectory, "docker.exe");
        File.WriteAllText(selectedCli, "selected Docker CLI");
        File.WriteAllText(Path.Combine(sandbox.Path, "docker.exe"), "DCP current-directory shadow");
        var calls = 0;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.ReadDockerEngineIdForDcpAsync(selectedCli, "default",
                (_, _) => { calls++; return Task.FromResult((0, "engine-123", string.Empty)); },
                processPath: selectedDirectory, isWindows: true, workingDirectory: sandbox.Path));

        Assert.Contains("ErrDot", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void DcpPreflightSkipsRelativePathEntriesThatCannotResolveDocker()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-empty-relative-path-");
        var relativeDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "relative")).FullName;
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "selected")).FullName;
        var docker = Path.Combine(selectedDirectory, "docker.exe");
        File.WriteAllText(docker, "Docker CLI");
        var relativeEntry = Path.GetRelativePath(Directory.GetCurrentDirectory(), relativeDirectory);

        var resolved = Launcher.ResolveDcpDockerExecutablePath(docker,
            string.Join(';', relativeEntry, selectedDirectory), isWindows: true, skipCurrentDirectory: true);

        Assert.Equal(Path.GetFullPath(docker), resolved);
    }

    [Fact]
    public void DcpPreflightRejectsPathextWhitespaceBeforeDockerReadOrPreparation()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-pathext-whitespace-");
        var directory = sandbox.Path;
        var docker = Path.Combine(directory, "docker.exe");
        File.WriteAllText(docker, "Docker CLI");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            Launcher.ResolveDcpDockerExecutablePath(docker, directory, ".exe ;.bat",
                isWindows: true, skipCurrentDirectory: true));

        Assert.Contains("PATHEXT contains whitespace", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultDockerCommandRejectsCurrentDirectoryCandidateBeforeIdentityRead()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-cwd-default-command-");
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "selected")).FullName;
        File.WriteAllText(Path.Combine(selectedDirectory, "docker.exe"), "selected Docker CLI");
        File.WriteAllText(Path.Combine(sandbox.Path, "docker.exe"), "CWD shadow");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            Launcher.ResolveDcpDockerExecutablePath("docker", selectedDirectory, ".exe",
                isWindows: true, workingDirectory: sandbox.Path, skipCurrentDirectory: false));

        Assert.Contains("ErrDot", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DcpIdentityChecksUseAmbientPathextAndSameLookupForApprovalAndHandoff()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-ambient-lookup-");
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var oldPathExt = Environment.GetEnvironmentVariable("PATHEXT");
        var oldDirectory = Environment.CurrentDirectory;
        try
        {
            var workingDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "work")).FullName;
            Environment.CurrentDirectory = workingDirectory;
            var docker = Path.Combine(sandbox.Path, "docker.cmd");
            File.WriteAllText(docker, "selected Docker CLI");
            File.WriteAllText(Path.Combine(sandbox.Path, "docker.exe"), "PATH order decoy");
            Environment.SetEnvironmentVariable("PATH", sandbox.Path);
            Environment.SetEnvironmentVariable("PATHEXT", ".CMD;.EXE");
            var calls = new List<string>();

            Task<(int ExitCode, string Stdout, string Stderr)> Capture(string executable, IReadOnlyList<string> arguments)
            {
                calls.Add(executable);
                var stdout = arguments.SequenceEqual(["context", "show"]) ? "default\n" : "engine-ambient\n";
                return Task.FromResult((0, stdout, string.Empty));
            }

            var approved = await Launcher.ReadDockerEngineIdForDcpAsync(docker, "default", Capture, isWindows: true);
            var rechecked = await Launcher.VerifyDcpDockerIdentityAsync(docker, "default", approved, Capture,
                isWindows: true);

            Assert.Equal("engine-ambient", rechecked);
            Assert.Equal(6, calls.Count);
            Assert.All(calls, executable => Assert.Equal(Path.GetFullPath(docker), executable));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.SetEnvironmentVariable("PATHEXT", oldPathExt);
            Environment.CurrentDirectory = oldDirectory;
        }
    }

    [Fact]
    public async Task DcpPreflightRejectsContextAndEffectiveEngineDriftBeforePreparation()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-engine-drift-");
        var directory = sandbox.Path;
        var docker = Path.Combine(directory, "docker.exe");
        File.WriteAllText(docker, "Docker CLI");
        var calls = 0;
        var contextMismatch = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.ReadDockerEngineIdForDcpAsync(docker, "desktop-linux",
                (_, arguments) =>
                {
                    calls++;
                    return Task.FromResult((0, "default\n", string.Empty));
                }, processPath: directory, isWindows: true));
        Assert.Contains("cannot set a Docker context separately for DCP", contextMismatch.Message, StringComparison.Ordinal);
        Assert.Equal(1, calls);

        calls = 0;
        var engineMismatch = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.ReadDockerEngineIdForDcpAsync(docker, "default",
                (_, arguments) =>
                {
                    calls++;
                    var output = arguments.SequenceEqual(["context", "show"]) ? "default\n"
                        : arguments.SequenceEqual(["info", "--format", "{{.ID}}"])
                            ? "environment-engine\n" : "context-engine\n";
                    return Task.FromResult((0, output, string.Empty));
                }, processPath: directory, isWindows: true));

        Assert.Contains("DCP's inherited Docker CLI environment resolves Engine", engineMismatch.Message, StringComparison.Ordinal);
        Assert.Contains("No fetch, generation, checkout, or match startup", engineMismatch.Message, StringComparison.Ordinal);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task DcpIdentityRecheckRejectsEffectiveEndpointChangeAfterConfirmationBeforeMutation()
    {
        using var sandbox = new TemporaryDirectory("duck-dcp-confirmation-drift-");
        var directory = sandbox.Path;
        var docker = Path.Combine(directory, "docker.exe");
        File.WriteAllText(docker, "Docker CLI");
        var state = "approved-engine";
        var calls = 0;
        Task<(int ExitCode, string Stdout, string Stderr)> Capture(string _, IReadOnlyList<string> arguments)
        {
            calls++;
            var output = arguments.SequenceEqual(["context", "show"]) ? "default\n" : state + "\n";
            return Task.FromResult((0, output, string.Empty));
        }

        var approved = await Launcher.ReadDockerEngineIdForDcpAsync(docker, "default", Capture,
            processPath: directory, isWindows: true);
        Assert.Equal("approved-engine", approved);
        var userConfirmed = true;
        state = "changed-effective-engine";
        var mutated = false;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            Assert.True(userConfirmed);
            await Launcher.VerifyDcpDockerIdentityAsync(docker, "default", approved, Capture,
                processPath: directory, isWindows: true);
            mutated = true; // Represents the first approved checkout/image/helper side effect.
        });

        Assert.Contains("effective Engine changed", failure.Message, StringComparison.Ordinal);
        Assert.False(mutated);
        Assert.Equal(6, calls);
    }

    [Fact]
    public async Task CombinedMatchPlanListsProtoAssetsAndImagesBeforeARefusalStartsAnyWork()
    {
        var proto = new Launcher.ProtoPreparationReadOnlyPlan(
            [new Launcher.ProtoPreparationTarget("ssl-simulation-protocol", "fixed-commit",
                "https://github.com/RoboCup-SSL/ssl-simulation-protocol", "/repo/.git/modules/proto", "/repo/SslProto/proto")],
            []);
        var inputs = new Launcher.MatchPreparationReadOnlyPlan(
            ["CM4 Linux helper: /repo/bin/cm4-transport-control and /repo/bin/cm4-transport-control.sha256"],
            ["generate CM4 Linux helper", "builder image fixed/ref@sha256:builder", "runtime image fixed/ref@sha256:runtime"],
            ["fixed/ref@sha256:runtime"], ["fixed/ref@sha256:builder"],
            ["fixed/ref@sha256:runtime"], ["simulator: fixed/ref@sha256:runtime (linux/amd64 sha256:runtime)"]);
        var targets = Launcher.BuildCombinedPreparationTargets(proto, inputs);
        var displayed = new List<string>();
        Launcher.DisplayMatchPreparationPlan(proto, inputs, displayed.Add);
        var writes = 0;
        var result = await Launcher.ConfirmMatchPreparationAsync(targets, () => false, () => "no",
            displayed.Add, _ => { });
        if (result) writes++;

        Assert.False(result);
        Assert.Equal(0, writes);
        Assert.Contains(targets, target => target.Contains("fixed-commit", StringComparison.Ordinal));
        Assert.Contains(targets, target => target.Contains("builder", StringComparison.Ordinal));
        Assert.Contains(targets, target => target.Contains("runtime", StringComparison.Ordinal));
        Assert.Contains(displayed, line => line.Contains("CM4 Linux helper", StringComparison.Ordinal));
        Assert.Contains(displayed, line => line.Contains("linux/amd64 sha256:runtime", StringComparison.Ordinal));
        Assert.Contains(displayed, line => line.Contains("Enter FETCH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FileBasedPreparationPlanCompilesAndRoundTripsThroughParentBeforeAnyMutation()
    {
        var root = FindRepositoryRoot();
        var launcher = await RunFileBasedAsync(root, "scripts/start-duck-simulation.cs", ["--bad"], new Dictionary<string, string?>());
        Assert.NotEqual(0, launcher.ExitCode);
        Assert.Contains("Unknown argument '--bad'", launcher.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("MatchInputPreparation", launcher.Stderr, StringComparison.Ordinal);
        if (OperatingSystem.IsWindows()) return;

        var sandbox = Directory.CreateTempSubdirectory("duck-file-based-plan-");
        try
        {
            var docker = Path.Combine(sandbox.FullName, "docker");
            var dockerLog = Path.Combine(sandbox.FullName, "docker-commands.log");
            var inspectCount = Path.Combine(sandbox.FullName, "transfer-inspects.txt");
            var output = FileBasedOutput(sandbox);
            var changedImage = MatchInputPreparation.WindowsFixedImagePins[^1];
            await File.WriteAllTextAsync(docker, $$"""
                #!/bin/sh
                printf '%s\n' "$*" >> "$DUCK_TEST_DOCKER_LOG"
                if [ "$1" = context ] && [ "$2" = show ]; then
                  printf 'desktop-linux\n'
                  exit 0
                fi
                if { [ "$3" = info ] && [ "$4" = --format ] && [ "${#5}" -lt 20 ]; } ||
                   { [ "$1" = info ] && [ "$2" = --format ]; }; then
                  printf 'duck-test-engine\n'
                  exit 0
                fi
                if [ "$3" = info ]; then
                  printf '{"Mirrors":[],"IndexConfigs":{},"InsecureRegistryCIDRs":["127.0.0.0/8","::1/128"]}\n'
                  exit 0
                fi
                if [ "$3" = image ] && [ "$4" = inspect ] && [ "$9" = "$DUCK_TEST_CHANGED_REF" ]; then
                  count=0
                  if [ -f "$DUCK_TEST_INSPECT_COUNT" ]; then count=$(cat "$DUCK_TEST_INSPECT_COUNT"); fi
                  count=$((count + 1))
                  printf '%s' "$count" > "$DUCK_TEST_INSPECT_COUNT"
                  if [ "$count" -ge 2 ]; then
                    printf 'sha256:transfer|linux|amd64|%s|["%s"]\n' "$DUCK_TEST_CHANGED_DIGEST" "$9"
                    exit 0
                  fi
                fi
                if [ "$3" = image ] && [ "$4" = inspect ] && [ "$5" = --format ] && [ "$7" = "$DUCK_TEST_CHANGED_REF" ]; then
                  printf 'sha256:transfer|linux|amd64||["%s"]\n' "$DUCK_TEST_CHANGED_REF"
                  exit 0
                fi
                echo 'Error response from daemon: No such image' >&2
                exit 1
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var processEnvironment = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["PATH"] = sandbox.FullName + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["DUCK_TEST_DOCKER_LOG"] = dockerLog,
                ["DUCK_TEST_INSPECT_COUNT"] = inspectCount,
                ["DUCK_TEST_CHANGED_REF"] = changedImage.PinnedReference,
                ["DUCK_TEST_CHANGED_DIGEST"] = changedImage.PlatformDigest,
            };

            var plan = await Launcher.ReadMatchPreparationPlanAsync(
                FindDotnetExecutable(), root, output, directMatchMode: false, processEnvironment);
            Assert.Contains(plan.MissingInputs, item => item.Contains("CM4 Linux helper", StringComparison.Ordinal));
            Assert.DoesNotContain(plan.MissingInputs, item => item.Contains("AutoRef", StringComparison.Ordinal));
            Assert.Contains(plan.MissingBuilderImagePins, reference => reference.Contains("crane", StringComparison.Ordinal));
            Assert.DoesNotContain(plan.MissingBuilderImagePins,
                reference => reference == MatchInputPreparation.SumatraBuilderImage);
            Assert.NotEmpty(plan.FixedRuntimeImagePlans);
            var proto = new Launcher.ProtoPreparationReadOnlyPlan(
                [new Launcher.ProtoPreparationTarget("ssl-simulation-protocol", "fixed", "https://example.invalid/proto", "/repo/.git/modules/proto", "/repo/SslProto/proto")], []);
            var combined = Launcher.BuildCombinedPreparationTargets(proto, plan);
            Assert.Contains(combined, item => item.Contains("ssl-simulation-protocol", StringComparison.Ordinal));
            Assert.Contains(combined, item => item.Contains("CM4 Linux helper", StringComparison.Ordinal));
            Assert.False(await Launcher.ConfirmMatchPreparationAsync(combined, () => false, () => "no", _ => { }, _ => { }));
            var planCommands = await File.ReadAllLinesAsync(dockerLog);
            Assert.NotEmpty(planCommands);
                    Assert.All(planCommands, command => Assert.True(command.Contains("image inspect", StringComparison.Ordinal) ||
                        command.Contains("info --format {{.ID}}", StringComparison.Ordinal) || command == "context show"));
        }
        finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
    }

    [Fact]
    public async Task FileBasedApprovalMatrixPreservesCraneRolesAndStopsInvalidPlansBeforeStartup()
    {
        if (OperatingSystem.IsWindows()) return;
        var crane = MatchInputPreparation.StandardCraneBuilderImage;
        var allRuntimePins = MatchInputPreparation.WindowsFixedImagePins.Select(image => image.PinnedReference).ToArray();
        var cases = new[]
        {
            new ApprovalMatrixCase("all fixed images present", [], null, "ready"),
            new ApprovalMatrixCase("Crane only missing", [crane], null, "crane-only"),
            new ApprovalMatrixCase("all fixed images missing", allRuntimePins, null, "all-missing"),
            new ApprovalMatrixCase("expected tag without fixed alias", [],
                MatchInputPreparation.WindowsFixedImagePins.First(image => image.Reference != image.PinnedReference), "tag-only"),
            new ApprovalMatrixCase("image missing after approval", [], null, "after-approval"),
        };
        var observed = new List<string>();
        foreach (var scenario in cases)
        {
            var sandbox = Directory.CreateTempSubdirectory("duck-file-based-approval-matrix-");
            try
            {
                var root = FindRepositoryRoot();
                var dockerLog = Path.Combine(sandbox.FullName, "docker-commands.log");
                var output = FileBasedOutput(sandbox);
                var missing = scenario.MissingFixedImages.ToArray();
                var tagOnlyReference = scenario.TagOnlyImage?.PinnedReference;
                WriteDockerStub(sandbox, dockerLog, tagOnlyReference: tagOnlyReference);
                var environment = DockerEnvironment(sandbox, dockerLog, defaultArchitecture: "amd64",
                    tagOnlyReference: tagOnlyReference, missingFixedImages: missing);

                var planResult = await RunFileBasedAsync(root, "scripts/prepare-match-inputs.cs",
                    ["--plan-windows-match", "--output", output], environment);
                if (scenario.Kind == "tag-only")
                {
                    Assert.NotEqual(0, planResult.ExitCode);
                    Assert.Contains("present without its fixed digest reference", planResult.Stderr, StringComparison.OrdinalIgnoreCase);
                    var planningCommands = await File.ReadAllLinesAsync(dockerLog);
                    Assert.NotEmpty(planningCommands);
                    Assert.All(planningCommands, command => Assert.True(command.Contains("image inspect", StringComparison.Ordinal) ||
                        command.Contains("info --format {{.ID}}", StringComparison.Ordinal) || command == "context show"));
                    Assert.DoesNotContain(planningCommands, command => command.Contains(" pull ", StringComparison.Ordinal) ||
                        command.Contains(" run ", StringComparison.Ordinal));
                    Assert.False(Directory.Exists(output));
                    observed.Add("tag-only: rejected during plan; no output, pull, or generation");
                    continue;
                }

                var plan = await Launcher.ReadMatchPreparationPlanAsync(
                    FindDotnetExecutable(), root, output, directMatchMode: false, environment);
                if (scenario.Kind == "crane-only" || scenario.Kind == "all-missing")
                {
                    Assert.Contains(crane, plan.MissingBuilderImagePins, StringComparer.Ordinal);
                    Assert.Contains(crane, plan.MissingRuntimeImagePins, StringComparer.Ordinal);
                    var craneTarget = Assert.Single(plan.FetchTargets, target => target.Contains(crane, StringComparison.Ordinal));
                    Assert.Contains("generation builder", craneTarget, StringComparison.Ordinal);
                    Assert.Contains("match runtime", craneTarget, StringComparison.Ordinal);
                }
                if (scenario.Kind == "all-missing")
                    Assert.Equal(allRuntimePins.OrderBy(pin => pin, StringComparer.Ordinal),
                        plan.MissingRuntimeImagePins.OrderBy(pin => pin, StringComparer.Ordinal));

                var combined = Launcher.BuildCombinedPreparationTargets(new Launcher.ProtoPreparationReadOnlyPlan([], []), plan);
                Assert.True(await Launcher.ConfirmMatchPreparationAsync(combined, () => false, () => "FETCH", _ => { }, _ => { }));
                File.Delete(dockerLog);
                var approvedAllowFetch = Launcher.Options.Parse(["--play-match"]);

                if (scenario.Kind == "after-approval")
                {
                    var changedImage = MatchInputPreparation.WindowsFixedImagePins.First();
                    environment["DUCK_TEST_MISSING_FIXED_IMAGES"] = System.Text.Json.JsonSerializer.Serialize(new[] { changedImage.PinnedReference });
                    var startupActions = new List<string>();
                    var validationError = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await Launcher.ValidateApprovedMatchPreparationAsync(FindDotnetExecutable(), root, approvedAllowFetch,
                            allowFetch: true, approvedPlan: plan, outputDirectory: output, environment: environment);
                        startupActions.AddRange(["Proto placement", "runtime publish", "AppHost build"]);
                    });
                    Assert.Contains("became missing outside the approved plan", validationError.Message, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(startupActions);
                    Assert.False(Directory.Exists(output));
                    var commands = await File.ReadAllLinesAsync(dockerLog);
                    Assert.NotEmpty(commands);
                    Assert.All(commands, command => Assert.True(command.Contains("image inspect", StringComparison.Ordinal) ||
                        command.Contains("info --format {{.ID}}", StringComparison.Ordinal) || command == "context show"));
                    Assert.DoesNotContain(commands, command => command.Contains(" pull ", StringComparison.Ordinal) ||
                        command.Contains(" run ", StringComparison.Ordinal));
                    observed.Add("after approval: validation rejected; no pull, generation, Proto placement, publish, or build");
                    continue;
                }

                var execution = Launcher.BuildMatchPreparationArguments(root, approvedAllowFetch, allowFetch: true,
                    plan.PlanFingerprint, plan, plan.FetchTargets, output);
                var result = await RunFileBasedAsync(root, "scripts/prepare-match-inputs.cs",
                    execution.Skip(4).ToArray(), environment, leaveStandardInputOpen: true);
                Assert.Equal(0, result.ExitCode);
                var executionCommands = await File.ReadAllLinesAsync(dockerLog);
                Assert.Contains(executionCommands, command => command.Contains(" run ", StringComparison.Ordinal));
                Assert.DoesNotContain(executionCommands, command => command.Contains(" pull ", StringComparison.Ordinal) &&
                    !command.EndsWith(crane, StringComparison.Ordinal));
                var pulls = File.Exists(Path.Combine(sandbox.FullName, "docker-pulls.log"))
                    ? await File.ReadAllLinesAsync(Path.Combine(sandbox.FullName, "docker-pulls.log")) : [];
                if (scenario.Kind == "ready")
                {
                    Assert.Empty(pulls);
                    observed.Add("all fixed images present: validation and generation passed");
                }
                else
                {
                    Assert.Equal([crane], pulls);
                    observed.Add(scenario.Kind == "crane-only"
                        ? "Crane only missing: builder/runtime roles approved once; one Crane pull and generation passed"
                        : "all fixed images missing: approved Crane pull and generation passed; runtime pins remain for AppHost");
                }
                Assert.True(File.Exists(Path.Combine(output, "cm4-transport-control")));
                Assert.True(File.Exists(Path.Combine(output, "cm4-transport-control.sha256")));
            }
            finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
        }

        Assert.Equal(cases.Length, observed.Count);
        Assert.Equal(new[]
        {
            "all fixed images present: validation and generation passed",
            "Crane only missing: builder/runtime roles approved once; one Crane pull and generation passed",
            "all fixed images missing: approved Crane pull and generation passed; runtime pins remain for AppHost",
            "tag-only: rejected during plan; no output, pull, or generation",
            "after approval: validation rejected; no pull, generation, Proto placement, publish, or build",
        }, observed);
    }

    [Fact]
    public async Task FileBasedWindowsPlanRejectsArm64DefaultReferenceBeforeAnyPreparation()
    {
        if (OperatingSystem.IsWindows()) return;
        var sandbox = Directory.CreateTempSubdirectory("duck-file-based-arm64-plan-");
        try
        {
            var dockerLog = Path.Combine(sandbox.FullName, "docker-commands.log");
            var wrongDefaultAlias = MatchInputPreparation.WindowsFixedImagePins.First(image => image.Reference != image.PinnedReference);
            WriteDockerStub(sandbox, dockerLog, arm64DefaultReference: wrongDefaultAlias.Reference);
            var output = FileBasedOutput(sandbox);
            var environment = DockerEnvironment(sandbox, dockerLog, defaultArchitecture: "amd64",
                arm64DefaultReference: wrongDefaultAlias.Reference);

            var plan = await RunFileBasedAsync(FindRepositoryRoot(), "scripts/prepare-match-inputs.cs",
                ["--plan-windows-match", "--output", output], environment);

            Assert.NotEqual(0, plan.ExitCode);
            Assert.Contains("Default image tag", plan.Stderr, StringComparison.Ordinal);
            Assert.Contains("does not select its fixed linux/amd64 digest", plan.Stderr, StringComparison.Ordinal);
            var commands = await File.ReadAllLinesAsync(dockerLog);
            Assert.NotEmpty(commands);
            Assert.All(commands, command => Assert.True(command.Contains("image inspect", StringComparison.Ordinal) ||
                command.Contains("info --format {{.ID}}", StringComparison.Ordinal) || command == "context show"));
            var aliasInspections = commands.Where(command => command.EndsWith(wrongDefaultAlias.Reference, StringComparison.Ordinal)).ToArray();
            Assert.Contains(aliasInspections, command => command.Contains("inspect --platform linux/amd64", StringComparison.Ordinal));
            Assert.Contains(aliasInspections, command => command.Contains("image inspect --format", StringComparison.Ordinal) &&
                !command.Contains("--platform", StringComparison.Ordinal));
            Assert.DoesNotContain(commands, command => command.Contains(" pull ", StringComparison.Ordinal) ||
                command.Contains(" run ", StringComparison.Ordinal));
            Assert.False(Directory.Exists(output));
        }
        finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
    }

    [Fact]
    public async Task FileBasedPreparationUsesApprovedPlanAndSameOutputForUnchangedState()
    {
        if (OperatingSystem.IsWindows()) return;
        var sandbox = Directory.CreateTempSubdirectory("duck-file-based-plan-control-");
        try
        {
            var dockerLog = Path.Combine(sandbox.FullName, "docker-commands.log");
            var output = FileBasedOutput(sandbox);
            WriteDockerStub(sandbox, dockerLog);
            var environment = DockerEnvironment(sandbox, dockerLog, defaultArchitecture: "amd64");

            var approvedPlan = await Launcher.ReadMatchPreparationPlanAsync(
                FindDotnetExecutable(), FindRepositoryRoot(), output, directMatchMode: false, environment);
            Assert.Single(approvedPlan.MissingInputs);
            var helper = Launcher.BuildMatchPreparationArguments(FindRepositoryRoot(), Launcher.Options.Parse(["--play-match"]),
                allowFetch: true, approvedPlan.PlanFingerprint, approvedPlan, approvedPlan.FetchTargets, output);
            Assert.Contains(output, helper, StringComparer.Ordinal);

            File.Delete(dockerLog);
            var preparation = await RunFileBasedAsync(FindRepositoryRoot(), "scripts/prepare-match-inputs.cs", helper.Skip(4).ToArray(),
                environment, leaveStandardInputOpen: true);

            Assert.Equal(0, preparation.ExitCode);
            var commands = await File.ReadAllLinesAsync(dockerLog);
            Assert.Contains(commands, command => command.Contains(" run ", StringComparison.Ordinal));
            Assert.All(commands, command => Assert.True(command.Contains("image inspect", StringComparison.Ordinal) ||
                command.Contains(" run ", StringComparison.Ordinal) || command.Contains("info --format {{.ID}}", StringComparison.Ordinal) || command == "context show"));
            Assert.DoesNotContain(commands, command => command.Contains(" pull ", StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(output, "cm4-transport-control")));
            Assert.True(File.Exists(Path.Combine(output, "cm4-transport-control.sha256")));
        }
        finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
    }

    [Fact]
    public async Task FileBasedApprovedPreparationAllowsRuntimeImageMissingInApprovedPlan()
    {
        if (OperatingSystem.IsWindows()) return;
        var sandbox = Directory.CreateTempSubdirectory("duck-file-based-approved-missing-runtime-");
        try
        {
            var dockerLog = Path.Combine(sandbox.FullName, "docker-commands.log");
            var output = FileBasedOutput(sandbox);
            var image = MatchInputPreparation.WindowsFixedImagePins.First();
            WriteDockerStub(sandbox, dockerLog, approvedMissingReference: image.PinnedReference);
            var environment = DockerEnvironment(sandbox, dockerLog, defaultArchitecture: "amd64",
                approvedMissingReference: image.PinnedReference);
            var approvedPlan = await Launcher.ReadMatchPreparationPlanAsync(
                FindDotnetExecutable(), FindRepositoryRoot(), output, directMatchMode: false, environment);
            Assert.Contains(image.PinnedReference, approvedPlan.MissingRuntimeImagePins, StringComparer.Ordinal);
            var helper = Launcher.BuildMatchPreparationArguments(FindRepositoryRoot(), Launcher.Options.Parse(["--play-match"]),
                allowFetch: true, approvedPlan.PlanFingerprint, approvedPlan, approvedPlan.FetchTargets, output);

            File.Delete(dockerLog);
            var preparation = await RunFileBasedAsync(FindRepositoryRoot(), "scripts/prepare-match-inputs.cs",
                helper.Skip(4).ToArray(), environment, leaveStandardInputOpen: true);

            Assert.Equal(0, preparation.ExitCode);
            Assert.DoesNotContain("Enter FETCH", preparation.Stdout, StringComparison.Ordinal);
            var commands = await File.ReadAllLinesAsync(dockerLog);
            Assert.Contains(commands, command => command.Contains(" run ", StringComparison.Ordinal));
            Assert.DoesNotContain(commands, command => command.Contains(" pull ", StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(output, "cm4-transport-control")));
            Assert.True(File.Exists(Path.Combine(output, "cm4-transport-control.sha256")));
        }
        finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
    }

    [Fact]
    public async Task FileBasedApprovedPreparationStopsIfDefaultImageChangesToArm64()
    {
        if (OperatingSystem.IsWindows()) return;
        var sandbox = Directory.CreateTempSubdirectory("duck-file-based-default-arm64-drift-");
        try
        {
            var dockerLog = Path.Combine(sandbox.FullName, "docker-commands.log");
            var driftCount = Path.Combine(sandbox.FullName, "default-inspect-count.txt");
            var output = FileBasedOutput(sandbox);
            var image = MatchInputPreparation.WindowsFixedImagePins.First();
            WriteDockerStub(sandbox, dockerLog, defaultArchitectureDriftReference: image.PinnedReference,
                defaultArchitectureDriftCount: driftCount);
            var environment = DockerEnvironment(sandbox, dockerLog, defaultArchitecture: "amd64",
                defaultArchitectureDriftReference: image.PinnedReference, defaultArchitectureDriftCount: driftCount);
            var approvedPlan = await Launcher.ReadMatchPreparationPlanAsync(
                FindDotnetExecutable(), FindRepositoryRoot(), output, directMatchMode: false, environment);
            var helper = Launcher.BuildMatchPreparationArguments(FindRepositoryRoot(), Launcher.Options.Parse(["--play-match"]),
                allowFetch: true, approvedPlan.PlanFingerprint, approvedPlan, approvedPlan.FetchTargets, output);

            File.Delete(dockerLog);
            var preparation = await RunFileBasedAsync(FindRepositoryRoot(), "scripts/prepare-match-inputs.cs",
                helper.Skip(4).ToArray(), environment, leaveStandardInputOpen: true);

            Assert.NotEqual(0, preparation.ExitCode);
            Assert.Contains("Default fixed runtime image platform changed after approval", preparation.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("Enter FETCH", preparation.Stdout, StringComparison.Ordinal);
            var commands = await File.ReadAllLinesAsync(dockerLog);
            Assert.NotEmpty(commands);
            Assert.All(commands, command => Assert.True(command.Contains("image inspect", StringComparison.Ordinal) ||
                command.Contains("info --format {{.ID}}", StringComparison.Ordinal) || command == "context show"));
            Assert.DoesNotContain(commands, command => command.Contains(" pull ", StringComparison.Ordinal) ||
                command.Contains(" run ", StringComparison.Ordinal));
            Assert.False(Directory.Exists(output));
        }
        finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
    }

    [Fact]
    public async Task FileBasedPreparationStopsOnOutputStateDriftWithoutPromptFetchOrGeneration()
    {
        if (OperatingSystem.IsWindows()) return;
        var sandbox = Directory.CreateTempSubdirectory("duck-file-based-output-drift-");
        try
        {
            var dockerLog = Path.Combine(sandbox.FullName, "docker-commands.log");
            var output = FileBasedOutput(sandbox);
            WriteDockerStub(sandbox, dockerLog);
            var environment = DockerEnvironment(sandbox, dockerLog, defaultArchitecture: "amd64");
            var approvedPlan = await Launcher.ReadMatchPreparationPlanAsync(
                FindDotnetExecutable(), FindRepositoryRoot(), output, directMatchMode: false, environment);
            var helper = Launcher.BuildMatchPreparationArguments(FindRepositoryRoot(), Launcher.Options.Parse(["--play-match"]),
                allowFetch: true, approvedPlan.PlanFingerprint, approvedPlan, approvedPlan.FetchTargets, output);

            // Simulate another writer changing the output after approval and before the child takes the lock.
            Directory.CreateDirectory(output);
            var partialArtifact = Path.Combine(output, "cm4-transport-control");
            await File.WriteAllTextAsync(partialArtifact, "concurrent writer");
            File.Delete(dockerLog);
            var preparation = await RunFileBasedAsync(FindRepositoryRoot(), "scripts/prepare-match-inputs.cs", helper.Skip(4).ToArray(),
                environment, leaveStandardInputOpen: true);

            Assert.NotEqual(0, preparation.ExitCode);
            Assert.Contains("output state changed after approval", preparation.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Enter FETCH", preparation.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("Enter FETCH", preparation.Stderr, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(output, "cm4-transport-control.sha256")));
            Assert.Equal("concurrent writer", await File.ReadAllTextAsync(partialArtifact));
            var commands = File.Exists(dockerLog) ? await File.ReadAllLinesAsync(dockerLog) : [];
            Assert.All(commands, command => Assert.True(command.Contains("info --format {{.ID}}", StringComparison.Ordinal) || command == "context show"));
        }
        finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
    }

    [Fact]
    public async Task FileBasedPlanUsesSelectedDockerCliAndStopsOnEngineMismatchBeforeImageInspection()
    {
        if (OperatingSystem.IsWindows()) return;
        var sandbox = Directory.CreateTempSubdirectory("duck-file-based-docker-target-");
        try
        {
            var root = FindRepositoryRoot();
            var selectedLog = Path.Combine(sandbox.FullName, "selected.log");
            var decoyLog = Path.Combine(sandbox.FullName, "decoy.log");
            var selected = Path.Combine(sandbox.FullName, "selected-docker");
            var decoyDirectory = Path.Combine(sandbox.FullName, "path");
            Directory.CreateDirectory(decoyDirectory);
            WriteDockerStub(sandbox, selectedLog);
            var selectedPath = Path.Combine(sandbox.FullName, "docker");
            File.Move(selectedPath, selected);
            var decoy = Path.Combine(decoyDirectory, "docker");
            await File.WriteAllTextAsync(decoy, $"#!/bin/sh\nprintf '%s\\n' \"$*\" >> '{decoyLog}'\necho DECOY-ENGINE\n");
            File.SetUnixFileMode(decoy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var output = FileBasedOutput(sandbox);
            var environment = DockerEnvironment(sandbox, selectedLog, defaultArchitecture: "amd64");
            environment["PATH"] = decoyDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

            var plan = await RunFileBasedAsync(root, "scripts/prepare-match-inputs.cs",
                ["--plan-windows-match", "--output", output, "--docker-cli", selected,
                    "--docker-context", "desktop-linux", "--docker-engine-id", "parent-engine"], environment);

            Assert.NotEqual(0, plan.ExitCode);
            Assert.Contains("does not match the parent-approved Engine", plan.Stderr, StringComparison.Ordinal);
            var commands = await File.ReadAllLinesAsync(selectedLog);
            Assert.Contains("context show", commands, StringComparer.Ordinal);
            Assert.DoesNotContain(commands, command => command.Contains("image inspect", StringComparison.Ordinal));
            Assert.False(File.Exists(decoyLog));
            Assert.False(Directory.Exists(output));
        }
        finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
    }

    [Fact]
    public async Task FileBasedApprovedPreparationRejectsExpectedTagWithoutFixedDigestAlias()
    {
        if (OperatingSystem.IsWindows()) return;
        var sandbox = Directory.CreateTempSubdirectory("duck-file-based-tag-only-");
        try
        {
            var dockerLog = Path.Combine(sandbox.FullName, "docker-commands.log");
            var output = FileBasedOutput(sandbox);
            var image = MatchInputPreparation.WindowsFixedImagePins.First(item => item.Reference != item.PinnedReference);
            WriteDockerStub(sandbox, dockerLog, tagOnlyReference: image.PinnedReference);
            var environment = DockerEnvironment(sandbox, dockerLog, defaultArchitecture: "amd64",
                tagOnlyReference: image.PinnedReference);
            var plan = await RunFileBasedAsync(FindRepositoryRoot(), "scripts/prepare-match-inputs.cs",
                ["--plan-windows-match", "--output", output], environment);

            Assert.NotEqual(0, plan.ExitCode);
            Assert.Contains("present without its fixed digest reference", plan.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Enter FETCH", plan.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("Enter FETCH", plan.Stderr, StringComparison.Ordinal);
            var commands = await File.ReadAllLinesAsync(dockerLog);
            Assert.NotEmpty(commands);
            Assert.All(commands, command => Assert.True(command.Contains("image inspect", StringComparison.Ordinal) ||
                command.Contains("info --format {{.ID}}", StringComparison.Ordinal) || command == "context show"));
            Assert.DoesNotContain(commands, command => command.Contains(" pull ", StringComparison.Ordinal) ||
                command.Contains(" run ", StringComparison.Ordinal));
            Assert.False(Directory.Exists(output));
        }
        finally { DeleteFileBasedOutput(sandbox); sandbox.Delete(recursive: true); }
    }

    private static void WriteDockerStub(DirectoryInfo sandbox, string dockerLog,
        string? changedReference = null, string? inspectCount = null, string? arm64DefaultReference = null,
        string? tagOnlyReference = null, string? approvedMissingReference = null,
        string? defaultArchitectureDriftReference = null, string? defaultArchitectureDriftCount = null)
    {
        var docker = Path.Combine(sandbox.FullName, "docker");
        File.WriteAllText(docker, """
            #!/usr/bin/env python3
            import hashlib, json, os, pathlib, sys
            args = sys.argv[1:]
            with open(os.environ["DUCK_TEST_DOCKER_LOG"], "a", encoding="utf-8") as log:
                log.write(" ".join(args) + "\n")
            if args == ["context", "show"]:
                print("desktop-linux")
                sys.exit(0)
            if args in (["--context", "desktop-linux", "info", "--format", "{{.ID}}"],
                        ["info", "--format", "{{.ID}}"]):
                print("duck-test-engine")
                sys.exit(0)
            if "info" in args:
                print('{"Mirrors":[],"IndexConfigs":{},"InsecureRegistryCIDRs":["127.0.0.0/8","::1/128"]}')
                sys.exit(0)
            if "pull" in args:
                reference = args[-1]
                if reference != os.environ["DUCK_TEST_CRANE_IMAGE"]:
                    print("unexpected test pull: " + reference, file=sys.stderr)
                    sys.exit(2)
                with open(os.environ["DUCK_TEST_PULLS_FILE"], "a", encoding="utf-8") as pulls:
                    pulls.write(reference + "\n")
                sys.exit(0)
            if "image" in args and "inspect" in args:
                reference = args[-1]
                if reference == os.environ.get("DUCK_TEST_TAG_ONLY_REF") and "--platform" in args:
                    print("Error response from daemon: No such image", file=sys.stderr)
                    sys.exit(1)
                if reference == os.environ.get("DUCK_TEST_CHANGED_REF"):
                    count_path = os.environ["DUCK_TEST_INSPECT_COUNT"]
                    try:
                        with open(count_path, encoding="utf-8") as source: count = int(source.read())
                    except FileNotFoundError:
                        count = 0
                    count += 1
                    with open(count_path, "w", encoding="utf-8") as target: target.write(str(count))
                    if "--platform" in args and count >= 2:
                        print("Error response from daemon: No such image", file=sys.stderr)
                        sys.exit(1)
                pins = json.loads(os.environ["DUCK_TEST_FIXED_IMAGE_PINS"])
                if reference not in pins:
                    print("unexpected test image: " + reference, file=sys.stderr)
                    sys.exit(2)
                digest, pinned_reference = pins[reference]
                if pinned_reference == os.environ.get("DUCK_TEST_APPROVED_MISSING_REF"):
                    print("Error response from daemon: No such image", file=sys.stderr)
                    sys.exit(1)
                missing_fixed = json.loads(os.environ["DUCK_TEST_MISSING_FIXED_IMAGES"])
                try:
                    with open(os.environ["DUCK_TEST_PULLS_FILE"], encoding="utf-8") as pulls_file:
                        pulled = {line.strip() for line in pulls_file if line.strip()}
                except FileNotFoundError:
                    pulled = set()
                if pinned_reference in missing_fixed and pinned_reference not in pulled:
                    print("Error response from daemon: No such image", file=sys.stderr)
                    sys.exit(1)
                architecture = "amd64" if "--platform" in args else os.environ["DUCK_TEST_DEFAULT_ARCH"]
                if "--platform" not in args and reference == os.environ.get("DUCK_TEST_ARM64_REF"):
                    architecture = "arm64"
                if "--platform" not in args and reference == os.environ.get("DUCK_TEST_DEFAULT_DRIFT_REF"):
                    count_path = os.environ["DUCK_TEST_DEFAULT_DRIFT_COUNT"]
                    try:
                        with open(count_path, encoding="utf-8") as source: count = int(source.read())
                    except FileNotFoundError:
                        count = 0
                    count += 1
                    with open(count_path, "w", encoding="utf-8") as target: target.write(str(count))
                    if count >= 2:
                        architecture = "arm64"
                image_id = "sha256:" + ("platform" if "--platform" in args else "default")
                print(f'{image_id}|linux|{architecture}|{digest}|[{json.dumps(pinned_reference)}]')
                sys.exit(0)
            if "run" in args:
                crane = os.environ["DUCK_TEST_CRANE_IMAGE"]
                if crane not in args or "/repo/scripts/prepare-cm4-transport.sh" not in args:
                    print("unexpected generator target", file=sys.stderr)
                    sys.exit(2)
                output = pathlib.Path(next(arg.split(":/out:", 1)[0] for arg in args if arg.endswith(":/out:rw")))
                repo = pathlib.Path(os.environ["DUCK_TEST_REPOSITORY"])
                artifact = output / "cm4-transport-control"
                artifact.write_bytes(b"generated by simulated approved crane image")
                sources = ["control_main_posix.c", "transport_control_frontend.c", "transport_control_frontend.h",
                           "transport_core.c", "transport_core.h", "transport_path_policy.c", "transport_path_policy.h",
                           "transport_server_posix.c", "transport_server_posix.h"]
                entries = [(artifact, artifact.name)]
                entries.extend((repo / "native" / "cm4-transport" / name, name) for name in sources)
                with open(output / "cm4-transport-control.sha256", "w", encoding="utf-8") as checksum:
                    for path, name in entries:
                        checksum.write(hashlib.sha256(path.read_bytes()).hexdigest() + "  " + name + "\n")
                sys.exit(0)
            print("unexpected command", file=sys.stderr)
            sys.exit(2)
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static Dictionary<string, string?> DockerEnvironment(DirectoryInfo sandbox, string dockerLog,
        string defaultArchitecture, string? changedReference = null, string? inspectCount = null,
        string? arm64DefaultReference = null, string? tagOnlyReference = null,
        string? approvedMissingReference = null, string? defaultArchitectureDriftReference = null,
        string? defaultArchitectureDriftCount = null, IReadOnlyList<string>? missingFixedImages = null)
    {
        var pins = MatchInputPreparation.WindowsFixedImagePins.ToDictionary(
            image => image.PinnedReference, image => new[] { image.PlatformDigest, image.PinnedReference }, StringComparer.Ordinal);
        foreach (var image in MatchInputPreparation.WindowsFixedImagePins)
            pins[image.Reference] = [image.PlatformDigest, image.PinnedReference];
        pins[MatchInputPreparation.StandardCraneBuilderImage] =
            [MatchInputPreparation.StandardCraneBuilderPlatformDigest, MatchInputPreparation.StandardCraneBuilderImage];
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["PATH"] = sandbox.FullName + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["DUCK_TEST_REPOSITORY"] = FindRepositoryRoot(),
            ["DUCK_TEST_CRANE_IMAGE"] = MatchInputPreparation.StandardCraneBuilderImage,
            ["DOTNET_CLI_HOME"] = sandbox.FullName,
            ["HOME"] = sandbox.FullName,
            ["XDG_DATA_HOME"] = Path.Combine(sandbox.FullName, ".local", "share"),
            ["TMPDIR"] = sandbox.FullName,
            ["TMP"] = sandbox.FullName,
            ["TEMP"] = sandbox.FullName,
            ["DUCK_TEST_DOCKER_LOG"] = dockerLog,
            ["DUCK_TEST_PULLS_FILE"] = Path.Combine(sandbox.FullName, "docker-pulls.log"),
            ["DUCK_TEST_MISSING_FIXED_IMAGES"] = System.Text.Json.JsonSerializer.Serialize(missingFixedImages ?? []),
            ["DUCK_TEST_DEFAULT_ARCH"] = defaultArchitecture,
            ["DUCK_TEST_FIXED_IMAGE_PINS"] = System.Text.Json.JsonSerializer.Serialize(pins),
            ["DUCK_TEST_CHANGED_REF"] = changedReference,
            ["DUCK_TEST_INSPECT_COUNT"] = inspectCount,
            ["DUCK_TEST_ARM64_REF"] = arm64DefaultReference,
            ["DUCK_TEST_TAG_ONLY_REF"] = tagOnlyReference,
            ["DUCK_TEST_APPROVED_MISSING_REF"] = approvedMissingReference,
            ["DUCK_TEST_DEFAULT_DRIFT_REF"] = defaultArchitectureDriftReference,
            ["DUCK_TEST_DEFAULT_DRIFT_COUNT"] = defaultArchitectureDriftCount,
        };
    }

    private sealed record ApprovalMatrixCase(string Name, string[] MissingFixedImages,
        MatchInputPreparation.FixedImagePin? TagOnlyImage, string Kind);

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunFileBasedAsync(string root, string script,
        string[] arguments, IReadOnlyDictionary<string, string?> environment, string standardInput = "", bool leaveStandardInputOpen = false)
    {
        var start = new System.Diagnostics.ProcessStartInfo(FindDotnetExecutable())
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("--file");
        start.ArgumentList.Add(Path.Combine(root, script));
        start.ArgumentList.Add("--");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (key, value) in environment) start.Environment[key] = value;
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!leaveStandardInputOpen)
        {
            await process.StandardInput.WriteAsync(standardInput);
            process.StandardInput.Close();
        }
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The file-based command waited for standard input instead of completing.");
        }
        return (process.ExitCode, await stdout, await stderr);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(Environment.CurrentDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Duck.sln")) || File.Exists(Path.Combine(directory.FullName, "Duck.slnx")))
                return directory.FullName;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Duck.sln")) || File.Exists(Path.Combine(directory.FullName, "Duck.slnx")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Duck repository root from the test output directory.");
    }

    private static string FindDotnetExecutable()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(host) && File.Exists(host)) return host;
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return processPath;
        return "dotnet";
    }

    private static string FileBasedOutput(DirectoryInfo sandbox) => Path.Combine(
        FindRepositoryRoot(), "Tracker", "Tracker.Tests", "obj", "duck-file-based", sandbox.Name, "apphost-output");

    private static void DeleteFileBasedOutput(DirectoryInfo sandbox)
    {
        var testRoot = Path.Combine(FindRepositoryRoot(), "Tracker", "Tracker.Tests", "obj", "duck-file-based");
        var scenario = Path.GetFullPath(Path.Combine(testRoot, sandbox.Name));
        if (scenario.StartsWith(Path.GetFullPath(testRoot) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && Directory.Exists(scenario))
            Directory.Delete(scenario, recursive: true);
    }

    [Fact]
    public void HalfSecondsRequiresMatch() =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--half-seconds", "60"]));

    /// <summary>引数なしでは Windows native session が選ばれ、明示指定と同じ設定になることを確認します。</summary>
    [Fact]
    public void NoArgumentsSelectTheWindowsNativeSession()
    {
        var options = Launcher.Options.Parse([]);

        Assert.True(options.HostRuntime);
        Assert.False(options.Persistent);
        Assert.False(options.StopPersistent);
        Assert.Equal(options, Launcher.Options.Parse(["--host-runtime"]));
    }

    /// <summary>helper-free Compose 指定が Docker session を選び、native／persistent mode を有効にしないことを確認します。</summary>
    [Fact]
    public void HelperFreeComposeSelectsTheDockerSession()
    {
        var options = Launcher.Options.Parse(["--helper-free-compose"]);

        Assert.False(options.HostRuntime);
        Assert.False(options.Persistent);
        Assert.False(options.StopPersistent);
    }

    /// <summary>persistent stack が Docker mode を選び、生成時の既定 ID で停止できることを確認します。</summary>
    [Fact]
    public void PersistentStackUsesDockerAndCanBeStoppedUsingItsDefaultId()
    {
        var setup = Launcher.Options.Parse(["--persistent"]);
        var teardown = Launcher.Options.Parse(["--stop-persistent", "--stack-id", setup.StackId]);

        Assert.True(setup.Persistent);
        Assert.False(setup.HostRuntime);
        Assert.True(teardown.StopPersistent);
        Assert.False(teardown.HostRuntime);
        Assert.Equal(setup.StackId, teardown.StackId);
    }

    /// <summary>Windows native mode と両立しない Compose／persistent／stop 指定を拒否することを確認します。</summary>
    /// <param name="option">Windows の RuntimeHost と組み合わせられない起動オプションです。</param>
    [Theory]
    [InlineData("--persistent")]
    [InlineData("--helper-free-compose")]
    [InlineData("--stop-persistent")]
    public void ExplicitWindowsNativeModeRejectsConflictingOptions(string option)
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--host-runtime", option]));
    }

    /// <summary>persistent stack の停止には stack ID が必須であることを確認します。</summary>
    [Fact]
    public void StoppingAPersistentStackRequiresAnExplicitId()
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--stop-persistent"]));
    }

    private sealed class TemporaryDirectory(string prefix) : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory(prefix).FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
