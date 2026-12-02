using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fizzy.McapSharp;

namespace Duck.Testing.AppHost;

internal sealed record MatchLoopRecordingVerification(bool Passed, string? McapFile, int VerifiedLoopRecords,
    int VerifiedOutcomeRecords, IReadOnlyList<string> Errors);

/// <summary>Verifies the one completed RuntimeHost MCAP selected by a per-trial output directory.</summary>
internal static class MatchLoopRecordingVerifier
{
    private const string MetadataName = "duck.match.loop_recording";
    private const string Topic = "/duck/match/loop_diagnostic";

    internal static async Task<MatchLoopRecordingVerification> VerifyAndPersistAsync(
        string mcapDirectory, string resultPath, string expectedRunId)
    {
        MatchLoopRecordingVerification report;
        try
        {
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath).ConfigureAwait(false));
            report = Verify(mcapDirectory, result.RootElement, expectedRunId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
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
            report = Failure(report.McapFile,
                $"Loop-recording verdict could not be added to the existing match result: {exception.Message}",
                report.VerifiedLoopRecords, report.VerifiedOutcomeRecords);
        }

        return report;
    }

    internal static MatchLoopRecordingVerification Verify(string mcapDirectory, JsonElement result, string expectedRunId)
    {
        var errors = new List<string>();
        string? mcapPath = null;
        var verifiedLoops = 0;
        var verifiedOutcomes = 0;
        try
        {
            if (!Directory.Exists(mcapDirectory))
                return Failure(null, "The per-trial MCAP directory does not exist.");
            var files = Directory.EnumerateFiles(mcapDirectory, "*.mcap", SearchOption.TopDirectoryOnly).ToArray();
            if (files.Length != 1)
                return Failure(null, $"Expected exactly one completed MCAP in the per-trial directory; found {files.Length}.");
            mcapPath = files[0];

            var resultRunId = ReadString(result, "runId");
            if (!string.Equals(resultRunId, expectedRunId, StringComparison.Ordinal))
                errors.Add("The saved result runId does not match the launch runId.");
            if (!result.TryGetProperty("loopDiagnosticDelivery", out var delivery) ||
                delivery.ValueKind != JsonValueKind.Object)
                return Failure(Path.GetFileName(mcapPath), "The saved result has no loop-diagnostic delivery ledger.");

            var generation = ReadString(delivery, "writerGeneration");
            if (string.IsNullOrWhiteSpace(generation)) errors.Add("The saved writer generation is missing.");
            if (string.IsNullOrWhiteSpace(expectedRunId)) errors.Add("The expected runId is empty.");

            var reader = new McapReaderFactory(mcapPath);
            var metadata = reader.ReadMetadata().Where(item => item.Name == MetadataName).ToArray();
            if (metadata.Length != 1)
                errors.Add($"Expected one '{MetadataName}' MCAP metadata record; found {metadata.Length}.");
            else
            {
                var values = metadata[0].Values;
                if (!values.TryGetValue("runId", out var mcapRunId) ||
                    !string.Equals(mcapRunId, expectedRunId, StringComparison.Ordinal))
                    errors.Add("The MCAP metadata runId does not match the launch runId.");
                if (!values.TryGetValue("writerGeneration", out var mcapGeneration) ||
                    !string.Equals(mcapGeneration, generation, StringComparison.Ordinal))
                    errors.Add("The MCAP metadata writer generation does not match the saved delivery ledger.");
            }

            var expectedRecords = ReadExpectedRecords(delivery, expectedRunId, errors);
            var messagesById = new Dictionary<(string LoopName, long Iteration), (string Sha256, ulong LogTime)>();
            var outcomes = new List<(string MatchOutcome, string RunId)>();
            foreach (var message in reader.ReadMessages(new McapMessageFilter { Topic = Topic }))
            {
                if (!string.Equals(message.Channel.Schema?.Name, "duck.match.LoopDiagnostic", StringComparison.Ordinal))
                {
                    errors.Add("A typed loop message has an unexpected MCAP schema.");
                    continue;
                }

                try
                {
                    using var payload = JsonDocument.Parse(message.Data);
                    var root = payload.RootElement;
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
                        if (!root.TryGetProperty("observedAtUtc", out var outcomeObservedValue) ||
                            !outcomeObservedValue.TryGetDateTimeOffset(out var outcomeObservedAt))
                            errors.Add("The MCAP terminal outcome has no valid observation time.");
                        else if (!TryToMcapTime(outcomeObservedAt, out var outcomeLogTime) ||
                            message.LogTime != outcomeLogTime)
                            errors.Add("The MCAP terminal outcome logTime does not match observedAtUtc.");
                        if (message.PublishTime < message.LogTime)
                            errors.Add("The MCAP terminal outcome publishTime precedes logTime.");
                        outcomes.Add((ReadString(root, "matchOutcome") ?? "", runId!));
                        verifiedOutcomes++;
                        continue;
                    }
                    if (kind != "loop")
                    {
                        errors.Add("The MCAP contains an unexpected loop-diagnostic record kind.");
                        continue;
                    }

                    var loopName = ReadString(root, "loopName");
                    if (string.IsNullOrWhiteSpace(loopName) || !root.TryGetProperty("iteration", out var iterationValue) ||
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
                    var sha256 = Convert.ToHexStringLower(SHA256.HashData(message.Data));
                    if (!string.Equals(sha256, expectedHash, StringComparison.OrdinalIgnoreCase))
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
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
                {
                    errors.Add($"A typed loop message could not be parsed: {exception.Message}");
                }
            }

            foreach (var pair in expectedRecords)
            {
                if (!messagesById.TryGetValue(pair.Key, out var actual))
                    errors.Add($"The MCAP is missing ledger record '{pair.Key.LoopName}/{pair.Key.Iteration}'.");
                else if (!string.Equals(actual.Sha256, pair.Value, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"The ledger payload hash differs for '{pair.Key.LoopName}/{pair.Key.Iteration}'.");
            }

            VerifyTail(delivery, "latestAttempt", "latestAttemptUnsendable", expectedRunId,
                expectedRecords, messagesById, errors);
            VerifyTail(delivery, "latestValidObservation", "latestValidObservationUnsendable",
                expectedRunId, expectedRecords, messagesById, errors);

            var status = ReadString(result, "status") ?? "";
            var kickoffObtained = result.TryGetProperty("kickoff", out var kickoff) && kickoff.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
            var expectedOutcome = WindowsDevelopmentMatch.ClassifyLoopMatchOutcome(status, kickoffObtained);
            if (outcomes.Count != 1 || !string.Equals(outcomes[0].MatchOutcome, expectedOutcome, StringComparison.Ordinal))
                errors.Add($"Expected exactly one MCAP terminal outcome '{expectedOutcome}', found {outcomes.Count}.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            errors.Add($"The completed MCAP could not be verified: {exception.Message}");
        }

        return new(errors.Count == 0, mcapPath is null ? null : Path.GetFileName(mcapPath),
            verifiedLoops, verifiedOutcomes, errors);
    }

    private static Dictionary<(string LoopName, long Iteration), string> ReadExpectedRecords(
        JsonElement delivery, string runId, List<string> errors)
    {
        var expected = new Dictionary<(string, long), string>();
        if (!delivery.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
        {
            errors.Add("The saved delivery ledger has no records array.");
            return expected;
        }

        foreach (var record in records.EnumerateArray())
        {
            var state = ReadString(record, "state");
            if (state is not ("accepted" or "unknown")) continue;
            var recordRunId = ReadString(record, "runId");
            var loopName = ReadString(record, "loopName");
            var iteration = record.TryGetProperty("iteration", out var value) && value.TryGetInt64(out var parsed)
                ? parsed : 0;
            var hash = ReadString(record, "payloadSha256");
            if (!string.Equals(recordRunId, runId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(loopName) ||
                iteration < 1 || !IsSha256(hash))
            {
                errors.Add("An accepted or unresolved delivery-ledger entry has an invalid ID, runId, or payload hash.");
                continue;
            }
            if (!expected.TryAdd((loopName, iteration), hash!))
                errors.Add($"The delivery ledger repeats loop ID '{loopName}/{iteration}'.");
        }
        return expected;
    }

    private static void VerifyTail(JsonElement delivery, string tailName, string unsendableName,
        string expectedRunId,
        IReadOnlyDictionary<(string LoopName, long Iteration), string> expected,
        IReadOnlyDictionary<(string LoopName, long Iteration), (string Sha256, ulong LogTime)> actual,
        List<string> errors)
    {
        if (delivery.TryGetProperty(unsendableName, out var unsendable) && unsendable.ValueKind == JsonValueKind.True)
            errors.Add($"The required {tailName} could not be serialized for delivery.");
        if (!delivery.TryGetProperty(tailName, out var tail) || tail.ValueKind == JsonValueKind.Null) return;
        var loopName = ReadString(tail, "loopName");
        var runId = ReadString(tail, "runId");
        var iteration = tail.TryGetProperty("iteration", out var value) && value.TryGetInt64(out var parsed) ? parsed : 0;
        var hash = ReadString(tail, "payloadSha256");
        if (!string.Equals(runId, expectedRunId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(loopName) || iteration < 1 || !IsSha256(hash) ||
            !expected.TryGetValue((loopName!, iteration), out var expectedHash) ||
            !string.Equals(expectedHash, hash, StringComparison.OrdinalIgnoreCase) ||
            !actual.TryGetValue((loopName!, iteration), out var message) ||
            !string.Equals(message.Sha256, hash, StringComparison.OrdinalIgnoreCase))
            errors.Add($"The required {tailName} is absent or differs from the delivery ledger and MCAP.");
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

    private static string? ReadString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static MatchLoopRecordingVerification Failure(string? file, string error,
        int verifiedLoops = 0, int verifiedOutcomes = 0) => new(false, file, verifiedLoops, verifiedOutcomes, [error]);
}
