using Tracker.Core.Balls;

namespace Tracker.RuntimeHost;

/// <summary>起動時に選択した世界で地上減速度の内部適用を受信準備と既存周期に同期する。</summary>
public sealed partial class RuntimeHostOperationLoop
{
    private readonly bool recordingConfigured;
    private CancellationToken? visionReceiverLifetime;
    private Guid rollingDecelerationContinuity;
    private (float Value, Action<GroundRollingMutationResult> Complete, GroundRollingRestorationApproval? Restoration)? pendingRollingDeceleration;
    private GroundRollingOperationService? rollingOperationOwner;
    private float effectiveRollingDeceleration;
    private long rollingDecelerationGeneration;

    /// <summary>起動時に選択された世界について確保した地上減速度の設計値。来歴がなければ null。</summary>
    internal float? DesignGroundRollingDeceleration { get; }

    /// <summary>待受開始後で、受信の停止要求が届いていないことを示す。</summary>
    internal bool VisionReceiverReady
    {
        get { lock (gate) return visionReceiverLifetime is { IsCancellationRequested: false }; }
    }

    /// <summary>受信ソケット初期化成功後の稼働区間を設定する。区間変更で未適用の要求を破棄する。</summary>
    internal void SetVisionReceiverLifetime(CancellationToken? lifetime)
    {
        lock (gate)
        {
            if (visionReceiverLifetime != lifetime)
            {
                rollingDecelerationContinuity = Guid.NewGuid();
                if (pendingRollingDeceleration is { } pending)
                {
                    pendingRollingDeceleration = null;
                    pending.Complete(CompleteRollingDeceleration(null, stopped: true));
                }
            }
            visionReceiverLifetime = lifetime;
        }
    }

    /// <summary>この実行区間の永続受付所有者を一度だけ関連付け、永続受付を経ない内部適用を閉じる。</summary>
    internal void AttachGroundRollingOperationService(GroundRollingOperationService owner)
    {
        lock (gate)
        {
            if (rollingOperationOwner is not null || pendingRollingDeceleration is not null || rollingDecelerationGeneration != 0)
                throw new InvalidOperationException("地上減速度の受付所有者を変更できません。");
            rollingOperationOwner = owner;
        }
    }

    /// <summary>実効値と編集世代を同時に読む。準備条件が揃わなければ受信区間を返さない。</summary>
    internal GroundRollingMutationState GetGroundRollingMutationState()
    {
        lock (gate)
            return new(effectiveRollingDeceleration, rollingDecelerationGeneration, ReadyRollingDecelerationLifetime(),
                rollingDecelerationContinuity);
    }

    /// <summary>永続受付のない実行で地上減速度を設定する。未適用・受付不可は null を返す。</summary>
    internal Task<GroundRollingDecelerationApplication?> RequestGroundRollingDecelerationAsync(float value) =>
        RequestGroundRollingDecelerationAsync(value, null, null, static result => result.Application, null);

    /// <summary>保存済みの要求を実効状態と受信区間に対して再検査してから、既存の内部適用に渡す。</summary>
    internal Task<GroundRollingMutationResult> RequestGroundRollingDecelerationAsync(
        float value, GroundRollingOperationService owner, GroundRollingMutationState expected, GroundRollingRestorationApproval? restoration) =>
        RequestGroundRollingDecelerationAsync(value, owner, expected, static result => result, restoration);

    /// <summary>録画・追跡・受信区間・待ち要求を同じ同期境界で検査する。</summary>
    private CancellationToken? ReadyRollingDecelerationLifetime() =>
        !recordingConfigured && resolvedOptions.Enabled && trackerCoordinator.UsesSelectedWorld
        && visionReceiverLifetime is { IsCancellationRequested: false } lifetime
        && pendingRollingDeceleration is null
        && rollingDecelerationGeneration < long.MaxValue
            ? lifetime : null;

    /// <summary>所有権と受付時の状態を再検査し、初期値か次の既存周期で一度だけ反映する。</summary>
    private Task<T> RequestGroundRollingDecelerationAsync<T>(
        float value, GroundRollingOperationService? owner, GroundRollingMutationState? expected,
        Func<GroundRollingMutationResult, T> select, GroundRollingRestorationApproval? restoration)
    {
        if (!float.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
        lock (gate)
        {
            var ready = ReadyRollingDecelerationLifetime();
            var stopped = visionReceiverLifetime is not { IsCancellationRequested: false }
                || expected is { } request && (request.ReadyLifetime != visionReceiverLifetime
                    || request.Continuity != rollingDecelerationContinuity);
            if (!ReferenceEquals(owner, rollingOperationOwner) || ready is not { } lifetime || stopped
                || expected is { } state && (state.Generation != rollingDecelerationGeneration || state.Value != effectiveRollingDeceleration))
                return Task.FromResult(select(CompleteRollingDeceleration(null, stopped)));

            var revoked = restoration?.Revoked ?? default;
            if (revoked.IsCancellationRequested) return Task.FromResult(select(CompleteRollingDeceleration(null, stopped: false)));
            var initial = packetBuffer.TryBeforeQueuedDetection(() => trackerCoordinator.TrySetSelectedInitialRollingDeceleration(value, lifetime, revoked));
            if (initial is not null) return Task.FromResult(select(CompleteRollingDeceleration(initial, stopped: false)));
            if (lifetime.IsCancellationRequested) return Task.FromResult(select(CompleteRollingDeceleration(null, stopped: true)));
            if (revoked.IsCancellationRequested) return Task.FromResult(select(CompleteRollingDeceleration(null, stopped: false)));

            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingRollingDeceleration = (value, result => completion.SetResult(select(result)), restoration);
            return completion.Task;
        }
    }

    /// <summary>実効値が変わったときだけ編集世代を進め、受信停止と適用の成否を確定する。</summary>
    private GroundRollingMutationResult CompleteRollingDeceleration(GroundRollingDecelerationApplication? application, bool stopped)
    {
        if (application is { } applied && applied.PreviousValue != applied.Value)
        {
            effectiveRollingDeceleration = applied.Value;
            rollingDecelerationGeneration++;
        }
        return new(application, effectiveRollingDeceleration, rollingDecelerationGeneration, stopped && application is null);
    }
}
