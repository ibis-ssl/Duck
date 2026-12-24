#:property PublishAot=false
using System.Globalization;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 6) return 2;
var center = long.Parse(args[4]);
var id = args[5];
var rows = Read(args[0]).Where(r=>r[0]==args[1] && Math.Abs(long.Parse(r[1])-center)<=1_500_000_000).ToArray();
var robots = Read(args[3]).Where(r=>r[5]=="1" && r[6]==id).ToDictionary(r=>r[2]);
var frames = Read(args[2]).Select(r => (Time:long.Parse(r[0]),Robot:robots.GetValueOrDefault(r[2]))).OrderBy(f=>f.Time).ToArray();
var results = new[] { new Counts(), new Counts(), new Counts() };
var commonBase = new List<double>(); var commonCurrent = new List<double>();
var fastBase = new List<double>(); var fastCurrent = new List<double>();
var ages = new List<double>();
int future=0, unmatched=0, discrepancy=0, cursor=0;
foreach(var r in rows)
{
    var t=long.Parse(r[1]);
    while(cursor+1<frames.Length && frames[cursor+1].Time<=t) cursor++;
    var f=frames[cursor];
    if(cursor+1<frames.Length && Math.Abs(frames[cursor+1].Time-t)<Math.Abs(f.Time-t)) f=frames[cursor+1];
    if(Math.Abs(f.Time-t)>15_000_000) {unmatched++;continue;}
    if(bool.Parse(r[12])) {future++;continue;}
    var b=bool.Parse(r[3]); var q=bool.Parse(r[7]); var er=f.Robot;
    var bError=b && er!=null ? Dist(r[4],r[5],er) : double.NaN;
    var qError=q && er!=null ? Dist(r[8],r[9],er) : double.NaN;
    results[0].Add(b,er!=null,bError);
    results[1].Add(b && q,er!=null,bError);
    results[2].Add(q,er!=null,qError);
    if (q) ages.Add((t-long.Parse(r[11]))/1e6);
    if (b && q && er!=null)
    {
        commonBase.Add(bError);commonCurrent.Add(qError);
        if(double.Hypot(double.Parse(er[9]),double.Parse(er[10]))>=1) {fastBase.Add(bError);fastCurrent.Add(qError);}
    }
    if (double.Parse(r[13])!=0) discrepancy++;
}
Console.WriteLine($"ticks={rows.Length} future={future} unmatched={unmatched} same_frame_discrepancy={discrepancy}");
Console.WriteLine("both/duckOnly/erOnly/neither: "+string.Join(" | ",results.Select(r=>$"{r.Both}/{r.DuckOnly}/{r.ErOnly}/{r.Neither}")));
Console.WriteLine($"common={commonBase.Count} baseline={Stat(commonBase)} current={Stat(commonCurrent)}");
Console.WriteLine($"fast={fastBase.Count} baseline_p95={Q(fastBase,.95)} current_p95={Q(fastCurrent,.95)} obs_age_p95_ms={Q(ages,.95)} obs_age_max_ms={Q(ages,1)}");
return 0;
static IEnumerable<string[]> Read(string path)=>File.ReadLines(path).Skip(1).Select(line=>line.Split(','));
static double Dist(string x,string y,string[] er)=>double.Hypot(double.Parse(x)-1000*double.Parse(er[7]),double.Parse(y)-1000*double.Parse(er[8]));
static string Q(List<double> data,double p)=>data.Count==0?"NA":data.Order().ElementAt((int)Math.Floor((data.Count-1)*p+.5)).ToString("F1");
static string Stat(List<double> data)=>string.Join("/",new[]{.5,.95,1}.Select(p=>Q(data,p)));
sealed class Counts
{
    public int Both, DuckOnly, ErOnly, Neither;
    public void Add(bool duck,bool er,double error)
    {
        if(duck && er){if(!double.IsFinite(error))throw new InvalidDataException();Both++;}
        else if(duck)DuckOnly++;else if(er)ErOnly++;else Neither++;
    }
}