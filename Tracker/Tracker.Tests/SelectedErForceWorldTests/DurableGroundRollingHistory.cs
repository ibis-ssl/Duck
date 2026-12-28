using System.Text.Json;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>設定ファイルに触れず、選択世界の実効変更を永続履歴から読み直す経路を検証する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>実効変更の前後値と保存順を保持し、時刻の逆行や再起動を新規変更と混同しない。</summary>
    [Fact]
    public async Task DurableGroundRollingHistoryKeepsSaveOrderAcrossClockReversalAndRestart()
    {
        using var files = new RollingOperationFiles();
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var service = files.Open(live.Loop, clock);
        var first = files.Request(.26f);
        first = first with { Id = first.Id with { Operation = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff") } };
        var startUtc = clock.Utc;
        var firstReceipt = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(first)).Result);
        Assert.Equal((.26f, 1L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
        clock.Utc = startUtc.AddHours(-1);
        var second = files.Request(.22f, 1);
        second = second with { Id = second.Id with { Operation = new Guid("00000000-0000-0000-0000-000000000001") } };
        var secondReceipt = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(second)).Result);
        Assert.Equal((.22f, 2L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
        Assert.All(ReadGroundRollingHistory(service), entry => Assert.True(entry.IsCurrentRun));

        using var newLifetime = new CancellationTokenSource();
        clock.Utc = startUtc.AddHours(-2);
        var restarted = CreateRollingDecelerationFixture(clock, .33);
        restarted.Loop.SetVisionReceiverLifetime(newLifetime.Token);
        var (reconstructed, third) = files.OpenNewRun(restarted.Loop, clock, .30f);
        Assert.Collection(ReadGroundRollingHistory(reconstructed),
            entry => Assert.Equal(new GroundRollingHistoryEntry(firstReceipt.Intent, firstReceipt, false), entry),
            entry => Assert.Equal(new GroundRollingHistoryEntry(secondReceipt.Intent, secondReceipt, false), entry));
        Assert.Equal((.33f, 0L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        Assert.Equal(4, Directory.GetFileSystemEntries(files.DirectoryName).Length);
        Assert.Equal(firstReceipt, (await reconstructed.SubmitAsync(first)).Result);
        Assert.Equal(secondReceipt, (await reconstructed.SubmitAsync(second)).Result);
        Assert.Equal(4, Directory.GetFileSystemEntries(files.DirectoryName).Length);
        var thirdReceipt = Assert.IsType<GroundRollingOperationResult>((await reconstructed.SubmitAsync(third)).Result);
        Assert.Collection(ReadGroundRollingHistory(reconstructed),
            entry => Assert.Equal((1L, startUtc, first.Id, first.Scope, .33f, .26f, 1L, false),
                (entry.Intent.SaveOrder, entry.Intent.RecordedAtUtc, entry.Intent.Request.Id, entry.Intent.Request.Scope,
                entry.Intent.PreviousValue, entry.ConfirmedChange!.Value, entry.ConfirmedChange.Generation, entry.IsCurrentRun)),
            entry => Assert.Equal((2L, startUtc.AddHours(-1), second.Id, .26f, .22f, 2L, false),
                (entry.Intent.SaveOrder, entry.Intent.RecordedAtUtc, entry.Intent.Request.Id,
                entry.Intent.PreviousValue, entry.ConfirmedChange!.Value, entry.ConfirmedChange.Generation, entry.IsCurrentRun)),
            entry => Assert.Equal((3L, startUtc.AddHours(-2), third.Id, .33f, .30f, 1L, true),
                (entry.Intent.SaveOrder, entry.Intent.RecordedAtUtc, entry.Intent.Request.Id,
                entry.Intent.PreviousValue, entry.ConfirmedChange!.Value, entry.ConfirmedChange.Generation, entry.IsCurrentRun)));
        Assert.Equal(third.Instance, thirdReceipt.Intent.Request.Instance);
        Assert.Equal((.30f, 1L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        Assert.Equal(0, restarted.Sink.Attempts);
        Assert.Equal(6, Directory.GetFileSystemEntries(files.DirectoryName).Length);
    }

    /// <summary>Dを保存できず再生成した場合も、Bを再適用したり次の別IDの確定結果と混同したりしない。</summary>
    [Fact]
    public async Task DurableGroundRollingHistoryKeepsOldIntentUnconfirmedWithoutBlockingDistinctNewRunChange()
    {
        using var files = new RollingOperationFiles();
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        var service = files.Open(live.Loop, clock);
        var abandoned = files.Request(.26f);
        var task = service.SubmitAsync(abandoned);
        Assert.False(task.IsCompleted);
        Directory.CreateDirectory(files.Result(abandoned));
        live.Loop.PublishPeriodic();
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await task.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Equal(.26f, live.Loop.GetGroundRollingMutationState().Value);
        Assert.NotNull(service.ReadHistory().StorageError);
        lifetime.Cancel();
        Directory.Delete(files.Result(abandoned));
        Assert.NotNull(service.ReadHistory().StorageError);

        using var newLifetime = new CancellationTokenSource();
        var restarted = CreateRollingDecelerationFixture(clock, .33);
        restarted.Loop.SetVisionReceiverLifetime(newLifetime.Token);
        var (reconstructed, newRequest) = files.OpenNewRun(restarted.Loop, clock, .30f);
        var pending = Assert.Single(ReadGroundRollingHistory(reconstructed));
        Assert.Equal((1L, .33f, abandoned, false), (pending.Intent.SaveOrder, pending.Intent.PreviousValue, pending.Intent.Request, pending.IsCurrentRun));
        Assert.Null(pending.ConfirmedChange);
        Assert.Equal((.33f, 0L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        Assert.Equal(GroundRollingOperationStatus.Unconfirmed, (await reconstructed.SubmitAsync(abandoned)).Status);
        Assert.Equal(GroundRollingOperationStatus.StaleInstance, (await reconstructed.SubmitAsync(files.Request(.24f))).Status);
        Assert.False(File.Exists(files.Result(abandoned)));

        var applied = Assert.IsType<GroundRollingOperationResult>((await reconstructed.SubmitAsync(newRequest)).Result);
        Assert.Equal(2L, applied.Intent.SaveOrder);
        Assert.Equal([pending, new GroundRollingHistoryEntry(applied.Intent, applied, true)], ReadGroundRollingHistory(reconstructed));
        Assert.False(File.Exists(files.Result(abandoned)));
        Assert.Equal((.30f, 1L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
    }

    /// <summary>新実行は履歴を先に読んでいなくても、設定元内の破損を検出し偽の空履歴や新規適用を作らない。</summary>
    [Theory]
    [InlineData("orphan")]
    [InlineData("broken-d")]
    [InlineData("missing-pair")]
    [InlineData("duplicate-order")]
    [InlineData("old-format")]
    [InlineData("version-2")]
    [InlineData("wrong-scope")]
    [InlineData("invalid-name")]
    public async Task DurableGroundRollingHistoryReportsScopeCorruptionAndResumesOnValidRecords(string fault)
    {
        using var files = new RollingOperationFiles();
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var service = files.Open(live.Loop, clock);
        var first = files.Request(.26f);
        var second = files.Request(.22f, 1);
        var firstResult = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(first)).Result);
        var secondResult = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(second)).Result);
        var saved = Directory.GetFiles(files.DirectoryName).ToDictionary(path => path, File.ReadAllBytes);
        var wrongName = Path.Combine(files.DirectoryName, "unknown.intent.json");
        switch (fault)
        {
            case "orphan":
                File.Delete(files.Intent(first));
                break;
            case "broken-d":
                File.WriteAllText(files.Result(first), "{");
                break;
            case "missing-pair":
                File.Delete(files.Intent(first));
                File.Delete(files.Result(first));
                break;
            case "duplicate-order":
                var duplicate = secondResult.Intent with { SaveOrder = 1 };
                File.WriteAllText(files.Intent(second), JsonSerializer.Serialize(duplicate));
                File.WriteAllText(files.Result(second), JsonSerializer.Serialize(secondResult with { Intent = duplicate }));
                break;
            case "old-format":
                File.WriteAllText(files.Intent(first), JsonSerializer.Serialize(new
                {
                    Version = 1, firstResult.Intent.Request, firstResult.Intent.PreviousValue, firstResult.Intent.RecordedAtUtc
                }));
                break;
            case "version-2":
                File.WriteAllText(files.Intent(first), JsonSerializer.Serialize(new
                {
                    Version = 2,
                    Request = new { first.Id, first.Scope, first.Instance, first.BaseGeneration, Value = .26f },
                    firstResult.Intent.PreviousValue, firstResult.Intent.RecordedAtUtc, firstResult.Intent.SaveOrder
                }));
                break;
            case "wrong-scope":
                var wrongScope = firstResult.Intent with { Request = first with { Scope = "other" } };
                File.WriteAllText(files.Intent(first), JsonSerializer.Serialize(wrongScope));
                File.WriteAllText(files.Result(first), JsonSerializer.Serialize(firstResult with { Intent = wrongScope }));
                break;
            case "invalid-name":
                File.Copy(files.Intent(first), wrongName);
                break;
        }

        using var newLifetime = new CancellationTokenSource();
        var restarted = CreateRollingDecelerationFixture(clock, .33);
        restarted.Loop.SetVisionReceiverLifetime(newLifetime.Token);
        var (reconstructed, newRequest) = files.OpenNewRun(restarted.Loop, clock, .30f);
        var blocked = await reconstructed.SubmitAsync(newRequest);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, blocked.Status);
        Assert.Null(blocked.Result);
        Assert.NotNull(blocked.StorageError);
        var history = reconstructed.ReadHistory();
        Assert.Null(history.Entries);
        Assert.NotNull(history.StorageError);
        Assert.Equal((.33f, 0L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        Assert.False(File.Exists(files.Intent(newRequest)));

        if (fault != "invalid-name")
        {
            // 検出した控えが全て取り除かれても、照合が済むまで空とみなさない。
            foreach (var path in saved.Keys) File.Delete(path);
            Assert.NotNull(reconstructed.ReadHistory().StorageError);
            Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await reconstructed.SubmitAsync(newRequest)).Status);
            Assert.False(File.Exists(files.Intent(newRequest)));
        }
        File.Delete(wrongName);
        foreach (var (path, bytes) in saved) File.WriteAllBytes(path, bytes);
        Assert.Collection(ReadGroundRollingHistory(reconstructed),
            entry => Assert.Equal(new GroundRollingHistoryEntry(firstResult.Intent, firstResult, false), entry),
            entry => Assert.Equal(new GroundRollingHistoryEntry(secondResult.Intent, secondResult, false), entry));
        var accepted = Assert.IsType<GroundRollingOperationResult>((await reconstructed.SubmitAsync(newRequest)).Result);
        Assert.Equal(3L, accepted.Intent.SaveOrder);
        Assert.Equal((.30f, 1L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
    }

    /// <summary>一覧で観測したDまたはB/D末尾が失われた場合、再照合できるまで未確認行にも空履歴にも戻さない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableGroundRollingHistoryDoesNotDowngradeAnObservedConfirmationAfterDeletion(bool removeIntent)
    {
        using var files = new RollingOperationFiles();
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var service = files.Open(live.Loop, clock);
        var request = files.Request(.26f);
        var receipt = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(request)).Result);
        using var newLifetime = new CancellationTokenSource();
        var restarted = CreateRollingDecelerationFixture(clock, .33);
        restarted.Loop.SetVisionReceiverLifetime(newLifetime.Token);
        var (reconstructed, newRequest) = files.OpenNewRun(restarted.Loop, clock, .30f);
        Assert.Equal(receipt, Assert.Single(ReadGroundRollingHistory(reconstructed)).ConfirmedChange);

        var saved = Directory.GetFiles(files.DirectoryName).ToDictionary(path => path, File.ReadAllBytes);
        File.Delete(files.Result(request));
        if (removeIntent) File.Delete(files.Intent(request));
        Assert.NotNull(reconstructed.ReadHistory().StorageError);
        Assert.Null(reconstructed.ReadHistory().Entries);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await reconstructed.SubmitAsync(newRequest)).Status);
        Assert.Equal((.33f, 0L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        Assert.False(File.Exists(files.Intent(newRequest)));

        foreach (var (path, bytes) in saved) File.WriteAllBytes(path, bytes);
        Assert.Equal(receipt, Assert.Single(ReadGroundRollingHistory(reconstructed)).ConfirmedChange);
        Assert.Equal(receipt, (await reconstructed.SubmitAsync(request)).Result);
    }

    /// <summary>未受付Bの保存名を塞ぐ障害を一覧で見つけても、障害除去後は同じ要求を一度だけ受け付ける。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableGroundRollingHistoryUnacceptedIntentCanRetryAfterObstruction(bool replaceWithFile)
    {
        using var files = new RollingOperationFiles();
        using var lifetime = new CancellationTokenSource();
        var live = CreateRollingDecelerationFixture(new Clock(), .33);
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var request = files.Request(.26f);
        var path = files.Intent(request);
        var service = files.Open(live.Loop, new ReceiptClock(() => Directory.CreateDirectory(path)));
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(request)).Status);
        Assert.NotNull(service.ReadHistory().StorageError);
        Assert.Equal((.33f, 0L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
        Directory.Delete(path);
        if (replaceWithFile)
        {
            var conflicting = new GroundRollingOperationIntent(GroundRollingOperationJournal.Version,
                request with { Value = .20f }, .33f, DateTimeOffset.UnixEpoch, 1, .20f,
                live.Loop.GetGroundRollingMutationState().Continuity);
            File.WriteAllText(path, JsonSerializer.Serialize(conflicting));
            Assert.NotNull(service.ReadHistory().StorageError);
            File.Delete(path);
            Assert.NotNull(service.ReadHistory().StorageError);
            Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(request)).Status);
            Assert.Equal((.33f, 0L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
            Assert.False(File.Exists(files.Result(request)));
            return;
        }
        Assert.Empty(ReadGroundRollingHistory(service));
        var applied = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(request)).Result);
        Assert.Equal(applied, (await service.SubmitAsync(request)).Result);
        Assert.Equal(applied, Assert.Single(ReadGroundRollingHistory(service)).ConfirmedChange);
        Assert.Equal((.26f, 1L), (live.Loop.GetGroundRollingMutationState().Value, live.Loop.GetGroundRollingMutationState().Generation));
    }

    /// <summary>Dがないと確認できる旧Bの障害は、そのBの復旧だけで未確認の一覧と結果照合を回復する。</summary>
    [Theory]
    [InlineData("cold")]
    [InlineData("observed")]
    [InlineData("direct")]
    public async Task DurableGroundRollingHistoryRecoveredOldIntentStaysUnconfirmed(string scenario)
    {
        using var files = new RollingOperationFiles();
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var live = CreateRollingDecelerationFixture(clock, .33);
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        live.Buffer.StorePacket(Packet(1, 100), clock.Utc);
        var prior = files.Open(live.Loop, clock);
        var request = files.Request(.26f);
        var task = prior.SubmitAsync(request);
        Directory.CreateDirectory(files.Result(request));
        live.Loop.PublishPeriodic();
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await task.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        lifetime.Cancel();
        Directory.Delete(files.Result(request));
        var path = files.Intent(request);
        var bytes = File.ReadAllBytes(path);
        var original = Assert.IsType<GroundRollingOperationIntent>(JsonSerializer.Deserialize<GroundRollingOperationIntent>(bytes));

        using var currentLifetime = new CancellationTokenSource();
        var restarted = CreateRollingDecelerationFixture(clock, .33);
        restarted.Loop.SetVisionReceiverLifetime(currentLifetime.Token);
        var (service, next) = files.OpenNewRun(restarted.Loop, clock, .30f);
        if (scenario == "observed")
            Assert.Null(Assert.Single(ReadGroundRollingHistory(service)).ConfirmedChange);
        File.WriteAllText(path, "{");
        if (scenario == "direct")
            Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(request)).Status);
        Assert.NotNull(service.ReadHistory().StorageError);
        File.Delete(path);
        Assert.NotNull(service.ReadHistory().StorageError);
        Assert.Equal(GroundRollingOperationStatus.StorageUnavailable, (await service.SubmitAsync(next)).Status);
        Assert.Equal((.33f, 0L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        if (scenario == "observed")
        {
            File.WriteAllText(path, JsonSerializer.Serialize(original with { RecordedAtUtc = original.RecordedAtUtc.AddSeconds(1) }));
            Assert.NotNull(service.ReadHistory().StorageError);
        }
        File.WriteAllBytes(path, bytes);
        Assert.Equal(new GroundRollingHistoryEntry(original, null, false), Assert.Single(ReadGroundRollingHistory(service)));
        Assert.Equal(GroundRollingOperationStatus.Unconfirmed, (await service.SubmitAsync(request)).Status);
        Assert.False(File.Exists(files.Result(request)));
        var applied = Assert.IsType<GroundRollingOperationResult>((await service.SubmitAsync(next)).Result);
        Assert.Equal(2L, applied.Intent.SaveOrder);
        Assert.Equal((.30f, 1L), (restarted.Loop.GetGroundRollingMutationState().Value, restarted.Loop.GetGroundRollingMutationState().Generation));
        Assert.False(File.Exists(files.Result(request)));
    }

    /// <summary>正常な一覧読出しを要求し、異常結果を空一覧として扱わない。</summary>
    private static IReadOnlyList<GroundRollingHistoryEntry> ReadGroundRollingHistory(GroundRollingOperationService service)
    {
        var history = service.ReadHistory();
        Assert.Null(history.StorageError);
        return Assert.IsAssignableFrom<IReadOnlyList<GroundRollingHistoryEntry>>(history.Entries);
    }
}
