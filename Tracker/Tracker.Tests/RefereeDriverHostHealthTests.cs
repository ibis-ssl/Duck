using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;
using Duck.Testing.RefereeDriver.Hosting;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tracker.Tests;

/// <summary>実際の受信・API照合とHTTP経路を組み、標準CIの隔離した動的ポートで検証する。</summary>
public sealed class RefereeDriverHostHealthTests
{
    /// <summary>審判のヘルスチェックを有効にすると、HTTP の待ち受け先をコンテナ内では全インターフェース、コンテナ外ではループバックに設定することを確認します。</summary>
    [Theory]
    [InlineData(true, "http://0.0.0.0:39110")]
    [InlineData(false, "http://127.0.0.1:39110")]
    public void EnabledBindingFollowsExplicitContainerMode(bool container, string expected)
    {
        var builder = CreateBuilder("true", container);
        RefereeDriverHost.ConfigureHttp(builder);

        Assert.Equal(expected, builder.Configuration["urls"]);
    }

    /// <summary>ヘルスチェックの有効化が未設定または false の場合、既存の HTTP 待ち受け先を変更しないことを確認します。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void DisabledBindingPreservesExistingSettings(string? enabled)
    {
        var builder = CreateBuilder(enabled, true);
        builder.Configuration["urls"] = "http://127.0.0.1:42345";
        RefereeDriverHost.ConfigureHttp(builder);

        Assert.Equal("http://127.0.0.1:42345", builder.Configuration["urls"]);
    }

    /// <summary>審判パケットと API が一致すると命令と受信情報を HTTP 200 で返し、照会だけでは証拠の有効期間を延ばさず 3 秒を過ぎると 503 になることを確認します。</summary>
    [Fact]
    public async Task HealthReportsActualEvidenceAndExpiresWithoutRefreshingEitherInput()
    {
        await using var fixture = await HttpFixture.CreateAsync();
        Assert.True((await fixture.Core.Matcher.ReadAsync(fixture.Core.Token)).IsReady);
        using var response = await fixture.Client.GetAsync("/health/referee");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.True(root.GetProperty("isReady").GetBoolean());
        Assert.Equal("Matched", root.GetProperty("reason").GetString());
        var refereeCommand = root.GetProperty("refereeCommand");
        Assert.Equal((int)Referee.Types.Command.Halt, refereeCommand.GetProperty("command").GetInt32());
        Assert.Equal(7u, refereeCommand.GetProperty("commandCounter").GetUInt32());
        Assert.Equal("yellow", refereeCommand.GetProperty("yellowTeamName").GetString());
        var diagnostic = root.GetProperty("diagnostic");
        Assert.Equal("referee", diagnostic.GetProperty("inputId").GetString());
        Assert.Equal("host-run", diagnostic.GetProperty("identity").GetProperty("runId").GetString());
        Assert.Equal("referee-driver", diagnostic.GetProperty("identity").GetProperty("resourceId").GetString());
        Assert.Equal(new string('d', 64), diagnostic.GetProperty("identity").GetProperty("containerId").GetString());
        Assert.Equal(1, diagnostic.GetProperty("identity").GetProperty("generation").GetInt64());
        Assert.Equal(1, diagnostic.GetProperty("receiverEpoch").GetInt64());
        Assert.Equal("192.0.2.70:11003", diagnostic.GetProperty("sourceKey").GetString());
        Assert.Equal(2, diagnostic.GetProperty("successfullyDecodedCount").GetInt64());
        Assert.Equal(0, diagnostic.GetProperty("decodeFailureCount").GetInt64());
        Assert.Equal(fixture.Core.Clock.GetUtcNow(), diagnostic.GetProperty("lastReceivedAt").GetDateTimeOffset());
        Assert.Equal(TimeSpan.Zero, TimeSpan.Parse(diagnostic.GetProperty("decodeAgeUpperBound").GetString()!));
        Assert.Equal(1, root.GetProperty("api").GetProperty("requestSequence").GetInt64());

        fixture.Core.Clock.Advance(TimeSpan.FromSeconds(3));
        using var boundary = await fixture.Client.GetAsync("/health/referee");
        Assert.Equal(HttpStatusCode.OK, boundary.StatusCode);
        fixture.Core.Clock.Advance(TimeSpan.FromTicks(1));
        using var expired = await fixture.Client.GetAsync("/health/referee");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, expired.StatusCode);
        using var expiredJson = JsonDocument.Parse(await expired.Content.ReadAsStringAsync());
        Assert.False(expiredJson.RootElement.GetProperty("isReady").GetBoolean());
        Assert.Equal(2, expiredJson.RootElement.GetProperty("diagnostic")
            .GetProperty("successfullyDecodedCount").GetInt64());
        Assert.Equal(3, fixture.Core.Receiver.ReceiveCalls);
        Assert.Equal(1, fixture.Core.Api.ConnectCalls);
        Assert.Equal(0, fixture.Core.Api.SendCalls);
        Assert.Equal(1, fixture.Core.Api.DisposeCalls);
    }

    /// <summary>命令カウンター 8 と 9 のパケットを続けて受信すると、ヘルスチェックの応答に両方の命令と送信元、受信世代が含まれることを確認します。</summary>
    [Fact]
    public async Task HealthRetainsRecentAcceptedRefereeCommandsForPollingConsumers()
    {
        await using var fixture = await HttpFixture.CreateAsync();
        fixture.Core.Receiver.Supply(Packet(8).ToByteArray());
        fixture.Core.Receiver.Supply(Packet(9).ToByteArray());
        await fixture.Core.Receiver.AtReceiveCall(5).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((await fixture.Core.Matcher.ReadAsync(fixture.Core.Token)).IsReady);

        using var response = await fixture.Client.GetAsync("/health/referee");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var recent = json.RootElement.GetProperty("recentRefereeCommands").EnumerateArray().ToArray();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(recent, entry => entry.GetProperty("snapshot").GetProperty("commandCounter").GetUInt32() == 8);
        Assert.Contains(recent, entry => entry.GetProperty("snapshot").GetProperty("commandCounter").GetUInt32() == 9);
        Assert.All(recent.Where(entry => entry.GetProperty("snapshot").GetProperty("commandCounter").GetUInt32() is 8 or 9), entry =>
        {
            Assert.Equal("192.0.2.70:11003", entry.GetProperty("sourceKey").GetString());
            Assert.Equal(1, entry.GetProperty("receiverEpoch").GetInt64());
            Assert.True(entry.GetProperty("acceptedCount").GetInt64() >= 3);
        });
    }

    /// <summary>コンテナ ID が欠落または短すぎる場合、所有情報を返さず、ゲームコントローラーの API に接続せずに HTTP 503 を返すことを確認します。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("short-id")]
    public async Task MissingOrShortOwnerCannotBecomeReady(string? containerId)
    {
        await using var fixture = await HttpFixture.CreateAsync(containerId: containerId);
        Assert.False((await fixture.Core.Matcher.ReadAsync(fixture.Core.Token)).IsReady);
        using var response = await fixture.Client.GetAsync("/health/referee");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("isReady").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("diagnostic").GetProperty("identity").ValueKind);
        Assert.Equal(0, fixture.Core.Api.ConnectCalls);
        Assert.Equal(0, fixture.Core.Api.SendCalls);
    }

    /// <summary>審判パケットが HALT で API が STOP の場合、不一致として準備不可とし、API に命令を送らず HTTP 503 を返すことを確認します。</summary>
    [Fact]
    public async Task DifferentApiCommandCannotPassHttpHealth()
    {
        await using var fixture = await HttpFixture.CreateAsync(apiCommand: "STOP", apiPhase: "STOP");
        var result = await fixture.Core.Matcher.ReadAsync(fixture.Core.Token);
        Assert.False(result.IsReady);
        Assert.Equal("CommandMismatch", result.Reason);
        using var response = await fixture.Client.GetAsync("/health/referee");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("isReady").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("reason").GetString()));
        Assert.Equal(0, fixture.Core.Api.SendCalls);
        Assert.Equal(1, fixture.Core.Api.DisposeCalls);
    }

    /// <summary>審判パケットをまだ受信していない場合、受信成功数は 0、API 接続なしで HTTP 503 を返すことを確認します。</summary>
    [Fact]
    public async Task NoReceivedPacketCannotPassHttpHealth()
    {
        await using var fixture = await HttpFixture.CreateAsync(initialPackets: 0);
        using var response = await fixture.Client.GetAsync("/health/referee");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("isReady").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("diagnostic").GetProperty("successfullyDecodedCount").GetInt64());
        Assert.Equal(0, fixture.Core.Api.ConnectCalls);
        Assert.Equal(1, fixture.Core.Receiver.ReceiveCalls);
    }

    /// <summary>ヘルスチェックの有効化が未設定または false の場合、審判の準備状況を公開せず HTTP 404 を返すことを確認します。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task DisabledHealthDoesNotExposeAReadyEndpoint(string? enabled)
    {
        await using var fixture = await HttpFixture.CreateAsync(enabled: enabled);
        using var response = await fixture.Client.GetAsync("/health/referee");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, fixture.Core.Api.ConnectCalls);
        Assert.Equal(0, fixture.Core.Api.SendCalls);
    }

    /// <summary>専用Unixソケット上でも正しい役割とBootIdのcommitだけが帰属を確定できる。</summary>
    [Theory]
    [InlineData("referee-driver", true, false)]
    [InlineData("unrelated-service", false, false)]
    [InlineData("referee-driver", false, true)]
    public async Task IdentityControlCommitsOnlyTheExpectedRole(
        string suppliedRole, bool expectedAcceptance, bool invalidBootId)
    {
        var path = Path.Combine(Path.GetTempPath(), $"duck-referee-{Guid.NewGuid():N}.sock");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Testing:Diagnostics:RunId"] = "driver-handoff-run",
            ["Testing:IdentityControl:ExpectedRole"] = "referee-driver",
        }).Build();
        var identity = new ResourceDiagnosticIdentity(
            "driver-handoff-run", "opaque-driver-resource", new string('c', 64), 1);
        var diagnostics = new ServiceReceiveDiagnostics();
        await using var receiver = new RefereeReceiveService(new FixtureReceiver(), diagnostics);
        using var server = new RefereeIdentityControlHostedService(configuration, receiver, diagnostics, path);
        await server.StartAsync(CancellationToken.None);
        try
        {
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Unspecified);
            await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
            using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true,
            };
            var proposed = new RefereeIdentityControlMessage
            {
                Type = "prepare", RunId = identity.RunId, ResourceId = identity.ResourceId,
                RoleName = suppliedRole, ContainerId = identity.ContainerId, Generation = identity.Generation,
            };
            await writer.WriteLineAsync(JsonSerializer.Serialize(proposed,
                RefereeIdentityControlProtocol.JsonOptions));
            var firstLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(firstLine);
            var response = JsonSerializer.Deserialize<RefereeIdentityControlMessage>(firstLine,
                RefereeIdentityControlProtocol.JsonOptions);
            Assert.NotNull(response);
            if (suppliedRole == "referee-driver")
            {
                Assert.Equal("challenge", response.Type);
                Assert.False(string.IsNullOrWhiteSpace(response.BootId));
                var commit = new RefereeIdentityControlMessage
                {
                    Type = "commit", ExpectedBootId = invalidBootId ? "stale-boot" : response.BootId,
                    RunId = identity.RunId, ResourceId = identity.ResourceId,
                    RoleName = suppliedRole, ContainerId = identity.ContainerId, Generation = identity.Generation,
                };
                await writer.WriteLineAsync(JsonSerializer.Serialize(commit,
                    RefereeIdentityControlProtocol.JsonOptions));
                var resultLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(resultLine);
                response = JsonSerializer.Deserialize<RefereeIdentityControlMessage>(resultLine,
                    RefereeIdentityControlProtocol.JsonOptions);
            }
            Assert.Equal("result", response!.Type);
            Assert.Equal(expectedAcceptance, response.Accepted);
            Assert.Equal(expectedAcceptance ? identity : null, diagnostics.Identity);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(File.Exists(path));
        }
    }


    /// <summary>継続受信で直前の一致が失効しても、HTTPは次の同一パケット照合を待つ。</summary>
    [Fact]
    public async Task HealthWaitsForFreshObservationAfterSuccessiveUdpPackets()
    {
        await using var fixture = await HttpFixture.CreateAsync();
        Assert.True((await fixture.Core.Matcher.ReadAsync(fixture.Core.Token)).IsReady);
        for (var index = 1; index <= 5; index++)
        {
            var nextReceive = fixture.Core.Receiver.ReceiveCalls + 1;
            fixture.Core.Receiver.Supply(Packet().ToByteArray());
            await fixture.Core.Receiver.AtReceiveCall(nextReceive).WaitAsync(TimeSpan.FromSeconds(5));
            var request = fixture.Client.GetAsync("/health/referee");
            Assert.Equal(index, fixture.Core.Api.ConnectCalls);

            using var response = await request.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(index + 2, json.RootElement.GetProperty("diagnostic")
                .GetProperty("successfullyDecodedCount").GetInt64());
            Assert.Equal(index, json.RootElement.GetProperty("api")
                .GetProperty("requestSequence").GetInt64());
            Assert.True((await fixture.Core.Matcher.ReadAsync(fixture.Core.Token)).IsReady);
        }
        Assert.Equal(0, fixture.Core.Api.SendCalls);
    }

    /// <summary>同時要求は単一の観測結果を待ち、要求数に比例してAPIを取得しない。</summary>
    [Fact]
    public async Task ConcurrentHealthWaitsShareTheNextObservation()
    {
        await using var fixture = await HttpFixture.CreateAsync();
        var requests = Enumerable.Range(0, 6)
            .Select(_ => fixture.Client.GetAsync("/health/referee")).ToArray();
        await RequireHealthWaitAsync(fixture.Core.Clock.AtTimer(6), Task.WhenAll(requests));
        Assert.All(requests, request => Assert.False(request.IsCompleted));
        Assert.Equal(0, fixture.Core.Api.ConnectCalls);

        Assert.True((await fixture.Core.Matcher.ReadAsync(fixture.Core.Token)).IsReady);
        foreach (var response in await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(1, json.RootElement.GetProperty("api").GetProperty("requestSequence").GetInt64());
            }
        }
        Assert.Equal(1, fixture.Core.Api.ConnectCalls);
        Assert.Equal(0, fixture.Core.Api.SendCalls);
    }

    /// <summary>期限切れのAPI証跡を延命せず、照合完了が来ない要求を有限時間で503にする。</summary>
    [Fact]
    public async Task HealthWaitTimeoutDoesNotRefreshStaleEvidence()
    {
        await using var fixture = await HttpFixture.CreateAsync();
        Assert.True((await fixture.Core.Matcher.ReadAsync(fixture.Core.Token)).IsReady);
        var receivedAt = fixture.Core.Diagnostics.GetSnapshots(RefereeReceiveService.InputId)[0].LastReceivedAt;
        fixture.Core.Clock.Advance(TimeSpan.FromSeconds(3) + TimeSpan.FromTicks(1));
        var request = fixture.Client.GetAsync("/health/referee");
        await RequireHealthWaitAsync(fixture.Core.Clock.AtTimer(1), request);
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ObservationWaitTimedOut", json.RootElement.GetProperty("reason").GetString());
        Assert.False(json.RootElement.GetProperty("isReady").GetBoolean());
        Assert.Equal(receivedAt, fixture.Core.Diagnostics.GetSnapshots(RefereeReceiveService.InputId)[0].LastReceivedAt);
        Assert.Equal(2, fixture.Core.Diagnostics.GetSnapshots(RefereeReceiveService.InputId)[0].SuccessfullyDecodedCount);
        Assert.Equal(1, fixture.Core.Api.ConnectCalls);
    }

    /// <summary>一つのHTTP要求の取消は、別要求と共通のAPI観測へ伝播しない。</summary>
    [Fact]
    public async Task CancellingOneHealthWaitDoesNotCancelAnother()
    {
        await using var fixture = await HttpFixture.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        var cancelled = fixture.Client.GetAsync("/health/referee", cancellation.Token);
        var surviving = fixture.Client.GetAsync("/health/referee");
        await RequireHealthWaitAsync(fixture.Core.Clock.AtTimer(2), Task.WhenAll(cancelled, surviving));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);
        Assert.False(surviving.IsCompleted);
        Assert.Equal(0, fixture.Core.Api.ConnectCalls);

        Assert.True((await fixture.Core.Matcher.ReadAsync(fixture.Core.Token)).IsReady);
        using var response = await surviving.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, fixture.Core.Api.ConnectCalls);
    }

    private static async Task RequireHealthWaitAsync(Task waiting, Task request)
    {
        await Task.WhenAny(waiting, request).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(waiting.IsCompleted, "HTTPは即時503ではなく、期限付きで次の観測を待つ。");
    }

    private static WebApplicationBuilder CreateBuilder(string? enabled, bool container)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            Args = [],
        });
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RefereeDriver:Enabled"] = enabled,
            ["Testing:ContainerMode"] = container.ToString(),
            ["RefereeDriver:GameControllerUri"] = CoreFixture.ApiEndpoint.ToString(),
            ["Testing:Diagnostics:RunId"] = "host-run",
            ["Testing:Diagnostics:ResourceId"] = "referee-driver",
            ["Testing:Diagnostics:ContainerId"] = new string('d', 64),
            ["Testing:Diagnostics:Generation"] = "1",
        });
        return builder;
    }

    /// <summary>HTTPだけを動的loopbackへ置き、実UDPやGame Controllerは起動せず終了時にすべて回収する。</summary>
    private sealed class HttpFixture(WebApplication app, HttpClient client, CoreFixture core) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;
        public CoreFixture Core { get; } = core;

        public static async Task<HttpFixture> CreateAsync(
            string? enabled = "true", string? containerId = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd",
            string apiCommand = "HALT", string apiPhase = "HALT", int initialPackets = 2)
        {
            var builder = CreateBuilder(enabled, true);
            builder.Configuration["Testing:Diagnostics:ContainerId"] = containerId;
            var core = await CoreFixture.CreateAsync(builder.Configuration, apiCommand, apiPhase, initialPackets);
            WebApplication? app = null;
            try
            {
                builder.Services.AddSingleton<TimeProvider>(core.Clock);
                builder.Services.AddSingleton(core.Diagnostics);
                builder.Services.AddSingleton(core.Service);
                builder.Services.AddSingleton(core.Observer);
                builder.Services.AddSingleton(core.Matcher);
                RefereeDriverHost.ConfigureHttp(builder);
                builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
                app = builder.Build();
                RefereeDriverHost.MapHealth(app);
                await app.StartAsync();
                var address = app.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses.Single();
                var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                {
                    BaseAddress = new Uri(address),
                    Timeout = TimeSpan.FromSeconds(5),
                };
                return new(app, client, core);
            }
            catch
            {
                if (app is not null) await app.DisposeAsync();
                await core.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            try { await app.StopAsync(); }
            finally
            {
                try { await app.DisposeAsync(); }
                finally { await Core.DisposeAsync(); }
            }
        }
    }

    /// <summary>既存の受信機・parser・診断・API client・照合器を同じ時計で構成する。</summary>
    private sealed class CoreFixture : IAsyncDisposable
    {
        internal static readonly Uri ApiEndpoint = new("ws://game-controller:8082/api/control");
        internal FixtureClock Clock { get; } = new();
        internal FixtureReceiver Receiver { get; } = new();
        internal ServiceReceiveDiagnostics Diagnostics { get; }
        internal RefereeReceiveService Service { get; }
        internal GameControllerStateObserver Observer { get; }
        internal RefereeApiMatcher Matcher { get; }
        internal ApiSocket Api { get; }
        internal CancellationToken Token => cancellation.Token;
        private readonly CancellationTokenSource cancellation = new();
        private readonly Task run;

        private CoreFixture(IConfiguration config, string apiCommand, string apiPhase)
        {
            Diagnostics = new(ServiceReceiveDiagnostics.ParseIdentity(
                config["Testing:Diagnostics:RunId"], config["Testing:Diagnostics:ResourceId"],
                config["Testing:Diagnostics:ContainerId"], config["Testing:Diagnostics:Generation"]), Clock);
            Service = new(Receiver, Diagnostics);
            Api = new(apiCommand, apiPhase);
            Observer = new(ApiEndpoint, (uri, token) =>
                new GameControllerStateClient(uri, Api.ConnectAsync, timeProvider: Clock).ReadMatchStateAsync(token),
                TimeSpan.FromSeconds(3), Clock);
            Matcher = new(Service, Observer);
            run = Service.RunAsync(cancellation.Token);
        }

        internal static async Task<CoreFixture> CreateAsync(
            IConfiguration config, string apiCommand, string apiPhase, int initialPackets)
        {
            var fixture = new CoreFixture(config, apiCommand, apiPhase);
            try
            {
                for (var i = 0; i < initialPackets; i++) fixture.Receiver.Supply(Packet().ToByteArray());
                await fixture.Receiver.AtReceiveCall(initialPackets + 1).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(fixture.run.IsCompleted);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await run.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(run.IsCompleted, "受信fixtureのTaskを回収する。");
            await Service.DisposeAsync();
            Api.Dispose();
            cancellation.Dispose();
        }
    }

    private sealed class FixtureReceiver : IRefereeDatagramReceiver
    {
        private readonly Channel<ReadOnlyMemory<byte>> packets = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> calls = new();
        private int receiveCalls;
        internal int ReceiveCalls => Volatile.Read(ref receiveCalls);
        internal Task AtReceiveCall(int number) => calls.GetOrAdd(number,
            _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        internal void Supply(ReadOnlyMemory<byte> packet) => Assert.True(packets.Writer.TryWrite(packet));

        public async ValueTask<RefereeReceivedDatagram> ReceiveAsync(
            Func<ServiceReceiveDiagnostics.ReceiveAttempt> captureReceive, CancellationToken token)
        {
            var number = Interlocked.Increment(ref receiveCalls);
            calls.GetOrAdd(number, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            var packet = await packets.Reader.ReadAsync(token);
            return new(packet, new IPEndPoint(IPAddress.Parse("192.0.2.70"), 11003), captureReceive());
        }
    }

    private sealed class ApiSocket(string command, string phase) : WebSocket
    {
        private readonly byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            matchState = new { command = new { type = command, forTeam = "UNKNOWN" }, gameState = new { type = phase } },
        });
        private bool disposed;
        private ApiSocket? owner;
        internal int ConnectCalls { get; private set; }
        internal int SendCalls { get; private set; }
        internal int DisposeCalls { get; private set; }
        internal Task<WebSocket> ConnectAsync(Uri endpoint, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(CoreFixture.ApiEndpoint, endpoint);
            ConnectCalls++;
            return Task.FromResult<WebSocket>(new ApiSocket(command, phase) { owner = this });
        }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            payload.AsSpan().CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(payload.Length, WebSocketMessageType.Text, true));
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type,
            bool endOfMessage, CancellationToken token)
        {
            (owner ?? this).SendCalls++;
            throw new InvalidOperationException("観測専用で送信しない。");
        }
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            Task.CompletedTask;
        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            (owner ?? this).DisposeCalls++;
        }
    }

    private static global::Referee Packet(uint commandCounter = 7) => new()
    {
        PacketTimestamp = 1,
        Stage = global::Referee.Types.Stage.NormalFirstHalf,
        Command = global::Referee.Types.Command.Halt,
        CommandCounter = commandCounter,
        CommandTimestamp = 1,
        Yellow = Team("yellow"),
        Blue = Team("blue"),
    };

    private static global::Referee.Types.TeamInfo Team(string name) => new()
    {
        Name = name, Score = 0, RedCards = 0, YellowCards = 0,
        Timeouts = 0, TimeoutTime = 0, Goalkeeper = 0,
    };

    private sealed class FixtureClock : TimeProvider
    {
        private long timestamp;
        private int timers;
        private readonly ConcurrentDictionary<int, TaskCompletionSource> timerCalls = new();
        internal Task AtTimer(int number) => timerCalls.GetOrAdd(number,
            _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(2))
                timerCalls.GetOrAdd(Interlocked.Increment(ref timers),
                    _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return timer;
        }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref timestamp);
        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 10, 22, 0, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(GetTimestamp());
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref timestamp, elapsed.Ticks);
    }
}
