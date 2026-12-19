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
public sealed partial class TrackerBallOutputThresholdTests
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
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.75");
        await view.Click("取消");
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Same(first, fixture.Snapshots.GetSnapshot().LatestFrame);

        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.75");
        await view.Click("適用");

        var changed = fixture.Snapshots.GetSnapshot();
        Assert.Equal("default", changed.ActiveProfileName);
        Assert.Equal(1, changed.ProfileGeneration);
        Assert.Null(changed.LatestFrame);
        Assert.Equal(.75, fixture.Requests.ReadBallVisibility()!.OutputFloor);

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
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.75");
        await view.Enter("0.2", "half-life");
        await view.Enter("27", "process-noise");
        await view.Enter("9", "measurement-noise");
        await view.Click("適用");
        Assert.Equal("0.75", await view.Value());
        Assert.Single(fixture.Sample().Balls);

        Assert.False(capture.SetEnabled(false));
        await view.Click("適用");
        Assert.Equal("0.75", await view.Value());
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(1.25, fixture.Requests.ReadBallVisibility()!.HalfLifeSeconds);
        Assert.Equal(6, fixture.Requests.ReadBallVisibility()!.ProcessNoise);
        Assert.Equal("27", await view.Value("process-noise"));
        Assert.Equal(3, fixture.Requests.ReadBallVisibility()!.MeasurementNoise);
        Assert.Equal("9", await view.Value("measurement-noise"));
        fail = false;
        Assert.True(capture.SetEnabled(false));
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(fixture.Sample().Balls);
        await view.Click("適用");
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Empty(fixture.Sample().Balls);
        Assert.Equal(.2, fixture.Requests.ReadBallVisibility()!.HalfLifeSeconds);
        Assert.Equal(27, fixture.Requests.ReadBallVisibility()!.ProcessNoise);
        Assert.Equal(9, fixture.Requests.ReadBallVisibility()!.MeasurementNoise);
    }

    /// <summary>表示後に別の設定を適用した場合、古い画面から現在値と同じ変更を送っても拒否します。</summary>
    [Fact]
    public void StaleEditIsRejectedBeforeComparingValues()
    {
        var fixture = new Fixture();
        var old = fixture.Requests.ReadBallVisibility()!;
        Assert.True(fixture.Requests.RequestProfileSwitch("fast"));
        Assert.True(fixture.Requests.RequestProfileSwitch("default"));
        var latest = fixture.Sample();
        Assert.False(fixture.Requests.RequestScreenBallVisibility(old, new(old.OutputFloor)));
        Assert.Equal(2, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Same(latest, fixture.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(.25, fixture.Requests.ReadBallVisibility()!.OutputFloor);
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
        var current = fixture.Requests.ReadBallVisibility()!;
        var last = fixture.Sample();
        Assert.False(fixture.Requests.RequestScreenBallVisibility(current, new(value)));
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
        Assert.Null(fixture.Requests.ReadBallVisibility());
        Assert.False(fixture.Requests.RequestScreenBallVisibility(new("default", 0, 0, 1, 1, 10_000, 1, 100), new(.75)));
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
        var edit = fixture.Requests.ReadBallVisibility()!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Publisher.OnApply = () =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        };

        bool ChangeThreshold() => fixture.Requests.RequestScreenBallVisibility(edit, new(.75));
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
        var actual = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(numericFirst ? "default" : "fast", actual.ProfileName);
        Assert.Equal(numericFirst ? .75 : .60, actual.OutputFloor);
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
        await view.Click("ボールの追跡設定を読み込む");
        var apply = await view.FindClick("適用");
        var input = await view.FindInput();
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.75");
        await view.SendInput(input, "0.90");
        await view.SendClick(apply);
        Assert.Equal("0.75", await view.Value());
        Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);

        await view.Click("適用");
        Assert.Equal(.75, fixture.Requests.ReadBallVisibility()!.OutputFloor);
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
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.80");
        Assert.Contains("default の適用値：出力下限 0.25", await view.Text());

        using var response = await client.PostAsync("/api/tracker/profile-switch/fast", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await view.Click("適用");
        Assert.Contains("fast の適用値：出力下限 0.6", await view.Text());
        Assert.Equal("0.80", await view.Value());
        Assert.Equal(1, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(fixture.Sample(.7f).Balls);

        await view.Click("ボールの追跡設定を読み込む");
        Assert.Contains("fast の適用値：出力下限 0.6", await view.Text());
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
        Assert.Contains("fast の適用値：出力下限 0.8", await view.Text());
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
        await view.Click("ボールの追跡設定を読み込む");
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
            Assert.Contains("default の適用値：出力下限 0.25", await view.Text());
            Assert.Equal("0.80", await view.Value());
            Assert.Equal(0, fixture.Snapshots.GetSnapshot().ProfileGeneration);
        }
        finally
        {
            release.Set();
        }

        Assert.True(await api.WaitAsync(TimeSpan.FromSeconds(10)));
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        Assert.Contains("fast の適用値：出力下限 0.6", await view.Text());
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
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.80");
        Assert.True(fixture.Requests.RequestProfileSwitch("fast"));
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        var oldContinue = await view.FindClick("現在の設定で編集を続ける");
        Assert.True(await view.IsApplyDisabled());

        Assert.True(fixture.Requests.RequestProfileSwitch("default"));
        await view.SendClick(oldContinue);
        Assert.Contains("default の適用値：出力下限 0.25", await view.Text());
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
        await view.Click("ボールの追跡設定を読み込む");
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
        Assert.Equal(.60, fixture.Requests.ReadBallVisibility()!.OutputFloor);
        for (var i = 0; i < 3; ++i)
        {
            Assert.Single(fixture.Sample(.7f).Balls);
            var snapshot = fixture.Snapshots.GetSnapshot();
            Assert.Equal(1, snapshot.ProfileGeneration);
            await view.Refresh(fixture.Options, snapshot).WaitAsync(TimeSpan.FromSeconds(2));
        }

        var recovered = (await view.Text()).Contains("fast の適用値：出力下限 0.6", StringComparison.Ordinal);
        Assert.True(midApplyDisabled && recovered,
            $"処理中の適用禁止={midApplyDisabled}、同じ世代での適用値表示回復={recovered}");
        Assert.DoesNotContain("default の適用値：出力下限 0.25", midText);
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
            var read = Task.Run(() => fixture.Requests.ReadBallVisibility());
            Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(update.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        Assert.Single((await update.WaitAsync(TimeSpan.FromSeconds(10))).Balls);
        Assert.Equal(.25, fixture.Requests.ReadBallVisibility()!.OutputFloor);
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
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.80");
        var old = requests.ReadBallVisibility()!;

        Assert.False(initial.PublisherOptions.PublishUdp);
        using var rejected = await client.PostAsync("/api/tracker/profile-switch/bad", null);
        Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
        Assert.Equal("default", snapshots.GetSnapshot().ActiveProfileName);
        Assert.Equal(0, snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(1, coordinator.CaptureAppliedConfiguration().Revision);
        Assert.False(capture.TryStart());
        var readDuringFailure = requests.ReadBallVisibility();

        using var recovered = await client.PostAsync("/api/tracker/profile-switch/default", null);
        Assert.Equal(HttpStatusCode.Accepted, recovered.StatusCode);
        Assert.Equal(1, snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(2, coordinator.CaptureAppliedConfiguration().Revision);
        Assert.True(capture.TryStart());
        Assert.True(capture.SetEnabled(false));
        Assert.False(requests.RequestScreenBallVisibility(old, new(.80)));
        Assert.False(requests.RequestScreenBallVisibility(new("bad", 1, .25, 1, 1, 10_000, 1, 100), new(.80)));

        await view.Refresh(options, snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        Assert.Equal("0.80", await view.Value());
        await view.Click("現在の設定で編集を続ける");
        Assert.Equal(.25, requests.ReadBallVisibility()!.OutputFloor);
        Assert.Equal(1, snapshots.GetSnapshot().ProfileGeneration);
        Assert.Single(SendBall(1).Balls);
        await view.Click("適用");

        Assert.Equal(.80, requests.ReadBallVisibility()!.OutputFloor);
        Assert.Equal("default", snapshots.GetSnapshot().ActiveProfileName);
        Assert.Equal(2, snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(3, coordinator.CaptureAppliedConfiguration().Revision);
        Assert.Contains("default の適用値：出力下限 0.8", await view.Text());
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

    /// <summary>同じ観測列を使い、画面から半減期だけを変えたときの可視度を未編集の対照と比較します。</summary>
    [Fact]
    public async Task HalfLifeEditChangesOnlyTheOccludedVisibilityAtThePublisher()
    {
        var control = new Fixture(halfLife: .4, floor: .1);
        var edited = new Fixture(halfLife: .4, floor: .1);
        await using var services = CreateServices(edited.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(edited.Options, edited.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.2", "half-life");
        await view.Click("適用");
        Assert.Equal(1, edited.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(.4, edited.Options.RuntimeOverrides.BallTracker.VisibilityHalfLifeSeconds);
        Assert.Null(edited.Coordinator.CapturePublishedProfileConfiguration()!.Value.Overrides!.BallTracker.OutputVisibilityThreshold);
        var samples = new (int ms, float? x)[]
        {
            (0,0), (100,0), (200,0), (300,0), (400,60), (500,60), (600,60), (800,null), (1000,null),
        };
        for (var i = 0; i < samples.Length; i++)
        {
            var (ms, x) = samples[i];
            var timestamp = 10 + ms / 1000d;
            var frame = new SSL_DetectionFrame { FrameNumber = (uint)i + 1, CameraId = 0, TCapture = timestamp, TSent = timestamp + .035 };
            if (x is float observed)
                frame.Balls.Add(new SSL_DetectionBall { X = observed, Y = 0, Z = 0, PixelX = 0, PixelY = 0, Confidence = .8f });
            var packet = new SSL_WrapperPacket { Detection = frame };
            var received = DateTimeOffset.UnixEpoch.AddSeconds(frame.TSent);
            var a = Assert.Single(Assert.Single(control.Coordinator.ProcessPacket(packet.Clone(), received).CommittedFrames).Balls);
            var b = Assert.Single(Assert.Single(edited.Coordinator.ProcessPacket(packet.Clone(), received).CommittedFrames).Balls);
            Assert.Equal((a.XMm, a.YMm, a.VXMmPerS, a.VYMmPerS), (b.XMm, b.YMm, b.VXMmPerS, b.VYMmPerS));
            var gapSeconds = Math.Max(0, ms - 600) / 1000d;
            Assert.Equal(.8 * Math.Pow(.5, gapSeconds / .4), a.Visibility, 5);
            Assert.Equal(.8 * Math.Pow(.5, gapSeconds / .2), b.Visibility, 5);
            Assert.Equal(a.Visibility, Assert.Single(control.Publisher.Packets.Last().TrackedFrame.Balls).Visibility);
            Assert.Equal(b.Visibility, Assert.Single(edited.Publisher.Packets.Last().TrackedFrame.Balls).Visibility);
        }
    }

    /// <summary>画面で半減期を空欄にしても出力下限だけを先に反映せず、取消ならどちらも変えません。</summary>
    [Fact]
    public async Task MalformedHalfLifeLeavesBothDraftsEditableUntilCancelled()
    {
        var fixture = new Fixture();
        var original = fixture.Requests.ReadBallVisibility()!;
        var frame = fixture.Sample();
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.75");
        await view.Enter("", "half-life");
        await view.Click("適用");
        Assert.Contains("いずれも適用していません", await view.Text());
        Assert.Equal("0.75", await view.Value());
        Assert.Equal("", await view.Value("half-life"));
        await view.Click("取消");
        Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(original, fixture.Requests.ReadBallVisibility());
    }

    /// <summary>半減期が不適合なら、同時に送った有効な出力下限も適用しません。</summary>
    /// <param name="invalid">正の有限値ではない半減期です。</param>
    [Theory]
    [InlineData(0d)]
    [InlineData(-.001d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidHalfLifeRejectsTheWholeEdit(double invalid)
    {
        var fixture = new Fixture();
        var initial = fixture.Requests.ReadBallVisibility()!;
        var frame = fixture.Sample();
        Assert.False(fixture.Requests.RequestScreenBallVisibility(initial, new(.75, invalid)));
        Assert.Equal(initial, fixture.Requests.ReadBallVisibility());
        Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);
    }

    /// <summary>既存処理の実効下限で比較し、0.0001秒と0.001秒の違いで再初期化しません。</summary>
    [Fact]
    public void PositiveSubMillisecondHalfLifeIsNormalizedWithoutASecondReset()
    {
        var fixture = new Fixture();
        var read = fixture.Requests.ReadBallVisibility()!;
        Assert.True(fixture.Requests.RequestScreenBallVisibility(read, new(.0001, .0001)));
        read = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(1, read.ProfileGeneration);
        Assert.Equal(.0001, read.OutputFloor);
        Assert.Equal(.001, read.HalfLifeSeconds);
        var frame = fixture.Sample();
        Assert.True(fixture.Requests.RequestScreenBallVisibility(read, new(HalfLifeSeconds: .001)));
        Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(read, fixture.Requests.ReadBallVisibility());
        Assert.True(fixture.Requests.RequestScreenBallVisibility(read, new(.001)));
        Assert.Equal(2, fixture.Requests.ReadBallVisibility()!.ProfileGeneration);
        var latest = fixture.Requests.ReadBallVisibility()!;
        Assert.True(fixture.Requests.RequestScreenBallVisibility(latest, new(HalfLifeSeconds: double.MaxValue)));
        Assert.Equal(double.MaxValue, fixture.Requests.ReadBallVisibility()!.HalfLifeSeconds);
    }

    /// <summary>別設定に引き継ぐのは編集した項目だけで、最新の対になる値は上書きしません。</summary>
    [Fact]
    public async Task RebaseKeepsTheHalfLifeDraftButRefreshesTheUntouchedFloor()
    {
        var fixture = new Fixture();
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter(".2", "half-life");
        Assert.True(fixture.Requests.RequestProfileSwitch("fast"));
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("現在の設定で編集を続ける");
        Assert.Equal("0.6", await view.Value());
        Assert.Equal(".2", await view.Value("half-life"));
        await view.Click("適用");
        var applied = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(.60, applied.OutputFloor);
        Assert.Equal(.2, applied.HalfLifeSeconds);
        Assert.Null(fixture.Coordinator.CapturePublishedProfileConfiguration()!.Value.Overrides!.BallTracker.OutputVisibilityThreshold);
    }

    /// <summary>別設定に下書きを移しても、元の設定と実効値が同じ半減期では上書きしません。</summary>
    /// <param name="originalHalfLife">最初の設定で適用済みの半減期です。</param>
    /// <param name="halfLifeDraft">下書きに入力する半減期です。</param>
    /// <param name="expectedHalfLife">切り替え先に出力下限も適用した後の半減期です。</param>
    [Theory]
    [InlineData(.001, "0.0001", .4)]
    [InlineData(.001, "0.001", .4)]
    [InlineData(.001, "0.2", .2)]
    [InlineData(.2, "0.0001", .001)]
    public async Task RebaseCarriesOnlyAnEffectiveHalfLifeEdit(double originalHalfLife, string halfLifeDraft, double expectedHalfLife)
    {
        var fixture = new Fixture(halfLife: originalHalfLife);
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.8");
        await view.Enter(halfLifeDraft, "half-life");
        Assert.True(fixture.Requests.RequestProfileSwitch("fast",
            runtimeOverrides: new() { BallTracker = new() { VisibilityHalfLifeSeconds = .4 } }));
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        Assert.True(await view.IsApplyDisabled());
        await view.Click("現在の設定で編集を続ける");
        await view.Click("適用");

        var applied = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal("fast", applied.ProfileName);
        Assert.Equal(2, applied.ProfileGeneration);
        Assert.Equal(.8, applied.OutputFloor);
        Assert.Equal(expectedHalfLife, applied.HalfLifeSeconds);
    }

    /// <summary>設定が切り替わっても不正な下書きは残り、出力下限だけは適用できません。</summary>
    /// <param name="halfLifeDraft">半減期の空欄または範囲外の入力です。</param>
    [Theory]
    [InlineData("")]
    [InlineData("0")]
    public async Task RebaseKeepsInvalidHalfLifeDraftForAtomicValidation(string halfLifeDraft)
    {
        var fixture = new Fixture(halfLife: .001);
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.8");
        await view.Enter(halfLifeDraft, "half-life");
        Assert.True(fixture.Requests.RequestProfileSwitch("fast",
            runtimeOverrides: new() { BallTracker = new() { VisibilityHalfLifeSeconds = .4 } }));
        var switched = fixture.Requests.ReadBallVisibility()!;
        var frame = fixture.Sample(.7f);
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("現在の設定で編集を続ける");
        await view.Click("適用");

        Assert.Equal(halfLifeDraft, await view.Value("half-life"));
        Assert.Equal("0.8", await view.Value());
        Assert.Contains("いずれも適用していません", await view.Text());
        Assert.Equal(switched, fixture.Requests.ReadBallVisibility());
        Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);
    }

    private static ServiceProvider CreateServices(TrackerProfileRequestService requests) =>
        new ServiceCollection().AddLogging().AddSingleton(requests).BuildServiceProvider();

    private sealed class Fixture
    {
        private uint frameNumber;

        internal Fixture(bool enabled = true, VisionPacketCaptureRuntimeControl? capture = null, double? halfLife = 1.25, double floor = .25)
            : this(enabled, capture, [], halfLife, floor)
        {
        }

        internal Fixture(bool enabled, VisionPacketCaptureRuntimeControl? capture, IEnumerable<ITrackerObserver> observers, double? halfLife = 1.25, double floor = .25)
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
                        BallTracker = new() { OutputVisibilityThreshold = floor, MeasurementNoise = 3, TrackLifetimeNs = 2_000_000_000L },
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
                    BallTracker = new() { ProcessNoise = 6, VisibilityHalfLifeSeconds = halfLife },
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
                frame.ComponentType == typeof(BallVisibilityEditor)).ComponentId;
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
        internal async Task Enter(string value, string field = "floor") => await SendInput(await FindInput(field), value);

        internal Task<ulong> FindClick(string text) => Dispatcher.InvokeAsync(() => Assert.Single(FindButtons(text)));
        internal Task<ulong> FindInput(string field = "floor") => Dispatcher.InvokeAsync(() => Assert.Single(AttributesFor("input", "oninput", name: field)).AttributeEventHandlerId);

        internal Task SendClick(ulong handler) => Dispatcher.InvokeAsync(() =>
            DispatchEventAsync(handler, null, new MouseEventArgs()));

        internal Task SendInput(ulong handler, string value) => Dispatcher.InvokeAsync(() =>
            DispatchEventAsync(handler, null, new ChangeEventArgs { Value = value }));

        internal Task<string?> Value(string field = "floor") => Dispatcher.InvokeAsync(() => Assert.Single(AttributesFor("input", "value", name: field)).AttributeValue as string);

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

        internal Task<bool> HasReadButton() => Dispatcher.InvokeAsync(() => FindButtons("ボールの追跡設定を読み込む").Any());

        internal Task<bool> IsApplyDisabled() => Dispatcher.InvokeAsync(() => AttributesFor("button", "disabled", "適用").Any());

        private IEnumerable<ulong> FindButtons(string text) => AttributesFor("button", "onclick", text)
            .Select(frame => frame.AttributeEventHandlerId);

        private IEnumerable<RenderTreeFrame> AttributesFor(string element, string attribute, string? content = null, string? name = null)
        {
            var frames = GetCurrentRenderTreeFrames(editor);
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != element)
                    continue;

                var children = frames.Array.AsSpan(i + 1, frame.ElementSubtreeLength - 1).ToArray();
                if (name is not null && !children.Any(child => child.FrameType == RenderTreeFrameType.Attribute &&
                    child.AttributeName == "name" && Equals(child.AttributeValue, name)))
                    continue;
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
