using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracker.Core;

namespace Tracker.RuntimeHost;

/// <summary>設定済みの場合だけ、RuntimeHost の稼働境界に合わせて録画を開始・確定する。</summary>
internal sealed class RuntimeMatchRecordingHostedService(
    IOptions<RuntimeMatchRecordingOptions> options,
    TrackerRuntimeResolvedOptions resolvedOptions,
    RuntimeMatchRecordingSession session,
    TimeProvider timeProvider,
    RuntimeHostOperationLoop operationLoop,
    ILogger<RuntimeMatchRecordingHostedService> logger) : IHostedService
{
    /// <summary>受信admissionと追跡登録の制御境界で録画を開始する。</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var directoryPath = options.Value.DirectoryPath;
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            session.RunAtAdmissionBoundary(() => operationLoop.RunRecordingBoundary(() =>
            {
                while (operationLoop.ProcessLatestPacket())
                {
                }

                operationLoop.FlushSelectedRecordingResets();
                // Preserve the startup disable policy, including when options have since reloaded.
                if (resolvedOptions.Enabled)
                {
                    session.Start(directoryPath, operationLoop.AppliedOptions, timeProvider.GetUtcNow(),
                        operationLoop.LastAppliedGeometry, operationLoop.SelectedWorldGeneration, operationLoop.SelectedReceiveGeneration,
                        operationLoop.SelectedProcessOriginTimestamp);
                }
            }));
        }

        return Task.CompletedTask;
    }

    /// <summary>admission内の入力登録を終了し、録画を確定する。</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            session.RunAtAdmissionBoundary(() => operationLoop.RunRecordingBoundary(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (session.IsRecording && operationLoop.ProcessLatestPacket())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                cancellationToken.ThrowIfCancellationRequested();
                operationLoop.FlushSelectedRecordingResets();
                if (!session.DeferCompletion)
                {
                    session.Complete(timeProvider.GetUtcNow());
                }
            }));
        }
        catch (Exception exception)
        {
            session.Dispose();
            logger.LogError(exception, "Could not drain all admitted RuntimeHost packets; the match recording was not published.");
        }

        return Task.CompletedTask;
    }
}
