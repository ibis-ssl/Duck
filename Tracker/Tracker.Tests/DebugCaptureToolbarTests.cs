using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Tracker.Core;
using Tracker.DebugHost.Capture;
using Tracker.DebugHost.Components.Pages;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;
using TrackerConnectionLib;

namespace Tracker.Tests;

public sealed partial class DebugCaptureArchiveTests
{
    private const string StartLabel = "録画を開始";
    private const string StopLabel = "録画を停止して保存";
    private const string RetryLabel = "同じ録画の保存を再試行";
    private const string EndLabel = "未保存のまま終了";
    private const string ReplaceLabel = "前回は未保存のまま新規録画";

    /// <summary>同じ停止イベントが再着しても、未保存終了や新規録画にはなりません。</summary>
    [Theory]
    [InlineData("normal")]
    [InlineData("retry")]
    [InlineData("reload-end")]
    [InlineData("reload-replace")]
    public async Task DuplicateStopClickRetainsFailedCaptureUntilAnExplicitAction(string scenario)
    {
        using var config = (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection().Build();
        DebugCaptureRecorder? recorder = null;
        var control = new VisionPacketCaptureRuntimeControl(false,
            changeCapture: on => recorder!.SetRecording(on), endWithoutSaving: () => recorder!.EndWithoutSaving());
        var snapshots = new TrackedSnapshotStore();
        var (allocated, profiles) = Create(configuration: config, snapshots: snapshots, captureAdmission: control);
        using var cleanup = allocated;
        recorder = allocated;

        await using var app = CreateToolbarHost(profiles, config, control, snapshots);
        app.MapTrackerProfileSwitch();
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var logger = app.Services.GetRequiredService<ILoggerFactory>();
        await using var view = new ToolbarRenderer(app.Services, logger);
        await using var secondView = new ToolbarRenderer(app.Services, logger);
        async Task<HttpStatusCode> RequestFastProfile()
        {
            using var response = await client.PostAsync("/api/tracker/profile-switch/fast", null);
            return response.StatusCode;
        }

        await view.Show();
        var start = await view.Button(StartLabel);
        await view.Click(start);
        await view.Click(start);
        await secondView.Show();
        var stop = await view.Button(StopLabel);
        var stopFromSecondView = await secondView.Button(StopLabel);
        var partial = Assert.Single(Directory.GetFiles(folder, "*.partial"));
        var final = partial[..^".partial".Length];
        Assert.Equal(HttpStatusCode.Conflict, await RequestFastProfile());
        allocated.Capture([41], new IPEndPoint(IPAddress.Loopback, 19010), DateTimeOffset.UtcNow);
        if (scenario.StartsWith("reload", StringComparison.Ordinal))
            config.Reload();
        else if (scenario == "retry")
            File.WriteAllText(final, "既存ファイル");

        await view.Click(stop);
        if (scenario == "normal")
        {
            Assert.Equal(CaptureStopOutcome.Saved, control.LastStopOutcome);
            await view.Click(stop);
            await secondView.Click(stopFromSecondView);
            Assert.Empty(Directory.GetFiles(folder, "*.partial"));
            Assert.Equal((byte)41, ReadOnlyVisionByte(Read(final)));
            Assert.Equal(HttpStatusCode.Accepted, await RequestFastProfile());
        }
        else
        {
            // 同じ ID と、別の画面で同じ録画に対して発行した ID をどちらも再配送します。
            var expected = scenario == "retry" ? CaptureStopOutcome.RetryPossible : CaptureStopOutcome.CannotSave;
            Assert.Equal(expected, control.LastStopOutcome);
            Assert.Equal(HttpStatusCode.Conflict, await RequestFastProfile());
            var original = File.ReadAllBytes(partial);
            if (scenario == "retry")
                File.Move(final, final + ".prior");

            await view.Click(stop);
            await secondView.Click(stopFromSecondView);
            var status = await RequestFastProfile();
            Assert.True(
                control.LastStopOutcome == expected && Directory.GetFiles(folder, "*.partial").Length == 1,
                $"停止イベント再着後: {control.LastStopOutcome}, .partial={Directory.GetFiles(folder, "*.partial").Length}, HTTP={(int)status}");
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal(original, File.ReadAllBytes(partial));
            Assert.Empty(Directory.GetFiles(folder, "*.mcap"));

            if (scenario == "retry")
            {
                await view.Click(await view.Button(RetryLabel));
                Assert.Equal(CaptureStopOutcome.Saved, control.LastStopOutcome);
                Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "*.mcap"))));
                Assert.Equal("既存ファイル", File.ReadAllText(final + ".prior"));
                Assert.Equal(HttpStatusCode.Accepted, await RequestFastProfile());
            }
            else
            {
                var end = await view.Button(EndLabel);
                var replace = await view.Button(ReplaceLabel);
                if (scenario == "reload-replace")
                {
                    await view.Click(replace);
                    Assert.Equal(CaptureStopOutcome.EndedWithoutSaving, control.LastStopOutcome);
                    Assert.Equal(HttpStatusCode.Conflict, await RequestFastProfile());
                    Assert.Equal(2, Directory.GetFiles(folder, "*.partial").Length);

                    // 新しい録画も同じ確定不能状態にしたうえで、前の終了・開始を受け付けないことを確かめます。
                    config.Reload();
                    await view.Click(await view.Button(StopLabel));
                    Assert.Equal(CaptureStopOutcome.CannotSave, control.LastStopOutcome);
                    await view.Click(end);
                    await view.Click(replace);
                    Assert.Equal(CaptureStopOutcome.CannotSave, control.LastStopOutcome);
                    Assert.Equal(2, Directory.GetFiles(folder, "*.partial").Length);
                    Assert.Equal(HttpStatusCode.Conflict, await RequestFastProfile());
                    end = await view.Button(EndLabel);
                }
                await view.Click(end);
                Assert.Equal(CaptureStopOutcome.EndedWithoutSaving, control.LastStopOutcome);
                Assert.Equal(HttpStatusCode.Accepted, await RequestFastProfile());
                Assert.Equal(original, File.ReadAllBytes(partial));
                Assert.Empty(Directory.GetFiles(folder, "*.mcap"));
            }
        }

        var previouslyPublished = Directory.GetFiles(folder, "*.mcap");
        var previousPartialCount = Directory.GetFiles(folder, "*.partial").Length;
        await view.Click(start);
        Assert.Equal(previousPartialCount, Directory.GetFiles(folder, "*.partial").Length);
        await view.Click(await view.Button(StartLabel));
        await view.Click(stop);
        await secondView.Click(stopFromSecondView);
        Assert.Equal(previousPartialCount + 1, Directory.GetFiles(folder, "*.partial").Length);
        Assert.Equal(HttpStatusCode.Conflict, await RequestFastProfile());
        await view.Click(await view.Button(StopLabel));
        var next = Assert.Single(Directory.GetFiles(folder, "*.mcap").Except(previouslyPublished));
        Assert.Equal("fast", Assert.Single(Read(next), row => row.Kind == "settings").Content
            .GetProperty("data").GetProperty("appliedProfile").GetString());
        Assert.Equal(previousPartialCount, Directory.GetFiles(folder, "*.partial").Length);
    }

    /// <summary>設定反映中または再適用が必要なときは開始理由と次の操作を示し、解消すると録画を開始できます。</summary>
    [Theory]
    [InlineData(false, "反映中", "反映が終わってから")]
    [InlineData(true, "確認できません", "設定を選び直して")]
    public async Task BlockedStartExplainsHowToRecoverBeforeEnablingRecording(bool failed, string reason, string nextAction)
    {
        using var config = (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection().Build();
        DebugCaptureRecorder? recorder = null;
        var control = new VisionPacketCaptureRuntimeControl(false, changeCapture: on => recorder!.SetRecording(on));
        var snapshots = new TrackedSnapshotStore();
        var (allocated, profiles) = Create(configuration: config, snapshots: snapshots, captureAdmission: control);
        using var cleanup = allocated;
        recorder = allocated;
        await using var app = CreateToolbarHost(profiles, config, control, snapshots);
        await using var view = new ToolbarRenderer(app.Services, app.Services.GetRequiredService<ILoggerFactory>());
        await view.Show();
        var previousStart = await view.Button(StartLabel);

        using var change = Assert.IsAssignableFrom<ITrackerProfileSwitchPermit>(control.TryReserveProfileChange());
        if (failed)
        {
            change.RecordApplicationResult(false);
            change.Dispose();
        }

        // 設定変更の直前に取得した有効なボタンを押しても、録画を始めずに現在の理由を表示します。
        await view.Click(previousStart);
        Assert.False(control.Enabled);
        Assert.Empty(Directory.GetFiles(folder, "*.partial"));
        Assert.True((await view.ReadButton(StartLabel)).Disabled);
        var message = await view.StartNotice();
        Assert.Contains(reason, message);
        Assert.Contains(nextAction, message);

        if (failed)
        {
            using var recovery = Assert.IsAssignableFrom<ITrackerProfileSwitchPermit>(control.TryReserveProfileChange());
            await view.Refresh();
            Assert.Contains("反映が終わってから", await view.StartNotice());
            recovery.RecordApplicationResult(true);
        }
        change.Dispose();
        await view.Refresh();
        Assert.Null(await view.StartNotice());
        await view.Click(await view.Button(StartLabel));
        Assert.True(control.Enabled);
        Assert.Single(Directory.GetFiles(folder, "*.partial"));
        await view.Click(await view.Button(StopLabel));
        Assert.Single(Directory.GetFiles(folder, "*.mcap"));
    }

    private static WebApplication CreateToolbarHost(TrackerProfileRequestService profiles, IConfiguration config,
        VisionPacketCaptureRuntimeControl control, TrackedSnapshotStore snapshots)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(profiles);
        builder.Services.AddSingleton<IConfiguration>(config);
        builder.Services.AddSingleton(control);
        builder.Services.AddSingleton(snapshots);
        builder.Services.AddSingleton<VisionPacketStore>();
        builder.Services.AddSingleton<VisionLiveComparisonSnapshotComposer>();
        builder.Services.AddSingleton<ExternalTrackerSnapshotStore>();
        builder.Services.AddSingleton<MultiTrackerManager<TrackerPacketAdapter>>();
        builder.Services.AddSingleton<VisionLiveDisplaySnapshotProvider>();
        builder.Services.AddSingleton<IJSRuntime, UnavailableScriptRuntime>();
        return builder.Build();
    }

    // 描画の受領確認を遅らせ、利用者端末の古いハンドラー ID がサーバーにまだ残る状態を再現します。
    #pragma warning disable BL0006
    private sealed class ToolbarRenderer(IServiceProvider services, ILoggerFactory logger) : Renderer(services, logger)
    {
        private readonly TaskCompletionSource displayAcknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int root;
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task Show() => Dispatcher.InvokeAsync(() =>
        {
            root = AssignRootComponentId(InstantiateComponent(typeof(Home)));
            return RenderRootComponentAsync(root);
        });

        public Task Click(ulong handler) => Dispatcher.InvokeAsync(() =>
            DispatchEventAsync(handler, null, new MouseEventArgs()));

        public Task Refresh() => Dispatcher.InvokeAsync(() => RenderRootComponentAsync(root));

        public Task<string?> StartNotice() => Dispatcher.InvokeAsync(() =>
        {
            var frames = GetCurrentRenderTreeFrames(root);
            for (int index = 0; index < frames.Count; index++)
            {
                var element = frames.Array[index];
                if (element.FrameType != RenderTreeFrameType.Element || element.ElementName != "span")
                    continue;
                var children = new ArraySegment<RenderTreeFrame>(frames.Array, index + 1, element.ElementSubtreeLength - 1);
                if (!children.Any(x => x.FrameType == RenderTreeFrameType.Attribute &&
                    x.AttributeName == "id" && Equals(x.AttributeValue, "capture-start-block"))) continue;
                Assert.Contains(children, x => x.FrameType == RenderTreeFrameType.Attribute &&
                    x.AttributeName == "role" && Equals(x.AttributeValue, "status"));
                return string.Concat(children.Where(x => x.FrameType == RenderTreeFrameType.Text).Select(x => x.TextContent));
            }
            return null;
        });

        public async Task<ulong> Button(string label)
        {
            var (handler, disabled) = await ReadButton(label);
            Assert.False(disabled, $"録画ボタン「{label}」が押せません。");
            return handler;
        }

        public Task<(ulong Handler, bool Disabled)> ReadButton(string label) => Dispatcher.InvokeAsync(() =>
        {
            var frames = GetCurrentRenderTreeFrames(root);
            for (int index = 0; index < frames.Count; index++)
            {
                var frame = frames.Array[index];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button")
                    continue;
                ulong handler = 0;
                bool disabled = false;
                for (int child = index + 1; child < index + frame.ElementSubtreeLength; child++)
                {
                    var item = frames.Array[child];
                    if (item.FrameType == RenderTreeFrameType.Attribute && item.AttributeName == "onclick")
                        handler = item.AttributeEventHandlerId;
                    if (item.FrameType == RenderTreeFrameType.Attribute && item.AttributeName == "disabled")
                        disabled = true;
                    if ((item.FrameType == RenderTreeFrameType.Text && item.TextContent.Trim() == label) ||
                        (item.FrameType == RenderTreeFrameType.Markup && item.MarkupContent.Trim() == label))
                    {
                        Assert.NotEqual(0UL, handler);
                        return (handler, disabled);
                    }
                }
            }
            throw new InvalidOperationException($"録画ボタン「{label}」が見つかりません。");
        });

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => displayAcknowledgement.Task;
        protected override void HandleException(Exception exception) =>
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
    }
    #pragma warning restore BL0006

    private sealed class UnavailableScriptRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            throw new NotSupportedException();
    }
}
