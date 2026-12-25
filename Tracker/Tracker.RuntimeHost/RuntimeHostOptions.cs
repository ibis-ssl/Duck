namespace Tracker.RuntimeHost;

/// <summary>
/// Tracker.RuntimeHost の headless 実行設定。
/// </summary>
public sealed class RuntimeHostOptions
{
    /// <summary>
    /// RuntimeHost 設定 section 名。
    /// </summary>
    public const string SectionName = "RuntimeHost";

    /// <summary>
    /// 定期配信と設定確認の既定の間隔（ミリ秒）。
    /// </summary>
    public const int DefaultOperationLoopIntervalMilliseconds = 10;

    /// <summary>
    /// 定期配信と設定確認の間隔（ミリ秒）。Vision は受信順に保持し、この周期で追跡する。
    /// </summary>
    public int OperationLoopIntervalMilliseconds { get; init; } = DefaultOperationLoopIntervalMilliseconds;
}
