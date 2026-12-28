using System.Text.Json;

namespace Tracker.RuntimeHost;

/// <summary>設定元の単一書き込み所有者として、同期境界の外でBとDを管理する内部受付。</summary>
internal sealed class GroundRollingOperationService
{
    private readonly object controlGate = new();
    private readonly GroundRollingOperationJournal journal;
    private readonly RuntimeHostOperationLoop loop;
    private readonly string scope;
    private readonly Guid intake;
    private readonly Guid instance;
    private readonly TimeProvider clock;
    // trueはDも読み戻す必要がある障害、falseはBだけの復旧で照合できる障害。
    private readonly Dictionary<GroundRollingOperationId, bool> unreadable = [];
    private readonly Dictionary<GroundRollingOperationId, (GroundRollingOperationIntent Intent, GroundRollingOperationResult? Result)> observed = [];
    private readonly Dictionary<GroundRollingOperationId, (bool HasIntent, bool HasResult)> listed = [];
    private readonly Dictionary<GroundRollingOperationId, (GroundRollingOperationIntent Intent, bool SeenFile)> unacceptedWrites = [];
    private ActiveOperation? active;

    /// <summary>認可済み設定元専用の既存ディレクトリと、この実行の受付区間・個体を受け取る。</summary>
    internal GroundRollingOperationService(RuntimeHostOperationLoop loop, string directory, string scope,
        Guid intake, Guid instance, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (intake == Guid.Empty || instance == Guid.Empty) throw new ArgumentException("受付区間と個体が必要です。");
        this.loop = loop;
        this.scope = scope;
        this.intake = intake;
        this.instance = instance;
        this.clock = clock ?? TimeProvider.System;
        journal = new(Path.GetFullPath(directory), scope);
        loop.AttachGroundRollingOperationService(this);
    }

    /// <summary>認可済みの設定元の実変更と反映未確認を、起動をまたいでBの保存順で返す。</summary>
    internal GroundRollingHistoryRead ReadHistory()
    {
        lock (controlGate)
        {
            try
            {
                return new(ReadScope()
                    .Where(record => record.Result is null || record.Result.IsConfirmedChange())
                    .Select(record => new GroundRollingHistoryEntry(record.Intent, record.Result, IsCurrentRun(record.Intent)))
                    .ToArray());
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                return new(null, ex);
            }
        }
    }

    /// <summary>既知IDを先に照合し、新規の実変更だけを保存してから適用する。</summary>
    internal Task<GroundRollingOperationReceipt> SubmitAsync(GroundRollingOperationRequest request)
    {
        if (request.Scope != scope) return Done(GroundRollingOperationStatus.WrongScope);
        if (!request.IsValid()) return Done(GroundRollingOperationStatus.InvalidRequest);
        if (request.Value == 0) request = request with { Value = 0 };
        GroundRollingMutationState state;
        ActiveOperation operation;
        lock (controlGate)
        {
            try
            {
                var (intent, result) = Read(request.Id);
                if (intent is not null && intent.Request != request) return Done(GroundRollingOperationStatus.DifferentRequest);
                if (active is { } current && current.Intent.Request.Id == request.Id)
                {
                    if (current.Intent != intent) return Task.FromResult(Unavailable(request.Id,
                        new InvalidDataException("処理中の地上減速度の変更意図が読み戻せません。")));
                    if (current.Result is null) return Done(GroundRollingOperationStatus.Pending);
                    return Task.FromResult(Confirm(current, result));
                }
                if (result is not null) return Task.FromResult(new GroundRollingOperationReceipt(GroundRollingOperationStatus.Confirmed, result));
                if (intent is not null) return Done(GroundRollingOperationStatus.Unconfirmed);

                if (request.Id.Intake != intake || request.Instance != instance) return Done(GroundRollingOperationStatus.StaleInstance);
                if (active is not null) return Done(GroundRollingOperationStatus.Busy);
                List<(GroundRollingOperationIntent Intent, GroundRollingOperationResult? Result)> records;
                try { records = ReadScope(); }
                catch (Exception ex) when (IsStorageFailure(ex))
                {
                    return Task.FromResult(new GroundRollingOperationReceipt(GroundRollingOperationStatus.StorageUnavailable, StorageError: ex));
                }
                state = loop.GetGroundRollingMutationState();
                if (request.BaseGeneration != state.Generation) return Done(GroundRollingOperationStatus.StaleGeneration);
                if (state.ReadyLifetime is null) return Done(GroundRollingOperationStatus.NotReady);

                var target = request.Kind switch
                {
                    GroundRollingOperationKind.Set => request.Value,
                    GroundRollingOperationKind.RestoreDesign => loop.DesignGroundRollingDeceleration,
                    GroundRollingOperationKind.RestorePrevious => ResolvePreviousValue(request.RestoreSource!.Value, records, state),
                    _ => null
                };
                if (target is not { } value || !GroundRollingOperationRequest.IsValidValue(value))
                    return Done(GroundRollingOperationStatus.RestoreUnavailable);
                if (state.Value == value) return Done(GroundRollingOperationStatus.Unchanged);

                var proposed = new GroundRollingOperationIntent(GroundRollingOperationJournal.Version, request,
                    state.Value, clock.GetUtcNow(), (long)records.Count + 1, value == 0 ? 0 : value, state.Continuity);
                unacceptedWrites.Add(request.Id, (proposed, false));
                journal.WriteIntent(proposed);
                if (journal.Read(request.Id) != (proposed, null))
                    return Task.FromResult(Unavailable(request.Id, new InvalidDataException("地上減速度の変更意図を確定できません。")));
                observed.Add(request.Id, (proposed, null));
                unacceptedWrites.Remove(request.Id);
                operation = new(proposed);
                if (request.Kind == GroundRollingOperationKind.RestorePrevious)
                    operation.Restoration = new(() => RevalidateRestoration(operation, state));
                active = operation;
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                return Task.FromResult(Unavailable(request.Id, ex));
            }
        }
        return ApplyAsync(operation, state);
    }

    /// <summary>選択済みの復元元だけを照合する。自動で別の復元元へ進めない。</summary>
    private float? ResolvePreviousValue(GroundRollingOperationId source,
        List<(GroundRollingOperationIntent Intent, GroundRollingOperationResult? Result)> records, GroundRollingMutationState state)
    {
        GroundRollingOperationResult? selected = null;
        GroundRollingOperationResult? changeTail = null;
        foreach (var (intent, result) in records)
        {
            if (!IsCurrentRun(intent)) continue;
            // 同じ実行の未確認・飛び番・値の不連続を越えて、古い一致行を採用しない。
            if (result is null || intent.Request.BaseGeneration != (changeTail?.Generation ?? 0)
                || changeTail is not null && intent.PreviousValue != changeTail.Value)
                return null;
            if (!result.IsConfirmedChange()) continue;
            changeTail = result;
            if (intent.Request.Id == source && intent.Continuity == state.Continuity) selected = result;
        }
        return changeTail is not null && changeTail.Generation == state.Generation && changeTail.Value == state.Value
            && selected is not null && selected.Value == state.Value ? selected.PreviousValue : null;
    }

    /// <summary>受付区間と発行先個体が両方とも現在のものと一致するか確認する。</summary>
    private bool IsCurrentRun(GroundRollingOperationIntent intent) =>
        intent.Request.Id.Intake == intake && intent.Request.Instance == instance;

    /// <summary>Bを読み戻した後、初期値適用前と待機周期の別タスクで元の確定根拠と末尾を再照合する。</summary>
    private void RevalidateRestoration(ActiveOperation operation, GroundRollingMutationState state)
    {
        lock (controlGate)
        {
            var restoration = operation.Restoration!;
            if (restoration.Revoked.IsCancellationRequested) return;
            if (!ReferenceEquals(active, operation))
            {
                restoration.Revoke();
                return;
            }
            try
            {
                var records = ReadScope();
                if (records.Count != operation.Intent.SaveOrder || records[^1] != (operation.Intent, null))
                {
                    restoration.Revoke();
                    return;
                }
                records.RemoveAt(records.Count - 1);
                if (ResolvePreviousValue(operation.Intent.Request.RestoreSource!.Value, records, state) != operation.Intent.TargetValue)
                    restoration.Revoke();
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                restoration.Revoke();
            }
        }
    }

    /// <summary>既存の追跡処理から実結果を得て、結果だけを追跡の同期境界外で確定する。</summary>
    private async Task<GroundRollingOperationReceipt> ApplyAsync(ActiveOperation operation, GroundRollingMutationState state)
    {
        if (operation.Restoration is not null) RevalidateRestoration(operation, state);
        var actual = await loop.RequestGroundRollingDecelerationAsync(operation.Intent.TargetValue, this, state, operation.Restoration).ConfigureAwait(false);
        lock (controlGate)
        {
            var outcome = actual.Application.HasValue ? GroundRollingOutcome.Applied
                : actual.Stopped ? GroundRollingOutcome.Stopped : GroundRollingOutcome.NotApplied;
            operation.Result = new(operation.Intent, outcome, actual.Application?.PreviousValue ?? actual.Value,
                actual.Value, actual.Generation, actual.Application?.InternalCutoffNs, clock.GetUtcNow());
            return Confirm(operation, existing: null);
        }
    }

    /// <summary>Dの読戻しが一致したときだけ予約を解放する。障害時は同じDを再照合できる状態を残す。</summary>
    private GroundRollingOperationReceipt Confirm(ActiveOperation operation, GroundRollingOperationResult? existing)
    {
        var expected = operation.Result!;
        var id = operation.Intent.Request.Id;
        if (!GroundRollingOperationJournal.Matches(operation.Intent, expected))
            return Unavailable(id, new InvalidDataException("追跡処理の結果と地上減速度の変更意図が一致しません。"));

        Exception? writeError = null;
        if (existing is null)
        {
            try { journal.WriteResult(expected); }
            catch (Exception ex) when (IsStorageFailure(ex)) { writeError = ex; }
        }
        try
        {
            if (Read(id) == (operation.Intent, expected))
            {
                active = null;
                return new(GroundRollingOperationStatus.Confirmed, expected);
            }
            return Unavailable(id, writeError ?? new InvalidDataException("地上減速度の反映根拠を確定できません。"));
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return Unavailable(id, writeError ?? ex);
        }
    }

    /// <summary>受付境界内で既知IDと全確定名を照合し、欠落・重複のないBだけを保存順で返す。</summary>
    private List<(GroundRollingOperationIntent Intent, GroundRollingOperationResult? Result)> ReadScope()
    {
        try { return ReadScopeCore(); }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            active?.Restoration?.Revoke();
            throw;
        }
    }

    /// <summary>確定名の列挙、記録順、復元元の照合を実行する。</summary>
    private List<(GroundRollingOperationIntent Intent, GroundRollingOperationResult? Result)> ReadScopeCore()
    {
        // 一覧の照合が失敗しても、確認済みの確定名が消えただけでは空とみなさない。
        foreach (var (id, isIntent) in journal.EnumerateRecordNames())
        {
            var known = listed.GetValueOrDefault(id);
            listed[id] = (known.HasIntent || isIntent, known.HasResult || !isIntent);
        }
        List<(GroundRollingOperationIntent Intent, GroundRollingOperationResult? Result)> records = [];
        foreach (var id in listed.Keys.Concat(observed.Keys).Concat(unreadable.Keys).Distinct().ToArray())
        {
            try
            {
                var (intent, result) = Read(id, remember: false);
                if (unreadable.ContainsKey(id))
                    throw new InvalidDataException("処理中の地上減速度の反映根拠を照合できません。");
                if (intent is not null) records.Add((intent, result));
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                active?.Restoration?.Revoke();
                RememberFailure(id);
                throw;
            }
        }

        records.Sort((left, right) => left.Intent.SaveOrder.CompareTo(right.Intent.SaveOrder));
        var earlierChanges = new Dictionary<GroundRollingOperationId, GroundRollingOperationResult>();
        for (var index = 0; index < records.Count; index++)
        {
            var (intent, result) = records[index];
            if (intent.SaveOrder != (long)index + 1)
                throw new InvalidDataException("地上減速度の変更意図の保存順が欠落または重複しています。");
            if (intent.Request.RestoreSource is { } id && (!earlierChanges.TryGetValue(id, out var source)
                || source.Intent.Request.Instance != intent.Request.Instance || source.Intent.Continuity != intent.Continuity
                || source.Generation > intent.Request.BaseGeneration || source.Value != intent.PreviousValue
                || source.PreviousValue != intent.TargetValue))
                throw new InvalidDataException("地上減速度の変更意図と復元元の確定変更が一致しません。");
            if (result?.IsConfirmedChange() == true) earlierChanges.Add(intent.Request.Id, result);
        }
        foreach (var record in records) observed[record.Intent.Request.Id] = record;
        listed.Clear();
        return records;
    }

    /// <summary>観測済みのB/Dを保護し、予約の証明または障害時に必要と判明した記録で読取障害を解除する。</summary>
    private (GroundRollingOperationIntent?, GroundRollingOperationResult?) Read(
        GroundRollingOperationId id, bool remember = true)
    {
        var (intent, result) = journal.Read(id);
        if (observed.TryGetValue(id, out var prior)
            && (intent != prior.Intent || prior.Result is not null && result != prior.Result))
            throw new InvalidDataException("観測済みの地上減速度の操作記録と一致しません。");

        var isActive = active is { } current && current.Intent.Request.Id == id;
        if (isActive && result is not null && result != active!.Result)
            throw new InvalidDataException("処理中の操作の反映根拠と一致しません。");

        var (expectIntent, expectResult) = listed.GetValueOrDefault(id);
        var isRetryingResult = isActive && active!.Result is not null && intent == active.Intent;
        if (expectResult && result is null && !isRetryingResult)
            throw new InvalidDataException("列挙した地上減速度の反映根拠を読み戻せません。");

        if (unacceptedWrites.TryGetValue(id, out var proposed))
        {
            // 空を確認してBを書き始めたが、Cへ進んでいない場合に限って未受付を証明できる。
            if (intent is not null) unacceptedWrites[id] = (proposed.Intent, true);
            if (result is not null) listed[id] = (true, true);
            if ((intent is not null && intent != proposed.Intent) || result is not null
                || (proposed.SeenFile && intent is null))
                throw new InvalidDataException("未受付の操作の変更意図と一致しません。");
            unacceptedWrites.Remove(id);
            if (intent is null) listed.Remove(id);
        }
        else if (expectIntent && intent is null)
        {
            throw new InvalidDataException("列挙した地上減速度の変更意図を読み戻せません。");
        }
        else if (unreadable.TryGetValue(id, out var requiresResult) && result is null)
        {
            // 現在の予約は正しいBからDだけを再試行できるが、他の操作には開放しない。
            if (isRetryingResult) return (intent, null);
            if (requiresResult || intent is null)
                throw new InvalidDataException("地上減速度の操作の反映根拠を照合できません。");
        }

        if (remember && intent is not null) observed[id] = (intent, result);
        unreadable.Remove(id);
        return (intent, result);
    }

    /// <summary>照合不能なIDを保持し、成否を確定せず保存障害を返す。</summary>
    private GroundRollingOperationReceipt Unavailable(GroundRollingOperationId id, Exception error)
    {
        active?.Restoration?.Revoke();
        RememberFailure(id);
        return new(GroundRollingOperationStatus.StorageUnavailable, StorageError: error);
    }

    /// <summary>障害時のB・Dの存在を保持し、Bだけと確認できた場合に限りBだけの復旧を認める。</summary>
    private void RememberFailure(GroundRollingOperationId id)
    {
        var requiresResult = unreadable.GetValueOrDefault(id);
        try
        {
            var known = listed.GetValueOrDefault(id);
            var current = journal.ReadRecordPresence(id);
            if (current.IntentIsFile && unacceptedWrites.TryGetValue(id, out var proposed))
                unacceptedWrites[id] = (proposed.Intent, true);
            var names = (HasIntent: known.HasIntent || current.HasIntent, HasResult: known.HasResult || current.HasResult);
            if (names.HasIntent || names.HasResult) listed[id] = names;
            requiresResult |= names.HasResult || !(names.HasIntent || observed.ContainsKey(id));
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // 名前の有無さえ不明なら、Dがなかったとは判定しない。
            requiresResult = true;
        }
        unreadable[id] = requiresResult;
    }

    /// <summary>追跡を止めずに受付内で処理する保存・読取・記録検証の障害を分類する。</summary>
    private static bool IsStorageFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    /// <summary>永続化した結果を伴わない受付状態を直ちに返す。</summary>
    private static Task<GroundRollingOperationReceipt> Done(GroundRollingOperationStatus status) =>
        Task.FromResult(new GroundRollingOperationReceipt(status));

    /// <summary>B確定後の唯一の操作予約。Dの障害時も実結果を再適用せず保持する。</summary>
    private sealed class ActiveOperation(GroundRollingOperationIntent intent)
    {
        /// <summary>読戻しで一致した、変更不可のB。</summary>
        internal GroundRollingOperationIntent Intent { get; } = intent;
        /// <summary>適用処理で得たDの原本。未適用の判断が確定する前は null。</summary>
        internal GroundRollingOperationResult? Result { get; set; }
        /// <summary>確定変更からの復元だけが持つ再照合と取消の状態。</summary>
        internal GroundRollingRestorationApproval? Restoration { get; set; }
    }
}
