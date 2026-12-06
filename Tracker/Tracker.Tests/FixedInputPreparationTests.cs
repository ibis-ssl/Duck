using System.Security.Cryptography;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

public sealed class FixedInputPreparationTests
{
    private const string FixedTransferDockerfile =
        "FROM mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3\n" +
        "WORKDIR /app\n" +
        "COPY Duck.Testing.DevelopmentUdpTransfer.dll Duck.Testing.DevelopmentUdpTransfer.deps.json Duck.Testing.DevelopmentUdpTransfer.runtimeconfig.json ./\n" +
        "ENTRYPOINT [\"dotnet\", \"Duck.Testing.DevelopmentUdpTransfer.dll\"]\n";

    [Fact]
    public void DockerStandardMatchUsesDedicatedAliasAndDiagnosticsStaySeparate()
    {
        var defaults = Launcher.Options.Parse([]);
        Assert.False(defaults.WindowsMatchDiagnostic);
        Assert.False(defaults.FreshCacheVerification);
        Assert.False(defaults.ClearDockerCache);
        var standardMatch = Launcher.Options.Parse(["--play-docker-match"]);
        Assert.True(standardMatch.DockerMatch);
        Assert.False(standardMatch.PlayMatch);
        Assert.False(standardMatch.HostRuntime);
        Assert.False(standardMatch.PrepareMissing);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--prepare-missing"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--half-seconds", "60"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--windows-match-diagnostic"]));
        Assert.True(Launcher.Options.Parse(["--play-match", "--half-seconds", "60"]).PlayMatch);
        Assert.True(Launcher.Options.Parse(["--windows-match-diagnostic", "--prepare-missing"]).PrepareMissing);
        Assert.Equal(45, Launcher.Options.Parse(["--windows-match-diagnostic", "--prepare-missing"]).HalfSeconds);
        var automaticPreparation = Launcher.Options.Parse(["--windows-match-diagnostic", "--auto-prepare-missing"]);
        Assert.True(automaticPreparation.PrepareMissing);
        Assert.True(automaticPreparation.AutoPrepareMissing);
        Assert.False(automaticPreparation.FreshCacheVerification);
        Assert.True(Launcher.Options.Parse(["--windows-match-diagnostic", "--auto-prepare-missing", "--fresh-cache-verification"]).FreshCacheVerification);
        var cacheClear = Launcher.Options.Parse(["--windows-match-diagnostic", "--auto-prepare-missing", "--fresh-cache-verification", "--clear-docker-cache"]);
        Assert.True(cacheClear.ClearDockerCache);
        var cleanAcquisition = Launcher.Options.Parse(["--windows-match-diagnostic", "--auto-prepare-missing", "--fresh-cache-verification",
            "--acquire-from-clean-cache", "--verified-engine-id", "engine-approved", "--verified-docker-endpoint", "npipe:////./pipe/dockerDesktopLinuxEngine"]);
        Assert.True(cleanAcquisition.AcquireFromCleanCache);
        Assert.Equal("engine-approved", cleanAcquisition.VerifiedEngineId);
        Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", cleanAcquisition.VerifiedDockerEndpoint);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--auto-prepare-missing", "--fresh-cache-verification",
            "--acquire-from-clean-cache", "--verified-engine-id", "engine-approved", "--verified-docker-endpoint", "tcp://remote.example:2376"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--auto-prepare-missing", "--clear-docker-cache"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--fresh-cache-verification"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--auto-prepare-missing", "--fresh-cache-verification"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--auto-prepare-missing"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--auto-prepare-missing"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--prepare-missing"]));
    }

    [Fact]
    public async Task FreshCacheVerificationBuildsInOwnedDotnetAreaThenStopsBeforeDocker()
    {
        var root = Directory.CreateTempSubdirectory("duck-fresh-cache-build-root-");
        var outside = Directory.CreateTempSubdirectory("duck-fresh-cache-outside-");
        var outsideSentinel = Path.Combine(outside.FullName, "keep.txt");
        await File.WriteAllTextAsync(outsideSentinel, "shared cache must remain untouched");
        string? ownedRoot = null;
        var calls = 0;

        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.RunFreshCacheVerificationAsync(
                root.FullName,
                "dotnet",
                async (executable, arguments, workingDirectory, environment, step) =>
                {
                    calls++;
                    Assert.Equal("dotnet", executable);
                    Assert.Equal(root.FullName, workingDirectory);
                    Assert.Contains("Restore and build", step);
                    Assert.Equal("build", arguments[0]);
                    Assert.Contains("--disable-build-servers", arguments);
                    Assert.DoesNotContain("/nr:false", arguments);
                    Assert.Contains("--artifacts-path", arguments);
                    Assert.Contains("-p:DuckHostRuntimeProfile=true", arguments);
                    Assert.Contains(Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "Duck.Testing.AppHost.csproj"), arguments);
                    Assert.NotNull(environment);
                    var cliHome = environment["DOTNET_CLI_HOME"]!;
                    ownedRoot = Path.GetDirectoryName(cliHome);
                    Assert.Equal("0", environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"]);
                    foreach (var name in new[] { "DOTNET_CLI_HOME", "NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH", "NUGET_PLUGINS_CACHE_PATH", "NUGET_SCRATCH", "TMP", "TEMP", "TMPDIR" })
                        Assert.StartsWith(ownedRoot!, environment[name]!, StringComparison.Ordinal);
                    Assert.Empty(Directory.EnumerateFileSystemEntries(environment["NUGET_PACKAGES"]!));
                    Assert.Empty(Directory.EnumerateFileSystemEntries(environment["NUGET_HTTP_CACHE_PATH"]!));
                    Assert.Empty(Directory.EnumerateFileSystemEntries(environment["NUGET_PLUGINS_CACHE_PATH"]!));
                    Assert.Empty(Directory.EnumerateFileSystemEntries(environment["NUGET_SCRATCH"]!));
                    await File.WriteAllTextAsync(Path.Combine(environment["NUGET_PACKAGES"]!, "synthetic-restore.marker"), "owned");
                }));

            Assert.Contains("Docker Engine and builder isolation is unverified", error.Message);
            Assert.Contains("stopped before Docker inspection", error.Message);
            Assert.Equal(1, calls);
            Assert.NotNull(ownedRoot);
            Assert.False(Directory.Exists(ownedRoot));
            Assert.Equal("shared cache must remain untouched", await File.ReadAllTextAsync(outsideSentinel));
        }
        finally
        {
            root.Delete(recursive: true);
            outside.Delete(recursive: true);
            if (ownedRoot is not null && Directory.Exists(ownedRoot)) Directory.Delete(ownedRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CleanCacheAcquisitionPreparesProtoBeforeBuildAndRequiresEmptyPinnedEngine()
    {
        var root = Directory.CreateTempSubdirectory("duck-clean-cache-acquire-");
        var images = ConfiguredFreshCacheImages();
        var events = new List<string>();
        var snapshots = new Queue<Launcher.FreshCacheDockerCleanup.Snapshot>([
            EmptyFreshCacheSnapshot(images), EmptyFreshCacheSnapshot(images)]);
        string? ownedRoot = null;
        try
        {
            var session = await Launcher.PrepareFreshCacheAcquisitionAsync(root.FullName, "dotnet",
                "engine-approved", "npipe:////./pipe/dockerDesktopLinuxEngine", images,
                async (executable, arguments, workingDirectory, environment, step) =>
                {
                    events.Add("build");
                    Assert.Equal("dotnet", executable);
                    Assert.Contains("--disable-build-servers", arguments);
                    Assert.Contains("--artifacts-path", arguments);
                    Assert.Contains("Restore and build", step);
                    Assert.Equal(root.FullName, workingDirectory);
                    Assert.NotNull(environment);
                    ownedRoot = Path.GetDirectoryName(environment["DOTNET_CLI_HOME"]!);
                    Assert.StartsWith(ownedRoot!, environment["DOCKER_CONFIG"]!, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal("0", environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"]);
                },
                () => Task.FromResult(("source-head", true)),
                () => { events.Add("proto"); return Task.CompletedTask; },
                (workspace, endpoint) =>
                {
                    events.Add("pin-engine");
                    Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", endpoint);
                    var config = workspace.CreateSubdirectory("docker-config");
                    return Task.FromResult(new Launcher.FreshCacheDockerSetup(config, endpoint,
                        _ => Task.FromResult((0, string.Empty, string.Empty))));
                },
                _ => { events.Add("snapshot"); return Task.FromResult(snapshots.Dequeue()); });

            Assert.Equal("engine-approved", session.EngineId);
            Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", session.Endpoint);
            Assert.Equal(new[] { "pin-engine", "snapshot", "proto", "build", "snapshot" }, events);
            Assert.NotNull(ownedRoot);
            session.Workspace.Dispose();
            Assert.False(Directory.Exists(ownedRoot));
        }
        finally
        {
            root.Delete(recursive: true);
            if (ownedRoot is not null && Directory.Exists(ownedRoot)) Directory.Delete(ownedRoot, recursive: true);
        }
    }

    [Fact]
    public void CleanCacheLauncherUsesAutomaticProtoPreparationBeforeItsAppHostBuild()
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var source = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "start-duck-simulation.cs"));
        Assert.Contains("InspectProtoPreparationReadOnlyPlanAsync(root, gitEnvironmentForFreshCache)", source, StringComparison.Ordinal);
        Assert.Contains("PrepareAndValidateProtoSubmodulesAsync(root, gitEnvironmentForFreshCache", source, StringComparison.Ordinal);
        var protoDelegate = source.IndexOf("PrepareAndValidateProtoSubmodulesAsync(root, gitEnvironmentForFreshCache", StringComparison.Ordinal);
        var preparationCall = source.IndexOf("await prepareProto();", StringComparison.Ordinal);
        var freshBuild = source.IndexOf("await runChecked(dotnet, buildArguments", StringComparison.Ordinal);
        Assert.True(protoDelegate >= 0 && preparationCall > protoDelegate && freshBuild > preparationCall,
            "A new clone must use the existing automatic fixed-Proto preparation before the fresh AppHost build.");
        Assert.Contains("var appHostExe = Path.Combine(root, \"Testing\", \"Duck.Testing.AppHost\", \"bin\", \"Debug\", \"net10.0\", \"Duck.Testing.AppHost.exe\")", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("engine")]
    [InlineData("image")]
    [InlineData("builder-cache")]
    public void CleanCacheAcquisitionRejectsUnprovenPreconditions(string failure)
    {
        var images = ConfiguredFreshCacheImages();
        var snapshot = EmptyFreshCacheSnapshot(images);
        snapshot = failure switch
        {
            "engine" => snapshot with { EngineId = "other-engine" },
            "image" => snapshot with { Images = [snapshot.Images[0] with { ImageId = "sha256:present" }, .. snapshot.Images.Skip(1)] },
            "builder-cache" => snapshot with { CacheRecords = [new("cache-leftover", true, 1)] },
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };

        var error = Assert.Throws<InvalidOperationException>(() => Launcher.FreshCacheDockerCleanup.ValidateCleanCacheSnapshot(
            snapshot, "engine-approved", "npipe:////./pipe/dockerDesktopLinuxEngine", images));
        Assert.Contains("precondition was not proven", error.Message);
    }

    [Fact]
    public async Task FreshCacheCmdSetsPerRunEnvironmentBeforeDotnetAndDeletesOnlyOwnedTempRoot()
    {
        var entrypointPath = Path.Combine(AppContext.BaseDirectory, "verify-fresh-dotnet-cache.cmd");
        var entrypointBytes = await File.ReadAllBytesAsync(entrypointPath);
        Assert.True(Enumerable.Range(0, entrypointBytes.Length - 1).Any(i => entrypointBytes[i] == (byte)'\r' && entrypointBytes[i + 1] == (byte)'\n'));
        for (var i = 0; i < entrypointBytes.Length; i++)
            if (entrypointBytes[i] == (byte)'\n') Assert.True(i > 0 && entrypointBytes[i - 1] == (byte)'\r', "The batch entrypoint must use CRLF so cmd.exe resolves its labels consistently.");
        var entrypoint = await File.ReadAllTextAsync(entrypointPath);
        var launch = entrypoint.IndexOf("dotnet run --file scripts/start-duck-simulation.cs", StringComparison.OrdinalIgnoreCase);
        Assert.True(launch >= 0);
        var runCommand = entrypoint[launch..].Split(["\r\n", "\n"], StringSplitOptions.None)[0];
        var noCache = runCommand.IndexOf("--no-cache", StringComparison.Ordinal);
        var disableBuildServers = runCommand.IndexOf("--disable-build-servers", StringComparison.Ordinal);
        var appArguments = runCommand.IndexOf(" -- --windows-match-diagnostic", StringComparison.Ordinal);
        Assert.True(noCache >= 0 && disableBuildServers > noCache && appArguments > disableBuildServers,
            "File-based dotnet run options must come before the application argument separator.");
        foreach (var variable in new[] { "DOTNET_CLI_HOME", "NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH", "NUGET_PLUGINS_CACHE_PATH", "NUGET_SCRATCH", "TEMP", "TMP", "TMPDIR", "DOTNET_GENERATE_ASPNET_CERTIFICATE" })
        {
            var assignment = entrypoint.IndexOf($"set \"{variable}=", StringComparison.OrdinalIgnoreCase);
            Assert.True(assignment >= 0 && assignment < launch, $"{variable} must be set before the first dotnet process.");
            if (variable == "DOTNET_GENERATE_ASPNET_CERTIFICATE")
                Assert.Contains("=0\"", entrypoint[assignment..launch], StringComparison.OrdinalIgnoreCase);
            else
                Assert.Contains("%cacheRoot%", entrypoint[assignment..launch], StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("--fresh-cache-verification", entrypoint, StringComparison.Ordinal);
        Assert.Contains("--clear-docker-cache", entrypoint, StringComparison.Ordinal);
        Assert.Contains("if defined DUCK_ACQUIRE_FROM_CLEAN_CACHE", entrypoint, StringComparison.OrdinalIgnoreCase);
        var cleanAcquireBranch = entrypoint.IndexOf("if defined DUCK_ACQUIRE_FROM_CLEAN_CACHE", StringComparison.OrdinalIgnoreCase);
        var acquisitionLaunch = entrypoint.IndexOf("--acquire-from-clean-cache", cleanAcquireBranch, StringComparison.OrdinalIgnoreCase);
        var defaultPlanLaunch = entrypoint.IndexOf("--clear-docker-cache", acquisitionLaunch, StringComparison.OrdinalIgnoreCase);
        Assert.True(acquisitionLaunch > cleanAcquireBranch && defaultPlanLaunch > acquisitionLaunch,
            "The explicit acquisition opt-in must use the isolated launcher while the default invocation remains plan-only.");
        Assert.Contains("set \"DUCK_FRESH_CACHE_WRAPPER_ROOT=%cacheRoot%\"", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("set \"DUCK_FRESH_CACHE_WRAPPER_OWNER=%ownerToken%\"", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("set \"DOTNET_GENERATE_ASPNET_CERTIFICATE=0\"", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NUGET_PLUGINS_CACHE_PATH", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NUGET_SCRATCH", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rmdir", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dir /a:l", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fc /b", entrypoint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FreshCacheCmdDelegatesOwnedRootCleanupToTheLauncher()
    {
        var entrypoint = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "verify-fresh-dotnet-cache.cmd"));
        Assert.Contains("DUCK_FRESH_CACHE_WRAPPER_ROOT", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DUCK_FRESH_CACHE_WRAPPER_OWNER", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".NET did not confirm cleanup", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rmdir", entrypoint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FreshCacheDockerCleanupDisplaysPlanAndNeverMutatesSharedEngineOrBuilder()
    {
        var images = ConfiguredFreshCacheImages();
        var initial = SafeFreshCacheSnapshot(images);
        var commands = new List<string[]>();
        var prompts = new List<string>();
        var report = new List<string>();

        Task<string?> Confirm(string prompt, string expected) { prompts.Add(prompt + " :: " + expected); return Task.FromResult<string?>(expected); }

        var plan = await Launcher.FreshCacheDockerCleanup.ShowPlanAsync(images, () => Task.FromResult(initial),
            args => { commands.Add(args); return Task.FromResult((0, string.Empty, string.Empty)); }, Confirm, report.Add);

        Assert.Equal("engine-1234", plan.EngineId);
        Assert.Equal("default", plan.BuilderName);
        Assert.Equal(11, plan.CacheRecordCount);
        Assert.Equal(11, plan.CacheBytes);
        Assert.Empty(prompts);
        Assert.Empty(commands);
        Assert.Contains(report, line => line.Contains("shared-builder prune are disabled", StringComparison.Ordinal));
        foreach (var target in plan.Images.Where(image => image.ImageId is not null))
            Assert.Equal(["image", "rm", "--no-prune", target.Reference],
                Launcher.FreshCacheDockerCleanup.CreateNoPruneRemovalArguments(target.Reference));
        Assert.DoesNotContain(report, line => line.Contains("--force", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FreshCachePlanAcceptsBuildxDuHumanSizesAndCountsValidJsonLines()
    {
        var images = ConfiguredFreshCacheImages();
        var duOutput = ""
            + "{\"ID\":\"cache-one\",\"Reclaimable\":true,\"Size\":\"4.096kB\"}\n"
            + "{\"ID\":\"cache-two\",\"Reclaimable\":false,\"Size\":\"8.285kB\"}\n";
        var runner = new FixedMatchDocker.RunCommand(args =>
        {
            if (args.SequenceEqual(["context", "show"]))
                return Task.FromResult((0, FixedMatchDocker.DockerContext, string.Empty));
            if (args[0] == "info")
                return Task.FromResult((0, args[2] == "{{.ID}}|{{.OperatingSystem}}|{{.OSType}}|{{.Architecture}}"
                    ? "engine-1234|Docker Desktop|linux|amd64"
                    : "engine-1234|linux|amd64|27.0|Docker Desktop", string.Empty));
            if (args.SequenceEqual(["buildx", "inspect"]))
                return Task.FromResult((0, "Name: default\nDriver: docker\nEndpoint: desktop-linux\n", string.Empty));
            if (args[0] == "ps") return Task.FromResult((0, string.Empty, string.Empty));
            if (args.SequenceEqual(["buildx", "du", "--builder", "default", "--format=json"]))
                return Task.FromResult((0, duOutput, string.Empty));
            if (args[0] == "image" && args[1] == "inspect")
                return Task.FromResult((1, string.Empty, $"Error response from daemon: No such image: {args[^1]}"));
            throw new Xunit.Sdk.XunitException($"Unexpected fake Docker command: {string.Join(' ', args)}");
        });

        var snapshot = await Launcher.FreshCacheDockerCleanup.ReadSnapshotAsync(images, runner);
        Assert.Equal(2, snapshot.CacheRecords.Length);
        Assert.Equal(new long[] { 4096, 8285 }, snapshot.CacheRecords.Select(record => record.Bytes));

        var report = new List<string>();
        var plan = await Launcher.FreshCacheDockerCleanup.ShowPlanAsync(images, () => Task.FromResult(snapshot),
            _ => throw new Xunit.Sdk.XunitException("Plan display must not run Docker mutations."), null, report.Add);
        Assert.Equal(2, plan.CacheRecordCount);
        Assert.Equal(12_381, plan.CacheBytes);
        Assert.Contains(report, line => line.Contains("build-cache-records=2; build-cache-bytes=12381", StringComparison.Ordinal));

        Assert.Empty(Launcher.FreshCacheDockerCleanup.ParseBuildCacheJsonLines(string.Empty));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("-1kB")]
    [InlineData("4.1XB")]
    [InlineData("4.0001kB")]
    public void FreshCacheParserRejectsMalformedBuildxDuSizes(string size)
    {
        var output = $$"""{"ID":"cache-invalid","Reclaimable":true,"Size":"{{size}}"}""";
        Assert.Throws<InvalidDataException>(() => Launcher.FreshCacheDockerCleanup.ParseBuildCacheJsonLines(output));
    }

    [Fact]
    public void DockerContextEndpointInspectUsesSingleNamedContextObjectFormat()
    {
        Assert.Equal("{{.Endpoints.docker.Host}}", Launcher.DockerContextEndpointFormat);
        Assert.Equal(["context", "inspect", "--format", "{{.Endpoints.docker.Host}}", "desktop-linux"],
            Launcher.DockerContextEndpointInspectArguments("desktop-linux"));
        Assert.Equal(["--config", "trial-config", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}", "desktop-linux"],
            Launcher.DockerContextEndpointInspectArguments("desktop-linux", "trial-config"));
    }

    [Theory]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine", "npipe:////./pipe/dockerDesktopLinuxEngine")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\n", "npipe:////./pipe/dockerDesktopLinuxEngine")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\r\n", "npipe:////./pipe/dockerDesktopLinuxEngine")]
    public void DockerContextEndpointOutputAllowsOnlyOneTerminalLineEnding(string output, string expected)
    {
        Assert.Equal(expected, Launcher.NormalizeDockerEndpointOutput(output));
    }

    [Theory]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\n\n")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\r")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine\nother-context")]
    [InlineData(" npipe:////./pipe/dockerDesktopLinuxEngine")]
    public void DockerContextEndpointOutputRejectsMultipleLinesAndMalformedValues(string output)
    {
        Assert.Throws<InvalidOperationException>(() => Launcher.NormalizeDockerEndpointOutput(output));
    }

    [Fact]
    public void CleanCacheRechecksTheOriginalHeadAndCleanStateBeforeAcquisitionAndStartup()
    {
        Launcher.FreshCacheDockerCleanup.EnsureApprovedCleanHead("source-head", ("source-head", true), "test");
        Assert.Throws<InvalidOperationException>(() => Launcher.FreshCacheDockerCleanup.EnsureApprovedCleanHead(
            "source-head", ("changed-head", true), "test"));
        Assert.Throws<InvalidOperationException>(() => Launcher.FreshCacheDockerCleanup.EnsureApprovedCleanHead(
            "source-head", ("source-head", false), "test"));

        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var source = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "start-duck-simulation.cs"));
        Assert.Contains("EnsureApprovedCleanHead(cleanCacheApprovedSourceCommit!, cloneState,\n                                \"before image acquisition\")", source, StringComparison.Ordinal);
        Assert.Contains("EnsureApprovedCleanHead(cleanCacheApprovedSourceCommit, cloneState,\n                    \"immediately before AppHost startup\")", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("wrong-engine")]
    [InlineData("wrong-builder")]
    public async Task FreshCacheDockerCleanupStillRejectsUnverifiedEngineOrBuilder(string failure)
    {
        var images = ConfiguredFreshCacheImages();
        var snapshot = failure switch
        {
            "wrong-engine" => SafeFreshCacheSnapshot(images) with { Context = "default" },
            "wrong-builder" => SafeFreshCacheSnapshot(images) with { BuilderEndpoint = "other-engine" },
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        var mutations = new List<string[]>();
        var confirmations = 0;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.FreshCacheDockerCleanup.ShowPlanAsync(
            images, () => Task.FromResult(snapshot), args =>
            {
                mutations.Add(args);
                return Task.FromResult((0, string.Empty, string.Empty));
            },
            (_, _) => { confirmations++; return Task.FromResult<string?>("CLEAR"); }, _ => { }));

        Assert.Contains("Cache cleanup refused", error.Message);
        Assert.Empty(mutations);
        Assert.Equal(0, confirmations);
    }

    [Fact]
    public async Task FreshCacheDockerCleanupDoesNotTreatProcessOrCacheSnapshotsAsExclusiveLease()
    {
        var images = ConfiguredFreshCacheImages();
        var initial = SafeFreshCacheSnapshot(images);
        var mutations = new List<string[]>();
        var report = new List<string>();
        var snapshot = initial with { LocalDockerProcesses = 0, Containers = [], CacheRecords = initial.CacheRecords.Select(record => record with { Reclaimable = true }).ToArray() };
        await Launcher.FreshCacheDockerCleanup.ShowPlanAsync(images, () => Task.FromResult(snapshot), args =>
        {
            mutations.Add(args);
            return Task.FromResult((0, string.Empty, string.Empty));
        }, (_, _) => Task.FromResult<string?>("confirm"), report.Add);
        Assert.Contains(report, line => line.Contains("exclusive ownership cannot be verified safely", StringComparison.Ordinal));
        Assert.Empty(mutations);
    }

    [Fact]
    public async Task CacheVerificationPinsInspectionToApprovedEngineAndRejectsSwitchBeforeImageInspectOrPull()
    {
        var images = ConfiguredFreshCacheImages();
        var approvedPlan = Launcher.FreshCacheDockerCleanup.CreatePlan(SafeFreshCacheSnapshot(images), images);
        // Model Engine A cleanup completing, then Docker context switching to B before reinspection.
        var calls = new List<string[]>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.FreshCacheDockerCleanup.InspectOnApprovedEngineAsync(args =>
            {
                calls.Add(args);
                return Task.FromResult((0, "engine-B|linux|amd64|27.0|Docker Desktop", string.Empty));
            }, approvedPlan.EngineId, images));
        Assert.Contains("original Docker Desktop", error.Message);
        Assert.Single(calls);
        Assert.Equal(["info", "--format", "{{.ID}}|{{.OSType}}|{{.Architecture}}|{{.ServerVersion}}|{{.OperatingSystem}}"], calls[0]);
        Assert.DoesNotContain(calls, command => command.Contains("pull", StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void FreshDotnetCacheDeletionRequiresBoundaryAndMatchingOwnerMarker()
    {
        var reports = new List<string>();
        var outside = Directory.CreateTempSubdirectory("duck-cache-owner-check-");
        var marker = Path.Combine(outside.FullName, ".duck-cache-owner");
        File.WriteAllText(marker, "owner-a");
        var unmarked = Directory.CreateTempSubdirectory("duck-cache-unmarked-check-");
        var parent = Directory.CreateTempSubdirectory("duck-cache-boundary-check-");
        var nestedPath = Path.Combine(parent.FullName, "nested");
        Directory.CreateDirectory(nestedPath);
        File.WriteAllText(Path.Combine(nestedPath, ".duck-cache-owner"), "owner-d");
        try
        {
            Assert.False(Launcher.FreshDotnetCacheWorkspace.TryDeleteOwnedRoot(outside.FullName, "owner-b", reports.Add));
            Assert.False(Launcher.FreshDotnetCacheWorkspace.TryDeleteOwnedRoot(unmarked.FullName, "owner-c", reports.Add));
            Assert.False(Launcher.FreshDotnetCacheWorkspace.TryDeleteOwnedRoot(nestedPath, "owner-d", reports.Add));
            Assert.True(Directory.Exists(outside.FullName));
            Assert.True(Directory.Exists(unmarked.FullName));
            Assert.True(Directory.Exists(nestedPath));
            Assert.Contains(reports, report => report.Contains(".duck-cache-owner", StringComparison.Ordinal));
            Assert.Contains(reports, report => report.Contains("not a direct child", StringComparison.Ordinal));
        }
        finally
        {
            outside.Delete(recursive: true);
            unmarked.Delete(recursive: true);
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public void FreshDotnetCacheDeletionHandlesEmptyAndOrdinaryTrees()
    {
        var empty = CreateMarkedFreshCacheRoot("duck-cache-empty-cleanup-");
        var populated = CreateMarkedFreshCacheRoot("duck-cache-populated-cleanup-");
        try
        {
            Assert.True(Launcher.FreshDotnetCacheWorkspace.TryDeleteOwnedRoot(empty.Directory.FullName, empty.Owner, _ => { }));
            Assert.False(Directory.Exists(empty.Directory.FullName));

            var nested = Directory.CreateDirectory(Path.Combine(populated.Directory.FullName, "nested", "deeper"));
            File.WriteAllText(Path.Combine(nested.FullName, "ordinary.txt"), "owned child");
            var reports = new List<string>();
            Assert.True(Launcher.FreshDotnetCacheWorkspace.TryDeleteOwnedRoot(populated.Directory.FullName, populated.Owner, reports.Add));
            Assert.False(Directory.Exists(populated.Directory.FullName));
            Assert.Empty(reports);
        }
        finally
        {
            if (Directory.Exists(empty.Directory.FullName)) empty.Directory.Delete(recursive: true);
            if (Directory.Exists(populated.Directory.FullName)) populated.Directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FreshDotnetCacheCleanupUsesTheOwnerPassedByTheCmdEntrypoint()
    {
        var owned = CreateMarkedFreshCacheRoot("duck-cache-wrapper-cleanup-");
        var previousRoot = Environment.GetEnvironmentVariable("DUCK_FRESH_CACHE_WRAPPER_ROOT");
        var previousOwner = Environment.GetEnvironmentVariable("DUCK_FRESH_CACHE_WRAPPER_OWNER");
        var reports = new List<string>();
        try
        {
            File.WriteAllText(Path.Combine(owned.Directory.FullName, ".duck-cache-owner"), owned.Owner + "\r\n");
            Environment.SetEnvironmentVariable("DUCK_FRESH_CACHE_WRAPPER_ROOT", owned.Directory.FullName);
            Environment.SetEnvironmentVariable("DUCK_FRESH_CACHE_WRAPPER_OWNER", owned.Owner);
            Launcher.FreshDotnetCacheWorkspace.CleanupWrapperOwnedRootFromEnvironment(reports.Add);
            Assert.False(Directory.Exists(owned.Directory.FullName));
            Assert.Empty(reports);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DUCK_FRESH_CACHE_WRAPPER_ROOT", previousRoot);
            Environment.SetEnvironmentVariable("DUCK_FRESH_CACHE_WRAPPER_OWNER", previousOwner);
            if (Directory.Exists(owned.Directory.FullName)) owned.Directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FreshDotnetCacheDeletionRetainsTreeWhenAReparsePointIsFound()
    {
        var owned = CreateMarkedFreshCacheRoot("duck-cache-reparse-cleanup-");
        var child = Path.Combine(owned.Directory.FullName, "simulated-link");
        File.WriteAllText(child, "do not follow");
        var reports = new List<string>();
        try
        {
            FileAttributes Inspect(string path)
            {
                var attributes = File.GetAttributes(path);
                return string.Equals(Path.GetFullPath(path), Path.GetFullPath(child), StringComparison.Ordinal)
                    ? attributes | FileAttributes.ReparsePoint
                    : attributes;
            }

            Assert.False(Launcher.FreshDotnetCacheWorkspace.TryDeleteOwnedRoot(owned.Directory.FullName, owned.Owner,
                reports.Add, Directory.EnumerateFileSystemEntries, Inspect));
            Assert.True(Directory.Exists(owned.Directory.FullName));
            Assert.Equal("do not follow", File.ReadAllText(child));
            Assert.Contains(reports, line => line.Contains(Path.GetFullPath(child), StringComparison.Ordinal) &&
                line.Contains("reparse point", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(owned.Directory.FullName)) owned.Directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FreshDotnetCacheDeletionRetainsWholeTreeWhenChildEnumerationFails()
    {
        var owned = CreateMarkedFreshCacheRoot("duck-cache-enumeration-cleanup-");
        var nested = Directory.CreateDirectory(Path.Combine(owned.Directory.FullName, "nested"));
        var sentinel = Path.Combine(nested.FullName, "keep.txt");
        File.WriteAllText(sentinel, "keep until the full scan succeeds");
        var reports = new List<string>();
        try
        {
            IEnumerable<string> Enumerate(string directory)
            {
                if (string.Equals(Path.GetFullPath(directory), Path.GetFullPath(nested.FullName),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new IOException("simulated enumeration failure");
                return Directory.EnumerateFileSystemEntries(directory);
            }

            Assert.False(Launcher.FreshDotnetCacheWorkspace.TryDeleteOwnedRoot(owned.Directory.FullName, owned.Owner,
                reports.Add, Enumerate, File.GetAttributes));
            Assert.True(Directory.Exists(owned.Directory.FullName));
            Assert.Equal("keep until the full scan succeeds", File.ReadAllText(sentinel));
            Assert.Contains(reports, line => line.Contains(Path.GetFullPath(nested.FullName), StringComparison.Ordinal) &&
                line.Contains("could not completely enumerate", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(owned.Directory.FullName)) owned.Directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FreshDotnetCacheDeletionRetainsWholeTreeWhenChildAttributesCannotBeRead()
    {
        var owned = CreateMarkedFreshCacheRoot("duck-cache-attributes-cleanup-");
        var nested = Directory.CreateDirectory(Path.Combine(owned.Directory.FullName, "nested"));
        var sentinel = Path.Combine(nested.FullName, "keep.txt");
        File.WriteAllText(sentinel, "keep when metadata is unavailable");
        var reports = new List<string>();
        try
        {
            FileAttributes Inspect(string path)
            {
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(sentinel),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("simulated metadata denial");
                return File.GetAttributes(path);
            }

            Assert.False(Launcher.FreshDotnetCacheWorkspace.TryDeleteOwnedRoot(owned.Directory.FullName, owned.Owner,
                reports.Add, Directory.EnumerateFileSystemEntries, Inspect));
            Assert.True(Directory.Exists(owned.Directory.FullName));
            Assert.Equal("keep when metadata is unavailable", File.ReadAllText(sentinel));
            Assert.Contains(reports, line => line.Contains(Path.GetFullPath(sentinel), StringComparison.Ordinal) &&
                line.Contains("could not inspect attributes", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(owned.Directory.FullName)) owned.Directory.Delete(recursive: true);
        }
    }

    private static (DirectoryInfo Directory, string Owner) CreateMarkedFreshCacheRoot(string prefix)
    {
        var directory = Directory.CreateTempSubdirectory(prefix);
        var owner = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(directory.FullName, ".duck-cache-owner"), owner);
        return (directory, owner);
    }

    private static IReadOnlyList<FixedMatchDocker.FixedImage> ConfiguredFreshCacheImages() =>
        FixedMatchDocker.CreateConfiguredTagImages(new FixedMatchDocker.ImageSettings("latest", "latest", "scenario-develop", "latest"));

    private static Launcher.FreshCacheDockerCleanup.Snapshot SafeFreshCacheSnapshot(IReadOnlyList<FixedMatchDocker.FixedImage> images) =>
        new(FixedMatchDocker.DockerContext, "engine-1234", "Docker Desktop", "linux", "amd64", "default", "docker",
            FixedMatchDocker.DockerContext, [], 0,
            Enumerable.Range(1, 11).Select(index => new Launcher.FreshCacheDockerCleanup.BuildCacheRecord($"cache-{index}", true, 1)).ToArray(),
            images.Select((image, index) => new Launcher.FreshCacheDockerCleanup.TargetImage(image.Reference, $"sha256:synthetic-{index + 1}")).ToArray());

    private static Launcher.FreshCacheDockerCleanup.Snapshot EmptyFreshCacheSnapshot(IReadOnlyList<FixedMatchDocker.FixedImage> images) =>
        new(FixedMatchDocker.DockerContext, "engine-approved", "Docker Desktop", "linux", "amd64", "default", "docker",
            FixedMatchDocker.DockerContext, [], 0, [], images.Select(image => new Launcher.FreshCacheDockerCleanup.TargetImage(image.Reference, null)).ToArray());

    [Fact]
    public void MatchCleanCheckoutAllowsOnlyVerifiedUninitializedFixedProtoGitlinks()
    {
        const string modulePath = "SslProto/src/external/ssl-game-controller";
        var root = Path.Combine(Path.GetTempPath(), "duck-uninitialized-proto-checkout");
        var missingCheckout = Path.GetFullPath(Path.Combine(root, modulePath.Replace('/', Path.DirectorySeparatorChar)));
        var uninitialized = $" D {modulePath}\0";

        Assert.True(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, uninitialized, [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, uninitialized, []));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, $" D README.md\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, $" M {modulePath}\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, $"D  {modulePath}\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, uninitialized + " M src/app.cs\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root,
            " M SslProto/src/external/other-submodule\0", [missingCheckout]));
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root,
            " m SslProto/src/external/ssl-game-controller\0", [missingCheckout]));
        Assert.Equal(["status", "--porcelain=v1", "--untracked-files=normal", "--ignore-submodules=none", "-z"],
            Launcher.MatchGitStatusArguments);
    }

    [Fact]
    public async Task DeclinedUninitializedProtoPlanLeavesTheMissingCheckoutUnprepared()
    {
        const string modulePath = "SslProto/src/external/ssl-game-controller";
        var root = Path.Combine(Path.GetTempPath(), "duck-uninitialized-proto-checkout");
        var missingCheckout = Path.GetFullPath(Path.Combine(root, modulePath.Replace('/', Path.DirectorySeparatorChar)));
        var status = $" D {modulePath}\0";
        Assert.True(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, status, [missingCheckout]));

        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "", [], []);
        var plan = new Launcher.MatchPreparationPlan([MissingProto with { WorkingCopyPath = missingCheckout }], engine)
        {
            LocalWorkingCopies = [missingCheckout],
        };
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();
        var protoPreparations = 0;
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            _ => Task.FromResult(plan),
            _ => { protoPreparations++; return Task.CompletedTask; },
            (_, _, _) => throw new Exception("Docker acquisition must not run"),
            () => false, () => "NO", _ => { }, diagnostics.Add));

        Assert.Contains("declined", error.Message);
        Assert.Equal(0, protoPreparations);
        Assert.Contains(diagnostics, item => item.Stage == FixedMatchDocker.AcquisitionStage.Approval &&
            item.Outcome == FixedMatchDocker.AcquisitionOutcome.Failed &&
            item.ReasonCode == FixedMatchDocker.AcquisitionReasonCode.ApprovalDeclined);
        Assert.False(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, status, []));
    }

    [Theory]
    [InlineData(false, "declined", "ApprovalDeclined")]
    [InlineData(false, "eof", "ApprovalUnavailable")]
    [InlineData(false, "io-failure", "ApprovalUnavailable")]
    [InlineData(false, "recheck-failure", "InspectionRecheckFailed")]
    [InlineData(true, "declined", "ApprovalDeclined")]
    [InlineData(true, "eof", "ApprovalUnavailable")]
    [InlineData(true, "io-failure", "ApprovalUnavailable")]
    [InlineData(true, "recheck-failure", "InspectionRecheckFailed")]
    public async Task ApprovalFailuresRecordConsistentAttemptAndPerImageOutcomes(
        bool imageMissing, string scenario, string expectedReason)
    {
        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "", [], []);
        var image = FixedMatchDocker.FixedImages[0] with { Service = "synthetic-image" };
        var initialPlan = new Launcher.MatchPreparationPlan(imageMissing ? [] : [MissingProto],
            engine with { Missing = imageMissing ? [image] : [] });
        var inspections = 0;
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            stage =>
            {
                if (stage == FixedMatchDocker.AcquisitionStage.InspectionRecheck && scenario == "recheck-failure" && inspections > 0)
                    throw new InvalidOperationException("synthetic inspection failure");
                inspections++;
                return Task.FromResult(initialPlan);
            },
            _ => throw new Exception("No Proto preparation is expected"),
            (_, _, _) => throw new Exception("No Docker acquisition is expected"),
            () => false,
            () => scenario switch
            {
                "declined" => "NO",
                "eof" => null,
                "io-failure" => throw new IOException("synthetic terminal read failure"),
                _ => "OK",
            },
            _ => { }, diagnostics.Add));

        Assert.DoesNotContain("synthetic terminal read failure", error.Message, StringComparison.Ordinal);
        Assert.Equal(imageMissing ? 0 : 1, initialPlan.Proto.Length);
        Assert.Equal(imageMissing ? 1 : 0, initialPlan.Docker.Missing.Length);
        Assert.Contains(diagnostics, item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.Failed &&
            item.ReasonCode == Enum.Parse<FixedMatchDocker.AcquisitionReasonCode>(expectedReason));
        var expectedStage = scenario == "recheck-failure"
            ? FixedMatchDocker.AcquisitionStage.InspectionRecheck
            : FixedMatchDocker.AcquisitionStage.Approval;
        if (imageMissing)
            Assert.Contains(diagnostics, item => item.Stage == expectedStage &&
                item.Service == "synthetic-image" &&
                item.Outcome == FixedMatchDocker.AcquisitionOutcome.RejectedBeforeAcquisition &&
                item.ReasonCode == Enum.Parse<FixedMatchDocker.AcquisitionReasonCode>(expectedReason));
        else
            Assert.DoesNotContain(diagnostics, item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.RejectedBeforeAcquisition);
        Assert.DoesNotContain(diagnostics, item => item.Outcome is FixedMatchDocker.AcquisitionOutcome.AcquisitionStarted or
            FixedMatchDocker.AcquisitionOutcome.NewlyAcquired);
    }

    [Fact]
    public async Task ApprovedUninitializedProtoPlanCanPrepareAndRestoreCleanCheckout()
    {
        const string modulePath = "SslProto/src/external/ssl-game-controller";
        var root = Path.Combine(Path.GetTempPath(), "duck-uninitialized-proto-checkout");
        var missingCheckout = Path.GetFullPath(Path.Combine(root, modulePath.Replace('/', Path.DirectorySeparatorChar)));
        var status = $" D {modulePath}\0";
        Assert.True(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, status, [missingCheckout]));

        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "", [], []);
        var missingPlan = new Launcher.MatchPreparationPlan([MissingProto with { WorkingCopyPath = missingCheckout }], engine)
        {
            LocalWorkingCopies = [missingCheckout],
        };
        var completePlan = new Launcher.MatchPreparationPlan([], engine);
        var prepared = false;
        var protoPreparations = 0;
        var inspections = 0;
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();
        var result = await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            _ => Task.FromResult(prepared ? completePlan : inspections++ switch
            {
                0 or 1 => missingPlan,
                _ => completePlan,
            }),
            _ =>
            {
                Assert.Equal(1, ++protoPreparations);
                prepared = true;
                status = string.Empty;
                return Task.CompletedTask;
            },
            (_, _, _) => throw new Exception("No Docker acquisition is required"),
            () => false, () => "OK", _ => { }, diagnostics.Add);

        Assert.Equal("engine", result);
        Assert.Equal(1, protoPreparations);
        Assert.Equal(2, inspections);
        Assert.True(Launcher.IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, status, []));
        Assert.Contains(diagnostics, item => item.Stage == FixedMatchDocker.AcquisitionStage.FinalInspection &&
            item.Outcome == FixedMatchDocker.AcquisitionOutcome.Completed);
    }

    [Fact]
    public void StandardMatchPreparationUsesTheCompletePinnedServiceImagePlan()
    {
        Assert.Equal(
            ["simulator", "cm4-sim", "game-controller", "crane", "tigers-blue", "autoref-tigers", "ssl-log-recorder", "match-build-aspnet", "match-build-runtime", "match-build-cm4-helper"],
            FixedMatchDocker.StandardMatchImages.Select(image => image.Service));
        var helperBuilder = FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "match-build-cm4-helper");
        Assert.Equal(FixedCm4TransportHelper.Image, helperBuilder.Reference);
        Assert.Equal("sha256:ce12b180bc689c792178b9c0990038f5f3acab9fd461f914356167cd170d47ac", helperBuilder.PlatformDigest);
        Assert.Equal("tigersmannheim/sumatra:latest",
            FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "tigers-blue").Reference);
        Assert.Equal("tigersmannheim/auto-referee:latest",
            FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "autoref-tigers").Reference);
        Assert.Equal(FixedAutoRefGameLogAgent.Image,
            FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "autoref-tigers").PlatformReference);
        Assert.Equal("robocupssl/ssl-log-recorder:latest",
            FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "ssl-log-recorder").Reference);
        Assert.DoesNotContain(FixedMatchDocker.StandardMatchImages, image => image.Service == "transfer-base");
    }

    private static readonly Launcher.ProtoPreparationTarget MissingProto = new("gc", "fixed-commit",
        "https://github.com/RoboCup-SSL/ssl-game-controller", "store/gc", "worktree/gc");

    private static readonly string[] Cm4SourceNames =
    [
        "control_main_posix.c", "transport_control_frontend.c", "transport_control_frontend.h",
        "transport_core.c", "transport_core.h", "transport_path_policy.c", "transport_path_policy.h",
        "transport_server_posix.c", "transport_server_posix.h",
    ];

    private static async Task CreateCm4SourceTreeAsync(string root)
    {
        var sourceDirectory = Path.Combine(root, "native", "cm4-transport");
        Directory.CreateDirectory(sourceDirectory);
        foreach (var name in Cm4SourceNames)
            await File.WriteAllTextAsync(Path.Combine(sourceDirectory, name), $"source:{name}\n");
        var script = Path.Combine(root, "scripts", "prepare-cm4-transport.sh");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        await File.WriteAllTextAsync(script, "#!/usr/bin/env bash\n");
    }

    private static byte[] CreateStaticX64Elf(byte marker)
    {
        var bytes = new byte[128];
        bytes[0] = 0x7f; bytes[1] = (byte)'E'; bytes[2] = (byte)'L'; bytes[3] = (byte)'F';
        bytes[4] = 2; bytes[5] = 1; bytes[6] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), 62);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), 64);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(54), 56);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(56), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64), 1);
        bytes[127] = marker;
        return bytes;
    }

    private static async Task WriteBuiltCm4HelperAsync(string[] args, string root, byte marker)
    {
        Assert.Contains("--pull=never", args);
        Assert.Contains("--platform=linux/amd64", args);
        Assert.Contains("--network=none", args);
        Assert.Contains("--read-only", args);
        Assert.Contains(FixedCm4TransportHelper.Image, args);
        var mounts = args.Where(argument => argument.StartsWith("type=bind,source=", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, mounts.Length);
        Assert.Contains(mounts, mount => mount.Contains("/src/scripts/prepare-cm4-transport.sh,readonly", StringComparison.Ordinal));
        Assert.Contains(mounts, mount => mount.Contains("/src/native/cm4-transport,readonly", StringComparison.Ordinal));
        var outputMount = mounts.Single(mount => mount.EndsWith(",target=/out", StringComparison.Ordinal));
        var outputDirectory = outputMount["type=bind,source=".Length..^",target=/out".Length];
        var helper = CreateStaticX64Elf(marker);
        await File.WriteAllBytesAsync(Path.Combine(outputDirectory, "cm4-transport-control"), helper);
        var sourceDirectory = Path.Combine(root, "native", "cm4-transport");
        var lines = new List<string>();
        foreach (var name in Cm4SourceNames)
        {
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(sourceDirectory, name))));
            lines.Add(hash + "  " + name);
        }
        lines.Add(Convert.ToHexString(SHA256.HashData(helper)) + "  cm4-transport-control");
        await File.WriteAllLinesAsync(Path.Combine(outputDirectory, "cm4-transport-control.sha256"), lines);
    }

    [Theory]
    [InlineData(false, "NO", "declined", 1, false)]
    [InlineData(false, null, "ended", 1, false)]
    [InlineData(true, "OK", "interactive terminal", 0, false)]
    [InlineData(false, "NO", "declined", 1, true)]
    [InlineData(false, null, "ended", 1, true)]
    [InlineData(true, "OK", "interactive terminal", 0, true)]
    public async Task RefusalEofAndRedirectedInputStopBeforeWriting(bool redirected, string? answer, string reason,
        int expectedReads, bool standardMatch)
    {
        var runner = new FixedImageRunner(false, false, false, standardMatchImages: standardMatch);
        var output = new List<string>();
        var reads = 0;

        var appHostStarts = 0;
        async Task StartAfterPreparationAsync()
        {
            await Launcher.PrepareMatchInputsAsync(
            async () => new([MissingProto], await FixedMatchDocker.InspectAsync(runner.Run,
                images: standardMatch ? FixedMatchDocker.StandardMatchImages : FixedMatchDocker.FixedImages,
                requirePlatformReferences: standardMatch)),
            _ => throw new Exception("Proto placement must not run"),
            _ => throw new Exception("Docker acquisition must not run"),
            () => redirected, () => { reads++; return answer; }, output.Add, standardMatch);
            appHostStarts++;
        }
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(StartAfterPreparationAsync);

        Assert.Contains(reason, failure.Message);
        Assert.Contains(standardMatch
            ? "dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match"
            : "--windows-match-diagnostic --prepare-missing", failure.Message);
        if (standardMatch) Assert.Contains("--play-docker-match", failure.Message);
        Assert.Equal(expectedReads, reads);
        Assert.Equal(0, appHostStarts);
        Assert.Contains(output, line => line.Contains(MissingProto.Url) && line.Contains(MissingProto.Commit) &&
            line.Contains(MissingProto.ObjectStorePath) && line.Contains(MissingProto.WorkingCopyPath));
        var firstImage = (standardMatch ? FixedMatchDocker.StandardMatchImages : FixedMatchDocker.FixedImages)[0];
        var firstReference = FixedMatchDocker.SelectReference(firstImage, standardMatch);
        Assert.Contains(output, line => line.Contains(firstReference) &&
            line.Contains("linux/amd64") && line.Contains("desktop-linux (engine-id)"));
        Assert.Empty(runner.Pulls);
    }

    [Theory]
    [InlineData("proto-store", false)]
    [InlineData("local-checkout", false)]
    [InlineData("docker-reference", false)]
    [InlineData("docker-engine", false)]
    [InlineData("all-complete", false)]
    [InlineData("proto-store", true)]
    [InlineData("local-checkout", true)]
    [InlineData("docker-reference", true)]
    [InlineData("docker-engine", true)]
    [InlineData("all-complete", true)]
    public async Task ChangedPlanStopsAfterOneApprovalBeforeAnyPreparation(string changedPart, bool standardMatch)
    {
        var runner = new FixedImageRunner(false, false, false, standardMatchImages: standardMatch);
        var images = standardMatch ? FixedMatchDocker.StandardMatchImages : FixedMatchDocker.FixedImages;
        var initial = new Launcher.MatchPreparationPlan([MissingProto], await FixedMatchDocker.InspectAsync(runner.Run,
            images: images, requirePlatformReferences: standardMatch))
        {
            LocalWorkingCopies = changedPart == "local-checkout" ? ["worktree/gc"] : [],
        };
        var nextProto = changedPart == "proto-store" ? MissingProto with { ObjectStorePath = "store/changed" } : MissingProto;
        var nextImage = images[1];
        var revised = new Launcher.MatchPreparationPlan([nextProto], initial.Docker with
        {
            Missing = changedPart == "docker-reference" ? [nextImage] : [],
            Engine = changedPart == "docker-engine" ? "other-engine|linux|amd64|version|Docker Desktop" : initial.Docker.Engine,
            References = changedPart == "docker-reference"
                ? initial.Docker.References.Where(item => item.Reference != nextImage.Reference && item.Reference != nextImage.PinnedReference).ToArray()
                : initial.Docker.References
        })
        {
            LocalWorkingCopies = changedPart == "local-checkout" ? ["worktree/changed"] : [],
        };
        if (changedPart == "all-complete")
            revised = new([], revised.Docker with { Missing = [] });
        var inspections = 0;
        var prompts = 0;
        var writes = new List<string>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(() => Task.FromResult(inspections++ switch
        {
            0 => initial,
            _ => revised
        }),
            approved => { writes.Add(Assert.Single(approved.Proto).ObjectStorePath); return Task.CompletedTask; },
            docker => { writes.Add(Assert.Single(docker.Missing).Service); return Task.CompletedTask; },
            () => false, () =>
            {
                Assert.Empty(writes);
                prompts++;
                return "OK";
            }, _ => { }, standardMatch: standardMatch));

        Assert.Contains("plan changed after confirmation", error.Message);
        Assert.Equal(1, prompts);
        Assert.Equal(2, inspections);
        Assert.Empty(writes);
        Assert.Empty(runner.Pulls);
    }

    [Fact]
    public async Task OneApprovedCombinedPlanUsesOneProtoAndOneDockerPreparationOwner()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true);
        var dockerPlan = await FixedMatchDocker.InspectAsync(runner.Run);
        var initial = new Launcher.MatchPreparationPlan([MissingProto], dockerPlan)
        {
            LocalWorkingCopies = ["worktree/gc"],
        };
        var inspections = 0;
        var prompts = 0;
        var protoPreparations = 0;
        var dockerAcquisitions = 0;
        var shown = new List<string>();

        await Launcher.PrepareMatchInputsAsync(async () => inspections++ switch
        {
            0 or 1 => initial,
            _ => new([], await FixedMatchDocker.InspectAsync(runner.Run))
        },
            approved =>
            {
                Assert.Equal(MissingProto, Assert.Single(approved.Proto));
                Assert.Equal(new[] { "worktree/gc" }, approved.LocalWorkingCopies);
                protoPreparations++;
                return Task.CompletedTask;
            },
            approved =>
            {
                Assert.Equal(dockerPlan.Missing, approved.Missing);
                dockerAcquisitions++;
                return FixedMatchDocker.AcquireAsync(runner.Run, approved);
            },
            () => false,
            () => { prompts++; return "OK"; },
            shown.Add);

        Assert.Equal(4, inspections);
        Assert.Equal(1, prompts);
        Assert.Equal(1, protoPreparations);
        Assert.Equal(1, dockerAcquisitions);
        Assert.Contains(shown, line => line.Contains("worktree/gc"));
        Assert.Contains(shown, line => line.Contains(FixedMatchDocker.FixedImages[0].PinnedReference));
        Assert.Contains(shown, line => line.Contains(FixedMatchDocker.FixedImages[1].PinnedReference));
        Assert.Equal(dockerPlan.Missing.Select(image => image.PinnedReference), runner.Pulls);
    }

    [Fact]
    public async Task StandardMatchShowsOneCombinedPlanAndRechecksItAfterApproval()
    {
        var image = FixedMatchDocker.StandardMatchImages.Single(item => item.Service == "autoref-tigers");
        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "registry", [image], [])
        { RequiresPlatformReferences = true };
        var acquiredEngine = engine with
        {
            Missing = [],
            References = [new(image.PlatformReference, "default-id", "platform-id", image.PlatformDigest)]
        };
        var inspections = 0;
        var prompts = 0;
        var protoPreparations = 0;
        var dockerAcquisitions = 0;
        var prepared = false;
        var shown = new List<string>();
        var result = await Launcher.PrepareMatchInputsAsync(
            () =>
            {
                inspections++;
                var docker = dockerAcquisitions == 0 ? engine : acquiredEngine;
                return Task.FromResult(new Launcher.MatchPreparationPlan(prepared ? [] : [MissingProto], docker)
                { LocalWorkingCopies = prepared ? [] : ["worktree/gc"] });
            },
            plan => { protoPreparations++; Assert.Equal("fixed-commit", Assert.Single(plan.Proto).Commit); prepared = true; return Task.CompletedTask; },
            plan => { dockerAcquisitions++; Assert.Equal(image, Assert.Single(plan.Missing)); return Task.CompletedTask; },
            () => false,
            () => { prompts++; return "OK"; },
            shown.Add,
            standardMatch: true);

        Assert.Equal("engine", result);
        Assert.Equal(4, inspections);
        Assert.Equal(1, prompts);
        Assert.Equal(1, protoPreparations);
        Assert.Equal(1, dockerAcquisitions);
        Assert.Contains(shown, line => line.Contains(MissingProto.Url) && line.Contains(MissingProto.Commit));
        Assert.Contains(shown, line => line.Contains("local checkout") && line.Contains("worktree/gc"));
        Assert.Contains(shown, line => line.Contains(FixedMatchDocker.SelectReference(image, requirePlatformReferences: true)) &&
            line.Contains(image.PlatformDigest) && line.Contains("linux/amd64"));
    }

    [Fact]
    public async Task ProtoPlanDriftAfterPreparationStopsBeforeDockerAcquisition()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true);
        var dockerPlan = await FixedMatchDocker.InspectAsync(runner.Run);
        var approved = new Launcher.MatchPreparationPlan([MissingProto], dockerPlan)
        {
            LocalWorkingCopies = ["worktree/gc"],
        };
        var drifted = new Launcher.MatchPreparationPlan([], dockerPlan)
        {
            LocalWorkingCopies = ["worktree/gc"],
        };
        var inspections = 0;
        var protoPreparations = 0;
        var dockerAcquisitions = 0;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            () => Task.FromResult(inspections++ < 2 ? approved : drifted),
            plan =>
            {
                Assert.Equal(approved.Proto, plan.Proto);
                protoPreparations++;
                return Task.CompletedTask;
            },
            async plan =>
            {
                dockerAcquisitions++;
                await FixedMatchDocker.AcquireAsync(runner.Run, plan);
            },
            () => false,
            () => "OK",
            _ => { }));

        Assert.Equal(3, inspections);
        Assert.Equal(1, protoPreparations);
        Assert.Equal(0, dockerAcquisitions);
        Assert.Empty(runner.Pulls);
        Assert.Contains("inputs changed before Docker acquisition", error.Message);
    }

    [Fact]
    public async Task PlanBecomingCompleteDuringApprovalRequiresRerun()
    {
        var engine = new FixedMatchDocker.Inspection("engine|linux|amd64|version|Docker Desktop", "", [], []);
        var calls = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            () => Task.FromResult(new Launcher.MatchPreparationPlan(calls++ == 0 ? [MissingProto] : [], engine)),
            _ => throw new Exception("unexpected placement"), _ => throw new Exception("unexpected pull"),
            () => false, () => "OK", _ => { }));
        Assert.Contains("plan changed after confirmation", error.Message);
        Assert.Contains("Rerun", error.Message);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("proto-missing")]
    [InlineData("docker-missing")]
    [InlineData("engine-changed")]
    [InlineData("inspection-failed")]
    public async Task CombinedReadOnlyRecheckStopsAfterBothPreparations(string failure)
    {
        var runner = new FixedImageRunner(false, false, false);
        var docker = await FixedMatchDocker.InspectAsync(runner.Run);
        var calls = new List<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            () =>
            {
                calls.Add("inspect");
                if (!calls.Contains("proto"))
                    return Task.FromResult(new Launcher.MatchPreparationPlan([MissingProto], docker));
                if (!calls.Contains("pull"))
                    return Task.FromResult(new Launcher.MatchPreparationPlan([], docker));
                if (failure == "inspection-failed")
                    throw new InvalidOperationException("synthetic read failure");
                return Task.FromResult(new Launcher.MatchPreparationPlan(
                    failure == "proto-missing" ? [MissingProto] : [],
                    docker with
                    {
                        Missing = failure == "docker-missing" ? docker.Missing : [],
                        Engine = failure == "engine-changed" ? "other-engine" : docker.Engine
                    }));
            },
            _ => { calls.Add("proto"); return Task.CompletedTask; },
            _ => { calls.Add("pull"); return Task.CompletedTask; },
            () => false, () => "OK", _ => { }));
        Assert.Contains(failure == "inspection-failed" ? "synthetic read failure" : "after preparation", error.Message);
        Assert.Equal(new[] { "inspect", "inspect", "proto", "inspect", "pull", "inspect" }, calls);
    }

    [Fact]
    public async Task ProtoDriftBetweenImagePullsStopsTheNextPull()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true);
        var approved = await FixedMatchDocker.InspectAsync(runner.Run);
        var prePullChecks = 0;

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => FixedMatchDocker.AcquireAsync(
            runner.Run,
            approved,
            () =>
            {
                if (++prePullChecks == 2)
                    throw new InvalidOperationException("Proto inputs changed before the next Docker image pull.");
                return Task.CompletedTask;
            }));

        Assert.Contains("ReasonCode=PreAcquisitionCheckFailed", error.Message);
        Assert.Equal(2, prePullChecks);
        Assert.Equal(approved.Missing[0].PinnedReference, Assert.Single(runner.Pulls));
    }

    [Theory]
    [InlineData("stable", 2)]
    [InlineData("tag-appeared", 1)]
    [InlineData("reference-appeared", 1)]
    [InlineData("cached-disappeared", 1)]
    [InlineData("inspection-failed", 1)]
    public async Task EveryPullRequiresTheRemainingApprovedDockerPlanAndReferences(string change, int pulls)
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true, changeAfterFirstPull: change);
        var approved = await FixedMatchDocker.InspectAsync(runner.Run);
        Assert.Equal(2, approved.Missing.Length);
        if (change == "stable")
            await FixedMatchDocker.AcquireAsync(runner.Run, approved);
        else
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => FixedMatchDocker.AcquireAsync(runner.Run, approved));
        Assert.Equal(approved.Missing.Take(pulls).Select(image => image.PinnedReference), runner.Pulls);
    }

    [Fact]
    public async Task FinalInspectionRejectsCm4TagDisappearingDuringTheOnlyPull()
    {
        var runner = new FixedImageRunner(false, false, false, changeAfterFirstPull: "cm4-tag-disappeared");
        var before = await FixedMatchDocker.InspectAsync(runner.Run);
        Assert.Equal("simulator", Assert.Single(before.Missing).Service);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
            _ => throw new Exception("unexpected Proto placement"),
            plan => FixedMatchDocker.AcquireAsync(runner.Run, plan),
            () => false, () => "OK", _ => { }));

        Assert.Contains("after preparation", error.Message);
        Assert.Equal(before.Missing[0].PinnedReference, Assert.Single(runner.Pulls));
        Assert.Empty((await FixedMatchDocker.InspectAsync(runner.Run)).Missing);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("missing-parent")]
    [InlineData("output-file")]
    [InlineData("parent-file")]
    [InlineData("apphost-file")]
    [InlineData("denied")]
    [InlineData("io-error")]
    [InlineData("listing-disappeared")]
    [InlineData("invalid-path")]
    public async Task SettingsInspectionStopsBeforeApprovalForUnusablePaths(string failure)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-image-path-");
        try
        {
            var root = failure == "invalid-path" ? string.Empty : temporary.FullName;
            var appHost = Path.Combine(root, "Testing", "Duck.Testing.AppHost");
            var debug = Path.Combine(appHost, "bin", "Debug");
            var output = Path.Combine(debug, "net10.0");
            var blockedPath = failure switch
            {
                "output-file" => output,
                "parent-file" => debug,
                "apphost-file" => appHost,
                "invalid-path" => root,
                _ => output
            };
            if (failure.EndsWith("-file", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(blockedPath)!);
                File.WriteAllText(blockedPath, "fixture obstruction");
            }
            else if (failure == "missing")
                Directory.CreateDirectory(debug);
            else if (failure is not ("missing-parent" or "invalid-path"))
                Directory.CreateDirectory(output);

            IEnumerable<string> Enumerate(string directory, string pattern, EnumerationOptions options)
            {
                Assert.Equal("appsettings*.json", pattern);
                Assert.False(options.IgnoreInaccessible);
                if (directory != output)
                    return [];
                return failure switch
                {
                    "denied" => throw new UnauthorizedAccessException("synthetic denied listing"),
                    "io-error" => throw new IOException("synthetic listing failure"),
                    "listing-disappeared" => throw new DirectoryNotFoundException("synthetic disappearance after path inspection"),
                    _ => throw new Exception("A missing or obstructed directory must not be enumerated.")
                };
            }

            if (failure is "missing" or "missing-parent")
            {
                Assert.Equal(FixedMatchDocker.SimulatorTag, FixedMatchDocker.ResolveLauncherImageSettings(root, [], Enumerate).Simulator);
                return;
            }

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Launcher.PrepareMatchInputsAsync(
                () =>
                {
                    FixedMatchDocker.ResolveLauncherImageSettings(root, [], Enumerate);
                    throw new Exception("Must stop before inspecting Docker inputs.");
                },
                _ => throw new Exception("Must stop before Proto placement."),
                _ => throw new Exception("Must stop before Docker acquisition."),
                () => throw new Exception("Must stop before approval."), () => throw new Exception("Must stop before approval."),
                _ => throw new Exception("Must stop before presenting a plan.")));
            Assert.Contains("Cannot inspect AppHost settings", error.Message);
            Assert.Contains($"'{blockedPath}'", error.Message);
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public void LauncherValidatesEffectiveTagsAndPassesTheSameSettingsToAppHost()
    {
        var directory = Directory.CreateTempSubdirectory("duck-image-settings-");
        try
        {
            var settings = FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("testing__crane__imagetag", FixedMatchDocker.CraneTag)]);
            var arguments = settings.CreateAppHostArguments().Select(argument => argument[2..].Split('=', 2))
                .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase);
            Assert.Equal(settings, FixedMatchDocker.ResolveStandardImageSettings(arguments.GetValueOrDefault));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Simulator__ImageTag", "other")]));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Cm4Sim__ImageTag", FixedMatchDocker.Cm4Tag), new("Testing:Cm4Sim:ImageTag", "other")]));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("DOTNET_Testing__Crane__ImageTag", "other")]));
            var configuredTags = FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Simulator__ImageTag", "current"), new("Testing__Cm4Sim__ImageTag", "cm4-current"),
                    new("Testing__Crane__ImageTag", "scenario-current"), new("Testing__GameController__ImageTag", "gc-current")],
                allowTagOverrides: true);
            Assert.Equal("current", configuredTags.Simulator);
            Assert.Equal("cm4-current", configuredTags.Cm4);
            Assert.Equal("scenario-current", configuredTags.Crane);
            Assert.Equal("gc-current", configuredTags.GameController);
            Assert.Equal(configuredTags, FixedMatchDocker.ResolveStandardImageSettings(
                configuredTags.CreateAppHostArguments().Select(argument => argument[2..].Split('=', 2))
                    .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase).GetValueOrDefault,
                allowTagOverrides: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__GameController__ImageTag", "elsewhere/ssl-game-controller:latest")], allowTagOverrides: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Simulator__ImageTag", "ghcr.io/other/image:current")], allowTagOverrides: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("Testing__Simulator__ImageTag", "repo@sha256:abc")], allowTagOverrides: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName,
                [new("DOTNET_CONTENTROOT", "elsewhere")]));
            File.WriteAllText(Path.Combine(directory.FullName, "appsettings.Development.json"), "{}");
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName, []));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void PlayMatchLocksMatchTagsAndAppHostModeWithoutAnExtraFlag()
    {
        var directory = Directory.CreateTempSubdirectory("duck-standard-match-image-settings-");
        try
        {
            var options = Launcher.Options.Parse(["--play-docker-match"]);
            var settings = FixedMatchDocker.ResolveLauncherImageSettings(directory.FullName, [], standardMatch: options.DockerMatch);
            var arguments = settings.CreateAppHostArguments(options.DockerMatch);

            Assert.True(options.DockerMatch);
            Assert.False(options.PrepareMissing);
            Assert.Contains("tigers-blue", FixedMatchDocker.StandardMatchImages.Select(image => image.Service));
            Assert.Contains("autoref-tigers", FixedMatchDocker.StandardMatchImages.Select(image => image.Service));
            Assert.Equal("latest", settings.Simulator);
            Assert.Equal(FixedMatchDocker.Cm4Tag, settings.Cm4);
            Assert.Equal("scenario-develop", settings.Crane);
            Assert.Contains("--Testing:Mode=match", arguments);
            Assert.Contains("--Testing:Crane:Planner=rvo2", arguments);
            Assert.Equal(settings, FixedMatchDocker.ResolveStandardImageSettings(
                key => key switch
                {
                    "Testing:Simulator:ImageTag" => "latest",
                    "Testing:Cm4Sim:ImageTag" => FixedMatchDocker.Cm4Tag,
                    "Testing:Crane:ImageTag" => "scenario-develop",
                    _ => null
                }, standardMatch: true));
            Assert.Throws<InvalidDataException>(() => FixedMatchDocker.ResolveLauncherImageSettings(
                directory.FullName, [new("Testing__Simulator__ImageTag", FixedMatchDocker.SimulatorTag)], standardMatch: true));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CompleteInputsSkipConfirmationAndAcquisition()
    {
        var runner = new FixedImageRunner(false, false, false, allPresent: true, standardMatchImages: true);
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();
        await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: FixedMatchDocker.StandardMatchImages,
                requirePlatformReferences: true)),
            _ => throw new Exception("Proto placement must not run"),
            (_, _, _) => throw new Exception("Docker acquisition must not run"),
            () => throw new Exception("Terminal check must not run"),
            () => throw new Exception("Prompt must not run"), _ => throw new Exception("No plan to show"),
            diagnostics.Add, standardMatch: true);
        Assert.Empty(runner.Pulls);
        var reused = diagnostics.Where(item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.CacheReused).ToArray();
        Assert.Equal(FixedMatchDocker.StandardMatchImages.Count, reused.Length);
        Assert.Contains(diagnostics, item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.Started);
        Assert.Contains(diagnostics, item => item.Outcome == FixedMatchDocker.AcquisitionOutcome.Completed);
        Assert.All(diagnostics, item =>
        {
            Assert.NotEqual(Guid.Empty, item.AttemptId);
        });
        Assert.Equal(FixedMatchDocker.StandardMatchImages.Select(image => image.Service).Order(),
            reused.Select(item => item.Service).Order());
    }

    [Theory]
    [InlineData("acquired", "NewlyAcquired", 1)]
    [InlineData("declined", "RejectedBeforeAcquisition", 0)]
    [InlineData("pull-failed", "AcquisitionFailed", 1)]
    public async Task FixedReferencePreparationRecordsOutcomeWithOneSanitizedAttempt(string scenario,
        string expectedOutcome, int expectedPulls)
    {
        var runner = new FixedImageRunner(false, scenario == "pull-failed", false,
            pullOutput: scenario == "acquired"
                ? "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete\nStatus: Downloaded newer image" : "");
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();

        var operation = Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
            _ => Task.CompletedTask,
            (plan, attemptId, record) => FixedMatchDocker.AcquireAsync(runner.Run, plan,
                attemptId: attemptId, recordDiagnostic: record),
            () => false,
            () => scenario == "declined" ? "NO" : "OK",
            _ => { }, diagnostics.Add);

        if (scenario == "acquired")
            await operation;
        else
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => operation);

        var diagnostic = Assert.Single(diagnostics, item => item.Outcome.ToString() == expectedOutcome);
        var image = FixedMatchDocker.FixedImages.Single(item => item.Service == diagnostic.Service);
        Assert.NotEqual(Guid.Empty, diagnostic.AttemptId);
        Assert.All(diagnostics, item => Assert.Equal(diagnostic.AttemptId, item.AttemptId));
        Assert.Equal(FixedMatchDocker.SelectReference(image, requirePlatformReferences: false), diagnostic.Reference);
        Assert.Equal(expectedOutcome, diagnostic.Outcome.ToString());
        Assert.Equal(expectedPulls, runner.Pulls.Count);
        var serializedDiagnostics = System.Text.Json.JsonSerializer.Serialize(diagnostics);
        Assert.DoesNotContain("synthetic failure", serializedDiagnostics, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("authorization", serializedDiagnostics, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Status: Image is up to date for fixed/image:tag", "", "CacheReused")]
    [InlineData("0123456789ab: Already exists\nabcdef012345: Already exists\nStatus: Downloaded newer image", "", "CacheReused")]
    [InlineData("0123456789ab: Pull complete", "", "Unknown")]
    [InlineData("Warning: 0123456789ab: Pull complete", "", "Unknown")]
    [InlineData("", "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete", "Unknown")]
    [InlineData("0123456789ab: Downloading 123/123\n0123456789ab: Pull complete", "", "Unknown")]
    [InlineData("", "Status: Image is up to date for fixed/image:tag", "Unknown")]
    [InlineData("0123456789ab: Already exists\n0123456789ab: Pull complete", "", "CacheReused")]
    [InlineData("0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete", "", "NewlyAcquired")]
    [InlineData("0123456789ab: Downloading 0B/1.0MB\n0123456789ab: Pull complete", "", "Unknown")]
    [InlineData("", "", "Unknown")]
    public async Task SuccessfulPullCountsAsNewOnlyWhenOutputShowsLayerAcquisition(string stdout, string stderr,
        string expectedOutcome)
    {
        var runner = new FixedImageRunner(false, false, false, pullOutput: stdout, pullError: stderr);
        var approved = await FixedMatchDocker.InspectAsync(runner.Run);
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();

        await FixedMatchDocker.AcquireAsync(runner.Run, approved, recordDiagnostic: diagnostics.Add);

        Assert.Single(runner.Pulls);
        Assert.Equal(expectedOutcome, Assert.Single(diagnostics,
            item => item.Outcome.ToString() == expectedOutcome).Outcome.ToString());
        var serializedDiagnostics = System.Text.Json.JsonSerializer.Serialize(diagnostics);
        if (!string.IsNullOrEmpty(stdout))
            Assert.DoesNotContain(stdout, serializedDiagnostics, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(stderr))
            Assert.DoesNotContain(stderr, serializedDiagnostics, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("info", "DockerCommandFailed")]
    [InlineData("inspect", "DockerImageInspectionFailed")]
    public async Task InitialDockerInspectionFailureIsRedactedAndPersistedWithAttemptContext(string failAt, string reasonCode)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-inspection-failure-");
        try
        {
            var attemptId = Guid.NewGuid();
            var launchId = "launch-fixed-inspection";
            var stackId = "stack-fixed-inspection";
            var journal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                Path.Combine(temporary.FullName, "fixed-input-acquisition.jsonl"), attemptId, launchId, stackId);
            const string secretStderr = "Authorization: Bearer do-not-log-this";

            async Task<Launcher.MatchPreparationPlan> Inspect()
            {
                Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] arguments)
                {
                    if (failAt == "info" && arguments.Contains("info"))
                        return Task.FromResult((1, "", secretStderr));
                    if (failAt == "inspect" && arguments.Contains("image"))
                        return Task.FromResult((1, "", secretStderr));
                    if (arguments.Contains("info"))
                        return Task.FromResult((0, "engine-id|linux|amd64|29.9.1|Docker Desktop", ""));
                    return Task.FromResult((1, "", secretStderr));
                }

                return new([], await FixedMatchDocker.InspectAsync(Run));
            }

            var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(() =>
                Launcher.PrepareMatchInputsWithDiagnosticsAsync(Inspect, _ => Task.CompletedTask,
                    (_, _, _) => throw new Exception("Docker acquisition must not run"),
                    () => false, () => "OK", _ => { }, journal.Record, attemptId: attemptId));

            Assert.DoesNotContain(secretStderr, failure.Message, StringComparison.Ordinal);
            var persisted = await File.ReadAllTextAsync(journal.FilePath);
            Assert.DoesNotContain(secretStderr, persisted, StringComparison.Ordinal);
            Assert.Contains($"\"AttemptId\":\"{attemptId}\"", persisted, StringComparison.Ordinal);
            Assert.Contains(persisted.Split(Environment.NewLine), line =>
                line.Contains("\"Stage\":\"InitialInspection\"", StringComparison.Ordinal) &&
                line.Contains($"\"ReasonCode\":\"{reasonCode}\"", StringComparison.Ordinal) &&
                line.Contains("\"Outcome\":\"Failed\"", StringComparison.Ordinal));
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task PreparationJournalCorrelatesStartAcquisitionFinishAndStartupWithoutRawPullOutput()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-attempt-journal-");
        try
        {
            var attemptId = Guid.NewGuid();
            var launchId = "launch-検証";
            var stackId = "stack-試験";
            var journal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                Path.Combine(temporary.FullName, "fixed-input-acquisition.jsonl"), attemptId, launchId, stackId);
            var runner = new FixedImageRunner(false, false, false,
                pullOutput: "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete",
                pullError: "Authorization: Bearer do-not-persist-this-output");

            await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
                async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
                _ => Task.CompletedTask,
                (plan, id, record) => FixedMatchDocker.AcquireAsync(runner.Run, plan, attemptId: id, recordDiagnostic: record),
                () => false, () => "OK", _ => { }, journal.Record, attemptId: attemptId);
            journal.Record(FixedMatchDocker.CreateDiagnostic(attemptId, FixedMatchDocker.AcquisitionStage.LauncherStartup,
                FixedMatchDocker.AcquisitionOutcome.StartupRequested, FixedMatchDocker.AcquisitionReasonCode.AppHostStartupRequested));
            journal.Record(FixedMatchDocker.CreateDiagnostic(attemptId, FixedMatchDocker.AcquisitionStage.LauncherStartup,
                FixedMatchDocker.AcquisitionOutcome.StartupCompleted));

            var persisted = await File.ReadAllTextAsync(journal.FilePath);
            if (Environment.GetEnvironmentVariable("DUCK_TEST_REQUIRE_JSON_REFLECTION_DISABLED") == "1")
            {
                const string reflectionSwitch = "System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault";
                Assert.True(AppContext.TryGetSwitch(reflectionSwitch, out var reflectionEnabled));
                Assert.False(reflectionEnabled);
                Assert.False(System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault);
            }
            Assert.False(persisted.StartsWith('\uFEFF'));
            Assert.DoesNotContain("do-not-persist-this-output", persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("Downloading", persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("Pull complete", persisted, StringComparison.Ordinal);
            Assert.Contains($"\"AttemptId\":\"{attemptId}\"", persisted, StringComparison.Ordinal);
            Assert.All(persisted.Split(Environment.NewLine).Where(line => !string.IsNullOrWhiteSpace(line)), line =>
                Assert.Contains($"\"AttemptId\":\"{attemptId}\"", line, StringComparison.Ordinal));
            Assert.Contains("\"Outcome\":\"Started\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"AcquisitionStarted\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"NewlyAcquired\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"Completed\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"StartupRequested\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"StartupCompleted\"", persisted, StringComparison.Ordinal);
            using var firstRecord = System.Text.Json.JsonDocument.Parse(persisted.Split(Environment.NewLine)[0]);
            var first = firstRecord.RootElement;
            Assert.Equal(attemptId, first.GetProperty("AttemptId").GetGuid());
            Assert.Equal("Attempt", first.GetProperty("Stage").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, first.GetProperty("Service").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, first.GetProperty("Reference").ValueKind);
            Assert.Equal("Started", first.GetProperty("Outcome").GetString());
            Assert.Equal("None", first.GetProperty("ReasonCode").GetString());
            Assert.Equal(launchId, first.GetProperty("LaunchId").GetString());
            Assert.Equal(stackId, first.GetProperty("StackId").GetString());
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("InitialInspection", 0)]
    [InlineData("PreAcquisitionCheck", 0)]
    [InlineData("FinalInspection", 1)]
    public async Task ProductionPreparationWiringPersistsEachInspectionStageAndRedactsDockerInfoFailure(
        string failedStageName, int expectedPulls)
    {
        var failedStage = Enum.Parse<FixedMatchDocker.AcquisitionStage>(failedStageName);
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-stage-journal-");
        try
        {
            var attemptId = Guid.NewGuid();
            var journal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                Path.Combine(temporary.FullName, "fixed-input-acquisition.jsonl"), attemptId,
                "launch-stage-failure", "stack-stage-failure");
            var runner = new FixedImageRunner(false, false, false,
                pullOutput: "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete");
            const string secretStderr = "Authorization: Bearer stage-secret";

            async Task<Launcher.MatchPreparationPlan> Inspect(FixedMatchDocker.AcquisitionStage stage)
            {
                async Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] arguments)
                {
                    if (stage == failedStage && arguments.Contains("info") && !arguments.Contains("RegistryConfig"))
                        return (1, "", secretStderr);
                    return await runner.Run(arguments);
                }

                return new([], await FixedMatchDocker.InspectAsync(Run, failureStage: stage));
            }

            var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(() =>
                Launcher.PrepareMatchInputsWithDiagnosticsAsync(Inspect, _ => Task.CompletedTask,
                    (plan, id, record) => FixedMatchDocker.AcquireAsync(runner.Run, plan,
                        attemptId: id, recordDiagnostic: record),
                    () => false, () => "OK", _ => { }, journal.Record, attemptId: attemptId));

            Assert.DoesNotContain(secretStderr, failure.Message, StringComparison.Ordinal);
            Assert.Equal(expectedPulls, runner.Pulls.Count);
            var persisted = await File.ReadAllTextAsync(journal.FilePath);
            Assert.DoesNotContain(secretStderr, persisted, StringComparison.Ordinal);
            Assert.All(persisted.Split(Environment.NewLine).Where(line => !string.IsNullOrWhiteSpace(line)), line =>
                Assert.Contains($"\"AttemptId\":\"{attemptId}\"", line, StringComparison.Ordinal));
            Assert.Contains(persisted.Split(Environment.NewLine), line =>
                line.Contains($"\"Stage\":\"{failedStage}\"", StringComparison.Ordinal) &&
                line.Contains("\"Outcome\":\"InspectionFailed\"", StringComparison.Ordinal) &&
                line.Contains("\"ReasonCode\":\"DockerCommandFailed\"", StringComparison.Ordinal));
            Assert.Contains(persisted.Split(Environment.NewLine), line =>
                line.Contains($"\"Stage\":\"{failedStage}\"", StringComparison.Ordinal) &&
                line.Contains("\"Outcome\":\"Failed\"", StringComparison.Ordinal) &&
                line.Contains("\"ReasonCode\":\"DockerCommandFailed\"", StringComparison.Ordinal));
            if (failedStage == FixedMatchDocker.AcquisitionStage.FinalInspection)
            {
                Assert.Contains("\"Stage\":\"InitialInspection\",\"Service\":null,\"Reference\":null,\"Outcome\":\"InspectionCompleted\"", persisted, StringComparison.Ordinal);
                Assert.Contains("\"Stage\":\"PreAcquisitionCheck\",\"Service\":null,\"Reference\":null,\"Outcome\":\"InspectionCompleted\"", persisted, StringComparison.Ordinal);
                Assert.Contains("\"Outcome\":\"NewlyAcquired\"", persisted, StringComparison.Ordinal);
            }
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task PostPullInspectionFailureWritesTerminalEventWithTheOriginalAttemptId()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-post-pull-failure-");
        try
        {
            var attemptId = Guid.NewGuid();
            var journal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                Path.Combine(temporary.FullName, "fixed-input-acquisition.jsonl"), attemptId, "launch-post-pull", "stack-post-pull");
            var runner = new FixedImageRunner(false, false, false,
                pullOutput: "0123456789ab: Downloading 1.0MB/1.0MB\n0123456789ab: Pull complete",
                failPostPullInspection: true);

            var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(() =>
                Launcher.PrepareMatchInputsWithDiagnosticsAsync(
                    async () => new([], await FixedMatchDocker.InspectAsync(runner.Run)),
                    _ => Task.CompletedTask,
                    (plan, id, record) => FixedMatchDocker.AcquireAsync(runner.Run, plan, attemptId: id, recordDiagnostic: record),
                    () => false, () => "OK", _ => { }, journal.Record, attemptId: attemptId));

            Assert.DoesNotContain("do-not-log-this", failure.Message, StringComparison.Ordinal);
            var persisted = await File.ReadAllTextAsync(journal.FilePath);
            Assert.Contains($"\"AttemptId\":\"{attemptId}\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Stage\":\"PostPullVerification\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"ReasonCode\":\"PostPullImageVerificationFailed\"", persisted, StringComparison.Ordinal);
            Assert.Contains("\"Outcome\":\"AcquisitionFailed\"", persisted, StringComparison.Ordinal);
            Assert.Contains(persisted.Split(Environment.NewLine), line =>
                line.Contains("\"Stage\":\"PostPullVerification\"", StringComparison.Ordinal) &&
                line.Contains("\"Outcome\":\"Failed\"", StringComparison.Ordinal) &&
                line.Contains("\"ReasonCode\":\"PostPullImageVerificationFailed\"", StringComparison.Ordinal));
            Assert.DoesNotContain("do-not-log-this", persisted, StringComparison.Ordinal);
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task EmptyMatchStoreAcquiresAndStartsCm4ByTheSamePlatformDigestReference()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true,
            standardMatchImages: true, missingSimulator: false);
        var cm4 = FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "cm4-sim");
        var before = await FixedMatchDocker.InspectAsync(runner.Run, images: FixedMatchDocker.StandardMatchImages,
            requirePlatformReferences: true);
        Assert.Equal(cm4, Assert.Single(before.Missing));

        await FixedMatchDocker.AcquireAsync(runner.Run, before, images: FixedMatchDocker.StandardMatchImages,
            requirePlatformReferences: true);

        Assert.Equal(cm4.PlatformReference, Assert.Single(runner.Pulls));
        var after = await FixedMatchDocker.InspectAsync(runner.Run, images: FixedMatchDocker.StandardMatchImages,
            requirePlatformReferences: true);
        Assert.Empty(after.Missing);
        Assert.Equal(cm4.PlatformReference, Assert.Single(after.Present, image => image.Service == "cm4-sim").Reference);
    }

    [Fact]
    public async Task StandardMatchApprovalDisplaysTheExactPlatformReferenceThatWillBePulled()
    {
        var runner = new FixedImageRunner(false, false, false, missingCm4: true,
            standardMatchImages: true, missingSimulator: false);
        var cm4 = FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "cm4-sim");
        var output = new List<string>();

        await Launcher.PrepareMatchInputsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run,
                images: FixedMatchDocker.StandardMatchImages, requirePlatformReferences: true)),
            _ => Task.CompletedTask,
            plan => FixedMatchDocker.AcquireAsync(runner.Run, plan,
                images: FixedMatchDocker.StandardMatchImages, requirePlatformReferences: true),
            () => false, () => "OK", output.Add, standardMatch: true);

        var displayed = Assert.Single(output, line => line.StartsWith($"  Image {cm4.Service}: ", StringComparison.Ordinal));
        var acquired = Assert.Single(runner.Pulls);
        Assert.Equal(cm4.PlatformReference, acquired);
        Assert.Contains($"  Image {cm4.Service}: {acquired} (", displayed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WindowsMatchPreparationPullsConfiguredTagsAndRecordsTheResolvedImage()
    {
        var defaults = FixedMatchDocker.ResolveStandardImageSettings(_ => null, allowTagOverrides: true);
        Assert.Equal("latest", defaults.Simulator);
        Assert.Equal("latest", defaults.Cm4);
        Assert.Equal("latest", defaults.GameController);
        Assert.Equal("scenario-develop", defaults.Crane);
        var defaultImages = FixedMatchDocker.CreateConfiguredTagImages(defaults);
        Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli:latest", defaultImages.Single(image => image.Service == "simulator").Reference);
        Assert.Equal("ghcr.io/ibis-ssl/orion-cm4-sim:latest", defaultImages.Single(image => image.Service == "cm4-sim").Reference);
        Assert.Equal("robocupssl/ssl-game-controller:latest", defaultImages.Single(image => image.Service == "game-controller").Reference);
        Assert.Equal("ghcr.io/ibis-ssl/crane:scenario-develop", defaultImages.Single(image => image.Service == "crane").Reference);
        Assert.Contains("@sha256:", defaultImages.Single(image => image.Service == "transfer-base").Reference, StringComparison.Ordinal);

        var settings = FixedMatchDocker.ResolveStandardImageSettings(key => key switch
        {
            "Testing:Simulator:ImageTag" => "current",
            "Testing:Cm4Sim:ImageTag" => "cm4-current",
            "Testing:Crane:ImageTag" => "scenario-current",
            "Testing:GameController:ImageTag" => "gc-current",
            _ => null
        }, allowTagOverrides: true);
        var images = FixedMatchDocker.CreateConfiguredTagImages(settings);
        var simulator = images.Single(image => image.Service == "simulator");
        var runner = new FixedImageRunner(false, false, false, customImages: images,
            registryInfo: "{\"Mirrors\":[\"http://internal-mirror.invalid\"],\"IndexConfigs\":{},\"InsecureRegistryCIDRs\":[]}");
        var diagnostics = new List<FixedMatchDocker.AcquisitionDiagnostic>();
        var output = new List<string>();
        var appHostStarts = 0;

        var engine = await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
            async stage => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: images,
                failureStage: stage, useConfiguredTags: true)),
            _ => Task.CompletedTask,
            (approved, attemptId, record) => FixedMatchDocker.AcquireAsync(runner.Run, approved,
                images: images, attemptId: attemptId, recordDiagnostic: record, useConfiguredTags: true),
            () => throw new Exception("Explicit automatic preparation must not require a terminal"),
            () => throw new Exception("Explicit automatic preparation must not read input"), output.Add, diagnostics.Add,
            autoApprove: true);
        appHostStarts++;

        Assert.Equal("engine-id", engine);
        Assert.Equal(1, appHostStarts);
        Assert.Equal(simulator.Reference, Assert.Single(runner.Pulls));
        Assert.DoesNotContain("@sha256:", simulator.Reference, StringComparison.Ordinal);
        Assert.Contains(output, line => line.Contains(simulator.Reference, StringComparison.Ordinal) &&
            line.Contains("configured tag", StringComparison.Ordinal));
        Assert.Contains(output, line => line.Contains("--auto-prepare-missing", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Calls, arguments => arguments.Contains("RegistryConfig", StringComparer.Ordinal));
        Assert.Contains(diagnostics, item => item.Service == simulator.Service && item.Reference == simulator.Reference &&
            item.Stage == FixedMatchDocker.AcquisitionStage.Acquisition && item.Outcome == FixedMatchDocker.AcquisitionOutcome.AcquisitionStarted);

        var temporary = Directory.CreateTempSubdirectory("duck-configured-tag-preflight-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), FixedTransferDockerfile);
            var stack = new ComposeSimulationStack("configured-tags", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var image in images.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, image.Service, image.Service, image.Reference,
                    isOwner: image.Service == "cm4-sim");
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null,
                buildContext: temporary.FullName);

            var preflight = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None, prepareMissing: true);
            var usedSimulator = Assert.Single(preflight.Images, image => image.Service == "simulator");
            Assert.Equal(simulator.Reference, usedSimulator.Reference);
            Assert.Equal("image-id", usedSimulator.DefaultImageId);
            Assert.Equal("linux/amd64", usedSimulator.Platform);
            Assert.Equal("sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", usedSimulator.PlatformDigest);
            Assert.Equal(simulator.Reference, stack.Services.Single(service => service.ServiceName == "simulator").Image);
            Assert.Equal("linux/amd64", stack.Services.Single(service => service.ServiceName == "simulator").Platform);
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task WindowsMatchConfiguredTagPullFailureStopsBeforeAppHostStartup()
    {
        var settings = new FixedMatchDocker.ImageSettings("current", "cm4-current", "scenario-current");
        var images = FixedMatchDocker.CreateConfiguredTagImages(settings);
        var simulator = images.Single(image => image.Service == "simulator");
        var runner = new FixedImageRunner(false, true, false, customImages: images,
            registryInfo: "{\"Mirrors\":[\"http://internal-mirror.invalid\"],\"IndexConfigs\":{},\"InsecureRegistryCIDRs\":[]}");
        var appHostStarts = 0;

        async Task PrepareAndStartAppHostAsync()
        {
            await Launcher.PrepareMatchInputsWithDiagnosticsAsync(
                async stage => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: images,
                    failureStage: stage, useConfiguredTags: true)),
                _ => Task.CompletedTask,
                (approved, attemptId, record) => FixedMatchDocker.AcquireAsync(runner.Run, approved,
                    images: images, attemptId: attemptId, recordDiagnostic: record, useConfiguredTags: true),
                () => throw new Exception("Explicit automatic preparation must not require a terminal"),
                () => throw new Exception("Explicit automatic preparation must not read input"), _ => { },
                autoApprove: true);
            appHostStarts++;
        }
        var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(PrepareAndStartAppHostAsync);

        Assert.Contains("failed", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(simulator.Reference, Assert.Single(runner.Pulls));
        Assert.DoesNotContain("@sha256:", simulator.Reference, StringComparison.Ordinal);
        Assert.Equal(0, appHostStarts);
        Assert.DoesNotContain(runner.Calls, arguments => arguments.Contains("RegistryConfig", StringComparer.Ordinal));
    }

    [Fact]
    public async Task ConfiguredTagPreparationStillVerifiesThePinnedTransferBaseDigest()
    {
        var images = FixedMatchDocker.CreateConfiguredTagImages(
            FixedMatchDocker.ResolveStandardImageSettings(_ => null, allowTagOverrides: true));
        var runner = new FixedImageRunner(false, false, false, allPresent: true, customImages: images,
            wrongTransferBaseDigest: true);

        var failure = await Assert.ThrowsAsync<FixedMatchDocker.AcquisitionFailureException>(() =>
            FixedMatchDocker.InspectAsync(runner.Run, images: images, useConfiguredTags: true));

        Assert.Equal(FixedMatchDocker.AcquisitionReasonCode.DockerManifestInvalid, failure.ReasonCode);
        Assert.DoesNotContain("RegistryConfig", runner.Calls.SelectMany(arguments => arguments), StringComparer.Ordinal);
    }

    [Fact]
    public async Task Cm4HelperUsesTheReadOnlyNetworkIsolatedPinnedCraneBuilderAndReusesVerifiedOutput()
    {
        var root = Directory.CreateTempSubdirectory("duck-cm4-helper-");
        try
        {
            await CreateCm4SourceTreeAsync(root.FullName);
            Assert.False(FixedCm4TransportHelper.IsPrepared(root.FullName));
            Assert.Contains(FixedCm4TransportHelper.GetPreparationImages(root.FullName), image => image.Service == "match-build-cm4-helper");
            var builds = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                builds++;
                await WriteBuiltCm4HelperAsync(args, root.FullName, (byte)builds);
                return (0, "", "");
            }

            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            Assert.True(FixedCm4TransportHelper.IsPrepared(root.FullName));
            Assert.DoesNotContain(FixedCm4TransportHelper.GetPreparationImages(root.FullName), image => image.Service == "match-build-cm4-helper");
            var outputDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            var helperPath = Path.Combine(outputDirectory, "cm4-transport-control");
            var manifestPath = helperPath + ".sha256";
            var firstHelper = await File.ReadAllBytesAsync(helperPath);
            var firstManifest = await File.ReadAllBytesAsync(manifestPath);

            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            Assert.Equal(1, builds);
            await File.AppendAllTextAsync(Path.Combine(root.FullName, "native", "cm4-transport", Cm4SourceNames[0]), "// changed\n");
            Assert.False(FixedCm4TransportHelper.IsPrepared(root.FullName));
            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);

            Assert.Equal(2, builds);
            Assert.True(FixedCm4TransportHelper.IsPrepared(root.FullName));
            var rebuiltHelper = await File.ReadAllBytesAsync(helperPath);
            var rebuiltManifest = await File.ReadAllBytesAsync(manifestPath);
            Assert.False(firstHelper.SequenceEqual(rebuiltHelper));
            Assert.False(firstManifest.SequenceEqual(rebuiltManifest));

            await File.WriteAllTextAsync(manifestPath, "corrupt manifest\n");
            Assert.False(FixedCm4TransportHelper.IsPrepared(root.FullName));
            Assert.Contains(FixedCm4TransportHelper.GetPreparationImages(root.FullName), image => image.Service == "match-build-cm4-helper");
            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            Assert.Equal(3, builds);
            Assert.True(FixedCm4TransportHelper.IsPrepared(root.FullName));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Cm4HelperBuildAndPlacementFailuresPreservePriorPairAndAllowRetry()
    {
        var root = Directory.CreateTempSubdirectory("duck-cm4-helper-retry-");
        try
        {
            await CreateCm4SourceTreeAsync(root.FullName);
            var builds = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                builds++;
                await WriteBuiltCm4HelperAsync(args, root.FullName, (byte)builds);
                return (0, "", "");
            }

            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            var outputDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            var helperPath = Path.Combine(outputDirectory, "cm4-transport-control");
            var manifestPath = helperPath + ".sha256";
            var previousHelper = await File.ReadAllBytesAsync(helperPath);
            var previousManifest = await File.ReadAllBytesAsync(manifestPath);
            await File.AppendAllTextAsync(Path.Combine(root.FullName, "native", "cm4-transport", Cm4SourceNames[0]), "// changed\n");

            var buildError = await Assert.ThrowsAsync<InvalidOperationException>(() => FixedCm4TransportHelper.EnsureAsync(
                root.FullName, _ => Task.FromResult((9, "", "synthetic builder failure"))));
            Assert.Contains("synthetic builder failure", buildError.Message);
            Assert.Equal(previousHelper, await File.ReadAllBytesAsync(helperPath));
            Assert.Equal(previousManifest, await File.ReadAllBytesAsync(manifestPath));

            var placementError = await Assert.ThrowsAsync<IOException>(() => FixedCm4TransportHelper.EnsureAsync(
                root.FullName, Build, (sourcePath, destination, overwrite) =>
                {
                    if (sourcePath.EndsWith("cm4-transport-control.sha256", StringComparison.Ordinal) && destination == manifestPath)
                        throw new IOException("injected manifest placement failure");
                    File.Move(sourcePath, destination, overwrite);
                }));
            Assert.Contains("injected manifest placement failure", placementError.Message);
            Assert.Equal(previousHelper, await File.ReadAllBytesAsync(helperPath));
            Assert.Equal(previousManifest, await File.ReadAllBytesAsync(manifestPath));

            await FixedCm4TransportHelper.EnsureAsync(root.FullName, Build);
            Assert.True(FixedCm4TransportHelper.IsPrepared(root.FullName));
            Assert.Equal(3, builds);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoRefAgentReusesOutputsAndFailedRebuildKeepsPriorOutputForRetry()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            var generated = 0;
            var containerRuns = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Succeed(string[] args)
            {
                containerRuns++;
                Assert.Contains("--pull=never", args);
                Assert.Contains("--platform=linux/amd64", args);
                Assert.Contains("--network=none", args);
                Assert.Contains(FixedAutoRefGameLogAgent.Image, args);
                if (args.Contains("javac"))
                {
                    var sourceMount = args.Single(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) && arg.Contains("/src/"));
                    Assert.EndsWith(",readonly", sourceMount);
                }
                var mount = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) && arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (mount is not null && args.Contains("jar") && args.Contains("--create"))
                {
                    var directory = mount["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), $"jar-{++generated}");
                }
                return (0, "", "");
            }
            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Succeed);
            Assert.Equal(5, containerRuns);
            var target = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0", "autoref-game-log-agent.jar");
            var original = await File.ReadAllTextAsync(target);
            Assert.Equal("jar-1", original);

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Succeed);
            Assert.Equal(1, generated);
            Assert.Equal(5, containerRuns);
            await File.AppendAllTextAsync(source, "// changed input\n");

            var failed = false;
            async Task<(int ExitCode, string Stdout, string Stderr)> FailOnceAfterPartialOutput(string[] args)
            {
                if (!failed && args.Contains("--create"))
                {
                    failed = true;
                    var mount = args.Single(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) && arg.EndsWith("target=/out", StringComparison.Ordinal));
                    var directory = mount["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), "partial");
                    return (7, "", "simulated package failure");
                }
                return await Succeed(args);
            }
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, FailOnceAfterPartialOutput));
            Assert.Contains("simulated package failure", error.Message);
            Assert.Equal(original, await File.ReadAllTextAsync(target));

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Succeed);
            Assert.Equal("jar-2", await File.ReadAllTextAsync(target));
            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Succeed);
            Assert.Equal(2, generated);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoRefAgentStopsIfPinnedBuilderDisappearsAfterPreflight()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-missing-image-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            var calls = 0;
            Task<(int ExitCode, string Stdout, string Stderr)> MissingImage(string[] args)
            {
                calls++;
                Assert.Contains("--pull=never", args);
                Assert.Contains(FixedAutoRefGameLogAgent.Image, args);
                return Task.FromResult((125, "", "No such image: pinned AutoRef builder"));
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, MissingImage));

            Assert.Contains("No such image", error.Message);
            Assert.Equal(1, calls);
            Assert.False(File.Exists(Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0", "autoref-game-log-agent.jar")));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoRefAgentRepairsNewerStaleAppHostJarFromVerifiedIntermediateOutput()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-bin-repair-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                Assert.Contains("--pull=never", args);
                var output = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) &&
                    arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (output is not null && args.Contains("--create"))
                {
                    var directory = output["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), "verified-jar");
                }
                return (0, "", "");
            }

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            var objJar = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0", "autoref-game-log-agent.jar");
            var binDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0");
            Directory.CreateDirectory(binDirectory);
            var binJar = Path.Combine(binDirectory, "autoref-game-log-agent.jar");
            await File.WriteAllTextAsync(binJar, "older-content-with-newer-time");
            File.SetLastWriteTimeUtc(binJar, DateTime.UtcNow.AddDays(1));

            await FixedAutoRefGameLogAgent.EnsureAppHostOutputAsync(root.FullName);

            Assert.Equal(await File.ReadAllBytesAsync(objJar), await File.ReadAllBytesAsync(binJar));
            Assert.Equal("verified-jar", await File.ReadAllTextAsync(binJar));
            Assert.DoesNotContain(Directory.EnumerateFiles(binDirectory), path => Path.GetFileName(path).StartsWith(".autoref-agent-output-", StringComparison.Ordinal));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoRefAgentStopsAndPreservesBinOutputWhenRepairCannotCommit()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-bin-failure-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                var output = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) &&
                    arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (output is not null && args.Contains("--create"))
                {
                    var directory = output["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), "verified-jar");
                }
                return (0, "", "");
            }

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            var binDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0");
            Directory.CreateDirectory(binDirectory);
            var binJar = Path.Combine(binDirectory, "autoref-game-log-agent.jar");
            await File.WriteAllTextAsync(binJar, "preserved-stale-jar");

            var error = await Assert.ThrowsAsync<IOException>(() => FixedAutoRefGameLogAgent.EnsureAppHostOutputAsync(
                root.FullName, (sourcePath, destination, overwrite) => throw new IOException("injected AppHost output repair failure")));

            Assert.Contains("injected AppHost output repair failure", error.Message);
            Assert.Equal("preserved-stale-jar", await File.ReadAllTextAsync(binJar));
            Assert.DoesNotContain(Directory.EnumerateFiles(binDirectory), path => Path.GetFileName(path).StartsWith(".autoref-agent-output-", StringComparison.Ordinal));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoRefAppHostBuildValidatesOutputPathsBeforeWriting()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-build-preflight-");
        try
        {
            var buildStarted = false;
            var output = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0",
                "autoref-game-log-agent.jar");

            await FixedAutoRefGameLogAgent.BuildAppHostAsync(root.FullName, () =>
            {
                buildStarted = true;
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                return File.WriteAllTextAsync(output, "apphost-build-output");
            });

            Assert.True(buildStarted);
            Assert.Equal("apphost-build-output", await File.ReadAllTextAsync(output));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("bin-parent")]
    [InlineData("obj-target")]
    public async Task AutoRefAppHostBuildRejectsLinkedOutputBeforeWriting(string unsafePath)
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-build-link-");
        try
        {
            var linked = unsafePath == "bin-parent"
                ? Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "bin", "Debug")
                : Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0",
                    "autoref-game-log-agent.jar");
            var buildStarted = false;
            FileAttributes? Inspect(string path)
            {
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(linked), StringComparison.Ordinal))
                    return unsafePath == "bin-parent"
                        ? FileAttributes.Directory | FileAttributes.ReparsePoint
                        : FileAttributes.ReparsePoint;
                try { return File.GetAttributes(path); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
            }

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => FixedAutoRefGameLogAgent.BuildAppHostAsync(
                root.FullName, () => { buildStarted = true; return Task.CompletedTask; }, Inspect));

            Assert.Contains("link", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(buildStarted);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoRefAgentManifestPlacementFailureRestoresThePreviousPairAndAllowsRetry()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-commit-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            var generated = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                var output = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) &&
                    arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (output is not null && args.Contains("--create"))
                {
                    var directory = output["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), $"jar-{++generated}");
                }
                return (0, "", "");
            }

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            var outputDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            var target = Path.Combine(outputDirectory, "autoref-game-log-agent.jar");
            var stamp = target + ".inputs.sha256";
            var previousJar = await File.ReadAllBytesAsync(target);
            var previousStamp = await File.ReadAllBytesAsync(stamp);
            await File.AppendAllTextAsync(source, "// changed input\n");

            var error = await Assert.ThrowsAsync<IOException>(() => FixedAutoRefGameLogAgent.EnsureAsync(
                root.FullName, Build, (sourcePath, destination, overwrite) =>
                {
                    if (sourcePath.EndsWith("inputs.sha256", StringComparison.Ordinal) && destination == stamp)
                        throw new IOException("injected manifest move failure");
                    File.Move(sourcePath, destination, overwrite);
                }));

            Assert.Contains("injected manifest move failure", error.Message);
            Assert.Equal(previousJar, await File.ReadAllBytesAsync(target));
            Assert.Equal(previousStamp, await File.ReadAllBytesAsync(stamp));

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            Assert.Equal("jar-3", await File.ReadAllTextAsync(target));
            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            Assert.Equal(3, generated);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoRefAgentRetainsThePreviousPairAndReportsRecoveryPathWhenRollbackFails()
    {
        var root = Directory.CreateTempSubdirectory("duck-autoref-agent-recovery-");
        try
        {
            var source = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent", "AutoRefGameLogAgent.java");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            await File.WriteAllTextAsync(source, "class Agent { }\n");
            var generated = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Build(string[] args)
            {
                var output = args.SingleOrDefault(arg => arg.StartsWith("type=bind,source=", StringComparison.Ordinal) &&
                    arg.EndsWith("target=/out", StringComparison.Ordinal));
                if (output is not null && args.Contains("--create"))
                {
                    var directory = output["type=bind,source=".Length..^",target=/out".Length];
                    await File.WriteAllTextAsync(Path.Combine(directory, "autoref-game-log-agent.jar"), $"jar-{++generated}");
                }
                return (0, "", "");
            }

            await FixedAutoRefGameLogAgent.EnsureAsync(root.FullName, Build);
            var outputDirectory = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            var target = Path.Combine(outputDirectory, "autoref-game-log-agent.jar");
            var stamp = target + ".inputs.sha256";
            var previousJar = await File.ReadAllBytesAsync(target);
            var previousStamp = await File.ReadAllBytesAsync(stamp);
            await File.AppendAllTextAsync(source, "// changed input\n");

            var error = await Assert.ThrowsAsync<AggregateException>(() => FixedAutoRefGameLogAgent.EnsureAsync(
                root.FullName, Build, (sourcePath, destination, overwrite) =>
                {
                    if (sourcePath.EndsWith("inputs.sha256", StringComparison.Ordinal) && destination == stamp)
                    {
                        File.Delete(target);
                        Directory.CreateDirectory(target);
                        throw new IOException("injected manifest move failure after blocking JAR recovery");
                    }
                    File.Move(sourcePath, destination, overwrite);
                }));

            var recoveryDirectory = Directory.GetDirectories(outputDirectory, ".autoref-agent-*").Single();
            Assert.Contains(recoveryDirectory, error.Message);
            Assert.Contains("injected manifest move failure after blocking JAR recovery", error.Message);
            Assert.Contains("previous.jar", error.Message);
            Assert.Contains("previous.inputs.sha256", error.Message);
            Assert.Equal(previousJar, await File.ReadAllBytesAsync(Path.Combine(recoveryDirectory, "previous.jar")));
            Assert.Equal(previousStamp, await File.ReadAllBytesAsync(Path.Combine(recoveryDirectory, "previous.inputs.sha256")));
            Assert.Equal(previousStamp, await File.ReadAllBytesAsync(stamp));
            Assert.True(Directory.Exists(target));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task StandardMatchPullFailureStopsBeforeAppHostStartupAfterOneApproval()
    {
        var runner = new FixedImageRunner(false, true, false, standardMatchImages: true);
        var prompted = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            async () => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: FixedMatchDocker.StandardMatchImages,
                requirePlatformReferences: true)),
            _ => Task.CompletedTask,
            plan => FixedMatchDocker.AcquireAsync(runner.Run, plan, images: FixedMatchDocker.StandardMatchImages,
                requirePlatformReferences: true),
            () => false,
            () => { prompted = true; return "OK"; }, _ => { }, standardMatch: true));

        Assert.True(prompted);
        Assert.Single(runner.Pulls);
        Assert.Contains("failed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompletePlanDriftStopsBeforeStartupWithoutPromptOrAcquisition()
    {
        var runner = new FixedImageRunner(false, false, false, allPresent: true);
        var inspections = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.PrepareMatchInputsAsync(
            async () =>
            {
                var docker = await FixedMatchDocker.InspectAsync(runner.Run);
                return inspections++ == 0
                ? new([], docker)
                    : new([], docker with { Engine = "other-engine|linux|amd64|29.9.1|Docker Desktop" });
            },
            _ => throw new Exception("No Proto input is missing"),
            _ => throw new Exception("No Docker image is missing"),
            () => throw new Exception("A complete plan does not require approval"),
            () => throw new Exception("A complete plan does not require input"),
            _ => throw new Exception("A complete plan is not displayed")));

        Assert.Contains("changed during read-only inspection", error.Message);
        Assert.Equal(2, inspections);
        Assert.Empty(runner.Pulls);
    }

    [Fact]
    public void FixedEvidenceRequiresRepositoryPlatformAndSelectedManifest()
    {
        var image = FixedMatchDocker.FixedImages[0];
        var actual = new FixedMatchDocker.ImageEvidence(image.Service, image.Reference, "default-id", "linux/amd64",
            [image.PinnedReference], image.PlatformDigest, "platform-id");
        FixedMatchDocker.VerifyFixedImage(image, actual);
        Assert.Throws<InvalidDataException>(() => FixedMatchDocker.VerifyFixedImage(image, actual with { Platform = "linux/arm64" }));
        Assert.Throws<InvalidDataException>(() => FixedMatchDocker.VerifyFixedImage(image, actual with { PlatformDigest = null }));
        Assert.Throws<InvalidDataException>(() => FixedMatchDocker.VerifyFixedImage(image, actual with { PlatformDigest = "sha256:other" }));
        Assert.Throws<InvalidDataException>(() => FixedMatchDocker.VerifyFixedImage(image, actual with { RepoDigests = ["other/repo@" + image.PinnedReference.Split('@')[1]] }));
    }

    [Fact]
    public void RegistryPreparationRejectsInsecureOrMirroredSources()
    {
        FixedMatchDocker.VerifyOfficialRegistryConfiguration("""{"Mirrors":null,"IndexConfigs":{},"InsecureRegistryCIDRs":null}""");
        FixedMatchDocker.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":[],"IndexConfigs":{"docker.io":{"Secure":true}},"InsecureRegistryCIDRs":["127.0.0.0/8","::1/128"]}
            """);
        Assert.Throws<InvalidOperationException>(() => FixedMatchDocker.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":["https://example.invalid"],"IndexConfigs":{},"InsecureRegistryCIDRs":[]}
            """));
        Assert.Throws<InvalidOperationException>(() => FixedMatchDocker.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":[],"IndexConfigs":{"ghcr.io":{"Secure":false}},"InsecureRegistryCIDRs":[]}
            """));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task WindowsTagPreflightUsesConfiguredReferenceAndStopsOnPullFailureOrWrongPlatform(bool mismatch, bool pullFailure, bool wrongDefaultPlatform = false)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-preflight-");
        try
        {
            var settings = FixedMatchDocker.ResolveStandardImageSettings(_ => null, allowTagOverrides: true);
            var configuredImages = FixedMatchDocker.CreateConfiguredTagImages(settings);
            var stack = new ComposeSimulationStack("fixed-preflight", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var image in configuredImages.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, image.Service, image.Service, image.Reference,
                    isOwner: image.Service == "cm4-sim");
            await File.WriteAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), FixedTransferDockerfile);
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null, buildContext: temporary.FullName);

            var runner = new FixedImageRunner(mismatch, pullFailure, wrongDefaultPlatform, customImages: configuredImages,
                registryInfo: "{\"Mirrors\":[\"http://internal-mirror.invalid\"],\"IndexConfigs\":{},\"InsecureRegistryCIDRs\":[]}");
            async Task Prepare() => await Launcher.PrepareMatchInputsAsync(
                async () => new([], await FixedMatchDocker.InspectAsync(runner.Run, images: configuredImages, useConfiguredTags: true)),
                _ => Task.CompletedTask, plan => FixedMatchDocker.AcquireAsync(runner.Run, plan,
                    images: configuredImages, useConfiguredTags: true),
                () => false, () => { Assert.Empty(runner.Pulls); return "OK"; }, _ => { });
            if (pullFailure || wrongDefaultPlatform)
            {
                await Assert.ThrowsAnyAsync<Exception>(Prepare);
                Assert.Equal(pullFailure ? 1 : 0, runner.Pulls.Count);
                return;
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => WindowsDevelopmentMatchInputs.ReadImagesAsync(stack,
                "engine-id", runner, CancellationToken.None, prepareMissing: true));
            Assert.Empty(runner.Pulls);
            await Prepare();
            var result = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None, prepareMissing: true);
            var absent = configuredImages.Single(image => image.Service == "simulator");
            Assert.Equal(absent.Reference, Assert.Single(runner.Pulls));
            Assert.Equal(absent.Reference, stack.Services.Single(service => service.ServiceName == "simulator").Image);
            Assert.Equal(5, result.Images.Count);
            Assert.All(stack.Services, service => Assert.Equal("linux/amd64", service.Platform));
            Assert.All(result.Images.Where(image => image.Service != "transfer-base"), image => Assert.DoesNotContain("@sha256:", image.Reference));
            Assert.Equal(mismatch ? "sha256:other" : "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                result.Images.Single(image => image.Service == "crane").PlatformDigest);
            Assert.DoesNotContain(runner.Calls, arguments => arguments.Contains("RegistryConfig", StringComparer.Ordinal));
            Assert.Contains("platform:", stack.RenderYaml());
            Assert.False(stack.PullMissingImages);
            await File.AppendAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), "# changed after inspection\n");
            Assert.Throws<InvalidDataException>(() => stack.RenderYaml());
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("RUN echo changed\n")]
    [InlineData("FROM mcr.microsoft.com/dotnet/runtime:latest\n")]
    [InlineData("# modified byte\n")]
    public async Task PreparedModeRejectsChangedPublishedDockerfileBeforePull(string appended)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-recipe-");
        try
        {
            var stack = new ComposeSimulationStack("fixed-recipe", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var fixedImage in FixedMatchDocker.FixedImages.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, fixedImage.Service, fixedImage.Service, fixedImage.Reference,
                    isOwner: fixedImage.Service == "cm4-sim");
            var path = Path.Combine(temporary.FullName, "Dockerfile");
            await File.WriteAllTextAsync(path, FixedTransferDockerfile + appended);
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null, buildContext: temporary.FullName);
            var runner = new FixedImageRunner(false, false, false, allPresent: true);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner, CancellationToken.None, prepareMissing: true));
            Assert.Contains("Dockerfile differs", error.Message);
            Assert.Empty(runner.Pulls);
            // The no-opt-in path retains its existing first-FROM preflight.
            var ordinary = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner, CancellationToken.None);
            Assert.Equal(5, ordinary.Images.Count);
            Assert.All(stack.Services, service => Assert.Null(service.Platform));
            Assert.Empty(runner.Pulls);
            Assert.DoesNotContain("platform:", stack.RenderYaml());
        }
        finally { temporary.Delete(recursive: true); }
    }

    private sealed class FixedImageRunner(bool mismatch, bool pullFailure, bool wrongDefaultPlatform, bool allPresent = false, bool missingCm4 = false,
        string changeAfterFirstPull = "stable", bool standardMatchImages = false, bool missingSimulator = true,
        string pullOutput = "", string pullError = "", bool failPostPullInspection = false,
        IReadOnlyList<FixedMatchDocker.FixedImage>? customImages = null,
        string registryInfo = "{\"Mirrors\":[],\"IndexConfigs\":{},\"InsecureRegistryCIDRs\":[\"127.0.0.0/8\"]}",
        bool wrongTransferBaseDigest = false) : IComposeCommandRunner
    {
        private IReadOnlyList<FixedMatchDocker.FixedImage> Images => customImages ?? (standardMatchImages
            ? FixedMatchDocker.StandardMatchImages
            : FixedMatchDocker.FixedImages);
        public List<string> Pulls { get; } = [];
        public List<string[]> Calls { get; } = [];
        public async Task<(int, string, string)> Run(string[] args)
        {
            var result = await RunAsync("mock", ["--context", FixedMatchDocker.DockerContext, .. args], CancellationToken.None);
            return (result.ExitCode, result.StandardOutput, result.StandardError);
        }

        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            ComposeCommandResult Result(int exit, string output = "", string error = "") => new(exit, output, error);
            var reference = arguments[^1];
            Calls.Add(arguments.ToArray());
            if (arguments.Contains("info"))
                return Task.FromResult(reference.Contains("RegistryConfig")
                    ? Result(0, registryInfo)
                    : Result(0, "engine-id|linux|amd64|29.9.1|Docker Desktop"));
            if (arguments.Contains("pull"))
            {
                Pulls.Add(reference);
                return Task.FromResult(pullFailure ? Result(1, error: "synthetic failure") : Result(0, output: pullOutput, error: pullError));
            }
            if (failPostPullInspection && Pulls.Count > 0 && arguments.Contains("image") && reference == Pulls[0])
                return Task.FromResult(Result(1, error: "Authorization: Bearer do-not-log-this"));
            var image = Images.Single(item => item.Reference == reference || item.PinnedReference == reference ||
                item.PinnedReference.Contains('@') && item.PlatformReference == reference);
            var afterFirstPull = Pulls.Count == 1;
            if (afterFirstPull && changeAfterFirstPull == "inspection-failed" && image.Service == "crane")
                return Task.FromResult(Result(1, error: "synthetic inspection failure"));
            var appeared = afterFirstPull && (
                changeAfterFirstPull == "tag-appeared" && image.Service == "simulator" && reference == image.Reference ||
                changeAfterFirstPull == "reference-appeared" && image.Service == "cm4-sim" && reference == image.PinnedReference);
            if ((!allPresent && (missingSimulator && image.Service == "simulator" || missingCm4 && image.Service == "cm4-sim") &&
                !Pulls.Contains(reference) && !appeared) ||
                (afterFirstPull && changeAfterFirstPull == "cached-disappeared" && image.Service == "crane") ||
                (afterFirstPull && changeAfterFirstPull == "cm4-tag-disappeared" && image.Service == "cm4-sim" && reference == image.Reference))
                return Task.FromResult(Result(1, error: $"Error response from daemon: No such image: {reference}"));
            const string configuredDigest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
            var digest = wrongTransferBaseDigest && image.Service == "transfer-base" ? "sha256:other"
                : mismatch && image.Service == "crane" ? "sha256:other"
                : string.IsNullOrWhiteSpace(image.PlatformDigest) ? configuredDigest : image.PlatformDigest;
            var architecture = wrongDefaultPlatform && image.Service == "crane" && !arguments.Contains("--platform") ? "arm64" : "amd64";
            var repoDigests = image.PinnedReference.Contains('@')
                ? $"[\"{image.PinnedReference}\",\"{image.PlatformReference}\"]"
                : $"[\"{image.Reference[..image.Reference.LastIndexOf(':')]}@{configuredDigest}\"]";
            var imageJson = $"{{\"Id\":\"image-id\",\"RepoDigests\":{repoDigests},\"Os\":\"linux\",\"Architecture\":\"{architecture}\",\"Descriptor\":{{\"digest\":\"{digest}\"}}}}";
            return Task.FromResult(Result(0, imageJson));
        }
        public IAsyncDisposable StartLogs(string executable, IReadOnlyList<string> arguments, Action<string> writeLine) =>
            throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtoPreflightRejectsModifiedSourceOrExistingFileBeforeFetch(bool wrongSource)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-proto-guard-");
        try
        {
            var root = temporary.FullName;
            async Task Git(params string[] arguments)
            {
                var info = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false };
                foreach (var argument in arguments) info.ArgumentList.Add(argument);
                using var process = System.Diagnostics.Process.Start(info)!;
                await process.WaitForExitAsync();
                Assert.Equal(0, process.ExitCode);
            }
            await Git("init", "--quiet");
            const string gc = "SslProto/src/external/ssl-game-controller";
            const string sim = "SslProto/src/external/ssl-simulation-protocol";
            var source = wrongSource ? "https://example.invalid/wrong" : "https://github.com/RoboCup-SSL/ssl-game-controller";
            await File.WriteAllTextAsync(Path.Combine(root, ".gitmodules"),
                $"[submodule \"{gc}\"]\n\tpath = {gc}\n\turl = {source}\n[submodule \"{sim}\"]\n\tpath = {sim}\n\turl = https://github.com/RoboCup-SSL/ssl-simulation-protocol\n");
            await Git("add", ".gitmodules");
            await Git("update-index", "--add", "--cacheinfo", $"160000,9b0765fe7a07a55124f6ee957d4559348462d227,{gc}");
            await Git("update-index", "--add", "--cacheinfo", $"160000,1e719a8d410cc84847ec69104da44fed13738291,{sim}");
            await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "--quiet", "-m", "fixture");
            var existing = Path.Combine(root, gc, "user-file");
            Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
            await File.WriteAllTextAsync(existing, "preserve");
            var fetches = 0;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Launcher.PrepareAndValidateProtoSubmodulesAsync(root, prepareMissing: true,
                    fetchMissing: (_, _, _) => { fetches++; throw new IOException("unexpected fetch"); }));
            Assert.Contains(wrongSource ? "Unexpected official Proto URL" : "Existing Proto data", error.Message);
            Assert.Equal(0, fetches);
            Assert.Equal("preserve", await File.ReadAllTextAsync(existing));
        }
        finally { temporary.Delete(recursive: true); }
    }

}
