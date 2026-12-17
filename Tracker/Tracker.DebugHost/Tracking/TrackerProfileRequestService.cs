using Microsoft.Extensions.Options;
using Tracker.Core;

namespace Tracker.DebugHost.Tracking;

/// <summary>
/// UI などの外部要求を受け取り、tracker profile switch 要求として coordinator へ渡す service。
/// </summary>
public sealed class TrackerProfileRequestService(
    IOptions<TrackerOptions> options,
    TrackerCoordinator coordinator)
{
    /// <summary>
    /// 指定 profile と任意の runtime override を解決し、tracker coordinator へ profile switch を要求する。
    /// </summary>
    /// <param name="profileName">切り替える登録済みプロファイルの名前。</param>
    /// <param name="requestedAt">要求の時刻。指定しない場合は現在のUTC時刻を使います。</param>
    /// <param name="runtimeOverrides">今回の上書き値。指定しない場合は設定にある上書き値を使います。</param>
    /// <exception cref="InvalidOperationException">対象のプロファイルが登録されていないか、追跡方式が未対応の場合。</exception>
    public void RequestProfileSwitch(
        string profileName,
        DateTimeOffset? requestedAt = null,
        TrackerRuntimeOverrides? runtimeOverrides = null)
    {
        var resolved = TrackerConfigurationResolver.Resolve(options.Value, profileName, runtimeOverrides);
        coordinator.RequestProfileSwitch(
            resolved,
            requestedAt ?? DateTimeOffset.UtcNow,
            runtimeOverrides ?? options.Value.RuntimeOverrides);
    }
}
