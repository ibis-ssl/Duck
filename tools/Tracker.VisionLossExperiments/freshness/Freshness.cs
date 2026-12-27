#:property PublishAot=false
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is not [var evidenceZip, var clipsZip])
{
    Console.Error.WriteLine("Usage: dotnet run --file Freshness.cs -- EVIDENCE.zip CLIPS.zip");
    return 2;
}

using var evidence = ZipFile.OpenRead(evidenceZip);
using var clips = ZipFile.OpenRead(clipsZip);
var gaps = Csv(evidence, "recorded-duck-yellow8-gaps.csv");
using var manifest = JsonDocument.Parse(clips.GetEntry("real-clips/clip-manifest.json")!.Open());
var cases = manifest.RootElement.EnumerateArray().Select(e => (
    Name: e.GetProperty("name").GetString()!,
    Start: long.Parse(e.GetProperty("gap_start_ns").GetString()!),
    End: long.Parse(e.GetProperty("gap_end_ns").GetString()!))).ToArray();
var series = Csv(evidence, "gap-window-022512/recorded-duck.csv");
var predicted = gaps.Where(g => Int(g,"predicted_frames") > 0).ToArray();
if (predicted.Any(g => !double.IsFinite(Num(g,"before_speed_mps")) || Num(g,"before_speed_mps") < 0))
    throw new InvalidDataException("Missing prior speed in a gap with recorded output");
var policies = new (string Name, Func<double,double> HoldMs)[] {
    ("recorded", _ => double.PositiveInfinity),
    ("150ms", _ => 150),
    ("300ms or 200mm", v => v > 0 ? Math.Min(300, 200 / v) : 300)
};

Console.WriteLine($"all gaps {gaps.Length}; with recorded output {predicted.Length}; speed >= 1 m/s {predicted.Count(g => Num(g,"before_speed_mps") >= 1)}");
foreach (var (name, horizon) in policies)
{
    bool LostTail(Dictionary<string,string> g) => (Long(g,"last_predicted_capture_ns") - Long(g,"raw_before_capture_ns")) / 1e6 > horizon(Num(g,"before_speed_mps"));
    Console.WriteLine($"{name}: dropped last output in {predicted.Count(LostTail)}/{predicted.Length} gaps; at >= 1m/s {predicted.Count(g => Num(g,"before_speed_mps") >= 1 && LostTail(g))}");
    foreach (var (caseName,start,end) in cases)
    {
        var gap = gaps.Single(g => Long(g,"raw_before_capture_ns")==start && Long(g,"raw_after_capture_ns")==end);
        var hold = horizon(Num(gap,"before_speed_mps"));
        Console.WriteLine($"  {caseName}: gap {(end-start)/1e6:F1}ms, hold {(double.IsFinite(hold) ? hold.ToString("F1")+"ms" : "uncapped")}, last output removed {LostTail(gap)}");
        if (caseName != "case-A-long-gap") continue;
        var rows = series.Where(f => Long(f,"capture_ns") > start && Long(f,"capture_ns") < end).OrderBy(f => Long(f,"capture_ns")).ToArray();
        if (rows.Length != Int(gap,"predicted_frames")) throw new InvalidDataException("Prediction count mismatch");
        var kept = rows.Where(f => (Long(f,"capture_ns")-start)/1e6 <= hold).ToArray();
        var maxTravel = kept.Select(f => double.Hypot(Num(f,"x_mm")-Num(gap,"raw_before_x_mm"),Num(f,"y_mm")-Num(gap,"raw_before_y_mm"))).DefaultIfEmpty(0).Max();
        var lastAge = kept.Length == 0 ? 0 : (Long(kept[^1],"capture_ns") - start)/1e6;
        Console.WriteLine($"    retained {kept.Length}/{rows.Length}, last age {lastAge:F2}ms, max raw-to-output distance {maxTravel:F1}mm, next observation after last kept {(end-start)/1e6-lastAge:F1}ms");
    }
}

var vision = Csv(evidence, "gap-window-022512/vision.csv")
    .Where(f => Int(f,"camera") == 0 && Int(f,"yellow8") == 1)
    .OrderBy(f => Long(f,"capture_ns")).ToArray();
var byTime = series.ToDictionary(f => Long(f,"capture_ns"));
var masks = new List<(double Age, double Speed, double Error)>();
for (var i = 0; i < vision.Length; i++)
{
    var t0 = Long(vision[i],"capture_ns");
    if (!byTime.TryGetValue(t0, out var seed) || Num(seed,"speed_mps") < 1) continue;
    for (var j = i + 1; j < vision.Length; j++)
    {
        var t = Long(vision[j],"capture_ns");
        var age = (t - t0) / 1e6;
        if (age > 200 || t - Long(vision[j-1],"capture_ns") > 50_000_000) break;
        if (age < 50) continue;
        var ex = Num(seed,"x_mm") + Num(seed,"vx_mps")*age - Num(vision[j],"x_mm");
        var ey = Num(seed,"y_mm") + Num(seed,"vy_mps")*age - Num(vision[j],"y_mm");
        masks.Add((age,Num(seed,"speed_mps"),double.Hypot(ex,ey)));
    }
}
foreach (var (name,horizon) in policies)
{
    var kept = masks.Where(m => m.Age <= horizon(m.Speed)).Select(m => m.Error).Order().ToArray();
    var dropped = masks.Where(m => m.Age > horizon(m.Speed)).ToArray();
    if (kept.Length == 0) throw new InvalidDataException("No retained masked targets");
    Console.WriteLine($"masked {name}: output {kept.Length}/{masks.Count}, mean error {kept.Average():F1}mm, max {kept[^1]:F1}mm; omitted with <=100mm error {dropped.Count(m=>m.Error<=100)}/{dropped.Length}");
}

return 0;

// These private exports use numeric columns and unquoted source bag identifiers.
static Dictionary<string,string>[] Csv(ZipArchive zip, string name)
{
    using var reader = new StreamReader(zip.GetEntry(name)!.Open());
    var header = reader.ReadLine()!.Split(',');
    var rows = new List<Dictionary<string,string>>();
    while (reader.ReadLine() is string line)
    {
        var cells = line.Split(',');
        if (cells.Length != header.Length) throw new InvalidDataException(name);
        rows.Add(header.Zip(cells).ToDictionary(p=>p.First,p=>p.Second));
    }
    return rows.ToArray();
}

static double Num(Dictionary<string,string> row,string key) => double.Parse(row[key]);
static long Long(Dictionary<string,string> row,string key) => long.Parse(row[key]);
static int Int(Dictionary<string,string> row,string key) => int.Parse(row[key]);