using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duck.Testing.AppHost;
using Duck.Testing.RefereeDriver;
using Fizzy.McapSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Tracker.RuntimeHost;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var cancellation = deadline.Token;
var runId = Guid.NewGuid().ToString("N");
var mcapName = MatchLoopRecordingVerifier.ExpectedMcapFileName(runId);
// Exercise a possible Windows temp-directory name on every platform.
var work = Directory.CreateTempSubdirectory("duck-match-loop.");
try
{
    Console.WriteLine($"workspace={work.Name} runId={runId}");
    var resultPath = Path.Combine(work.FullName, "result.json");
    var token = Guid.NewGuid().ToString("N");
    var port = EphemeralPort();
    var address = new Uri($"http://127.0.0.1:{port}/");
    var runtimeArgs = new[]
    {
        "--Testing:Mode=base", "--Testing:ContainerMode=false", "--Testing:IdentityControl:Enabled=false",
        "--Testing:Diagnostics:Http:Enabled=true", $"--Testing:Diagnostics:Http:Port={port}",
        "--Testing:Diagnostics:MatchLoop:Enabled=true", $"--Testing:Diagnostics:MatchLoop:Token={token}",
        $"--Testing:Diagnostics:MatchLoop:RunId={runId}",
        $"--Tracker:Diagnostics:DirectoryPath={work.FullName}",
        $"--Tracker:Diagnostics:CompletedFileName={mcapName}",
        "--VisionReceiver:Enabled=false", "--VisionReceiver:ListenAddress=127.0.0.1",
        "--Tracker:Enabled=false", "--Tracker:Receive:Enabled=false", "--Tracker:PublishUdp=false"
    };
    using var runtimeLifetime = new RuntimeLifetime();
    using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromMilliseconds(750)
    };
    DateTimeOffset[] expectedObservationTimes = [];
    var receiver = Task.Run(async () =>
    {
        var entry = typeof(RuntimeVisionDiagnosticsHttpService).Assembly.EntryPoint!;
        if (entry.Invoke(null, [runtimeArgs]) is Task run) await run;
    });
    try
    {
        await WaitForHealthAsync();
        var at = DateTimeOffset.UtcNow.AddSeconds(-1);
        var kickoff = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 1,
            Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 1, ReceivedAtUtc: at);
        var stop = new RefereeCommandSnapshot(Referee.Types.Command.Stop, 2,
            Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 2,
            ReceivedAtUtc: at.AddMilliseconds(10), NextCommand: Referee.Types.Command.ForceStart);
        var post = stop with
        {
            CommandCounter = 3, Stage = Referee.Types.Stage.PostGame, PacketTimestamp = 4,
            ReceivedAtUtc = at.AddMilliseconds(30),
            HasBlueTeamInfo = true, HasYellowTeamInfo = true, HasBlueScore = true, HasYellowScore = true
        };
        var second = stop with { PacketTimestamp = 3, ReceivedAtUtc = at.AddMilliseconds(20) };
        expectedObservationTimes = [stop.ReceivedAtUtc!.Value, second.ReceivedAtUtc!.Value, post.ReceivedAtUtc!.Value];
        var observations = new Observations(
            new(1, stop, "Stop", "Stop", "POST_GAME", null, ApiAcquiredAtUtc: at.AddMilliseconds(11)),
            new(2, second, "Stop", "Stop", "POST_GAME", null, ApiAcquiredAtUtc: at.AddMilliseconds(21)),
            new(3, post, "Stop", "Stop", "POST_GAME", null,
                new(GameControllerCommandKind.Stop, GameControllerMatchPhase.Stop, "POST_GAME",
                    BlueScore: 0, YellowScore: 0), ApiAcquiredAtUtc: at.AddMilliseconds(31)));
        using var senderHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var sender = new RuntimeMatchLoopDiagnosticSender(address, runId, token, senderHttp);
        var sink = new WindowsMatchStartDiagnostics();
        sink.SetLoopDecisionSink(sender.TryEnqueue);
        var continuation = new List<RefereeContinuationDiagnostic>();
        var fixture = new RefereeDriverFixture(new Kickoff(kickoff), new NoControl(), observations);
        try
        {
            var stopResult = await fixture.ContinueMatchUntilPostGameAsync(
                kickoff, TimeSpan.FromSeconds(5), cancellation,
                onDiagnostic: record => continuation.Add(record with { RunId = runId }),
                onLoopDecision: sink.RecordLoopDecision);
            Require(stopResult.Kind == RefereeMatchTerminationKind.PostGame, "Missing POST_GAME");
        }
        catch
        {
            await sender.DisposeAsync();
            throw;
        }
        var delivery = await WindowsDevelopmentMatch.CompleteLoopDiagnosticsBestEffortAsync(sender,
            TimeSpan.FromSeconds(20), WindowsDevelopmentMatch.ClassifyLoopMatchOutcome("passed", true),
            NullLogger.Instance, sender.DeliverySnapshot);
        var sent = sender.DeliverySnapshot();
        if (OperatingSystem.IsWindows())
        {
            Require(sent.Records.Count == 3 && sent.Records.All(record =>
                record.State == "accepted" && record.LastHttpStatus == 202) &&
                sender.Snapshot().DeliveryFailures == 0, "Three loop diagnostics must be delivered on Windows");
            await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(new
            {
                runId, status = "passed", kickoff, expectedLoopDiagnosticMcapFile = mcapName,
                loopDiagnosticDelivery = delivery, continuationDiagnostics = continuation
            }, json), cancellation);
        }
        else
        {
            using var probe = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "/diagnostics/match-loop"));
            probe.Headers.Authorization = new("Bearer", token);
            probe.Headers.Add("X-Duck-RunId", runId);
            using var rejected = await http.SendAsync(probe, cancellation);
            Require(rejected.StatusCode == HttpStatusCode.NotFound &&
                sent.Records.Count > 0 && sent.Records.All(record => record.State != "accepted"),
                "Non-Windows RuntimeHost must not expose match-loop recording");
        }
    }
    finally
    {
        runtimeLifetime.Stop();
        await receiver.WaitAsync(TimeSpan.FromSeconds(10));
    }

    if (!OperatingSystem.IsWindows())
    {
        Console.WriteLine("PASS: non-Windows HTTP 404 and no accepted delivery; Windows acceptance not run.");
        return;
    }

    Require(work.GetFiles("*.mcap").Length == 1 && work.GetFiles("*.partial").Length == 0,
        "Expected a single finalized MCAP and no partial file");
    using var good = await VerifyInChildAsync(resultPath, expectedExit: 0);
    var verified = good.RootElement;
    Require(verified.GetProperty("status").GetString() == "complete" &&
        verified.GetProperty("verifiedLoopRecords").GetInt32() == 3 &&
        verified.GetProperty("verifiedOutcomeRecords").GetInt32() == 1,
        "Expected three loop records and one outcome");

    var mcap = new McapReaderFactory(Path.Combine(work.FullName, mcapName));
    var loops = mcap.ReadMessages()
        .Where(message => message.Channel.Topic == "/duck/match/loop_diagnostic")
        .Select(message =>
        {
            using var record = JsonDocument.Parse(message.Data);
            return record.RootElement.Clone();
        })
        .Where(record => record.GetProperty("kind").GetString() == "loop")
        .OrderBy(record => record.GetProperty("iteration").GetInt64())
        .ToArray();
    Require(loops.Select(record => record.GetProperty("observedAtUtc").GetDateTimeOffset())
        .SequenceEqual(expectedObservationTimes), "Original observation times changed");
    Require(loops.Select(record => record.GetProperty("record").GetProperty("decision").GetString())
        .SequenceEqual(new[] { "continue_lifecycle_alignment_mismatch", "continue_lifecycle_alignment_mismatch",
            "post_game_termination" }), "Distinct loop records or their continuation reasons were lost");

    var badResult = Path.Combine(work.FullName, "wrong-generation.json");
    var bad = JsonNode.Parse(await File.ReadAllTextAsync(resultPath, cancellation))!;
    bad["loopDiagnosticDelivery"]!["writerGeneration"] = Guid.NewGuid().ToString("N");
    await File.WriteAllTextAsync(badResult, bad.ToJsonString(json), cancellation);
    using var rejectedReport = await VerifyInChildAsync(badResult, expectedExit: 1);
    Require(!rejectedReport.RootElement.GetProperty("passed").GetBoolean() &&
        rejectedReport.RootElement.GetProperty("errors").EnumerateArray().Any(error =>
            error.GetString()!.Contains("writer generation does not match", StringComparison.Ordinal)),
        "Wrong generation was not specifically rejected");
    Console.WriteLine("PASS: Windows HTTP loop delivery 3/3; separate verifier found 3 loops + 1 outcome; wrong generation rejected.");

    async Task WaitForHealthAsync()
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (receiver.IsCompleted)
            {
                await receiver;
                throw new InvalidOperationException("RuntimeHost stopped before reporting health");
            }

            try
            {
                using var response = await http.GetAsync(new Uri(address, "/health/vision"), cancellation);
                if (response.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }

            await Task.Delay(100, cancellation);
        }
    }

    async Task<JsonDocument> VerifyInChildAsync(string path, int expectedExit)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
            (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath : "dotnet");
        var cli = new ProcessStartInfo(dotnet!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        var appHostAssembly = typeof(WindowsDevelopmentMatch).Assembly.Location;
        var acceptanceConfig = Path.ChangeExtension(typeof(RuntimeLifetime).Assembly.Location, ".runtimeconfig.json");
        var acceptanceDeps = Path.ChangeExtension(typeof(RuntimeLifetime).Assembly.Location, ".deps.json");
        foreach (var argument in new[] { "exec", "--runtimeconfig", acceptanceConfig, "--depsfile", acceptanceDeps, appHostAssembly,
            "--verify-match-loop-recording", work.FullName, path, runId, mcapName })
            cli.ArgumentList.Add(argument);

        using var child = Process.Start(cli) ?? throw new InvalidOperationException("Failed to start MCAP verifier");
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync(cancellation);
            var stderr = child.StandardError.ReadToEndAsync(cancellation);
            await child.WaitForExitAsync(cancellation);
            var output = await stdout;
            Require(child.ExitCode == expectedExit, $"Verifier exit {child.ExitCode}: {output} {await stderr}");
            return JsonDocument.Parse(output);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }

}
finally
{
    work.Delete(recursive: true);
}

static int EphemeralPort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

static void Require(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}

sealed class RuntimeLifetime : IDisposable, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private readonly IDisposable listeners;
    private IDisposable? events;
    private IHostApplicationLifetime? lifetime;

    /// <summary>受け入れ試験で RuntimeHost の起動を観測するため、ホストの診断通知を購読します。</summary>
    public RuntimeLifetime() => listeners = DiagnosticListener.AllListeners.Subscribe(this);

    /// <summary>ホストの診断通知だけを購読します。</summary>
    /// <param name="listener">登録された診断通知の発行元。</param>
    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "Microsoft.Extensions.Hosting") events = listener.Subscribe(this);
    }

    /// <summary>ホストの構築を観測し、停止の操作を記憶します。</summary>
    /// <param name="item">ホストから通知された診断イベント。</param>
    public void OnNext(KeyValuePair<string, object?> item)
    {
        if (item.Key == "HostBuilt" && item.Value is IHost host)
            lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
    }

    /// <summary>受け入れ試験で起動した RuntimeHost に停止を要求します。</summary>
    public void Stop() => lifetime?.StopApplication();
    /// <summary>起動を観測する購読がエラーで終わったときに呼ばれます。</summary>
    /// <param name="error">診断通知の発行元の例外。</param>
    public void OnError(Exception error) { }
    /// <summary>起動を観測する購読が完了したときに呼ばれます。</summary>
    public void OnCompleted() { }

    /// <summary>ホストの起動と診断の購読を解除します。</summary>
    public void Dispose()
    {
        events?.Dispose();
        listeners.Dispose();
    }
}

sealed class Kickoff(RefereeCommandSnapshot snapshot) : IRefereeCommandSource
{
    /// <summary>受け入れ試験用に固定した開始の審判状態を返します。</summary>
    /// <param name="previous">呼び出し元が持つ前回の指令番号。固定入力では照合しません。</param>
    /// <param name="token">取り消しトークン。固定入力は待機しません。</param>
    /// <returns>受け入れ試験の開始用審判パケット。</returns>
    public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(uint? previous, CancellationToken token) =>
        ValueTask.FromResult(snapshot);
}

sealed class Observations(params RefereeLifecycleObservation[] items) : IRefereeLifecycleObservationSource
{
    private readonly Queue<RefereeLifecycleObservation> queue = new(items);

    /// <summary>受け入れ試験で用意した次の審判と管理 API の観測を返します。</summary>
    /// <param name="previous">前回の観測要求番号。順番は用意した観測の並びに従います。</param>
    /// <param name="token">取り消しを通知するトークン。</param>
    /// <returns>次の審判パケットと API の観測。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が取り消したとき。</exception>
    /// <exception cref="InvalidOperationException">次の観測が用意されていないとき。</exception>
    public Task<RefereeLifecycleObservation> WaitForNextAsync(long previous, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(queue.Dequeue());
    }
}

sealed class NoControl : IGameControllerControlClient
{
    /// <summary>継続操作の提示を行わない試験用クライアントの読み取りです。</summary>
    /// <param name="token">呼び出し元の取り消しトークン。読み取りは待機しません。</param>
    /// <returns>継続操作がないことを示す null。</returns>
    public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken token) =>
        Task.FromResult<GameControllerContinuationState?>(null);

    /// <summary>受け入れ試験で審判操作が要求された場合に失敗させます。</summary>
    /// <param name="action">要求された審判操作。</param>
    /// <param name="token">呼び出し元の取り消しトークン。送信は始めません。</param>
    /// <returns>値は返りません。</returns>
    /// <exception cref="InvalidOperationException">この境界に操作の送信が要求されたとき。</exception>
    public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken token) =>
        throw new InvalidOperationException("This fixture must never send control commands");
}
