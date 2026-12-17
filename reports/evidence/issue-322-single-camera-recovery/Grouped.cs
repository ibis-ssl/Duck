extern alias Parent;
using Tracker.Core;
using Ref=Parent::Tracker.Core;
using System.Globalization;
CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
var s=new TrackerEngineSettings{ReorderWindowNs=10_000_000,MergeWindowNs=20_000_000};
var r=new Ref.TrackerEngineSettings{ReorderWindowNs=10_000_000,MergeWindowNs=20_000_000};
Console.WriteLine("cameras,dt,shift,primary,missing,gap,sigma,motion,seed,count,changed,v0,v1,x0,x1,j0,j1,tail,peakD");
foreach(int cams in new[]{1,2,3})
foreach(int dt in new[]{8,12,16})
foreach(int shift in new[]{0,1,4})
foreach(int primary in Enumerable.Range(0,cams))
foreach(int missing in Enumerable.Range(-1,cams+1))
foreach(int gap in new[]{60,120})
foreach(int sigma in new[]{0,4})
foreach(bool motion in new[]{false,true})
foreach(int seed in Enumerable.Range(487000,3)){
  if(cams==1&&shift!=0) continue;
  var a=new TrackerEngine(TrackerTeam.Blue);
  var b=new Ref.TrackerEngine(Ref.TrackerTeam.Blue);
  var rand=new Random(seed);
  int launch=(420/dt)*dt;
  double prevA=0,prevB=0,prevTruth=0,ssA=0,ssB=0,pxA=0,pxB=0,peakD=0;
  int n=0,change=0,tail=0,jA=0,jB=0;
  bool had=false;
  for(int t=0;t<=launch+500;t+=dt){
    foreach(int i in Enumerable.Range(0,cams)){
      int cc=(i+primary)%cams;
      // Maximum staggering stays within the frame period.
      int at=t+i*shift;
      var frame=new SSL_DetectionFrame{CameraId=(uint)cc,TCapture=(600+at)/1000d,TSent=(600+at)/1000d};
      var p=Truth(at);
      if(!(at>launch&&at<=launch+gap&&(missing==-1||missing==cc)))
        frame.RobotsBlue.Add(new SSL_DetectionRobot{RobotId=0,X=(float)(p.Item1+(cc-primary)*4+Rand(rand,sigma)),
          Y=(float)Rand(rand,sigma),Orientation=0,Confidence=1});
      var w=new SSL_WrapperPacket{Detection=frame};
      var pa=a.Update(w,s).CommittedFrames;
      var pb=b.Update(w,r).CommittedFrames;
      if(pa.Count!=pb.Count)throw new Exception("commits");
      foreach(var (aa,bb) in pa.Zip(pb)){
        if(aa.Robots.Count!=bb.Robots.Count)throw new Exception("tracked Id");
        if(aa.Robots.Count==0)continue;
        int when=(int)(aa.SourceDetections.Max(x=>x.EventTimestampNs)/1_000_000)-600;
        var ar=aa.Robots.Single();var br=bb.Robots.Single();
        var truth=Truth(when);
        if(ar.XMm!=br.XMm||ar.YMm!=br.YMm||ar.VXMmPerS!=br.VXMmPerS||ar.VYMmPerS!=br.VYMmPerS){
          change++;if(when>launch+gap+2*dt)tail++;
        }
        if(when>launch&&when<=launch+gap){
          n++;
          var ea=double.Hypot(ar.VXMmPerS-truth.Item2,ar.VYMmPerS);
          var eb=double.Hypot(br.VXMmPerS-truth.Item2,br.VYMmPerS);
          ssA+=ea*ea;ssB+=eb*eb;peakD=Math.Max(peakD,ea-eb);
          pxA+=(ar.XMm-truth.Item1)*(ar.XMm-truth.Item1)+ar.YMm*ar.YMm;
          pxB+=(br.XMm-truth.Item1)*(br.XMm-truth.Item1)+br.YMm*br.YMm;
          if(had){
            if(Math.Abs((ar.XMm-prevA)-(truth.Item1-prevTruth))>120)jA++;
            if(Math.Abs((br.XMm-prevB)-(truth.Item1-prevTruth))>120)jB++;
          }
        }
        had=true;prevA=ar.XMm;prevB=br.XMm;prevTruth=truth.Item1;
      }
    }
    if(t>=100)for(int i=0;i<dt;i++){
      long ns=(600L+t+i)*1_000_000;
      if(!a.TryQueueRobotVelocity(TrackerTeam.Blue,0,ns,1000,0)
      || !b.TryQueueRobotVelocity(Ref.TrackerTeam.Blue,0,ns,1000,0))throw new Exception("command");
    }
  }
  Console.WriteLine($"{cams},{dt},{shift},{primary},{missing},{gap},{sigma},{motion},{seed},{n},{change},{ssB:R},{ssA:R},{pxB:R},{pxA:R},{jB},{jA},{tail},{peakD:R}");
  (double,double) Truth(int when){
    var t=motion?Math.Max(0,(when-launch)/1000d):0;
    var a=Math.Min(t,.25);
    return (2000*a*a+1000*(t-a),4000*a);
  }
}
static double Rand(Random r,int sigma)=>sigma*Math.Sqrt(-2*Math.Log(1-r.NextDouble()))*Math.Cos(Math.Tau*r.NextDouble());
