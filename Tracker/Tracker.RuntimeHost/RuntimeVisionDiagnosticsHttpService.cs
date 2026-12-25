using System.Net;
using System.Text.Json;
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
/// <param name="packetBuffer">選択受信待ち行列の診断。未接続ならnull。</param>
/// <param name="operationLoop">選択世界の入力受付診断。未接続ならnull。</param>
public sealed class RuntimeVisionDiagnosticsHttpService(
    RuntimeVisionReceiverDiagnostics diagnostics,
    TrackedSnapshotStore trackerSnapshotStore,
    IConfiguration configuration,
    ILogger<RuntimeVisionDiagnosticsHttpService> logger,
    McapHostExecutionFailure executionFailure, RuntimeVisionPacketBuffer? packetBuffer = null, RuntimeHostOperationLoop? operationLoop = null) : BackgroundService
{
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
            : $"http://127.0.0.1:{ReadLoopbackPort(configuration)}/";

    internal const string LoopbackPortKey = "Testing:Diagnostics:Http:Port";

    internal static int ReadLoopbackPort(IConfiguration configuration) =>
        configuration.GetValue<int?>(LoopbackPortKey) ?? 39108;

    /// <summary>受信診断と Tracker 出力の現在状態からヘルス応答を作成する。</summary>
    /// <param name="diagnostics">Vision および Tracker の受信診断。</param>
    /// <param name="configuration">readiness の判定に使う構成。</param>
    /// <param name="trackerSnapshotStore">Tracker 出力状態の取得元。未指定なら出力診断を応答に含めない。</param>
    /// <param name="selectedBuffer">選択受信待ち行列の診断。未接続ならnull。</param>
    /// <param name="operationLoop">選択世界の入力と構成診断。未接続ならnull。</param>
    /// <returns>HTTP ステータスコードと応答本文。</returns>
    public static (int StatusCode, RuntimeVisionHealthResponse Response) GetHealth(
        RuntimeVisionReceiverDiagnostics diagnostics,
        IConfiguration configuration,
        TrackedSnapshotStore? trackerSnapshotStore = null, RuntimeVisionPacketBuffer? selectedBuffer = null, RuntimeHostOperationLoop? operationLoop = null)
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
                TrackerOutput = trackerSnapshotStore is null ? null : ToTrackerOutput(trackerSnapshotStore.GetSnapshot(), selectedBuffer, operationLoop),
            });
    }

    /// <summary>選択世界を既存healthの件数と独立した状態へ反映する。</summary>
    private static RuntimeTrackerOutputHealth ToTrackerOutput(TrackedSnapshot snapshot, RuntimeVisionPacketBuffer? selectedBuffer, RuntimeHostOperationLoop? operationLoop)
    {
        if (selectedBuffer?.SelectedWorld == true || snapshot.LatestSelectedOutput is not null)
        {
            var selected = snapshot.LatestSelectedOutput;
            var queue = selectedBuffer?.GetSelectedQueueHealth();
            var current = selected is not null && (queue is null || queue.ReceiveGeneration == selected.ReceiveGeneration);
            var frame = current ? selected!.ReadPacket()?.TrackedFrame : null;
            var suppressed = selected is not null && !current;
            return new(snapshot.ActiveProfileName, snapshot.PublishSuccessCount, snapshot.PublishFailureCount, frame?.FrameNumber,
                frame?.Robots.Count ?? 0, frame?.Balls.Count ?? 0, frame is null ? null : snapshot.ReceivedAt)
            { TrackingWorld = "ErForce", SelectedOutcome = current ? selected!.Outcome.ToString() : suppressed ? SelectedPublicationOutcome.SuppressedByReset.ToString() : SelectedPublicationOutcome.Waiting.ToString(),
                SelectedReason = current ? selected!.Reason : suppressed ? "erforce-receive-generation-changed" : "erforce-awaiting-valid-input",
                SelectedWorldGeneration = current ? selected!.WorldGeneration : null, Queue = queue,
                SelectedInput = operationLoop?.GetSelectedInputHealth(),
                RestartRequired = operationLoop?.SelectedSettingsReloadRequiresRestart ?? false };
        }
        return new(snapshot.ActiveProfileName, snapshot.PublishSuccessCount, snapshot.PublishFailureCount, snapshot.LatestFrame?.FrameNumber,
            snapshot.LatestFrame?.Robots.Count ?? 0, snapshot.LatestFrame?.Balls.Count ?? 0, snapshot.ReceivedAt)
            { RestartRequired = operationLoop?.SelectedSettingsReloadRequiresRestart == true ? true : null };
    }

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
                    if (context.Request.HttpMethod != "GET" || context.Request.Url?.AbsolutePath != "/health/vision")
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                        context.Response.Close();
                        continue;
                    }

                    var health = GetHealth(diagnostics, configuration, trackerSnapshotStore, packetBuffer, operationLoop);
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
    DateTimeOffset? LastFrameReceivedAt)
{
    /// <summary>選択追跡世界の識別。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TrackingWorld { get; init; }
    /// <summary>選択周期の状態と送信成否。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SelectedOutcome { get; init; }
    /// <summary>未確定・抑止・送信障害の理由。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SelectedReason { get; init; }
    /// <summary>確定した選択世界の世代。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SelectedWorldGeneration { get; init; }
    /// <summary>選択FIFOの測定値。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SelectedQueueHealth? Queue { get; init; }
    /// <summary>選択入力の不採用・初期化の診断。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SelectedInputHealth? SelectedInput { get; init; }
    /// <summary>起動設定変更に再起動が必要か。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RestartRequired { get; init; }
}

/// <summary>録画状態と独立した選択入力の理由別累計と直近の理由。</summary>
/// <param name="Rejections">非採用理由別件数。部分登録の検出拒否も含む。</param>
/// <param name="Resets">実際の初期化理由別件数。</param>
/// <param name="LastRejection">最後の非採用理由。未発生はnull。</param>
/// <param name="LastReset">最後の初期化理由。未発生はnull。</param>
public sealed record SelectedInputHealth(IReadOnlyDictionary<string, long> Rejections,
    IReadOnlyDictionary<string, long> Resets, string? LastRejection, string? LastReset);
