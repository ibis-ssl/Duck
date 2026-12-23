using System.Buffers.Binary;
using XY = System.Numerics.Vector2;
using Tracker.CaptureReplay;

namespace Tracker.Tests;

/// <summary>シミュレーターからの位置通知で、記録形式によらず同じ発進を採点できることを確認する。</summary>
public sealed class SimulatorReferenceTests
{
    private const long FirstNs = 1_000_000_000;
    private const long StepNs = 8_000_000;

    /// <summary>発進前後の9通知から得る17点の物理位置と1回の発進区間を両形式で照合する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothFormatsScoreTheSameSingleDeparture(bool common)
    {
        var reference = new SimulatorReference();
        for (var i = 0; i < 9; i++) reference.Add(FirstNs + i * StepNs, Packet(common, i));
        Assert.Equal(9, reference.Count);
        Assert.Equal(0, reference.Breaks);
        var positions = new XY[17];
        Assert.True(reference.Fill(FirstNs, positions));
        for (var i = 0; i < positions.Length; i++)
        {
            Assert.InRange(Math.Abs(positions[i].X - (1250 + 2 * Math.Max(0, i - 8))), 0f, 0.001f);
            Assert.Equal(-2500f, positions[i].Y);
        }
        Assert.Equal(new SimulatorReference.Onset(FirstNs + 4 * StepNs, FirstNs + 5 * StepNs),
            Assert.Single(reference.FindOnsets()));
    }

    /// <summary>発進する瞬間の通知が欠けた場合は両形式とも穴を補間せず、発進を数えない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingPacketCannotCreateAScoredDeparture(bool common)
    {
        var reference = new SimulatorReference();
        for (var i = 0; i < 9; i++)
            if (i != 5) reference.Add(FirstNs + i * StepNs, Packet(common, i));
        Assert.Equal(8, reference.Count);
        Assert.Equal(1, reference.Breaks);
        Assert.False(reference.Fill(FirstNs, new XY[17]));
        Assert.Empty(reference.FindOnsets());
        Assert.True(reference.Fill(FirstNs + 6 * StepNs, new XY[2]));
    }

    /// <summary>旧形式の固定値も共通形式の検査値も10になる標本で、誤った位置欄を選ばない。</summary>
    [Theory]
    [InlineData(false, 52, 10)]
    [InlineData(true, 102, 177)]
    public void ChecksumTenDoesNotSelectTheWrongPosition(bool common, int counter, int nextCheck)
    {
        var reference = new SimulatorReference();
        for (var i = 0; i < 2; i++)
        {
            var data = Packet(common, 0);
            data[3] = data[common ? 4 : 14] = (byte)(counter + i);
            data[2] = i == 0 ? (byte)10 : (byte)nextCheck;
            reference.Add(FirstNs + i * StepNs, data);
        }
        var positions = new XY[2];
        Assert.True(reference.Fill(FirstNs, positions));
        Assert.All(positions, p => Assert.Equal(new XY(1250, -2500), p));
    }

    /// <summary>検査値・同期・長さ・座標・時刻が不正な通知や途中の形式交代では採点点数を増やさない。</summary>
    [Fact]
    public void InvalidOrMixedPacketsAreNotPositions()
    {
        var reference = new SimulatorReference();
        var good = Packet(true, 0);
        reference.Add(FirstNs, good);
        byte[] Changed(int index, byte value)
        {
            var packet = (byte[])good.Clone();
            packet[index] = value;
            return packet;
        }

        var nan = Changed(2, 118); // NaN に対応する正しい CRC
        BinaryPrimitives.WriteUInt32LittleEndian(nan.AsSpan(112), 0x7fc00000);
        var infinity = Changed(2, 44);
        BinaryPrimitives.WriteUInt32LittleEndian(infinity.AsSpan(116), 0x7f800000);
        byte[][] invalid = [good[..127], [.. good, 0], Changed(0, 0), Changed(1, 0xeb),
            Changed(2, 10), Changed(112, 1), nan, infinity, Packet(false, 1)];
        foreach (var data in invalid)
            Assert.Throws<InvalidDataException>(() => reference.Add(FirstNs + StepNs, data));
        Assert.Throws<InvalidDataException>(() => reference.Add(FirstNs, good));
        Assert.Equal(1, reference.Count);
        reference.Add(FirstNs + StepNs, Packet(true, 1));
        Assert.Equal(0, reference.Breaks);
    }

    // ibis-ssl/framework c7a7f7d9 の ibisBuildFeedbackPacket が出した先頭通知と以後8件のCRC。
    // 同じ関数で期待値を計算し直さない。実機の記録は含まない。
    private static byte[] Packet(bool common, int index)
    {
        var data = common
            ? Convert.FromHexString("abea9600000000000000000000e12ee541010100000000000000c04100191919"
                + "0000484300000000000000000000000000000000000000000000000019191919"
                + "0000000000000000000000000000000000000000000000000000000000000000"
                + "000000007fff7fff7fff7fff000000000000a03f000020c00000000000000000")
            : Convert.FromHexString("abea0a00e12ee5410000c0410101000000000000000000000000000000191919"
                + "1919191900000000000048430000a03f000020c0000000000000000000000000"
                + new string('0', 128));
        ReadOnlySpan<byte> checks = [150, 45, 231, 92, 116, 84, 123, 84, 3];
        if (common) data[2] = checks[index];
        data[3] = data[common ? 4 : 14] = (byte)index;
        var offset = common ? 112 : 44;
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(offset), 1.25f + Math.Max(0, index - 4) * .004f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(offset + 8), index <= 4 ? 0 : .5f);
        return data;
    }
}
