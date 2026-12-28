using System.Reflection;
using Tracker.Core;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>復元受付と適用確定点の間で永続根拠を失う事例を確認する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>初回照合後、復元Bの時刻取得で元Dを失っても初期値・周期とも変更しない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableGroundRollingRestorationRechecksSourceAfterIntentBeforeApply(bool detection)
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(CancellationToken.None);
        var source = files.Request(.35f);
        var restore = files.RestoreRequest(1, source.Id);
        var receiptClock = new RestorationEvidenceClock(3, () => File.Delete(files.Result(source)));
        var service = files.Open(live.Loop, receiptClock);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(source)).Status);
        if (detection)
        {
            live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
            live.Loop.PublishPeriodic();
        }
        var pending = service.SubmitAsync(restore);
        var receipt = await FinishRestorationAsync(pending, live.Loop, clock);
        AssertRestorationNotApplied(receipt, live.Loop);
        Assert.True(File.Exists(files.Intent(restore)));
        Assert.False(File.Exists(files.Result(source)));
        Assert.NotNull(service.ReadHistory().StorageError);
        Assert.Equal(receipt, await service.SubmitAsync(restore));
    }

    /// <summary>B確定後に元Dを失うか、照合障害を観測した後に元Dが戻っても今回の復元は実行しない。</summary>
    [Theory]
    [InlineData("loss")]
    [InlineData("observed")]
    [InlineData("recovered")]
    public async Task DurableGroundRollingRestorationRejectsLostEvidenceBeforePeriodicApply(string scenario)
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(CancellationToken.None);
        var service = files.Open(live.Loop, clock);
        var source = files.Request(.35f);
        var restore = files.RestoreRequest(1, source.Id);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(source)).Status);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        live.Loop.PublishPeriodic();
        var pending = service.SubmitAsync(restore);
        Assert.False(pending.IsCompleted);
        Assert.True(File.Exists(files.Intent(restore)));
        var path = files.Result(source);
        var bytes = File.ReadAllBytes(path);
        File.Delete(path);
        if (scenario != "loss")
        {
            Assert.NotNull(service.ReadHistory().StorageError);
            Assert.False(pending.IsCompleted);
        }
        if (scenario == "recovered")
        {
            File.WriteAllBytes(path, bytes);
            Assert.Null(service.ReadHistory().StorageError);
        }
        AssertRestorationNotApplied(await FinishRestorationAsync(pending, live.Loop, clock), live.Loop);
        if (scenario != "recovered") File.WriteAllBytes(path, bytes);
        Assert.Single(ReadGroundRollingHistory(service));
    }

    /// <summary>受付側の再照合が待たされても通常周期を公開し、完了後の既存周期でだけ復元する。</summary>
    [Fact]
    public async Task DurableGroundRollingRestorationDoesNotWaitForStorageInPeriodicGate()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(CancellationToken.None);
        var service = files.Open(live.Loop, clock);
        var source = files.Request(.35f);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(source)).Status);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        live.Loop.PublishPeriodic();
        var restore = files.RestoreRequest(1, source.Id);
        var pending = service.SubmitAsync(restore);
        Assert.False(pending.IsCompleted);
        await WhileRestorationControlBlockedAsync(service, async () =>
        {
            clock.Advance(10_000_000);
            await Task.Run(live.Loop.PublishPeriodic).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(pending.IsCompleted);
            Assert.Equal(2L, live.Store.GetSnapshot().LatestSelectedOutput!.PeriodSequence);
            Assert.Equal((.35f, 1L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
        });
        var result = Assert.IsType<GroundRollingOperationResult>((await FinishRestorationAsync(pending, live.Loop, clock)).Result);
        Assert.Equal(GroundRollingOutcome.Applied, result.Outcome);
        Assert.Equal((.33f, 2L), (result.Value, result.Generation));
        Assert.NotNull(result.InternalCutoffNs);
    }

    /// <summary>周期側の再照合完了後でもCに到達する前に同じ受付が元D消失を検出すれば実効値を保持する。</summary>
    [Fact]
    public async Task DurableGroundRollingRestorationRevokesAtCoreCommitAfterPeriodicValidation()
    {
        using var files = new RollingOperationFiles();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(CancellationToken.None);
        var service = files.Open(live.Loop, clock);
        var source = files.Request(.35f);
        Assert.Equal(GroundRollingOperationStatus.Confirmed, (await service.SubmitAsync(source)).Status);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        live.Loop.PublishPeriodic();
        var pending = service.SubmitAsync(files.RestoreRequest(1, source.Id));
        Task? check = null;
        await WhileRestorationControlBlockedAsync(service, async () =>
        {
            clock.Advance(10_000_000);
            await Task.Run(live.Loop.PublishPeriodic).WaitAsync(TimeSpan.FromSeconds(5));
            var active = typeof(GroundRollingOperationService).GetField("active", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
            var approval = active.GetType().GetProperty("Restoration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(active)!;
            check = Assert.IsAssignableFrom<Task>(approval.GetType().GetField("periodicCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(approval));
        });
        await check!.WaitAsync(TimeSpan.FromSeconds(5));
        using var available = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        clock.OnNextFrequency = () =>
        {
            available.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        };
        clock.Advance(10_000_000);
        var tick = Task.Run(live.Loop.PublishPeriodic);
        try
        {
            Assert.True(available.Wait(TimeSpan.FromSeconds(5)));
            File.Delete(files.Result(source));
            Assert.NotNull(service.ReadHistory().StorageError);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            release.Set();
            await tick.WaitAsync(TimeSpan.FromSeconds(5));
        }
        AssertRestorationNotApplied(await pending.WaitAsync(TimeSpan.FromSeconds(5)), live.Loop);
    }

    /// <summary>受付を別スレッドで占有して、同期境界の外で非同期照合を待つ状況を決定的に作る。</summary>
    private static async Task WhileRestorationControlBlockedAsync(GroundRollingOperationService service, Func<Task> action)
    {
        var control = typeof(GroundRollingOperationService).GetField("controlGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = Task.Run(() =>
        {
            lock (control)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
        });
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            await action();
        }
        finally
        {
            release.Set();
            await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>通常の周期だけを進め、再照合の完了が次の周期以降になっても結果を待てるようにする。</summary>
    private static async Task<GroundRollingOperationReceipt> FinishRestorationAsync(
        Task<GroundRollingOperationReceipt> pending, RuntimeHostOperationLoop loop, Clock clock)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!pending.IsCompleted)
        {
            clock.Advance(10_000_000);
            loop.PublishPeriodic();
            await Task.Delay(1, deadline.Token);
        }
        return await pending;
    }

    /// <summary>復元根拠を失った後の確定Dに実変更がなく、追跡状態も元の値を保つことを確認する。</summary>
    private static void AssertRestorationNotApplied(GroundRollingOperationReceipt receipt, RuntimeHostOperationLoop loop)
    {
        Assert.Equal(GroundRollingOperationStatus.Confirmed, receipt.Status);
        var result = Assert.IsType<GroundRollingOperationResult>(receipt.Result);
        Assert.Equal(GroundRollingOutcome.NotApplied, result.Outcome);
        Assert.Equal((.35f, .35f, 1L), (result.PreviousValue, result.Value, result.Generation));
        Assert.Equal((.35f, 1L), (loop.GetGroundRollingMutationState().Value, loop.GetGroundRollingMutationState().Generation));
    }

    /// <summary>指定のUTC読取で一回だけ保存障害を発生させる試験時計。</summary>
    private sealed class RestorationEvidenceClock(int ordinal, Action hook) : TimeProvider
    {
        private int count;

        /// <summary>指定番目のUTC呼出しで保存境界の事象を発生させる。</summary>
        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Increment(ref count) == ordinal) hook();
            return DateTimeOffset.UnixEpoch;
        }
    }
}
