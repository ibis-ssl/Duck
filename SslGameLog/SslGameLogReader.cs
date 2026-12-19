using System.Buffers.Binary;
using System.IO.Compression;

namespace SslGameLog;

/// <summary>SSL公式ゲームログの1レコード。</summary>
/// <param name="ReceiverTimestampNs">受信時刻のUnixナノ秒。</param>
/// <param name="MessageType">ログ形式で定義されるメッセージ種別。</param>
/// <param name="Payload">記録された元のペイロード。</param>
public sealed record SslGameLogRecord(long ReceiverTimestampNs, int MessageType, byte[] Payload);

/// <summary>SSL公式ゲームログ形式バージョン1をファイル順に読み取る。</summary>
public static class SslGameLogReader
{
    /// <summary>SSL-Visionの検出・フィールド形状を載せるラッパーパケットの種別。</summary>
    public const int Vision2014 = 4;

    private const int MaxPayloadBytes = 16 * 1024 * 1024;

    /// <summary>指定した種別のレコードを、元の受信時刻とともに逐次読み取る。</summary>
    /// <param name="source">公式ゲームログを含む読み取り可能なストリーム。呼び出し側が破棄する。</param>
    /// <param name="gzipCompressed">ストリームがgzip圧縮されている場合は真。</param>
    /// <param name="messageType">取得する種別。未指定の場合はすべて返す。</param>
    /// <returns>ファイル順のレコード。列挙終了後も元のストリームは開いたまま。</returns>
    /// <exception cref="ArgumentNullException">ストリームが指定されていない。</exception>
    /// <exception cref="InvalidDataException">形式やバージョン、長さが不正。</exception>
    /// <exception cref="EndOfStreamException">ヘッダーやレコードが途中で終わる。</exception>
    public static IEnumerable<SslGameLogRecord> ReadRecords(
        Stream source, bool gzipCompressed, int? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var gzip = gzipCompressed ? new GZipStream(source, CompressionMode.Decompress, leaveOpen: true) : null;
        var input = (Stream?)gzip ?? source;
        var header = new byte[16];
        input.ReadExactly(header);
        if (!header.AsSpan(0, 12).SequenceEqual("SSL_LOG_FILE"u8)
            || BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12)) != 1)
        {
            throw new InvalidDataException("Expected SSL_LOG_FILE format version 1.");
        }

        var skip = messageType.HasValue ? new byte[8192] : [];
        int firstByte;
        while ((firstByte = input.ReadByte()) >= 0)
        {
            header[0] = (byte)firstByte;
            input.ReadExactly(header.AsSpan(1));
            var time = BinaryPrimitives.ReadInt64BigEndian(header);
            var type = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12));
            if (length < 0 || (length > MaxPayloadBytes && (messageType is null || type == messageType)))
            {
                throw new InvalidDataException($"SSL game-log record length {length} is invalid.");
            }

            if (messageType is int selected && type != selected)
            {
                while (length > 0)
                {
                    var count = Math.Min(skip.Length, length);
                    input.ReadExactly(skip.AsSpan(0, count));
                    length -= count;
                }
                continue;
            }

            var payload = new byte[length];
            input.ReadExactly(payload);
            yield return new SslGameLogRecord(time, type, payload);
        }
    }
}
