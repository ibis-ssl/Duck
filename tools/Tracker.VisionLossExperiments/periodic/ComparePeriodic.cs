#:property PublishAot=false
#:property UseAppHost=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../SslProto/SslProto.csproj
#:project ../../../Tracker/Tracker.Core/Tracker.Core.csproj
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SslGameLog;
using Tracker.Core;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 2) return 2;
using var config = JsonDocument.Parse(File.ReadAllText(args[0]));
var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
jsonOptions.Converters.Add(new JsonStringEnumConverter());
var settings = config.RootElement.GetProperty("ResolvedTrackerOptions").GetProperty("EngineSettings").Deserialize<TrackerEngineSettings>(jsonOptions)!;
if (!settings.PublishOnCameraArrival) throw new InvalidDataException("Camera arrival mode required.");
Console.WriteLine("case,time_ns,frame_ns,baseline_present,base_x,base_y,base_speed,query_present,query_x,query_y,query_speed,observation_ns,future,frame_query_delta_mm");
foreach (var path in args.Skip(1))
{
    var name = Path.GetFileName(path).Replace(".log.gz","");
    var id = name.StartsWith("case-F-") ? 14u : 8u;
    using var input = File.OpenRead(path);
    var engine = new TrackerEngine();
    TrackerFrame? latest = null;
    long tick = 0;
    long receipt = 0;
    double? delta = null;
    foreach (var record in SslGameLogReader.ReadVisionRecords(input, path.EndsWith(".gz")))
    {
        var now = record.ReceiverTimestampNs;
        if (receipt > now) throw new InvalidDataException("Receipt order invalid.");
        receipt = now;
        if (tick == 0) tick = (now / 10_000_000 + 1) * 10_000_000;
        for (; tick < now; tick += 10_000_000) Emit(tick);
        var result = engine.Update(SSL_WrapperPacket.Parser.ParseFrom(record.Payload),settings);
        foreach (var frame in result.CommittedFrames)
        {
            latest = frame;
            var cached = frame.Robots.SingleOrDefault(r => r.Team == TrackerTeam.Yellow && r.RobotId == id);
            var q = engine.QueryPeriodicRobot(TrackerTeam.Yellow,id,frame.DataTimestampNs);
            delta = cached is not null && q.HasValue ? double.Hypot(cached.XMm-q.Value.X,cached.YMm-q.Value.Y) :
                ((cached is null) == (!q.HasValue) ? 0 : -1);
        }
    }
    void Emit(long queryTime)
    {
        if (latest is null) return;
        var cached = latest.Robots.SingleOrDefault(r => r.Team == TrackerTeam.Yellow && r.RobotId == id);
        var future = latest.DataTimestampNs > queryTime;
        var q = future ? null : engine.QueryPeriodicRobot(TrackerTeam.Yellow,id,queryTime);
        Console.WriteLine(string.Join(",", name, queryTime, latest.DataTimestampNs, cached is not null, cached?.XMm, cached?.YMm,
            cached is null ? null : double.Hypot(cached.VXMmPerS,cached.VYMmPerS), q.HasValue, q?.X,q?.Y,q?.Speed,q?.ObservationNs,future,delta));
    }
}
return 0;