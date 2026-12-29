#:property PublishAot=false
#:property UseAppHost=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../Tracker/Tracker.Core/Tracker.Core.csproj
using Google.Protobuf;
using System;using System.IO;using System.Linq;using System.Collections.Generic;using System.Globalization;using System.Text.Json;using System.Text.Json.Serialization;using System.Security.Cryptography;using System.IO.Compression;using System.Buffers.Binary;using Tracker.Core;using SslGameLog;
CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
var log=args[0];var cfg=JsonDocument.Parse(File.ReadAllText(args[1]));var opts=new JsonSerializerOptions{PropertyNameCaseInsensitive=true};opts.Converters.Add(new JsonStringEnumConverter());var settings=cfg.RootElement.GetProperty("ResolvedTrackerOptions").GetProperty("EngineSettings").Deserialize<TrackerEngineSettings>(opts)!;
bool embedded=args.Length==2;
var packets=new List<(long t,byte[] payload)>();var refs=new Dictionary<string,List<RF>>();var cams=new Dictionary<uint,int>();var typeCounts=new Dictionary<int,int>();
if(embedded){
 using var st=File.OpenRead(log);using var gz=new GZipStream(st,CompressionMode.Decompress); byte[] header=new byte[16];gz.ReadExactly(header);
 if(!header.AsSpan(0,12).SequenceEqual("SSL_LOG_FILE"u8))throw new Exception("header");
 while(true){int n=gz.ReadAtLeast(header,16,false);if(n==0)break;if(n<16){Console.WriteLine("partial input tail");break;}
 long t=BinaryPrimitives.ReadInt64BigEndian(header);int type=BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8)), len=BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12));
 if(len<0||len>16*1024*1024)throw new Exception("length"); byte[] payload=new byte[len]; if(gz.ReadAtLeast(payload,len,false)<len){Console.WriteLine("partial record tail");break;}
 typeCounts[type]=typeCounts.GetValueOrDefault(type)+1;
 if(type==4)packets.Add((t,payload));
 else if(type==5){var p=TrackerWrapperPacket.Parser.ParseFrom(payload);if(p.TrackedFrame!=null){var key=p.SourceName+"|"+p.Uuid;if(!refs.TryGetValue(key,out var list))refs[key]=list=[];list.Add(ToFrame(p.TrackedFrame,t,null));}}
 }
}else{
 var rows=File.ReadLines(args[2]).Skip(1).Select(l=>l.Split(',')).ToArray();
 using var st=File.OpenRead(log);int i=0;foreach(var p in SslGameLogReader.ReadVisionRecords(st,true)){if(i>=rows.Length||!rows[i][5].Equals(Convert.ToHexString(SHA256.HashData(p.Payload)),StringComparison.OrdinalIgnoreCase))throw new Exception("receiver payload mismatch "+i);packets.Add((long.Parse(rows[i++][0]),p.Payload));}if(i!=rows.Length)throw new Exception("receiver count mismatch");
 var framepath=args[3];var robotpath=args[4];var kv=File.ReadAllText(args[5]).Split(' ',StringSplitOptions.RemoveEmptyEntries).Where(s=>s.Contains('=')).Select(s=>s.Trim().Split('=')).Where(s=>s.Length==2).ToDictionary(s=>s[0],s=>s[1]);
 long anchor=long.Parse(kv["captureAnchorOriginalNs"]),wall=long.Parse(kv["replayWallStartNs"]);
 var erRobots=File.ReadLines(robotpath).Skip(1).Select(l=>l.Split(',')).Where(r=>r[3]=="ER-FORCE").ToLookup(r=>r[2]);var list=new List<RF>();
 foreach(var r in File.ReadLines(framepath).Skip(1).Select(l=>l.Split(',')).Where(r=>r[3]=="ER-FORCE")){long rx=long.Parse(r[0]),gen=anchor+decimal.ToInt64(decimal.Parse(r[1])*1e9m)-wall;var bs=erRobots[r[2]].ToDictionary(b=>int.Parse(b[5])*100+int.Parse(b[6]),b=>new B(double.Parse(b[7]),double.Parse(b[8]),double.Parse(b[9]),double.Parse(b[10])));list.Add(new(rx,gen,bs,[]));}
 refs["ER-FORCE direct"]=list;
}
if(!packets.Select(p=>p.t).SequenceEqual(packets.Select(p=>p.t).Order()))throw new Exception("time regressed");
var stats=refs.ToDictionary(k=>k.Key,k=>new Stats(k.Value.OrderBy(x=>x.rx).ToArray()));var clock=new Clock();var sink=new Sink();var pc=new TrackerCoordinator(new TrackerEngine(),new("reeval","p"),new(){Enabled=true,EngineSettings=settings,PublisherOptions=new(){PublishUdp=false}},new TrackedSnapshotStore(),sink,[],true,clock);
long first=packets[0].t,tick=(first/10000000+1)*10000000; int prefix=0,ballPackets=0,ballObs=0,outputs=0,ballOut=0;int robotOut=0;long lastDetection=0;int globalRx100=0;long globalMax=0;var cameraRx=new Dictionary<uint,(long last,int count,long max)>();var gap=new Dictionary<uint,(double t,int gaps,int missing)>();
foreach(var p in packets){for(;tick<p.t;tick+=10000000){clock.T=(tick-first)/100;sink.F=null;pc.PublishPeriodic();if(sink.F is not {} f)continue;outputs++;ballOut+=f.Balls.Count;robotOut+=f.Robots.Count;if(tick-first<4000000000L)continue;
 var a=ToFrame(f,tick,null);foreach(var s in stats.Values){var b=s.Nearest(tick);if(b==null)continue;bool clean=!embedded&&prefix>0&&prefix<packets.Count&&Math.Min(b.rx,b.gen??b.rx)-packets[prefix-1].t>=1000000&&packets[prefix].t-Math.Max(b.rx,b.gen??b.rx)>=1000000&&tick-packets[prefix-1].t>=1000000&&packets[prefix].t-tick>=1000000;s.Add(a,b,clean);}
 }
 var packet=SSL_WrapperPacket.Parser.ParseFrom(p.payload);if(packet.Detection is {} d){if(lastDetection>0){var gd=p.t-lastDetection;globalMax=Math.Max(globalMax,gd);if(gd>=100000000)globalRx100++;}lastDetection=p.t;var cr=cameraRx.GetValueOrDefault(d.CameraId);var cg=cr.last>0?p.t-cr.last:0;cameraRx[d.CameraId]=(p.t,cr.count+(cg>=100000000?1:0),Math.Max(cr.max,cg));cams[d.CameraId]=cams.GetValueOrDefault(d.CameraId)+1;ballObs+=d.Balls.Count;if(d.Balls.Count>0)ballPackets++;var prev=gap.GetValueOrDefault(d.CameraId);gap[d.CameraId]=(d.TCapture,prev.gaps+(prev.t>0&&d.TCapture-prev.t>=.1?1:0),prev.missing+(d.Balls.Count==0?1:0));}
 clock.T=(p.t-first)/100;pc.ProcessPacket(packet,DateTimeOffset.UnixEpoch.AddTicks(p.t/100),monotonicReceivedTimestamp:clock.T);prefix++;}
Console.WriteLine($"input={packets.Count} duration={(packets[^1].t-first)/1e9:F3} cams={string.Join(';',cams.Select(x=>$"{x.Key}:{x.Value}"))} rawBallPackets={ballPackets} rawBalls={ballObs} outputs={outputs} robotOut={robotOut} ballOut={ballOut} types={string.Join(';',typeCounts.OrderBy(x=>x.Key).Select(x=>$"{x.Key}:{x.Value}"))}");
Console.WriteLine($"receiptGap100ms all={globalRx100} maxMs={globalMax/1e6:F3} byCam={string.Join(';',cameraRx.Select(x=>$"{x.Key}:{x.Value.count}/{x.Value.max/1e6:F3}"))}");
foreach(var (k,s) in stats)Console.WriteLine($"{k}: refFrames={s.Ref.Length} compare={s.n} common={s.d.Count} duckOnly={s.donly} erOnly={s.eonly} p95mm={Q(s.d,.95):F3} maxmm={Q(s.d,1):F3} over100={s.d.Count(x=>x>100)} clean={s.cd.Count} cleanP95={Q(s.cd,.95):F3} cleanMax={Q(s.cd,1):F3} cleanV95={Q(s.cv,.95):F6} cleanVMax={Q(s.cv,1):F6} cleanOver100={s.cd.Count(x=>x>100)} cleanOnly={s.cdo}/{s.ceo} ballPair={s.bd.Count} ballP95mm={Q(s.bd,.95):F3} ballMaxmm={Q(s.bd,1):F3} ballPresenceMismatch={s.bm}");
static double Q(List<double>a,double p)=>a.Count==0?double.NaN:a.Order().ElementAt((int)Math.Ceiling(a.Count*p)-1);
static RF ToFrame(TrackedFrame f,long t,long? gen)=>new(t,gen,f.Robots.Where(x=>x.RobotId!=null&&x.Pos!=null&&x.Vel!=null).GroupBy(x=>(int)x.RobotId.Team*100+(int)x.RobotId.Id).Where(g=>g.Count()==1).ToDictionary(g=>g.Key,g=>{var r=g.Single();return new B(r.Pos.X,r.Pos.Y,r.Vel.X,r.Vel.Y);}),f.Balls.Where(x=>x.Pos!=null).Select(x=>new B(x.Pos.X,x.Pos.Y,0,0)).ToArray());
record B(double x,double y,double vx,double vy);
record RF(long rx,long? gen,Dictionary<int,B> bots,B[] balls);
class Stats(RF[] rf){public RF[] Ref=rf;public int n,donly,eonly,cdo,ceo,bm,idx;public List<double>d=[],cd=[],cv=[],bd=[];
 public RF? Nearest(long t){if(Ref.Length==0)return null;while(idx+1<Ref.Length&&Ref[idx+1].rx<=t)idx++;var b=Ref[idx];if(idx+1<Ref.Length&&Math.Abs(Ref[idx+1].rx-t)<Math.Abs(b.rx-t))b=Ref[idx+1];return Math.Abs(b.rx-t)<=15000000?b:null;}
 public void Add(RF a,RF b,bool clean){n++;foreach(var (id,du) in a.bots){if(b.bots.TryGetValue(id,out var er)){double mm=1000*double.Hypot(du.x-er.x,du.y-er.y);d.Add(mm);if(clean){cd.Add(mm);cv.Add(double.Hypot(du.vx-er.vx,du.vy-er.vy));}}else{donly++;if(clean)cdo++;}}foreach(var id in b.bots.Keys)if(!a.bots.ContainsKey(id)){eonly++;if(clean)ceo++;}if(a.balls.Length==1&&b.balls.Length==1)bd.Add(1000*double.Hypot(a.balls[0].x-b.balls[0].x,a.balls[0].y-b.balls[0].y));if(embeddedBallKnown(b)&&((a.balls.Length==0)!=(b.balls.Length==0)))bm++;}
 static bool embeddedBallKnown(RF f)=>f.gen==null;
}
sealed class Clock:TimeProvider{public long T;public override long TimestampFrequency=>TimeSpan.TicksPerSecond;public override long GetTimestamp()=>T;}sealed class Sink:ITrackerPacketPublisher{public TrackedFrame? F;public void ApplyConfiguration(TrackerPublisherOptions o){}public void Publish(TrackerWrapperPacket p)=>F=TrackerWrapperPacket.Parser.ParseFrom(p.ToByteArray()).TrackedFrame;}
