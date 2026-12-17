using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Tracker.CaptureReplay;

// CM4 → Crane の受信口だけを比較用に残す。ROS の再配信やシミュレーター → CM4 の採点経路は対象外。
internal static class CraneFeedbackLog
{
    private const uint FirstGroup = 0xe0051464; // 224.5.20.100 + 機体 ID
    private const uint FirstCm4 = 0xc0a81464; // 設計上の実機送信元 192.168.20.100 + 機体 ID（0～10）
    private const int LegacyRelayBase = 50800;
    private readonly record struct Previous(long WireNs, uint Sender, int Port, byte Machine, byte Cycle);

    internal static int Run(string path, string source, string team, TextWriter output)
    {
        var hardware = source == "robot";
        var legacy = source == "sim-legacy";
        var previous = new Previous?[16];
        var count = 0;
        foreach (var packet in Cm4MatchTape.Read(path, IsRoute))
        {
            var id = RobotId(packet.Port);
            var bytes = packet.Data.Span;
            count++;
            if (hardware && (id > 10 || packet.Source != FirstCm4 + id))
                throw Invalid("申告した実機と仕様上の CM4 送信元が一致しません。");
            if (bytes[0] != 0xab || !(bytes[1] == 0xea || (hardware && bytes[1] == 0xeb)))
                throw Invalid("通知の機種が一致しません。");

            // 旧 simulator-cli の固定値 10 が偶然 CRC と一致しても、共通形式の指令応答や床センサー値にしない。
            var matchesLegacy = bytes[1] == 0xea && bytes[2] == 10 && !bytes[60..].ContainsAnyExcept((byte)0);
            if (legacy ? !matchesLegacy : matchesLegacy || bytes[2] != Crc8(bytes[3..]))
                throw Invalid("指定した通知形式または CRC が一致しません。");

            var tx = bytes[legacy ? 14 : 4];
            var prior = previous[id];
            if (prior is { } last && (last.WireNs > packet.WireNs || last.Sender != packet.Source
                || last.Machine != bytes[1] || last.Port != packet.Port))
                throw Invalid("同一 ID の受信時刻が逆転したか、送信元・機種・受信口が変わりました。");

            previous[id] = new(packet.WireNs, packet.Source, packet.Port, bytes[1], tx);
            // 受信の間隔と送信登録の進みを別々に記録する。どちらもセンサー値の更新間隔とは限らない。
            var velocity = legacy ? 52 : 120;
            output.WriteLine(JsonSerializer.Serialize(new
            {
                wireNs = packet.WireNs.ToString(CultureInfo.InvariantCulture),
                sampleNs = (long?)null,
                wireGapNs = packet.WireNs - prior?.WireNs,
                source, sourceBasis = hardware ? "declared+cm4-ip" : "declared",
                sender = new IPAddress(BinaryPrimitives.ReverseEndianness(packet.Source)).ToString(),
                team, robotId = id,
                group = $"224.5.20.{100 + id}", port = packet.Port,
                machine = !hardware ? null : bytes[1] == 0xea ? "Orion" : "Atlas",
                txCycle = tx,
                txAdvance = prior is { } p ? unchecked((byte)(tx - p.Cycle)) : (byte?)null,
                commandEcho = hardware ? bytes[3] : (byte?)null,
                simulationCounter = hardware ? (byte?)null : bytes[3],
                odomSpeedXMps = Finite(bytes[velocity..]),
                odomSpeedYMps = Finite(bytes[(velocity + 4)..]),
                mouseXRaw = hardware ? Finite(bytes[44..]) : null,
                mouseYRaw = hardware ? Finite(bytes[48..]) : null,
                mouseQuality = hardware ? Finite(bytes[52..]) : null,
            }));
        }
        if (count == 0) throw new InvalidDataException("Crane 向けの機体通知がありません。");
        return 0;

        int RobotId(int port) => port - (legacy && port >= LegacyRelayBase ? LegacyRelayBase : Cm4MatchTape.FeedbackBase);

        bool IsRoute(uint destination, int port, int length)
        {
            var id = RobotId(port);
            return length == 128 && id is >= 0 and < 16 && destination == FirstGroup + id;
        }

        InvalidDataException Invalid(string reason) => new($"Crane 向け通知 {count} 件目: {reason}");
    }

    private static float? Finite(ReadOnlySpan<byte> bytes)
    {
        var value = BinaryPrimitives.ReadSingleLittleEndian(bytes);
        return float.IsFinite(value) ? value : null;
    }

    // 共通仕様の CRC-8/ATM。同期・機種・CRC 自身を除く byte 3..127 が対象。
    private static byte Crc8(ReadOnlySpan<byte> payload)
    {
        byte crc = 0;
        foreach (var value in payload)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++)
                crc = unchecked((byte)((crc << 1) ^ ((crc & 0x80) == 0 ? 0 : 7)));
        }
        return crc;
    }
}
