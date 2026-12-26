using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aspire.Hosting;
using Duck.Testing.DevelopmentUdpTransfer;
using Microsoft.Extensions.Configuration;

namespace Duck.Testing.AppHost;

/// <summary>Prepares the run-scoped fixture and records the local images used by the Windows development match.</summary>
internal static class WindowsDevelopmentMatchInputs
{
    internal const string SimulatorTag = FixedMatchDocker.SimulatorTag;
    internal const string Cm4Tag = FixedMatchDocker.Cm4Tag;
    internal const string CraneTag = FixedMatchDocker.CraneTag;
    internal const string DockerContext = FixedMatchDocker.DockerContext;
    internal const string RecordingDirectoryVariable = UdpTransfer.WindowsMatchRecordingDirectoryVariable;
    private const string ManifestInspectionRequirements =
        "Use Docker Desktop with Engine API 1.49 or later and the containerd image store (Settings > General > Use containerd for pulling and storing images), then rerun --play-match.";

    internal static bool HasManifestDigest(string? digest) =>
        digest is not null && Regex.IsMatch(digest, @"\Asha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    /// <summary>Windows 標準試走に限る Crane の別録画を読み、旧設定で未指定なら無効にします。</summary>
    internal static bool ReadCraneRecordingEnabled(IConfiguration configuration) =>
        ReadSwitch(configuration, AppHostYaml.WindowsMatchCraneRecordingEnabledKey, false);

    /// <summary>Windows 標準試合で得点後にボールを中央へ戻すかを読み、旧設定で未指定なら有効にします。</summary>
    internal static bool ReadGoalCenterPlacement(IConfiguration configuration, bool standardWindowsMatch) =>
        standardWindowsMatch && ReadSwitch(configuration, AppHostYaml.GoalCenterPlacementKey, true);

    /// <summary>Windows 標準試合の正式配置補助を切り替えます。未指定時と診断起動では従来どおり有効です。</summary>
    internal static bool ReadOfficialBallPlacement(IConfiguration configuration, bool standardWindowsMatch) =>
        !standardWindowsMatch || ReadSwitch(configuration, AppHostYaml.OfficialBallPlacementKey, true);

    private static bool ReadSwitch(IConfiguration configuration, string key, bool defaultValue)
    {
        var value = configuration[key];
        if (value is null) return defaultValue;
        if (!bool.TryParse(value, out var enabled))
            throw new InvalidOperationException($"{key} must be true or false.");
        return enabled;
    }

    internal static WindowsMatchRecordingSetup PrepareRecording(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException(
                $"Windows match recording is required, but its output directory is unavailable: {directory}", exception);
        }

        return new WindowsMatchRecordingSetup(
            new Dictionary<string, string>(StringComparer.Ordinal) { [RecordingDirectoryVariable] = "/recording" },
            [new ComposeBindMount(directory, "/recording", ReadOnly: false)]);
    }

    internal static (int HalfSeconds, int HalfTimeSeconds, TimeSpan MaximumDuration) ReadTiming(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var half = ReadSeconds("HalfSeconds", configuration["Testing:WindowsMatch:HalfSeconds"], 1, 300);
        var pause = ReadSeconds("HalfTimeSeconds", configuration["Testing:WindowsMatch:HalfTimeSeconds"] ?? "2", 0, 60);
        return (half, pause, TimeSpan.FromSeconds(WindowsMatchTiming.MaximumSeconds(half, pause)));

        static int ReadSeconds(string name, string? value, int min, int max)
        {
            if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                || seconds < min || seconds > max)
                throw new InvalidOperationException($"Testing:WindowsMatch:{name} must be an integer from {min} to {max}.");
            return seconds;
        }
    }

    internal static IReadOnlyList<ComposeBindMount> PrepareFixture(string directory, string fixtures, string yellowTeam, int halfSeconds = 45,
        bool reverseInitialSides = false, int halfTimeSeconds = 2, bool recordErForceRefereeEvents = false)
    {
        if (halfTimeSeconds is < 0 or > 60)
            throw new ArgumentOutOfRangeException(nameof(halfTimeSeconds));
        if (halfSeconds is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(halfSeconds));
        var game = File.ReadAllText(Path.Combine(fixtures, "ssl-game-controller-match.yaml"));
        var lines = game.Split('\n');
        var normal = Array.FindIndex(lines, line => line.TrimEnd('\r') == "  normal:");
        var overtime = Array.FindIndex(lines, line => line.TrimEnd('\r') == "  overtime:");
        if (normal < 0 || overtime <= normal)
            throw new InvalidDataException("The shared Game Controller fixture has no normal half section.");
        SetNormalDuration("half-duration", halfSeconds);
        SetNormalDuration("half-time-duration", halfTimeSeconds);

        void SetNormalDuration(string name, int seconds)
        {
            var matches = Enumerable.Range(normal + 1, overtime - normal - 1)
                .Where(i => lines[i].StartsWith($"    {name}:", StringComparison.Ordinal)).ToArray();
            if (matches.Length != 1) throw new InvalidDataException($"The normal {name} is missing or ambiguous.");
            lines[matches[0]] = $"    {name}: {seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}s";
        }

        var prepare = Array.FindIndex(lines, line => line.StartsWith("  prepare-timeout:", StringComparison.Ordinal));
        if (prepare < 0)
            throw new InvalidDataException("The shared Game Controller fixture has no prepare-timeout.");
        // NORMAL_START retains the KICKOFF phase until the controller releases it. Give a
        // stationary kickoff time to reach RUNNING inside the initial ten-second window.
        lines[prepare] = "  prepare-timeout: 3s";
        var configPath = Path.Combine(directory, "ssl-game-controller.yaml");
        File.WriteAllText(configPath, string.Join('\n', lines));

        var state = JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, "state-store-initial.json.stream")))!;
        var teams = state["state"]!["teamState"]!;
        teams["YELLOW"]!["name"] = yellowTeam;
        teams["BLUE"]!["name"] = "Blue";
        if (reverseInitialSides)
        {
            teams["BLUE"]!["onPositiveHalf"] = true;
            teams["YELLOW"]!["onPositiveHalf"] = false;
        }
        state["change"]!["updateTeamStateChange"]!["teamName"] = yellowTeam;
        var statePath = Path.Combine(directory, "state-store.json.stream");
        File.WriteAllText(statePath, state.ToJsonString() + "\n");

        var enginePath = Path.Combine(directory, "match-engine.json");
        var engineFixturePath = Path.Combine(fixtures, "engine-config-initial.json");
        if (recordErForceRefereeEvents)
        {
            var engine = JsonNode.Parse(File.ReadAllText(engineFixturePath))!.AsObject();
            var autoRefConfigs = engine["autoRefConfigs"]?.AsObject() ?? new JsonObject();
            var behavior = new JsonObject();
            foreach (var eventType in GameEvent.Descriptor.FindFieldByName("type").EnumType.Values)
                behavior[eventType.Name] = "BEHAVIOR_LOG";
            autoRefConfigs[ErForceAutoRefIdentifier] = new JsonObject { ["gameEventBehavior"] = behavior };
            if (engine["autoRefConfigs"] is null)
                engine["autoRefConfigs"] = autoRefConfigs;
            File.WriteAllText(enginePath, engine.ToJsonString() + "\n");
        }
        else
        {
            File.Copy(engineFixturePath, enginePath);
        }
        return
        [
            new(configPath, "/config/ssl-game-controller.yaml", ReadOnly: true),
            new(statePath, "/tmp/state-store.json.stream", ReadOnly: false),
            new(enginePath, "/tmp/match-engine.json", ReadOnly: false),
        ];
    }

    internal const string VisionViewerService = "vision-viewer";
    internal const string VisionViewerEndpoint = "vision-viewer-http";
    internal const int VisionViewerPort = 18082;

    internal static void AddVisionViewer(ComposeSimulationStack stack, IDistributedApplicationBuilder builder,
        string fixtureDirectory)
    {
        var configPath = Path.Combine(fixtureDirectory, "ibis-vision-viewer.json");
        // Match traffic uses different ports from the viewer's defaults.
        // Keep optional automatic simulator controls disabled.
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            visionPort = 10020,
            trackedPort = 11010,
            refereePort = 11003,
            simAddress = "127.0.0.1",
            autoBallPlacementEnabled = false,
            autoCenterAfterGoalEnabled = false,
        }));
        var view = stack.AddService(builder, VisionViewerService, VisionViewerService,
            FixedMatchDocker.VisionViewerReference,
            command: ["-address", $":{VisionViewerPort}"],
            mounts: [new ComposeBindMount(configPath, "/config.json", ReadOnly: true)],
            endpoints: [new ComposeServiceEndpoint(VisionViewerEndpoint, VisionViewerPort, ProtocolType.Tcp)]);
        stack.AddPublishedEndpoint(view, VisionViewerEndpoint, VisionViewerPort, ProtocolType.Tcp);
    }

    internal const string TigersTrackerService = "tracker-tigers";
    internal const string ErForceTrackerService = "tracker-erforce";
    internal const int AutoRefTrackerPort = 10010;
    internal const int BlueTrackerPort = 10011;
    internal const int PassiveRefereePort = 11033;
    internal const int TigersTrackerPort = 11011;
    internal const int ErForceTrackerPort = 11012;
    /// <summary>Game Controller の設定で ER-Force の自動審判を指定する識別名です。</summary>
    internal const string ErForceAutoRefIdentifier = "ER-Force";
    private const string RefereeUdpPort = "11003";

    internal static void AddPassiveTrackers(ComposeSimulationStack stack, IDistributedApplicationBuilder builder,
        string appHostDirectory, bool recordErForceRefereeEvents = false)
    {
        var fixture = Path.Combine(appHostDirectory, "Fixtures", "simulation_protocol_comparison.xml");
        if (!File.Exists(fixture))
            throw new FileNotFoundException("TIGERs tracker fixture is missing.", fixture);

        stack.AddService(builder, TigersTrackerService, TigersTrackerService, FixedMatchDocker.TigersTrackerReference,
            command: ["--headless", "--moduli", "simulation_protocol_comparison",
                "--visionAddress", "224.5.23.2:10020", "--refereeAddress", "224.5.23.1:11003",
                "--trackerAddress", $"224.5.23.2:{TigersTrackerPort}"],
            mounts: [new ComposeBindMount(fixture, "/Sumatra/config/moduli/simulation_protocol_comparison.xml",
                ReadOnly: true)]);
        // Standard matches preconfigure ER-Force as log-only. Other entry points keep it isolated.
        stack.AddService(builder, ErForceTrackerService, ErForceTrackerService, FixedMatchDocker.ErForceTrackerReference,
            command: ["--vision-port", "10020", "--tracker-port",
                ErForceTrackerPort.ToString(System.Globalization.CultureInfo.InvariantCulture), "--gc-port",
                recordErForceRefereeEvents ? RefereeUdpPort : PassiveRefereePort.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
    }

    private static bool IsObserverImage(string service) =>
        service is VisionViewerService or TigersTrackerService or ErForceTrackerService;

    internal static void VerifyPublishedTransferDockerfile(string buildContext) =>
        FixedMatchDocker.VerifyTransferDockerfile(buildContext);

    internal static async Task<WindowsMatchPreflight> ReadImagesAsync(ComposeSimulationStack stack,
        string engineId, IComposeCommandRunner runner, CancellationToken cancellationToken, bool prepareMissing = false)
    {
        if (stack.DockerContextName != DockerContext)
            throw new InvalidOperationException($"The development match requires the active '{DockerContext}' context.");

        var engine = await RunDockerAsync(stack, runner,
            ["info", "--format", "{{.ID}}|{{.OSType}}|{{.Architecture}}|{{.ServerVersion}}|{{.OperatingSystem}}"],
            cancellationToken).ConfigureAwait(false);
        var info = engine.Split('|');
        if (info.Length != 5 || info[0] != engineId || info[1] != "linux" ||
            info[2] is not ("x86_64" or "amd64") || !info[4].StartsWith("Docker Desktop", StringComparison.Ordinal))
            throw new InvalidOperationException("The selected Docker engine must be unchanged and support Linux amd64.");

        var transfer = stack.Services.Single(service => service.ServiceName == "development-udp-transfer");
        if (prepareMissing || stack.WindowsMatchEngineId is not null)
            VerifyPublishedTransferDockerfile(transfer.BuildContext!);
        var dockerfile = File.ReadLines(Path.Combine(transfer.BuildContext!, "Dockerfile"))
            .First(line => line.StartsWith("FROM ", StringComparison.Ordinal));
        var baseReference = dockerfile.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
        if (!baseReference.Contains("@sha256:", StringComparison.Ordinal))
            throw new InvalidDataException("The development UDP transfer Dockerfile must pin its base by digest.");

        var references = stack.Services.Where(service => service.Image is not null)
            .Select(service => (Service: service.ServiceName, Reference: service.Image!))
            .Append((Service: "transfer-base", Reference: baseReference)).ToArray();
        var coreReferences = references.Where(reference => !IsObserverImage(reference.Service) && reference.Service is not ("tigers-blue" or "autoref-tigers")).ToArray();
        if (coreReferences.Length != 5)
            throw new InvalidOperationException("The development match requires the four perimeter images and the transfer base.");

        async Task<(int, string, string)> Run(string[] args)
        {
            var result = await runner.RunAsync(stack.DockerExecutable, ["--context", DockerContext, .. args], cancellationToken);
            return (result.ExitCode, result.StandardOutput, result.StandardError);
        }

        var evidence = new List<FixedMatchDocker.ImageEvidence>();
        if (prepareMissing)
        {
            // The launcher pulls observation tools separately from the core match images.
            var configuredImages = FixedMatchDocker.CreateConfiguredTagImages(coreReferences);
            var inspection = await FixedMatchDocker.InspectAsync(Run, engineId,
                images: configuredImages, useConfiguredTags: true);
            if (inspection.Engine != engine || inspection.Missing.Length > 0)
                throw new InvalidOperationException("Docker inputs changed after tag preparation. Rerun the launcher to inspect the configured tags again.");
            evidence.AddRange(inspection.Present);
            foreach (var (service, reference) in references.Where(item => IsObserverImage(item.Service)))
                evidence.Add(await FixedMatchDocker.InspectImageAsync(Run, service, reference, strict: true));
            foreach (var image in evidence.Where(image => image.Service != "transfer-base"))
                stack.Services.Single(item => item.ServiceName == image.Service).UsePreparedImage(image.Reference);
            transfer.UsePreparedPlatform();
        }
        else
        {
            foreach (var (service, reference) in references)
            {
                try
                {
                    evidence.Add(await FixedMatchDocker.InspectImageAsync(Run, service, reference, strict: false));
                }
                catch (FixedMatchDocker.AcquisitionFailureException exception)
                    when (stack.WindowsMatchEngineId is not null && !cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidDataException($"Could not inspect the image ID or linux/amd64 Descriptor.digest for '{reference}' ({service}). {ManifestInspectionRequirements}", exception);
                }
            }
        }

        if (stack.WindowsMatchEngineId is not null)
        {
            foreach (var image in evidence.Where(image => image.Service != "transfer-base"))
            {
                if (!HasManifestDigest(image.PlatformDigest))
                    throw new InvalidDataException($"Windows match image '{image.Reference}' ({image.Service}) did not provide a valid linux/amd64 Descriptor.digest from docker image inspect --platform. {ManifestInspectionRequirements}");
            }
        }

        var images = evidence.Select(image => new WindowsMatchImage(image.Service, image.Reference, image.DefaultImageId,
            image.Platform, image.RepoDigests, image.PlatformDigest, image.PlatformImageId)).ToArray();
        return new(DockerContext, engineId, info[3], info[4], images);
    }

    internal static async Task<string> RunDockerAsync(ComposeSimulationStack stack, IComposeCommandRunner runner,
        string[] arguments, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(stack.DockerExecutable,
            ["--context", stack.DockerContextName!, .. arguments], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw CreateDockerFailureException(arguments[0], result.ExitCode, result.StandardError);
        return result.StandardOutput.Trim();
    }

    internal static InvalidOperationException CreateDockerFailureException(
        string commandName, int exitCode, string standardError) =>
        new($"Docker {commandName} failed ({exitCode}): {standardError.Trim()}");
}

internal sealed record WindowsMatchPreflight(string DockerContext, string EngineId, string EngineVersion, string EngineOperatingSystem,
    IReadOnlyList<WindowsMatchImage> Images);

internal sealed record WindowsMatchRecordingSetup(
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<ComposeBindMount> Mounts);

internal sealed record WindowsMatchImage(string Service, string Reference, string DefaultImageId, string Platform,
    string[] RepoDigests, string? PlatformDigest, string PlatformImageId);
