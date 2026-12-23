using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;

namespace Duck.Testing.AppHost;

/// <summary>AppHost の通常シミュレーション資源を登録するための設定です。</summary>
/// <param name="SimulatorIbisPort">シミュレーターの IBIS ポートです。</param>
/// <param name="SimulatorImageTag">シミュレーターイメージのタグです。</param>
/// <param name="SimulatorGeometry">シミュレーターのフィールド形状です。</param>
/// <param name="SimulatorRealism">シミュレーションのリアリズム設定です。</param>
/// <param name="SimulatorIbisTeamColor">IBIS 接続に使用するチーム色です。</param>
/// <param name="CraneImageTag">Crane イメージのタグです。</param>
/// <param name="Cm4SimulatorImageTag">CM4 シミュレーターイメージのタグです。</param>
/// <param name="CranePlanner">Crane のプランナー識別子です。</param>
/// <param name="StackId">Docker リソースのスタック ID です。</param>
/// <param name="CraneTeamName">Crane のチーム名です。</param>
/// <param name="CraneTeamColor">Crane のチーム色です。</param>
/// <param name="FixtureManifestPath">Crane fixture マニフェストのパスです。</param>
/// <param name="UseStandardDcpResources">標準 DCP 資源を使用するかどうかを示します。</param>
/// <param name="DuckRunId">Duck の実行 ID です。</param>
/// <param name="CraneTargetAddressSettings">Crane ターゲットアドレスの設定です。</param>
/// <param name="CraneDiagnosticsPath">Crane 診断ファイルのパスです。</param>
/// <param name="DockerContextName">使用する Docker コンテキスト名です。</param>
/// <param name="ExpectedEngineId">期待する Docker Engine ID です。</param>
/// <param name="DockerExecutable">Docker CLI の実行ファイルです。</param>
/// <param name="IncludeCm4Simulator">CM4 シミュレーターを登録するかどうかを示します。</param>
/// <param name="MatchMode">試合モードの資源を登録するかどうかを示します。</param>
/// <param name="HostRuntimeProfile">ホスト RuntimeHost プロファイルを使用するかどうかを示します。</param>
/// <param name="ComposeStack">資源を追加する既存の Compose スタックです。</param>
/// <param name="WindowsFeedback">Windows 標準試合だけで使用する機体通信方式です。</param>
/// <param name="WindowsMatchCraneRecordingEnabled">Windows 標準試走で Crane の別録画を有効にするかどうかです。</param>
/// <param name="DcpMatchCraneRecordingEnabled">DCP の試合で Crane の別録画を有効にするかどうかです。未指定なら従来どおり録画します。</param>
internal sealed record BaseSimulationRegistrationOptions(
    string SimulatorIbisPort,
    string SimulatorImageTag,
    string SimulatorGeometry,
    string SimulatorRealism,
    string SimulatorIbisTeamColor,
    string CraneImageTag,
    string Cm4SimulatorImageTag,
    string CranePlanner,
    string StackId,
    string CraneTeamName,
    string CraneTeamColor,
    string FixtureManifestPath,
    bool UseStandardDcpResources,
    string DuckRunId,
    CraneTargetAddressSettings? CraneTargetAddressSettings,
    string? CraneDiagnosticsPath,
    string? DockerContextName,
    string? ExpectedEngineId,
    string DockerExecutable,
    bool IncludeCm4Simulator = true,
    bool MatchMode = false,
    bool HostRuntimeProfile = false,
    ComposeSimulationStack? ComposeStack = null,
    IReadOnlyList<ComposeBindMount>? WindowsMatchGameControllerMounts = null,
    string? WindowsMatchGameControllerTag = null,
    WindowsMatchFeedback? WindowsFeedback = null,
    bool PreparedDockerMatch = false,
    IReadOnlyList<DockerContainerMount>? WindowsMatchSimulatorMounts = null,
    bool WindowsMatchCraneRecordingEnabled = false,
    bool DcpMatchCraneRecordingEnabled = true);

/// <summary>登録済みの通常シミュレーション資源をまとめた結果です。</summary>
/// <param name="Duck">Duck リソースです。</param>
/// <param name="Simulator">シミュレーターリソースです。</param>
/// <param name="GameController">Game Controller リソースです。</param>
/// <param name="Cm4Simulator">CM4 シミュレーターリソースです。</param>
/// <param name="Crane">Crane リソースです。</param>
/// <param name="TigersBlue">Tigers Blue リソースです。</param>
/// <param name="AutoRefTigers">AutoRef Tigers リソースです。</param>
/// <param name="SslLogRecorder">SSL ログレコーダーリソースです。</param>
internal sealed record BaseSimulationResources(
    IResourceBuilder<IResourceWithWaitSupport> Duck,
    IResourceBuilder<IResourceWithWaitSupport> Simulator,
    IResourceBuilder<IResourceWithWaitSupport> GameController,
    IResourceBuilder<IResourceWithWaitSupport>? Cm4Simulator,
    IResourceBuilder<IResourceWithWaitSupport> Crane,
    IResourceBuilder<IResourceWithWaitSupport>? TigersBlue,
    IResourceBuilder<IResourceWithWaitSupport>? AutoRefTigers,
    IResourceBuilder<IResourceWithWaitSupport>? SslLogRecorder);

/// <summary>通常構成で選択された資源を、AppHostの実登録経路から登録する。</summary>
internal static class BaseSimulationResourceRegistration
{
    internal const string Cm4TransportHelperAssetName = "cm4-transport-control";
    internal const string Cm4TransportHelperContainerPath = "/opt/duck/cm4-transport-control";

    internal static bool UsesCm4Simulator(string planner) =>
        string.Equals(planner, "visibility_graph", StringComparison.Ordinal);

    private static IResourceBuilder<IResourceWithWaitSupport> AddComposeContainer(
        IDistributedApplicationBuilder builder,
        ComposeSimulationStack composeStack,
        DockerContainerSpec spec,
        bool isOwner = false, IEnumerable<string>? dependsOn = null)
    {
        var resource = composeStack.AddService(
            builder,
            spec.ResourceName,
            spec.ResourceName,
            spec.Image,
            spec.ContainerArguments,
            spec.Environment,
            mounts: spec.Mounts.Select(mount => new ComposeBindMount(mount.Source, mount.Target, mount.ReadOnly)),
            isOwner: isOwner, dependsOn: dependsOn);
        return builder.CreateResourceBuilder<IResourceWithWaitSupport>(resource);
    }

    private static string CreateMatchStateStoreCopy(string appHostAssetRoot, string duckRunId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(duckRunId);
        var fixturePath = Path.Combine(appHostAssetRoot, "Fixtures", "match", "state-store-initial.json.stream");
        var runKey = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(duckRunId)))
            .ToLowerInvariant();
        var stateStorePath = Path.Combine(
            Path.GetTempPath(), "duck-aspire-match-state", $"{runKey}.json.stream");
        Directory.CreateDirectory(Path.GetDirectoryName(stateStorePath)!);
        File.Copy(fixturePath, stateStorePath, overwrite: true);
        LinuxMatchBindAccess.PrepareFile(stateStorePath, writable: true);
        return stateStorePath;
    }

    private static string CreateMatchEngineConfigCopy(string appHostAssetRoot, string duckRunId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(duckRunId);
        var fixturePath = Path.Combine(appHostAssetRoot, "Fixtures", "match", "engine-config-initial.json");
        var runKey = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(duckRunId)))
            .ToLowerInvariant();
        var engineConfigPath = Path.Combine(
            Path.GetTempPath(), "duck-aspire-match-state", $"{runKey}.engine.json");
        Directory.CreateDirectory(Path.GetDirectoryName(engineConfigPath)!);
        File.Copy(fixturePath, engineConfigPath, overwrite: true);
        LinuxMatchBindAccess.PrepareFile(engineConfigPath, writable: false);
        return engineConfigPath;
    }

    internal static BaseSimulationResources Add(
        IDistributedApplicationBuilder builder,
        BaseSimulationRegistrationOptions options,
        Func<IResourceBuilder<IResource>, IResourceBuilder<IResourceWithWaitSupport>> addDuck,
        Action<IResourceBuilder<IResource>> addGameControllerDependentResource,
        ContainerIdentityHandoffStateStore? handoffStates = null,
        Func<EndpointReference, CancellationToken, Task<Uri>>? gameControllerControlEndpointResolver = null,
        Func<Uri, CancellationToken, Task<bool>>? gameControllerControlApiProbe = null,
        string? appHostAssetRoot = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(addDuck);
        ArgumentNullException.ThrowIfNull(addGameControllerDependentResource);
        var windowsParticipants = options.WindowsFeedback.HasValue && !options.MatchMode && options.WindowsMatchGameControllerMounts is not null
            ? options.ComposeStack : null;
        var commonFeedback = windowsParticipants is not null && options.WindowsFeedback == WindowsMatchFeedback.Common128;
        var windowsLegacyFeedback = windowsParticipants is not null && !commonFeedback;
        var useCm4Simulator = options.IncludeCm4Simulator &&
            (options.MatchMode || UsesCm4Simulator(options.CranePlanner));

        CraneFixtureManifest.WriteAtomically(options.FixtureManifestPath, options.StackId,
            new CraneFixtureSettings(options.CraneTeamName, options.CraneTeamColor));

        IResourceBuilder<IResourceWithWaitSupport> simulator;
        if (options.ComposeStack is not null)
        {
            var simulatorArguments = new List<string>
            {
                "tini", "--", "./bin/simulator-cli", "-g", options.SimulatorGeometry,
                "--realism", options.SimulatorRealism, "--ibis-port", options.SimulatorIbisPort,
                "--ibis-team-color", options.SimulatorIbisTeamColor,
            };
            if (options.HostRuntimeProfile && options.ComposeStack.UseHostNetworking)
                simulatorArguments.Add("--localhost");
            simulatorArguments.AddRange(["--ibis-feedback-addr", "127.0.0.1"]);
            if (commonFeedback) simulatorArguments.AddRange(["--ibis-feedback-format", "common"]);
            simulator = AddComposeContainer(builder, options.ComposeStack, new DockerContainerSpec(
                "simulator",
                $"ghcr.io/ibis-ssl/framework-simulatorcli:{options.SimulatorImageTag}",
                simulatorArguments,
                new Dictionary<string, string>(StringComparer.Ordinal),
                options.StackId,
                mounts: options.WindowsMatchSimulatorMounts));
        }
        else if (options.UseStandardDcpResources)
        {
            var simulatorContainer = AddStandardContainer(
                builder,
                new DockerContainerSpec(
                    "simulator",
                    $"ghcr.io/ibis-ssl/framework-simulatorcli:{options.SimulatorImageTag}",
                    [
                        "tini", "--", "./bin/simulator-cli", "-g", options.SimulatorGeometry,
                        "--realism", options.SimulatorRealism, "--ibis-port", options.SimulatorIbisPort,
                        "--ibis-team-color", options.SimulatorIbisTeamColor,
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    options.StackId),
                options.DuckRunId,
                "simulator");
            if (options.MatchMode)
                simulatorContainer.WithImageSHA256("9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554");
            simulator = AsResourceBuilder(builder, simulatorContainer);
        }
        else
        {
            simulator = AsResourceBuilder(builder, builder.AddDockerWrapper(
                new DockerContainerSpec(
                    "simulator",
                    $"ghcr.io/ibis-ssl/framework-simulatorcli:{options.SimulatorImageTag}",
                    [
                        "tini", "--", "./bin/simulator-cli", "-g", options.SimulatorGeometry,
                        "--realism", options.SimulatorRealism, "--ibis-port", options.SimulatorIbisPort,
                        "--ibis-team-color", options.SimulatorIbisTeamColor,
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    options.StackId),
                39101,
                "simulator-cli",
                "simulator"));
        }

        var simulatorDependency = builder.CreateResourceBuilder<IResource>(simulator.Resource);
        var duck = addDuck(simulatorDependency);
        if (!options.HostRuntimeProfile)
        {
            var duckEnvironment = builder.CreateResourceBuilder<IResourceWithEnvironment>(
                (IResourceWithEnvironment)duck.Resource)
                .WithEnvironment("VisionReceiver__MulticastAddress", "224.5.23.2")
                .WithEnvironment("VisionReceiver__Port", "10020");
            duck = builder.CreateResourceBuilder<IResourceWithWaitSupport>(
                (IResourceWithWaitSupport)duckEnvironment.Resource);
        }
        duck = options.UseStandardDcpResources
            ? duck.WaitForStart(simulatorDependency)
            : duck.WaitFor(simulatorDependency);

        IEnumerable<DockerContainerMount>? gameControllerMounts = null;
        if (options.MatchMode)
        {
            var assetRoot = Path.GetFullPath(appHostAssetRoot ?? AppContext.BaseDirectory);
            var matchFixtureRoot = Path.Combine(assetRoot, "Fixtures", "match");
            gameControllerMounts =
            [
                new DockerContainerMount(
                    Path.Combine(matchFixtureRoot, "ssl-game-controller-match.yaml"),
                    "/config/ssl-game-controller.yaml",
                    ReadOnly: true),
                new DockerContainerMount(
                    CreateMatchStateStoreCopy(assetRoot, options.DuckRunId),
                    "/tmp/state-store.json.stream"),
                new DockerContainerMount(
                    CreateMatchEngineConfigCopy(assetRoot, options.DuckRunId),
                    "/tmp/match-engine.json"),
            ];
        }

        IResourceBuilder<IResourceWithWaitSupport> gameController;
        if (options.ComposeStack is not null)
        {
            var gameControllerEndpoints = new[]
            {
                new ComposeServiceEndpoint("game-controller-control", 8082, System.Net.Sockets.ProtocolType.Tcp),
            };
            var gameControllerCompose = options.ComposeStack.AddService(
                builder,
                "game-controller",
                "game-controller",
                options.WindowsMatchGameControllerTag is { } windowsMatchComposeTag
                    ? $"robocupssl/ssl-game-controller:{windowsMatchComposeTag}"
                    : options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference,
                command:
                [
                    "-visionAddress", "224.5.23.2:10020",
                    "-trackerAddress", "224.5.23.2:11010",
                    "-publishAddress", "224.5.23.1:11003",
                    "-address", options.ComposeStack.UseHostNetworking ? "127.0.0.1:8082" : ":8082",
                ],
                mounts: options.WindowsMatchGameControllerMounts,
                endpoints: gameControllerEndpoints);
            options.ComposeStack.AddPublishedEndpoint(
                gameControllerCompose,
                "game-controller-control",
                8082,
                System.Net.Sockets.ProtocolType.Tcp,
                waitForWebSocketReady: true);
            gameController = builder.CreateResourceBuilder<IResourceWithWaitSupport>(gameControllerCompose);
        }
        else if (options.UseStandardDcpResources)
        {
            var gameControllerContainer = AddStandardContainer(
                builder,
                new DockerContainerSpec(
                    "game-controller",
                    options.WindowsMatchGameControllerTag is { } windowsMatchStandardTag
                        ? $"robocupssl/ssl-game-controller:{windowsMatchStandardTag}"
                        : options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference,
                    [
                        "-visionAddress", "224.5.23.2:10020",
                        "-trackerAddress", "224.5.23.2:11010",
                        "-publishAddress", "224.5.23.1:11003",
                        "-address", ":8082",
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    options.StackId,
                    mounts: gameControllerMounts),
                options.DuckRunId,
                "game-controller");
            if (options.MatchMode)
            {
                gameControllerContainer.WithImageSHA256("2c0a03394c37541b6d4df8ec5f97207c70b6ddbe553e04bc4c049ffc58b02ef4");
                LinuxMatchBindAccess.ApplyTo(gameControllerContainer);
            }
            var controlEndpoint = gameControllerContainer
                .WithHttpEndpoint(targetPort: 8082, name: "game-controller-control", isProxied: false);
            var controlEndpointAnnotation = controlEndpoint.Resource.Annotations
                .OfType<EndpointAnnotation>()
                .Single(endpoint => endpoint.Name == "game-controller-control");
            controlEndpointAnnotation.Port = null;
            controlEndpointAnnotation.TargetHost = "127.0.0.1";
            gameController = AsResourceBuilder(builder, gameControllerContainer);
        }
        else
        {
            gameController = AsResourceBuilder(builder, builder.AddDockerWrapper(
                new DockerContainerSpec(
                    "game-controller",
                    options.WindowsMatchGameControllerTag is { } windowsMatchWrapperTag
                        ? $"robocupssl/ssl-game-controller:{windowsMatchWrapperTag}"
                        : options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference,
                    [
                        "-visionAddress", "224.5.23.2:10020",
                        "-trackerAddress", "224.5.23.2:11010",
                        "-publishAddress", "224.5.23.1:11003",
                        "-address", ":8082",
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    options.StackId,
                    mounts: gameControllerMounts),
                39102,
                "app",
                "game-controller",
                expectedCraneTeamName: options.CraneTeamName));
        }

        addGameControllerDependentResource(builder.CreateResourceBuilder<IResource>(gameController.Resource));

        IResourceBuilder<IResourceWithWaitSupport>? tigersBlue = null;
        IResourceBuilder<IResourceWithWaitSupport>? autoRefTigers = null;
        IResourceBuilder<IResourceWithWaitSupport>? sslLogRecorder = null;
        if (options.MatchMode || windowsParticipants is not null)
        {
            var assetRoot = Path.GetFullPath(appHostAssetRoot ?? AppContext.BaseDirectory);
            var sumatraProtocolPath = Path.Combine(assetRoot, "Fixtures", "match", "simulation_protocol_tigers.xml");
            var sumatraUserConfigPath = Path.Combine(assetRoot, "Fixtures", "match", "sumatra-user.xml");
            if (windowsParticipants is not null)
            {
                var userConfig = System.Xml.Linq.XDocument.Load(sumatraUserConfigPath);
                userConfig.Root!.Element("staticHostname")!.Value = "127.0.0.1";
                var matchDirectory = Path.GetDirectoryName(options.WindowsMatchGameControllerMounts!
                    .Single(mount => mount.Target == "/config/ssl-game-controller.yaml").Source)!;
                sumatraUserConfigPath = Path.Combine(matchDirectory, "sumatra-user.xml");
                userConfig.Save(sumatraUserConfigPath);

                var protocol = System.Xml.Linq.XDocument.Load(sumatraProtocolPath);
                var trackerExporter = protocol.Root!.Elements("module").Single(module =>
                    (string?)module.Attribute("id") == "edu.tigers.sumatra.wp.exporter.VisionTrackerSender");
                trackerExporter.Element("properties")!.Element("port")!.Value =
                    WindowsDevelopmentMatchInputs.BlueTrackerPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
                sumatraProtocolPath = Path.Combine(matchDirectory, "simulation_protocol_tigers.xml");
                protocol.Save(sumatraProtocolPath);
            }
            var autoRefModuliConfigPath = Path.Combine(assetRoot, "Fixtures", "match", "autoreferee.xml");
            var tigersSpec = new DockerContainerSpec(
                    "tigers-blue",
                    FixedMatchDocker.TigersTrackerReference,
                    [
                        "--headless", "--aiBlue",
                        "--visionAddress", "224.5.23.2:10020",
                        "--refereeAddress", "224.5.23.1:11003",
                        "--matchStats", "--moduli", "simulation_protocol",
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    options.StackId,
                    options.DuckRunId,
                    mounts:
                    [
                        new DockerContainerMount(
                            sumatraProtocolPath,
                            "/Sumatra/config/moduli/simulation_protocol.xml",
                            ReadOnly: true),
                        new DockerContainerMount(
                            sumatraUserConfigPath,
                            "/Sumatra/config/user.xml",
                            ReadOnly: true),
                    ]);

            var autoRefSpec = new DockerContainerSpec(
                    "autoref-tigers",
                    FixedMatchDocker.ActiveAutoRefReference,
                    [
                        "--active", "--headless",
                        "--visionAddress", "224.5.23.2:10020",
                        "--refereeAddress", "224.5.23.1:11003",
                        "--trackerAddress", windowsParticipants is not null
                            ? $"224.5.23.2:{WindowsDevelopmentMatchInputs.AutoRefTrackerPort}" : "224.5.23.2:11010",
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    options.StackId,
                    options.DuckRunId,
                    mounts:
                    [
                        new DockerContainerMount(
                            autoRefModuliConfigPath,
                            "/config/moduli/autoreferee.xml",
                            ReadOnly: true),
                    ]);
            if (windowsParticipants is not null)
            {
                tigersBlue = AddComposeContainer(builder, windowsParticipants, tigersSpec,
                    dependsOn: ["simulator", "game-controller"]);
                autoRefTigers = AddComposeContainer(builder, windowsParticipants, autoRefSpec,
                    dependsOn: ["simulator", "game-controller"]);
            }
            else
            {
                var tigers = AddStandardContainer(builder, tigersSpec, options.DuckRunId, "tigers-blue");
                tigers.WithImageSHA256("0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c");
                tigersBlue = AsResourceBuilder(builder, tigers);
                var autoRef = AddStandardContainer(builder, autoRefSpec, options.DuckRunId, "autoref-tigers");
                autoRef.WithImageSHA256(options.MatchMode
                    ? "96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d"
                    : "34d74deee2140e9fc2b8549f156422ccc2213969e33463ed23444543c6b120d7");
                autoRefTigers = AsResourceBuilder(builder, autoRef);
            }
        }

        if (options.MatchMode)
        {
            var recorder = AddStandardContainer(
                builder,
                new DockerContainerSpec(
                    "ssl-log-recorder",
                    "robocupssl/ssl-log-recorder:latest",
                    [
                        "-referee-address", "224.5.23.1:11003",
                        "-vision-address", "224.5.23.2:10020",
                        "-vision-tracker-address", "224.5.23.2:11010",
                        "-vision-legacy-enabled=false",
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    options.StackId,
                    options.DuckRunId),
                options.DuckRunId,
                "ssl-log-recorder");
            LinuxMatchBindAccess.ApplyTo(recorder);
            recorder.WithImageSHA256("d7ee410736512340602baa88f03762bfc3c5b590a3f91097e5b7e0bb45b7207b");
            recorder.WithContainerRuntimeArgs("--stop-signal", "SIGINT", "--stop-timeout", "30");
            sslLogRecorder = AsResourceBuilder(builder, recorder);
        }

        IResourceBuilder<IResourceWithWaitSupport>? cm4Simulator = null;
        if (useCm4Simulator)
        {
            var cm4HelperSource = Path.GetFullPath(Path.Combine(
                appHostAssetRoot ?? AppContext.BaseDirectory,
                Cm4TransportHelperAssetName));
            var cm4Arguments = new List<string>
            {
                "tini", "--", "cm4_sim", "--robot-ids", "0,1,2,3,4,5,6,7,8,9,10",
                commonFeedback ? "--in-port-base" : "--in-port", commonFeedback ? "12400" : "12345",
                "--out-addr", "127.0.0.1", "--out-port", options.SimulatorIbisPort,
                "--feedback-port-base", "50100", "--multicast-if",
                windowsParticipants is not null ? "127.0.0.1" : options.UseStandardDcpResources ? "0.0.0.0" : "127.0.0.1",
                "--rate-hz", "1000",
                "--rx-delay-ms", "0", "--rx-jitter-ms", "0", "--rx-loss-rate", "0.0", "--seed", "0",
            };
            if (windowsLegacyFeedback)
            {
                cm4Arguments.Add("--feedback-relay-port-base");
                cm4Arguments.Add("50800");
            }
            var cm4Spec = new DockerContainerSpec(
                "cm4-sim",
                $"ghcr.io/ibis-ssl/orion-cm4-sim:{options.Cm4SimulatorImageTag}",
                cm4Arguments,
                new Dictionary<string, string>(StringComparer.Ordinal),
                options.StackId,
                mounts: options.UseStandardDcpResources && options.ComposeStack is null
                    ? [new DockerContainerMount(cm4HelperSource, Cm4TransportHelperContainerPath, ReadOnly: true)]
                    : null);
            if (options.ComposeStack is not null)
            {
                var cm4Compose = AddComposeContainer(builder, options.ComposeStack, cm4Spec, isOwner: true);
                cm4Simulator = cm4Compose;
                var simulatorCompose = (ComposeServiceResource)simulator.Resource;
                simulator.WaitForStart(builder.CreateResourceBuilder<IResource>(cm4Compose.Resource));
            }
            else if (options.UseStandardDcpResources)
            {
                var standardCm4 = AddStandardContainer(builder, cm4Spec, options.DuckRunId, "cm4-sim");
                if (options.PreparedDockerMatch)
                    standardCm4.WithImageSHA256("e67b773e8b1391d755ec93d4dce30af074481fe02c1cdca21754aa1273c6223b");
                cm4Simulator = AsResourceBuilder(builder, standardCm4);
                var cm4Resource = cm4Simulator.Resource;
                var standardSimulator = builder.CreateResourceBuilder<ContainerResource>(
                    (ContainerResource)simulator.Resource);
                standardSimulator.WaitForStart(builder.CreateResourceBuilder<IResource>(cm4Resource));
                standardSimulator.WithArgs(context =>
                    AppendCurrentCm4FeedbackAddressAsync(context, cm4Resource));
                simulator = AsResourceBuilder(builder, standardSimulator);
                builder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
                {
                    Cm4HelperPreflight.Validate(cm4HelperSource);
                    return Task.CompletedTask;
                });
                builder.Eventing.Subscribe<BeforeResourceStartedEvent>((@event, _) =>
                {
                    if (ReferenceEquals(@event.Resource, cm4Resource) && !File.Exists(cm4HelperSource))
                    {
                        throw new InvalidOperationException(
                            $"The CM4 transport helper is missing from the AppHost output: '{cm4HelperSource}'.");
                    }

                    return Task.CompletedTask;
                });
            }
            else
            {
                cm4Simulator = AsResourceBuilder(builder, builder.AddDockerWrapper(
                    cm4Spec,
                    39103,
                    "cm4_sim",
                    "cm4-sim").WaitFor(simulator));
            }
        }

        var cranePlannerArgument = options.MatchMode && options.CranePlanner == "rvo2"
            ? string.Empty
            : " planner:=${PLANNER}";
        var craneEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CRANE_TARGET_PORT"] = commonFeedback ? "12400" : useCm4Simulator ? "12345" : options.SimulatorIbisPort,
        };
        // 現行 Crane の既定は ER-FORCE 指定。標準試合の 11010 には Duck だけが送る。
        if (windowsParticipants is not null) craneEnvironment["CRANE_TRACKER_SOURCE"] = "port";
        if (cranePlannerArgument.Length > 0)
        {
            craneEnvironment["PLANNER"] = options.CranePlanner;
        }
        var craneCommand =
            $"source /root/ibis_ws/install/setup.bash && ros2 launch crane_bringup crane.launch.xml sim:=true speak:=false team:={options.CraneTeamName} team_color:={options.CraneTeamColor}{cranePlannerArgument}";
        IEnumerable<DockerContainerMount>? craneMounts = null;
        if (options.ComposeStack is null && options.CraneTargetAddressSettings is not null)
        {
            craneEnvironment[CraneTargetAddressSettings.TargetAddressEnvironmentKey] =
                options.CraneTargetAddressSettings.TargetAddress;
            craneEnvironment[CraneTargetAddressSettings.ExpectedResourceEnvironmentKey] =
                options.CraneTargetAddressSettings.ExpectedResourceName;
            craneCommand =
                $"source /root/ibis_ws/install/setup.bash && exec {CraneTargetAddressSettings.ScriptMountTarget} sim:=true speak:=false team:={options.CraneTeamName} team_color:={options.CraneTeamColor}{cranePlannerArgument}";
            craneMounts =
            [
                new DockerContainerMount(
                    options.CraneTargetAddressSettings.ScriptSource,
                    CraneTargetAddressSettings.ScriptMountTarget,
                    ReadOnly: true),
            ];
        }
        if (options.MatchMode && useCm4Simulator)
        {
            craneEnvironment["DUCK_CRANE_IBIS_PACKET_ADAPTER"] = "true";
        }
        if (options.HostRuntimeProfile && options.ComposeStack?.UseHostNetworking == true)
        {
            var overlayPath = Path.Combine(AppContext.BaseDirectory, "crane-launch-overlay");
            if (!File.Exists(overlayPath))
                throw new FileNotFoundException("The packaged Crane launch overlay is required for direct UDP endpoints.", overlayPath);
            craneEnvironment[CraneTargetAddressSettings.TargetAddressEnvironmentKey] = "127.0.0.1";
            craneEnvironment[CraneTargetAddressSettings.ExpectedResourceEnvironmentKey] = "cm4-sim";
            craneCommand =
                $"source /root/ibis_ws/install/setup.bash && exec {CraneTargetAddressSettings.ScriptMountTarget} sim:=true speak:=false team:={options.CraneTeamName} team_color:={options.CraneTeamColor}{cranePlannerArgument}";
            craneMounts =
            [
                new DockerContainerMount(overlayPath, CraneTargetAddressSettings.ScriptMountTarget, ReadOnly: true),
            ];
        }
        if (windowsParticipants is not null)
        {
            if (windowsLegacyFeedback) craneCommand += " feedback_format:=legacy";
            craneCommand += options.WindowsMatchCraneRecordingEnabled ? " record:=true" : " record:=false";
        }
        else if (options.MatchMode && options.ComposeStack is null && !options.DcpMatchCraneRecordingEnabled)
            craneCommand += " record:=false";
        if (!useCm4Simulator)
        {
            craneEnvironment["FEEDBACK_SIM_MODE"] = "true";
        }

        var craneSpec = new DockerContainerSpec(
            "crane",
            $"ghcr.io/ibis-ssl/crane:{options.CraneImageTag}",
            ["bash", "-c", craneCommand],
            craneEnvironment,
            options.StackId,
            mounts: craneMounts);
        IResourceBuilder<IResourceWithWaitSupport> craneBuilder;
        if (options.ComposeStack is not null)
        {
            var craneCompose = AddComposeContainer(builder, options.ComposeStack, craneSpec);
            options.ComposeStack.RequireCraneReadiness("crane", options.CraneTeamName);
            craneBuilder = craneCompose;
        }
        else if (options.UseStandardDcpResources)
        {
            var craneContainer = AddStandardContainer(builder, craneSpec, options.DuckRunId, "crane");
            if (options.MatchMode)
                craneContainer.WithImageSHA256("40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b");
            craneBuilder = AsResourceBuilder(builder, craneContainer);
        }
        else
        {
            craneBuilder = AsResourceBuilder(builder, builder.AddDockerWrapper(
                craneSpec,
                39104,
                "ros2",
                "crane",
                startupTimeoutSeconds: 360,
                expectedCraneTeamName: options.CraneTeamName));
        }

        var crane = craneBuilder
            .WaitForStart(builder.CreateResourceBuilder<IResource>(duck.Resource))
            .WaitFor(builder.CreateResourceBuilder<IResource>(gameController.Resource));
        if (cm4Simulator is not null)
        {
            var cm4Dependency = builder.CreateResourceBuilder<IResource>(cm4Simulator.Resource);
            if (options.UseStandardDcpResources)
            {
                crane.WaitForStart(cm4Dependency);
            }
            else
            {
                crane.WaitFor(cm4Dependency);
            }
        }

        if (options.UseStandardDcpResources && options.ComposeStack is null)
        {
            var readinessResources = new List<(IResource Resource, string Role)>
            {
                (simulator.Resource, "simulator"),
                (gameController.Resource, "game-controller"),
                (crane.Resource, "crane"),
            };
            if (cm4Simulator is not null)
            {
                readinessResources.Add((cm4Simulator.Resource, "cm4-sim"));
            }

            DcpBaseResourceReadinessRegistration.Add(
                builder,
                options.DuckRunId,
                options.StackId,
                options.DockerContextName,
                options.ExpectedEngineId,
                options.DockerExecutable,
                duck.Resource,
                ((IResourceWithEndpoints)duck.Resource).GetEndpoint("vision-health"),
                handoffStates ?? new ContainerIdentityHandoffStateStore(),
                options.CraneTeamName,
                gameControllerControlEndpointResolver,
                gameControllerControlApiProbe,
                options.HostRuntimeProfile,
                readinessResources.ToArray());

            if (cm4Simulator is not null)
            {
                var simulatorResource = simulator.Resource;
                var cm4Resource = cm4Simulator.Resource;
                var craneResource = crane.Resource;
                builder.Services.AddSingleton<IOwnedCm4SimulatorReconfigurationAdapter>(services =>
                    new DcpOwnedCm4SimulatorReconfigurationAdapter(
                        services.GetRequiredService<DcpBaseResourceReadinessRegistry>(),
                        services.GetRequiredService<DcpBaseResourceOwnershipEventConsumer>(),
                        services.GetRequiredService<DcpBaseResourceReadinessEventConsumer>(),
                        services.GetRequiredService<ResourceNotificationService>(),
                        simulatorResource,
                        cm4Resource,
                        options.ExpectedEngineId,
                        () => services.GetService<OwnedCm4TransportServerSessionManager>(),
                        craneResource));
                if (!string.IsNullOrWhiteSpace(options.DockerContextName) &&
                    !string.IsNullOrWhiteSpace(options.ExpectedEngineId))
                {
                    builder.Services.AddSingleton<IOwnedCm4TransportTargetController>(services =>
                        new OwnedCm4TransportTargetController(
                            services.GetRequiredService<IDockerStdioCommandRunner>(),
                            options.DockerContextName,
                            options.ExpectedEngineId,
                            options.DuckRunId,
                            services.GetRequiredService<IOwnedCm4SimulatorReconfigurationAdapter>().GetCurrentOwnedPair,
                            () => services.GetService<OwnedCm4TransportServerSessionManager>()?.GetCurrentSessionIdentity()));
                }
                builder.Services.AddSingleton<OwnedCm4SimulatorReconfigurationCoordinator>(services =>
                {
                    var adapter = services.GetRequiredService<IOwnedCm4SimulatorReconfigurationAdapter>();
                    return new OwnedCm4SimulatorReconfigurationCoordinator(
                        adapter,
                        services.GetService<IOwnedCm4TransportTargetController>(),
                        options.DuckRunId);
                });
                builder.Services.AddSingleton<OwnedCm4SimulatorRestartCommandHandler>();
                builder.Eventing.Subscribe<BeforeResourceStartedEvent>((@event, _) =>
                {
                    var restartHandler = @event.Services.GetRequiredService<OwnedCm4SimulatorRestartCommandHandler>();
                    if (ReferenceEquals(@event.Resource, cm4Resource))
                    {
                        restartHandler.InstallCm4(
                            cm4Resource,
                            simulatorResource,
                            options.CraneTargetAddressSettings is null ? null : craneResource);
                    }
                    else if (ReferenceEquals(@event.Resource, simulatorResource))
                    {
                        restartHandler.Install(simulatorResource);
                    }
                    else if (options.CraneTargetAddressSettings is not null &&
                        ReferenceEquals(@event.Resource, craneResource))
                    {
                        restartHandler.CaptureCraneRestart(craneResource);
                    }

                    return Task.CompletedTask;
                });
                builder.Eventing.Subscribe<AfterResourcesCreatedEvent>((@event, _) =>
                {
                    var restartHandler = @event.Services.GetRequiredService<OwnedCm4SimulatorRestartCommandHandler>();
                    restartHandler.InstallCm4(
                        cm4Resource,
                        simulatorResource,
                        options.CraneTargetAddressSettings is null ? null : craneResource);
                    restartHandler.Install(simulatorResource);
                    return Task.CompletedTask;
                });

                builder.CreateResourceBuilder<ContainerResource>(
                        (ContainerResource)simulator.Resource)
                    .WithCommand(
                        "reconfigure-cm4-transport",
                        "無効化確認後に Simulator を再作成し、現世代へ送信先を適用します",
                        async context =>
                        {
                            return await context.Services
                                .GetRequiredService<OwnedCm4SimulatorRestartCommandHandler>()
                                .ExecuteAsync(context)
                                .ConfigureAwait(false);
                        });
            }
        }

        return new BaseSimulationResources(
            duck, simulator, gameController, cm4Simulator, crane,
            tigersBlue, autoRefTigers, sslLogRecorder);
    }

    internal static IResourceBuilder<ContainerResource> AddStandardContainer(
        IDistributedApplicationBuilder builder,
        DockerContainerSpec spec,
        string runId,
        string role)
    {
        var resource = builder.AddContainer(spec.ResourceName, spec.Image)
            .WithContainerName(spec.ContainerName)
            .WithArgs(spec.ContainerArguments.ToArray());
        foreach (var (key, value) in spec.Environment)
        {
            resource.WithEnvironment(key, value);
        }

        foreach (var mount in spec.Mounts)
        {
            resource.WithBindMount(mount.Source, mount.Target, isReadOnly: mount.ReadOnly);
        }

        if (string.Equals(
                builder.Configuration["Testing:ContainerLifetime:Mode"],
                "persistent",
                StringComparison.OrdinalIgnoreCase))
        {
            resource.WithLifetime(ContainerLifetime.Persistent);
        }

        resource.WithContainerRuntimeArgs(
            "--label", $"{DockerContainerSpec.OwnerLabel}={DockerContainerSpec.OwnerValue}",
            "--label", $"{DockerContainerSpec.StackLabel}={spec.StackId}",
            "--label", $"{DockerContainerSpec.ResourceLabel}={spec.ResourceName}",
            "--label", $"{DockerContainerSpec.RunLabel}={runId}",
            "--label", $"{ContainerIdentityExecHandoff.RunIdLabel}={runId}",
            "--label", $"{ContainerIdentityExecHandoff.RoleLabel}={role}");
        return resource;
    }

    /// <summary>現行CM4の所有済みIPv4だけを標準Simulatorの引数へ追加します。</summary>
    private static async Task AppendCurrentCm4FeedbackAddressAsync(
        CommandLineArgsCallbackContext context,
        IResource cm4Resource)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(cm4Resource);
        var cancellationToken = context.CancellationToken;
        cancellationToken.ThrowIfCancellationRequested();

        var services = context.ExecutionContext.Services;
        var notifications = services.GetRequiredService<ResourceNotificationService>();
        var registry = services.GetRequiredService<DcpBaseResourceReadinessRegistry>();
        var readinessEvents = services.GetRequiredService<DcpBaseResourceReadinessEventConsumer>();
        var ownership = services.GetRequiredService<DcpBaseResourceOwnershipEventConsumer>();

        if (!notifications.TryGetCurrentState(cm4Resource.Name, out var currentByName) ||
            !ReferenceEquals(currentByName.Resource, cm4Resource) ||
            currentByName.Snapshot.State?.Text != "Running")
        {
            throw new InvalidOperationException("The current CM4 container identity is unavailable before Simulator start.");
        }

        ResourceEvent? GetCurrent(string resourceId) =>
            notifications.TryGetCurrentState(resourceId, out var current) ? current : null;

        readinessEvents.Observe(currentByName, currentByName, "cm4-sim", GetCurrent);
        var before = GetCurrentCm4Candidate(registry, cm4Resource);
        if (!IsCurrentCandidate(before, currentByName, registry, GetCurrent, requireOwnershipProof: false))
        {
            throw new InvalidOperationException("The current CM4 resource key or full container identity is not verified.");
        }

        var verification = await ownership.VerifyCurrentAsync(GetCurrent, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (verification.Disposition != DcpBaseResourceOwnershipDisposition.OwnershipVerifiedServiceReadinessUnknown)
        {
            throw new InvalidOperationException("The current standard DCP container ownership and shared network membership could not be verified.");
        }

        if (!notifications.TryGetCurrentState(cm4Resource.Name, out var currentAfter) ||
            !ReferenceEquals(currentAfter.Resource, cm4Resource) ||
            currentAfter.Snapshot.State?.Text != "Running")
        {
            throw new InvalidOperationException("The CM4 resource changed while its current feedback address was being verified.");
        }

        var after = GetCurrentCm4Candidate(registry, cm4Resource);
        if (before is null || after is null ||
            before.ResourceId != after.ResourceId ||
            before.ContainerId != after.ContainerId ||
            before.Generation != after.Generation ||
            !IsCurrentCandidate(after, currentAfter, registry, GetCurrent, requireOwnershipProof: true) ||
            !System.Net.IPAddress.TryParse(after.ObservedNetworkAddress, out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            throw new InvalidOperationException("The current owned CM4 IPv4 feedback address changed or is unavailable.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        context.Args.Add("--ibis-feedback-addr");
        context.Args.Add(address.ToString());
    }

    /// <summary>登録済みCM4の通知キーに対応する候補を取得します。</summary>
    private static DcpBaseResourceIdentityCandidate? GetCurrentCm4Candidate(
        DcpBaseResourceReadinessRegistry registry,
        IResource cm4Resource) =>
        registry.GetCandidates().SingleOrDefault(candidate =>
            ReferenceEquals(candidate.Resource, cm4Resource) && candidate.Role == "cm4-sim");

    /// <summary>現在通知と所有証明が同じCM4候補を示すことを確認します。</summary>
    private static bool IsCurrentCandidate(
        DcpBaseResourceIdentityCandidate? candidate,
        ResourceEvent current,
        DcpBaseResourceReadinessRegistry registry,
        Func<string, ResourceEvent?> getCurrent,
        bool requireOwnershipProof)
    {
        if (candidate is null || candidate.State != "Running" || candidate.ResourceKeyAmbiguous ||
            string.IsNullOrWhiteSpace(candidate.ResourceId) ||
            !OwnedContainerInspection.IsFullId(candidate.ContainerId) ||
            requireOwnershipProof &&
                (!candidate.IdentityVerified || !candidate.NetworkVerified || !candidate.OwnershipVerified) ||
            !ReferenceEquals(current.Resource, candidate.Resource) ||
            current.ResourceId != candidate.ResourceId || current.Snapshot.State?.Text != "Running" ||
            !RegisteredContainerEventProjection.TryProject(
                candidate.Resource, candidate.ResourceId, "cm4-sim", current, current, out var projected) ||
            projected is null || projected.ContainerId != candidate.ContainerId)
        {
            return false;
        }

        var currentById = getCurrent(candidate.ResourceId);
        return currentById is not null &&
            ReferenceEquals(currentById.Resource, candidate.Resource) &&
            currentById.ResourceId == candidate.ResourceId &&
            currentById.Snapshot.State?.Text == "Running" &&
            RegisteredContainerEventProjection.TryProject(
                candidate.Resource, candidate.ResourceId, "cm4-sim", currentById, currentById, out var latest) &&
            latest is not null && latest.ContainerId == candidate.ContainerId &&
            (!requireOwnershipProof || registry.AreOwnershipProofsCurrent([candidate]));
    }

    private static IResourceBuilder<IResourceWithWaitSupport> AsResourceBuilder<TResource>(
        IDistributedApplicationBuilder builder,
        IResourceBuilder<TResource> resource)
        where TResource : IResourceWithWaitSupport => builder.CreateResourceBuilder<IResourceWithWaitSupport>(resource.Resource);
}
