namespace Tracker.Core;

/// <summary>
/// runtime と read-side が参照する tracker の最新 frame、active profile、publish 統計の snapshot。
/// </summary>
/// <param name="LatestFrame">最後に committed された tracker frame。未受信または reset 後は null。</param>
/// <param name="ReceivedAt">最新 frame を受信した時刻。frame がない場合は null。</param>
/// <param name="ActiveProfileName">現在 UI と publisher に反映済みの tracker profile 名。</param>
/// <param name="PublishSuccessCount">publisher 呼出しの正常完了回数。UDP 無効時の正常完了を含む。</param>
/// <param name="PublishFailureCount">tracker packet publish 失敗回数。</param>
public sealed record TrackedSnapshot(
    TrackerFrame? LatestFrame,
    DateTimeOffset? ReceivedAt,
    string ActiveProfileName,
    long PublishSuccessCount,
    long PublishFailureCount)
{
    /// <summary>同じ設定名に戻った場合も、画面表示後の切り替えを識別する適用済み世代です。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long ProfileGeneration { get; init; }

    /// <summary>最後に送信に成功した公式 Tracker パケットのフレーム番号。</summary>
    public uint? LatestPublishedFrameNumber { get; init; }

    /// <summary>最後に Tracker パケットの送信に成功した時刻。</summary>
    public DateTimeOffset? LastPublishedAt { get; init; }

    /// <summary>選択世界の最新周期公開状態。通常世界のframeとは別の値。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public PublishedTrackerOutput? LatestSelectedOutput { get; init; }
}
