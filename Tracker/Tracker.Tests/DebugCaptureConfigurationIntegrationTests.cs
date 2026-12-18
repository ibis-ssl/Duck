using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tracker.Core;
using Tracker.DebugHost.Capture;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;
namespace Tracker.Tests;
public sealed partial class DebugCaptureArchiveTests
{
    /// <summary>実際に保存を確定中の間は待ち行列に詰めずHTTP409を返し、完成後の新規要求だけ202になります。</summary>
    [Fact]
    public async Task Repaired_HttpDuringRealFinalization()
    {
        string known = Path.Combine(AppContext.BaseDirectory,"Fixtures","DebugHostCapture","portable-v1.mcap");
        var settings = Read(known).Single(x => x.Kind == "settings").Content.GetProperty("data").Clone();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var reads = 0;
        using var recorder = new DebugCaptureRecorder(folder,"overlap",() =>
        {
            if(Interlocked.Increment(ref reads) == 2)
            {
                entered.Set();
                if(!resume.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            }
            return (0,settings);
        });
        var gate = new VisionPacketCaptureRuntimeControl(false,changeCapture:recorder.SetRecording,endWithoutSaving:recorder.EndWithoutSaving);
        var (spare,profiles) = Create(captureAdmission:gate);
        using var spareRecorder = spare;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(profiles);
        await using var app = builder.Build();
        app.MapTrackerProfileSwitch(); await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.True(gate.SetEnabled(true));
        var stopping = Task.Run(() => gate.SetEnabled(false));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(8)));
            using var rejected = await client.PostAsync("/api/tracker/profile-switch/fast",null);
            Assert.Equal(HttpStatusCode.Conflict,rejected.StatusCode);
            Assert.False(gate.EndWithoutSaving());
            Assert.Empty(Directory.GetFiles(folder,"*.mcap")); Assert.Single(Directory.GetFiles(folder,"*.partial"));
        }
        finally { resume.Set(); }
        Assert.True(await stopping);
        Assert.Single(Directory.GetFiles(folder,"*.mcap")); Assert.Empty(Directory.GetFiles(folder,"*.partial"));
        using var accepted = await client.PostAsync("/api/tracker/profile-switch/fast",null);
        Assert.Equal(HttpStatusCode.Accepted,accepted.StatusCode);
    }

    /// <summary>実HTTPの設定受付と、確定・再試行・明示終了による新録画の区別を同時に検証します。</summary>
    [Theory]
    [InlineData("ok")][InlineData("collision-retry")][InlineData("collision-end")][InlineData("collision-corrupt")]
    [InlineData("collision-read-blocked")][InlineData("collision-corrupt-crc")]
    [InlineData("reload-end")][InlineData("reload-start-new")]
    public async Task Repaired_ActualHttpAndArchive(string path)
    {
        var conf=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["TrackerComparison:BallDistanceGateMeters"]=".75"}).Build();
        DebugCaptureRecorder? allocated=null;
        var gate=new VisionPacketCaptureRuntimeControl(false,changeCapture:on=>allocated!.SetRecording(on),endWithoutSaving:()=>allocated!.EndWithoutSaving());
        var (rec,profiles)=Create(configuration:conf,configuredOverrides:new TrackerRuntimeOverrides{RobotTracker=new(){Gate=.63}},captureAdmission:gate);
        using(rec)
        {
            allocated=rec;
            var host=WebApplication.CreateBuilder();host.WebHost.UseUrls("http://127.0.0.1:0");host.Services.AddSingleton(profiles);
            await using var app=host.Build();app.MapTrackerProfileSwitch();await app.StartAsync();
            using var http=new HttpClient{BaseAddress=new Uri(app.Urls.Single())};
            async Task<int> Post(string value){using var response=await http.PostAsync("/api/tracker/profile-switch/"+value,null);return(int)response.StatusCode;}
            async Task VerifySaved(string saved,string profile)
            {
                var dir=Directory.CreateDirectory(Path.Combine(folder,"elsewhere")).FullName;var copy=Path.Combine(dir,"copied.mcap");File.Copy(saved,copy);
                var digest=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(copy)));var replay=CreateReplayReader(dir).ReadFile(copy);
                Assert.Null(replay.Error);Assert.Equal(profile,replay.Capture!.Settings.GetProperty("appliedProfile").GetString());
                Assert.Equal(.63,replay.Capture.Settings.GetProperty("runtimeOverrides").GetProperty("robotTracker").GetProperty("gate").GetDouble());
                Assert.Single(replay.Capture.Samples);Assert.Equal(digest,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(copy))));
                var art=Environment.GetEnvironmentVariable("DUCK13_ARTIFACT_DIR");
                if(art!=null)File.Copy(copy,Path.Combine(art,path+".mcap"),true);
                if(Environment.GetEnvironmentVariable("DUCK13_EVIDENCE") is string evidence) await File.AppendAllTextAsync(evidence,
                    $"{path}: published replay {profile}/.63/1 sample, unchanged SHA256={digest}{Environment.NewLine}");
            }
            void Sample(byte value)
            {
                var t=DateTimeOffset.UtcNow;rec.Capture([value],new IPEndPoint(IPAddress.Loopback,19010),t);
                rec.CaptureSample(()=>VisionLiveDisplayRenderSnapshot.Empty with{SampledAt=t});
            }
            Assert.False(gate.SetEnabled(false));Assert.Equal(CaptureStopOutcome.None,gate.LastStopOutcome);
            Assert.Equal(202,await Post("fast"));Assert.True(gate.SetEnabled(true));var partial=Assert.Single(Directory.GetFiles(folder,"*.partial"));var final=partial[..^".partial".Length];
            Assert.Equal(409,await Post("default"));Sample(17);
            if(path.StartsWith("collision"))File.WriteAllText(final,"not our recording");
            if(path.StartsWith("reload"))conf.Reload();
            if(path=="ok")
            {
                Assert.True(gate.SetEnabled(false));Assert.Equal(CaptureStopOutcome.Saved,gate.LastStopOutcome);
                Assert.False(gate.EndWithoutSaving());Assert.False(gate.SetEnabled(false));Assert.Equal(202,await Post("default"));Assert.False(File.Exists(partial));
                await VerifySaved(final,"fast");return;
            }
            Assert.False(gate.SetEnabled(false));Assert.Equal(409,await Post("default"));Assert.False(gate.SetEnabled(false));Assert.Equal(409,await Post("default"));
            Assert.True(File.Exists(partial));Assert.NotNull(CreateReplayReader(folder).ReadFile(partial).Error);
            var old=File.ReadAllBytes(partial);
            if(path.StartsWith("collision"))
            {
                Assert.Equal(CaptureStopOutcome.RetryPossible,gate.LastStopOutcome);Assert.Equal("not our recording",File.ReadAllText(final));
                Assert.False(gate.SetEnabled(true));Assert.Equal(409,await Post("default"));
                if(path=="collision-retry")
                {
                    File.Move(final,final+".existing");Assert.True(gate.SetEnabled(false));Assert.Equal(CaptureStopOutcome.Saved,gate.LastStopOutcome);
                    Assert.Equal(202,await Post("default"));Assert.False(File.Exists(partial));Assert.Equal("not our recording",File.ReadAllText(final+".existing"));
                    Assert.Single(Directory.GetFiles(folder,"*.mcap"));Assert.Equal(old,File.ReadAllBytes(final));await VerifySaved(final,"fast");return;
                }
                if (path == "collision-read-blocked")
                {
                    File.Move(final, final + ".existing");
                    var heldPath = partial + ".held";
                    File.Move(partial, heldPath);
                    Directory.CreateDirectory(partial);
                    try
                    {
                        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(partial));
                        Assert.False(gate.SetEnabled(false));
                        Assert.Equal(409, await Post("default"));
                        Assert.Empty(Directory.GetFiles(folder, "*.mcap"));
                    }
                    finally
                    {
                        Directory.Delete(partial);
                        File.Move(heldPath, partial);
                    }
                    Assert.Equal(old, File.ReadAllBytes(partial));
                    var copyDirectory = Directory.CreateDirectory(Path.Combine(folder, "preserved")).FullName;
                    var preserved = Path.Combine(copyDirectory, "preserved.mcap");
                    File.Copy(partial, preserved);
                    Assert.Null(CreateReplayReader(copyDirectory).ReadFile(preserved).Error);
                    var outcome = gate.LastStopOutcome;
                    var finished = gate.SetEnabled(false);
                    var status = await Post("default");
                    Assert.True(finished, $"読取り再開後: 停止={finished}, 障害時={outcome}, 現在={gate.LastStopOutcome}, HTTP={status}, 完成={Directory.GetFiles(folder, "*.mcap").Length}");
                    Assert.Equal(CaptureStopOutcome.RetryPossible, outcome);
                    Assert.Equal(CaptureStopOutcome.Saved, gate.LastStopOutcome);
                    Assert.Equal(202, status);
                    Assert.False(File.Exists(partial));
                    Assert.Equal(old, File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "*.mcap"))));
                    Assert.Equal("not our recording", File.ReadAllText(final + ".existing"));
                    await VerifySaved(final, "fast");
                    return;
                }
                if (path == "collision-corrupt" || path == "collision-corrupt-crc")
                {
                    File.Move(final, final + ".existing");
                    if (path == "collision-corrupt")
                    {
                        using var stream = new FileStream(partial, FileMode.Open, FileAccess.Write);
                        stream.SetLength(old.Length - 8);
                    }
                    else
                    {
                        var index = old.AsSpan().IndexOf("\"fast\""u8);
                        Assert.True(index >= 0);
                        var changed = (byte[])old.Clone();
                        changed[index + 1] = (byte)'p';
                        File.WriteAllBytes(partial, changed);
                    }
                    Assert.False(gate.SetEnabled(false));Assert.False(File.Exists(final));Assert.Equal(409,await Post("default"));Assert.Equal(CaptureStopOutcome.CannotSave,gate.LastStopOutcome);
                    old=File.ReadAllBytes(partial);
                }
            }
            else {Assert.Equal(CaptureStopOutcome.CannotSave,gate.LastStopOutcome);Assert.False(File.Exists(final));}
            string nextProfile;
            if(path=="reload-start-new")
            {
                Assert.False(gate.SetEnabled(true));
                Assert.True(gate.ApplyAction(CaptureAction.StartAfterUnsaved, gate.GetActions().Version));
                Assert.Equal(CaptureStopOutcome.EndedWithoutSaving,gate.LastStopOutcome);
                Assert.Equal(409,await Post("default"));nextProfile="fast";
            }
            else
            {
                Assert.True(gate.EndWithoutSaving());Assert.Equal(CaptureStopOutcome.EndedWithoutSaving,gate.LastStopOutcome);
                Assert.False(gate.EndWithoutSaving());Assert.False(gate.SetEnabled(false));Assert.Equal(CaptureStopOutcome.EndedWithoutSaving,gate.LastStopOutcome);
                Assert.Equal(202,await Post("default"));Assert.True(gate.SetEnabled(true));nextProfile="default";
            }
            Sample(99);Assert.True(gate.SetEnabled(false));Assert.Equal(CaptureStopOutcome.Saved,gate.LastStopOutcome);
            Assert.Equal(202,await Post("fast"));Assert.Equal(old,File.ReadAllBytes(partial));
            var newFile=Assert.Single(Directory.GetFiles(folder,"*.mcap"),f=>f!=final);await VerifySaved(newFile,nextProfile);
            if(path=="collision-end")Assert.Equal("not our recording",File.ReadAllText(final));else Assert.False(File.Exists(final));
        }
    }
}
