using System.Buffers.Binary;
using Tracker.Core;

namespace Tracker.CaptureReplay;

// CM4 の連番は機体ごとに独立している。単体再生と試合比較で同じ速度指令だけを使う。
internal sealed class Cm4VelocitySlot
{
    private const int SlotSize = 65;
    internal const int Robots = 11;
    internal const int PacketSize = SlotSize * Robots;
    private int lastCounter = -1;

    // 指令の欠落と非常停止（目標なし）、速度ゼロへの制動を区別する。
    internal readonly record struct Applied(long TimeNs, double? Speed);

    internal Applied? Queue(TrackerEngine engine, TrackerTeam team, uint id, long timeNs,
        (double X, double Y) vision, ReadOnlySpan<byte> packet)
    {
        var slot = packet.Slice((int)id * SlotSize, SlotSize);
        if (slot[0] != id)
        {
            return null;
        }
        var data = slot[1..];
        // CM4 の連番が同じときは再送。シミュレーターと同様、指令の鮮度を延長しない。
        if (!data.ContainsAnyExcept((byte)0) || data[1] == lastCounter)
        {
            return null;
        }
        lastCounter = data[1];

        // 指令に添付された位置は対象の照合だけに使い、推定位置には決して混ぜない。
        if (double.Hypot(Signed(data[2..]) - vision.X, Signed(data[4..]) - vision.Y) >= 500)
        {
            return null;
        }

        var speed = Signed(data[24..]);
        // CM4 の atan2 は ±π。その端は量子化後に ±3,142 mrad になり得る。
        var thetaMilliRad = Signed(data[26..]);
        var acceleration = Signed(data[12..]);
        var speedCap = Signed(data[14..]);
        if (data[23] != 3 || (data[22] & 0b1001) != 1 || BinaryPrimitives.ReadUInt16BigEndian(data[20..]) > 500
            || speed < 0 || Math.Abs(thetaMilliRad) > 3142 || acceleration < 0 || speedCap < 0)
        {
            // 非常停止や視覚喪失時は惰性。mode 4 の終端速度も目標速度ではない。
            engine.EndRobotVelocity(team, id, timeNs);
            return new(timeNs, null);
        }

        var (sin, cos) = Math.SinCos(thetaMilliRad / 1000d);
        speed = speedCap > 0 ? Math.Min(speed, speedCap) : speed;
        return engine.TryQueueRobotVelocity(team, id, timeNs, speed * cos, speed * sin, acceleration)
            ? new(timeNs, speed) : null;
    }

    private static int Signed(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16BigEndian(value) - 32767;
}
