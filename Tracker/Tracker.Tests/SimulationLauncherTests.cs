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
            var output = Path.Combine(sandbox.FullName, "apphost-output");
            var changedImage = MatchInputPreparation.WindowsFixedImagePins[^1];
            await File.WriteAllTextAsync(docker, $$"""
                #!/bin/sh
                printf '%s\n' "$*" >> "$DUCK_TEST_DOCKER_LOG"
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
                echo 'Error response from daemon: No such image' >&2
                exit 1
                """);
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
            Assert.All(planCommands, command => Assert.Contains("image inspect", command, StringComparison.Ordinal));

            File.Delete(dockerLog);
            var prepare = await RunFileBasedAsync(root, "scripts/prepare-match-inputs.cs",
                ["--windows-match", "--output", output, "--allow-fetch", "--approved-plan-sha256", plan.PlanFingerprint], processEnvironment);
            Assert.NotEqual(0, prepare.ExitCode);
            Assert.Contains("changed after the displayed approval plan", prepare.Stderr, StringComparison.OrdinalIgnoreCase);
            var refusedCommands = await File.ReadAllLinesAsync(dockerLog);
            Assert.NotEmpty(refusedCommands);
            Assert.All(refusedCommands, command => Assert.Contains("image inspect", command, StringComparison.Ordinal));
            Assert.DoesNotContain(refusedCommands, command => command.Contains(" pull ", StringComparison.Ordinal) ||
                command.Contains(" run ", StringComparison.Ordinal));
            Assert.False(Directory.Exists(output));

        }
        finally { sandbox.Delete(recursive: true); }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunFileBasedAsync(string root, string script,
        string[] arguments, IReadOnlyDictionary<string, string?> environment)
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
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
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
}
