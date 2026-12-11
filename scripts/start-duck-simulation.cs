// Run from the repository root with: dotnet run --file scripts/start-duck-simulation.cs [-- --persistent|--stop-persistent ...]
// This .NET 10 file-based app prepares and starts Duck's base AppHost without a PowerShell dependency.
using System.Diagnostics;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

#if !DUCK_LAUNCHER_TESTS && !DUCK_APPHOST
return await Launcher.RunAsync(args);
#endif

#if !DUCK_APPHOST
/// <summary>Windows の開発用 Duck シミュレーションを起動・停止するスクリプト処理です。</summary>
static class Launcher
{
    private const string StackLockName = "duck-aspire-stack.lock";
    private const string TransferProjectDirectory = "Testing/Duck.Testing.DevelopmentUdpTransfer";
    private static readonly ProtoSubmodule[] RequiredProtoSubmodules =
    [
        new("ssl-game-controller", "SslProto/src/external/ssl-game-controller", "9b0765fe7a07a55124f6ee957d4559348462d227"),
        new("ssl-simulation-protocol", "SslProto/src/external/ssl-simulation-protocol", "1e719a8d410cc84847ec69104da44fed13738291"),
    ];

    /// <summary>引数を解釈し、ローカル Duck シミュレーションの起動または停止を実行します。</summary>
    /// <param name="args">起動モードやスタック ID を指定するコマンドライン引数です。</param>
    /// <returns>処理の終了コードです。</returns>
    /// <exception cref="ArgumentException">引数の組み合わせまたは値が無効です。</exception>
    /// <exception cref="InvalidOperationException">必要な実行環境やリポジトリを確認できません。</exception>
    public static async Task<int> RunAsync(string[] args, [CallerFilePath] string sourceFile = "")
    {
        FixedMatchDocker.AcquisitionDiagnosticJournal? preparationJournal = null;
        FreshDotnetCacheWorkspace? freshCacheWorkspace = null;
        string? pinnedDockerConfig = null;
        DirectoryInfo? windowsMatchDockerConfig = null;
        string? cleanCacheApprovedEngineId = null;
        string? cleanCacheApprovedSourceCommit = null;
        Func<Task<(string Head, bool Clean)>>? readCleanCacheCloneState = null;
        var cleanCacheAcquisitionStarted = false;
        var preparationCompleted = false;
        var startupStarted = false;
        var startupFinished = false;
        try
        {
            var options = Options.Parse(args);
            var root = FindRepositoryRoot(sourceFile);
            var docker = FindDocker();
            if (options.StopPersistent)
            {
                await StopPersistentAsync(docker, options.StackId);
                return 0;
            }

            EnsureWindows();
            var dotnet = FindExecutable("dotnet") ?? throw new InvalidOperationException(".NET SDK 10.0 is required; dotnet was not found.");
            var sdkList = await CaptureAsync(dotnet, "--list-sdks");
            if (sdkList.ExitCode != 0 || !sdkList.Stdout.Split('\n').Any(line => line.TrimStart().StartsWith("10.0.", StringComparison.Ordinal)))
                throw new InvalidOperationException(".NET SDK 10.0 is required. This launcher does not install software.");

            if (options.FreshCacheVerification && !options.AcquireFromCleanCache)
                return await RunFreshCacheVerificationAsync(root, dotnet, RunCheckedAsync, options.ClearDockerCache,
                    async command => await CaptureAsync(docker, ["--context", FixedMatchDocker.DockerContext, .. command], root, null),
                    (prompt, expected) =>
                    {
                        Console.WriteLine(prompt);
                        if (Console.IsInputRedirected) return Task.FromResult<string?>(null);
                        Console.Write($"Type exactly '{expected}': ");
                        return Task.FromResult(Console.ReadLine());
                    });

            if (options.AcquireFromCleanCache)
            {
                var gitEnvironmentForFreshCache = CreateRestrictedGitEnvironment();
                var freshCacheSettings = FixedMatchDocker.ResolveLauncherImageSettings(root,
                    Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                        .Select(entry => new KeyValuePair<string, string?>((string)entry.Key, (string?)entry.Value)),
                    standardMatch: false, allowTagOverrides: true);
                var freshCacheImages = FixedMatchDocker.CreateConfiguredTagImages(freshCacheSettings);
                readCleanCacheCloneState = async () =>
                {
                    var head = (await RunGitAsync(root, gitEnvironmentForFreshCache, "rev-parse", "HEAD")).Trim();
                    var status = await RunGitAsync(root, gitEnvironmentForFreshCache, MatchGitStatusArguments);
                    return (head, string.IsNullOrWhiteSpace(status));
                };
                var session = await PrepareFreshCacheAcquisitionAsync(root, dotnet, options.VerifiedEngineId!,
                    options.VerifiedDockerEndpoint!, freshCacheImages, RunCheckedAsync, readCleanCacheCloneState!,
                    async () =>
                    {
                        var protoPlan = await InspectProtoPreparationReadOnlyPlanAsync(root, gitEnvironmentForFreshCache);
                        await PrepareAndValidateProtoSubmodulesAsync(root, gitEnvironmentForFreshCache,
                            prepareMissing: true, fetchMissing: FetchProtoStoreAsync,
                            approvedTargets: protoPlan.MissingStores.ToArray(),
                            approvedLocalWorkingCopies: protoPlan.LocalWorkingCopies.ToArray());
                    },
                    (workspace, endpoint) => PreparePinnedDockerConfigAsync(workspace, docker, root, endpoint,
                        command => CaptureAsync(docker, ["--context", FixedMatchDocker.DockerContext, .. command], root, null)),
                    runner => FreshCacheDockerCleanup.ReadSnapshotAsync(freshCacheImages, runner, FixedMatchDocker.DockerContext),
                    Console.WriteLine);
                freshCacheWorkspace = session.Workspace;
                pinnedDockerConfig = session.DockerConfigPath;
                cleanCacheApprovedEngineId = session.EngineId;
                cleanCacheApprovedSourceCommit = session.SourceCommit;
            }

            var stackId = options.Persistent ? options.StackId : $"local-{DateTime.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}";
            ValidateStackId(stackId);
            var runId = stackId;
            var lifetime = options.Persistent ? "persistent" : "session";
            var mode = options.StartupTestingMode;
            var artifactDirectory = Path.Combine(root, "artifacts", "duck-simulation", stackId);
            var launchId = $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}";
            var gitEnvironment = CreateRestrictedGitEnvironment();
            var protoPreflight = options.PlayMatch || options.PrepareMissing || options.DockerMatch
                ? await InspectProtoPreparationReadOnlyPlanAsync(root, gitEnvironment)
                : null;
            var sourceCommit = options.RequiresCleanCheckout
                ? (await RunGitAsync(root, gitEnvironment, "rev-parse", "HEAD")).Trim()
                : null;
            var initialStatus = options.RequiresCleanCheckout
                ? await RunGitAsync(root, gitEnvironment, MatchGitStatusArguments)
                : string.Empty;
            if (options.RequiresCleanCheckout &&
                !IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root, initialStatus,
                    protoPreflight?.LocalWorkingCopies ?? []))
                throw new InvalidOperationException("Match modes require a clean checkout so the recorded commit identifies the source.");
            if (cleanCacheApprovedSourceCommit is not null)
                FreshCacheDockerCleanup.EnsureApprovedCleanHead(cleanCacheApprovedSourceCommit,
                    (sourceCommit!, string.IsNullOrWhiteSpace(initialStatus)), "after verification setup");

            if (options.PrepareMissing || options.DockerMatch)
            {
                Directory.CreateDirectory(artifactDirectory);
                var attemptId = Guid.NewGuid();
                preparationJournal = new FixedMatchDocker.AcquisitionDiagnosticJournal(
                    Path.Combine(artifactDirectory, $"fixed-input-acquisition-{launchId}.jsonl"), attemptId, launchId, stackId);
            }

            string? preparedEngineId = null;
            string[] appHostArguments = [];
            if (options.PrepareMissing || options.DockerMatch)
            {
                FixedMatchDocker.ImageSettings? settings = null;
                async Task<(int, string, string)> RunDocker(string[] arguments) =>
                    await CaptureAsync(docker, DockerInvocationPrefix(pinnedDockerConfig, FixedMatchDocker.DockerContext, arguments), root,
                        freshCacheWorkspace?.ProcessEnvironment);
                async Task<MatchPreparationPlan> InspectPlan(FixedMatchDocker.AcquisitionStage inspectionStage)
                {
                    settings = FixedMatchDocker.ResolveLauncherImageSettings(root,
                        Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                            .Select(entry => new KeyValuePair<string, string?>((string)entry.Key, (string?)entry.Value)),
                        standardMatch: options.DockerMatch,
                        allowTagOverrides: options.WindowsMatchDiagnostic);
                    var images = options.WindowsMatchDiagnostic
                        ? FixedMatchDocker.CreateConfiguredTagImages(settings)
                        : options.DockerMatch ? FixedCm4TransportHelper.GetPreparationImages(root) : FixedMatchDocker.FixedImages;
                    var protoPlan = await InspectProtoPreparationReadOnlyPlanAsync(root, gitEnvironment);
                    if (!options.DockerMatch)
                        FixedMatchDocker.VerifyTransferDockerfile(Path.Combine(root, TransferProjectDirectory));
                    var activeContext = pinnedDockerConfig is null
                        ? await CaptureAsync(docker, ["context", "show"], root, null)
                        : (ExitCode: 0, Stdout: await ReadDockerEndpointAsync(docker, root, pinnedDockerConfig), Stderr: string.Empty);
                    var expectedContextValue = pinnedDockerConfig is null ? FixedMatchDocker.DockerContext : options.VerifiedDockerEndpoint;
                    if (activeContext.ExitCode != 0 || activeContext.Stdout.Trim() != expectedContextValue)
                        throw new FixedMatchDocker.AcquisitionFailureException(inspectionStage,
                            FixedMatchDocker.AcquisitionReasonCode.DockerCommandFailed,
                            $"The selected Docker endpoint no longer matches the approved local target. ReasonCode=DockerCommandFailed.");
                    var dockerInspection = await FixedMatchDocker.InspectAsync(RunDocker, cleanCacheApprovedEngineId, images: images,
                            requirePlatformReferences: options.DockerMatch, failureStage: inspectionStage,
                            useConfiguredTags: options.WindowsMatchDiagnostic);
                    if (options.AcquireFromCleanCache &&
                        (dockerInspection.EngineId != cleanCacheApprovedEngineId ||
                         (cleanCacheAcquisitionStarted ? dockerInspection.Missing.Length != 0 : dockerInspection.Missing.Length != images.Count)))
                        throw new InvalidOperationException("Clean-cache acquisition stopped because the approved engine or absent-reference precondition changed.");
                    return new(protoPlan.MissingStores.ToArray(), dockerInspection)
                    { LocalWorkingCopies = protoPlan.LocalWorkingCopies.ToArray() };
                }

                preparedEngineId = await PrepareMatchInputsWithDiagnosticsAsync(InspectPlan,
                    approved => PrepareAndValidateProtoSubmodulesAsync(root, gitEnvironment, prepareMissing: true,
                        fetchMissing: FetchProtoStoreAsync, approvedTargets: approved.Proto,
                        approvedLocalWorkingCopies: approved.LocalWorkingCopies),
                    (plan, attemptId, recordDiagnostic) => FixedMatchDocker.AcquireAsync(RunDocker, plan, async () =>
                    {
                        if (options.AcquireFromCleanCache && freshCacheWorkspace is not null)
                        {
                            var cloneState = await readCleanCacheCloneState!();
                            FreshCacheDockerCleanup.EnsureApprovedCleanHead(cleanCacheApprovedSourceCommit!, cloneState,
                                "before image acquisition");
                            freshCacheWorkspace.VerifyOwnership();
                            var currentContext = await ReadDockerEndpointAsync(docker, root, pinnedDockerConfig!);
                            if (currentContext != options.VerifiedDockerEndpoint)
                                throw new InvalidOperationException("The private Docker context no longer maps to the approved local endpoint.");
                            if (!cleanCacheAcquisitionStarted)
                            {
                                var currentSnapshot = await FreshCacheDockerCleanup.ReadSnapshotAsync(
                                    FixedMatchDocker.CreateConfiguredTagImages(settings!), RunDocker, FixedMatchDocker.DockerContext);
                                FreshCacheDockerCleanup.ValidateCleanCacheSnapshot(currentSnapshot, cleanCacheApprovedEngineId!,
                                    options.VerifiedDockerEndpoint!, FixedMatchDocker.CreateConfiguredTagImages(settings!));
                                cleanCacheAcquisitionStarted = true;
                            }
                        }
                        var currentProto = await InspectProtoPreparationReadOnlyPlanAsync(root, gitEnvironment);
                        if (currentProto.MissingStores.Count != 0 || currentProto.LocalWorkingCopies.Count != 0)
                            throw new InvalidOperationException("Proto inputs changed before the next Docker image pull. No further Docker images were acquired.");
                        }, images: options.WindowsMatchDiagnostic
                            ? FixedMatchDocker.CreateConfiguredTagImages(settings!)
                            : options.DockerMatch ? FixedCm4TransportHelper.GetPreparationImages(root) : FixedMatchDocker.FixedImages,
                        requirePlatformReferences: options.DockerMatch, attemptId: attemptId, recordDiagnostic: recordDiagnostic,
                        useConfiguredTags: options.WindowsMatchDiagnostic),
                    () => Console.IsInputRedirected || Console.IsOutputRedirected,
                    Console.ReadLine, Console.WriteLine,
                    preparationJournal!.Record, options.DockerMatch, preparationJournal!.AttemptId,
                    autoApprove: options.AutoPrepareMissing);
                preparationCompleted = true;
                appHostArguments = settings!.CreateAppHostArguments(options.DockerMatch);
                if (options.DockerMatch)
                {
                    await FixedAutoRefGameLogAgent.EnsureAsync(root, arguments =>
                        CaptureAsync(docker, DockerInvocationPrefix(pinnedDockerConfig, FixedMatchDocker.DockerContext, arguments), root,
                            freshCacheWorkspace?.ProcessEnvironment));
                    await FixedCm4TransportHelper.EnsureAsync(root, arguments =>
                        CaptureAsync(docker, DockerInvocationPrefix(pinnedDockerConfig, FixedMatchDocker.DockerContext, arguments), root,
                            freshCacheWorkspace?.ProcessEnvironment));
                }
            }
            else if (options.PlayMatch)
            {
                await PrepareAndValidateProtoSubmodulesAsync(root, gitEnvironment, prepareMissing: true,
                    fetchMissing: FetchProtoStoreAsync, approvedTargets: protoPreflight!.MissingStores,
                    approvedLocalWorkingCopies: protoPreflight.LocalWorkingCopies);
            }
            else
                await PrepareAndValidateProtoSubmodulesAsync(root, gitEnvironment);

            var windowsMatchCraneTag = options.PlayMatch ? FixedMatchDocker.ResolveWindowsMatchCraneTag(
                Environment.GetEnvironmentVariable("Testing__Crane__ImageTag") ??
                Environment.GetEnvironmentVariable("Testing:Crane:ImageTag")) : null;
            WindowsMatchDockerSession? windowsMatchDocker = null;
            if (options.PlayMatch)
            {
                windowsMatchDockerConfig = Directory.CreateTempSubdirectory("duck-windows-match-docker-");
                PrepareWindowsMatchDockerCliConfig(Path.GetFullPath(ResolveDockerConfigDirectory(), root),
                    windowsMatchDockerConfig.FullName);
                windowsMatchDocker = await WindowsMatchDockerSession.PrepareAsync(windowsMatchDockerConfig.FullName,
                    (command, env) => CaptureAsync(docker, command, root, env));
                foreach (var command in BuildWindowsMatchPullCommands(options, windowsMatchCraneTag))
                    await RunDockerCheckedAsync(windowsMatchDocker.RunAsync, command, $"Prepare match image: {command[^1]}");
            }
            else if (options.WindowsMatchDiagnostic)
            {
                foreach (var command in BuildWindowsMatchPullCommands(options, windowsMatchCraneTag))
                    await RunCheckedAsync(docker, DockerInvocationPrefix(pinnedDockerConfig, FixedMatchDocker.DockerContext,
                        command), root, freshCacheWorkspace?.ProcessEnvironment, $"Prepare match image: {command[^1]}");
            }

            if (options.RequiresCleanCheckout &&
                ((await RunGitAsync(root, gitEnvironment, "rev-parse", "HEAD")).Trim() != sourceCommit ||
                !IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(root,
                    await RunGitAsync(root, gitEnvironment, MatchGitStatusArguments), [])))
                throw new InvalidOperationException("Match modes require a clean checkout so the recorded commit identifies the source.");

            Directory.CreateDirectory(artifactDirectory);
            var fixtureManifest = Path.Combine(artifactDirectory, $"crane-fixture-{launchId}.json");
            var diagnosticsPath = Path.Combine(artifactDirectory, $"crane-probe-{launchId}.jsonl");
            var safeTracePath = Path.Combine(artifactDirectory, $"identity-handoff-{launchId}.jsonl");
            var stackLock = Path.Combine(Path.GetTempPath(), StackLockName);
            var startupLines = new List<string>(BuildStartupModeLines(options, lifetime, stackId, runId, DateTime.UtcNow, sourceCommit));
            if (preparationJournal is not null)
                startupLines.AddRange([$"preparation_attempt_id={preparationJournal.AttemptId}",
                    $"preparation_diagnostics={Path.GetFileName(preparationJournal.FilePath)}"]);
            await File.WriteAllLinesAsync(Path.Combine(artifactDirectory, $"startup-mode-{launchId}.txt"), startupLines, new UTF8Encoding(false));

            var appHostProject = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "Duck.Testing.AppHost.csproj");
            if (windowsMatchCraneTag is not null)
                appHostArguments = [.. appHostArguments, $"--Testing:Crane:ImageTag={windowsMatchCraneTag}"];
            var appHostExe = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0", "Duck.Testing.AppHost.exe");
            var environment = new Dictionary<string, string?>
            {
                ["Testing__Mode"] = options.DockerMatch ? "match" : "base", ["Testing__MatchReadinessOnly"] = "false",
                ["Testing__RuntimeHostOnWindows"] = options.HostRuntime ? "true" : null,
                ["Testing__Compose__DevelopmentUdpTransfer"] = options.HostRuntime ? "true" : null,
                ["Testing__Compose__PullMissingImages"] = options.PlayMatch || options.WindowsMatchDiagnostic || options.DockerMatch ? "false" : "true",
                ["Testing__Match__RequirePreparedInputs"] = options.DockerMatch ? "true" : null,
                ["Testing__Match__NeverPullExternalImages"] = options.DockerMatch ? "true" : null,
                ["MatchController__RequireInPlayProgress"] = options.DockerMatch ? "true" : null,
                ["Testing__WindowsMatch__ResultDirectory"] = options.PlayMatch || options.WindowsMatchDiagnostic ? artifactDirectory : null,
                ["Testing__WindowsMatch__PrepareMissing"] = options.PrepareMissing ? "true" : "false",
                ["Testing__WindowsMatch__SourceCommit"] = options.PlayMatch || options.WindowsMatchDiagnostic ? sourceCommit : null,
                ["Testing__WindowsMatch__OnPenalty"] = options.PlayMatch ? options.OnPenalty : null,
                ["Testing__WindowsMatch__HalfSeconds"] = options.PlayMatch || options.WindowsMatchDiagnostic ? options.HalfSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
                ["Testing__WindowsMatch__LegacyFeedbackEnabled"] = options.PlayMatch ? "true" : null,
                ["Testing__Compose__StandardBaseEnabled"] = options.DockerMatch || options.HostRuntime ? null : "true",
                ["Testing__Crane__Planner"] = options.DockerMatch ? "rvo2" : "visibility_graph",
                ["Testing__ContainerMode"] = "true",
                ["RefereeDriver__Enabled"] = "false",
                ["Testing__IdentityControl__DesktopBridgeEnabled"] = "true",
                ["Testing__DebugHost__VisionObserverEnabled"] = "false",
                ["Testing__ContainerLifetime__Mode"] = lifetime,
                ["Testing__StackOwnership__StackId"] = stackId,
                ["Testing__StackOwnership__LockPath"] = stackLock,
                ["Testing__Diagnostics__RunId"] = runId,
                ["Testing__Crane__FixtureManifestPath"] = fixtureManifest,
                ["Testing__Crane__DiagnosticsPath"] = diagnosticsPath,
                ["Testing__IdentityControl__SafeTracePath"] = safeTracePath,
                ["DUCK_ASPIRE_STACK_ID"] = stackId, ["DUCK_ASPIRE_FIXTURE_MANIFEST"] = fixtureManifest,
                ["Testing__IdentityControl__DockerContext"] = preparedEngineId is null ? null : FixedMatchDocker.DockerContext,
                ["Testing__IdentityControl__ExpectedEngineId"] = preparedEngineId,
                ["Testing__IdentityControl__DockerExecutable"] = docker
            };
            if (freshCacheWorkspace is not null)
                foreach (var setting in freshCacheWorkspace.ProcessEnvironment) environment[setting.Key] = setting.Value;
            if (pinnedDockerConfig is not null)
                environment["DOCKER_CONFIG"] = pinnedDockerConfig;
            if (windowsMatchDocker is not null)
                windowsMatchDocker.ConfigureAppHost(environment);
            foreach (var setting in gitEnvironment) environment[setting.Key] = setting.Value;

            Directory.SetCurrentDirectory(root);
            var publishProject = options.HostRuntime
                ? $"{TransferProjectDirectory}/Duck.Testing.DevelopmentUdpTransfer.csproj"
                : "Tracker/Tracker.RuntimeHost/Tracker.RuntimeHost.csproj";
            await RunCheckedAsync(dotnet, ["publish", publishProject, "--configuration", "Release", "-m:1", "/nr:false"],
                root, environment, $"Publish {publishProject}");
            if (options.DockerMatch)
            {
                const string refereePublishProject = "Testing/Duck.Testing.RefereeDriver.Host/Duck.Testing.RefereeDriver.Host.csproj";
                await RunCheckedAsync(dotnet, ["publish", refereePublishProject, "--configuration", "Release", "-m:1", "/nr:false"],
                    root, environment, $"Publish {refereePublishProject}");
            }

            var appHostBuildArguments = new List<string> { "build", appHostProject, "--configuration", "Debug", "-m:1", "/nr:false" };
            if (options.HostRuntime)
            {
                appHostBuildArguments.Add("-p:DuckHostRuntimeProfile=true");
            }
            if (options.DockerMatch)
            {
                await FixedAutoRefGameLogAgent.BuildAppHostAsync(root,
                    () => RunCheckedAsync(dotnet, appHostBuildArguments.ToArray(), root, environment, "Build AppHost"));
            }
            else
                await RunCheckedAsync(dotnet, appHostBuildArguments.ToArray(), root, environment, "Build AppHost");
            if (options.DockerMatch && await FixedAutoRefGameLogAgent.EnsureAppHostOutputAsync(root))
                Console.WriteLine("Repaired the AutoRef Java agent in the AppHost bin output from the verified intermediate JAR.");
            var required = new List<string> { "Testing/Duck.Testing.AppHost/bin/Debug/net10.0/Duck.Testing.AppHost.exe" };
            if (options.HostRuntime)
            {
                required.Add("Tracker/Tracker.RuntimeHost/bin/Debug/net10.0/Tracker.RuntimeHost.dll");
                required.Add($"{TransferProjectDirectory}/bin/Release/net10.0/publish/Dockerfile");
                required.Add($"{TransferProjectDirectory}/bin/Release/net10.0/publish/Duck.Testing.DevelopmentUdpTransfer.dll");
            }
            else
            {
                required.Add("Testing/Duck.Testing.AppHost/bin/Debug/net10.0/crane-launch-overlay");
                required.Add("Tracker/Tracker.RuntimeHost/bin/Release/net10.0/publish/Tracker.RuntimeHost.dll");
            }
            foreach (var path in required)
                if (!File.Exists(Path.Combine(root, path))) throw new InvalidOperationException($"Startup preparation did not produce required asset '{path}'.");

            if (options.AcquireFromCleanCache && freshCacheWorkspace is not null)
            {
                freshCacheWorkspace.VerifyOwnership();
                var currentContext = await ReadDockerEndpointAsync(docker, root, pinnedDockerConfig!);
                if (currentContext != options.VerifiedDockerEndpoint)
                    throw new InvalidOperationException("Startup stopped because the private Docker context no longer maps to the approved local endpoint.");
                var images = FixedMatchDocker.CreateConfiguredTagImages(
                    FixedMatchDocker.ResolveLauncherImageSettings(root,
                        Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                            .Select(entry => new KeyValuePair<string, string?>((string)entry.Key, (string?)entry.Value)),
                        standardMatch: false, allowTagOverrides: true));
                var runPinned = new FixedMatchDocker.RunCommand(async command =>
                    await CaptureAsync(docker, DockerInvocationPrefix(pinnedDockerConfig, FixedMatchDocker.DockerContext, command),
                        root, freshCacheWorkspace.ProcessEnvironment));
                var beforeStartup = await FreshCacheDockerCleanup.ReadSnapshotAsync(images, runPinned, FixedMatchDocker.DockerContext);
                FreshCacheDockerCleanup.ValidateAcquiredCacheSnapshot(beforeStartup, cleanCacheApprovedEngineId!,
                    options.VerifiedDockerEndpoint!, images);
            }

            Console.WriteLine($"Starting Duck {mode} simulation stack '{stackId}' ({lifetime} lifetime).");
            Console.WriteLine(options.DockerMatch
                ? "AppHost will start the Docker RuntimeHost standard match with blue TIGERs, AutoRef, the log recorder, and match controller."
                : options.WindowsMatchDiagnostic
                    ? "AppHost will run the Windows RuntimeHost match diagnostic using local fixed images."
                    : options.PlayMatch
                        ? "AppHost will start the Windows RuntimeHost match with validated Proto and images pulled on desktop-linux."
                        : "Docker context and Engine ID are resolved by AppHost; match settings and browser actions remain manual.");
            var logPath = Path.Combine(artifactDirectory, $"apphost-{launchId}.stdout-stderr.log");
            environment["DUCK_LAUNCHER_REDIRECTED_OUTPUT"] = "1";
            if (cleanCacheApprovedSourceCommit is not null)
            {
                var cloneState = await readCleanCacheCloneState!();
                FreshCacheDockerCleanup.EnsureApprovedCleanHead(cleanCacheApprovedSourceCommit, cloneState,
                    "immediately before AppHost startup");
            }
            preparationJournal?.Record(FixedMatchDocker.CreateDiagnostic(preparationJournal.AttemptId,
                FixedMatchDocker.AcquisitionStage.LauncherStartup, FixedMatchDocker.AcquisitionOutcome.StartupRequested,
                FixedMatchDocker.AcquisitionReasonCode.AppHostStartupRequested));
            startupStarted = preparationJournal is not null;
            if (windowsMatchDocker is not null)
                await windowsMatchDocker.VerifyAsync();
            var exit = await RunLoggedAsync(appHostExe, appHostArguments, root, environment, logPath,
                CreateFailureCleanup(options.Persistent, () => windowsMatchDocker is null
                    ? StopPersistentAsync(docker, stackId)
                    : StopPersistentAsync(stackId, stackLock, windowsMatchDocker.RunAsync)));
            preparationJournal?.Record(FixedMatchDocker.CreateDiagnostic(preparationJournal.AttemptId,
                FixedMatchDocker.AcquisitionStage.LauncherStartup,
                exit == 0 ? FixedMatchDocker.AcquisitionOutcome.StartupCompleted : FixedMatchDocker.AcquisitionOutcome.StartupFailed,
                exit == 0 ? FixedMatchDocker.AcquisitionReasonCode.None : FixedMatchDocker.AcquisitionReasonCode.AppHostExitedNonZero));
            startupFinished = true;
            if (exit != 0)
            {
                Console.Error.WriteLine($"AppHost exited with code {exit}. See '{artifactDirectory}'.");
                return exit;
            }
            Console.WriteLine(options.Persistent
                ? $"Persistent stack '{stackId}' remains available. Re-run with --persistent --stack-id {stackId}; cleanup with --stop-persistent --stack-id {stackId}."
                : $"AppHost ended in Session mode; Aspire owns teardown for stack '{stackId}'.");
            return 0;
        }
        catch (Exception ex)
        {
            if (preparationJournal is not null && preparationCompleted && !startupFinished)
                preparationJournal.Record(FixedMatchDocker.CreateDiagnostic(preparationJournal.AttemptId,
                    startupStarted ? FixedMatchDocker.AcquisitionStage.LauncherStartup : FixedMatchDocker.AcquisitionStage.LauncherSetup,
                    startupStarted ? FixedMatchDocker.AcquisitionOutcome.StartupFailed : FixedMatchDocker.AcquisitionOutcome.Failed,
                    startupStarted ? FixedMatchDocker.AcquisitionReasonCode.AppHostStartupFailed : FixedMatchDocker.AcquisitionReasonCode.LauncherSetupFailed));
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            if (windowsMatchDockerConfig is not null)
            {
                try { windowsMatchDockerConfig.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not remove the launch-private Docker config '{windowsMatchDockerConfig.FullName}': {ex.Message}");
                }
            }
            freshCacheWorkspace?.ReportForParentCleanup(Console.Error.WriteLine,
                "clean-cache launch ended");
        }
    }

    /// <summary>起動前に固定 Proto を検査し、明示指定時だけ不足する保管データを取得します。</summary>
    internal static async Task PrepareAndValidateProtoSubmodulesAsync(string root, IReadOnlyDictionary<string, string?>? gitEnvironment = null, bool prepareMissing = false, Func<string, string, string, Task>? fetchMissing = null,
        Func<string, FileAttributes>? inspectAttributes = null, Func<string, byte[]>? readProtoFile = null,
        Func<string, Task<(int ExitCode, string Stdout, string Stderr)>>? captureUpdateConfig = null,
        Action<string, string>? placeStagedStore = null, Action<string>? cleanupStagingArea = null,
        IReadOnlyList<ProtoPreparationTarget>? approvedTargets = null,
        IReadOnlyList<string>? approvedLocalWorkingCopies = null)
    {
        gitEnvironment ??= CreateRestrictedGitEnvironment();
        if (approvedLocalWorkingCopies is not null && !SameLocalWorkingCopies(approvedLocalWorkingCopies,
                ReadMissingLocalProtoWorkingCopies(root, inspectAttributes)))
            throw new InvalidOperationException("Proto working copies changed after confirmation; no fetch, checkout, or match startup was attempted.");
        List<ProtoPreparationTarget>? targets = approvedTargets is null ? null : [];
        var stores = await InspectMissingProtoStoresAsync(root, gitEnvironment, prepareMissing,
            inspectAttributes, readProtoFile, captureUpdateConfig, targets);
        if (approvedTargets is not null && !approvedTargets.SequenceEqual(targets!))
            throw new InvalidOperationException("Proto destinations changed after confirmation. Rerun interactively to review the new plan.");
        if (stores is { Count: > 0 })
        {
            if (fetchMissing is null)
                throw new InvalidOperationException("Missing Proto inputs require an approved preparation plan.");
            var staged = new List<(string Destination, DirectoryInfo Area, string Store)>();
            var placedStores = new List<string>();
            try
            {
                foreach (var (module, gitDir) in stores)
                {
                    var area = CreateProtoStagingArea(gitDir);
                    var store = Path.Combine(area.FullName, "store");
                    staged.Add((gitDir, area, store));
                    await fetchMissing(store, OfficialProtoUrl(module.Name), module.Commit);
                }
                // Inspect the full combined set before moving any staged store into a real destination.
                await InspectProtoStateAsync(root, gitEnvironment, stagedStores:
                    staged.ToDictionary(item => item.Destination, item => item.Store, StringComparer.OrdinalIgnoreCase),
                    inspectAttributes: inspectAttributes, readProtoFile: readProtoFile, captureUpdateConfig: captureUpdateConfig);
                foreach (var item in staged)
                {
                    EnsureNoReparsePointAncestors(item.Destination, "Proto object store", inspectAttributes);
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
                    (placeStagedStore ?? Directory.Move)(item.Store, item.Destination);
                    placedStores.Add(item.Destination);
                }
            }
            catch (Exception ex)
            {
                var cleanupFailures = CleanupStagingAreas(staged.Select(item => item.Area.FullName), cleanupStagingArea);
                throw CreateStagingFailure("Fixed Proto preparation stopped", placedStores, ex, cleanupFailures);
            }
            var cleanupErrors = CleanupStagingAreas(staged.Select(item => item.Area.FullName), cleanupStagingArea);
            if (cleanupErrors.Length > 0)
            {
                throw CreateStagingFailure("Fixed Proto preparation completed with staging cleanup failures", placedStores, null, cleanupErrors);
            }
            await InspectProtoStateAsync(root, gitEnvironment, inspectAttributes: inspectAttributes,
                readProtoFile: readProtoFile, captureUpdateConfig: captureUpdateConfig);
        }
        var missing = new List<ProtoSubmodule>();
        foreach (var submodule in RequiredProtoSubmodules)
        {
            var worktree = Path.Combine(root, submodule.Path.Replace('/', Path.DirectorySeparatorChar));
            if (GetInspectedPathAttributes(Path.Combine(worktree, ".git"), $"Proto working copy metadata '{submodule.Path}/.git'", inspectAttributes) is null)
                missing.Add(submodule);
        }

        if ((approvedLocalWorkingCopies is not null && !SameLocalWorkingCopies(approvedLocalWorkingCopies,
                 missing.Select(module => Path.GetFullPath(Path.Combine(root, module.Path.Replace('/', Path.DirectorySeparatorChar)))).ToArray())) ||
            (approvedLocalWorkingCopies is null && approvedTargets is not null && !approvedTargets.Select(target => target.Name)
                .SequenceEqual(missing.Select(module => module.Name))))
            throw new InvalidOperationException("Proto working copies changed during preparation. Rerun interactively to review a new plan.");
        if (missing.Count == 0) return;

        var placed = new List<string>();
        foreach (var submodule in missing)
        {
            (int ExitCode, string Stdout, string Stderr) result;
            try
            {
                result = await CaptureAsync("git",
                    ["submodule", "update", "--init", "--no-fetch", "--checkout", "--", submodule.Path],
                    root, gitEnvironment);
            }
            catch (Exception ex)
            {
                var notAttempted = missing.Where(item => !placed.Contains(item.Path, StringComparer.Ordinal)).Select(item => item.Path);
                throw new InvalidOperationException(
                    $"Local-only Proto preparation could not complete. Successfully prepared: {(placed.Count == 0 ? "none" : string.Join(", ", placed))}. Failed path: {submodule.Path}. Residual paths may remain: {string.Join(", ", notAttempted)}. Error: {ex.Message}", ex);
            }
            if (result.ExitCode != 0)
            {
                var remaining = missing.Where(item => !placed.Contains(item.Path, StringComparer.Ordinal))
                    .Select(item => item.Path);
                throw new InvalidOperationException(
                    $"Local-only Proto preparation stopped. Successfully prepared: {(placed.Count == 0 ? "none" : string.Join(", ", placed))}. Failed path: {submodule.Path}. Residual paths may remain: {string.Join(", ", remaining)}. Git exited {result.ExitCode}: {result.Stderr.Trim()} {result.Stdout.Trim()}".Trim());
            }
            placed.Add(submodule.Path);
        }

        try
        {
            await InspectProtoStateAsync(root, gitEnvironment, inspectAttributes: inspectAttributes,
                readProtoFile: readProtoFile, captureUpdateConfig: captureUpdateConfig);
            foreach (var submodule in missing)
            {
                var worktree = Path.Combine(root, submodule.Path.Replace('/', Path.DirectorySeparatorChar));
                if (GetInspectedPathAttributes(worktree, $"Proto working copy '{submodule.Path}'", inspectAttributes) is null ||
                    GetInspectedPathAttributes(Path.Combine(worktree, ".git"), $"Proto working copy metadata '{submodule.Path}/.git'", inspectAttributes) is null)
                    throw new InvalidOperationException($"Proto preparation completed without initializing '{submodule.Path}'. Residual path: '{worktree}'.");
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Proto placement completed for {(placed.Count == 0 ? "none" : string.Join(", ", placed))}, but the read-only recheck failed. Residual paths may remain: {string.Join(", ", missing.Select(item => item.Path))}. Error: {ex.Message}", ex);
        }
    }

    internal static async Task<ProtoPreparationTarget[]> InspectProtoPreparationTargetsAsync(
        string root, IReadOnlyDictionary<string, string?> gitEnvironment)
    {
        var targets = new List<ProtoPreparationTarget>();
        try
        {
            await InspectMissingProtoStoresAsync(root, gitEnvironment, prepareMissing: true, targets: targets);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Proto input inspection stopped: {ex.Message} Check the reported path or configuration and the fixed Proto preparation instructions in Testing/README.md.", ex);
        }
        return targets.ToArray();
    }

    private static async Task<List<(ProtoSubmodule Module, string GitDir)>?> InspectMissingProtoStoresAsync(
        string root, IReadOnlyDictionary<string, string?> gitEnvironment, bool prepareMissing,
        Func<string, FileAttributes>? inspectAttributes = null, Func<string, byte[]>? readProtoFile = null,
        Func<string, Task<(int ExitCode, string Stdout, string Stderr)>>? captureUpdateConfig = null,
        List<ProtoPreparationTarget>? targets = null)
    {
        if (Environment.GetEnvironmentVariable("GIT_INDEX_FILE") is not null ||
            gitEnvironment.TryGetValue("GIT_INDEX_FILE", out var alternateIndex) && alternateIndex is not null)
            throw new InvalidOperationException("GIT_INDEX_FILE redirects Git to an alternate parent index; no Proto files were changed.");
        if (gitEnvironment.GetValueOrDefault("GIT_ALLOW_PROTOCOL") != string.Empty || gitEnvironment.GetValueOrDefault("GIT_NO_LAZY_FETCH") != "1")
            throw new InvalidOperationException("The restricted Git environment is incomplete; no Proto files were changed.");
        List<(ProtoSubmodule Module, string GitDir)>? stores = prepareMissing ? [] : null;
        await InspectProtoStateAsync(root, gitEnvironment, missingStores: stores,
            inspectAttributes: inspectAttributes, readProtoFile: readProtoFile, captureUpdateConfig: captureUpdateConfig, targets: targets);
        return stores;
    }

    internal sealed record ProtoPreparationTarget(string Name, string Commit, string Url, string ObjectStorePath, string WorkingCopyPath, bool Fetch = true);
    internal sealed record ProtoPreparationReadOnlyPlan(IReadOnlyList<ProtoPreparationTarget> MissingStores, IReadOnlyList<string> LocalWorkingCopies);
    internal sealed record MatchPreparationPlan(ProtoPreparationTarget[] Proto, FixedMatchDocker.Inspection Docker)
    {
        internal string[] LocalWorkingCopies { get; init; } = [];
    }

    internal static readonly string[] MatchGitStatusArguments =
        ["status", "--porcelain=v1", "--untracked-files=normal", "--ignore-submodules=none", "-z"];

    internal static async Task<ProtoPreparationReadOnlyPlan> InspectProtoPreparationReadOnlyPlanAsync(
        string root, IReadOnlyDictionary<string, string?> gitEnvironment)
    {
        var missingStores = await InspectProtoPreparationTargetsAsync(root, gitEnvironment);
        var missingWorkingCopies = ReadMissingLocalProtoWorkingCopies(root);
        return new(missingStores, missingWorkingCopies);
    }

    /// <summary>承認前の固定 Proto 検査で未初期化と確認された gitlink の削除表示だけを clean 判定から除外します。</summary>
    internal static bool IsMatchCheckoutCleanOrOnlyMissingFixedProtoWorktrees(
        string root, string statusOutput, IReadOnlyList<string> verifiedMissingLocalWorkingCopies)
    {
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var missingPaths = new HashSet<string>(verifiedMissingLocalWorkingCopies.Select(Path.GetFullPath), pathComparer);
        var permittedGitlinks = RequiredProtoSubmodules
            .Where(module => missingPaths.Contains(Path.GetFullPath(Path.Combine(root, module.Path.Replace('/', Path.DirectorySeparatorChar)))))
            .Select(module => module.Path)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var entry in statusOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.Length >= 4 && entry[0] == ' ' && entry[1] == 'D' && entry[2] == ' ' &&
                permittedGitlinks.Remove(entry[3..]))
                continue;
            return false;
        }
        return true;
    }

    private static string[] ReadMissingLocalProtoWorkingCopies(string root, Func<string, FileAttributes>? inspectAttributes = null) =>
        RequiredProtoSubmodules
            .Where(module =>
            {
                var worktree = Path.Combine(root, module.Path.Replace('/', Path.DirectorySeparatorChar));
                return GetInspectedPathAttributes(worktree, $"Proto working copy '{module.Path}'", inspectAttributes) is null ||
                    GetInspectedPathAttributes(Path.Combine(worktree, ".git"), $"Proto working copy metadata '{module.Path}/.git'", inspectAttributes) is null;
            })
            .Select(module => Path.GetFullPath(Path.Combine(root, module.Path.Replace('/', Path.DirectorySeparatorChar))))
            .ToArray();

    private static bool SameLocalWorkingCopies(IReadOnlyList<string> approved, IReadOnlyList<string> current) =>
        approved.SequenceEqual(current, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static ProtoPreparationTarget CreatePreparationTarget(string root, ProtoSubmodule module, string gitDir, bool fetch) =>
        new(module.Name, module.Commit, OfficialProtoUrl(module.Name), gitDir,
            Path.GetFullPath(Path.Combine(root, module.Path.Replace('/', Path.DirectorySeparatorChar))), fetch);

    internal static async Task<string> PrepareMatchInputsAsync(Func<Task<MatchPreparationPlan>> inspect,
        Func<MatchPreparationPlan, Task> prepareProto, Func<FixedMatchDocker.Inspection, Task> acquireDocker,
        Func<bool> isInputRedirected, Func<string?> readLine, Action<string> writeLine, bool standardMatch = false)
    {
        try
        {
            return await PrepareMatchInputsWithDiagnosticsAsync(inspect, prepareProto,
                (plan, _, _) => acquireDocker(plan), isInputRedirected, readLine, writeLine, null, standardMatch);
        }
        catch (FixedMatchDocker.AcquisitionFailureException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }

    internal static Task<string> PrepareMatchInputsWithDiagnosticsAsync(Func<Task<MatchPreparationPlan>> inspect,
        Func<MatchPreparationPlan, Task> prepareProto,
        Func<FixedMatchDocker.Inspection, Guid, Action<FixedMatchDocker.AcquisitionDiagnostic>?, Task> acquireDocker,
        Func<bool> isInputRedirected, Func<string?> readLine, Action<string> writeLine,
        Action<FixedMatchDocker.AcquisitionDiagnostic>? diagnostic = null, bool standardMatch = false,
        Guid? attemptId = null, bool autoApprove = false) => PrepareMatchInputsWithDiagnosticsAsync(_ => inspect(), prepareProto, acquireDocker,
            isInputRedirected, readLine, writeLine, diagnostic, standardMatch, attemptId, autoApprove);

    internal static async Task<string> PrepareMatchInputsWithDiagnosticsAsync(
        Func<FixedMatchDocker.AcquisitionStage, Task<MatchPreparationPlan>> inspect,
        Func<MatchPreparationPlan, Task> prepareProto,
        Func<FixedMatchDocker.Inspection, Guid, Action<FixedMatchDocker.AcquisitionDiagnostic>?, Task> acquireDocker,
        Func<bool> isInputRedirected, Func<string?> readLine, Action<string> writeLine,
        Action<FixedMatchDocker.AcquisitionDiagnostic>? diagnostic = null, bool standardMatch = false,
        Guid? attemptId = null, bool autoApprove = false)
    {
        var currentAttemptId = attemptId ?? Guid.NewGuid();
        FixedMatchDocker.AcquisitionDiagnostic? lastFailedDiagnostic = null;
        void RecordDiagnostic(FixedMatchDocker.AcquisitionDiagnostic item)
        {
            if (item.Outcome is FixedMatchDocker.AcquisitionOutcome.AcquisitionFailed or FixedMatchDocker.AcquisitionOutcome.InspectionFailed ||
                (lastFailedDiagnostic is null && item.Outcome == FixedMatchDocker.AcquisitionOutcome.RejectedBeforeAcquisition))
                lastFailedDiagnostic = item;
            diagnostic?.Invoke(item);
        }

        async Task<MatchPreparationPlan> InspectAt(FixedMatchDocker.AcquisitionStage inspectionStage)
        {
            RecordDiagnostic(FixedMatchDocker.CreateDiagnostic(currentAttemptId, inspectionStage,
                FixedMatchDocker.AcquisitionOutcome.InspectionStarted));
            try
            {
                var inspected = await inspect(inspectionStage);
                RecordDiagnostic(FixedMatchDocker.CreateDiagnostic(currentAttemptId, inspectionStage,
                    FixedMatchDocker.AcquisitionOutcome.InspectionCompleted));
                return inspected;
            }
            catch (Exception ex)
            {
                var reasonCode = ex is FixedMatchDocker.AcquisitionFailureException failure
                    ? failure.ReasonCode : ReasonCodeFor(inspectionStage);
                RecordDiagnostic(FixedMatchDocker.CreateDiagnostic(currentAttemptId, inspectionStage,
                    FixedMatchDocker.AcquisitionOutcome.InspectionFailed, reasonCode));
                throw;
            }
        }

        RecordDiagnostic(FixedMatchDocker.CreateDiagnostic(currentAttemptId, FixedMatchDocker.AcquisitionStage.Attempt,
            FixedMatchDocker.AcquisitionOutcome.Started));
        var stage = FixedMatchDocker.AcquisitionStage.InitialInspection;
        MatchPreparationPlan? plan = null;
        var acquisitionStarted = false;
        try
        {
            plan = await ConfirmMatchPreparationAsync(InspectAt, isInputRedirected, readLine, writeLine, standardMatch,
                currentAttemptId, RecordDiagnostic, nextStage => stage = nextStage, autoApprove);
            stage = FixedMatchDocker.AcquisitionStage.ProtoPreparation;
            if (plan.Proto.Length > 0 || plan.LocalWorkingCopies.Length > 0)
                await prepareProto(plan);
            if (plan.Docker.Missing.Length > 0)
            {
                // Proto preparation and Docker acquisition are separate side effects. Re-read both plans
                // at this boundary so a change observed after Proto preparation cannot start an image pull.
                stage = FixedMatchDocker.AcquisitionStage.PreAcquisitionCheck;
                var beforeDockerAcquisition = await InspectAt(FixedMatchDocker.AcquisitionStage.PreAcquisitionCheck);
                if (beforeDockerAcquisition.Proto.Length != 0 || beforeDockerAcquisition.LocalWorkingCopies.Length != 0 ||
                    !SameDockerPreparationPlan(plan.Docker, beforeDockerAcquisition.Docker))
                    throw new InvalidOperationException("Proto or Docker inputs changed before Docker acquisition. No Docker images were acquired. Rerun interactively to review the current plan.");
                acquisitionStarted = true;
                stage = FixedMatchDocker.AcquisitionStage.Acquisition;
                await acquireDocker(plan.Docker, currentAttemptId, RecordDiagnostic);
            }
            if (plan.Proto.Length > 0 || plan.LocalWorkingCopies.Length > 0 || plan.Docker.Missing.Length > 0)
            {
                stage = FixedMatchDocker.AcquisitionStage.FinalInspection;
                var final = await InspectAt(FixedMatchDocker.AcquisitionStage.FinalInspection);
                if (final.Proto.Length != 0 || final.LocalWorkingCopies.Length != 0 || final.Docker.Missing.Length != 0 || final.Docker.Engine != plan.Docker.Engine ||
                    !FixedMatchDocker.MatchesApprovedReferences(plan.Docker, final.Docker, plan.Docker.Missing.Length))
                    throw new InvalidOperationException("Fixed Proto or Docker inputs changed or are missing after preparation. Check the remaining inputs and rerun interactively.");
            }
            RecordDiagnostic(FixedMatchDocker.CreateDiagnostic(currentAttemptId, FixedMatchDocker.AcquisitionStage.FinalInspection,
                FixedMatchDocker.AcquisitionOutcome.Completed, FixedMatchDocker.AcquisitionReasonCode.PreparationCompleted));
            return plan.Docker.EngineId;
        }
        catch (Exception ex)
        {
            var knownFailure = ex as FixedMatchDocker.AcquisitionFailureException;
            var failureStage = lastFailedDiagnostic?.Stage ?? knownFailure?.Stage ?? stage;
            var reasonCode = lastFailedDiagnostic?.ReasonCode ?? knownFailure?.ReasonCode ?? ReasonCodeFor(stage);
            if (!acquisitionStarted && plan is not null)
                RecordRejectedBeforeAcquisition(plan.Docker, currentAttemptId, RecordDiagnostic, reasonCode, failureStage);
            RecordDiagnostic(FixedMatchDocker.CreateDiagnostic(currentAttemptId, failureStage,
                FixedMatchDocker.AcquisitionOutcome.Failed, reasonCode));
            throw;
        }
    }

    private static FixedMatchDocker.AcquisitionReasonCode ReasonCodeFor(FixedMatchDocker.AcquisitionStage stage) => stage switch
    {
        FixedMatchDocker.AcquisitionStage.InitialInspection => FixedMatchDocker.AcquisitionReasonCode.InitialInspectionFailed,
        FixedMatchDocker.AcquisitionStage.InspectionRecheck => FixedMatchDocker.AcquisitionReasonCode.InspectionRecheckFailed,
        FixedMatchDocker.AcquisitionStage.Approval => FixedMatchDocker.AcquisitionReasonCode.ApprovalDeclined,
        FixedMatchDocker.AcquisitionStage.PreAcquisitionCheck => FixedMatchDocker.AcquisitionReasonCode.PreAcquisitionCheckFailed,
        FixedMatchDocker.AcquisitionStage.PostPullVerification => FixedMatchDocker.AcquisitionReasonCode.PostPullImageVerificationFailed,
        FixedMatchDocker.AcquisitionStage.FinalInspection => FixedMatchDocker.AcquisitionReasonCode.FinalInspectionFailed,
        FixedMatchDocker.AcquisitionStage.LauncherSetup => FixedMatchDocker.AcquisitionReasonCode.LauncherSetupFailed,
        _ => FixedMatchDocker.AcquisitionReasonCode.PreparationFailed
    };

    private static async Task<MatchPreparationPlan> ConfirmMatchPreparationAsync(
        Func<FixedMatchDocker.AcquisitionStage, Task<MatchPreparationPlan>> inspect,
        Func<bool> isInputRedirected, Func<string?> readLine, Action<string> writeLine,
        bool standardMatch, Guid attemptId, Action<FixedMatchDocker.AcquisitionDiagnostic>? diagnostic,
        Action<FixedMatchDocker.AcquisitionStage> setStage, bool autoApprove)
    {
        var retry = standardMatch
            ? "Rerun in an interactive terminal: dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match"
            : "Rerun in an interactive terminal: dotnet run --file scripts/start-duck-simulation.cs -- --windows-match-diagnostic --prepare-missing";
        setStage(FixedMatchDocker.AcquisitionStage.InitialInspection);
        MatchPreparationPlan plan;
        try
        {
            plan = await inspect(FixedMatchDocker.AcquisitionStage.InitialInspection);
        }
        catch (FixedMatchDocker.AcquisitionFailureException)
        {
            throw;
        }
        if (plan.Proto.Length == 0 && plan.LocalWorkingCopies.Length == 0 && plan.Docker.Missing.Length == 0)
        {
            setStage(FixedMatchDocker.AcquisitionStage.InspectionRecheck);
            MatchPreparationPlan current;
            current = await inspect(FixedMatchDocker.AcquisitionStage.InspectionRecheck);
            if (!SameMatchPreparationPlan(plan, current))
                throw new InvalidOperationException($"The complete preparation plan changed during read-only inspection. No inputs have been acquired. {retry}");
            RecordCacheReused(current.Docker, attemptId, diagnostic);
            return current;
        }

        try
        {
            setStage(FixedMatchDocker.AcquisitionStage.Approval);
            RecordCacheReused(plan.Docker, attemptId, diagnostic);
            writeLine(plan.Docker.UsesConfiguredTags ? "Missing configured-tag match inputs:" : "Missing fixed match inputs:");
            foreach (var target in plan.Proto)
                writeLine(target.Fetch
                    ? $"  Proto {target.Name}: {target.Url} at {target.Commit} -> {target.ObjectStorePath}; checkout: {target.WorkingCopyPath}"
                    : $"  Proto {target.Name}: local store {target.ObjectStorePath} at {target.Commit} -> checkout: {target.WorkingCopyPath}");
            foreach (var path in plan.LocalWorkingCopies)
                writeLine($"  Proto local checkout: {path}");
            foreach (var image in plan.Docker.Missing)
                writeLine(plan.Docker.UsesConfiguredTags
                    ? $"  Image {image.Service}: {FixedMatchDocker.SelectReference(image, plan.Docker.RequiresPlatformReferences, plan.Docker.UsesConfiguredTags)} (configured tag, linux/amd64) -> Docker {FixedMatchDocker.DockerContext} ({plan.Docker.EngineId})"
                    : $"  Image {image.Service}: {FixedMatchDocker.SelectReference(image, plan.Docker.RequiresPlatformReferences)} ({image.PlatformDigest}, linux/amd64) -> Docker {FixedMatchDocker.DockerContext} ({plan.Docker.EngineId})");
            if (autoApprove)
                writeLine("Preparation automatically approved by the explicit --auto-prepare-missing option.");
            else
            {
                if (isInputRedirected())
                    throw new FixedMatchDocker.AcquisitionFailureException(FixedMatchDocker.AcquisitionStage.Approval,
                        FixedMatchDocker.AcquisitionReasonCode.ApprovalUnavailable,
                        $"Confirmation requires an interactive terminal. {retry}");
                writeLine("Enter OK to approve this exact plan:");
                var answer = readLine();
                if (answer != "OK")
                {
                    var reasonCode = answer is null
                        ? FixedMatchDocker.AcquisitionReasonCode.ApprovalUnavailable
                        : FixedMatchDocker.AcquisitionReasonCode.ApprovalDeclined;
                    var message = answer is null ? "Confirmation input ended." : "Preparation was declined.";
                    throw new FixedMatchDocker.AcquisitionFailureException(FixedMatchDocker.AcquisitionStage.Approval,
                        reasonCode, $"{message} {retry}");
                }
            }

            setStage(FixedMatchDocker.AcquisitionStage.InspectionRecheck);
            MatchPreparationPlan approvedPlan;
            try
            {
                approvedPlan = await inspect(FixedMatchDocker.AcquisitionStage.InspectionRecheck);
            }
            catch (FixedMatchDocker.AcquisitionFailureException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new FixedMatchDocker.AcquisitionFailureException(
                    FixedMatchDocker.AcquisitionStage.InspectionRecheck,
                    FixedMatchDocker.AcquisitionReasonCode.InspectionRecheckFailed,
                    $"The approved plan could not be rechecked. No inputs have been acquired. {retry} Error: {ex.Message}");
            }
            if (SameMatchPreparationPlan(plan, approvedPlan))
                return approvedPlan;
            throw new FixedMatchDocker.AcquisitionFailureException(FixedMatchDocker.AcquisitionStage.Approval,
                FixedMatchDocker.AcquisitionReasonCode.PlanChangedBeforeAcquisition,
                $"The preparation plan changed after confirmation. No inputs have been acquired. Rerun to review the complete plan. {retry}");
        }
        catch (Exception ex)
        {
            var classifiedFailure = ex as FixedMatchDocker.AcquisitionFailureException ??
                new FixedMatchDocker.AcquisitionFailureException(
                    FixedMatchDocker.AcquisitionStage.Approval,
                    FixedMatchDocker.AcquisitionReasonCode.ApprovalUnavailable,
                    $"Approval input/output failed. No inputs have been acquired. {retry}");
            RecordRejectedBeforeAcquisition(plan.Docker, attemptId, diagnostic,
                classifiedFailure.ReasonCode, classifiedFailure.Stage);
            throw classifiedFailure;
        }
    }

    private static void RecordRejectedBeforeAcquisition(FixedMatchDocker.Inspection plan, Guid attemptId,
        Action<FixedMatchDocker.AcquisitionDiagnostic>? diagnostic,
        FixedMatchDocker.AcquisitionReasonCode reasonCode = FixedMatchDocker.AcquisitionReasonCode.PreAcquisitionCheckFailed,
        FixedMatchDocker.AcquisitionStage stage = FixedMatchDocker.AcquisitionStage.PreAcquisitionCheck)
    {
        foreach (var image in plan.Missing)
            diagnostic?.Invoke(FixedMatchDocker.CreateDiagnostic(attemptId, stage,
                FixedMatchDocker.AcquisitionOutcome.RejectedBeforeAcquisition, reasonCode, image.Service,
                FixedMatchDocker.SelectReference(image, plan.RequiresPlatformReferences, plan.UsesConfiguredTags)));
    }

    private static void RecordCacheReused(FixedMatchDocker.Inspection plan, Guid attemptId,
        Action<FixedMatchDocker.AcquisitionDiagnostic>? diagnostic)
    {
        foreach (var image in plan.Present)
            diagnostic?.Invoke(FixedMatchDocker.CreateDiagnostic(attemptId, FixedMatchDocker.AcquisitionStage.InitialInspection,
                FixedMatchDocker.AcquisitionOutcome.CacheReused, FixedMatchDocker.AcquisitionReasonCode.None,
                image.Service, image.Reference));
    }

    private static bool SameMatchPreparationPlan(MatchPreparationPlan approved, MatchPreparationPlan current) =>
        approved.Proto.SequenceEqual(current.Proto) &&
        SameLocalWorkingCopies(approved.LocalWorkingCopies, current.LocalWorkingCopies) &&
        SameDockerPreparationPlan(approved.Docker, current.Docker);

    private static bool SameDockerPreparationPlan(FixedMatchDocker.Inspection approved, FixedMatchDocker.Inspection current) =>
        approved.Missing.SequenceEqual(current.Missing) && approved.Engine == current.Engine &&
        approved.Registry == current.Registry && approved.References.SequenceEqual(current.References) &&
        approved.UsesConfiguredTags == current.UsesConfiguredTags;

    /// <summary>すべての Git 子孫で transport と lazy fetch を拒否し、hook を存在しない場所へ隔離します。</summary>
    internal static IReadOnlyDictionary<string, string?> CreateRestrictedGitEnvironment()
    {
        var hooksPath = Path.Combine(Path.GetTempPath(), $"duck-launcher-disabled-hooks-{Guid.NewGuid():N}");
        if (GetInspectedPathAttributes(hooksPath, "isolated Git hooks path") is not null)
            throw new InvalidOperationException("Could not prove the isolated Git hooks path is absent.");
        return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_ALLOW_PROTOCOL"] = "",
            ["GIT_NO_LAZY_FETCH"] = "1",
            ["GIT_OPTIONAL_LOCKS"] = "0",
            ["GIT_CONFIG_COUNT"] = "3",
            ["GIT_CONFIG_KEY_0"] = "core.hooksPath",
            ["GIT_CONFIG_VALUE_0"] = hooksPath,
            ["GIT_CONFIG_KEY_1"] = "core.fsmonitor",
            ["GIT_CONFIG_VALUE_1"] = "false",
            ["GIT_CONFIG_KEY_2"] = "submodule.recurse",
            ["GIT_CONFIG_VALUE_2"] = "false",
        };
    }

    /// <summary>ローカル Proto object 閉包の検査をテスト用の Git ディレクトリで実行します。</summary>
    /// <param name="gitDir">検査対象の Git ディレクトリです。</param>
    /// <param name="path">診断に使う対象パスです。</param>
    /// <param name="commit">検査する固定 commit です。</param>
    /// <param name="environment">外部通信を制限する Git 環境です。</param>
    internal static Task VerifyObjectClosureForTestsAsync(string gitDir, string path, string commit, IReadOnlyDictionary<string, string?> environment) =>
        VerifyObjectClosureAsync(gitDir, new ProtoSubmodule("test", path, commit), environment);

    private static async Task InspectProtoStateAsync(string root, IReadOnlyDictionary<string, string?> gitEnvironment,
        List<(ProtoSubmodule Module, string GitDir)>? missingStores = null,
        IReadOnlyDictionary<string, string>? stagedStores = null,
        Func<string, FileAttributes>? inspectAttributes = null, Func<string, byte[]>? readProtoFile = null,
        Func<string, Task<(int ExitCode, string Stdout, string Stderr)>>? captureUpdateConfig = null,
        List<ProtoPreparationTarget>? targets = null)
    {
        var top = await RunGitAsync(root, gitEnvironment, "rev-parse", "--show-toplevel");
        if (!PathsEqual(root, top.Trim())) throw new InvalidOperationException("The launcher's repository root did not match Git's worktree root.");

        var hooksPath = gitEnvironment.TryGetValue("GIT_CONFIG_VALUE_0", out var configuredHooksPath) ? configuredHooksPath : null;
        if (string.IsNullOrWhiteSpace(hooksPath) || GetInspectedPathAttributes(hooksPath, "isolated Git hooks path") is not null)
            throw new InvalidOperationException("Could not prove external Git hooks are disabled before Proto inspection.");
        var effectiveHooksPath = await RunGitAsync(root, gitEnvironment, "config", "--path", "core.hooksPath");
        if (!PathsEqual(hooksPath, effectiveHooksPath.Trim()))
            throw new InvalidOperationException("Git did not honor the isolated hooks path; no Proto files were changed.");
        var effectiveFsmonitor = await RunGitAsync(root, gitEnvironment, "config", "--get", "core.fsmonitor");
        if (!string.Equals(effectiveFsmonitor.Trim(), "false", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Git filesystem-monitor helpers could not be disabled; no Proto files were changed.");

        EnsureNoReparsePoints(root, Path.Combine(root, ".gitmodules"), inspectAttributes);
        var committedModules = await RunGitAsync(root, gitEnvironment, "cat-file", "blob", "HEAD:.gitmodules");
        if (!File.Exists(Path.Combine(root, ".gitmodules")) ||
            !string.Equals(await File.ReadAllTextAsync(Path.Combine(root, ".gitmodules")), committedModules, StringComparison.Ordinal))
            throw new InvalidOperationException(".gitmodules differs from HEAD or could not be checked; no Proto files were changed.");
        var stagedModules = await RunGitAsync(root, gitEnvironment, "ls-files", "--stage", "--", ".gitmodules");
        var headModulesEntry = (await RunGitAsync(root, gitEnvironment, "ls-tree", "HEAD", "--", ".gitmodules")).Trim();
        var headModulesMetadata = headModulesEntry.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var expectedIndexModules = headModulesMetadata.Length == 4 && headModulesMetadata[1] == "blob"
            ? $"{headModulesMetadata[0]} {headModulesMetadata[2]} 0\t.gitmodules"
            : string.Empty;
        if (expectedIndexModules.Length == 0 || !string.Equals(stagedModules.Trim(), expectedIndexModules, StringComparison.Ordinal))
            throw new InvalidOperationException("Index entry for .gitmodules differs from HEAD or could not be checked; no Proto files were changed.");

        var verifiedProtoContents = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        var worktreesToCheck = new List<(ProtoSubmodule Module, string Path)>();
        var gitmodulesPath = Path.Combine(root, ".gitmodules");
        foreach (var submodule in RequiredProtoSubmodules)
        {
            var head = await RunGitAsync(root, gitEnvironment, "rev-parse", $"HEAD:{submodule.Path}");
            if (!string.Equals(head.Trim(), submodule.Commit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Parent HEAD gitlink '{submodule.Path}' is {head.Trim()}, expected {submodule.Commit}.");

            var index = await RunGitAsync(root, gitEnvironment, "ls-files", "--stage", "--", submodule.Path);
            var indexEntries = index.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (indexEntries.Length != 1 || !Regex.IsMatch(indexEntries[0], $@"^160000 {Regex.Escape(submodule.Commit)} 0\t{Regex.Escape(submodule.Path)}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidOperationException($"Index gitlink '{submodule.Path}' does not contain exactly the expected commit {submodule.Commit}.");

            var mappedPath = await CaptureAsync("git", ["config", "-f", gitmodulesPath, "--get-all", $"submodule.{submodule.Path}.path"], root, gitEnvironment);
            if (mappedPath.ExitCode != 0 || mappedPath.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is not [var configuredPath] || configuredPath != submodule.Path)
                throw new InvalidOperationException($".gitmodules does not map '{submodule.Path}' to the expected submodule path; no Proto files were changed.");
            var mappedUrl = await CaptureAsync("git", ["config", "-f", gitmodulesPath, "--get-all", $"submodule.{submodule.Path}.url"], root, gitEnvironment);
            if (mappedUrl.ExitCode != 0 || mappedUrl.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is not [var url] || string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException($".gitmodules has no unambiguous URL for '{submodule.Path}'; no Proto files were changed.");

            if ((missingStores is not null || stagedStores is not null) && url != OfficialProtoUrl(submodule.Name))
                throw new InvalidOperationException($"Unexpected official Proto URL for {submodule.Path}; no fetch attempted.");

            Func<string, Task<(int ExitCode, string Stdout, string Stderr)>> captureUpdate = captureUpdateConfig ??
                (key => CaptureAsync("git", ["config", "--get-all", key], root, gitEnvironment));
            var customUpdate = await captureUpdate($"submodule.{submodule.Path}.update");
            if (customUpdate.ExitCode is not (0 or 1) || !string.IsNullOrWhiteSpace(customUpdate.Stderr) || customUpdate.ExitCode == 1 && !string.IsNullOrWhiteSpace(customUpdate.Stdout) || customUpdate.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(value => !string.Equals(value, "checkout", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Submodule '{submodule.Path}' has a non-checkout or uninspectable update command; no Proto files were changed.");

            var gitDirResult = await RunGitAsync(root, gitEnvironment, "rev-parse", "--git-path", $"modules/{submodule.Path}");
            var gitDir = Path.GetFullPath(Path.IsPathFullyQualified(gitDirResult.Trim())
                ? gitDirResult.Trim()
                : Path.Combine(root, gitDirResult.Trim()));
            EnsureNoReparsePointAncestors(gitDir, $"object store for '{submodule.Path}'", inspectAttributes);
            var storeAttributes = GetInspectedPathAttributes(gitDir, $"Proto object store '{submodule.Path}'", inspectAttributes);
            if (storeAttributes is null)
            {
                if (missingStores is null && stagedStores is null)
                    throw LocalProtoAssetFailure(submodule, $"fixed local object store is unavailable at '{gitDir}'; no network fetch was attempted");
                var absentWorktree = Path.Combine(root, submodule.Path.Replace('/', Path.DirectorySeparatorChar));
                var missingStoreWorktreeAttributes = GetInspectedPathAttributes(absentWorktree, $"Proto working copy '{submodule.Path}'", inspectAttributes);
                if (missingStoreWorktreeAttributes is not null && (missingStoreWorktreeAttributes.Value & FileAttributes.Directory) == 0)
                    throw new InvalidOperationException($"Existing Proto path '{submodule.Path}' is a file rather than a checkout directory; it was left untouched.");
                var worktreeGitMarker = missingStoreWorktreeAttributes is null ? null : GetInspectedPathAttributes(
                    Path.Combine(absentWorktree, ".git"), $"Proto working copy metadata '{submodule.Path}/.git'", inspectAttributes);
                if (worktreeGitMarker is not null || missingStoreWorktreeAttributes is not null && Directory.EnumerateFileSystemEntries(absentWorktree).Any())
                    throw new InvalidOperationException($"Existing Proto data for {submodule.Path} was left untouched; no fetch attempted.");
                if (stagedStores is not null && stagedStores.TryGetValue(gitDir, out var stagedStore))
                {
                    EnsureNoReparsePointAncestors(stagedStore, "staged Proto object store", inspectAttributes);
                    gitDir = stagedStore;
                }
                else
                {
                    if (missingStores is null) throw new InvalidOperationException($"Missing staged Proto store for {submodule.Path}.");
                    missingStores.Add((submodule, gitDir));
                    targets?.Add(CreatePreparationTarget(root, submodule, gitDir, fetch: true));
                    continue;
                }
            }
            else
            {
                if ((storeAttributes.Value & FileAttributes.Directory) == 0)
                    throw new InvalidOperationException($"Proto object store '{submodule.Path}' is not a directory; no Proto files were changed.");
                if (stagedStores is not null && stagedStores.ContainsKey(gitDir))
                    throw new InvalidOperationException($"Proto store appeared during preparation: {submodule.Path}; no store was replaced.");
            }
            await VerifyModuleIndexAsync(gitDir, submodule, gitEnvironment, required: false);
            verifiedProtoContents[submodule.Name] = await VerifyObjectClosureAsync(gitDir, submodule, gitEnvironment);
            await VerifyNoApplicableFiltersAsync(gitDir, submodule, gitEnvironment);

            var worktree = Path.Combine(root, submodule.Path.Replace('/', Path.DirectorySeparatorChar));
            var worktreeAttributes = GetInspectedPathAttributes(worktree, $"Proto working copy '{submodule.Path}'", inspectAttributes);
            if (worktreeAttributes is not null && (worktreeAttributes.Value & FileAttributes.Directory) == 0)
                throw new InvalidOperationException($"Existing Proto path '{submodule.Path}' is a file rather than a checkout directory; it was left untouched.");
            if (worktreeAttributes is not null)
            {
                var worktreeGitMarker = GetInspectedPathAttributes(Path.Combine(worktree, ".git"), $"Proto working copy metadata '{submodule.Path}/.git'", inspectAttributes);
                if (worktreeGitMarker is null)
                {
                    targets?.Add(CreatePreparationTarget(root, submodule, gitDir, fetch: false));
                    if (Directory.EnumerateFileSystemEntries(worktree).Any())
                        throw new InvalidOperationException($"Uninitialized Proto path '{submodule.Path}' contains user files; it was left untouched.");
                }
                else
                {
                    var actualGitDir = await RunGitAsync(worktree, gitEnvironment, "rev-parse", "--absolute-git-dir");
                    if (!PathsEqual(gitDir, actualGitDir.Trim()))
                        throw new InvalidOperationException($"Existing Proto checkout '{submodule.Path}' does not use its fixed local object store; it was left untouched.");
                    var checkoutHead = await RunGitAsync(worktree, gitEnvironment, "rev-parse", "HEAD");
                    if (!string.Equals(checkoutHead.Trim(), submodule.Commit, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Existing Proto checkout '{submodule.Path}' is at {checkoutHead.Trim()}, expected {submodule.Commit}; it was left untouched.");
                    await VerifyModuleIndexAsync(gitDir, submodule, gitEnvironment, required: true);
                    await VerifyNoApplicableFiltersAsync(gitDir, submodule, gitEnvironment, worktree);
                    worktreesToCheck.Add((submodule, worktree));
                }
            }
            else
                targets?.Add(CreatePreparationTarget(root, submodule, gitDir, fetch: false));
        }

        if (missingStores is null || missingStores.Count == 0)
            await VerifyProtoInputsAsync(root, verifiedProtoContents, inspectAttributes, readProtoFile);
        else
        {
            var expected = VerifyProtoProjectConfiguration(root, inspectAttributes);
            VerifyAvailableMaterializedProtoInputs(root, expected, verifiedProtoContents, inspectAttributes, readProtoFile);
        }

        // Recheck after reading the pinned inputs so concurrent worktree changes cannot pass the preflight.
        foreach (var (module, worktree) in worktreesToCheck)
            await EnsurePreparedProtoCheckoutCleanAsync(module, worktree, gitEnvironment);
    }

    /// <summary>不足する object store があっても、読める既存 checkout の固定 Proto バイト列を照合します。</summary>
    private static void VerifyAvailableMaterializedProtoInputs(string root,
        (string Include, string Root, string[] Excludes, string[] AdditionalImportDirs)[] expected,
        IReadOnlyDictionary<string, Dictionary<string, byte[]>> contentsBySubmodule,
        Func<string, FileAttributes>? inspectAttributes, Func<string, byte[]>? readProtoFile)
    {
        foreach (var module in RequiredProtoSubmodules)
        {
            if (!contentsBySubmodule.TryGetValue(module.Name, out var pinnedFiles) || pinnedFiles.Count == 0) continue;
            var worktree = Path.Combine(root, module.Path.Replace('/', Path.DirectorySeparatorChar));
            var attributes = GetInspectedPathAttributes(worktree, $"Proto working copy '{module.Path}'", inspectAttributes);
            if (attributes is null) continue;
            if ((attributes.Value & FileAttributes.Directory) == 0)
                throw new InvalidOperationException($"Proto working copy '{module.Path}' is not a directory; no Proto files were changed.");
            var gitMarker = GetInspectedPathAttributes(Path.Combine(worktree, ".git"), $"Proto working copy metadata '{module.Path}/.git'", inspectAttributes);
            if (gitMarker is null) continue;
            var inputs = module.Name == "ssl-game-controller"
                ? pinnedFiles.Keys
                : pinnedFiles.Keys.Where(path => !expected[1].Excludes.Any(exclude =>
                    string.Equals(path, exclude["src/external/ssl-simulation-protocol/".Length..], StringComparison.Ordinal)));
            VerifyMaterializedProtoFiles(root, module, inputs, pinnedFiles, inspectAttributes, readProtoFile);
        }
    }

    private static string OfficialProtoUrl(string name) => name switch
    {
        "ssl-game-controller" => "https://github.com/RoboCup-SSL/ssl-game-controller",
        "ssl-simulation-protocol" => "https://github.com/RoboCup-SSL/ssl-simulation-protocol",
        _ => throw new InvalidOperationException("Unknown fixed Proto source.")
    };

    private static string[] CleanupStagingAreas(IEnumerable<string> paths, Action<string>? cleanup)
    {
        var failures = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                if (cleanup is null)
                {
                    Directory.Delete(path, recursive: true);
                }
                else cleanup(path);
            }
            catch (Exception ex) { failures.Add($"'{path}' ({ex.Message})"); }
        }
        return failures.ToArray();
    }

    private static InvalidOperationException CreateStagingFailure(string message, IReadOnlyCollection<string> placedStores,
        Exception? operationFailure, IReadOnlyCollection<string> cleanupFailures)
    {
        var placed = placedStores.Count == 0 ? "none" : string.Join(", ", placedStores);
        var cleanup = cleanupFailures.Count == 0 ? string.Empty : $" Staging cleanup failed; residual paths: {string.Join(", ", cleanupFailures)}.";
        var operation = operationFailure is null ? string.Empty : $" {operationFailure.Message}";
        var causes = (operationFailure is null ? Enumerable.Empty<Exception>() : [operationFailure])
            .Concat(cleanupFailures.Select(path => new IOException($"Could not remove staging area {path}."))).ToArray();
        Exception? inner = causes.Length switch
        {
            0 => null,
            1 => causes[0],
            _ => new AggregateException(causes)
        };
        return new InvalidOperationException($"{message}. Stores placed by this run: {placed}.{operation}{cleanup}", inner);
    }

    private static DirectoryInfo CreateProtoStagingArea(string destination)
    {
        EnsureNoReparsePointAncestors(destination, "Proto object store");
        if (GetInspectedPathAttributes(destination, "Proto object store") is not null)
            throw new InvalidOperationException("Existing Proto object store was left untouched.");
        // Store staging outside the target tree, so a failed check leaves no new target directories.
        var existingParent = new DirectoryInfo(Path.GetDirectoryName(destination)!);
        while (!existingParent.Exists) existingParent = existingParent.Parent!;
        return Directory.CreateDirectory(Path.Combine(existingParent.FullName, $"duck-proto-{Guid.NewGuid():N}"));
    }

    private static async Task FetchProtoStoreAsync(string store, string url, string commit)
    {
        // Disallow inherited Git repository/config overrides and URL rewrites.
        var environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(key => key, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in CreateRestrictedGitEnvironment()) environment[pair.Key] = pair.Value;
        environment["GIT_ALLOW_PROTOCOL"] = "https";
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Path.GetDirectoryName(store)!, "absent.gitconfig");
        environment["GIT_TERMINAL_PROMPT"] = "0";
        var cwd = Path.GetDirectoryName(store)!;
        async Task Git(params string[] args)
        {
            var result = await CaptureAsync("git", args, cwd, environment);
            if (result.ExitCode != 0) throw new InvalidOperationException($"Git {args[0]} failed ({result.ExitCode}): {result.Stderr.Trim()}");
        }
        await Git("init", "--bare", "--template=", store);
        await Git("--git-dir", store, "-c", "http.sslVerify=true", "-c", "http.followRedirects=false",
            "-c", "credential.helper=", "fetch", "--no-tags", "--no-recurse-submodules", "--depth=1", url, commit);
        await Git("--git-dir", store, "update-ref", "HEAD", commit);
        await Git("--git-dir", store, "config", "remote.origin.url", url);
        await Git("--git-dir", store, "config", "core.bare", "false");
    }

    private static async Task EnsurePreparedProtoCheckoutCleanAsync(ProtoSubmodule module, string worktree,
        IReadOnlyDictionary<string, string?> gitEnvironment)
    {
        var indexEntries = await RunGitAsync(worktree, gitEnvironment, "ls-files", "-v", "-z");
        foreach (var entry in indexEntries.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.Length < 3 || entry[1] != ' ')
                throw LocalProtoAssetFailure(module, $"the saved index returned an unreadable entry '{entry}'");
            var tag = entry[0];
            if (char.IsLower(tag) || tag == 'S')
                throw LocalProtoAssetFailure(module, $"saved index flags hide worktree changes for '{entry[2..]}' (tag '{tag}')");
        }
        var status = await RunGitAsync(worktree, gitEnvironment, "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching");
        if (!string.IsNullOrWhiteSpace(status))
            throw new InvalidOperationException($"Existing Proto checkout '{module.Path}' has tracked, untracked, or ignored changes; it was left untouched. First status entry: {status.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0]}");
    }

    private static InvalidOperationException LocalProtoAssetFailure(ProtoSubmodule module, string actualState, Exception? inner = null) =>
        new($"Local Proto asset check failed for '{module.Path}': expected SHA {module.Commit}; actual local state: {actualState}. No submodule files were changed by this check. Safe next step: follow the manual Issue #158 preparation instructions in Testing/README.md, resolve the reported local state, and rerun the check.", inner);

    /// <summary>固定 Proto tree に適用される外部 filter がないことをテスト用に検査します。</summary>
    /// <param name="gitDirectory">検査対象の Git ディレクトリです。</param>
    /// <param name="commit">検査する固定 commit です。</param>
    /// <param name="environment">外部通信を制限する Git 環境です。</param>
    internal static Task VerifyNoApplicableFiltersForTestsAsync(string gitDirectory, string commit, IReadOnlyDictionary<string, string?> environment) =>
        VerifyNoApplicableFiltersAsync(gitDirectory, new ProtoSubmodule("test", "test", commit), environment);

    /// <summary>保存済み index と固定 Proto tree の一致をテスト用に検査します。</summary>
    /// <param name="gitDirectory">検査対象の Git ディレクトリです。</param>
    /// <param name="path">診断に使う対象パスです。</param>
    /// <param name="commit">照合する固定 commit です。</param>
    /// <param name="environment">外部通信を制限する Git 環境です。</param>
    /// <param name="required">既存 checkout 用の index が必須かを示します。</param>
    internal static Task VerifyModuleIndexForTestsAsync(string gitDirectory, string path, string commit,
        IReadOnlyDictionary<string, string?> environment, bool required) =>
        VerifyModuleIndexAsync(gitDirectory, new ProtoSubmodule("test", path, commit), environment, required);

    private static async Task VerifyNoApplicableFiltersAsync(string gitDirectory, ProtoSubmodule submodule, IReadOnlyDictionary<string, string?> environment, string? worktree = null)
    {
        var listing = await RunGitStrictAsync(Environment.CurrentDirectory, environment,
            "--git-dir", gitDirectory, "ls-tree", "-r", "-z", "--full-tree", submodule.Commit);
        var paths = new List<string>();
        foreach (var entry in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('\t');
            if (separator <= 0) throw new InvalidOperationException($"Git returned an unreadable tree entry while checking filters for '{submodule.Path}'.");
            var metadata = entry[..separator].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (metadata.Length != 3) throw new InvalidOperationException($"Git returned an unreadable tree entry while checking filters for '{submodule.Path}'.");
            if (metadata[1] == "blob") paths.Add(entry[(separator + 1)..]);
        }
        if (paths.Count == 0) throw new InvalidOperationException($"Pinned Proto submodule '{submodule.Path}' has no checkout blobs to inspect for filters.");

        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false, true),
            StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = new UTF8Encoding(false, true),
        };
        var attributeArguments = worktree is null
            ? new[] { "--git-dir", gitDirectory, "check-attr", "--all", "--source", submodule.Commit, "-z", "--stdin" }
            : new[] { "-C", worktree, "check-attr", "--all", "-z", "--stdin" };
        foreach (var argument in attributeArguments)
            info.ArgumentList.Add(argument);
        foreach (var setting in environment)
        {
            if (setting.Value is null) info.Environment.Remove(setting.Key);
            else info.Environment[setting.Key] = setting.Value;
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git attribute inspection.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            var input = Encoding.UTF8.GetBytes(string.Join('\0', paths) + '\0');
            await process.StandardInput.BaseStream.WriteAsync(input);
            process.StandardInput.Close();
            await process.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0 || !string.IsNullOrEmpty(stderr))
                throw new InvalidOperationException($"Effective filter attributes for '{submodule.Path}' could not be inspected safely. Git exited {process.ExitCode}: {stderr.Trim()}".Trim());

            var fields = stdout.Length == 0 ? Array.Empty<string>() : stdout.Split('\0', StringSplitOptions.None);
            if (fields.Length != 0 && (fields[^1].Length != 0 || (fields.Length - 1) % 3 != 0))
                throw new InvalidOperationException($"Git returned an incomplete filter-attribute result for '{submodule.Path}'; no Proto files were changed.");
            var knownPaths = paths.ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < fields.Length / 3; i++)
            {
                var outputPath = fields[i * 3];
                var attribute = fields[i * 3 + 1];
                var value = fields[i * 3 + 2];
                if (!knownPaths.Contains(outputPath) || string.IsNullOrEmpty(attribute))
                    throw new InvalidOperationException($"Git returned an ambiguous filter-attribute result for '{submodule.Path}'; no Proto files were changed.");
                if (attribute != "filter") continue;
                if (value == "unset" && !await HasUnsetFilterHelperAsync(gitDirectory, environment)) continue;
                if (value != "unset")
                    throw new InvalidOperationException($"Checkout filter '{value}' applies to '{submodule.Path}/{outputPath}'. External Git filters are not started; no Proto files were changed.");
                throw new InvalidOperationException($"Checkout filter attribute for '{submodule.Path}/{outputPath}' cannot be distinguished from an explicit unset filter value with an effective helper. No Proto files were changed.");
            }
        }
        catch
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            try { await process.WaitForExitAsync(); } catch { }
            throw;
        }
    }

    private static async Task VerifyModuleIndexAsync(string gitDirectory, ProtoSubmodule submodule, IReadOnlyDictionary<string, string?> environment, bool required)
    {
        FileAttributes gitDirectoryAttributes;
        try
        {
            gitDirectoryAttributes = File.GetAttributes(gitDirectory);
        }
        catch (Exception ex)
        {
            throw LocalProtoAssetFailure(submodule, $"saved Git directory '{gitDirectory}' could not be inspected", ex);
        }
        if ((gitDirectoryAttributes & FileAttributes.Directory) == 0 || (gitDirectoryAttributes & FileAttributes.ReparsePoint) != 0)
            throw LocalProtoAssetFailure(submodule, $"saved Git directory '{gitDirectory}' is not a regular directory");

        var indexPath = Path.Combine(gitDirectory, "index");
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(indexPath);
        }
        catch (FileNotFoundException) when (!required)
        {
            return;
        }
        catch (FileNotFoundException ex)
        {
            throw LocalProtoAssetFailure(submodule, "existing checkout has no saved index; it was left untouched", ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw LocalProtoAssetFailure(submodule, "saved index path is unavailable; it was left untouched", ex);
        }
        catch (Exception ex)
        {
            throw LocalProtoAssetFailure(submodule, $"saved index could not be read safely; it was left untouched ({ex.Message})", ex);
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) != 0)
            throw LocalProtoAssetFailure(submodule, $"saved index path '{indexPath}' is a reparse point or not a regular file; it was left untouched");
        string index;
        string tree;
        try
        {
            index = await RunGitAsync(Environment.CurrentDirectory, environment, "--git-dir", gitDirectory, "ls-files", "--stage", "-z");
            tree = await RunGitAsync(Environment.CurrentDirectory, environment, "--git-dir", gitDirectory, "ls-tree", "-r", "-z", "--full-tree", submodule.Commit);
        }
        catch (Exception ex)
        {
            throw LocalProtoAssetFailure(submodule, $"saved index or pinned tree query failed: {ex.Message}", ex);
        }
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) throw LocalProtoAssetFailure(submodule, "pinned tree query returned an unreadable entry");
            var metadata = entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (metadata.Length != 3 || metadata[1] is not ("blob" or "commit"))
                throw LocalProtoAssetFailure(submodule, "pinned tree query returned an unsupported entry");
            expected[entry[(tab + 1)..]] = $"{metadata[0]} {metadata[2]}";
        }
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in index.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) throw LocalProtoAssetFailure(submodule, "saved index query returned an unmerged or unreadable entry; it was left untouched");
            var metadata = entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (metadata.Length != 3 || metadata[2] != "0" || !actual.TryAdd(entry[(tab + 1)..], $"{metadata[0]} {metadata[1]}"))
                throw LocalProtoAssetFailure(submodule, "saved index query returned conflicts or duplicate entries; it was left untouched");
        }
        if (actual.Count != expected.Count || expected.Any(pair => !actual.TryGetValue(pair.Key, out var value) || value != pair.Value))
            throw LocalProtoAssetFailure(submodule, $"saved index differs from pinned tree {submodule.Commit}; it was left untouched");
    }

    private static async Task<bool> HasUnsetFilterHelperAsync(string gitDirectory, IReadOnlyDictionary<string, string?> environment)
    {
        foreach (var operation in new[] { "clean", "smudge", "process" })
        {
            var result = await CaptureAsync("git", ["--git-dir", gitDirectory, "config", "--get-all", $"filter.unset.{operation}"], Environment.CurrentDirectory, environment);
            if (result.ExitCode == 0) return true;
            if (result.ExitCode != 1 || !string.IsNullOrEmpty(result.Stderr))
                throw new InvalidOperationException($"The effective filter.unset.{operation} helper could not be inspected safely. No Proto files were changed. {result.Stderr.Trim()}".Trim());
        }
        return false;
    }

    private static async Task<Dictionary<string, byte[]>> VerifyObjectClosureAsync(string gitDir, ProtoSubmodule submodule, IReadOnlyDictionary<string, string?> environment)
    {
        try
        {
            var tree = (await RunGitAsync(Environment.CurrentDirectory, environment, "--git-dir", gitDir, "rev-parse", $"{submodule.Commit}^{{tree}}")).Trim();
            var listing = await RunGitAsync(Environment.CurrentDirectory, environment, "--git-dir", gitDir, "ls-tree", "-r", "-t", "-z", "--full-tree", submodule.Commit);
            var objects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [submodule.Commit] = "commit", [tree] = "tree" };
            var protoObjects = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var tab = entry.IndexOf('\t');
                if (tab < 0) throw new InvalidOperationException("The local object listing could not be parsed.");
                var metadata = entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (metadata.Length != 3) throw new InvalidOperationException("A local object entry could not be parsed.");
                if (metadata[1] is "tree" or "blob")
                {
                    if (objects.TryGetValue(metadata[2], out var previousType) && previousType != metadata[1])
                        throw new InvalidOperationException($"Object {metadata[2]} has conflicting types in the pinned tree.");
                    objects[metadata[2]] = metadata[1];
                }
                var path = entry[(tab + 1)..];
                if (metadata[1] == "blob" && path.StartsWith("proto/", StringComparison.Ordinal) && path.EndsWith(".proto", StringComparison.Ordinal))
                    protoObjects[path] = metadata[2];
            }

            if (protoObjects.Count == 0) throw new InvalidOperationException("The pinned tree has no Proto files to verify.");
            var verifiedObjects = await VerifyObjectBatchAsync(gitDir, objects, protoObjects.Values.ToHashSet(StringComparer.OrdinalIgnoreCase), environment);
            return protoObjects.ToDictionary(pair => pair.Key, pair => verifiedObjects[pair.Value], StringComparer.Ordinal);
        }
        catch (InvalidOperationException ex)
        {
            throw LocalProtoAssetFailure(submodule,
                $"object closure is missing, corrupt, or could not be verified; no fetch was attempted. {ex.Message}", ex);
        }
    }

    private static async Task<Dictionary<string, byte[]>> VerifyObjectBatchAsync(string gitDir, IReadOnlyDictionary<string, string> objects,
        IReadOnlySet<string> retain, IReadOnlyDictionary<string, string?> environment)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--git-dir"); info.ArgumentList.Add(gitDir);
        info.ArgumentList.Add("cat-file"); info.ArgumentList.Add("--batch");
        foreach (var pair in environment)
        {
            if (pair.Value is null) info.Environment.Remove(pair.Key);
            else info.Environment[pair.Key] = pair.Value;
        }
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git object closure inspection.");
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            using var stdout = new BufferedStream(process.StandardOutput.BaseStream, 64 * 1024);
            var verifiedProtoObjects = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var readTask = ReadAndVerifyObjectBatchAsync(stdout, objects, retain, verifiedProtoObjects);
            var requested = Encoding.ASCII.GetBytes(string.Join('\n', objects.Keys) + "\n");
            async Task WriteRequestsAsync()
            {
                await process.StandardInput.BaseStream.WriteAsync(requested);
                process.StandardInput.Close();
            }
            var writeTask = WriteRequestsAsync();
            if (await Task.WhenAny(readTask, writeTask) == readTask)
                await readTask;
            await writeTask;
            await readTask;
            await process.WaitForExitAsync();
            var error = await stderr;
            if (process.ExitCode != 0 || !string.IsNullOrEmpty(error))
                throw new InvalidOperationException($"Git could not read the complete local Proto object batch: {error.Trim()}");
            return verifiedProtoObjects;
        }
        catch
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            try { await process.WaitForExitAsync(); } catch { }
            throw;
        }
    }

    private static async Task ReadAndVerifyObjectBatchAsync(Stream output, IReadOnlyDictionary<string, string> objects,
        IReadOnlySet<string> retain, Dictionary<string, byte[]> retainedObjects)
    {
        foreach (var (requestedOid, expectedType) in objects)
        {
            var line = await ReadAsciiLineAsync(output, 256)
                ?? throw new InvalidOperationException($"Git object batch ended before object {requestedOid} was returned.");
            var headerFields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (headerFields.Length != 3 || !string.Equals(headerFields[0], requestedOid, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(headerFields[1], expectedType, StringComparison.Ordinal) ||
                !long.TryParse(headerFields[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size) || size < 0)
                throw new InvalidOperationException($"Git returned an invalid or missing object header for {requestedOid}: '{line}'.");

            var algorithm = requestedOid.Length switch
            {
                40 => HashAlgorithmName.SHA1,
                64 => HashAlgorithmName.SHA256,
                _ => throw new InvalidOperationException($"Object ID '{requestedOid}' has an unsupported format.")
            };
            using var hash = IncrementalHash.CreateHash(algorithm);
            hash.AppendData(Encoding.ASCII.GetBytes($"{expectedType} {size}\0"));
            MemoryStream? capture = null;
            if (retain.Contains(requestedOid))
            {
                if (size > int.MaxValue) throw new InvalidOperationException($"Proto object {requestedOid} is too large to verify as an input file.");
                capture = new MemoryStream(checked((int)size));
            }

            var buffer = new byte[81920];
            long remaining = size;
            while (remaining > 0)
            {
                var count = (int)Math.Min(buffer.Length, remaining);
                var read = await output.ReadAsync(buffer.AsMemory(0, count));
                if (read == 0) throw new InvalidOperationException($"Git truncated object {requestedOid} in its batch output.");
                hash.AppendData(buffer.AsSpan(0, read));
                if (capture is not null) await capture.WriteAsync(buffer.AsMemory(0, read));
                remaining -= read;
            }
            if (await ReadBatchByteAsync(output) != '\n')
                throw new InvalidOperationException($"Git returned an invalid terminator for object {requestedOid}.");
            var actualOid = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualOid, requestedOid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Object {requestedOid} failed its content hash check (actual {actualOid}).");
            if (capture is not null)
            {
                retainedObjects[requestedOid] = capture.ToArray();
                capture.Dispose();
            }
        }
        if (await ReadBatchByteAsync(output) != -1)
            throw new InvalidOperationException("Git returned unexpected trailing data after the local object batch.");
    }

    private static async Task<string?> ReadAsciiLineAsync(Stream stream, int maximumLength)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var value = await ReadBatchByteAsync(stream);
            if (value == -1) return bytes.Count == 0 ? null : throw new InvalidOperationException("Git returned a truncated object header.");
            if (value == '\n') return Encoding.ASCII.GetString(bytes.ToArray());
            if (bytes.Count >= maximumLength) throw new InvalidOperationException("Git returned an oversized object header.");
            bytes.Add((byte)value);
        }
    }

    private static async Task<int> ReadBatchByteAsync(Stream stream)
    {
        var value = new byte[1];
        var read = await stream.ReadAsync(value.AsMemory());
        return read == 0 ? -1 : value[0];
    }

    private static (string Include, string Root, string[] Excludes, string[] AdditionalImportDirs)[] VerifyProtoProjectConfiguration(
        string root, Func<string, FileAttributes>? inspectAttributes = null)
    {
        var projectPath = Path.Combine(root, "SslProto", "SslProto.csproj");
        if (!File.Exists(projectPath)) throw new InvalidOperationException("SslProto/SslProto.csproj is missing; Proto inputs cannot be verified.");
        var project = LoadBuildXml(projectPath);
        VerifyReviewedProtoDeclarations(projectPath, project, isProject: true, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var propertiesPath = ResolveDirectoryBuildPropsPath(root, projectDirectory);
        var properties = propertiesPath is null ? null : LoadOptionalBuildFile(propertiesPath, "Directory.Build.props", inspectAttributes);
        if (properties is not null && propertiesPath is not null)
            VerifyReviewedProtoDeclarations(propertiesPath, properties!, isProject: false, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var buildSettings = ReadProtoBuildSettings(projectPath, project, propertiesPath, properties);
        if (buildSettings.ContainsKey("Protobuf_StandardImportsPath"))
            throw new InvalidOperationException("Protobuf_StandardImportsPath is explicitly changed by the project, loaded Directory.Build.props, or process environment; the standard import set is indeterminate and no Proto files were changed.");
        if (!buildSettings.TryGetValue("ImportDirectoryBuildTargets", out var importTargets) || !string.Equals(importTargets, "false", StringComparison.OrdinalIgnoreCase))
        {
            var targetsPath = ResolveDirectoryBuildTargetsPath(root, projectDirectory, buildSettings);
            var targets = targetsPath is null ? null : LoadOptionalBuildFile(targetsPath, "Directory.Build.targets", inspectAttributes);
            if (targets is not null)
            {
                VerifyReviewedProtoDeclarations(targetsPath!, targets, isProject: false, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                if (ReadProtoBuildSettings(targetsPath!, targets, null, null, includeSelectors: false)
                    .ContainsKey("Protobuf_StandardImportsPath"))
                    throw new InvalidOperationException($"Loaded build file '{targetsPath}' changes Protobuf_StandardImportsPath; the standard import set is indeterminate and no Proto files were changed.");
            }
        }
        var items = project.Descendants().Where(IsProtobufItem).ToArray();
        if (items.Length != 2) throw new InvalidOperationException("SslProto.csproj must contain exactly the two reviewed Protobuf input groups.");
        var expected = new[]
        {
            (Include: "src/external/ssl-game-controller/proto/**/*.proto", Root: "src/external/ssl-game-controller/proto", Excludes: Array.Empty<string>(), Additional: Array.Empty<string>()),
            (Include: "src/external/ssl-simulation-protocol/proto/**/*.proto", Root: "src/external/ssl-simulation-protocol/proto", Excludes: new[] { "src/external/ssl-simulation-protocol/proto/ssl_gc_common.proto", "src/external/ssl-simulation-protocol/proto/ssl_vision_geometry.proto", "src/external/ssl-simulation-protocol/proto/ssl_vision_detection.proto" }, Additional: new[] { "src/external/ssl-game-controller/proto/state", "src/external/ssl-game-controller/proto/vision" }),
        };
        for (var i = 0; i < expected.Length; i++)
        {
            var item = items[i];
            var rule = expected[i];
            var protoCompile = item.Attribute("ProtoCompile")?.Value ?? item.Elements().FirstOrDefault(element => element.Name.LocalName == "ProtoCompile")?.Value;
            if (protoCompile is not null && !string.Equals(protoCompile.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SslProto.csproj Protobuf item #{i + 1} sets ProtoCompile to '{protoCompile.Trim()}'; the effective compile input is not the reviewed default, so no Proto files were changed.");
            if (item.Attribute("Include")?.Value.Trim() != rule.Include || item.Attribute("ProtoRoot")?.Value.Trim() != rule.Root)
                throw new InvalidOperationException($"SslProto.csproj Protobuf include or ProtoRoot #{i + 1} is ambiguous or unexpected.");
            var actualExcludes = SplitMsBuildList(item.Attribute("Exclude")?.Value);
            if (!actualExcludes.SequenceEqual(rule.Excludes, StringComparer.Ordinal))
                throw new InvalidOperationException($"SslProto.csproj Protobuf exclude set #{i + 1} differs from the reviewed contract: {string.Join(", ", actualExcludes)}");
            var actualAdditional = SplitMsBuildList(item.Attribute("AdditionalImportDirs")?.Value);
            if (!actualAdditional.SequenceEqual(rule.Additional, StringComparer.Ordinal))
                throw new InvalidOperationException($"SslProto.csproj AdditionalImportDirs #{i + 1} differs from the reviewed contract: {string.Join(", ", actualAdditional)}");
        }

        return expected;
    }

    private static Task VerifyProtoInputsAsync(string root,
        IReadOnlyDictionary<string, Dictionary<string, byte[]>> contentsBySubmodule,
        Func<string, FileAttributes>? inspectAttributes = null, Func<string, byte[]>? readProtoFile = null)
    {
        var expected = VerifyProtoProjectConfiguration(root, inspectAttributes);
        var filesBySubmodule = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        foreach (var submodule in RequiredProtoSubmodules)
        {
            if (!contentsBySubmodule.TryGetValue(submodule.Name, out var files) || files.Count == 0)
                throw LocalProtoAssetFailure(submodule, "verified Proto objects are unavailable");
            filesBySubmodule.Add(submodule.Name, files);
        }

        var gameFiles = filesBySubmodule["ssl-game-controller"];
        var simulationFiles = filesBySubmodule["ssl-simulation-protocol"];
        var excludedPaths = expected[1].Excludes.Select(path => path["src/external/ssl-simulation-protocol/".Length..]).ToHashSet(StringComparer.Ordinal);
        foreach (var excluded in excludedPaths)
            if (!simulationFiles.ContainsKey(excluded)) throw LocalProtoAssetFailure(RequiredProtoSubmodules[1], $"pinned tree is missing expected Proto input '{excluded}'");

        var gameInputs = gameFiles.Keys.ToHashSet(StringComparer.Ordinal);
        var simulationInputs = simulationFiles.Keys.Where(path => !excludedPaths.Contains(path)).ToHashSet(StringComparer.Ordinal);
        var protoContents = new List<(string Module, string Path, string Content)>();
        foreach (var file in gameInputs.Select(path => ("ssl-game-controller", path, gameFiles[path]))
            .Concat(simulationInputs.Select(path => ("ssl-simulation-protocol", path, simulationFiles[path]))))
        {
            string content;
            try { content = new UTF8Encoding(false, true).GetString(file.Item3); }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidOperationException($"Pinned Proto input '{file.Item1}/{file.Item2}' is not valid UTF-8.", ex);
            }
            protoContents.Add((file.Item1, file.Item2, content));
        }

        var gameImportDirs = new[] { "proto" };
        var simulationImportDirs = new[] { "proto", "proto/state", "proto/vision" };
        foreach (var importDir in new[] { "proto/state", "proto/vision" })
            if (!gameFiles.Keys.Any(path => path.StartsWith(importDir + "/", StringComparison.Ordinal)))
                throw LocalProtoAssetFailure(RequiredProtoSubmodules[0], $"pinned tree has no Proto input in required import directory 'ssl-game-controller/{importDir}'");

        foreach (var spec in RequiredProtoSubmodules)
        {
            var worktree = Path.Combine(root, spec.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(Path.Combine(worktree, ".git")) && !Directory.Exists(Path.Combine(worktree, ".git"))) continue;
            var included = spec.Name == "ssl-game-controller" ? gameInputs : simulationInputs;
            var pinnedFiles = spec.Name == "ssl-game-controller" ? gameFiles : simulationFiles;
            VerifyMaterializedProtoFiles(root, spec, included, pinnedFiles, inspectAttributes, readProtoFile);
            if (spec.Name == "ssl-game-controller")
                foreach (var importDir in new[] { "proto/state", "proto/vision" })
                    if (!Directory.Exists(Path.Combine(worktree, importDir.Replace('/', Path.DirectorySeparatorChar))))
                        throw LocalProtoAssetFailure(spec, $"prepared checkout is missing required import directory '{importDir}'");
        }

        foreach (var input in protoContents)
        {
            var importDirs = input.Module == "ssl-game-controller" ? gameImportDirs : simulationImportDirs;
            foreach (Match match in Regex.Matches(input.Content, @"(?m)^\s*import\s+(?:(?:public|weak)\s+)?""([^""]+)""\s*;"))
            {
                var import = match.Groups[1].Value;
                if (Path.IsPathRooted(import) || import.Split('/').Any(part => part == ".."))
                    throw new InvalidOperationException($"Proto import '{import}' in '{input.Module}/{input.Path}' escapes its import roots.");
                if (import.StartsWith("google/protobuf/", StringComparison.Ordinal)) continue;
                var found = importDirs.Any(directory =>
                    input.Module == "ssl-game-controller"
                        ? gameFiles.ContainsKey($"{directory}/{import}")
                        : simulationFiles.ContainsKey($"{directory}/{import}") || gameFiles.ContainsKey($"{directory}/{import}"));
                if (!found)
                {
                    var module = RequiredProtoSubmodules.Single(item => item.Name == input.Module);
                    throw LocalProtoAssetFailure(module, $"pinned tree has no required import '{import}' referenced by '{input.Path}'");
                }
            }
        }

        if (gameInputs.Count == 0 || simulationInputs.Count == 0)
            throw new InvalidOperationException("The reviewed Protobuf include/exclude rules resolved to an empty input set.");
        return Task.CompletedTask;
    }

    /// <summary>実効 Proto 入力に関係する宣言だけを静的に確認し、未確定なら配置前に停止します。</summary>
    private static void VerifyReviewedProtoDeclarations(string path, XDocument document, bool isProject, HashSet<string> visited)
    {
        var fullPath = Path.GetFullPath(path);
        if (!visited.Add(fullPath)) return;
        var root = document.Root;
        if (root is null) throw new InvalidOperationException($"Build file '{path}' has no XML root; Proto inputs are indeterminate and no Proto files were changed.");
        if (isProject && root.Attribute("Condition") is not null)
            throw new InvalidOperationException($"SslProto.csproj has a project-level Condition; Proto inputs are indeterminate and no Proto files were changed.");

        foreach (var item in document.Descendants().Where(IsProtobufItem))
        {
            if (item.Attribute("Update") is not null || item.Attribute("Remove") is not null)
                throw new InvalidOperationException($"Build file '{path}' updates or removes Protobuf items; the effective Proto inputs are indeterminate and no Proto files were changed.");
            if (!isProject)
                throw new InvalidOperationException($"Loaded build file '{path}' declares Protobuf items; the effective Proto inputs are not the reviewed project declarations and no Proto files were changed.");
            for (var ancestor = item; ancestor is not null; ancestor = ancestor.Parent)
            {
                if (ancestor.Attribute("Condition") is not null || ancestor.Name.LocalName is "Choose" or "When" or "Target")
                    throw new InvalidOperationException("SslProto.csproj gates a Protobuf declaration with a condition or target; effective Proto inputs are indeterminate and no Proto files were changed.");
            }
            var protoCompile = item.Attribute("ProtoCompile")?.Value ?? item.Elements().FirstOrDefault(element => element.Name.LocalName == "ProtoCompile")?.Value;
            if (protoCompile is not null && !string.Equals(protoCompile.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Build file '{path}' changes ProtoCompile metadata to '{protoCompile.Trim()}'; effective Proto inputs are indeterminate and no Proto files were changed.");
        }

        foreach (var declaration in document.Descendants().Where(element => element.Name.LocalName is "EnableDefaultProtobufItems" or "ProtoCompile"))
        {
            if (declaration.Ancestors().Any(IsProtobufItem)) continue;
            var value = declaration.Value.Trim();
            if (declaration.Name.LocalName == "ProtoCompile" && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) continue;
            throw new InvalidOperationException($"Build file '{path}' declares {declaration.Name.LocalName}, which can alter effective Proto inputs; no Proto files were changed.");
        }

        foreach (var output in document.Descendants().Where(element => element.Name.LocalName == "Output" &&
                     string.Equals(element.Attribute("ItemName")?.Value, "Protobuf", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Build file '{path}' creates Protobuf items from a target; effective Proto inputs are indeterminate and no Proto files were changed.");

        foreach (var import in document.Descendants().Where(element => element.Name.LocalName == "Import"))
        {
            var importedPath = ResolveStaticBuildImport(fullPath, import);
            if (!visited.Contains(importedPath))
                VerifyReviewedProtoDeclarations(importedPath, LoadBuildXml(importedPath), isProject: false, visited);
        }
    }

    private static bool IsProtobufItem(XElement element) =>
        string.Equals(element.Name.LocalName, "Protobuf", StringComparison.OrdinalIgnoreCase);

    /// <summary>評価を要しない単一の import パスだけを受け入れます。</summary>
    private static string ResolveStaticBuildImport(string importingPath, XElement import)
    {
        var expression = import.Attribute("Project")?.Value.Trim();
        if (string.IsNullOrEmpty(expression) || expression.IndexOfAny(['$', '@', '*', '?', '%', ';']) >= 0 ||
            import.Attribute("Sdk") is not null)
            throw new InvalidOperationException($"Build file '{importingPath}' has an import whose target cannot be resolved statically; effective Proto inputs are indeterminate and no Proto files were changed.");
        var importedPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(importingPath)!,
            expression.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(importedPath))
            throw new InvalidOperationException($"Build file '{importingPath}' imports unavailable file '{expression}'; effective Proto inputs are indeterminate and no Proto files were changed.");
        return importedPath;
    }

    /// <summary>この preflight が扱う MSBuild 設定だけを読み、未知の条件式は書込み前に拒否します。</summary>
    private static Dictionary<string, string> ReadProtoBuildSettings(string projectPath, XDocument project,
        string? propertiesPath, XDocument? properties, bool includeSelectors = true)
    {
        var names = includeSelectors
            ? new HashSet<string>(["DirectoryBuildTargetsPath", "ImportDirectoryBuildTargets", "Protobuf_StandardImportsPath"], StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(["Protobuf_StandardImportsPath"], StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var environmentValue = GetEnvironmentProperty(name);
            if (environmentValue is not null && !(name == "ImportDirectoryBuildTargets" && environmentValue.Length == 0))
                AddBuildSetting(values, name, environmentValue);
        }
        var importedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (propertiesPath is not null && properties is not null)
            ReadBuildSettingsFromDocument(propertiesPath, properties, names, values, importedPaths);
        ReadBuildSettingsFromDocument(projectPath, project, names, values, importedPaths);
        return values;
    }

    private static void ReadBuildSettingsFromDocument(string path, XDocument document, HashSet<string> names,
        Dictionary<string, string> values, HashSet<string> importedPaths, string? conditionalImportFrom = null)
    {
        var fullPath = Path.GetFullPath(path);
        // MSBuild は同一パスの後続 import を評価しません。
        if (!importedPaths.Add(fullPath)) return;

        void Visit(XElement element)
        {
            if (element.Name.LocalName == "Import")
            {
                var importedPath = ResolveStaticBuildImport(fullPath, element);
                if (importedPaths.Contains(importedPath)) return;
                var imported = LoadBuildXml(importedPath);
                if (conditionalImportFrom is null && HasBuildCondition(element))
                {
                    // 読み込みを仮定しても、後続の確定した import を省略しないようにします。
                    var possibleImports = new HashSet<string>(importedPaths, importedPaths.Comparer);
                    ReadBuildSettingsFromDocument(importedPath, imported, names, values, possibleImports, fullPath);
                }
                else
                    ReadBuildSettingsFromDocument(importedPath, imported, names, values, importedPaths, conditionalImportFrom);
                return;
            }

            if (element.Name.LocalName == "PropertyGroup")
            {
                foreach (var property in element.Elements().Where(child => names.Contains(child.Name.LocalName)))
                {
                    if ((string.Equals(property.Name.LocalName, "ImportDirectoryBuildTargets", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(property.Name.LocalName, "DirectoryBuildTargetsPath", StringComparison.OrdinalIgnoreCase)) &&
                        element.Ancestors().Any(ancestor => ancestor.Name.LocalName == "Target"))
                        continue;
                    // 同じ値でも、先に読み込むと後続の import が無視され、最終値が変わることがあります。
                    if (conditionalImportFrom is not null)
                        throw new InvalidOperationException($"Build file '{conditionalImportFrom}' conditionally imports Proto-related settings: '{path}' sets '{property.Name.LocalName}'. The effective values are indeterminate and no Proto files were changed.");
                    if (HasBuildCondition(property))
                        throw new InvalidOperationException($"Build file '{path}' conditionally sets '{property.Name.LocalName}'; its effective Proto configuration is indeterminate and no Proto files were changed.");
                    var value = property.Value.Trim();
                    AddBuildSetting(values, property.Name.LocalName, value);
                }
            }

            foreach (var child in element.Elements()) Visit(child);
        }

        if (document.Root is null)
            throw new InvalidOperationException($"Build file '{path}' has no XML root; Proto inputs are indeterminate and no Proto files were changed.");
        foreach (var child in document.Root.Elements()) Visit(child);
    }

    private static void AddBuildSetting(Dictionary<string, string> values, string name, string value)
    {
        // MSBuild evaluates properties in order; an unconditional later assignment, including an empty value, replaces the earlier value.
        values[name] = value;
    }

    private static bool HasBuildCondition(XElement element) =>
        element.AncestorsAndSelf().Any(candidate => candidate.Attribute("Condition") is not null ||
            candidate.Name.LocalName is "Choose" or "When" or "Otherwise");

    private static string? GetEnvironmentProperty(string name)
    {
        var matches = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(entry => entry.Key is string key && string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value?.ToString() ?? string.Empty)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException($"Process environment has conflicting case variants for '{name}'; Proto inputs are indeterminate and no Proto files were changed.");
        return matches.FirstOrDefault();
    }

    private static string? ResolveDirectoryBuildPropsPath(string root, string projectDirectory)
    {
        var importProps = GetEnvironmentProperty("ImportDirectoryBuildProps");
        if (string.Equals(importProps, "false", StringComparison.OrdinalIgnoreCase)) return null;
        if (importProps is not null && !string.Equals(importProps, "true", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ImportDirectoryBuildProps has a non-boolean environment value; effective Proto inputs are indeterminate and no Proto files were changed.");
        var overridePath = GetEnvironmentProperty("DirectoryBuildPropsPath");
        if (string.IsNullOrEmpty(overridePath)) return FindNearestBuildFile(projectDirectory, "Directory.Build.props");
        if (overridePath.Contains('$') || overridePath.Contains('@') || overridePath.Contains('*') || overridePath.Contains('?') || !Path.IsPathFullyQualified(overridePath))
            throw new InvalidOperationException("DirectoryBuildPropsPath is not a fixed absolute path; loaded Proto-related settings are indeterminate and no Proto files were changed.");
        var fixedPath = EnsureBuildFilePath(overridePath);
        EnsurePathWithinRoot(root, fixedPath);
        return fixedPath;
    }

    private static string? ResolveDirectoryBuildTargetsPath(string root, string projectDirectory, IReadOnlyDictionary<string, string> settings)
    {
        if (settings.TryGetValue("ImportDirectoryBuildTargets", out var importTargets) &&
            !string.IsNullOrEmpty(importTargets) &&
            !string.Equals(importTargets, "true", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(importTargets, "false", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ImportDirectoryBuildTargets is not a literal true or false value; effective Proto inputs are indeterminate and no Proto files were changed.");
        if (settings.TryGetValue("DirectoryBuildTargetsPath", out var overridePath) && !string.IsNullOrEmpty(overridePath))
        {
            if (overridePath.Contains('$') || overridePath.Contains('@') || overridePath.Contains('*') || overridePath.Contains('?') || !Path.IsPathFullyQualified(overridePath))
                throw new InvalidOperationException("DirectoryBuildTargetsPath is not a fixed absolute path; effective Proto inputs are indeterminate and no Proto files were changed.");
            var fixedPath = EnsureBuildFilePath(overridePath);
            EnsurePathWithinRoot(root, fixedPath);
            return fixedPath;
        }
        return FindNearestBuildFile(projectDirectory, "Directory.Build.targets");
    }

    private static string EnsureBuildFilePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.Directory) != 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Build file '{fullPath}' is not a regular file; Proto inputs are indeterminate and no Proto files were changed.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return fullPath;
    }

    private static void EnsurePathWithinRoot(string root, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"Configured build file '{path}' is outside the repository and cannot be checked safely; no Proto files were changed.");
    }

    private static XDocument LoadBuildXml(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }

    private static XDocument? LoadOptionalBuildFile(string path, string description,
        Func<string, FileAttributes>? inspectAttributes)
    {
        var attributes = GetInspectedPathAttributes(path, description, inspectAttributes);
        if (attributes is null) return null;
        if ((attributes.Value & FileAttributes.Directory) != 0)
            throw new InvalidOperationException($"The {description} is a directory at '{path}'. Proto inputs cannot be verified.");
        try { return LoadBuildXml(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The {description} could not be read at '{path}'. Proto inputs cannot be verified.", ex);
        }
    }

    /// <summary>MSBuild が読む最も近いディレクトリ設定だけを探します。</summary>
    private static string? FindNearestBuildFile(string startDirectory, string name)
    {
        for (var directory = new DirectoryInfo(startDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, name);
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"Loaded build file candidate '{path}' is not a regular file; Proto inputs are indeterminate and no Proto files were changed.");
                return path;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (InvalidOperationException) { throw; }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Loaded build file candidate '{path}' could not be inspected; Proto inputs are indeterminate and no Proto files were changed.", ex);
            }
        }
        return null;
    }

    private static void VerifyMaterializedProtoFiles(string root, ProtoSubmodule spec, IEnumerable<string> inputs,
        IReadOnlyDictionary<string, byte[]>? pinnedFiles = null,
        Func<string, FileAttributes>? inspectAttributes = null, Func<string, byte[]>? readProtoFile = null)
    {
        var worktree = Path.Combine(root, spec.Path.Replace('/', Path.DirectorySeparatorChar));
        foreach (var proto in inputs)
        {
            var path = Path.Combine(worktree, proto.Replace('/', Path.DirectorySeparatorChar));
            EnsureNoReparsePoints(root, path, inspectAttributes);
            if (!File.Exists(path))
                throw LocalProtoAssetFailure(spec, $"prepared checkout is missing required input '{proto}'");
            if (pinnedFiles is null) continue;
            if (!pinnedFiles.TryGetValue(proto, out var pinned))
                throw LocalProtoAssetFailure(spec, $"pinned Proto input '{spec.Path}/{proto}' is unavailable");
            byte[] actual;
            try { actual = (readProtoFile ?? File.ReadAllBytes)(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw LocalProtoAssetFailure(spec, $"prepared Proto input '{proto}' could not be read: {ex.Message}", ex);
            }
            if (!ProtoBytesMatchCheckout(actual, pinned))
                throw LocalProtoAssetFailure(spec, $"prepared input '{spec.Path}/{proto}' differs from its pinned blob; it was left untouched");
        }
    }

    private static bool ProtoBytesMatchCheckout(byte[] actual, byte[] pinned)
    {
        if (actual.AsSpan().SequenceEqual(pinned)) return true;
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            static string NormalizeLines(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal);
            return string.Equals(NormalizeLines(utf8.GetString(actual)), NormalizeLines(utf8.GetString(pinned)), StringComparison.Ordinal);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static string[] SplitMsBuildList(string? value) => (value ?? string.Empty)
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async Task<string> RunGitAsync(string workingDirectory, IReadOnlyDictionary<string, string?> environment, params string[] arguments)
    {
        var result = await CaptureAsync("git", arguments, workingDirectory, environment);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Git inspection failed ({string.Join(" ", arguments)}): {result.Stderr.Trim()} {result.Stdout.Trim()}".Trim());
        return result.Stdout;
    }

    private static async Task<string> RunGitStrictAsync(string workingDirectory, IReadOnlyDictionary<string, string?> environment, params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = new UTF8Encoding(false, true),
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var setting in environment)
        {
            if (setting.Value is null) info.Environment.Remove(setting.Key);
            else info.Environment[setting.Key] = setting.Value;
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git attribute-tree inspection.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0 || stderr.Length != 0)
                throw new InvalidOperationException($"Git attribute-tree inspection failed ({string.Join(" ", arguments)}): {stderr.Trim()} {stdout.Trim()}".Trim());
            return stdout;
        }
        catch
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            try { await process.WaitForExitAsync(); } catch { }
            throw;
        }
    }

    private static void EnsureNoReparsePoints(string root, string path, Func<string, FileAttributes>? inspectAttributes = null)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"Proto path '{path}' is outside the inspected root '{root}'.");
        _ = GetInspectedPathAttributes(fullPath, "Proto path", inspectAttributes);
    }

    private static void EnsureNoReparsePointAncestors(string path, string description,
        Func<string, FileAttributes>? inspectAttributes = null)
    {
        _ = GetInspectedPathAttributes(path, description, inspectAttributes);
    }

    /// <summary>パスとすべての祖先を検査し、検査できた不在と不正・読取不能な状態を区別します。</summary>
    internal static FileAttributes? GetInspectedPathAttributes(string path, string description,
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
        FileAttributes? result = null;
        while (chain.Count > 0)
        {
            var entry = chain.Pop();
            FileAttributes attributes;
            try { attributes = (inspectAttributes ?? File.GetAttributes)(entry); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"The {description} could not be inspected at '{entry}'. No Proto files were changed.", ex);
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"The {description} contains a symlink or reparse point at '{entry}'. No Proto files were changed.");
            if (chain.Count > 0 && (attributes & FileAttributes.Directory) == 0)
                throw new InvalidOperationException($"The {description} has a non-directory ancestor at '{entry}'. No Proto files were changed.");
            result = attributes;
        }
        return result;
    }

    private static bool PathsEqual(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed record ProtoSubmodule(string Name, string Path, string Commit);

    private static async Task StopPersistentAsync(string docker, string stackId)
    {
        var lockPath = Path.Combine(Path.GetTempPath(), StackLockName);
        await StopPersistentAsync(stackId, lockPath, arguments => CaptureAsync(docker, arguments));
    }

    /// <summary>排他ロックを保持し、選択したスタックの所有表示をすべて確認してから片付けます。</summary>
    /// <param name="stackId">片付ける Duck スタックの識別子です。</param>
    /// <param name="lockPath">スタックの同時操作を防ぐ排他ロックのファイルパスです。</param>
    /// <param name="runDocker">Docker に引数を渡し、終了値と標準出力・標準エラーを返す処理です。</param>
    /// <returns>所有確認と片付けの完了を表す非同期処理です。</returns>
    internal static async Task StopPersistentAsync(string stackId, string lockPath,
        Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>> runDocker)
    {
        ValidateStackId(stackId);
        var projectHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{stackId}\0{stackId}")))
            .ToLowerInvariant()[..20];
        var composeProject = $"duck-{projectHash}";
        var composeFile = Path.Combine(Path.GetTempPath(), $"{composeProject}.compose.yaml");
        FileStream lease;
        try { lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new InvalidOperationException($"Could not acquire Duck's stack ownership lock '{lockPath}'; an AppHost or cleanup may be active. No containers were changed.", ex); }
        await using (lease)
        {
            var composeManifestExists = File.Exists(composeFile);
            if (composeManifestExists)
                await VerifyPersistentComposeOwnershipAsync(composeProject, stackId, runDocker);
            var listArguments = new List<string>
            {
                "ps", "-aq", "--no-trunc",
                "--filter", $"label=duck.aspire.stack={stackId}",
                "--filter", $"label=duck.aspire.run={stackId}",
            };
            var listed = await runDocker(listArguments.ToArray());
            if (listed.ExitCode != 0) throw new InvalidOperationException("Could not list containers for the selected persistent Duck stack.");
            var ids = listed.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var inspectedResources = new List<(string Id, string ResourceRole)>();
            foreach (var id in ids)
            {
                var inspect = await runDocker(["inspect", "--format", "{{json .Config.Labels}}", id]);
                if (inspect.ExitCode != 0) throw new InvalidOperationException($"Could not verify container {id}; it was left untouched.");
                using var labelsDoc = JsonDocument.Parse(inspect.Stdout);
                var labels = labelsDoc.RootElement;
                var role = GetLabel(labels, "duck.aspire.resource");
                var composeProjectLabel = GetLabel(labels, "com.docker.compose.project");
                var isComposeResource = role?.StartsWith("compose-", StringComparison.Ordinal) ?? false;
                if (GetLabel(labels, "duck.aspire.owner") != "duck-apphost" ||
                    GetLabel(labels, "duck.aspire.stack") != stackId ||
                    GetLabel(labels, "duck.aspire.run") != stackId ||
                    string.IsNullOrWhiteSpace(role) ||
                    (composeManifestExists
                        ? (composeProjectLabel is not null && composeProjectLabel != composeProject) || isComposeResource != (composeProjectLabel == composeProject)
                        : composeProjectLabel is not null || isComposeResource))
                    throw new InvalidOperationException($"Container {id} did not match owner/stack/run/Compose project/resource-role labels; it was left untouched.");
                inspectedResources.Add((id, role));
            }
            var containerIdsToRemove = composeManifestExists
                ? inspectedResources.Where(resource => !resource.ResourceRole.StartsWith("compose-", StringComparison.Ordinal)).Select(resource => resource.Id)
                : inspectedResources.Select(resource => resource.Id);
            foreach (var id in containerIdsToRemove)
                await RunDockerCheckedAsync(runDocker, ["rm", "-f", id], $"Remove owned container {id}");
            if (composeManifestExists)
            {
                await RunDockerCheckedAsync(runDocker,
                    ["compose", "--project-name", composeProject, "--file", composeFile, "down", "--remove-orphans", "--timeout", "15", "--rmi", "local"],
                    $"Stop persistent Compose project {composeProject}");
            }
            var remaining = await runDocker(["ps", "-aq", "--no-trunc",
                "--filter", $"label=duck.aspire.stack={stackId}",
                "--filter", $"label=duck.aspire.run={stackId}"]);
            if (remaining.ExitCode != 0 || !string.IsNullOrWhiteSpace(remaining.Stdout)) throw new InvalidOperationException("Selected persistent Duck stack still has containers after cleanup.");
            if (composeManifestExists) File.Delete(composeFile);
            Console.WriteLine($"Removed only verified containers and local Compose images for stack/run ID '{stackId}'.");
        }
    }

    private static async Task VerifyPersistentComposeOwnershipAsync(
        string projectName,
        string stackId,
        Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>> runDocker)
    {
        var containers = await runDocker(["ps", "-aq", "--no-trunc", "--filter", $"label=com.docker.compose.project={projectName}"]);
        if (containers.ExitCode != 0) throw new InvalidOperationException("Could not inspect the selected persistent Compose project; no containers were changed.");
        foreach (var id in containers.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var inspected = await runDocker(["inspect", "--format", "{{json .Config.Labels}}", id]);
            if (inspected.ExitCode != 0) throw new InvalidOperationException($"Could not verify Compose container {id}; it was left untouched.");
            using var document = JsonDocument.Parse(inspected.Stdout);
            var labels = document.RootElement;
            if (GetLabel(labels, "com.docker.compose.project") != projectName ||
                GetLabel(labels, "duck.aspire.owner") != "duck-apphost" ||
                GetLabel(labels, "duck.aspire.stack") != stackId ||
                GetLabel(labels, "duck.aspire.run") != stackId ||
                !(GetLabel(labels, "duck.aspire.resource")?.StartsWith("compose-", StringComparison.Ordinal) ?? false))
            {
                throw new InvalidOperationException($"Compose container {id} did not match the selected Duck stack labels; no containers were changed.");
            }
        }

        var networks = await runDocker(["network", "ls", "-q", "--filter", $"label=com.docker.compose.project={projectName}"]);
        if (networks.ExitCode != 0) throw new InvalidOperationException("Could not inspect the selected persistent Compose networks; no containers were changed.");
        foreach (var id in networks.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var inspected = await runDocker(["network", "inspect", "--format", "{{json .Labels}}", id]);
            if (inspected.ExitCode != 0) throw new InvalidOperationException($"Could not verify Compose network {id}; it was left untouched.");
            using var document = JsonDocument.Parse(inspected.Stdout);
            if (GetLabel(document.RootElement, "com.docker.compose.project") != projectName)
                throw new InvalidOperationException($"Compose network {id} did not match the selected project; no containers were changed.");
        }
    }

    private static async Task RunDockerCheckedAsync(
        Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>> runDocker,
        string[] arguments,
        string step)
    {
        Console.WriteLine($"==> {step}");
        var result = await runDocker(arguments);
        Console.Write(result.Stdout);
        Console.Error.Write(result.Stderr);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{step} failed with exit code {result.ExitCode}.");
    }

    private static string? GetLabel(JsonElement labels, string key) => labels.TryGetProperty(key, out var value) ? value.GetString() : null;

    private static async Task RunCheckedAsync(string exe, string[] args, string cwd, IReadOnlyDictionary<string, string?>? env, string step)
    {
        Console.WriteLine($"==> {step}");
        var result = await CaptureAsync(exe, args, cwd, env);
        Console.Write(result.Stdout); Console.Error.Write(result.Stderr);
        if (result.ExitCode != 0) throw new InvalidOperationException($"{step} failed with exit code {result.ExitCode}.");
    }

    /// <summary>ログを先に確保し、AppHost の終了と両出力の記録完了を待ちます。</summary>
    /// <remarks>CreateNew で既存記録の上書きを避け、ログを開けない場合は AppHost を起動しません。</remarks>
    internal static async Task<int> RunLoggedAsync(string exe, string[] args, string cwd,
        IReadOnlyDictionary<string, string?> env, string logPath, Func<Task>? cleanupOwnedResources = null)
    {
        await using var file = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await using var log = new StreamWriter(file, new UTF8Encoding(false));
        return await RunAppHostAsync(exe, args, cwd, env, log, cleanupOwnedResources);
    }

    /// <summary>失敗時の回収を、この起動で新規作成した一時スタックに限定します。</summary>
    /// <param name="persistent">永続スタックを使う場合は <see langword="true"/> です。</param>
    /// <param name="cleanup">一時スタックを回収する処理です。</param>
    /// <returns>一時スタックの場合は回収処理、永続スタックの場合は <see langword="null"/> です。</returns>
    internal static Func<Task>? CreateFailureCleanup(bool persistent, Func<Task> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        return persistent ? null : cleanup;
    }

    /// <summary>共有コンソールの停止要求を受けても、子プロセスと出力を回収するまで待ちます。</summary>
    /// <remarks>出力処理に失敗した場合は AppHost とその子孫を終了し、session 資源を回収してから失敗を返します。</remarks>
    internal static async Task<int> RunAppHostAsync(string exe, string[] args, string cwd,
        IReadOnlyDictionary<string, string?> env, TextWriter log, Func<Task>? cleanupOwnedResources = null)
    {
        ConsoleCancelEventHandler keepLauncherAlive = (_, signal) => signal.Cancel = true;
        Console.CancelKeyPress += keepLauncherAlive;
        try
        {
            using var process = Start(exe, args, cwd, env, redirect: true);
            using var stopPumps = new CancellationTokenSource();
            var exited = process.WaitForExitAsync();
            var stdout = PumpAsync(process.StandardOutput, Console.Out, log, stopPumps.Token);
            var stderr = PumpAsync(process.StandardError, Console.Error, log, stopPumps.Token);
            try
            {
                var pending = new List<Task> { exited, stdout, stderr };
                while (pending.Count != 0)
                {
                    var completed = await Task.WhenAny(pending);
                    await completed;
                    pending.Remove(completed);
                }
                var summary = $"AppHost exited with code {process.ExitCode}; stdout and stderr drained.";
                await log.WriteLineAsync(summary);
                await log.FlushAsync();
                Console.WriteLine(summary);
                if (process.ExitCode != 0 && cleanupOwnedResources is not null)
                {
                    try { await cleanupOwnedResources(); }
                    catch (Exception cleanupException)
                    {
                        Console.Error.WriteLine($"Session stack cleanup also failed: {cleanupException.Message}");
                    }
                }
                return process.ExitCode;
            }
            catch
            {
                stopPumps.Cancel();
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
                try { await Task.WhenAll(exited, stdout, stderr); }
                catch { /* Keep the first output or process failure. */ }
                if (cleanupOwnedResources is not null)
                {
                    try { await cleanupOwnedResources(); }
                    catch (Exception cleanupException)
                    {
                        Console.Error.WriteLine($"Session stack cleanup also failed: {cleanupException.Message}");
                    }
                }
                throw;
            }
        }
        finally
        {
            Console.CancelKeyPress -= keepLauncherAlive;
        }
    }

    private static async Task PumpAsync(StreamReader reader, TextWriter console, TextWriter log,
        CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            lock (log)
            {
                log.WriteLine(line);
                log.Flush();
            }
            await console.WriteLineAsync(line.AsMemory(), cancellationToken);
        }
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> CaptureAsync(string exe, params string[] args) => CaptureAsync(exe, args, Environment.CurrentDirectory, null);
    private static async Task<(int ExitCode, string Stdout, string Stderr)> CaptureAsync(string exe, string[] args, string cwd, IReadOnlyDictionary<string, string?>? env)
    {
        using var process = Start(exe, args, cwd, env, redirect: true);
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout, await stderr);
    }

    private static Process Start(string exe, string[] args, string cwd, IReadOnlyDictionary<string, string?>? env, bool redirect)
    {
        var info = new ProcessStartInfo(exe) { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = redirect, RedirectStandardError = redirect };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        if (env is not null) foreach (var pair in env) { if (pair.Value is null) info.Environment.Remove(pair.Key); else info.Environment[pair.Key] = pair.Value; }
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start '{exe}'.");
    }

    private static string FindDocker()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var desktop = Path.Combine(local, "Programs", "DockerDesktop", "resources", "bin", "docker.exe");
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var systemDocker = Path.Combine(programFiles, "Docker", "Docker", "resources", "bin", "docker.exe");
        return File.Exists(desktop) ? desktop
            : File.Exists(systemDocker) ? systemDocker
            : FindExecutable("docker") ?? throw new InvalidOperationException("Docker CLI was not found. Start the already-installed Docker Desktop and ensure its CLI is available.");
    }

    private static string? FindExecutable(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
            if (OperatingSystem.IsWindows() && File.Exists(candidate + ".exe")) return candidate + ".exe";
        }
        return null;
    }

    /// <summary>起動ファイルが属する作業木を選択します。</summary>
    /// <param name="sourceFile">実行中の file-based 起動ファイルです。</param>
    /// <returns>起動ファイルの親から見つかった Duck リポジトリのルートです。</returns>
    internal static string FindRepositoryRoot(string sourceFile)
    {
        if (!Path.IsPathFullyQualified(sourceFile))
            throw new InvalidOperationException("The launcher's source path is unavailable.");
        var current = new FileInfo(sourceFile).Directory;
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Duck.slnx")) && Directory.Exists(Path.Combine(current.FullName, "Testing", "Duck.Testing.AppHost"))) return current.FullName;
            current = current.Parent;
        }
        throw new InvalidOperationException("Could not find the Duck repository containing the launcher's source file.");
    }

    private static void EnsureWindows() { if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("This launcher currently targets Windows PowerShell replacement workflow only."); }
    private static void ValidateStackId(string value) { if (!System.Text.RegularExpressions.Regex.IsMatch(value, "\\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)) throw new InvalidOperationException("PersistentStackId must be a 1-64 character ASCII name containing letters, digits, hyphen, or underscore."); }

    internal static string[] BuildStartupModeLines(Options options, string lifetime, string stackId, string runId,
        DateTime startedAtUtc, string? sourceCommit)
    {
        var lines = new List<string>
        {
            $"mode={lifetime}", $"stack_id={stackId}", $"run_id={runId}",
            $"started_at_utc={startedAtUtc:O}", $"testing_mode={options.StartupTestingMode}",
            $"game_controller_ui={(options.UsesAutomatedGameController ? "automated" : "manual")}",
        };
        if (options.RequiresCleanCheckout)
        {
            lines.Add($"source_commit={sourceCommit}");
            if (options.PlayMatch || options.WindowsMatchDiagnostic)
                lines.AddRange([$"match_half_seconds={options.HalfSeconds}", "match_maximum_duration_seconds=300"]);
            if (options.PlayMatch)
                lines.Add($"match_on_penalty={options.OnPenalty}");
            lines.AddRange(RequiredProtoSubmodules.Select(submodule => $"proto_{submodule.Name}={submodule.Commit}"));
        }
        return [.. lines];
    }

    /// <summary>シミュレーションの起動モードとスタック識別情報です。</summary>
    /// <param name="Persistent">停止後も Docker スタックを保持する場合は <see langword="true"/> です。</param>
    /// <param name="StopPersistent">保持中の Docker スタックを停止する場合は <see langword="true"/> です。</param>
    /// <param name="HostRuntime">RuntimeHost を Windows ホスト上で実行する場合は <see langword="true"/> です。</param>
    /// <param name="StackId">スタックを識別する ID です。</param>
    internal static IEnumerable<string[]> BuildWindowsMatchPullCommands(Options options, string? craneTag = null)
    {
        if (options.PlayMatch)
        {
            var settings = FixedMatchDocker.ResolveStandardImageSettings(_ => null) with { Crane = FixedMatchDocker.ResolveWindowsMatchCraneTag(craneTag) };
            foreach (var image in FixedMatchDocker.CreateConfiguredTagImages(settings))
                yield return ["pull", "--platform", "linux/amd64", image.Reference];
        }

        if (options.PlayMatch)
            yield return ["pull", "--platform", "linux/amd64", FixedMatchDocker.ActiveAutoRefReference];

        foreach (var observer in new[] { FixedMatchDocker.VisionViewerReference,
            FixedMatchDocker.TigersTrackerReference, FixedMatchDocker.ErForceTrackerReference })
            yield return ["pull", "--platform", "linux/amd64", observer];
    }

    internal sealed record Options(bool Persistent, bool StopPersistent, bool HostRuntime, string StackId, bool PlayMatch = false, int HalfSeconds = 45, bool PrepareMissing = false, bool DockerMatch = false, bool WindowsMatchDiagnostic = false, bool AutoPrepareMissing = false, bool FreshCacheVerification = false, bool ClearDockerCache = false, bool AcquireFromCleanCache = false, string? VerifiedEngineId = null, string? VerifiedDockerEndpoint = null, string OnPenalty = "stop")
    {
        internal bool RequiresCleanCheckout => PlayMatch || DockerMatch || WindowsMatchDiagnostic;
        internal bool UsesAutomatedGameController => PlayMatch || DockerMatch || WindowsMatchDiagnostic;
        internal string StartupTestingMode => PlayMatch ? "windows-host-match"
            : WindowsMatchDiagnostic ? "windows-match-diagnostic"
            : DockerMatch ? "match"
            : HostRuntime ? "base-host-runtime"
            : "base-helper-free-compose";

        /// <summary>コマンドライン引数を検証し、起動オプションに変換します。</summary>
        /// <param name="args">起動モードやスタック ID を指定する引数です。</param>
        /// <returns>検証済みの起動オプションです。</returns>
        /// <exception cref="ArgumentException">未知の引数、値の不足、または併用できない引数が指定されました。</exception>
        public static Options Parse(string[] args)
        {
            var persistent = false;
            var stop = false;
            var explicitHostRuntime = false;
            var helperFreeCompose = false;
            var playMatch = false;
            var dockerMatch = false;
            var windowsMatchDiagnostic = false;
            var prepareMissing = false;
            var autoPrepareMissing = false;
            var freshCacheVerification = false;
            var clearDockerCache = false;
            var acquireFromCleanCache = false;
            string? verifiedEngineId = null;
            string? verifiedDockerEndpoint = null;
            int? halfSeconds = null;
            string? onPenalty = null;
            string? id = null;
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--persistent": persistent = true; break;
                    case "--stop-persistent": stop = true; break;
                    case "--host-runtime": explicitHostRuntime = true; break;
                    case "--helper-free-compose": helperFreeCompose = true; break;
                    case "--play-match": playMatch = true; break;
                    case "--play-docker-match": dockerMatch = true; break;
                    case "--windows-match-diagnostic": windowsMatchDiagnostic = true; break;
                    case "--prepare-missing": prepareMissing = true; break;
                    case "--auto-prepare-missing": autoPrepareMissing = true; break;
                    case "--fresh-cache-verification": freshCacheVerification = true; break;
                    case "--clear-docker-cache": clearDockerCache = true; break;
                    case "--acquire-from-clean-cache": acquireFromCleanCache = true; break;
                    case "--verified-engine-id":
                        if (verifiedEngineId is not null || ++i >= args.Length || string.IsNullOrWhiteSpace(args[i]))
                            throw new ArgumentException("--verified-engine-id requires one non-empty Engine ID.");
                        verifiedEngineId = args[i].Trim();
                        break;
                    case "--verified-docker-endpoint":
                        if (verifiedDockerEndpoint is not null || ++i >= args.Length || string.IsNullOrWhiteSpace(args[i]))
                            throw new ArgumentException("--verified-docker-endpoint requires one concrete local Docker endpoint.");
                        verifiedDockerEndpoint = args[i].Trim();
                        break;
                    case "--on-penalty":
                        if (onPenalty is not null || ++i >= args.Length || args[i] is not ("stop" or "continue"))
                            throw new ArgumentException("--on-penalty requires one value: stop or continue.");
                        onPenalty = args[i];
                        break;
                    case "--half-seconds":
                        if (halfSeconds is not null || ++i >= args.Length ||
                            !int.TryParse(args[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 148)
                            throw new ArgumentException("--half-seconds requires one integer from 1 to 148.");
                        halfSeconds = seconds;
                        break;
                    case "--stack-id": if (++i >= args.Length) throw new ArgumentException("--stack-id requires a value."); id = args[i]; break;
                    case "--help":
                    case "-h":
                        Console.WriteLine("""
                            Usage: dotnet run --file scripts/start-duck-simulation.cs [-- OPTIONS]
                              No options                       Windows native RuntimeHost base simulation
                              --host-runtime                   Windows native RuntimeHost base simulation
                              --helper-free-compose          Run RuntimeHost inside Docker for this session
                              --play-match                   Windows RuntimeHost match; prepare missing fixed Proto and pull images on desktop-linux
                              --play-docker-match            Docker RuntimeHost standard match; prepare missing fixed inputs as needed
                              --windows-match-diagnostic     Diagnose one Windows RuntimeHost match
                              --prepare-missing              Acquire missing configured image tags with the Windows match diagnostic
                              --auto-prepare-missing         Opt in to acquire and start with missing configured tags without a prompt (Windows match diagnostic only)
                              --fresh-cache-verification     Restore/build in disposable .NET/NuGet areas, then stop before Docker mutation or startup (requires Windows diagnostic + auto-prepare)
                              --clear-docker-cache           Show a bounded fresh-cache cleanup plan; stop because shared Buildx exclusivity cannot be verified safely
                              --acquire-from-clean-cache     Verify an already-clean engine and acquire/start without deleting or pruning (the .cmd entry point enables this when DUCK_ACQUIRE_FROM_CLEAN_CACHE is set)
                              --verified-engine-id ID        Engine ID approved by the completed cleanup step (required by clean-cache acquisition)
                              --verified-docker-endpoint URI Concrete local Docker Desktop endpoint (required by clean-cache acquisition)
                              --half-seconds N               Windows match half seconds (1-148, default 45)
                              --on-penalty stop|continue    Windows --play-match only (default: stop; penalty_stopped can exit 0 before POST_GAME)
                              --persistent [--stack-id ID]   Keep the Docker RuntimeHost stack after exit
                              --stop-persistent --stack-id ID
                            """);
                        Environment.Exit(0);
                        break;
                    default: throw new ArgumentException($"Unknown argument '{args[i]}'.");
                }
            }
            if (persistent && stop) throw new ArgumentException("--persistent and --stop-persistent cannot be used together.");
            if (explicitHostRuntime && (helperFreeCompose || persistent || stop))
                throw new ArgumentException("--host-runtime cannot be combined with --helper-free-compose, --persistent, or --stop-persistent.");
            if (stop && id is null) throw new ArgumentException("--stop-persistent requires an explicit --stack-id.");
            if (id is not null) ValidateStackId(id);
            if ((playMatch && windowsMatchDiagnostic) || (dockerMatch && (playMatch || windowsMatchDiagnostic)))
                throw new ArgumentException("--play-match, --play-docker-match, and --windows-match-diagnostic are mutually exclusive.");
            if ((playMatch || dockerMatch || windowsMatchDiagnostic) && (explicitHostRuntime || helperFreeCompose || persistent || stop))
                throw new ArgumentException("Match modes cannot be combined with base RuntimeHost, helper-free Compose, persistent, or stop options.");
            var hostRuntime = !dockerMatch && !helperFreeCompose && !persistent && !stop;
            if (prepareMissing && !windowsMatchDiagnostic) throw new ArgumentException("--prepare-missing requires --windows-match-diagnostic.");
            if (autoPrepareMissing && !windowsMatchDiagnostic) throw new ArgumentException("--auto-prepare-missing requires --windows-match-diagnostic.");
            if (autoPrepareMissing) prepareMissing = true;
            if (freshCacheVerification && (!windowsMatchDiagnostic || !autoPrepareMissing))
                throw new ArgumentException("--fresh-cache-verification requires --windows-match-diagnostic and --auto-prepare-missing.");
            if (clearDockerCache && !freshCacheVerification)
                throw new ArgumentException("--clear-docker-cache requires --fresh-cache-verification.");
            if (acquireFromCleanCache &&
                (!freshCacheVerification || !autoPrepareMissing || !windowsMatchDiagnostic || clearDockerCache ||
                 (string.IsNullOrWhiteSpace(verifiedEngineId) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DUCK_VERIFIED_ENGINE_ID"))) ||
                 (string.IsNullOrWhiteSpace(verifiedDockerEndpoint) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DUCK_VERIFIED_DOCKER_ENDPOINT")))))
                throw new ArgumentException("--acquire-from-clean-cache requires --fresh-cache-verification, --auto-prepare-missing, --windows-match-diagnostic, and approved Engine ID/endpoint values; it cannot be combined with --clear-docker-cache.");
            if (acquireFromCleanCache)
            {
                verifiedEngineId ??= Environment.GetEnvironmentVariable("DUCK_VERIFIED_ENGINE_ID")?.Trim();
                verifiedDockerEndpoint ??= Environment.GetEnvironmentVariable("DUCK_VERIFIED_DOCKER_ENDPOINT")?.Trim();
            }
            if (!acquireFromCleanCache && (verifiedEngineId is not null || verifiedDockerEndpoint is not null))
                throw new ArgumentException("--verified-engine-id and --verified-docker-endpoint require --acquire-from-clean-cache.");
            if (acquireFromCleanCache && !FreshCacheDockerCleanup.IsSupportedLocalDockerDesktopEndpoint(verifiedDockerEndpoint!))
                throw new ArgumentException("--verified-docker-endpoint must be the local Docker Desktop Linux named pipe.");
            if (halfSeconds is not null && !playMatch && !windowsMatchDiagnostic) throw new ArgumentException("--half-seconds requires --play-match or --windows-match-diagnostic.");
            if (onPenalty is not null && !playMatch) throw new ArgumentException("--on-penalty requires --play-match.");
            return new Options(persistent, stop, hostRuntime, id ?? "duck-local-development", playMatch, halfSeconds ?? 45, prepareMissing, dockerMatch, windowsMatchDiagnostic, autoPrepareMissing, freshCacheVerification, clearDockerCache, acquireFromCleanCache, verifiedEngineId, verifiedDockerEndpoint, onPenalty ?? "stop");
        }
    }

    /// <summary>Restores/builds AppHost with an attempt-owned .NET/NuGet area, then refuses to touch an unisolated Docker engine.</summary>
    internal static async Task<int> RunFreshCacheVerificationAsync(string root, string dotnet,
        Func<string, string[], string, IReadOnlyDictionary<string, string?>?, string, Task> runChecked,
        bool clearDockerCache = false,
        Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>>? runDocker = null,
        Func<string, string, Task<string?>>? confirmCleanup = null,
        Action<string>? report = null)
    {
        ArgumentNullException.ThrowIfNull(runChecked);
        if (clearDockerCache)
        {
            var dockerCommandRunner = runDocker;
            if (dockerCommandRunner is null)
                throw new InvalidOperationException("Docker cache plan requires a fakeable Docker command runner.");
            Action<string> reportLine = report ?? Console.WriteLine;
            FixedMatchDocker.RunCommand dockerRun = command => dockerCommandRunner(command);
            var settings = FixedMatchDocker.ResolveLauncherImageSettings(root,
                Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                    .Select(entry => new KeyValuePair<string, string?>((string)entry.Key, (string?)entry.Value)),
                standardMatch: false, allowTagOverrides: true);
            var images = FixedMatchDocker.CreateConfiguredTagImages(settings);
            await FreshCacheDockerCleanup.ShowPlanAsync(images,
                () => FreshCacheDockerCleanup.ReadSnapshotAsync(images, dockerRun), dockerCommandRunner, confirmCleanup,
                reportLine);
            throw new InvalidOperationException(
                "The read-only Docker cleanup plan was displayed. This path stopped without a .NET build, image removal, Buildx prune, acquisition, or AppHost startup.");
        }
        var workspace = FreshDotnetCacheWorkspace.Create();
        try
        {
            workspace.ReportAllocatedArea(report ?? Console.Error.WriteLine);
            var project = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "Duck.Testing.AppHost.csproj");
            // CommonOptions expands --disable-build-servers to UseSharedCompilation=false and /nodeReuse:false,
            // so a separate /nr:false would duplicate only the node-reuse part of that setting.
            var args = new[] { "build", "--disable-build-servers", project, "--configuration", "Debug", "--artifacts-path", workspace.ArtifactsPath,
                "-p:DuckHostRuntimeProfile=true", "-m:1" };
            await runChecked(dotnet, args, root, workspace.ProcessEnvironment, "Restore and build AppHost with fresh .NET/NuGet caches");
            throw new InvalidOperationException(
                "Fresh .NET/NuGet restore and build completed. Docker Engine and builder isolation is unverified, so this check stopped before Docker inspection, image acquisition/deletion, or AppHost startup.");
        }
        finally
        {
            workspace.ReportForParentCleanup(report ?? Console.Error.WriteLine,
                "fresh-cache verification ended");
        }
    }

    internal sealed record FreshCacheDockerSetup(string ConfigPath, string Endpoint, FixedMatchDocker.RunCommand Run);
    internal sealed record FreshCacheAcquisitionSession(FreshDotnetCacheWorkspace Workspace, string EngineId,
        string Endpoint, string DockerConfigPath, string SourceCommit, IReadOnlyList<FixedMatchDocker.FixedImage> Images);

    internal static async Task<FreshCacheAcquisitionSession> PrepareFreshCacheAcquisitionAsync(
        string root, string dotnet, string approvedEngineId, string approvedEndpoint,
        IReadOnlyList<FixedMatchDocker.FixedImage> images,
        Func<string, string[], string, IReadOnlyDictionary<string, string?>?, string, Task> runChecked,
        Func<Task<(string Head, bool Clean)>> readCloneState,
        Func<Task> prepareProto,
        Func<FreshDotnetCacheWorkspace, string, Task<FreshCacheDockerSetup>> preparePinnedDocker,
        Func<FixedMatchDocker.RunCommand, Task<FreshCacheDockerCleanup.Snapshot>> readSnapshot,
        Action<string>? report = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedEngineId);
        ArgumentNullException.ThrowIfNull(runChecked);
        ArgumentNullException.ThrowIfNull(readCloneState);
        ArgumentNullException.ThrowIfNull(prepareProto);
        ArgumentNullException.ThrowIfNull(preparePinnedDocker);
        ArgumentNullException.ThrowIfNull(readSnapshot);
        if (!FreshCacheDockerCleanup.IsSupportedLocalDockerDesktopEndpoint(approvedEndpoint))
            throw new InvalidOperationException("Clean-cache acquisition requires the local Docker Desktop Linux named-pipe endpoint.");

        var workspace = FreshDotnetCacheWorkspace.Create();
        try
        {
            workspace.ReportAllocatedArea(report ?? Console.Error.WriteLine);
            workspace.VerifyOwnership();
            var initialClone = await readCloneState();
            if (!initialClone.Clean || string.IsNullOrWhiteSpace(initialClone.Head))
                throw new InvalidOperationException("Clean-cache acquisition stopped because the repository clone is not in an approved clean state.");

            var dockerSetup = await preparePinnedDocker(workspace, approvedEndpoint);
            if (dockerSetup.Endpoint != approvedEndpoint)
                throw new InvalidOperationException("Clean-cache acquisition stopped because the selected context endpoint differs from the approved endpoint.");
            var beforeBuild = await readSnapshot(dockerSetup.Run);
            FreshCacheDockerCleanup.ValidateCleanCacheSnapshot(beforeBuild, approvedEngineId, approvedEndpoint, images);

            // The fixed proto stores/worktrees must be ready before the AppHost build in a new clone.
            await prepareProto();
            var afterProto = await readCloneState();
            if (!afterProto.Clean || afterProto.Head != initialClone.Head)
                throw new InvalidOperationException("Clean-cache acquisition stopped because Proto preparation changed the clone state unexpectedly.");

            var project = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "Duck.Testing.AppHost.csproj");
            var buildEnvironment = new Dictionary<string, string?>(workspace.ProcessEnvironment, StringComparer.OrdinalIgnoreCase)
            {
                ["DOCKER_CONFIG"] = dockerSetup.ConfigPath
            };
            var buildArguments = new[] { "build", "--disable-build-servers", project, "--configuration", "Debug",
                "--artifacts-path", workspace.ArtifactsPath, "-p:DuckHostRuntimeProfile=true", "-m:1" };
            await runChecked(dotnet, buildArguments, root, buildEnvironment, "Restore and build AppHost with fresh .NET/NuGet caches");

            workspace.VerifyOwnership();
            var afterBuildClone = await readCloneState();
            if (!afterBuildClone.Clean || afterBuildClone.Head != initialClone.Head)
                throw new InvalidOperationException("Clean-cache acquisition stopped because the repository clone changed during the fresh-cache build.");
            var afterBuild = await readSnapshot(dockerSetup.Run);
            FreshCacheDockerCleanup.ValidateCleanCacheSnapshot(afterBuild, approvedEngineId, approvedEndpoint, images);
            if (!FreshCacheDockerCleanup.SnapshotsRemainClean(beforeBuild, afterBuild))
                throw new InvalidOperationException("Clean-cache acquisition stopped because the approved engine, builder, absent image references, or empty cache changed during the build.");

            report?.Invoke($"Verified clean cache on engine {approvedEngineId}, endpoint {approvedEndpoint}, builder {afterBuild.BuilderName}, and owned .NET area '{workspace.Root}'.");
            return new(workspace, approvedEngineId, approvedEndpoint, dockerSetup.ConfigPath, initialClone.Head, images);
        }
        catch
        {
            workspace.ReportForParentCleanup(report ?? Console.Error.WriteLine,
                "clean-cache acquisition preparation failed");
            throw;
        }
    }

    private static async Task<FreshCacheDockerSetup> PreparePinnedDockerConfigAsync(
        FreshDotnetCacheWorkspace workspace, string docker, string root, string approvedEndpoint,
        Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>> runCurrentContext)
    {
        var endpoint = await ReadDockerEndpointAsync(docker, root, configPath: null, runCurrentContext);
        if (!FreshCacheDockerCleanup.IsSupportedLocalDockerDesktopEndpoint(endpoint) || endpoint != approvedEndpoint)
            throw new InvalidOperationException("The current desktop-linux context does not match the approved local Docker endpoint.");

        var configRoot = workspace.CreateSubdirectory("docker-config");
        var sourceConfigRoot = ResolveDockerConfigDirectory();
        CopyDockerCliConfig(sourceConfigRoot, configRoot);
        var sourceBuildxInstances = Path.Combine(sourceConfigRoot, "buildx", "instances");
        if (Directory.Exists(sourceBuildxInstances))
            CopyDirectoryWithoutReparsePoints(sourceBuildxInstances, Path.Combine(configRoot, "buildx", "instances"));

        var exportPath = Path.Combine(workspace.Root, "approved-docker-context.tar");
        var export = await runCurrentContext(["context", "export", FixedMatchDocker.DockerContext, exportPath]);
        if (export.ExitCode != 0 || !File.Exists(exportPath))
            throw new InvalidOperationException("Could not export the approved Docker context into the owned trial area; acquisition stopped.");
        var imported = await CaptureAsync(docker, ["--config", configRoot, "context", "import",
            FixedMatchDocker.DockerContext, exportPath], root, null);
        if (imported.ExitCode != 0)
            throw new InvalidOperationException("Could not create the trial-private Docker context; acquisition stopped.");
        var selected = await CaptureAsync(docker, ["--config", configRoot, "context", "use", FixedMatchDocker.DockerContext], root, null);
        if (selected.ExitCode != 0)
            throw new InvalidOperationException("Could not select the trial-private Docker context; acquisition stopped.");
        File.Delete(exportPath);

        var privateEndpoint = await ReadDockerEndpointAsync(docker, root, configRoot);
        if (privateEndpoint != approvedEndpoint)
            throw new InvalidOperationException("The trial-private Docker context does not point to the approved local endpoint.");
        FixedMatchDocker.RunCommand pinnedRunner = async command =>
            await CaptureAsync(docker, ["--config", configRoot, "--context", FixedMatchDocker.DockerContext, .. command], root, null);
        return new(configRoot, privateEndpoint, pinnedRunner);
    }

    /// <summary>Binds a standard Windows match to one local Docker Desktop endpoint and Engine.</summary>
    internal sealed class WindowsMatchDockerSession(
        string engineId, string endpoint,
        Func<string[], IReadOnlyDictionary<string, string?>?, Task<(int ExitCode, string Stdout, string Stderr)>> capture,
        IReadOnlyDictionary<string, string?> environment)
    {
        internal string EngineId { get; } = engineId;

        internal static async Task<WindowsMatchDockerSession> PrepareAsync(string configPath,
            Func<string[], IReadOnlyDictionary<string, string?>?, Task<(int ExitCode, string Stdout, string Stderr)>> capture)
        {
            var context = await FixedMatchDocker.ReadAsync(args => capture(args, null), ["context", "show"]);
            if (context != FixedMatchDocker.DockerContext)
                throw new InvalidOperationException($"Select Docker Desktop's '{FixedMatchDocker.DockerContext}' context before starting the Windows match.");

            var endpoint = await ReadEndpointAsync(args => capture(args, null));
            // Construct the private context from the validated pipe, without copying mutable
            // shared context, TLS, or Buildx metadata.
            var environment = new Dictionary<string, string?>
            {
                ["DOCKER_CONFIG"] = configPath,
                ["DOCKER_CONTEXT"] = null,
                ["DOCKER_HOST"] = null,
                ["DOCKER_TLS"] = null,
                ["DOCKER_TLS_VERIFY"] = null,
                ["DOCKER_CERT_PATH"] = null,
                ["BUILDX_CONFIG"] = null,
                ["BUILDX_BUILDER"] = null
            };
            var created = await capture(["context", "create", FixedMatchDocker.DockerContext,
                "--docker", $"host={endpoint}"], environment);
            if (created.ExitCode != 0)
                throw new InvalidOperationException("Could not create the launch-private Docker Desktop context.");
            environment["DOCKER_CONTEXT"] = FixedMatchDocker.DockerContext;

            Task<(int, string, string)> Run(string[] args) =>
                capture(["--context", FixedMatchDocker.DockerContext, .. args], environment);
            if (!string.Equals(await ReadEndpointAsync(Run), endpoint, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The launch-private Docker Desktop endpoint changed.");
            var engineId = await FixedMatchDocker.ReadWindowsMatchEngineIdAsync(Run);
            return new(engineId, endpoint, capture, environment);
        }

        internal void ConfigureAppHost(IDictionary<string, string?> settings)
        {
            foreach (var pair in environment)
                settings[pair.Key] = pair.Value;
            settings["Testing__IdentityControl__DockerContext"] = FixedMatchDocker.DockerContext;
            settings["Testing__IdentityControl__ExpectedEngineId"] = EngineId;
        }

        internal async Task VerifyAsync()
        {
            if (!string.Equals(await ReadEndpointAsync(RunPinnedAsync), endpoint, StringComparison.OrdinalIgnoreCase) ||
                await FixedMatchDocker.ReadWindowsMatchEngineIdAsync(RunPinnedAsync) != EngineId)
                throw new InvalidOperationException("The verified Docker Desktop endpoint or Engine changed during the Windows match launch.");
        }

        internal async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string[] args)
        {
            await VerifyAsync();
            return await RunPinnedAsync(args);
        }

        private Task<(int ExitCode, string Stdout, string Stderr)> RunPinnedAsync(string[] args) =>
            capture(["--context", FixedMatchDocker.DockerContext, .. args], environment);

        private static async Task<string> ReadEndpointAsync(FixedMatchDocker.RunCommand run)
        {
            var result = await run(DockerContextEndpointInspectArguments(FixedMatchDocker.DockerContext));
            if (result.ExitCode != 0)
                throw new InvalidOperationException("Docker context endpoint inspection was indeterminate.");
            return NormalizeDockerEndpointOutput(result.Stdout);
        }
    }

    internal static void PrepareWindowsMatchDockerCliConfig(string sourceDirectory, string destinationDirectory)
    {
        try
        {
            var pluginDirectory = Path.GetFullPath(Path.Combine(sourceDirectory, "cli-plugins"));
            if (!Directory.Exists(pluginDirectory))
            {
                CopyDockerCliConfig(sourceDirectory, destinationDirectory);
                return;
            }

            var sourceFile = Path.Combine(sourceDirectory, "config.json");
            var config = File.Exists(sourceFile)
                ? JsonNode.Parse(File.ReadAllText(sourceFile)) as JsonObject ?? throw new JsonException()
                : new JsonObject();
            // Docker CLI searches cliPluginsExtraDirs first, then its config-local
            // cli-plugins directory, then system directories. Keep that order.
            const string extraDirsProperty = "cliPluginsExtraDirs";
            var property = config.LastOrDefault(entry =>
                string.Equals(entry.Key, extraDirsProperty, StringComparison.OrdinalIgnoreCase)).Key ?? extraDirsProperty;
            var extraDirectories = config[property]?.AsArray() ?? new JsonArray();
            if (config[property] is null)
                config[property] = extraDirectories;
            extraDirectories.Add((JsonNode?)JsonValue.Create(pluginDirectory));
            File.WriteAllText(Path.Combine(destinationDirectory, "config.json"), config.ToJsonString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or ArgumentException)
        {
            // The original configuration can contain authentication data and private paths.
            throw new InvalidOperationException("Could not prepare Docker CLI configuration for the Windows match.");
        }
    }

    private static void CopyDockerCliConfig(string sourceDirectory, string destinationDirectory)
    {
        var sourceFile = Path.Combine(sourceDirectory, "config.json");
        if (File.Exists(sourceFile))
            File.Copy(sourceFile, Path.Combine(destinationDirectory, "config.json"));
    }

    private static string ResolveDockerConfigDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("DOCKER_CONFIG");
        var root = !string.IsNullOrWhiteSpace(configured)
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker");
        return Path.GetFullPath(root);
    }

    private static void CopyDirectoryWithoutReparsePoints(string source, string destination)
    {
        var pending = new Stack<(string Source, string Destination)>();
        pending.Push((Path.GetFullPath(source), Path.GetFullPath(destination)));
        while (pending.Count > 0)
        {
            var (currentSource, currentDestination) = pending.Pop();
            if ((File.GetAttributes(currentSource) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Docker builder metadata contains a reparse point; the isolated context cannot be safely prepared.");
            Directory.CreateDirectory(currentDestination);
            foreach (var entry in Directory.EnumerateFileSystemEntries(currentSource))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Docker builder metadata contains a reparse point; the isolated context cannot be safely prepared.");
                var target = Path.Combine(currentDestination, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push((entry, target));
                else
                    File.Copy(entry, target, overwrite: false);
            }
        }
    }

    private static async Task<string> ReadDockerEndpointAsync(string docker, string root, string? configPath,
        Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>>? runCurrentContext = null)
    {
        string[] args = configPath is null
            ? ["--context", FixedMatchDocker.DockerContext, .. DockerContextEndpointInspectArguments(FixedMatchDocker.DockerContext)]
            : DockerContextEndpointInspectArguments(FixedMatchDocker.DockerContext, configPath);
        var result = runCurrentContext is null
            ? await CaptureAsync(docker, args, root, null)
            : await runCurrentContext(DockerContextEndpointInspectArguments(FixedMatchDocker.DockerContext));
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Docker context endpoint inspection was indeterminate.");
        return NormalizeDockerEndpointOutput(result.Stdout);
    }

    internal const string DockerContextEndpointFormat = FixedMatchDocker.DockerContextEndpointFormat;

    internal static string[] DockerContextEndpointInspectArguments(string contextName, string? configPath = null) =>
        configPath is null
            ? ["context", "inspect", "--format", DockerContextEndpointFormat, contextName]
            : ["--config", configPath, "context", "inspect", "--format", DockerContextEndpointFormat, contextName];

    internal static string NormalizeDockerEndpointOutput(string output)
    {
        var endpoint = output;
        if (endpoint.EndsWith("\r\n", StringComparison.Ordinal)) endpoint = endpoint[..^2];
        else if (endpoint.EndsWith('\n')) endpoint = endpoint[..^1];
        if (endpoint.Length == 0 || endpoint.Contains('\r') || endpoint.Contains('\n'))
            throw new InvalidOperationException("Docker context endpoint inspection returned more than one line or malformed output.");
        if (!FreshCacheDockerCleanup.IsSupportedLocalDockerDesktopEndpoint(endpoint))
            throw new InvalidOperationException("Docker context endpoint inspection returned an unsupported local endpoint.");
        return endpoint;
    }

    private static string[] DockerInvocationPrefix(string? dockerConfig, string context, string[] command) =>
        dockerConfig is null
            ? ["--context", context, .. command]
            : ["--config", dockerConfig, "--context", context, .. command];

    /// <summary>Creates one unique temporary cache tree and reports it for parent-checked cleanup.</summary>
    internal sealed class FreshDotnetCacheWorkspace
    {
        private const string OwnerFileName = ".duck-cache-owner";
        private readonly string ownerToken;

        private FreshDotnetCacheWorkspace(DirectoryInfo directory, string token)
        {
            Root = Path.GetFullPath(directory.FullName);
            ownerToken = token;
            File.WriteAllText(Path.Combine(Root, OwnerFileName), ownerToken, new UTF8Encoding(false));
            CliHomePath = Path.Combine(Root, "cli-home");
            NugetPackagesPath = Path.Combine(Root, "nuget-packages");
            NugetHttpCachePath = Path.Combine(Root, "nuget-http-cache");
            NugetPluginsCachePath = Path.Combine(Root, "nuget-plugins-cache");
            NugetScratchPath = Path.Combine(Root, "nuget-scratch");
            TempPath = Path.Combine(Root, "tmp");
            ArtifactsPath = Path.Combine(Root, "artifacts");
            foreach (var path in new[] { CliHomePath, NugetPackagesPath, NugetHttpCachePath, NugetPluginsCachePath, NugetScratchPath, TempPath, ArtifactsPath })
                Directory.CreateDirectory(path);
            ProcessEnvironment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["DOTNET_CLI_HOME"] = CliHomePath,
                ["NUGET_PACKAGES"] = NugetPackagesPath,
                ["NUGET_HTTP_CACHE_PATH"] = NugetHttpCachePath,
                ["NUGET_PLUGINS_CACHE_PATH"] = NugetPluginsCachePath,
                ["NUGET_SCRATCH"] = NugetScratchPath,
                ["TEMP"] = TempPath,
                ["TMP"] = TempPath,
                ["TMPDIR"] = TempPath,
                ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "0",
                ["MSBUILDDISABLENODEREUSE"] = "1"
            };
        }

        internal string Root { get; }
        internal string OwnerToken => ownerToken;
        internal string OwnerMarkerPath => Path.Combine(Root, OwnerFileName);
        internal string CliHomePath { get; }
        internal string NugetPackagesPath { get; }
        internal string NugetHttpCachePath { get; }
        internal string NugetPluginsCachePath { get; }
        internal string NugetScratchPath { get; }
        internal string TempPath { get; }
        internal string ArtifactsPath { get; }
        internal IReadOnlyDictionary<string, string?> ProcessEnvironment { get; }

        internal string CreateSubdirectory(string name)
        {
            if (!Regex.IsMatch(name, "\\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}\\z", RegexOptions.CultureInvariant))
                throw new ArgumentException("Temporary workspace child name is invalid.", nameof(name));
            VerifyOwnership();
            var child = Path.GetFullPath(Path.Combine(Root, name));
            if (!string.Equals(Path.GetDirectoryName(child), Root,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Temporary workspace child escaped its owned root.");
            Directory.CreateDirectory(child);
            VerifyOwnership();
            return child;
        }

        internal void VerifyOwnership()
        {
            var fullRoot = Path.GetFullPath(Root);
            var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var parent = Path.GetDirectoryName(fullRoot);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (parent is null || !string.Equals(Path.TrimEndingDirectorySeparator(parent), tempRoot, comparison) ||
                !HasNoReparsePoints(fullRoot))
                throw new InvalidOperationException("Temporary .NET area ownership/path boundary could not be proven.");
            var marker = Path.Combine(fullRoot, OwnerFileName);
            if (!File.Exists(marker) || (File.GetAttributes(marker) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !string.Equals(File.ReadAllText(marker), ownerToken, StringComparison.Ordinal))
                throw new InvalidOperationException("Temporary .NET area ownership marker could not be proven.");
        }

        internal static FreshDotnetCacheWorkspace Create()
        {
            var directory = Directory.CreateTempSubdirectory("duck-dotnet-cache-verification-");
            var token = Guid.NewGuid().ToString("N");
            try { return new(directory, token); }
            catch
            {
                Console.Error.WriteLine(
                    $"Attempt-owned .NET cache area retained after initialization failure; parent cleanup review required (owner marker may be incomplete): root='{Path.GetFullPath(directory.FullName)}'; owner_marker='{Path.Combine(directory.FullName, OwnerFileName)}'; owner_token='{token}'.");
                throw;
            }
        }

        internal void ReportForParentCleanup(Action<string> report, string outcome)
        {
            ArgumentNullException.ThrowIfNull(report);
            report($"Attempt-owned .NET cache area retained for parent cleanup review ({outcome}): root='{Root}'; owner_marker='{OwnerMarkerPath}'; owner_token='{ownerToken}'.");
        }

        internal void ReportAllocatedArea(Action<string> report)
        {
            ArgumentNullException.ThrowIfNull(report);
            report($"Attempt-owned .NET cache area allocated for parent cleanup review: root='{Root}'; owner_marker='{OwnerMarkerPath}'; owner_token='{ownerToken}'.");
        }

        private static bool HasNoReparsePoints(string fullRoot)
        {
            try
            {
                EnsureDirectoryPathHasNoReparsePoints(fullRoot, File.GetAttributes);
                InspectOwnedTree(fullRoot, Directory.EnumerateFileSystemEntries, File.GetAttributes);
                return true;
            }
            catch (Exception exception) when (IsSafeCleanupFailure(exception)) { return false; }
        }

        private sealed record OwnedTreeEntry(string Path, FileAttributes Attributes);

        private static Dictionary<string, OwnedTreeEntry[]> InspectOwnedTree(string fullRoot,
            Func<string, IEnumerable<string>> enumerateEntries, Func<string, FileAttributes> inspectAttributes)
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var childrenByDirectory = new Dictionary<string, OwnedTreeEntry[]>(comparer);
            var pending = new Stack<string>();
            pending.Push(fullRoot);
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                var attributes = ReadAttributes(directory, inspectAttributes);
                VerifyDirectoryAttributes(directory, attributes);
                string[] entries;
                try { entries = enumerateEntries(directory).Select(NormalizeDirectoryPath).ToArray(); }
                catch (Exception exception) when (IsSafeCleanupFailure(exception))
                {
                    throw new IOException($"could not completely enumerate '{directory}' ({exception.GetType().Name}).");
                }
                Array.Sort(entries, comparer);

                var inspectedEntries = new OwnedTreeEntry[entries.Length];
                for (var index = 0; index < entries.Length; index++)
                {
                    var entry = entries[index];
                    var entryParent = Path.GetDirectoryName(entry);
                    if (entryParent is null || !string.Equals(NormalizeDirectoryPath(entryParent), directory, pathComparison))
                        throw new InvalidDataException($"enumeration returned a path outside its parent '{directory}': '{entry}'.");
                    var entryAttributes = ReadAttributes(entry, inspectAttributes);
                    if ((entryAttributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"reparse point found at '{entry}'.");
                    if ((entryAttributes & FileAttributes.Directory) != 0) pending.Push(entry);
                    inspectedEntries[index] = new(entry, entryAttributes);
                }
                childrenByDirectory.Add(directory, inspectedEntries);
            }
            return childrenByDirectory;
        }

        private static void EnsureDirectoryPathHasNoReparsePoints(string fullPath,
            Func<string, FileAttributes> inspectAttributes)
        {
            var volumeRoot = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(volumeRoot))
                throw new InvalidDataException($"could not normalize filesystem root for '{fullPath}'.");
            var current = NormalizeDirectoryPath(volumeRoot);
            VerifyDirectoryAttributes(current, ReadAttributes(current, inspectAttributes));
            var relative = Path.GetRelativePath(current, fullPath);
            foreach (var component in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = NormalizeDirectoryPath(Path.Combine(current, component));
                VerifyDirectoryAttributes(current, ReadAttributes(current, inspectAttributes));
            }
        }

        private static void VerifyDirectoryAttributes(string path, FileAttributes attributes)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"reparse point found at '{path}'.");
            if ((attributes & FileAttributes.Directory) == 0)
                throw new InvalidDataException($"expected a directory at '{path}'.");
        }

        private static FileAttributes ReadAttributes(string path, Func<string, FileAttributes> inspectAttributes)
        {
            try { return inspectAttributes(path); }
            catch (Exception exception) when (IsSafeCleanupFailure(exception))
            {
                throw new IOException($"could not inspect attributes for '{path}' ({exception.GetType().Name}).");
            }
        }

        private static string NormalizeDirectoryPath(string path) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        private static bool IsSafeCleanupFailure(Exception exception) =>
            exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException or InvalidOperationException or OperationCanceledException;
    }

    /// <summary>Displays a bounded cleanup plan; shared Buildx exclusivity cannot be proven automatically, so mutations stay disabled.</summary>
    internal static class FreshCacheDockerCleanup
    {
        internal sealed record BuildCacheRecord(string Id, bool Reclaimable, long Bytes);
        internal sealed record TargetImage(string Reference, string? ImageId);
        internal sealed record Snapshot(string Context, string EngineId, string OperatingSystem, string OSType,
            string Architecture, string BuilderName, string BuilderDriver, string BuilderEndpoint,
            string[] Containers, int LocalDockerProcesses, BuildCacheRecord[] CacheRecords, TargetImage[] Images);
        internal sealed record Plan(string EngineId, string BuilderName, string[] ReferencesToRemove,
            TargetImage[] Images, int CacheRecordCount, long CacheBytes);

        internal static Plan CreatePlan(Snapshot snapshot, IReadOnlyList<FixedMatchDocker.FixedImage> expectedImages)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (snapshot.Context != FixedMatchDocker.DockerContext || string.IsNullOrWhiteSpace(snapshot.EngineId) ||
                snapshot.OSType != "linux" || snapshot.Architecture is not ("x86_64" or "amd64") ||
                !snapshot.OperatingSystem.StartsWith("Docker Desktop", StringComparison.Ordinal))
                throw new InvalidOperationException("Cache cleanup refused: selected engine is not the expected Docker Desktop Linux/amd64 engine.");
            if (string.IsNullOrWhiteSpace(snapshot.BuilderName) || snapshot.BuilderDriver != "docker" ||
                snapshot.BuilderEndpoint != snapshot.Context)
                throw new InvalidOperationException("Cache cleanup refused: selected Buildx builder is not bound to the inspected Docker engine.");
            if (snapshot.CacheRecords.Any(record => string.IsNullOrWhiteSpace(record.Id) || record.Bytes < 0) ||
                snapshot.CacheRecords.Select(record => record.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.CacheRecords.Length)
                throw new InvalidOperationException("Cache cleanup refused: Buildx cache inventory is incomplete or ambiguous.");

            var expectedReferences = expectedImages.Select(image => image.Reference).ToArray();
            if (expectedImages.Count != 5 || expectedImages.Count(image => image.Service == "transfer-base") != 1 ||
                expectedImages.Select(image => image.Service).Distinct(StringComparer.Ordinal).Count() != 5 ||
                snapshot.Images.Length != expectedReferences.Length ||
                !snapshot.Images.Select(image => image.Reference).SequenceEqual(expectedReferences) ||
                snapshot.Images.Any(image => image.ImageId is { Length: 0 }))
                throw new InvalidOperationException("Cache cleanup refused: image inventory is not exactly the four configured match tags plus the published transfer base.");

            return new(snapshot.EngineId, snapshot.BuilderName,
                snapshot.Images.Where(image => image.ImageId is not null).Select(image => image.Reference).ToArray(),
                snapshot.Images, snapshot.CacheRecords.Length, snapshot.CacheRecords.Sum(record => record.Bytes));
        }

        internal static bool IsSupportedLocalDockerDesktopEndpoint(string endpoint) =>
            string.Equals(endpoint, FixedMatchDocker.LocalDockerDesktopEndpoint, StringComparison.OrdinalIgnoreCase);

        internal static void ValidateCleanCacheSnapshot(Snapshot snapshot, string approvedEngineId, string approvedEndpoint,
            IReadOnlyList<FixedMatchDocker.FixedImage> expectedImages)
        {
            var plan = CreatePlan(snapshot, expectedImages);
            if (!IsSupportedLocalDockerDesktopEndpoint(approvedEndpoint) || snapshot.EngineId != approvedEngineId ||
                snapshot.BuilderDriver != "docker" || snapshot.BuilderEndpoint != FixedMatchDocker.DockerContext ||
                snapshot.Images.Any(image => image.ImageId is not null) || snapshot.CacheRecords.Length != 0)
                throw new InvalidOperationException("Clean-cache acquisition refused: engine, local endpoint, image absence, or empty builder-cache precondition was not proven.");
            _ = plan;
        }

        internal static void ValidateAcquiredCacheSnapshot(Snapshot snapshot, string approvedEngineId, string approvedEndpoint,
            IReadOnlyList<FixedMatchDocker.FixedImage> expectedImages)
        {
            _ = CreatePlan(snapshot, expectedImages);
            if (!IsSupportedLocalDockerDesktopEndpoint(approvedEndpoint) || snapshot.EngineId != approvedEngineId ||
                snapshot.BuilderDriver != "docker" || snapshot.BuilderEndpoint != FixedMatchDocker.DockerContext ||
                snapshot.Images.Any(image => string.IsNullOrWhiteSpace(image.ImageId)))
                throw new InvalidOperationException("Startup refused: the approved engine, endpoint, builder, or acquired image set could not be verified.");
        }

        internal static void EnsureApprovedCleanHead(string approvedHead, (string Head, bool Clean) observed, string phase)
        {
            if (string.IsNullOrWhiteSpace(approvedHead) || !observed.Clean || observed.Head != approvedHead)
                throw new InvalidOperationException($"Clean-cache acquisition stopped because the checkout is dirty or HEAD changed {phase}.");
        }

        internal static bool SnapshotsRemainClean(Snapshot before, Snapshot after) =>
            before.Context == after.Context && before.EngineId == after.EngineId && before.OperatingSystem == after.OperatingSystem &&
            before.OSType == after.OSType && before.Architecture == after.Architecture && before.BuilderName == after.BuilderName &&
            before.BuilderDriver == after.BuilderDriver && before.BuilderEndpoint == after.BuilderEndpoint &&
            before.CacheRecords.Length == 0 && after.CacheRecords.Length == 0 &&
            before.Images.SequenceEqual(after.Images) && after.Images.All(image => image.ImageId is null);

        internal static async Task<Plan> ShowPlanAsync(IReadOnlyList<FixedMatchDocker.FixedImage> expectedImages,
            Func<Task<Snapshot>> readSnapshot,
            Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>> runDocker,
            Func<string, string, Task<string?>>? confirm,
            Action<string> report)
        {
            ArgumentNullException.ThrowIfNull(readSnapshot);
            ArgumentNullException.ThrowIfNull(runDocker);
            ArgumentNullException.ThrowIfNull(report);

            var initial = await readSnapshot();
            var plan = CreatePlan(initial, expectedImages);
            report($"Docker cleanup plan: context={initial.Context}; engine={plan.EngineId}; builder={plan.BuilderName} ({initial.BuilderDriver}); containers={initial.Containers.Length}; local-docker-processes={initial.LocalDockerProcesses}; build-cache-records={plan.CacheRecordCount}; build-cache-bytes={plan.CacheBytes}.");
            foreach (var target in plan.Images)
                report($"  image {target.Reference}: {(target.ImageId is null ? "already absent" : target.ImageId)}");
            report("Would remove only listed tags with: docker image rm --no-prune <reference>; no force flag.");
            foreach (var target in plan.Images.Where(image => image.ImageId is not null))
                report($"  planned command: docker image rm --no-prune {target.Reference}");
            report("Automatic image removal and shared-builder prune are disabled: Buildx activity/exclusive ownership cannot be verified safely. Use a dedicated isolated engine/builder or an externally managed, verifiable exclusive lease.");
            // Retained only as fakeable seams so regression tests can assert neither is ever invoked.
            _ = runDocker;
            _ = confirm;
            return plan;
        }

        internal static string[] CreateNoPruneRemovalArguments(string reference) => ["image", "rm", "--no-prune", reference];

        internal static async Task<FixedMatchDocker.Inspection> InspectOnApprovedEngineAsync(
            FixedMatchDocker.RunCommand run, string approvedEngineId, IReadOnlyList<FixedMatchDocker.FixedImage> images) =>
            await FixedMatchDocker.InspectAsync(run, approvedEngineId, images, useConfiguredTags: true);

        internal static async Task<Snapshot> ReadSnapshotAsync(IReadOnlyList<FixedMatchDocker.FixedImage> images,
            FixedMatchDocker.RunCommand run, string? selectedContextOverride = null)
        {
            var context = selectedContextOverride ?? await FixedMatchDocker.ReadAsync(run, ["context", "show"]);
            var engineText = await FixedMatchDocker.ReadAsync(run,
                ["info", "--format", "{{.ID}}|{{.OperatingSystem}}|{{.OSType}}|{{.Architecture}}"]);
            var engine = engineText.Split('|');
            if (engine.Length != 4) throw new InvalidOperationException("Cache cleanup refused: Docker engine identity output is indeterminate.");

            var builderText = await FixedMatchDocker.ReadAsync(run, ["buildx", "inspect"]);
            static string? ReadBuilderField(string text, string field) => text.Split('\n')
                .Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith(field + ":", StringComparison.Ordinal))?
                .Split(':', 2)[1].Trim();
            var builderName = ReadBuilderField(builderText, "Name");
            var builderDriver = ReadBuilderField(builderText, "Driver");
            var builderEndpoint = ReadBuilderField(builderText, "Endpoint");
            if (builderName is null || builderDriver is null || builderEndpoint is null)
                throw new InvalidOperationException("Cache cleanup refused: selected Buildx builder identity is indeterminate.");

            var containerText = await FixedMatchDocker.ReadAsync(run, ["ps", "--all", "--quiet", "--no-trunc"]);
            var containers = containerText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var cacheText = await FixedMatchDocker.ReadAsync(run,
                ["buildx", "du", "--builder", builderName, "--format=json"]);
            var cacheRecords = ParseBuildCacheJsonLines(cacheText);
            var inspection = await FixedMatchDocker.InspectAsync(run, engine[0], images, useConfiguredTags: true);
            var targets = images.Select(image => new TargetImage(image.Reference,
                inspection.Present.SingleOrDefault(present => present.Reference == image.Reference)?.DefaultImageId)).ToArray();
            return new(context, engine[0], engine[1], engine[2], engine[3], builderName, builderDriver,
                builderEndpoint, containers, CountDockerClientProcesses(), cacheRecords, targets);
        }

        internal static BuildCacheRecord[] ParseBuildCacheJsonLines(string output)
        {
            var records = new List<BuildCacheRecord>();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var id = root.GetProperty("ID").GetString();
                var reclaimableElement = root.GetProperty("Reclaimable");
                if (string.IsNullOrWhiteSpace(id) || reclaimableElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Buildx cache inventory did not include a valid ID and reclaimable status.");
                var reclaimable = reclaimableElement.GetBoolean();
                var sizeElement = root.GetProperty("Size");
                var bytes = ParseBuildCacheSize(sizeElement);
                records.Add(new(id, reclaimable, bytes));
            }
            return [.. records];
        }

        private static long ParseBuildCacheSize(JsonElement sizeElement)
        {
            var sizeText = sizeElement.ValueKind switch
            {
                JsonValueKind.String => sizeElement.GetString(),
                JsonValueKind.Number => sizeElement.GetRawText(),
                _ => null
            };
            if (string.IsNullOrWhiteSpace(sizeText))
                throw new InvalidDataException("Buildx cache inventory did not include a valid byte count.");

            var multiplier = 1m;
            foreach (var (suffix, scale) in new[]
                     {
                         ("kB", 1_000m), ("MB", 1_000_000m), ("GB", 1_000_000_000m),
                         ("TB", 1_000_000_000_000m), ("PB", 1_000_000_000_000_000m), ("EB", 1_000_000_000_000_000_000m),
                         ("B", 1m)
                     })
            {
                if (!sizeText.EndsWith(suffix, StringComparison.Ordinal)) continue;
                sizeText = sizeText[..^suffix.Length];
                multiplier = scale;
                break;
            }

            if (!decimal.TryParse(sizeText, System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var displayedSize) || displayedSize < 0)
                throw new InvalidDataException("Buildx cache inventory did not include a valid byte count.");
            var byteCount = displayedSize * multiplier;
            if (byteCount > long.MaxValue || byteCount != decimal.Truncate(byteCount))
                throw new InvalidDataException("Buildx cache inventory did not include a valid byte count.");
            return decimal.ToInt64(byteCount);
        }

        private static int CountDockerClientProcesses()
        {
            var processes = Process.GetProcessesByName("docker");
            try { return processes.Length; }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        private static bool SameSnapshot(Snapshot left, Snapshot right) =>
            left.Context == right.Context && left.EngineId == right.EngineId && left.OperatingSystem == right.OperatingSystem &&
            left.OSType == right.OSType && left.Architecture == right.Architecture && left.BuilderName == right.BuilderName &&
            left.BuilderDriver == right.BuilderDriver && left.BuilderEndpoint == right.BuilderEndpoint &&
            left.LocalDockerProcesses == right.LocalDockerProcesses && left.Containers.SequenceEqual(right.Containers) &&
            left.CacheRecords.SequenceEqual(right.CacheRecords) && left.Images.SequenceEqual(right.Images);

        private static bool MatchesExpectedAfterTagRemovals(Snapshot initial, Snapshot current, HashSet<string> removed)
        {
            if (initial.Context != current.Context || initial.EngineId != current.EngineId ||
                initial.OperatingSystem != current.OperatingSystem || initial.OSType != current.OSType ||
                initial.Architecture != current.Architecture || initial.BuilderName != current.BuilderName ||
                initial.BuilderDriver != current.BuilderDriver || initial.BuilderEndpoint != current.BuilderEndpoint ||
                current.LocalDockerProcesses != 0 || current.Containers.Length != 0 ||
                current.CacheRecords.Any(record => !record.Reclaimable) || !initial.CacheRecords.SequenceEqual(current.CacheRecords) ||
                !initial.Images.Select(image => image.Reference).SequenceEqual(current.Images.Select(image => image.Reference)))
                return false;
            foreach (var image in initial.Images)
            {
                var actual = current.Images.Single(candidate => candidate.Reference == image.Reference);
                if (removed.Contains(image.Reference) ? actual.ImageId is not null : actual.ImageId != image.ImageId)
                    return false;
            }
            return true;
        }
    }
}

/// <summary>Builds the AutoRef Java helper with the already-pinned AutoRef image's JDK.</summary>
internal static class FixedAutoRefGameLogAgent
{
    internal const string Image = "tigersmannheim/auto-referee@sha256:96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d";
    private const string PlatformDigest = "sha256:96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d";
    private const string AgentRelativePath = "Testing/Duck.Testing.AppHost/AutoRefGameLogAgent/AutoRefGameLogAgent.java";

    internal static async Task EnsureAsync(string root,
        Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>> run,
        Action<string, string, bool>? moveFile = null)
    {
        moveFile ??= File.Move;
        var source = Path.Combine(root, AgentRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var outputDirectory = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
        ValidateAppHostOutputPaths(root);
        Directory.CreateDirectory(outputDirectory);
        var target = Path.Combine(outputDirectory, "autoref-game-log-agent.jar");
        var stamp = target + ".inputs.sha256";
        var inputHash = await ComputeInputHashAsync(source);
        if (File.Exists(target) && File.Exists(stamp))
        {
            var cached = (await File.ReadAllLinesAsync(stamp)).Select(line => line.Trim()).ToArray();
            var jarHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(target))).ToLowerInvariant();
            if (new FileInfo(target).Length > 0 && cached.Length == 2 && cached[0] == inputHash && cached[1] == jarHash)
                return;
        }

        var staging = Path.Combine(outputDirectory, $".autoref-agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var completedJar = Path.Combine(staging, "autoref-game-log-agent.jar");
        var preserveStagingForRecovery = false;
        try
        {
            Directory.CreateDirectory(Path.Combine(staging, "classes"));
            await File.WriteAllTextAsync(Path.Combine(staging, "manifest.mf"),
                "Premain-Class: edu.ibis.duck.autoref.AutoRefGameLogAgent\nCan-Redefine-Classes: false\n\n", new UTF8Encoding(false));
            var sourceMount = $"type=bind,source={source},target=/src/AutoRefGameLogAgent.java,readonly";
            var outputMount = $"type=bind,source={staging},target=/out";
            async Task Check(string step, params string[] args)
            {
                var result = await run(args);
                if (result.ExitCode != 0)
                    throw new InvalidOperationException($"AutoRef helper {step} failed ({result.ExitCode}): {result.Stderr.Trim()} {result.Stdout.Trim()}".Trim());
            }
            await Check("compile", "run", "--pull=never", "--rm", "--platform=linux/amd64", "--network=none", "--read-only",
                "--tmpfs", "/tmp:rw,nosuid,nodev,size=16m", "--mount", sourceMount, "--mount", outputMount,
                "--entrypoint", "javac", Image, "--release", "17", "-d", "/out/classes", "/src/AutoRefGameLogAgent.java");
            await Check("package", "run", "--pull=never", "--rm", "--platform=linux/amd64", "--network=none", "--read-only",
                "--tmpfs", "/tmp:rw,nosuid,nodev,size=16m", "--mount", outputMount,
                "--entrypoint", "jar", Image, "--create", "--file", "/out/autoref-game-log-agent.jar",
                "--manifest", "/out/manifest.mf", "-C", "/out/classes", ".");
            if (!File.Exists(completedJar) || new FileInfo(completedJar).Length == 0)
                throw new InvalidDataException("AutoRef helper container produced no JAR.");
            await Check("verification", "run", "--pull=never", "--rm", "--platform=linux/amd64", "--network=none", "--read-only",
                "--tmpfs", "/tmp:rw,nosuid,nodev,size=16m", "--mount", outputMount,
                "--entrypoint", "jar", Image, "--list", "--file", "/out/autoref-game-log-agent.jar");
            // Docker Desktop maps these permissions to the host; on a local Linux
            // engine this also lets the host remove the root-owned staging files.
            await Check("staging cleanup preparation", "run", "--pull=never", "--rm", "--platform=linux/amd64", "--network=none", "--read-only",
                "--mount", outputMount, "--entrypoint", "chmod", Image, "-R", "a+rwX", "/out");
            await Check("JAR permission normalization", "run", "--pull=never", "--rm", "--platform=linux/amd64", "--network=none", "--read-only",
                "--mount", outputMount, "--entrypoint", "chmod", Image, "644", "/out/autoref-game-log-agent.jar");

            var stagedStamp = Path.Combine(staging, "inputs.sha256");
            var outputHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(completedJar))).ToLowerInvariant();
            await File.WriteAllTextAsync(stagedStamp, inputHash + "\n" + outputHash + "\n", new UTF8Encoding(false));
            var previousJar = Path.Combine(staging, "previous.jar");
            var previousStamp = Path.Combine(staging, "previous.inputs.sha256");
            var hadJar = File.Exists(target);
            var hadStamp = File.Exists(stamp);
            if (hadJar) File.Copy(target, previousJar, overwrite: false);
            if (hadStamp) File.Copy(stamp, previousStamp, overwrite: false);
            try
            {
                moveFile(completedJar, target, true);
                moveFile(stagedStamp, stamp, true);
            }
            catch (Exception commitFailure)
            {
                var rollbackFailures = new List<Exception>();
                try { Restore(target, previousJar, hadJar); }
                catch (Exception exception) { rollbackFailures.Add(exception); }
                try { Restore(stamp, previousStamp, hadStamp); }
                catch (Exception exception) { rollbackFailures.Add(exception); }
                if (rollbackFailures.Count > 0)
                {
                    preserveStagingForRecovery = true;
                    var rollbackDetails = string.Join("; ", rollbackFailures.Select(exception => exception.Message));
                    throw new AggregateException(
                        $"AutoRef helper output commit failed and rollback was incomplete. Recovery files were retained in '{staging}' (previous.jar -> '{target}', previous.inputs.sha256 -> '{stamp}'). Commit failure: {commitFailure.Message} Rollback failure(s): {rollbackDetails}",
                        [commitFailure, .. rollbackFailures]);
                }
                throw;
            }

            static void Restore(string destination, string backup, bool existed)
            {
                if (existed)
                    File.Copy(backup, destination, overwrite: true);
                else if (File.Exists(destination))
                    File.Delete(destination);
            }
        }
        finally
        {
            if (!preserveStagingForRecovery && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>AppHost が実際にマウントする bin 出力を、検証済みの中間 JAR とハッシュ照合します。</summary>
    internal static async Task<bool> EnsureAppHostOutputAsync(string root,
        Action<string, string, bool>? moveFile = null)
    {
        moveFile ??= File.Move;
        var source = Path.Combine(root, AgentRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var intermediateDirectory = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
        var intermediateJar = Path.Combine(intermediateDirectory, "autoref-game-log-agent.jar");
        var intermediateStamp = intermediateJar + ".inputs.sha256";
        var expectedInputHash = await ComputeInputHashAsync(source);
        if (!File.Exists(intermediateJar) || !File.Exists(intermediateStamp))
            throw new InvalidDataException($"Verified AutoRef helper is missing from AppHost intermediate output '{intermediateDirectory}'.");

        var intermediateBytes = await File.ReadAllBytesAsync(intermediateJar);
        var intermediateHash = Convert.ToHexString(SHA256.HashData(intermediateBytes)).ToLowerInvariant();
        var stampLines = (await File.ReadAllLinesAsync(intermediateStamp)).Select(line => line.Trim()).ToArray();
        if (intermediateBytes.Length == 0 || stampLines.Length != 2 || stampLines[0] != expectedInputHash || stampLines[1] != intermediateHash)
            throw new InvalidDataException($"AppHost intermediate AutoRef helper '{intermediateJar}' does not match the fixed source and image inputs.");

        var outputDirectory = Path.GetFullPath(Path.Combine(root, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0"));
        ValidateAppHostOutputPaths(root);
        Directory.CreateDirectory(outputDirectory);
        var target = Path.Combine(outputDirectory, "autoref-game-log-agent.jar");
        if (Directory.Exists(target))
            throw new InvalidDataException($"AppHost AutoRef helper output path is a directory: '{target}'.");
        if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"AppHost AutoRef helper output must not be a link: '{target}'.");
        if (File.Exists(target))
        {
            var currentHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(target))).ToLowerInvariant();
            if (currentHash == intermediateHash)
                return false;
        }

        var staging = Path.Combine(outputDirectory, $".autoref-agent-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var stagedJar = Path.Combine(staging, "verified.jar");
        var previousJar = Path.Combine(staging, "previous.jar");
        var preserveStagingForRecovery = false;
        try
        {
            await File.WriteAllBytesAsync(stagedJar, intermediateBytes);
            var stagedHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(stagedJar))).ToLowerInvariant();
            if (stagedHash != intermediateHash)
                throw new InvalidDataException("Staged AutoRef helper differs from the verified intermediate JAR.");

            var hadPrevious = File.Exists(target);
            if (hadPrevious)
                File.Copy(target, previousJar, overwrite: false);
            try
            {
                moveFile(stagedJar, target, true);
                var outputHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(target))).ToLowerInvariant();
                if (outputHash != intermediateHash)
                    throw new InvalidDataException($"AppHost AutoRef helper repair did not produce the verified JAR at '{target}'.");
            }
            catch (Exception commitFailure)
            {
                try
                {
                    if (hadPrevious)
                        File.Copy(previousJar, target, overwrite: true);
                    else if (File.Exists(target))
                        File.Delete(target);
                }
                catch (Exception rollbackFailure)
                {
                    preserveStagingForRecovery = true;
                    throw new AggregateException(
                        $"AppHost AutoRef helper repair failed and rollback was incomplete. Recovery files were retained in '{staging}' (previous.jar -> '{target}'). Repair failure: {commitFailure.Message} Rollback failure: {rollbackFailure.Message}",
                        commitFailure, rollbackFailure);
                }
                throw;
            }
            return true;
        }
        finally
        {
            if (!preserveStagingForRecovery && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task<string> ComputeInputHashAsync(string source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source))) + "\n" + Image + "\n" + PlatformDigest))).ToLowerInvariant();

    internal static async Task BuildAppHostAsync(string root, Func<Task> build,
        Func<string, FileAttributes?>? inspectAttributes = null)
    {
        ValidateAppHostOutputPaths(root, inspectAttributes);
        await build();
    }

    internal static void ValidateAppHostOutputPaths(string root,
        Func<string, FileAttributes?>? inspectAttributes = null)
    {
        var appHost = Path.Combine(root, "Testing", "Duck.Testing.AppHost");
        EnsureOutputFilePathIsSafe(root, Path.Combine(appHost, "obj", "Debug", "net10.0"),
            "autoref-game-log-agent.jar", inspectAttributes);
        EnsureOutputFilePathIsSafe(root, Path.Combine(appHost, "obj", "Debug", "net10.0"),
            "autoref-game-log-agent.jar.inputs.sha256", inspectAttributes);
        EnsureOutputFilePathIsSafe(root, Path.Combine(appHost, "bin", "Debug", "net10.0"),
            "autoref-game-log-agent.jar", inspectAttributes);
    }

    private static void EnsureOutputFilePathIsSafe(string root, string outputDirectory, string fileName,
        Func<string, FileAttributes?>? inspectAttributes)
    {
        var rootPath = Path.GetFullPath(root);
        var fullDirectory = Path.GetFullPath(outputDirectory);
        var relative = Path.GetRelativePath(rootPath, fullDirectory);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException($"AppHost AutoRef helper output escapes the repository test output: '{fullDirectory}'.");

        var rootAttributes = ReadAttributes(rootPath, inspectAttributes);
        if (rootAttributes is not null && (rootAttributes.Value & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"AppHost AutoRef helper output root must not be a link: '{rootPath}'.");

        var current = rootPath;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var attributes = ReadAttributes(current, inspectAttributes);
            if (attributes is null)
                continue;
            if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"AppHost AutoRef helper output directory must not be a link: '{current}'.");
            if ((attributes.Value & FileAttributes.Directory) == 0)
                throw new InvalidDataException($"AppHost AutoRef helper output parent is not a directory: '{current}'.");
        }

        var target = Path.Combine(fullDirectory, fileName);
        var targetAttributes = ReadAttributes(target, inspectAttributes);
        if (targetAttributes is null)
            return;
        if ((targetAttributes.Value & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"AppHost AutoRef helper output file must not be a link: '{target}'.");
        if ((targetAttributes.Value & FileAttributes.Directory) != 0)
            throw new InvalidDataException($"AppHost AutoRef helper output path is a directory: '{target}'.");
    }

    private static FileAttributes? ReadAttributes(string path, Func<string, FileAttributes?>? inspectAttributes)
    {
        if (inspectAttributes is not null)
            return inspectAttributes(path);
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}

/// <summary>Builds the fixed Linux x64 CM4 transport helper with the approved fixed Crane image.</summary>
internal static class FixedCm4TransportHelper
{
    internal const string Image = FixedMatchDocker.Cm4HelperBuilderReference;
    private const string HelperName = "cm4-transport-control";
    private const string ManifestName = "cm4-transport-control.sha256";
    private static readonly string[] SourceNames =
    [
        "control_main_posix.c", "transport_control_frontend.c", "transport_control_frontend.h",
        "transport_core.c", "transport_core.h", "transport_path_policy.c", "transport_path_policy.h",
        "transport_server_posix.c", "transport_server_posix.h",
    ];

    internal static async Task EnsureAsync(string root,
        Func<string[], Task<(int ExitCode, string Stdout, string Stderr)>> run,
        Action<string, string, bool>? moveFile = null)
    {
        moveFile ??= File.Move;
        var sourceDirectory = Path.Combine(root, "native", "cm4-transport");
        var script = Path.Combine(root, "scripts", "prepare-cm4-transport.sh");
        var outputDirectory = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
        Directory.CreateDirectory(outputDirectory);
        var target = Path.Combine(outputDirectory, HelperName);
        var stamp = Path.Combine(outputDirectory, ManifestName);
        if (IsCurrent(sourceDirectory, target, stamp)) return;

        var staging = Path.Combine(outputDirectory, $".cm4-helper-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var completedHelper = Path.Combine(staging, HelperName);
        var completedStamp = Path.Combine(staging, ManifestName);
        var preserveStagingForRecovery = false;
        try
        {
            var scriptMount = $"type=bind,source={script},target=/src/scripts/prepare-cm4-transport.sh,readonly";
            var sourceMount = $"type=bind,source={sourceDirectory},target=/src/native/cm4-transport,readonly";
            var outputMount = $"type=bind,source={staging},target=/out";
            var result = await run([
                "run", "--rm", "--pull=never", "--platform=linux/amd64", "--network=none", "--read-only",
                "--tmpfs", "/tmp:rw,nosuid,nodev,size=16m", "--mount", scriptMount, "--mount", sourceMount,
                "--mount", outputMount, "--entrypoint", "bash", Image,
                "/src/scripts/prepare-cm4-transport.sh", "/out",
            ]);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"CM4 helper build failed ({result.ExitCode}): {result.Stderr.Trim()} {result.Stdout.Trim()}".Trim());
            if (!IsCurrent(sourceDirectory, completedHelper, completedStamp))
                throw new InvalidDataException("CM4 helper builder output did not match the fixed source manifest or a static Linux x64 ELF.");

            var previousHelper = Path.Combine(staging, "previous.cm4-transport-control");
            var previousStamp = Path.Combine(staging, "previous.cm4-transport-control.sha256");
            var hadHelper = File.Exists(target);
            var hadStamp = File.Exists(stamp);
            if (hadHelper) File.Copy(target, previousHelper, overwrite: false);
            if (hadStamp) File.Copy(stamp, previousStamp, overwrite: false);
            try
            {
                moveFile(completedHelper, target, true);
                moveFile(completedStamp, stamp, true);
            }
            catch (Exception commitFailure)
            {
                var rollbackFailures = new List<Exception>();
                try { Restore(target, previousHelper, hadHelper); }
                catch (Exception exception) { rollbackFailures.Add(exception); }
                try { Restore(stamp, previousStamp, hadStamp); }
                catch (Exception exception) { rollbackFailures.Add(exception); }
                if (rollbackFailures.Count > 0)
                {
                    preserveStagingForRecovery = true;
                    var details = string.Join("; ", rollbackFailures.Select(exception => exception.Message));
                    throw new AggregateException(
                        $"CM4 helper output commit failed and rollback was incomplete. Recovery files were retained in '{staging}' (previous.cm4-transport-control -> '{target}', previous.cm4-transport-control.sha256 -> '{stamp}'). Commit failure: {commitFailure.Message} Rollback failure(s): {details}",
                        [commitFailure, .. rollbackFailures]);
                }
                throw;
            }

            static void Restore(string destination, string backup, bool existed)
            {
                if (existed)
                    File.Copy(backup, destination, overwrite: true);
                else if (File.Exists(destination))
                    File.Delete(destination);
            }
        }
        finally
        {
            if (!preserveStagingForRecovery && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    internal static bool IsPrepared(string root)
    {
        var sourceDirectory = Path.Combine(root, "native", "cm4-transport");
        var outputDirectory = Path.Combine(root, "Testing", "Duck.Testing.AppHost", "obj", "Debug", "net10.0");
        return IsCurrent(sourceDirectory, Path.Combine(outputDirectory, HelperName), Path.Combine(outputDirectory, ManifestName));
    }

    internal static IReadOnlyList<FixedMatchDocker.FixedImage> GetPreparationImages(string root) =>
        IsPrepared(root)
            ? FixedMatchDocker.StandardMatchImages.Where(image => image.Service != "match-build-cm4-helper").ToArray()
            : FixedMatchDocker.StandardMatchImages;

    private static bool IsCurrent(string sourceDirectory, string helperPath, string manifestPath)
    {
        if (!File.Exists(helperPath) || !File.Exists(manifestPath)) return false;
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(manifestPath))
        {
            if (line.Length <= 66 || line[64..66] != "  " || !line[..64].All(Uri.IsHexDigit) ||
                !entries.TryAdd(line[66..], line[..64])) return false;
        }
        if (entries.Count != SourceNames.Length + 1) return false;
        foreach (var name in SourceNames)
        {
            var path = Path.Combine(sourceDirectory, name);
            if (!File.Exists(path) || !entries.TryGetValue(name, out var expected) ||
                !string.Equals(expected, HashFile(path), StringComparison.OrdinalIgnoreCase)) return false;
        }
        var info = new FileInfo(helperPath);
        if (info.Length == 0 || info.Length > 16 * 1024 * 1024 || !IsStaticLinuxX64(File.ReadAllBytes(helperPath)) ||
            !entries.TryGetValue(HelperName, out var binaryHash) ||
            !string.Equals(binaryHash, HashFile(helperPath), StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    internal static bool IsStaticLinuxX64(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 64 || !bytes[..4].SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46 }) ||
            bytes[4] != 2 || bytes[5] != 1 || bytes[6] != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[16..]) != 2 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]) != 62) return false;
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]);
        var size = BinaryPrimitives.ReadUInt16LittleEndian(bytes[54..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes[56..]);
        if (size != 56 || count == 0 || offset > (ulong)bytes.Length ||
            (ulong)(size * (long)count) > (ulong)bytes.Length - offset) return false;
        var loads = false;
        for (var i = 0; i < count; i++)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)(offset + (ulong)(i * size))..]);
            if (type is 2 or 3) return false;
            loads |= type == 1;
        }
        return loads;
    }
}
#endif

#if DUCK_APPHOST
namespace Duck.Testing.AppHost
{
#endif

/// <summary>Read-only inspection and fixed Docker references shared by the launcher and AppHost.</summary>
internal static class FixedMatchDocker
{
    internal const string SimulatorTag = "a52b6bd";
    internal const string Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a";
    internal static string ResolveWindowsMatchCraneTag(string? configured)
    {
        var tag = configured ?? "scenario-develop";
        if (!Regex.IsMatch(tag, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Testing:Crane:ImageTag must be an image tag.");
        return tag;
    }

    internal const string CraneTag = "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d";
    internal const string GameControllerTag = "3.20.3";
    internal const string VisionViewerReference = "ghcr.io/ibis-ssl/ssl-vision-client:develop";
    internal const string ActiveAutoRefReference = "tigersmannheim/auto-referee:latest";
    internal const string TigersTrackerReference = "tigersmannheim/sumatra:latest";
    internal const string ErForceTrackerReference = "roboticserlangen/autoref:2025.1.0";
    internal const string DockerContext = "desktop-linux";
    internal const string LocalDockerDesktopEndpoint = "npipe:////./pipe/dockerDesktopLinuxEngine";
    internal const string DockerContextEndpointFormat = "{{.Endpoints.docker.Host}}";
    internal const string GameControllerReference = "robocupssl/ssl-game-controller:3.20.3";
    internal const string Cm4HelperBuilderReference = "ghcr.io/ibis-ssl/crane@sha256:db6ab99009f98003c2f078e5d0820004a8e726c7a293965e7022ecfdb1bb2a49";
    internal const string Cm4HelperBuilderPlatformDigest = "sha256:ce12b180bc689c792178b9c0990038f5f3acab9fd461f914356167cd170d47ac";

    private const string SimulatorTagKey = "Testing:Simulator:ImageTag";
    private const string Cm4TagKey = "Testing:Cm4Sim:ImageTag";
    private const string CraneTagKey = "Testing:Crane:ImageTag";
    private const string GameControllerTagKey = "Testing:GameController:ImageTag";

    internal sealed record ImageSettings(string Simulator, string Cm4, string Crane, string GameController = "latest", bool StandardMatch = false)
    {
        internal string[] CreateAppHostArguments(bool standardMatch = false) =>
            [$"--{SimulatorTagKey}={Simulator}", $"--{Cm4TagKey}={Cm4}", $"--{CraneTagKey}={Crane}",
                $"--{GameControllerTagKey}={GameController}",
                $"--Testing:Mode={(standardMatch ? "match" : "base")}",
                $"--Testing:Crane:Planner={(standardMatch ? "rvo2" : "visibility_graph")}"];
    }

    internal static ImageSettings ResolveStandardImageSettings(Func<string, string?> read, bool standardMatch = false,
        bool allowTagOverrides = false)
    {
        var expected = standardMatch
            ? new ImageSettings("latest", Cm4Tag, "scenario-develop", "latest", StandardMatch: true)
            : allowTagOverrides
                ? new ImageSettings("latest", "latest", "scenario-develop", "latest")
                : new ImageSettings(SimulatorTag, Cm4Tag, CraneTag, GameControllerTag);
        static string RequireFixedTag(string key, string expected, string? configured, bool allowOverride)
        {
            if (configured is not null && configured != expected && !allowOverride)
                throw new InvalidDataException($"Configuration '{key}' differs from the fixed tag '{expected}'. Remove the override and rerun preparation.");
            var value = allowOverride ? configured ?? expected : expected;
            if (string.IsNullOrWhiteSpace(value) || value.Contains('@') ||
                !Regex.IsMatch(value, "\\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\\z", RegexOptions.CultureInvariant))
                throw new InvalidDataException($"Configuration '{key}' must be an image tag, not a digest or image source override.");
            return value;
        }

        return new(RequireFixedTag(SimulatorTagKey, expected.Simulator, read(SimulatorTagKey), allowTagOverrides),
            RequireFixedTag(Cm4TagKey, expected.Cm4, read(Cm4TagKey), allowTagOverrides),
            RequireFixedTag(CraneTagKey, expected.Crane, read(CraneTagKey), allowTagOverrides),
            RequireFixedTag(GameControllerTagKey, expected.GameController, read(GameControllerTagKey), allowTagOverrides), standardMatch);
    }

#if !DUCK_APPHOST
    internal static ImageSettings ResolveLauncherImageSettings(string root, IEnumerable<KeyValuePair<string, string?>> environment,
        Func<string, string, EnumerationOptions, IEnumerable<string>>? enumerate = null, bool standardMatch = false,
        bool allowTagOverrides = false)
    {
        enumerate ??= Directory.EnumerateFileSystemEntries;
        var settings = environment.ToLookup(entry => entry.Key.Replace("__", ":", StringComparison.Ordinal),
            entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        string? Read(string key)
        {
            var values = settings[key].Distinct(StringComparer.Ordinal).ToArray();
            if (values.Length > 1)
                throw new InvalidDataException($"Configuration '{key}' has conflicting environment entries. Remove the ambiguity and rerun preparation.");
            return values.SingleOrDefault();
        }

        // The standalone launcher cannot evaluate arbitrary AppHost configuration providers before the build.
        // Reject alternate roots and local JSON sources before resolving the standard defaults and environment.
        foreach (var key in new[] { "DOTNET_CONTENTROOT", "ASPNETCORE_CONTENTROOT", "CONTENTROOT" })
            if (Read(key) is not null)
                throw new InvalidDataException($"Configuration '{key}' overrides the AppHost content root. Remove it and rerun preparation.");
        foreach (var directory in new[] { root, Path.Combine(root, "Testing", "Duck.Testing.AppHost"),
            Path.Combine(root, "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0") })
        {
            string? file;
            try
            {
                var attributes = Launcher.GetInspectedPathAttributes(directory, "AppHost settings directory");
                if (attributes is null && directory != root)
                    continue;
                if (attributes is null || (attributes.Value & FileAttributes.Directory) == 0)
                    throw new InvalidOperationException("The expected directory is missing or is not a directory.");

                file = enumerate(directory, "appsettings*.json",
                    new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0, IgnoreInaccessible = false })
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                throw new InvalidDataException($"Cannot inspect AppHost settings in '{directory}': {ex.Message} Check that the directory can be listed and rerun preparation.", ex);
            }
            if (file is not null)
                throw new InvalidDataException($"Cannot resolve AppHost image settings with '{file}'. Remove the local settings source and rerun preparation.");
        }
        // Host-prefixed values may also flow into application configuration.
        ResolveStandardImageSettings(key => Read($"DOTNET_{key}"), standardMatch, allowTagOverrides);
        ResolveStandardImageSettings(key => Read($"ASPNETCORE_{key}"), standardMatch, allowTagOverrides);
        return ResolveStandardImageSettings(Read, standardMatch, allowTagOverrides);
    }
#endif

    internal sealed record FixedImage(string Service, string Reference, string PinnedReference, string PlatformDigest)
    {
        internal string PlatformReference => PinnedReference[..PinnedReference.IndexOf('@')] + "@" + PlatformDigest;
    }

    internal static string SelectReference(FixedImage image, bool requirePlatformReferences, bool useConfiguredTags = false) =>
        useConfiguredTags ? image.Reference : requirePlatformReferences && !image.Service.StartsWith("match-build-", StringComparison.Ordinal)
            ? image.PlatformReference : image.PinnedReference;

    internal static IReadOnlyList<FixedImage> FixedImages { get; } =
    [
        new("simulator", $"ghcr.io/ibis-ssl/framework-simulatorcli:{SimulatorTag}",
            "ghcr.io/ibis-ssl/framework-simulatorcli@sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79",
            "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554"),
        new("cm4-sim", $"ghcr.io/ibis-ssl/orion-cm4-sim:{Cm4Tag}",
            "ghcr.io/ibis-ssl/orion-cm4-sim@sha256:aef193194cce7c1c3729ac344065945b3d92c0a7ccdca0d5036cc472a8bfa61a",
            "sha256:e67b773e8b1391d755ec93d4dce30af074481fe02c1cdca21754aa1273c6223b"),
        new("game-controller", GameControllerReference,
            "robocupssl/ssl-game-controller@sha256:d62d772de063c2951f600a0b7898803f97822f4f46a412a731e42f7d82a99dc7",
            "sha256:bd0d621373098bbf6f27243a2c1b9a219d6402a96dd30b9825ded5258c106721"),
        new("crane", $"ghcr.io/ibis-ssl/crane:{CraneTag}",
            "ghcr.io/ibis-ssl/crane@sha256:db6ab99009f98003c2f078e5d0820004a8e726c7a293965e7022ecfdb1bb2a49",
            "sha256:ce12b180bc689c792178b9c0990038f5f3acab9fd461f914356167cd170d47ac"),
        new("transfer-base", "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3",
            "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3",
            "sha256:1bac183f0f5e1b7dd58cf1083fa79e6310d47afe3ca5c9130c910ebba7720929"),
    ];

    internal static IReadOnlyList<FixedImage> CreateConfiguredTagImages(ImageSettings settings) =>
        CreateConfiguredTagImages([
            ("simulator", $"ghcr.io/ibis-ssl/framework-simulatorcli:{settings.Simulator}"),
            ("cm4-sim", $"ghcr.io/ibis-ssl/orion-cm4-sim:{settings.Cm4}"),
            ("game-controller", $"robocupssl/ssl-game-controller:{settings.GameController}"),
            ("crane", $"ghcr.io/ibis-ssl/crane:{settings.Crane}"),
            ("transfer-base", FixedImages.Single(image => image.Service == "transfer-base").Reference),
        ]);

    internal static IReadOnlyList<FixedImage> CreateConfiguredTagImages(
        IReadOnlyList<(string Service, string Reference)> references)
    {
        var repositories = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["simulator"] = "ghcr.io/ibis-ssl/framework-simulatorcli",
            ["cm4-sim"] = "ghcr.io/ibis-ssl/orion-cm4-sim",
            ["game-controller"] = "robocupssl/ssl-game-controller",
            ["crane"] = "ghcr.io/ibis-ssl/crane",
        };
        var images = new List<FixedImage>(5);
        foreach (var (service, reference) in references)
        {
            if (service == "transfer-base")
            {
                var transferBase = FixedImages.Single(image => image.Service == service);
                if (reference != transferBase.Reference)
                    throw new InvalidDataException("The Windows development transfer base differs from its published Dockerfile.");
                images.Add(transferBase);
                continue;
            }
            if (!repositories.TryGetValue(service, out var repository) ||
                !reference.StartsWith(repository + ":", StringComparison.Ordinal))
                throw new InvalidDataException($"Unexpected Windows match image source for {service}.");
            var tag = reference[(repository.Length + 1)..];
            if (string.IsNullOrWhiteSpace(tag) || tag.Contains('@') ||
                !Regex.IsMatch(tag, "\\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\\z", RegexOptions.CultureInvariant))
                throw new InvalidDataException($"Windows match image for {service} must use its configured tag.");
            images.Add(new(service, reference, reference, string.Empty));
        }
        if (images.Count != 5 || repositories.Keys.Any(service => images.Count(image => image.Service == service) != 1) ||
            images.Count(image => image.Service == "transfer-base") != 1)
            throw new InvalidDataException("The Windows match requires its four configured tags and transfer base.");
        return images;
    }

    /// <summary>固定標準 match mode が実際に登録する外部イメージと、ローカル Dockerfile の ASP.NET 基底イメージです。</summary>
    internal static IReadOnlyList<FixedImage> StandardMatchImages { get; } =
    [
        new("simulator", "ghcr.io/ibis-ssl/framework-simulatorcli:latest",
            "ghcr.io/ibis-ssl/framework-simulatorcli@sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79",
            "sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554"),
        new("cm4-sim", $"ghcr.io/ibis-ssl/orion-cm4-sim:{Cm4Tag}",
            "ghcr.io/ibis-ssl/orion-cm4-sim@sha256:aef193194cce7c1c3729ac344065945b3d92c0a7ccdca0d5036cc472a8bfa61a",
            "sha256:e67b773e8b1391d755ec93d4dce30af074481fe02c1cdca21754aa1273c6223b"),
        new("game-controller", "robocupssl/ssl-game-controller:latest",
            "robocupssl/ssl-game-controller@sha256:f407603f592d46c5d1e17b1505e3869e1e05de645933a69eba93833da132c98b",
            "sha256:2c0a03394c37541b6d4df8ec5f97207c70b6ddbe553e04bc4c049ffc58b02ef4"),
        new("crane", "ghcr.io/ibis-ssl/crane:scenario-develop",
            "ghcr.io/ibis-ssl/crane@sha256:ac3f6d0e59968add4392771bba91bd265910a4d853944452eb2a805e78a363e4",
            "sha256:40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b"),
        new("tigers-blue", "tigersmannheim/sumatra:latest",
            "tigersmannheim/sumatra@sha256:9ad3f65410f1c33b5b00400390dd3fb85c35ba6d76500fa68b4d51b4c3cd90c1",
            "sha256:0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c"),
        new("autoref-tigers", "tigersmannheim/auto-referee:latest",
            "tigersmannheim/auto-referee@sha256:e3571a2c10218522483d25261426681dd75a734f66c0c85877fec61481a158a3",
            "sha256:96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d"),
        new("ssl-log-recorder", "robocupssl/ssl-log-recorder:latest",
            "robocupssl/ssl-log-recorder@sha256:907f2cd8d81cc09a5bf53a9801c2ed3af4d8eca5c9ee401d0badc35c30c75046",
            "sha256:d7ee410736512340602baa88f03762bfc3c5b590a3f91097e5b7e0bb45b7207b"),
        new("match-build-aspnet", "mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca",
            "mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca",
            "sha256:f879b8a9cb3f6694b8b0c9fa530eb0c39d8920db09c05a7edbd6c4c6c104ae1b"),
        new("match-build-runtime", "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3",
            "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3",
            "sha256:1bac183f0f5e1b7dd58cf1083fa79e6310d47afe3ca5c9130c910ebba7720929"),
        new("match-build-cm4-helper", Cm4HelperBuilderReference,
            Cm4HelperBuilderReference, Cm4HelperBuilderPlatformDigest),
    ];

    internal static void VerifyFixedImage(FixedImage expected, ImageEvidence actual)
    {
        static string Normalize(string value) => value.StartsWith("docker.io/", StringComparison.Ordinal)
            ? value["docker.io/".Length..] : value;
        var pinned = Normalize(expected.PinnedReference);
        var selected = pinned.Split('@')[0] + "@" + expected.PlatformDigest;
        if (actual.Platform != "linux/amd64" || actual.PlatformDigest != expected.PlatformDigest ||
            !actual.RepoDigests.Any(value => Normalize(value) == pinned || Normalize(value) == selected))
            throw new InvalidDataException($"Fixed image mismatch for {expected.Reference}: expected {expected.PlatformDigest} on linux/amd64.");
    }

    internal static AcquisitionOutcome ClassifyPullOutput(string stdout, string stderr)
    {
        // Docker progress on stderr is not a stable transfer record. Only accept the known stdout format.
        _ = stderr;
        var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).ToArray();
        var upToDate = lines.Any(line => line.Contains("Image is up to date", StringComparison.OrdinalIgnoreCase));
        var layers = new Dictionary<string, (bool AlreadyExists, bool PullComplete, bool TransferredBytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var match = PullLayerStatusPattern.Match(line);
            if (!match.Success)
                continue;
            var id = match.Groups["id"].Value;
            layers.TryGetValue(id, out var state);
            switch (match.Groups["state"].Value)
            {
                case "Already exists": state.AlreadyExists = true; break;
                case "Pull complete": state.PullComplete = true; break;
                case "Downloading":
                    if (match.Groups["unit"].Success && decimal.TryParse(match.Groups["downloaded"].Value, System.Globalization.NumberStyles.AllowDecimalPoint,
                            System.Globalization.CultureInfo.InvariantCulture, out var transferred) && transferred > 0)
                        state.TransferredBytes = true;
                    break;
            }
            layers[id] = state;
        }

        var contradictsUpToDate = layers.Values.Any(state => state.TransferredBytes && state.PullComplete);
        var hasNewTransfer = layers.Values.Any(state => state.TransferredBytes && state.PullComplete && !state.AlreadyExists);
        if ((upToDate && contradictsUpToDate) || layers.Values.Any(state => state.TransferredBytes && state.AlreadyExists))
            return AcquisitionOutcome.Unknown;
        if (hasNewTransfer)
            return AcquisitionOutcome.NewlyAcquired;
        if (upToDate || (layers.Count > 0 && layers.Values.All(state => state.AlreadyExists)))
            return AcquisitionOutcome.CacheReused;
        return AcquisitionOutcome.Unknown;
    }

    private static readonly Regex PullLayerStatusPattern = new(
        @"^(?<id>[0-9a-f]{12,64}):\s*(?<state>Already exists|Pull complete|Downloading)(?:\s+(?<downloaded>[0-9]+(?:\.[0-9]+)?)\s*(?<unit>B|kB|MB|GB|KiB|MiB|GiB))?(?:\s*/.*)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Keep the complete published recipe identical to the repository-pinned transfer recipe.
    internal static void VerifyTransferDockerfile(string buildContext)
    {
        ReadOnlySpan<byte> expected =
            "FROM mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3\nWORKDIR /app\nCOPY Duck.Testing.DevelopmentUdpTransfer.dll Duck.Testing.DevelopmentUdpTransfer.deps.json Duck.Testing.DevelopmentUdpTransfer.runtimeconfig.json ./\nENTRYPOINT [\"dotnet\", \"Duck.Testing.DevelopmentUdpTransfer.dll\"]\n"u8;
        var path = Path.Combine(buildContext, "Dockerfile");
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"Development UDP transfer Dockerfile differs from the fixed recipe at '{path}'. Restore the fixed recipe and retry.");
    }

    internal static void VerifyOfficialRegistryConfiguration(string json)
    {
        using var document = JsonDocument.Parse(json);
        var config = document.RootElement;
        var mirrors = config.GetProperty("Mirrors");
        var indexes = config.GetProperty("IndexConfigs");
        var insecure = config.GetProperty("InsecureRegistryCIDRs");
        if ((mirrors.ValueKind != JsonValueKind.Null && mirrors.EnumerateArray().Any()) ||
            (indexes.ValueKind != JsonValueKind.Null && indexes.EnumerateObject().Any(index => !index.Value.GetProperty("Secure").GetBoolean())) ||
            (insecure.ValueKind != JsonValueKind.Null && insecure.EnumerateArray()
                .Any(cidr => cidr.GetString() is not ("127.0.0.0/8" or "::1/128"))))
            throw new InvalidOperationException("Docker Desktop registry mirrors or insecure registries prevent fixed-source acquisition. Review the registry settings and retry with official registries.");
    }


    internal delegate Task<(int ExitCode, string Stdout, string Stderr)> RunCommand(string[] arguments);
    internal enum AcquisitionStage
    {
        Attempt, InitialInspection, InspectionRecheck, Approval, ProtoPreparation, PreAcquisitionCheck,
        Acquisition, PostPullVerification, FinalInspection, LauncherSetup, LauncherStartup
    }
    internal enum AcquisitionOutcome
    {
        Started, InspectionStarted, InspectionCompleted, InspectionFailed, AcquisitionStarted, NewlyAcquired, CacheReused, RejectedBeforeAcquisition,
        AcquisitionFailed, Unknown, Completed, Failed, StartupRequested, StartupCompleted, StartupFailed
    }
    internal enum AcquisitionReasonCode
    {
        None, InitialInspectionFailed, InspectionRecheckFailed, DockerCommandFailed, DockerImageInspectionFailed,
        DockerManifestInvalid, ApprovalDeclined, ApprovalUnavailable, PlanChangedBeforeAcquisition,
        PreAcquisitionCheckFailed, PullCommandFailed, PostPullImageVerificationFailed, PullOutputInsufficient,
        FinalInspectionFailed, PreparationCompleted, PreparationFailed, LauncherSetupFailed, AppHostStartupRequested,
        AppHostExitedNonZero, AppHostStartupFailed
    }
    internal sealed record AcquisitionDiagnostic(Guid AttemptId, AcquisitionStage Stage, string? Service,
        string? Reference, AcquisitionOutcome Outcome, AcquisitionReasonCode ReasonCode,
        string? LaunchId = null, string? StackId = null);
    internal static AcquisitionDiagnostic CreateDiagnostic(Guid attemptId, AcquisitionStage stage,
        AcquisitionOutcome outcome, AcquisitionReasonCode reasonCode = AcquisitionReasonCode.None,
        string? service = null, string? reference = null) => new(attemptId, stage, service, reference, outcome, reasonCode);

    internal sealed class AcquisitionFailureException(AcquisitionStage stage, AcquisitionReasonCode reasonCode, string message)
        : InvalidOperationException(message)
    {
        internal AcquisitionStage Stage { get; } = stage;
        internal AcquisitionReasonCode ReasonCode { get; } = reasonCode;
    }

    internal sealed class AcquisitionDiagnosticJournal
    {
        private readonly string path;
        private readonly string launchId;
        private readonly string stackId;
        internal Guid AttemptId { get; }
        internal string FilePath => path;

        internal AcquisitionDiagnosticJournal(string path, Guid attemptId, string launchId, string stackId)
        {
            this.path = path;
            this.launchId = launchId;
            this.stackId = stackId;
            AttemptId = attemptId;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            stream.Flush(flushToDisk: true);
        }

        internal void Record(AcquisitionDiagnostic diagnostic)
        {
            if (diagnostic.AttemptId != AttemptId)
                throw new InvalidOperationException("Acquisition diagnostic attempt ID mismatch.");
            var enriched = diagnostic with { LaunchId = launchId, StackId = stackId };
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString(nameof(AcquisitionDiagnostic.AttemptId), enriched.AttemptId.ToString("D"));
                writer.WriteString(nameof(AcquisitionDiagnostic.Stage), enriched.Stage.ToString());
                writer.WriteString(nameof(AcquisitionDiagnostic.Service), enriched.Service);
                writer.WriteString(nameof(AcquisitionDiagnostic.Reference), enriched.Reference);
                writer.WriteString(nameof(AcquisitionDiagnostic.Outcome), enriched.Outcome.ToString());
                writer.WriteString(nameof(AcquisitionDiagnostic.ReasonCode), enriched.ReasonCode.ToString());
                writer.WriteString(nameof(AcquisitionDiagnostic.LaunchId), enriched.LaunchId);
                writer.WriteString(nameof(AcquisitionDiagnostic.StackId), enriched.StackId);
                writer.WriteEndObject();
                writer.Flush();
            }
            stream.Write(Encoding.UTF8.GetBytes(Environment.NewLine));
            stream.Flush(flushToDisk: true);
        }
    }

    internal sealed record ImageEvidence(string Service, string Reference, string DefaultImageId, string Platform,
        string[] RepoDigests, string? PlatformDigest, string PlatformImageId);
    internal sealed record ReferenceState(string Reference, string DefaultId, string PlatformId, string Digests);
    internal sealed record Inspection(string Engine, string Registry, FixedImage[] Missing, ImageEvidence[] Present)
    {
        internal ReferenceState[] References { get; init; } = [];
        internal bool RequiresPlatformReferences { get; init; }
        internal bool UsesConfiguredTags { get; init; }
        internal string EngineId => Engine.Split('|')[0];
    }

    private static readonly string[] EngineInfo =
        ["info", "--format", "{{.ID}}|{{.OSType}}|{{.Architecture}}|{{.ServerVersion}}|{{.OperatingSystem}}"];
    private static readonly string[] RegistryInfo = ["info", "--format", "{{json .RegistryConfig}}"];

    internal static async Task<string> ReadAsync(RunCommand run, string[] args,
        AcquisitionStage failureStage = AcquisitionStage.InitialInspection)
    {
        (int ExitCode, string Stdout, string Stderr) result;
        try
        {
            result = await run(args);
        }
        catch
        {
            throw new AcquisitionFailureException(failureStage, AcquisitionReasonCode.DockerCommandFailed,
                "Fixed Docker command failed. ReasonCode=DockerCommandFailed.");
        }
        if (result.ExitCode != 0)
            throw new AcquisitionFailureException(failureStage, AcquisitionReasonCode.DockerCommandFailed,
                "Fixed Docker command failed. ReasonCode=DockerCommandFailed.");
        return result.Stdout.Trim();
    }

    internal static async Task<string> ReadWindowsMatchEngineIdAsync(RunCommand run)
    {
        var engine = await ReadAsync(run, EngineInfo);
        if (engine.Contains('\r') || engine.Contains('\n'))
            throw new InvalidOperationException("Docker Desktop Engine identity is indeterminate.");
        return ValidateDesktopLinuxEngine(engine, expectedEngineId: null)[0];
    }

    private static string[] ValidateDesktopLinuxEngine(string engine, string? expectedEngineId)
    {
        var info = engine.Split('|');
        if (info.Length != 5 || string.IsNullOrWhiteSpace(info[0]) ||
            (expectedEngineId is not null && info[0] != expectedEngineId) || info[1] != "linux" ||
            info[2] is not ("x86_64" or "amd64") || !info[4].StartsWith("Docker Desktop", StringComparison.Ordinal))
            throw new InvalidOperationException($"Select the original Docker Desktop '{DockerContext}' engine for Linux/amd64 and retry.");
        return info;
    }

    internal static async Task<Inspection> InspectAsync(RunCommand run, string? expectedEngineId = null,
        IReadOnlyList<FixedImage>? images = null, bool requirePlatformReferences = false,
        AcquisitionStage failureStage = AcquisitionStage.InitialInspection, bool useConfiguredTags = false)
    {
        var engine = await ReadAsync(run, EngineInfo, failureStage);
        ValidateDesktopLinuxEngine(engine, expectedEngineId);

        var missing = new List<FixedImage>();
        var present = new List<ImageEvidence>();
        var references = new List<ReferenceState>();
        async Task<ImageEvidence?> InspectIfPresent(FixedImage image, string reference)
        {
            (int ExitCode, string Stdout, string Stderr) result;
            try
            {
                result = await run(["image", "inspect", "--format", "{{json .}}", reference]);
            }
            catch
            {
                throw new AcquisitionFailureException(failureStage, AcquisitionReasonCode.DockerImageInspectionFailed,
                    "Fixed Docker image inspection failed. ReasonCode=DockerImageInspectionFailed.");
            }
            if (result.ExitCode != 0)
            {
                if (string.IsNullOrWhiteSpace(result.Stdout) &&
                    result.Stderr.Trim() == $"Error response from daemon: No such image: {reference}")
                    return null;
                throw new AcquisitionFailureException(failureStage, AcquisitionReasonCode.DockerImageInspectionFailed,
                    "Fixed Docker image inspection failed. ReasonCode=DockerImageInspectionFailed.");
            }

            try
            {
                var evidence = await InspectImageAsync(run, image.Service, reference, strict: true, failureStage);
                if (!useConfiguredTags || image.Service == "transfer-base")
                    VerifyFixedImage(image, evidence);
                references.Add(new(reference, evidence.DefaultImageId, evidence.PlatformImageId,
                    string.Join("|", evidence.RepoDigests.Order(StringComparer.Ordinal))));
                return evidence;
            }
            catch (AcquisitionFailureException)
            {
                throw;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
            {
                throw new AcquisitionFailureException(failureStage, AcquisitionReasonCode.DockerManifestInvalid,
                    "Fixed Docker manifest validation failed. ReasonCode=DockerManifestInvalid.");
            }
        }

        foreach (var image in images ?? FixedImages)
        {
            if (useConfiguredTags)
            {
                var configured = await InspectIfPresent(image, SelectReference(image, requirePlatformReferences, useConfiguredTags));
                if (configured is not null)
                    present.Add(configured);
                else
                    missing.Add(image);
                continue;
            }
            if (requirePlatformReferences && !image.Service.StartsWith("match-build-", StringComparison.Ordinal))
            {
                var platform = await InspectIfPresent(image, SelectReference(image, requirePlatformReferences));
                if (platform is not null)
                    present.Add(platform);
                else
                    missing.Add(image);
                continue;
            }
            var tag = image.Reference == image.PinnedReference ? null : await InspectIfPresent(image, image.Reference);
            var pinned = await InspectIfPresent(image, image.PinnedReference);
            if (pinned is not null)
                present.Add(pinned);
            else if (tag is not null)
                throw new InvalidDataException($"Missing local digest alias '{image.PinnedReference}' for '{image.Reference}'. Check the local image reference and retry.");
            else
                missing.Add(image);
        }
        var registry = missing.Count == 0 || useConfiguredTags ? string.Empty : await ReadAsync(run, RegistryInfo, failureStage);
        if (missing.Count > 0 && !useConfiguredTags)
            VerifyOfficialRegistryConfiguration(registry);
        if (await ReadAsync(run, EngineInfo, failureStage) != engine)
            throw new InvalidOperationException("Docker engine changed during inspection. Select the original engine and retry.");
        return new(engine, registry, missing.ToArray(), present.ToArray())
        {
            References = references.ToArray(),
            RequiresPlatformReferences = requirePlatformReferences,
            UsesConfiguredTags = useConfiguredTags
        };
    }

    internal static async Task<ImageEvidence> InspectImageAsync(RunCommand run, string service, string reference, bool strict,
        AcquisitionStage failureStage = AcquisitionStage.InitialInspection)
    {
        // ContainerInspect.Image reports the default image ID. Keep it separate from the
        // platform-selected inspection ID, which can identify a different image object.
        var defaultJson = await ReadAsync(run,
            ["image", "inspect", "--format", "{{json .}}", reference], failureStage).ConfigureAwait(false);
        using var defaultInspection = JsonDocument.Parse(defaultJson);
        if (strict && (defaultInspection.RootElement.GetProperty("Os").GetString() != "linux" ||
            defaultInspection.RootElement.GetProperty("Architecture").GetString() != "amd64"))
            throw new InvalidDataException($"Default local image platform differs from linux/amd64 for {reference}.");
        var json = await ReadAsync(run,
            ["image", "inspect", "--platform", "linux/amd64", "--format", "{{json .}}", reference], failureStage).ConfigureAwait(false);
        using var inspection = JsonDocument.Parse(json);
        var root = inspection.RootElement;
        var digests = root.GetProperty("RepoDigests").EnumerateArray().Select(element => element.GetString()!).ToArray();
        var platform = $"{root.GetProperty("Os").GetString()}/{root.GetProperty("Architecture").GetString()}";
        if (platform != "linux/amd64" || digests.Length == 0)
            throw new InvalidDataException($"Missing local digest or expected platform for {reference}.");
        var defaultImageId = defaultInspection.RootElement.GetProperty("Id").GetString();
        var platformImageId = root.GetProperty("Id").GetString();
        if (string.IsNullOrWhiteSpace(defaultImageId) || string.IsNullOrWhiteSpace(platformImageId))
            throw new InvalidDataException($"Missing image ID for {reference}.");
        var platformDigest = root.TryGetProperty("Descriptor", out var descriptor) &&
            descriptor.ValueKind == JsonValueKind.Object && descriptor.TryGetProperty("digest", out var digest)
            ? digest.GetString()
            : null;
        return new(service, reference, defaultImageId, platform, digests, platformDigest, platformImageId);
    }

#if !DUCK_APPHOST
    internal static bool MatchesApprovedReferences(Inspection approved, Inspection current, int acquiredCount)
    {
        // Only pinned references fetched by this invocation may have been added.
        var acquired = approved.Missing.Take(acquiredCount)
            .Select(image => SelectReference(image, approved.RequiresPlatformReferences, approved.UsesConfiguredTags))
            .ToHashSet(StringComparer.Ordinal);
        return current.References.Where(item => !acquired.Contains(item.Reference)).SequenceEqual(approved.References);
    }

    internal static async Task AcquireAsync(RunCommand run, Inspection approved, Func<Task>? verifyInputsBeforePull = null,
        IReadOnlyList<FixedImage>? images = null, bool requirePlatformReferences = false,
        Guid? attemptId = null, Action<AcquisitionDiagnostic>? recordDiagnostic = null,
        bool useConfiguredTags = false)
    {
        var acquisitionAttemptId = attemptId ?? Guid.NewGuid();
        if (approved.RequiresPlatformReferences != requirePlatformReferences || approved.UsesConfiguredTags != useConfiguredTags)
        {
            RecordRejected(approved, 0, acquisitionAttemptId, AcquisitionStage.PreAcquisitionCheck,
                AcquisitionReasonCode.PlanChangedBeforeAcquisition, recordDiagnostic);
            throw new AcquisitionFailureException(AcquisitionStage.PreAcquisitionCheck,
                AcquisitionReasonCode.PlanChangedBeforeAcquisition,
                "Fixed Docker reference policy changed. ReasonCode=PlanChangedBeforeAcquisition.");
        }
        for (var index = 0; index < approved.Missing.Length; index++)
        {
            var image = approved.Missing[index];
            var reference = SelectReference(image, requirePlatformReferences, approved.UsesConfiguredTags);
            try
            {
                var current = await InspectAsync(run, approved.EngineId, images, requirePlatformReferences,
                    AcquisitionStage.PreAcquisitionCheck, approved.UsesConfiguredTags);
                if (current.Engine != approved.Engine || current.Registry != approved.Registry ||
                    !current.Missing.SequenceEqual(approved.Missing.Skip(index)) ||
                    !MatchesApprovedReferences(approved, current, index))
                    throw new AcquisitionFailureException(AcquisitionStage.PreAcquisitionCheck,
                        AcquisitionReasonCode.PlanChangedBeforeAcquisition,
                        "Fixed Docker plan changed before acquisition. ReasonCode=PlanChangedBeforeAcquisition.");

                if (verifyInputsBeforePull is not null)
                    await verifyInputsBeforePull();
            }
            catch (Exception ex)
            {
                var reason = ex is AcquisitionFailureException failure ? failure.ReasonCode : AcquisitionReasonCode.PreAcquisitionCheckFailed;
                RecordRejected(approved, index, acquisitionAttemptId, AcquisitionStage.PreAcquisitionCheck, reason, recordDiagnostic);
                throw new AcquisitionFailureException(AcquisitionStage.PreAcquisitionCheck, reason,
                    $"Fixed Docker pre-acquisition check failed. ReasonCode={reason}.");
            }

            recordDiagnostic?.Invoke(CreateDiagnostic(acquisitionAttemptId, AcquisitionStage.Acquisition,
                AcquisitionOutcome.AcquisitionStarted, AcquisitionReasonCode.None, image.Service, reference));

            (int ExitCode, string Stdout, string Stderr) pull;
            try
            {
                pull = await run(["pull", "--platform", "linux/amd64", reference]);
            }
            catch
            {
                RecordAcquisitionFailure(acquisitionAttemptId, image, reference, AcquisitionStage.Acquisition,
                    AcquisitionReasonCode.PullCommandFailed, recordDiagnostic);
                RecordRejected(approved, index + 1, acquisitionAttemptId, AcquisitionStage.PreAcquisitionCheck,
                    AcquisitionReasonCode.PullCommandFailed, recordDiagnostic);
                throw new AcquisitionFailureException(AcquisitionStage.Acquisition, AcquisitionReasonCode.PullCommandFailed,
                    "Fixed Docker acquisition command failed. ReasonCode=PullCommandFailed.");
            }
            if (pull.ExitCode != 0)
            {
                RecordAcquisitionFailure(acquisitionAttemptId, image, reference, AcquisitionStage.Acquisition,
                    AcquisitionReasonCode.PullCommandFailed, recordDiagnostic);
                RecordRejected(approved, index + 1, acquisitionAttemptId, AcquisitionStage.PreAcquisitionCheck,
                    AcquisitionReasonCode.PullCommandFailed, recordDiagnostic);
                throw new AcquisitionFailureException(AcquisitionStage.Acquisition, AcquisitionReasonCode.PullCommandFailed,
                    "Fixed Docker acquisition command failed. ReasonCode=PullCommandFailed.");
            }

            try
            {
                var acquiredImage = await InspectImageAsync(run, image.Service, reference, strict: true,
                    AcquisitionStage.PostPullVerification);
                if (!approved.UsesConfiguredTags || image.Service == "transfer-base")
                    VerifyFixedImage(image, acquiredImage);
            }
            catch
            {
                RecordAcquisitionFailure(acquisitionAttemptId, image, reference, AcquisitionStage.PostPullVerification,
                    AcquisitionReasonCode.PostPullImageVerificationFailed, recordDiagnostic);
                RecordRejected(approved, index + 1, acquisitionAttemptId, AcquisitionStage.PreAcquisitionCheck,
                    AcquisitionReasonCode.PostPullImageVerificationFailed, recordDiagnostic);
                throw new AcquisitionFailureException(AcquisitionStage.PostPullVerification,
                    AcquisitionReasonCode.PostPullImageVerificationFailed,
                    "Fixed image verification after acquisition failed. ReasonCode=PostPullImageVerificationFailed.");
            }

            var outcome = ClassifyPullOutput(pull.Stdout, pull.Stderr);
            recordDiagnostic?.Invoke(CreateDiagnostic(acquisitionAttemptId, AcquisitionStage.Acquisition, outcome,
                outcome == AcquisitionOutcome.Unknown ? AcquisitionReasonCode.PullOutputInsufficient : AcquisitionReasonCode.None,
                image.Service, reference));
        }
    }

    private static void RecordAcquisitionFailure(Guid attemptId, FixedImage image, string reference,
        AcquisitionStage stage, AcquisitionReasonCode reasonCode, Action<AcquisitionDiagnostic>? recordDiagnostic) =>
        recordDiagnostic?.Invoke(CreateDiagnostic(attemptId, stage, AcquisitionOutcome.AcquisitionFailed,
            reasonCode, image.Service, reference));

    private static void RecordRejected(Inspection approved, int startIndex, Guid attemptId,
        AcquisitionStage stage, AcquisitionReasonCode reasonCode, Action<AcquisitionDiagnostic>? recordDiagnostic)
    {
        for (var index = startIndex; index < approved.Missing.Length; index++)
        {
            var image = approved.Missing[index];
            recordDiagnostic?.Invoke(CreateDiagnostic(attemptId, stage, AcquisitionOutcome.RejectedBeforeAcquisition,
                reasonCode, image.Service, SelectReference(image, approved.RequiresPlatformReferences)));
        }
    }
#endif
}
#if DUCK_APPHOST
}
#endif
