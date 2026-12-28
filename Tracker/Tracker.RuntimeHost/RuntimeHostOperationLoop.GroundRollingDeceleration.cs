using Tracker.Core.Balls;

namespace Tracker.RuntimeHost;

/// <summary>起動時に選択した世界で地上減速度の内部適用を受信準備と既存周期に同期する。</summary>
public sealed partial class RuntimeHostOperationLoop
{
    private readonly bool recordingConfigured;
    private CancellationToken? visionReceiverLifetime;
    private (float Value, TaskCompletionSource<GroundRollingDecelerationApplication?> Completion)? pendingRollingDeceleration;

    /// <summary>待受開始後で、受信の停止要求が届いていないことを示す。</summary>
    internal bool VisionReceiverReady
    {
        get { lock (gate) return visionReceiverLifetime is { IsCancellationRequested: false }; }
    }

    /// <summary>受信ソケット初期化成功後の稼働区間を設定する。終了時は未適用の要求を破棄する。</summary>
    internal void SetVisionReceiverLifetime(CancellationToken? lifetime)
    {
        lock (gate)
        {
            visionReceiverLifetime = lifetime;
            if (lifetime is null && pendingRollingDeceleration is { } pending)
            {
                pendingRollingDeceleration = null;
                pending.Completion.SetResult(null);
            }
        }
    }

    /// <summary>受信準備済み・録画なしの選択世界で地上減速度を設定する。未適用・受付不可は null を返す。</summary>
    internal Task<GroundRollingDecelerationApplication?> RequestGroundRollingDecelerationAsync(float value)
    {
        if (!float.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
        lock (gate)
        {
            if (recordingConfigured || !resolvedOptions.Enabled || !trackerCoordinator.UsesSelectedWorld
                || visionReceiverLifetime is not CancellationToken lifetime || lifetime.IsCancellationRequested || pendingRollingDeceleration is not null)
                return Task.FromResult<GroundRollingDecelerationApplication?>(null);

            var initial = packetBuffer.TryBeforeQueuedDetection(() => trackerCoordinator.TrySetSelectedInitialRollingDeceleration(value, lifetime));
            if (initial is not null) return Task.FromResult(initial);
            if (lifetime.IsCancellationRequested) return Task.FromResult<GroundRollingDecelerationApplication?>(null);

            var completion = new TaskCompletionSource<GroundRollingDecelerationApplication?>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingRollingDeceleration = (value, completion);
            return completion.Task;
        }
    }
}
