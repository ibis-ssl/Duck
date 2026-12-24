#:property PublishAot=false
#:property UseAppHost=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../SslProto/SslProto.csproj
#:project ../../../Tracker/Tracker.Core/Tracker.Core.csproj

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SslGameLog;
using Tracker.Core;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if(args.Length < 1) return 2;
using var config=JsonDocument.Parse(File.ReadAllText(args[0]));
var json=new JsonSerializerOptions {PropertyNameCaseInsensitive=true};
json.Converters.Add(new JsonStringEnumConverter());
var settings=config.RootElement.GetProperty("ResolvedTrackerOptions").GetProperty("EngineSettings").Deserialize<TrackerEngineSettings>(json)!;
if(!settings.PublishOnCameraArrival) throw new InvalidDataException("Camera-arrival mode required.");
var scenarios = new List<Scenario>();
foreach(var n in new[]{1,6,22,32}) scenarios.Add(Synthetic(n));
foreach(var path in args.Skip(1))
{
    using var file=File.OpenRead(path);
    var packets = SslGameLogReader.ReadVisionRecords(file,path.EndsWith(".gz",StringComparison.Ordinal))
        .Select(r=>new ReplayInput(r.ReceiverTimestampNs,SSL_WrapperPacket.Parser.ParseFrom(r.Payload))).ToArray();
    var keys=packets.Where(p=>p.Packet.Detection!=null).SelectMany(p=>Keys(p.Packet.Detection!)).Distinct()
        .OrderBy(k=>k.Team).ThenBy(k=>k.Id).ToArray();
    scenarios.Add(new(Path.GetFileName(path),packets,keys));
}
Console.Error.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}; CPUs {Environment.ProcessorCount}; serverGC {System.Runtime.GCSettings.IsServerGC}");
Console.WriteLine("case,keys,trial,mode,updates,ticks,queries,present,expired,skipped,update_mean_us,update_p95_us,update_p99_us,update_max_us,query_mean_us,query_p95_us,query_p99_us,query_max_us,update_bytes,query_bytes,gen0,gen1,gen2,gc_pause_ms,checksum,query_checksum,wall_ms,short_present,long_absent,reacquired");
foreach(var test in scenarios)
{
    // Untimed warm-up for every mode, then five alternating orders.
    foreach(var mode in new[]{"base","clone","full"}) Run(test,mode,-1);
    double? expected=null,queryExpected=null;
    for(int trial=0;trial<5;trial++)
    foreach(var mode in (trial%2==0?new[]{"base","clone","full"}:new[]{"full","clone","base"}))
    {
        var result=Run(test,mode,trial);
        expected??=result.Checksum;
        if(result.Checksum!=expected) throw new InvalidDataException("Normal Core output changed across modes.");
        if(mode=="full")
        {
            queryExpected??=result.QueryChecksum;
            if(result.QueryChecksum!=queryExpected) throw new InvalidDataException("Periodic output changed across repeated input.");
        }
    }
}
return 0;

( double Checksum,double QueryChecksum ) Run(Scenario scenario,string mode,int trial)
{
    var inputs=scenario.Inputs;var keys=scenario.Keys;
    var engine=new TrackerEngine();
    var first=inputs[0].Receipt;var eligible=first+2_000_000_000L;
    var tick=first+10_000_000;
    long lastReceipt=0,lastCapture=0;
    var updates=new List<double>(inputs.Length);var cycles=new List<double>(checked((int)((inputs[^1].Receipt-first)/10_000_000+1)));
    long updateBytes=0,queryBytes=0;
    int ticks=0,total=0,present=0,absent=0,skipped=0;
    double checksum=0,queryChecksum=0;
    object? copied=null;
    bool shortPresent=false,longAbsent=false,reacquired=false;
    var pauseBefore=GC.GetTotalPauseDuration();
    var startingGc=new[]{GC.CollectionCount(0),GC.CollectionCount(1),GC.CollectionCount(2)};
    long wall=Stopwatch.GetTimestamp();
    foreach(var input in inputs)
    {
        if(input.Receipt<lastReceipt)throw new InvalidDataException("Receipt order");
        lastReceipt=input.Receipt;
        for(;tick<input.Receipt;tick+=10_000_000)
        {
            if(tick<eligible || lastCapture==0) continue;
            ticks++;
            if(mode=="base")continue;
            if(tick<lastCapture){skipped++;continue;}
            long bytes=GC.GetAllocatedBytesForCurrentThread();
            long begin=Stopwatch.GetTimestamp();
            foreach(var key in keys)
            {
                total++;
                if(mode=="clone")
                {
                    copied=engine.ClonePeriodicRobot(key.Team,key.Id);
                    if(copied is null) absent++;else present++;
                    GC.KeepAlive(copied);
                }
                else
                {
                    var q=engine.QueryPeriodicRobot(key.Team,key.Id,tick);
                    if(q.HasValue){present++;queryChecksum+=q.Value.X+q.Value.Y+q.Value.Speed;}
                    else absent++;
                    if (scenario.Name.StartsWith("synthetic",StringComparison.Ordinal))
                    {
                        if(key==keys[0] && tick-first==2_090_000_000L) shortPresent=q.HasValue;
                        if(keys.Length>1 && key==keys[1] && tick-first==4_100_000_000L) longAbsent=!q.HasValue;
                        if(keys.Length>1 && key==keys[1] && tick-first==4_400_000_000L) reacquired=q.HasValue;
                    }
                }
            }
            double cycleElapsed=Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
            queryBytes+=GC.GetAllocatedBytesForCurrentThread()-bytes;
            cycles.Add(cycleElapsed);
        }
        long allocated=GC.GetAllocatedBytesForCurrentThread();
        long start=Stopwatch.GetTimestamp();
        var result=engine.Update(input.Packet,settings);
        double elapsed=Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        if(input.Receipt>=eligible)
        {
            updateBytes+=GC.GetAllocatedBytesForCurrentThread()-allocated;
            updates.Add(elapsed);
        }
        foreach(var frame in result.CommittedFrames)
        {
            lastCapture=frame.DataTimestampNs;
            foreach(var robot in frame.Robots) checksum+=robot.XMm+robot.YMm+robot.VXMmPerS+robot.VYMmPerS;
        }
    }
    if(trial>=0)
    {
        var duration=Stopwatch.GetElapsedTime(wall).TotalMilliseconds;
        var pauses=(GC.GetTotalPauseDuration()-pauseBefore).TotalMilliseconds;
        string Avg(List<double> a)=>a.Count>0?a.Average().ToString("F3"):"NA";
        string Q(List<double> a,double p)=>a.Count>0?a.Order().ElementAt((int)Math.Floor((a.Count-1)*p+.5)).ToString("F3"):"NA";
        Console.WriteLine(string.Join(",",scenario.Name,keys.Length,trial,mode,updates.Count,ticks,total,present,absent,skipped,Avg(updates),Q(updates,.95),Q(updates,.99),Q(updates,1),Avg(cycles),Q(cycles,.95),Q(cycles,.99),Q(cycles,1),updateBytes,queryBytes,GC.CollectionCount(0)-startingGc[0],GC.CollectionCount(1)-startingGc[1],GC.CollectionCount(2)-startingGc[2],pauses.ToString("F3"),checksum,queryChecksum,duration.ToString("F3"),shortPresent,longAbsent,reacquired));
    }
    if(total!=present+absent) throw new InvalidDataException("Query count mismatch.");
    if(mode=="full" && (present==0 || (scenario.Keys.Length>1 && scenario.Name.StartsWith("synthetic") && absent==0))) throw new InvalidDataException("Expected actual predictions and expiry.");
    if(mode=="full" && scenario.Name.StartsWith("synthetic",StringComparison.Ordinal) &&
       (!shortPresent || (keys.Length>1 && (!longAbsent || !reacquired))))throw new InvalidDataException("Short gap/expiry/reacquisition mismatch.");
    return(checksum,queryChecksum);
}

static IEnumerable<Key> Keys(SSL_DetectionFrame f)
{
    foreach(var r in f.RobotsYellow.Where(r=>r.HasRobotId))yield return new(TrackerTeam.Yellow,r.RobotId);
    foreach(var r in f.RobotsBlue.Where(r=>r.HasRobotId))yield return new(TrackerTeam.Blue,r.RobotId);
}
static Scenario Synthetic(int n)
{
    var keys=Enumerable.Range(0,n).Select(i=>new Key(i<16?TrackerTeam.Yellow:TrackerTeam.Blue,(uint)(i%16))).ToArray();
    var inputs=new List<ReplayInput>();
    const long epoch=1_800_000_000_000_000_000L;
    for(int i=0;i<800;i++)
    {
        int camera=i%2;double t=i*.01;
        var d=new SSL_DetectionFrame {CameraId=(uint)camera,FrameNumber=(uint)i,TCapture=epoch/1e9+t,TSent=epoch/1e9+t+.010};
        for(int k=0;k<n;k++)
        {
            // 120ms blackout for one target, 1.2s blackout for another while the camera stream continues.
            if(k==0 && i%80>=40 && i%80<52 || k==1 && i>=300 && i<420)continue;
            var robot=new SSL_DetectionRobot {RobotId=keys[k].Id,Confidence=1,X=(float)(-3500+(k%8)*800+150*Math.Sin(t*3+k)),Y=(float)(-2200+(k/8)*1200+100*Math.Cos(t*2+k)),Orientation=.2f};
            if(keys[k].Team==TrackerTeam.Yellow)d.RobotsYellow.Add(robot);else d.RobotsBlue.Add(robot);
        }
        inputs.Add(new(epoch+i*10_000_000L+35_000_000L,new SSL_WrapperPacket{Detection=d}));
    }
    return new($"synthetic-{n}",inputs.ToArray(),keys);
}
record ReplayInput(long Receipt,SSL_WrapperPacket Packet);
record Key(TrackerTeam Team,uint Id);
record Scenario(string Name,ReplayInput[] Inputs,Key[] Keys);