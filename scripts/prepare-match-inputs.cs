// Run from the repository root with: dotnet run --file scripts/prepare-match-inputs.cs -- --mode windows|match
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

#if !DUCK_MATCH_INPUT_PREPARATION_LIBRARY
return await MatchInputPreparation.RunAsync(args);
#endif

/// <summary>Generates and verifies fixed Windows match assets using only the existing pinned Linux images.</summary>
internal static class MatchInputPreparation
{
    internal const string StandardCraneBuilderImage =
        "ghcr.io/ibis-ssl/crane@sha256:db6ab99009f98003c2f078e5d0820004a8e726c7a293965e7022ecfdb1bb2a49";
    internal const string StandardCraneBuilderPlatformDigest = "sha256:ce12b180bc689c792178b9c0990038f5f3acab9fd461f914356167cd170d47ac";
    internal const string MatchCraneBuilderImage =
        "ghcr.io/ibis-ssl/crane@sha256:ac3f6d0e59968add4392771bba91bd265910a4d853944452eb2a805e78a363e4";
    internal const string MatchCraneBuilderPlatformDigest = "sha256:40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b";
    internal const string SumatraBuilderImage =
        "tigersmannheim/sumatra@sha256:9ad3f65410f1c33b5b00400390dd3fb85c35ba6d76500fa68b4d51b4c3cd90c1";
    internal const string SumatraBuilderPlatformDigest = "sha256:0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c";
    internal const string CraneBuilderImage = StandardCraneBuilderImage;
    internal const string CraneBuilderPlatformDigest = StandardCraneBuilderPlatformDigest;
    internal const string DockerContext = "desktop-linux";

    private static readonly string[] Cm4Sources =
    [
        "control_main_posix.c", "transport_control_frontend.c", "transport_control_frontend.h",
        "transport_core.c", "transport_core.h", "transport_path_policy.c", "transport_path_policy.h",
        "transport_server_posix.c", "transport_server_posix.h",
    ];

    internal sealed record AssetPair(string Name, string ArtifactPath, string ComparisonPath, string SourcePath,
        IReadOnlyList<string> SourceFiles);

    internal sealed record PreparationPlan(IReadOnlyList<AssetPair> Ready, IReadOnlyList<AssetPair> Missing);
    internal sealed record ReadOnlyPlan(IReadOnlyList<string> MissingInputs, IReadOnlyList<string> FetchTargets,
        IReadOnlyList<string> MissingRuntimeImagePins, IReadOnlyList<string> MissingBuilderImagePins);

    internal sealed record FixedImagePin(string Service, string Reference, string PinnedReference, string PlatformDigest);

    internal static IReadOnlyList<FixedImagePin> WindowsFixedImagePins { get; } =
    [
        new("simulator", "ghcr.io/ibis-ssl/framework-simulatorcli:a52b6bd", "ghcr.io/ibis-ssl/framework-simulatorcli@sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79", "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554"),
        new("cm4-sim", "ghcr.io/ibis-ssl/orion-cm4-sim:d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "ghcr.io/ibis-ssl/orion-cm4-sim@sha256:aef193194cce7c1c3729ac344065945b3d92c0a7ccdca0d5036cc472a8bfa61a", "sha256:e67b773e8b1391d755ec93d4dce30af074481fe02c1cdca21754aa1273c6223b"),
        new("game-controller", "robocupssl/ssl-game-controller:3.20.3", "robocupssl/ssl-game-controller@sha256:d62d772de063c2951f600a0b7898803f97822f4f46a412a731e42f7d82a99dc7", "sha256:bd0d621373098bbf6f27243a2c1b9a219d6402a96dd30b9825ded5258c106721"),
        new("crane", "ghcr.io/ibis-ssl/crane:scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d", StandardCraneBuilderImage, StandardCraneBuilderPlatformDigest),
        new("transfer-base", "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3", "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3", "sha256:1bac183f0f5e1b7dd58cf1083fa79e6310d47afe3ca5c9130c910ebba7720929"),
    ];

    internal static PreparationPlan Inspect(string root, string outputDirectory, bool includeAutoRefAgent)
    {
        var pairs = new List<AssetPair>
        {
            new("CM4 Linux helper", Path.Combine(outputDirectory, "cm4-transport-control"),
                Path.Combine(outputDirectory, "cm4-transport-control.sha256"), Path.Combine(root, "native", "cm4-transport"), Cm4Sources),
        };
        if (includeAutoRefAgent)
            pairs.Add(new("AutoRef game-log agent", Path.Combine(outputDirectory, "autoref-game-log-agent.jar"),
                Path.Combine(outputDirectory, "autoref-game-log-agent.jar.sha256"),
                Path.Combine(root, "Testing", "Duck.Testing.AppHost", "AutoRefGameLogAgent"), ["AutoRefGameLogAgent.java"]));

        var ready = new List<AssetPair>();
        var missing = new List<AssetPair>();
        foreach (var pair in pairs)
        {
            var artifactExists = File.Exists(pair.ArtifactPath);
            var comparisonExists = File.Exists(pair.ComparisonPath);
            if (artifactExists != comparisonExists)
                throw new InvalidDataException($"{pair.Name} is incomplete; existing files were left untouched: '{pair.ArtifactPath}', '{pair.ComparisonPath}'.");
            if (!artifactExists)
            {
                foreach (var source in pair.SourceFiles)
                {
                    var sourcePath = Path.Combine(pair.SourcePath, source);
                    try { _ = HashFile(sourcePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        throw new InvalidDataException($"{pair.Name} source is missing or unreadable; no preparation was attempted: '{sourcePath}'.", ex);
                    }
                }
                missing.Add(pair);
                continue;
            }
            if (!Verify(pair))
                throw new InvalidDataException($"{pair.Name} is stale or mismatched; existing files were left untouched: '{pair.ArtifactPath}', '{pair.ComparisonPath}'.");
            ready.Add(pair);
        }
        return new(ready, missing);
    }

    internal static bool Verify(AssetPair pair)
    {
        try
        {
            var lines = File.ReadAllLines(pair.ComparisonPath);
            if (pair.Name == "CM4 Linux helper" && lines.Length != 10) return false;
            if (pair.Name == "AutoRef game-log agent" && lines.Length != 2) return false;
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit)) return false;
                var name = Path.GetFileName(parts[^1]);
                if (!hashes.TryAdd(name, parts[0].ToLowerInvariant())) return false;
            }
            var artifactName = Path.GetFileName(pair.ArtifactPath);
            if (!hashes.TryGetValue(artifactName, out var artifactHash) ||
                !HashFile(pair.ArtifactPath).Equals(artifactHash, StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var source in pair.SourceFiles)
            {
                if (!hashes.TryGetValue(source, out var sourceHash) ||
                    !HashFile(Path.Combine(pair.SourcePath, source)).Equals(sourceHash, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return hashes.Count == pair.SourceFiles.Count + 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool ValidateGenerated(string root, string stagingDirectory, bool includeAutoRefAgent)
    {
        try
        {
            var plan = Inspect(root, stagingDirectory, includeAutoRefAgent);
            return plan.Missing.Count == 0 && plan.Ready.Count == (includeAutoRefAgent ? 2 : 1);
        }
        catch (InvalidDataException) { return false; }
    }

    internal static async Task<ReadOnlyPlan> BuildReadOnlyPlanAsync(string root, string outputDirectory,
        bool includeAutoRefAgent, bool directMatchMode, bool includeWindowsImages,
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>>? run = null)
    {
        root = Path.GetFullPath(root);
        outputDirectory = Path.GetFullPath(outputDirectory);
        var assets = Inspect(root, outputDirectory, includeAutoRefAgent);
        var missing = assets.Missing.Select(pair => $"{pair.Name}: {pair.ArtifactPath} and {pair.ComparisonPath} (from {pair.SourcePath})").ToArray();
        var imagePins = new List<(string Reference, string ExpectedDigest, string Kind)>();
        if (assets.Missing.Any(pair => pair.Name == "CM4 Linux helper"))
        {
            var crane = directMatchMode
                ? (MatchCraneBuilderImage, MatchCraneBuilderPlatformDigest)
                : (StandardCraneBuilderImage, StandardCraneBuilderPlatformDigest);
            imagePins.Add((crane.Item1, crane.Item2, "builder"));
        }
        if (assets.Missing.Any(pair => pair.Name == "AutoRef game-log agent"))
            imagePins.Add((SumatraBuilderImage, SumatraBuilderPlatformDigest, "builder"));
        if (includeWindowsImages)
        {
            foreach (var image in WindowsFixedImagePins)
            {
                imagePins.Add((image.PinnedReference, image.PlatformDigest, "runtime"));
            }
        }

        run ??= RunProcessAsync;
        var targets = new List<string>();
        var missingRuntime = new List<string>();
        var missingBuilders = new List<string>();
        foreach (var image in imagePins.DistinctBy(image => image.Reference, StringComparer.Ordinal))
        {
            var inspect = await InspectPinnedImageAsync(run, image.Reference);
            if (inspect.ExitCode == 0)
            {
                if (!VerifyPinnedImageInspection(inspect.Stdout, image.Reference, image.ExpectedDigest))
                    throw new InvalidDataException($"Existing fixed image '{image.Reference}' does not match its pinned Linux/amd64 platform digest; it was left untouched.");
            }
            else if (IsMissingImage(inspect.Stderr))
            {
                targets.Add($"{image.Kind} image {image.Reference} (linux/amd64 {image.ExpectedDigest})");
                if (image.Kind == "runtime") missingRuntime.Add(image.Reference);
                else missingBuilders.Add(image.Reference);
            }
            else
                throw new InvalidOperationException($"Could not inspect fixed image '{image.Reference}': {inspect.Stderr.Trim()} {inspect.Stdout.Trim()}".Trim());
        }
        if (includeWindowsImages)
        {
            foreach (var image in WindowsFixedImagePins.Where(image => image.Reference != image.PinnedReference))
            {
                var inspect = await InspectPinnedImageAsync(run, image.Reference);
                if (inspect.ExitCode == 0 && !VerifyPinnedImageInspection(inspect.Stdout, image.PinnedReference, image.PlatformDigest))
                    throw new InvalidDataException($"Existing image tag '{image.Reference}' does not match its fixed digest and Linux/amd64 platform; it was left untouched.");
                if (inspect.ExitCode != 0 && !IsMissingImage(inspect.Stderr))
                    throw new InvalidOperationException($"Could not inspect image tag '{image.Reference}': {inspect.Stderr.Trim()} {inspect.Stdout.Trim()}".Trim());
            }
        }
        targets.AddRange(missing.Select(item => $"generate {item}"));
        return new(missing, targets, missingRuntime, missingBuilders);
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> InspectPinnedImageAsync(
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> run, string reference) =>
        run("docker", ["--context", DockerContext, "image", "inspect", "--platform", "linux/amd64", "--format",
            "{{.Id}}|{{.Os}}|{{.Architecture}}|{{if .Descriptor}}{{.Descriptor.digest}}{{end}}|{{json .RepoDigests}}", reference]);

    private static bool IsMissingImage(string stderr) => stderr.Contains("No such image", StringComparison.Ordinal) ||
        stderr.Contains("No such object", StringComparison.Ordinal);

    private static bool VerifyPinnedImageInspection(string value, string reference, string expectedPlatformDigest)
    {
        try
        {
            var fields = value.Trim().Split('|', 5);
            if (fields.Length != 5 || fields[1] != "linux" || fields[2] != "amd64" ||
                !fields[3].Equals(expectedPlatformDigest, StringComparison.OrdinalIgnoreCase)) return false;
            using var digestDocument = JsonDocument.Parse(fields[4]);
            var digests = digestDocument.RootElement.EnumerateArray().Select(item => item.GetString() ?? "");
            var separator = reference.LastIndexOf("@sha256:", StringComparison.Ordinal);
            var selectedPlatformReference = separator >= 0
                ? reference[..separator] + "@" + expectedPlatformDigest
                : reference;
            return digests.Any(digest => digest.Equals(reference, StringComparison.OrdinalIgnoreCase) ||
                digest.Equals(selectedPlatformReference, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length is < 1 or > 5 || args[0] is not ("--plan-windows-match" or "--plan-match-mode" or "--windows-match" or "--match-mode"))
                throw new ArgumentException("Usage: dotnet run --file scripts/prepare-match-inputs.cs -- --plan-windows-match|--plan-match-mode|--windows-match|--match-mode [--output <directory>] [--allow-fetch]");
            var allowFetch = args.Contains("--allow-fetch", StringComparer.Ordinal);
            var outputOption = Array.IndexOf(args, "--output");
            if (outputOption >= 0 && (outputOption + 1 >= args.Length || outputOption != 1))
                throw new ArgumentException("--output requires a directory immediately after the mode.");
            if (args.Skip(1).Any(arg => arg != "--allow-fetch" && arg != "--output" &&
                    !(outputOption >= 0 && arg == args[outputOption + 1])))
                throw new ArgumentException("Unknown match preparation option.");
            var root = FindRoot();
            var output = outputOption >= 0 ? args[outputOption + 1] :
                Path.Combine(root, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0");
            var includeAutoRef = args[0] is "--match-mode" or "--plan-match-mode";
            var directMatch = includeAutoRef;
            if (args[0] is "--plan-windows-match" or "--plan-match-mode")
            {
                var plan = await BuildReadOnlyPlanAsync(root, output, includeAutoRef,
                    directMatchMode: directMatch, includeWindowsImages: args[0] == "--plan-windows-match");
                Console.WriteLine(JsonSerializer.Serialize(plan));
                return 0;
            }
            await PrepareAsync(root, output, includeAutoRef, allowFetch, directMatchMode: directMatch);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    internal static async Task PrepareAsync(string root, string outputDirectory, bool includeAutoRefAgent,
        bool allowFetch, Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>>? run = null,
        Func<IReadOnlyList<string>, Task<bool>>? confirmFetch = null, bool directMatchMode = false)
    {
        root = Path.GetFullPath(root);
        outputDirectory = Path.GetFullPath(outputDirectory);
        using var outputLease = AcquireOutputLease(outputDirectory);
        var plan = Inspect(root, outputDirectory, includeAutoRefAgent);
        if (plan.Missing.Count == 0) return;
        var missingDescription = string.Join(Environment.NewLine,
            plan.Missing.Select(pair => $"  {pair.Name}: sources '{pair.SourcePath}' -> '{pair.ArtifactPath}' and '{pair.ComparisonPath}'"));
        var missingSummary = $"Required inputs not yet available:{Environment.NewLine}{missingDescription}";
        run ??= RunProcessAsync;
        var craneImage = directMatchMode
            ? (MatchCraneBuilderImage, MatchCraneBuilderPlatformDigest)
            : (StandardCraneBuilderImage, StandardCraneBuilderPlatformDigest);
        var images = new List<(string Reference, string ExpectedImageId, string ExpectedPlatformDigest)>
        {
            (craneImage.Item1, "", craneImage.Item2),
        };
        if (includeAutoRefAgent) images.Add((SumatraBuilderImage, "", SumatraBuilderPlatformDigest));

        var missingImages = new List<(string Reference, string ExpectedImageId, string ExpectedPlatformDigest)>();
        foreach (var image in images)
        {
            var inspect = await InspectImageAsync(run, image.Reference);
            if (inspect.ExitCode == 0)
            {
                if (!VerifyImageInspection(inspect.Stdout, image.Reference, image.ExpectedImageId, image.ExpectedPlatformDigest))
                    throw new InvalidDataException($"Existing build image '{image.Reference}' is not the fixed Linux/amd64 image; it was left untouched.");
            }
            else if (inspect.Stderr.Contains("No such image", StringComparison.Ordinal)) missingImages.Add(image);
            else throw new InvalidOperationException($"Could not inspect fixed build image '{image.Reference}': {inspect.Stderr.Trim()} {inspect.Stdout.Trim()}".Trim());
        }

        if (missingImages.Count > 0)
        {
            var targets = missingImages.Select(image => $"{image.Reference} -> Docker context '{DockerContext}' (fixed build image)")
                .Concat(plan.Missing.Select(pair => $"{pair.Name}: sources '{pair.SourcePath}' -> '{pair.ArtifactPath}' and '{pair.ComparisonPath}'"))
                .ToArray();
            // Captured child processes must never wait for consent on a hidden console prompt.
            var approved = allowFetch || await (confirmFetch ?? (_ => Task.FromResult(false)))(targets);
            if (!approved)
                throw new InvalidOperationException("Fixed build image acquisition was not approved; no image was pulled and Duck was not started.");
            var registry = await run("docker", ["--context", DockerContext, "info", "--format", "{{json .RegistryConfig}}"]);
            if (registry.ExitCode != 0) throw new InvalidOperationException($"Could not inspect Docker registry configuration: {registry.Stderr}");
            VerifyOfficialRegistryConfiguration(registry.Stdout);
            foreach (var image in missingImages)
            {
                var pull = await run("docker", ["--context", DockerContext, "pull", "--platform", "linux/amd64", image.Reference]);
                if (pull.ExitCode != 0) throw new InvalidOperationException($"Could not fetch fixed build image '{image.Reference}': {pull.Stderr.Trim()} {pull.Stdout.Trim()}".Trim());
                var inspect = await InspectImageAsync(run, image.Reference);
                if (inspect.ExitCode != 0 || !VerifyImageInspection(inspect.Stdout, image.Reference, image.ExpectedImageId, image.ExpectedPlatformDigest))
                    throw new InvalidDataException($"Fetched build image '{image.Reference}' did not match the fixed Linux/amd64 image.");
            }
        }

        var stage = Path.Combine(Path.GetTempPath(), $"duck-match-inputs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var repoMount = Path.GetFullPath(root);
            var stageMount = Path.GetFullPath(stage);
            var dockerArguments = new List<string>
            {
                "--context", DockerContext, "run", "--rm", "--platform", "linux/amd64", "--pull=never",
                "--network=none", "--read-only", "--tmpfs", "/tmp:rw,nosuid,nodev",
                "--volume", $"{repoMount}:/repo:ro", "--volume", $"{stageMount}:/out:rw",
            };
            var helper = await run("docker", [.. dockerArguments, "--entrypoint", "/bin/sh", craneImage.Item1,
                "/repo/scripts/prepare-cm4-transport.sh", "/repo", "/out"]);
            if (helper.ExitCode != 0) throw new InvalidOperationException($"CM4 helper generation failed in the fixed Crane image '{craneImage.Item1}': {helper.Stderr.Trim()} {helper.Stdout.Trim()}".Trim() + Environment.NewLine + missingSummary);
            if (includeAutoRefAgent)
            {
                var agent = await run("docker", [.. dockerArguments, "--entrypoint", "/bin/sh", SumatraBuilderImage,
                    "/repo/scripts/prepare-autoref-game-log-agent.sh", "/repo", "/out"]);
                if (agent.ExitCode != 0) throw new InvalidOperationException($"AutoRef agent generation failed in the fixed Sumatra image: {agent.Stderr.Trim()} {agent.Stdout.Trim()}".Trim() + Environment.NewLine + missingSummary);
            }
            if (!ValidateGenerated(root, stage, includeAutoRefAgent))
                throw new InvalidDataException("Generated match inputs failed source and output comparison; existing files were left untouched." + Environment.NewLine + missingSummary);

            Directory.CreateDirectory(outputDirectory);
            foreach (var pair in plan.Missing)
            {
                var stagedArtifact = Path.Combine(stage, Path.GetFileName(pair.ArtifactPath));
                var stagedComparison = Path.Combine(stage, Path.GetFileName(pair.ComparisonPath));
                if (File.Exists(pair.ArtifactPath) || File.Exists(pair.ComparisonPath))
                    throw new IOException($"Match output appeared during preparation; refusing to replace it: '{pair.ArtifactPath}'.");
                File.Move(stagedArtifact, pair.ArtifactPath);
                try { File.Move(stagedComparison, pair.ComparisonPath); }
                catch
                {
                    // Do not remove or replace existing files. The newly placed artifact is ours and can be rolled back.
                    if (File.Exists(pair.ArtifactPath)) File.Delete(pair.ArtifactPath);
                    throw;
                }
            }
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var after = Inspect(root, outputDirectory, includeAutoRefAgent);
        if (after.Missing.Count != 0) throw new InvalidOperationException("Fixed match input preparation did not produce every required file.");
    }

    internal static void VerifyOfficialRegistryConfiguration(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var mirrors = root.GetProperty("Mirrors");
        var indexes = root.GetProperty("IndexConfigs");
        var insecure = root.GetProperty("InsecureRegistryCIDRs");
        if ((mirrors.ValueKind != JsonValueKind.Null && mirrors.EnumerateArray().Any()) ||
            (indexes.ValueKind != JsonValueKind.Null && indexes.EnumerateObject().Any(item => !item.Value.GetProperty("Secure").GetBoolean())) ||
            (insecure.ValueKind != JsonValueKind.Null && insecure.EnumerateArray()
                .Any(item => item.GetString() is not ("127.0.0.0/8" or "::1/128"))))
            throw new InvalidOperationException("Registry mirrors or insecure registry configuration prevent fixed-source acquisition.");
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static FileStream AcquireOutputLease(string outputDirectory)
    {
        var normalized = Path.GetFullPath(outputDirectory);
        if (OperatingSystem.IsWindows()) normalized = normalized.ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        var lockPath = Path.Combine(Path.GetTempPath(), $"duck-match-inputs-{key}.lock");
        try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"Match input preparation for '{outputDirectory}' is already running in this checkout; no outputs were changed.", ex);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InspectImageAsync(
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> run, string image) =>
        await run("docker", ["--context", DockerContext, "image", "inspect", "--platform", "linux/amd64", "--format",
            "{{.Id}}|{{.Os}}|{{.Architecture}}|{{if .Descriptor}}{{.Descriptor.digest}}{{end}}|{{json .RepoDigests}}", image]);

    private static bool VerifyImageInspection(string value, string reference, string expectedImageId, string expectedPlatformDigest)
    {
        try
        {
            var fields = value.Trim().Split('|', 5);
            if (fields.Length != 5 || fields[1] != "linux" || fields[2] != "amd64" ||
                expectedImageId.Length > 0 && !fields[0].Equals(expectedImageId, StringComparison.OrdinalIgnoreCase) ||
                expectedPlatformDigest.Length > 0 && !fields[3].Equals(expectedPlatformDigest, StringComparison.OrdinalIgnoreCase))
                return false;
            using var digestDocument = JsonDocument.Parse(fields[4]);
            var digests = digestDocument.RootElement.EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
            if (reference.Contains("@sha256:", StringComparison.Ordinal))
                return digests.Any(digest => digest.Equals(reference, StringComparison.OrdinalIgnoreCase));
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(string executable, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{executable}'.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout, await stderr);
    }

    private static Task<bool> ConfirmFetchAsync(IReadOnlyList<string> targets) =>
        ConfirmFetchAsync(targets, () => Console.IsInputRedirected, Console.ReadLine, Console.WriteLine, Console.Error.WriteLine);

    internal static Task<bool> ConfirmFetchAsync(IReadOnlyList<string> targets, Func<bool> isInputRedirected,
        Func<string?> readLine, Action<string> writeLine, Action<string> writeError)
    {
        writeLine("The following fixed build inputs are missing. No existing image or output will be replaced:");
        foreach (var target in targets) writeLine($"  {target}");
        writeLine("Generation writes only to a temporary staging directory, then places verified outputs into the AppHost intermediate directory.");
        if (isInputRedirected())
        {
            writeError("Input is redirected or non-interactive. No external fetch was attempted; rerun interactively and enter FETCH to approve.");
            return Task.FromResult(false);
        }
        writeLine("Enter FETCH to approve this exact plan (anything else stops):");
        return Task.FromResult(string.Equals(readLine(), "FETCH", StringComparison.Ordinal));
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(string executable, params string[] arguments) =>
        RunProcessAsync(executable, (IReadOnlyList<string>)arguments);

    private static string FindRoot()
    {
        var current = new DirectoryInfo(Environment.CurrentDirectory);
        while (current is not null)
        {
            if ((File.Exists(Path.Combine(current.FullName, "Duck.sln")) || File.Exists(Path.Combine(current.FullName, "Duck.slnx"))) &&
                (Directory.Exists(Path.Combine(current.FullName, ".git")) || File.Exists(Path.Combine(current.FullName, ".git"))))
                return current.FullName;
            current = current.Parent;
        }
        throw new InvalidOperationException("Run from the Duck repository root.");
    }
}
