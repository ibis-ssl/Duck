using Tracker.Core;

namespace Tracker.RuntimeHost;

/// <summary>
/// Tracker.RuntimeHost の headless 実行設定。
/// </summary>
public sealed class RuntimeHostOptions
{
    /// <summary>追跡状態の送信契機。起動時に選ぶ。</summary>
    public TrackerPublicationMode PublicationMode { get; init; } = TrackerPublicationMode.Periodic;

    /// <summary>起動時の追跡世界。省略時は従来方式。</summary>
    public TrackerWorldMode TrackingWorld { get; init; } = TrackerWorldMode.Current;

    /// <summary>
    /// RuntimeHost 設定 section 名。
    /// </summary>
    public const string SectionName = "RuntimeHost";

    /// <summary>
    /// 定期配信と設定確認の既定の間隔（ミリ秒）。
    /// </summary>
    public const int DefaultOperationLoopIntervalMilliseconds = 10;

    /// <summary>
    /// 定期配信と設定確認の間隔（ミリ秒）。Vision の取り出しはこの周期を待たない。
    /// </summary>
    public int OperationLoopIntervalMilliseconds { get; init; } = DefaultOperationLoopIntervalMilliseconds;
}

/// <summary>RuntimeHost から公式トラッカーパケットを送信する契機。</summary>
public enum TrackerPublicationMode
{
    /// <summary>受信済みの状態をタイマーの時刻に予測して配信する。</summary>
    Periodic,
    /// <summary>撮影から追跡結果が確定した時点で、そのまま配信する。</summary>
    CameraArrival
}
