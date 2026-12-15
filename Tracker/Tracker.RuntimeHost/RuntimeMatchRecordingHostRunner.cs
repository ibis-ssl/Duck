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
                if (!recording.Publish(pending))
                {
                    PreserveIncomplete(null, pending?.Writer);
                }
            }
            else
            {
                PreserveIncomplete(recording.DetachForIncompletePreservation(), pending?.Writer);
            }
        }
        catch
        {
            PreserveIncomplete(recording.DetachForIncompletePreservation(), pending?.Writer);
            throw;
        }
        finally
        {
            recording.Discard(pending);
        }
    }

    private static void PreserveIncomplete(
        Tracker.Diagnostics.Mcap.RecordingMcapWriter? sessionWriter,
        Tracker.Diagnostics.Mcap.RecordingMcapWriter? pendingWriter)
    {
        var writer = pendingWriter ?? sessionWriter;
        if (writer is null)
        {
            return;
        }

        try
        {
            var snapshot = writer.PreserveAsIncomplete();
            Console.Error.WriteLine(
                $"Retained structurally validated interrupted RuntimeHost recording {snapshot.Manifest.RecordingId} as .mcap.incomplete; raw packets: {snapshot.RawPackets.Count}.");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Could not publish interrupted RuntimeHost recording; the original .mcap.partial is preserved: {exception.Message}");
        }
    }
}
