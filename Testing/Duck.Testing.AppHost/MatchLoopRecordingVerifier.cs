using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fizzy.McapSharp;

namespace Duck.Testing.AppHost;

/// <summary>完成した診断録画と試合結果の照合結果です。</summary>
/// <param name="Passed">照合に成功し、書き戻した場合はその保存にも成功したか。</param>
/// <param name="Status">読み戻した診断の状態。</param>
/// <param name="McapFile">検証対象の MCAP ファイル名。特定できなければ null。</param>
/// <param name="VerifiedLoopRecords">読み取って照合した周回記録の件数。</param>
/// <param name="VerifiedOutcomeRecords">読み取った終了記録の件数。</param>
/// <param name="Errors">診断の失敗または保存できなかった理由。</param>
internal sealed record MatchLoopRecordingVerification(bool Passed, string Status, string? McapFile,
    int VerifiedLoopRecords, int VerifiedOutcomeRecords, IReadOnlyList<string> Errors);

/// <summary>照合済みの補助 MCAP の一メッセージです。</summary>
/// <param name="Sequence">原本のメッセージ順序番号。</param>
/// <param name="LogTime">原本の観測時刻（Unix 時刻のナノ秒）。</param>
/// <param name="PublishTime">原本の書き込み時刻（Unix 時刻のナノ秒）。</param>
/// <param name="Payload">原本の JSON 本文のバイト列。</param>
internal readonly record struct VerifiedRuntimeLoopRecord(uint Sequence, ulong LogTime, ulong PublishTime, ReadOnlyMemory<byte> Payload);

/// <summary>試行専用ディレクトリの完成 MCAP と、保存された試合結果を照合します。</summary>
internal static class MatchLoopRecordingVerifier
{
    private const string MetadataName = "duck.match.loop_recording";
    private const string Topic = "/duck/match/loop_diagnostic";

    /// <summary>試合 ID から補助診断の完成ファイル名を決めます。</summary>
    /// <param name="runId">ファイル名に使える試合 ID。</param>
    /// <returns>ディレクトリ部分を含まない完成 MCAP の名前。</returns>
    /// <exception cref="ArgumentException">試合 ID が空か、英数字・ハイフン・下線以外を含むとき。</exception>
    internal static string ExpectedMcapFileName(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
            throw new ArgumentException("Match runId is not safe for an output file name.", nameof(runId));
        return $"duck-match-loop-{runId}.mcap";
    }

    /// <summary>完成した補助診断を照合し、元の試合結果とは別の欄に判定を追記します。</summary>
    /// <param name="mcapDirectory">照合対象の MCAP を格納する試行専用ディレクトリ。</param>
    /// <param name="resultPath">保存済みの試合結果を読み、診断の結果を追記する JSON のパス。</param>
    /// <param name="expectedRunId">起動時に確定した試合 ID。</param>
    /// <param name="expectedMcapFileName">起動時に確定した補助 MCAP の完成名。</param>
    /// <returns>照合結果。結果を書き戻せなかった場合はその理由も含みます。</returns>
    internal static async Task<MatchLoopRecordingVerification> VerifyAndPersistAsync(
        string mcapDirectory, string resultPath, string expectedRunId, string expectedMcapFileName)
    {
        MatchLoopRecordingVerification report;
        try
        {
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath).ConfigureAwait(false));
            report = Verify(mcapDirectory, result.RootElement, expectedRunId, expectedMcapFileName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            report = Failure(null, $"Match result could not be read for MCAP verification: {exception.Message}");
        }

        try
        {
            var fullResultPath = Path.GetFullPath(resultPath);
            var temporaryPath = $"{fullResultPath}.loop-diagnostic.tmp";
            try
            {
                var document = JsonNode.Parse(await File.ReadAllTextAsync(fullResultPath).ConfigureAwait(false)) as JsonObject
                    ?? throw new JsonException("Match result root was not a JSON object.");
                document["loopDiagnosticRecording"] = JsonSerializer.SerializeToNode(report,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                await File.WriteAllTextAsync(temporaryPath, document.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                }) + Environment.NewLine).ConfigureAwait(false);
                File.Move(temporaryPath, fullResultPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            report = report with
            {
                Passed = false,
                Errors = [.. report.Errors, $"Loop-recording verdict could not be added to the existing match result: {exception.Message}"],
            };
        }

        return report;
    }

    /// <summary>ファイルを変更せず、完成した補助 MCAP を保存済みの送信台帳と照合します。</summary>
    /// <param name="mcapDirectory">照合対象の MCAP を格納する試行専用ディレクトリ。</param>
    /// <param name="result">保存済みの試合結果と送信台帳。</param>
    /// <param name="expectedRunId">起動時に確定した試合 ID。</param>
    /// <param name="expectedMcapFileName">起動時に確定した補助 MCAP の完成名。</param>
    /// <returns>同一試合、書き込み世代、本文と時刻、欠落の照合結果。</returns>
    internal static MatchLoopRecordingVerification Verify(string mcapDirectory, JsonElement result,
        string expectedRunId, string expectedMcapFileName) =>
        Verify(mcapDirectory, result, expectedRunId, expectedMcapFileName, snapshot: null);

    /// <summary>補助 MCAP を一度だけ読み、照合したメッセージを元の順序で取り出します。</summary>
    /// <param name="mcapDirectory">照合対象の MCAP を格納する試行専用ディレクトリ。</param>
    /// <param name="result">保存済みの試合結果と送信台帳。</param>
    /// <param name="expectedRunId">起動時に確定した試合 ID。</param>
    /// <param name="expectedMcapFileName">起動時に確定した補助 MCAP の完成名。</param>
    /// <returns>試合用録画に写せる記録。検証に失敗した場合は null。</returns>
    internal static IReadOnlyList<VerifiedRuntimeLoopRecord>? ReadVerifiedRecords(string mcapDirectory, JsonElement result,
        string expectedRunId, string expectedMcapFileName)
    {
        var snapshot = new List<VerifiedRuntimeLoopRecord>();
        return Verify(mcapDirectory, result, expectedRunId, expectedMcapFileName, snapshot).Passed ? snapshot : null;
    }

    private static MatchLoopRecordingVerification Verify(string mcapDirectory, JsonElement result,
        string expectedRunId, string expectedMcapFileName, List<VerifiedRuntimeLoopRecord>? snapshot)
    {
        var errors = new List<string>();
        string? mcapPath = null;
        var verifiedLoops = 0;
        var verifiedOutcomes = 0;
        var missingIntermediateRecords = new List<string>();
        var loopMessageCount = 0;
        try
        {
            if (!Directory.Exists(mcapDirectory))
                return Failure(null, "The per-trial MCAP directory does not exist.");
            if (result.ValueKind != JsonValueKind.Object)
                return Failure(null, "The saved match result root is not a JSON object.");
            if (!IsSafeMcapFileName(expectedMcapFileName))
                return Failure(null, "The launch-time expected MCAP file name is invalid.");
            var resultMcapFileName = ReadString(result, "expectedLoopDiagnosticMcapFile");
            if (!string.Equals(resultMcapFileName, expectedMcapFileName, StringComparison.Ordinal))
                errors.Add("The saved completed MCAP file name does not match the launch-time expected name.");
            mcapPath = Path.Combine(Path.GetFullPath(mcapDirectory), expectedMcapFileName);
            if (!File.Exists(mcapPath))
            {
                errors.Add("The expected completed MCAP file is missing.");
                return new(false, "failed", expectedMcapFileName, verifiedLoops, verifiedOutcomes, errors);
            }

            var resultRunId = ReadString(result, "runId");
            if (!string.Equals(resultRunId, expectedRunId, StringComparison.Ordinal))
                errors.Add("The saved result runId does not match the launch runId.");
            if (!result.TryGetProperty("loopDiagnosticDelivery", out var delivery) ||
                delivery.ValueKind != JsonValueKind.Object)
                return Failure(Path.GetFileName(mcapPath), "The saved result has no loop-diagnostic delivery ledger.");

            var generation = ReadString(delivery, "writerGeneration");
            if (string.IsNullOrWhiteSpace(generation)) errors.Add("The saved writer generation is missing.");
            if (string.IsNullOrWhiteSpace(expectedRunId)) errors.Add("The expected runId is empty.");

            // メタデータとメッセージを同じ入力で照合し、照合後は再びファイルを開かない。
            using var source = File.OpenRead(mcapPath);
            using var reader = McapReaderFactory.OpenRecords(source, leaveOpen: true, options: McapReaderOptions.Strict);
            McapMetadata? metadata = null;
            var metadataCount = 0;
            var expectedRecords = ReadExpectedRecords(delivery, expectedRunId, errors);
            VerifyGeneratedRanges(delivery, expectedRecords.Keys, errors);
            var messagesById = new Dictionary<(string LoopName, long Iteration), (string Sha256, ulong LogTime)>();
            var outcomes = new List<string>();
            foreach (var record in reader.ReadRecords())
            {
                if (record.Opcode == (byte)McapOpcode.Metadata)
                {
                    if (McapRecords.Parse(record.Opcode, record.Data) is McapMetadata { Name: MetadataName } item)
                    {
                        metadata ??= item;
                        metadataCount++;
                    }
                    continue;
                }

                if (record.Opcode != (byte)McapOpcode.Message) continue;
                var channel = reader.GetChannelDescription(BinaryPrimitives.ReadUInt16LittleEndian(record.Data));
                if (channel is null || !string.Equals(channel.Topic, Topic, StringComparison.Ordinal)) continue;
                if (!string.Equals(channel.Schema?.Name, "duck.match.LoopDiagnostic", StringComparison.Ordinal))
                {
                    errors.Add("A typed loop message has an unexpected MCAP schema.");
                    continue;
                }

                var decoded = (McapMessageRecord)McapRecords.Parse(record.Opcode, record.Data);
                var message = decoded.Header;
                try
                {
                    using var payload = JsonDocument.Parse(decoded.Data);
                    var root = payload.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        errors.Add("A typed loop message root is not a JSON object.");
                        continue;
                    }
                    if (!root.TryGetProperty("schemaVersion", out var schemaVersion) ||
                        !schemaVersion.TryGetInt32(out var version) || version != 1)
                    {
                        errors.Add("A typed loop message has an unsupported or missing schemaVersion.");
                        continue;
                    }
                    var runId = ReadString(root, "runId");
                    if (!string.Equals(runId, expectedRunId, StringComparison.Ordinal))
                    {
                        errors.Add("A typed MCAP record belongs to a different runId.");
                        continue;
                    }

                    var kind = ReadString(root, "kind");
                    if (kind == "match_outcome")
                    {
                        if (root.GetPropertyCount() != 8 || !IsNullProperty(root, "loopName") ||
                            !IsNullProperty(root, "iteration") || !IsNullProperty(root, "record") ||
                            ReadString(root, "matchOutcome") is not { } matchOutcome)
                        {
                            errors.Add("The MCAP terminal outcome does not match the diagnostic schema.");
                            continue;
                        }
                        if (!root.TryGetProperty("observedAtUtc", out var outcomeObservedValue) ||
                            !outcomeObservedValue.TryGetDateTimeOffset(out var outcomeObservedAt))
                            errors.Add("The MCAP terminal outcome has no valid observation time.");
                        else if (!TryToMcapTime(outcomeObservedAt, out var outcomeLogTime) ||
                            message.LogTime != outcomeLogTime)
                            errors.Add("The MCAP terminal outcome logTime does not match observedAtUtc.");
                        if (message.PublishTime < message.LogTime)
                            errors.Add("The MCAP terminal outcome publishTime precedes logTime.");
                        outcomes.Add(matchOutcome);
                        verifiedOutcomes++;
                        snapshot?.Add(new(message.Sequence, message.LogTime, message.PublishTime, decoded.Data));
                        continue;
                    }
                    if (kind != "loop")
                    {
                        errors.Add("The MCAP contains an unexpected loop-diagnostic record kind.");
                        continue;
                    }
                    loopMessageCount++;

                    var loopName = ReadString(root, "loopName");
                    if (string.IsNullOrWhiteSpace(loopName) || !root.TryGetProperty("iteration", out var iterationValue) ||
                        iterationValue.ValueKind != JsonValueKind.Number ||
                        !iterationValue.TryGetInt64(out var iteration) || iteration < 1)
                    {
                        errors.Add("The MCAP contains a loop record with an invalid ID.");
                        continue;
                    }
                    var key = (loopName, iteration);
                    if (!expectedRecords.TryGetValue(key, out var expectedHash))
                    {
                        errors.Add($"The MCAP contains an unexpected loop ID '{loopName}/{iteration}'.");
                        continue;
                    }
                    var sha256 = Convert.ToHexStringLower(SHA256.HashData(decoded.Data));
                    if (!string.Equals(sha256, expectedHash.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"The MCAP payload for '{loopName}/{iteration}' differs from its saved ledger hash.");
                    if (!root.TryGetProperty("observedAtUtc", out var observedValue) ||
                        !observedValue.TryGetDateTimeOffset(out var observedAt))
                        errors.Add($"The MCAP record '{loopName}/{iteration}' has no valid observation time.");
                    else if (!TryToMcapTime(observedAt, out var expectedLogTime) || message.LogTime != expectedLogTime)
                        errors.Add($"The MCAP logTime for '{loopName}/{iteration}' does not match observedAtUtc.");
                    if (message.PublishTime < message.LogTime)
                        errors.Add($"The MCAP publishTime for '{loopName}/{iteration}' precedes logTime.");
                    if (!messagesById.TryAdd(key, (sha256, message.LogTime)))
                        errors.Add($"The MCAP contains a duplicate loop ID '{loopName}/{iteration}'.");
                    verifiedLoops++;
                    snapshot?.Add(new(message.Sequence, message.LogTime, message.PublishTime, decoded.Data));
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
                {
                    errors.Add($"A typed loop message could not be parsed: {exception.Message}");
                }
            }

            if (!reader.IsFullyValidated)
                errors.Add("The MCAP did not validate through the completed file end.");

            if (metadataCount != 1 || metadata is null)
                errors.Add($"Expected one '{MetadataName}' MCAP metadata record; found {metadataCount}.");
            else
            {
                var values = metadata.Values;
                if (!values.TryGetValue("runId", out var mcapRunId) ||
                    !string.Equals(mcapRunId, expectedRunId, StringComparison.Ordinal))
                    errors.Add("The MCAP metadata runId does not match the launch runId.");
                if (!values.TryGetValue("writerGeneration", out var mcapGeneration) ||
                    !string.Equals(mcapGeneration, generation, StringComparison.Ordinal))
                    errors.Add("The MCAP metadata writer generation does not match the saved delivery ledger.");
            }

            foreach (var pair in expectedRecords)
            {
                if (!messagesById.TryGetValue(pair.Key, out var actual))
                {
                    if (pair.Value.State is "unknown" or "unsent" or "rejected")
                        missingIntermediateRecords.Add($"{pair.Key.LoopName}/{pair.Key.Iteration} ({pair.Value.State})");
                    else
                        errors.Add($"The MCAP is missing accepted ledger record '{pair.Key.LoopName}/{pair.Key.Iteration}'.");
                }
                else
                {
                    if (pair.Value.State is "unsent" or "rejected")
                        errors.Add($"The MCAP contains ledger record '{pair.Key.LoopName}/{pair.Key.Iteration}' marked {pair.Value.State}.");
                    if (!string.Equals(actual.Sha256, pair.Value.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"The ledger payload hash differs for '{pair.Key.LoopName}/{pair.Key.Iteration}'.");
                }
            }

            var latestAttemptVerified = VerifyTail(delivery, "latestAttempt", "hasLatestAttempt",
                "latestAttemptUnsendable", expectedRunId,
                expectedRecords, messagesById, errors);
            var latestValidObservationVerified = VerifyTail(delivery, "latestValidObservation",
                "hasLatestValidObservation", "latestValidObservationUnsendable", expectedRunId,
                expectedRecords, messagesById, errors);

            if (TryReadBoolean(delivery, "hasLatestAttempt", out var hasLatestAttempt) && !hasLatestAttempt &&
                delivery.TryGetProperty("latestAttempt", out var latestAttempt) && latestAttempt.ValueKind == JsonValueKind.Null &&
                (loopMessageCount > 0 || delivery.TryGetProperty("records", out var ledgerRows) &&
                    ledgerRows.ValueKind == JsonValueKind.Array && ledgerRows.GetArrayLength() > 0))
                errors.Add("The latestAttempt tail is null even though a loop record exists in the ledger or MCAP.");

            VerifyConflicts(delivery, errors);

            var status = ReadString(result, "status") ?? "";
            var kickoffObtained = result.TryGetProperty("kickoff", out var kickoff) && kickoff.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
            var scoreHandoffAccepted = ReadString(result, "verificationScope") is ("score_only" or "score_and_post_game_transport")
                && result.TryGetProperty("scoreHandoffAccepted", out var handoff) && handoff.ValueKind == JsonValueKind.True;
            var expectedOutcome = WindowsDevelopmentMatch.ClassifyLoopMatchOutcome(status, kickoffObtained, scoreHandoffAccepted);
            if (outcomes.Count != 1 || !string.Equals(outcomes[0], expectedOutcome, StringComparison.Ordinal))
                errors.Add($"Expected exactly one MCAP terminal outcome '{expectedOutcome}', found {outcomes.Count}.");

            if (missingIntermediateRecords.Count > 0 && latestAttemptVerified && latestValidObservationVerified && errors.Count == 0)
                return Partial(Path.GetFileName(mcapPath), verifiedLoops, verifiedOutcomes,
                    $"Terminal tails are present, but intermediate records are missing: {string.Join(", ", missingIntermediateRecords)}.");
            foreach (var id in missingIntermediateRecords)
                errors.Add($"The MCAP is missing unresolved ledger record '{id}'.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or ArgumentException or InvalidOperationException or McapException)
        {
            errors.Add($"The completed MCAP could not be verified: {exception.Message}");
        }

        return new(errors.Count == 0, errors.Count == 0 ? "complete" : "failed",
            mcapPath is null ? null : Path.GetFileName(mcapPath),
            verifiedLoops, verifiedOutcomes, errors);
    }

    private static Dictionary<(string LoopName, long Iteration), (string? PayloadSha256, string State)> ReadExpectedRecords(
        JsonElement delivery, string runId, List<string> errors)
    {
        var expected = new Dictionary<(string, long), (string? PayloadSha256, string State)>();
        if (!delivery.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
        {
            errors.Add("The saved delivery ledger has no records array.");
            return expected;
        }

        foreach (var record in records.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object)
            {
                errors.Add("A delivery-ledger row is not a JSON object.");
                continue;
            }

            var state = ReadString(record, "state");
            var recordRunId = ReadString(record, "runId");
            var loopName = ReadString(record, "loopName");
            var iteration = record.TryGetProperty("iteration", out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt64(out var parsed)
                ? parsed : 0;
            var hash = ReadString(record, "payloadSha256");
            if (!string.Equals(recordRunId, runId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(loopName) ||
                iteration < 1 || state is not ("unsent" or "accepted" or "rejected" or "unknown") ||
                !IsOptionalStringProperty(record, "payloadSha256") ||
                !TryReadNonnegativeInt(record, "attempts", out _) ||
                !TryReadOptionalInt(record, "lastHttpStatus") ||
                !IsOptionalStringProperty(record, "resolution") ||
                (hash is not null && !IsSha256(hash)) || ((state is "accepted" or "unknown") && !IsSha256(hash)))
            {
                errors.Add("A delivery-ledger entry has an invalid ID, runId, state, or payload hash.");
                continue;
            }
            if (state == "rejected" && record.GetProperty("lastHttpStatus") is { ValueKind: JsonValueKind.Number } httpStatus &&
                httpStatus.GetInt32() == (int)System.Net.HttpStatusCode.Conflict)
                errors.Add($"The writer reported an ID/payload conflict for '{loopName}/{iteration}'.");
            if (!expected.TryAdd((loopName!, iteration), (hash, state)))
                errors.Add($"The delivery ledger repeats loop ID '{loopName}/{iteration}'.");
        }
        return expected;
    }

    private static void VerifyGeneratedRanges(JsonElement delivery,
        IEnumerable<(string LoopName, long Iteration)> ledgerIds, List<string> errors)
    {
        if (!delivery.TryGetProperty("generatedLastIterations", out var recordedRanges) ||
            recordedRanges.ValueKind != JsonValueKind.Object)
        {
            errors.Add("The saved delivery ledger has no generated loop ranges.");
            return;
        }

        var ranges = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var range in recordedRanges.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(range.Name) || range.Value.ValueKind != JsonValueKind.Number ||
                !range.Value.TryGetInt64(out var last) || last < 1 || !ranges.TryAdd(range.Name, last))
                errors.Add("A generated loop range has an invalid or repeated name or last iteration.");
        }

        foreach (var loop in ledgerIds.GroupBy(id => id.LoopName, StringComparer.Ordinal))
        {
            if (!ranges.Remove(loop.Key, out var last))
            {
                errors.Add($"The delivery ledger contains loop '{loop.Key}' without a generated range.");
                continue;
            }

            // 正の連番のうち台帳で一意な番号を数える。上限と件数が両方一致すれば 1..last に欠番はない。
            var count = loop.Count();
            var largest = loop.Max(id => id.Iteration);
            if (largest != last || count != last)
                errors.Add($"Generated loop range '{loop.Key}' (1..{last}) has {count} ledger IDs, ending at {largest}.");
        }

        foreach (var range in ranges)
            errors.Add($"Generated loop range '{range.Key}' (1..{range.Value}) has no ledger IDs.");
    }

    private static bool VerifyTail(JsonElement delivery, string tailName, string hasTailName, string unsendableName,
        string expectedRunId,
        IReadOnlyDictionary<(string LoopName, long Iteration), (string? PayloadSha256, string State)> expected,
        IReadOnlyDictionary<(string LoopName, long Iteration), (string Sha256, ulong LogTime)> actual,
        List<string> errors)
    {
        if (!TryReadBoolean(delivery, hasTailName, out var hasTail) ||
            !TryReadBoolean(delivery, unsendableName, out var unsendable))
        {
            errors.Add($"The {tailName} presence metadata is missing or malformed.");
            return false;
        }
        if (unsendable)
        {
            errors.Add($"The required {tailName} could not be serialized for delivery.");
            return false;
        }
        if (!delivery.TryGetProperty(tailName, out var tail))
        {
            errors.Add($"The {tailName} property is missing.");
            return false;
        }
        if (!hasTail && tail.ValueKind == JsonValueKind.Null) return true; // No attempt/observation is distinct from a missing tail.
        if (!hasTail || tail.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"The required {tailName} is missing or has an unexpected JSON type.");
            return false;
        }
        var loopName = ReadString(tail, "loopName");
        var runId = ReadString(tail, "runId");
        var iteration = tail.TryGetProperty("iteration", out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var parsed) ? parsed : 0;
        var hash = ReadString(tail, "payloadSha256");
        if (!string.Equals(runId, expectedRunId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(loopName) || iteration < 1 || !IsSha256(hash) ||
            !expected.TryGetValue((loopName!, iteration), out var expectedRecord) ||
            !string.Equals(expectedRecord.PayloadSha256, hash, StringComparison.OrdinalIgnoreCase) ||
            !actual.TryGetValue((loopName!, iteration), out var message) ||
            !string.Equals(message.Sha256, hash, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"The required {tailName} is absent or differs from the delivery ledger and MCAP.");
            return false;
        }
        return true;
    }

    private static void VerifyConflicts(JsonElement delivery, List<string> errors)
    {
        if (!delivery.TryGetProperty("conflicts", out var conflicts) || conflicts.ValueKind != JsonValueKind.Array)
        {
            errors.Add("The delivery-ledger conflicts field is missing or malformed.");
            return;
        }
        foreach (var conflict in conflicts.EnumerateArray())
        {
            if (conflict.ValueKind != JsonValueKind.Object)
            {
                errors.Add("A delivery conflict row is not a JSON object.");
                continue;
            }
            var resolution = ReadString(conflict, "resolution");
            var conflictRunId = ReadString(conflict, "runId");
            var conflictLoopName = ReadString(conflict, "loopName");
            var conflictState = ReadString(conflict, "state");
            var conflictIterationValid = conflict.TryGetProperty("iteration", out var iteration) &&
                iteration.ValueKind == JsonValueKind.Number && iteration.TryGetInt64(out var parsedIteration) && parsedIteration > 0;
            var conflictHash = ReadString(conflict, "payloadSha256");
            if (string.IsNullOrWhiteSpace(conflictRunId) || string.IsNullOrWhiteSpace(conflictLoopName) ||
                string.IsNullOrWhiteSpace(conflictState) || !conflictIterationValid ||
                !IsOptionalStringProperty(conflict, "payloadSha256") ||
                conflictHash is not null && !IsSha256(conflictHash))
            {
                errors.Add("A delivery conflict row has malformed identity or content fields.");
                continue;
            }
            if (resolution == "local_id_payload_conflict")
                errors.Add("A local ID/payload conflict was recorded during delivery.");
            else if (resolution is null)
                errors.Add("A delivery conflict row has no string resolution.");
        }
    }

    private static bool TryReadNonnegativeInt(JsonElement parent, string propertyName, out int value)
    {
        value = 0;
        return parent.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt32(out value) && value >= 0;
    }

    private static bool TryReadOptionalInt(JsonElement parent, string propertyName) =>
        parent.TryGetProperty(propertyName, out var property) &&
        (property.ValueKind == JsonValueKind.Null ||
         property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out _));

    private static bool IsOptionalStringProperty(JsonElement parent, string propertyName) =>
        parent.TryGetProperty(propertyName, out var property) &&
        (property.ValueKind is JsonValueKind.Null or JsonValueKind.String);

    private static bool TryReadBoolean(JsonElement parent, string propertyName, out bool value)
    {
        value = false;
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(propertyName, out var property) ||
            property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        value = property.GetBoolean();
        return true;
    }

    private static bool TryToMcapTime(DateTimeOffset timestamp, out ulong nanoseconds)
    {
        var ticks = timestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        if (ticks < 0 || (ulong)ticks > ulong.MaxValue / 100)
        {
            nanoseconds = default;
            return false;
        }
        nanoseconds = (ulong)ticks * 100;
        return true;
    }

    private static bool IsNullProperty(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Null;

    private static string? ReadString(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsSafeMcapFileName(string value) => !string.IsNullOrWhiteSpace(value) &&
        string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal) &&
        string.Equals(Path.GetExtension(value), ".mcap", StringComparison.Ordinal);

    private static MatchLoopRecordingVerification Failure(string? file, string error,
        int verifiedLoops = 0, int verifiedOutcomes = 0, string status = "failed") =>
        new(false, status, file, verifiedLoops, verifiedOutcomes, [error]);

    private static MatchLoopRecordingVerification Partial(string? file, int verifiedLoops, int verifiedOutcomes,
        string explanation) => new(false, "partial", file, verifiedLoops, verifiedOutcomes, [explanation]);
}
