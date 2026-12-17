using Microsoft.Extensions.Options;
using Tracker.Core;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// 画面と API からの設定切り替えを同じ入口で受け付け、先行する別経路の要求を守ります。
/// </summary>
/// <param name="options">登録されたプロファイルと既定の上書き値です。</param>
/// <param name="coordinator">受け付けた切り替え要求を渡す先です。</param>
/// <param name="snapshots">画面に表示した設定の世代を照合するための現在値です。</param>
public sealed class TrackerProfileRequestService(
    IOptions<TrackerOptions> options,
    TrackerCoordinator coordinator,
    TrackedSnapshotStore snapshots)
{
    private readonly Lock admission = new();
    private int activeApiRequests;
    private bool screenRequestActive;

    /// <summary>
    /// API からの設定切り替えを要求します。画面の切り替え中は待たずに偽を返します。
    /// </summary>
    /// <param name="profileName">切り替える登録済みプロファイルの名前。</param>
    /// <param name="requestedAt">要求の時刻。指定しない場合は現在のUTC時刻を使います。</param>
    /// <param name="runtimeOverrides">今回の上書き値。指定しない場合は設定にある上書き値を使います。</param>
    /// <returns>要求を受け付けた場合は真、画面の切り替えが先行している場合は偽。</returns>
    /// <exception cref="InvalidOperationException">対象のプロファイルが登録されていないか、追跡方式が未対応の場合。</exception>
    public bool RequestProfileSwitch(
        string profileName,
        DateTimeOffset? requestedAt = null,
        TrackerRuntimeOverrides? runtimeOverrides = null)
        => TrySwitch(profileName, null, requestedAt, runtimeOverrides);

    /// <summary>描画時点の設定がまだ有効な場合だけ画面の選択を受け付けます。</summary>
    internal bool RequestScreenProfileSwitch(string profileName, long displayedGeneration)
        => TrySwitch(profileName, displayedGeneration, null, null);

    private bool TrySwitch(
        string profileName,
        long? displayedGeneration,
        DateTimeOffset? requestedAt,
        TrackerRuntimeOverrides? runtimeOverrides)
    {
        // 受付だけを直列化する。追跡処理のロックを待たせると、競合した後着も順に適用されてしまう。
        lock (admission)
        {
            if (screenRequestActive)
                return false;

            if (displayedGeneration is long generation)
            {
                if (activeApiRequests != 0 || snapshots.GetSnapshot().ProfileGeneration != generation)
                    return false;
                screenRequestActive = true;
            }
            else
            {
                // API 同士の順序付けは従来どおり Coordinator に任せる。
                activeApiRequests++;
            }
        }

        try
        {
            var resolved = TrackerConfigurationResolver.Resolve(options.Value, profileName, runtimeOverrides);
            coordinator.RequestProfileSwitch(
                resolved,
                requestedAt ?? DateTimeOffset.UtcNow,
                runtimeOverrides ?? options.Value.RuntimeOverrides);
            return true;
        }
        finally
        {
            lock (admission)
            {
                if (displayedGeneration.HasValue)
                    screenRequestActive = false;
                else
                    activeApiRequests--;
            }
        }
    }
}
