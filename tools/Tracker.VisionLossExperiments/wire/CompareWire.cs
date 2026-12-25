#:property PublishAot=false
#:property UseAppHost=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../SslProto/SslProto.csproj
#:project ../../../Tracker/Tracker.Core/Tracker.Core.csproj
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using SslGameLog;
using Tracker.Core;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 2) return 2;
bool verifyPeek = !args.Contains("--no-oracle");
using var config = JsonDocument.Parse(File.ReadAllText(args[0]));
var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
json.Converters.Add(new JsonStringEnumConverter());
var settings = config.RootElement.GetProperty("ResolvedTrackerOptions").GetProperty("EngineSettings")
    .Deserialize<TrackerEngineSettings>(json)!;
if (!settings.PublishOnCameraArrival) throw new InvalidDataException("Camera arrival mode required.");
var options = new TrackerRuntimeResolvedOptions{Enabled=true,EngineSettings=settings,
    PublisherOptions=new TrackerPublisherOptions{PublishUdp=false}};
Console.WriteLine("case,mode,rx_ns,frame,timestamp,present,x_m,y_m,vx_mps,vy_mps,observation_ns");
foreach (var path in args.Skip(1).Where(arg => arg != "--no-oracle"))
{
    var name = Path.GetFileName(path).Replace(".log.gz","");
    var generator = new TrackerPacketGenerator("DUCK-BASELINE","offline-base");
    var experimentGenerator = new TrackerPacketGenerator("DUCK-ROBOT-ONLY-EXPERIMENT","offline-query");
    var baselineSink = new Sink();
    var experimentSink = new Sink();
    var baselineStore = new TrackedSnapshotStore();
    var experimentStore = new TrackedSnapshotStore();
    var baseline = new TrackerCoordinator(new TrackerEngine(),generator,options,baselineStore,baselineSink,[]);
    var experiment = new TrackerCoordinator(new TrackerEngine(),experimentGenerator,options,experimentStore,experimentSink,[],
        experimentalRobotOnly:true);
    long first=0,lastReceipt=0,tick=0;
    long? offset=null;
    long baselineFrames=0,ticks=0,fast=0,fallback=0,missingTarget=0;
    uint? camera=null;
    uint lastFrame=0;
    using var stream=File.OpenRead(path);
    foreach(var record in SslGameLogReader.ReadVisionRecords(stream,true))
    {
        var now=record.ReceiverTimestampNs;
        if(now<lastReceipt)throw new InvalidDataException("Arrival order.");
        lastReceipt=now;
        if(first==0){first=now;tick=(now/10_000_000+1)*10_000_000;}
        for(;tick<now;tick+=10_000_000)
        {
            if(tick-first<4_000_000_000L||!offset.HasValue)continue;
            var previous=experimentSink.Count;
            var query=experiment.PublishExperimentalRobotFrame(tick-offset.Value,tick,verifyPeek:verifyPeek);
            if(query is null)continue;
            Require(experimentSink.Count==previous+1,"Periodic publish count.");
            var wire=experimentSink.Last!;
            Require(wire.SourceName=="DUCK-ROBOT-ONLY-EXPERIMENT","Experiment source.");
            var frame=wire.TrackedFrame;
            Require(frame.FrameNumber==++lastFrame&&frame.Timestamp==tick/1e9,"Wire identity.");
            Require(frame.Balls.Count==0&&frame.KickedBall is null&&frame.Robots.Count==query.Count,"Robot-only payload.");
            foreach(var q in query)
            {
                Require(q.ObservationNs+offset.Value<=tick,"No future observation.");
                if(q.UsedPeek)fast++;else fallback++;
            }
            var observation=query.SingleOrDefault(q=>q.Robot.Team==TrackerTeam.Yellow&&q.Robot.RobotId==8)?.ObservationNs;
            if(!observation.HasValue)missingTarget++;
            ticks++;
            Emit("periodic",tick,frame,observation+offset.Value);
            // 二重照会で別の送信・状態変更が起こらないこと。
            Require(experiment.PublishExperimentalRobotFrame(tick-offset.Value,tick,verifyPeek) is null
                && experimentSink.Count==previous+1,"Duplicate periodic publication.");
        }
        var packet=SSL_WrapperPacket.Parser.ParseFrom(record.Payload);
        if(packet.Detection is { } d)
        {
            if(camera.HasValue&&camera.Value!=d.CameraId)throw new InvalidDataException("Single camera experiment.");
            camera=d.CameraId;
            if(now-first<4_000_000_000L&&d.TCapture>0&&d.TSent>=d.TCapture)
            {
                long sample=now-(long)Math.Round(d.TSent*1e9);
                offset=offset.HasValue?Math.Min(offset.Value,sample):sample;
            }
        }
        var rx=DateTimeOffset.UnixEpoch.AddTicks(now/100);
        var baseCount=baselineSink.Count;
        var expCount=experimentSink.Count;
        var a=baseline.ProcessPacket(packet,rx);
        var b=experiment.ProcessPacket(packet,rx);
        Require(a.CommittedFrames.Count==b.CommittedFrames.Count,"Committed frame count.");
        Require(baselineSink.Count==baseCount+a.CommittedFrames.Count,"Baseline publisher unchanged.");
        Require(experimentSink.Count==expCount,"No reception-triggered experiment packet.");
        for(int i=0;i<a.CommittedFrames.Count;i++)
        {
            var frameA=generator.Generate(a.CommittedFrames[i]).ToByteArray();
            var frameB=generator.Generate(b.CommittedFrames[i]).ToByteArray();
            Require(frameA.AsSpan().SequenceEqual(frameB),"Periodic query mutated source history.");
            Require(frameA.AsSpan().SequenceEqual(baselineSink.Last!.ToByteArray()),"Default generator packet mismatch.");
            baselineFrames++;
            if(now-first>=4_000_000_000L)Emit("baseline",now,baselineSink.Last!.TrackedFrame,null);
        }
    }
    Require(experimentStore.GetSnapshot().PublishSuccessCount==experimentSink.Count,"Experiment publish diagnostics.");
    Require(baselineStore.GetSnapshot().PublishSuccessCount==baselineSink.Count,"Baseline publish diagnostics.");
    Console.Error.WriteLine($"{name} baseline_frames={baselineFrames} period_packets={ticks} peek={fast} copied={fallback} target_absent={missingTarget}");
    void Emit(string mode,long time,TrackedFrame frame,long? observation)
    {
        var r=frame.Robots.SingleOrDefault(r=>r.RobotId.Id==8&&r.RobotId.Team.ToString().Contains("Yellow",StringComparison.OrdinalIgnoreCase));
        Console.WriteLine(string.Join(",",name,mode,time,frame.FrameNumber,frame.Timestamp.ToString("R"),r is not null,
            r?.Pos.X.ToString("R"),r?.Pos.Y.ToString("R"),r?.Vel.X.ToString("R"),r?.Vel.Y.ToString("R"),observation));
    }
}
return 0;
static void Require(bool condition,string message){if(!condition)throw new InvalidDataException(message);}

sealed class Sink : IRobotOnlyExperimentSink
{
    public int Count {get; private set;}
    public TrackerWrapperPacket? Last {get; private set;}
    public void ApplyConfiguration(TrackerPublisherOptions options)
    {
        if(options.PublishUdp)throw new InvalidOperationException("No network in this experiment.");
    }
    public void Publish(TrackerWrapperPacket packet)
    {
        Last=TrackerWrapperPacket.Parser.ParseFrom(packet.ToByteArray());
        Count++;
    }
}
