namespace Tracker.Diagnostics.Mcap;

/// <summary>Use the host's fatal service outcome when deciding whether to publish a match recording.</summary>
public static class RecordingMcapHostFailure
{
    /// <summary>Return whether a fatal service failure was recorded before shutdown completed.</summary>
    public static bool WasFatal(McapHostExecutionFailure status) => status.FirstFailure is not null;
}
