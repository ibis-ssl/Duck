using Microsoft.Extensions.Options;

namespace Tracker.RuntimeHost;

/// <summary>
/// 受信がない間も設定変更を確認するための待機を抽象化する。
/// </summary>
public interface IRuntimeHostTickSource
{
    /// <summary>
    /// 次の設定確認まで待機する。
    /// </summary>
    ValueTask<bool> WaitForNextTickAsync(CancellationToken cancellationToken);
}

/// <summary>
/// `RuntimeHost:OperationLoopIntervalMilliseconds` から作成した周期 timer。
/// </summary>
public sealed class RuntimeHostPeriodicTickSource : IRuntimeHostTickSource, IDisposable
{
    private readonly PeriodicTimer timer;

    /// <summary>
    /// RuntimeHost の設定確認の周期からタイマーを作成する。
    /// </summary>
    public RuntimeHostPeriodicTickSource(IOptions<RuntimeHostOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        Interval = TimeSpan.FromMilliseconds(options.Value.OperationLoopIntervalMilliseconds);
        timer = new PeriodicTimer(Interval);
    }

    /// <summary>
    /// 設定の確認周期。
    /// </summary>
    public TimeSpan Interval { get; }

    /// <summary>
    /// 次の周期 tick まで待機する。
    /// </summary>
    public ValueTask<bool> WaitForNextTickAsync(CancellationToken cancellationToken)
    {
        return timer.WaitForNextTickAsync(cancellationToken);
    }

    /// <summary>
    /// 内部 timer を破棄する。
    /// </summary>
    public void Dispose()
    {
        timer.Dispose();
    }
}
