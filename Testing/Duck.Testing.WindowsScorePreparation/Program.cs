#nullable enable
using System.Diagnostics;
using System.Globalization;
using Google.Protobuf;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

await (args is ["--mock"] ? Mock() : args is ["--discover", var root, var since, var commit] ? DiscoverAndRun(root, since, commit) :
    Task.FromException(new ArgumentException("Use --mock or --discover <results-root> <UTC-start> <commit>.")));

/// <summary>指定時刻以降の同一 Run に属する三つのコンテナと公開ポートを発見します。</summary>
static async Task DiscoverAndRun(string root, string since, string commit)
{
    Require(System.Text.RegularExpressions.Regex.IsMatch(commit, @"\A[a-f0-9]{40}\z"), "expected a full source commit");
    var launched = DateTimeOffset.Parse(since, System.Globalization.CultureInfo.InvariantCulture);
    Require((DateTimeOffset.UtcNow - launched).TotalSeconds is >= 0 and <= 120, "invalid launch time");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
    var token = timeout.Token;
    var services = new[] { "game-controller", "development-udp-transfer", "cm4-sim" };
    while (true)
    {
        var ids = (await Docker(token, "ps", "-q", "--no-trunc"))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (ids.Length != 0)
        {
            var rows = await InspectRunning(ids, token);
            var labels = rows.Select(row => row.GetProperty("Config").GetProperty("Labels")).ToArray();
            var run = labels[0].GetProperty("duck.aspire.run").GetString()!;
            var project = labels[0].GetProperty("com.docker.compose.project").GetString();
            Require(System.Text.RegularExpressions.Regex.IsMatch(run, @"\Alocal-\d{8}T\d{6}Z-[a-f0-9]{32}\z") &&
                DateTimeOffset.ParseExact(run[6..22], "yyyyMMdd'T'HHmmss'Z'", null,
                    System.Globalization.DateTimeStyles.AssumeUniversal) >= launched.AddSeconds(-1), "foreign or old Run");
            Require(labels.All(label => OwnedLabels(label, run, project,
                label.GetProperty("com.docker.compose.service").GetString()!)), "mixed Run ownership");
            var matches = services.Select(service => rows.Where(row => OwnedLabels(
                row.GetProperty("Config").GetProperty("Labels"), run, project, service)).ToArray()).ToArray();
            Require(matches.All(group => group.Length <= 1), "duplicate owned service");
            if (matches.All(group => group.Length == 1))
            {
                var owner = matches[2][0];
                var binding = owner.GetProperty("NetworkSettings").GetProperty("Ports").GetProperty("8082/tcp").EnumerateArray().Single();
                Require(binding.GetProperty("HostIp").GetString() == "127.0.0.1", "foreign GC binding");
                var directory = Path.Combine(Path.GetFullPath(root), run);
                await Run([run, .. matches.Select(group => group[0].GetProperty("Id").GetString()!),
                    binding.GetProperty("HostPort").GetString()!, directory], commit, token);
                return;
            }
        }
        await Task.Delay(100, token);
    }
}


/// <summary>明示されたコンテナ・公開先・準備先を確認し、得点準備を進めます。</summary>
static async Task Run(string[] args, string commit, CancellationToken discoveryToken,
    Func<CancellationToken, string[], Task<string>>? docker = null, Func<ClientWebSocket, Uri, CancellationToken, Task>? connectWriter = null)
{
    if (args is not [var run, var gc, var transfer, var owner, var portText, var resultDirectory] ||
        !int.TryParse(portText, out int port) || port is < 1024 or > 65535 ||
        !System.Text.RegularExpressions.Regex.IsMatch(run, @"\Alocal-\d{8}T\d{6}Z-[a-f0-9]{32}\z") ||
        new[] { gc, transfer, owner }.Any(id => !System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[a-f0-9]{64}\z")))
        throw new ArgumentException("Expected Run ID, GC ID, transfer ID, CM4 ID, mapped port and Run directory.");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(discoveryToken);
    var token = timeout.Token;
    JsonElement? pinned = null;
    string? trackerBinding = null;
    /// <summary>審判を操作する前に実行コンテナとループバック公開先を再照合します。</summary>
    async Task Own()
    {
        using var ownership = CancellationTokenSource.CreateLinkedTokenSource(token);
        ownership.CancelAfter(TimeSpan.FromSeconds(3));
        var running = await (docker ?? Docker)(ownership.Token, ["ps", "-q", "--no-trunc"]);
        var active = await InspectRunning(running.Split('\n', StringSplitOptions.TrimEntries |
            StringSplitOptions.RemoveEmptyEntries), ownership.Token, docker);
        Require(active.All(row => row.GetProperty("Config").GetProperty("Labels")
            .GetProperty("duck.aspire.run").GetString() == run), "another container is active");
        Require(new[] { gc, transfer, owner }.All(id => active.Any(row => row.GetProperty("Id").GetString() == id)),
            "READY container ID missing");
        var rows = new[] { gc, transfer, owner }.Select(id =>
            active.Single(row => row.GetProperty("Id").GetString() == id)).ToArray();
        var project = rows[0].GetProperty("Config").GetProperty("Labels").GetProperty("com.docker.compose.project").GetString();
        var ids = new[] { gc, transfer, owner };
        var services = new[] { "game-controller", "development-udp-transfer", "cm4-sim" };
        Require(services.All(service => active.Count(row => OwnedLabels(
            row.GetProperty("Config").GetProperty("Labels"), run, project, service)) == 1), "duplicate or missing owned service");
        for (int i = 0; i < rows.Length; i++)
        {
            var labels = rows[i].GetProperty("Config").GetProperty("Labels");
            Require(rows[i].GetProperty("Id").GetString() == ids[i] && rows[i].GetProperty("State").GetProperty("Running").GetBoolean() &&
                OwnedLabels(labels, run, project, services[i]), "ownership mismatch");
            if (i < 2)
                Require(rows[i].GetProperty("HostConfig").GetProperty("NetworkMode").GetString() == "container:" + owner, "namespace mismatch");
        }
        Require(rows[0].GetProperty("Image").GetString() == "sha256:d62d772de063c2951f600a0b7898803f97822f4f46a412a731e42f7d82a99dc7", "GC image mismatch");
        if (pinned is { } expected)
        {
            Require(expected.GetArrayLength() == rows.Length, "READY container count mismatch");
            for (var i = 0; i < rows.Length; i++)
            {
                var identity = expected.EnumerateArray().Single(item => item.GetProperty("service").GetString() == services[i]);
                Require(identity.GetProperty("containerId").GetString() == ids[i] &&
                    identity.GetProperty("runtimeImage").GetString() == rows[i].GetProperty("Image").GetString(),
                    "READY container identity changed");
            }
            RequireLoopbackBinding(rows[2], "39111/udp", trackerBinding);
        }
        var binding = rows[2].GetProperty("NetworkSettings").GetProperty("Ports").GetProperty("8082/tcp").EnumerateArray().Single();
        Require(binding.GetProperty("HostIp").GetString() == "127.0.0.1" && binding.GetProperty("HostPort").GetString() == portText, "binding mismatch");
    }
    /// <summary>当該 Run のループバック公開先から審判の観測サンプルを取り出します。</summary>
    async Task<Sample> Udp()
    {
        var wire = await Docker(token, "exec", transfer, "dotnet", "/app/Duck.Testing.DevelopmentUdpTransfer.dll", "--observe", "referee");
        return DecodeScoreSample(wire);
    }
    Console.WriteLine($"run={run} gc={gc}");
    var directory = Path.GetFullPath(resultDirectory);
    Require(Path.GetFileName(directory) == run, "handoff directory is not this Run ID");
    var path = Path.Combine(directory, "final-transport-ready.json");
    await PrepareFinalTransport(new($"ws://127.0.0.1:{port}/api/control"), Own, Udp, async () =>
    {
        while (!File.Exists(path))
            await Task.Delay(50, token);
        var json = await File.ReadAllTextAsync(path, token);
        var ready = ValidateReady(json, run, commit);
        using var metadata = JsonDocument.Parse(json);
        Require(metadata.RootElement.GetProperty("controlBinding").GetString() == "127.0.0.1:" + portText,
            "READY control binding mismatch");
        trackerBinding = metadata.RootElement.GetProperty("trackerBinding").GetString();
        pinned = metadata.RootElement.GetProperty("containers").Clone();
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        return ready;
    }, Path.Combine(directory, "score-preparation-complete.json"), token, connectWriter);
}

/// <summary>現行の審判転送形式から時刻付きの本文を復号し、審判パケットの鮮度を確認します。</summary>
static Sample DecodeScoreSample(string wire)
{
    var separator = wire.IndexOf(':');
    Require(separator > 0 && separator <= 19 &&
        long.TryParse(wire.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
        ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks, "invalid referee receive timestamp");
    var payload = Convert.FromBase64String(wire[(separator + 1)..].Trim());
    Require(payload.Length is > 0 and <= 65507, "invalid referee UDP length");
    var p = Referee.Parser.ParseFrom(payload);
    var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000m - p.PacketTimestamp;
    Require(age is >= -100_000 and <= 1_000_000, $"{DateTimeOffset.UtcNow:o} field=UDP.packetTimestamp age_us={age}");
    return new(p.Stage.ToString(), p.Command.ToString(), p.Blue?.HasScore == true ? p.Blue.Score : -1L,
        p.Yellow?.HasScore == true ? p.Yellow.Score : -1L, p.HasStageTimeLeft ? p.StageTimeLeft : 0, p.PacketTimestamp, p.CommandCounter, p.Blue?.Name, p.Yellow?.Name);
}

/// <summary>準備用クライアントで審判を後半 STOP と得点確定まで進め、終了操作を AppHost に委ねます。</summary>
static async Task PrepareFinalTransport(Uri uri, Func<Task> own, Func<Task<Sample>> udp,
    Func<Task<Ready>> ready, string marker, CancellationToken token,
    Func<ClientWebSocket, Uri, CancellationToken, Task>? connectWriter = null)
{
    await own();
    var identity = await ready();
    var baseline = identity.PacketTimestamp;
    using var reservation = new FileStream(marker + ".lock", FileMode.CreateNew, FileAccess.Write,
        FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
    Require(!File.Exists(marker), "completion marker already exists");
    await own();
    using var writer = new ClientWebSocket();
    writer.Options.Proxy = null;
    if (connectWriter is null)
        await writer.ConnectAsync(uri, token);
    else
        await connectWriter(writer, uri, token);

    var initial = await Observe("NORMAL_FIRST_HALF_PRE", "NormalFirstHalfPre", "STOP", "Stop", baseline);
    await Send(new { changeStageChange = new { newStage = "NORMAL_SECOND_HALF" } });
    var halted = await Observe("NORMAL_SECOND_HALF", "NormalSecondHalf", "HALT", "Halt", initial.Timestamp);
    await Send(new { newCommandChange = new { command = new { type = "STOP", forTeam = "UNKNOWN" } } });
    var stopped = await Observe("NORMAL_SECOND_HALF", "NormalSecondHalf", "STOP", "Stop", halted.Timestamp);
    await Send(new { updateTeamStateChange = new { forTeam = "YELLOW", goals = 8 } });
    var yellow = await Observe("NORMAL_SECOND_HALF", "NormalSecondHalf", "STOP", "Stop", stopped.Timestamp, yellow: 8, counter: stopped.Counter);
    await Send(new { updateTeamStateChange = new { forTeam = "BLUE", goals = 10 } });
    var prepared = await Observe("NORMAL_SECOND_HALF", "NormalSecondHalf", "STOP", "Stop", yellow.Timestamp,
        blue: 10, yellow: 8, counter: stopped.Counter, requireOffer: true);
    await writer.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, token);
    Require(writer.State == WebSocketState.Closed && writer.CloseStatus == WebSocketCloseStatus.NormalClosure,
        "writer did not close normally");
    writer.Dispose();
    await Publish(marker, identity, prepared, token);
    Console.WriteLine($"Published {marker}; preparation operations=4; external termination operations=0.");

    /// <summary>準備操作に対する新しい UDP と API の観測が同一状態になるまで待ちます。</summary>
    async Task<Sample> Observe(string stage, string udpStage, string command, string udpCommand, ulong after, int blue = 0, int yellow = 0, uint? counter = null, bool requireOffer = false)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await own();
            using var reader = new ClientWebSocket();
            reader.Options.Proxy = null;
            await reader.ConnectAsync(uri, token);
            var (state, controller, apiAt) = await ReadMatchSnapshot(reader, token, requireManual: true);
            var packet = await udp();
            var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000m - packet.Timestamp;
            Require(age is >= -100_000 and <= 1_000_000 && Stopwatch.GetElapsedTime(apiAt) <= TimeSpan.FromSeconds(1),
                "stale API or UDP");
            var teams = state.GetProperty("teamState");
            Require(baseline != after || packet.Blue == 0 && packet.Yellow == 0 &&
                teams.GetProperty("BLUE").GetProperty("goals").GetInt32() == 0 &&
                teams.GetProperty("YELLOW").GetProperty("goals").GetInt32() == 0, "unexpected score");
            Require(!string.IsNullOrWhiteSpace(packet.BlueName) && !string.IsNullOrWhiteSpace(packet.YellowName) &&
                packet.BlueName == teams.GetProperty("BLUE").GetProperty("name").GetString() &&
                packet.YellowName == teams.GetProperty("YELLOW").GetProperty("name").GetString(), "team identity mismatch");
            Require(counter is null || packet.Counter == counter, "STOP counter changed");
            if (packet.Blue == blue && packet.Yellow == yellow &&
                teams.GetProperty("BLUE").GetProperty("goals").GetInt32() == blue &&
                teams.GetProperty("YELLOW").GetProperty("goals").GetInt32() == yellow &&
                (!requireOffer || HasEndGameOffer(controller)) && packet.Timestamp > after && packet.Stage == udpStage && packet.Command == udpCommand &&
                state.GetProperty("stage").GetString() == stage &&
                state.GetProperty("command").GetProperty("type").GetString() == command &&
                state.GetProperty("command").GetProperty("forTeam").GetString() == "UNKNOWN" &&
                state.GetProperty("gameState").GetProperty("type").GetString() == command &&
                packet.Microseconds > 0 && ReadClock(state) > 0 &&
                Math.Abs(packet.Microseconds - ReadClock(state) * 1_000_000) <= 1_000_000)
            {
                Console.WriteLine($"matched {stage}/{command} UDP={packet.Timestamp} counter={packet.Counter} clock_us={packet.Microseconds}");
                return packet;
            }
            await Task.Delay(50, token);
        }
    }

    /// <summary>準備に必要な変更を審判 API へ送ります。</summary>
    Task Send(object change) => writer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { change }),
        WebSocketMessageType.Text, true, token);
}

/// <summary>得点差終了の操作を審判 API で選択できるかを判定します。</summary>
static bool HasEndGameOffer(JsonElement controller) =>
    controller.TryGetProperty("continueActions", out var actions) && actions.ValueKind == JsonValueKind.Array &&
    actions.EnumerateArray().Any(action =>
        action.GetProperty("type").GetString() == "END_GAME" &&
        action.GetProperty("forTeam").GetString() == "UNKNOWN" &&
        action.GetProperty("state").GetString() == "READY_MANUAL" &&
        action.TryGetProperty("continuationIssues", out var issues) &&
        issues.ValueKind == JsonValueKind.Array && issues.GetArrayLength() == 0);

/// <summary>準備開始記録を Run ID、コミット、観測時刻と照合します。</summary>
static Ready ValidateReady(string json, string run, string commit)
{
    using var doc = JsonDocument.Parse(json);
    var root = doc.RootElement;
    Require(root.GetProperty("runId").GetString() == run &&
        root.GetProperty("sourceCommit").GetString() == commit, "READY identity mismatch");
    var stamp = root.GetProperty("packetTimestamp").GetUInt64();
    var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000m - stamp;
    Require(age is >= -100_000 and <= 1_000_000, "READY is stale");
    return new Ready(run, commit, stamp);
}

/// <summary>新鮮な準備完了記録を作り、書き込みを完了してから AppHost に公開します。</summary>
static async Task Publish(string marker, Ready ready, Sample prepared, CancellationToken token)
{
    var temporary = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
        await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(output, new
            {
                runId = ready.RunId,
                sourceCommit = ready.SourceCommit,
                readyPacketTimestamp = ready.PacketTimestamp,
                preparedPacketTimestamp = prepared.Timestamp,
                commandCounter = prepared.Counter,
            }, cancellationToken: token);
            output.Flush(flushToDisk: true);
        }

        token.ThrowIfCancellationRequested();
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000m - prepared.Timestamp;
        Require(age is >= -100_000 and <= 1_000_000, "prepared UDP became stale before publication");
        File.Move(temporary, marker);
    }
    finally
    {
        File.Delete(temporary);
    }
}

/// <summary>審判 API の残り時間を秒に変換します。</summary>
static decimal ReadClock(JsonElement state) =>
    state.GetProperty("stageTimeLeft").GetString() is { } clock && clock.EndsWith('s') &&
    decimal.TryParse(clock[..^1], System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;

/// <summary>接続から試合状態、審判の継続候補、受信時刻を取得します。</summary>
static async Task<(JsonElement Match, JsonElement Controller, long OldestReceivedAt)> ReadMatchSnapshot(WebSocket socket, CancellationToken token, bool requireManual = false)
{
    JsonElement? match = null;
    JsonElement? controllerState = null;
    var manual = false;
    long matchAt = long.MaxValue, controllerAt = long.MaxValue, configAt = long.MaxValue;
    while (match is null || controllerState is null || (requireManual && !manual))
    {
        token.ThrowIfCancellationRequested();
        var frame = await Receive(socket, token);
        var receivedAt = Stopwatch.GetTimestamp();
        if (requireManual && frame.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object)
        {
            Require(config.TryGetProperty("autoContinue", out var enabled) &&
                enabled.ValueKind == JsonValueKind.False, "autoContinue must be false");
            manual = true;
            configAt = receivedAt;
        }
        if (frame.TryGetProperty("gcState", out var controller) && controller.ValueKind == JsonValueKind.Object)
        {
            controllerState = controller;
            controllerAt = receivedAt;
        }
        if (frame.TryGetProperty("matchState", out var state) && state.ValueKind == JsonValueKind.Object)
        {
            match = state;
            matchAt = receivedAt;
        }
    }
    token.ThrowIfCancellationRequested();
    return (match.Value, controllerState.Value, Math.Min(configAt, Math.Min(matchAt, controllerAt)));
}

/// <summary>WebSocket の一つの JSON メッセージを最後まで読み取ります。</summary>
static async Task<JsonElement> Receive(WebSocket socket, CancellationToken token)
{
    using var stream = new MemoryStream();
    var buffer = new byte[8192];
    while (true)
    {
        var packet = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
        Require(packet.MessageType == WebSocketMessageType.Text && stream.Length + packet.Count <= 1024 * 1024, "invalid control message");
        stream.Write(buffer, 0, packet.Count);
        if (packet.EndOfMessage)
            return JsonDocument.Parse(stream.ToArray()).RootElement;
    }
}

/// <summary>対象ポートが想定のループバックアドレスだけに公開されていることを要求します。</summary>
static void RequireLoopbackBinding(JsonElement row, string port, string? expected)
{
    var binding = row.GetProperty("NetworkSettings").GetProperty("Ports").GetProperty(port);
    Require(binding.ValueKind == JsonValueKind.Array && binding.GetArrayLength() == 1 &&
        binding[0].GetProperty("HostIp").GetString() == "127.0.0.1" &&
        expected == "127.0.0.1:" + binding[0].GetProperty("HostPort").GetString(),
        $"READY binding changed for {port}");
}

/// <summary>指定した完全 ID の Docker コンテナ情報を取得します。</summary>
static async Task<JsonElement[]> InspectRunning(string[] ids, CancellationToken token,
    Func<CancellationToken, string[], Task<string>>? inspect = null)
{
    Require(ids.Length > 0 && ids.Distinct(StringComparer.Ordinal).Count() == ids.Length &&
        ids.All(id => System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[a-f0-9]{64}\z")), "invalid Docker ID list");
    const string format = """{"Id":{{json .Id}},"Image":{{json .Image}},"Config":{"Labels":{{json .Config.Labels}}},"State":{"Running":{{json .State.Running}}},"HostConfig":{"NetworkMode":{{json .HostConfig.NetworkMode}}},"NetworkSettings":{"Ports":{"8082/tcp":{{json (index .NetworkSettings.Ports "8082/tcp")}},"39111/udp":{{json (index .NetworkSettings.Ports "39111/udp")}}}}}""";
    var output = await (inspect ?? Docker)(token, ["inspect", "--type", "container", "--format", format, .. ids]);
    var rows = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    Require(rows.Select(row => row.GetProperty("Id").GetString()!).Order().SequenceEqual(ids.Order()),
        "inspect result IDs differ");
    return rows;
}


/// <summary>Docker Desktop コンテキストで照会を実行し、失敗を呼び出し元に返します。</summary>
static async Task<string> Docker(CancellationToken token, params string[] args)
{
    var info = new ProcessStartInfo("docker") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in new[] { "--context", "desktop-linux" }.Concat(args))
        info.ArgumentList.Add(arg);
    using var process = Process.Start(info) ?? throw new InvalidOperationException("Docker unavailable");
    var stdout = process.StandardOutput.ReadToEndAsync(token);
    var stderr = process.StandardError.ReadToEndAsync(token);
    try
    {
        await process.WaitForExitAsync(token);
    }
    catch (OperationCanceledException)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        throw new OperationCanceledException($"Docker {args[0]} deadline expired", token);
    }
    Require(process.ExitCode == 0, "Docker evidence unavailable");
    var output = await stdout;
    var errors = await stderr;
    return args[0] == "logs"
        ? string.Join("\n", (output + "\n" + errors).Split('\n').Order(StringComparer.Ordinal))
        : output.Trim();
}

/// <summary>準備完了記録とコンテナ識別の取り違えを模擬して検証します。</summary>
static async Task MockReadyOwnership()
{
    const string run = "local-20261210T134406Z-1c8e184b6ff04a9daecb6b09c8135744";
    const string commit = "0123456789abcdef0123456789abcdef01234567";
    const string gcImage = "sha256:d62d772de063c2951f600a0b7898803f97822f4f46a412a731e42f7d82a99dc7";
    string[] ids = [new('a', 64), new('b', 64), new('c', 64)];
    string[] services = ["game-controller", "development-udp-transfer", "cm4-sim"];
    string[] images = [gcImage, "sha256:" + ids[1], "sha256:" + ids[2]];
    foreach (var scenario in new[] { "normal", "id", "image", "udp" })
    {
        var directory = Directory.CreateTempSubdirectory("duck237-owned-");
        var runDir = directory.CreateSubdirectory(run);
        var readyPath = Path.Combine(runDir.FullName, "final-transport-ready.json");
        var stamp = (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000);
        await File.WriteAllTextAsync(readyPath, JsonSerializer.Serialize(new
        {
            runId = run, sourceCommit = commit, packetTimestamp = stamp,
            controlBinding = "127.0.0.1:18082", trackerBinding = "127.0.0.1:49111",
            containers = services.Select((service, i) => new { service, containerId = ids[i], runtimeImage = images[i] }),
        }));
        var inspectCalls = 0;
        var controlConnections = 0;
        var rejected = false;
        try
        {
            await Run([run, .. ids, "18082", runDir.FullName], commit, CancellationToken.None,
                (_, args) =>
                {
                    var replaced = inspectCalls > 0 && scenario == "id";
                    string[] currentIds = [ids[0], ids[1], replaced ? new string('d', 64) : ids[2]];
                    if (args[0] == "ps")
                        return Task.FromResult(string.Join('\n', currentIds));
                    Require(args[0] == "inspect", "unexpected Docker operation");
                    var changed = ++inspectCalls == 2;
                    return Task.FromResult(string.Join('\n', services.Select((service, i) => JsonSerializer.Serialize(new
                    {
                        Id = currentIds[i],
                        Image = changed && scenario == "image" && i == 2 ? "sha256:" + new string('e', 64) : images[i],
                        Config = new { Labels = new Dictionary<string, string>
                        {
                            ["duck.aspire.owner"] = "duck-apphost", ["duck.aspire.stack"] = run, ["duck.aspire.run"] = run,
                            ["com.docker.compose.project"] = run, ["com.docker.compose.service"] = service,
                        } },
                        State = new { Running = true },
                        HostConfig = new { NetworkMode = i < 2 ? "container:" + ids[2] : "bridge" },
                        NetworkSettings = new { Ports = new Dictionary<string, object>
                        {
                            ["8082/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "18082" } },
                            ["39111/udp"] = new[] { new { HostIp = "127.0.0.1", HostPort = changed && scenario == "udp" ? "49112" : "49111" } },
                        } },
                    }))));
                },
                (_, _, _) =>
                {
                    controlConnections++;
                    throw new InvalidOperationException("writer boundary reached");
                });
        }
        catch (InvalidOperationException error) when ((scenario, error.Message) is
            ("normal", "writer boundary reached") or ("image", "READY container identity changed") or
            ("udp", "READY binding changed for 39111/udp"))
        {
            rejected = scenario != "normal";
        }
        catch (InvalidOperationException error) when (scenario == "id" && error.Message == "READY container ID missing")
        {
            rejected = true;
        }

        Require(inspectCalls == 2 && rejected == (scenario != "normal") &&
            controlConnections == (scenario == "normal" ? 1 : 0) &&
            !File.Exists(Path.Combine(runDir.FullName, "score-preparation-complete.json")), "ownership regression " + scenario);
        File.Delete(readyPath);
        runDir.Delete();
        directory.Delete();
        Console.WriteLine($"PASS READY inspect {scenario}: writer_connections={controlConnections}; operations=0");
    }
}

/// <summary>現在の時刻付き転送形式を使って準備側の実際のデコード境界を確認します。</summary>
static void MockRefereeObserverWire()
{
    var now = DateTimeOffset.UtcNow;
    var packet = new Referee
    {
        PacketTimestamp = (ulong)(now.ToUnixTimeMilliseconds() * 1000),
        Stage = Referee.Types.Stage.NormalSecondHalf,
        Command = Referee.Types.Command.Stop,
        CommandCounter = 8,
        Blue = new() { Name = "Blue", Score = 10 },
        Yellow = new() { Name = "Yellow", Score = 8 },
        StageTimeLeft = 500_000,
    };
    var encoded = Convert.ToBase64String(packet.ToByteArray());
    var wire = $"{now.UtcDateTime.Ticks}:{encoded}";
    var sample = DecodeScoreSample(wire);
    Require(sample.Blue == 10 && sample.Yellow == 8 && sample.Timestamp == packet.PacketTimestamp &&
        sample.Counter == 8 && sample.Microseconds == 500_000, "timestamped referee payload differs");
    Console.WriteLine("PASS referee wire timestamped payload");
    packet.PacketTimestamp = (ulong)(now.AddSeconds(-10).ToUnixTimeMilliseconds() * 1000);
    var stale = Convert.ToBase64String(packet.ToByteArray());
    foreach (var (name, value) in new[] { ("missing-timestamp", encoded), ("invalid-timestamp", "bad:" + encoded),
        ("out-of-range-timestamp", "9999999999999999999:" + encoded), ("overlong-timestamp", "00000000000000000001:" + encoded), ("empty-payload", $"{now.UtcDateTime.Ticks}:"),
        ("invalid-payload", $"{now.UtcDateTime.Ticks}:##"), ("stale-packet", $"{now.UtcDateTime.Ticks}:{stale}") })
    {
        var rejected = false;
        try { DecodeScoreSample(value); }
        catch (Exception error) when (error is InvalidOperationException or FormatException) { rejected = true; }
        Require(rejected, "referee wire was accepted: " + name);
        Console.WriteLine("PASS referee wire rejected " + name);
    }
}

/// <summary>得点準備と記録発行の成功・拒否条件を外部機器なしで検証します。</summary>
static async Task Mock()
{
    MockRefereeObserverWire();
    await MockReadyOwnership();
    var mockId = new string('a', 64);
    var inspected = await InspectRunning([mockId], CancellationToken.None, (_, arguments) =>
    {
        Require(arguments[4].Contains("index .NetworkSettings.Ports \"8082/tcp\"") &&
            arguments[4].Contains("index .NetworkSettings.Ports \"39111/udp\""), "inspect projection omitted a port");
        return Task.FromResult(JsonSerializer.Serialize(new
        {
            Id = mockId,
            NetworkSettings = new { Ports = new Dictionary<string, object>
            {
                ["8082/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "18082" } },
                ["39111/udp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "49111" } },
            } },
        }));
    });
    RequireLoopbackBinding(inspected.Single(), "39111/udp", "127.0.0.1:49111");
    Console.WriteLine("PASS inspect projection and loopback binding");
    foreach (var scenario in new[] { "other-run", "stale-udp", "auto-continue", "nonzero", "team-mismatch", "ordinary-stop", "initial-halt", "changed-counter", "no-offer", "wrong-commit",
        "close-failure", "close-timeout", "stale-after-close", "ownership-changed", "existing-marker", "competing-marker", "competing-client", "normal" })
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = timeout.Token;
        const string mockCommit = "0123456789abcdef0123456789abcdef01234567";
        var directory = Directory.CreateTempSubdirectory("duck237-mock-");
        var marker = Path.Combine(directory.FullName, "score-preparation-complete.json");
        if (scenario == "existing-marker")
            File.WriteAllText(marker, "original");
        using var competitor = scenario == "competing-client"
            ? new FileStream(marker + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)
            : null;
        using var listener = new HttpListener();
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        int sent = 0;
        var server = Task.Run(async () =>
        {
            using var writer = (await (await listener.GetContextAsync().WaitAsync(token)).AcceptWebSocketAsync(null)).WebSocket;
            var receive = Task.Run(async () =>
            {
                for (int i = 0; i < 4; i++)
                {
                    var change = (await Receive(writer, token)).GetProperty("change");
                    if (i == 0)
                        Require(change.GetProperty("changeStageChange").GetProperty("newStage").GetString() == "NORMAL_SECOND_HALF", "mock stage payload");
                    else if (i == 1)
                    {
                        var command = change.GetProperty("newCommandChange").GetProperty("command");
                        Require(command.GetProperty("type").GetString() == "STOP" && command.GetProperty("forTeam").GetString() == "UNKNOWN", "mock STOP payload");
                    }
                    if (i >= 2)
                    {
                        var score = change.GetProperty("updateTeamStateChange");
                        Require(score.GetProperty("forTeam").GetString() == (i == 2 ? "YELLOW" : "BLUE") &&
                            score.GetProperty("goals").GetInt32() == (i == 2 ? 8 : 10), "mock score payload");
                    }
                    Interlocked.Increment(ref sent);
                }
            }, token);
            while (!token.IsCancellationRequested)
            {
                using var reader = (await (await listener.GetContextAsync().WaitAsync(token)).AcceptWebSocketAsync(null)).WebSocket;
                int step = Volatile.Read(ref sent);
                string stage = step == 0 ? (scenario == "ordinary-stop" ? "NORMAL_FIRST_HALF" : "NORMAL_FIRST_HALF_PRE") : "NORMAL_SECOND_HALF";
                string command = step >= 2 || (step == 0 && scenario != "initial-halt") ? "STOP" : "HALT";
                foreach (var message in new object[] { new { gcState = new { continueActions = step == 4 && scenario != "no-offer" ? new[] { new { type = "END_GAME", forTeam = "UNKNOWN", state = "READY_MANUAL", continuationIssues = Array.Empty<string>() } } : [] } }, new { config = new { autoContinue = scenario == "auto-continue" } },
                    new { matchState = new { stage, command = new { type = command, forTeam = "UNKNOWN" }, gameState = new { type = command },
                        stageTimeLeft = step == 0 ? "300s" : "45s", teamState = new { BLUE = new { name = "Blue", goals = step == 4 ? 10 : scenario == "nonzero" ? 1 : 0 }, YELLOW = new { name = "Yellow", goals = step >= 3 ? 8 : 0 } } } } })
                    await reader.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, token);
                await Task.Delay(25, token);
                if (step == 4 && scenario != "no-offer") break;
            }
            await receive;
            var close = await writer.ReceiveAsync(new ArraySegment<byte>(new byte[128]), token);
            Require(close.MessageType == WebSocketMessageType.Close && close.CloseStatus == WebSocketCloseStatus.NormalClosure,
                "expected writer close");
            Require(!File.Exists(marker), "handoff was issued before writer close");
            if (scenario == "close-timeout")
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (scenario == "stale-after-close")
                await Task.Delay(1100, token);
            if (scenario == "competing-marker")
                File.WriteAllText(marker, "original");
            await writer.CloseOutputAsync(scenario == "close-failure" ? WebSocketCloseStatus.InternalServerError :
                WebSocketCloseStatus.NormalClosure, string.Empty, token);
        }, token);
        bool passed = false;
        var ownershipChecks = 0;
        try
        {
            await PrepareFinalTransport(new($"ws://127.0.0.1:{port}/api/control"), () =>
            {
                Require(++ownershipChecks != 2 || scenario != "ownership-changed", "READY container identity changed");
                return Task.CompletedTask;
            }, () =>
            {
                int step = Volatile.Read(ref sent);
                return Task.FromResult(new Sample(step == 0 ? (scenario == "ordinary-stop" ? "NormalFirstHalf" : "NormalFirstHalfPre") : "NormalSecondHalf",
                    step >= 2 || (step == 0 && scenario != "initial-halt") ? "Stop" : "Halt", step == 4 ? 10 : scenario == "nonzero" ? 1 : 0, step >= 3 ? 8 : 0, step == 0 ? 300_000_000 : 45_000_000, Stamp(scenario == "stale-udp" ? -2000 : 0), (uint)(scenario == "changed-counter" && step >= 3 ? 3 : Math.Min(step, 2)), scenario == "team-mismatch" ? "Other" : "Blue", "Yellow"));
            }, () => Task.FromResult(ValidateReady(JsonSerializer.Serialize(new
            {
                runId = scenario == "other-run" ? "foreign" : "owned",
                sourceCommit = scenario == "wrong-commit" ? new string('0', 40) : mockCommit,
                packetTimestamp = Stamp(-20),
            }), "owned", mockCommit)), marker, token);
            passed = true;
        }
        catch (InvalidOperationException ex) when (scenario != "normal" && ex.Message.Contains(scenario switch
        {
            "other-run" or "wrong-commit" => "READY identity mismatch",
            "close-failure" => "writer did not close normally",
            "ownership-changed" => "READY container identity changed",
            "stale-after-close" => "prepared UDP became stale before publication",
            "existing-marker" => "completion marker already exists",
            "stale-udp" => "stale API or UDP",
            "team-mismatch" => "team identity mismatch",
            "nonzero" => "unexpected score",
            "changed-counter" => "STOP counter changed",
            _ => "autoContinue must be false",
        })) { }
        catch (OperationCanceledException) when (scenario is "no-offer" or "ordinary-stop" or "initial-halt" or "close-timeout") { }
        catch (IOException) when (scenario is "competing-client" or "competing-marker") { }
        finally
        {
            if (!passed) await timeout.CancelAsync();
            try { await server; }
            catch (Exception ex) when (!passed && ex is OperationCanceledException or WebSocketException) { }
        }
        Require(passed == (scenario == "normal") && sent == (passed || scenario is "no-offer" or "close-failure" or "close-timeout" or "stale-after-close" or "competing-marker" ? 4 : scenario == "changed-counter" ? 3 : 0), scenario);
        if (passed)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(marker));
            var handoff = document.RootElement;
            Require(handoff.GetProperty("runId").GetString() == "owned" &&
                handoff.GetProperty("sourceCommit").GetString() == mockCommit &&
                handoff.GetProperty("preparedPacketTimestamp").GetUInt64() > handoff.GetProperty("readyPacketTimestamp").GetUInt64() &&
                handoff.GetProperty("commandCounter").GetUInt32() == 2, "invalid completion marker");
        }
        else if (scenario is "existing-marker" or "competing-marker")
            Require(File.ReadAllText(marker) == "original", "completion marker overwritten");
        else
            Require(!File.Exists(marker), "unexpected completion marker");
        Require(!Directory.EnumerateFiles(directory.FullName, "*.tmp").Any(), "temporary marker leaked");
        competitor?.Dispose();
        File.Delete(marker);
        directory.Delete();
        Console.WriteLine($"PASS {scenario}: operations={sent}; published={passed}");
    }
    /// <summary>模擬観測で使う現在時刻からのオフセットをマイクロ秒で返します。</summary>
    static ulong Stamp(int offset) => (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + offset) * 1000;
}

/// <summary>Docker ラベルを Run、プロジェクト、対象サービスと照合します。</summary>
static bool OwnedLabels(JsonElement labels, string run, string? project, string service)
{
    string? Label(string name) => labels.TryGetProperty(name, out var value) ? value.GetString() : null;
    return !string.IsNullOrWhiteSpace(project) && Label("duck.aspire.owner") == "duck-apphost" &&
    Label("duck.aspire.stack") == run && Label("duck.aspire.run") == run &&
    Label("com.docker.compose.project") == project && Label("com.docker.compose.service") == service;
}

/// <summary>準備条件が成立しない場合に理由を付けて処理を止めます。</summary>
static void Require(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}
/// <summary>審判 UDP で観測した試合状態、得点、時刻、両チームを保持します。</summary>
record Sample(string Stage, string Command, long Blue, long Yellow, long Microseconds, ulong Timestamp, uint Counter = 0, string? BlueName = null, string? YellowName = null);














/// <summary>AppHost が準備開始を認めた Run、コミット、審判観測の時刻です。</summary>
record Ready(string RunId, string SourceCommit, ulong PacketTimestamp);
