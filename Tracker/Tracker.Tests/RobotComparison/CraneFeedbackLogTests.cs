using System.Buffers.Binary;
using System.Text.Json;
using Tracker.CaptureReplay;

namespace Tracker.Tests;

/// <summary>Crane 向け通知の時刻・機体・由来と、採点経路との分離を比較コマンドで確かめる。</summary>
public sealed class CraneFeedbackLogTests
{
    /// <summary>同じ指令を受けた複数台の送信周期を分け、折り返し・同じ番号・欠番を区別する。</summary>
    [Fact]
    public void PacketTimeAndCycleAreIndependentOfEchoAndOtherRobots()
    {
        var first = new Packet(Common(255, 245));
        var other = Common(0, 156);
        other[1] = 0xeb;
        var result = Run("robot", first, new(other, 50110, 110, 5, Sender: 110),
            new(Common(0, 156), Ns: 8_000_001), new(Common(0, 156), Ns: 9_000_001),
            new(Common(2, 8), Ns: 24_000_001));

        Assert.True(result.Code == 0, result.Error);
        var rows = result.Rows;
        Assert.Equal(5, rows.Length);
        var a = rows[0];
        Assert.Equal("1700000000000000001", a.GetProperty("wireNs").GetString());
        Assert.Equal(JsonValueKind.Null, a.GetProperty("sampleNs").ValueKind);
        Assert.Equal("robot", a.GetProperty("source").GetString());
        Assert.Equal("declared+cm4-ip", a.GetProperty("sourceBasis").GetString());
        Assert.Equal("192.168.20.100", a.GetProperty("sender").GetString());
        Assert.Equal("B", a.GetProperty("team").GetString());
        Assert.Equal("Orion", a.GetProperty("machine").GetString());
        Assert.Equal(0, a.GetProperty("robotId").GetInt32());
        Assert.Equal(255, a.GetProperty("txCycle").GetInt32());
        Assert.Equal(37, a.GetProperty("commandEcho").GetInt32());
        Assert.Equal(JsonValueKind.Null, a.GetProperty("simulationCounter").ValueKind);
        Assert.Equal(1.5, a.GetProperty("odomSpeedXMps").GetDouble());
        Assert.Equal(-2.25, a.GetProperty("odomSpeedYMps").GetDouble());
        Assert.Equal(0.125, a.GetProperty("mouseXRaw").GetDouble());
        Assert.Equal(-0.75, a.GetProperty("mouseYRaw").GetDouble());
        Assert.Equal(43, a.GetProperty("mouseQuality").GetDouble());
        Assert.Equal("Atlas", rows[1].GetProperty("machine").GetString());
        Assert.Equal(10, rows[1].GetProperty("robotId").GetInt32());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("txAdvance").ValueKind);
        Assert.Equal(8_000_000, rows[2].GetProperty("wireGapNs").GetInt64());
        Assert.Equal(1, rows[2].GetProperty("txAdvance").GetInt32());
        Assert.Equal(0, rows[3].GetProperty("txAdvance").GetInt32());
        Assert.Equal(2, rows[4].GetProperty("txAdvance").GetInt32());
    }

    /// <summary>旧シミュレーターの速度は旧配置から読み、実機の指令到達や床センサー値とは扱わない。</summary>
    [Theory]
    [InlineData(50104)]
    [InlineData(50804)]
    public void LegacyRelayIsNotRobotEvidence(int port)
    {
        var result = Run("sim-legacy", new Packet(Legacy(), port, 104, Sender: 2));
        Assert.True(result.Code == 0, result.Error);
        var row = Assert.Single(result.Rows);
        Assert.Equal("sim-legacy", row.GetProperty("source").GetString());
        Assert.Equal("declared", row.GetProperty("sourceBasis").GetString());
        Assert.Equal("192.168.20.2", row.GetProperty("sender").GetString());
        Assert.Equal("224.5.20.104", row.GetProperty("group").GetString());
        Assert.Equal(4, row.GetProperty("robotId").GetInt32());
        Assert.Equal(9, row.GetProperty("txCycle").GetInt32());
        Assert.Equal(11, row.GetProperty("simulationCounter").GetInt32());
        Assert.Equal(0.625, row.GetProperty("odomSpeedXMps").GetDouble());
        Assert.Equal(-1, row.GetProperty("odomSpeedYMps").GetDouble());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("commandEcho").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("mouseQuality").ValueKind);
    }

    /// <summary>共通形式でもシミュレーターは指令に応答せず、取得できない速度を停止に置き換えない。</summary>
    [Fact]
    public void CommonSimulationPreservesUnavailableAxis()
    {
        var result = Run("sim-common", new Packet(Common(42, 167), Sender: 2));
        Assert.True(result.Code == 0, result.Error);
        var row = Assert.Single(result.Rows);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("commandEcho").ValueKind);
        Assert.Equal(37, row.GetProperty("simulationCounter").GetInt32());
        Assert.Equal(1.5, row.GetProperty("odomSpeedXMps").GetDouble());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("odomSpeedYMps").ValueKind);
    }

    /// <summary>同一の共通形式でも CM4 の規定送信元と機体番号を照合できなければ実機の応答にしない。</summary>
    [Fact]
    public void DeclaredRobotRequiresMatchingCm4Address()
    {
        var simulated = new Packet(Common(0, 156), Sender: 2);
        Assert.Equal(0, Run("sim-common", simulated).Code);
        Assert.Equal(2, Run("robot", simulated).Code);
        Assert.Equal(2, Run("robot", simulated with { Sender = 101 }).Code);
        Assert.Equal(2, Run("robot", simulated with { Sender = 111, Last = 111, Port = 50111 }).Code);
    }

    /// <summary>旧シミュレーターの固定バイトが偶然 CRC に一致しても、実機の床センサー値にはしない。</summary>
    [Fact]
    public void LegacyFrameWithMatchingCrcCannotBecomeHardwareEvidence()
    {
        var data = Legacy();
        data[3] = data[14] = 112;
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(8), 24);
        data.AsSpan(29, 7).Fill(25);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(40), 200);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(44), 0.125f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(48), -0.75f);
        var packet = new Packet(data);
        Assert.Equal(2, Run("robot", packet).Code);
        Assert.Equal(2, Run("sim-common", packet).Code);
        var row = Assert.Single(Run("sim-legacy", packet).Rows);
        Assert.Equal(0.625, row.GetProperty("odomSpeedXMps").GetDouble());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("commandEcho").ValueKind);
    }

    /// <summary>採点用のユニキャストと、同じポートの Crane 向け通知を相互に混ぜない。</summary>
    [Fact]
    public void MulticastAndScoreStreamsAreNotInterchangeable()
    {
        Assert.Equal(2, Run("sim-legacy", new Packet(Legacy(), Unicast: true)).Code);
        var result = Run("match", new Packet(Legacy()));
        Assert.Equal(2, result.Code);
        Assert.Contains("記録経路", result.Error);
    }

    /// <summary>宛先の不一致、破損、経路の交代、時刻の逆転、出所未指定を成功としない。</summary>
    [Fact]
    public void InvalidOrAmbiguousCaptureDoesNotPass()
    {
        var p = new Packet(Common(0, 156));
        var badSync = Common(0, 156);
        badSync[1] = 0xef;
        Assert.Equal(2, Run("robot", p with { Last = 101 }).Code);
        Assert.Equal(2, Run("robot", p with { Port = 50800 }).Code);
        Assert.Equal(2, Run("robot", new Packet(Common(0, 157))).Code);
        Assert.Equal(2, Run("robot", new Packet(badSync)).Code);
        Assert.Equal(2, Run("robot", new Packet(new byte[127])).Code);
        Assert.Equal(2, Run("robot", p, p with { Sender = 2 }).Code);
        Assert.Equal(2, Run("robot", p, p with { Ns = 0 }).Code);
        Assert.Equal(2, Run("sim-legacy", p).Code);
        Assert.Equal(2, Run("robot", new Packet(Legacy())).Code);
        Assert.Equal(2, Run("robot").Code);
        Assert.Equal(2, Run("auto", p).Code);
    }

    // CRC は byte 3..127 の多項式を x^8 倍し、0x107 で割った剰余を固定した。
    private static byte[] Common(byte cycle, byte crc)
    {
        var data = new byte[128];
        (data[0], data[1], data[2], data[3], data[4]) = (0xab, 0xea, crc, 37, cycle);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(44), 0.125f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(48), -0.75f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(52), 43);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(120), 1.5f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(124), -2.25f);
        if (cycle == 42) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(124), 0x7fc00000);
        return data;
    }

    private static byte[] Legacy()
    {
        var data = new byte[128];
        (data[0], data[1], data[2], data[3], data[14]) = (0xab, 0xea, 10, 11, 9);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(52), 0.625f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(56), -1);
        return data;
    }

    private sealed record Packet(byte[] Data, int Port = 50100, byte Last = 100, int Ns = 1, byte Sender = 100, bool Unicast = false);

    private static (int Code, JsonElement[] Rows, string Error) Run(string source, params Packet[] packets)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(0xa1b23c4d);
                writer.Write((ushort)2);
                writer.Write((ushort)4);
                writer.Write(0L);
                writer.Write(65535);
                writer.Write(1);
                foreach (var p in packets)
                {
                    var header = new byte[42];
                    (header[12], header[14], header[23], header[29]) = (8, 0x45, 17, p.Sender);
                    (header[26], header[27], header[28]) = (192, 168, 20);
                    (header[30], header[31], header[32], header[33]) = (p.Unicast ? (byte)10 : (byte)224, 5, 20, p.Last);
                    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(16), (ushort)(28 + p.Data.Length));
                    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(36), (ushort)p.Port);
                    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(38), (ushort)(8 + p.Data.Length));
                    writer.Write(1_700_000_000);
                    writer.Write(p.Ns);
                    writer.Write(header.Length + p.Data.Length);
                    writer.Write(header.Length + p.Data.Length);
                    writer.Write(header);
                    writer.Write(p.Data);
                }
            }
            using var output = new StringWriter();
            using var errors = new StringWriter();
            var code = RobotComparisonCommand.Run(source == "match" ? [path, "--cm4-match", "--own-team", "Y"]
                : [path, "--crane-feedback", source, "--own-team", "B"], output, errors);
            var rows = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            return (code, rows, errors.ToString());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
