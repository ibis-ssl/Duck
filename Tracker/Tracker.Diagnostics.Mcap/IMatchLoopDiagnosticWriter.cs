namespace Tracker.Diagnostics.Mcap;

/// <summary>認証済み試合ループ記録の writer 内照合キー。</summary>
public readonly record struct MatchLoopRecordId(string RunId, string LoopName, long Iteration);

/// <summary>型付き記録の同期書き込みまたは既受理 ID の照合結果。</summary>
public enum MatchLoopRecordWriteResult
{
    Written,
    Duplicate,
    Conflict,
    CapacityExceeded,
    Failed,
}

/// <summary>既存 RuntimeHost MCAP へ型付き match loop 記録を書き込む境界。</summary>
public interface IMatchLoopDiagnosticWriter
{
    /// <summary>この writer 起動世代だけに属する一意な照合値。</summary>
    string WriterGeneration { get; }

    /// <summary>観測時刻を logTime として、JSON event を専用 channel へ書き込む。</summary>
    bool TryWriteMatchLoopDiagnostic(ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc);

    /// <summary>同一 writer 世代内で記録 ID とバイト列を照合して、初回だけ同期書き込みする。</summary>
    MatchLoopRecordWriteResult TryWriteMatchLoopRecord(MatchLoopRecordId recordId,
        ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc);

    /// <summary>この writer 起動世代が受理した ID の payload SHA-256 を返す。</summary>
    bool TryGetMatchLoopRecordReceipt(MatchLoopRecordId recordId, out string payloadSha256);
}
