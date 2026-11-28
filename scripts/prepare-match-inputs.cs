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
    internal const string CraneBuilderImage =
        "ghcr.io/ibis-ssl/crane@sha256:db6ab99009f98003c2f078e5d0820004a8e726c7a293965e7022ecfdb1bb2a49";
    internal const string CraneBuilderPlatformDigest = "sha256:ce12b180bc689c792178b9c0990038f5f3acab9fd461f914356167cd170d47ac";
    internal const string SumatraBuilderImage = "tigersmannheim/sumatra:latest";
    internal const string SumatraBuilderImageId = "sha256:0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c";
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

    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length is < 1 or > 2 || args[0] is not ("--windows-match" or "--match-mode"))
                throw new ArgumentException("Usage: dotnet run --file scripts/prepare-match-inputs.cs -- --windows-match|--match-mode [--allow-fetch]");
            var allowFetch = args.Length == 2 && args[1] == "--allow-fetch";
            if (args.Length == 2 && !allowFetch) throw new ArgumentException("Only --allow-fetch may follow the preparation mode.");
            var root = FindRoot();
            var output = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
            await PrepareAsync(root, output, includeAutoRefAgent: args[0] == "--match-mode", allowFetch);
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
        Func<IReadOnlyList<string>, Task<bool>>? confirmFetch = null)
    {
        root = Path.GetFullPath(root);
        outputDirectory = Path.GetFullPath(outputDirectory);
        var plan = Inspect(root, outputDirectory, includeAutoRefAgent);
        if (plan.Missing.Count == 0) return;
        var missingDescription = string.Join(Environment.NewLine,
            plan.Missing.Select(pair => $"  {pair.Name}: sources '{pair.SourcePath}' -> '{pair.ArtifactPath}' and '{pair.ComparisonPath}'"));
        var missingSummary = $"Required inputs not yet available:{Environment.NewLine}{missingDescription}";
        run ??= RunProcessAsync;
        var images = new List<(string Reference, string ExpectedImageId, string ExpectedPlatformDigest)>
        {
            (CraneBuilderImage, "", CraneBuilderPlatformDigest),
        };
        if (includeAutoRefAgent) images.Add((SumatraBuilderImage, SumatraBuilderImageId, ""));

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
            var approved = allowFetch || await (confirmFetch ?? ConfirmFetchAsync)(targets);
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
            var helper = await run("docker", [.. dockerArguments, "--entrypoint", "/bin/sh", CraneBuilderImage,
                "/repo/scripts/prepare-cm4-transport.sh", "/repo", "/out"]);
            if (helper.ExitCode != 0) throw new InvalidOperationException($"CM4 helper generation failed in the fixed Crane image: {helper.Stderr.Trim()} {helper.Stdout.Trim()}".Trim() + Environment.NewLine + missingSummary);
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
