using System.Buffers.Binary;

namespace Tracker.CaptureReplay;

// 試合比較用と Crane 向け通知用の pcap は別に読む。同じポートでも宛先と用途が異なる。
internal static class Cm4MatchTape
{
    internal const ushort VisionPort = 10020;
    internal const ushort CommandPort = 12346;
    internal const ushort FeedbackBase = 50100;
    private const uint VisionMulticast = 0xe0051702; // 224.5.23.2

    internal readonly record struct Packet(long WireNs, int Port, ReadOnlyMemory<byte> Data, uint Source);

    internal static IEnumerable<Packet> Read(string path) => Read(path, IsMatchRoute);

    internal static IEnumerable<Packet> Read(string path, Func<uint, int, int, bool> accepts)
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

        var header = new byte[34]; // Ethernet + IPv4。UDP ヘッダーは先頭断片にしかない。
        var pending = new Dictionary<(uint Source, ushort Id), VisionDatagram>();
        var index = 0;
        while (file.Position < file.Length)
        {
            index++;
            var seconds = reader.ReadUInt32();
            var fractionNs = reader.ReadUInt32() * scale;
            var length = reader.ReadUInt32();
            if (fractionNs >= 1_000_000_000 || length is < 35 or > 65549 || length != reader.ReadUInt32())
            {
                throw Invalid("記録時刻か長さが不正です。");
            }
            var wireNs = seconds * 1_000_000_000L + fractionNs;
            file.ReadExactly(header);
            if (Word(12) != 0x0800 || header[14] != 0x45 || header[23] != 17)
            {
                throw Invalid("Ethernet、IPv4（オプションなし）、UDP が必要です。");
            }

            var size = Word(16) - 20;
            var padding = (int)length - header.Length - size;
            if (size <= 0 || padding is < 0 or > 18 || file.Length - file.Position < size + padding)
            {
                throw Invalid("IPv4 の長さと記録の長さが一致しません。");
            }
            var data = new byte[size];
            file.ReadExactly(data);
            if (padding > 0) file.Position += padding;

            var flags = Word(20);
            if ((flags & 0x3fff) != 0)
            {
                // 送信元の名前空間で順に記録した Vision だけを復元する。指令や物理位置の分割は想定しない。
                if (Address(30) != VisionMulticast || (flags & 0xc000) != 0)
                {
                    throw Invalid("撮影の経路外、または不正な IPv4 断片です。");
                }
                var key = (Address(26), Word(18));
                var offset = (flags & 0x1fff) * 8;
                var more = (flags & 0x2000) != 0;
                if (offset == 0)
                {
                    if (pending.Count >= 8)
                    {
                        throw Invalid("撮影 8 件の断片が未完了です。後続断片の取得条件を確認してください。");
                    }
                    if (data.Length < 8 || Port(data) != VisionPort || UdpLength(data) is <= 8 or > 65515
                        || pending.ContainsKey(key))
                    {
                        throw Invalid("撮影の先頭断片が不正または重複しています。");
                    }
                    pending.Add(key, new VisionDatagram(UdpLength(data), wireNs));
                }
                if (!pending.TryGetValue(key, out var vision) || !vision.Append(offset, more, data, wireNs))
                {
                    throw Invalid("撮影の断片の順序、長さまたは時刻が連続していません。");
                }
                if (more) continue;
                pending.Remove(key);
                data = vision.Bytes;
            }
            if (data.Length <= 8 || UdpLength(data) != data.Length || !accepts(Address(30), Port(data), data.Length - 8))
            {
                throw Invalid("UDP の宛先・ポート・長さが指定の記録経路と一致しません。");
            }
            // 分割時にはすべての断片がそろった時刻で受け取る。
            yield return new(wireNs, Port(data), data.AsMemory(8), Address(26));
        }
        if (pending.Count != 0) throw Invalid("末尾までに撮影の全断片がそろいませんでした。");

        InvalidDataException Invalid(string reason) => new($"試合記録 {index} 件目: {reason}");
        ushort Word(int at) => BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(at));
        uint Address(int at) => BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(at));
        static ushort Port(byte[] data) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
        static ushort UdpLength(byte[] data) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
    }

    private sealed class VisionDatagram(int size, long firstNs)
    {
        internal byte[] Bytes { get; } = new byte[size];
        private int filled;
        private readonly long deadlineNs = firstNs + 100_000_000;
        private long lastNs = firstNs;

        internal bool Append(int offset, bool more, byte[] part, long wireNs)
        {
            var end = offset + part.Length;
            if (offset != filled || wireNs < lastNs || wireNs > deadlineNs
                || (more ? end >= Bytes.Length || part.Length % 8 != 0 : end != Bytes.Length))
            {
                return false;
            }
            part.CopyTo(Bytes, offset);
            filled = end;
            lastNs = wireNs;
            return true;
        }
    }

    private static bool IsMatchRoute(uint destination, int port, int size) => port switch
    {
        VisionPort => true,
        CommandPort => size == Cm4VelocitySlot.PacketSize,
        >= FeedbackBase and < FeedbackBase + Cm4VelocitySlot.Robots => size == 128 && destination >> 28 != 0xe,
        _ => false,
    };
}
