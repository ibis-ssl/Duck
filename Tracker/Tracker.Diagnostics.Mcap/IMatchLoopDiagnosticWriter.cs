namespace Tracker.Diagnostics.Mcap;

/// <summary>既存 RuntimeHost MCAP へ型付き match loop 記録を書き込む境界。</summary>
public interface IMatchLoopDiagnosticWriter
{
    /// <summary>観測時刻を logTime として、JSON event を専用 channel へ書き込む。</summary>
    bool TryWriteMatchLoopDiagnostic(ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc);
}
