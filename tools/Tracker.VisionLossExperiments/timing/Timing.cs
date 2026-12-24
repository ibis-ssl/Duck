#:property PublishAot=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../SslProto/SslProto.csproj

using System.Globalization;
using SslGameLog;

// オフライン専用。Vision の撮影→送信間隔を測り、公開候補の枚数だけ比較する。
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 5 || args[1] is not ("yellow" or "blue")
    || !uint.TryParse(args[2], out var robotId)
    || !long.TryParse(args[3], out var start) || !long.TryParse(args[4], out var end)
    || start >= end)
{
    Console.Error.WriteLine("Usage: Timing.cs <log[.gz]> yellow|blue <robot-id> <last-seen-capture-ns> <reacquired-capture-ns>");
    return 2;
}

using var file = File.OpenRead(args[0]);
var rows = new List<Sample>();
int packets = 0;
foreach (var record in SslGameLogReader.ReadVisionRecords(file, args[0].EndsWith(".gz", StringComparison.OrdinalIgnoreCase)))
{
    packets++;
    var d = SSL_WrapperPacket.Parser.ParseFrom(record.Payload).Detection;
    if (d is null) continue;
    var robots = args[1] == "yellow" ? d.RobotsYellow : d.RobotsBlue;
    var seen = robots.Any(r => r.HasRobotId && r.RobotId == robotId);
    long? capture = double.IsFinite(d.TCapture) && d.TCapture > 0
        ? checked((long)Math.Round(d.TCapture * 1e9)) : null;
    // この2つの時刻は同じ送信元の時計。記録PCとの時計差を判定に使わない。
    double? age = capture.HasValue && double.IsFinite(d.TSent) && d.TSent >= d.TCapture
        ? (d.TSent - d.TCapture) * 1000 : null;
    rows.Add(new(capture, record.ReceiverTimestampNs, age, seen));
}

if (!rows.Any(s => s.Capture == start && s.Seen) || !rows.Any(s => s.Capture == end && s.Seen)
    || rows.Any(s => s.Capture > start && s.Capture < end && s.Seen))
{
    Console.Error.WriteLine("Gap endpoints must be consecutive distinct capture times with detections of the selected robot.");
    return 1;
}

var timed = rows.Where(r => r.SourceAgeMs.HasValue).ToArray();
var gap = rows.Where(s => s.Capture > start && s.Capture < end).ToArray();
Console.WriteLine($"packets={packets} detection={rows.Count} target_seen={rows.Count(s => s.Seen)} gap_frames={gap.Length} unknown_age={rows.Count - timed.Length}");
var ages = timed.Select(s => s.SourceAgeMs!.Value).Order().ToArray();
if (ages.Length > 0)
    Console.WriteLine($"source_age_ms p50={Percentile(ages, .50):F2} p95={Percentile(ages, .95):F2} max={ages[^1]:F2}");
Console.WriteLine("budget_ms withheld_frames withheld_target_seen withheld_in_gap retained_reacquisition_frames");
foreach (var budget in new[] { 80, 100, 200, 400 })
{
    // 時刻が不明な検出は現行通り通す。真値、速度、撮影後の未来の観測は使わない。
    var withheld = timed.Where(s => s.SourceAgeMs > budget).ToArray();
    var restored = rows.Count(s => s.Capture == end && s.Seen && !(s.SourceAgeMs > budget));
    Console.WriteLine($"{budget} {withheld.Length} {withheld.Count(s => s.Seen)} {withheld.Count(s => s.Capture > start && s.Capture < end)} {restored}");
}

var deltas = rows.Where(s => s.Capture.HasValue)
    .Select(s => (s.Received - s.Capture!.Value) / 1e6).Order().ToArray();
Console.WriteLine($"receiver_minus_capture_ms p50={Percentile(deltas, .50):F2} (different clocks)");
return 0;

static double Percentile(double[] sorted, double fraction) => sorted[(int)Math.Ceiling(fraction * sorted.Length) - 1];
record Sample(long? Capture, long Received, double? SourceAgeMs, bool Seen);
