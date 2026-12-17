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
    /// 受信がない間も設定の変更を確認する既定の間隔（ミリ秒）。
    /// </summary>
    public const int DefaultOperationLoopIntervalMilliseconds = 16;

    /// <summary>
    /// 設定の変更を確認する間隔（ミリ秒）。Vision の取り出しはこの周期を待たない。
    /// </summary>
    public int OperationLoopIntervalMilliseconds { get; init; } = DefaultOperationLoopIntervalMilliseconds;
}
