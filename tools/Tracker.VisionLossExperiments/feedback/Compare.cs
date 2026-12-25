#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../SslProto/SslProto.csproj
#:property PublishAot=false
using System.Globalization;
using Position2 = System.Numerics.Vector2;
using System.Text.Json;
using SslGameLog;

// Offline experiment. All motion vectors are in the field frame, in metres or m/s.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 1) throw new ArgumentException("Usage: <private clip directory containing clip-manifest.json>");
var folder = args[0];
using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "clip-manifest.json")));
Console.WriteLine("case,kind,gap_ms,cv_mm,hold_mm,feedback_mm,gated_mm,coverage_pct,precheck_mm,eligible");
foreach (var c in manifest.RootElement.EnumerateArray())
{
    string name = c.GetProperty("name").GetString()!;
    long first = long.Parse(c.GetProperty("gap_start_ns").GetString()!);
    long last = long.Parse(c.GetProperty("gap_end_ns").GetString()!);
    var positions = new List<Observation>();
    using (var f = File.OpenRead(Path.Combine(folder, name + ".log.gz")))
    foreach (var r in SslGameLogReader.ReadVisionRecords(f, true))
    {
        var d = SSL_WrapperPacket.Parser.ParseFrom(r.Payload).Detection;
        if (d is null) continue;
        foreach (var b in d.RobotsYellow.Where(b => b.HasRobotId && b.RobotId == 8))
            positions.Add(new((long)Math.Round(d.TCapture * 1e9), r.ReceiverTimestampNs, new(b.X / 1000, b.Y / 1000)));
    }
    // Multiple cameras can report the same robot. Use one observation per capture instant.
    var obs = positions.OrderBy(o => o.Time).ThenBy(o => o.Receipt).DistinctBy(o => o.Time).ToArray();
    var samples = new List<Sample>();
    using (var f = File.OpenRead(Path.Combine(folder, name + ".feedback")))
    foreach (var item in SslFeedbackLogReader.ReadEntries(f))
    {
        if (item.Record is not {} r || !r.TryReadRosFeedback(out var ros) || ros is null
            || ros.TeamColor != 1 || ros.RobotNumber != 8 || ros.ReceivedTimestampNs <= 0) continue;
        Position2? velocity = null;
        if (ros.OdomSpeedMps is <= 5 && ros.Data.TryGetProperty("odom_speed", out var v))
            velocity = new(v[0].GetSingle(), v[1].GetSingle());
        samples.Add(new(ros.ReceivedTimestampNs, velocity));
    }
    // Conflicting duplicate samples are invalid rather than picking one arbitrarily.
    var fb = samples.GroupBy(s => s.Time).OrderBy(g => g.Key)
        .Select(g => new Sample(g.Key, g.Select(s => s.Speed).Distinct().Count() == 1 ? g.First().Speed : null)).ToArray();
    if (obs.Any(o => o.Time > first && o.Time < last)) throw new InvalidDataException("Manifest gap contains a detection.");
    var left = Array.FindIndex(obs, o => o.Time == first);
    var right = Array.FindIndex(obs, o => o.Time == last);
    if (left < 0 || right != left + 1) throw new InvalidDataException("Missing gap anchor.");
    Evaluate(left, right, "observed");
    // Disjoint artificial 200 ms blackouts in visibly tracked segments. Their interior is only used to qualify the test.
    long next = obs[0].Time + 200_000_000;
    for (int i = 1; i < obs.Length; i++)
    {
        if (obs[i].Time < next) continue;
        int j = Array.FindIndex(obs, i + 1, x => x.Time >= obs[i].Time + 200_000_000);
        if (j < 0) break;
        if (obs[j].Time - obs[i].Time > 250_000_000 || Enumerable.Range(i + 1, j - i).Any(k => obs[k].Time - obs[k-1].Time > 60_000_000)) continue;
        if (Evaluate(i, j, "masked")) next = obs[j].Time + 200_000_000;
    }
    bool Evaluate(int i, int j, string kind)
    {
        var a = obs[i]; var b = obs[j];
        // Estimate pre-gap velocity from measured travel over roughly 0.1 s. Do not use withheld positions.
        int k = Array.FindLastIndex(obs, i, i + 1, x => x.Time <= a.Time - 80_000_000 && x.Receipt <= a.Receipt);
        if (k < 0 || a.Time - obs[k].Time > 150_000_000) return false;
        var p = obs[k];
        var cv = (a.Pos - p.Pos) * ((float)(b.Time - a.Time) / (a.Time - p.Time));
        var check = Integrate(fb, p.Time, a.Time);
        var prediction = Integrate(fb, a.Time, b.Time);
        var travel = b.Pos - a.Pos;
        float preError = (check.Displacement - (a.Pos - p.Pos)).Length();
        bool eligible = check.Coverage >= 0.9 && prediction.Coverage >= 0.9 && preError <= 0.15f;
        // When feedback has gaps the raw integral stops, the gated candidate falls back to the defined CV baseline.
        var chosen = eligible ? prediction.Displacement : cv;
        Console.WriteLine($"{name},{kind},{(b.Time-a.Time)/1e6:F3},{(cv-travel).Length()*1000:F1},{travel.Length()*1000:F1},{(prediction.Displacement-travel).Length()*1000:F1},{(chosen-travel).Length()*1000:F1},{prediction.Coverage*100:F1},{preError*1000:F1},{eligible}");
        return true;
    }
}

// Zero-order hold is causal in the recorded receive clock; reject stale, missing and out-of-range readings.
static (Position2 Displacement, double Coverage) Integrate(Sample[] samples, long from, long to)
{
    long covered = 0;
    var position = Position2.Zero;
    for (int n = 0; n < samples.Length && samples[n].Time < to; n++)
    {
        var s = samples[n];
        if (s.Speed is not {} velocity) continue;
        long end = Math.Min(to, s.Time + 50_000_000);
        if (n + 1 < samples.Length) end = Math.Min(end, samples[n+1].Time);
        long span = end - Math.Max(from, s.Time);
        if (span <= 0) continue;
        position += velocity * (float)(span / 1e9);
        covered += span;
    }
    return (position, (double)covered / (to - from));
}

internal readonly record struct Sample(long Time, Position2? Speed);
internal readonly record struct Observation(long Time, long Receipt, Position2 Pos);