#:property PublishAot=false
#:property UseAppHost=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../Tracker/Tracker.Core/Tracker.Core.csproj
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using SslGameLog;
using Tracker.Core;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 3) throw new ArgumentException("settings.json output-dir clip.log.gz ... (or synthetic)");
using var config = JsonDocument.Parse(File.ReadAllText(args[0]));
var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
options.Converters.Add(new JsonStringEnumConverter());
var settings = config.RootElement.GetProperty("ResolvedTrackerOptions").GetProperty("EngineSettings")
    .Deserialize<TrackerEngineSettings>(options) ?? throw new InvalidDataException("EngineSettings");
var runtime = new TrackerRuntimeResolvedOptions { Enabled = true, EngineSettings = settings,
    PublisherOptions = new TrackerPublisherOptions { PublishUdp = false } };
Directory.CreateDirectory(args[1]);
foreach (string file in args.Skip(2))
{
    if (file == "synthetic")
    {
        foreach (string test in new[] { "constant", "steady-gap", "stop", "accelerate", "reverse" })
            Replay(test, MakeControl(test));
        continue;
    }
    using var f = File.OpenRead(file);
    Replay(Path.GetFileName(file).Split('.')[0], SslGameLogReader.ReadVisionRecords(f, file.EndsWith(".gz"))
        .Select(r => (r.ReceiverTimestampNs, SSL_WrapperPacket.Parser.ParseFrom(r.Payload))));
}

void Replay(string name, IEnumerable<(long Rx, SSL_WrapperPacket Packet)> packets)
{
    var clock = new Clock();
    var sink = new Sink();
    var tracker = new TrackerCoordinator(new TrackerEngine(), new("trial", "trial"), runtime, new(), sink, [], true, clock);
    using var ticks = Writer("ticks", "t_rel_ns,q_rel_ns,prefix,team,id,x,y,vx,vy");
    using var observations = Writer("vision", "packet,receive_rel_ns,capture_rel_ns,camera,team,id,x,y,confidence");
    long first = -1, tick = 0, last = -1; int idx = 0;
    foreach (var (rx, packet) in packets)
    {
        if (rx < last) throw new InvalidDataException("Arrival order");
        if (first < 0) { first = rx; tick = (rx / 10_000_000 + 1) * 10_000_000; }
        for (; tick < rx; tick += 10_000_000)
        {
            clock.Now = (tick - first) / 100;
            sink.Frame = null;
            tracker.PublishPeriodic();
            if (sink.Frame is not {} frame) continue;
            long q = (long)Math.Round(frame.Timestamp * 1e9) - first;
            ticks.WriteLine($"{tick-first},{q},{idx-1},0,-1,0,0,0,0");
            foreach (var b in frame.Robots)
                ticks.WriteLine($"{tick-first},{q},{idx-1},{(int)b.RobotId.Team},{b.RobotId.Id},{b.Pos.X:R},{b.Pos.Y:R},{b.Vel.X:R},{b.Vel.Y:R}");
        }
        clock.Now = (rx - first) / 100;
        tracker.ProcessPacket(packet, DateTimeOffset.UnixEpoch.AddTicks(rx/100), monotonicReceivedTimestamp:clock.Now);
        if (packet.Detection is {} det)
        {
            foreach (var (team, bots) in new[]{(1,det.RobotsYellow),(2,det.RobotsBlue)})
                foreach (var b in bots.Where(b=>b.HasRobotId))
                    observations.WriteLine($"{idx},{rx-first},{(long)Math.Round(det.TCapture*1e9)-first},{det.CameraId},{team},{b.RobotId},{b.X/1000d:R},{b.Y/1000d:R},{b.Confidence:R}");
        }
        last = rx; idx++;
    }
    StreamWriter Writer(string suffix,string head)
    {
        var writer = File.CreateText(Path.Combine(args[1],name+"."+suffix+".csv"));
        writer.WriteLine(head);
        return writer;
    }
}

// 全条件で検出前の速度は1m/s。constantのみ欠測なし。他は140msの撮影欠測のあと指定運動を観測する。
static IEnumerable<(long,SSL_WrapperPacket)> MakeControl(string name)
{
    double x = 0;
    for (int i=0;i<170;i++)
    {
        double v = i < 100 ? 1 : name switch { "stop" => 0, "reverse" => -1,
            "accelerate" => Math.Min(2, (i-100)*.1), _ => 1 };
        x += v*.02;
        long rx = 1000_000_000_000L + i*20_000_000L;
        var d = new SSL_DetectionFrame { CameraId=0, FrameNumber=(uint)i, TCapture=rx/1e9, TSent=rx/1e9 };
        if (name == "constant" || i < 94 || i >= 100)
            d.RobotsYellow.Add(new SSL_DetectionRobot { RobotId=8, X=(float)(x*1000), Y=100, Orientation=0, Confidence=1 });
        yield return (rx,new SSL_WrapperPacket{Detection=d});
    }
}
sealed class Clock : TimeProvider
{
    public long Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now;
}
sealed class Sink : ITrackerPacketPublisher
{
    public TrackedFrame? Frame;
    public void ApplyConfiguration(TrackerPublisherOptions _) {}
    public void Publish(TrackerWrapperPacket p) => Frame = TrackerWrapperPacket.Parser.ParseFrom(p.ToByteArray()).TrackedFrame;
}
