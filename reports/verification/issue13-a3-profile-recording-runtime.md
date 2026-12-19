# DebugHost の設定切替と録画を一緒に使った結果（#13 A3）

> 過去の検証記録です。対象は `332e85ca` の DebugHost で、録画形式は `.jsonl.gz` です。親PR #376 の単一 MCAP、現行版の Windows、ブラウザーでの実操作は、この記録では検証していません。

**画面と API の設定変更は先着した側だけが反映され、録画中はどちらからも設定を変えられませんでした。録画を停止すると、同じホストのまま両方の受付が戻りました。**

Linux で DebugHost を新規プロセスとして5回起動し、毎回、同じ28項目を確認しました。ブラウザをクリックした試験ではありません。実際の Blazor ボタンに割り当てられたイベント、Kestrel の HTTP、UDP 受信、録画ファイルまでを通した候補版の結果です。

## 対象

| 対象 | 固定した版 |
|---|---|
| A1：画面と API の先着優先 | [#283](https://github.com/ibis-ssl/Duck/pull/283) (`60f727215621fac3c2997eb5156f8a90b2b90429`) |
| A2：録画との排他 | [#367](https://github.com/ibis-ssl/Duck/pull/367) (`332e85caa631b7058468ee1e1ded2860e9a6ee2c`)。この PR の比較元は上記の A1 と同一 |

実行時の `Tracker.DebugHost` と `Tracker.Core` はどちらも A2 のコミットを含む `1.0.0+332e85ca…`。対象コードを差し替えず、候補に登録されたサービスを使いました。対象は開発用 DebugHost の運用であり、ER-Force 由来の推定処理ではありません。

## 観測結果

`世代` は、画面がどの設定を表示していたかを区別する番号です。以下の遷移を、5回すべてで確認しました。

| 状況 | 実行した操作 | 設定と応答 |
|---|---|---|
| 起動 | `GET /` | HTTP 200、`Capture Off`。初期値は `sim`（世代0） |
| 画面が先着 | 画面から `default`。反映操作が戻る前に API から別の値 `fast` | 設定は `default`（世代1）。後着 API は 409 |
| 古い画面に残った選択 | 世代0で描画された `fast` のイベントを、世代1で再生 | 再選択の案内が表示され、`default`（世代1）のまま |
| API が先着 | API から `sim`。反映操作が戻る前に、画面から `fast` と録画開始をそれぞれ要求 | 設定は `sim`（世代2）、API は 202。画面には再選択の案内。録画は始まらず、後で開始するよう表示 |
| 録画中 | 画面で録画を開始。API から `default`、画面から `fast` | API は 409。画面に再選択の案内が出て、`sim`（世代2）を維持 |
| 録画停止後 | 同じホストで API から `default`。画面にその結果が反映された後、`fast` を選択 | API は 202 → `default`（世代3）。続く画面操作は `fast`（世代4）に反映。拒否表示が消えた |

### 録画のランプだけで判断しなかったこと

録画中に合成 Vision フレーム **201、202** をローカル UDP から投入しました。停止後も同じ受信器に **203** が届きましたが、閉じた録画のサイズは変わりませんでした。各回の `.jsonl.gz` を展開し、各行の payload を protobuf として解読すると、フレーム番号は **`[201, 202]` だけ**でした。

## どうやって先着・後着を区別したか

1. 候補のエントリーポイントを起動し、Kestrel の起動通知と実 HTTP 応答を確認しました。画面系は同じホストのサービスを使い、実コンポーネント `Home` と `TrackedDetailsPanel` を描画。通常操作は、描画されたボタンの `onclick` に `MouseEventArgs` を配信しました。
2. 3種類の設定に異なるテスト用 Vision 受信ポートを割り当てました。先着側が実際に設定を反映し、受信器へ変更を通知した時点で、その既存の通知コールバックだけを一時停止。操作完了前に後着側を走らせ、後着の応答・表示を確認してから先着を解放しました。時間差を勘でつけた同時実行ではありません。
3. 拒否試験の前には、別々に描画した画面で警告がまだないことを確認。状態判定にはメッセージだけでなく適用済み設定と世代を照合しました。古い画面だけは、意図的に更新前のボタンに紐づいたコールバックを保持して再生しています。

検証手順の調整中、別の画面で世代3を確認した直後に**まだ世代2の画面**で `fast` を選ぶと、世代3のままでした。停止後の正例では、実際にクリックする画面の `default` が選択済みになるまで待っています。これは受け付け不能の残留と、正常な古い操作の拒否を混同しないためです。

## 未検証・この結果で判断しないこと

- ブラウザの DOM、SignalR 通信、JS 描画、タッチ入力の経路は未検証です。ボタンは .NET レンダラーから呼び、画面を更新した後の JS 呼び出しは実行していません。
- 実機・FA780・試合・通信遅延・長時間負荷・ストレージ故障・最終書き込み処理そのものに意図的な遅延を入れた競合は、この試験の対象外です。先着は操作開始時計の差ではなく、先に受付を通過した側についての結果です。
- B2/B3 の録画形式や復元、B4 を含む全体統合、設計 #196 の採否、main 取り込みは判定しません。製品コード・CI 設定の差分はありません。検証範囲内で修正が必要な現象は見つかりませんでした。

## 再現

Linux x64、.NET SDK 10.0.401、.NET / ASP.NET Core 10.0.12。実行ディレクトリ・録画先は一時領域です。Kestrel と送信元・送信先はループバック、外部トラッカー受信・追跡パケット配信は無効。Vision の UDP ソケット自体は製品実装どおり `IPAddress.Any` にバインドしますが、マルチキャストグループには参加しません。5回とも HTTP 専用環境に関する HTTPS リダイレクト先の警告は出ましたが、試験のローカル HTTP 応答は成立しました。

<details><summary>再現用コマンド・検証用 C#（リポジトリのソースには追加しません）</summary>

下の C# ブロックを `Program.cs` として一時ディレクトリへ保存します。`src` は対象 SHA のチェックアウト、`probe` はその一時ディレクトリです。実行に外部カメラや実試合は不要です。

```bash
test "$(git -C "$src" rev-parse HEAD)" = 332e85caa631b7058468ee1e1ded2860e9a6ee2c
dotnet build "$src/Tracker/Tracker.DebugHost/Tracker.DebugHost.csproj" -c Debug
bin="$src/Tracker/Tracker.DebugHost/bin/Debug/net10.0"
cd "$probe"
{
  echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><NoWarn>BL0006</NoWarn></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/>'
  for lib in Tracker.DebugHost Tracker.Core SslProto Google.Protobuf Duck.Testing.Diagnostics Tracker.Diagnostics.Mcap Fizzy.McapSharp TrackerConnectionLib; do
    printf '<Reference Include="%s"><HintPath>%s/%s.dll</HintPath></Reference>\n' "$lib" "$bin" "$lib"
  done
  echo '</ItemGroup></Project>'
} > A3.csproj
dotnet build A3.csproj -c Debug
out="$probe/bin/Debug/net10.0"
cp "$bin"/appsettings*.json "$bin"/Tracker.DebugHost.staticwebassets*.json "$out/"
export LD_LIBRARY_PATH="$bin/runtimes/linux-x64/native${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
runs=$(mktemp -d)
for n in 1 2 3 4 5; do dotnet "$out/A3.dll" "$runs/run-$n" || exit 1; done
```

各実行の末尾は `RESULT PASS`（28件）。待ち合わせ期限に達したときは失敗で終了し、合格扱いしません。

```csharp
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tracker.Core;
using Tracker.DebugHost.Components.Pages;
using Tracker.DebugHost.Vision;

static class A3
{
 static void Check(bool ok,string what){if(!ok)throw new Exception("FAIL "+what);Console.WriteLine("PASS "+what);}
 static int Port(){using var u=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));return ((IPEndPoint)u.Client.LocalEndPoint!).Port;}
 public static async Task<int> Main(string[] args) {
  var dir=Path.GetFullPath(args[0]); Directory.CreateDirectory(dir);
  var work=Path.GetDirectoryName(typeof(Home).Assembly.Location)!;
  var hostReady=new TaskCompletionSource<IHost>(TaskCreationOptions.RunContinuationsAsynchronously);
  using var dl=DiagnosticListener.AllListeners.Subscribe(new Obs<DiagnosticListener>(l=>{if(l.Name=="Microsoft.Extensions.Hosting")l.Subscribe(new Obs<KeyValuePair<string,object?>>(e=>{if(e.Key=="HostBuilt" && e.Value is IHost h)h.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.Register(()=>hostReady.TrySetResult(h));}));}));
  var profiles=new[]{"sim","default","fast"};var ports=new HashSet<int>();while(ports.Count<3)ports.Add(Port());var portMap=profiles.Zip(ports).ToDictionary(x=>x.First,x=>x.Second);
  var appArgs=new List<string>{"--applicationName=Tracker.DebugHost","--contentRoot="+work,"--urls=http://127.0.0.1:0","--environment=Development","--Tracker:Enabled=true","--Tracker:PublishUdp=false","--Tracker:Receive:Enabled=false","--Testing:DebugHost:ReplayOnly=false","--VisionReceiver:MulticastAddress=127.0.0.1","--VisionReceiver:PacketCapture:Enabled=false","--VisionReceiver:PacketCapture:FlushEachPacket=true","--VisionReceiver:PacketCapture:DirectoryPath="+Path.Combine(dir,"record"),"--Tracker:Diagnostics:DirectoryPath="+Path.Combine(dir,"diagnostics")};
  foreach(var p in profiles){appArgs.Add($"--VisionReceiver:Profiles:{p}:Port={portMap[p]}");appArgs.Add($"--VisionReceiver:Profiles:{p}:MulticastAddress=127.0.0.1");appArgs.Add($"--Tracker:Profiles:{p}:Publish:MulticastAddress=127.0.0.1");}
  var appTask=Task.Run(async()=>{var result=typeof(Home).Assembly.EntryPoint!.Invoke(null,new object[]{appArgs.ToArray()});if(result is Task t)await t;else if(result is int i && i!=0)throw new Exception("host exit "+i);});
  IHost? host=null;
  try{
   if(await Task.WhenAny(hostReady.Task,appTask,Task.Delay(15000))!=hostReady.Task){if(appTask.IsCompleted)await appTask;throw new Exception("Host did not start");}host=await hostReady.Task;
   var services=host.Services;var addr=services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
   using var http=new HttpClient(new SocketsHttpHandler{UseProxy=false}){BaseAddress=new Uri(addr),Timeout=TimeSpan.FromSeconds(6)};
   async Task<int> Api(string p){using var r=await http.PostAsync("/api/tracker/profile-switch/"+p,null);return (int)r.StatusCode;}
   var get=await http.GetAsync("/");Check(get.StatusCode==HttpStatusCode.OK && (await get.Content.ReadAsStringAsync()).Contains("Capture Off"),"HTTP root 200 + Capture Off; "+addr);
   var read=services.GetRequiredService<TrackedSnapshotStore>();var ctrl=services.GetRequiredService<VisionPacketCaptureRuntimeControl>();var recv=services.GetRequiredService<VisionReceiverRuntimeOptionsStore>();var store=services.GetRequiredService<VisionPacketStore>();var writer=services.GetRequiredService<VisionPacketCaptureWriter>();
   using var scope=services.CreateScope();await using var ui=new Ui(scope.ServiceProvider,services.GetRequiredService<ILoggerFactory>());await ui.Start();await ui.Click("Tracked");
   var init=read.GetSnapshot();Check(init.ActiveProfileName=="sim" && !ctrl.Enabled,"baseline sim gen="+init.ProfileGeneration); long g=init.ProfileGeneration;
   async Task At(string p,long expected){var s=read.GetSnapshot();Check(s.ActiveProfileName==p && s.ProfileGeneration==expected,$"active {s.ActiveProfileName} gen {s.ProfileGeneration} (expected {p}/{expected})");await ui.AwaitButton(p,true);}
   var oldFast=await ui.ButtonCallback("fast");
   using(var en=new ManualResetEventSlim())using(var go=new ManualResetEventSlim())using(var watch=recv.GetSnapshot().ChangeToken.Register(()=>{en.Set();if(!go.Wait(8000))throw new TimeoutException("UI-first gate");})){
    var first=Task.Run(()=>ui.Click("default"));try{Check(en.Wait(5000),"UI-first reached receiver-change callback");Check(await Api("fast")==409,"UI-first overlapping HTTP fast=409");}finally{go.Set();}await first;
   } await At("default",++g);
   await ui.PlayCallback(oldFast);Check(await ui.Has("必要なら選び直して"),"stale UI event (sim-generation fast) rejected");await At("default",g);
   await using var raceUi=new Ui(scope.ServiceProvider,services.GetRequiredService<ILoggerFactory>());await raceUi.Start();await raceUi.Click("Tracked");Check(!await raceUi.Has("必要なら選び直して"),"API-first rejection banner absent before click");
   using(var en=new ManualResetEventSlim())using(var go=new ManualResetEventSlim())using(var watch=recv.GetSnapshot().ChangeToken.Register(()=>{en.Set();if(!go.Wait(8000))throw new TimeoutException("API-first gate");})){
    var first=Task.Run(()=>Api("sim"));try{Check(en.Wait(5000),"API-first reached receiver-change callback");await raceUi.Click("fast");Check(await raceUi.Has("必要なら選び直して"),"API-first overlapping UI fast rejected");await raceUi.Click("Capture Off");Check(!ctrl.Enabled && await raceUi.Has("録画を開始してください"),"capture cannot start during setting application");}finally{go.Set();}Check(await first==202,"API-first accepted 202");
   } await At("sim",++g);
   await using var recUi=new Ui(scope.ServiceProvider,services.GetRequiredService<ILoggerFactory>());await recUi.Start();await recUi.Click("Tracked");Check(!await recUi.Has("必要なら選び直して"),"recording rejection banner absent before click");
   await recUi.Click("Capture Off");Check(ctrl.Enabled && await recUi.Has("Capture On"),"actual capture button started writers");using var udp=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
   async Task Packet(uint n){var packet=new SSL_WrapperPacket{Detection=new SSL_DetectionFrame{FrameNumber=n,CameraId=0,TCapture=n/1000.0,TSent=n/1000.0}};var buf=packet.ToByteArray();var prev=store.GetSnapshot().PacketCount;await udp.SendAsync(buf,new IPEndPoint(IPAddress.Loopback,portMap["sim"]));for(int i=0;i<200 && store.GetSnapshot().PacketCount==prev;i++)await Task.Delay(5);Check(store.GetSnapshot().PacketCount==prev+1,"Vision UDP decoded frame "+n);}
   await Packet(201);Check(await Api("default")==409,"recording HTTP default=409");await recUi.Click("fast");Check(await recUi.Has("必要なら選び直して"),"recording UI fast rejected");await At("sim",g);await Packet(202);
   var cap=writer.CapturePath!;await recUi.Click("Capture On");Check(!ctrl.Enabled && await recUi.Has("Capture Off"),"capture button stopped");var endSize=new FileInfo(cap).Length;await Packet(203);Check(new FileInfo(cap).Length==endSize,"post-stop live frame 203 did not grow closed recording");using(var input=File.OpenRead(cap))using(var gzip=new GZipStream(input,CompressionMode.Decompress))using(var rr=new StreamReader(gzip)){var lines=new List<uint>();string? line;while((line=rr.ReadLine())!=null){var dto=JsonDocument.Parse(line);var packet=SSL_WrapperPacket.Parser.ParseFrom(Convert.FromBase64String(dto.RootElement.GetProperty("payloadBase64").GetString()!));lines.Add(packet.Detection.FrameNumber);}Check(lines.SequenceEqual(new uint[]{201,202}),"finalized capture frames exactly "+string.Join(",",lines));}
   Check(await Api("default")==202,"after stop HTTP default=202");await At("default",++g);await recUi.AwaitButton("default",true);await recUi.Click("fast");await At("fast",++g);Check(!await recUi.Has("必要なら選び直して"),"after stop fresh UI fast accepted; prior warning cleared");Console.WriteLine("RESULT PASS");return 0;
  }catch(Exception e){Console.Error.WriteLine(e);return 1;}finally{if(host!=null)host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();if(host!=null)await appTask.WaitAsync(TimeSpan.FromSeconds(10));}
 }
}
sealed class Obs<T>(Action<T> next):IObserver<T>{public void OnNext(T value)=>next(value);public void OnError(Exception error){}public void OnCompleted(){}}
sealed class Ui(IServiceProvider sp,ILoggerFactory log):Renderer(sp,log)
{
 public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();int root;
 protected override void HandleException(Exception ex)=>throw new Exception("Component error",ex);
 protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.FromCanceled(new CancellationToken(true));
 public Task Start()=>Dispatcher.InvokeAsync(async()=>{root=AssignRootComponentId(InstantiateComponent(typeof(Home)));await RenderRootComponentAsync(root,ParameterView.Empty);});
 IEnumerable<RenderTreeFrame[]> Trees(int id){var segment=GetCurrentRenderTreeFrames(id);var frames=segment.Array.Take(segment.Count).ToArray();yield return frames;foreach(var frame in frames.Where(f=>f.FrameType==RenderTreeFrameType.Component))foreach(var nested in Trees(frame.ComponentId))yield return nested;}
 (ulong id,object callback,bool disabled) Button(string label){var seen=new List<string>();foreach(var frames in Trees(root)){for(int i=0;i<frames.Length;i++){var f=frames[i];if(f.FrameType!=RenderTreeFrameType.Element || f.ElementName!="button")continue;var slice=frames.Skip(i+1).Take(f.ElementSubtreeLength-1).ToList();var txt=string.Concat(slice.Where(t=>t.FrameType==RenderTreeFrameType.Text || t.FrameType==RenderTreeFrameType.Markup).Select(t=>t.FrameType==RenderTreeFrameType.Text?t.TextContent:t.MarkupContent)).Trim();seen.Add(txt);if(txt!=label)continue;var c=slice.First(t=>t.FrameType==RenderTreeFrameType.Attribute && t.AttributeName=="onclick");return (c.AttributeEventHandlerId,c.AttributeValue!,slice.Any(t=>t.FrameType==RenderTreeFrameType.Attribute && t.AttributeName=="disabled" && t.AttributeValue is true));}}throw new Exception("button missing "+label+"; saw "+string.Join("|",seen));}
 public Task Click(string label)=>Dispatcher.InvokeAsync(async()=>{var b=Button(label);if(b.disabled)throw new Exception("disabled "+label);await DispatchEventAsync(b.id,null,new MouseEventArgs());});
 public Task<object> ButtonCallback(string label)=>Dispatcher.InvokeAsync(()=>Button(label).callback);
 public Task PlayCallback(object saved)=>Dispatcher.InvokeAsync(async()=>{switch(saved){case EventCallback e:await e.InvokeAsync(new MouseEventArgs());break;case MulticastDelegate d:if(d.DynamicInvoke(d.Method.GetParameters().Length==0?null:new object[]{new MouseEventArgs()}) is Task t)await t;break;default:throw new Exception(saved.GetType().Name);}await RenderRootComponentAsync(root,ParameterView.Empty);});
 public Task<bool> Has(string text)=>Dispatcher.InvokeAsync(()=>Trees(root).SelectMany(fs=>fs).Where(f=>f.FrameType==RenderTreeFrameType.Text || f.FrameType==RenderTreeFrameType.Markup).Any(f=>(f.FrameType==RenderTreeFrameType.Text?f.TextContent:f.MarkupContent)?.Contains(text)==true));
 public async Task AwaitButton(string name,bool disabled){for(int i=0;i<100;i++){if(await Dispatcher.InvokeAsync(()=>Button(name).disabled==disabled))return;await Task.Delay(10);}throw new Exception("button state mismatch "+name);}
}
```

</details>
