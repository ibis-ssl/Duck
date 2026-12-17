using Aspire.Hosting.ApplicationModel;
using Duck.Testing.AppHost;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Tracker.Tests;

/// <summary>コンテナの識別情報が変わったときの世代交代と、準備完了を保留する条件を検証します。</summary>
public sealed class DcpBaseResourceReadinessTests
{
    private const string FirstContainerId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string NextContainerId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    /// <summary>現在のコンテナ ID を取得できても、所有とサービスの裏付けがなければ準備未完了とすることを確認します。</summary>
    [Fact]
    public async Task CurrentIdentityCandidateNeverBecomesReadyWithoutOwnershipAndServiceProof()
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator", "simulator", FirstContainerId), "Running");

        var snapshot = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Equal("simulator", snapshot.ResourceId);
        Assert.Equal(FirstContainerId, snapshot.ContainerId);
        Assert.Equal("shared-run", snapshot.RunId);
        Assert.False(snapshot.IsReady);
        Assert.Contains("unverified", snapshot.Reason, StringComparison.OrdinalIgnoreCase);

        var health = await new DcpBaseResourceReadinessHealthCheck(registry, resource)
            .CheckHealthAsync(null!);
        Assert.Equal(HealthStatus.Unhealthy, health.Status);
    }

    /// <summary>新しい資源キーの通知時と、旧キー停止後に新しいコンテナを採用した時に、それぞれ世代が進み準備未完了となることを確認します。</summary>
    [Fact]
    public void NewResourceKeyOrContainerIdInvalidatesThePreviousReadinessGeneration()
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator", "simulator", FirstContainerId), "Running");
        var first = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));

        registry.ObserveUnavailable(resource, "simulator-next-key", "Starting");
        var invalidated = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.True(invalidated.Generation > first.Generation);
        Assert.Equal("Unknown", invalidated.State);
        Assert.Null(invalidated.ContainerId);
        Assert.False(invalidated.IsReady);
        Assert.Contains("ambiguous", invalidated.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("simulator-next-key", registry.ObserveUnavailable(resource, "simulator", "Stopped"));
        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator-next-key", "simulator", NextContainerId), "Running");
        var next = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.True(next.Generation > invalidated.Generation);
        Assert.Equal(NextContainerId, next.ContainerId);
        Assert.False(next.IsReady);
    }

    /// <summary>退役済みの資源キーから通知が来ても、最新のコンテナ候補を上書きしないことを確認します。</summary>
    [Fact]
    public void RetiredResourceKeyCannotReplaceTheLatestContainerCandidate()
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator-old-key", "simulator", FirstContainerId), "Running");
        registry.ObserveUnavailable(resource, "simulator-old-key", "Stopped");
        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator-new-key", "simulator", NextContainerId), "Running");

        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator-old-key", "simulator", FirstContainerId), "Running");

        var snapshot = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Equal("simulator-new-key", snapshot.ResourceId);
        Assert.Equal(NextContainerId, snapshot.ContainerId);
        Assert.False(snapshot.IsReady);
    }

    /// <summary>新旧の資源キーを区別できない間は準備未完了とし、旧キーの停止後に新キーを候補にすることを確認します。</summary>
    [Fact]
    public void AmbiguousReplacementKeyStaysUnreadyUntilOldKeyStops()
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator-old-key", "simulator", FirstContainerId), "Running");

        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator-new-key", "simulator", NextContainerId), "Running");
        var ambiguous = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Empty(ambiguous.ResourceId);
        Assert.Null(ambiguous.ContainerId);
        Assert.False(ambiguous.IsReady);
        Assert.Contains("ambiguous", ambiguous.Reason, StringComparison.OrdinalIgnoreCase);

        var promotedId = registry.ObserveUnavailable(resource, "simulator-old-key", "Stopped");
        Assert.Equal("simulator-new-key", promotedId);
        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator-new-key", "simulator", NextContainerId), "Running");
        registry.ObserveCurrent(new RegisteredContainerRuntimeTarget("simulator-old-key", "simulator", FirstContainerId), "Running");

        var current = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Equal("simulator-new-key", current.ResourceId);
        Assert.Equal(NextContainerId, current.ContainerId);
        Assert.False(current.IsReady);
    }

    /// <summary>通知を処理するときは入れ替え後のキーだけを採用し、旧キーからの遅着通知を無視することを確認します。</summary>
    [Fact]
    public void EventConsumerPromotesOnlyReplacementKeyAndIgnoresLateRetiredKey()
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        var consumer = new DcpBaseResourceReadinessEventConsumer(registry);
        var currentByKey = new Dictionary<string, ResourceEvent>(StringComparer.Ordinal);
        ResourceEvent? GetCurrent(string resourceId) => currentByKey.GetValueOrDefault(resourceId);

        var oldRunning = Event(resource, "simulator-old-key", "Running", FirstContainerId);
        currentByKey[oldRunning.ResourceId] = oldRunning;
        consumer.Observe(oldRunning, oldRunning, "simulator", GetCurrent);

        var replacementRunning = Event(resource, "simulator-new-key", "Running", NextContainerId);
        currentByKey[replacementRunning.ResourceId] = replacementRunning;
        consumer.Observe(replacementRunning, replacementRunning, "simulator", GetCurrent);
        Assert.Null(registry.Get(resource)!.ContainerId);

        var oldStopped = Event(resource, "simulator-old-key", "Stopped", FirstContainerId);
        currentByKey[oldStopped.ResourceId] = oldStopped;
        consumer.Observe(oldStopped, oldStopped, "simulator", GetCurrent);

        var lateOldRunning = Event(resource, "simulator-old-key", "Running", FirstContainerId);
        currentByKey[lateOldRunning.ResourceId] = lateOldRunning;
        consumer.Observe(lateOldRunning, lateOldRunning, "simulator", GetCurrent);

        var snapshot = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Equal("simulator-new-key", snapshot.ResourceId);
        Assert.Equal(NextContainerId, snapshot.ContainerId);
        Assert.False(snapshot.IsReady);
    }

    /// <summary>稼働中のキーが2つ通知されたら、旧キーが停止するまで現在のコンテナを確定しないことを確認します。</summary>
    [Fact]
    public void EventConsumerKeepsBothRunningKeysAmbiguousUntilOldKeyStops()
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        var consumer = new DcpBaseResourceReadinessEventConsumer(registry);
        var currentByKey = new Dictionary<string, ResourceEvent>(StringComparer.Ordinal);
        ResourceEvent? GetCurrent(string resourceId) => currentByKey.GetValueOrDefault(resourceId);

        var oldRunning = Event(resource, "simulator-old-key", "Running", FirstContainerId);
        currentByKey[oldRunning.ResourceId] = oldRunning;
        consumer.Observe(oldRunning, oldRunning, "simulator", GetCurrent);

        var replacementRunning = Event(resource, "simulator-new-key", "Running", NextContainerId);
        currentByKey[replacementRunning.ResourceId] = replacementRunning;
        consumer.Observe(replacementRunning, replacementRunning, "simulator", GetCurrent);

        var lateOldRunning = Event(resource, "simulator-old-key", "Running", FirstContainerId);
        currentByKey[lateOldRunning.ResourceId] = lateOldRunning;
        consumer.Observe(lateOldRunning, lateOldRunning, "simulator", GetCurrent);

        var ambiguous = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Empty(ambiguous.ResourceId);
        Assert.Null(ambiguous.ContainerId);
        Assert.Equal("Unknown", ambiguous.State);
        Assert.False(ambiguous.IsReady);

        var oldStopped = Event(resource, "simulator-old-key", "Stopped", FirstContainerId);
        currentByKey[oldStopped.ResourceId] = oldStopped;
        consumer.Observe(oldStopped, oldStopped, "simulator", GetCurrent);

        var promoted = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Equal("simulator-new-key", promoted.ResourceId);
        Assert.Equal(NextContainerId, promoted.ContainerId);
        Assert.False(promoted.IsReady);
    }

    /// <summary>初期の仮キーしかない場合は、その終了通知を待たずに実行時の資源キーを採用することを確認します。</summary>
    [Theory]
    [InlineData("simulator", false)]
    [InlineData("simulator", true)]
    [InlineData("simulator-placeholder-key", false)]
    [InlineData("simulator-placeholder-key", true)]
    public void EventConsumerPromotesInitialPlaceholderToRuntimeKeyWithoutOldTerminal(
        string placeholderResourceId,
        bool runtimeStartingHasFullId)
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        var consumer = new DcpBaseResourceReadinessEventConsumer(registry);
        var currentByKey = new Dictionary<string, ResourceEvent>(StringComparer.Ordinal);
        ResourceEvent? GetCurrent(string resourceId) => currentByKey.GetValueOrDefault(resourceId);

        var placeholder = EventWithoutContainerId(resource, placeholderResourceId, "Starting");
        currentByKey[placeholder.ResourceId] = placeholder;
        consumer.Observe(placeholder, placeholder, "simulator", GetCurrent);

        var runtimeStarting = runtimeStartingHasFullId
            ? Event(resource, "simulator-runtime-key", "Starting", FirstContainerId)
            : EventWithoutContainerId(resource, "simulator-runtime-key", "Starting");
        currentByKey[runtimeStarting.ResourceId] = runtimeStarting;
        consumer.Observe(runtimeStarting, runtimeStarting, "simulator", GetCurrent);

        var runtimeRunning = Event(resource, "simulator-runtime-key", "Running", FirstContainerId);
        currentByKey[runtimeRunning.ResourceId] = runtimeRunning;
        consumer.Observe(runtimeRunning, runtimeRunning, "simulator", GetCurrent);

        var current = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Equal("simulator-runtime-key", current.ResourceId);
        Assert.Equal(FirstContainerId, current.ContainerId);
        Assert.Equal("Running", current.State);
        Assert.False(current.IsReady);

        var latePlaceholder = EventWithoutContainerId(resource, placeholderResourceId, "Starting");
        currentByKey[latePlaceholder.ResourceId] = latePlaceholder;
        consumer.Observe(latePlaceholder, latePlaceholder, "simulator", GetCurrent);

        var afterLatePlaceholder = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Equal("simulator-runtime-key", afterLatePlaceholder.ResourceId);
        Assert.Equal(FirstContainerId, afterLatePlaceholder.ContainerId);
        Assert.Equal("Running", afterLatePlaceholder.State);
        Assert.False(afterLatePlaceholder.IsReady);
    }

    /// <summary>完全な識別情報を一度取得した後は、別のキーを仮キーの後継として即座に採用しないことを確認します。</summary>
    [Fact]
    public void EventConsumerDoesNotPromoteAnotherKeyAfterAFullIdentityWasObserved()
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        var consumer = new DcpBaseResourceReadinessEventConsumer(registry);
        var currentByKey = new Dictionary<string, ResourceEvent>(StringComparer.Ordinal);
        ResourceEvent? GetCurrent(string resourceId) => currentByKey.GetValueOrDefault(resourceId);

        var oldRunning = Event(resource, "simulator-old-key", "Running", FirstContainerId);
        currentByKey[oldRunning.ResourceId] = oldRunning;
        consumer.Observe(oldRunning, oldRunning, "simulator", GetCurrent);

        var oldUnknown = EventWithoutContainerId(resource, "simulator-old-key", "Unknown");
        currentByKey[oldUnknown.ResourceId] = oldUnknown;
        consumer.Observe(oldUnknown, oldUnknown, "simulator", GetCurrent);

        var replacementRunning = Event(resource, "simulator-new-key", "Running", NextContainerId);
        currentByKey[replacementRunning.ResourceId] = replacementRunning;
        consumer.Observe(replacementRunning, replacementRunning, "simulator", GetCurrent);

        var ambiguous = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Empty(ambiguous.ResourceId);
        Assert.Null(ambiguous.ContainerId);
        Assert.Equal("Unknown", ambiguous.State);
        Assert.False(ambiguous.IsReady);
    }

    /// <summary>異なる完全な識別情報が同時に有効な場合、対象を一意に選ばず準備未完了とすることを確認します。</summary>
    [Fact]
    public void EventConsumerKeepsTwoDifferentActiveFullIdentitiesAmbiguous()
    {
        var resource = new ContainerResource("simulator", "example/simulator:fixed");
        var registry = new DcpBaseResourceReadinessRegistry([(resource, "simulator", "shared-run")]);
        var consumer = new DcpBaseResourceReadinessEventConsumer(registry);
        var currentByKey = new Dictionary<string, ResourceEvent>(StringComparer.Ordinal);
        ResourceEvent? GetCurrent(string resourceId) => currentByKey.GetValueOrDefault(resourceId);

        var firstRunning = Event(resource, "simulator-first-key", "Running", FirstContainerId);
        currentByKey[firstRunning.ResourceId] = firstRunning;
        consumer.Observe(firstRunning, firstRunning, "simulator", GetCurrent);

        var secondRunning = Event(resource, "simulator-second-key", "Running", NextContainerId);
        currentByKey[secondRunning.ResourceId] = secondRunning;
        consumer.Observe(secondRunning, secondRunning, "simulator", GetCurrent);

        var ambiguous = Assert.IsType<DcpBaseResourceReadinessSnapshot>(registry.Get(resource));
        Assert.Empty(ambiguous.ResourceId);
        Assert.Null(ambiguous.ContainerId);
        Assert.False(ambiguous.IsReady);
    }

    private static ResourceEvent Event(IResource resource, string resourceId, string state, string containerId) =>
        new(resource, resourceId, new CustomResourceSnapshot
        {
            ResourceType = "container",
            State = new ResourceStateSnapshot(state, "fixture"),
            Properties = [new ResourcePropertySnapshot("container.id", containerId)],
        });

    private static ResourceEvent EventWithoutContainerId(IResource resource, string resourceId, string state) =>
        new(resource, resourceId, new CustomResourceSnapshot
        {
            ResourceType = "container",
            State = new ResourceStateSnapshot(state, "fixture"),
            Properties = [],
        });
}
