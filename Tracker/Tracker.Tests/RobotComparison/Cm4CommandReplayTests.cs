using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Tracker.CaptureReplay;

namespace Tracker.Tests;

/// <summary>CM4 の位置制御を通した指令を実際の compare-robots コマンドへ渡す。</summary>
public sealed class Cm4CommandReplayTests
{
    private const long Origin = 1_700_000_000_000_000_000;
    private const int Offset = 2 * 65;
    private const string Header = "case\teffective_ns\tteam\tpayload_base64";
    private readonly byte[] datagram = Packet();

    /// <summary>実際の位置制御で作った青 2 番の指令が、適用時刻以降の予測だけを変える。</summary>
    [Fact]
    public void PinnedControllerOutputChangesTheVelocityInTheCommandDirection()
    {
        Assert.Equal("D49CF094B4B057C43FDA32A23CCE18410422D693E106E95D89224D121E6493B6",
            Convert.ToHexString(SHA256.HashData(datagram)));
        var original = Run();
        var controlled = Run(Row(160));
        Assert.Equal(original.TakeWhile(BeforeEffect), controlled.TakeWhile(BeforeEffect));
        static bool BeforeEffect(string row) => long.Parse(row.Split('\t')[3], CultureInfo.InvariantCulture) <= Origin + 160_000_000;
        var parts = AtCapture(controlled, 176);
        var vx = double.Parse(parts[10], CultureInfo.InvariantCulture);
        var vy = double.Parse(parts[11], CultureInfo.InvariantCulture);
        Assert.InRange(vx, 34, 36);
        Assert.InRange(vy, 46, 48);
        Assert.Equal(0.927, Math.Atan2(vy, vx), 5);
        Assert.Equal(original.Select(r => r.Split('\t')[2]), controlled.Select(r => r.Split('\t')[2]));
    }

    /// <summary>CM4 が負の X 軸に沿った速度を量子化しても、±π 付近の指令を失わない。</summary>
    /// <param name="milliradians">パケット上の角度（ミリラジアン）。</param>
    [Theory]
    [InlineData(-3142)]
    [InlineData(3142)]
    public void QuantizedHalfTurnStillPointsBackwards(int milliradians)
    {
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(Offset + 27), (ushort)(32767 + milliradians));
        var parts = AtCapture(Run(Row(160)), 176);
        Assert.True(double.Parse(parts[10], CultureInfo.InvariantCulture) < -55);
        Assert.InRange(Math.Abs(double.Parse(parts[11], CultureInfo.InvariantCulture)), 0, 0.03);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(Offset + 27), 32767 + 3143);
        Assert.Equal(Run(), Run(Row(160)));
    }

    /// <summary>再送で有効時間を延長せず、非常停止は直前の指令を打ち切って惰性走行にする。</summary>
    [Fact]
    public void DuplicateCounterAndCoastingAreNotNewVelocityTargets()
    {
        var first = Row(160);
        var normal = Run(first);
        Assert.Equal(normal, Run(first + "\n" + Row(170)));
        datagram[Offset + 2]++;
        datagram[Offset + 23] |= 8;
        var coast = Run(first + "\n" + Row(164));
        var vx = double.Parse(AtCapture(coast, 176)[10], CultureInfo.InvariantCulture);
        Assert.InRange(vx, 0.01, 10);
    }

    /// <summary>機体番号、色、位置、鮮度、指令の種類が合わない入力を速度として使わない。</summary>
    [Fact]
    public void UnusableCommandDoesNotAffectTheVisionTrace()
    {
        var original = Run();
        Assert.Equal(original, Run(Row(160, "Y")));
        Assert.Equal(original, Run(Row(160), ownTeam: "Y"));
        Assert.Equal(original, Run(Row(10_000)));
        foreach (var (offset, value) in new (int, byte)[]
        {
            (0, 1), (3, 0), (21, 2), (23, 0), (23, 9), (24, 4), (25, 0), (27, 0),
        })
        {
            var current = datagram[Offset + offset];
            datagram[Offset + offset] = value;
            Assert.Equal(original, Run(Row(160)));
            datagram[Offset + offset] = current;
        }
    }

    /// <summary>異なるケース、破損、時刻の逆転は指令なしの成功結果に置き換えない。</summary>
    [Fact]
    public void BrokenAlignmentOrDataReturnsAnError()
    {
        Run(Row(160).Replace("A\t", "B\t"), expectedCode: 2);
        Run(Row(160)[..^4], expectedCode: 2);
        Run(Row(160) + "\n" + Row(159), expectedCode: 2);
        Run(Row(10_000) + "\n" + Row(9999), expectedCode: 2);
        Run(Row(160), ownTeam: "?", expectedCode: 2);
    }

    /// <summary>指令に含まれる加速度上限と速度上限を発進時の予測へ反映する。</summary>
    [Fact]
    public void PacketLimitsBoundTheFirstStep()
    {
        var unrestricted = Speed();
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(Offset + 13), 32767 + 2000);
        Assert.Equal(unrestricted / 2, Speed(), 4);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(Offset + 15), 32767 + 8);
        Assert.InRange(Speed(), 0, 8);

        double Speed()
        {
            var parts = AtCapture(Run(Row(160)), 176);
            return double.Hypot(double.Parse(parts[10], CultureInfo.InvariantCulture),
                double.Parse(parts[11], CultureInfo.InvariantCulture));
        }
    }

    // 行番号ではなく、指令から 16 ms 後に実際に採用された撮影の出力を比較する。
    private static string[] AtCapture(string[] rows, int ms) => rows.Select(row => row.Split('\t'))
        .Single(values => long.Parse(values[2], CultureInfo.InvariantCulture) == Origin + ms * 1_000_000L);

    private string Row(int ms, string team = "B") =>
        $"A\t{Origin + ms * 1_000_000L}\t{team}\t{Convert.ToBase64String(datagram)}";

    private static byte[] Packet()
    {
        // Orion_CM4 d7a2e07 の computePositionControl → buildSlot。入力と再現手順は #300 のレポート参照。
        var packet = new byte[715];
        for (var i = 0; i < 11; i++)
        {
            packet[i * 65] = 255;
        }
        Convert.FromBase64String("AgAJf/9//3//f/8AAI+fhK9//wAAAAABA4Svg54AAAAAgleDH3//AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")
            .CopyTo(packet, Offset);
        return packet;
    }

    private static string[] Run(string? rows = null, string ownTeam = "B", int expectedCode = 0)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var vision = Path.Combine(directory.FullName, "vision.tsv");
            var commands = Path.Combine(directory.FullName, "commands.tsv");
            File.WriteAllLines(vision, Enumerable.Range(1, 30).Select(index =>
            {
                var time = Origin + (index - 1) * 16_000_000L;
                return $"A\t{index}\t{time}\t{time}\t0\tB\t2\t0\t0\t0";
            }).Prepend("case\tstep\tsource_ns\tquery_ns\tcamera\tteam\tid\tx_mm\ty_mm\tangle_rad"));
            File.WriteAllText(commands, Header + "\n" + rows);
            using var output = new StringWriter();
            using var errors = new StringWriter();
            string[] options = rows is null ? [] : ["--cm4-commands", commands, "--own-team", ownTeam];
            var code = CaptureReplayCommand.Run(
                ["compare-robots", vision, "--parts", "runtime", "--parameters", "sim", .. options], output, errors);
            Assert.True(code == expectedCode, errors.ToString());
            return output.ToString().Split(Environment.NewLine).Where(r => r.Contains("\tout\t") || r.Contains("\tabsent\t")).ToArray();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
