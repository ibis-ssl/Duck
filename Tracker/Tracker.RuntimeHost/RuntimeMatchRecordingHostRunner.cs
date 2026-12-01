using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Tracker.Diagnostics.Mcap;

namespace Tracker.RuntimeHost;

/// <summary>Publish a match recording only after its owning host has shut down successfully.</summary>
internal static class RuntimeMatchRecordingHostRunner
{
    public static async Task RunAsync(IHost host)
    {
        var services = host.Services;
        if (string.IsNullOrWhiteSpace(services.GetRequiredService<IOptions<RuntimeMatchRecordingOptions>>().Value.DirectoryPath))
        {
            await host.RunAsync();
            return;
        }

        var recording = services.GetRequiredService<RuntimeMatchRecordingSession>();
        var clock = services.GetRequiredService<TimeProvider>();
        var failure = services.GetRequiredService<McapHostExecutionFailure>();
        RuntimeMatchRecordingSession.PendingCompletion? pending = null;
        try
        {
            try
            {
                recording.DeferCompletion = true;
                await host.StartAsync();
                await host.WaitForShutdownAsync();
                pending = recording.DetachPendingCompletion(clock.GetUtcNow());
            }
            finally
            {
                if (host is IAsyncDisposable asyncHost)
                {
                    await asyncHost.DisposeAsync();
                }
                else
                {
                    host.Dispose();
                }
            }

            if (!RecordingMcapHostFailure.WasFatal(failure))
            {
                recording.Publish(pending);
            }
        }
        finally
        {
            recording.Discard(pending);
        }
    }
}
