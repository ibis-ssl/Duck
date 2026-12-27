#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../SslProto/SslProto.csproj
#:property PublishAot=false
using System.Globalization;
using SslGameLog;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--self-test"])
{
    // 2 m/sで進む同じ履歴から、直進・その場停止・100ms後の反転を識別できないことを確認する。
    var start = new Point(0, 0, 0, 0);
    var straight = Measure(start, new(1, 2000, 0, 0), 2000, 0);
    var stop = Measure(start, new(1, 0, 0, 0), 2000, 0);
    var turn = Measure(start, new(1, -1600, 0, 0), 2000, 0);
    var shortGap = Measure(start, new(.08, 160, 0, 0), 2000, 0);
    if (straight.Cv != 0 || straight.Damp < 1500 || stop.Hold != 0 || stop.Damp > 500 ||
        turn.Cv != 3600 || turn.Damp is < 2000 or > 2100 || shortGap.Cv != 0 || shortGap.Damp != 0)
        throw new InvalidOperationException("人工軌跡の期待値と一致しません。");
    Console.WriteLine("直進・急停止・反転・80ms短期欠測: 4/4");
    return 0;
}
if (args.Length == 0)
{
    Console.Error.WriteLine("dotnet run --file CompareMotion.cs -- <official SSL .log[.gz]> ...");
    return 2;
}
var errors = new List<Trial>();
foreach (var path in args)
{
    var points = new List<Point>();
    using var input = File.OpenRead(path);
    foreach (var record in SslGameLogReader.ReadVisionRecords(input, path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)))
    {
        var frame = SSL_WrapperPacket.Parser.ParseFrom(record.Payload).Detection;
        if (frame == null) continue;
        var target = frame.RobotsYellow.Where(r => r.HasRobotId && r.RobotId == 8).ToArray();
        if (target.Length == 1 && double.IsFinite(frame.TCapture) && float.IsFinite(target[0].X) && float.IsFinite(target[0].Y))
            points.Add(new(frame.TCapture, target[0].X, target[0].Y, frame.CameraId));
    }
    Console.WriteLine($"\n{Path.GetFileName(path)}: unique target sightings {points.Count}");
    foreach (var camera in points.GroupBy(p => p.Camera))
    {
        var p = camera.GroupBy(o => o.Time).Where(g => g.Count() == 1).Select(g => g.Single()).OrderBy(o => o.Time).ToArray();
        Console.WriteLine($"camera={camera.Key} timestamps={p.Length}");
        double nextMask = double.NegativeInfinity;
        for (var i = 1; i + 1 < p.Length; i++)
        {
            var start = p[i];
            var j = i - 1;
            while (j > 0 && start.Time - p[j].Time < 0.100) j--;
            var history = start.Time - p[j].Time;
            if (history is < 0.060 or > 0.160 || !Continuous(p, j, i)) continue;
            var vx = (start.X - p[j].X) / history;
            var vy = (start.Y - p[j].Y) / history;
            var speed = double.Hypot(vx, vy) / 1000;
            // 各カメラの自然な空白。失効後も予測した場合の反実仮想を、再検出と同じ時刻で比較する。
            if (p[i + 1].Time - start.Time >= 0.10 && speed >= 0.5)
            {
                var t = p[i + 1].Time - start.Time;
                var e = Measure(start, p[i + 1], vx, vy);
                Console.WriteLine($"natural t={start.Time:F6} gap_ms={t*1000:F1} v={speed:F2} hold/cv/damp_mm={e.Hold:F0}/{e.Cv:F0}/{e.Damp:F0}");
            }
            if (speed < 1 || start.Time < nextMask) continue;
            nextMask = start.Time + 0.250;
            foreach (var horizon in new[] { 0.10, 0.25, 0.50, 0.80 })
            {
                var k = i + 1;
                while (k < p.Length && p[k].Time - start.Time < horizon) k++;
                if (k == p.Length || p[k].Time - start.Time > horizon + 0.040 || !Continuous(p, i, k)) continue;
                var e = Measure(start, p[k], vx, vy);
                errors.Add(new(Path.GetFileName(path), horizon, e.Hold, e.Cv, e.Damp));
            }
        }
    }
}
Console.WriteLine("\nclip,horizon_ms,n,hold_median_mm,cv_median_mm,damp_median_mm,cv_p90_mm,damp_p90_mm,damp_beats_cv");
foreach (var group in errors.GroupBy(x => x.Clip).Select(g => (g.Key, g.AsEnumerable())).Append(("all", errors.AsEnumerable())))
    foreach (var g in group.Item2.GroupBy(x => x.Horizon).OrderBy(x => x.Key))
        Console.WriteLine($"{group.Item1},{g.Key*1000:F0},{g.Count()},{Q(g.Select(x=>x.Hold),.5):F1},{Q(g.Select(x=>x.Cv),.5):F1},{Q(g.Select(x=>x.Damp),.5):F1},{Q(g.Select(x=>x.Cv),.90):F1},{Q(g.Select(x=>x.Damp),.90):F1},{g.Count(x => x.Damp + 1e-6 < x.Cv)}");
return 0;

static bool Continuous(Point[] p, int i, int k)
{
    for (; i < k; i++) if (p[i + 1].Time - p[i].Time > .080) return false;
    return true;
}

static (double Hold, double Cv, double Damp) Measure(Point start, Point actual, double vx, double vy)
{
    var dt = actual.Time - start.Time;
    double Error(double integratedSeconds) => double.Hypot(start.X + vx * integratedSeconds - actual.X,
                                                          start.Y + vy * integratedSeconds - actual.Y);
    // 100msまでは等速、その後は速度が時定数150msで指数減衰する。
    var s = dt <= .1 ? dt : .1 + .15 * (1 - Math.Exp(-(dt - .1) / .15));
    return (Error(0), Error(dt), Error(s));
}

static double Q(IEnumerable<double> values, double q)
{
    var sorted = values.Order().ToArray();
    var index = q * (sorted.Length - 1);
    var lower = (int)Math.Floor(index);
    return sorted[lower] + (sorted[(int)Math.Ceiling(index)] - sorted[lower]) * (index - lower);
}

record Point(double Time, double X, double Y, uint Camera);
record Trial(string Clip, double Horizon, double Hold, double Cv, double Damp);
