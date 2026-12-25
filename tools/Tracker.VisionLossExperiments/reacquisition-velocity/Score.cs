#:property PublishAot=false
#:property UseAppHost=false
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
if(args.Length!=2) throw new ArgumentException("baseline-dir trial-dir");
var aggregate = new List<(double P0,double P1,double V0,double V1)>();
foreach(var file in Directory.GetFiles(args[0],"*.ticks.csv").Order())
{
    string name=Path.GetFileName(file).Split('.')[0];
    var a=Ticks(file); var b=Ticks(Path.Combine(args[1],Path.GetFileName(file)));
    var ak=a.Keys.ToHashSet(); var bk=b.Keys.ToHashSet(); var common=ak.Intersect(bk).Order().ToArray();
    var av=Path.Combine(args[0],name+".vision.csv"); var bv=Path.Combine(args[1],name+".vision.csv");
    if(!File.ReadLines(av).SequenceEqual(File.ReadLines(bv)))throw new InvalidDataException("Vision input mismatch");
    var vision=Rows(av).Select(r=>new O(I(r[0]),L(r[1]),L(r[2]),I(r[3]),I(r[4]),I(r[5]),D(r[6]),D(r[7]),D(r[8])))
        .GroupBy(o=>(o.P,o.Team,o.Id)).Where(g=>g.Count()==1&&g.First().C>=.5).Select(g=>g.Single())
        .GroupBy(o=>(o.Team,o.Id)).ToDictionary(g=>g.Key,g=>g.OrderBy(o=>o.P).ToArray());
    int changed=0, remote=0;double dx=0,dv=0;var scores=new List<Result>();var used=new HashSet<(int,int,int)>();
    foreach(var k in common)
    {
        var x=a[k];var y=b[k];
        if((x.P,x.Q)!=(y.P,y.Q))throw new InvalidDataException("prefix/query changed");
        if(k.Id<0)continue;
        var dxy=Dist(x.X-y.X,x.Y-y.Y);var dvel=Dist(x.Vx-y.Vx,x.Vy-y.Vy);
        dx=Math.Max(dx,1000*dxy);dv=Math.Max(dv,dvel);if(dxy!=0||dvel!=0)changed++;
        if(!vision.TryGetValue((k.Team,k.Id),out var seq))continue;
        var next=Array.FindIndex(seq,o=>o.P>x.P&&o.Capture>=x.Q&&o.Capture-x.Q<=35_000_000);
        if(next<0 || !used.Add((k.Team,k.Id,seq[next].P)))continue;
        var o=seq[next];int last=Array.FindLastIndex(seq,z=>z.P<=x.P);
        if(last<0)continue;
        long since=long.MaxValue;
        for(int i=last;i>0;i--)if(seq[i].Capture-seq[i-1].Capture>=100_000_000)
        {since=seq[last].Capture-seq[i].Capture;break;}
        if(since>500_000_000&&(dxy>1e-5||dvel>.0001))remote++;
        bool cluster=last>0&&seq[last].Capture-seq[last-1].Capture>10_000_000&&seq[last].Rx-seq[last-1].Rx<2_000_000;
        double t=(o.Capture-x.Q)*1e-9;double err(T s)=>1000*Dist(s.X+t*s.Vx-o.X,s.Y+t*s.Vy-o.Y);
        scores.Add(new(err(x),err(y),since,cluster));
    }
    Console.WriteLine($"{name}: ticks={ak.Count(k=>k.Id==-1)} missingKeys={ak.Except(bk).Count()}/{bk.Except(ak).Count()} changedRobotTicks={changed} maxDelta[pos_mm,vel_mps]={dx:F2},{dv:F3} farChanged={remote}");
    if (!ak.SetEquals(bk)) throw new InvalidDataException($"{name}: public frame or robot presence differs");
    if (name == "constant" && changed != 0)
        throw new InvalidDataException("Continuous constant-velocity control changed.");
    if ((name is "stop" or "accelerate" or "reverse") && changed == 0)
        throw new InvalidDataException($"{name}: control failed to exercise recovery adjustment.");
    foreach(var (label,items) in new[]{("all",scores),("recovery",scores.Where(r=>r.Since<=150_000_000).ToList()),("cluster",scores.Where(r=>r.Cluster).ToList())})
        if(items.Count>0)Console.WriteLine($" {label} n={items.Count} p95/base,trial={Q(items.Select(r=>r.A)):F2},{Q(items.Select(r=>r.B)):F2} best/worst_delta_mm={items.Min(r=>r.B-r.A):F2},{items.Max(r=>r.B-r.A):F2}");
    if(name=="K-gap")
    {
        // Prior holdout #411: third/fourth/fifth distinct observations after the marked recovery.
        var s=vision[(1,8)];int idx=Array.FindIndex(s,z=>z.P==421);
        if(idx>=0){long start=s[idx].Rx;foreach(var dt in new[]{50,60,90})
        {
            var k=common.Where(k=>k.Id==8&&k.Team==1).MinBy(k=>Math.Abs(k.T-start-dt*1e6));
            var x=a[k];var y=b[k];var o=s.First(o=>o.P>x.P&&o.Capture>=x.Q);
            double h=(o.Capture-x.Q)*1e-9; double err(T v)=>1000*Dist(v.X+h*v.Vx-o.X,v.Y+h*v.Vy-o.Y);
            Console.WriteLine($" K +{(k.T-start)/1e6:F1}ms prefix={x.P} next={o.P} speed={Dist(x.Vx,x.Vy):F3},{Dist(y.Vx,y.Vy):F3} mm={err(x):F2},{err(y):F2}");
            var prior=(k.T-10_000_000,k.Team,k.Id);
            if (a.TryGetValue(prior,out var ax) && b.TryGetValue(prior,out var by))
                Console.WriteLine($"  velocity step={Dist(x.Vx-ax.Vx,x.Vy-ax.Vy):F3},{Dist(y.Vx-by.Vx,y.Vy-by.Vy):F3} m/s");
        }}
    }
    // 撮影欠測から戻って150msの間に、新しい観測が届いた隣接10ms出力だけを見る。
    var updates=new List<(double P0,double P1,double V0,double V1)>();
    foreach(var k in common.Where(k=>k.Id>=0))
    {
        var prior=(k.T-10_000_000,k.Team,k.Id);
        if(!a.TryGetValue(prior,out var p)||!b.TryGetValue(prior,out var q)||
           !vision.TryGetValue((k.Team,k.Id),out var seq))continue;
        var x=a[k];var y=b[k];
        int last=Array.FindLastIndex(seq,z=>z.P<=x.P);
        if(last<0 || seq[last].P<=p.P)continue;
        int back=last;
        while(back>0 && seq[last].Capture-seq[back].Capture<=150_000_000 &&
              seq[back].Capture-seq[back-1].Capture<100_000_000)back--;
        if(back==0||seq[last].Capture-seq[back].Capture>150_000_000)continue;
        updates.Add((1000*Dist(x.X-p.X,x.Y-p.Y),1000*Dist(y.X-q.X,y.Y-q.Y),
            Dist(x.Vx-p.Vx,x.Vy-p.Vy),Dist(y.Vx-q.Vx,y.Vy-q.Vy)));
    }
    if(updates.Count>0)PrintSteps(name,updates);
    if(file.EndsWith(".ticks.csv") && name is not ("constant" or "steady-gap" or "reverse" or "stop" or "accelerate"))
        aggregate.AddRange(updates);
    // First output step after an established track gets a new observation following a capture gap.
    var steps=new List<(double BA,double CA,double BV,double CV)>();
    foreach(var (id,seq) in vision)
    for(int i=1;i<seq.Length;i++)
    {
        if(seq[i].Capture-seq[i-1].Capture<100_000_000)continue;
        var k=common.FirstOrDefault(k=>(k.Team,k.Id)==id&&a[k].P>=seq[i].P);
        var prior=(k.T-10_000_000,k.Team,k.Id);
        if(k==default||!a.TryGetValue(prior,out var p)||!b.TryGetValue(prior,out var q))continue;
        var x=a[k];var y=b[k];
        steps.Add((1000*Dist(x.X-p.X,x.Y-p.Y),1000*Dist(y.X-q.X,y.Y-q.Y),Dist(x.Vx-p.Vx,x.Vy-p.Vy),Dist(y.Vx-q.Vx,y.Vy-q.Vy)));
    }
    if(steps.Count>0)Console.WriteLine($" first-recovery adjacent steps n={steps.Count} max jump mm={steps.Max(z=>z.BA):F2},{steps.Max(z=>z.CA):F2} velocity jump={steps.Max(z=>z.BV):F3},{steps.Max(z=>z.CV):F3}");
}
if(aggregate.Count>0)PrintSteps("all real clips",aggregate);
static void PrintSteps(string name,List<(double P0,double P1,double V0,double V1)> v)
    =>Console.WriteLine($" {name} update-step n={v.Count}: p95 position mm={Q(v.Select(x=>x.P0)):F2},{Q(v.Select(x=>x.P1)):F2}; p95 velocity m/s={Q(v.Select(x=>x.V0)):F3},{Q(v.Select(x=>x.V1)):F3}");
static Dictionary<(long T,int Team,int Id),T> Ticks(string path)=>Rows(path).ToDictionary(r=>(L(r[0]),I(r[3]),I(r[4])),r=>new T(L(r[1]),I(r[2]),D(r[5]),D(r[6]),D(r[7]),D(r[8])));
static IEnumerable<string[]> Rows(string p)=>File.ReadLines(p).Skip(1).Select(l=>l.Split(','));
static int I(string s)=>int.Parse(s);static long L(string s)=>long.Parse(s);static double D(string s)=>double.Parse(s);
static double Dist(double x,double y)=>double.Hypot(x,y);
static double Q(IEnumerable<double> v){var a=v.Order().ToArray();return a[(int)Math.Ceiling(.95*a.Length)-1];}
record T(long Q,int P,double X,double Y,double Vx,double Vy);
record O(int P,long Rx,long Capture,int Camera,int Team,int Id,double X,double Y,double C);
record Result(double A,double B,long Since,bool Cluster);
