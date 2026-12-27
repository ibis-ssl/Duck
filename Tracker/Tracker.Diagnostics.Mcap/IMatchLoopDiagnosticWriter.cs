namespace Tracker.Diagnostics.Mcap;

/// <summary>認証済み試合ループ記録の writer 内照合キー。</summary>
/// <param name="RunId">起動時に割り当てられた試合 ID。</param>
/// <param name="LoopName">判断するループの名前。</param>
/// <param name="Iteration">同じループ内の 1 始まりの周回番号。</param>
public readonly record struct MatchLoopRecordId(string RunId, string LoopName, long Iteration);

/// <summary>型付き記録の同期書き込みまたは既受理 ID の照合結果。</summary>
public enum MatchLoopRecordWriteResult
{
    /// <summary>新しい記録を MCAP に書き込みました。</summary>
    Written,
    /// <summary>同じ ID と本文は既に受理済みです。</summary>
    Duplicate,
    /// <summary>同じ ID が別の本文で受理済みです。</summary>
    Conflict,
    /// <summary>新しい ID を受理すると台帳の上限を超えます。</summary>
    CapacityExceeded,
    /// <summary>書き込みを完了できなかったか、入力が不正です。</summary>
    Failed,
}

/// <summary>既存 RuntimeHost MCAP へ型付き match loop 記録を書き込む境界。</summary>
public interface IMatchLoopDiagnosticWriter
{
    /// <summary>この writer 起動世代だけに属する一意な照合値。</summary>
    string WriterGeneration { get; }

    /// <summary>記録 ID を持たない型付き診断を、観測時刻付きで MCAP に書き込みます。</summary>
    /// <param name="payload">型付き診断の UTF-8 JSON 本文。</param>
    /// <param name="observedAtUtc">MCAP の観測時刻に使う元の UTC 時刻。</param>
    /// <returns>MCAP への書き込みを完了できた場合は true。</returns>
    bool TryWriteMatchLoopDiagnostic(ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc);

    /// <summary>同じ書き込み世代内で、同じ ID と本文の周回を一度だけ MCAP に書き込みます。</summary>
    /// <param name="recordId">試合・ループ・周回を識別するキー。</param>
    /// <param name="payload">照合・記録する UTF-8 JSON 本文。</param>
    /// <param name="observedAtUtc">MCAP の観測時刻に使う元の UTC 時刻。</param>
    /// <returns>初回の書き込み、既受理、内容の競合、容量不足、または失敗の区別。</returns>
    MatchLoopRecordWriteResult TryWriteMatchLoopRecord(MatchLoopRecordId recordId,
        ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc);

    /// <summary>この書き込み世代で受理済みの周回の照合値を返します。</summary>
    /// <param name="recordId">書き込み済みかを調べる周回のキー。</param>
    /// <param name="payloadSha256">受理された本文の SHA-256。見つからない場合は空文字列。</param>
    /// <returns>受理済みの記録が見つかれば true。</returns>
    bool TryGetMatchLoopRecordReceipt(MatchLoopRecordId recordId, out string payloadSha256);
}
