extern alias Parent;
using Tracker.Core;
using Ref=Parent::Tracker.Core;
using System.Globalization;
CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
var cfg=new TrackerEngineSettings{ReorderWindowNs=0,MergeWindowNs=0};
var prev=new Ref.TrackerEngineSettings{ReorderWindowNs=0,MergeWindowNs=0};
var dtList=args[0].Split(',').Select(int.Parse);
var dropList=args[1].Split(',').Select(int.Parse);
var sigmaList=args[2].Split(',').Select(double.Parse);
int seed0=int.Parse(args[3]),count=int.Parse(args[4]);
var labels=args[5].Split(',');
var noCommand=Environment.GetEnvironmentVariable("COMMAND_MODE")=="none";
var allCameras=Environment.GetEnvironmentVariable("DROP_MODE")=="all";
var pulses=args.Length>6?args[6].Split(',').Select(int.Parse).ToArray():[0,13];
Console.WriteLine("scenario,interval,missingCamera,noise,firstCamera,offset,pulse,missingMs,seed,preCount,preSq0,preSq1,blindCount,blindSq0,blindSq1,recoverCount,recoverSq0,recoverSq1,lateCount,lateSq0,lateSq1,over0,over1,long0,long1,half0,half1,sustained0,sustained1,halfTrue,changed,firstSeen0,firstSeen1,smallBefore0,smallBefore1,peak0,peak1,gapXY0,gapXY1,postXY0,postXY1,lateXY0,lateXY1,gapJump0,gapJump1,maxStepExcess0,maxStepExcess1,lateChanged,maxOutputPositionDelta,maxOutputVelocityDelta");
foreach(var dt in dtList)
foreach(var gap in dropList)
foreach(var sigma in sigmaList)
foreach(var kick in pulses)
foreach(var scenario in labels)
foreach(int missing in allCameras? new[]{2} : new[]{0,1})
for(int seed=seed0;seed<seed0+count;seed++){
 int phase=0,offset=0;
 if(args.Length>7){phase=(seed-seed0)%2;offset=4*((seed-seed0)%3-1);}
 var rnd=new Random(seed);
 var b=noCommand?new Ref.TrackerEngine():new Ref.TrackerEngine(Ref.TrackerTeam.Blue);
 var a=noCommand?new TrackerEngine():new TrackerEngine(TrackerTeam.Blue);
 var meters=new[]{new Counter(),new Counter()};
 int release=((420+dt-1)/dt)*dt;
 double trueAcc=scenario switch {"release"=>4000,"slow"=>1800,"fast"=>5500,"running"=>4000,"braking"=>6000,"reverse"=>4000,"against"=>2500,_=>0};
 double fromSpeed=scenario switch {"braking"=>1400,"reverse"=>800,_=>0};
 double goal=scenario switch {"braking"=>600,"reverse"=>-800,"against"=>-1000,_=>1000};
 var changed=0;
 int lateChanged=0; double maxPosDelta=0,maxSpeedDelta=0;
 double lastTrueX=0; var haveLast=false;
 var both=Math.Abs(missing)>1;
 for(int t=0;t<=release+720;t+=dt){
   var camera=(t/dt)%2^phase;
   double begin=scenario=="running"?release-120:release;
   var sec=Math.Max(0,(t-begin)/1000d);
   var targetChange=goal-fromSpeed;
   var clamped=Math.Min(sec,trueAcc==0?0:Math.Abs(targetChange)/trueAcc);
   var sign=Math.Sign(targetChange);
   double x=fromSpeed*(t-begin)/1000d+sign*trueAcc*.5*clamped*clamped+targetChange*(sec-clamped);
   double vx=fromSpeed+trueAcc*clamped*sign;
   if(scenario=="hold"){x=0;vx=0;}
   double y=t==release-2*dt?kick:0;
   var frame=new SSL_DetectionFrame { CameraId=(uint)camera,TCapture=(600+t)/1000d,TSent=(600+t)/1000d };
   var nx=Noise(rnd,sigma);var ny=Noise(rnd,sigma);
   var inGap=t>release&&t<=release+gap;
   if(!inGap||(camera!=missing&&!both))
     frame.RobotsBlue.Add(new SSL_DetectionRobot{RobotId=0,Orientation=0,Confidence=1,X=(float)(x+nx+(camera==1?offset:0)),Y=(float)(y+ny)});
   var packet=new SSL_WrapperPacket{ Detection=frame };
   var q=b.Update(packet,prev).CommittedFrames.Single().Robots.Single();
   var p=a.Update(packet,cfg).CommittedFrames.Single().Robots.Single();
   if(q.XMm!=p.XMm||q.YMm!=p.YMm||q.VXMmPerS!=p.VXMmPerS||q.VYMmPerS!=p.VYMmPerS){
     changed++;
     if(t>release+gap+2*dt)lateChanged++;
     maxPosDelta=Math.Max(maxPosDelta,double.Hypot(q.XMm-p.XMm,q.YMm-p.YMm));
     maxSpeedDelta=Math.Max(maxSpeedDelta,double.Hypot(q.VXMmPerS-p.VXMmPerS,q.VYMmPerS-p.VYMmPerS));
   }
   ScorePosition(meters[0],q.XMm,q.YMm);
   ScorePosition(meters[1],p.XMm,p.YMm);
   haveLast=true;
   lastTrueX=x;
   if(t>=release-120&&t<=release+360){
      double s0=double.Hypot(q.VXMmPerS-vx,q.VYMmPerS),s1=double.Hypot(p.VXMmPerS-vx,p.VYMmPerS);
      Score(meters[0],q.VXMmPerS,s0);
      Score(meters[1],p.VXMmPerS,s1);
      if(args.Length>8&&seed==seed0&&gap>0)
         Console.Error.WriteLine($"{scenario}; {t-release};cam{camera};{frame.RobotsBlue.Count}; true={vx:F2}; v0={q.VXMmPerS:F4}; v1={p.VXMmPerS:F4}; x0={q.XMm:F4}; x1={p.XMm:F4}");
   }
   if(!noCommand&&t>=100)for(int k=0;k<dt;k++){
      long ns=(600L+t+k)*1_000_000L;
      var command=scenario=="against"?1000:
        (t<release&&scenario is "braking" or "reverse")?fromSpeed:goal;
      if(!a.TryQueueRobotVelocity(TrackerTeam.Blue,0,ns,command,0)||!b.TryQueueRobotVelocity(Ref.TrackerTeam.Blue,0,ns,command,0))throw new Exception("command rejected");
   }
   void ScorePosition(Counter m,double estimateX,double estimateY){
     if(t>release&&t<=release+360){
       int region=t<=release+gap?1:(t<=release+180?2:3);
       double e=double.Hypot(estimateX-x,estimateY);
       m.PositionE[region]+=e*e;
       if(haveLast){
         double excess=double.Hypot((estimateX-m.LastX)-(x-lastTrueX),estimateY-m.LastY);
         m.StepExcess=Math.Max(m.StepExcess,excess);
         if(excess>120)m.JumpCount++;
       }
     }
     m.LastX=estimateX;m.LastY=estimateY;
   }
   void Score(Counter m,double value,double error){
      int region=t<=release?0:(t<=release+gap?1:(t<=release+180?2:3));
      m.N[region]++;m.E[region]+=error*error;
      if(error>80){m.Over++;m.Run+=dt;m.Longest=Math.Max(m.Longest,m.Run);}else m.Run=0;
      if(t==release)m.BeforeV=value;
      if(t>release&&t<=release+180&&m.FirstV is null&&frame.RobotsBlue.Count>0)m.FirstV=value;
      if(t>release)m.Peak=Math.Max(m.Peak,error);
      if(scenario!="hold"&&t>=begin) {
       bool half=sign*(value-fromSpeed)>=Math.Abs(targetChange)/2;
       if(half&&m.Half is null)m.Half=t-begin;
       if(half){m.HalfRun++;if(m.HalfRun==2&&m.Sustained is null)m.Sustained=t-begin-dt;}else m.HalfRun=0;
      }
   }
 }
 var before=meters[0];var after=meters[1];
 Console.WriteLine($"{scenario},{dt},{missing},{sigma},{phase},{offset},{kick},{gap},{seed},{before.N[0]},{before.E[0]:R},{after.E[0]:R},{before.N[1]},{before.E[1]:R},{after.E[1]:R},{before.N[2]},{before.E[2]:R},{after.E[2]:R},{before.N[3]},{before.E[3]:R},{after.E[3]:R},{before.Over},{after.Over},{before.Longest},{after.Longest},{before.Half},{after.Half},{before.Sustained},{after.Sustained},{Math.Abs(goal-fromSpeed)/2/Math.Max(1,trueAcc)*1000:R},{changed},{before.FirstV},{after.FirstV},{before.BeforeV},{after.BeforeV},{before.Peak:R},{after.Peak:R},{before.PositionE[1]:R},{after.PositionE[1]:R},{before.PositionE[2]:R},{after.PositionE[2]:R},{before.PositionE[3]:R},{after.PositionE[3]:R},{before.JumpCount},{after.JumpCount},{before.StepExcess:R},{after.StepExcess:R},{lateChanged},{maxPosDelta:R},{maxSpeedDelta:R}");
}
static double Noise(Random r,double s)=>s*Math.Sqrt(-2*Math.Log(1-r.NextDouble()))*Math.Cos(Math.Tau*r.NextDouble());
file sealed class Counter{internal int[] N=new int[4];internal double[] E=new double[4];internal int Over,Run,Longest,HalfRun;internal double? Half,Sustained,FirstV;internal double BeforeV,Peak,LastX,LastY,StepExcess;internal int JumpCount;internal double[] PositionE=new double[4];}
