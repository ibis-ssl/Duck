using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Tracker.Diagnostics.Mcap;

namespace Tracker.RuntimeHost;

/// <summary>
/// Vision の受信と設定の確認を直列に処理する。
/// </summary>
internal sealed class RuntimeHostLifecycleService : BackgroundService
{
    private readonly RuntimeVisionPacketBuffer packetBuffer;
    private readonly IRuntimeHostTickSource tickSource;
    private readonly RuntimeHostOperationLoop operationLoop;
    private readonly ILogger<RuntimeHostLifecycleService> logger;
    private readonly McapHostExecutionFailure executionFailure;

    /// <summary>
    /// Vision の受信先、設定の確認周期、追跡処理と障害の記録先を受け取る。
    /// </summary>
    public RuntimeHostLifecycleService(
        RuntimeVisionPacketBuffer packetBuffer,
        IRuntimeHostTickSource tickSource,
        RuntimeHostOperationLoop operationLoop,
        ILogger<RuntimeHostLifecycleService> logger,
        McapHostExecutionFailure executionFailure)
    {
        this.packetBuffer = packetBuffer;
        this.tickSource = tickSource;
        this.operationLoop = operationLoop;
        this.logger = logger;
        this.executionFailure = executionFailure;
    }

    /// <summary>
    /// 受信待ちを開始し、ホストの停止時に待ちを解除する。
    /// </summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        executionFailure.RunServiceAsync(RunAsync, stoppingToken);

    /// <summary>受信通知と定期通知を待ち、選択世界では定期通知でのみ世界を確定する。</summary>
    private async Task RunAsync(CancellationToken stoppingToken)
    {
        using var waits = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var packet = packetBuffer.WaitForPacketAsync(waits.Token).AsTask();
        var settings = tickSource.WaitForNextTickAsync(waits.Token).AsTask();
        var pendingInput = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // 負けた待機を作り直すと、次の受信通知を未使用の待機が奪ってしまう。
                await Task.WhenAny(packet, settings);
                stoppingToken.ThrowIfCancellationRequested();
                var tick = settings.IsCompleted;
                if (tick)
                {
                    if (!await settings)
                    {
                        break;
                    }

                    settings = tickSource.WaitForNextTickAsync(waits.Token).AsTask();
                }

                var received = packet.IsCompleted;
                if (received)
                {
                    await packet;
                    pendingInput = true;
                }

                try
                {
                    if (pendingInput && !packetBuffer.SelectedWorld)
                    {
                        // 設定の反映で取り出し前に失敗したら、次の通知か設定確認で残った入力を再試行する。
                        operationLoop.ProcessLatestPacket();
                        pendingInput = false;
                    }
                    else
                    {
                        operationLoop.RefreshSettings();
                        pendingInput = false;
                    }
                    if (tick) operationLoop.PublishPeriodic();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "RuntimeHost tracker operation loop failed.");
                }
                finally
                {
                    if (received)
                    {
                        packet = packetBuffer.WaitForPacketAsync(waits.Token).AsTask();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            waits.Cancel();
        }
    }
}
