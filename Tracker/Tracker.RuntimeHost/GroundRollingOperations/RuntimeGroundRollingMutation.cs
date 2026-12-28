using Tracker.Core.Balls;

namespace Tracker.RuntimeHost;

/// <summary>受付時の実効値と編集世代。受信区間が変わった要求は引き継がない。</summary>
/// <param name="Value">現在の実効減速度（m/s²）。</param>
/// <param name="Generation">世界リセットとは別の、実効変更の世代。</param>
/// <param name="ReadyLifetime">書込前に確認した受信区間。受付不可なら null。</param>
/// <param name="Continuity">受信区間を変更するたびに新しく発行する識別子。</param>
internal readonly record struct GroundRollingMutationState(
    float Value, long Generation, CancellationToken? ReadyLifetime, Guid Continuity);

/// <summary>追跡処理で得た適用結果と、同じ同期境界で確定した実効状態。</summary>
/// <param name="Application">実際のモデルが返した設定結果。未適用なら null。</param>
/// <param name="Value">結果確定時の実効減速度（m/s²）。</param>
/// <param name="Generation">結果確定時の実効変更の世代。</param>
/// <param name="Stopped">受信停止または受信区間の変更により適用しなかったか。</param>
internal readonly record struct GroundRollingMutationResult(
    GroundRollingDecelerationApplication? Application, float Value, long Generation, bool Stopped);

/// <summary>復元の根拠照合を周期処理の外で行い、未確認または取消済みの値を公開させない。</summary>
internal sealed class GroundRollingRestorationApproval(Action revalidate)
{
    private readonly CancellationTokenSource revoked = new();
    private Task? periodicCheck;

    /// <summary>この復元について一度でも照合不能になれば適用の確定点まで取消を伝える。</summary>
    internal CancellationToken Revoked => revoked.Token;

    /// <summary>保存障害を検出した復元を再有効化しない。</summary>
    internal void Revoke() => revoked.Cancel();

    /// <summary>最初の待機周期で非同期照合を開始し、照合完了または取消時に適用の成否を判定可能にする。</summary>
    internal bool IsReadyForPeriodic()
    {
        if (Revoked.IsCancellationRequested) return true;
        periodicCheck ??= Task.Run(revalidate);
        if (!periodicCheck.IsCompleted) return false;
        if (!periodicCheck.IsCompletedSuccessfully)
        {
            _ = periodicCheck.Exception;
            Revoke();
        }
        return true;
    }
}
