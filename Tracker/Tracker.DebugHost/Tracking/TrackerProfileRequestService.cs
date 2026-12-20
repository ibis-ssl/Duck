using Microsoft.Extensions.Options;
using Tracker.Core;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// 画面と API からの設定切り替えを同じ入口で受け付け、先行する別経路の要求を守ります。
/// </summary>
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
            coordinator.RequestProfileSwitch(resolved, requestedAt ?? DateTimeOffset.UtcNow, runtimeOverrides);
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
