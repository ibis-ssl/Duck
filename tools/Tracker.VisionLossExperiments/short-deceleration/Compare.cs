#:property PublishAot=false
#:property UseAppHost=false
#:project ../../../SslGameLog/SslGameLog.csproj
#:project ../../../Tracker/Tracker.Core/Tracker.Core.csproj

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Vec = System.Numerics.Vector2;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using SslGameLog;
using Tracker.Core;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--self-test"])
{
    Brake.SelfTest();
    return;
}
if (args.Length < 4 || (args.Length - 1) % 3 != 0)
    throw new ArgumentException("settings.json (clip.log.gz yellowRobotId excludedCenterSeconds) ... | --self-test");

using var document = JsonDocument.Parse(File.ReadAllText(args[0]));
var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
json.Converters.Add(new JsonStringEnumConverter());
var settings = document.RootElement.GetProperty("ResolvedTrackerOptions").GetProperty("EngineSettings")
    .Deserialize<TrackerEngineSettings>(json) ?? throw new InvalidDataException("EngineSettings");
var options = new TrackerRuntimeResolvedOptions { Enabled = true, EngineSettings = settings,
    PublisherOptions = new TrackerPublisherOptions { PublishUdp = false } };
var scores = new List<Result>();
int excluded = 0;
for (int arg = 1; arg < args.Length; arg += 3)
{
    uint id = uint.Parse(args[arg+1]);
    using var file = File.OpenRead(args[arg]);
    var packets = SslGameLogReader.ReadVisionRecords(file, args[arg].EndsWith(".gz", StringComparison.Ordinal))
        .Select(r => new RecordedPacket(r.ReceiverTimestampNs, SSL_WrapperPacket.Parser.ParseFrom(r.Payload))).ToArray();
    var first = packets[0].Rx;
    var center = first / 1e9 + double.Parse(args[arg+2]);
    var history = new List<Point>();
    var rows = new List<(int Packet, Point Point)>();
    for (int i = 0; i < packets.Length; i++)
    {
        var d = packets[i].Packet.Detection;
        if (d == null) continue;
        if (d.CameraId != 0) throw new InvalidDataException("This trial evaluates single-camera clips only.");
        var robots = d.RobotsYellow.Where(r => r.HasRobotId && r.RobotId == id).ToArray();
        if (robots.Length == 1)
            rows.Add((i, new Point(d.TCapture, new Vec(robots[0].X,robots[0].Y) / 1000)));
    }
    // 選定は入力の時刻と存在だけで行う。位置・誤差・発動有無で窓を選ばない。
    double lastEnd = double.NegativeInfinity;
    int before = scores.Count, excludedBefore = excluded;
    for (int i = 0; i < rows.Count; i++)
    {
        var (anchor, at) = rows[i];
        if (history.Count > 0 && (at.T <= history[^1].T || at.T-history[^1].T > .050)) history.Clear();
        history.Add(at);
        history.RemoveAll(p => p.T<at.T-.250);
        if ((packets[anchor].Rx-first) / 1e9 < 2 || !Brake.Intervals(history,out var h)) continue;
        int f = i+1;
        for (; f<rows.Count && rows[f].Point.T-at.T < .040; f++) { }
        if (f >= rows.Count) continue;
        var (target, truth) = rows[f];
        if (truth.T-at.T > .080 || h.Oldest <= lastEnd || !(truth.T < center-1.5 || h.Oldest > center+1.5)) continue;
        if (rows.Skip(i+1).Take(f-i).Select((x,k) => x.Point.T-rows[i+k].Point.T).Any(d=>d<=0 || d>.050)) continue;
        lastEnd=truth.T;
        // 毎回クリップ先頭から再構成。anchorの後はtargetを採点し終えるまで一切入力しない。
        var clock = new Clock();
        var sink = new Sink();
        var tracker = new TrackerCoordinator(new TrackerEngine(),new("trial","same-input"),options,new(),sink,[],true,clock);
        for (int j=0;j<=anchor;j++) Feed(j,packets[j].Rx);
        var initial = Query(packets[anchor].Rx);
        if (initial == null) {excluded++;continue;}
        double ahead = truth.T-initial.Timestamp;
        if (ahead <= .015) {excluded++;continue;}
        long when = checked(packets[anchor].Rx + (long)Math.Round(ahead*1e9));
        var frame = Query(when);
        if (frame == null || Math.Abs(frame.Timestamp-truth.T)>1e-6) {excluded++;continue;}
        var output = Find(frame);
        if (output == null) {excluded++;continue;}
        var candidate = Brake.Apply(output, h, frame.Timestamp);
        // 実際のprotobufを往復し、対象以外の全フィールドと非発動時のバイト列も比較する。
        var changed = frame.Clone();
        int index = frame.Robots.IndexOf(output);
        changed.Robots[index] = candidate;
        var wire = TrackedFrame.Parser.ParseFrom(changed.ToByteArray());
        if (!wire.Robots[index].Equals(candidate)) throw new InvalidDataException("changed robot");
        if (ReferenceEquals(candidate, output) && !wire.ToByteArray().SequenceEqual(frame.ToByteArray()))
            throw new InvalidDataException("inactive wire changed");
        wire.Robots[index]=output;
        if (!wire.Equals(frame)) throw new InvalidDataException("unrelated wire changed");
        var baseline = Pos(output);
        var trial = Pos(candidate);
        var speed = Vel(output);
        var candidateSpeed = Vel(candidate);
        bool active = !output.Equals(candidate);
        // 同じ次の検出を両方式に戻す。人工的な非受信区間を設けた場合も単調時刻を維持する。
        long restoredAt = Math.Max(when+1000,packets[target].Rx);
        Feed(target,restoredAt);
        var recoveryFrame = Query(restoredAt+1_000_000);
        var recovered = Find(recoveryFrame);
        var resumedHistory = new List<Point>();
        if (truth.T-at.T <= .050) resumedHistory.AddRange(history);
        resumedHistory.Add(truth);
        var resumedTrial = recovered != null && Brake.Intervals(resumedHistory,out var resumed)
            ? Brake.Apply(recovered,resumed,recoveryFrame!.Timestamp) : recovered;
        double? jump = recovered == null ? null : Vec.Distance(baseline,Pos(recovered))*1000;
        double? trialJump = resumedTrial == null ? null : Vec.Distance(trial,Pos(resumedTrial))*1000;
        var observed = (truth.P-at.P)/(float)(truth.T-at.T);
        string motion = observed.Length()<.10 ? "stop" : Vec.Dot(h.Now,observed)<0 ? "reverse" :
            observed.Length()>h.Now.Length() ? "accelerate" : "decelerate";
        scores.Add(new Result(active,motion,Vec.Distance(baseline,truth.P)*1000,Vec.Distance(trial,truth.P)*1000,
            jump,trialJump,Vec.Distance(speed,candidateSpeed),(restoredAt-packets[target].Rx)/1e6));
        void Feed(int index,long rx)
        {
            clock.T=(rx-first)/100;
            tracker.ProcessPacket(packets[index].Packet, DateTimeOffset.UnixEpoch.AddTicks(rx/100),monotonicReceivedTimestamp:clock.T);
        }
        TrackedFrame? Query(long rx) { clock.T=(rx-first)/100; sink.Frame=null; tracker.PublishPeriodic(); return sink.Frame; }
        TrackedRobot? Find(TrackedFrame? fr)=>fr?.Robots.SingleOrDefault(r=>r.RobotId.Team==Team.Yellow && r.RobotId.Id==id);
    }
    Console.WriteLine($"clip={(arg-1)/3+1} scored={scores.Count-before} clock_or_visibility_excluded={excluded-excludedBefore}");
}
Print("all",scores);
Print("active",scores.Where(s=>s.Active));
foreach(var motion in new[]{"stop","reverse","accelerate","decelerate"})
{
    Print("all_"+motion,scores.Where(s=>s.Motion==motion));
    Print("active_"+motion,scores.Where(s=>s.Active && s.Motion==motion));
}
Console.WriteLine($"clock_or_visibility_excluded={excluded}");
static Vec Pos(TrackedRobot r)=>new(r.Pos.X,r.Pos.Y);
static Vec Vel(TrackedRobot r)=>new(r.Vel.X,r.Vel.Y);
static void Print(string name,IEnumerable<Result> source)
{
    var a=source.ToArray(); if (a.Length==0) {Console.WriteLine($"{name} n=0");return;}
    var j=a.Where(x=>x.Jump.HasValue).ToArray();
    double Q(IEnumerable<double> data,double q){var v=data.Order().ToArray(); return v.Length==0?double.NaN:v[(int)Math.Round((v.Length-1)*q)];}
    Console.WriteLine($"{name} n={a.Length} better={a.Count(x=>x.Trial<x.Base)} worse={a.Count(x=>x.Trial>x.Base)} "+
        $"p50_mm={Q(a.Select(x=>x.Base),.5):F2}/{Q(a.Select(x=>x.Trial),.5):F2} "+
        $"p95_mm={Q(a.Select(x=>x.Base),.95):F2}/{Q(a.Select(x=>x.Trial),.95):F2} "+
        $"largest_signed_error_change_mm={a.Max(x=>x.Trial-x.Base):F2} recovery_n={j.Length} "+
        $"recovery_step_p95_mm={Q(j.Select(x=>x.Jump!.Value),.95):F2}/{Q(j.Select(x=>x.TrialJump!.Value),.95):F2} "+
        $"max_speed_change_mps={a.Max(x=>x.SpeedChange):F3} max_artificial_delay_ms={a.Max(x=>x.Delay):F2}");
}
record RecordedPacket(long Rx, SSL_WrapperPacket Packet);
record struct Point(double T,Vec P);
record struct Intervals(double Oldest,double Last,Vec Old,Vec Previous,Vec Now,double RecentDt,double PreviousDt);
record Result(bool Active,string Motion,double Base,double Trial,double? Jump,double? TrialJump,double SpeedChange,double Delay);
sealed class Clock : TimeProvider
{
    public long T;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => T;
}
sealed class Sink : ITrackerPacketPublisher
{
    public TrackedFrame? Frame;
    public void ApplyConfiguration(TrackerPublisherOptions options) { }
    public void Publish(TrackerWrapperPacket packet) => Frame=TrackerWrapperPacket.Parser.ParseFrom(packet.ToByteArray()).TrackedFrame;
}
static class Brake
{
    internal static bool Intervals(IReadOnlyList<Point> history,out Intervals result)
    {
        result=default;
        int a=history.Count-1;
        if (a<3) return false;
        int Previous(int start){int j=start-1;while(j>=0 && history[start].T-history[j].T<.040)j--;return j;}
        int b=Previous(a); if(b<0)return false;
        int c=Previous(b); if(c<0)return false;
        int d=Previous(c); if(d<0)return false;
        double D(int i,int j)=>history[i].T-history[j].T;
        if(D(a,b)>.080 || D(b,c)>.080 || D(c,d)>.080)return false;
        Vec V(int i,int j)=>(history[i].P-history[j].P)/(float)D(i,j);
        result=new(history[d].T,history[a].T,V(c,d),V(b,c),V(a,b),D(a,b),D(b,c));
        return true;
    }
    // 送信用ロボットだけを複製して変更する。内部状態・寿命・球・角度・他の機体を保持する。
    // 80 ms以降の復帰方式はこの試作の判定外。既定出力へ戻した時の境界は運用前に検討が必要。
    internal static TrackedRobot Apply(TrackedRobot robot,Intervals h,double query)
    {
        double dt=query-h.Last, now=h.Now.Length(), previous=h.Previous.Length();
        var velocity=new Vec(robot.Vel.X,robot.Vel.Y);
        double speed=velocity.Length();
        if(dt<=0 || dt>.080001 || speed<=.2 || !(now<previous && previous<h.Old.Length()) ||
           Vec.Dot(h.Previous,h.Now)<=0) return robot;
        double decel=2*(previous-now)/(h.RecentDt+h.PreviousDt);
        double braking=Math.Min(dt,speed/decel);
        var direction=Vec.Normalize(velocity);
        var removed=(float)(decel*braking*(dt-.5*braking));
        var trial=robot.Clone();
        trial.Pos.X-=direction.X*removed; trial.Pos.Y-=direction.Y*removed;
        trial.Vel.X=direction.X*(float)Math.Max(0,speed-decel*dt);
        trial.Vel.Y=direction.Y*(float)Math.Max(0,speed-decel*dt);
        return trial;
    }
    internal static void SelfTest()
    {
        var robot=new TrackedRobot { Pos=new(){X=1,Y=2},Vel=new(){X=1,Y=0},Orientation=.3f };
        var h=new Intervals(0,.15,new(2,0),new(1.5f,0),new(1,0),.05,.05);
        var output=Apply(robot,h,.21);
        Check(Math.Abs(output.Pos.X-.982)<1e-6 && Math.Abs(output.Vel.X-.4)<1e-6,"braking");
        Check(robot.Pos.X==1 && robot.Vel.X==1 && output.Pos.Y==2 && output.Orientation==robot.Orientation,"clone");
        Check(ReferenceEquals(robot,Apply(robot,h with { Now=new(1.6f,0) },.21)),"already accelerating");
        Check(ReferenceEquals(robot,Apply(robot,h with { Now=new(-1,0) },.21)),"already reversing");
        Check(ReferenceEquals(robot,Apply(robot,h with { Old=h.Previous },.21)),"steady");
        Check(ReferenceEquals(robot,Apply(robot,h,.25)),"outside short horizon");
        Check(Apply(robot,h with { PreviousDt=.005, RecentDt=.005 },.21).Vel.X==0,"no reverse overshoot");
        Check(!Intervals(new[]{new Point(1,default),new(1.1,default),new(1.2,default),new(1.3,default)},out _),"history spacing");
        Check(Intervals(new[]{new Point(0,default),new(.05,new(.1f,0)),new(.10,new(.175f,0)),new(.15,new(.225f,0))},out var actual)
            && actual.Old.Length()>actual.Previous.Length() && actual.Previous.Length()>actual.Now.Length(),"history order");
        // 過去が同じなら未来の急停止と再加速を識別できない。距離の改善と悪化を両方残す。
        float baseline = robot.Pos.X;
        float trial = output.Pos.X;
        Check(Math.Abs(trial-.96f)<Math.Abs(baseline-.96f), "future stops");
        Check(Math.Abs(trial-.93f)<Math.Abs(baseline-.93f), "future reverses");
        Check(Math.Abs(trial-1.03f)>Math.Abs(baseline-1.03f), "future accelerates");
        Console.WriteLine("self-test: 12/12");
        static void Check(bool ok,string label){if(!ok)throw new InvalidOperationException(label);}
    }
}
