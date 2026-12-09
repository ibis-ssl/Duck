namespace Duck.Testing.AppHost;

/// <summary>ホストの異常停止を終了コードへ伝える状態を管理します。</summary>
internal static class AppHostTerminationState
{
    private static readonly AppHostExitStatus Status = new();

    public static int ExitCode => Status.ExitCode;
    public static void Reset() => Status.Reset();
    public static void MarkFailed() => Status.MarkFailed();
    public static void MarkPenaltyEvidencePending(TimeSpan shutdownBudget) => Status.MarkPenaltyEvidencePending(shutdownBudget);
    public static void ObserveShutdownDeadline(CancellationToken cancellationToken) => Status.ObserveShutdownDeadline(cancellationToken);
    public static void MarkPenaltyEvidenceSaved() => Status.MarkPenaltyEvidenceSaved();
}

internal sealed class AppHostExitStatus(TimeProvider? timeProvider = null)
{
    private const int Failed = 1;
    private const int PenaltyEvidencePending = 2;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private int flags;
    private PenaltySaveWindow? penaltySaveWindow;
    private ShutdownDeadline? shutdownDeadline;

    private sealed record ShutdownDeadline(CancellationToken Token);
    private sealed record PenaltySaveWindow(long Started, TimeSpan Budget);

    public int ExitCode => Volatile.Read(ref flags) == 0 ? 0 : 1;
    public void Reset()
    {
        Volatile.Write(ref shutdownDeadline, null);
        Volatile.Write(ref penaltySaveWindow, null);
        Volatile.Write(ref flags, 0);
    }
    public void MarkFailed() => Interlocked.Or(ref flags, Failed);

    // Start the evidence budget before requesting shutdown, including earlier lifecycle callbacks.
    public void MarkPenaltyEvidencePending(TimeSpan shutdownBudget)
    {
        Volatile.Write(ref penaltySaveWindow, new PenaltySaveWindow(clock.GetTimestamp(), shutdownBudget));
        Interlocked.Or(ref flags, PenaltyEvidencePending);
    }

    public void ObserveShutdownDeadline(CancellationToken cancellationToken)
    {
        if (cancellationToken.CanBeCanceled)
            Interlocked.CompareExchange(ref shutdownDeadline, new ShutdownDeadline(cancellationToken), null);
    }

    // Completing a late write during Compose cleanup cannot turn a failed stop into a success.
    public void MarkPenaltyEvidenceSaved()
    {
        var window = Volatile.Read(ref penaltySaveWindow);
        if (Volatile.Read(ref shutdownDeadline)?.Token.IsCancellationRequested == true ||
            (window is not null && window.Budget != Timeout.InfiniteTimeSpan && clock.GetElapsedTime(window.Started) >= window.Budget))
            MarkFailed();
        Interlocked.And(ref flags, ~PenaltyEvidencePending);
    }
}
