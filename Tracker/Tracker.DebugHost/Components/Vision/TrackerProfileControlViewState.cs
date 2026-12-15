using Tracker.Core;
using Tracker.DebugHost.Tracking;

namespace Tracker.DebugHost.Components.Vision;

public sealed record TrackerProfileControlViewState(
    string ActiveProfileName,
    IReadOnlyList<TrackerProfileOptionViewState> Profiles)
{
    public bool CanSwitch => Profiles.Count > 1;

    public static TrackerProfileControlViewState FromOptions(TrackerOptions options, TrackedSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(snapshot);

        var activeProfileName = string.IsNullOrWhiteSpace(snapshot.ActiveProfileName)
            ? options.ActiveProfileName
            : snapshot.ActiveProfileName;

        var profiles = options.Profiles.Keys
            .Select(name => new TrackerProfileOptionViewState(
                name,
                string.Equals(name, activeProfileName, StringComparison.OrdinalIgnoreCase),
                snapshot.ProfileGeneration))
            .ToList();

        if (!profiles.Any(profile => profile.IsActive))
        {
            profiles.Add(new TrackerProfileOptionViewState(activeProfileName, true, snapshot.ProfileGeneration));
        }

        return new TrackerProfileControlViewState(activeProfileName, profiles);
    }
}

/// <summary>画面の選択肢と、そのボタンを描画したときの適用済み世代です。</summary>
/// <param name="Name">登録済みの設定名です。</param>
/// <param name="IsActive">現在適用されている設定かを示します。</param>
/// <param name="ProfileGeneration">クリック時ではなく描画時に読み取った世代です。</param>
public sealed record TrackerProfileOptionViewState(
    string Name,
    bool IsActive,
    long ProfileGeneration);
