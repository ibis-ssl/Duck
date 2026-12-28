using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tracker.Core;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>内部復元を実際のRuntimeHostの起動、受信、選択世界、B/Dに接続して確認する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>YAML設計値と起動時上書きを分離し、適用後も設定ファイルと配信設定を変えない。</summary>
    [Fact]
    public async Task DurableGroundRollingDesignRestoreUsesYamlAndLeavesStartupAndNetworkUntouched()
    {
        using var files = new RollingOperationFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var sender = new UdpClient();
        var clock = new Clock();
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        using var host = await BuildRollingRestoreHostAsync(files, clock,
            "RollingDeceleration: 0.26, XyDamping: 0.62, ZDamping: 0.45", port);
        var path = Path.Combine(files.DirectoryName, "restore-input.yaml");
        var originalYaml = File.ReadAllBytes(path);
        var loop = host.Services.GetRequiredService<RuntimeHostOperationLoop>();
        var receiver = host.Services.GetServices<IHostedService>().OfType<RuntimeVisionReceiverService>().Single();
        var store = host.Services.GetRequiredService<TrackedSnapshotStore>();
        var service = files.Open(loop, clock);
        var restore = files.RestoreRequest(2);
        Assert.Equal(.33f, loop.GetGroundRollingMutationState().Value);
        Assert.Equal(GroundRollingOperationStatus.NotReady,
            (await service.SubmitAsync(restore with { BaseGeneration = 0 })).Status);

        await receiver.StartAsync(deadline.Token);
        GroundRollingOperationReceipt receipt;
        try
        {
            while (!loop.VisionReceiverReady) await Task.Delay(5, deadline.Token);
            Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(files.Request(.30f))).Status);
            Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(files.Request(.35f, 1))).Status);
            Assert.Null(store.GetSnapshot().LatestSelectedOutput);
            var buffer = host.Services.GetRequiredService<RuntimeVisionPacketBuffer>();
            await sender.SendAsync(Packet(1, 100).ToByteArray(), new IPEndPoint(IPAddress.Loopback, port), deadline.Token);
            while (buffer.GetSelectedQueueHealth().Depth == 0) await Task.Delay(5, deadline.Token);
            loop.PublishPeriodic();

            Assert.Equal(GroundRollingOperationStatus.StaleGeneration, (await service.SubmitAsync(restore with { BaseGeneration = 1 })).Status);
            Assert.Equal(GroundRollingOperationStatus.InvalidRequest, (await service.SubmitAsync(restore with { Value = .26f })).Status);
            var pending = service.SubmitAsync(restore);
            Assert.False(pending.IsCompleted);
            Assert.True(File.Exists(files.Intent(restore)));
            Assert.False(File.Exists(files.Result(restore)));
            Assert.Equal(.35f, loop.GetGroundRollingMutationState().Value);
            clock.Advance(10_000_000);
            loop.PublishPeriodic();
            receipt = await pending.WaitAsync(deadline.Token);
            var result = Assert.IsType<GroundRollingOperationResult>(receipt.Result);
            Assert.Equal(GroundRollingOperationStatus.Confirmed, receipt.Status);
            Assert.Equal((.35f, .26f, 3L), (result.PreviousValue, result.Value, result.Generation));
            Assert.Equal(3L, result.Intent.SaveOrder);
            Assert.Equal(restore, result.Intent.Request);
            Assert.Equal(.26f, result.Intent.TargetValue);
            var cycle = Assert.IsType<PublishedTrackerOutput>(store.GetSnapshot().LatestSelectedOutput);
            Assert.Equal(2L, cycle.PeriodSequence);
            Assert.Equal(cycle.InternalQueryNs, result.InternalCutoffNs);
            Assert.Equal(GroundRollingOperationStatus.Unchanged, (await service.SubmitAsync(files.RestoreRequest(3))).Status);
            Assert.Equal(GroundRollingOperationStatus.DifferentRequest, (await service.SubmitAsync(restore with
                { Kind = GroundRollingOperationKind.Set, Value = .26f })).Status);
            Assert.Equal(3, ReadGroundRollingHistory(service).Count);
            Assert.Equal(6, Directory.GetFiles(files.DirectoryName, "*.json").Length);
            Assert.Equal(new ErForceBallModel(.33, .71, .57), loop.AppliedOptions.SelectedWorld);
            Assert.Equal(11010, loop.AppliedOptions.PublisherOptions.Port);
            Assert.Equal(originalYaml, File.ReadAllBytes(path));
            var later = service.SubmitAsync(files.Request(.40f, 3));
            clock.Advance(10_000_000);
            loop.PublishPeriodic();
            Assert.Equal(GroundRollingOperationStatus.Confirmed, (await later.WaitAsync(deadline.Token)).Status);
            Assert.Equal(receipt, await service.SubmitAsync(restore));
            Assert.Equal((.40f, 4L), (loop.GetGroundRollingMutationState().Value, loop.GetGroundRollingMutationState().Generation));
        }
        finally { await receiver.StopAsync(CancellationToken.None); }

        // 別起動に有効な設計来歴や受信準備がなくても、既知IDを新しい復元として評価しない。
        var restarted = CreateRollingDecelerationFixture(clock, .33);
        var (reconstructed, newRequest) = files.OpenNewRun(restarted.Loop, clock, .26f);
        Assert.Equal(receipt, await reconstructed.SubmitAsync(restore));
        restarted.Loop.SetVisionReceiverLifetime(CancellationToken.None);
        Assert.Equal(GroundRollingOperationStatus.RestoreUnavailable, (await reconstructed.SubmitAsync(newRequest with
            { Value = null, Kind = GroundRollingOperationKind.RestoreDesign })).Status);
        Assert.Equal((.33f, 0L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        Assert.Equal(8, Directory.GetFiles(files.DirectoryName, "*.json").Length);
    }

    /// <summary>上書きで起動できても設計来歴がなければ復元しない。録画排他でもBを書かない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableGroundRollingDesignRestoreRequiresValidProvenanceAndRecordingAdmission(bool recording)
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        using var host = await BuildRollingRestoreHostAsync(files, clock, recording
            ? "RollingDeceleration: 0.26, XyDamping: 0.62, ZDamping: 0.45"
            : "RollingDeceleration: -1, XyDamping: 0.62, ZDamping: 0.45", 10020, recording);
        var loop = host.Services.GetRequiredService<RuntimeHostOperationLoop>();
        loop.SetVisionReceiverLifetime(CancellationToken.None);
        var service = files.Open(loop, clock);
        var reply = await service.SubmitAsync(files.RestoreRequest(0));
        Assert.Equal(recording ? GroundRollingOperationStatus.NotReady : GroundRollingOperationStatus.RestoreUnavailable, reply.Status);
        Assert.Equal((.33f, 0L), (loop.GetGroundRollingMutationState().Value, loop.GetGroundRollingMutationState().Generation));
        Assert.Empty(Directory.GetFiles(files.DirectoryName, "*.json"));
    }

    /// <summary>明示IDでのみ復元元を決定し、古い要求を再送しても現在値を変更しない。</summary>
    [Theory]
    [InlineData(false, .33f)]
    [InlineData(true, .35f)]
    public async Task DurableGroundRollingExplicitRestorationDoesNotChooseNextSource(bool selectRestoration, float expected)
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(CancellationToken.None);
        var service = files.Open(live.Loop, clock);
        var first = files.Request(.30f);
        var second = files.Request(.35f, 1);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(first)).Status);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(second)).Status);
        var restore = files.RestoreRequest(2, second.Id);
        Assert.Equal(GroundRollingOperationStatus.InvalidRequest, (await service.SubmitAsync(restore with { RestoreSource = null })).Status);
        Assert.Equal(GroundRollingOperationStatus.InvalidRequest, (await service.SubmitAsync(restore with { Value = .30f })).Status);
        var originalReply = await service.SubmitAsync(restore);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, originalReply.Status);
        var original = Assert.IsType<GroundRollingOperationResult>(originalReply.Result);
        Assert.Equal((.35f, .30f, 3L), (original.PreviousValue, original.Value, original.Generation));
        Assert.Equal(restore, original.Intent.Request);
        Assert.Equal(.30f, original.Intent.TargetValue);
        Assert.Equal(second.Id, original.Intent.Request.RestoreSource);
        var next = files.RestoreRequest(3, selectRestoration ? restore.Id : first.Id);
        var nextResult = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(next)).Result);
        Assert.Equal((.30f, expected, 4L), (nextResult.PreviousValue, nextResult.Value, nextResult.Generation));
        Assert.Equal(next, nextResult.Intent.Request);
        Assert.Equal(originalReply, await service.SubmitAsync(restore));
        Assert.Equal((expected, 4L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
        Assert.Equal(4, ReadGroundRollingHistory(service).Count);

        // 復元元の別ファイルを失っても、既知IDの確定結果は再解決・再適用しない。
        // 一方、同じ履歴を使う新しい復元は照合不能とする。
        var sourcePath = files.Result(second);
        var sourceBytes = File.ReadAllBytes(sourcePath);
        File.Delete(sourcePath);
        Assert.Equal(originalReply, await service.SubmitAsync(restore));
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable,
            (await service.SubmitAsync(files.RestoreRequest(4, next.Id))).Status);
        Assert.Equal(4L, live.Loop.GetGroundRollingMutationState().Generation);
        File.WriteAllBytes(sourcePath, sourceBytes);

        var restarted = CreateRollingDecelerationFixture(clock, .33);
        var reconstructed = files.Open(restarted.Loop, clock, newRun: true);
        Assert.Equal(originalReply, await reconstructed.SubmitAsync(restore));
        Assert.Equal(8, Directory.GetFiles(files.DirectoryName).Length);
    }

    /// <summary>復元元IDが違えば、変更前後の値が同じでも既知IDの再送として受理しない。</summary>
    [Fact]
    public async Task DurableGroundRollingRestoreRejectsDifferentSourceWithIdenticalValues()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(CancellationToken.None);
        var service = files.Open(live.Loop, clock);
        var first = files.Request(.35f, 0);
        var second = files.Request(.35f, 2);
        foreach (var request in new[] { first, files.Request(.33f, 1), second })
            Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(request)).Status);
        var restore = files.RestoreRequest(3, second.Id);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(restore)).Status);
        Assert.Equal(GroundRollingOperationStatus.DifferentRequest,
            (await service.SubmitAsync(restore with { RestoreSource = first.Id })).Status);
        Assert.Equal(4, ReadGroundRollingHistory(service).Count);
    }

    /// <summary>必要な確定変更と現実効値への連続性を証明できなければBもCも実行しない。</summary>
    [Theory]
    [InlineData("unknown-source", nameof(GroundRollingOperationStatus.RestoreUnavailable))]
    [InlineData("value-mismatch", nameof(GroundRollingOperationStatus.RestoreUnavailable))]
    [InlineData("only-b-source", nameof(GroundRollingOperationStatus.RestoreUnavailable))]
    [InlineData("only-b-tail", nameof(GroundRollingOperationStatus.RestoreUnavailable))]
    [InlineData("stopped-source", nameof(GroundRollingOperationStatus.RestoreUnavailable))]
    [InlineData("wrong-tail", nameof(GroundRollingOperationStatus.RestoreUnavailable))]
    [InlineData("missing-d", nameof(GroundRollingOperationStatus.StorageUnavailable))]
    [InlineData("corrupt-d", nameof(GroundRollingOperationStatus.StorageUnavailable))]
    [InlineData("stopped", nameof(GroundRollingOperationStatus.NotReady))]
    [InlineData("scope", nameof(GroundRollingOperationStatus.WrongScope))]
    [InlineData("continuity", nameof(GroundRollingOperationStatus.RestoreUnavailable))]
    [InlineData("run", nameof(GroundRollingOperationStatus.RestoreUnavailable))]
    public async Task DurableGroundRollingRestoreRejectsUnusableSources(string scenario, string expected)
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var loop = CreateRollingDecelerationFixture(clock, .33).Loop;
        loop.SetVisionReceiverLifetime(CancellationToken.None);
        var service = files.Open(loop, clock);
        var first = files.Request(.30f);
        var last = files.Request(.35f, 1);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(first)).Status);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(last)).Status);
        var restore = files.RestoreRequest(2, last.Id);
        switch (scenario)
        {
            case "unknown-source":
                restore = restore with { RestoreSource = files.Request(.35f).Id };
                break;
            case "value-mismatch":
                restore = restore with { RestoreSource = first.Id };
                break;
            case "only-b-source":
            case "only-b-tail":
            case "stopped-source":
            case "wrong-tail":
                var extra = files.Request(.38f, 2);
                var intent = new GroundRollingOperationIntent(GroundRollingOperationJournal.Version, extra, .35f,
                    clock.GetUtcNow(), 3, .38f, loop.GetGroundRollingMutationState().Continuity);
                var journal = new GroundRollingOperationJournal(files.DirectoryName, restore.Scope);
                journal.WriteIntent(intent);
                if (scenario == "wrong-tail")
                    journal.WriteResult(new(intent, GroundRollingOutcome.Applied, .35f, .38f, 3, null, clock.GetUtcNow()));
                if (scenario == "stopped-source")
                    journal.WriteResult(new(intent, GroundRollingOutcome.Stopped, .35f, .35f, 2, null, clock.GetUtcNow()));
                if (scenario is "only-b-source" or "stopped-source") restore = restore with { RestoreSource = extra.Id };
                break;
            case "missing-d":
                File.Delete(files.Result(last));
                break;
            case "corrupt-d":
                File.WriteAllText(files.Result(last), "{}");
                break;
            case "stopped":
                loop.SetVisionReceiverLifetime(null);
                break;
            case "scope":
                restore = restore with { Scope = "fixture:other-profile" };
                break;
            case "continuity":
                loop.SetVisionReceiverLifetime(null);
                loop.SetVisionReceiverLifetime(CancellationToken.None);
                break;
            case "run":
                loop = CreateRollingDecelerationFixture(clock, .33).Loop;
                loop.SetVisionReceiverLifetime(CancellationToken.None);
                (service, var newRequest) = files.OpenNewRun(loop, clock, .35f);
                Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(newRequest)).Status);
                restore = newRequest with { Id = new(newRequest.Id.Intake, Guid.NewGuid()), BaseGeneration = 1,
                    Value = null, Kind = GroundRollingOperationKind.RestorePrevious, RestoreSource = last.Id };
                break;
        }
        var before = loop.GetGroundRollingMutationState();
        var receipt = await service.SubmitAsync(restore);
        Assert.Equal(expected, receipt.Status.ToString());
        Assert.Null(receipt.Result);
        Assert.False(File.Exists(files.Intent(restore)));
        Assert.False(File.Exists(files.Result(restore)));
        Assert.Equal(before, loop.GetGroundRollingMutationState());
    }

    /// <summary>復元のBだけでは反映を認定せず、停止後のDも新しい復元元にしない。</summary>
    [Fact]
    public async Task DurableGroundRollingRestoreStoppedBeforePublicationIsNotAConfirmedChange()
    {
        using var files = new RollingOperationFiles();
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var service = files.Open(live.Loop, clock);
        var edit = files.Request(.35f);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(edit)).Status);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        var restore = files.RestoreRequest(1, edit.Id);
        var task = service.SubmitAsync(restore);
        Assert.False(task.IsCompleted);
        Assert.True(File.Exists(files.Intent(restore)));
        Assert.False(File.Exists(files.Result(restore)));
        var recreated = files.Open(CreateRollingDecelerationFixture(clock, .33).Loop, clock, newRun: true);
        Assert.Equal(GroundRollingOperationStatus.Unconfirmed, (await recreated.SubmitAsync(restore)).Status);
        var rows = ReadGroundRollingHistory(recreated);
        Assert.Equal(2, rows.Count);
        Assert.Null(rows[1].ConfirmedChange);

        lifetime.Cancel();
        live.Loop.SetVisionReceiverLifetime(null);
        var reply = await task.WaitAsync(TimeSpan.FromSeconds(5));
        var result = Assert.IsType<GroundRollingOperationResult>(reply.Result);
        Assert.Equal(GroundRollingOutcome.Stopped, result.Outcome);
        Assert.Equal((.35f, 1L), (result.Value, result.Generation));
        Assert.Equal(reply, await recreated.SubmitAsync(restore));
        Assert.Single(ReadGroundRollingHistory(recreated));
        live.Loop.SetVisionReceiverLifetime(CancellationToken.None);
        Assert.Equal(GroundRollingOperationStatus.RestoreUnavailable,
            (await service.SubmitAsync(files.RestoreRequest(1, restore.Id))).Status);
        Assert.Equal(4, Directory.GetFiles(files.DirectoryName).Length);
    }

    /// <summary>実際のYAMLビルダーとDIで起動時上書き、地上減速度の来歴、配信ポートを設定する。</summary>
    private static async Task<IHost> BuildRollingRestoreHostAsync(
        RollingOperationFiles files, Clock clock, string designModel, int port, bool recording = false)
    {
        var yaml = Path.Combine(files.DirectoryName, "restore-input.yaml");
        await File.WriteAllTextAsync(yaml, $$"""
            version: 1
            instances:
              - name: tracker
                kind: duck.runtime
                settings:
                  VisionReceiver: { ListenAddress: "127.0.0.1", MulticastAddress: "127.0.0.1", Port: {{port}} }
                  Tracker:
                    Enabled: true
                    PublishUdp: false
                    ActiveProfileName: sim
                    Profiles:
                      sim:
                        ErForceBallModel: { {{designModel}} }
                        Publish: { Port: 11010 }
            """);
        var args = new List<string>
        {
            $"--RuntimeYaml={yaml}", "--Tracker:Profiles:sim:ErForceBallModel:RollingDeceleration=0.33",
            "--Tracker:Profiles:sim:ErForceBallModel:XyDamping=0.71", "--Tracker:Profiles:sim:ErForceBallModel:ZDamping=0.57"
        };
        if (recording) args.Add($"--RuntimeHost:MatchRecording:DirectoryPath={Path.Combine(files.DirectoryName, "capture")}");
        var builder = await RuntimeHostYaml.CreateBuilderAsync(args.ToArray());
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddRuntimeHost(builder.Configuration);
        return builder.Build();
    }
}
