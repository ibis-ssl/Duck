using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Google.Protobuf;

namespace SslGameLog;

/// <summary>IBIS の帰還ログ v1 の1件。受信時刻は元の Unix ナノ秒。</summary>
/// <param name="ReceiverTimestampNs">録画口での受信時刻。</param>
/// <param name="FormatId">帰還ペイロードの形式識別子。</param>
/// <param name="FormatMajor">形式のメジャー版。不明なら null。</param>
/// <param name="FormatMinor">形式のマイナー版。不明なら null。</param>
/// <param name="SourceId">録画内の入力元識別子。</param>
/// <param name="TeamColor">確定したチーム色。不明なら null。</param>
/// <param name="RobotNumber">機体番号。不明なら null。</param>
/// <param name="Payload">形式識別子に対応するペイロードの原文。</param>
public sealed record SslFeedbackRecord(
    long ReceiverTimestampNs, string FormatId, uint? FormatMajor, uint? FormatMinor,
    string SourceId, uint? TeamColor, uint? RobotNumber, byte[] Payload)
{
    /// <summary>変換済み ROS 帰還を復号する。欠けた計測値は補間しない。</summary>
    /// <param name="feedback">復号結果。形式不一致・不正な入力では null。</param>
    /// <returns>既知の形式を復号できた場合は true。</returns>
    public bool TryReadRosFeedback(out RosFeedbackRecord? feedback)
    {
        feedback = null;
        if (FormatId != "ros2.crane.robot_feedback.json" || FormatMajor != 1 || FormatMinor is null)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(Payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("bag", out var bag) || bag.ValueKind != JsonValueKind.String
                || !ReadNs(root, "received_ns", out var received)
                || !ReadNs(root, "log_ns", out var logged)
                || !root.TryGetProperty("robot_id", out var number) || !number.TryGetUInt32(out var id)
                || (RobotNumber is not null && RobotNumber != id)
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || (received == 0 ? logged : received) != ReceiverTimestampNs)
                return false;

            feedback = new RosFeedbackRecord(bag.GetString()!, logged, received, TeamColor, id, data.Clone());
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool ReadNs(JsonElement root, string name, out long ns)
    {
        ns = 0;
        return root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out ns)
            && ns >= 0;
    }
}

/// <summary>ROS bag から収録した帰還値。元の計測値、受信時刻と記録時刻を保持する。</summary>
/// <param name="BagName">元の ROS bag 名。</param>
/// <param name="LogTimestampNs">ROS bag に記録された時刻。</param>
/// <param name="ReceivedTimestampNs">Crane の帰還受信時刻。記録されていなければ 0。</param>
/// <param name="TeamColor">チーム色。未確定の場合は null。</param>
/// <param name="RobotNumber">機体番号。</param>
/// <param name="Data">変換した ROS 帰還値の全項目。</param>
public sealed record RosFeedbackRecord(string BagName, long LogTimestampNs, long ReceivedTimestampNs,
    uint? TeamColor, uint RobotNumber, JsonElement Data)
{
    /// <summary>オドメトリの速度の大きさ。2軸とも有効な値の場合だけ返す（m/s）。</summary>
    public double? OdomSpeedMps
    {
        get
        {
            if (!Data.TryGetProperty("odom_speed", out var speed) || speed.ValueKind != JsonValueKind.Array
                || speed.GetArrayLength() != 2
                || speed[0].ValueKind != JsonValueKind.Number || speed[1].ValueKind != JsonValueKind.Number
                || !speed[0].TryGetDouble(out var x) || !speed[1].TryGetDouble(out var y)
                || !double.IsFinite(x) || !double.IsFinite(y))
                return null;
            return double.Hypot(x, y);
        }
    }
}

/// <summary>読み取り可能なレコード、または読み飛ばした理由。</summary>
/// <param name="Record">復号可能な帰還レコード。</param>
/// <param name="SkipReason">読み飛ばした場合の理由。</param>
public sealed record SslFeedbackLogEntry(SslFeedbackRecord? Record, string? SkipReason);

/// <summary>IBISFBLG v1 のフレームを逐次読み取る。</summary>
public static class SslFeedbackLogReader
{
    private const int MaxRecordLength = 16 * 1024 * 1024;

    /// <summary>終端まで読み取る。不完全なフレームやヘッダはエラーとし、未知の種別・復号不能な本文だけを読み飛ばす。</summary>
    /// <param name="source">読み取り可能なストリーム。呼び出し側が破棄する。</param>
    /// <returns>記録順の帰還または読み飛ばし理由。</returns>
    public static IEnumerable<SslFeedbackLogEntry> ReadEntries(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var header = new byte[12];
        source.ReadExactly(header);
        if (!header.AsSpan(0, 8).SequenceEqual("IBISFBLG"u8)
            || BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)) != 1)
            throw new InvalidDataException("Expected IBISFBLG format version 1.");

        var lengthBytes = new byte[4];
        while (true)
        {
            var kind = source.ReadByte();
            if (kind < 0) throw new EndOfStreamException("Missing feedback log end marker.");
            source.ReadExactly(lengthBytes);
            var length = BinaryPrimitives.ReadUInt32BigEndian(lengthBytes);
            if (kind == 0x7f)
            {
                if (length != 0 || source.ReadByte() != -1)
                    throw new InvalidDataException("Invalid feedback log end marker.");
                yield break;
            }
            if (kind != 1 || length > MaxRecordLength)
            {
                var buffer = new byte[8192];
                var remaining = length;
                while (remaining > 0)
                {
                    int size = (int)Math.Min(remaining, (uint)buffer.Length);
                    source.ReadExactly(buffer.AsSpan(0, size));
                    remaining -= (uint)size;
                }
                yield return new(null, kind != 1 ? "unknown-record-kind" : "record-too-large");
                continue;
            }

            var bytes = new byte[(int)length];
            source.ReadExactly(bytes);

            var record = Decode(bytes);
            yield return record is null ? new(null, "invalid-feedback-record") : new(record, null);
        }
    }

    private static SslFeedbackRecord? Decode(byte[] bytes)
    {
        if (bytes.Length < 8) return null;
        var time = BinaryPrimitives.ReadInt64BigEndian(bytes);
        if (time < 0) return null;
        try
        {
            var input = new CodedInputStream(bytes, 8, bytes.Length - 8);
            string? ns = null, format = null, source = null;
            uint? version = null, major = null, minor = null, team = null, robot = null;
            byte[]? payload = null;
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                switch (tag)
                {
                    case 10: ns = input.ReadString(); break;
                    case 16: version = input.ReadUInt32(); break;
                    case 26: format = input.ReadString(); break;
                    case 32: major = input.ReadUInt32(); break;
                    case 40: minor = input.ReadUInt32(); break;
                    case 50: source = input.ReadString(); break;
                    case 56: team = input.ReadUInt32(); break;
                    case 64: robot = input.ReadUInt32(); break;
                    case 82: payload = input.ReadBytes().ToByteArray(); break;
                    default: input.SkipLastField(); break;
                }
            }

            if (ns != "ibis-ssl.matchlog.feedback" || version != 1 || string.IsNullOrEmpty(format)
                || string.IsNullOrEmpty(source) || payload is null || (major is null) != (minor is null))
                return null;
            return new(time, format, major, minor, source, team is 1 or 2 ? team : null, robot, payload);
        }
        catch (InvalidProtocolBufferException) { return null; }
    }
}
