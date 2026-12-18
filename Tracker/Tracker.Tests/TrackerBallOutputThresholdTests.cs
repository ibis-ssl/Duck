using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracker.Core;
using Tracker.DebugHost.Components.Vision;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;

namespace Tracker.Tests;

/// <summary>球を出力する下限が、画面の操作から実際の追跡と配信結果に届くことを確認します。</summary>
public sealed class TrackerBallOutputThresholdTests
{
    /// <summary>実際の入力イベントでしきい値を上げると次の同じ球が出なくなり、取消では変更しません。</summary>
    [Fact]
    public async Task TrackedPanel_ChangesOutputOnTheNextFrameWithoutChangingThePublisher()
    {
        var fixture = new Fixture();
        var first = fixture.Sample();
        Assert.Single(first.Balls);

        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.75");
        await view.Click("取消");
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Same(first, fixture.Snapshots.GetSnapshot().LatestFrame);

        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.75");
        await view.Click("適用");

        var changed = fixture.Snapshots.GetSnapshot();
        Assert.Equal("default", changed.ActiveProfileName);
        Assert.Equal(1, changed.ProfileGeneration);
        Assert.Null(changed.LatestFrame);
        Assert.Equal(.75, fixture.Requests.ReadBallOutputThreshold()!.Value);

        var next = fixture.Sample();
        Assert.Empty(next.Balls);
        Assert.Equal(first.FrameNumber + 1, next.FrameNumber);
        Assert.Equal(2, fixture.Publisher.Packets.Count);
        Assert.Single(fixture.Publisher.Packets[0].TrackedFrame.Balls);
        Assert.Empty(fixture.Publisher.Packets[1].TrackedFrame.Balls);
        Assert.All(fixture.Publisher.Packets, packet =>
        {
            Assert.Equal("test-source", packet.SourceName);
            Assert.Equal("test-uuid", packet.Uuid);
        });
        Assert.Equal(11010, fixture.Publisher.Configuration.Port);
        Assert.Equal("239.1.2.3", fixture.Publisher.Configuration.MulticastAddress);
        var (_, applied, _) = fixture.Coordinator.CaptureAppliedConfiguration();
        Assert.Equal(.25, fixture.Options.Profiles["default"].BallTracker.OutputVisibilityThreshold);
        Assert.Equal(6, applied.EngineSettings.BallTracker.ProcessNoise);
        Assert.Equal(3, applied.EngineSettings.BallTracker.MeasurementNoise);
        Assert.Equal(1.25, applied.EngineSettings.BallTracker.VisibilityHalfLifeSeconds);
        Assert.Equal(.63, applied.EngineSettings.RobotTracker.Gate);

        await view.Click("適用");
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Same(next, fixture.Snapshots.GetSnapshot().LatestFrame);
        await view.Enter("0");
        await view.Click("適用");
        Assert.Equal(2, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(fixture.Sample().Balls);
    }

    /// <summary>録画中と確定失敗中は適用を拒否し、元の編集値を明示再試行まで保持します。</summary>
    [Fact]
    public async Task TrackedPanel_DoesNotApplyDuringRecordingOrAutoApplyAfterSave()
    {
        bool fail = true;
        var capture = new VisionPacketCaptureRuntimeControl(false, changeCapture: enabled =>
        {
            if (!enabled && fail)
                throw new IOException("一時的な保存失敗");
        });
        var fixture = new Fixture(capture: capture);
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        Assert.True(capture.SetEnabled(true));
        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.75");
        await view.Click("適用");
        Assert.Equal("0.75", await view.Value());
        Assert.Single(fixture.Sample().Balls);

        Assert.False(capture.SetEnabled(false));
        await view.Click("適用");
        Assert.Equal("0.75", await view.Value());
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        fail = false;
        Assert.True(capture.SetEnabled(false));
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(fixture.Sample().Balls);
        await view.Click("適用");
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Empty(fixture.Sample().Balls);
    }

    /// <summary>表示後に別の設定を適用した場合、古い画面から現在値と同じ変更を送っても拒否します。</summary>
    [Fact]
    public void StaleEditIsRejectedBeforeComparingValues()
    {
        var fixture = new Fixture();
        var old = fixture.Requests.ReadBallOutputThreshold()!;
        Assert.True(fixture.Requests.RequestProfileSwitch("fast"));
        Assert.True(fixture.Requests.RequestProfileSwitch("default"));
        var latest = fixture.Sample();
        Assert.False(fixture.Requests.RequestScreenBallOutputThreshold(old));
        Assert.Equal(2, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Same(latest, fixture.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(.25, fixture.Requests.ReadBallOutputThreshold()!.Value);
    }

    /// <summary>非有限または範囲外の下限は受け付けず、出力と適用世代も変えません。</summary>
    /// <param name="value">許容できない出力下限です。</param>
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-.001)]
    [InlineData(1.001)]
    public void InvalidEditLeavesTheRunningSettingsUntouched(double value)
    {
        var fixture = new Fixture();
        var current = fixture.Requests.ReadBallOutputThreshold()!;
        var last = fixture.Sample();
        Assert.False(fixture.Requests.RequestScreenBallOutputThreshold(current with { Value = value }));
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Same(last, fixture.Snapshots.GetSnapshot().LatestFrame);
        Assert.Single(fixture.Sample().Balls);
    }

    /// <summary>再生専用など追跡が無効な場合、画面に数値編集を出さず要求を拒否します。</summary>
    [Fact]
    public async Task ADisabledTrackerCannotBeEdited()
    {
        var fixture = new Fixture(enabled: false);
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        Assert.False(await view.HasReadButton());
        Assert.Null(fixture.Requests.ReadBallOutputThreshold());
        Assert.False(fixture.Requests.RequestScreenBallOutputThreshold(new("default", 0, .75)));
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
    }

    /// <summary>数値編集と設定名指定を重ね、どちらが先でも後の要求で設定を上書きしません。</summary>
    /// <param name="numericFirst">真なら数値編集を先に受け付けます。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NumericAndNamedChangesKeepTheFirstAcceptedRequest(bool numericFirst)
    {
        var capture = new VisionPacketCaptureRuntimeControl(false);
        var fixture = new Fixture(capture: capture);
        var edit = fixture.Requests.ReadBallOutputThreshold()! with { Value = .75 };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Publisher.OnApply = () =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        };

        bool ChangeThreshold() => fixture.Requests.RequestScreenBallOutputThreshold(edit);
        bool ChangeProfile() => fixture.Requests.RequestProfileSwitch("fast");

        var first = Task.Run(() => numericFirst ? ChangeThreshold() : ChangeProfile());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var later = Task.Run(() => numericFirst ? ChangeProfile() : ChangeThreshold());
            Assert.False(await later.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(capture.TryStart());
        }
        finally
        {
            release.Set();
        }

        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        var actual = fixture.Requests.ReadBallOutputThreshold()!;
        Assert.Equal(numericFirst ? "default" : "fast", actual.ProfileName);
        Assert.Equal(numericFirst ? .75 : .60, actual.Value);
        Assert.True(capture.TryStart());
    }

    /// <summary>設定の読み直し後、前の入力と適用を送り直しても新しい編集には作用しません。</summary>
    [Fact]
    public async Task TrackedPanel_DoesNotRedispatchAnEventFromAnEarlierEdit()
    {
        var fixture = new Fixture();
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services, delayDisplayAcknowledgement: true);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの出力下限を読み込む");
        var apply = await view.FindClick("適用");
        var input = await view.FindInput();
        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.75");
        await view.SendInput(input, "0.90");
        await view.SendClick(apply);
        Assert.Equal("0.75", await view.Value());
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);

        await view.Click("適用");
        Assert.Equal(.75, fixture.Requests.ReadBallOutputThreshold()!.Value);
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
    }

    /// <summary>名前の切り替えを優先し、画面では新しい適用値と古い下書きを別々に保持します。</summary>
    [Fact]
    public async Task TrackedPanel_KeepsDraftAndShowsLatestSettingsAfterAnApiSwitch()
    {
        var fixture = new Fixture();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(fixture.Requests);
        await using var host = builder.Build();
        host.MapTrackerProfileSwitch();
        await host.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
        await using var view = new PanelRenderer(host.Services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.80");
        Assert.Contains("default の適用値：0.25", await view.Text());

        using var response = await client.PostAsync("/api/tracker/profile-switch/fast", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await view.Click("適用");
        Assert.Contains("fast の適用値：0.6", await view.Text());
        Assert.Equal("0.80", await view.Value());
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(fixture.Sample(.7f).Balls);

        await view.Click("ボールの出力下限を読み込む");
        Assert.Contains("fast の適用値：0.6", await view.Text());
        Assert.Equal("0.80", await view.Value());
        await view.Click("適用");
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(fixture.Sample(.7f).Balls);

        await view.Click("現在の設定で編集を続ける");
        Assert.Equal("0.80", await view.Value());
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(fixture.Sample(.7f).Balls);
        await view.Click("適用");
        Assert.Equal("fast", fixture.Snapshots.GetSnapshot().ActiveProfileName);
        Assert.Equal(2, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Contains("fast の適用値：0.8", await view.Text());
        Assert.Empty(fixture.Sample(.7f).Balls);
    }

    /// <summary>先着APIの反映中は待たずに拒否し、親画面の次の更新で確定値だけを表示します。</summary>
    [Fact]
    public async Task TrackedPanel_RefreshesTheAppliedValueWhenTheEarlierApiCompletes()
    {
        var fixture = new Fixture();
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.80");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Publisher.OnApply = () =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        };
        var api = Task.Run(() => fixture.Requests.RequestProfileSwitch("fast"));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await view.Click("適用").WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("default の適用値：0.25", await view.Text());
            Assert.Equal("0.80", await view.Value());
            Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        }
        finally
        {
            release.Set();
        }

        Assert.True(await api.WaitAsync(TimeSpan.FromSeconds(10)));
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        Assert.Contains("fast の適用値：0.6", await view.Text());
        Assert.Equal("0.80", await view.Value());
        Assert.True(await view.IsApplyDisabled());
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
    }

    /// <summary>編集中に設定がさらに切り替わった場合、以前に表示した継続ボタンで編集先を変更しません。</summary>
    [Fact]
    public async Task TrackedPanel_OnlyContinuesEditingTheDisplayedGeneration()
    {
        var fixture = new Fixture();
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.80");
        Assert.True(fixture.Requests.RequestProfileSwitch("fast"));
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        var oldContinue = await view.FindClick("現在の設定で編集を続ける");
        Assert.True(await view.IsApplyDisabled());

        Assert.True(fixture.Requests.RequestProfileSwitch("default"));
        await view.SendClick(oldContinue);
        Assert.Contains("default の適用値：0.25", await view.Text());
        Assert.Equal("0.80", await view.Value());
        Assert.True(await view.IsApplyDisabled());
        Assert.Equal(2, fixture.Snapshots.GetSnapshot().ProfileGeneration);

        await view.Click("現在の設定で編集を続ける");
        Assert.False(await view.IsApplyDisabled());
        Assert.Equal(2, fixture.Snapshots.GetSnapshot().ProfileGeneration);
    }

    /// <summary>本番の受信設定切り替えが処理中でも表示を止めず、同じ世代の親更新で適用値を回復します。</summary>
    [Fact]
    public async Task TrackedPanel_RefreshesOnTheSameGenerationAfterTheProductionObserverCompletes()
    {
        var receiverOptions = new VisionReceiverOptions
        {
            Profiles = { ["fast"] = new VisionReceiverProfileOptions { Port = 10007 } },
        };
        using var receiverStore = new VisionReceiverRuntimeOptionsStore(VisionReceiverConfigurationResolver.Resolve(receiverOptions, "default"));
        var observer = new VisionReceiverProfileSwitchObserver(Microsoft.Extensions.Options.Options.Create(receiverOptions), receiverStore);
        var fixture = new Fixture(enabled: true, capture: null, observers: [observer]);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(fixture.Requests);
        await using var host = builder.Build();
        host.MapTrackerProfileSwitch();
        await host.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
        await using var view = new PanelRenderer(host.Services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.80");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registration = receiverStore.GetSnapshot().ChangeToken.Register(() =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });

        bool midApplyDisabled;
        string midText;
        var api = client.PostAsync("/api/tracker/profile-switch/fast", null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var snapshotWhilePending = fixture.Snapshots.GetSnapshot();
            Assert.Equal(1, snapshotWhilePending.ProfileGeneration);
            Assert.Equal("fast", snapshotWhilePending.ActiveProfileName);
            Assert.False(api.IsCompleted);
            await view.Refresh(fixture.Options, snapshotWhilePending).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(api.IsCompleted);
            midApplyDisabled = await view.IsApplyDisabled();
            midText = await view.Text();
            Assert.Equal("0.80", await view.Value());
        }
        finally
        {
            release.Set();
        }

        using var response = await api.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(.60, fixture.Requests.ReadBallOutputThreshold()!.Value);
        for (var i = 0; i < 3; ++i)
        {
            Assert.Single(fixture.Sample(.7f).Balls);
            var snapshot = fixture.Snapshots.GetSnapshot();
            Assert.Equal(1, snapshot.ProfileGeneration);
            await view.Refresh(fixture.Options, snapshot).WaitAsync(TimeSpan.FromSeconds(2));
        }

        var recovered = (await view.Text()).Contains("fast の適用値：0.6", StringComparison.Ordinal);
        Assert.True(midApplyDisabled && recovered,
            $"処理中の適用禁止={midApplyDisabled}、同じ世代での適用値表示回復={recovered}");
        Assert.DoesNotContain("default の適用値：0.25", midText);
        Assert.Contains("fast の適用値を確認しています。", midText);
        Assert.True(await view.IsApplyDisabled());
        Assert.Equal("0.80", await view.Value());
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
    }

    /// <summary>通常の追跡処理が保持するロックを待たず、次に読み出せるときに設定を返します。</summary>
    [Fact]
    public async Task AppliedValueRead_DoesNotWaitForABusyCoordinator()
    {
        var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Publisher.OnPublish = () =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        };
        var update = Task.Run(() => fixture.Sample());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var read = Task.Run(() => fixture.Requests.ReadBallOutputThreshold());
            Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(update.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        Assert.Single((await update.WaitAsync(TimeSpan.FromSeconds(10))).Balls);
        Assert.Equal(.25, fixture.Requests.ReadBallOutputThreshold()!.Value);
    }

    /// <summary>配信設定の失敗から正常な設定を再適用すると、異なる録画版に阻まれず画面編集を再開できます。</summary>
    [Fact]
    public async Task TrackedPanel_CanContinueEditingAfterRecoveringFromAnInvalidUdpDestination()
    {
        var options = new TrackerOptions
        {
            PublishUdp = false,
            Profiles = new()
            {
                ["default"] = new()
                {
                    Engine = new() { ReorderWindowNs = 0, MergeWindowNs = 0 },
                    BallTracker = new() { OutputVisibilityThreshold = .25 },
                },
                ["bad"] = new() { Publish = new() { MulticastAddress = "not-an-ip" } },
            },
        };
        var snapshots = new TrackedSnapshotStore();
        var initial = TrackerConfigurationResolver.Resolve(options);
        using var publisher = new UdpTrackerPacketPublisher(initial.PublisherOptions);
        var coordinator = new TrackerCoordinator(new TrackerEngine(), new TrackerPacketGenerator("test-source", "test-id"),
            initial, snapshots, publisher, []);
        var capture = new VisionPacketCaptureRuntimeControl(false);
        var requests = new TrackerProfileRequestService(Microsoft.Extensions.Options.Options.Create(options), coordinator, snapshots, capture);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(requests);
        await using var host = builder.Build();
        host.MapTrackerProfileSwitch();
        await host.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
        await using var view = new PanelRenderer(host.Services);
        await view.Show(options, snapshots.GetSnapshot());
        await view.Click("ボールの出力下限を読み込む");
        await view.Enter("0.80");
        var old = requests.ReadBallOutputThreshold()!;

        Assert.False(initial.PublisherOptions.PublishUdp);
        using var rejected = await client.PostAsync("/api/tracker/profile-switch/bad", null);
        Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
        Assert.Equal("default", snapshots.GetSnapshot().ActiveProfileName);
        Assert.Equal(0, snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(1, coordinator.CaptureAppliedConfiguration().Revision);
        Assert.False(capture.TryStart());
        var readDuringFailure = requests.ReadBallOutputThreshold();

        using var recovered = await client.PostAsync("/api/tracker/profile-switch/default", null);
        Assert.Equal(HttpStatusCode.Accepted, recovered.StatusCode);
        Assert.Equal(1, snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(2, coordinator.CaptureAppliedConfiguration().Revision);
        Assert.True(capture.TryStart());
        Assert.True(capture.SetEnabled(false));
        Assert.False(requests.RequestScreenBallOutputThreshold(old with { Value = .80 }));
        Assert.False(requests.RequestScreenBallOutputThreshold(new("bad", 1, .80)));

        await view.Refresh(options, snapshots.GetSnapshot());
        await view.Click("ボールの出力下限を読み込む");
        Assert.Equal("0.80", await view.Value());
        await view.Click("現在の設定で編集を続ける");
        Assert.Equal(.25, requests.ReadBallOutputThreshold()!.Value);
        Assert.Equal(1, snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(SendBall(1).Balls);
        await view.Click("適用");

        Assert.Equal(.80, requests.ReadBallOutputThreshold()!.Value);
        Assert.Equal("default", snapshots.GetSnapshot().ActiveProfileName);
        Assert.Equal(2, snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(3, coordinator.CaptureAppliedConfiguration().Revision);
        Assert.Contains("default の適用値：0.8", await view.Text());
        Assert.Empty(SendBall(2).Balls);
        Assert.Null(readDuringFailure);

        TrackerFrame SendBall(uint frameNumber)
        {
            var timestamp = 1.0 + frameNumber / 60d;
            var detection = new SSL_DetectionFrame { FrameNumber = frameNumber, CameraId = 0, TCapture = timestamp, TSent = timestamp };
            detection.Balls.Add(new SSL_DetectionBall { Confidence = .7f, X = 20, Y = 0, Z = 0 });
            return Assert.Single(coordinator.ProcessPacket(new SSL_WrapperPacket { Detection = detection },
                DateTimeOffset.UnixEpoch.AddSeconds(timestamp)).CommittedFrames);
        }
    }

    private static ServiceProvider CreateServices(TrackerProfileRequestService requests) =>
        new ServiceCollection().AddLogging().AddSingleton(requests).BuildServiceProvider();

    private sealed class Fixture
    {
        private uint frameNumber;

        internal Fixture(bool enabled = true, VisionPacketCaptureRuntimeControl? capture = null)
            : this(enabled, capture, [])
        {
        }

        internal Fixture(bool enabled, VisionPacketCaptureRuntimeControl? capture, IEnumerable<ITrackerObserver> observers)
        {
            Options = new()
            {
                Enabled = enabled,
                PublishUdp = false,
                Profiles = new()
                {
                    ["default"] = new()
                    {
                        Engine = new() { ReorderWindowNs = 0, MergeWindowNs = 0 },
                        BallTracker = new() { OutputVisibilityThreshold = .25, MeasurementNoise = 3 },
                    },
                    ["fast"] = new()
                    {
                        Engine = new() { ReorderWindowNs = 0, MergeWindowNs = 0 },
                        BallTracker = new() { OutputVisibilityThreshold = .60 },
                    },
                },
                RuntimeOverrides = new()
                {
                    Publish = new() { Port = 11010, MulticastAddress = "239.1.2.3" },
                    RobotTracker = new() { Gate = .63 },
                    BallTracker = new() { ProcessNoise = 6, VisibilityHalfLifeSeconds = 1.25 },
                },
            };
            Coordinator = new(new TrackerEngine(), new TrackerPacketGenerator("test-source", "test-uuid"),
                TrackerConfigurationResolver.Resolve(Options), Snapshots, Publisher, observers);
            Requests = new(Microsoft.Extensions.Options.Options.Create(Options), Coordinator, Snapshots,
                capture ?? new VisionPacketCaptureRuntimeControl(false));
        }

        internal TrackerOptions Options { get; }
        internal TrackedSnapshotStore Snapshots { get; } = new();
        internal PacketPublisher Publisher { get; } = new();
        internal TrackerCoordinator Coordinator { get; }
        internal TrackerProfileRequestService Requests { get; }

        internal TrackerFrame Sample(float confidence = .5f)
        {
            frameNumber++;
            var timestamp = 1.0 + frameNumber / 60d;
            var detection = new SSL_DetectionFrame { FrameNumber = frameNumber, CameraId = 0, TCapture = timestamp, TSent = timestamp };
            detection.Balls.Add(new SSL_DetectionBall { Confidence = confidence, X = 20, Y = 0, Z = 0 });
            return Assert.Single(Coordinator.ProcessPacket(new SSL_WrapperPacket { Detection = detection },
                DateTimeOffset.UnixEpoch.AddSeconds(timestamp)).CommittedFrames);
        }
    }

    private sealed class PacketPublisher : ITrackerPacketPublisher
    {
        internal List<TrackerWrapperPacket> Packets { get; } = [];
        internal Action? OnApply { get; set; }
        internal Action? OnPublish { get; set; }
        internal TrackerPublisherOptions Configuration { get; private set; } = new();

        /// <summary>実際の配信側に渡った設定を記録します。</summary>
        /// <param name="options">配信先と識別子の設定です。</param>
        public void ApplyConfiguration(TrackerPublisherOptions options)
        {
            Configuration = options;
            OnApply?.Invoke();
        }

        /// <summary>計算結果から作った配信パケットをネットワークに出さず記録します。</summary>
        /// <param name="packet">生成されたパケットです。</param>
        public void Publish(TrackerWrapperPacket packet)
        {
            Packets.Add(packet);
            OnPublish?.Invoke();
        }
    }

    #pragma warning disable BL0006
    private sealed class PanelRenderer(IServiceProvider services, bool delayDisplayAcknowledgement = false) :
        Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        private int root;
        private int editor;
        private readonly TaskCompletionSource displayAcknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        internal Task Show(TrackerOptions options, TrackedSnapshot snapshot) => Dispatcher.InvokeAsync(async () =>
        {
            root = AssignRootComponentId(InstantiateComponent(typeof(TrackedDetailsPanel)));
            await RenderRootComponentAsync(root, Parameters(options, snapshot));
            var frames = GetCurrentRenderTreeFrames(root);
            editor = frames.Array.Take(frames.Count).Single(frame => frame.FrameType == RenderTreeFrameType.Component &&
                frame.ComponentType == typeof(BallOutputThresholdEditor)).ComponentId;
        });

        internal Task Refresh(TrackerOptions options, TrackedSnapshot snapshot) => Dispatcher.InvokeAsync(() =>
            RenderRootComponentAsync(root, Parameters(options, snapshot)));

        private static ParameterView Parameters(TrackerOptions options, TrackedSnapshot snapshot) =>
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(TrackedDetailsPanel.ViewState)] = TrackedVisionViewState.FromSnapshot(snapshot),
                [nameof(TrackedDetailsPanel.ProfileControl)] = TrackerProfileControlViewState.FromOptions(options, snapshot),
            });

        internal async Task Click(string text) => await SendClick(await FindClick(text));
        internal async Task Enter(string value) => await SendInput(await FindInput(), value);

        internal Task<ulong> FindClick(string text) => Dispatcher.InvokeAsync(() => Assert.Single(FindButtons(text)));
        internal Task<ulong> FindInput() => Dispatcher.InvokeAsync(() => Assert.Single(InputAttributes("oninput")).AttributeEventHandlerId);

        internal Task SendClick(ulong handler) => Dispatcher.InvokeAsync(() =>
            DispatchEventAsync(handler, null, new MouseEventArgs()));

        internal Task SendInput(ulong handler, string value) => Dispatcher.InvokeAsync(() =>
            DispatchEventAsync(handler, null, new ChangeEventArgs { Value = value }));

        internal Task<string?> Value() => Dispatcher.InvokeAsync(() => Assert.Single(InputAttributes("value")).AttributeValue as string);

        internal Task<string> Text() => Dispatcher.InvokeAsync(() =>
        {
            var frames = GetCurrentRenderTreeFrames(editor);
            return string.Concat(frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
            {
                RenderTreeFrameType.Text => frame.TextContent,
                RenderTreeFrameType.Markup => frame.MarkupContent,
                _ => "",
            }));
        });

        internal Task<bool> HasReadButton() => Dispatcher.InvokeAsync(() => FindButtons("ボールの出力下限を読み込む").Any());

        internal Task<bool> IsApplyDisabled() => Dispatcher.InvokeAsync(() => AttributesFor("button", "disabled", "適用").Any());

        private IEnumerable<ulong> FindButtons(string text) => AttributesFor("button", "onclick", text)
            .Select(frame => frame.AttributeEventHandlerId);

        private IEnumerable<RenderTreeFrame> InputAttributes(string attribute) => AttributesFor("input", attribute);

        private IEnumerable<RenderTreeFrame> AttributesFor(string element, string attribute, string? content = null)
        {
            var frames = GetCurrentRenderTreeFrames(editor);
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != element)
                    continue;

                var children = frames.Array.AsSpan(i + 1, frame.ElementSubtreeLength - 1).ToArray();
                if (content is not null && !children.Any(child =>
                    child.FrameType == RenderTreeFrameType.Text && child.TextContent.Trim() == content ||
                    child.FrameType == RenderTreeFrameType.Markup && child.MarkupContent.Trim() == content))
                    continue;

                foreach (var child in children)
                    if (child.FrameType == RenderTreeFrameType.Attribute && child.AttributeName == attribute)
                        yield return child;
            }
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) =>
            delayDisplayAcknowledgement ? displayAcknowledgement.Task : Task.CompletedTask;
        protected override void HandleException(Exception exception) =>
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
    }
    #pragma warning restore BL0006
}
