using Duck.Testing.AppHost;

namespace Tracker.Tests;

public sealed class FixedInputPreparationTests
{
    [Fact]
    public void WindowsMatchPlanAndAppHostShareTheExistingBlueAndAutoRefPins()
    {
        var pins = MatchInputPreparation.WindowsFixedImagePins;
        var appHostPins = WindowsDevelopmentMatchInputs.FixedImages;

        var blue = Assert.Single(pins, image => image.Service == "tigers-blue");
        Assert.Equal("tigersmannheim/sumatra:latest", blue.Reference);
        Assert.Equal("tigersmannheim/sumatra@sha256:9ad3f65410f1c33b5b00400390dd3fb85c35ba6d76500fa68b4d51b4c3cd90c1", blue.PinnedReference);
        Assert.Equal("sha256:0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c", blue.PlatformDigest);

        var autoRef = Assert.Single(pins, image => image.Service == "autoref-tigers");
        Assert.Equal("tigersmannheim/auto-referee:latest", autoRef.Reference);
        Assert.Equal("tigersmannheim/auto-referee@sha256:e3571a2c10218522483d25261426681dd75a734f66c0c85877fec61481a158a3", autoRef.PinnedReference);
        Assert.Equal("sha256:96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d", autoRef.PlatformDigest);

        Assert.Equal(pins.Count, appHostPins.Count);
        Assert.Equal(pins.Select(image => (image.Service, image.Reference, image.PinnedReference, image.PlatformDigest)),
            appHostPins.Select(image => (image.Service, image.Reference, image.PinnedReference, image.PlatformDigest)));
        Assert.Equal(7, pins.Count);
    }

    [Fact]
    public async Task WindowsPreflightKeepsTheExistingFiveInputsWhenParticipantsAreNotRegistered()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-windows-five-inputs-");
        try
        {
            var stack = new ComposeSimulationStack("windows-five-inputs", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var image in WindowsDevelopmentMatchInputs.FixedImages.Where(image =>
                         image.Service is not ("transfer-base" or "tigers-blue" or "autoref-tigers")))
                stack.AddService(builder, image.Service, image.Service, image.Reference,
                    isOwner: image.Service == "cm4-sim");
            await File.WriteAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), FixedTransferDockerfile);
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null,
                buildContext: temporary.FullName);

            var runner = new FixedImageRunner(false, false, false, allPresent: true);
            var result = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None, prepareMissing: true);

            Assert.Equal(5, stack.Services.Count);
            Assert.Equal(7, result.Images.Count);
            Assert.Empty(runner.Pulls);
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task DirectAndStandardPlansUseTheirOwnCranePinsAndOnlyNeededBuilders()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-plan-");
        try
        {
            _ = CreateSourceAndOutputPair(root.FullName, Path.Combine(root.FullName, "seed"));
            var autoRefSources = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent");
            Directory.CreateDirectory(autoRefSources);
            await File.WriteAllTextAsync(Path.Combine(autoRefSources, "AutoRefGameLogAgent.java"), "class AutoRefGameLogAgent {}\n");
            var references = new List<string>();
            async Task<(int ExitCode, string Stdout, string Stderr)> Missing(string executable, IReadOnlyList<string> arguments)
            {
                references.Add(arguments[^1]);
                return (1, "", "Error response from daemon: No such image");
            }

            var standard = await MatchInputPreparation.BuildReadOnlyPlanAsync(root.FullName,
                Path.Combine(root.FullName, "standard"), includeAutoRefAgent: false,
                directMatchMode: false, includeWindowsImages: false, run: Missing);
            Assert.Contains(MatchInputPreparation.StandardCraneBuilderImage, references);
            Assert.DoesNotContain(MatchInputPreparation.MatchCraneBuilderImage, references);
            Assert.DoesNotContain(MatchInputPreparation.SumatraBuilderImage, references);

            references.Clear();
            var direct = await MatchInputPreparation.BuildReadOnlyPlanAsync(root.FullName,
                Path.Combine(root.FullName, "direct"), includeAutoRefAgent: true,
                directMatchMode: true, includeWindowsImages: false, run: Missing);
            Assert.Contains(MatchInputPreparation.MatchCraneBuilderImage, references);
            Assert.Contains(MatchInputPreparation.SumatraBuilderImage, references);
            Assert.DoesNotContain(MatchInputPreparation.StandardCraneBuilderImage, references);
            Assert.NotEqual(MatchInputPreparation.StandardCraneBuilderPlatformDigest,
                MatchInputPreparation.MatchCraneBuilderPlatformDigest);
            Assert.Contains("@sha256:", MatchInputPreparation.SumatraBuilderImage, StringComparison.Ordinal);
            Assert.DoesNotContain("latest", MatchInputPreparation.SumatraBuilderImage, StringComparison.Ordinal);
            Assert.Equal("sha256:0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c",
                MatchInputPreparation.SumatraBuilderPlatformDigest);
            Assert.Contains("generate AutoRef game-log agent", Assert.Single(direct.FetchTargets.Where(x => x.Contains("AutoRef game-log agent", StringComparison.Ordinal))));
            Assert.DoesNotContain(standard.FetchTargets, target => target.Contains("AutoRef", StringComparison.Ordinal));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task DirectPlanSelectsOnlyTheAutoRefBuilderWhenItsPairAloneIsMissing()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-selective-plan-");
        try
        {
            var output = Path.Combine(root.FullName, "out");
            var helper = WritePreparedHelper(root.FullName, output);
            WriteHelperManifest(helper);
            var java = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent");
            Directory.CreateDirectory(java);
            await File.WriteAllTextAsync(Path.Combine(java, "AutoRefGameLogAgent.java"), "class AutoRefGameLogAgent {}\n");
            var references = new List<string>();
            Task<(int ExitCode, string Stdout, string Stderr)> Missing(string executable, IReadOnlyList<string> arguments)
            {
                references.Add(arguments[^1]);
                return Task.FromResult((1, "", "Error response from daemon: No such image"));
            }

            var plan = await MatchInputPreparation.BuildReadOnlyPlanAsync(root.FullName, output,
                includeAutoRefAgent: true, directMatchMode: true, includeWindowsImages: false, run: Missing);

            Assert.Equal(new[] { MatchInputPreparation.SumatraBuilderImage }, references);
            Assert.Single(plan.MissingInputs);
            Assert.Contains("AutoRef game-log agent", plan.MissingInputs[0], StringComparison.Ordinal);
            Assert.Empty(plan.MissingRuntimeImagePins);
            Assert.Equal(new[] { MatchInputPreparation.SumatraBuilderImage }, plan.MissingBuilderImagePins);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task DirectPreparationWithCurrentCm4AndMissingJarUsesOnlyThePinnedSumatraGenerator()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-selective-execution-");
        try
        {
            var output = Path.Combine(root.FullName, "out");
            var helper = WritePreparedHelper(root.FullName, output);
            var java = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent");
            Directory.CreateDirectory(java);
            await File.WriteAllTextAsync(Path.Combine(java, "AutoRefGameLogAgent.java"), "class AutoRefGameLogAgent {}\n");
            var imageInspections = new List<string>();
            var generators = new List<string>();
            async Task<(int ExitCode, string Stdout, string Stderr)> Run(string executable, IReadOnlyList<string> arguments)
            {
                if (arguments.Contains("image"))
                {
                    var image = arguments[^1];
                    imageInspections.Add(image);
                    Assert.Equal(MatchInputPreparation.SumatraBuilderImage, image);
                    return (0, $"sha256:sumatra|linux|amd64|{MatchInputPreparation.SumatraBuilderPlatformDigest}|[\"{MatchInputPreparation.SumatraBuilderImage}\"]", "");
                }
                if (arguments.Contains("run"))
                {
                    var entrypoint = Array.IndexOf(arguments.ToArray(), "--entrypoint");
                    var image = arguments[entrypoint + 2];
                    generators.Add(image);
                    Assert.Equal(MatchInputPreparation.SumatraBuilderImage, image);
                    var volume = arguments.SkipWhile(item => item != "--volume").Skip(1)
                        .First(item => item.EndsWith(":/out:rw", StringComparison.Ordinal));
                    var stage = volume[..^":/out:rw".Length];
                    var jar = Path.Combine(stage, "autoref-game-log-agent.jar");
                    await File.WriteAllTextAsync(jar, "generated-agent");
                    var comparison = Path.Combine(stage, "autoref-game-log-agent.jar.sha256");
                    await File.WriteAllLinesAsync(comparison,
                    [
                        $"{Hash(jar)}  /out/autoref-game-log-agent.jar",
                        $"{Hash(Path.Combine(java, "AutoRefGameLogAgent.java"))}  AutoRefGameLogAgent.java",
                    ]);
                    return (0, "", "");
                }
                throw new InvalidOperationException("Only the fixed Sumatra image inspection and generator are expected.");
            }

            _ = await MatchInputPreparation.BuildReadOnlyPlanAsync(root.FullName, output,
                includeAutoRefAgent: true, directMatchMode: true, includeWindowsImages: false, run: Run);
            await MatchInputPreparation.PrepareAsync(root.FullName, output, includeAutoRefAgent: true,
                allowFetch: false, run: Run, confirmFetch: _ => Task.FromResult(true), directMatchMode: true);

            Assert.Equal(3, imageInspections.Count);
            Assert.Single(generators);
            Assert.All(imageInspections, image => Assert.Equal(MatchInputPreparation.SumatraBuilderImage, image));
            Assert.Equal(MatchInputPreparation.SumatraBuilderImage, Assert.Single(generators));
            Assert.True(MatchInputPreparation.Verify(helper));
            Assert.Empty(MatchInputPreparation.Inspect(root.FullName, output, includeAutoRefAgent: true).Missing);
            Assert.DoesNotContain(MatchInputPreparation.MatchCraneBuilderImage, imageInspections);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task DirectPreparationRechecksEffectiveEngineAfterConsentBeforeAnyPullOrGeneration()
    {
        var root = Directory.CreateTempSubdirectory("duck-direct-effective-engine-drift-");
        try
        {
            _ = CreateSourceAndOutputPair(root.FullName, Path.Combine(root.FullName, "seed"));
            var java = Path.Combine(root.FullName, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent");
            Directory.CreateDirectory(java);
            await File.WriteAllTextAsync(Path.Combine(java, "AutoRefGameLogAgent.java"), "class AutoRefGameLogAgent {}\n");
            var output = Path.Combine(root.FullName, "out");
            var engine = "approved-engine";
            var confirmed = false;
            var preparations = new List<string[]>();
            Task<(int ExitCode, string Stdout, string Stderr)> Run(string _, IReadOnlyList<string> arguments)
            {
                var args = arguments.ToArray();
                if (args.Contains("pull") || args.Contains("run")) preparations.Add(args);
                if (args.SequenceEqual(["context", "show"])) return Task.FromResult((0, "desktop-linux\n", ""));
                if (args.SequenceEqual(["--context", "desktop-linux", "info", "--format", "{{.ID}}"]))
                    return Task.FromResult((0, "approved-engine\n", ""));
                if (args.SequenceEqual(["info", "--format", "{{.ID}}"]))
                    return Task.FromResult((0, engine + "\n", ""));
                if (args.Contains("image")) return Task.FromResult((1, "", "Error response from daemon: No such image"));
                if (args.Contains("{{json .RegistryConfig}}", StringComparer.Ordinal))
                    return Task.FromResult((0, "{\"Mirrors\":null,\"IndexConfigs\":null,\"InsecureRegistryCIDRs\":null}", ""));
                if (args.Contains("pull") || args.Contains("run")) return Task.FromResult((0, "", ""));
                return Task.FromResult((0, "", ""));
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => MatchInputPreparation.PrepareAsync(
                root.FullName, output, includeAutoRefAgent: true, allowFetch: false, run: Run,
                confirmFetch: _ =>
                {
                    confirmed = true;
                    engine = "changed-effective-engine";
                    return Task.FromResult(true);
                }, directMatchMode: true,
                dockerTarget: new MatchInputPreparation.DockerTarget("docker", "desktop-linux", "approved-engine")));

            Assert.True(confirmed);
            Assert.Contains("effective", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(preparations);
            Assert.False(Directory.Exists(output));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task BuilderPlanAndExecutionAcceptTheSamePinnedPlatformDigestAndRejectMismatch()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-builder-digest-");
        try
        {
            _ = CreateSourceAndOutputPair(root.FullName, Path.Combine(root.FullName, "seed"));
            var output = Path.Combine(root.FullName, "out");
            var crane = MatchInputPreparation.StandardCraneBuilderImage;
            var platformSpecificRepoDigest = crane[..crane.LastIndexOf('@')] + "@" + MatchInputPreparation.StandardCraneBuilderPlatformDigest;
            var correctInspection = $"sha256:crane|linux|amd64|{MatchInputPreparation.StandardCraneBuilderPlatformDigest}|[\"{platformSpecificRepoDigest}\"]";
            Task<(int ExitCode, string Stdout, string Stderr)> Correct(string _, IReadOnlyList<string> __) =>
                Task.FromResult((0, correctInspection, ""));
            var plan = await MatchInputPreparation.BuildReadOnlyPlanAsync(root.FullName, output,
                includeAutoRefAgent: false, directMatchMode: false, includeWindowsImages: false, run: Correct);
            Assert.Empty(plan.MissingBuilderImagePins);

            var generatorRuns = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Execute(string _, IReadOnlyList<string> arguments)
            {
                if (arguments.Contains("run"))
                {
                    generatorRuns++;
                    var volume = arguments.SkipWhile(item => item != "--volume").Skip(1).First(item => item.EndsWith(":/out:rw", StringComparison.Ordinal));
                    var pair = CreateSourceAndOutputPair(root.FullName, volume[..^":/out:rw".Length]);
                    WriteHelperManifest(pair);
                }
                return (0, correctInspection, "");
            }
            await MatchInputPreparation.PrepareAsync(root.FullName, output, includeAutoRefAgent: false,
                allowFetch: false, run: Execute, confirmFetch: _ => Task.FromResult(true), directMatchMode: false);
            Assert.Equal(1, generatorRuns);

            var mismatch = $"sha256:crane|linux|amd64|sha256:wrong|[\"{platformSpecificRepoDigest}\"]";
            Task<(int ExitCode, string Stdout, string Stderr)> Wrong(string _, IReadOnlyList<string> __) =>
                Task.FromResult((0, mismatch, ""));
            await Assert.ThrowsAsync<InvalidDataException>(() => MatchInputPreparation.BuildReadOnlyPlanAsync(root.FullName,
                output + "-missing", includeAutoRefAgent: false, directMatchMode: false, includeWindowsImages: false, run: Wrong));
            var missingOutput = output + "-mismatch-execution";
            await Assert.ThrowsAsync<InvalidDataException>(() => MatchInputPreparation.PrepareAsync(root.FullName, missingOutput,
                includeAutoRefAgent: false, allowFetch: false, run: Wrong, directMatchMode: false));
            Assert.False(Directory.Exists(missingOutput));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task WindowsPlanAndPreparationUseTheSameFixedImageInspectionAndGenerateNormalOutput()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-shared-image-plan-");
        try
        {
            var output = Path.Combine(root.FullName, "out");
            _ = CreateSourceAndOutputPair(root.FullName, Path.Combine(root.FullName, "seed"));
            var inspected = new List<string>();
            var fixedImages = MatchInputPreparation.WindowsFixedImagePins;
            Task<(int ExitCode, string Stdout, string Stderr)> Run(string _, IReadOnlyList<string> arguments)
            {
                if (arguments.Contains("image"))
                {
                    var reference = arguments[^1];
                    inspected.Add(reference);
                    var pin = fixedImages.FirstOrDefault(image => image.PinnedReference == reference || image.Reference == reference)
                        ?? throw new InvalidOperationException($"Unexpected fixed image reference: {reference}");
                    return Task.FromResult((0,
                        $"sha256:image|linux|amd64|{pin.PlatformDigest}|[\"{pin.PinnedReference}\"]", ""));
                }
                if (arguments.Contains("run"))
                {
                    var volume = arguments.SkipWhile(item => item != "--volume").Skip(1)
                        .First(item => item.EndsWith(":/out:rw", StringComparison.Ordinal));
                    var pair = CreateSourceAndOutputPair(root.FullName, volume[..^":/out:rw".Length]);
                    WriteHelperManifest(pair);
                    return Task.FromResult((0, "", ""));
                }
                throw new InvalidOperationException("No pull is expected for the already pinned builder images.");
            }

            var readOnly = await MatchInputPreparation.BuildReadOnlyPlanAsync(root.FullName, output,
                includeAutoRefAgent: false, directMatchMode: false, includeWindowsImages: true, run: Run);
            var plannedInspections = inspected.ToArray();
            Assert.NotEmpty(plannedInspections);
            Assert.Equal(7, readOnly.FixedRuntimeImagePins.Count);
            Assert.Contains(MatchInputPreparation.WindowsFixedImagePins.Single(image => image.Service == "tigers-blue").PinnedReference,
                plannedInspections);
            Assert.Contains(MatchInputPreparation.WindowsFixedImagePins.Single(image => image.Service == "autoref-tigers").PinnedReference,
                plannedInspections);

            await MatchInputPreparation.PrepareAsync(root.FullName, output, includeAutoRefAgent: false,
                allowFetch: true, run: Run, directMatchMode: false, includeWindowsImages: true,
                approvedPlanFingerprint: MatchInputPreparation.Fingerprint(readOnly));

            Assert.Equal(plannedInspections, inspected.Take(plannedInspections.Length));
            Assert.Equal(7, MatchInputPreparation.WindowsFixedImagePins.Count);
            Assert.Contains(MatchInputPreparation.WindowsFixedImagePins.Single(image => image.Service == "tigers-blue").PinnedReference, inspected);
            Assert.Contains(MatchInputPreparation.WindowsFixedImagePins.Single(image => image.Service == "autoref-tigers").PinnedReference, inspected);
            Assert.Empty(MatchInputPreparation.Inspect(root.FullName, output, includeAutoRefAgent: false).Missing);
            Assert.True(File.Exists(Path.Combine(output, "cm4-transport-control")));
            Assert.True(File.Exists(Path.Combine(output, "cm4-transport-control.sha256")));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void MatchPreparationReusesOnlyCurrentArtifactAndComparisonPairs()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-inputs-");
        try
        {
            var output = Path.Combine(root.FullName, "out");
            var pair = WritePreparedHelper(root.FullName, output);
            var ready = MatchInputPreparation.Inspect(root.FullName, output, includeAutoRefAgent: false);
            var reused = Assert.Single(ready.Ready);
            Assert.Equal(pair.Name, reused.Name);
            Assert.Equal(pair.ArtifactPath, reused.ArtifactPath);
            Assert.Equal(pair.ComparisonPath, reused.ComparisonPath);
            Assert.Empty(ready.Missing);

            File.Delete(pair.ComparisonPath);
            Assert.Throws<InvalidDataException>(() => MatchInputPreparation.Inspect(root.FullName, output, includeAutoRefAgent: false));
            Assert.Equal("verified-helper", File.ReadAllText(pair.ArtifactPath));

            WriteHelperManifest(pair);
            File.AppendAllText(Path.Combine(pair.SourcePath, "transport_core.c"), "stale");
            Assert.Throws<InvalidDataException>(() => MatchInputPreparation.Inspect(root.FullName, output, includeAutoRefAgent: false));
            Assert.Equal("verified-helper", File.ReadAllText(pair.ArtifactPath));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task MatchPreparationStagesAndVerifiesBeforePlacingGeneratedInputs()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-inputs-");
        try
        {
            var output = Path.Combine(root.FullName, "out");
            _ = CreateSourceAndOutputPair(root.FullName, Path.Combine(root.FullName, "seed"));
            var runs = new List<string[]>();
            async Task<(int ExitCode, string Stdout, string Stderr)> Run(string executable, IReadOnlyList<string> arguments)
            {
                runs.Add(arguments.ToArray());
                if (arguments.Contains("image")) return (0,
                    $"sha256:crane|linux|amd64|{MatchInputPreparation.CraneBuilderPlatformDigest}|[\"{MatchInputPreparation.CraneBuilderImage}\"]", "");
                if (arguments.Contains("run"))
                {
                    var volume = arguments.SkipWhile(item => item != "--volume").Skip(1).First(item => item.EndsWith(":/out:rw", StringComparison.Ordinal));
                    var stage = volume[..^":/out:rw".Length];
                    var pair = CreateSourceAndOutputPair(root.FullName, stage);
                    WriteHelperManifest(pair);
                    Assert.True(MatchInputPreparation.ValidateGenerated(root.FullName, stage, includeAutoRefAgent: false),
                        $"Fake generator did not produce a valid helper pair. args={string.Join(" | ", arguments)}; manifest={File.ReadAllText(pair.ComparisonPath)}");
                    return (0, "", "");
                }
                throw new InvalidOperationException($"Unexpected fake command: {string.Join(' ', arguments)}");
            }

            await MatchInputPreparation.PrepareAsync(root.FullName, output, includeAutoRefAgent: false, allowFetch: false,
                run: Run, confirmFetch: _ => Task.FromResult(true));

            var result = MatchInputPreparation.Inspect(root.FullName, output, includeAutoRefAgent: false);
            Assert.Empty(result.Missing);
            Assert.Single(result.Ready);
            Assert.Contains(runs, args => args.Contains("run"));
            Assert.DoesNotContain(runs, args => args.Contains("pull"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task ParallelPreparationForTheSameOutputCannotGenerateTwice()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-lock-");
        try
        {
            var output = Path.Combine(root.FullName, "out");
            _ = CreateSourceAndOutputPair(root.FullName, Path.Combine(root.FullName, "seed"));
            var enteredInspection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseInspection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var generatorRuns = 0;
            async Task<(int ExitCode, string Stdout, string Stderr)> Run(string executable, IReadOnlyList<string> arguments)
            {
                if (arguments.Contains("image"))
                {
                    enteredInspection.TrySetResult();
                    await releaseInspection.Task;
                    return (0, $"sha256:crane|linux|amd64|{MatchInputPreparation.CraneBuilderPlatformDigest}|[\"{MatchInputPreparation.CraneBuilderImage}\"]", "");
                }
                if (arguments.Contains("run"))
                {
                    generatorRuns++;
                    var volume = arguments.SkipWhile(item => item != "--volume").Skip(1)
                        .First(item => item.EndsWith(":/out:rw", StringComparison.Ordinal));
                    var pair = CreateSourceAndOutputPair(root.FullName, volume[..^":/out:rw".Length]);
                    WriteHelperManifest(pair);
                    return (0, "", "");
                }
                throw new InvalidOperationException("Unexpected command during parallel preparation test.");
            }

            var first = MatchInputPreparation.PrepareAsync(root.FullName, output, includeAutoRefAgent: false,
                allowFetch: false, run: Run, confirmFetch: _ => Task.FromResult(true));
            await enteredInspection.Task;
            var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => MatchInputPreparation.PrepareAsync(
                root.FullName, output, includeAutoRefAgent: false, allowFetch: false,
                run: (_, _) => throw new InvalidOperationException("The second generator must not run.")));
            Assert.Contains("already running", conflict.Message, StringComparison.Ordinal);
            releaseInspection.TrySetResult();
            await first;
            Assert.Equal(1, generatorRuns);
            Assert.Empty(MatchInputPreparation.Inspect(root.FullName, output, includeAutoRefAgent: false).Missing);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task MatchPreparationRefusalAndGenerationFailureLeaveNoPartialOutput()
    {
        var root = Directory.CreateTempSubdirectory("duck-match-inputs-");
        try
        {
            var output = Path.Combine(root.FullName, "out");
            _ = CreateSourceAndOutputPair(root.FullName, Path.Combine(root.FullName, "seed"));
            var commands = new List<string[]>();
            async Task<(int ExitCode, string Stdout, string Stderr)> MissingImage(string executable, IReadOnlyList<string> arguments)
            {
                commands.Add(arguments.ToArray());
                return (1, "", "Error response from daemon: No such image");
            }
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => MatchInputPreparation.PrepareAsync(
                root.FullName, output, includeAutoRefAgent: false, allowFetch: false, run: MissingImage,
                confirmFetch: _ => Task.FromResult(false)));
            Assert.Contains("was not approved", refused.Message);
            Assert.DoesNotContain(commands, args => args.Contains("pull") || args.Contains("run"));
            Assert.False(Directory.Exists(output));

            commands.Clear();
            async Task<(int ExitCode, string Stdout, string Stderr)> CachedImage(string executable, IReadOnlyList<string> arguments)
            {
                commands.Add(arguments.ToArray());
                return (0, $"sha256:crane|linux|amd64|{MatchInputPreparation.StandardCraneBuilderPlatformDigest}|[\"{MatchInputPreparation.StandardCraneBuilderImage}\"]", "");
            }
            var cachedRefused = await Assert.ThrowsAsync<InvalidOperationException>(() => MatchInputPreparation.PrepareAsync(
                root.FullName, output, includeAutoRefAgent: false, allowFetch: false, run: CachedImage,
                confirmFetch: _ => Task.FromResult(false)));
            Assert.Contains("was not approved", cachedRefused.Message);
            Assert.DoesNotContain(commands, args => args.Contains("pull") || args.Contains("run"));
            Assert.False(Directory.Exists(output));

            commands.Clear();
            async Task<(int ExitCode, string Stdout, string Stderr)> FailGenerator(string executable, IReadOnlyList<string> arguments)
            {
                commands.Add(arguments.ToArray());
                return arguments.Contains("image")
                    ? (0, $"sha256:crane|linux|amd64|{MatchInputPreparation.CraneBuilderPlatformDigest}|[\"{MatchInputPreparation.CraneBuilderImage}\"]", "")
                    : (1, "", "compiler unavailable");
            }
            var generationFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => MatchInputPreparation.PrepareAsync(
                root.FullName, output, includeAutoRefAgent: false, allowFetch: false, run: FailGenerator,
                confirmFetch: _ => Task.FromResult(true)));
            Assert.Contains(Path.Combine(output, "cm4-transport-control.sha256"), generationFailure.Message);
            Assert.False(Directory.Exists(output));
            Assert.DoesNotContain(commands, args => args.Contains("pull"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task FixedBuilderConsentRequiresExactInteractiveFetch()
    {
        var target = new[] { "ghcr.io/ibis-ssl/crane@sha256:fixed -> Docker context 'desktop-linux'" };
        var output = new List<string>();
        var redirected = await MatchInputPreparation.ConfirmFetchAsync(target, () => true,
            () => throw new InvalidOperationException("must not read redirected input"), output.Add, _ => { });
        Assert.False(redirected);
        Assert.Contains(output, line => line.Contains("ghcr.io/ibis-ssl/crane@sha256:fixed", StringComparison.Ordinal));
        Assert.False(await MatchInputPreparation.ConfirmFetchAsync(target, () => false, () => "no", _ => { }, _ => { }));
        Assert.True(await MatchInputPreparation.ConfirmFetchAsync(target, () => false, () => "FETCH", _ => { }, _ => { }));
    }

    private static MatchInputPreparation.AssetPair WritePreparedHelper(string root, string output)
    {
        var pair = CreateSourceAndOutputPair(root, output);
        WriteHelperManifest(pair);
        return pair;
    }

    private static MatchInputPreparation.AssetPair CreateSourceAndOutputPair(string root, string output)
    {
        var source = Path.Combine(root, "native", "cm4-transport");
        Directory.CreateDirectory(source);
        var files = new[]
        {
            "control_main_posix.c", "transport_control_frontend.c", "transport_control_frontend.h",
            "transport_core.c", "transport_core.h", "transport_path_policy.c", "transport_path_policy.h",
            "transport_server_posix.c", "transport_server_posix.h",
        };
        foreach (var name in files)
            if (!File.Exists(Path.Combine(source, name))) File.WriteAllText(Path.Combine(source, name), name);
        Directory.CreateDirectory(output);
        var artifact = Path.Combine(output, "cm4-transport-control");
        if (!File.Exists(artifact)) File.WriteAllText(artifact, "verified-helper");
        return new("CM4 Linux helper", artifact, artifact + ".sha256", source, files);
    }

    private static void WriteHelperManifest(MatchInputPreparation.AssetPair pair)
    {
        var lines = new List<string> { $"{Hash(pair.ArtifactPath)}  /out/cm4-transport-control" };
        lines.AddRange(pair.SourceFiles.Select(name => $"{Hash(Path.Combine(pair.SourcePath, name))}  native/cm4-transport/{name}"));
        File.WriteAllLines(pair.ComparisonPath, lines);
    }

    private static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    [Fact]
    public async Task ProtoPreparationConfirmationDisplaysPinnedPlanAndRejectsNonInteractiveEmptyAndEofInput()
    {
        var plan = new[] { new Launcher.ProtoPreparationTarget("ssl-game-controller",
            "9b0765fe7a07a55124f6ee957d4559348462d227", "https://github.com/RoboCup-SSL/ssl-game-controller",
            "/repo/.git/modules/game", "/repo/SslProto/src/external/game") };
        var output = new List<string>();
        var errors = new List<string>();
        var reads = 0;

        var redirected = await Launcher.ConfirmProtoPreparationAsync(plan, () => true,
            () => { reads++; return "FETCH"; }, output.Add, errors.Add);
        Assert.False(redirected);
        Assert.Equal(0, reads);
        Assert.Contains(output, line => line.Contains("9b0765fe7a07a55124f6ee957d4559348462d227", StringComparison.Ordinal));
        Assert.Contains(output, line => line.Contains("https://github.com/RoboCup-SSL/ssl-game-controller", StringComparison.Ordinal));
        Assert.Contains(output, line => line.Contains("/repo/.git/modules/game", StringComparison.Ordinal));
        Assert.Contains(output, line => line.Contains("/repo/SslProto/src/external/game", StringComparison.Ordinal));
        Assert.Contains(errors, line => line.Contains("non-interactive", StringComparison.Ordinal));

        var empty = await Launcher.ConfirmProtoPreparationAsync(plan, () => false,
            () => "", _ => { }, _ => { });
        var eof = await Launcher.ConfirmProtoPreparationAsync(plan, () => false,
            () => null, _ => { }, _ => { });
        Assert.False(empty);
        Assert.False(eof);
    }

    private const string FixedTransferDockerfile =
        "FROM mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3\n" +
        "WORKDIR /app\n" +
        "COPY Duck.Testing.DevelopmentUdpTransfer.dll Duck.Testing.DevelopmentUdpTransfer.deps.json Duck.Testing.DevelopmentUdpTransfer.runtimeconfig.json ./\n" +
        "ENTRYPOINT [\"dotnet\", \"Duck.Testing.DevelopmentUdpTransfer.dll\"]\n";

    [Fact]
    public void PrepareMissingRequiresExplicitMatch()
    {
        Assert.False(Launcher.Options.Parse(["--play-match"]).PrepareMissing);
        Assert.True(Launcher.Options.Parse(["--play-match", "--prepare-missing"]).PrepareMissing);
        Assert.Equal(45, Launcher.Options.Parse(["--play-match", "--prepare-missing"]).HalfSeconds);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--prepare-missing"]));
    }

    [Fact]
    public async Task MissingStoreIsVerifiedBeforePlacementAndExistingStoreIsNotReplaced()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-input-");
        try
        {
            var destination = Path.Combine(temporary.FullName, "module");
            var calls = 0;
            async Task Fetch(string path, string url, string commit)
            {
                calls++;
                Assert.Equal("https://example.invalid/fixture", url);
                Assert.Equal("fixed-commit", commit);
                Directory.CreateDirectory(path);
                await File.WriteAllTextAsync(Path.Combine(path, "marker"), "original");
            }
            async Task Verify(string path)
            {
                Assert.False(Directory.Exists(destination));
                Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(path, "marker")));
            }
            await Launcher.PrepareMissingProtoStoreAsync(destination, "https://example.invalid/fixture", "fixed-commit", Fetch, Verify);
            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(destination, "marker")));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Launcher.PrepareMissingProtoStoreAsync(destination, "https://example.invalid/fixture", "fixed-commit", Fetch, Verify));
            Assert.Equal(1, calls);
            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(destination, "marker")));
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task FailedOrUnverifiedStoreIsNotPlaced()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-input-");
        try
        {
            var destination = Path.Combine(temporary.FullName, "module");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Launcher.PrepareMissingProtoStoreAsync(destination, "https://example.invalid/fixture", "fixed-commit",
                    (_, _, _) => throw new IOException("synthetic fetch failure"), _ => Task.CompletedTask));
            Assert.False(Directory.Exists(destination));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Launcher.PrepareMissingProtoStoreAsync(destination, "https://example.invalid/fixture", "fixed-commit",
                    (stage, _, _) => { Directory.CreateDirectory(stage); return Task.CompletedTask; },
                    _ => throw new InvalidOperationException("synthetic missing object")));
            Assert.False(Directory.Exists(destination));
            Assert.Empty(Directory.EnumerateFileSystemEntries(temporary.FullName));
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task CachedTagsAndDigestsAreReusedAndOnlyMissingPinnedReferenceIsPulled()
    {
        var image = WindowsDevelopmentMatchInputs.FixedImages[0];
        var present = new HashSet<string>(StringComparer.Ordinal) { image.Reference, image.PinnedReference };
        var pulls = new List<string>();
        var verified = new List<string>();
        Task<bool> Exists(string reference) => Task.FromResult(present.Contains(reference));
        Task Verify(string reference) { verified.Add(reference); return Task.CompletedTask; }
        Task Pull(string reference) { pulls.Add(reference); present.Add(reference); return Task.CompletedTask; }

        Assert.Equal(image.PinnedReference, await WindowsDevelopmentMatchInputs.PrepareImageAsync(image, Exists, Verify, Pull));
        Assert.Empty(pulls);
        present.Clear();
        present.Add(image.PinnedReference);
        Assert.Equal(image.PinnedReference, await WindowsDevelopmentMatchInputs.PrepareImageAsync(image, Exists, Verify, Pull));
        Assert.Empty(pulls);
        present.Clear();
        Assert.Equal(image.PinnedReference, await WindowsDevelopmentMatchInputs.PrepareImageAsync(image, Exists, Verify, Pull));
        Assert.Equal(image.PinnedReference, Assert.Single(pulls));
        Assert.Equal(new[] { image.Reference, image.PinnedReference, image.PinnedReference, image.PinnedReference }, verified);
    }

    [Fact]
    public async Task PresentMismatchAndPullFailureStopWithoutFallback()
    {
        var image = WindowsDevelopmentMatchInputs.FixedImages[0];
        var pulled = false;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WindowsDevelopmentMatchInputs.PrepareImageAsync(image, _ => Task.FromResult(true),
                _ => throw new InvalidDataException("wrong digest"), _ => { pulled = true; return Task.CompletedTask; }));
        Assert.False(pulled);
        var verified = false;
        await Assert.ThrowsAsync<IOException>(() =>
            WindowsDevelopmentMatchInputs.PrepareImageAsync(image, _ => Task.FromResult(false),
                _ => { verified = true; return Task.CompletedTask; }, _ => throw new IOException("pull failure")));
        Assert.False(verified);
    }

    [Fact]
    public void FixedEvidenceRequiresRepositoryPlatformAndSelectedManifest()
    {
        var image = WindowsDevelopmentMatchInputs.FixedImages[0];
        var actual = new WindowsMatchImage(image.Service, image.Reference, "default-id", "linux/amd64",
            [image.PinnedReference], image.PlatformDigest, "platform-id");
        WindowsDevelopmentMatchInputs.VerifyFixedImage(image, actual);
        Assert.Throws<InvalidDataException>(() => WindowsDevelopmentMatchInputs.VerifyFixedImage(image, actual with { Platform = "linux/arm64" }));
        Assert.Throws<InvalidDataException>(() => WindowsDevelopmentMatchInputs.VerifyFixedImage(image, actual with { PlatformDigest = null }));
        Assert.Throws<InvalidDataException>(() => WindowsDevelopmentMatchInputs.VerifyFixedImage(image, actual with { PlatformDigest = "sha256:other" }));
        Assert.Throws<InvalidDataException>(() => WindowsDevelopmentMatchInputs.VerifyFixedImage(image, actual with { RepoDigests = ["other/repo@" + image.PinnedReference.Split('@')[1]] }));
    }

    [Fact]
    public void RegistryPreparationRejectsInsecureOrMirroredSources()
    {
        WindowsDevelopmentMatchInputs.VerifyOfficialRegistryConfiguration("""{"Mirrors":null,"IndexConfigs":{},"InsecureRegistryCIDRs":null}""");
        WindowsDevelopmentMatchInputs.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":[],"IndexConfigs":{"docker.io":{"Secure":true}},"InsecureRegistryCIDRs":["127.0.0.0/8","::1/128"]}
            """);
        Assert.Throws<InvalidOperationException>(() => WindowsDevelopmentMatchInputs.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":["https://example.invalid"],"IndexConfigs":{},"InsecureRegistryCIDRs":[]}
            """));
        Assert.Throws<InvalidOperationException>(() => WindowsDevelopmentMatchInputs.VerifyOfficialRegistryConfiguration("""
            {"Mirrors":[],"IndexConfigs":{"ghcr.io":{"Secure":false}},"InsecureRegistryCIDRs":[]}
            """));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task PreflightUsesOnlyPinnedMissingReferenceAndStopsOnMismatchOrFailure(bool mismatch, bool pullFailure, bool wrongDefaultPlatform = false)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-preflight-");
        try
        {
            var stack = new ComposeSimulationStack("fixed-preflight", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var fixedImage in WindowsDevelopmentMatchInputs.FixedImages.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, fixedImage.Service, fixedImage.Service, fixedImage.Reference,
                    isOwner: fixedImage.Service == "cm4-sim");
            await File.WriteAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), FixedTransferDockerfile);
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null, buildContext: temporary.FullName);

            var runner = new FixedImageRunner(mismatch, pullFailure, wrongDefaultPlatform);
            if (mismatch || pullFailure || wrongDefaultPlatform)
            {
                await Assert.ThrowsAnyAsync<Exception>(() => WindowsDevelopmentMatchInputs.ReadImagesAsync(stack,
                    "engine-id", runner, CancellationToken.None, prepareMissing: true));
                Assert.Equal(pullFailure ? 1 : 0, runner.Pulls.Count);
                return;
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => WindowsDevelopmentMatchInputs.ReadImagesAsync(stack,
                "engine-id", runner, CancellationToken.None, prepareMissing: true,
                approvedImagePins: new HashSet<string>(StringComparer.Ordinal)));
            Assert.Empty(runner.Pulls);

            await Assert.ThrowsAsync<InvalidOperationException>(() => WindowsDevelopmentMatchInputs.ReadImagesAsync(stack,
                "engine-id", runner, CancellationToken.None, prepareMissing: true, confirmMissing: _ => Task.FromResult(false)));
            Assert.Empty(runner.Pulls);

            var result = await WindowsDevelopmentMatchInputs.ReadImagesAsync(stack, "engine-id", runner,
                CancellationToken.None, prepareMissing: true);
            var absent = WindowsDevelopmentMatchInputs.FixedImages.Single(image => image.Service == "simulator");
            Assert.Equal(absent.PinnedReference, Assert.Single(runner.Pulls));
            Assert.Equal(absent.PinnedReference, stack.Services.Single(service => service.ServiceName == "simulator").Image);
            Assert.Equal(7, result.Images.Count);
            Assert.All(stack.Services, service => Assert.Equal("linux/amd64", service.Platform));
            Assert.All(result.Images, image => Assert.Contains("@sha256:", image.Reference));
            Assert.Contains("platform:", stack.RenderYaml());
            Assert.False(stack.PullMissingImages);
            await File.AppendAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), "# changed after inspection\n");
            Assert.Throws<InvalidDataException>(() => stack.RenderYaml());
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task ApprovedPreflightRechecksFixedImagesReadOnlyBeforeReturning()
    {
        var temporary = Directory.CreateTempSubdirectory("duck-fixed-final-inspection-");
        try
        {
            var stack = new ComposeSimulationStack("fixed-final-inspection", Path.Combine(temporary.FullName, "compose.yml"),
                "docker", WindowsDevelopmentMatchInputs.DockerContext);
            var builder = Aspire.Hosting.DistributedApplication.CreateBuilder([]);
            foreach (var fixedImage in WindowsDevelopmentMatchInputs.FixedImages.Where(image => image.Service != "transfer-base"))
                stack.AddService(builder, fixedImage.Service, fixedImage.Service, fixedImage.Reference,
                    isOwner: fixedImage.Service == "cm4-sim");
            await File.WriteAllTextAsync(Path.Combine(temporary.FullName, "Dockerfile"), FixedTransferDockerfile);
            stack.AddService(builder, "development-udp-transfer", "development-udp-transfer", null, buildContext: temporary.FullName);
            var runner = new FixedImageRunner(false, false, false, allPresent: true, disappearDuringFinalRead: true);

            await Assert.ThrowsAsync<InvalidOperationException>(() => WindowsDevelopmentMatchInputs.ReadImagesAsync(
                stack, "engine-id", runner, CancellationToken.None, prepareMissing: true,
                approvedImagePins: new HashSet<string>(StringComparer.Ordinal)));

            Assert.Empty(runner.Pulls);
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
            foreach (var fixedImage in WindowsDevelopmentMatchInputs.FixedImages.Where(image => image.Service != "transfer-base"))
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
            Assert.Equal(7, ordinary.Images.Count);
            Assert.All(stack.Services, service => Assert.Null(service.Platform));
            Assert.Empty(runner.Pulls);
            Assert.DoesNotContain("platform:", stack.RenderYaml());
        }
        finally { temporary.Delete(recursive: true); }
    }

    private sealed class FixedImageRunner(bool mismatch, bool pullFailure, bool wrongDefaultPlatform, bool allPresent = false,
        bool disappearDuringFinalRead = false) : IComposeCommandRunner
    {
        public List<string> Pulls { get; } = [];
        private int finalPinnedInspections;
        public Task<ComposeCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            ComposeCommandResult Result(int exit, string output = "", string error = "") => new(exit, output, error);
            var reference = arguments[^1];
            if (arguments.Contains("info"))
                return Task.FromResult(reference.Contains("RegistryConfig")
                    ? Result(0, """{"Mirrors":[],"IndexConfigs":{},"InsecureRegistryCIDRs":["127.0.0.0/8"]}""")
                    : Result(0, "engine-id|linux|amd64|29.9.1|Docker Desktop"));
            if (arguments.Contains("pull"))
            {
                Pulls.Add(reference);
                return Task.FromResult(pullFailure ? Result(1, error: "synthetic failure") : Result(0));
            }
            var image = WindowsDevelopmentMatchInputs.FixedImages.Single(item => item.Reference == reference || item.PinnedReference == reference);
            if (!allPresent && image.Service == "simulator" && !Pulls.Contains(reference))
                return Task.FromResult(Result(1, error: $"Error response from daemon: No such image: {reference}"));
            if (disappearDuringFinalRead && image.Service == "simulator" && reference == image.PinnedReference &&
                arguments.Contains("--platform") && Interlocked.Increment(ref finalPinnedInspections) >= 2)
                return Task.FromResult(Result(1, error: $"Error response from daemon: No such image: {reference}"));
            var digest = mismatch && image.Service == "crane" ? "sha256:other" : image.PlatformDigest;
            return Task.FromResult(Result(0, System.Text.Json.JsonSerializer.Serialize(new
            {
                Id = "image-id",
                RepoDigests = new[] { image.PinnedReference },
                Os = "linux",
                Architecture = wrongDefaultPlatform && image.Service == "crane" && !arguments.Contains("--platform") ? "arm64" : "amd64",
                Descriptor = new { digest }
            })));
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
