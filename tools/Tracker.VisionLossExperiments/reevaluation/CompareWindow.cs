#:property PublishAot=false
#:property UseAppHost=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../Tracker/Tracker.Core/Tracker.Core.csproj
using System; using System.IO; using System.Linq; using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tracker.Core;
using SslGameLog;
using Google.Protobuf;
CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
var dir=args[0];
using var cfg=JsonDocument.Parse(File.ReadAllText(Path.Combine(dir,"settings.json")));
var j=new JsonSerializerOptions{PropertyNameCaseInsensitive=true};
j.Converters.Add(new JsonStringEnumConverter());
var settings=cfg.RootElement.GetProperty("ResolvedTrackerOptions").GetProperty("EngineSettings").Deserialize<TrackerEngineSettings>(j)!;
var opt=new TrackerRuntimeResolvedOptions{Enabled=true,EngineSettings=settings,PublisherOptions=new TrackerPublisherOptions{PublishUdp=false}};
var centers=new Dictionary<string,long>();
using var manifest=JsonDocument.Parse(File.ReadAllText(Path.Combine(dir,"clip-manifest.json")));
foreach(var item in manifest.RootElement.EnumerateArray()) centers.Add(item.GetProperty("name").GetString()!,long.Parse(item.GetProperty("gap_start_ns").GetString()!));
foreach(var l in File.ReadLines(Path.Combine(dir,"ClipCandidates.cs"))) if(l.TrimStart().StartsWith("(\"case-")){var p=l.Trim().Split('"',',');centers[p[1]]=long.Parse(p[3].Trim().TrimEnd('L',')',';'));}
Console.WriteLine("case,rel_ms,nearest_ms,arrival_error_mm,periodic_error_mm,arrival_present,periodic_present,er_present,last_raw_age_ms,arrival_raw_mm,periodic_raw_mm,er_raw_mm,arrival_speed,periodic_speed,er_speed,new_raw,wire_time_ahead_raw_ms,observation_error_mm,observed_present");
foreach(var path in Directory.GetFiles(dir,"*.log.gz").Order()){
 var name=Path.GetFileName(path).Replace(".log.gz","");
 if(!centers.TryGetValue(name,out long center)) continue;
 uint id=name.StartsWith("case-F")?14u:8u;
 string erName=name.StartsWith("case-A")?"case-A-run1":name;
 var er=File.ReadLines(Path.Combine(dir,erName+".robots.csv")).Skip(1).Select(l=>l.Split(',')).Where(r=>r[5]=="1"&&uint.Parse(r[6])==id).ToDictionary(r=>r[2]);
 var erFrames=File.ReadLines(Path.Combine(dir,erName+".frames.csv")).Skip(1).Select(l=>l.Split(',')).Select(r=>(ns:long.Parse(r[0]),f:er.GetValueOrDefault(r[2]))).ToArray();
 var aClock=new Clock();var pClock=new Clock();var a=new Sink();var p=new Sink();var pStore=new TrackedSnapshotStore();
 var ac=new TrackerCoordinator(new TrackerEngine(),new("arrival","a"),opt,new(),a,[],false,aClock);
 var pc=new TrackerCoordinator(new TrackerEngine(),new("periodic","p"),opt,pStore,p,[],true,pClock);
 long tick=0,first=0,lastRaw=0;double rawX=0,rawY=0,rawCapture=0;bool newRaw=false;int count=0,ec=0;
 using var file=File.OpenRead(path);
 foreach(var rec in SslGameLogReader.ReadVisionRecords(file,true)){
  var now=rec.ReceiverTimestampNs;if(first==0){first=now;tick=(now/10_000_000+1)*10_000_000;}
  for(;tick<now;tick+=10_000_000)Emit(tick);
  var packet=SSL_WrapperPacket.Parser.ParseFrom(rec.Payload);
  var d=packet.Detection;
  if(d?.RobotsYellow.FirstOrDefault(r=>r.RobotId==id) is {} r){lastRaw=now;rawX=r.X/1000d;rawY=r.Y/1000d;rawCapture=d.TCapture;newRaw=true;}
  var stamp=(now-first)/100;aClock.T=pClock.T=stamp;
  var rx=DateTimeOffset.UnixEpoch.AddTicks(now/100);
  ac.ProcessPacket(packet,rx,monotonicReceivedTimestamp:stamp);
  pc.ProcessPacket(packet,rx,monotonicReceivedTimestamp:stamp);
  count++;
 }
 Console.Error.WriteLine($"{name}: input={count}");
 void Emit(long t){
  pClock.T=(t-first)/100;pc.PublishPeriodic();
  if(Math.Abs(t-center)>1_500_000_000)return;
  while(ec+1<erFrames.Length&&erFrames[ec+1].ns<=t)ec++;
  var erNow=erFrames[ec];if(ec+1<erFrames.Length&&Math.Abs(erFrames[ec+1].ns-t)<Math.Abs(erNow.ns-t))erNow=erFrames[ec+1];
  if(Math.Abs(erNow.ns-t)>15_000_000)return;
  var x=a.Latest?.Robots.SingleOrDefault(r=>r.RobotId.Id==id&&r.RobotId.Team.ToString().Contains("Yellow",StringComparison.OrdinalIgnoreCase));
  var y=p.Latest?.Robots.SingleOrDefault(r=>r.RobotId.Id==id&&r.RobotId.Team.ToString().Contains("Yellow",StringComparison.OrdinalIgnoreCase));
  var e=erNow.f;var o=pStore.GetSnapshot().LatestFrame?.Robots.SingleOrDefault(r=>r.RobotId==id&&r.Team==TrackerTeam.Yellow);
  double? ex=e==null?null:double.Parse(e[7]),ey=e==null?null:double.Parse(e[8]);
  double? D(double? ax,double? ay,double? bx,double? by)=>ax.HasValue&&ay.HasValue&&bx.HasValue&&by.HasValue?double.Hypot((ax.Value-bx.Value)*1000,(ay.Value-by.Value)*1000):null;
  double? S(TrackedRobot? r)=>r==null?null:double.Hypot(r.Vel.X,r.Vel.Y);
  Console.WriteLine(string.Join(",",name,(t-center)/1e6,(erNow.ns-t)/1e6,D(x?.Pos.X,x?.Pos.Y,ex,ey),D(y?.Pos.X,y?.Pos.Y,ex,ey),x!=null,y!=null,e!=null,(t-lastRaw)/1e6,D(x?.Pos.X,x?.Pos.Y,rawX,rawY),D(y?.Pos.X,y?.Pos.Y,rawX,rawY),D(ex,ey,rawX,rawY),S(x),S(y),e==null?null:double.Hypot(double.Parse(e[9]),double.Parse(e[10])),newRaw,p.Latest==null?null:(p.Latest.Timestamp-rawCapture)*1000,D(o?.XMm/1000,o?.YMm/1000,ex,ey),o!=null));
  newRaw=false;
 }
}
sealed class Clock:TimeProvider{public long T;public override long TimestampFrequency=>TimeSpan.TicksPerSecond;public override long GetTimestamp()=>T;}
sealed class Sink:ITrackerPacketPublisher{public TrackedFrame? Latest;public void ApplyConfiguration(TrackerPublisherOptions options){}public void Publish(TrackerWrapperPacket packet)=>Latest=TrackerWrapperPacket.Parser.ParseFrom(packet.ToByteArray()).TrackedFrame;}
