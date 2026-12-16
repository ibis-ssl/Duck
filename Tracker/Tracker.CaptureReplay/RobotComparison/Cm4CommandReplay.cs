using System.Buffers.Binary;
using System.Globalization;
using Tracker.Core;
using Tracker.Core.Robots;

namespace Tracker.CaptureReplay;

// CM4 が位置制御をした後の simulator-cli 宛てデータグラムを撮影順に重ねる。
// データグラムにはチーム色と時刻がない。どちらも記録側で確定した値を使う。
internal sealed class Cm4CommandReplay(string path, TrackerTeam ownTeam) : IDisposable
{
    private const int SlotSize = 65;
    private const int Robots = 11;
    private readonly StreamReader reader = File.OpenText(path);
    private readonly byte[] packet = new byte[SlotSize * Robots];
    private string? caseName;
    private long effectiveNs;
    private string team = "";
    private int line = 1;
    private int queued;
    private int lastCounter = -1;
    private RobotSample? previous;

    internal TrackerTeam OwnTeam { get; } = ownTeam;

    internal void Begin(string name)
    {
        if (caseName is not null || reader.ReadLine() != "case\teffective_ns\tteam\tpayload_base64")
        {
            throw new InvalidDataException("CM4 指令は 1 ケースの比較と所定のヘッダーが必要です。");
        }
        caseName = name;
        ReadNext();
    }

    internal void QueueThrough(TrackerEngine engine, ComparisonStep step, RobotSample sample, long originNs)
    {
        while (effectiveNs > 0 && effectiveNs <= sample.SourceNs)
        {
            var vision = effectiveNs == sample.SourceNs ? sample : previous;
            if (step.Id < Robots && step.Team == team && team == (OwnTeam == TrackerTeam.Blue ? "B" : "Y")
                && vision is { } seen && effectiveNs - seen.SourceNs <= 500_000_000)
            {
                var slot = packet.AsSpan((int)step.Id * SlotSize, SlotSize);
                if (slot[0] == step.Id)
                {
                    Queue(engine, step.Id, effectiveNs - originNs, seen, slot[1..]);
                }
            }
            ReadNext();
        }
        if (previous is null || sample.SourceNs > previous.Value.SourceNs)
        {
            previous = sample;
        }
    }

    private void Queue(TrackerEngine engine, uint id, long timeNs, RobotSample vision, ReadOnlySpan<byte> data)
    {
        // CM4 の連番が同じときは再送。シミュレーターと同様、指令の鮮度を延長しない。
        if (!data.ContainsAnyExcept((byte)0) || data[1] == lastCounter)
        {
            return;
        }
        lastCounter = data[1];

        // 指令に添付された位置は対象の照合だけに使い、推定位置には決して混ぜない。
        if (double.Hypot(Signed(data[2..]) - vision.Value.X, Signed(data[4..]) - vision.Value.Y) >= 500)
        {
            return;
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
            engine.EndRobotVelocity(OwnTeam, id, timeNs);
            return;
        }

        var (sin, cos) = Math.SinCos(thetaMilliRad / 1000d);
        speed = speedCap > 0 ? Math.Min(speed, speedCap) : speed;
        if (engine.TryQueueRobotVelocity(OwnTeam, id, timeNs, speed * cos, speed * sin, acceleration))
        {
            queued++;
        }
    }

    private static int Signed(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16BigEndian(value) - 32767;

    private void ReadNext()
    {
        if (reader.ReadLine() is not { } row)
        {
            effectiveNs = 0;
            return;
        }
        line++;
        if (row.Split('\t') is not [var name, var time, var color, var bytes] || name != caseName
            || !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var ns) || ns <= effectiveNs
            || color is not ("B" or "Y") || !Convert.TryFromBase64String(bytes, packet, out var size)
            || size != packet.Length)
        {
            throw new InvalidDataException($"CM4 指令 {line} 行目のケース、時刻順、色または 715 バイトのデータが不正です。");
        }
        (effectiveNs, team) = (ns, color);
    }

    internal void Finish(TextWriter errors)
    {
        // 比較区間より後ろにある時刻の逆転や破損も、正常終了にしない。
        while (effectiveNs > 0)
        {
            ReadNext();
        }
        errors.WriteLine($"CM4 指令: {line - 1} 件中 {queued} 件を対象機の予測用に登録。");
    }

    /// <summary>比較に使った指令ファイルを閉じる。</summary>
    public void Dispose() => reader.Dispose();
}
