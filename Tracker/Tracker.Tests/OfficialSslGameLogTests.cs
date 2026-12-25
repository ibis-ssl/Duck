using System.Buffers.Binary;
using System.IO.Compression;
using SslGameLog;
using Tracker.CaptureReplay;
using Xunit;

namespace Tracker.Tests;

public sealed class OfficialSslGameLogTests
{
    /// <summary>圧縮の有無にかかわらず、生Visionだけが受信順で再計算入力になることを確認する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaptureReplayAdmitsOnlyVisionRecords(bool compressed)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.log" + (compressed ? ".gz" : ""));
        try
        {
            using (var file = File.Create(path))
            using (var gzip = compressed ? new GZipStream(file, CompressionMode.Compress) : null)
            {
                var sink = (Stream?)gzip ?? file;
                sink.Write("SSL_LOG_FILE"u8);
                sink.Write([0, 0, 0, 1]);
                WriteRecord(sink, 1_000, 5, [7]);
                WriteRecord(sink, 4_300, 4, [8, 1]);
                WriteRecord(sink, 4_200, 4, [8, 2]);
                WriteRecord(sink, 0, 6, []);
            }

            var result = VisionPacketCaptureReader.ReadRecords(path).ToArray();
            Assert.Equal(2, result.Length);
            Assert.Equal(4_300, result[0].ReceiverTimestampNs);
            Assert.Equal(4_200, result[1].ReceiverTimestampNs);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(43), result[0].ReceivedAt);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(42), result[1].ReceivedAt);
            Assert.Equal(new byte[] { 8, 1 }, result[0].Payload);
            Assert.Equal(new byte[] { 8, 2 }, result[1].Payload);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>途中で切れた除外種別のペイロードも、正常な終端として扱わないことを確認する。</summary>
    [Fact]
    public void TruncatedIgnoredRecordIsRejected()
    {
        using var source = new MemoryStream();
        source.Write("SSL_LOG_FILE"u8);
        source.Write([0, 0, 0, 1]);
        WriteRecord(source, 0, 5, [1, 2]);
        source.SetLength(source.Length - 1);
        source.Position = 0;

        Assert.Throws<EndOfStreamException>(() =>
            SslGameLogReader.ReadVisionRecords(source, false).ToArray());
        Assert.True(source.CanRead);
    }

    /// <summary>未対応バージョンを検出し、入力として拒否することを確認する。</summary>
    [Fact]
    public void UnsupportedVersionIsRejected()
    {
        using var source = new MemoryStream([.. "SSL_LOG_FILE"u8, 0, 0, 0, 2]);
        Assert.Throws<InvalidDataException>(() => SslGameLogReader.ReadVisionRecords(source, false).ToArray());
    }

    private static void WriteRecord(Stream output, long time, int type, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(header, time);
        BinaryPrimitives.WriteInt32BigEndian(header[8..], type);
        BinaryPrimitives.WriteInt32BigEndian(header[12..], payload.Length);
        output.Write(header);
        output.Write(payload);
    }
}
