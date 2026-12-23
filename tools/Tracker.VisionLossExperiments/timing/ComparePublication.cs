#:property PublishAot=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../SslProto/SslProto.csproj
#:project ../../../Tracker/Tracker.Core/Tracker.Core.csproj

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SslGameLog;
using Tracker.Core;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 4 || !uint.TryParse(args[3], out var id) || args[2] is not ("yellow" or "blue"))
{
    Console.Error.WriteLine("Usage: ComparePublication.cs <log[.gz]> <config.json> yellow|blue <id>");
    return 2;
}

var team = args[2] == "yellow" ? TrackerTeam.Yellow : TrackerTeam.Blue;
using var doc = JsonDocument.Parse(File.ReadAllText(args[1]));
var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
options.Converters.Add(new JsonStringEnumConverter());
var settings = doc.RootElement.GetProperty("ResolvedTrackerOptions").GetProperty("EngineSettings")
    .Deserialize<TrackerEngineSettings>(options) ?? throw new InvalidDataException("Engine settings missing.");
if (!settings.PublishOnCameraArrival) throw new InvalidDataException("Requires camera-arrival output.");

var engine = new TrackerEngine();
var receiptEngine = new TrackerEngine();
using var file = File.OpenRead(args[0]);
Console.WriteLine("mode,receipt_ns,capture_ns,source_age_ms,frame,detected,present,x_mm,y_mm,allow200,allow400");
foreach (var record in SslGameLogReader.ReadVisionRecords(file, args[0].EndsWith(".gz", StringComparison.OrdinalIgnoreCase)))
{
    var packet = SSL_WrapperPacket.Parser.ParseFrom(record.Payload);
    var d = packet.Detection;
    // 観測・内部状態は同一に保ち、古い到着だけを公開しない候補を比較する。
    double? age = d is not null && double.IsFinite(d.TCapture) && d.TCapture > 0 &&
        double.IsFinite(d.TSent) && d.TSent >= d.TCapture ? (d.TSent - d.TCapture) * 1000 : null;
    bool detected = d is not null && (team == TrackerTeam.Yellow ? d.RobotsYellow : d.RobotsBlue)
        .Any(r => r.HasRobotId && r.RobotId == id);
    var mapped = packet.Clone();
    if (age is double sourceAge && mapped.Detection is { } mappedDetection)
    {
        // 受信時計にそろえる簡易候補。ネットワーク遅延の補正は0とし、元packetは不変。
        mappedDetection.TSent = record.ReceiverTimestampNs / 1e9;
        mappedDetection.TCapture = mappedDetection.TSent - sourceAge / 1000;
    }

    foreach (var (mode, output) in new[] { ("original", engine.Update(packet, settings)), ("receipt", receiptEngine.Update(mapped, settings)) })
    foreach (var f in output.CommittedFrames)
    {
        var robot = f.Robots.SingleOrDefault(r => r.Team == team && r.RobotId == id);
        Console.WriteLine(string.Join(",", mode, record.ReceiverTimestampNs, f.DataTimestampNs, age, f.FrameNumber,
            detected, robot is not null, robot?.XMm, robot?.YMm, !(age > 200), !(age > 400)));
    }
}
return 0;
