using Tracker.Core;

namespace Tracker.DebugHost.Tracking;

/// <summary>設定変更を受け付けられる場合だけ、その要求に対応する予約を取得します。</summary>
public interface ITrackerProfileSwitchAdmission
{
    /// <summary>拒否時は null、受け付けた場合は処理中の操作を保護する予約を返します。</summary>
    /// <returns>受け付けた設定変更の予約。録画中など、受け付けられない場合は <see langword="null"/>。</returns>
    ITrackerProfileSwitchPermit? TryReserveProfileChange();
}
