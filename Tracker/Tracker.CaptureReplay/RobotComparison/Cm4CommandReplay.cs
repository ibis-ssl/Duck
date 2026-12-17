using System.Globalization;
using Tracker.Core;
using Tracker.Core.Robots;

namespace Tracker.CaptureReplay;

// CM4 が位置制御をした後の simulator-cli 宛てデータグラムを撮影順に重ねる。
// データグラムにはチーム色と時刻がない。どちらも記録側で確定した値を使う。
internal sealed class Cm4CommandReplay(string path, TrackerTeam ownTeam) : IDisposable
{
    private readonly Cm4VelocitySlot velocity = new();
    private readonly StreamReader reader = File.OpenText(path);
    private readonly byte[] packet = new byte[Cm4VelocitySlot.PacketSize];
    private string? caseName;
    private long effectiveNs;
    private string team = "";
    private int line = 1;
    private int queued;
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
            if (step.Id < Cm4VelocitySlot.Robots && step.Team == team && team == (OwnTeam == TrackerTeam.Blue ? "B" : "Y")
                && vision is { } seen && effectiveNs - seen.SourceNs <= 500_000_000)
            {
                if (velocity.Queue(engine, OwnTeam, step.Id, effectiveNs - originNs,
                    (seen.Value.X, seen.Value.Y), packet) is { Speed: not null })
                {
                    queued++;
                }
            }
            ReadNext();
        }
        if (previous is null || sample.SourceNs > previous.Value.SourceNs)
        {
            previous = sample;
        }
    }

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
