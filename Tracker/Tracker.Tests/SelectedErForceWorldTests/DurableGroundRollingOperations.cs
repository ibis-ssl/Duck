using Tracker.Core;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>永続受付を実際の選択世界の内部適用と組み合わせて検証する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>B確定後の既存周期で反映し、再起動後も同じ結果を返す。異なる要求は再適用しない。</summary>
    [Fact]
    public async Task DurableGroundRollingPeriodicChangeReplaysReceiptWithoutReapplying()
    {
        using var files = new RollingOperationFiles();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var sending = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var clock = new Clock();
        var pauseSend = false;
        var live = CreateRollingDecelerationFixture(clock, .33, () =>
        {
            if (!pauseSend) return;
            sending.Set();
            release.Wait(timeout.Token);
        });
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        live.Loop.PublishPeriodic();
        var service = files.Open(live.Loop, clock);
        var request = files.Request(.26f);
        var other = files.Request(.30f);
        var task = service.SubmitAsync(request);
        Assert.False(task.IsCompleted);
        Assert.Equal(.33f, live.Loop.GetGroundRollingMutationState().Value);
        Assert.True(File.Exists(files.Intent(request)));
        var intentBytes = File.ReadAllBytes(files.Intent(request));
        Assert.False(File.Exists(files.Result(request)));
        Assert.Equal(GroundRollingOperationStatus.Pending, (await service.SubmitAsync(request)).Status);
        Assert.Equal(GroundRollingOperationStatus.Busy, (await service.SubmitAsync(other)).Status);
        Assert.Equal(GroundRollingOperationStatus.DifferentRequest, (await service.SubmitAsync(request with { Value = .29f })).Status);
        Assert.Null(await live.Loop.RequestGroundRollingDecelerationAsync(.29f));

        // 送信コールバックが追跡の同期境界を保持していても、Dの書込・確認は完了できる。
        pauseSend = true;
        clock.Advance(10_000_000);
        var tick = Task.Run(live.Loop.PublishPeriodic);
        GroundRollingOperationReceipt reply;
        try
        {
            Assert.True(sending.Wait(TimeSpan.FromSeconds(5)));
            lifetime.Cancel();
            reply = await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(tick.IsCompleted);
            Assert.True(File.Exists(files.Result(request)));
        }
        finally { release.Set(); await tick.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.Equal(GroundRollingOperationStatus.Confirmed, reply.Status);
        var result = Assert.IsType<GroundRollingOperationResult>(reply.Result);
        var boundary = Assert.IsType<PublishedTrackerOutput>(live.Store.GetSnapshot().LatestSelectedOutput);
        Assert.Equal(2, boundary.PeriodSequence);
        Assert.Equal(100_010_000_000L, result.InternalCutoffNs);
        Assert.Equal(boundary.InternalQueryNs, result.InternalCutoffNs);
        Assert.Equal((.33f, .26f, 1L), (result.PreviousValue, result.Value, result.Generation));
        Assert.True(result.IsConfirmedChange());
        Assert.Equal(1, live.Loop.GetGroundRollingMutationState().Generation);
        Assert.Equal(GroundRollingOperationStatus.StaleGeneration, (await service.SubmitAsync(other)).Status);
        Assert.Equal(GroundRollingOperationStatus.DifferentRequest, (await service.SubmitAsync(request with { BaseGeneration = 1 })).Status);
        var resultBytes = File.ReadAllBytes(files.Result(request));

        var restarted = CreateRollingDecelerationFixture(new Clock(), .33);
        var reconstructed = files.Open(restarted.Loop, clock, newRun: true);
        Assert.Equal(reply, await reconstructed.SubmitAsync(request));
        Assert.Equal(GroundRollingOperationStatus.DifferentRequest,
            (await reconstructed.SubmitAsync(request with { Instance = Guid.NewGuid() })).Status);
        Assert.Equal(GroundRollingOperationStatus.WrongScope,
            (await reconstructed.SubmitAsync(request with { Scope = "other" })).Status);
        Assert.Equal(GroundRollingOperationStatus.StaleInstance, (await reconstructed.SubmitAsync(other)).Status);
        Assert.Equal(intentBytes, File.ReadAllBytes(files.Intent(request)));
        Assert.Equal(resultBytes, File.ReadAllBytes(files.Result(request)));
        Assert.Equal((.33f, 0L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        Assert.Equal(0, restarted.Sink.Attempts);
        Assert.Equal(2, Directory.GetFiles(files.DirectoryName).Length);
    }

    /// <summary>原点のない初期モデルで同値・不適合を保存せず、実変更だけを確定する。</summary>
    [Fact]
    public async Task DurableGroundRollingInitialChangeKeepsNoOpAndRejectionOutOfHistory()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        var service = files.Open(live.Loop, clock);
        Assert.Throws<InvalidOperationException>(() => files.Open(live.Loop, clock));
        var request = files.Request(.33f);
        Assert.Equal(GroundRollingOperationStatus.NotReady, (await service.SubmitAsync(request)).Status);
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        Assert.Equal(GroundRollingOperationStatus.Unchanged, (await service.SubmitAsync(request)).Status);
        Assert.Equal(GroundRollingOperationStatus.InvalidRequest, (await service.SubmitAsync(request with { Value = float.NaN })).Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(files.DirectoryName));
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<GroundRollingHistoryEntry>>(service.ReadHistory().Entries));

        var first = files.Request(-0f);
        var reply = await service.SubmitAsync(first);
        var result = Assert.IsType<GroundRollingOperationResult>(reply.Result);
        Assert.Null(result.InternalCutoffNs);
        Assert.Equal(0, BitConverter.SingleToInt32Bits(Assert.IsType<float>(result.Intent.Request.Value)));
        Assert.Equal(reply, await service.SubmitAsync(first with { Value = 0f }));
        Assert.True(result.IsConfirmedChange());
        Assert.Equal(GroundRollingOperationStatus.Unchanged, (await service.SubmitAsync(files.Request(0f, 1))).Status);
        Assert.Equal(2, Directory.GetFiles(files.DirectoryName).Length);
        Assert.Null(live.Store.GetSnapshot().LatestSelectedOutput);
        Assert.Equal(0, live.Sink.Attempts);
        Assert.Equal((0f, 1L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
    }

    /// <summary>B確定後の受信停止は旧値・世代を維持し、確定した未適用は控えだけに残す。</summary>
    [Fact]
    public async Task DurableGroundRollingStopsWithoutCreatingAChangeHistoryEntry()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        var service = files.Open(live.Loop, clock);
        var request = files.Request(.26f);
        var task = service.SubmitAsync(request);
        Assert.True(File.Exists(files.Intent(request)));
        Assert.False(task.IsCompleted);
        var restarted = CreateRollingDecelerationFixture(new Clock(), .33);
        var (reconstructed, nextRequest) = files.OpenNewRun(restarted.Loop, clock, .30f);
        Assert.Equal(GroundRollingOperationStatus.Unconfirmed, (await reconstructed.SubmitAsync(request)).Status);
        var pending = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GroundRollingHistoryEntry>>(reconstructed.ReadHistory().Entries));
        Assert.Null(pending.ConfirmedChange);
        Assert.False(pending.IsCurrentRun);
        Assert.Equal(.33f, restarted.Loop.GetGroundRollingMutationState().Value);
        lifetime.Cancel();
        live.Loop.SetVisionReceiverLifetime(null);
        var reply = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GroundRollingOperationStatus.Confirmed, reply.Status);
        var result = Assert.IsType<GroundRollingOperationResult>(reply.Result);
        Assert.Equal(GroundRollingOutcome.Stopped, result.Outcome);
        Assert.Equal((.33f, .33f, 0L), (result.PreviousValue, result.Value, result.Generation));
        Assert.Null(result.InternalCutoffNs);
        Assert.False(result.IsConfirmedChange());
        Assert.Equal(.33f, live.Loop.GetGroundRollingMutationState().Value);
        Assert.Equal(0, live.Sink.Attempts);
        Assert.Equal(reply, await reconstructed.SubmitAsync(request));
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<GroundRollingHistoryEntry>>(reconstructed.ReadHistory().Entries));
        using var newLifetime = new CancellationTokenSource();
        restarted.Loop.SetVisionReceiverLifetime(newLifetime.Token);
        var applied = Assert.IsType<GroundRollingOperationResult>((await reconstructed.SubmitAsync(nextRequest)).Result);
        Assert.Equal(2L, applied.Intent.SaveOrder);
        Assert.Equal(applied, Assert.Single(ReadGroundRollingHistory(reconstructed)).ConfirmedChange);
    }

    /// <summary>選択世界の障害で確定未適用となった場合、受信停止とは異なる控えを残す。</summary>
    [Fact]
    public async Task DurableGroundRollingFaultIsDistinctFromReceiverStop()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        var service = files.Open(live.Loop, clock);
        var task = service.SubmitAsync(files.Request(.26f));
        Assert.False(task.IsCompleted);
        live.Coordinator.FaultSelectedWorld("fixture");
        live.Loop.PublishPeriodic();
        var result = Assert.IsType<GroundRollingOperationResult>((await task.WaitAsync(TimeSpan.FromSeconds(5))).Result);
        Assert.Equal(GroundRollingOutcome.NotApplied, result.Outcome);
        Assert.False(result.IsConfirmedChange());
        Assert.True(live.Loop.VisionReceiverReady);
        Assert.Equal((.33f, .33f, 0L), (result.PreviousValue, result.Value, result.Generation));
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<GroundRollingHistoryEntry>>(service.ReadHistory().Entries));
    }

    /// <summary>Dの保存障害で適用を戻さない。同一IDだけが保存を再試行でき、新実行はBだけから成功とみなさない。</summary>
    [Fact]
    public async Task DurableGroundRollingResultSaveFailureNeverReappliesOrRollsBack()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        var service = files.Open(live.Loop, clock);
        var request = files.Request(.26f);
        var task = service.SubmitAsync(request);
        Assert.False(task.IsCompleted);
        // Dだけの確定名をディレクトリで塞ぐ。Bは既に確定済み。
        Directory.CreateDirectory(files.Result(request));
        live.Loop.PublishPeriodic();
        var error = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, error.Status);
        Assert.NotNull(error.StorageError);
        Assert.Null(error.Result);
        Assert.Equal((.26f, 1L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
        Assert.Equal(GroundRollingOperationStatus.Busy, (await service.SubmitAsync(files.Request(.30f, 1))).Status);
        Assert.NotNull(service.ReadHistory().StorageError);
        Assert.Null(service.ReadHistory().Entries);
        var repeatedError = await service.SubmitAsync(request);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, repeatedError.Status);
        Assert.NotNull(repeatedError.StorageError);
        Assert.True(Directory.Exists(files.Result(request)));
        clock.Advance(10_000_000);
        live.Loop.PublishPeriodic();
        Assert.Equal(2, live.Store.GetSnapshot().LatestSelectedOutput!.PeriodSequence);

        Directory.Delete(files.Result(request));
        var restarted = CreateRollingDecelerationFixture(new Clock(), .33);
        var restartedService = files.Open(restarted.Loop, clock, newRun: true);
        Assert.Equal(GroundRollingOperationStatus.Unconfirmed, (await restartedService.SubmitAsync(request)).Status);
        Assert.Equal(GroundRollingOperationStatus.DifferentRequest,
            (await restartedService.SubmitAsync(request with { Value = .30f })).Status);
        Assert.Equal(.33f, restarted.Loop.GetGroundRollingMutationState().Value);
        Assert.False(File.Exists(files.Result(request)));
        Assert.Equal(0, restarted.Sink.Attempts);
        Assert.Equal(GroundRollingOperationStatus.StaleInstance, (await restartedService.SubmitAsync(files.Request(.30f))).Status);

        var reply = await service.SubmitAsync(request);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, reply.Status);
        var result = Assert.IsType<GroundRollingOperationResult>(reply.Result);
        Assert.Equal(100_000_000_000L, result.InternalCutoffNs);
        Assert.Equal((.33f, .26f, 1L), (result.PreviousValue, result.Value, result.Generation));
        Assert.Equal(reply, await restartedService.SubmitAsync(request));
        Assert.Equal(GroundRollingOperationStatus.Unchanged, (await service.SubmitAsync(files.Request(.26f, 1))).Status);
        Assert.Equal(1L, live.Loop.GetGroundRollingMutationState().Generation);
        Assert.Equal(2, live.Sink.Attempts);
        Assert.Equal(2, Directory.GetFileSystemEntries(files.DirectoryName).Length);
    }

    /// <summary>読めない・不正なBや孤立したDを未登録として扱わず、未解決の間は別IDでの変更を止める。</summary>
    [Theory]
    [InlineData("malformed")]
    [InlineData("missing-required")]
    [InlineData("wrong-id")]
    [InlineData("orphan")]
    [InlineData("unreadable")]
    public async Task DurableGroundRollingCorruptRecordIsNotAnUnknownOperation(string fault)
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        var service = files.Open(live.Loop, clock);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var request = files.Request(.26f);
        var other = files.Request(.30f);
        var continuity = live.Loop.GetGroundRollingMutationState().Continuity;
        var path = fault == "orphan" ? files.Result(request) : files.Intent(request);
        if (fault == "unreadable") Directory.CreateDirectory(path);
        else File.WriteAllText(path, fault switch
        {
            "malformed" => "{",
            "missing-required" => "{}",
            "wrong-id" => System.Text.Json.JsonSerializer.Serialize(
                new GroundRollingOperationIntent(GroundRollingOperationJournal.Version, other, .33f, TimeProvider.System.GetUtcNow(), 1, .30f, continuity)),
            _ => System.Text.Json.JsonSerializer.Serialize(new GroundRollingOperationResult(
                new GroundRollingOperationIntent(GroundRollingOperationJournal.Version, request, .33f, TimeProvider.System.GetUtcNow(), 1, .26f, continuity),
                GroundRollingOutcome.Applied, .33f, .26f, 1, null, TimeProvider.System.GetUtcNow()))
        });
        var first = await service.SubmitAsync(request);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, first.Status);
        Assert.NotNull(first.StorageError);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(other)).Status);
        Assert.Equal(.33f, live.Loop.GetGroundRollingMutationState().Value);
        Assert.False(File.Exists(files.Intent(other)));
        if (fault == "unreadable") Directory.Delete(path);
        else File.Delete(path);
        // 隔離だけでは未知IDに既存操作がなかったと証明できない。
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(other)).Status);
        Assert.Equal(.33f, live.Loop.GetGroundRollingMutationState().Value);
    }

    /// <summary>ファイル名が存在しても別操作のDでは成功を返さない。</summary>
    [Fact]
    public async Task DurableGroundRollingMismatchedResultIsCorruption()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var service = files.Open(live.Loop, clock);
        var first = files.Request(.26f);
        var second = files.Request(.30f, 1);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(first)).Status);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(second)).Status);
        File.Copy(files.Result(second), files.Result(first), overwrite: true);
        var reconstructed = files.Open(CreateRollingDecelerationFixture(new Clock(), .33).Loop, clock, newRun: true);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await reconstructed.SubmitAsync(first)).Status);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await reconstructed.SubmitAsync(second)).Status);
    }

    /// <summary>保存先が失われた場合は未登録と扱わず、適用を開始しない。</summary>
    [Fact]
    public async Task DurableGroundRollingMissingStorageNeverApplies()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var service = files.Open(live.Loop, clock);
        Directory.Delete(files.DirectoryName);
        var response = await service.SubmitAsync(files.Request(.26f));
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, response.Status);
        Assert.NotNull(response.StorageError);
        Assert.Equal(.33f, live.Loop.GetGroundRollingMutationState().Value);
        Assert.Equal(0, live.Sink.Attempts);
    }

    /// <summary>Bの作成に失敗したら、実効値を維持し、同じIDで未確定からやり直せる。</summary>
    [Fact]
    public async Task DurableGroundRollingIntentWriteFailureCannotApply()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var service = files.Open(live.Loop, new ReceiptClock(() => Directory.Delete(files.DirectoryName)));
        var request = files.Request(.26f);
        var failed = await service.SubmitAsync(request);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, failed.Status);
        Assert.NotNull(failed.StorageError);
        Assert.Equal((.33f, 0L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
        Directory.CreateDirectory(files.DirectoryName);
        Assert.Empty(Directory.GetFileSystemEntries(files.DirectoryName));
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(request)).Status);
        Assert.Equal((.26f, 1L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
    }

    /// <summary>事前検査後の受信停止を、永続化した要求の再検査が通さない。</summary>
    [Fact]
    public async Task DurableGroundRollingRechecksReceiverAfterIntentWrite()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var service = files.Open(live.Loop, new ReceiptClock(lifetime.Cancel));
        var request = files.Request(.26f);
        var reply = await service.SubmitAsync(request);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, reply.Status);
        var result = Assert.IsType<GroundRollingOperationResult>(reply.Result);
        Assert.Equal(GroundRollingOutcome.Stopped, result.Outcome);
        Assert.False(result.IsConfirmedChange());
        Assert.Equal((.33f, .33f, 0L), (result.PreviousValue, result.Value, result.Generation));
        Assert.True(File.Exists(files.Intent(request)));
        Assert.True(File.Exists(files.Result(request)));
    }

    /// <summary>確認済み操作の控えを失っても、新規受付に戻さない。元のB/Dの完全一致でだけ復旧する。</summary>
    [Theory]
    [InlineData("result-only")]
    [InlineData("stopped")]
    [InlineData("different-request")]
    public async Task DurableGroundRollingConfirmedLossCannotReopenIntake(string scenario)
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        using var resumed = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var stopped = scenario == "stopped";
        var service = files.Open(live.Loop, stopped ? new ReceiptClock(lifetime.Cancel) : clock);
        var first = files.Request(.26f);
        var original = await service.SubmitAsync(first);
        var originalResult = Assert.IsType<GroundRollingOperationResult>(original.Result);
        Assert.Equal(stopped ? GroundRollingOutcome.Stopped : GroundRollingOutcome.Applied, originalResult.Outcome);
        if (stopped) live.Loop.SetVisionReceiverLifetime(resumed.Token);
        Assert.Equal(original, await service.SubmitAsync(first));

        var unchangedState = live.Loop.GetGroundRollingMutationState();
        var other = files.Request(.30f, unchangedState.Generation);
        var conflicting = first with { Value = other.Value, BaseGeneration = other.BaseGeneration };
        Assert.Equal(GroundRollingOperationStatus.DifferentRequest, (await service.SubmitAsync(conflicting)).Status);

        var intent = files.Intent(first);
        var result = files.Result(first);
        var intentBytes = File.ReadAllBytes(intent);
        var resultBytes = File.ReadAllBytes(result);
        var damaged = scenario == "result-only" ? result : intent;
        File.WriteAllText(damaged, "{");
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(first)).Status);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(other)).Status);
        File.Move(damaged, damaged + ".quarantine");
        if (damaged == intent) File.Move(result, result + ".quarantine");

        // 同一内容、同じIDの別内容、別IDのいずれも、隔離後の欠落で新規受付しない。
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(first)).Status);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(conflicting)).Status);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(other)).Status);
        Assert.Equal(unchangedState, live.Loop.GetGroundRollingMutationState());
        Assert.False(File.Exists(result));
        Assert.False(File.Exists(files.Intent(other)));

        // 正しい形のB/Dでも観測済みのDと違えば復旧にならない。
        File.WriteAllBytes(intent, intentBytes);
        File.WriteAllText(result, System.Text.Json.JsonSerializer.Serialize(originalResult with
        {
            ConfirmedAtUtc = originalResult.ConfirmedAtUtc.AddSeconds(1)
        }));
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(first)).Status);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(other)).Status);
        Assert.Equal(unchangedState, live.Loop.GetGroundRollingMutationState());

        File.WriteAllBytes(result, resultBytes);
        Assert.Equal(original, await service.SubmitAsync(first));
        Assert.Equal(GroundRollingOperationStatus.DifferentRequest, (await service.SubmitAsync(conflicting)).Status);
        Assert.Equal(unchangedState, live.Loop.GetGroundRollingMutationState());
        var acceptedNext = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(other)).Result);
        Assert.Equal(GroundRollingOutcome.Applied, acceptedNext.Outcome);
        Assert.Equal((.30f, unchangedState.Generation + 1),
            (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
        Assert.Equal(original, await service.SubmitAsync(first));
        Assert.Equal(intentBytes, File.ReadAllBytes(intent));
        Assert.Equal(resultBytes, File.ReadAllBytes(result));
    }

    /// <summary>起動後に初めて発見した破損も隔離では解消せず、以前の有効な組の復旧で同じ結果を返す。</summary>
    [Fact]
    public async Task DurableGroundRollingUnknownCorruptionNeedsARecoveredPair()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var prior = files.Open(live.Loop, clock);
        var request = files.Request(.26f);
        var original = await prior.SubmitAsync(request);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, original.Status);
        var path = files.Result(request);
        var originalBytes = File.ReadAllBytes(path);
        File.WriteAllText(path, "{");
        var restarted = CreateRollingDecelerationFixture(new Clock(), .33);
        var service = files.Open(restarted.Loop, clock, newRun: true);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(request)).Status);
        File.Move(path, path + ".quarantine");
        Assert.NotNull(service.ReadHistory().StorageError);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(request)).Status);
        File.WriteAllBytes(path, originalBytes);
        Assert.Equal(original, await service.SubmitAsync(request));
        Assert.Equal((.33f, 0L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
    }

    /// <summary>Bの時刻を取得するときに一度だけ受付と保存の間の事象を発生させる。</summary>
    private sealed class ReceiptClock(Action beforeIntent) : TimeProvider
    {
        private Action? next = beforeIntent;

        /// <summary>事象を一度だけ発生させてからテスト用の固定UTC時刻を返す。</summary>
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref next, null)?.Invoke();
            return DateTimeOffset.UnixEpoch;
        }
    }

    /// <summary>契約を照合できる一時保存先と、同じ設定元を使う実行区間を提供する。</summary>
    private sealed class RollingOperationFiles : IDisposable
    {
        private readonly Guid intake = Guid.NewGuid();
        private readonly Guid instance = Guid.NewGuid();
        private const string Scope = "fixture:same-profile";
        /// <summary>試験だけが作成・削除する専用の操作記録ディレクトリ。</summary>
        internal string DirectoryName { get; } = Directory.CreateTempSubdirectory("duck-rolling-operations-").FullName;

        /// <summary>同じ保存先で受付区間と個体を維持し、新実行の指定時だけ双方を更新する。</summary>
        internal GroundRollingOperationService Open(RuntimeHostOperationLoop loop, TimeProvider clock, bool newRun = false) =>
            new(loop, DirectoryName, Scope, newRun ? Guid.NewGuid() : intake, newRun ? Guid.NewGuid() : instance, clock);
        /// <summary>再生成したサービスに新しい実行へ宛てた要求も送る試験用に、実行IDを揃える。</summary>
        internal (GroundRollingOperationService Service, GroundRollingOperationRequest Request) OpenNewRun(
            RuntimeHostOperationLoop loop, TimeProvider clock, float value)
        {
            GroundRollingOperationRequest request = new(new(Guid.NewGuid(), Guid.NewGuid()), Scope, Guid.NewGuid(), 0, value);
            return (new(loop, DirectoryName, Scope, request.Id.Intake, request.Instance, clock), request);
        }
        /// <summary>現在の試験実行を宛先とする未使用IDの要求を作る。</summary>
        internal GroundRollingOperationRequest Request(float value, long generation = 0) =>
            new(new(intake, Guid.NewGuid()), Scope, instance, generation, value);
        /// <summary>目標値を指定せず、設計値か確定変更のIDだけを使う復元要求を作る。</summary>
        internal GroundRollingOperationRequest RestoreRequest(long generation, GroundRollingOperationId? source = null) =>
            new(new(intake, Guid.NewGuid()), Scope, instance, generation, null,
                source is null ? GroundRollingOperationKind.RestoreDesign : GroundRollingOperationKind.RestorePrevious, source);
        /// <summary>Bの確定名を取得して保存・障害の状態を実ファイルで確認する。</summary>
        internal string Intent(GroundRollingOperationRequest request) => Record(request, "intent");
        /// <summary>Dの独立した確定名を取得して保存・障害の状態を実ファイルで確認する。</summary>
        internal string Result(GroundRollingOperationRequest request) => Record(request, "result");
        /// <summary>試験の専用ディレクトリで指定した区間・操作・記録種別の確定名を再現する。</summary>
        private string Record(GroundRollingOperationRequest request, string kind) =>
            Path.Combine(DirectoryName, $"{request.Id.Intake:N}-{request.Id.Operation:N}.{kind}.json");
        /// <summary>試験が所有する一時ディレクトリと配下のデータのみを片付ける。</summary>
        public void Dispose() { if (Directory.Exists(DirectoryName)) Directory.Delete(DirectoryName, recursive: true); }
    }
}
