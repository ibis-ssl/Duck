using System.Text.Json;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>CM4 の補助プロセスへの接続先設定と無効化を模擬し、応答を採用できる条件を確認します。</summary>
public sealed class OwnedCm4TransportTargetControllerTests
{
    private static readonly JsonSerializerOptions ProtocolJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    private const string RunId = "run-07h-test";
    private const string EngineId = "engine-07h-test";
    private const string Cm4Id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SimulatorId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string SimulatorReplacementId = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const string NetworkId = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    /// <summary>所有する CM4 に標準入出力経由でシミュレーターのアドレスを設定し、一致する応答を受けて初めて適用済みになることを確認します。</summary>
    [Fact]
    public async Task AppliesSimulatorAddressThroughOwnedCm4StdioConsumerAndPublishesOnlyMatchingAcknowledgement()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        var controller = new OwnedCm4TransportTargetController(
            runner,
            "desktop-linux",
            EngineId,
            RunId,
            () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.True(result.Applied, result.Error);
        Assert.False(result.Unknown);
        Assert.Equal(Cm4TransportTargetPhase.Applied, controller.Snapshot().Phase);
        Assert.Equal("172.30.0.3", controller.Snapshot().TargetAddress);
        Assert.Equal(1, runner.StdioCalls);
        Assert.Equal(
            new[]
            {
                "--context", "desktop-linux", "exec", "-i", Cm4Id,
                "/opt/duck/cm4-transport-control", "--protocol", "jsonl-v1",
            },
            runner.StdioArguments);
        var request = JsonSerializer.Deserialize<Cm4TransportTargetMessage>(runner.StdioInput!, ProtocolJsonOptions);
        Assert.NotNull(request);
        Assert.Equal(RunId, request.RunId);
        Assert.Equal(EngineId, request.EngineId);
        Assert.Equal(Cm4Id, request.Cm4ContainerId);
        Assert.Equal(1, request.Cm4Generation);
        Assert.Equal("helper-launch-01", request.HelperLaunchId);
        Assert.Equal(SimulatorId, request.SimulatorContainerId);
        Assert.Equal(4, request.SimulatorGeneration);
        Assert.Equal(1, request.ConfigEpoch);
        Assert.Equal("172.30.0.3", request.TargetAddress);
        var sharedWireFixture = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "cm4-transport-apply-target.json")).TrimEnd('\r', '\n');
        Assert.Equal(sharedWireFixture, runner.StdioInput!.TrimEnd('\r', '\n'));
        Assert.All(runner.InspectFormats, format =>
        {
            Assert.Contains("NetworkSettings.Networks", format, StringComparison.Ordinal);
            Assert.DoesNotContain(".Config.Env", format, StringComparison.Ordinal);
            Assert.DoesNotContain(".Config.Cmd", format, StringComparison.Ordinal);
        });
    }

    /// <summary>Docker の検査結果の末尾に改行があってもシミュレーターのアドレスを適用できることを確認します。</summary>
    [Fact]
    public async Task AcceptsDockerCliFinalNewlineAfterInspectTemplateOutput()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId)
        {
            AppendInspectCommandTerminator = true,
        };
        var controller = new OwnedCm4TransportTargetController(
            runner,
            "desktop-linux",
            EngineId,
            RunId,
            () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.True(result.Applied, result.Error);
        Assert.False(result.Unknown);
        Assert.Equal("172.30.0.3", controller.Snapshot().TargetAddress);
    }

    /// <summary>所有情報の世代が更新されても、接続先の適用と無効化には稼働中の補助プロセスの起動世代を使うことを確認します。</summary>
    [Fact]
    public async Task UsesLiveHelperLaunchGenerationWithFreshCurrentOwnershipProof()
    {
        var original = CreatePair();
        var current = original with { Cm4 = original.Cm4 with { Generation = 2 } };
        var launchIdentity = original.Cm4;
        var runner = new FakeDockerRunner(current, EngineId);
        var controller = new OwnedCm4TransportTargetController(
            runner,
            "desktop-linux",
            EngineId,
            RunId,
            () => current,
            () => launchIdentity);

        var applied = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);
        Assert.True(applied.Applied, applied.Error);
        var applyRequest = JsonSerializer.Deserialize<Cm4TransportTargetMessage>(runner.LastStdioInput!, ProtocolJsonOptions);
        Assert.NotNull(applyRequest);
        Assert.Equal(launchIdentity.Generation, applyRequest.Cm4Generation);
        Assert.Equal(2, current.Cm4.Generation);
        var sharedNativeCoreFixture = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "cm4-transport-apply-target.json")).TrimEnd('\r', '\n');
        Assert.Equal(sharedNativeCoreFixture, runner.StdioInput!.TrimEnd('\r', '\n'));

        var invalidated = await controller.InvalidateCurrentTargetAsync("helper-launch-01", CancellationToken.None);
        Assert.True(invalidated.Invalidated, invalidated.Error);
        var invalidationRequest = JsonSerializer.Deserialize<Cm4TransportTargetMessage>(runner.LastStdioInput!, ProtocolJsonOptions);
        Assert.NotNull(invalidationRequest);
        Assert.Equal(launchIdentity.Generation, invalidationRequest.Cm4Generation);
        Assert.Equal(Cm4TransportTargetPhase.Invalidated, controller.Snapshot().Phase);
        Assert.Equal(2, current.Cm4.Generation);
    }

    /// <summary>設定中に補助プロセスのセッションが切り替わった場合、受け取った応答では適用済みと判断しないことを確認します。</summary>
    [Fact]
    public async Task DoesNotAcceptAnAcknowledgementFromAChangedHelperSession()
    {
        var original = CreatePair();
        var current = original with { Cm4 = original.Cm4 with { Generation = 2 } };
        var launchIdentity = original.Cm4;
        var runner = new FakeDockerRunner(current, EngineId);
        runner.StdioHandler = (input, _) =>
        {
            launchIdentity = launchIdentity with { Generation = 2 };
            return Task.FromResult(FakeDockerRunner.CreateAcknowledgement(input));
        };
        var controller = new OwnedCm4TransportTargetController(
            runner,
            "desktop-linux",
            EngineId,
            RunId,
            () => current,
            () => launchIdentity);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.True(result.Unknown);
        Assert.Equal(1, runner.StdioCalls);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
    }

    /// <summary>補助プロセスのセッションが始まっていない段階では、接続先の設定要求を送らないことを確認します。</summary>
    [Fact]
    public async Task DoesNotDispatchWithoutAStartedHelperSession()
    {
        var current = CreatePair();
        var runner = new FakeDockerRunner(current, EngineId);
        var controller = new OwnedCm4TransportTargetController(
            runner,
            "desktop-linux",
            EngineId,
            RunId,
            () => current,
            () => null);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.False(result.Unknown);
        Assert.Equal(0, runner.StdioCalls);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
    }

    /// <summary>停止に進めると判断する前に CM4 側で経路の無効化を確認し、保存済みの接続先を消すことを確認します。</summary>
    [Fact]
    public async Task RemotelyInvalidatesTheOwnedRouteBeforeReturningAStopGate()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        var controller = CreateController(runner, () => identities);

        var applied = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);
        Assert.True(applied.Applied, applied.Error);

        var invalidation = await controller.InvalidateCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.True(invalidation.Invalidated, invalidation.Error);
        Assert.False(invalidation.Unknown);
        Assert.Equal(2, invalidation.Epoch);
        Assert.Equal(Cm4TransportTargetPhase.Invalidated, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
        Assert.Equal(2, runner.StdioCalls);
        Assert.Equal(
            new[]
            {
                "--context", "desktop-linux", "exec", "-i", Cm4Id,
                "/opt/duck/cm4-transport-control", "--protocol", "jsonl-v1",
            },
            runner.StdioArguments);
        var request = JsonSerializer.Deserialize<Cm4TransportTargetMessage>(runner.LastStdioInput!, ProtocolJsonOptions);
        Assert.NotNull(request);
        Assert.Equal("invalidateTarget", request.Type);
        Assert.Equal(RunId, request.RunId);
        Assert.Equal(EngineId, request.EngineId);
        Assert.Equal(Cm4Id, request.Cm4ContainerId);
        Assert.Equal(SimulatorId, request.SimulatorContainerId);
        Assert.Equal(4, request.SimulatorGeneration);
        Assert.Equal(2, request.ConfigEpoch);
        Assert.Equal("0.0.0.0", request.TargetAddress);
        var sharedWireFixture = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "cm4-transport-invalidate-target.json")).TrimEnd('\r', '\n');
        Assert.Equal(sharedWireFixture, runner.LastStdioInput!.TrimEnd('\r', '\n'));
    }

    /// <summary>無効化後に CM4 の入れ替えを確認すると、古い接続先を復活させずに新しい CM4 へ無効状態を引き継ぐことを確認します。</summary>
    [Fact]
    public async Task InvalidatedRouteRebindsOnlyToTheConfirmedCm4ReplacementWithoutRevivingTheTarget()
    {
        var current = CreatePair();
        var previous = current;
        var runner = new FakeDockerRunner(previous, EngineId);
        var controller = CreateController(runner, () => current);
        Assert.True((await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None)).Applied);
        Assert.True((await controller.InvalidateCurrentTargetAsync("helper-launch-01", CancellationToken.None)).Invalidated);

        current = new OwnedCm4TransportIdentityPair(
            previous.Cm4 with { Generation = previous.Cm4.Generation + 1 },
            previous.Simulator with { Generation = previous.Simulator.Generation + 1 });

        var replacementCm4 = previous.Cm4 with
        {
            ContainerId = new string('e', 64),
            Generation = current.Cm4.Generation + 1,
        };
        current = new OwnedCm4TransportIdentityPair(
            replacementCm4,
            previous.Simulator with { Generation = previous.Simulator.Generation + 1 });

        Assert.True(controller.TryReinitializeAfterConfirmedCm4Replacement(previous.Cm4, replacementCm4));
        Assert.Equal(Cm4TransportTargetPhase.Invalidated, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
        Assert.True(controller.IsInvalidatedFor(current));
    }

    /// <summary>適用済みの経路で所有情報を更新してから CM4 を入れ替えると、接続先を消して初期状態に戻すことを確認します。</summary>
    [Fact]
    public async Task AppliedRouteRebindsAfterReapedSessionWhenTheSameCm4HasFreshProof()
    {
        var previous = CreatePair();
        var current = previous;
        var runner = new FakeDockerRunner(previous, EngineId);
        var controller = CreateController(runner, () => current);
        Assert.True((await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None)).Applied);

        current = new OwnedCm4TransportIdentityPair(
            previous.Cm4 with { Generation = previous.Cm4.Generation + 1 },
            previous.Simulator with { Generation = previous.Simulator.Generation + 1 });
        var replacementCm4 = current.Cm4 with
        {
            ContainerId = new string('e', 64),
            Generation = current.Cm4.Generation + 1,
        };
        current = new OwnedCm4TransportIdentityPair(replacementCm4, current.Simulator);

        Assert.True(controller.TryReinitializeAfterConfirmedCm4Replacement(previous.Cm4, replacementCm4));
        Assert.Equal(Cm4TransportTargetPhase.Initial, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
    }

    /// <summary>シミュレーターや入れ替え前の CM4 の情報が一致しなければ、無効状態を別の組み合わせへ引き継がないことを確認します。</summary>
    [Fact]
    public async Task InvalidatedRouteCannotRebindWhenSimulatorOrOldCm4ProofDiffers()
    {
        var current = CreatePair();
        var previous = current;
        var runner = new FakeDockerRunner(previous, EngineId);
        var controller = CreateController(runner, () => current);
        Assert.True((await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None)).Applied);
        Assert.True((await controller.InvalidateCurrentTargetAsync("helper-launch-01", CancellationToken.None)).Invalidated);

        var replacementCm4 = previous.Cm4 with
        {
            ContainerId = new string('e', 64),
            Generation = previous.Cm4.Generation + 1,
        };
        current = new OwnedCm4TransportIdentityPair(replacementCm4,
            previous.Simulator with { ContainerId = SimulatorReplacementId, Generation = previous.Simulator.Generation + 1 });

        Assert.False(controller.TryReinitializeAfterConfirmedCm4Replacement(previous.Cm4, replacementCm4));
        Assert.False(controller.TryReinitializeAfterConfirmedCm4Replacement(previous.Cm4 with { ContainerId = SimulatorId }, replacementCm4));
        Assert.Equal(Cm4TransportTargetPhase.Invalidated, controller.Snapshot().Phase);
        Assert.False(controller.IsInvalidatedFor(current));
    }

    /// <summary>CM4 に無効化要求を送った後でキャンセルされると、接続先を消し、無効化の成否を不明とすることを確認します。</summary>
    [Fact]
    public async Task CancellationAfterRemoteInvalidationDispatchLeavesTheStopGateUnknown()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        var invalidationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.StdioHandler = async (input, cancellationToken) =>
        {
            var request = JsonSerializer.Deserialize<Cm4TransportTargetMessage>(input, ProtocolJsonOptions)!;
            if (request.Type == "invalidateTarget")
            {
                invalidationStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return FakeDockerRunner.CreateAcknowledgement(input);
        };
        var controller = CreateController(runner, () => identities);
        var applied = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);
        Assert.True(applied.Applied, applied.Error);

        using var cancellation = new CancellationTokenSource();
        var invalidationTask = controller.InvalidateCurrentTargetAsync("helper-launch-01", cancellation.Token);
        await invalidationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        var invalidation = await invalidationTask;
        Assert.False(invalidation.Invalidated);
        Assert.True(invalidation.Unknown);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
        Assert.Equal(2, runner.StdioCalls);
    }

    /// <summary>無効化要求の開始後に旧世代の設定応答が届いても採用せず、無効化が完了して接続先が空になることを確認します。</summary>
    [Fact]
    public async Task LateApplyAcknowledgementCannotReopenRouteAfterInvalidationBegins()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.StdioHandler = async (input, cancellationToken) =>
        {
            var request = JsonSerializer.Deserialize<Cm4TransportTargetMessage>(input, ProtocolJsonOptions)!;
            if (request.Type == "applyTarget")
            {
                applyStarted.TrySetResult();
                await releaseApply.Task.WaitAsync(cancellationToken);
            }

            return FakeDockerRunner.CreateAcknowledgement(input);
        };
        var controller = CreateController(runner, () => identities);

        var applyTask = controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var invalidationTask = controller.InvalidateCurrentTargetAsync("helper-launch-01", CancellationToken.None);
        await WaitForEpochAsync(controller, 2);
        releaseApply.TrySetResult();

        var apply = await applyTask.WaitAsync(TimeSpan.FromSeconds(2));
        var invalidation = await invalidationTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(apply.Applied);
        Assert.True(apply.Unknown);
        Assert.True(invalidation.Invalidated, invalidation.Error);
        Assert.False(invalidation.Unknown);
        Assert.Equal(Cm4TransportTargetPhase.Invalidated, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
        Assert.Equal(2, runner.StdioCalls);
    }

    /// <summary>所有者が異なるコンテナには設定要求を送らず、接続先を公開しないことを確認します。</summary>
    [Fact]
    public async Task RejectsForeignOwnerBeforeStartingTheControlCommand()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId) { ForeignCm4Owner = true };
        var controller = CreateController(runner, () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.False(result.Unknown);
        Assert.Equal(0, runner.StdioCalls);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
    }

    /// <summary>Docker エンジンの ID が異なる場合、コンテナの検査や設定要求の送信に進まないことを確認します。</summary>
    [Fact]
    public async Task RejectsWrongEngineBeforeInspectingOrStartingTheControlCommand()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, "foreign-engine");
        var controller = CreateController(runner, () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal(0, runner.StdioCalls);
        Assert.Empty(runner.InspectFormats);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
    }

    /// <summary>別の設定世代への応答は採用せず、接続先を未確定のままにすることを確認します。</summary>
    [Fact]
    public async Task RejectsAcknowledgementForDifferentConfigurationEpoch()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        runner.StdioResultFactory = input =>
        {
            var request = JsonSerializer.Deserialize<Cm4TransportTargetMessage>(input, ProtocolJsonOptions)!;
            return new DockerStdioCommandResult(
                0,
                JsonSerializer.Serialize(request with { Type = "applied", ConfigEpoch = 99 }, ProtocolJsonOptions),
                string.Empty);
        };
        var controller = CreateController(runner, () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.True(result.Unknown);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
    }

    /// <summary>応答の後に余分な標準出力が続く場合、接続先の適用結果を不明とすることを確認します。</summary>
    [Fact]
    public async Task RejectsAdditionalStdoutAfterAcknowledgement()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        runner.StdioResultFactory = input =>
        {
            var accepted = FakeDockerRunner.CreateAcknowledgement(input);
            return accepted with { StandardOutput = accepted.StandardOutput + "\n{}" };
        };
        var controller = CreateController(runner, () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.True(result.Unknown);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
    }

    /// <summary>CM4 とシミュレーターが異なるネットワークに接続されていれば、設定要求を送らないことを確認します。</summary>
    [Fact]
    public async Task RejectsDifferentNetworkAttachmentsBeforeStartingTheControlCommand()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId) { DifferentNetworkIds = true };
        var controller = CreateController(runner, () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal(0, runner.StdioCalls);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
    }

    /// <summary>シミュレーターの宛先がマルチキャストアドレスなら、設定要求を送らず接続先も公開しないことを確認します。</summary>
    [Fact]
    public async Task RejectsMulticastSimulatorTargetAddressBeforeStartingTheControlCommand()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId) { InvalidSimulatorAddress = true };
        var controller = CreateController(runner, () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal(0, runner.StdioCalls);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
    }

    /// <summary>設定中にシミュレーターの世代が変われば、応答が届いても接続先を確定しないことを確認します。</summary>
    [Fact]
    public async Task RejectsAcknowledgementWhenSimulatorGenerationChangesDuringApply()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        var controller = CreateController(runner, () => identities);
        runner.AfterStdio = () => identities = new(
            identities.Cm4,
            identities.Simulator with { ContainerId = SimulatorReplacementId, Generation = 5 });

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.True(result.Unknown);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
    }

    /// <summary>初回の設定コマンド開始後にキャンセルされると、キャンセル例外が伝わり、経路は不明で接続先は空になることを確認します。</summary>
    [Fact]
    public async Task CancellationAfterExecBeginsLeavesTargetUnknownAndDoesNotRestorePreviousAddress()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        var controller = CreateController(runner, () => identities);
        runner.StdioHandler = async (_, cancellationToken) =>
        {
            runner.ExecStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable after cancellation.");
        };
        using var cancellation = new CancellationTokenSource();

        var applyTask = controller.ApplyCurrentTargetAsync("helper-launch-01", cancellation.Token);
        await runner.ExecStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applyTask);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
    }

    /// <summary>新しい設定要求の開始後に届く旧世代の応答を採用せず、新世代の設定だけを適用することを確認します。</summary>
    [Fact]
    public async Task LateAcknowledgementFromSupersededEpochCannotPublishOldTarget()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId);
        var controller = CreateController(runner, () => identities);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.StdioHandler = async (request, cancellationToken) =>
        {
            if (runner.StdioCalls == 1)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
            }

            return FakeDockerRunner.CreateAcknowledgement(request);
        };

        var first = controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = controller.ApplyCurrentTargetAsync("helper-launch-02", CancellationToken.None);
        await WaitForEpochAsync(controller, 2);
        releaseFirst.TrySetResult();

        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(2));
        var secondResult = await second.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(firstResult.Applied);
        Assert.True(firstResult.Unknown);
        Assert.True(secondResult.Applied, secondResult.Error);
        Assert.Equal(2, controller.Snapshot().Epoch);
        Assert.Equal(Cm4TransportTargetPhase.Applied, controller.Snapshot().Phase);
        Assert.Equal(SimulatorId, controller.Snapshot().SimulatorContainerId);
    }

    /// <summary>最終照合中にキャンセルされた場合、設定先を適用済みとして公開しないことを確認します。</summary>
    [Fact]
    public async Task CancellationAtFinalInspectDoesNotPublishAppliedTarget()
    {
        var identities = CreatePair();
        using var cancellation = new CancellationTokenSource();
        var runner = new FakeDockerRunner(identities, EngineId)
        {
            AfterInspect = inspectCount =>
            {
                if (inspectCount == 4) cancellation.Cancel();
            },
        };
        var controller = CreateController(runner, () => identities);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.ApplyCurrentTargetAsync("helper-launch-01", cancellation.Token));

        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
    }

    /// <summary>CM4 側の制御コマンドが0以外で終了した場合、適用結果は不明で接続先は空になることを確認します。</summary>
    [Fact]
    public async Task NonzeroRemoteExitLeavesAppliedStateUnknown()
    {
        var identities = CreatePair();
        var runner = new FakeDockerRunner(identities, EngineId)
        {
            StdioResultFactory = input =>
            {
                var accepted = FakeDockerRunner.CreateAcknowledgement(input);
                return accepted with { ExitCode = 42 };
            },
        };
        var controller = CreateController(runner, () => identities);

        var result = await controller.ApplyCurrentTargetAsync("helper-launch-01", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.True(result.Unknown);
        Assert.Equal(Cm4TransportTargetPhase.Unknown, controller.Snapshot().Phase);
        Assert.Null(controller.Snapshot().TargetAddress);
    }

    private static OwnedCm4TransportIdentityPair CreatePair() => new(
        new(RunId, EngineId, "cm4-sim", "opaque-cm4-resource", Cm4Id, 1),
        new(RunId, EngineId, "simulator", "opaque-simulator-resource", SimulatorId, 4));

    private static OwnedCm4TransportTargetController CreateController(
        FakeDockerRunner runner,
        Func<OwnedCm4TransportIdentityPair?> getCurrent) =>
        new(runner, "desktop-linux", EngineId, RunId, getCurrent);

    private static async Task WaitForEpochAsync(
        OwnedCm4TransportTargetController controller,
        long expectedEpoch)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (controller.Snapshot().Epoch < expectedEpoch)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), deadline.Token);
        }
    }

    private sealed class FakeDockerRunner(
        OwnedCm4TransportIdentityPair identities,
        string engineId) : IDockerStdioCommandRunner
    {
        internal int StdioCalls { get; private set; }
        internal IReadOnlyList<string>? StdioArguments { get; private set; }
        internal string? StdioInput { get; private set; }
        internal string? LastStdioInput { get; private set; }
        internal List<string> InspectFormats { get; } = [];
        internal bool ForeignCm4Owner { get; init; }
        internal bool DifferentNetworkIds { get; init; }
        internal bool InvalidSimulatorAddress { get; init; }
        internal bool AppendInspectCommandTerminator { get; init; }
        internal Action? AfterStdio { get; set; }
        internal Action<int>? AfterInspect { get; set; }
        internal int InspectCalls { get; private set; }
        internal TaskCompletionSource ExecStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<string, CancellationToken, Task<DockerStdioCommandResult>>? StdioHandler { get; set; }
        internal Func<string, DockerStdioCommandResult>? StdioResultFactory { get; set; }

        public Task<string> CaptureAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            if (arguments.Contains("info", StringComparer.Ordinal)) return Task.FromResult(engineId);
            var id = arguments.Last();
            var identity = id == identities.Cm4.ContainerId ? identities.Cm4 : identities.Simulator;
            if (ForeignCm4Owner && ReferenceEquals(identity, identities.Cm4))
            {
                identity = identity with { RunId = "foreign-run" };
            }
            var formatIndex = Array.IndexOf(arguments.ToArray(), "--format");
            if (formatIndex >= 0 && formatIndex + 1 < arguments.Count)
            {
                InspectFormats.Add(arguments[formatIndex + 1]);
            }

            var summary = InspectSummary(identity);
            if (arguments.Contains("inspect", StringComparer.Ordinal))
            {
                InspectCalls++;
                AfterInspect?.Invoke(InspectCalls);
                if (AppendInspectCommandTerminator) summary += "\n";
            }

            return Task.FromResult(summary);
        }

        public async Task<DockerStdioCommandResult> CaptureBoundedAsync(
            IReadOnlyList<string> arguments,
            int maximumOutputCharacters,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var output = await CaptureAsync(arguments, cancellationToken);
            return new DockerStdioCommandResult(0, output, string.Empty);
        }

        public Task<ContainerIdentityControlExecResult> RelayAsync(
            IReadOnlyList<string> arguments,
            Duck.Testing.Diagnostics.ResourceDiagnosticIdentity identity,
            string roleName,
            string? expectedBootId,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ContainerIdentityControlExecResult(false, null, false));

        public Task<DockerStdioCommandResult> ExecuteWithStdioAsync(
            IReadOnlyList<string> arguments,
            string standardInput,
            int maximumOutputCharacters,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            StdioCalls++;
            StdioArguments = arguments.ToArray();
            StdioInput = standardInput;
            LastStdioInput = standardInput;
            ExecStarted.TrySetResult();
            if (StdioHandler is not null) return CompleteStdioAsync(standardInput, cancellationToken);
            AfterStdio?.Invoke();
            return Task.FromResult(StdioResultFactory?.Invoke(standardInput) ?? CreateAcknowledgement(standardInput));
        }

        private async Task<DockerStdioCommandResult> CompleteStdioAsync(
            string standardInput,
            CancellationToken cancellationToken)
        {
            var result = await StdioHandler!(standardInput, cancellationToken);
            AfterStdio?.Invoke();
            return result;
        }

        internal static DockerStdioCommandResult CreateAcknowledgement(string standardInput)
        {
            var request = JsonSerializer.Deserialize<Cm4TransportTargetMessage>(standardInput, ProtocolJsonOptions)!;
            var acknowledgement = request with
            {
                Type = request.Type == "invalidateTarget" ? "invalidated" : "applied",
            };
            return new DockerStdioCommandResult(
                0, JsonSerializer.Serialize(acknowledgement, ProtocolJsonOptions), string.Empty);
        }

        private string InspectSummary(OwnedCm4TransportIdentity identity)
        {
            var address = identity.ResourceName == "cm4-sim"
                ? "172.30.0.2"
                : InvalidSimulatorAddress ? "239.1.2.3" : "172.30.0.3";
            var networkId = identity.ResourceName == "simulator" && DifferentNetworkIds
                ? "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"
                : NetworkId;
            return string.Join(
                "\n",
                identity.ContainerId,
                "running",
                "bridge",
                identity.RunId,
                identity.ResourceName,
                $"bridge\t{networkId}\t{address}",
                string.Empty);
        }
    }
}
