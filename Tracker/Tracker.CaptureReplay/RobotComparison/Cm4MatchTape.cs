using System.Buffers.Binary;

namespace Tracker.CaptureReplay;

// 単発の Linux 試合で採った 3 経路専用。tcpdump -i eth0 -s 0 -w （Ethernet / IPv4 / UDP）。
internal static class Cm4MatchTape
{
    internal const ushort VisionPort = 10020;
    internal const ushort CommandPort = 12346;
    internal const ushort FeedbackBase = 50100;

    internal readonly record struct Packet(long WireNs, int Port, byte[] Data);

    internal static IEnumerable<Packet> Read(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        var scale = reader.ReadUInt32() switch
        {
            0xa1b2c3d4 => 1000L,
            0xa1b23c4d => 1L,
            _ => throw new InvalidDataException("試合記録はリトルエンディアンの pcap で指定してください。"),
        };
        if (reader.ReadUInt16() != 2 || reader.ReadUInt16() != 4 || file.Length > 1024L * 1024 * 1024)
        {
            throw new InvalidDataException("試合記録の形式または容量が範囲外です。");
        }
        file.Position = 20;
        if (reader.ReadUInt32() != 1)
        {
            throw new InvalidDataException("Ethernet の試合記録が必要です。");
        }

        var header = new byte[42];
        while (file.Position < file.Length)
        {
            var seconds = reader.ReadUInt32();
            var fractionNs = reader.ReadUInt32() * scale;
            var length = reader.ReadUInt32();
            if (fractionNs >= 1_000_000_000 || length < 42 || length > 65549 || length != reader.ReadUInt32())
            {
                throw new InvalidDataException("データグラムの記録時刻か長さが不正です。");
            }
            file.ReadExactly(header);
            var port = Word(36);
            var payload = Word(38) - 8;
            if (Word(12) != 0x0800 || header[14] != 0x45 || header[23] != 17 || (Word(20) & 0x3fff) != 0
                || payload <= 0 || Word(16) != 28 + payload || 42 + payload > length
                || !ExpectedSize(port, payload))
            {
                throw new InvalidDataException("指定のシミュレーターの3経路以外、または不完全な記録です。");
            }
            var body = new byte[payload];
            file.ReadExactly(body);
            var padding = checked((int)length) - header.Length - body.Length;
            if (padding > 0)
            {
                if (padding > 18 || file.Length - file.Position < padding)
                {
                    throw new InvalidDataException("試合記録の末尾が不正です。");
                }
                file.Position += padding;
            }
            yield return new(seconds * 1_000_000_000L + fractionNs, port, body);
        }

        ushort Word(int at) => BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(at));
    }

    private static bool ExpectedSize(int port, int size) => port switch
    {
        VisionPort => true,
        CommandPort => size == Cm4VelocitySlot.PacketSize,
        >= FeedbackBase and < FeedbackBase + Cm4VelocitySlot.Robots => size == 128,
        _ => false,
    };
}
