namespace Tracker.Core;

/// <summary>要求元が設定変更の受付時に発行し、追跡側が適用・置換・破棄時に返す予約です。</summary>
public interface ITrackerProfileSwitchPermit : IDisposable
{
    /// <summary>追跡エンジンに設定を渡す直前にも変更を許可できるかを取得します。</summary>
    bool CanApply { get; }

    /// <summary>反映を始めた要求が、すべての設定の同期を完了したかを記録します。</summary>
    void RecordApplicationResult(bool completed);
}
