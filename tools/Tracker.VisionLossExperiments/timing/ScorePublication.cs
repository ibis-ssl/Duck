#:property PublishAot=false
using System.Globalization;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length != 5 || !long.TryParse(args[3], out var center) || !uint.TryParse(args[4], out var id))
{
    Console.Error.WriteLine("Usage: ScorePublication.cs <product.csv> <er.frames.csv> <er.robots.csv> <center-ns> <yellow-id>");
    return 2;
}

static IEnumerable<string[]> Read(string path) => File.ReadLines(path).Skip(1).Select(line => line.Split(','));
var rows = Read(args[0]).Select(r => new Sample(r[0], long.Parse(r[1]), bool.Parse(r[6]),
    r[7].Length > 0 ? double.Parse(r[7]) : 0, r[8].Length > 0 ? double.Parse(r[8]) : 0,
    bool.Parse(r[9]), bool.Parse(r[10]))).ToArray();
var frames = Read(args[1]).Select(r => (Time: long.Parse(r[0]), Frame: r[2]))
    .Where(r => Math.Abs(r.Time - center) <= 1_500_000_000).OrderBy(r => r.Time).ToArray();
var robots = Read(args[2]).Where(r => r[5] == "1" && uint.Parse(r[6]) == id)
    .ToDictionary(r => r[2], r => (X: double.Parse(r[7]) * 1000, Y: double.Parse(r[8]) * 1000));

Console.WriteLine("mode publications both p50_mm p95_mm max_mm duck_only er_only neither max_hold_ms");
foreach (var mode in new[] { "original", "receipt", "200", "400" })
{
    var accepted = rows.Where(r => mode switch
    {
        "original" => r.Mode == "original",
        "receipt" => r.Mode == "receipt",
        "200" => r.Mode == "original" && r.Allow200,
        "400" => r.Mode == "original" && r.Allow400,
        _ => false,
    }).ToArray();
    // 直前に発行済みの結果を保持した場合のみの比較。未来のDuck出力を使わない。
    if (accepted.Length == 0 || accepted.Zip(accepted.Skip(1)).Any(p => p.First.Time > p.Second.Time))
        throw new InvalidDataException("Expected nonempty, arrival-ordered product rows.");
    var cursor = 0;
    var diff = new List<double>();
    int duckOnly = 0, erOnly = 0, neither = 0;
    double maxHold = 0;
    foreach (var (time, frame) in frames)
    {
        while (cursor + 1 < accepted.Length && accepted[cursor + 1].Time <= time) cursor++;
        var current = accepted[cursor];
        if (current.Time > time) continue;
        if (current.Present && robots.TryGetValue(frame, out var er))
            diff.Add(double.Hypot(current.X - er.X, current.Y - er.Y));
        else if (current.Present) duckOnly++;
        else if (robots.ContainsKey(frame)) erOnly++;
        else neither++;
        if (current.Present) maxHold = Math.Max(maxHold, (time - current.Time) / 1e6);
    }
    diff.Sort();
    string Percentile(double p) => diff.Count == 0 ? "NA" : diff[(int)Math.Ceiling(diff.Count * p) - 1].ToString("F1");
    Console.WriteLine($"{mode} {accepted.Length} {diff.Count} {Percentile(.5)} {Percentile(.95)} {Percentile(1)} {duckOnly} {erOnly} {neither} {maxHold:F1}");
}
return 0;

record Sample(string Mode, long Time, bool Present, double X, double Y, bool Allow200, bool Allow400);
