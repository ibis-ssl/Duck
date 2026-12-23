using System.Buffers.Binary;
using XY = System.Numerics.Vector2;

namespace Tracker.CaptureReplay;

// 位置制御の入力に戻さず、二つの推定結果を採点するためだけに使う。
// simulator-cli が物理演算後に送る位置を使う。速度欄は別の更新周期であり使わない。
internal sealed class SimulatorReference
{
    private readonly record struct Point(long TimeNs, XY Position, byte Counter, int Segment);

    private readonly List<Point> path = [];
    private Cm4FeedbackLayout? pathLayout;

    internal readonly record struct Onset(long FromNs, long ToNs);

    internal IEnumerable<Onset> FindOnsets()
    {
        const long restNs = 24_000_000;
        const long confirmationNs = 120_000_000;
        // 位置の丸めより十分大きく、少しずつ動いた区間も発進の手前に取り込む。
        const double restSpeedMmPerS = 5;
        long? restingSince = null;
        Onset? departure = null;
        var armed = false;
        for (var i = 1; i < path.Count; i++)
        {
            var from = path[i - 1];
            var to = path[i];
            if (from.Segment != to.Segment)
            {
                (restingSince, departure, armed) = (null, null, false);
                continue;
            }

            var speed = XY.Distance(from.Position, to.Position) * 1e9 / (to.TimeNs - from.TimeNs);
            if (speed <= restSpeedMmPerS)
            {
                restingSince ??= from.TimeNs;
                if (to.TimeNs - restingSince.Value >= restNs)
                {
                    (departure, armed) = (null, true);
                }
                continue;
            }
            restingSince = null;
            if (!armed)
            {
                continue;
            }

            // 発進は物理位置が初めて低速域を離れた測定区間。前後の採点点とは別にする。
            departure ??= new Onset(from.TimeNs, to.TimeNs);
            if (to.TimeNs - departure.Value.FromNs > confirmationNs)
            {
                (departure, armed) = (null, false);
            }
            else if (speed >= 250)
            {
                yield return departure.Value;
                (departure, armed) = (null, false);
            }
        }
    }
    internal int Count => path.Count;
    internal int Breaks => path.Count == 0 ? 0 : path[^1].Segment;

    internal void Add(long timeNs, ReadOnlySpan<byte> data)
    {
        if (Cm4FeedbackWire.Identify(data) is not { } layout || data[1] != 0xea)
            throw new InvalidDataException("シミュレーターの位置通知の形式または CRC が不正です。");
        if (pathLayout.HasValue && pathLayout != layout)
            throw new InvalidDataException("同一機体の位置通知の形式が途中で変わりました。");

        var xOffset = layout == Cm4FeedbackLayout.LegacySimulator ? 44 : 112;
        var position = new XY(BinaryPrimitives.ReadSingleLittleEndian(data[xOffset..]),
            BinaryPrimitives.ReadSingleLittleEndian(data[(xOffset + sizeof(float))..])) * 1000;
        if (!float.IsFinite(position.LengthSquared()))
        {
            throw new InvalidDataException("機体からの位置通知が不正です。");
        }
        if (path.Count != 0 && timeNs <= path[^1].TimeNs)
        {
            throw new InvalidDataException("同一機体の位置通知の時刻が逆転または重複しています。");
        }

        // 125 Hz の通知の欠測、長い空白、物理的な再配置をまたいで速度を作らない。
        var segment = Breaks;
        if (path.Count != 0 && (data[3] != unchecked((byte)(path[^1].Counter + 1))
            || timeNs - path[^1].TimeNs > 24_000_000
            || XY.Distance(position, path[^1].Position) > 100))
        {
            segment++;
        }
        path.Add(new(timeNs, position, data[3], segment));
        pathLayout = layout;
    }

    // 4 ms 刻みの同じ区間で全候補の遅れを採点する。端や欠測に近いときは比較から外す。
    private int cursor;
    internal bool Fill(long firstNs, Span<XY> positions)
    {
        while (cursor + 1 < path.Count && path[cursor + 1].TimeNs <= firstNs)
        {
            cursor++;
        }
        if (cursor >= path.Count || path[cursor].TimeNs > firstNs)
        {
            return false;
        }

        var index = cursor;
        for (var i = 0; i < positions.Length; i++)
        {
            var ns = firstNs + i * 4_000_000L;
            while (index + 1 < path.Count && path[index + 1].TimeNs < ns)
            {
                index++;
            }
            if (index + 1 >= path.Count || path[index + 1].Segment != path[cursor].Segment)
            {
                return false;
            }
            var a = path[index];
            var b = path[index + 1];
            positions[i] = XY.Lerp(a.Position, b.Position, (float)(ns - a.TimeNs) / (b.TimeNs - a.TimeNs));
        }
        return true;
    }
}
