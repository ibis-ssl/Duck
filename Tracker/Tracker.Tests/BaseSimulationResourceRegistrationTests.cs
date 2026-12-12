using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using System.Text.Json;
using Duck.Testing.AppHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;

namespace Tracker.Tests;

/// <summary>AppHost の標準・比較・試合モードで登録するシミュレーションリソースと、起動・再起動・準備判定の契約を検証します。</summary>
public sealed class BaseSimulationResourceRegistrationTests
{
    private static IResourceBuilder<IResourceWithWaitSupport> AddDuck(IDistributedApplicationBuilder builder) =>
        builder.CreateResourceBuilder<IResourceWithWaitSupport>(
            builder.AddContainer("duck", "mcr.microsoft.com/dotnet/aspnet").Resource);

    /// <summary>標準構成では、可視化グラフ用の Crane 宛先が既存の CM4 オーバーレイから設定され、明示設定との競合を拒否することを確認します。</summary>
    [Fact]
    public void StandardVisibilityGraphUsesTheExistingCm4CraneTargetOverlayByDefault()
    {
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-crane-target-default-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        File.WriteAllText(Path.Combine(fixtureRoot, "crane-launch-overlay"), "fixture-only");

        try
        {
            var settings = CraneTargetAddressSettings.FromConfiguration(
                new ConfigurationBuilder().Build(),
                "visibility_graph",
                fixtureRoot,
                useStandardBase: true);

            Assert.NotNull(settings);
            Assert.Equal("cm4-sim", settings!.TargetAddress);
            Assert.Equal("cm4-sim", settings.ExpectedResourceName);

            Assert.Null(CraneTargetAddressSettings.FromConfiguration(
                new ConfigurationBuilder().Build(), "visibility_graph", fixtureRoot));

            var explicitConfiguration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [CraneTargetAddressSettings.ConfigurationKey] = "127.0.0.1",
                })
                .Build();
            var exception = Assert.Throws<InvalidOperationException>(() =>
                CraneTargetAddressSettings.FromConfiguration(
                    explicitConfiguration, "visibility_graph", fixtureRoot, useStandardBase: true));
            Assert.Contains(CraneTargetAddressSettings.ConfigurationKey, exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixtureRoot, recursive: true);
        }
    }

    /// <summary>Compose 構成では、旧 Crane オーバーレイがなくても起動設定を作成できることを確認します。</summary>
    [Fact]
    public void ComposeHostProfileDoesNotRequireTheLegacyCraneOverlay()
    {
        var missingOutputDirectory = Path.Combine(Path.GetTempPath(), $"duck-compose-crane-no-overlay-{Guid.NewGuid():N}");
        var settings = CraneTargetAddressSettings.FromConfiguration(
            new ConfigurationBuilder().Build(),
            "visibility_graph",
            missingOutputDirectory,
            useStandardBase: true,
            useComposeProfile: true);

        Assert.Null(settings);
        Assert.False(Directory.Exists(missingOutputDirectory));
    }

    /// <summary>match mode の packet adapter が、従来の RVO2 planner を使う場合に CM4 を宛先とすることを確認します。</summary>
    [Fact]
    public void MatchModePacketAdapterTargetsCm4WithThePreviousRvo2Planner()
    {
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-crane-target-match-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        File.WriteAllText(Path.Combine(fixtureRoot, "crane-launch-overlay"), "fixture-only");

        try
        {
            var settings = CraneTargetAddressSettings.FromConfiguration(
                new ConfigurationBuilder().Build(),
                "rvo2",
                fixtureRoot,
                useStandardBase: true,
                useMode4PacketAdapter: true);

            Assert.NotNull(settings);
            Assert.Equal("cm4-sim", settings!.TargetAddress);
            Assert.Equal("cm4-sim", settings.ExpectedResourceName);
        }
        finally
        {
            Directory.Delete(fixtureRoot, recursive: true);
        }
    }

    /// <summary>CM4 起動前に再起動ガードが登録され、早期の再起動要求を制御することを確認します。</summary>
    /// <returns>非同期試験の完了を表します。</returns>
    [Fact]
    public async Task StandardCm4RestartIsGuardedBeforeCm4Starts()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-base-cm4-restart-before-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        File.WriteAllText(Path.Combine(fixtureRoot, BaseSimulationResourceRegistration.Cm4TransportHelperAssetName), "fixture-only");
        var restartCalls = 0;
        var simulatorRestartCalls = 0;

        try
        {
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346", "a52b6bd", "2020B", "None", "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "visibility_graph",
                    "base-cm4-restart-before-start-test", "crane", "yellow", Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true, DuckRunId: "run-base-cm4-restart-before-start-test",
                    CraneTargetAddressSettings: null, CraneDiagnosticsPath: null,
                    DockerContextName: null, ExpectedEngineId: null, DockerExecutable: "docker.exe"),
                _ => AddDuck(builder),
                _ => { },
                appHostAssetRoot: fixtureRoot);
            var cm4 = resources.Cm4Simulator!.Resource;
            cm4.Annotations.Add(new ResourceCommandAnnotation(
                KnownResourceCommands.RestartCommand,
                "Restart CM4",
                _ => ResourceCommandState.Enabled,
                _ =>
                {
                    Interlocked.Increment(ref restartCalls);
                    return Task.FromResult(new ExecuteCommandResult { Success = true });
                },
                "Restart the CM4 simulator",
                arguments: null,
                confirmationMessage: null,
                iconName: "ArrowCounterclockwise",
                iconVariant: IconVariant.Regular,
                isHighlighted: false));
            var simulator = resources.Simulator.Resource;
            simulator.Annotations.Add(new ResourceCommandAnnotation(
                KnownResourceCommands.RestartCommand,
                "Restart simulator",
                _ => ResourceCommandState.Enabled,
                _ =>
                {
                    Interlocked.Increment(ref simulatorRestartCalls);
                    return Task.FromResult(new ExecuteCommandResult { Success = true });
                },
                "Restart the simulator",
                arguments: null,
                confirmationMessage: null,
                iconName: "ArrowCounterclockwise",
                iconVariant: IconVariant.Regular,
                isHighlighted: false));

            await using var application = builder.Build();
            var eventing = application.Services.GetRequiredService<IDistributedApplicationEventing>();
            await eventing.PublishAsync(
                new BeforeResourceStartedEvent(cm4, application.Services),
                EventDispatchBehavior.BlockingSequential,
                CancellationToken.None);

            var result = await application.Services.GetRequiredService<ResourceCommandService>()
                .ExecuteCommandAsync(cm4, KnownResourceCommands.RestartCommand, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(0, restartCalls);
            Assert.Equal(0, simulatorRestartCalls);
        }
        finally
        {
            if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, recursive: true);
        }
    }

    /// <summary>選択した Simulator の起動より前に CM4 の再起動ガードが登録されることを確認します。</summary>
    /// <returns>非同期試験の完了を表します。</returns>
    [Fact]
    public async Task StandardCm4RestartGuardIsInstalledBeforeSelectedSimulatorStarts()
    {
        var builder = CreateBeforeStartEventTestBuilder();
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-base-restart-before-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        var restartCalls = 0;

        try
        {
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346", "a52b6bd", "2020B", "None", "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "visibility_graph",
                    "base-restart-before-start-test", "crane", "yellow", Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true, DuckRunId: "run-base-restart-before-start-test",
                    CraneTargetAddressSettings: null, CraneDiagnosticsPath: null,
                    DockerContextName: null, ExpectedEngineId: null, DockerExecutable: "docker.exe"),
                _ => AddDuck(builder),
                _ => { },
                appHostAssetRoot: fixtureRoot);

            var simulator = resources.Simulator.Resource;
            simulator.Annotations.Add(new ResourceCommandAnnotation(
                KnownResourceCommands.RestartCommand,
                "Restart simulator",
                _ => ResourceCommandState.Enabled,
                _ =>
                {
                    Interlocked.Increment(ref restartCalls);
                    return Task.FromResult(new ExecuteCommandResult { Success = true });
                },
                "Restart the simulator",
                arguments: null,
                confirmationMessage: null,
                iconName: "ArrowCounterclockwise",
                iconVariant: IconVariant.Regular,
                isHighlighted: false));

            await using var application = builder.Build();
            var eventing = application.Services.GetRequiredService<IDistributedApplicationEventing>();
            var preflightFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => eventing.PublishAsync(
                new BeforeStartEvent(application.Services, application.Services.GetRequiredService<DistributedApplicationModel>()),
                EventDispatchBehavior.BlockingSequential,
                CancellationToken.None));
            Assert.Contains("CM4 transport helper is missing", preflightFailure.Message, StringComparison.Ordinal);

            await eventing.PublishAsync(
                new BeforeResourceStartedEvent(simulator, application.Services),
                EventDispatchBehavior.BlockingSequential,
                CancellationToken.None);

            var missingHelper = await Assert.ThrowsAsync<InvalidOperationException>(() => eventing.PublishAsync(
                new BeforeResourceStartedEvent(resources.Cm4Simulator!.Resource, application.Services),
                EventDispatchBehavior.BlockingSequential,
                CancellationToken.None));
            Assert.Contains("CM4 transport helper is missing", missingHelper.Message, StringComparison.Ordinal);

            var result = await application.Services.GetRequiredService<ResourceCommandService>()
                .ExecuteCommandAsync(simulator, KnownResourceCommands.RestartCommand, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(0, restartCalls);
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }

    /// <summary>CM4 を使わない構成では、補助ファイルがなくても起動前イベントが完了することを確認します。</summary>
    [Theory]
    [InlineData("rvo2", true)]
    [InlineData("visibility_graph", false)]
    public async Task BeforeStartWithoutCm4DoesNotRequireTransportHelper(string planner, bool includeCm4)
    {
        var builder = CreateBeforeStartEventTestBuilder();
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-no-cm4-preflight-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        try
        {
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346", "a52b6bd", "2020B", "None", "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", planner,
                    "no-cm4-preflight-test", "crane", "yellow", Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true, DuckRunId: "run-no-cm4-preflight-test",
                    CraneTargetAddressSettings: null, CraneDiagnosticsPath: null,
                    DockerContextName: null, ExpectedEngineId: null, DockerExecutable: "docker.exe",
                    IncludeCm4Simulator: includeCm4),
                _ => AddDuck(builder),
                _ => { },
                appHostAssetRoot: fixtureRoot);
            Assert.Null(resources.Cm4Simulator);
            Assert.False(File.Exists(Path.Combine(fixtureRoot, BaseSimulationResourceRegistration.Cm4TransportHelperAssetName)));
            await using var application = builder.Build();
            await application.Services.GetRequiredService<IDistributedApplicationEventing>().PublishAsync(
                new BeforeStartEvent(application.Services, application.Services.GetRequiredService<DistributedApplicationModel>()),
                EventDispatchBehavior.BlockingSequential,
                CancellationToken.None);
        }
        finally { Directory.Delete(fixtureRoot, recursive: true); }
    }

    private static IDistributedApplicationBuilder CreateBeforeStartEventTestBuilder()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        // Aspire 13.5.4 resolves DCP options during BeforeStartEvent dispatch even
        // when the test does not start the host. Supply test-only placeholder
        // paths; these tests publish the event, never call StartAsync or Run.
        var unusedPath = Path.Combine(Path.GetTempPath(), "duck-event-only-unused");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DcpPublisher:CliPath"] = Path.Combine(unusedPath, "dcp"),
            ["DcpPublisher:DashboardPath"] = Path.Combine(unusedPath, "dashboard"),
        });
        return builder;
    }

    /// <summary>リソース作成後の CM4／Simulator 再起動要求がガード経由で処理されることを確認します。</summary>
    /// <returns>非同期試験の完了を表します。</returns>
    [Fact]
    public async Task StandardCm4SimulatorRestartIsInterceptedAfterResourcesAreCreated()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-base-restart-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        var restartCalls = 0;

        try
        {
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346", "a52b6bd", "2020B", "None", "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "visibility_graph",
                    "base-restart-guard-test", "crane", "yellow", Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true, DuckRunId: "run-base-restart-guard-test",
                    CraneTargetAddressSettings: null, CraneDiagnosticsPath: null,
                    DockerContextName: null, ExpectedEngineId: null, DockerExecutable: "docker.exe"),
                _ => AddDuck(builder),
                _ => { });

            var simulator = resources.Simulator.Resource;
            simulator.Annotations.Add(new ResourceCommandAnnotation(
                KnownResourceCommands.RestartCommand,
                "Restart simulator",
                _ => ResourceCommandState.Enabled,
                _ =>
                {
                    Interlocked.Increment(ref restartCalls);
                    return Task.FromResult(new ExecuteCommandResult { Success = true });
                },
                "Restart the simulator",
                arguments: null,
                confirmationMessage: null,
                iconName: "ArrowCounterclockwise",
                iconVariant: IconVariant.Regular,
                isHighlighted: false));
            var originalCommand = Assert.Single(
                simulator.Annotations.OfType<ResourceCommandAnnotation>(),
                command => command.Name == KnownResourceCommands.RestartCommand);

            await using var application = builder.Build();
            var model = application.Services.GetRequiredService<DistributedApplicationModel>();
            var eventing = application.Services.GetRequiredService<IDistributedApplicationEventing>();
            var createdEvent = new AfterResourcesCreatedEvent(application.Services, model);
            await eventing.PublishAsync(createdEvent, EventDispatchBehavior.BlockingSequential, CancellationToken.None);
            await eventing.PublishAsync(createdEvent, EventDispatchBehavior.BlockingSequential, CancellationToken.None);

            var guardedCommand = Assert.Single(
                simulator.Annotations.OfType<ResourceCommandAnnotation>(),
                command => command.Name == KnownResourceCommands.RestartCommand);
            Assert.NotSame(originalCommand, guardedCommand);
            Assert.Same(originalCommand.UpdateState, guardedCommand.UpdateState);
            Assert.Equal(originalCommand.DisplayName, guardedCommand.DisplayName);
            Assert.Equal(originalCommand.DisplayDescription, guardedCommand.DisplayDescription);
            Assert.Equal(originalCommand.IconName, guardedCommand.IconName);
            Assert.Equal(originalCommand.IconVariant, guardedCommand.IconVariant);
            Assert.Equal(originalCommand.Visibility, guardedCommand.Visibility);
            Assert.Null(guardedCommand.Progress);

            var result = await application.Services.GetRequiredService<ResourceCommandService>()
                .ExecuteCommandAsync(simulator, KnownResourceCommands.RestartCommand, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(0, restartCalls);
            Assert.Single(simulator.Annotations.OfType<ResourceCommandAnnotation>(),
                command => command.Name == KnownResourceCommands.RestartCommand);
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }

    /// <summary>標準構成の Crane health check が Crane サービスの consumer を使うことを確認します。</summary>
    [Fact]
    public void StandardCraneHealthRegistrationUsesTheCraneServiceConsumer()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-base-health-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);

        try
        {
            _ = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346", "a52b6bd", "2020B", "None", "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "visibility_graph",
                    "base-health-test", "crane", "yellow", Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true, DuckRunId: "run-base-health-test",
                    CraneTargetAddressSettings: null, CraneDiagnosticsPath: null,
                    DockerContextName: null, ExpectedEngineId: null, DockerExecutable: "docker.exe"),
                _ => AddDuck(builder),
                _ => { });

            using var services = builder.Services.BuildServiceProvider();
            var registration = Assert.Single(
                services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
                item => item.Name == "dcp-crane-service-ready");
            var healthCheck = registration.Factory(services);

            var dcpHealthCheck = Assert.IsType<DcpBaseResourceReadinessHealthCheck>(healthCheck);
            Assert.NotNull(dcpHealthCheck.CraneReadinessProbe);
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }

    /// <summary>Game Controller の health check が Control API endpoint の利用可能性を要求することを確認します。</summary>
    /// <returns>非同期試験の完了を表します。</returns>
    [Fact]
    public async Task StandardGameControllerHealthRequiresItsControlApiEndpoint()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-base-gc-health-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        Uri? probedEndpoint = null;
        IResource? registeredGameController = null;
        var apiReachable = false;
        var endpointResolutions = 0;
        var apiCalls = 0;
        var cancelOnProbe = false;
        var delayPastBudget = false;
        CancellationTokenSource? callerCancellation = null;

        try
        {
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346", "a52b6bd", "2020B", "None", "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "visibility_graph",
                    "base-gc-health-test", "crane", "yellow", Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true, DuckRunId: "run-base-gc-health-test",
                    CraneTargetAddressSettings: null, CraneDiagnosticsPath: null,
                    DockerContextName: null, ExpectedEngineId: null, DockerExecutable: "docker.exe"),
                _ => AddDuck(builder),
                _ => { },
                gameControllerControlEndpointResolver: (endpoint, _) =>
                {
                    endpointResolutions++;
                    Assert.Equal("game-controller-control", endpoint.EndpointName);
                    Assert.Same(registeredGameController, endpoint.Resource);
                    return Task.FromResult(new Uri("http://127.0.0.1:49123/", UriKind.Absolute));
                },
                gameControllerControlApiProbe: async (endpoint, _) =>
                {
                    apiCalls++;
                    probedEndpoint = endpoint;
                    if (cancelOnProbe)
                    {
                        callerCancellation!.Cancel();
                        return true;
                    }
                    if (delayPastBudget)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(2100), CancellationToken.None);
                        return true;
                    }
                    return apiReachable;
                });

            registeredGameController = resources.GameController.Resource;
            using var services = builder.Services.BuildServiceProvider();
            var registry = services.GetRequiredService<DcpBaseResourceReadinessRegistry>();
            var gameController = resources.GameController.Resource;
            var endpointAnnotation = Assert.Single(
                gameController.Annotations.OfType<EndpointAnnotation>(),
                endpoint => endpoint.Name == "game-controller-control");
            Assert.Null(endpointAnnotation.Port);
            Assert.Equal("127.0.0.1", endpointAnnotation.TargetHost);
            registry.ObserveCurrent(new("gc-runtime-key", "game-controller", new string('a', 64)), "Running");
            var candidate = Assert.Single(registry.GetCandidates(), item => ReferenceEquals(item.Resource, gameController));
            var registration = Assert.Single(
                services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
                item => item.Name == "dcp-game-controller-service-ready");
            var healthCheck = registration.Factory(services);

            var missingOwnership = await healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                CancellationToken.None);
            Assert.Equal(HealthStatus.Unhealthy, missingOwnership.Status);
            Assert.Equal(0, endpointResolutions);
            Assert.Equal(0, apiCalls);

            Assert.True(registry.TryMarkIdentityVerified(
                [new DcpBaseResourceOwnershipProof(
                    gameController, candidate.ResourceId, candidate.ContainerId!, candidate.Generation,
                    "expected-engine", "aspire-default-network")],
                sharedStandardDcpNetworkVerified: true));
            var result = await healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                CancellationToken.None);

            Assert.Equal(HealthStatus.Unhealthy, result.Status);
            Assert.Contains("control API", result.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("ws://127.0.0.1:49123/api/control", probedEndpoint?.AbsoluteUri);
            Assert.False(registry.Get(gameController)!.IsReady);

            apiReachable = true;
            var connected = await healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                CancellationToken.None);
            Assert.Equal(HealthStatus.Healthy, connected.Status);
            Assert.True(registry.Get(gameController)!.IsReady);

            apiReachable = false;
            var disconnected = await healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                CancellationToken.None);
            Assert.Equal(HealthStatus.Unhealthy, disconnected.Status);
            Assert.False(registry.Get(gameController)!.IsReady);

            callerCancellation = new CancellationTokenSource();
            cancelOnProbe = true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                callerCancellation.Token));
            Assert.False(registry.Get(gameController)!.IsReady);

            cancelOnProbe = false;
            delayPastBudget = true;
            var lateSuccess = await healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                CancellationToken.None);
            Assert.Equal(HealthStatus.Unhealthy, lateSuccess.Status);
            Assert.False(registry.Get(gameController)!.IsReady);
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }

    /// <summary>Game Controller の readiness が現在所有する世代に限って成立し、古い世代の状態を使わないことを確認します。</summary>
    /// <returns>非同期試験の完了を表します。</returns>
    [Fact]
    public async Task StandardGameControllerHealthOnlyReadiesTheCurrentOwnedGeneration()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-base-gc-current-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        DcpBaseResourceReadinessRegistry? registry = null;
        IResource? gameController = null;
        var apiCalls = 0;
        var cancelDuringResolve = false;
        var delayDuringResolve = false;
        var replaceCandidateDuringResolve = false;
        CancellationTokenSource? resolverCancellation = null;

        try
        {
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346", "a52b6bd", "2020B", "None", "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "visibility_graph",
                    "base-gc-current-test", "crane", "yellow", Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true, DuckRunId: "run-base-gc-current-test",
                    CraneTargetAddressSettings: null, CraneDiagnosticsPath: null,
                    DockerContextName: null, ExpectedEngineId: null, DockerExecutable: "docker.exe"),
                _ => AddDuck(builder),
                _ => { },
                gameControllerControlEndpointResolver: async (endpoint, _) =>
                {
                    Assert.Equal("game-controller-control", endpoint.EndpointName);
                    Assert.Same(gameController, endpoint.Resource);
                    if (cancelDuringResolve)
                    {
                        resolverCancellation!.Cancel();
                    }
                    if (delayDuringResolve)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(2100), CancellationToken.None);
                    }
                    if (replaceCandidateDuringResolve)
                    {
                        registry!.ObserveUnavailable(gameController!, "gc-runtime-key", "Stopped");
                        registry.ObserveCurrent(new("gc-next-key", "game-controller", new string('b', 64)), "Running");
                    }
                    return new Uri("http://127.0.0.1:49124/", UriKind.Absolute);
                },
                gameControllerControlApiProbe: (_, _) =>
                {
                    apiCalls++;
                    return Task.FromResult(true);
                });

            using var services = builder.Services.BuildServiceProvider();
            registry = services.GetRequiredService<DcpBaseResourceReadinessRegistry>();
            gameController = resources.GameController.Resource;
            var endpointAnnotation = Assert.Single(
                gameController.Annotations.OfType<EndpointAnnotation>(),
                endpoint => endpoint.Name == "game-controller-control");
            Assert.Null(endpointAnnotation.Port);
            registry.ObserveCurrent(new("gc-runtime-key", "game-controller", new string('a', 64)), "Running");
            var candidate = Assert.Single(registry.GetCandidates(), item => ReferenceEquals(item.Resource, gameController));
            Assert.True(registry.TryMarkIdentityVerified(
                [new DcpBaseResourceOwnershipProof(
                    gameController, candidate.ResourceId, candidate.ContainerId!, candidate.Generation,
                    "expected-engine", "aspire-default-network")],
                sharedStandardDcpNetworkVerified: true));
            var registration = Assert.Single(
                services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
                item => item.Name == "dcp-game-controller-service-ready");

            var healthCheck = registration.Factory(services);
            using var resolverCancellationSource = new CancellationTokenSource();
            resolverCancellation = resolverCancellationSource;
            cancelDuringResolve = true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                resolverCancellationSource.Token));
            Assert.Equal(0, apiCalls);
            Assert.False(registry.Get(gameController)!.IsReady);

            cancelDuringResolve = false;
            delayDuringResolve = true;
            var resolverTimedOut = await healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                CancellationToken.None);
            Assert.Equal(HealthStatus.Unhealthy, resolverTimedOut.Status);
            Assert.Equal(0, apiCalls);
            Assert.False(registry.Get(gameController)!.IsReady);

            delayDuringResolve = false;
            replaceCandidateDuringResolve = true;
            var result = await healthCheck.CheckHealthAsync(
                new HealthCheckContext { Registration = registration },
                CancellationToken.None);

            Assert.Equal(HealthStatus.Unhealthy, result.Status);
            var snapshot = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(gameController));
            Assert.Equal("gc-next-key", snapshot.ResourceId);
            Assert.Equal(new string('b', 64), snapshot.ContainerId);
            Assert.Equal(0, apiCalls);
            Assert.False(snapshot.IsReady);
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }

    /// <summary>選択したシミュレーションサービスが DCP 所有のコンテナリソースとして登録されることを確認します。</summary>
    /// <returns>非同期試験の完了を表します。</returns>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task BaseRegistrationUsesDcpOwnedContainerResourcesForTheSelectedSimulationServices(bool windowsCompose, bool unifiedTigers, bool blueAi)
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-base-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        var matchFixtureRoot = Path.Combine(fixtureRoot, "Fixtures", "match");
        Directory.CreateDirectory(matchFixtureRoot);
        foreach (var source in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "match")))
            File.Copy(source, Path.Combine(matchFixtureRoot, Path.GetFileName(source)));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "simulation_protocol_windows_tracker.xml"),
            Path.Combine(fixtureRoot, "Fixtures", "simulation_protocol_windows_tracker.xml"));
        File.WriteAllText(Path.Combine(fixtureRoot, BaseSimulationResourceRegistration.Cm4TransportHelperAssetName), "fixture-only");
        File.WriteAllText(Path.Combine(fixtureRoot, "crane-launch-overlay"), "fixture-only");
        var craneTargetSettings = CraneTargetAddressSettings.FromConfiguration(
            new ConfigurationBuilder().Build(), "visibility_graph", fixtureRoot, useStandardBase: true);

        try
        {
            var compose = windowsCompose ? new ComposeSimulationStack("duck-base-test", Path.Combine(fixtureRoot, "compose.yaml"), "docker") : null;
            var mounts = windowsCompose ? WindowsDevelopmentMatchInputs.PrepareFixture(fixtureRoot, matchFixtureRoot, "crane",
                reverseInitialSides: unifiedTigers) : null;
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346",
                    "a52b6bd",
                    "2020B",
                    "None",
                    "yellow",
                    windowsCompose ? FixedMatchDocker.ResolveWindowsMatchCraneTag(null) : FixedMatchDocker.CraneTag,
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a",
                    "visibility_graph",
                    "base-test-" + Guid.NewGuid().ToString("N"),
                    "crane",
                    "yellow",
                    Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true,
                    DuckRunId: "run-base-test",
                    CraneTargetAddressSettings: craneTargetSettings,
                    CraneDiagnosticsPath: null,
                    DockerContextName: null,
                    ExpectedEngineId: null,
                    DockerExecutable: "docker.exe",
                    MatchMode: !windowsCompose,
                    ComposeStack: compose,
                    WindowsMatchGameControllerMounts: mounts,
                    WindowsMatchLegacyFeedback: true, WindowsMatchUnifiedTigers: unifiedTigers,
                    WindowsMatchBlueAiEnabled: blueAi),
                _ => AddDuck(builder),
                _ => { },
                appHostAssetRoot: fixtureRoot);

            if (compose is not null)
            {
                if (unifiedTigers)
                    WindowsDevelopmentMatchInputs.AddPassiveTrackers(compose, builder, AppContext.BaseDirectory,
                        recordErForceRefereeEvents: true, useMatchTigersTracker: true);
                var services = compose.Services.ToDictionary(service => service.ServiceName);
                foreach (var role in new[] { "simulator", "cm4-sim", "crane", "game-controller", "tigers-blue", "autoref-tigers" })
                    Assert.Contains(role, services.Keys);
                Assert.Equal("tigersmannheim/sumatra:latest", services["tigers-blue"].Image);
                Assert.Equal("tigersmannheim/auto-referee:latest", services["autoref-tigers"].Image);
                var yaml = compose.RenderYaml();
                var craneReference = "ghcr.io/ibis-ssl/crane:scenario-develop";
                Assert.Equal(craneReference, services["crane"].Image);
                Assert.Contains(craneReference, yaml);
                Assert.Contains(Launcher.BuildWindowsMatchPullCommands(Launcher.Options.Parse(["--play-match"])),
                    command => command.SequenceEqual(new[] { "pull", "--platform", "linux/amd64", craneReference }));
                Assert.Equal(blueAi, services["tigers-blue"].Command.Contains("--aiBlue"));
                Assert.Contains("--active", yaml);
                var blueTrackerMount = Assert.Single(services["tigers-blue"].Mounts,
                    mount => mount.Target == "/Sumatra/config/moduli/simulation_protocol.xml");
                Assert.True(blueTrackerMount.ReadOnly);
                Assert.Equal(Path.Combine(fixtureRoot, "simulation_protocol_tigers.xml"), blueTrackerMount.Source);
                var trackerModuleId = "edu.tigers.sumatra.wp.exporter.VisionTrackerSender";
                var blueExporter = System.Xml.Linq.XDocument.Load(blueTrackerMount.Source).Root!.Elements("module")
                    .Single(module => (string?)module.Attribute("id") == trackerModuleId).Element("properties")!;
                Assert.Equal("224.5.23.2", blueExporter.Element("address")!.Value);
                Assert.Equal(unifiedTigers ? "11011" : "10011", blueExporter.Element("port")!.Value);
                if (unifiedTigers)
                {
                    Assert.Single(services.Values, service => service.Image == FixedMatchDocker.TigersTrackerReference);
                    Assert.DoesNotContain("tracker-tigers", services.Keys);
                    Assert.Contains("tracker-erforce", services.Keys);
                    var ids = System.Xml.Linq.XDocument.Load(blueTrackerMount.Source).Root!.Elements("module")
                        .Select(module => ((string)module.Attribute("id")!).Split('.')[^1]).Order(StringComparer.Ordinal);
                    if (!blueAi)
                        Assert.Equal(new[] { "ACam", "AReferee", "ATimer", "AVisionFilter", "AWorldPredictor",
                            "BotParamsManager", "GeometryUpdater", "VisionTrackerSender" }, ids);
                    var userConfig = System.Xml.Linq.XDocument.Load(Path.Combine(fixtureRoot, "sumatra-user.xml")).Root!;
                    Assert.Equal("true", (string?)userConfig.Element("controlBlueTeam"));
                    Assert.Equal("false", (string?)userConfig.Element("controlYellowTeam"));
                    Assert.Null(userConfig.Element("staticHostname"));
                }
                var originalExporter = System.Xml.Linq.XDocument.Load(
                    Path.Combine(matchFixtureRoot, "simulation_protocol_tigers.xml")).Root!.Elements("module")
                    .Single(module => (string?)module.Attribute("id") == trackerModuleId).Element("properties")!;
                Assert.Equal("11010", originalExporter.Element("port")!.Value);
                var autoRefCommand = services["autoref-tigers"].Command;
                Assert.Contains(autoRefCommand.Zip(autoRefCommand.Skip(1)),
                    pair => pair == ("--trackerAddress", "224.5.23.2:10010"));
                var stateMount = Assert.Single(services["game-controller"].Mounts,
                    mount => mount.Target == "/tmp/state-store.json.stream");
                using var state = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(stateMount.Source));
                var teams = state.RootElement.GetProperty("state").GetProperty("teamState");
                var blueOwnPositive = teams.GetProperty("BLUE").GetProperty("onPositiveHalf").GetBoolean();
                var yellowOwnPositive = teams.GetProperty("YELLOW").GetProperty("onPositiveHalf").GetBoolean();
                Assert.Equal(unifiedTigers, blueOwnPositive);
                Assert.Equal(!unifiedTigers, yellowOwnPositive);
                if (unifiedTigers)
                {
                    // The GC broadcasts BLUE's own half; the opposing goal is on the other half.
                    var initialReferee = new Referee { BlueTeamOnPositiveHalf = blueOwnPositive };
                    Assert.Equal(-1, initialReferee.BlueTeamOnPositiveHalf ? -1 : 1); // Blue TIGERs
                    Assert.Equal(1, !initialReferee.BlueTeamOnPositiveHalf ? -1 : 1); // Yellow Crane
                    var transport = new ComposeMatchUdp((_, _) => throw new InvalidOperationException(), ballOnlyKickoff: true);
                    var setup = SimulatorCommand.Parser.ParseFrom(transport.CreateKickoffSetupCommand(blueOwnPositive));
                    Assert.Empty(setup.Control.TeleportRobot);
                }
                var gcCommand = services["game-controller"].Command;
                Assert.Contains(gcCommand.Zip(gcCommand.Skip(1)),
                    pair => pair == ("-trackerAddress", "224.5.23.2:11010"));
                Assert.Contains("/Sumatra/config/moduli/simulation_protocol.xml", yaml);
                Assert.Contains("/config/moduli/autoreferee.xml", yaml);
                Assert.Contains("224.5.23.2:11010", yaml);
                Assert.Contains("feedback_format:=legacy", yaml);
                Assert.Contains("--feedback-relay-port-base", yaml);
                Assert.Contains("50800", yaml);
                if (!unifiedTigers)
                    Assert.Contains("<staticHostname>127.0.0.1</staticHostname>", File.ReadAllText(Path.Combine(fixtureRoot, "sumatra-user.xml")));
                foreach (var role in new[] { "tigers-blue", "autoref-tigers" })
                {
                    Assert.True(services[role].SharesOwnerNamespace);
                    Assert.Contains("simulator", services[role].DependsOn);
                    Assert.Contains("game-controller", services[role].DependsOn);
                }
                return;
            }

            Assert.IsType<ContainerResource>(resources.Simulator.Resource);
            Assert.IsType<ContainerResource>(resources.GameController.Resource);
            Assert.IsType<ContainerResource>(resources.Cm4Simulator!.Resource);
            Assert.IsType<ContainerResource>(resources.Crane.Resource);
            var cm4HelperMount = Assert.Single(
                resources.Cm4Simulator.Resource.Annotations.OfType<ContainerMountAnnotation>());
            Assert.Equal(
                Path.Combine(fixtureRoot, BaseSimulationResourceRegistration.Cm4TransportHelperAssetName),
                cm4HelperMount.Source);
            Assert.Equal(BaseSimulationResourceRegistration.Cm4TransportHelperContainerPath, cm4HelperMount.Target);
            Assert.True(cm4HelperMount.IsReadOnly);
            Assert.Contains(
                resources.Simulator.Resource.Annotations.OfType<ResourceCommandAnnotation>(),
                command => command.Name == "reconfigure-cm4-transport");
            Assert.Contains(builder.Services, descriptor => descriptor.ServiceType == typeof(DcpBaseResourceReadinessRegistry));
            Assert.Contains(builder.Services, descriptor => descriptor.ServiceType == typeof(DcpBaseResourceReadinessEventConsumer));
            Assert.Contains(builder.Services, descriptor => descriptor.ServiceType == typeof(IHostedService));
            Assert.Contains(builder.Services, descriptor =>
                descriptor.ServiceType == typeof(DcpBaseResourceOwnershipEventConsumer));
            Assert.Contains(builder.Services, descriptor =>
                descriptor.ServiceType == typeof(IOwnedCm4SimulatorReconfigurationAdapter));
            Assert.Contains(builder.Services, descriptor =>
                descriptor.ServiceType == typeof(OwnedCm4SimulatorReconfigurationCoordinator));
            using (var serviceProvider = builder.Services.BuildServiceProvider())
            {
                Assert.NotNull(serviceProvider.GetRequiredService<OwnedCm4SimulatorReconfigurationCoordinator>());
            }
            var resourcesByRole = new Dictionary<string, ContainerResource>(StringComparer.Ordinal)
            {
                ["simulator"] = Assert.IsType<ContainerResource>(resources.Simulator.Resource),
                ["game-controller"] = Assert.IsType<ContainerResource>(resources.GameController.Resource),
                ["cm4-sim"] = Assert.IsType<ContainerResource>(resources.Cm4Simulator.Resource),
                ["crane"] = Assert.IsType<ContainerResource>(resources.Crane.Resource),
            };
            string? sharedRunLabel = null;
            foreach (var (role, resource) in resourcesByRole)
            {
                Assert.Contains(resource.Annotations.OfType<HealthCheckAnnotation>(),
                    annotation => annotation.Key == $"dcp-{role}-service-ready");
                Assert.Contains(resource.Annotations.OfType<ContainerRuntimeArgsCallbackAnnotation>(),
                    annotation => annotation.Callback is not null);
                var runtimeArguments = await GetRuntimeArgumentsAsync(resource);
                Assert.DoesNotContain("--network", runtimeArguments);
                Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}={role}", runtimeArguments);
                var runLabel = Assert.Single(runtimeArguments, argument =>
                    argument.StartsWith($"{ContainerIdentityExecHandoff.RunIdLabel}=", StringComparison.Ordinal));
                sharedRunLabel ??= runLabel;
                Assert.Equal(sharedRunLabel, runLabel);
            }

            Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli", resourcesByRole["simulator"].Annotations.OfType<ContainerImageAnnotation>().Single().Image);
            var simulatorImage = Assert.Single(resourcesByRole["simulator"].Annotations.OfType<ContainerImageAnnotation>());
            Assert.Null(simulatorImage.Tag);
            Assert.NotNull(simulatorImage.SHA256);
            Assert.Equal(
                ["tini", "--", "./bin/simulator-cli", "-g", "2020B", "--realism", "None", "--ibis-port", "12346", "--ibis-team-color", "yellow"],
                await GetArgumentsAsync(resourcesByRole["simulator"], callbackLimit: 1));
            Assert.Equal(
                ["-visionAddress", "224.5.23.2:10020", "-trackerAddress", "224.5.23.2:11010", "-publishAddress", "224.5.23.1:11003", "-address", ":8082"],
                await GetArgumentsAsync(resourcesByRole["game-controller"]));
            var cm4Arguments = await GetArgumentsAsync(resourcesByRole["cm4-sim"]);
            Assert.Contains("--robot-ids", cm4Arguments);
            Assert.Equal("50100", cm4Arguments[Array.IndexOf(cm4Arguments, "--feedback-port-base") + 1]);
            Assert.DoesNotContain("--feedback-relay-port-base", cm4Arguments);
            Assert.Equal("0.0.0.0", cm4Arguments[Array.IndexOf(cm4Arguments, "--multicast-if") + 1]);
            var multicastInterfaceIndex = Array.IndexOf(cm4Arguments, "--multicast-if");
            Assert.True(multicastInterfaceIndex >= 0 && multicastInterfaceIndex + 1 < cm4Arguments.Length);
            Assert.Equal("0.0.0.0", cm4Arguments[multicastInterfaceIndex + 1]);
            var craneArguments = await GetArgumentsAsync(resourcesByRole["crane"]);
            Assert.Contains("bash", craneArguments);
            Assert.DoesNotContain("feedback_format:=legacy", craneArguments[^1], StringComparison.Ordinal);
            Assert.Contains("/duck/crane-launch-overlay", craneArguments[^1], StringComparison.Ordinal);
            var craneImage = Assert.Single(resourcesByRole["crane"].Annotations.OfType<ContainerImageAnnotation>());
            Assert.Equal("ghcr.io/ibis-ssl/crane", craneImage.Image);
            Assert.Null(craneImage.Tag);
            Assert.NotNull(craneImage.SHA256);
            var craneMount = Assert.Single(resources.Crane.Resource.Annotations.OfType<ContainerMountAnnotation>());
            Assert.Equal(craneTargetSettings!.ScriptSource, craneMount.Source);
            Assert.Equal(CraneTargetAddressSettings.ScriptMountTarget, craneMount.Target);
            Assert.True(craneMount.IsReadOnly);
            var craneEnvironment = await GetResourceEnvironmentAsync(Assert.IsAssignableFrom<IResourceWithEnvironment>(resources.Crane.Resource));
            Assert.Equal("cm4-sim", craneEnvironment[CraneTargetAddressSettings.TargetAddressEnvironmentKey]);
            Assert.Equal("cm4-sim", craneEnvironment[CraneTargetAddressSettings.ExpectedResourceEnvironmentKey]);
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }

    /// <summary>標準 Simulator が CM4 の後に起動し、所有確認済みの現在の CM4 アドレスを使うことを確認します。</summary>
    /// <returns>非同期試験の完了を表します。</returns>
    [Fact]
    public async Task StandardSimulatorStartsAfterCm4AndUsesItsCurrentOwnedAddress()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-base-simulator-cm4-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        const string runId = "run-base-simulator-cm4-target";
        const string stackId = "base-simulator-cm4-target";
        const string engineId = "expected-engine";
        const string networkName = "aspire-default-network";
        const string cm4Address = "172.28.0.44";
        var containerId = new string('a', 64);
        var failures = new List<string>();
        var runner = new DcpBaseResourceOwnershipEventConsumerTests.FakeDockerStdioCommandRunner
        {
            EngineId = engineId,
        };

        try
        {
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346", "a52b6bd", "2020B", "None", "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", "visibility_graph",
                    stackId, "crane", "yellow", Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: true, DuckRunId: runId,
                    CraneTargetAddressSettings: null, CraneDiagnosticsPath: null,
                    DockerContextName: "desktop-linux", ExpectedEngineId: engineId, DockerExecutable: "docker.exe"),
                _ => AddDuck(builder),
                _ => { },
                appHostAssetRoot: fixtureRoot);

            var simulator = resources.Simulator.Resource;
            var simulatorContainer = Assert.IsType<ContainerResource>(simulator);
            var cm4 = resources.Cm4Simulator!.Resource;
            var simulatorWaits = simulator.Annotations.OfType<WaitAnnotation>().ToArray();
            if (simulatorWaits.Length != 1 || !ReferenceEquals(simulatorWaits[0].Resource, cm4) ||
                simulatorWaits[0].WaitType != WaitType.WaitUntilStarted)
            {
                failures.Add("The standard Simulator must wait for CM4 start, not CM4 health or Simulator health.");
            }
            if (cm4.Annotations.OfType<WaitAnnotation>().Any(wait => ReferenceEquals(wait.Resource, simulator)))
            {
                failures.Add("The standard CM4 must not wait for Simulator health.");
            }

            var registryDescriptor = Assert.Single(builder.Services, descriptor =>
                descriptor.ServiceType == typeof(DcpBaseResourceReadinessRegistry));
            var registry = Assert.IsType<DcpBaseResourceReadinessRegistry>(registryDescriptor.ImplementationInstance);
            builder.Services.RemoveAll<DcpBaseResourceOwnershipEventConsumer>();
            builder.Services.AddSingleton(new DcpBaseResourceOwnershipEventConsumer(
                registry, runner, "desktop-linux", engineId));

            using var application = builder.Build();
            var services = application.Services;
            var notifications = services.GetRequiredService<ResourceNotificationService>();
            await notifications.PublishUpdateAsync(cm4, "cm4-runtime-key", snapshot => snapshot with
            {
                ResourceType = "container",
                State = new ResourceStateSnapshot("Running", "fixture"),
                Properties = [new ResourcePropertySnapshot("container.id", containerId)],
            });

            runner.Inspections[containerId] = BuildOwnedInspectJson(
                containerId, "cm4-sim", runId, stackId, networkName, cm4Address);

            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    GetArgumentsAsync(simulatorContainer, services, canceled.Token));
            }
            if (runner.EngineReads != 0 || runner.InspectReads != 0)
            {
                failures.Add("A canceled Simulator argument resolution must not inspect or reuse a CM4 target.");
            }

            runner.EngineId = "different-engine";
            await Assert.ThrowsAsync<InvalidOperationException>(() => GetArgumentsAsync(simulatorContainer, services));
            if (runner.EngineReads != 1 || runner.InspectReads != 0)
            {
                failures.Add("An unowned Engine must reject the CM4 target before container inspection.");
            }
            runner.EngineId = engineId;

            var replacementId = new string('c', 64);
            runner.AfterFirstInspect = () => notifications.PublishUpdateAsync(
                cm4,
                "cm4-runtime-key",
                snapshot => snapshot with
                {
                    Properties = [new ResourcePropertySnapshot("container.id", replacementId)],
                }).GetAwaiter().GetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => GetArgumentsAsync(simulatorContainer, services));
            if (runner.InspectReads != 1)
            {
                failures.Add("The CM4 identity-change fixture must reach ownership inspection before rejecting the changed ID.");
            }

            runner.AfterFirstInspect = null;
            await notifications.PublishUpdateAsync(cm4, "cm4-runtime-key", snapshot => snapshot with
            {
                Properties = [new ResourcePropertySnapshot("container.id", containerId)],
            });

            var arguments = await GetArgumentsAsync(simulatorContainer, services);
            var feedbackAddressIndex = Array.IndexOf(arguments, "--ibis-feedback-addr");
            if (feedbackAddressIndex < 0 || feedbackAddressIndex + 1 >= arguments.Length ||
                arguments[feedbackAddressIndex + 1] != cm4Address)
            {
                failures.Add("The standard Simulator must receive the verified current CM4 bridge IPv4 address.");
            }
            if (runner.EngineReads != 3 || runner.InspectReads != 2)
            {
                failures.Add($"The argument callback must use current ownership verification once after rejected Engine and changed ID (engine={runner.EngineReads}, inspect={runner.InspectReads}).");
            }
            var cm4Candidate = registry.GetCandidates().SingleOrDefault(candidate => ReferenceEquals(candidate.Resource, cm4));
            if (cm4Candidate is not { OwnershipVerified: true } || registry.Get(cm4)?.IsReady != false)
            {
                failures.Add("Ownership verification may supply the target but must not claim CM4 service readiness.");
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }

    private static string BuildOwnedInspectJson(
        string containerId,
        string role,
        string runId,
        string stackId,
        string networkName,
        string networkAddress) =>
        JsonSerializer.Serialize(new
        {
            Id = containerId,
            State = new { Status = "running" },
            Config = new
            {
                Labels = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ContainerIdentityExecHandoff.RunIdLabel] = runId,
                    [ContainerIdentityExecHandoff.RoleLabel] = role,
                    [DockerContainerSpec.StackLabel] = stackId,
                    [DockerContainerSpec.ResourceLabel] = role,
                    [DockerContainerSpec.RunLabel] = runId,
                },
            },
            HostConfig = new { NetworkMode = networkName },
            NetworkSettings = new
            {
                Networks = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [networkName] = new { IPAddress = networkAddress, NetworkID = new string('b', 64) },
                },
            },
        });

    private static async Task<string[]> GetRuntimeArgumentsAsync(ContainerResource resource)
    {
        var values = new List<object>();
        foreach (var annotation in resource.Annotations.OfType<ContainerRuntimeArgsCallbackAnnotation>())
        {
            await annotation.Callback(new ContainerRuntimeArgsCallbackContext(values, CancellationToken.None));
        }

        return values.Select(value => Assert.IsType<string>(value)).ToArray();
    }

    private static async Task<Dictionary<string, object>> GetResourceEnvironmentAsync(IResourceWithEnvironment resource)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            resource,
            values,
            CancellationToken.None);
        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            await annotation.Callback(context);
        }

        return values;
    }

    private static async Task<string[]> GetArgumentsAsync(
        IResourceWithArgs resource,
        IServiceProvider? services = null,
        CancellationToken cancellationToken = default,
        int? callbackLimit = null)
    {
        var values = new List<object>();
        var callbacks = resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>();
        if (callbackLimit is not null)
        {
            callbacks = callbacks.Take(callbackLimit.Value);
        }

        foreach (var annotation in callbacks)
        {
            CommandLineArgsCallbackContext context;
            if (services is null)
            {
                context = new CommandLineArgsCallbackContext(values, resource, cancellationToken);
            }
            else
            {
                context = new CommandLineArgsCallbackContext(values, resource, cancellationToken)
                {
                    ExecutionContext = new DistributedApplicationExecutionContext(
                        new DistributedApplicationExecutionContextOptions(DistributedApplicationOperation.Run)
                        {
                            Services = services,
                        }),
                };
            }

            await annotation.Callback(context);
        }

        return values.Select(value => value?.ToString() ?? string.Empty).ToArray();
    }

    /// <summary>比較モードでは従来の wrapper リソースが維持されることを確認します。</summary>
    [Fact]
    public void ComparisonRegistrationRetainsTheLegacyWrapperResources()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "duck-comparison-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);

        try
        {
            var resources = BaseSimulationResourceRegistration.Add(
                builder,
                new BaseSimulationRegistrationOptions(
                    "12346",
                    "a52b6bd",
                    "2020B",
                    "None",
                    "yellow",
                    "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
                    "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a",
                    "visibility_graph",
                    "comparison-test-" + Guid.NewGuid().ToString("N"),
                    "crane",
                    "yellow",
                    Path.Combine(fixtureRoot, "fixture.json"),
                    UseStandardDcpResources: false,
                    DuckRunId: "run-comparison-test",
                    CraneTargetAddressSettings: null,
                    CraneDiagnosticsPath: null,
                    DockerContextName: null,
                    ExpectedEngineId: null,
                    DockerExecutable: "docker.exe"),
                _ => AddDuck(builder),
                _ => { });

            Assert.IsType<ExecutableResource>(resources.Simulator.Resource);
            Assert.IsType<ExecutableResource>(resources.GameController.Resource);
            Assert.IsType<ExecutableResource>(resources.Cm4Simulator!.Resource);
            Assert.IsType<ExecutableResource>(resources.Crane.Resource);
            Assert.Empty(resources.Simulator.Resource.Annotations.OfType<ResourceCommandAnnotation>());
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }
}
