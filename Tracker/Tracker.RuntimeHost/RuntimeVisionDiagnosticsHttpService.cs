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
/// <param name="matchLoopDiagnosticWriter">試合の型付き診断を受け取り、書き込み世代と受理記録を提供する境界。</param>
/// <param name="packetBuffer">選択受信待ち行列の診断。未接続ならnull。</param>
/// <param name="operationLoop">選択世界の入力受付診断。未接続ならnull。</param>
public sealed class RuntimeVisionDiagnosticsHttpService(
    RuntimeVisionReceiverDiagnostics diagnostics,
    TrackedSnapshotStore trackerSnapshotStore,
    IConfiguration configuration,
    ILogger<RuntimeVisionDiagnosticsHttpService> logger,
    McapHostExecutionFailure executionFailure,
    IMatchLoopDiagnosticWriter matchLoopDiagnosticWriter,
    RuntimeVisionPacketBuffer? packetBuffer = null,
    RuntimeHostOperationLoop? operationLoop = null) : BackgroundService
{
    private const string MatchLoopPath = "/diagnostics/match-loop";
    private const string MatchLoopSessionPath = "/diagnostics/match-loop/session";
    private const string MatchLoopReceiptPath = "/diagnostics/match-loop/receipt";
    /// <summary>型付き診断の単件 POST で受け付ける JSON 本文の上限です。</summary>
    internal const int MaximumMatchLoopPayloadBytes = 8 * 1024;
    private int matchLoopRequestActive;
    private int matchLoopReadRequestActive;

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
            { LatestPublishedFrameNumber = current ? snapshot.LatestPublishedFrameNumber : null,
                LastPublishedAt = current ? snapshot.LastPublishedAt : null,
                LastAcceptedDetectionReceivedAt = current ? selected!.LastAcceptedDetectionReceivedAt : null, TrackingWorld = "ErForce", SelectedOutcome = current ? selected!.Outcome.ToString() : suppressed ? SelectedPublicationOutcome.SuppressedByReset.ToString() : SelectedPublicationOutcome.Waiting.ToString(),
                SelectedReason = current ? selected!.Reason : suppressed ? "erforce-receive-generation-changed" : "erforce-awaiting-valid-input",
                SelectedWorldGeneration = current ? selected!.WorldGeneration : null, Queue = queue,
                SelectedInput = operationLoop?.GetSelectedInputHealth(),
                RestartRequired = operationLoop?.SelectedSettingsReloadRequiresRestart ?? false };
        }
        return new(snapshot.ActiveProfileName, snapshot.PublishSuccessCount, snapshot.PublishFailureCount, snapshot.LatestFrame?.FrameNumber,
            snapshot.LatestFrame?.Robots.Count ?? 0, snapshot.LatestFrame?.Balls.Count ?? 0, snapshot.ReceivedAt)
            { LatestPublishedFrameNumber = snapshot.LatestPublishedFrameNumber, LastPublishedAt = snapshot.LastPublishedAt,
                RestartRequired = operationLoop?.SelectedSettingsReloadRequiresRestart == true ? true : null };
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
                    if (context.Request.HttpMethod == "GET" &&
                        context.Request.Url?.AbsolutePath is MatchLoopSessionPath or MatchLoopReceiptPath)
                    {
                        if (Interlocked.CompareExchange(ref matchLoopReadRequestActive, 1, 0) != 0)
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                            context.Response.Close();
                            continue;
                        }

                        _ = Task.Run(() => ProcessMatchLoopReadAsync(context), CancellationToken.None);
                        continue;
                    }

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

    private async Task ProcessMatchLoopReadAsync(HttpListenerContext context)
    {
        try { await HandleMatchLoopReadAsync(context).ConfigureAwait(false); }
        catch (Exception exception)
        {
            try { context.Response.Abort(); } catch (ObjectDisposedException) { }
            logger.LogDebug(exception, "Match loop receipt query failed.");
        }
        finally { Volatile.Write(ref matchLoopReadRequestActive, 0); }
    }

    private async Task HandleMatchLoopReadAsync(HttpListenerContext context)
    {
        if (!IsAuthorizedMatchLoopRequest(context))
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
            context.Response.Close();
            return;
        }

        var suppliedGeneration = context.Request.Headers["X-Duck-Writer-Generation"];
        if (context.Request.Url?.AbsolutePath == MatchLoopSessionPath)
        {
            context.Response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(context.Response.OutputStream, new
            {
                runId = configuration["Testing:Diagnostics:MatchLoop:RunId"],
                writerGeneration = matchLoopDiagnosticWriter.WriterGeneration,
            }).ConfigureAwait(false);
            context.Response.Close();
            return;
        }

        if (!string.Equals(suppliedGeneration, matchLoopDiagnosticWriter.WriterGeneration, StringComparison.Ordinal))
        {
            context.Response.StatusCode = (int)HttpStatusCode.PreconditionFailed;
            context.Response.Close();
            return;
        }

        var query = context.Request.QueryString;
        if (!long.TryParse(query["iteration"], out var iteration) || iteration < 1 ||
            string.IsNullOrWhiteSpace(query["loopName"]) ||
            !IsSha256Hex(query["payloadSha256"]))
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            context.Response.Close();
            return;
        }

        var id = new MatchLoopRecordId(configuration["Testing:Diagnostics:MatchLoop:RunId"]!,
            query["loopName"]!, iteration);
        // Serialize receipt inspection with POST admission. A 404 must mean that no
        // earlier accepted write is still in flight, and no later write can race it.
        if (Interlocked.CompareExchange(ref matchLoopRequestActive, 1, 0) != 0)
        {
            context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
            context.Response.Close();
            return;
        }

        try
        {
            if (!matchLoopDiagnosticWriter.TryGetMatchLoopRecordReceipt(id, out var payloadSha256))
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                context.Response.Close();
                return;
            }

            context.Response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(context.Response.OutputStream, new
            {
                writerGeneration = matchLoopDiagnosticWriter.WriterGeneration,
                payloadSha256,
            }).ConfigureAwait(false);
            context.Response.Close();
        }
        finally { Volatile.Write(ref matchLoopRequestActive, 0); }
    }

    private async Task HandleMatchLoopPostAsync(HttpListenerContext context, CancellationToken stoppingToken)
    {
        var configuredRunId = configuration["Testing:Diagnostics:MatchLoop:RunId"];
        if (!IsAuthorizedMatchLoopRequest(context))
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
            context.Response.Close();
            return;
        }

        if (!string.Equals(context.Request.Headers["X-Duck-Writer-Generation"],
                matchLoopDiagnosticWriter.WriterGeneration, StringComparison.Ordinal))
        {
            context.Response.StatusCode = (int)HttpStatusCode.PreconditionFailed;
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
            var writeResult = await ReadAndWriteMatchLoopEventAsync(context.Request.InputStream,
                MaximumMatchLoopPayloadBytes, requestTimeout.Token, configuredRunId,
                matchLoopDiagnosticWriter).ConfigureAwait(false);
            if (writeResult == MatchLoopWriteResult.Invalid)
            {
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                context.Response.Close();
                return;
            }

            context.Response.StatusCode = (int)MatchLoopHttpStatusCode(writeResult);
            context.Response.Close();
        }
        catch (JsonException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            context.Response.Close();
        }
        catch (InvalidDataException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.RequestEntityTooLarge;
            context.Response.Close();
        }
        catch (Exception exception) when (exception is HttpListenerException or IOException or OperationCanceledException)
        {
            try { context.Response.Abort(); } catch (ObjectDisposedException) { }
            if (!stoppingToken.IsCancellationRequested)
                logger.LogDebug(exception, "Match loop diagnostic request ended before completion.");
        }
    }

    /// <summary>構成が Windows 開発試合の内部診断を許しているかを確認します。</summary>
    /// <param name="settings">操作モード、診断接続先と試合専用の認証設定。</param>
    /// <param name="isWindows">RuntimeHost が Windows 上で動作しているか。</param>
    /// <returns>型付き診断の操作を有効にする場合は true。</returns>
    internal static bool IsMatchLoopEndpointEnabled(IConfiguration settings, bool isWindows) =>
        isWindows && settings.GetValue<bool>("Testing:Diagnostics:Http:Enabled") &&
        settings.GetValue<bool>("Testing:Diagnostics:MatchLoop:Enabled") &&
        string.Equals(settings["Testing:Mode"], "base", StringComparison.Ordinal) &&
        !settings.GetValue<bool>("Testing:ContainerMode") &&
        !string.IsNullOrWhiteSpace(settings["Testing:Diagnostics:MatchLoop:Token"]) &&
        !string.IsNullOrWhiteSpace(settings["Testing:Diagnostics:MatchLoop:RunId"]) &&
        settings.GetValue<int?>("Testing:Diagnostics:Http:Port") is > 0 and <= 65535;

    /// <summary>単件の型付き診断を検査して書き込んだ結果です。</summary>
    internal enum MatchLoopWriteResult
    {
        /// <summary>本文が単件の診断の形式または試合 ID と一致しません。</summary>
        Invalid,
        /// <summary>書き込み先が利用できません。</summary>
        WriterUnavailable,
        /// <summary>受理台帳に新しい周回の空きがありません。</summary>
        CapacityExceeded,
        /// <summary>新しい記録を書き込みました。</summary>
        Written,
        /// <summary>同じ周回と本文は既に受理済みです。</summary>
        Duplicate,
        /// <summary>同じ周回が異なる本文で受理済みです。</summary>
        Conflict
    }

    /// <summary>診断の検査と書き込みの結果を単件 POST の応答に変換します。</summary>
    /// <param name="result">検証または書き込みの結果。</param>
    /// <returns>単件の受理、拒否、一時的な失敗を区別する HTTP 状態コード。</returns>
    internal static HttpStatusCode MatchLoopHttpStatusCode(MatchLoopWriteResult result) => result switch
    {
        MatchLoopWriteResult.Written or MatchLoopWriteResult.Duplicate => HttpStatusCode.Accepted,
        MatchLoopWriteResult.Conflict => HttpStatusCode.Conflict,
        MatchLoopWriteResult.Invalid => HttpStatusCode.BadRequest,
        MatchLoopWriteResult.CapacityExceeded => HttpStatusCode.InsufficientStorage,
        _ => HttpStatusCode.ServiceUnavailable,
    };

    private bool IsAuthorizedMatchLoopRequest(HttpListenerContext context)
    {
        var configuredToken = configuration["Testing:Diagnostics:MatchLoop:Token"];
        var configuredRunId = configuration["Testing:Diagnostics:MatchLoop:RunId"];
        var expectedAuthorization = string.IsNullOrEmpty(configuredToken) ? string.Empty : $"Bearer {configuredToken}";
        var suppliedAuthorization = context.Request.Headers["Authorization"] ?? string.Empty;
        var authorizationMatches = expectedAuthorization.Length > 0 &&
            CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedAuthorization), Encoding.UTF8.GetBytes(suppliedAuthorization));
        var remoteAddress = context.Request.RemoteEndPoint?.Address;
        return IsMatchLoopEndpointEnabled(configuration, OperatingSystem.IsWindows()) &&
            remoteAddress is not null && IPAddress.IsLoopback(remoteAddress) && authorizationMatches &&
            string.Equals(context.Request.Headers["X-Duck-RunId"], configuredRunId, StringComparison.Ordinal);
    }

    private static bool IsSha256Hex(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>単件の診断本文を上限まで読み、検証後に書き込みます。</summary>
    /// <param name="input">要求本文の入力。</param>
    /// <param name="maximumBytes">一要求で読み取る JSON 本文の最大バイト数。</param>
    /// <param name="cancellationToken">要求の打ち切りを通知するトークン。</param>
    /// <param name="expectedRunId">要求が属するべき試合 ID。</param>
    /// <param name="writer">検証に通った診断を保存する書き込み境界。</param>
    /// <returns>不正、書き込み、既受理または書き込み失敗の結果。</returns>
    /// <exception cref="JsonException">要求本文が正しい JSON でないとき。</exception>
    /// <exception cref="InvalidDataException">本文が指定した上限を超えたとき。</exception>
    /// <exception cref="OperationCanceledException">書き込み前に要求を取り消したとき。</exception>
    internal static async Task<MatchLoopWriteResult> ReadAndWriteMatchLoopEventAsync(Stream input, int maximumBytes,
        CancellationToken cancellationToken, string? expectedRunId, IMatchLoopDiagnosticWriter writer)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = await ReadRequestBodyAsync(input, maximumBytes, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(payload);
        cancellationToken.ThrowIfCancellationRequested();
        return WriteMatchLoopEvent(document.RootElement, expectedRunId, payload, writer, out _);
    }

    /// <summary>試合 ID と単件の診断の形式を検証してから、記録種別に応じて書き込みます。</summary>
    /// <param name="root">UTF-8 本文を読み取った JSON のルート。</param>
    /// <param name="expectedRunId">要求が属するべき試合 ID。</param>
    /// <param name="payload">保存と照合に使う元の UTF-8 本文。</param>
    /// <param name="writer">検証に通った診断を保存する書き込み境界。</param>
    /// <param name="observedAtUtc">診断が保持する観測 UTC。成功時に記録の時刻に使います。</param>
    /// <returns>入力検証または書き込みの結果。</returns>
    internal static MatchLoopWriteResult WriteMatchLoopEvent(JsonElement root, string? expectedRunId,
        ReadOnlyMemory<byte> payload, IMatchLoopDiagnosticWriter writer, out DateTimeOffset observedAtUtc)
    {
        if (!IsValidMatchLoopEvent(root, expectedRunId, out observedAtUtc))
            return MatchLoopWriteResult.Invalid;
        if (root.GetProperty("kind").GetString() == "match_outcome")
            return writer.TryWriteMatchLoopDiagnostic(payload, observedAtUtc)
                ? MatchLoopWriteResult.Written
                : MatchLoopWriteResult.WriterUnavailable;

        var id = new MatchLoopRecordId(expectedRunId!, root.GetProperty("loopName").GetString()!,
            root.GetProperty("iteration").GetInt64());
        return writer.TryWriteMatchLoopRecord(id, payload, observedAtUtc) switch
        {
            MatchLoopRecordWriteResult.Written => MatchLoopWriteResult.Written,
            MatchLoopRecordWriteResult.Duplicate => MatchLoopWriteResult.Duplicate,
            MatchLoopRecordWriteResult.Conflict => MatchLoopWriteResult.Conflict,
            MatchLoopRecordWriteResult.CapacityExceeded => MatchLoopWriteResult.CapacityExceeded,
            _ => MatchLoopWriteResult.WriterUnavailable,
        };
    }

    /// <summary>一件の周回または終了の診断が、形式と試合 ID の要件を満たすかを確認します。</summary>
    /// <param name="root">本文の JSON ルート。</param>
    /// <param name="expectedRunId">要求が属するべき試合 ID。</param>
    /// <param name="observedAtUtc">有効な本文に含まれていた観測 UTC。</param>
    /// <returns>記録として扱える場合は true。</returns>
    internal static bool IsValidMatchLoopEvent(JsonElement root, string? expectedRunId,
        out DateTimeOffset observedAtUtc)
    {
        observedAtUtc = default;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var schemaVersion) ||
            schemaVersion.ValueKind != JsonValueKind.Number ||
            !schemaVersion.TryGetInt32(out var schemaVersionNumber) || schemaVersionNumber != 1 ||
            !root.TryGetProperty("runId", out var runId) || runId.ValueKind != JsonValueKind.String ||
            !string.Equals(runId.GetString(), expectedRunId, StringComparison.Ordinal) ||
            !root.TryGetProperty("observedAtUtc", out var observedAt) ||
            observedAt.ValueKind != JsonValueKind.String || !observedAt.TryGetDateTimeOffset(out observedAtUtc) ||
            observedAtUtc < DateTimeOffset.UnixEpoch ||
            !root.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("matchOutcome", out var outcome) || outcome.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("record", out var record) ||
            !root.TryGetProperty("loopName", out var loopName) ||
            !root.TryGetProperty("iteration", out var iteration))
            return false;

        if (kind.GetString() == "loop")
        {
            if (loopName.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(loopName.GetString()) ||
                iteration.ValueKind != JsonValueKind.Number || !iteration.TryGetInt64(out var iterationNumber) || iterationNumber < 1 ||
                outcome.GetString() != "in_progress" || record.ValueKind != JsonValueKind.Object ||
                !record.TryGetProperty("loopName", out var recordLoopName) ||
                recordLoopName.ValueKind != JsonValueKind.String || recordLoopName.GetString() != loopName.GetString() ||
                !record.TryGetProperty("iteration", out var recordIteration) ||
                recordIteration.ValueKind != JsonValueKind.Number ||
                !recordIteration.TryGetInt64(out var recordIterationNumber))
                return false;

            return recordIterationNumber == iterationNumber;
        }

        return kind.GetString() == "match_outcome" && loopName.ValueKind == JsonValueKind.Null &&
            iteration.ValueKind == JsonValueKind.Null && record.ValueKind == JsonValueKind.Null &&
            outcome.GetString() is "match_completed" or "match_start_failed" or "match_failed" or "match_canceled";
    }

    /// <summary>指定のサイズと期限内で単件の要求本文を読み取ります。</summary>
    /// <param name="input">要求本文の入力。</param>
    /// <param name="maximumBytes">一要求で読み取る JSON 本文の最大バイト数。</param>
    /// <param name="cancellationToken">要求の打ち切りを通知するトークン。</param>
    /// <returns>読み取った UTF-8 本文のバイト列。</returns>
    /// <exception cref="InvalidDataException">実際に読んだ本文が上限を超えたとき。</exception>
    /// <exception cref="OperationCanceledException">本文の読み取りを取り消したとき。</exception>
    internal static async Task<byte[]> ReadRequestBodyAsync(Stream input, int maximumBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var cancellationSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = cancellationToken.Register(
            () => cancellationSignal.TrySetResult());
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var readTask = input.ReadAsync(chunk.AsMemory(), CancellationToken.None).AsTask();
            if (await Task.WhenAny(readTask, cancellationSignal.Task).ConfigureAwait(false) != readTask)
            {
                try { input.Dispose(); }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
                _ = readTask.ContinueWith(static task => _ = task.Exception,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                cancellationToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException(cancellationToken);
            }

            var read = await readTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (read == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return buffer.ToArray();
            }
            if (read > maximumBytes - buffer.Length)
                throw new InvalidDataException("Match loop diagnostic body exceeded its size limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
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
/// <param name="PublishSuccessCount">publisher 呼出しの正常完了の累積件数。UDP 無効時も含む。</param>
/// <param name="PublishFailureCount">送信に失敗した累積件数。</param>
/// <param name="LatestFrameNumber">最新の観測確定フレーム番号。</param>
/// <param name="LatestRobotCount">最新フレームに含まれるロボット数。</param>
/// <param name="LatestBallCount">最新フレームに含まれるボール数。</param>
/// <param name="LastFrameReceivedAt">通常世界では観測の受信時刻、ER-Force 世界では周期出力を確定するときに採った時刻。</param>
public sealed record RuntimeTrackerOutputHealth(
    string ActiveProfileName,
    long PublishSuccessCount,
    long PublishFailureCount,
    uint? LatestFrameNumber,
    int LatestRobotCount,
    int LatestBallCount,
    DateTimeOffset? LastFrameReceivedAt)
{
    /// <summary>送信に成功した公式 Tracker パケットの最新フレーム番号。</summary>
    public uint? LatestPublishedFrameNumber { get; init; }

    /// <summary>最新 Tracker パケットの送信成功時刻。</summary>
    public DateTimeOffset? LastPublishedAt { get; init; }
    /// <summary>ER-Force の最新の公式 UDP 送信に対し、周期確定前に同じ世代で登録した最新 Detection の受信時刻。該当する入力・送信があるときに設定する。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastAcceptedDetectionReceivedAt { get; init; }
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
