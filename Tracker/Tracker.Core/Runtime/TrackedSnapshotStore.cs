namespace Tracker.Core;

/// <summary>
/// tracker coordinator が更新し、read-side が読み取る最新 snapshot と publish 統計を thread-safe に保持する。
/// </summary>
public sealed class TrackedSnapshotStore
{
    private readonly object gate = new();
    private TrackerFrame? latestFrame;
    private DateTimeOffset? receivedAt;
    private string activeProfileName;
    private long profileGeneration;
    private long publishSuccessCount;
    private long publishFailureCount;
    private uint? latestPublishedFrameNumber;
    private DateTimeOffset? lastPublishedAt;
    private PublishedTrackerOutput? latestSelectedOutput;

    /// <summary>
    /// 初期 active profile 名を指定して snapshot store を作成する。
    /// </summary>
    public TrackedSnapshotStore(string initialActiveProfileName = "default")
    {
        activeProfileName = string.IsNullOrWhiteSpace(initialActiveProfileName)
            ? "default"
            : initialActiveProfileName;
    }

    /// <summary>
    /// 現在保持している latest frame、active profile、publish 統計の一貫した snapshot を返す。
    /// </summary>
    public TrackedSnapshot GetSnapshot()
    {
        lock (gate)
        {
            return new TrackedSnapshot(
                latestFrame,
                receivedAt,
                activeProfileName,
                publishSuccessCount,
                publishFailureCount)
            {
                ProfileGeneration = profileGeneration,
                LatestPublishedFrameNumber = latestPublishedFrameNumber,
                LastPublishedAt = lastPublishedAt,
                LatestSelectedOutput = latestSelectedOutput,
            };
        }
    }

    /// <summary>
    /// 最新 committed frame と受信時刻を保存し、frame metadata の profile 名を active profile として反映する。
    /// </summary>
    public void UpdateLatestFrame(TrackerFrame frame, DateTimeOffset frameReceivedAt)
    {
        lock (gate)
        {
            latestFrame = frame;
            receivedAt = frameReceivedAt;
            activeProfileName = frame.Metadata.ProfileName ?? activeProfileName;
        }
    }

    /// <summary>
    /// profile 名と publish 統計を維持したまま、最新の確定・送信フレーム情報を消去する。
    /// </summary>
    public void ClearLatestFrame()
    {
        lock (gate)
        {
            latestFrame = null;
            receivedAt = null;
            latestPublishedFrameNumber = null;
            lastPublishedAt = null;
        }
    }

    /// <summary>
    /// active profile を切り替え、旧 profile の latest frame を read-side へ残さないように消去する。
    /// </summary>
    public void SwitchActiveProfile(string profileName)
    {
        lock (gate)
        {
            activeProfileName = profileName;
            profileGeneration++;
            latestFrame = null;
            receivedAt = null;
            latestPublishedFrameNumber = null;
            lastPublishedAt = null;
        }
    }

    /// <summary>
    /// latest frame を保持したまま active profile 名だけを更新する。
    /// </summary>
    public void SetActiveProfileName(string profileName)
    {
        lock (gate)
        {
            activeProfileName = profileName;
        }
    }

    /// <summary>
    /// UDP を無効にした場合など、送信のない publisher 呼出しの正常完了を従来のカウンターだけに記録する。
    /// </summary>
    public void RecordPublishSuccess()
    {
        lock (gate)
        {
            publishSuccessCount++;
        }
    }

    /// <summary>
    /// publisher 呼出しの正常完了回数を 1 増やし、実際に送信したフレームを記録する。
    /// </summary>
    /// <param name="frameNumber">公式パケットのフレーム番号。</param>
    /// <param name="publishedAt">送信に成功した時刻。</param>
    public void RecordPublishSuccess(uint frameNumber, DateTimeOffset publishedAt)
    {
        lock (gate)
        {
            publishSuccessCount++;
            latestPublishedFrameNumber = frameNumber;
            lastPublishedAt = publishedAt;
        }
    }

    /// <summary>選択世界の周期結果を確定し、旧観測frameを混在させない。</summary>
    internal void UpdateSelectedOutput(PublishedTrackerOutput? output, DateTimeOffset receivedAtUtc, DateTimeOffset? sentAtUtc = null)
    {
        lock (gate)
        {
            latestSelectedOutput = output;
            latestFrame = null;
            receivedAt = output?.Payload is null ? null : receivedAtUtc;
            latestPublishedFrameNumber = output?.Outcome == SelectedPublicationOutcome.Sent ? output.FrameNumber : null;
            lastPublishedAt = sentAtUtc;
            if (output?.Outcome == SelectedPublicationOutcome.Sent) publishSuccessCount++;
            if (output?.Outcome == SelectedPublicationOutcome.SendFailed) publishFailureCount++;
        }
    }

    /// <summary>tracker packet publish 失敗回数を 1 増やす。</summary>
    public void RecordPublishFailure()
    {
        lock (gate)
        {
            publishFailureCount++;
        }
    }
}
