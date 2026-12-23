using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Duck.Testing.AppHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Xml.Linq;

namespace Tracker.Tests;

/// <summary>AppHost のアプリケーションモデルに関する構成と動作を検証するテストを提供します。</summary>
public sealed class AppHostApplicationModelTests
{
    /// <summary>標準試合とその他の構成で Vision の待受と送信先が対応することを確認します。</summary>
    [Theory]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 39113)]
    [InlineData(false, "224.5.23.2", "0.0.0.0", 10020)]
    public async Task WindowsDevelopmentVisionRegistersMatchingReceiverAndSender(
        bool standardMatch, string address, string listenAddress, int port)
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var runtime = builder.AddExecutable("duck-host-runtime", "dotnet", ".");
        var trackerEndpoint = new EndpointAnnotation(System.Net.Sockets.ProtocolType.Udp, "tracker-transport", targetPort: 39111);
        var hostedServices = new ServiceCollection().AddLogging();
        WindowsDevelopmentVisionRegistration.Configure(runtime, hostedServices, standardMatch,
            ("test-tracker-interface", System.Net.IPAddress.Loopback, trackerEndpoint));

        var vision = Assert.Single(runtime.Resource.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Name == "vision-udp");
        Assert.Equal(System.Net.Sockets.ProtocolType.Udp, vision.Protocol);
        Assert.Equal(port, vision.Port);
        Assert.Equal(port, vision.TargetPort);
        Assert.False(vision.IsProxied);
        var environment = await GetResourceEnvironmentAsync(runtime.Resource);
        Assert.Equal(address, environment["VisionReceiver__MulticastAddress"]);
        Assert.Equal(listenAddress, environment["VisionReceiver__ListenAddress"]);
        var portReference = Assert.IsType<EndpointReferenceExpression>(environment["VisionReceiver__Port"]);
        Assert.Equal(port.ToString(System.Globalization.CultureInfo.InvariantCulture), await portReference.GetValueAsync());
        Assert.Equal(!standardMatch, environment.ContainsKey("VisionReceiver__InterfaceAddress"));
        Assert.Equal("test-tracker-interface", environment["Tracker__Profiles__sim__Publish__InterfaceName"]);

        using var services = hostedServices.BuildServiceProvider();
        var transfer = Assert.Single(services.GetServices<IHostedService>().OfType<WindowsDevelopmentUdpTransfer>());
        Assert.Equal(new System.Net.IPEndPoint(System.Net.IPAddress.Parse(address), port), transfer.VisionDestination);
    }

    /// <summary>Windows で RuntimeHost を起動する構成で、Vision・Tracker に必要な UDP 経路を用意し、Duck のコンテナーを登録しないことを確認します。</summary>
    /// <param name="hostNetworking">Compose の host networking を無指定にするか、明示的に無効化する設定値です。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task WindowsHostRuntimeProfileUsesRequiredUdpEndpointsAndDoesNotRegisterDuckImage(string? hostNetworking)
    {
        using var appHost = await CreateAppHostAsync(hostNetworking is null
            ? ["--Testing:RuntimeHostOnWindows=true"]
            : ["--Testing:RuntimeHostOnWindows=true", $"--Testing:Compose:HostNetworkingEnabled={hostNetworking}"]);
        var usesHostNetworking = hostNetworking == "true";

        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "duck");
        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "referee-driver");
        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "debug-host");
        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "duck-udp-boundary-relay");
        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "duck-tracker-udp-ingress");
        var runtimeHost = Assert.IsType<ExecutableResource>(Find(appHost, "duck-host-runtime"));
        var cm4 = Assert.IsType<ComposeServiceResource>(Find(appHost, "cm4-sim"));
        Assert.IsType<ComposeServiceResource>(Find(appHost, "simulator"));
        var gameController = Assert.IsType<ComposeServiceResource>(Find(appHost, "game-controller"));
        var crane = Assert.IsType<ComposeServiceResource>(Find(appHost, "crane"));
        var vision = Assert.Single(runtimeHost.Annotations.OfType<EndpointAnnotation>(), endpoint => endpoint.Name == "vision-udp");
        var gameControllerVision = gameController.Annotations.OfType<EndpointAnnotation>()
            .SingleOrDefault(endpoint => endpoint.Name == "game-controller-vision");
        Assert.Null(gameControllerVision);
        var health = Assert.Single(runtimeHost.Annotations.OfType<EndpointAnnotation>(), endpoint => endpoint.Name == "vision-health");
        Assert.Equal(System.Net.Sockets.ProtocolType.Udp, vision.Protocol);
        Assert.Equal(10020, vision.TargetPort);
        Assert.Equal(vision.TargetPort, vision.Port);
        Assert.Equal(39108, health.TargetPort);
        Assert.Equal(health.TargetPort, health.Port);

        var runtimeEnvironment = await GetResourceEnvironmentAsync(runtimeHost);
        Assert.DoesNotContain("Tracker__Receive__Enabled", runtimeEnvironment.Keys);
        Assert.Equal("224.5.23.2", runtimeEnvironment["Tracker__Profiles__sim__Publish__MulticastAddress"].ToString());
        Assert.Equal("11010", runtimeEnvironment["Tracker__Profiles__sim__Publish__Port"].ToString());
        Assert.DoesNotContain("Tracker__Profiles__sim__Publish__AdditionalDestinations__0__Address", runtimeEnvironment.Keys);
        Assert.Equal("224.5.23.2", runtimeEnvironment["VisionReceiver__MulticastAddress"].ToString());
        Assert.Equal("0.0.0.0", runtimeEnvironment["VisionReceiver__ListenAddress"].ToString());
        Assert.DoesNotContain("VisionReceiver__InterfaceAddress", runtimeEnvironment.Keys);
        Assert.DoesNotContain("VisionReceiver__ForwardAddress", runtimeEnvironment.Keys);
        Assert.DoesNotContain("VisionReceiver__ForwardPort", runtimeEnvironment.Keys);
        Assert.DoesNotContain(runtimeEnvironment.Keys, key => key.StartsWith("SimulatorVisionPort__", StringComparison.Ordinal));
        var visionPortReference = Assert.IsType<EndpointReferenceExpression>(
            runtimeEnvironment["VisionReceiver__Port"]);
        Assert.Equal("10020", await visionPortReference.GetValueAsync());
        var healthPortReference = Assert.IsType<EndpointReferenceExpression>(
            runtimeEnvironment["Testing__Diagnostics__Http__Port"]);
        Assert.Equal("39108", await healthPortReference.GetValueAsync());
        Assert.Equal("true", runtimeEnvironment["Testing__Diagnostics__Http__Enabled"].ToString());
        Assert.Empty(cm4.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Empty(crane.Annotations.OfType<ContainerMountAnnotation>());
        var endpoint = Assert.Single(gameController.Annotations.OfType<EndpointAnnotation>(),
            annotation => annotation.Name == "game-controller-control");
        Assert.Equal(8082, endpoint.TargetPort);
        Assert.Null(endpoint.Port);
        Assert.Contains(runtimeHost.Annotations.OfType<HealthCheckAnnotation>(), annotation =>
            annotation.Key.Contains("vision-health", StringComparison.Ordinal));

        using var services = appHost.Services.BuildServiceProvider();
        var compose = services.GetRequiredService<ComposeSimulationStack>();
        var cm4Definition = Assert.Single(compose.Services, service => service.ServiceName == "cm4-sim");
        var simulatorDefinition = Assert.Single(compose.Services, service => service.ServiceName == "simulator");
        var gameControllerDefinition = Assert.Single(compose.Services, service => service.ServiceName == "game-controller");
        var craneDefinition = Assert.Single(compose.Services, service => service.ServiceName == "crane");
        Assert.Equal("ghcr.io/ibis-ssl/orion-cm4-sim:d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", cm4Definition.Image);
        Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli:a52b6bd", simulatorDefinition.Image);
        Assert.Equal("robocupssl/ssl-game-controller:3.20.3", gameControllerDefinition.Image);
        Assert.Equal("ghcr.io/ibis-ssl/crane:scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d", craneDefinition.Image);
        Assert.Equal($"ghcr.io/ibis-ssl/orion-cm4-sim:{WindowsDevelopmentMatchInputs.Cm4Tag}", cm4Definition.Image);
        Assert.Equal($"ghcr.io/ibis-ssl/framework-simulatorcli:{WindowsDevelopmentMatchInputs.SimulatorTag}", simulatorDefinition.Image);
        Assert.Equal($"ghcr.io/ibis-ssl/crane:{WindowsDevelopmentMatchInputs.CraneTag}", craneDefinition.Image);
        Assert.Empty(cm4Definition.Mounts);
        Assert.Equal(usesHostNetworking ? 1 : 0, craneDefinition.Mounts.Count);
        Assert.Contains("--ibis-feedback-addr", simulatorDefinition.Command);
        Assert.Contains("127.0.0.1", simulatorDefinition.Command);
        Assert.Equal(usesHostNetworking, simulatorDefinition.Command.Contains("--localhost"));
        var visionAddressIndex = gameControllerDefinition.Command.ToList().IndexOf("-visionAddress");
        Assert.Equal("224.5.23.2:10020", gameControllerDefinition.Command[visionAddressIndex + 1]);
        var trackerAddressIndex = gameControllerDefinition.Command.ToList().IndexOf("-trackerAddress");
        Assert.Equal("224.5.23.2:11010", gameControllerDefinition.Command[trackerAddressIndex + 1]);
        var addressIndex = gameControllerDefinition.Command.ToList().IndexOf("-address");
        Assert.Equal(usesHostNetworking ? "127.0.0.1:8082" : ":8082", gameControllerDefinition.Command[addressIndex + 1]);
        Assert.DoesNotContain(BaseSimulationResourceRegistration.Cm4TransportHelperContainerPath, cm4Definition.Mounts.Select(mount => mount.Target));
        Assert.Equal(usesHostNetworking,
            craneDefinition.Command.Any(argument => argument.Contains(CraneTargetAddressSettings.ScriptMountTarget, StringComparison.Ordinal)));
        Assert.Equal(1, compose.PortBindings.Count(binding => binding.EndpointName == "game-controller-control"));
        Assert.Equal(0, compose.PortBindings.Count(binding => binding.EndpointName == "game-controller-vision"));
        Assert.Equal(1, compose.PortBindings.Count(binding => binding.OwnerServiceName == "cm4-sim"));
        var composeManifest = compose.RenderYaml();
        Assert.Equal(usesHostNetworking ? 3 : 3,
            composeManifest.Split("network_mode: \"service:cm4-sim\"", StringSplitOptions.None).Length - 1);
        if (usesHostNetworking)
        {
            Assert.Contains("network_mode: \"host\"", composeManifest);
            Assert.DoesNotContain("39112/udp", composeManifest);
            Assert.DoesNotContain("duck-simulation", composeManifest);
        }
        else
        {
            Assert.DoesNotContain("network_mode: \"host\"", composeManifest);
            Assert.Contains("127.0.0.1::8082/tcp", composeManifest);
            Assert.Contains("driver: bridge", composeManifest);
        }
        Assert.DoesNotContain(compose.Services, service => service.ServiceName == "duck-udp-boundary-relay");
        Assert.DoesNotContain(compose.Services, service => service.ServiceName == "duck-tracker-udp-ingress");
        Assert.DoesNotContain(BaseSimulationResourceRegistration.Cm4TransportHelperContainerPath, composeManifest);
        Assert.DoesNotContain("cm4-transport-control", composeManifest);
        Assert.Equal(usesHostNetworking, composeManifest.Contains("crane-launch-overlay", StringComparison.Ordinal));
        Assert.DoesNotContain(".cs\"", composeManifest);
        Assert.DoesNotContain(".h\"", composeManifest);
    }

    /// <summary>アプリケーション内の転送を要求する旧 host networking プロファイルを選ぶと、理由を示して起動を拒否することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task HostNetworkingVisionRelayProfileIsRejected()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAppHostAsync(
            "--Testing:RuntimeHostOnWindows=true",
            "--Testing:Compose:HostNetworkingEnabled=true"));

        Assert.Contains("application-level relay", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Compose の host networking と非対応のプロファイル・モード・プランナーを組み合わせると、設定エラーになることを確認します。</summary>
    /// <param name="setting">Compose の host networking の設定値です。</param>
    /// <param name="hostRuntime">Windows の RuntimeHost 構成を選択する設定値です。</param>
    /// <param name="mode">AppHost の起動モードです。</param>
    /// <param name="planner">Crane のプランナーです。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("true", "false", "base", "visibility_graph")]
    [InlineData("invalid", "true", "base", "visibility_graph")]
    [InlineData("true", "true", "comparison", "visibility_graph")]
    [InlineData("true", "true", "match", "visibility_graph")]
    [InlineData("true", "true", "base", "rvo2")]
    public async Task ComposeHostNetworkingRejectsUnsupportedConfiguration(
        string setting, string hostRuntime, string mode, string planner)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAppHostAsync(
            $"--Testing:Compose:HostNetworkingEnabled={setting}", $"--Testing:RuntimeHostOnWindows={hostRuntime}",
            $"--Testing:Mode={mode}", $"--Testing:Crane:Planner={planner}"));
        Assert.Contains("Testing:Compose:HostNetworkingEnabled", error.Message, StringComparison.Ordinal);
    }

    /// <summary>標準 Compose 構成で Simulator が CM4 のネットワーク名前空間を共有し、Duck が同じ Compose ネットワークに参加することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardBaseComposeProfileSharesCm4NamespaceAndAttachesDuckToTheComposeNetwork()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Compose:StandardBaseEnabled=true");

        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var cm4 = Assert.IsType<ComposeServiceResource>(Find(appHost, "cm4-sim"));
        Assert.IsType<ComposeServiceResource>(Find(appHost, "simulator"));
        Assert.IsType<ComposeServiceResource>(Find(appHost, "game-controller"));
        Assert.IsType<ComposeServiceResource>(Find(appHost, "crane"));
        Assert.Empty(cm4.Annotations.OfType<ContainerMountAnnotation>());

        using var services = appHost.Services.BuildServiceProvider();
        var compose = services.GetRequiredService<ComposeSimulationStack>();
        var manifest = compose.RenderYaml();
        Assert.Equal(3, manifest.Split("network_mode: \"service:cm4-sim\"", StringSplitOptions.None).Length - 1);
        Assert.Contains("driver: bridge", manifest);
        Assert.DoesNotContain("cm4-transport-control", manifest, StringComparison.Ordinal);
        Assert.Contains("--network", await GetContainerRuntimeArgsAsync(duck));
        Assert.Contains(compose.NetworkName, await GetContainerRuntimeArgsAsync(duck));
        var duckEnvironment = await GetResourceEnvironmentAsync(duck);
        Assert.Equal("eth0", duckEnvironment["Tracker__Profiles__sim__Publish__InterfaceName"].ToString());
        Assert.DoesNotContain(appHost.Services, descriptor =>
            descriptor.ServiceType.Name == "OwnedCm4TransportServerSessionManager");
        Assert.DoesNotContain(appHost.Services, descriptor =>
            descriptor.ServiceType == typeof(IOwnedCm4TransportTargetController));
    }

    /// <summary>永続化を指定した標準構成が補助プロセスなしの Compose を使い、停止時も所有プロジェクトを保持することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task PersistentStandardBaseUsesHelperFreeComposeAndRetainsItsProject()
    {
        var stackId = $"persistent-base-test-{Guid.NewGuid():N}";
        using var appHost = await CreateAppHostAsync(
            "--Testing:ContainerLifetime:Mode=persistent",
            $"--Testing:StackOwnership:StackId={stackId}",
            $"--Testing:Diagnostics:RunId={stackId}");

        var cm4 = Assert.IsType<ComposeServiceResource>(Find(appHost, "cm4-sim"));
        Assert.Empty(cm4.Annotations.OfType<ContainerMountAnnotation>());
        Assert.IsType<ComposeServiceResource>(Find(appHost, "simulator"));
        Assert.IsType<ComposeServiceResource>(Find(appHost, "game-controller"));
        Assert.IsType<ComposeServiceResource>(Find(appHost, "crane"));

        using var services = appHost.Services.BuildServiceProvider();
        var compose = services.GetRequiredService<ComposeSimulationStack>();
        Assert.Equal(stackId, compose.StackId);
        Assert.Equal(stackId, compose.RunId);
        Assert.True(compose.RetainOnAppHostStop);
        Assert.DoesNotContain("cm4-transport-control", compose.RenderYaml(), StringComparison.Ordinal);
        Assert.Contains(appHost.Services, descriptor =>
            descriptor.ServiceType.Name == "ComposeSimulationStackOwner");
        Assert.DoesNotContain(appHost.Services, descriptor =>
            descriptor.ServiceType == typeof(IOwnedCm4TransportTargetController));
    }

    /// <summary>標準 Compose に非対応のモードまたはプランナーを指定すると、設定段階で拒否することを確認します。</summary>
    /// <param name="mode">AppHost の起動モードです。</param>
    /// <param name="planner">Crane のプランナーです。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("comparison", "visibility_graph")]
    [InlineData("base", "rvo2")]
    public async Task StandardBaseComposeProfileRejectsUnsupportedSimulationModes(string mode, string planner)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAppHostAsync(
            "--Testing:Compose:StandardBaseEnabled=true",
            $"--Testing:Mode={mode}",
            $"--Testing:Crane:Planner={planner}"));
        Assert.Contains("Testing:Compose:StandardBaseEnabled", error.Message, StringComparison.Ordinal);
    }

    /// <summary>旧 Vision 転送を必要とする Compose の host networking プロファイルが選択できないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComposeHostNetworkingProfileIsRejectedBecauseItRequiredVisionRelay()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAppHostAsync(
            "--Testing:RuntimeHostOnWindows=true", "--Testing:Compose:HostNetworkingEnabled=true"));
        Assert.Contains("is disabled because its Vision path required an application-level relay", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Windows の RuntimeHost 構成でコンテナーの永続化を要求すると、理由を示して起動を拒否することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task WindowsHostRuntimeProfileRejectsPersistentContainerLifetime()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateAppHostAsync(
                "--Testing:RuntimeHostOnWindows=true",
                "--Testing:ContainerLifetime:Mode=persistent",
                "--Testing:StackOwnership:StackId=persistent-host-profile",
                "--Testing:Diagnostics:RunId=persistent-host-profile"));

        Assert.Contains("does not support Persistent container lifetime", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Windows の RuntimeHost 構成に Duck が所有する任意コンテナーを追加すると、理由を示して起動を拒否することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task WindowsHostRuntimeProfileRejectsDuckOwnedOptionalContainers()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateAppHostAsync(
                "--Testing:RuntimeHostOnWindows=true",
                "--RefereeDriver:Enabled=true",
                "--Testing:DebugHost:VisionObserverEnabled=true"));

        Assert.Contains("does not support the optional Duck-owned", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Compose が割り当てた Game Controller のポートを、既存のエンドポイント参照から取得できることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComposeAllocatedGameControllerPortFlowsThroughExistingEndpointReference()
    {
        using var appHost = await CreateAppHostAsync();
        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        var endpoint = Assert.Single(
            gameController.Annotations.OfType<EndpointAnnotation>(),
            annotation => annotation.Name == "game-controller-control");
        Assert.Null(endpoint.Port);

        ComposeEndpointProjection.SetAllocatedPort(endpoint, "127.0.0.1", 49173);

        var reference = new EndpointReference(gameController, endpoint);
        var portExpression = reference.Property(EndpointProperty.Port);
        Assert.Equal("49173", await portExpression.GetValueAsync());
        Assert.Equal(8082, endpoint.AllocatedEndpoint?.Endpoint.TargetPort);
        Assert.Equal(49173, endpoint.AllocatedEndpoint?.Port);
        Assert.Equal("127.0.0.1", endpoint.AllocatedEndpoint?.Address);
    }

    /// <summary>標準構成が固定 CM4 イメージと、その通信セッションを管理するサービスを登録することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardBaseRegistersAnOwnedCm4TransportServerSessionLifecycle()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");

        var cm4 = Assert.IsType<ContainerResource>(Find(appHost, "cm4-sim"));
        Assert.Contains(cm4.Annotations.OfType<ContainerImageAnnotation>(), annotation =>
            annotation.Image == "ghcr.io/ibis-ssl/orion-cm4-sim");
        Assert.Contains(appHost.Services, descriptor =>
            descriptor.ServiceType.Name == "OwnedCm4TransportServerSessionManager");
    }

    /// <summary>標準構成の CM4 宛先制御とセッション管理が同じインスタンスを使用することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardBaseSharesTheCm4TargetControllerWithItsOwnedSessionLifecycle()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");

        Assert.Single(appHost.Services, descriptor =>
            descriptor.ServiceType == typeof(IOwnedCm4TransportTargetController));
    }

    /// <summary>同じスタックの二重起動を防ぎ、先行所有者の解放後は既存マーカーが残っていても再取得できることを確認します。</summary>
    [Fact]
    public void StackOwnershipLeaseRejectsSecondOwnerAndAllowsReuseWithExistingMarker()
    {
        var lockPath = Path.Combine(Path.GetTempPath(), $"duck-aspire-stack-{Guid.NewGuid():N}.lock");
        File.WriteAllText(lockPath, "stale-owner=previous-run");

        using (StackOwnershipLease.Acquire(lockPath))
        {
            var exception = Assert.Throws<InvalidOperationException>(() => StackOwnershipLease.Acquire(lockPath));
            Assert.Contains("already owns", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        using var nextOwner = StackOwnershipLease.Acquire(lockPath);
    }

    /// <summary>標準サービスを DCP 所有のコンテナーとして登録し、準備状態を確認できない場合は利用可能と扱わないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task BaseModelRegistersDcpContainersAndFailClosedReadinessChecksForBaseServices()
    {
        using var appHost = await CreateAppHostAsync();

        Assert.IsType<ContainerResource>(Assert.Single(appHost.Resources, resource => resource.Name == "duck"));
        string? sharedRunId = null;
        string? sharedStackId = null;
        foreach (var name in new[] { "simulator", "game-controller", "crane", "cm4-sim" })
        {
            var resource = Assert.IsType<ContainerResource>(Assert.Single(appHost.Resources, item => item.Name == name));
            Assert.Contains(resource.Annotations.OfType<HealthCheckAnnotation>(), annotation => annotation.Key == $"dcp-{name}-service-ready");
            Assert.DoesNotContain(resource.Annotations.OfType<EndpointAnnotation>(), endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);

            var runtimeArgs = await GetContainerRuntimeArgsAsync(resource);
            var stackLabel = Assert.Single(runtimeArgs.Where(argument => argument.StartsWith("duck.aspire.stack=", StringComparison.Ordinal)));
            sharedStackId ??= stackLabel["duck.aspire.stack=".Length..];
            Assert.Equal(sharedStackId, stackLabel["duck.aspire.stack=".Length..]);
            var runLabel = Assert.Single(runtimeArgs.Where(argument => argument.StartsWith("com.ibis-ssl.duck.run-id=", StringComparison.Ordinal)));
            sharedRunId ??= runLabel["com.ibis-ssl.duck.run-id=".Length..];
            Assert.Equal(sharedRunId, runLabel["com.ibis-ssl.duck.run-id=".Length..]);
            Assert.Contains($"com.ibis-ssl.duck.role={name}", runtimeArgs);
            Assert.Contains($"duck.aspire.run={sharedRunId}", runtimeArgs);
            var resourceLabel = Assert.Single(runtimeArgs.Where(argument => argument.StartsWith("duck.aspire.resource=", StringComparison.Ordinal)));
            Assert.Equal($"duck.aspire.resource={name}", resourceLabel);
            Assert.Contains("duck.aspire.owner=duck-apphost", runtimeArgs);
            Assert.DoesNotContain("--network", runtimeArgs);
        }

        Assert.NotNull(sharedRunId);
        Assert.NotNull(sharedStackId);
        var duckArgs = await GetContainerRuntimeArgsAsync(Assert.IsType<ContainerResource>(Find(appHost, "duck")));
        Assert.Contains($"duck.aspire.stack={sharedStackId}", duckArgs);
        Assert.Contains("duck.aspire.resource=duck", duckArgs);
        Assert.Contains($"duck.aspire.run={sharedRunId}", duckArgs);

        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        var controlEndpoint = Assert.Single(gameController.Annotations.OfType<EndpointAnnotation>(), endpoint => endpoint.Name == "game-controller-control");
        Assert.Equal(System.Net.Sockets.ProtocolType.Tcp, controlEndpoint.Protocol);
        Assert.Null(controlEndpoint.Port);
        Assert.Equal("127.0.0.1", controlEndpoint.TargetHost);
    }

    /// <summary>標準構成の Duck に付けたラベルを、所有確認側が正しい識別情報として受理することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardDuckRegistrationLabelsAreAcceptedByTheOwnershipConsumer()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var runtimeArgs = await GetContainerRuntimeArgsAsync(duck);
        var stackLabel = Assert.Single(runtimeArgs.Where(argument => argument.StartsWith("duck.aspire.stack=", StringComparison.Ordinal)));
        var resourceLabel = Assert.Single(runtimeArgs.Where(argument => argument.StartsWith("duck.aspire.resource=", StringComparison.Ordinal)));
        var runLabel = Assert.Single(runtimeArgs.Where(argument => argument.StartsWith("duck.aspire.run=", StringComparison.Ordinal)));
        var identityRunLabel = Assert.Single(runtimeArgs.Where(argument => argument.StartsWith(ContainerIdentityExecHandoff.RunIdLabel + "=", StringComparison.Ordinal)));
        var identityRoleLabel = Assert.Single(runtimeArgs.Where(argument => argument.StartsWith(ContainerIdentityExecHandoff.RoleLabel + "=", StringComparison.Ordinal)));
        var stackId = stackLabel["duck.aspire.stack=".Length..];
        var runId = runLabel["duck.aspire.run=".Length..];
        Assert.Equal(runId, identityRunLabel[(ContainerIdentityExecHandoff.RunIdLabel.Length + 1)..]);
        var duckLabels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ContainerIdentityExecHandoff.RunIdLabel] = identityRunLabel[(ContainerIdentityExecHandoff.RunIdLabel.Length + 1)..],
            [ContainerIdentityExecHandoff.RoleLabel] = identityRoleLabel[(ContainerIdentityExecHandoff.RoleLabel.Length + 1)..],
            [DockerContainerSpec.StackLabel] = stackId,
            [DockerContainerSpec.ResourceLabel] = resourceLabel["duck.aspire.resource=".Length..],
            [DockerContainerSpec.RunLabel] = runId,
        };
        var fixture = new DcpBaseResourceOwnershipEventConsumerTests.OwnershipFixture(
            includeDuck: true,
            runId: runId,
            stackId: stackId,
            duckLabels: duckLabels);

        var result = await fixture.VerifyAsync();

        Assert.Equal(DcpBaseResourceOwnershipDisposition.OwnershipVerifiedServiceReadinessUnknown, result.Disposition);
        var duckCandidate = Assert.Single(fixture.Registry.GetCandidates(), candidate => candidate.ResourceName == "duck");
        Assert.True(duckCandidate.OwnershipVerified);
        Assert.False(fixture.Registry.Get(duckCandidate.Resource)!.IsReady);
    }

    /// <summary>識別情報の引き渡しを無効にすると、Simulator のヘルスチェックが異常を返すことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task DisabledIdentityHandoffResolvesTheRegisteredSimulatorHealthCheckAsUnhealthy()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:IdentityControl:DesktopBridgeEnabled=false",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");
        using var serviceProvider = appHost.Services.BuildServiceProvider();
        var healthOptions = serviceProvider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        var registration = Assert.Single(
            healthOptions.Registrations,
            item => item.Name == "dcp-simulator-service-ready");
        Assert.DoesNotContain(healthOptions.Registrations, item => item.Name == "dcp-duck-service-ready");

        var healthCheck = registration.Factory(serviceProvider);
        var result = await healthCheck.CheckHealthAsync(
            new HealthCheckContext { Registration = registration },
            CancellationToken.None);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("current owned container identity", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>ホスト側に指定した Crane の診断パスが、コンテナー引数や環境変数へ渡らないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task BaseCraneDiagnosticsPathDoesNotLeakIntoContainerArgumentsOrEnvironment()
    {
        var diagnosticsPath = Path.Combine(Path.GetTempPath(), $"crane-diagnostics-{Guid.NewGuid():N}.json");
        using var appHost = await CreateAppHostAsync("--Testing:Crane:DiagnosticsPath=" + diagnosticsPath);

        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var runtimeArguments = await GetContainerRuntimeArgsAsync(crane);
        var environment = await GetResourceEnvironmentAsync(crane);

        Assert.DoesNotContain(runtimeArguments, argument => argument.Contains(diagnosticsPath, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(environment.Values, value => value?.ToString()?.Contains(diagnosticsPath, StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>Vision 専用モードが固定イメージの Simulator と Duck だけを起動対象にすることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ExplicitVisionSimulationModeUsesPinnedSimulatorAndDuckContainersOnly()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:VisionSimulationOnly=true",
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=5bc5ab8a-7340-47ba-8b7c-9f645375a54c");

        Assert.Equal(2, appHost.Resources.Count());
        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));

        var image = Assert.Single(simulator.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli", image.Image);
        // ダイジェスト指定時は、可変タグをモデルに残さない。
        Assert.Null(image.Tag);
        Assert.Equal("f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79", image.SHA256);

        Assert.Single(simulator.Annotations.OfType<CommandLineArgsCallbackAnnotation>());
        Assert.Equal(
            ["--", "./bin/simulator-cli", "-g", "2020B", "--realism", "None", "--ibis-port", "12346", "--ibis-team-color", "yellow"],
            await GetArgumentsAsync(simulator));

        Assert.DoesNotContain(
            simulator.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
        Assert.DoesNotContain(
            duck.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
        var simulatorEnvironment = await GetResourceEnvironmentAsync(simulator);
        Assert.Empty(simulatorEnvironment);

        var duckEnvironment = await GetResourceEnvironmentAsync(duck);
        Assert.Equal("sim", duckEnvironment["Tracker__ActiveProfileName"].ToString());
        Assert.Equal("true", duckEnvironment["Testing__ContainerMode"].ToString());
        Assert.Equal("true", duckEnvironment["Testing__IdentityControl__Enabled"].ToString());
        Assert.Equal("duck", duckEnvironment["Testing__IdentityControl__ExpectedRole"].ToString());
        Assert.Equal("224.5.23.2", duckEnvironment["VisionReceiver__MulticastAddress"].ToString());
        Assert.Equal("10020", duckEnvironment["VisionReceiver__Port"].ToString());

        var healthEndpoint = Assert.Single(
            duck.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Name == "vision-health");
        Assert.Equal(39108, healthEndpoint.TargetPort);
        Assert.Null(healthEndpoint.Port);
        Assert.Equal("127.0.0.1", healthEndpoint.TargetHost);
        Assert.Single(duck.Annotations.OfType<HealthCheckAnnotation>());
        AssertWaits(duck, (simulator, WaitType.WaitUntilStarted));
    }

    /// <summary>共通機体フィードバックと別の AppHost 起動モードを同時に指定できないことを確認します。</summary>
    /// <param name="otherModeKey">標準試合以外のモードを選ぶための設定名です。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("Testing:NamespaceProbe:GenerateModel")]
    [InlineData("Testing:RuntimeHostOnly")]
    [InlineData("Testing:VisionSimulationOnly")]
    [InlineData("Testing:GameControllerVisionOnly")]
    [InlineData("Testing:OwnedReconfiguration:Enabled")]
    [InlineData("Testing:DebugHost:ReplayOnly")]
    public async Task Common128RejectsAlternateAppHostMode(string otherModeKey)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var appHost = await CreateAppHostAsync(
                "--Testing:WindowsMatch:FeedbackProfile=common128",
                "--Testing:WindowsMatch:ResultDirectory=unused",
                "--Testing:RuntimeHostOnWindows=true",
                $"--{otherModeKey}=true");
        });

        Assert.Contains("Testing:WindowsMatch:FeedbackProfile", exception.Message, StringComparison.Ordinal);
        Assert.Contains(otherModeKey, exception.Message, StringComparison.Ordinal);
    }

    /// <summary>共通形式の標準試合で使う固定 UDP ポートと Simulator の入口の重複を起動前に拒否します。</summary>
    /// <param name="port">Simulator の入口として指定する UDP ポートです。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData(12400)]
    [InlineData(12350)]
    [InlineData(39111)]
    [InlineData(10010)]
    [InlineData(10011)]
    [InlineData(11011)]
    [InlineData(11012)]
    [InlineData(11033)]
    [InlineData(50200)]
    [InlineData(50211)]
    [InlineData(50300)]
    [InlineData(50311)]
    [InlineData(50400)]
    [InlineData(50401)]
    [InlineData(50411)]
    [InlineData(12360)]
    [InlineData(12371)]
    [InlineData(50900)]
    [InlineData(50911)]
    public async Task Common128RejectsMatchPortOverlap(int port)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAppHostAsync(
            "--Testing:WindowsMatch:FeedbackProfile=common128",
            "--Testing:WindowsMatch:ResultDirectory=unused",
            "--Testing:RuntimeHostOnWindows=true",
            "--Testing:Crane:Planner=visibility_graph",
            $"--Testing:Simulator:IbisPort={port}"));
        Assert.Contains("Testing:Simulator:IbisPort overlaps", error.Message);
    }

    /// <summary>共通形式では固定 UDP 契約だけを予約し、Windows だけで使うポートや TCP は予約しません。</summary>
    [Fact]
    public void Common128RejectsOnlyFixedMatchUdpPorts()
    {
        var previousHost = new HashSet<int> { 10020, 11003, 11010, 12345, 10300, 10301, 10302 };
        previousHost.UnionWith(Enumerable.Range(50100, 11));
        var common = new HashSet<int> { 10010, 10011, 10020, 10300, 10301, 10302, 11003, 11010, 11011, 11012, 11033, 12350, 39111 };
        common.UnionWith(Enumerable.Range(50100, 11));
        common.UnionWith(Enumerable.Range(12400, 11));
        foreach (var first in new[] { 12360, 50200, 50300, 50400, 50900 })
            common.UnionWith(Enumerable.Range(first, 12));

        foreach (var port in Enumerable.Range(1, 65535))
        {
            Assert.Equal(common.Contains(port), AppHostEffectiveSettings.IsReservedSimulatorPort(port, false, Duck.Testing.AppHost.WindowsMatchFeedback.Common128));
            Assert.False(AppHostEffectiveSettings.IsReservedSimulatorPort(port, false, Duck.Testing.AppHost.WindowsMatchFeedback.Legacy));
            Assert.Equal(previousHost.Contains(port), AppHostEffectiveSettings.IsReservedSimulatorPort(port, true, null));
        }
    }

    /// <summary>Game Controller 付き Vision モードが標準構成と同じ既定の所有ロックを使い、二重起動を防ぐことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task GameControllerVisionModeUsesSharedDefaultStackOwnershipLease()
    {
        var defaultLockPath = Path.Combine(Path.GetTempPath(), "duck-aspire-stack.lock");

        using (StackOwnershipLease.Acquire(defaultLockPath))
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                    ["--Testing:GameControllerVisionOnly=true"]);
            });

            Assert.Contains("already owns", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        using var nextOwner = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
            ["--Testing:GameControllerVisionOnly=true"]);
        Assert.Equal(4, nextOwner.Resources.Count());
    }

    /// <summary>Game Controller 付き Vision モードが固定リソースを使い、UI をループバックのみに公開することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ExplicitGameControllerVisionModeUsesPinnedStandardResourcesAndLoopbackUiOnly()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:GameControllerVisionOnly=true",
            "--RefereeDriver:Enabled=true",
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=5bc5ab8a-7340-47ba-8b7c-9f645375a54c");

        Assert.Equal(4, appHost.Resources.Count());
        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));

        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        var refereeDriver = Assert.IsType<ContainerResource>(Find(appHost, "referee-driver"));

        var gameControllerImage = Assert.Single(gameController.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("robocupssl/ssl-game-controller", gameControllerImage.Image);
        Assert.Null(gameControllerImage.Tag);
        Assert.Equal("d62d772de063c2951f600a0b7898803f97822f4f46a412a731e42f7d82a99dc7", gameControllerImage.SHA256);
        Assert.Equal(
            ["-visionAddress", "224.5.23.2:10020", "-trackerAddress", "224.5.23.2:11010",
             "-publishAddress", "224.5.23.1:11003", "-address", ":8082"],
            await GetArgumentsAsync(gameController));

        var gcUi = Assert.Single(
            gameController.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Tcp &&
                        endpoint.Name == "game-controller-ui");
        Assert.Equal(8082, gcUi.TargetPort);
        Assert.Null(gcUi.Port);
        Assert.Equal("127.0.0.1", gcUi.TargetHost);
        Assert.False(gcUi.IsProxied);

        foreach (var resource in new IResource[] { simulator, duck, gameController, refereeDriver })
        {
            Assert.DoesNotContain(
                resource.Annotations.OfType<EndpointAnnotation>(),
                endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
        }

        AssertLinuxDistribution(
            refereeDriver,
            "Testing/Duck.Testing.RefereeDriver.Host",
            "Duck.Testing.RefereeDriver.Host.dll",
            "mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca");
        var refereeEnvironment = await GetResourceEnvironmentAsync(refereeDriver);
        Assert.Equal("true", refereeEnvironment["RefereeDriver__Enabled"].ToString());
        Assert.Equal("ws://game-controller:8082/api/control", refereeEnvironment["RefereeDriver__GameControllerUri"].ToString());
        Assert.Contains(
            $"{DockerContainerSpec.OwnerLabel}={DockerContainerSpec.OwnerValue}",
            await GetContainerRuntimeArgsAsync(refereeDriver));
        Assert.Empty(gameController.Annotations.OfType<ResourceCommandAnnotation>());
        Assert.False(refereeEnvironment.ContainsKey("RefereeDriver__AutoDrive"));

        AssertWaits(duck, (simulator, WaitType.WaitUntilStarted));
        AssertWaits(gameController, (duck, WaitType.WaitUntilStarted));
        AssertWaits(refereeDriver, (gameController, WaitType.WaitUntilStarted));
    }

    /// <summary>所有リソースの再構成を明示的に有効にした場合に、Game Controller の操作コマンドが登録されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task OwnedReconfigurationOptInAddsGameControllerResourceCommand()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:GameControllerVisionOnly=true",
            "--Testing:OwnedReconfiguration:Enabled=true",
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");

        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        Assert.Single(
            gameController.Annotations.OfType<ResourceCommandAnnotation>(),
            command => command.Name == "reconfigure-game-controller-endpoint");
        var referee = Assert.IsType<ContainerResource>(Find(appHost, "referee-driver"));
        var environment = await GetResourceEnvironmentAsync(referee);
        Assert.Equal("ws://game-controller:8082/api/control", environment["RefereeDriver__GameControllerUri"].ToString());
    }

    /// <summary>所有リソースの再構成を、競合する起動モードと同時に指定できないことを確認します。</summary>
    /// <param name="competingMode">所有リソースの再構成と競合する起動モードです。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("--Testing:RuntimeHostOnly=true")]
    [InlineData("--Testing:VisionSimulationOnly=true")]
    [InlineData("--Testing:DebugHost:ReplayOnly=true")]
    [InlineData("--Testing:Mode=comparison")]
    public async Task OwnedReconfigurationRejectsCompetingEarlyAppHostModes(string competingMode)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                [
                    "--Testing:GameControllerVisionOnly=true",
                    "--Testing:OwnedReconfiguration:Enabled=true",
                    "--Testing:IdentityControl:DesktopBridgeEnabled=true",
                    "--Testing:IdentityControl:DockerContext=desktop-linux",
                    "--Testing:IdentityControl:ExpectedEngineId=expected-engine",
                    competingMode,
                    CreateIsolatedOwnershipLockArgument(),
                ]));

        Assert.Contains("OwnedReconfiguration", exception.Message, StringComparison.Ordinal);
        Assert.Contains("cannot be combined", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Desktop Bridge が無指定または無効の場合もヘルスチェックの待機を維持し、識別情報の引き渡しは登録しないことを確認します。</summary>
    /// <param name="explicitlyDisabled">Desktop Bridge を明示的に無効にするかを指定します。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameControllerVisionModeWithoutDesktopBridgeKeepsHealthWaitAndNoHandoffService(
        bool explicitlyDisabled)
    {
        string[] arguments = explicitlyDisabled
            ? ["--Testing:GameControllerVisionOnly=true", "--Testing:IdentityControl:DesktopBridgeEnabled=false"]
            : ["--Testing:GameControllerVisionOnly=true"];
        using var appHost = await CreateAppHostAsync(arguments);
        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));

        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        var referee = Assert.IsType<ContainerResource>(Find(appHost, "referee-driver"));

        Assert.Equal(4, appHost.Resources.Count());
        AssertWaits(duck, (simulator, WaitType.WaitUntilStarted));
        AssertWaits(gameController, (duck, WaitType.WaitUntilHealthy));
        AssertWaits(referee, (gameController, WaitType.WaitUntilStarted));

        var refereeEnvironment = await GetResourceEnvironmentAsync(referee);
        Assert.False(refereeEnvironment.ContainsKey("Testing__IdentityControl__Enabled"));
        Assert.False(refereeEnvironment.ContainsKey("Testing__IdentityControl__ExpectedRole"));
        Assert.False(refereeEnvironment.ContainsKey("Testing__Diagnostics__RunId"));
        foreach (var resource in new[] { duck, referee,
            Assert.IsType<ContainerResource>(Find(appHost, "simulator")), gameController })
        {
            var runtimeArguments = await GetContainerRuntimeArgsAsync(resource);
            Assert.DoesNotContain(runtimeArguments, argument =>
                argument.StartsWith(ContainerIdentityExecHandoff.RunIdLabel + "=", StringComparison.Ordinal) ||
                argument.StartsWith(ContainerIdentityExecHandoff.RoleLabel + "=", StringComparison.Ordinal));
        }

        await using var services = appHost.Services.BuildServiceProvider();
        Assert.Empty(services.GetServices<IHostedService>().OfType<ContainerIdentityHandoffService>());
    }

    /// <summary>Desktop Bridge を使う四リソース構成で停止時の所有確認に必要なラベルが付き、Referee Driver が Duck と別の監視サービスを持つことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task DesktopBridgeLabelsAllFourOwnedResourcesForShutdownEvidence()
    {
        const string runId = "model-owned-run";
        using var appHost = await CreateAppHostAsync(
            "--Testing:GameControllerVisionOnly=true",
            "--Testing:Diagnostics:RunId=" + runId,
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=5bc5ab8a-7340-47ba-8b7c-9f645375a54c");
        foreach (var name in new[] { "simulator", "duck", "game-controller", "referee-driver" })
        {
            var resource = Assert.IsType<ContainerResource>(Find(appHost, name));
            var args = await GetContainerRuntimeArgsAsync(resource);
            Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}={runId}", args);
            Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}={name}", args);
        }
        await using var services = appHost.Services.BuildServiceProvider();
        Assert.Equal(2, services.GetServices<IHostedService>()
            .OfType<ContainerIdentityHandoffService>().Count());
    }

    /// <summary>Game Controller 付き Vision モードで、Referee Driver が自分のコンテナー識別情報を受け取るよう構成されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task GameControllerVisionModeConfiguresRefereeDriverIdentityHandoff()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:GameControllerVisionOnly=true",
            "--RefereeDriver:Enabled=true",
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=5bc5ab8a-7340-47ba-8b7c-9f645375a54c");

        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var referee = Assert.IsType<ContainerResource>(Find(appHost, "referee-driver"));
        var duckEnvironment = await GetResourceEnvironmentAsync(duck);
        var environment = await GetResourceEnvironmentAsync(referee);
        var runId = Assert.IsType<string>(duckEnvironment["Testing__Diagnostics__RunId"].ToString());
        Assert.Equal(runId, environment["Testing__Diagnostics__RunId"].ToString());
        Assert.Equal("true", environment["Testing__IdentityControl__Enabled"].ToString());
        Assert.Equal("referee-driver", environment["Testing__IdentityControl__ExpectedRole"].ToString());
        Assert.False(environment.ContainsKey("Testing__Diagnostics__ResourceId"));
        Assert.False(environment.ContainsKey("Testing__Diagnostics__ContainerId"));
        Assert.False(environment.ContainsKey("Testing__Diagnostics__Generation"));

        var args = await GetContainerRuntimeArgsAsync(referee);
        Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}={runId}", args);
        Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}=referee-driver", args);
        await using var services = appHost.Services.BuildServiceProvider();
        Assert.Equal(2, services.GetServices<IHostedService>()
            .OfType<ContainerIdentityHandoffService>().Count());
    }

    /// <summary>Game Controller 付き Vision モードで、Simulator のイメージリポジトリとエントリポイントが固定されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ExplicitGameControllerVisionModeUsesPinnedSimulatorRepositoryAndEntrypoint()
    {
        using var appHost = await CreateAppHostAsync("--Testing:GameControllerVisionOnly=true");

        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        var image = Assert.Single(simulator.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli", image.Image);
        Assert.Null(image.Tag);
        Assert.Equal("f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79", image.SHA256);
        Assert.Equal(
            ["--", "./bin/simulator-cli", "-g", "2020B", "--realism", "None", "--ibis-port", "12346", "--ibis-team-color", "yellow"],
            await GetArgumentsAsync(simulator));
    }

    /// <summary>Game Controller 付き Vision モードの識別情報に Duck の役割が設定されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ExplicitGameControllerVisionModeUsesDuckRoleForIdentityProjection()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:GameControllerVisionOnly=true",
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=5bc5ab8a-7340-47ba-8b7c-9f645375a54c");

        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var environment = await GetResourceEnvironmentAsync(duck);
        Assert.Equal("duck", environment["Testing__IdentityControl__ExpectedRole"].ToString());
        var runId = Assert.IsType<string>(environment["Testing__Diagnostics__RunId"].ToString());
        var runtimeArguments = await GetContainerRuntimeArgsAsync(duck);
        Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}={runId}", runtimeArguments);
        Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}=duck", runtimeArguments);

        const string resourceId = "opaque-duck-event-key";
        var fullContainerId = new string('a', 64);
        var running = new ResourceEvent(
            duck,
            resourceId,
            new CustomResourceSnapshot
            {
                ResourceType = "container",
                State = new ResourceStateSnapshot(KnownResourceStates.Running, "fixture"),
                Properties = [new ResourcePropertySnapshot("container.id", fullContainerId)],
            });
        Assert.True(RegisteredContainerEventProjection.TryProject(
            duck, resourceId, "duck", running, running, out var target));
        Assert.Equal(resourceId, target!.ResourceId);
        Assert.Equal("duck", target.RoleName);
        Assert.Equal(fullContainerId, target.ContainerId);
    }

    /// <summary>標準構成の Duck は Linux 向け発行出力を固定コンテナーで実行し、UDP をホストへ公開しないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task BaseModeUsesPinnedRuntimeContainerFromItsLinuxPublishOutputWithoutPublishingUdp()
    {
        using var appHost = await CreateAppHostAsync();

        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        AssertLinuxDistribution(
            duck,
            "Tracker/Tracker.RuntimeHost",
            "Tracker.RuntimeHost.dll",
            "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3");
        Assert.DoesNotContain(
            duck.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "referee-driver");
    }

    /// <summary>標準構成に DebugHost の Vision 観測を追加しても、UDP のホスト公開が不要なことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task BaseModeCanAddDebugHostVisionObserverWithoutPublishedUdp()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:DebugHost:VisionObserverEnabled=true",
            "--Testing:Duck:VisionInterfaceAddress=192.0.2.10",
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");

        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var duckEnvironment = await GetResourceEnvironmentAsync(duck);
        Assert.Equal("192.0.2.10", duckEnvironment["VisionReceiver__InterfaceAddress"].ToString());

        var debugHost = Assert.IsType<ContainerResource>(Find(appHost, "debug-host"));
        Assert.Contains(appHost.Resources, resource => resource.Name == "simulator");
        Assert.Contains(appHost.Resources, resource => resource.Name == "duck");
        Assert.DoesNotContain(appHost.Resources, resource => resource.Name is "tracker-tigers" or "tracker-erforce");
        AssertLinuxDistribution(
            debugHost,
            "Tracker/Tracker.DebugHost",
            "Tracker.DebugHost.dll",
            "mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca");

        var http = Assert.Single(
            debugHost.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Tcp && endpoint.TargetPort == 8080);
        Assert.Null(http.Port);
        Assert.Equal("127.0.0.1", http.TargetHost);
        Assert.DoesNotContain(
            debugHost.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);

        var environment = await GetResourceEnvironmentAsync(debugHost);
        Assert.Equal("224.5.23.2", environment["VisionReceiver__MulticastAddress"].ToString());
        Assert.Equal("10020", environment["VisionReceiver__Port"].ToString());
        Assert.DoesNotContain("VisionReceiver__InterfaceAddress", environment.Keys);
        Assert.Equal("false", environment["Tracker__Enabled"].ToString());
        Assert.Equal("false", environment["Tracker__PublishUdp"].ToString());
        Assert.Equal("false", environment["Tracker__Receive__Enabled"].ToString());
        Assert.Equal("true", environment["Testing__IdentityControl__Enabled"].ToString());
        Assert.Equal("debug-host", environment["Testing__IdentityControl__ExpectedRole"].ToString());
        var duckArgs = await GetContainerRuntimeArgsAsync(Assert.IsType<ContainerResource>(Find(appHost, "duck")));
        var debugHostArgs = await GetContainerRuntimeArgsAsync(debugHost);
        var duckStack = Assert.Single(duckArgs, argument => argument.StartsWith("duck.aspire.stack=", StringComparison.Ordinal));
        var duckRun = Assert.Single(duckArgs, argument => argument.StartsWith("duck.aspire.run=", StringComparison.Ordinal));
        Assert.Contains(duckStack, debugHostArgs);
        Assert.Contains("duck.aspire.resource=debug-host", debugHostArgs);
        Assert.Contains(duckRun, debugHostArgs);
        Assert.Equal("true", environment["VisionReceiver__PacketCapture__Enabled"].ToString());
        Assert.Equal("true", environment["VisionReceiver__PacketCapture__FlushEachPacket"].ToString());
        var captureMount = Assert.Single(debugHost.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Contains(Path.Combine("Duck", "Aspire"), captureMount.Source, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("captures", captureMount.Source, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/data/captures", captureMount.Target);
        Assert.False(captureMount.IsReadOnly);
    }
    /// <summary>比較構成の DebugHost が固定の発行出力を使い、診断 TCP をループバックの動的ポートに公開することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonModeUsesPinnedDebugHostPublishOutputAndLoopbackDynamicTcp()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison");

        var debugHost = Assert.IsType<ContainerResource>(Find(appHost, "debug-host"));
        AssertLinuxDistribution(
            debugHost,
            "Tracker/Tracker.DebugHost",
            "Tracker.DebugHost.dll",
            "mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca");
        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "simulator-control-relay");
        var http = Assert.Single(
            debugHost.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Tcp && endpoint.TargetPort == 8080);

        Assert.Null(http.Port);
        Assert.Equal("127.0.0.1", http.TargetHost);
        Assert.DoesNotContain(
            debugHost.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
        var captureMount = Assert.Single(debugHost.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Contains(Path.Combine("Duck", "Aspire"), captureMount.Source, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("captures", captureMount.Source, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/data/captures", captureMount.Target);
        Assert.False(captureMount.IsReadOnly);
        var environment = await GetResourceEnvironmentAsync(debugHost);
        Assert.Equal("/data/captures", environment["VisionReceiver__PacketCapture__DirectoryPath"].ToString());
        Assert.Equal("false", environment["VisionReceiver__PacketCapture__Enabled"].ToString());
        Assert.Contains(
            $"{DockerContainerSpec.OwnerLabel}={DockerContainerSpec.OwnerValue}",
            await GetContainerRuntimeArgsAsync(debugHost));
    }

    /// <summary>比較構成の DebugHost が厳格な準備判定に必要なコンテナー識別情報を受け取ることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonModeConfiguresDebugHostIdentityHandoffForStrictReadiness()
    {
        const string runId = "comparison-debug-host-owned-run";
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--Testing:Diagnostics:RunId=" + runId,
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");

        var debugHost = Assert.IsType<ContainerResource>(Find(appHost, "debug-host"));
        var environment = await GetResourceEnvironmentAsync(debugHost);
        Assert.Equal("true", environment["Testing__IdentityControl__Enabled"].ToString());
        Assert.Equal("debug-host", environment["Testing__IdentityControl__ExpectedRole"].ToString());
        Assert.Equal(runId, environment["Testing__Diagnostics__RunId"].ToString());
        var runtimeArgs = await GetContainerRuntimeArgsAsync(debugHost);
        Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}={runId}", runtimeArgs);
        Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}=debug-host", runtimeArgs);

        await using var services = appHost.Services.BuildServiceProvider();
        Assert.Equal(2, services.GetServices<IHostedService>()
            .OfType<ContainerIdentityHandoffService>().Count());
    }

    /// <summary>DCP エンジンを特定できる比較構成で、Referee Driver の識別情報が引き渡されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonModeConfiguresRefereeIdentityHandoffWhenDcpEngineIsKnown()
    {
        const string runId = "comparison-referee-owned-run";
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--Testing:Diagnostics:RunId=" + runId,
            "--RefereeDriver:Enabled=true",
            "--Testing:ContainerMode=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");

        var refereeDriver = Assert.IsType<ContainerResource>(Find(appHost, "referee-driver"));
        var environment = await GetResourceEnvironmentAsync(refereeDriver);
        Assert.Equal("true", environment["Testing__IdentityControl__Enabled"].ToString());
        Assert.Equal("referee-driver", environment["Testing__IdentityControl__ExpectedRole"].ToString());
        Assert.Equal(runId, environment["Testing__Diagnostics__RunId"].ToString());

        var runtimeArgs = await GetContainerRuntimeArgsAsync(refereeDriver);
        Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}={runId}", runtimeArgs);
        Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}=referee-driver", runtimeArgs);

        await using var services = appHost.Services.BuildServiceProvider();
        Assert.Equal(3, services.GetServices<IHostedService>()
            .OfType<ContainerIdentityHandoffService>().Count());
    }

    /// <summary>再生専用 DebugHost が既存ディレクトリを読み取り専用で使い、ネットワークリソースの起動を伴わないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task DebugHostReplayOnlyUsesExistingDirectoryReadOnlyWithoutStartingNetworkResources()
    {
        var replayDirectory = Path.Combine(Path.GetTempPath(), "duck-debug-host-replay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(replayDirectory);
        var sentinelPath = Path.Combine(replayDirectory, "capture.metadata.json");
        var sentinelBytes = System.Text.Encoding.UTF8.GetBytes("{\"saved\":true}");
        await File.WriteAllBytesAsync(sentinelPath, sentinelBytes);

        try
        {
            using var appHost = await CreateAppHostAsync(
                "--Testing:DebugHost:ReplayOnly=true",
                "--Testing:DebugHost:ReplayDirectoryPath=" + replayDirectory);

            var debugHost = Assert.IsType<ContainerResource>(Assert.Single(appHost.Resources));
            Assert.Equal("debug-host", debugHost.Name);
            AssertLinuxDistribution(
                debugHost,
                "Tracker/Tracker.DebugHost",
                "Tracker.DebugHost.dll",
                "mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca");

            var replayMount = Assert.Single(debugHost.Annotations.OfType<ContainerMountAnnotation>());
            Assert.Equal(Path.GetFullPath(replayDirectory), replayMount.Source);
            Assert.Equal("/data/replay", replayMount.Target);
            Assert.True(replayMount.IsReadOnly);

            var environment = await GetResourceEnvironmentAsync(debugHost);
            Assert.Equal("true", environment["Testing__DebugHost__ReplayOnly"].ToString());
            Assert.Equal("/data/replay", environment["VisionReceiver__PacketCapture__DirectoryPath"].ToString());
            Assert.Equal("false", environment["VisionReceiver__PacketCapture__Enabled"].ToString());
            Assert.Equal("false", environment["Tracker__Enabled"].ToString());
            Assert.Equal("false", environment["Tracker__PublishUdp"].ToString());
            Assert.Equal("false", environment["Tracker__Receive__Enabled"].ToString());
            Assert.DoesNotContain(
                debugHost.Annotations.OfType<EndpointAnnotation>(),
                endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
            Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(sentinelPath));
        }
        finally
        {
            Directory.Delete(replayDirectory, recursive: true);
        }
    }

    /// <summary>再生専用モードと別の AppHost モードを同時に選ぶと、起動を拒否することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task DebugHostReplayOnlyRejectsAnotherSelectedAppHostMode()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                [
                    "--Testing:DebugHost:ReplayOnly=true",
                    "--Testing:VisionSimulationOnly=true",
                    CreateIsolatedOwnershipLockArgument(),
                ]));

        Assert.Contains("cannot be combined", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>ネットワーク名前空間の検査モードと別の AppHost モードを同時に選べないことを確認します。</summary>
    /// <param name="otherMode">名前空間の検査と同時に指定する起動モードです。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("--Testing:RuntimeHostOnly=true")]
    [InlineData("--Testing:VisionSimulationOnly=true")]
    [InlineData("--Testing:GameControllerVisionOnly=true")]
    [InlineData("--Testing:OwnedReconfiguration:Enabled=true")]
    [InlineData("--Testing:DebugHost:ReplayOnly=true")]
    [InlineData("--Testing:Mode=comparison")]
    public async Task NamespaceProbeGenerationRejectsAnotherSelectedAppHostMode(string otherMode)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                [
                    "--Testing:NamespaceProbe:GenerateModel=true",
                    otherMode,
                    CreateIsolatedOwnershipLockArgument(),
                ]));

        Assert.Contains("cannot be combined", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>ネットワーク名前空間の検査設定に真偽値以外を指定すると、入力エラーを返すことを確認します。</summary>
    /// <param name="selection">名前空間の検査設定に渡す無効な値です。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("--Testing:NamespaceProbe:GenerateModel=enabled-ish")]
    [InlineData("--Testing:NamespaceProbe:GenerateModel=")]
    [InlineData("--Testing:NamespaceProbe:GenerateModel=   ")]
    public async Task NamespaceProbeGenerationRejectsInvalidSelectionValue(string selection)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                [
                    selection,
                    CreateIsolatedOwnershipLockArgument(),
                ]));

        Assert.Contains("true or false", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>名前空間の検査構成が所有対象の標準コンテナーを二つ登録し、ホスト側のパスを使わないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task NamespaceProbeGenerationProjectsTwoOwnedStandardContainersWithoutHostPaths()
    {
        var publishDirectory = Path.Combine(Path.GetTempPath(), $"duck-namespace-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(publishDirectory);
        try
        {
            foreach (var fileName in new[]
                     {
                         "Duck.Testing.RefereeDriver.Host.dll",
                         "Duck.Testing.RefereeDriver.Host.deps.json",
                         "Duck.Testing.RefereeDriver.Host.runtimeconfig.json",
                         "Duck.Testing.RefereeDriver.dll",
                         "Duck.Testing.Diagnostics.dll",
                         "Google.Protobuf.dll",
                         "SslProto.dll",
                     })
            {
                await File.WriteAllTextAsync(Path.Combine(publishDirectory, fileName), "fixture");
            }

            var builder = DistributedApplication.CreateBuilder([]);
            var model = await NamespaceProbeModelFactory.AddResourcesAndProjectAsync(
                builder, "model-run_01", publishDirectory);

            Assert.Equal("AppHost resources only; DCP networks are not included", model.ModelStage);
            Assert.Equal(2, model.Resources.Count);
            var owner = Assert.Single(model.Resources, resource => resource.ResourceName == NamespaceProbeModelFactory.OwnerResourceName);
            var follower = Assert.Single(model.Resources, resource => resource.ResourceName == NamespaceProbeModelFactory.FollowerResourceName);
            foreach (var resource in model.Resources)
            {
                Assert.Equal(nameof(ContainerResource), resource.ResourceType);
                Assert.Equal(NamespaceProbeModelFactory.AspNetImage, resource.Image);
                Assert.Equal(NamespaceProbeModelFactory.AspNetImageSha256, resource.ImageSha256);
                Assert.Equal("Never", resource.ImagePullPolicy);
                Assert.Contains("dotnet", resource.Arguments);
                Assert.Contains("/app/Duck.Testing.RefereeDriver.Host.dll", resource.Arguments);
                Assert.Contains("--RefereeDriver:Enabled=false", resource.Arguments);
                Assert.Single(resource.Mounts);
                Assert.Equal("/app", resource.Mounts[0].Target);
                Assert.True(resource.Mounts[0].IsReadOnly);
            }

            Assert.Contains("--urls=http://0.0.0.0:39110", owner.Arguments);
            Assert.Contains("--label", owner.RuntimeArguments);
            Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}=model-run_01", owner.RuntimeArguments);
            Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}={NamespaceProbeModelFactory.OwnerRole}", owner.RuntimeArguments);
            var ownerEndpoint = Assert.Single(owner.Endpoints);
            Assert.Null(ownerEndpoint.HostPort);
            Assert.Equal(NamespaceProbeModelFactory.OwnerPort, ownerEndpoint.TargetPort);
            Assert.Equal("127.0.0.1", ownerEndpoint.TargetHost);

            Assert.Contains("--urls=http://0.0.0.0:39111", follower.Arguments);
            Assert.Contains("--network", follower.RuntimeArguments);
            Assert.Contains($"container:{owner.ContainerName}", follower.RuntimeArguments);
            Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}=model-run_01", follower.RuntimeArguments);
            Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}={NamespaceProbeModelFactory.FollowerRole}", follower.RuntimeArguments);
            Assert.Empty(follower.Endpoints);
            Assert.Contains(NamespaceProbeModelFactory.OwnerResourceName, follower.WaitForStart);

            var json = NamespaceProbeModelFactory.Serialize(model);
            Assert.DoesNotContain(publishDirectory, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("NetworkSettings", json, StringComparison.Ordinal);

        }
        finally
        {
            Directory.Delete(publishDirectory, recursive: true);
        }
    }

    /// <summary>ブリッジの検査構成が既定ネットワークを使用し、名前空間を共有する起動引数を追加しないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task BridgeProbeUsesDefaultNetworkWithoutNamespaceArgs()
    {
        var publishDirectory = Path.Combine(Path.GetTempPath(), $"duck-bridge-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(publishDirectory);
        try
        {
            foreach (var fileName in new[]
                     {
                         "Duck.Testing.RefereeDriver.Host.dll",
                         "Duck.Testing.RefereeDriver.Host.deps.json",
                         "Duck.Testing.RefereeDriver.Host.runtimeconfig.json",
                         "Duck.Testing.RefereeDriver.dll",
                         "Duck.Testing.Diagnostics.dll",
                         "Google.Protobuf.dll",
                         "SslProto.dll",
                     })
            {
                await File.WriteAllTextAsync(Path.Combine(publishDirectory, fileName), "fixture");
            }

            var builder = DistributedApplication.CreateBuilder([]);
            var model = await NamespaceProbeModelFactory.AddResourcesAndProjectAsync(
                builder,
                "bridge-run_01",
                publishDirectory,
                NamespaceProbeModelFactory.NetworkMode.DefaultBridge);
            var owner = Assert.Single(model.Resources,
                resource => resource.ResourceName == NamespaceProbeModelFactory.OwnerResourceName);
            var follower = Assert.Single(model.Resources,
                resource => resource.ResourceName == NamespaceProbeModelFactory.FollowerResourceName);

            Assert.Equal(2, model.Resources.Count);
            Assert.Equal(nameof(ContainerResource), owner.ResourceType);
            Assert.Equal(nameof(ContainerResource), follower.ResourceType);
            Assert.Equal(NamespaceProbeModelFactory.AspNetImageSha256, owner.ImageSha256);
            Assert.Equal(NamespaceProbeModelFactory.AspNetImageSha256, follower.ImageSha256);
            Assert.Equal(NamespaceProbeModelFactory.AspNetImage, owner.Image);
            Assert.Equal(NamespaceProbeModelFactory.AspNetImage, follower.Image);
            Assert.Equal("Never", owner.ImagePullPolicy);
            Assert.Equal("Never", follower.ImagePullPolicy);
            Assert.Single(owner.Mounts);
            Assert.True(owner.Mounts[0].IsReadOnly);
            Assert.Single(follower.Mounts);
            Assert.True(follower.Mounts[0].IsReadOnly);
            Assert.Null(owner.Endpoints.Single().HostPort);
            Assert.Equal("127.0.0.1", owner.Endpoints.Single().TargetHost);
            Assert.Equal(NamespaceProbeModelFactory.OwnerPort, owner.Endpoints.Single().TargetPort);
            Assert.Empty(follower.Endpoints);
            Assert.DoesNotContain("--network", follower.RuntimeArguments);
            Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}=bridge-run_01", owner.RuntimeArguments);
            Assert.Contains($"{ContainerIdentityExecHandoff.RunIdLabel}=bridge-run_01", follower.RuntimeArguments);
            Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}={NamespaceProbeModelFactory.OwnerRole}", owner.RuntimeArguments);
            Assert.Contains($"{ContainerIdentityExecHandoff.RoleLabel}={NamespaceProbeModelFactory.FollowerRole}", follower.RuntimeArguments);
            Assert.Contains(NamespaceProbeModelFactory.OwnerResourceName, follower.WaitForStart);
        }
        finally
        {
            Directory.Delete(publishDirectory, recursive: true);
        }
    }

    /// <summary>名前空間の検査を明示的に無効にしても、既存のリソース選択が変わらないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task NamespaceProbeGenerationFalseLeavesExistingResourceSelectionUnchanged()
    {
        using var defaultAppHost = await CreateAppHostAsync();
        using var disabledAppHost = await CreateAppHostAsync("--Testing:NamespaceProbe:GenerateModel=false");

        Assert.Equal(
            defaultAppHost.Resources.Select(resource => (resource.Name, resource.GetType())).OrderBy(resource => resource.Name),
            disabledAppHost.Resources.Select(resource => (resource.Name, resource.GetType())).OrderBy(resource => resource.Name));
    }

    /// <summary>検査に必要な既存の発行出力が見つからない場合、リソースを追加する前に起動を拒否することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task NamespaceProbeGenerationRejectsMissingExistingPublishOutputBeforeAddingResources()
    {
        var builder = DistributedApplication.CreateBuilder([]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NamespaceProbeModelFactory.AddResourcesAndProjectAsync(
                builder,
                "model-run_02",
                Path.Combine(Path.GetTempPath(), $"missing-namespace-probe-{Guid.NewGuid():N}")));

        Assert.Contains("missing", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(builder.Resources);
    }

    /// <summary>Referee Driver を明示的に選ぶと固定の発行出力が使われ、Game Controller には内部アドレスで接続することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ExplicitRefereeDriverSelectionUsesPinnedPublishOutputAndInternalGameControllerAddress()
    {
        using var defaultAppHost = await CreateAppHostAsync();
        Assert.DoesNotContain(defaultAppHost.Resources, resource => resource.Name == "referee-driver");

        using var selectedDefaultInterfaceAppHost = await CreateAppHostAsync(
            "--RefereeDriver:Enabled=true",
            "--Testing:ContainerMode=true");
        var defaultInterfaceDriver = Assert.IsType<ContainerResource>(Find(selectedDefaultInterfaceAppHost, "referee-driver"));
        var defaultInterfaceEnvironment = await GetResourceEnvironmentAsync(defaultInterfaceDriver);
        Assert.DoesNotContain("RefereeDriver__InterfaceAddress", defaultInterfaceEnvironment.Keys);

        using var selectedAppHost = await CreateAppHostAsync(
            "--RefereeDriver:Enabled=true",
            "--Testing:RefereeDriver:InterfaceAddress=192.0.2.10",
            "--Testing:ContainerMode=true");
        var refereeDriver = Assert.IsType<ContainerResource>(Find(selectedAppHost, "referee-driver"));
        AssertLinuxDistribution(
            refereeDriver,
            "Testing/Duck.Testing.RefereeDriver.Host",
            "Duck.Testing.RefereeDriver.Host.dll",
            "mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca");
        var environment = await GetResourceEnvironmentAsync(refereeDriver);

        Assert.Equal("true", environment["RefereeDriver__Enabled"].ToString());
        Assert.Equal("ws://game-controller:8082/api/control", environment["RefereeDriver__GameControllerUri"].ToString());
        Assert.Equal("192.0.2.10", environment["RefereeDriver__InterfaceAddress"].ToString());
        Assert.Equal("true", environment["Testing__ContainerMode"].ToString());
        Assert.DoesNotContain(
            refereeDriver.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
    }

    /// <summary>比較構成が固定の外部 Tracker と観測側を追加しても、審判情報の送信元が増えないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonModeAddsPinnedExternalTrackersAndObserverWithoutAnotherRefereeProducer()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--RefereeDriver:Enabled=true",
            "--Testing:ContainerMode=true");

        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        Assert.DoesNotContain(simulator.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp && endpoint.TargetPort == 10300);
        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var cm4 = Assert.IsType<ContainerResource>(Find(appHost, "cm4-sim"));
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var tigers = Assert.IsType<ContainerResource>(Find(appHost, "tracker-tigers"));
        var erForce = Assert.IsType<ContainerResource>(Find(appHost, "tracker-erforce"));
        var debugHost = Assert.IsType<ContainerResource>(Find(appHost, "debug-host"));
        var refereeDriver = Assert.IsType<ContainerResource>(Find(appHost, "referee-driver"));
        var simulatorControlRelay = Assert.IsType<ContainerResource>(Find(appHost, "simulator-control-relay"));
        var simulatorControlEndpoint = Assert.Single(
            simulatorControlRelay.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Name == "http");
        Assert.Equal(39111, simulatorControlEndpoint.TargetPort);
        Assert.Null(simulatorControlEndpoint.Port);
        Assert.Equal("127.0.0.1", simulatorControlEndpoint.TargetHost);
        var refereeHttp = Assert.Single(
            refereeDriver.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Name == "http");
        Assert.Equal(39110, refereeHttp.TargetPort);
        Assert.Null(refereeHttp.Port);
        Assert.Equal("127.0.0.1", refereeHttp.TargetHost);
        Assert.False(refereeHttp.IsProxied);
        var resources = new[] { simulator, gameController, crane, cm4, duck, tigers, erForce, debugHost, refereeDriver, simulatorControlRelay };

        string? sharedStackId = null;
        string? sharedRunId = null;
        foreach (var resource in resources)
        {
            var runtimeArgs = await GetContainerRuntimeArgsAsync(resource);
            Assert.DoesNotContain("--network", runtimeArgs);
            var stackLabel = Assert.Single(runtimeArgs, argument => argument.StartsWith("duck.aspire.stack=", StringComparison.Ordinal));
            var runLabel = Assert.Single(runtimeArgs, argument => argument.StartsWith("duck.aspire.run=", StringComparison.Ordinal));
            Assert.Equal(sharedStackId ??= stackLabel["duck.aspire.stack=".Length..], stackLabel["duck.aspire.stack=".Length..]);
            Assert.Equal(sharedRunId ??= runLabel["duck.aspire.run=".Length..], runLabel["duck.aspire.run=".Length..]);
            Assert.Contains($"duck.aspire.resource={resource.Name}", runtimeArgs);
            Assert.DoesNotContain(resource.Annotations.OfType<EndpointAnnotation>(),
                endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
        }

        Assert.NotNull(sharedStackId);
        Assert.NotNull(sharedRunId);
        Assert.Equal(
            ["tini", "--", "./bin/simulator-cli", "-g", "2020B", "--realism", "None", "--ibis-port", "12346", "--ibis-team-color", "yellow"],
            await GetArgumentsAsync(simulator, callbackLimit: 1));
        Assert.Equal(
            ["-visionAddress", "224.5.23.2:10020", "-trackerAddress", "224.5.23.2:11010", "-publishAddress", "224.5.23.1:11003", "-address", ":8082"],
            await GetArgumentsAsync(gameController));
        Assert.Contains(crane.Annotations.OfType<HealthCheckAnnotation>(), annotation => annotation.Key == "dcp-crane-service-ready");
        Assert.Contains(cm4.Annotations.OfType<HealthCheckAnnotation>(), annotation => annotation.Key == "dcp-cm4-sim-service-ready");

        Assert.Equal(
            ["--headless", "--visionAddress", "224.5.23.2:10020", "--refereeAddress", "224.5.23.1:11003", "--moduli", "simulation_protocol_comparison"],
            await GetArgumentsAsync(tigers));
        var protocolMount = Assert.Single(tigers.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Equal("/Sumatra/config/moduli/simulation_protocol_comparison.xml", protocolMount.Target);
        Assert.True(protocolMount.IsReadOnly);
        var protocol = XDocument.Load(protocolMount.Source);
        var refereeProperties = protocol.Descendants("module")
            .Single(module => (string?)module.Attribute("id") == "edu.tigers.sumatra.referee.AReferee")
            .Element("properties");
        Assert.Equal("NETWORK", (string?)refereeProperties?.Element("source"));
        Assert.Equal("11003", (string?)refereeProperties?.Element("port"));
        Assert.Equal("false", (string?)refereeProperties?.Element("gameController"));
        Assert.Equal("false", (string?)refereeProperties?.Element("publishRefereeMessages"));

        var cameraProperties = protocol.Descendants("module")
            .Single(module => (string?)module.Attribute("id") == "edu.tigers.sumatra.cam.ACam")
            .Element("properties");
        Assert.Equal("10020", (string?)cameraProperties?.Element("port"));

        var trackerProperties = protocol.Descendants("module")
            .Single(module => (string?)module.Attribute("id") == "edu.tigers.sumatra.wp.exporter.VisionTrackerSender")
            .Element("properties");
        Assert.Equal("224.5.23.2", (string?)trackerProperties?.Element("address"));
        Assert.Equal("11010", (string?)trackerProperties?.Element("port"));
        Assert.Equal(
            ["--vision-port", "10020", "--tracker-port", "11010", "--gc-port", "11003"],
            await GetArgumentsAsync(erForce));

        AssertWaits(tigers, (simulator, WaitType.WaitUntilHealthy), (gameController, WaitType.WaitUntilHealthy));
        AssertWaits(erForce, (simulator, WaitType.WaitUntilHealthy), (gameController, WaitType.WaitUntilHealthy));
        AssertWaits(refereeDriver, (gameController, WaitType.WaitUntilHealthy));

        var debugHostEnvironment = await GetResourceEnvironmentAsync(debugHost);
        Assert.Equal("224.5.23.2", debugHostEnvironment["VisionReceiver__MulticastAddress"]);
        Assert.Equal("10020", debugHostEnvironment["VisionReceiver__Port"]);
        Assert.Equal("false", debugHostEnvironment["Tracker__Enabled"]);
        Assert.Equal("false", debugHostEnvironment["Tracker__PublishUdp"]);
        Assert.Equal("true", debugHostEnvironment["Tracker__Receive__Enabled"]);
        Assert.Equal("224.5.23.2", debugHostEnvironment["Tracker__Receive__MulticastAddress"]);
        Assert.Equal("11010", debugHostEnvironment["Tracker__Receive__Port"]);
        Assert.Equal("debug-host-observer", debugHostEnvironment["Tracker__Uuid"]);
        Assert.Equal("debug-host-observer", debugHostEnvironment["Tracker__SourceName"]);
        Assert.Equal("comparison", debugHostEnvironment["Testing__Mode"]);
        Assert.Equal("true", debugHostEnvironment["Testing__ContainerMode"]);
        Assert.Single(debugHost.Annotations.OfType<HealthCheckAnnotation>());
        var debugHttp = Assert.Single(
            debugHost.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Name == "http");
        Assert.Null(debugHttp.Port);
        Assert.Equal(8080, debugHttp.TargetPort);
        Assert.Equal("127.0.0.1", debugHttp.TargetHost);
        Assert.False(debugHttp.IsProxied);
        AssertWaits(debugHost,
            (simulator, WaitType.WaitUntilStarted),
            (duck, WaitType.WaitUntilStarted),
            (tigers, WaitType.WaitUntilStarted),
            (erForce, WaitType.WaitUntilStarted));

        var refereeProducers = new List<string>();
        foreach (var resource in resources)
        {
            var resourceArgs = await GetArgumentsAsync(resource, callbackLimit: resource.Name == "simulator" ? 1 : null);
            for (var index = 0; index + 1 < resourceArgs.Length; index++)
            {
                if (resourceArgs[index] == "-publishAddress" && resourceArgs[index + 1] == "224.5.23.1:11003")
                    refereeProducers.Add(resource.Name);
            }
        }

        Assert.Equal(["game-controller"], refereeProducers);
    }

    /// <summary>試合用データが TIGERs の設定と親善試合開始時の停止状態を保持することを確認します。</summary>
    [Fact]
    public void MatchFixturesKeepTigersConfigurationAndInitialFriendlyStopState()
    {
        var fixtureDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match");
        var protocol = XDocument.Load(Path.Combine(fixtureDirectory, "simulation_protocol_tigers.xml"));
        var refereeProperties = protocol.Descendants("module")
            .Single(module => (string?)module.Attribute("id") == "edu.tigers.sumatra.referee.AReferee")
            .Element("properties");
        Assert.Equal("NETWORK", (string?)refereeProperties?.Element("source"));
        Assert.Equal("11003", (string?)refereeProperties?.Element("port"));
        Assert.Equal("false", (string?)refereeProperties?.Element("gameController"));
        var matchConfig = File.ReadAllText(Path.Combine(fixtureDirectory, "ssl-game-controller-match.yaml"));
        Assert.Contains("state-store-file: /tmp/state-store.json.stream", matchConfig, StringComparison.Ordinal);
        Assert.Contains("half-duration: 45s", matchConfig, StringComparison.Ordinal);
        Assert.Contains("half-duration: 30s", matchConfig, StringComparison.Ordinal);

        using var state = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(fixtureDirectory, "state-store-initial.json.stream")));
        var matchState = state.RootElement.GetProperty("state");
        Assert.Equal("STOP", matchState.GetProperty("command").GetProperty("type").GetString());
        Assert.Equal("STOP", matchState.GetProperty("gameState").GetProperty("type").GetString());
        var teams = matchState.GetProperty("teamState");
        Assert.Equal("TIGERs Mannheim", teams.GetProperty("BLUE").GetProperty("name").GetString());
        Assert.Equal("ibis", teams.GetProperty("YELLOW").GetProperty("name").GetString());
        Assert.Equal("FRIENDLY", matchState.GetProperty("matchType").GetString());
    }

    /// <summary>標準モードで比較モード専用のリソースが追加されないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task BaseModeDoesNotAddComparisonOnlyResources()
    {
        using var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
            [CreateIsolatedOwnershipLockArgument()]);

        Assert.DoesNotContain(appHost.Resources, resource => resource.Name is "tracker-tigers" or "tracker-erforce" or "debug-host");
    }

    /// <summary>試合モードで Simulator と Game Controller の設定および試合用データが固定されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task MatchModePinsSimulatorGameControllerAndFixtureConfiguration()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=match", "--Testing:Diagnostics:RunId=issue46-model-test");

        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        var simulatorImage = Assert.Single(simulator.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli", simulatorImage.Image);
        Assert.Null(simulatorImage.Tag);
        Assert.Equal("9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554", simulatorImage.SHA256);
        Assert.Equal(
            ["tini", "--", "./bin/simulator-cli", "-g", "2020B", "--realism", "None", "--ibis-port", "12346", "--ibis-team-color", "yellow"],
            await GetArgumentsAsync(simulator, callbackLimit: 1));

        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        var gameControllerImage = Assert.Single(gameController.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("robocupssl/ssl-game-controller", gameControllerImage.Image);
        Assert.Null(gameControllerImage.Tag);
        Assert.Equal("2c0a03394c37541b6d4df8ec5f97207c70b6ddbe553e04bc4c049ffc58b02ef4", gameControllerImage.SHA256);
        Assert.Equal(
            ["-visionAddress", "224.5.23.2:10020", "-trackerAddress", "224.5.23.2:11010", "-publishAddress", "224.5.23.1:11003", "-address", ":8082"],
            await GetArgumentsAsync(gameController));

        var controlEndpoint = Assert.Single(
            gameController.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Name == "game-controller-control");
        Assert.Null(controlEndpoint.Port);
        Assert.Equal(8082, controlEndpoint.TargetPort);
        Assert.Equal("127.0.0.1", controlEndpoint.TargetHost);
        Assert.False(controlEndpoint.IsProxied);
        Assert.DoesNotContain(
            gameController.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);

        var mounts = gameController.Annotations.OfType<ContainerMountAnnotation>().ToArray();
        Assert.Equal(3, mounts.Length);
        var matchConfig = Assert.Single(mounts, mount => mount.Target == "/config/ssl-game-controller.yaml");
        Assert.NotNull(matchConfig.Source);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "match", "ssl-game-controller-match.yaml")),
            Path.GetFullPath(matchConfig.Source!));
        Assert.True(matchConfig.IsReadOnly);
        var initialState = Assert.Single(mounts, mount => mount.Target == "/tmp/state-store.json.stream");
        Assert.NotNull(initialState.Source);
        var stateStoreKey = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("issue46-model-test")))
            .ToLowerInvariant();
        var expectedStateStorePath = Path.Combine(
            Path.GetTempPath(), "duck-aspire-match-state", $"{stateStoreKey}.json.stream");
        Assert.Equal(Path.GetFullPath(expectedStateStorePath), Path.GetFullPath(initialState.Source!));
        Assert.Equal(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "match", "state-store-initial.json.stream")),
            File.ReadAllText(initialState.Source!));
        Assert.False(initialState.IsReadOnly);
        var engineConfig = Assert.Single(mounts, mount => mount.Target == "/tmp/match-engine.json");
        var expectedEngineConfigPath = Path.Combine(
            Path.GetTempPath(), "duck-aspire-match-state", $"{stateStoreKey}.engine.json");
        Assert.Equal(Path.GetFullPath(expectedEngineConfigPath), Path.GetFullPath(engineConfig.Source!));
        Assert.Equal("{\"autoContinue\":false}", File.ReadAllText(engineConfig.Source!).Trim());
        Assert.False(engineConfig.IsReadOnly);
        Assert.Contains(
            "config-filename: /tmp/match-engine.json",
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "match", "ssl-game-controller-match.yaml")),
            StringComparison.Ordinal);

        var producerResources = new List<string>();
        foreach (var resource in new IResourceWithArgs[]
        {
            simulator,
            gameController,
            Assert.IsType<ContainerResource>(Find(appHost, "crane")),
            Assert.IsType<ContainerResource>(Find(appHost, "duck")),
        })
        {
            var arguments = await GetArgumentsAsync(resource, callbackLimit: resource.Name == "simulator" ? 1 : null);
            for (var index = 0; index + 1 < arguments.Length; index++)
            {
                if (arguments[index] == "-publishAddress" && arguments[index + 1] == "224.5.23.1:11003")
                {
                    producerResources.Add(resource.Name);
                }
            }
        }

        Assert.Equal(["game-controller"], producerResources);
    }

    /// <summary>エージェントなしでも試合モデルの構成は作成でき、起動前の検査で不足を検出することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task MatchModelCanComposeWithoutAgentButMissingAgentFailsItsPreflight()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=match");

        Assert.Contains(appHost.Resources, resource => resource.Name == "autoref-tigers");
        var autoRef = Assert.IsType<ContainerResource>(Find(appHost, "autoref-tigers"));
        var configuredAgentPath = Path.Combine(AppContext.BaseDirectory, "autoref-game-log-agent.jar");
        if (File.Exists(configuredAgentPath))
        {
            await GetResourceEnvironmentAsync(autoRef);
        }
        else
        {
            var callbackFailure = await Assert.ThrowsAsync<FileNotFoundException>(
                () => GetResourceEnvironmentAsync(autoRef));
            Assert.Contains("Match mode requires the AutoRef native game-log activation agent.", callbackFailure.Message);
            Assert.Equal(configuredAgentPath, callbackFailure.FileName);
        }

        var missingAgentPath = Path.Combine(Path.GetTempPath(), $"missing-autoref-agent-{Guid.NewGuid():N}.jar");
        var exception = Assert.Throws<FileNotFoundException>(
            () => AutoRefGameLogAgent.RequireAvailable(missingAgentPath));
        Assert.Contains("Match mode requires the AutoRef native game-log activation agent.", exception.Message);
        Assert.Equal(missingAgentPath, exception.FileName);
    }

    /// <summary>DCP の試合で明示的に無効にしたときだけ、Crane に録画停止を指定することを確認します。</summary>
    /// <param name="enabled">未指定、録画あり、または録画なしの指定です。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData(null)]
    [InlineData("true")]
    [InlineData("false")]
    public async Task MatchModeOptsOutOfCraneRecordingOnlyWhenRequested(string? enabled)
    {
        using var appHost = enabled is null
            ? await CreateAppHostAsync("--Testing:Mode=match")
            : await CreateAppHostAsync("--Testing:Mode=match", $"--Testing:Match:CraneRecordingEnabled={enabled}");
        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var command = (await GetArgumentsAsync(crane))[^1];
        if (enabled == "false")
            Assert.EndsWith(" record:=false", command, StringComparison.Ordinal);
        else
            Assert.DoesNotContain(" record:=", command, StringComparison.Ordinal);
    }

    /// <summary>試合モードの Crane が Simulator 用パケット変換を使わず、CM4 を経由することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task MatchModeRoutesCraneThroughCm4WithoutSimulatorPacketAdapter()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=match");

        foreach (var name in new[] { "simulator", "game-controller", "crane", "duck" })
        {
            Assert.IsType<ContainerResource>(Find(appHost, name));
        }

        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var environment = await GetResourceEnvironmentAsync(duck);
        Assert.Equal("match", environment["Testing__Mode"].ToString());
        Assert.DoesNotContain("RuntimeHost__MatchRecording__DirectoryPath", environment.Keys);
        Assert.Empty(duck.Annotations.OfType<ContainerMountAnnotation>());

        Assert.DoesNotContain(appHost.Resources, resource => resource.Name is "tracker-tigers" or "tracker-erforce");

        var simulator = Find(appHost, "simulator");
        var gameController = Find(appHost, "game-controller");
        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var craneImage = Assert.Single(crane.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/crane", craneImage.Image);
        Assert.Null(craneImage.Tag);
        Assert.Equal("40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b", craneImage.SHA256);
        var craneArguments = await GetArgumentsAsync(crane);
        Assert.Contains("team:=ibis", craneArguments[^1], StringComparison.Ordinal);
        var craneEnvironment = await GetResourceEnvironmentAsync(crane);
        Assert.DoesNotContain("PLANNER", craneEnvironment.Keys);
        Assert.DoesNotContain("planner:=", craneArguments[^1], StringComparison.Ordinal);
        Assert.Equal("12345", craneEnvironment["CRANE_TARGET_PORT"].ToString());
        Assert.Equal("cm4-sim", craneEnvironment[CraneTargetAddressSettings.TargetAddressEnvironmentKey].ToString());
        Assert.Equal("cm4-sim", craneEnvironment[CraneTargetAddressSettings.ExpectedResourceEnvironmentKey].ToString());
        Assert.DoesNotContain("FEEDBACK_SIM_MODE", craneEnvironment.Keys);
        Assert.Equal("true", craneEnvironment["DUCK_CRANE_IBIS_PACKET_ADAPTER"].ToString());
        Assert.DoesNotContain("DUCK_CRANE_SIMULATOR_PACKET_ADAPTER", craneEnvironment.Keys);
        Assert.Contains(
            crane.Annotations.OfType<ContainerMountAnnotation>(),
            mount => mount.Target == CraneTargetAddressSettings.ScriptMountTarget && mount.IsReadOnly);
        Assert.Contains(CraneTargetAddressSettings.ScriptMountTarget, craneArguments[^1], StringComparison.Ordinal);
        Assert.Contains("sim:=true", craneArguments[^1], StringComparison.Ordinal);
        AssertArgumentValue(
            await GetArgumentsAsync(Assert.IsType<ContainerResource>(simulator), callbackLimit: 1),
            "--ibis-port",
            "12346");
        var cm4Simulator = Assert.IsType<ContainerResource>(Find(appHost, "cm4-sim"));
        var cm4Arguments = await GetArgumentsAsync(cm4Simulator);
        AssertArgumentValue(cm4Arguments, "--in-port", "12345");
        AssertArgumentValue(cm4Arguments, "--out-port", "12346");
        var duckEnvironment = await GetResourceEnvironmentAsync(duck);
        Assert.Equal("false", duckEnvironment["Tracker__PublishUdp"].ToString());
        Assert.DoesNotContain(
            duck.Annotations.OfType<EndpointAnnotation>(),
            endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp && endpoint.TargetPort == 11010);

        AssertSingleWait(duck, simulator, WaitType.WaitUntilStarted);
        AssertWaits(
            crane,
            (duck, WaitType.WaitUntilStarted),
            (gameController, WaitType.WaitUntilHealthy),
            (cm4Simulator, WaitType.WaitUntilStarted));

        foreach (var name in new[] { "simulator", "game-controller", "crane", "duck", "tigers-blue", "autoref-tigers", "ssl-log-recorder", "match-controller" })
        {
            var resource = Assert.IsType<ContainerResource>(Find(appHost, name));
            Assert.Contains(
                $"{DockerContainerSpec.OwnerLabel}={DockerContainerSpec.OwnerValue}",
                await GetContainerRuntimeArgsAsync(resource));
        }
    }

    /// <summary>明示した試合録画だけを試行固有のホスト出力先へ保存できるよう Duck に渡すことを確認します。</summary>
    [Fact]
    public async Task MatchRecordingOptInMountsTrialDirectoryAndConfiguresRuntimeHost()
    {
        var stackId = $"issue177-{Guid.NewGuid():N}";
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=match",
            "--Testing:MatchRecording:Enabled=true",
            $"--Testing:StackOwnership:StackId={stackId}");

        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var environment = await GetResourceEnvironmentAsync(duck);
        Assert.Equal("/recordings", environment["RuntimeHost__MatchRecording__DirectoryPath"].ToString());

        var mount = Assert.Single(duck.Annotations.OfType<ContainerMountAnnotation>());
        var expectedHostDirectory = Path.Combine(
            Path.GetTempPath(), "duck-aspire-match-results", stackId, "duck-recordings");
        Assert.Equal(Path.GetFullPath(expectedHostDirectory), Path.GetFullPath(mount.Source!));
        Assert.Equal("/recordings", mount.Target);
        Assert.False(mount.IsReadOnly);
        Assert.True(Directory.Exists(expectedHostDirectory));
    }

    /// <summary>CM4 を必要とするプランナーを試合モードで選ぶと、CM4 リソースが追加されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task MatchModeAddsCm4WhenSelectedPlannerRequiresIt()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=match", "--Testing:Crane:Planner=visibility_graph");

        Assert.Contains(appHost.Resources, resource => resource.Name == "cm4-sim");
        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        Assert.Equal("cm4-sim", (await GetResourceEnvironmentAsync(crane))[
            CraneTargetAddressSettings.ExpectedResourceEnvironmentKey].ToString());
    }

    /// <summary>試合運営コントローラーが必須の試合リソースの準備を待って開始するよう構成されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task MatchModeComposesLifecycleControllerAfterRequiredMatchResources()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=match",
            "--Testing:RefereeDriver:InterfaceAddress=192.0.2.10",
            "--Testing:Diagnostics:RunId=issue49-model-test");

        var controller = Assert.IsType<ContainerResource>(Find(appHost, "match-controller"));
        var environment = await GetResourceEnvironmentAsync(controller);
        Assert.Equal("true", environment["RefereeDriver__Enabled"].ToString());
        Assert.Equal("192.0.2.10", environment["RefereeDriver__InterfaceAddress"].ToString());
        Assert.Equal("true", environment["MatchController__Enabled"].ToString());
        Assert.Equal("true", environment["MatchController__SimulationControlRelayEnabled"].ToString());
        Assert.Equal("simulator", environment["MatchController__SimulatorHost"].ToString());
        Assert.Equal("http://duck:39108/health/vision", environment["MatchController__VisionHealthUri"].ToString());
        Assert.Equal("/match-results/match-result.json", environment["MatchController__ResultPath"].ToString());
        Assert.Equal("/match-results/participant-status.json", environment["MatchController__ParticipantStatusPath"].ToString());
        Assert.Contains("tigers-blue", environment["MatchController__ParticipantResources"].ToString());

        var resultMount = Assert.Single(controller.Annotations.OfType<ContainerMountAnnotation>(),
            mount => mount.Target == "/match-results");
        Assert.False(resultMount.IsReadOnly);

        var tigers = Assert.IsType<ContainerResource>(Find(appHost, "tigers-blue"));
        var sumatraUser = Assert.Single(tigers.Annotations.OfType<ContainerMountAnnotation>(),
            mount => mount.Target == "/Sumatra/config/user.xml");
        Assert.NotNull(sumatraUser.Source);
        Assert.Contains("<staticHostname>match-controller</staticHostname>",
            await File.ReadAllTextAsync(sumatraUser.Source!), StringComparison.Ordinal);

        AssertWaits(
            controller,
            (Find(appHost, "simulator"), WaitType.WaitUntilHealthy),
            (Find(appHost, "game-controller"), WaitType.WaitUntilHealthy),
            (Find(appHost, "crane"), WaitType.WaitUntilHealthy),
            (Find(appHost, "duck"), WaitType.WaitUntilHealthy),
            (Find(appHost, "tigers-blue"), WaitType.WaitUntilStarted),
            (Find(appHost, "autoref-tigers"), WaitType.WaitUntilStarted),
            (Find(appHost, "ssl-log-recorder"), WaitType.WaitUntilStarted));

        var simulatorImage = Assert.Single(Find(appHost, "simulator").Annotations.OfType<ContainerImageAnnotation>());
        Assert.Null(simulatorImage.Tag);
        Assert.Equal("9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554", simulatorImage.SHA256);
        var gameControllerImage = Assert.Single(Find(appHost, "game-controller").Annotations.OfType<ContainerImageAnnotation>());
        Assert.Null(gameControllerImage.Tag);
        Assert.Equal("2c0a03394c37541b6d4df8ec5f97207c70b6ddbe553e04bc4c049ffc58b02ef4", gameControllerImage.SHA256);
        var craneImage = Assert.Single(Find(appHost, "crane").Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/crane", craneImage.Image);
        Assert.Null(craneImage.Tag);
        Assert.Equal("40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b", craneImage.SHA256);
    }

    /// <summary>準備確認だけの試合モードでは参加者を登録し、試合進行ワーカーを登録しないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchReadinessOnlyModeRegistersParticipantsWithoutControlWorker(bool requirePreparedInputs)
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=match",
            "--Testing:MatchReadinessOnly=true",
            $"--Testing:Match:RequirePreparedInputs={requirePreparedInputs}",
            "--Testing:Diagnostics:RunId=issue114-readiness-only-model-test");

        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "match-controller");
        Assert.Contains(appHost.Resources, resource => resource.Name == "tigers-blue");
        Assert.Contains(appHost.Resources, resource => resource.Name == "autoref-tigers");
        Assert.Contains(appHost.Resources, resource => resource.Name == "ssl-log-recorder");
        Assert.Contains(appHost.Resources, resource => resource.Name == "simulator");
        Assert.Contains(appHost.Resources, resource => resource.Name == "game-controller");
        Assert.Contains(appHost.Resources, resource => resource.Name == "crane");
        Assert.Contains(appHost.Resources, resource => resource.Name == "duck");
    }

    /// <summary>Desktop Bridge を設定した試合モードで、コントローラーへコンテナー識別情報を引き渡すことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task MatchModeHandsOffTheControllerContainerIdentityWhenDesktopBridgeIsConfigured()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=match",
            "--Testing:Diagnostics:RunId=issue49-identity-model-test",
            "--Testing:IdentityControl:DesktopBridgeEnabled=true",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");

        var controller = Assert.IsType<ContainerResource>(Find(appHost, "match-controller"));
        var environment = await GetResourceEnvironmentAsync(controller);
        Assert.Equal("true", environment["Testing__IdentityControl__Enabled"].ToString());
        Assert.Equal("match-controller", environment["Testing__IdentityControl__ExpectedRole"].ToString());
        Assert.Equal("issue49-identity-model-test", environment["Testing__Diagnostics__RunId"].ToString());
    }

    /// <summary>試合モードで TIGERs AutoRef とログ記録側が同じ DCP ブリッジに参加することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task MatchModeRegistersTigersAutoRefAndLogRecorderOnSharedDcpBridge()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=match");

        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var duckEnvironment = await GetResourceEnvironmentAsync(duck);
        Assert.Equal("true", duckEnvironment["Tracker__Receive__Enabled"].ToString());
        Assert.Equal("224.5.23.2", duckEnvironment["Tracker__Receive__MulticastAddress"].ToString());
        Assert.Equal("11010", duckEnvironment["Tracker__Receive__Port"].ToString());

        var tigers = Assert.IsType<ContainerResource>(Find(appHost, "tigers-blue"));
        var tigersImage = Assert.Single(tigers.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("tigersmannheim/sumatra", tigersImage.Image);
        Assert.Null(tigersImage.Tag);
        Assert.Equal("0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c", tigersImage.SHA256);
        Assert.Equal(
            ["--headless", "--aiBlue", "--visionAddress", "224.5.23.2:10020", "--refereeAddress", "224.5.23.1:11003", "--matchStats", "--moduli", "simulation_protocol"],
            await GetArgumentsAsync(tigers));
        var sumatraMounts = tigers.Annotations.OfType<ContainerMountAnnotation>().ToArray();
        Assert.Equal(2, sumatraMounts.Length);
        var sumatraConfig = Assert.Single(sumatraMounts, mount => mount.Target == "/Sumatra/config/moduli/simulation_protocol.xml");
        Assert.Equal(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "match", "simulation_protocol_tigers.xml")),
            Path.GetFullPath(sumatraConfig.Source!));
        Assert.True(sumatraConfig.IsReadOnly);
        var sumatraUserConfig = Assert.Single(sumatraMounts, mount => mount.Target == "/Sumatra/config/user.xml");
        var expectedUserConfigPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "match", "sumatra-user.xml"));
        Assert.Equal(expectedUserConfigPath, Path.GetFullPath(sumatraUserConfig.Source!));
        Assert.True(File.Exists(expectedUserConfigPath));
        Assert.True(sumatraUserConfig.IsReadOnly);
        var sumatraUserConfigXml = XDocument.Load(expectedUserConfigPath);
        Assert.Equal("edu.tigers.sumatra.simulation.SimulationControlModule", (string?)sumatraUserConfigXml.Root?.Attribute("base"));
        Assert.Equal("true", sumatraUserConfigXml.Root?.Element("controlBlueTeam")?.Value);
        Assert.Equal("false", sumatraUserConfigXml.Root?.Element("controlYellowTeam")?.Value);

        var autoRef = Assert.IsType<ContainerResource>(Find(appHost, "autoref-tigers"));
        var autoRefImage = Assert.Single(autoRef.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("tigersmannheim/auto-referee", autoRefImage.Image);
        Assert.Null(autoRefImage.Tag);
        Assert.Equal("96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d", autoRefImage.SHA256);
        Assert.Equal(
            ["--active", "--headless", "--visionAddress", "224.5.23.2:10020", "--refereeAddress", "224.5.23.1:11003", "--trackerAddress", "224.5.23.2:11010"],
            await GetArgumentsAsync(autoRef));
        var autoRefConfigPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "match", "autoreferee.xml"));
        Assert.True(File.Exists(autoRefConfigPath));
        var autoRefConfigMount = Assert.Single(
            autoRef.Annotations.OfType<ContainerMountAnnotation>(),
            mount => mount.Target == "/config/moduli/autoreferee.xml");
        Assert.Equal(autoRefConfigPath, Path.GetFullPath(autoRefConfigMount.Source!));
        Assert.True(autoRefConfigMount.IsReadOnly);
        var autoRefGameLogMount = Assert.Single(
            autoRef.Annotations.OfType<ContainerMountAnnotation>(),
            mount => mount.Target == "/data/gamelog");
        Assert.False(autoRefGameLogMount.IsReadOnly);

        var autoRefModules = XDocument.Load(autoRefConfigPath).Root?.Elements("module").ToArray();
        Assert.NotNull(autoRefModules);
        Assert.Contains(autoRefModules, module =>
            (string?)module.Attribute("id") == "edu.tigers.sumatra.gamelog.GameLogRecorder");
        Assert.Contains(autoRefModules, module =>
            (string?)module.Attribute("id") == "edu.tigers.autoreferee.module.AutoRefModule");
        Assert.Equal(
            "edu.tigers.autoreferee.AutoRefRecordManager",
            (string?)autoRefModules.Single(module =>
                (string?)module.Attribute("id") == "edu.tigers.sumatra.persistence.RecordManager")
                .Element("implementation"));

        var recorder = Assert.IsType<ContainerResource>(Find(appHost, "ssl-log-recorder"));
        var recorderImage = Assert.Single(recorder.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("robocupssl/ssl-log-recorder", recorderImage.Image);
        Assert.Null(recorderImage.Tag);
        Assert.Equal("d7ee410736512340602baa88f03762bfc3c5b590a3f91097e5b7e0bb45b7207b", recorderImage.SHA256);
        Assert.Equal(
            ["-referee-address", "224.5.23.1:11003", "-vision-address", "224.5.23.2:10020", "-vision-tracker-address", "224.5.23.2:11010", "-vision-legacy-enabled=false"],
            await GetArgumentsAsync(recorder));

        foreach (var resource in new[] { tigers, autoRef, recorder })
        {
            Assert.DoesNotContain(
                resource.Annotations.OfType<EndpointAnnotation>(),
                endpoint => endpoint.Protocol == System.Net.Sockets.ProtocolType.Udp);
            Assert.DoesNotContain("--network", await GetContainerRuntimeArgsAsync(resource));
        }

        using var imageLock = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "Testing", "Duck.Testing.AppHost", "linux-image-lock.json")));
        var lockedImages = imageLock.RootElement.GetProperty("images");
        Assert.Equal("roboticserlangen/autoref:2025.1.0", lockedImages.GetProperty("autoref").GetProperty("reference").GetString());
        Assert.Equal("sha256:de4f06a9bcfad524b3bae2015f92bb3fc3a209295eb668a34d5a0b329616bf68",
            lockedImages.GetProperty("autoref").GetProperty("digest").GetString());
        Assert.Equal("tigersmannheim/sumatra:latest", lockedImages.GetProperty("sumatra").GetProperty("reference").GetString());
        Assert.Equal("sha256:9ad3f65410f1c33b5b00400390dd3fb85c35ba6d76500fa68b4d51b4c3cd90c1",
            lockedImages.GetProperty("sumatra").GetProperty("digest").GetString());
        Assert.Equal(
            "sha256:" + tigersImage.SHA256,
            lockedImages.GetProperty("sumatra").GetProperty("platforms").EnumerateArray()
                .Single(platform => platform.GetProperty("architecture").GetString() == "amd64")
                .GetProperty("digest").GetString());
        Assert.Equal("robocupssl/ssl-log-recorder:latest", lockedImages.GetProperty("ssl-log-recorder").GetProperty("reference").GetString());
        Assert.Equal("sha256:907f2cd8d81cc09a5bf53a9801c2ed3af4d8eca5c9ee401d0badc35c30c75046",
            lockedImages.GetProperty("ssl-log-recorder").GetProperty("digest").GetString());
        Assert.Equal(
            "sha256:" + recorderImage.SHA256,
            lockedImages.GetProperty("ssl-log-recorder").GetProperty("platforms").EnumerateArray()
                .Single(platform => platform.GetProperty("architecture").GetString() == "amd64")
                .GetProperty("digest").GetString());
        var recorderRuntimeArgs = await GetContainerRuntimeArgsAsync(recorder);
        Assert.Equal(["--stop-signal", "SIGINT", "--stop-timeout", "30"], recorderRuntimeArgs.TakeLast(4));
        Assert.Equal("tigersmannheim/auto-referee:latest", lockedImages.GetProperty("tigers-auto-referee").GetProperty("reference").GetString());
        Assert.Equal("sha256:e3571a2c10218522483d25261426681dd75a734f66c0c85877fec61481a158a3",
            lockedImages.GetProperty("tigers-auto-referee").GetProperty("digest").GetString());
        Assert.Equal(
            "sha256:" + autoRefImage.SHA256,
            lockedImages.GetProperty("tigers-auto-referee").GetProperty("platforms").EnumerateArray()
                .Single(platform => platform.GetProperty("architecture").GetString() == "amd64")
                .GetProperty("digest").GetString());
        Assert.Equal("sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79",
            lockedImages.GetProperty("framework-simulator").GetProperty("digest").GetString());
        Assert.Equal("sha256:f407603f592d46c5d1e17b1505e3869e1e05de645933a69eba93833da132c98b",
            lockedImages.GetProperty("game-controller").GetProperty("digest").GetString());
        Assert.Equal("sha256:ac3f6d0e59968add4392771bba91bd265910a4d853944452eb2a805e78a363e4",
            lockedImages.GetProperty("crane").GetProperty("digest").GetString());
    }
    /// <summary>未対応のモードを指定すると、AppHost の作成時点でエラーになることを確認します。</summary>
    /// <param name="mode">AppHost の起動モードです。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("comparision")]
    public async Task UnsupportedModeFailsDuringAppHostCreation(string mode)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                [$"--Testing:Mode={mode}", CreateIsolatedOwnershipLockArgument()]);
        });

        Assert.Contains("Unsupported Testing:Mode", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>比較モードの DCP コンテナーに固定の Simulator・Crane・CM4 起動引数が維持されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonModelKeepsPinnedSimulatorCraneAndCm4ArgumentsOnDcpContainers()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison");
        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        var simulatorImage = Assert.Single(simulator.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli", simulatorImage.Image);
        Assert.Equal("a52b6bd", simulatorImage.Tag);
        Assert.Equal(
            ["tini", "--", "./bin/simulator-cli", "-g", "2020B", "--realism", "None", "--ibis-port", "12346", "--ibis-team-color", "yellow"],
            await GetArgumentsAsync(simulator, callbackLimit: 1));

        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var craneImage = Assert.Single(crane.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/crane", craneImage.Image);
        Assert.Equal("scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d", craneImage.Tag);
        var craneArgs = await GetArgumentsAsync(crane);
        Assert.Contains("team:=crane", craneArgs[^1]);
        Assert.Contains("team_color:=YELLOW", craneArgs[^1]);
        var craneEnvironment = await GetResourceEnvironmentAsync(crane);
        Assert.Equal("visibility_graph", craneEnvironment["PLANNER"].ToString());
        Assert.Equal("12345", craneEnvironment["CRANE_TARGET_PORT"].ToString());
        Assert.DoesNotContain("FEEDBACK_SIM_MODE", craneEnvironment.Keys);
        Assert.Equal("cm4-sim", craneEnvironment["DUCK_CRANE_EXPECTED_RESOURCE"].ToString());
        var craneOverlayMount = Assert.Single(
            crane.Annotations.OfType<ContainerMountAnnotation>(),
            mount => mount.Target == CraneTargetAddressSettings.ScriptMountTarget);
        Assert.EndsWith("crane-launch-overlay", craneOverlayMount.Source, StringComparison.Ordinal);
        Assert.True(craneOverlayMount.IsReadOnly);
        Assert.True(File.Exists(craneOverlayMount.Source));
        Assert.Contains(CraneTargetAddressSettings.ScriptMountTarget, craneArgs[^1], StringComparison.Ordinal);

        var cm4Simulator = Assert.IsType<ContainerResource>(Find(appHost, "cm4-sim"));
        var cm4Image = Assert.Single(cm4Simulator.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/orion-cm4-sim", cm4Image.Image);
        Assert.Equal("d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a", cm4Image.Tag);
        var cm4Args = await GetArgumentsAsync(cm4Simulator);
        AssertArgumentValue(cm4Args, "--in-port", "12345");
        AssertArgumentValue(cm4Args, "--out-port", "12346");
        Assert.DoesNotContain("--network", await GetContainerRuntimeArgsAsync(cm4Simulator));
    }

    /// <summary>Crane の起動時にチーム名と黄色側の指定が別々の設定として渡ることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task CraneLaunchUsesCraneTeamNameAndSeparateYellowColor()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison");
        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var arguments = await GetArgumentsAsync(crane);
        var duckEnvironment = await GetResourceEnvironmentAsync(duck);

        Assert.Contains("team:=crane", arguments[^1]);
        Assert.Contains("team_color:=YELLOW", arguments[^1]);
        Assert.DoesNotContain("Tracker__PublishUdp", duckEnvironment.Keys);
    }

    /// <summary>Crane の宛先を明示した場合、所有済みリソース向けのオーバーレイに反映されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ExplicitCraneTargetAddressUsesTheOwnedOverlayConsumer()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison", "--Testing:Crane:TargetAddress=cm4-sim");
        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var craneEnvironment = await GetResourceEnvironmentAsync(crane);

        Assert.Equal("cm4-sim", craneEnvironment["DUCK_CRANE_TARGET_ADDRESS"].ToString());
        Assert.Equal("cm4-sim", craneEnvironment["DUCK_CRANE_EXPECTED_RESOURCE"].ToString());
        Assert.True(
            (await GetArgumentsAsync(crane))[^1].Contains("/duck/crane-launch-overlay", StringComparison.Ordinal));
        var overlayMount = Assert.Single(crane.Annotations.OfType<ContainerMountAnnotation>(), mount => mount.Target == "/duck/crane-launch-overlay");
        Assert.True(overlayMount.IsReadOnly);
        Assert.True(File.Exists(overlayMount.Source));
    }

    /// <summary>選択したリソース名でも安全な IPv4 アドレスでもない Crane の宛先を拒否することを確認します。</summary>
    /// <param name="address">Crane の宛先検証で拒否される候補です。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("simulator")]
    [InlineData("outside.example")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("127.0.0.2")]
    [InlineData("")]
    [InlineData(" ")]
    public async Task CraneTargetAddressRejectsValuesOutsideTheSelectedResourceOrSafeIpv4(string address)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var appHost = await CreateAppHostAsync("--Testing:Crane:TargetAddress=" + address);
        });

        Assert.Contains("Testing:Crane:TargetAddress", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Simulator を対象とする Crane プランナーが、選択されたリソースだけを宛先として受理することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task CraneSimulatorPlannerAcceptsOnlyItsSelectedResourceTarget()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--Testing:Crane:Planner=rvo2",
            "--Testing:Crane:TargetAddress=simulator");

        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "cm4-sim");
        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var craneEnvironment = await GetResourceEnvironmentAsync(crane);
        Assert.Equal("simulator", craneEnvironment["DUCK_CRANE_EXPECTED_RESOURCE"].ToString());
        Assert.Equal("simulator", craneEnvironment["DUCK_CRANE_TARGET_ADDRESS"].ToString());
    }

    /// <summary>DCP 構成の Crane がホストのループバックアドレスを宛先として受理しないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task CraneRejectsHostLoopbackAddressInDcpMode()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison", "--Testing:Crane:TargetAddress=127.0.0.1");
        });

        Assert.Contains("Testing:Crane:TargetAddress", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>カスタムチーム名が Crane と Game Controller の双方に同じ値で渡ることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task CustomCraneTeamNameIsSharedByCraneAndGameController()
    {
        const string teamName = "custom_crane_team";
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison", "--Testing:Crane:TeamName=" + teamName);

        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var craneArgs = await GetArgumentsAsync(crane);
        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        Assert.NotEmpty(await GetArgumentsAsync(gameController));

        Assert.Contains($"team:={teamName}", craneArgs[^1]);
    }

    /// <summary>コマンドラインから解決したチーム設定が、AppHost 所有のマニフェストに保存されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task AppHostWritesResolvedCliTeamSettingsToAnOwnedManifest()
    {
        var stackId = "manifest-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetTempPath(), "duck-crane-model-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "fixture.json");
        try
        {
            using var appHost = await CreateAppHostAsync(
                "--Testing:Crane:TeamName=custom_from_cli",
                "--Testing:Crane:FixtureManifestPath=" + path,
                "--Testing:StackOwnership:StackId=" + stackId);
            var settings = CraneFixtureManifest.ReadForStack(path, stackId);
            Assert.Equal("custom_from_cli", settings.TeamName);
            Assert.Equal(CraneFixtureSettings.YellowTeamColor, settings.TeamColor);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>空白やシェル構文を含む Crane のチーム名を起動前に拒否することを確認します。</summary>
    /// <param name="teamName">空白やシェル構文を含むチーム名の候補です。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("crane team")]
    [InlineData("crane;touch_tmp")]
    [InlineData("crane$(id)")]
    public async Task CraneTeamNameRejectsWhitespaceAndShellSyntax(string teamName)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var appHost = await CreateAppHostAsync("--Testing:Crane:TeamName=" + teamName);
        });

        Assert.Contains("Testing:Crane:TeamName", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>DCP 構成で Game Controller だけが、審判情報の送信元として登録されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task GameControllerIsTheOnlyRefereeProducerOnDcpResources()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison");
        var gameController = Assert.IsType<ContainerResource>(Find(appHost, "game-controller"));
        Assert.Equal(
            ["-visionAddress", "224.5.23.2:10020", "-trackerAddress", "224.5.23.2:11010", "-publishAddress", "224.5.23.1:11003", "-address", ":8082"],
            await GetArgumentsAsync(gameController));

        var producers = new List<string>();
        foreach (var resource in appHost.Resources.OfType<ContainerResource>()
                     .Where(resource => resource.Name is "simulator" or "game-controller" or "crane" or "cm4-sim" or "tracker-tigers" or "tracker-erforce"))
        {
            var resourceArgs = await GetArgumentsAsync(resource, callbackLimit: resource.Name == "simulator" ? 1 : null);
            if (PublishesRefereeEndpoint(resourceArgs))
            {
                producers.Add(resource.Name);
            }
        }

        Assert.Equal(["game-controller"], producers);
    }

    /// <summary>比較モードの DCP リソースが、必要なサービスの準備完了と起動順序を区別して待機することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonDcpDependenciesUseServiceReadinessAndStartOrdering()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison");
        var simulator = Find(appHost, "simulator");
        var cm4 = Find(appHost, "cm4-sim");
        var duck = Find(appHost, "duck");
        var gameController = Find(appHost, "game-controller");
        var crane = Find(appHost, "crane");

        AssertSingleWait(duck, simulator, WaitType.WaitUntilStarted);
        AssertWaits(crane, (duck, WaitType.WaitUntilStarted), (gameController, WaitType.WaitUntilHealthy), (cm4, WaitType.WaitUntilStarted));
        AssertSingleWait(simulator, cm4, WaitType.WaitUntilStarted);
    }

    /// <summary>明示設定と別のプランナーの選択が、DCP リソースの設定と待機関係に反映されることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ConfigOverridesAndNonVisibilityPlannerChangeDcpResourceConfigurationAndDependencies()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--Testing:Simulator:ImageTag=custom-tag",
            "--Testing:Simulator:Geometry=custom-geometry",
            "--Testing:Simulator:Realism=Custom",
            "--Testing:Simulator:IbisPort=22346",
            "--Testing:Simulator:IbisTeamColor=blue",
            "--Testing:Crane:Planner=rvo2");

        Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "cm4-sim");
        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        var simulatorImage = Assert.Single(simulator.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/ibis-ssl/framework-simulatorcli", simulatorImage.Image);
        Assert.Equal("custom-tag", simulatorImage.Tag);
        var simulatorArgs = await GetArgumentsAsync(simulator, callbackLimit: 1);
        Assert.Contains("custom-geometry", simulatorArgs);
        Assert.Contains("Custom", simulatorArgs);
        Assert.Contains("22346", simulatorArgs);
        Assert.Contains("blue", simulatorArgs);

        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var craneEnvironment = await GetResourceEnvironmentAsync(crane);
        Assert.Equal("rvo2", craneEnvironment["PLANNER"].ToString());
        Assert.Equal("22346", craneEnvironment["CRANE_TARGET_PORT"].ToString());
        Assert.Equal("true", craneEnvironment["FEEDBACK_SIM_MODE"].ToString());
        Assert.Equal("simulator", craneEnvironment[CraneTargetAddressSettings.TargetAddressEnvironmentKey].ToString());
        Assert.Equal("simulator", craneEnvironment[CraneTargetAddressSettings.ExpectedResourceEnvironmentKey].ToString());
        Assert.Contains(
            crane.Annotations.OfType<ContainerMountAnnotation>(),
            mount => mount.Target == CraneTargetAddressSettings.ScriptMountTarget && mount.IsReadOnly);
        Assert.Contains(
            CraneTargetAddressSettings.ScriptMountTarget,
            (await GetArgumentsAsync(crane))[^1],
            StringComparison.Ordinal);
        AssertWaits(crane, (Find(appHost, "duck"), WaitType.WaitUntilStarted), (Find(appHost, "game-controller"), WaitType.WaitUntilHealthy));
    }

    /// <summary>ホスト側で Simulator の UDP ポートが使用中でも、比較用 DCP モデルを作成できることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonDcpDoesNotRejectAnOccupiedHostSimulatorUdpPort()
    {
        using var occupiedPort = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)occupiedPort.Client.LocalEndPoint!).Port;
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--Testing:Simulator:IbisPort=" + port);

        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        AssertArgumentValue(await GetArgumentsAsync(simulator, callbackLimit: 1), "--ibis-port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>比較モードの Duck が Simulator 用 Vision プロファイルを使用し、Simulator の起動後に始動することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonDuckUsesTheSimVisionProfileAndStartsWithSimulator()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison");
        var simulator = Find(appHost, "simulator");
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var executionConfiguration = await ExecutionConfigurationBuilder.Create(duck)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(
                new(DistributedApplicationOperation.Run),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                CancellationToken.None);
        var environment = executionConfiguration.EnvironmentVariables.ToDictionary();
        var wait = Assert.Single(duck.Annotations.OfType<WaitAnnotation>());

        Assert.Equal("sim", environment["Tracker__ActiveProfileName"]);
        Assert.Equal("224.5.23.2", environment["VisionReceiver__MulticastAddress"]);
        Assert.Equal("10020", environment["VisionReceiver__Port"]);
        Assert.Same(simulator, wait.Resource);
        Assert.Equal(WaitType.WaitUntilStarted, wait.WaitType);
    }

    /// <summary>標準構成の Duck が Simulator の起動を待つ一方、Vision の準備完了を待たずに始動できることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardBaseDuckStartsAfterSimulatorStartsBeforeVisionReadiness()
    {
        using var appHost = await CreateAppHostAsync();
        var simulator = Find(appHost, "simulator");
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));

        AssertWaits(duck, (simulator, WaitType.WaitUntilStarted));
    }

    /// <summary>標準構成の Crane が CM4 の起動を待つ一方、CM4 の準備完了を待たずに始動できることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardBaseCraneStartsAfterCm4StartsWithoutWaitingForCm4Readiness()
    {
        using var appHost = await CreateAppHostAsync();
        var crane = Find(appHost, "crane");
        var duck = Find(appHost, "duck");
        var gameController = Find(appHost, "game-controller");
        var cm4 = Find(appHost, "cm4-sim");

        AssertWaits(
            crane,
            (duck, WaitType.WaitUntilStarted),
            (gameController, WaitType.WaitUntilHealthy),
            (cm4, WaitType.WaitUntilStarted));
        Assert.Contains(
            Assert.IsType<ContainerResource>(cm4).Annotations.OfType<HealthCheckAnnotation>(),
            annotation => annotation.Key == "dcp-cm4-sim-service-ready");
    }

    /// <summary>DCP のコンテキストを設定した場合、標準構成の Duck が既存の識別情報引き渡しを利用することを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardDcpDuckUsesExistingIdentityHandoffWhenContextIsConfigured()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var environment = await GetResourceEnvironmentAsync(duck);
        var runtimeArguments = await GetContainerRuntimeArgsAsync(duck);

        Assert.Equal("true", environment["Testing__IdentityControl__Enabled"]?.ToString());
        Assert.Equal("duck", environment["Testing__IdentityControl__ExpectedRole"]?.ToString());
        Assert.False(string.IsNullOrWhiteSpace(environment["Testing__Diagnostics__RunId"]?.ToString()));
        Assert.Contains(runtimeArguments, argument => argument.StartsWith("com.ibis-ssl.duck.run-id=", StringComparison.Ordinal));
        Assert.Contains("com.ibis-ssl.duck.role=duck", runtimeArguments);
    }

    /// <summary>識別情報の引き渡しを明示的に無効にすると、標準構成の Duck が引き渡しを要求しないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardDcpDuckRespectsExplicitlyDisabledIdentityHandoff()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--Testing:IdentityControl:DesktopBridgeEnabled=false",
            "--Testing:IdentityControl:DockerContext=desktop-linux",
            "--Testing:IdentityControl:ExpectedEngineId=expected-engine");
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var environment = await GetResourceEnvironmentAsync(duck);
        var runtimeArguments = await GetContainerRuntimeArgsAsync(duck);

        Assert.DoesNotContain("Testing__IdentityControl__Enabled", environment.Keys);
        Assert.DoesNotContain(runtimeArguments, argument => argument == "com.ibis-ssl.duck.role=duck");
    }

    /// <summary>標準構成の Duck がデコード済み Vision を準備判定に公開し、自分のヘルスチェックを待たないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task StandardBaseDuckPublishesDecodedVisionReadinessWithoutWaitingOnItsOwnHealth()
    {
        using var appHost = await CreateAppHostAsync();
        var simulator = Find(appHost, "simulator");
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var environment = await GetResourceEnvironmentAsync(duck);
        var endpoint = Assert.Single(
            duck.Annotations.OfType<EndpointAnnotation>(),
            annotation => annotation.Name == "vision-health");
        var healthCheck = Assert.Single(duck.Annotations.OfType<HealthCheckAnnotation>());
        var wait = Assert.Single(duck.Annotations.OfType<WaitAnnotation>());

        Assert.Equal("true", environment["Testing__ContainerMode"].ToString());
        Assert.Equal("224.5.23.2", environment["VisionReceiver__MulticastAddress"].ToString());
        Assert.Equal("10020", environment["VisionReceiver__Port"].ToString());
        Assert.Equal(System.Net.Sockets.ProtocolType.Tcp, endpoint.Protocol);
        Assert.Equal(39108, endpoint.TargetPort);
        Assert.Null(endpoint.Port);
        Assert.Equal("127.0.0.1", endpoint.TargetHost);
        Assert.False(endpoint.IsProxied);
        Assert.NotNull(healthCheck);
        Assert.DoesNotContain(
            duck.Annotations.OfType<EndpointAnnotation>(),
            annotation => annotation.Protocol == System.Net.Sockets.ProtocolType.Udp);
        Assert.Same(simulator, wait.Resource);
        Assert.Equal(WaitType.WaitUntilStarted, wait.WaitType);
    }

    /// <summary>比較モードでは Duck の診断用 TCP コンテナーポートだけを固定し、ホストポートは自動割り当てにすることを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task ComparisonDuckHealthEndpointDoesNotRequireItsContainerTargetPortOnTheHost()
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison");
        var duck = Assert.IsType<ContainerResource>(Find(appHost, "duck"));
        var endpoint = Assert.Single(
            duck.Annotations.OfType<EndpointAnnotation>(),
            annotation => annotation.Name == "vision-health");

        Assert.Equal(System.Net.Sockets.ProtocolType.Tcp, endpoint.Protocol);
        Assert.Equal(39108, endpoint.TargetPort);
        Assert.Null(endpoint.Port);
    }

    /// <summary>Simulator の IBIS ポートを上書きした場合、プランナーに応じた Crane の接続設定にも同じポートが反映されることを確認します。</summary>
    /// <param name="planner">Crane のプランナーです。</param>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Theory]
    [InlineData("visibility_graph")]
    [InlineData("rvo2")]
    public async Task SimulatorIbisPortOverridePropagatesToCranePath(string planner)
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=comparison",
            "--Testing:Simulator:IbisPort=22346",
            "--Testing:Crane:Planner=" + planner);

        var simulator = Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
        AssertArgumentValue(await GetArgumentsAsync(simulator, callbackLimit: 1), "--ibis-port", "22346");

        var crane = Assert.IsType<ContainerResource>(Find(appHost, "crane"));
        var craneEnvironment = await GetResourceEnvironmentAsync(crane);
        Assert.Equal(planner, craneEnvironment["PLANNER"].ToString());
        if (planner == "visibility_graph")
        {
            var cm4Simulator = Assert.IsType<ContainerResource>(Find(appHost, "cm4-sim"));
            AssertArgumentValue(await GetArgumentsAsync(cm4Simulator), "--out-port", "22346");
            Assert.Equal("12345", craneEnvironment["CRANE_TARGET_PORT"].ToString());
        }
        else
        {
            Assert.DoesNotContain(appHost.Resources, resource => resource.Name == "cm4-sim");
            Assert.Equal("22346", craneEnvironment["CRANE_TARGET_PORT"].ToString());
        }
    }

    /// <summary>Crane のホスト側診断パスが DCP コンテナーへ注入されないことを確認します。</summary>
    /// <returns>非同期の検証処理を表すタスクです。</returns>
    [Fact]
    public async Task DcpCraneDiagnosticsPathIsNotInjectedIntoContainers()
    {
        var path = Path.Combine(Path.GetTempPath(), "duck-crane-model-" + Guid.NewGuid().ToString("N"), "crane-probe.jsonl");
        using var appHost = await CreateAppHostAsync("--Testing:Mode=comparison", "--Testing:Crane:DiagnosticsPath=" + path);
        foreach (var name in new[] { "simulator", "game-controller", "crane", "cm4-sim" })
        {
            var resource = Assert.IsType<ContainerResource>(Find(appHost, name));
            var environment = await GetResourceEnvironmentAsync(resource);
            var runtimeArgs = await GetContainerRuntimeArgsAsync(resource);
            Assert.DoesNotContain(environment, entry => entry.Key.Contains("DiagnosticsPath", StringComparison.Ordinal));
            Assert.DoesNotContain(runtimeArgs, argument => argument.Contains(path, StringComparison.Ordinal));
        }
    }

    /// <summary>試合の外部イメージ取得を明示的に禁止したときだけ取得禁止を設定し、Duck と試合制御のローカルビルドには適用しないことを確認します。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("true")]
    public async Task MatchExternalImageNeverPullIsExplicitAndDoesNotAffectLocalBuilds(string? enabled)
    {
        using var appHost = await CreateAppHostAsync(enabled is null
            ? ["--Testing:Mode=match"]
            : ["--Testing:Mode=match", $"--Testing:Match:NeverPullExternalImages={enabled}"]);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["autoref-tigers"] = "tigersmannheim/auto-referee@sha256:96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d",
            ["cm4-sim"] = $"ghcr.io/ibis-ssl/orion-cm4-sim:{FixedMatchDocker.Cm4Tag}",
            ["crane"] = "ghcr.io/ibis-ssl/crane@sha256:40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b",
            ["game-controller"] = "robocupssl/ssl-game-controller@sha256:2c0a03394c37541b6d4df8ec5f97207c70b6ddbe553e04bc4c049ffc58b02ef4",
            ["simulator"] = "ghcr.io/ibis-ssl/framework-simulatorcli@sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554",
            ["ssl-log-recorder"] = "robocupssl/ssl-log-recorder@sha256:d7ee410736512340602baa88f03762bfc3c5b590a3f91097e5b7e0bb45b7207b",
            ["tigers-blue"] = "tigersmannheim/sumatra@sha256:0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c",
        };
        Assert.Equal(9, appHost.Resources.OfType<ContainerResource>().Count());
        foreach (var (name, reference) in expected)
        {
            var resource = Assert.IsType<ContainerResource>(Find(appHost, name));
            Assert.True(resource.TryGetContainerImageName(out var actualReference));
            Assert.Equal(reference, actualReference);
            Assert.Empty(resource.Annotations.OfType<DockerfileBuildAnnotation>());
            var policies = resource.Annotations.OfType<ContainerImagePullPolicyAnnotation>();
            if (enabled == "true")
                Assert.Equal(ImagePullPolicy.Never, Assert.Single(policies).ImagePullPolicy);
            else
                Assert.Empty(policies);
        }
        foreach (var (name, reference) in new[] { ("duck", "duck-runtime:latest"), ("match-controller", "duck-match-controller:latest") })
        {
            var resource = Assert.IsType<ContainerResource>(Find(appHost, name));
            Assert.True(resource.TryGetContainerImageName(useBuiltImage: false, out var actualReference));
            Assert.Equal(reference, actualReference);
            Assert.Single(resource.Annotations.OfType<DockerfileBuildAnnotation>());
            Assert.Empty(resource.Annotations.OfType<ContainerImagePullPolicyAnnotation>());
        }
    }

    /// <summary>試合用の取得禁止と準備済み入力の検査を指定しても、基本モードでは取得方針を追加せず、ホストに応じたシミュレーター構成を保つことを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchExternalImageNeverPullDoesNotChangeBaseProfiles(bool windowsHost)
    {
        using var appHost = await CreateAppHostAsync("--Testing:Mode=base", "--Testing:Match:NeverPullExternalImages=true",
            "--Testing:Match:RequirePreparedInputs=true",
            $"--Testing:RuntimeHostOnWindows={windowsHost.ToString().ToLowerInvariant()}");
        Assert.All(appHost.Resources, resource =>
            Assert.Empty(resource.Annotations.OfType<ContainerImagePullPolicyAnnotation>()));
        if (windowsHost)
            Assert.IsType<ComposeServiceResource>(Find(appHost, "simulator"));
        else
            Assert.IsType<ContainerResource>(Find(appHost, "simulator"));
    }

    /// <summary>試合の準備確認で入力検査と取得禁止を指定しても、CM4 の独自タグを保持し、イメージ取得を禁止することを確認します。</summary>
    [Fact]
    public async Task DirectMatchPreservesCm4TagWhenCheckingPreparedInputsWithPullsDisabled()
    {
        using var appHost = await CreateAppHostAsync(
            "--Testing:Mode=match",
            "--Testing:MatchReadinessOnly=true",
            "--Testing:Cm4Sim:ImageTag=custom-cm4",
            "--Testing:Match:RequirePreparedInputs=true",
            "--Testing:Match:NeverPullExternalImages=true");
        var cm4 = Assert.IsType<ContainerResource>(Find(appHost, "cm4-sim"));
        Assert.True(cm4.TryGetContainerImageName(out var reference));
        Assert.Equal("ghcr.io/ibis-ssl/orion-cm4-sim:custom-cm4", reference);
        Assert.Equal(ImagePullPolicy.Never,
            Assert.Single(cm4.Annotations.OfType<ContainerImagePullPolicyAnnotation>()).ImagePullPolicy);
    }

    /// <summary>Docker 試合用の起動引数で、対象プラットフォーム向けに選択した CM4 のイメージ参照を登録することを確認します。</summary>
    [Fact]
    public async Task DockerMatchLauncherArgumentsRegisterTheAcquiredCm4PlatformReference()
    {
        var options = Launcher.Options.Parse(["--play-docker-match"]);
        var settings = FixedMatchDocker.ResolveStandardImageSettings(_ => null, standardMatch: options.DockerMatch);
        using var appHost = await CreateAppHostAsync(
            [.. settings.CreateAppHostArguments(options.DockerMatch), "--Testing:MatchReadinessOnly=true"]);
        var cm4 = Assert.IsType<ContainerResource>(Find(appHost, "cm4-sim"));
        Assert.True(cm4.TryGetContainerImageName(out var reference));
        var image = FixedMatchDocker.StandardMatchImages.Single(image => image.Service == "cm4-sim");
        Assert.Equal(FixedMatchDocker.SelectReference(image, requirePlatformReferences: true), reference);
    }

    /// <summary>準備済み入力がないときは、必要なファイルのパスをまとめてエラーに示し、対象ディレクトリを作らないことを確認します。</summary>
    [Fact]
    public void MatchPreparedInputsMissingPathsAreReportedWithoutCreatingInputs()
    {
        var absent = Path.Combine(Path.GetTempPath(), "duck-prepared-inputs-" + Guid.NewGuid().ToString("N"));
        var error = Assert.Throws<InvalidOperationException>(() => MatchPreparedInputs.RequireAvailable(absent, absent));
        Assert.Contains(Path.Combine(absent, "cm4-transport-control"), error.Message);
        Assert.Contains(Path.Combine(absent, "autoref-game-log-agent.jar"), error.Message);
        Assert.Contains(Path.Combine(absent, "crane-launch-overlay"), error.Message);
        Assert.Contains(Path.GetFullPath(Path.Combine(absent, "Tracker/Tracker.RuntimeHost/bin/Release/net10.0/publish/Tracker.RuntimeHost.dll")), error.Message);
        Assert.Contains(Path.GetFullPath(Path.Combine(absent, "Tracker/Tracker.RuntimeHost/bin/Release/net10.0/publish/appsettings.yaml")), error.Message);
        Assert.DoesNotContain("appsettings.json", error.Message);
        Assert.Contains(Path.GetFullPath(Path.Combine(absent, "Tracker/Tracker.RuntimeHost/bin/Release/net10.0/publish/Microsoft.Extensions.Hosting.dll")), error.Message);
        Assert.Contains(Path.GetFullPath(Path.Combine(absent, "Testing/Duck.Testing.RefereeDriver.Host/bin/Release/net10.0/publish/Duck.Testing.RefereeDriver.Host.dll")), error.Message);
        Assert.False(Directory.Exists(absent));
    }

    /// <summary>入力検査を有効にすると、実ファイルがそろえば試合制御を登録し、不足時は対象パスと準備に使うワークフローを示して失敗することを確認します。</summary>
    [Fact]
    public async Task MatchPreparedInputsOptInChecksActualBuildInputsBeforeModelRegistration()
    {
        var root = FindRepositoryRoot();
        string[] paths =
        [
            Path.Combine(AppContext.BaseDirectory, "cm4-transport-control"),
            Path.Combine(AppContext.BaseDirectory, "autoref-game-log-agent.jar"),
            Path.Combine(AppContext.BaseDirectory, "crane-launch-overlay"),
            Path.Combine(root, "Tracker/Tracker.RuntimeHost/Dockerfile"),
            Path.Combine(root, "Testing/Duck.Testing.RefereeDriver.Host/Dockerfile"),
            .. new[] { "Tracker.RuntimeHost.dll", "Tracker.RuntimeHost.deps.json", "Tracker.RuntimeHost.runtimeconfig.json",
                "appsettings.yaml", "Tracker.Core.dll", "TrackerConnectionLib.dll", "Duck.Testing.Diagnostics.dll",
                "SslProto.dll", "Google.Protobuf.dll", "Microsoft.Extensions.Hosting.dll" }.Select(name => Path.Combine(root, "Tracker/Tracker.RuntimeHost/bin/Release/net10.0/publish", name)),
            .. new[] { "Duck.Testing.RefereeDriver.Host.dll", "Duck.Testing.RefereeDriver.Host.deps.json",
                "Duck.Testing.RefereeDriver.Host.runtimeconfig.json", "Duck.Testing.RefereeDriver.dll",
                "Duck.Testing.Diagnostics.dll", "SslProto.dll", "Google.Protobuf.dll" }.Select(name => Path.Combine(root, "Testing/Duck.Testing.RefereeDriver.Host/bin/Release/net10.0/publish", name)),
        ];
        string[] args = ["--Testing:Mode=match", "--Testing:MatchReadinessOnly=false",
            "--Testing:Match:NeverPullExternalImages=true", "--Testing:Match:RequirePreparedInputs=true"];
        var missing = paths.Where(path => !File.Exists(path) || new FileInfo(path).Length == 0).ToArray();
        if (missing.Length == 0)
        {
            using var appHost = await CreateAppHostAsync(args);
            Assert.IsType<ContainerResource>(Find(appHost, "match-controller"));
            return;
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAppHostAsync(args));
        Assert.Contains("Match prepared inputs", error.Message);
        foreach (var path in missing)
            Assert.Contains(Path.GetFullPath(path), error.Message);
        Assert.Contains(".github/workflows/dotnet-test.yml", error.Message);
    }

    /// <summary>既定と各モードで起動対象外の資源が混入せず、Duck に同じ受信設定が届くことを確認します。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("base")]
    [InlineData("comparison")]
    [InlineData("match")]
    public async Task AppHostYamlSelectsOnlyExpectedResources(string? mode)
    {
        using var appHost = await CreateAppHostAsync(mode == null ? [] : ["--Testing:Mode=" + mode]);
        var expected = new List<string> { "simulator", "game-controller", "crane", "cm4-sim", "duck" };
        if (mode == "comparison")
            expected.AddRange(["tracker-tigers", "tracker-erforce", "debug-host"]);
        if (mode == "match")
            expected.AddRange(["tigers-blue", "autoref-tigers", "ssl-log-recorder", "match-controller"]);
        Assert.Equal(expected.Order(), appHost.Resources.Select(resource => resource.Name).Order());

        var environment = await GetResourceEnvironmentAsync(Assert.IsType<ContainerResource>(Find(appHost, "duck")));
        Assert.Equal("sim", environment["Tracker__ActiveProfileName"].ToString());
        Assert.Equal("224.5.23.2", environment["VisionReceiver__MulticastAddress"].ToString());
        Assert.Equal("10020", environment["VisionReceiver__Port"].ToString());
        Assert.Equal(mode == "match", environment.ContainsKey("Tracker__Receive__Enabled"));
    }

    private static async Task<IDistributedApplicationTestingBuilder> CreateAppHostAsync(params string[] additionalArgs)
    {
        var captureRoot = Path.Combine(Path.GetTempPath(), "duck-debug-host-apphost-model-" + Guid.NewGuid().ToString("N"));
        var expectedEngineId = additionalArgs
            .LastOrDefault(argument => argument.StartsWith("--Testing:IdentityControl:ExpectedEngineId=", StringComparison.Ordinal))?
            .Split('=', 2)[1] ?? "model-test-engine";
        var fakeDockerExecutable = CreateFakeDockerExecutable(expectedEngineId);
        IDistributedApplicationTestingBuilder appHost;
        try
        {
            appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                [
                    "--Testing:IdentityControl:DockerContext=desktop-linux",
                    "--Testing:IdentityControl:ExpectedEngineId=" + expectedEngineId,
                    "--Testing:IdentityControl:DockerExecutable=" + fakeDockerExecutable,
                    .. additionalArgs,
                    "--Testing:IdentityControl:DockerExecutable=" + fakeDockerExecutable,
                    "--Testing:DebugHost:CaptureRootPath=" + captureRoot,
                    CreateIsolatedOwnershipLockArgument(),
                ]);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(fakeDockerExecutable)!, recursive: true);
        }
        if (Directory.Exists(captureRoot))
        {
            Directory.Delete(captureRoot, recursive: true);
        }

        return appHost;
    }

    internal static string CreateFakeDockerExecutable(string engineId)
    {
        var repositoryRoot = new DirectoryInfo(AppContext.BaseDirectory);
        while (repositoryRoot is not null &&
            !File.Exists(Path.Combine(repositoryRoot.FullName, "Testing", "Duck.Testing.AppHost", "Duck.Testing.AppHost.csproj")))
        {
            repositoryRoot = repositoryRoot.Parent;
        }
        Assert.NotNull(repositoryRoot);

        var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
        var fakeProjectOutput = Path.Combine(
            repositoryRoot!.FullName, "Testing", "Duck.Testing.FakeDockerCli", "bin", configuration, "net10.0");
        var executableName = OperatingSystem.IsWindows() ? "Duck.Testing.FakeDockerCli.exe" : "Duck.Testing.FakeDockerCli";
        var sourceExecutable = Path.Combine(fakeProjectOutput, executableName);
        Assert.True(File.Exists(sourceExecutable), $"Fake Docker CLI was not built: {sourceExecutable}");

        var directory = Path.Combine(Path.GetTempPath(), "duck-fake-docker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        foreach (var suffix in new[] { executableName, "Duck.Testing.FakeDockerCli.dll", "Duck.Testing.FakeDockerCli.deps.json", "Duck.Testing.FakeDockerCli.runtimeconfig.json" })
        {
            var source = Path.Combine(fakeProjectOutput, suffix);
            if (File.Exists(source))
                File.Copy(source, Path.Combine(directory, suffix));
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(directory, executableName), File.GetUnixFileMode(sourceExecutable));
        File.WriteAllText(Path.Combine(directory, "engine-id.txt"), engineId);
        return Path.Combine(directory, executableName);
    }

    private static IResource Find(IDistributedApplicationTestingBuilder appHost, string name) =>
        Assert.Single(appHost.Resources, resource => resource.Name == name);

    private static void AssertLinuxDistribution(
        ContainerResource resource,
        string projectPath,
        string entryAssembly,
        string expectedFrom)
    {
        var repositoryRoot = FindRepositoryRoot();
        var projectDirectory = Path.Combine(repositoryRoot, projectPath);
        var build = Assert.Single(resource.Annotations.OfType<DockerfileBuildAnnotation>());

        Assert.Equal(
            Path.GetFullPath(Path.Combine(projectDirectory, "bin", "Release", "net10.0", "publish")),
            Path.GetFullPath(build.ContextPath));
        Assert.Equal(Path.GetFullPath(Path.Combine(projectDirectory, "Dockerfile")), Path.GetFullPath(build.DockerfilePath));
        Assert.Contains(
            File.ReadAllLines(build.DockerfilePath),
            line => string.Equals(line.Trim(), "FROM " + expectedFrom, StringComparison.Ordinal));
        Assert.Contains(
            File.ReadAllLines(build.DockerfilePath),
            line => string.Equals(line.Trim(), "ENTRYPOINT [\"dotnet\", \"" + entryAssembly + "\"]", StringComparison.Ordinal));
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Testing", "Duck.Testing.AppHost", "Duck.Testing.AppHost.csproj")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Duck repository root could not be located from the test output directory.");
    }

    private static async Task<DockerWrapperLaunchOptions> GetLaunchOptionsAsync(ExecutableResource resource)
    {
        var launch = Assert.Single(resource.Annotations.OfType<DockerWrapperLaunchOptionsAnnotation>()).Options;
        var configuration = await ExecutionConfigurationBuilder.Create(resource)
            .WithArgumentsConfig()
            .BuildAsync(new(DistributedApplicationOperation.Run), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        var arguments = configuration.Arguments.Select(value => value.Value?.ToString() ?? string.Empty).ToArray();
        var marker = Array.IndexOf(arguments, "--docker-wrapper");
        Assert.True(marker >= 0 && marker + 1 < arguments.Length, $"Wrapper argv was missing from {resource.Name}: {string.Join(" | ", arguments)}");
        var passedOptions = System.Text.Json.JsonSerializer.Deserialize<DockerWrapperLaunchOptions>(arguments[marker + 1]);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(launch), System.Text.Json.JsonSerializer.Serialize(passedOptions));
        return launch;
    }

    private static DockerContainerSpec ToSpec(DockerWrapperLaunchOptions launch) =>
        new(launch.ResourceName, launch.Image, launch.ContainerArguments, launch.Environment, launch.StackId, launch.RunId, launch.Mounts);

    private static void AssertArgumentValue(IReadOnlyList<string> arguments, string name, string expectedValue)
    {
        var index = Array.IndexOf(arguments.ToArray(), name);
        Assert.True(index >= 0 && index + 1 < arguments.Count, $"Missing value for {name}: {string.Join(" | ", arguments)}");
        Assert.Equal(expectedValue, arguments[index + 1]);
    }

    private static async Task<string[]> GetArgumentsAsync(IResourceWithArgs resource, int? callbackLimit = null)
    {
        var args = new List<object>();
        var callbacks = resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>();
        if (callbackLimit is not null)
        {
            callbacks = callbacks.Take(callbackLimit.Value);
        }

        foreach (var annotation in callbacks)
        {
            await annotation.Callback(new CommandLineArgsCallbackContext(args, resource, CancellationToken.None));
        }

        return args.Select(value => value?.ToString() ?? string.Empty).ToArray();
    }

    private static bool PublishesRefereeEndpoint(IReadOnlyList<string> args)
    {
        for (var index = 0; index + 1 < args.Count; index++)
        {
            if (args[index] == "-publishAddress" && args[index + 1] == "224.5.23.1:11003")
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<IReadOnlyList<string>> GetContainerRuntimeArgsAsync(ContainerResource resource)
    {
        var args = new List<object>();
        foreach (var annotation in resource.Annotations.OfType<ContainerRuntimeArgsCallbackAnnotation>())
        {
            await annotation.Callback(new ContainerRuntimeArgsCallbackContext(args, CancellationToken.None));
        }

        return args.Select(value => Assert.IsType<string>(value)).ToArray();
    }

    private static async Task<Dictionary<string, object>> GetResourceEnvironmentAsync(IResourceWithEnvironment resource)
    {
        var environmentVariables = new Dictionary<string, object>(StringComparer.Ordinal);
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            resource,
            environmentVariables,
            CancellationToken.None);

        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            await annotation.Callback(context);
        }

        return environmentVariables;
    }

    private static void AssertContainerImage(ContainerResource container, string expectedImage, string expectedTag)
    {
        var image = Assert.Single(container.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal(expectedImage, image.Image);
        Assert.Equal(expectedTag, image.Tag);
    }

    private static string CreateIsolatedOwnershipLockArgument() =>
        $"--Testing:StackOwnership:LockPath={Path.Combine(Path.GetTempPath(), $"duck-aspire-model-{Guid.NewGuid():N}.lock")}";

    private static void AssertSingleWait(IResource resource, IResource dependency, WaitType type) =>
        AssertWaits(resource, (dependency, type));

    private static void AssertWaits(IResource resource, params (IResource Dependency, WaitType Type)[] dependencies)
    {
        var waits = resource.Annotations.OfType<WaitAnnotation>().ToArray();
        Assert.Equal(dependencies.Length, waits.Length);
        foreach (var (dependency, type) in dependencies)
        {
            var wait = Assert.Single(waits, annotation => ReferenceEquals(annotation.Resource, dependency));
            Assert.Equal(type, wait.WaitType);
        }
    }

    /// <summary>標準ブリッジを一つだけ共有し、両側に到達可能なアドレスがある場合に限り、接続証拠を作れることを確認します。</summary>
    /// <param name="mode">コンテナーを起動するときのネットワークモードです。</param>
    /// <param name="networkName">コンテナーが接続するネットワーク名です。</param>
    /// <param name="ownerAddress">ネットワーク所有側のコンテナーに割り当てる IP アドレスです。</param>
    /// <param name="followerAddress">同じネットワークに参加するコンテナーへ割り当てる IP アドレスです。</param>
    /// <param name="expected">共有ネットワークとして受理されることを期待する場合は true です。</param>
    [Theory]
    [InlineData("aspire-probe", "aspire-probe", "10.1.0.2", "10.1.0.3", true)]
    [InlineData("default", "bridge", "10.1.0.2", "10.1.0.3", true)]
    [InlineData("host", "bridge", "10.1.0.2", "10.1.0.3", false)]
    [InlineData("none", "bridge", "10.1.0.2", "10.1.0.3", false)]
    [InlineData("", "bridge", "10.1.0.2", "10.1.0.3", false)]
    [InlineData("container:owner", "bridge", "10.1.0.2", "10.1.0.3", false)]
    [InlineData("unknown-mode", "bridge", "10.1.0.2", "10.1.0.3", false)]
    [InlineData("aspire-probe", "aspire-probe", "127.0.0.1", "10.1.0.3", false)]
    [InlineData("aspire-probe", "aspire-probe", "not-an-ip", "10.1.0.3", false)]
    public void BridgeVerifierRequiresOneSharedStandardNetworkAndRoutableAddresses(
        string mode,
        string networkName,
        string ownerAddress,
        string followerAddress,
        bool expected)
    {
        var owner = CreateBridgeInspect(mode, networkName, "a", ownerAddress);
        var follower = CreateBridgeInspect(mode, networkName, "a", followerAddress);

        if (expected)
        {
            var proof = NamespaceProbeBridgeNetworkVerifier.Verify(owner, follower);
            Assert.Equal(networkName, proof.NetworkName);
            Assert.Equal(ownerAddress, proof.OwnerAddress);
            Assert.Equal(followerAddress, proof.FollowerAddress);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() =>
                NamespaceProbeBridgeNetworkVerifier.Verify(owner, follower));
        }
    }

    /// <summary>コンテナー間でネットワーク識別子が異なる場合や複数のネットワークに接続している場合は、共有ブリッジと判定しないことを確認します。</summary>
    [Fact]
    public void BridgeVerifierRejectsDifferentNetworkIdentitiesAndMultipleAttachments()
    {
        var owner = CreateBridgeInspect("aspire-probe", "aspire-probe", "a", "10.1.0.2");
        var differentNetwork = CreateBridgeInspect("aspire-probe", "aspire-probe", "b", "10.1.0.3");
        Assert.Throws<InvalidOperationException>(() =>
            NamespaceProbeBridgeNetworkVerifier.Verify(owner, differentNetwork));

        var duplicateAddress = CreateBridgeInspect("aspire-probe", "aspire-probe", "a", "10.1.0.2");
        Assert.Throws<InvalidOperationException>(() =>
            NamespaceProbeBridgeNetworkVerifier.Verify(owner, duplicateAddress));

        var multiple = """
            {"HostConfig":{"NetworkMode":"aspire-probe"},"NetworkSettings":{"Networks":{
              "aspire-probe":{"NetworkID":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","IPAddress":"10.1.0.3"},
              "other":{"NetworkID":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","IPAddress":"10.2.0.3"}
            }}}
            """;
        Assert.Throws<InvalidOperationException>(() =>
            NamespaceProbeBridgeNetworkVerifier.Verify(owner, multiple));
    }

    private static string CreateBridgeInspect(string mode, string networkName, string idVariant, string address)
    {
        var networkId = idVariant == "a"
            ? "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            : "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            HostConfig = new { NetworkMode = mode },
            NetworkSettings = new
            {
                Networks = new Dictionary<string, object>
                {
                    [networkName] = new { NetworkID = networkId, IPAddress = address },
                },
            },
        });
    }

}
