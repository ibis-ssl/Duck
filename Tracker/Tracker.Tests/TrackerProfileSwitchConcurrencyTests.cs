using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.DebugHost.Components.Vision;
using Tracker.DebugHost.Tracking;

namespace Tracker.Tests;

/// <summary>画面と API の双方が使用する受付から、設定の適用と後着の拒否を検証します。</summary>
public sealed class TrackerProfileSwitchConcurrencyTests
{
    private readonly TrackerOptions options = new()
    {
        PublishUdp = false,
        Profiles = new() { ["default"] = new(), ["fast"] = new(), ["sim"] = new() },
    };
    private readonly TrackedSnapshotStore snapshots = new();
    private readonly PausablePublisher publisher = new();
    private readonly TrackerCoordinatorRecordingTrackerObserver observer;
    private readonly TrackerProfileRequestService requests;

    /// <summary>通常の追跡エンジンと設定切り替え処理を使い、パケットの送信だけを置き換えます。</summary>
    public TrackerProfileSwitchConcurrencyTests()
    {
        observer = new(snapshots);
        var coordinator = new TrackerCoordinator(
            new TrackerEngine(), new TrackerPacketGenerator(options.SourceName, options.Uuid),
            TrackerConfigurationResolver.Resolve(options), snapshots, publisher, [observer]);
        requests = new(Options.Create(options), coordinator, snapshots);
    }

    /// <summary>画面と API のどちらが先でも、処理中の後着は待たずに拒否し、自動で再実行しません。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SimultaneousSwitch_OnlyTheFirstIsApplied(bool screenFirst)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(requests);
        await using var app = builder.Build();
        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.MapTrackerProfileSwitch();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string url = "/api/tracker/profile-switch/fast";
        var button = GetSimButton();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        publisher.OnApply = () =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("先着の処理中に後着の受付結果が返りませんでした。");
        };

        Task<bool> ClickAsync() => Task.Run(() => requests.RequestScreenProfileSwitch(button.Name, button.ProfileGeneration));
        var firstClick = screenFirst ? ClickAsync() : null;
        var firstPost = screenFirst ? null : client.PostAsync(url, null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (screenFirst)
            {
                using var rejected = await client.PostAsync(url, null);
                Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            }
            else
            {
                Assert.False(await ClickAsync());
            }
        }
        finally
        {
            release.Set();
        }

        if (firstClick is not null)
            Assert.True(await firstClick);
        else
        {
            using var accepted = await firstPost!;
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            Assert.Equal(url, accepted.Headers.Location?.OriginalString);
        }
        var winner = screenFirst ? "sim" : "fast";
        Assert.Equal(winner, snapshots.GetSnapshot().ActiveProfileName);
        Assert.Equal([$"profile:{winner}"], observer.Events);
    }

    /// <summary>元の名前に戻っても古いボタンは受け付けず、更新後に明示的に選び直すと適用します。</summary>
    [Fact]
    public void ScreenSwitch_RejectsStaleSelectionEvenWhenOriginalProfileWasRestored()
    {
        var old = GetSimButton();
        Assert.True(requests.RequestProfileSwitch("fast"));
        Assert.True(requests.RequestProfileSwitch("default"));
        Assert.False(requests.RequestScreenProfileSwitch(old.Name, old.ProfileGeneration));
        Assert.Equal("default", snapshots.GetSnapshot().ActiveProfileName);

        var current = GetSimButton();
        Assert.True(requests.RequestScreenProfileSwitch(current.Name, current.ProfileGeneration));
        Assert.Equal(["profile:fast", "profile:default", "profile:sim"], observer.Events);
    }

    /// <summary>設定を変更しなかった要求や解決時の例外は、次の画面操作を妨げません。</summary>
    [Fact]
    public void ScreenSwitch_IsStillAllowedAfterNoOpAndFailedApiRequest()
    {
        var button = GetSimButton();
        Assert.True(requests.RequestProfileSwitch("default"));
        Assert.Throws<InvalidOperationException>(() => requests.RequestProfileSwitch("missing"));
        Assert.True(requests.RequestScreenProfileSwitch(button.Name, button.ProfileGeneration));
        Assert.Equal(["profile:sim"], observer.Events);
    }

    /// <summary>API 同士は従来どおり処理中の設定を守り、待ち要求は最後の一件だけを反映します。</summary>
    [Fact]
    public void NestedApiSwitches_KeepTheInFlightAndLatestPendingRequest()
    {
        publisher.OnApply = () =>
        {
            publisher.OnApply = null;
            Assert.True(requests.RequestProfileSwitch("sim"));
            Assert.True(requests.RequestProfileSwitch("default"));
        };

        Assert.True(requests.RequestProfileSwitch("fast"));
        Assert.Equal(["profile:fast", "profile:default"], observer.Events);
    }

    private TrackerProfileOptionViewState GetSimButton() =>
        TrackerProfileControlViewState.FromOptions(options, snapshots.GetSnapshot()).Profiles.Single(p => p.Name == "sim");

    private sealed class PausablePublisher : ITrackerPacketPublisher
    {
        internal Action? OnApply { get; set; }

        /// <summary>設定の反映中に別経路から要求を出せるようにします。</summary>
        public void ApplyConfiguration(TrackerPublisherOptions options) => OnApply?.Invoke();

        /// <summary>外部へのパケット送信は行いません。</summary>
        public void Publish(TrackerWrapperPacket packet) { }
    }
}
