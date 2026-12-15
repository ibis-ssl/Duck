using Tracker.Core;
using Tracker.DebugHost.Tracking;

namespace Tracker.DebugHost.Components.Vision;

/// <summary>追跡画面に表示する適用済みの設定名と選択肢をまとめます。</summary>
/// <param name="ActiveProfileName">現在適用されている設定の名前です。</param>
/// <param name="Profiles">同じ時点の設定から作った選択肢です。</param>
public sealed record TrackerProfileControlViewState(
    string ActiveProfileName,
    IReadOnlyList<TrackerProfileOptionViewState> Profiles)
{
    /// <summary>現在の設定以外にも選べる設定があるかを示します。</summary>
    public bool CanSwitch => Profiles.Count > 1;

    /// <summary>表示する設定名と各ボタンの世代を同じスナップショットから取得します。</summary>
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
