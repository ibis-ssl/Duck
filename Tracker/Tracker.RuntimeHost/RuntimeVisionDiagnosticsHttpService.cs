using System.Net;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Duck.Testing.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tracker.Core;

using Tracker.Diagnostics.Mcap;

namespace Tracker.RuntimeHost;

/// <summary>自身の受信証跡を返す。ホストのポート公開と所有者の検証は別途行う。</summary>
/// <param name="diagnostics">Vision と Tracker の受信診断。</param>
/// <param name="trackerSnapshotStore">Tracker 出力 snapshot の取得元。</param>
/// <param name="configuration">サービスの公開範囲と readiness を決める構成。</param>
/// <param name="logger">サービスのログ出力先。</param>
/// <param name="executionFailure">実行中の障害原因をホストと共有する状態。</param>
public sealed class RuntimeVisionDiagnosticsHttpService(
    RuntimeVisionReceiverDiagnostics diagnostics,
    TrackedSnapshotStore trackerSnapshotStore,
    IConfiguration configuration,
    ILogger<RuntimeVisionDiagnosticsHttpService> logger,
    McapHostExecutionFailure executionFailure) : BackgroundService
{
    private const string MatchLoopPath = "/diagnostics/match-loop";
    private const int MaximumMatchLoopPayloadBytes = 8 * 1024;
    private int matchLoopRequestActive;

    /// <summary>コンテナー、比較モード、または汎用診断 HTTP 設定により診断サービスを有効にするか返す。</summary>
    /// <param name="configuration">テスト実行モードを含む構成。</param>
    /// <returns>診断エンドポイントを公開する場合は <see langword="true"/>。</returns>
    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue<bool>("Testing:ContainerMode") ||
        configuration.GetValue<bool>("Testing:Diagnostics:Http:Enabled") ||
        string.Equals(configuration["Testing:Mode"], "comparison", StringComparison.Ordinal);

    /// <summary>コンテナーでは既定ポートに公開し、それ以外では診断設定のポートをループバックに公開する。</summary>
    /// <param name="configuration">リスナーの公開範囲とポートを決める構成。</param>
    /// <returns>HTTP リスナーに登録する URL プレフィックス。</returns>
    public static string ListenerPrefix(IConfiguration configuration) =>
        configuration.GetValue<bool>("Testing:ContainerMode")
            ? "http://+:39108/"
            : $"http://127.0.0.1:{configuration.GetValue<int?>("Testing:Diagnostics:Http:Port") ?? 39108}/";

    /// <summary>受信診断と Tracker 出力の現在状態からヘルス応答を作成する。</summary>
    /// <param name="diagnostics">Vision および Tracker の受信診断。</param>
    /// <param name="configuration">readiness の判定に使う構成。</param>
    /// <param name="trackerSnapshotStore">Tracker 出力状態の取得元。未指定なら出力診断を応答に含めない。</param>
    /// <returns>HTTP ステータスコードと応答本文。</returns>
    public static (int StatusCode, RuntimeVisionHealthResponse Response) GetHealth(
        RuntimeVisionReceiverDiagnostics diagnostics,
        IConfiguration configuration,
        TrackedSnapshotStore? trackerSnapshotStore = null)
    {
        var snapshot = diagnostics.Snapshot;
        // 既存の比較用 HTTP は件数を 200 で返す。この応答を厳密な準備完了の証拠にはしない。
        var containerMode = configuration.GetValue<bool>("Testing:ContainerMode");
        var statusReady = !containerMode || snapshot.IsReady;
        var responseReady = snapshot.IsReady;
        var count = containerMode
            ? snapshot.SuccessfullyDecodedCount : diagnostics.DecodedWrapperPacketsReceivedTotal;
        return (statusReady ? 200 : 503,
            new(count, responseReady, snapshot, diagnostics.TrackerSnapshots)
            {
                TrackerReceiverEnabled = configuration.GetValue<bool>("Tracker:Receive:Enabled"),
                TrackerOutput = trackerSnapshotStore is null ? null : ToTrackerOutput(trackerSnapshotStore.GetSnapshot()),
            });
    }

    private static RuntimeTrackerOutputHealth ToTrackerOutput(TrackedSnapshot snapshot) => new(
        snapshot.ActiveProfileName,
        snapshot.PublishSuccessCount,
        snapshot.PublishFailureCount,
        snapshot.LatestFrame?.FrameNumber,
        snapshot.LatestFrame?.Robots.Count ?? 0,
        snapshot.LatestFrame?.Balls.Count ?? 0,
        snapshot.ReceivedAt);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        executionFailure.RunServiceAsync(RunAsync, stoppingToken);

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add(ListenerPrefix(configuration));
        listener.Start();
        logger.LogInformation("RuntimeHost receive diagnostics listening at {Prefix}", ListenerPrefix(configuration));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().WaitAsync(stoppingToken);
                try
                {
                    if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == MatchLoopPath)
                    {
                        if (Interlocked.CompareExchange(ref matchLoopRequestActive, 1, 0) != 0)
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                            context.Response.Close();
                            continue;
                        }

                        _ = Task.Run(() => ProcessMatchLoopPostAsync(context, stoppingToken), CancellationToken.None);
                        continue;
                    }

                    if (context.Request.HttpMethod != "GET" || context.Request.Url?.AbsolutePath != "/health/vision")
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                        context.Response.Close();
                        continue;
                    }

                    var health = GetHealth(diagnostics, configuration, trackerSnapshotStore);
                    context.Response.StatusCode = health.StatusCode;
                    context.Response.ContentType = "application/json";
                    await JsonSerializer.SerializeAsync(context.Response.OutputStream, health.Response,
                        cancellationToken: stoppingToken);
                    context.Response.Close();
                }
                catch (HttpListenerException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (IOException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { listener.Close(); }
    }

    private async Task ProcessMatchLoopPostAsync(HttpListenerContext context, CancellationToken stoppingToken)
    {
        try { await HandleMatchLoopPostAsync(context, stoppingToken).ConfigureAwait(false); }
        catch (Exception exception)
        {
            try { context.Response.Abort(); } catch (ObjectDisposedException) { }
            logger.LogDebug(exception, "Match loop diagnostic request failed.");
        }
        finally { Volatile.Write(ref matchLoopRequestActive, 0); }
    }

    private async Task HandleMatchLoopPostAsync(HttpListenerContext context, CancellationToken stoppingToken)
    {
        var configuredToken = configuration["Testing:Diagnostics:MatchLoop:Token"];
        var configuredRunId = configuration["Testing:Diagnostics:MatchLoop:RunId"];
        var expectedAuthorization = string.IsNullOrEmpty(configuredToken) ? string.Empty : $"Bearer {configuredToken}";
        var suppliedAuthorization = context.Request.Headers["Authorization"] ?? string.Empty;
        var authorizationMatches = expectedAuthorization.Length > 0 &&
            CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedAuthorization), Encoding.UTF8.GetBytes(suppliedAuthorization));
        var remoteAddress = context.Request.RemoteEndPoint?.Address;
        if (!configuration.GetValue<bool>("Testing:Diagnostics:MatchLoop:Enabled") ||
            !string.Equals(configuration["Testing:Mode"], "base", StringComparison.Ordinal) ||
            configuration.GetValue<bool>("Testing:ContainerMode") ||
            remoteAddress is null || !IPAddress.IsLoopback(remoteAddress) ||
            !authorizationMatches ||
            !string.Equals(context.Request.Headers["X-Duck-RunId"], configuredRunId, StringComparison.Ordinal))
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
            context.Response.Close();
            return;
        }

        if (context.Request.ContentLength64 > MaximumMatchLoopPayloadBytes)
        {
            context.Response.StatusCode = (int)HttpStatusCode.RequestEntityTooLarge;
            context.Response.Close();
            return;
        }

        if (context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            context.Response.StatusCode = (int)HttpStatusCode.UnsupportedMediaType;
            context.Response.Close();
            return;
        }

        try
        {
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (true)
            {
                var read = await context.Request.InputStream.ReadAsync(chunk, requestTimeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > MaximumMatchLoopPayloadBytes)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.RequestEntityTooLarge;
                    context.Response.Close();
                    return;
                }
                await buffer.WriteAsync(chunk.AsMemory(0, read), requestTimeout.Token).ConfigureAwait(false);
            }

            using var document = JsonDocument.Parse(buffer.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("loopName", out var loopName) || loopName.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(loopName.GetString()) ||
                !root.TryGetProperty("iteration", out var iteration) || !iteration.TryGetInt64(out var iterationNumber) ||
                iterationNumber < 1)
            {
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                context.Response.Close();
                return;
            }

            var payload = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
            logger.LogInformation("MATCH_LOOP_DIAGNOSTIC {Payload}", payload);
            context.Response.StatusCode = (int)HttpStatusCode.Accepted;
            context.Response.Close();
        }
        catch (JsonException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            context.Response.Close();
        }
        catch (Exception exception) when (exception is HttpListenerException or IOException or OperationCanceledException)
        {
            try { context.Response.Abort(); } catch (ObjectDisposedException) { }
            if (!stoppingToken.IsCancellationRequested)
                logger.LogDebug(exception, "Match loop diagnostic request ended before completion.");
        }
    }
}

/// <summary>Vision と Tracker の受信・出力状態を表すヘルス応答。</summary>
/// <param name="VisionPacketsReceived">正常に復号した Vision パケット数。</param>
/// <param name="IsReady">readiness 条件を満たすかどうか。</param>
/// <param name="Diagnostics">Vision 受信元の診断スナップショット。</param>
/// <param name="TrackerReceiveSources">Tracker 受信元ごとの診断スナップショット。</param>
public sealed record RuntimeVisionHealthResponse(
    long VisionPacketsReceived,
    bool IsReady,
    ServiceReceiveSnapshot Diagnostics,
    [property: JsonPropertyName("trackerDiagnostics")]
    IReadOnlyList<ServiceReceiveSnapshot> TrackerReceiveSources)
{
    /// <summary>このプロセスで Tracker パケットの受信が設定されているかどうか。送信設定とは別に示す。</summary>
    [JsonPropertyName("trackerReceiverEnabled")]
    public bool TrackerReceiverEnabled { get; init; }

    /// <summary>Tracker 出力の累積状態。出力診断が利用できない場合は <see langword="null"/>。</summary>
    [JsonPropertyName("trackerOutput")]
    public RuntimeTrackerOutputHealth? TrackerOutput { get; init; }
}

/// <summary>Tracker の出力件数と最新フレーム情報。</summary>
/// <param name="ActiveProfileName">現在有効なプロファイル名。</param>
/// <param name="PublishSuccessCount">送信に成功した累積件数。</param>
/// <param name="PublishFailureCount">送信に失敗した累積件数。</param>
/// <param name="LatestFrameNumber">最新フレーム番号。</param>
/// <param name="LatestRobotCount">最新フレームに含まれるロボット数。</param>
/// <param name="LatestBallCount">最新フレームに含まれるボール数。</param>
/// <param name="LastFrameReceivedAt">最新フレームの受信時刻。</param>
public sealed record RuntimeTrackerOutputHealth(
    string ActiveProfileName,
    long PublishSuccessCount,
    long PublishFailureCount,
    uint? LatestFrameNumber,
    int LatestRobotCount,
    int LatestBallCount,
    DateTimeOffset? LastFrameReceivedAt);
