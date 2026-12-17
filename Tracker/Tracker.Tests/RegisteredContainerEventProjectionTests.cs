using Aspire.Hosting.ApplicationModel;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>登録したコンテナの通知と現在状態を照合し、識別情報の引き渡し先を決める条件を確認します。</summary>
public sealed class RegisteredContainerEventProjectionTests
{
    private const string ResourceId = "debug-host";
    private const string Role = "DebugHost";
    private const string OldId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string NewId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    /// <summary>コンテナの完全な ID、資源キー、役割名を別々の情報として引き渡し先に設定することを確認します。</summary>
    [Fact]
    public void ProjectsFullIdSeparatelyFromResourceKeyAndRole()
    {
        var resource = new ContainerResource(Role, "example/image");
        var observed = Event(resource, ResourceId, "Running", NewId);
        var current = Event(resource, ResourceId, "Running", NewId);
        var accepted = RegisteredContainerEventProjection.TryProject(resource, ResourceId, Role, observed, current, out var target);
        Assert.True(accepted);
        Assert.Equal(ResourceId, target!.ResourceId);
        Assert.Equal(Role, target.RoleName);
        Assert.Equal(NewId, target.ContainerId);
    }

    /// <summary>通知と現在状態が一致していても、コンテナ ID がない場合や形式が不正な場合は引き渡し先としないことを確認します。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
    public void RejectsMissingOrMalformedContainerId(string? id)
    {
        var resource = new ContainerResource(Role, "example/image");
        AssertRejected(resource, Event(resource, ResourceId, "Running", id), Event(resource, ResourceId, "Running", id));
    }

    /// <summary>コンテナ ID が同じ値で二重に記録された通知からは、引き渡し先を決めないことを確認します。</summary>
    [Fact]
    public void RejectsDuplicateContainerIdProperties()
    {
        var resource = new ContainerResource(Role, "example/image");
        AssertRejected(resource, Event(resource, ResourceId, "Running", NewId, NewId), Event(resource, ResourceId, "Running", NewId));
    }

    /// <summary>停止・失敗の通知や、稼働通知に対して現在状態が停止済みの場合は引き渡し先としないことを確認します。</summary>
    [Fact]
    public void RejectsTerminalOrMismatchedCurrentState()
    {
        var resource = new ContainerResource(Role, "example/image");
        AssertRejected(resource, Event(resource, ResourceId, "Stopped", NewId), Event(resource, ResourceId, "Stopped", NewId));
        AssertRejected(resource, Event(resource, ResourceId, "Failed", NewId), Event(resource, ResourceId, "Failed", NewId));
        AssertRejected(resource, Event(resource, ResourceId, "Running", NewId), Event(resource, ResourceId, "Stopped", NewId));
    }

    /// <summary>コンテナ ID が一致していても、資源キーや対象の資源オブジェクトが異なる通知は拒否することを確認します。</summary>
    [Fact]
    public void RejectsDifferentResourceKeyOrResourceObject()
    {
        var resource = new ContainerResource(Role, "example/image");
        var other = new ContainerResource(Role, "example/image");
        AssertRejected(resource, Event(resource, "other-resource", "Running", NewId), Event(resource, ResourceId, "Running", NewId));
        AssertRejected(resource, Event(other, ResourceId, "Running", NewId), Event(resource, ResourceId, "Running", NewId));
    }

    /// <summary>旧コンテナ ID は拒否し、新しい ID は通知と現在状態が一致した場合だけ採用することを確認します。</summary>
    [Fact]
    public void RejectsStaleIdAndAcceptsReplacementOnlyWhenCurrentStateAgrees()
    {
        var resource = new ContainerResource(Role, "example/image");
        AssertRejected(resource, Event(resource, ResourceId, "Running", OldId), Event(resource, ResourceId, "Running", NewId));
        var accepted = RegisteredContainerEventProjection.TryProject(
            resource, ResourceId, Role,
            Event(resource, ResourceId, "Running", NewId),
            Event(resource, ResourceId, "Running", NewId),
            out var target);
        Assert.True(accepted);
        Assert.Equal(NewId, target!.ContainerId);
    }

    /// <summary>コンテナ ID の値が文字列ではない場合、引き渡し先を作成しないことを確認します。</summary>
    [Fact]
    public void RejectsNonStringId()
    {
        var resource = new ContainerResource(Role, "example/image");
        AssertRejected(resource, Event(resource, ResourceId, "Running", 17), Event(resource, ResourceId, "Running", 17));
    }

    private static void AssertRejected(IResource resource, ResourceEvent observed, ResourceEvent current)
    {
        var accepted = RegisteredContainerEventProjection.TryProject(resource, ResourceId, Role, observed, current, out var target);
        Assert.False(accepted);
        Assert.Null(target);
    }

    private static ResourceEvent Event(IResource resource, string id, string state, object? containerId, params object?[] duplicateIds)
    {
        var properties = new List<ResourcePropertySnapshot>();
        if (containerId is not null)
        {
            properties.Add(new ResourcePropertySnapshot("container.id", containerId));
        }
        properties.AddRange(duplicateIds.Select(value => new ResourcePropertySnapshot("container.id", value)));
        return new ResourceEvent(resource, id, new CustomResourceSnapshot
        {
            ResourceType = "container",
            State = new ResourceStateSnapshot(state, "fixture"),
            Properties = [.. properties],
        });
    }
}
