// Run from the repository root with: dotnet run --file scripts/prepare-match-inputs.cs -- --mode windows|match
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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

    internal sealed record DockerTarget(string Executable, string Context, string EngineId);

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
        IReadOnlyList<string> MissingRuntimeImagePins, IReadOnlyList<string> MissingBuilderImagePins,
        IReadOnlyList<string> FixedRuntimeImagePins, IReadOnlyList<string> FixedRuntimeImagePlans)
    {
        public string DockerExecutable { get; init; } = "docker";
        public string DockerContext { get; init; } = MatchInputPreparation.DockerContext;
        public string DockerEngineId { get; init; } = "";
    }

    internal static void ValidateOwnedOutputDirectory(string root, string outputDirectory,
        Func<string, FileAttributes>? inspectAttributes = null)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullOutput = Path.GetFullPath(outputDirectory);
        var relative = Path.GetRelativePath(fullRoot, fullOutput);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException($"Match preparation output '{fullOutput}' is outside this working copy '{fullRoot}'; no files were changed.");
        if (relative.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Match preparation output cannot be inside this working copy's Git metadata; no files were changed.");

        var attributes = GetInspectedPathAttributes(fullOutput, "match preparation output", inspectAttributes);
        if (attributes is not null && (attributes.Value & FileAttributes.Directory) == 0)
            throw new InvalidDataException($"Match preparation output '{fullOutput}' exists but is not a directory; no files were changed.");
    }

    internal sealed record FixedImagePin(string Service, string Reference, string PinnedReference, string PlatformDigest);

    internal static IReadOnlyList<FixedImagePin> WindowsFixedImagePins { get; } =
    [
        new("simulator", "ghcr.io/ibis-ssl/framework-simulatorcli:a52b6bd", "ghcr.io/ibis-ssl/framework-simulatorcli@sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79", "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554"),
        new("cm4-sim", "ghcr.io/ibis-ssl/orion-cm4-sim:d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "ghcr.io/ibis-ssl/orion-cm4-sim@sha256:aef193194cce7c1c3729ac344065945b3d92c0a7ccdca0d5036cc472a8bfa61a", "sha256:e67b773e8b1391d755ec93d4dce30af074481fe02c1cdca21754aa1273c6223b"),
        new("game-controller", "robocupssl/ssl-game-controller:3.20.3", "robocupssl/ssl-game-controller@sha256:d62d772de063c2951f600a0b7898803f97822f4f46a412a731e42f7d82a99dc7", "sha256:bd0d621373098bbf6f27243a2c1b9a219d6402a96dd30b9825ded5258c106721"),
        new("crane", "ghcr.io/ibis-ssl/crane:scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d", StandardCraneBuilderImage, StandardCraneBuilderPlatformDigest),
        new("transfer-base", "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3", "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3", "sha256:1bac183f0f5e1b7dd58cf1083fa79e6310d47afe3ca5c9130c910ebba7720929"),
        new("tigers-blue", "tigersmannheim/sumatra:latest", SumatraBuilderImage, SumatraBuilderPlatformDigest),
        new("autoref-tigers", "tigersmannheim/auto-referee:latest", "tigersmannheim/auto-referee@sha256:e3571a2c10218522483d25261426681dd75a734f66c0c85877fec61481a158a3", "sha256:96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d"),
    ];

    internal static PreparationPlan Inspect(string root, string outputDirectory, bool includeAutoRefAgent,
        bool validateOwnedOutput = true)
    {
        if (validateOwnedOutput) ValidateOwnedOutputDirectory(root, outputDirectory);
        outputDirectory = Path.GetFullPath(outputDirectory);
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
            // Staging is a fresh per-process directory under the OS temp root. The public
            // destination is independently checked before staging, generation, and placement.
            var plan = Inspect(root, stagingDirectory, includeAutoRefAgent, validateOwnedOutput: false);
            return plan.Missing.Count == 0 && plan.Ready.Count == (includeAutoRefAgent ? 2 : 1);
        }
        catch (InvalidDataException) { return false; }
    }

    private static bool ValidateGenerated(string root, string stagingDirectory, IReadOnlyList<AssetPair> expectedPairs)
    {
        foreach (var pair in expectedPairs)
        {
            var stagedPair = pair with
            {
                ArtifactPath = Path.Combine(stagingDirectory, Path.GetFileName(pair.ArtifactPath)),
                ComparisonPath = Path.Combine(stagingDirectory, Path.GetFileName(pair.ComparisonPath)),
            };
            if (!File.Exists(stagedPair.ArtifactPath) || !File.Exists(stagedPair.ComparisonPath) || !Verify(stagedPair))
                return false;
        }
        return true;
    }

    internal static async Task<ReadOnlyPlan> BuildReadOnlyPlanAsync(string root, string outputDirectory,
        bool includeAutoRefAgent, bool directMatchMode, bool includeWindowsImages,
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>>? run = null,
        DockerTarget? dockerTarget = null)
    {
        root = Path.GetFullPath(root);
        outputDirectory = Path.GetFullPath(outputDirectory);
        ValidateOwnedOutputDirectory(root, outputDirectory);
        var assets = Inspect(root, outputDirectory, includeAutoRefAgent);
        var missing = DescribeMissingInputs(assets.Missing);
        var imagePins = RequiredBuilderPins(assets.Missing, directMatchMode)
            .Select(image => (image.Reference, ExpectedDigest: image.PlatformDigest, Kind: "builder")).ToList();
        if (includeWindowsImages)
        {
            foreach (var image in WindowsFixedImagePins)
            {
                imagePins.Add((image.PinnedReference, image.PlatformDigest, "runtime"));
            }
        }

        run ??= RunProcessAsync;
        if (dockerTarget is not null)
        {
            run = BindDockerTarget(run, dockerTarget);
            await VerifyDockerEngineAsync(run, dockerTarget);
        }
        var targets = new List<string>();
        var missingRuntime = new List<string>();
        var missingBuilders = new List<string>();
        foreach (var imageGroup in imagePins.GroupBy(image => image.Reference, StringComparer.Ordinal))
        {
            var image = imageGroup.First();
            var roles = imageGroup.Select(item => item.Kind).Distinct(StringComparer.Ordinal).OrderBy(kind => kind, StringComparer.Ordinal).ToArray();
            var digests = imageGroup.Select(item => item.ExpectedDigest).Distinct(StringComparer.Ordinal).ToArray();
            if (digests.Length != 1)
                throw new InvalidDataException($"Fixed image '{image.Reference}' was assigned conflicting platform digests.");
            var inspect = await InspectPinnedImageAsync(run, image.Reference);
            if (inspect.ExitCode == 0)
            {
                if (!VerifyPinnedImageInspection(inspect.Stdout, image.Reference, digests[0]))
                    throw new InvalidDataException($"Existing fixed image '{image.Reference}' does not match its pinned Linux/amd64 platform digest; it was left untouched.");
                var windowsPin = includeWindowsImages && roles.Contains("runtime", StringComparer.Ordinal)
                    ? WindowsFixedImagePins.FirstOrDefault(pin => pin.PinnedReference == image.Reference)
                    : null;
                if (windowsPin is not null)
                {
                    var defaultInspect = await InspectDefaultImageAsync(run, image.Reference);
                    if (defaultInspect.ExitCode != 0 ||
                        !VerifyDefaultPlatformImageInspection(defaultInspect.Stdout, image.Reference,
                            windowsPin.PlatformDigest))
                        throw new InvalidDataException($"Default fixed image platform differs from its pinned linux/amd64 image for '{image.Reference}'; it was left untouched.");
                }
            }
            else if (IsMissingImage(inspect.Stderr))
            {
                foreach (var role in roles)
                {
                    if (role == "runtime") missingRuntime.Add(image.Reference);
                    else if (role == "builder") missingBuilders.Add(image.Reference);
                }
                var roleDescription = string.Join(" and ", roles.Select(role => role == "builder" ? "generation builder" : "match runtime"));
                targets.Add($"fixed image {image.Reference} (linux/amd64 {digests[0]}) for {roleDescription}");
            }
            else
                throw new InvalidOperationException($"Could not inspect fixed image '{image.Reference}': {inspect.Stderr.Trim()} {inspect.Stdout.Trim()}".Trim());
        }
        if (includeWindowsImages)
        {
            foreach (var image in WindowsFixedImagePins.Where(image => image.Reference != image.PinnedReference))
            {
                var inspect = await InspectPinnedImageAsync(run, image.Reference);
                if (inspect.ExitCode == 0)
                {
                    if (missingRuntime.Contains(image.PinnedReference, StringComparer.Ordinal))
                        throw new InvalidDataException($"Expected image tag '{image.Reference}' is present without its fixed digest reference; no preparation was attempted.");
                    if (!VerifyPinnedImageInspection(inspect.Stdout, image.PinnedReference, image.PlatformDigest))
                        throw new InvalidDataException($"Existing image tag '{image.Reference}' does not match its fixed digest and Linux/amd64 platform; it was left untouched.");
                    var defaultInspect = await InspectDefaultImageAsync(run, image.Reference);
                    if (defaultInspect.ExitCode != 0 || !VerifyDefaultPlatformImageInspection(defaultInspect.Stdout,
                            image.PinnedReference, image.PlatformDigest))
                        throw new InvalidDataException($"Default image tag '{image.Reference}' does not select its fixed linux/amd64 digest; it was left untouched.");
                }
                if (inspect.ExitCode != 0 && !IsMissingImage(inspect.Stderr))
                    throw new InvalidOperationException($"Could not inspect image tag '{image.Reference}': {inspect.Stderr.Trim()} {inspect.Stdout.Trim()}".Trim());
            }
        }
        targets.AddRange(missing.Select(item => $"generate {item}"));
        return new ReadOnlyPlan(missing, targets, missingRuntime, missingBuilders,
            includeWindowsImages ? WindowsFixedImagePins.Select(image => image.PinnedReference).ToArray() : [],
            includeWindowsImages ? WindowsFixedImagePins.Select(image =>
                $"{image.Service}: {image.PinnedReference} (linux/amd64 {image.PlatformDigest})").ToArray() : [])
        {
            DockerExecutable = dockerTarget?.Executable ?? "docker",
            DockerContext = dockerTarget?.Context ?? DockerContext,
            DockerEngineId = dockerTarget?.EngineId ?? "",
        };
    }

    internal static string Fingerprint(ReadOnlyPlan plan)
    {
        var json = JsonSerializer.Serialize(plan, PreparationJsonContext.Default.ReadOnlyPlan);
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }

    private static string[] DescribeMissingInputs(IReadOnlyList<AssetPair> missing) =>
        missing.Select(pair => $"{pair.Name}: {pair.ArtifactPath} and {pair.ComparisonPath} (from {pair.SourcePath})").ToArray();

    private static IReadOnlyList<(string Reference, string PlatformDigest)> RequiredBuilderPins(
        IReadOnlyList<AssetPair> missing, bool directMatchMode)
    {
        var pins = new List<(string Reference, string PlatformDigest)>();
        if (missing.Any(pair => pair.Name == "CM4 Linux helper"))
            pins.Add(directMatchMode
                ? (MatchCraneBuilderImage, MatchCraneBuilderPlatformDigest)
                : (StandardCraneBuilderImage, StandardCraneBuilderPlatformDigest));
        if (missing.Any(pair => pair.Name == "AutoRef game-log agent"))
            pins.Add((SumatraBuilderImage, SumatraBuilderPlatformDigest));
        return pins;
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> InspectPinnedImageAsync(
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> run, string reference) =>
        run("docker", ["--context", DockerContext, "image", "inspect", "--platform", "linux/amd64", "--format",
            "{{.Id}}|{{.Os}}|{{.Architecture}}|{{if .Descriptor}}{{.Descriptor.digest}}{{end}}|{{json .RepoDigests}}", reference]);

    private static Task<(int ExitCode, string Stdout, string Stderr)> InspectDefaultImageAsync(
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> run, string reference) =>
        run("docker", ["--context", DockerContext, "image", "inspect", "--format",
            "{{.Id}}|{{.Os}}|{{.Architecture}}||{{json .RepoDigests}}", reference]);

    private static Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> BindDockerTarget(
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> run, DockerTarget target) =>
        (_, arguments) =>
        {
            var selectedArguments = arguments.ToArray();
            for (var index = 0; index < selectedArguments.Length - 1; index++)
            {
                if (selectedArguments[index] == "--context")
                    selectedArguments[index + 1] = target.Context;
            }
            return run(target.Executable, selectedArguments);
        };

    private static async Task VerifyDockerEngineAsync(
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> run,
        DockerTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.EngineId))
            throw new InvalidOperationException("No read-only Docker Engine identity was supplied; no preparation was attempted.");
        _ = await ReadDockerEngineIdAsync(run, target.Executable, target.Context, target.EngineId);
    }

    private static async Task<string> ReadDockerEngineIdAsync(
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> run,
        string dockerExecutable, string dockerContext, string? expectedEngineId)
    {
        var activeContextResult = await run(dockerExecutable, ["context", "show"]);
        if (activeContextResult.ExitCode != 0)
            throw new InvalidOperationException($"Could not read the active Docker context before match preparation; no preparation was attempted: {activeContextResult.Stderr.Trim()}");
        var activeContext = activeContextResult.Stdout.Trim();
        if (string.IsNullOrWhiteSpace(activeContext) || activeContext.Contains('\n') || activeContext.Contains('\r') ||
            !string.Equals(activeContext, dockerContext, StringComparison.Ordinal))
            throw new InvalidOperationException($"DCP inherits active Docker context '{activeContext}', which differs from approved context '{dockerContext}'; no preparation was attempted.");

        var result = await run(dockerExecutable, ["--context", dockerContext, "info", "--format", "{{.ID}}"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Could not read Docker Engine identity for context '{dockerContext}'; no preparation was attempted: {result.Stderr.Trim()}");
        var actual = result.Stdout.Trim();
        if (string.IsNullOrWhiteSpace(actual) || actual.Contains('\n') || actual.Contains('\r'))
            throw new InvalidDataException($"Docker CLI returned no single Engine ID for context '{dockerContext}'; no preparation was attempted.");
        if (!string.IsNullOrWhiteSpace(expectedEngineId) &&
            !string.Equals(actual, expectedEngineId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Docker Engine for context '{dockerContext}' does not match the parent-approved Engine; no preparation was attempted.");

        var effectiveResult = await run(dockerExecutable, ["info", "--format", "{{.ID}}"]);
        if (effectiveResult.ExitCode != 0)
            throw new InvalidOperationException($"Could not read DCP's effective Docker Engine for context '{dockerContext}'; no preparation was attempted: {effectiveResult.Stderr.Trim()}");
        var effective = effectiveResult.Stdout.Trim();
        if (string.IsNullOrWhiteSpace(effective) || effective.Contains('\n') || effective.Contains('\r') ||
            !string.Equals(effective, actual, StringComparison.Ordinal))
            throw new InvalidOperationException($"DCP's effective Docker Engine changed from approved Engine '{actual}' for context '{dockerContext}'; no preparation was attempted.");
        return actual;
    }

    private static bool VerifyDefaultPlatformImageInspection(string value, string pinnedReference,
        string expectedPlatformDigest)
    {
        try
        {
            var fields = value.Trim().Split('|', 5);
            if (fields.Length != 5 || string.IsNullOrWhiteSpace(fields[0]) || fields[1] != "linux" || fields[2] != "amd64")
                return false;
            using var digestDocument = JsonDocument.Parse(fields[4]);
            var digests = digestDocument.RootElement.EnumerateArray().Select(item => item.GetString() ?? "");
            var separator = pinnedReference.LastIndexOf("@sha256:", StringComparison.Ordinal);
            var selectedPlatformReference = separator >= 0
                ? pinnedReference[..separator] + "@" + expectedPlatformDigest
                : pinnedReference;
            return digests.Any(digest => digest.Equals(pinnedReference, StringComparison.OrdinalIgnoreCase) ||
                digest.Equals(selectedPlatformReference, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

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
            if (args.Length < 1 || args[0] is not ("--plan-windows-match" or "--plan-match-mode" or "--windows-match" or "--match-mode"))
                throw new ArgumentException("Usage: dotnet run --file scripts/prepare-match-inputs.cs -- --plan-windows-match|--plan-match-mode|--windows-match|--match-mode [--output <directory>] [--allow-fetch] [--approved-plan-sha256 <hex> --approved-plan-base64 <value> --approved-targets-base64 <value>]");
            var allowFetch = false;
            var validateApprovedPlanOnly = false;
            string? outputDirectoryOption = null;
            string? approvedPlanFingerprint = null;
            string? approvedPlanBase64 = null;
            string? approvedTargetsBase64 = null;
            string? dockerExecutableOption = null;
            string? dockerContextOption = null;
            string? dockerEngineIdOption = null;
            for (var index = 1; index < args.Length; index++)
            {
                var option = args[index];
                if (option == "--allow-fetch")
                {
                    if (allowFetch) throw new ArgumentException("--allow-fetch may be specified only once.");
                    allowFetch = true;
                    continue;
                }
                if (option == "--validate-approved-plan")
                {
                    if (validateApprovedPlanOnly) throw new ArgumentException("--validate-approved-plan may be specified only once.");
                    validateApprovedPlanOnly = true;
                    continue;
                }
                if (option is not ("--output" or "--approved-plan-sha256" or "--approved-plan-base64" or "--approved-targets-base64" or
                    "--docker-cli" or "--docker-context" or "--docker-engine-id") ||
                    index + 1 >= args.Length)
                    throw new ArgumentException($"Unknown or incomplete match preparation option '{option}'.");
                var value = args[++index];
                switch (option)
                {
                    case "--docker-cli":
                        if (dockerExecutableOption is not null || string.IsNullOrWhiteSpace(value)) throw new ArgumentException("--docker-cli requires one executable path.");
                        dockerExecutableOption = value;
                        break;
                    case "--docker-context":
                        if (dockerContextOption is not null || string.IsNullOrWhiteSpace(value)) throw new ArgumentException("--docker-context requires one context name.");
                        dockerContextOption = value;
                        break;
                    case "--docker-engine-id":
                        if (dockerEngineIdOption is not null || string.IsNullOrWhiteSpace(value)) throw new ArgumentException("--docker-engine-id requires one Engine ID.");
                        dockerEngineIdOption = value;
                        break;
                    case "--output":
                        if (outputDirectoryOption is not null) throw new ArgumentException("--output may be specified only once.");
                        outputDirectoryOption = value;
                        break;
                    case "--approved-plan-sha256":
                        if (approvedPlanFingerprint is not null || value.Length != 64 || !value.All(Uri.IsHexDigit))
                            throw new ArgumentException("--approved-plan-sha256 requires one 64-character SHA-256 value.");
                        approvedPlanFingerprint = value;
                        break;
                    case "--approved-plan-base64":
                        if (approvedPlanBase64 is not null) throw new ArgumentException("--approved-plan-base64 may be specified only once.");
                        approvedPlanBase64 = value;
                        break;
                    case "--approved-targets-base64":
                        if (approvedTargetsBase64 is not null) throw new ArgumentException("--approved-targets-base64 may be specified only once.");
                        approvedTargetsBase64 = value;
                        break;
                }
            }
            var hasApprovalInput = approvedPlanFingerprint is not null || approvedPlanBase64 is not null || approvedTargetsBase64 is not null;
            if (hasApprovalInput && (approvedPlanFingerprint is null || approvedPlanBase64 is null || approvedTargetsBase64 is null))
                throw new ArgumentException("An approved plan, its fingerprint, and its authorized targets must be supplied together.");
            if (validateApprovedPlanOnly && (!hasApprovalInput || args[0] != "--windows-match"))
                throw new ArgumentException("--validate-approved-plan requires an explicit approved Windows match plan.");
            ReadOnlyPlan? approvedPlan = null;
            string[]? approvedTargets = null;
            if (hasApprovalInput)
            {
                try
                {
                    var planJson = Encoding.UTF8.GetString(Convert.FromBase64String(approvedPlanBase64!));
                    approvedPlan = JsonSerializer.Deserialize(planJson, PreparationJsonContext.Default.ReadOnlyPlan)
                        ?? throw new JsonException("The approved plan is empty.");
                    var targetsJson = Encoding.UTF8.GetString(Convert.FromBase64String(approvedTargetsBase64!));
                    approvedTargets = JsonSerializer.Deserialize(targetsJson, PreparationJsonContext.Default.StringArray)
                        ?? throw new JsonException("The approved target list is empty.");
                }
                catch (Exception ex) when (ex is FormatException or JsonException)
                {
                    throw new ArgumentException($"The explicit approved plan or target list is invalid: {ex.Message}", ex);
                }
            }
            var root = FindRoot();
            var output = outputDirectoryOption ??
                Path.Combine(root, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0");
            // Validate output shape before even the read-only Docker identity query. In
            // particular, a regular file must not be mistaken for an output directory.
            ValidateOwnedOutputDirectory(root, output);
            var dockerExecutable = dockerExecutableOption ?? "docker";
            var dockerContext = dockerContextOption ?? DockerContext;
            Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> rawDockerRun = RunProcessAsync;
            var unresolvedTarget = new DockerTarget(dockerExecutable, dockerContext, "");
            var selectedDockerRun = BindDockerTarget(rawDockerRun, unresolvedTarget);
            var actualEngineId = await ReadDockerEngineIdAsync(selectedDockerRun, dockerExecutable, dockerContext, dockerEngineIdOption);
            var dockerTarget = new DockerTarget(dockerExecutable, dockerContext, actualEngineId);
            var dockerRun = BindDockerTarget(rawDockerRun, dockerTarget);
            var directMatch = args[0] is "--match-mode" or "--plan-match-mode";
            var includeAutoRef = directMatch;
            if (args[0] is "--plan-windows-match" or "--plan-match-mode")
            {
                var plan = await BuildReadOnlyPlanAsync(root, output, includeAutoRef,
                    directMatchMode: directMatch, includeWindowsImages: args[0] == "--plan-windows-match",
                    run: dockerRun, dockerTarget: dockerTarget);
                Console.WriteLine(JsonSerializer.Serialize(plan, PreparationJsonContext.Default.ReadOnlyPlan));
                return 0;
            }
            await PrepareAsync(root, output, includeAutoRef, allowFetch, run: dockerRun, directMatchMode: directMatch,
                includeWindowsImages: !directMatch, approvedPlanFingerprint: approvedPlanFingerprint,
                approvedPlan: approvedPlan, approvedTargets: approvedTargets,
                validateApprovedPlanOnly: validateApprovedPlanOnly, dockerTarget: dockerTarget);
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
        Func<IReadOnlyList<string>, Task<bool>>? confirmFetch = null, bool directMatchMode = false,
        bool includeWindowsImages = false, string? approvedPlanFingerprint = null,
        ReadOnlyPlan? approvedPlan = null, IReadOnlyList<string>? approvedTargets = null,
        bool validateApprovedPlanOnly = false, DockerTarget? dockerTarget = null)
    {
        root = Path.GetFullPath(root);
        outputDirectory = Path.GetFullPath(outputDirectory);
        ValidateOwnedOutputDirectory(root, outputDirectory);
        run ??= RunProcessAsync;
        if (dockerTarget is not null) run = BindDockerTarget(run, dockerTarget);
        // Standalone callers need the lease while planning so parallel invocations cannot both
        // inspect and then generate the same missing outputs. The parent launcher already has
        // an approved plan, so its child takes the lease only after receiving that approval.
        using var standaloneOutputLease = approvedPlan is null ? AcquireOutputLease(outputDirectory) : null;
        var readOnlyPlan = approvedPlan ?? await BuildReadOnlyPlanAsync(root, outputDirectory, includeAutoRefAgent,
            directMatchMode, includeWindowsImages, run, dockerTarget);
        if (dockerTarget is not null &&
            (!string.Equals(readOnlyPlan.DockerExecutable, dockerTarget.Executable, StringComparison.Ordinal) ||
             !string.Equals(readOnlyPlan.DockerContext, dockerTarget.Context, StringComparison.Ordinal) ||
             !string.Equals(readOnlyPlan.DockerEngineId, dockerTarget.EngineId, StringComparison.Ordinal)))
            throw new InvalidOperationException("The approved fixed-input plan belongs to a different Docker CLI or Engine; no preparation was attempted.");
        if (approvedPlanFingerprint is not null &&
            !Fingerprint(readOnlyPlan).Equals(approvedPlanFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Fixed match inputs changed after the displayed approval plan; no fetch, generation, or match startup was attempted.");

        var targets = approvedTargets?.ToArray() ?? readOnlyPlan.FetchTargets.ToArray();
        if (!targets.SequenceEqual(readOnlyPlan.FetchTargets, StringComparer.Ordinal))
            throw new InvalidOperationException("The authorized match preparation targets do not match the approved plan; no fetch, generation, or match startup was attempted.");

        var approved = allowFetch || targets.Length == 0 || await (confirmFetch ?? ConfirmFetchAsync)(targets);
        if (!approved)
            throw new InvalidOperationException("Fixed match preparation was not approved; no image was pulled, output generated, or match started.");

        using var approvedOutputLease = approvedPlan is null ? null : AcquireOutputLease(outputDirectory);
        ValidateOwnedOutputDirectory(root, outputDirectory);
        if (dockerTarget is not null) await VerifyDockerEngineAsync(run, dockerTarget);
        PreparationPlan plan;
        try
        {
            plan = Inspect(root, outputDirectory, includeAutoRefAgent);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("AppHost output state changed after approval while waiting for the output lock; no fetch, generation, or match startup was attempted.", ex);
        }
        if (!DescribeMissingInputs(plan.Missing).SequenceEqual(readOnlyPlan.MissingInputs, StringComparer.Ordinal))
            throw new InvalidOperationException("AppHost output state changed after approval while waiting for the output lock; no fetch, generation, or match startup was attempted.");

        var stillMissingBuilderPins = await VerifyApprovedImageStateAsync(
            plan, readOnlyPlan, directMatchMode, includeWindowsImages, run);

        if (validateApprovedPlanOnly) return;

        if (plan.Missing.Count == 0) return;
        var missingDescription = string.Join(Environment.NewLine,
            plan.Missing.Select(pair => $"  {pair.Name}: sources '{pair.SourcePath}' -> '{pair.ArtifactPath}' and '{pair.ComparisonPath}'"));
        var missingSummary = $"Required inputs not yet available:{Environment.NewLine}{missingDescription}";
        var images = RequiredBuilderPins(plan.Missing, directMatchMode).ToList();
        var missingImages = images.Where(image => stillMissingBuilderPins.Contains(image.Reference)).ToList();
        if (missingImages.Count > 0)
        {
            if (dockerTarget is not null) await VerifyDockerEngineAsync(run, dockerTarget);
            var registry = await run("docker", ["--context", DockerContext, "info", "--format", "{{json .RegistryConfig}}"]);
            if (registry.ExitCode != 0) throw new InvalidOperationException($"Could not inspect Docker registry configuration: {registry.Stderr}");
            VerifyOfficialRegistryConfiguration(registry.Stdout);
            foreach (var image in missingImages)
            {
                if (dockerTarget is not null) await VerifyDockerEngineAsync(run, dockerTarget);
                var pull = await run("docker", ["--context", DockerContext, "pull", "--platform", "linux/amd64", image.Reference]);
                if (pull.ExitCode != 0) throw new InvalidOperationException($"Could not fetch fixed build image '{image.Reference}': {pull.Stderr.Trim()} {pull.Stdout.Trim()}".Trim());
                var inspect = await InspectPinnedImageAsync(run, image.Reference);
                if (inspect.ExitCode != 0 || !VerifyPinnedImageInspection(inspect.Stdout, image.Reference, image.PlatformDigest))
                    throw new InvalidDataException($"Fetched build image '{image.Reference}' did not match the fixed Linux/amd64 image.");
            }
        }

        var stage = Path.Combine(Path.GetTempPath(), $"duck-match-inputs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            ValidateOwnedOutputDirectory(root, outputDirectory);
            if (dockerTarget is not null) await VerifyDockerEngineAsync(run, dockerTarget);
            var repoMount = Path.GetFullPath(root);
            var stageMount = Path.GetFullPath(stage);
            var dockerArguments = new List<string>
            {
                "--context", DockerContext, "run", "--rm", "--platform", "linux/amd64", "--pull=never",
                "--network=none", "--read-only", "--tmpfs", "/tmp:rw,nosuid,nodev",
                "--volume", $"{repoMount}:/repo:ro", "--volume", $"{stageMount}:/out:rw",
            };
            if (plan.Missing.Any(pair => pair.Name == "CM4 Linux helper"))
            {
                if (dockerTarget is not null) await VerifyDockerEngineAsync(run, dockerTarget);
                var craneImage = directMatchMode ? MatchCraneBuilderImage : StandardCraneBuilderImage;
                var helper = await run("docker", [.. dockerArguments, "--entrypoint", "/bin/sh", craneImage,
                    "/repo/scripts/prepare-cm4-transport.sh", "/repo", "/out"]);
                if (helper.ExitCode != 0) throw new InvalidOperationException($"CM4 helper generation failed in the fixed Crane image '{craneImage}': {helper.Stderr.Trim()} {helper.Stdout.Trim()}".Trim() + Environment.NewLine + missingSummary);
            }
            if (plan.Missing.Any(pair => pair.Name == "AutoRef game-log agent"))
            {
                if (dockerTarget is not null) await VerifyDockerEngineAsync(run, dockerTarget);
                var agent = await run("docker", [.. dockerArguments, "--entrypoint", "/bin/sh", SumatraBuilderImage,
                    "/repo/scripts/prepare-autoref-game-log-agent.sh", "/repo", "/out"]);
                if (agent.ExitCode != 0) throw new InvalidOperationException($"AutoRef agent generation failed in the fixed Sumatra image: {agent.Stderr.Trim()} {agent.Stdout.Trim()}".Trim() + Environment.NewLine + missingSummary);
            }
            if (!ValidateGenerated(root, stage, plan.Missing))
                throw new InvalidDataException("Generated match inputs failed source and output comparison; existing files were left untouched." + Environment.NewLine + missingSummary);

            ValidateOwnedOutputDirectory(root, outputDirectory);
            if (dockerTarget is not null) await VerifyDockerEngineAsync(run, dockerTarget);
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

    private static async Task<HashSet<string>> VerifyApprovedImageStateAsync(PreparationPlan outputPlan, ReadOnlyPlan approvedPlan,
        bool directMatchMode, bool includeWindowsImages,
        Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> run)
    {
        var approvedMissingBuilders = approvedPlan.MissingBuilderImagePins.ToHashSet(StringComparer.Ordinal);
        var stillMissingApprovedBuilders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var builder in RequiredBuilderPins(outputPlan.Missing, directMatchMode))
        {
            var inspect = await InspectPinnedImageAsync(run, builder.Reference);
            if (inspect.ExitCode == 0)
            {
                if (!VerifyPinnedImageInspection(inspect.Stdout, builder.Reference, builder.PlatformDigest))
                    throw new InvalidDataException($"Fixed builder image '{builder.Reference}' changed after approval; no fetch or generation was attempted.");
            }
            else if (IsMissingImage(inspect.Stderr) && approvedMissingBuilders.Contains(builder.Reference))
            {
                // This exact pull was included in the user's approved plan and remains handled
                // by the existing bounded pull-and-verify path below.
                stillMissingApprovedBuilders.Add(builder.Reference);
            }
            else if (IsMissingImage(inspect.Stderr))
                throw new InvalidOperationException($"Fixed builder image '{builder.Reference}' became missing outside the approved plan; no fetch or generation was attempted.");
            else
                throw new InvalidOperationException($"Could not re-inspect fixed builder image '{builder.Reference}': {inspect.Stderr.Trim()} {inspect.Stdout.Trim()}".Trim());
        }

        if (!includeWindowsImages) return stillMissingApprovedBuilders;
        var approvedMissingRuntime = approvedPlan.MissingRuntimeImagePins.ToHashSet(StringComparer.Ordinal);
        foreach (var image in WindowsFixedImagePins)
        {
            var pinned = await InspectPinnedImageAsync(run, image.PinnedReference);
            var pinnedMissing = pinned.ExitCode != 0 && IsMissingImage(pinned.Stderr);
            if (pinned.ExitCode == 0)
            {
                if (!VerifyPinnedImageInspection(pinned.Stdout, image.PinnedReference, image.PlatformDigest))
                    throw new InvalidDataException($"Fixed runtime image '{image.PinnedReference}' changed after approval; no fetch or generation was attempted.");
                var defaultPinned = await InspectDefaultImageAsync(run, image.PinnedReference);
                if (defaultPinned.ExitCode != 0 ||
                    !VerifyDefaultPlatformImageInspection(defaultPinned.Stdout, image.PinnedReference, image.PlatformDigest))
                    throw new InvalidDataException($"Default fixed runtime image platform changed after approval for '{image.PinnedReference}'; no fetch or generation was attempted.");
            }
            else if (!pinnedMissing)
                throw new InvalidOperationException($"Could not re-inspect fixed runtime image '{image.PinnedReference}': {pinned.Stderr.Trim()} {pinned.Stdout.Trim()}".Trim());
            else if (!approvedMissingRuntime.Contains(image.PinnedReference))
                throw new InvalidOperationException($"Fixed runtime image '{image.PinnedReference}' became missing outside the approved plan; no fetch or generation was attempted.");

            if (image.Reference == image.PinnedReference) continue;
            var expectedTag = await InspectPinnedImageAsync(run, image.Reference);
            if (expectedTag.ExitCode == 0)
            {
                if (pinnedMissing)
                    throw new InvalidDataException($"Expected image tag '{image.Reference}' is present without its fixed digest reference; no pull or generation was attempted.");
                if (!VerifyPinnedImageInspection(expectedTag.Stdout, image.PinnedReference, image.PlatformDigest))
                    throw new InvalidDataException($"Expected image tag '{image.Reference}' changed after approval; no fetch or generation was attempted.");
                var defaultTag = await InspectDefaultImageAsync(run, image.Reference);
                if (defaultTag.ExitCode != 0 ||
                    !VerifyDefaultPlatformImageInspection(defaultTag.Stdout, image.PinnedReference, image.PlatformDigest))
                    throw new InvalidDataException($"Default image tag '{image.Reference}' changed after approval; no fetch or generation was attempted.");
            }
            else if (!IsMissingImage(expectedTag.Stderr))
                throw new InvalidOperationException($"Could not re-inspect expected image tag '{image.Reference}': {expectedTag.Stderr.Trim()} {expectedTag.Stdout.Trim()}".Trim());
        }
        return stillMissingApprovedBuilders;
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

    private static FileAttributes? GetInspectedPathAttributes(string path, string description,
        Func<string, FileAttributes>? inspectAttributes = null)
    {
        var fullPath = Path.GetFullPath(path);
        var chain = new Stack<string>();
        string? current = fullPath;
        while (current is not null)
        {
            chain.Push(current);
            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) break;
            current = parent;
        }
        var missing = false;
        FileAttributes? result = null;
        while (chain.Count > 0)
        {
            var entry = chain.Pop();
            FileAttributes attributes;
            try { attributes = (inspectAttributes ?? File.GetAttributes)(entry); }
            catch (FileNotFoundException) { missing = true; continue; }
            catch (DirectoryNotFoundException) { missing = true; continue; }
            catch (Exception ex)
            {
                throw new InvalidDataException($"The {description} could not be inspected at '{entry}'; no files were changed.", ex);
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"The {description} contains a symlink or reparse point at '{entry}'; no files were changed.");
            if (chain.Count > 0 && (attributes & FileAttributes.Directory) == 0)
                throw new InvalidDataException($"The {description} has a non-directory ancestor at '{entry}'; no files were changed.");
            result = attributes;
        }
        return missing ? null : result;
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

[JsonSerializable(typeof(MatchInputPreparation.ReadOnlyPlan))]
[JsonSerializable(typeof(string[]))]
internal partial class PreparationJsonContext : JsonSerializerContext { }
