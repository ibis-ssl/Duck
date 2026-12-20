using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.DebugHost.Components.Vision;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;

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
    private readonly TrackerCoordinator coordinator;
    private readonly VisionPacketCaptureRuntimeControl capture = new(initialEnabled: false);

    /// <summary>通常の追跡エンジンと設定切り替え処理を使い、パケットの送信だけを置き換えます。</summary>
    public TrackerProfileSwitchConcurrencyTests()
    {
        observer = new(snapshots);
        coordinator = new TrackerCoordinator(
            new TrackerEngine(), new TrackerPacketGenerator(options.SourceName, options.Uuid),
            TrackerConfigurationResolver.Resolve(options), snapshots, publisher, [observer]);
        requests = new(Options.Create(options), coordinator, snapshots, capture);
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
        Assert.True(capture.TryStart());
        Assert.True(capture.TryStop(() => { }));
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

    /// <summary>録画開始から停止の最終書き込みまで HTTP は 409、画面は拒否となり、新しく操作するまで何も適用しません。</summary>
    [Fact]
    public async Task CaptureStartThroughFinalWrite_RejectsScreenAndHttpWithoutQueuing()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(requests);
        await using var app = builder.Build();
        app.MapTrackerProfileSwitch();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string path = "/api/tracker/profile-switch/fast";
        var button = GetSimButton();

        Assert.True(capture.TryStart());
        // 未登録名を含め、設定の解決より前に拒否する。
        using var recording = await client.PostAsync("/api/tracker/profile-switch/missing", null);
        Assert.Equal(HttpStatusCode.Conflict, recording.StatusCode);
        Assert.Null(recording.Headers.Location);
        Assert.False(requests.RequestScreenProfileSwitch(button.Name, button.ProfileGeneration));

        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var stop = Task.Run(() => capture.TryStop(() =>
        {
            closing.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        }));
        try
        {
            await closing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var finalWrite = await client.PostAsync(path, null);
            Assert.Equal(HttpStatusCode.Conflict, finalWrite.StatusCode);
            Assert.False(requests.RequestScreenProfileSwitch(button.Name, button.ProfileGeneration));
            Assert.False(capture.TryStart());
        }
        finally
        {
            release.Set();
        }
        Assert.True(await stop);
        Assert.Empty(observer.Events);
        Assert.Equal("default", snapshots.GetSnapshot().ActiveProfileName);
        using var accepted = await client.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(path, accepted.Headers.Location?.OriginalString);
        var fresh = GetSimButton();
        Assert.True(requests.RequestScreenProfileSwitch(fresh.Name, fresh.ProfileGeneration));
        Assert.Equal(["profile:fast", "profile:sim"], observer.Events);
    }

    /// <summary>受付を通っても反映直前の判定が拒否なら、画面と API の即時要求・待ち要求のいずれも反映しません。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ApplyBoundaryRechecksImmediateAndQueuedRequests(bool fromScreen, bool queueBehindAnother)
    {
        var lateDenial = new DenyAtApplication(capture);
        var service = new TrackerProfileRequestService(Options.Create(options), coordinator, snapshots, lateDenial);
        bool Request() => fromScreen
            ? service.RequestScreenProfileSwitch("sim", snapshots.GetSnapshot().ProfileGeneration)
            : service.RequestProfileSwitch("sim");

        if (queueBehindAnother)
        {
            publisher.OnApply = () =>
            {
                publisher.OnApply = null;
                Assert.True(Request());
                Assert.Equal(0, lateDenial.Checks);
                // 受付メソッドが返っても、待ち要求が残る間は記録を開始できない。
                Assert.False(capture.TryStart());
            };
            coordinator.RequestProfileSwitch(TrackerConfigurationResolver.Resolve(options, "fast"), DateTimeOffset.UtcNow);
        }
        else
        {
            Assert.True(Request());
        }

        Assert.Equal(1, lateDenial.Checks);
        Assert.Equal(1, lateDenial.Releases);
        Assert.DoesNotContain("profile:sim", observer.Events);
        Assert.Equal(queueBehindAnother ? "fast" : "default", snapshots.GetSnapshot().ActiveProfileName);
        Assert.True(capture.TryStart());
        Assert.True(capture.TryStop(() => { }));
        Assert.DoesNotContain("profile:sim", observer.Events);
        Assert.True(requests.RequestProfileSwitch("sim"));
        Assert.Equal("sim", snapshots.GetSnapshot().ActiveProfileName);
    }

    /// <summary>設定の反映中や待ち中は録画を始めず、置換された要求も含め全予約が済めば録画できます。</summary>
    [Fact]
    public void PendingAndReplacedSwitches_RejectCaptureUntilLastApplicationCompletes()
    {
        publisher.OnApply = () =>
        {
            publisher.OnApply = null;
            Assert.False(capture.TryStart());
            Assert.True(requests.RequestProfileSwitch("sim"));
            Assert.True(requests.RequestProfileSwitch("default"));
            Assert.False(capture.TryStart());
        };
        Assert.True(requests.RequestProfileSwitch("fast"));
        Assert.Equal(["profile:fast", "profile:default"], observer.Events);
        Assert.True(capture.TryStart());
    }

    /// <summary>停止処理の失敗後は閉鎖完了を仮定せず、再試行の成功後にのみ新規の要求を受け付けます。</summary>
    [Fact]
    public void FailedFinalWrite_OnlySuccessfulRetryReopensSettings()
    {
        Assert.True(capture.TryStart());
        Assert.Throws<IOException>(() => capture.TryStop(() => throw new IOException("final write")));
        Assert.True(capture.NeedsStopRetry);
        Assert.True(capture.HasWriteFailure);
        Assert.False(capture.TryStart());
        Assert.False(requests.RequestProfileSwitch("fast"));
        Assert.Empty(observer.Events);
        Assert.True(capture.TryStop(() => { }));
        Assert.False(capture.NeedsStopRetry);
        Assert.True(requests.RequestProfileSwitch("fast"));
        Assert.Equal(["profile:fast"], observer.Events);
    }

    /// <summary>配信設定の反映途中で失敗したら録画を許可せず、正常な設定を明示的に反映してから再開します。</summary>
    [Theory]
    [InlineData("default")]
    [InlineData("fast")]
    public void FailedLivePublisherUpdate_RequiresKnownGoodProfileBeforeNextRecording(string recoveryProfile)
    {
        options.Profiles["bad"] = new TrackerProfileOptions
        {
            Publish = new TrackerPublishProfileOptions { MulticastAddress = "not-an-ip" },
        };
        var initial = TrackerConfigurationResolver.Resolve(options);
        using var realPublisher = new UdpTrackerPacketPublisher(initial.PublisherOptions);
        var actualCoordinator = new TrackerCoordinator(
            new TrackerEngine(), new TrackerPacketGenerator(options.SourceName, options.Uuid),
            initial, snapshots, realPublisher, []);
        var actualRequests = new TrackerProfileRequestService(Options.Create(options), actualCoordinator, snapshots, capture);

        Assert.Throws<InvalidOperationException>(() => actualRequests.RequestProfileSwitch("bad"));
        Assert.False(capture.TryStart());
        Assert.True(capture.SettingsNeedRecovery);
        // 不完全な前回の要求を同値の成功として扱わない。
        Assert.Throws<InvalidOperationException>(() => actualRequests.RequestProfileSwitch("bad"));
        Assert.False(capture.TryStart());

        Assert.True(actualRequests.RequestProfileSwitch(recoveryProfile));
        Assert.Equal(recoveryProfile, snapshots.GetSnapshot().ActiveProfileName);
        Assert.False(capture.SettingsNeedRecovery);
        Assert.True(capture.TryStart());
        Assert.True(capture.TryStop(() => { }));
    }

    private sealed class DenyAtApplication(VisionPacketCaptureRuntimeControl control) : ITrackerProfileSwitchAdmission
    {
        internal int Checks { get; private set; }
        internal int Releases { get; private set; }

        public ITrackerProfileSwitchPermit? TryReserveProfileChange() =>
            control.TryReserveProfileChange() is { } actual ? new Permit(this, actual) : null;

        private sealed class Permit(DenyAtApplication owner, ITrackerProfileSwitchPermit actual) : ITrackerProfileSwitchPermit
        {
            public bool CanApply { get { owner.Checks++; return false; } }
            public void RecordApplicationResult(bool completed) => actual.RecordApplicationResult(completed);
            public void Dispose() { owner.Releases++; actual.Dispose(); }
        }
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
