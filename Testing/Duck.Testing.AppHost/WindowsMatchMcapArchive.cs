using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Duck.Testing.RefereeDriver;

namespace Duck.Testing.AppHost;

/// <summary>Windowsの同時観測と実際に使用した試合設定を一つのMCAPへ確定する。</summary>
internal static class WindowsMatchMcapArchive
{
    internal const string ManifestTopic = "/match/manifest";
    /// <summary>照合済みの RuntimeHost 診断を、試合用 MCAP に重ねる系列です。</summary>
    internal const string RuntimeLoopTopic = "/duck/match/runtime_loop_diagnostic";
    private static readonly byte[] Magic = [0x89, 0x4d, 0x43, 0x41, 0x50, 0x30, 13, 10];
    private static readonly (string Kind, string Source, string Topic)[] Channels =
    [
        ("manifest", "", ManifestTopic),
        ("vision", "ssl-vision", "/match/vision"),
        ("tracker", "ibis", "/match/tracker/ibis"),
        ("tracker", "tigers", "/match/tracker/tigers"),
        ("tracker", "er-force", "/match/tracker/er-force"),
        ("referee", "game-controller", "/match/referee"),
        ("capture", "", "/match/capture-status"),
        ("placement", "", "/match/placement-send"),
    ];

    internal static void Write(
        string matchDirectory,
        string capturePath,
        string outputPath,
        WindowsMatchMcapArchiveEvidence evidence,
        bool incompleteCapture = false, string? interruptionReason = null, bool requireAllFeeds = false,
        string? segmentId = null, bool captureRestarted = false, bool recordErForceRefereeEvents = false)
    {
        using var rows = File.ReadLines(capturePath).GetEnumerator();
        if (!rows.MoveNext()) throw new InvalidDataException("試合録画が空です。");
        using var head = JsonDocument.Parse(rows.Current);
        if (head.RootElement.GetProperty("kind").GetString() != "observer_started")
            throw new InvalidDataException("試合録画の開始行が見つかりません。");
        var start = head.RootElement.GetProperty("utc").GetDateTimeOffset();
        var run = evidence.RunId ?? new DirectoryInfo(matchDirectory).Name;
        using var dst = new BinaryWriter(new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read), Encoding.UTF8);
        var encoder = new Encoder(dst);
        dst.Write(Magic);
        encoder.Record(1, b => { Text(b, "duck-windows-match"); Text(b, "Duck .NET"); });
        for (ushort i = 0; i < Channels.Length; i++)
        {
            var channel = Channels[i];
            ushort id = (ushort)(i + 1);
            encoder.Record(4, b => { b.Write(id); b.Write((ushort)0); Text(b, channel.Topic); Text(b, "json"); b.Write(0u); });
        }
        encoder.Message(7, start, Encoding.UTF8.GetBytes(rows.Current));
        var centers = evidence.Snapshot().PlacementSends
            .Where(s => s.GoalStop is not null && s.SendCompletedAtUtc.HasValue && s.Result == "local_send_completed")
            .GroupBy(s => s.Episode)
            .Select(sends => new WindowsGoalCenterRecording(sends.Key, sends.First().GoalStop!,
                sends.Select(s => s.SendCompletedAtUtc!.Value).ToArray())).ToArray();
        var centerTimeline = centers.Length == 0 ? null : new WindowsGoalCenterRecording.Timeline(centers);
        DateTimeOffset last = start;
        bool finalizedCapture = false;
        bool? feedsComplete = null;
        var receivedCounts = Channels.Where(channel => channel.Kind is "vision" or "tracker" or "referee")
            .ToDictionary(channel => $"{channel.Kind}/{channel.Source}", _ => 0, StringComparer.Ordinal);
        var unterminatedTail = incompleteCapture && capturePath.EndsWith(".partial", StringComparison.Ordinal) && HasUnterminatedTail(capturePath);
        while (rows.MoveNext())
        {
            if (string.IsNullOrWhiteSpace(rows.Current)) continue;
            var line = rows.Current;
            JsonDocument payload;
            try
            {
                payload = JsonDocument.Parse(line);
            }
            catch (JsonException) when (unterminatedTail && !rows.MoveNext())
            {
                interruptionReason ??= "truncated_final_line";
                break;
            }
            using var rowDocument = payload;
            var row = payload.RootElement;
            var kind = row.GetProperty("kind").GetString();
            if (kind == "observer_stopped")
            {
                last = row.GetProperty("utc").GetDateTimeOffset();
                feedsComplete = row.TryGetProperty("allReceived", out var allReceived) &&
                    allReceived.ValueKind == JsonValueKind.True;
                encoder.Message(7, last, Encoding.UTF8.GetBytes(rows.Current));
                finalizedCapture = true;
                continue;
            }
            if (!row.TryGetProperty("receivedUtc", out var stamp) || !stamp.TryGetDateTimeOffset(out var at))
            {
                if (row.TryGetProperty("utc", out var eventStamp) && eventStamp.TryGetDateTimeOffset(out var eventAt))
                {
                    if (eventAt > last) last = eventAt;
                    encoder.Message(7, eventAt, Encoding.UTF8.GetBytes(rows.Current));
                }
                continue;
            }
            if (at > last) last = at;
            var source = row.TryGetProperty("source", out var src) ? src.GetString() : null;
            if (source is not null && receivedCounts.TryGetValue($"{kind?.Replace("_unparsed", "", StringComparison.Ordinal)}/{source}", out var count))
                receivedCounts[$"{kind?.Replace("_unparsed", "", StringComparison.Ordinal)}/{source}"] = count + 1;
            var channelIndex = Array.FindIndex(Channels, c => c.Kind == kind && c.Source == source);
            if (channelIndex < 0)
            {
                encoder.Message(7, at, Encoding.UTF8.GetBytes(rows.Current));
                continue;
            }
            if (kind is "vision" or "referee")
                centerTimeline?.Record(kind, at, row);
            if (kind == "tracker")
            {
                var frame = new
                {
                    frameNumber = row.GetProperty("frame").GetUInt32(), sourceName = source,
                    robots = row.GetProperty("robots").EnumerateArray().Select(r => new
                    {
                        robotId = r.GetProperty("id").GetUInt32(),
                        team = r.GetProperty("team").GetString() is "Yellow" ? 1 : r.GetProperty("team").GetString() is "Blue" ? 2 : 0,
                        xMm = r.GetProperty("x").GetDouble() * 1000,
                        yMm = r.GetProperty("y").GetDouble() * 1000,
                        orientationRad = r.TryGetProperty("orientation", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDouble() : (double?)null,
                    }),
                    balls = row.GetProperty("balls").EnumerateArray().Where(ball =>
                        (!ball.TryGetProperty("visibility", out var visibility) || visibility.ValueKind == JsonValueKind.Null || visibility.GetDouble() > 0)).Select(ball => new
                    {
                        xMm = ball.GetProperty("x").GetDouble() * 1000, yMm = ball.GetProperty("y").GetDouble() * 1000
                    }),
                };
                encoder.Message((ushort)(channelIndex + 1), at, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    frames = new[] { frame }, payloadBase64 = row.GetProperty("payloadBase64").GetString()
                }));
            }
            else encoder.Message((ushort)(channelIndex + 1), at, Encoding.UTF8.GetBytes(rows.Current));
        }
        if (!finalizedCapture)
        {
            if (!incompleteCapture)
                throw new InvalidDataException("録画停止記録がありません。未確定のMCAPは完成扱いしません。");

            var missing = receivedCounts.Where(pair => pair.Value == 0).Select(pair => pair.Key).ToArray();
            feedsComplete = missing.Length == 0;
            encoder.Message(7, last, JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "observer_interrupted", utc = last, allReceived = feedsComplete.Value,
                missingFeeds = missing, receivedCounts
            }));
            interruptionReason ??= "observer_stop_missing";

        }
        if (!incompleteCapture && (feedsComplete != true || (requireAllFeeds && receivedCounts.Values.Any(count => count == 0))))
            throw new InvalidDataException("全記録系統が受信済みである確認がありません。録画は完成扱いしません。");
        if (incompleteCapture && finalizedCapture && feedsComplete == true && capturePath.EndsWith(".partial", StringComparison.Ordinal))
        {
            encoder.Message(7, last, JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "observer_recording_failed_after_capture", utc = last,
                allReceived = true, reason = "The source remained partial; publication was not confirmed."
            }));
        }
        if (incompleteCapture)
            interruptionReason ??= feedsComplete == true
                ? capturePath.EndsWith(".partial", StringComparison.Ordinal) ? "capture_publication_unconfirmed" : null
                : "required_feed_missing";
        encoder.Message(1, start, JsonSerializer.SerializeToUtf8Bytes(new
        {
            artifactKind = "recording", recordingId = segmentId is null ? run : $"{run}/{segmentId}",
            runId = run, segmentId, schemaVersion = 2,
            completionStatus = incompleteCapture || captureRestarted ? "incomplete" : "complete",
            segmentCompletionStatus = incompleteCapture ? "incomplete" : "complete",
            interruptionReason = captureRestarted ? "capture_restarted" : interruptionReason,
            segmentInterruptionReason = interruptionReason,
            startedAtUtc = start
        }));
        if (incompleteCapture || captureRestarted)
            encoder.Message(7, last, JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "capture_incomplete", utc = last, reason = captureRestarted ? "capture_restarted" : interruptionReason,
                segmentInterruptionReason = interruptionReason, sourceState = capturePath.EndsWith(".partial", StringComparison.Ordinal) ? "partial" : "completed",
            }));
        // 試合中はメモリに保持し、観測終了後に既存の録画へまとめて書く。
        var loops = evidence.KickoffOffers();
        var outcome = evidence.Outcome;
        if (loops.Count > 0 || outcome is not null)
        {
            var id = checked((ushort)(Channels.Length + 1));
            encoder.Record(4, b => { b.Write(id); b.Write((ushort)0); Text(b, "/duck/match/loop_diagnostic"); Text(b, "json"); b.Write(0u); });
            foreach (var loop in loops)
                encoder.Message(id, loop.AtUtc, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schemaVersion = 1, kind = "loop", runId = run, loopName = "first_kickoff_offer",
                    iteration = loop.Iteration, requestSequence = (long?)null,
                    observedAtUtc = loop.ApiAcquiredAtUtc, record = loop.Record,
                }), DateTimeOffset.UtcNow);
            if (outcome is not null)
                encoder.Message(id, outcome.AtUtc, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schemaVersion = 1, kind = "match_outcome", runId = run, loopName = "first_kickoff_offer",
                    matchOutcome = outcome.Status, stage = outcome.Stage, decidedAtUtc = outcome.AtUtc,
                    incompleteKickoffOffers = loops.Count(l => l.Omitted),
                    lastAttempt = loops.LastOrDefault()?.Iteration,
                    lastObservation = loops.LastOrDefault(l => l.ApiAcquiredAtUtc.HasValue)?.Iteration,
                }), DateTimeOffset.UtcNow);
        }
        // RuntimeHost が確定し台帳と一致した周回だけを、元の時計・順序・JSONのまま試合に重ねる。
        if (!incompleteCapture && !captureRestarted && evidence.VerifiedRuntimeLoops is { Count: > 0 } verifiedLoops)
        {
            var runtimeId = checked((ushort)(Channels.Length + 2));
            encoder.Record(4, b => { b.Write(runtimeId); b.Write((ushort)0); Text(b, RuntimeLoopTopic); Text(b, "json"); b.Write(0u); });
            foreach (var message in verifiedLoops)
                encoder.RuntimeMessage(runtimeId, message.Sequence, message.LogTime, message.PublishTime, message.Payload.Span);
        }
        if (recordErForceRefereeEvents)
            WriteGameControllerTimeline(matchDirectory, encoder, start, last);
        var settings = ReadSettings(matchDirectory, encoder, last, evidence);
        if (settings.Count > 0)
            encoder.Attachment("match-settings.json", "application/json", last, JsonSerializer.SerializeToUtf8Bytes(settings));
        if (centerTimeline is not null)
            encoder.Attachment("goal-center-observations.json", "application/json", last,
                JsonSerializer.SerializeToUtf8Bytes(centerTimeline.Summarize()));
        foreach (var (name, mime) in new[]
        {
            ("ssl-game-controller.yaml","application/yaml"), ("ibis-vision-viewer.json","application/json"),
            ("match-engine.json","application/json"), (WindowsMatchResult.FileName(evidence.VerifyScore),"application/json")
        })
        {
            var file = new FileInfo(Path.Combine(matchDirectory, name));
            if (file.Exists && file.Length <= 4 * 1024 * 1024)
                encoder.Attachment(name, mime, last, File.ReadAllBytes(file.FullName));
        }
        encoder.Record(15, b => b.Write(0u)); // Unindexed, uncompressed; CRC fields are optional.
        encoder.Record(2, b => { b.Write(0UL); b.Write(0UL); b.Write(0u); });
        dst.Write(Magic);
        dst.Flush();
        dst.BaseStream.Flush();
    }

    private static void WriteGameControllerTimeline(string directory, Encoder encoder, DateTimeOffset start, DateTimeOffset end)
    {
        var path = Path.Combine(directory, "state-store.json.stream");
        if (!File.Exists(path)) return;
        // 開始待ちと RuntimeHost 周回のチャネル番号は維持する。
        var channelId = checked((ushort)(Channels.Length + 3));
        var channelWritten = false;
        foreach (var line in ReadOptionalGcTimeline(path))
        {
            JsonDocument entry;
            try
            {
                if (!HasReadableGcStrings(line)) continue;
                entry = JsonDocument.Parse(line);
            }
            catch (JsonException) { continue; } // A partial GC line cannot supply a trustworthy event.
            using (entry)
            {
                var row = entry.RootElement;
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("timestamp", out var stamp) || stamp.ValueKind != JsonValueKind.String ||
                    !stamp.TryGetDateTimeOffset(out var at) || at < start || at > end ||
                    !row.TryGetProperty("change", out var change) || change.ValueKind != JsonValueKind.Object)
                    continue;

                JsonElement gameEvent;
                string decision;
                string? groupId = null;
                string? acceptedBy = null;
                if (change.TryGetProperty("addPassiveGameEventChange", out var passive) &&
                    TryGetObject(passive, "gameEvent", out gameEvent))
                {
                    decision = "logged";
                }
                else if (change.TryGetProperty("addProposalChange", out var addition) &&
                    TryGetObject(addition, "proposal", out var proposal) &&
                    TryGetObject(proposal, "gameEvent", out gameEvent))
                {
                    decision = "proposed";
                    if (row.TryGetProperty("state", out var current))
                        groupId = FindProposalGroup(current, gameEvent);
                }
                else if (change.TryGetProperty("acceptProposalGroupChange", out var accepted) &&
                    GetString(accepted, "groupId") is { } acceptedGroupId)
                {
                    acceptedBy = GetString(accepted, "acceptedBy");
                    if (!row.TryGetProperty("statePre", out var before)) continue;
                    foreach (var group in GetArray(before, "proposalGroups"))
                    {
                        if (!StringComparer.Ordinal.Equals(GetString(group, "id"), acceptedGroupId)) continue;
                        var members = new List<JsonElement>();
                        foreach (var member in GetArray(group, "proposals"))
                            if (TryGetObject(member, "gameEvent", out var memberEvent)) members.Add(memberEvent);
                        var origins = members.SelectMany(EventOrigins).Distinct(StringComparer.Ordinal).ToArray();
                        var types = members.Select(member => GetString(member, "type"))
                            .Where(type => !string.IsNullOrWhiteSpace(type)).Distinct(StringComparer.Ordinal).ToArray();
                        if (origins.Length > 0 && types.Length > 0)
                            WriteRecord("accepted", origins, types[0]!, acceptedGroupId, acceptedBy, null);
                        break;
                    }
                    continue;
                }
                else continue;

                Write(gameEvent, decision, groupId, acceptedBy);

                void Write(JsonElement observed, string observedDecision, string? observedGroupId, string? acceptedBySource)
                {
                    var origins = EventOrigins(observed).ToArray();
                    if (origins.Length == 0 || GetString(observed, "type") is not { } eventType) return;
                    WriteRecord(observedDecision, origins, eventType, observedGroupId, acceptedBySource, observed);
                }

                void WriteRecord(string observedDecision, string[] origins, string eventType, string? observedGroupId,
                    string? acceptedBySource, JsonElement? eventPayload)
                {
                    if (!channelWritten)
                    {
                        encoder.Record(4, b =>
                        {
                            b.Write(channelId);
                            b.Write((ushort)0);
                            Text(b, "/match/gc/autoref-event");
                            Text(b, "json");
                            b.Write(0u);
                        });
                        channelWritten = true;
                    }
                    encoder.Message(channelId, at, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        kind = "gc_autoref_event",
                        utc = at,
                        gcTimestamp = stamp.GetString(),
                        decision = observedDecision,
                        origins,
                        eventType,
                        groupId = observedGroupId,
                        acceptedBy = acceptedBySource,
                        gameEvent = eventPayload,
                    }));
                }
            }
        }
    }

    private static IEnumerable<string> ReadOptionalGcTimeline(string path)
    {
        StreamReader reader;
        try { reader = File.OpenText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        using (reader)
        {
            while (true)
            {
                string? line;
                try { line = reader.ReadLine(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
                if (line is null) yield break;
                yield return line;
            }
        }
    }

    private static bool HasReadableGcStrings(string line)
    {
        // JsonDocument はエスケープされた文字列の復号を参照時まで遅らせる。
        // 判定を書き始める前に、この行の Unicode エスケープだけを確かめる。
        if (!line.Contains("\\u", StringComparison.Ordinal)) return true;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(line));
        while (reader.Read())
        {
            if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName) || !reader.ValueIsEscaped)
                continue;
            try { _ = reader.GetString(); }
            catch (InvalidOperationException) { return false; }
        }
        return true;
    }

    private static IEnumerable<string> EventOrigins(JsonElement gameEvent) =>
        GetArray(gameEvent, "origin").Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()).OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value));

    private static string? FindProposalGroup(JsonElement state, JsonElement observed)
    {
        if (GetString(observed, "id") is not { } id) return null;
        foreach (var group in GetArray(state, "proposalGroups"))
        foreach (var proposal in GetArray(group, "proposals"))
            if (TryGetObject(proposal, "gameEvent", out var member) &&
                StringComparer.Ordinal.Equals(GetString(member, "id"), id))
                return GetString(group, "id");
        return null;
    }

    private static bool TryGetObject(JsonElement value, string name, out JsonElement property)
    {
        property = default;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out property) &&
            property.ValueKind == JsonValueKind.Object;
    }

    private static IEnumerable<JsonElement> GetArray(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var items) &&
        items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];

    private static string? GetString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static bool HasUnterminatedTail(string path)
    {
        using var source = File.OpenRead(path);
        if (source.Length == 0) return false;
        source.Seek(-1, SeekOrigin.End);
        return source.ReadByte() != '\n';
    }

    /// <summary>元の受信記録を回収して試合用 MCAP を確定し、完了した単一録画だけに補助診断を結合します。</summary>
    /// <param name="matchDirectory">試合結果と受信記録がある試行専用ディレクトリ。</param>
    /// <param name="evidence">試合進行中に得た配置と開始待ちの記録。</param>
    /// <param name="runtimeRunId">補助診断を照合する試合 ID。指定しない場合は補助診断を結合しません。</param>
    /// <param name="recordErForceRefereeEvents">Game Controller に残る ER-Force 判定も保存する場合は true。</param>
    /// <returns>分断のない試合用録画を完成できた場合は true。回収した未完了録画があっても false。</returns>
    internal static bool FinalizeRequiredCapture(string matchDirectory, WindowsMatchMcapArchiveEvidence evidence,
        string? runtimeRunId = null, bool recordErForceRefereeEvents = false)
    {
        var archives = new List<string>();
        var segmentResults = new List<object>();
        var directory = Path.Combine(matchDirectory, "recording");
        var segments = Directory.Exists(directory) ? Directory.GetDirectories(directory, "segment-*") : [];
        if (segments.Length == 0) segments = [directory];
        var restarted = segments.Length > 1;
        var sources = segments.Select(FindSource).ToArray();
        var intervals = sources.Select(ReadInterval).ToArray();
        var (monitoringStarted, sends) = evidence.Snapshot();
        var assigned = segments.Select(_ => new WindowsMatchMcapArchiveEvidence { RunId = runtimeRunId, VerifyScore = evidence.VerifyScore }).ToArray();
        var runtimeLoopJoin = "not_requested";
        if (runtimeRunId is not null)
        {
            runtimeLoopJoin = restarted ? "capture_restarted" : "not_verified";
            if (!restarted && sources[0]?.EndsWith(".jsonl", StringComparison.Ordinal) == true)
            {
                try
                {
                    var name = MatchLoopRecordingVerifier.ExpectedMcapFileName(runtimeRunId);
                    var directoryPath = Path.Combine(matchDirectory, "loop-diagnostics");
                    using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(matchDirectory, WindowsMatchResult.FileName(evidence.VerifyScore))));
                    var verified = MatchLoopRecordingVerifier.ReadVerifiedRecords(directoryPath, result.RootElement, runtimeRunId, name);
                    if (verified is not null)
                    {
                        assigned[0].VerifiedRuntimeLoops = verified;
                        runtimeLoopJoin = "verified";
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    // 補助診断が欠けても、元の Vision・審判の試合録画や成否は変更しない。
                }
            }
        }
        if (!restarted && monitoringStarted && sends.Count == 0) assigned[0].MarkOfficialPlacementMonitoringStarted();
        var unassigned = new List<WindowsMatchPlacementSendRecord>();
        foreach (var send in sends)
        {
            var matches = Enumerable.Range(0, intervals.Length)
                .Where(index => send.SendCompletedAtUtc is { } time && intervals[index] is { } bounds
                    && time >= bounds.Start && time <= bounds.End).Take(2).ToArray();
            if (matches.Length == 1) assigned[matches[0]].RecordPlacementSend(send);
            else unassigned.Add(send);
        }

        // 単独の録画には、観測終了後に確定した失敗も含める。再起動時は区間を推測しない。
        var loops = evidence.KickoffOffers();
        var archivedLoops = 0;
        if (!restarted && evidence.Outcome is { } outcome)
            assigned[0].RecordOutcome(outcome.Status, outcome.Stage, outcome.AtUtc);
        foreach (var loop in loops)
        {
            if (!restarted) assigned[0].AddKickoffOffer(loop);
            else
            {
                var matches = Enumerable.Range(0, intervals.Length)
                    .Where(i => intervals[i] is { } bounds && loop.AtUtc >= bounds.Start && loop.AtUtc <= bounds.End)
                    .Take(2).ToArray();
                if (matches.Length == 1) assigned[matches[0]].AddKickoffOffer(loop);
            }
        }

        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            string? error = null;
            string? archive = null;
            try
            {
                archive = FinalizeJsonlCapture(matchDirectory, assigned[index], segment, restarted, recordErForceRefereeEvents);
                if (archive is not null) archives.Add(Path.GetRelativePath(matchDirectory, archive));
            }
            catch (Exception exception)
            {
                error = exception.Message;
            }
            if (archive is null) unassigned.AddRange(assigned[index].Snapshot().PlacementSends);
            else archivedLoops += assigned[index].KickoffOffers().Count;
            segmentResults.Add(new
            {
                segmentId = Path.GetFileName(segment),
                source = sources[index] is { } source ? Path.GetRelativePath(matchDirectory, source) : null,
                archive = archive is null ? null : Path.GetRelativePath(matchDirectory, archive),
                status = sources[index] is null ? "missing" : archive is null ? "finalization_failed" :
                    sources[index]!.EndsWith(".jsonl", StringComparison.Ordinal) ? "complete" : "incomplete",
                error,
            });
        }

        var status = sources.All(source => source is null) ? "missing" :
            archives.Count == 0 ? "finalization_failed" :
            !restarted && Path.GetFileName(archives[0]) == "match-capture.mcap" ? "complete" : "incomplete";
        File.WriteAllText(Path.Combine(matchDirectory, "windows-match-recording-result.json"),
            JsonSerializer.Serialize(new { status, runId = runtimeRunId ?? Path.GetFileName(matchDirectory), archives,
                interruptionReason = restarted ? "capture_restarted" : null, segments = segmentResults,
                runtimeLoopJoin = runtimeLoopJoin == "verified" && status != "complete" ? "not_archived" : runtimeLoopJoin,
                kickoffOfferIterations = loops.Count, unarchivedKickoffOffers = loops.Count - archivedLoops,
                incompleteKickoffOffers = loops.Count(l => l.Omitted),
                lastObservation = loops.LastOrDefault(l => l.ApiAcquiredAtUtc.HasValue)?.Iteration,
                outcomeArchived = evidence.Outcome is not null && !restarted && archives.Count == 1,
                placementMonitoringStarted = monitoringStarted, unassignedPlacementSends = unassigned }));
        if (status != "complete")
            Console.Error.WriteLine($"Required Windows match recording: {status}.");
        return status == "complete";
    }

    private static string? FindSource(string directory)
    {
        var completed = Path.Combine(directory, "match-capture.jsonl");
        return File.Exists(completed) ? completed : File.Exists(completed + ".partial") ? completed + ".partial" : null;
    }

    private static (DateTimeOffset Start, DateTimeOffset End)? ReadInterval(string? source)
    {
        if (source is null) return null;
        try
        {
            DateTimeOffset? start = null;
            DateTimeOffset end = default;
            var partialTail = source.EndsWith(".partial", StringComparison.Ordinal) && HasUnterminatedTail(source);
            using var rows = File.ReadLines(source).GetEnumerator();
            while (rows.MoveNext())
            {
                if (string.IsNullOrWhiteSpace(rows.Current)) continue;
                JsonDocument document;
                try { document = JsonDocument.Parse(rows.Current); }
                catch (JsonException) when (partialTail && !rows.MoveNext()) { break; }
                using var parsed = document;
                var row = document.RootElement;
                if (start is null)
                {
                    if (row.GetProperty("kind").GetString() != "observer_started") return null;
                    start = end = row.GetProperty("utc").GetDateTimeOffset();
                }
                else if ((row.TryGetProperty("receivedUtc", out var timestamp) || row.TryGetProperty("utc", out timestamp))
                    && timestamp.TryGetDateTimeOffset(out var time) && time > end)
                {
                    end = time;
                }
            }
            return start is { } first ? (first, end) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    internal static string? FinalizeJsonlCapture(
        string matchDirectory, WindowsMatchMcapArchiveEvidence evidence,
        string? segment = null, bool separateSegmentArchive = false, bool recordErForceRefereeEvents = false)
    {
        var directory = segment ?? Path.Combine(matchDirectory, "recording");
        var completedCapture = Path.Combine(directory, "match-capture.jsonl");
        var partialCapture = completedCapture + ".partial";
        var complete = File.Exists(completedCapture);
        var source = complete ? completedCapture : partialCapture;
        if (!File.Exists(source)) return null;

        var output = Path.Combine(separateSegmentArchive ? directory : Path.Combine(matchDirectory, "recording"),
            complete ? "match-capture.mcap" : "match-capture.incomplete.mcap");
        Write(matchDirectory, source, output + ".partial", evidence, incompleteCapture: !complete,
            requireAllFeeds: true, segmentId: segment is null ? null : Path.GetFileName(segment),
            captureRestarted: separateSegmentArchive, recordErForceRefereeEvents: recordErForceRefereeEvents);
        File.Move(output + ".partial", output);
        return output;
    }

    private static Dictionary<string, object> ReadSettings(
        string dir,
        Encoder encoder,
        DateTimeOffset recordedThrough,
        WindowsMatchMcapArchiveEvidence evidence)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        var (monitoringStarted, placementSends) = evidence.Snapshot();
        var simulator = Path.Combine(dir, WindowsMatchVisionSettings.MetadataFileName);
        if (File.Exists(simulator))
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(simulator));
            values["simulator"] = json.RootElement.Clone();
        }
        var gc = Path.Combine(dir, "ssl-game-controller.yaml");
        if (File.Exists(gc))
        {
            var match = Regex.Match(File.ReadAllText(gc),
                @"(?m)^  normal:\s*\r?\n[ \t]+half-duration:[ \t]*([0-9]+)s[ \t]*\r?\n[ \t]+half-time-duration:[ \t]*([0-9]+)s");
            if (match.Success && int.TryParse(match.Groups[1].Value, out var half) && int.TryParse(match.Groups[2].Value, out var pause))
            {
                values["half_seconds"] = half;
                values["halftime_seconds"] = pause;
            }
        }
        var viewer = Path.Combine(dir, "ibis-vision-viewer.json");
        if (File.Exists(viewer))
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(viewer));
            foreach (var (k, output) in new[] { ("autoBallPlacementEnabled", "viewer_auto_placement"),
                ("autoCenterAfterGoalEnabled", "viewer_auto_center") })
                if (json.RootElement.TryGetProperty(k, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    values[output] = flag.GetBoolean();
        }
        if (monitoringStarted || placementSends.Count > 0)
        {
            var sent = false;
            var timed = false;
            foreach (var send in placementSends)
            {
                if (send.Result == "local_send_completed") sent = true;
                if (send.Result == "local_send_completed" && send.SendCompletedAtUtc is { } time)
                {
                    timed = true;
                    encoder.Message(8, time, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        kind = "gc_event", @event = "PLACEMENT_SEND", episode = send.Episode,
                        counter = send.Counter, team = send.Team,
                        designated_xy_m = new[] { send.XMetres, send.YMetres },
                        result = send.Result, send_completed_at_utc = time,
                        sent_bytes = send.SentBytes, docker_exit_code = send.DockerExitCode,
                        effect = "unconfirmed", label = $"Duckの配置送信 #{send.Counter}。適用結果ではありません。"
                    }));
                }
                else
                {
                    encoder.Message(7, recordedThrough, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        kind = send.Result == "local_send_completed" ? "placement_send_time_unknown" : "placement_send_unconfirmed",
                        episode = send.Episode, counter = send.Counter, team = send.Team,
                        designated_xy_m = new[] { send.XMetres, send.YMetres },
                        result = send.Result, send_completed_at_utc = (DateTimeOffset?)null,
                        sent_bytes = send.SentBytes, docker_exit_code = send.DockerExitCode,
                        timestamp_basis = "recording_end_fallback", effect = "unconfirmed",
                        label = send.Result == "local_send_completed"
                            ? "送信完了は報告されていますが、送信時刻は記録されていません。このレコードのMCAP時刻は録画末尾であり、審判への適用結果ではありません。"
                            : "配置送信の結果は確認できません。このレコードのMCAP時刻は録画末尾であり、審判への適用結果ではありません。"
                    }));
                }
            }
            values["duck_placement"] = timed ? "send_observed" : sent ? "send_reported_time_unknown" :
                placementSends.Count == 0 ? "not_observed" : "send_not_confirmed";
        }
        if (values.Count > 0) values["source"] = "同一試走の実効設定とAppHost構造化配置記録";
        return values;
    }

    private static void Text(BinaryWriter b, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        b.Write((uint)bytes.Length);
        b.Write(bytes);
    }
    private static ulong Timestamp(DateTimeOffset utc) => checked((ulong)(utc.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
    private sealed class Encoder(BinaryWriter destination)
    {
        internal void Record(byte op, Action<BinaryWriter> write)
        {
            using var memory = new MemoryStream();
            using var data = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true);
            write(data); data.Flush();
            Prefix(op, (ulong)memory.Length);
            memory.WriteTo(destination.BaseStream);
        }
        private void Prefix(byte op, ulong length){destination.Write(op);destination.Write(length);}
        internal void Message(ushort channel, DateTimeOffset utc, byte[] payload, DateTimeOffset? publishedAtUtc = null)
        {
            Prefix(5, (ulong)payload.Length + 22);
            destination.Write(channel); destination.Write(0u);
            var at = Timestamp(utc);
            destination.Write(at); destination.Write(publishedAtUtc is { } published ? Timestamp(published) : at); destination.Write(payload);
        }
        internal void RuntimeMessage(ushort channel, uint sequence, ulong logTime, ulong publishTime, ReadOnlySpan<byte> payload)
        {
            Prefix(5, (ulong)payload.Length + 22);
            destination.Write(channel); destination.Write(sequence);
            destination.Write(logTime); destination.Write(publishTime); destination.Write(payload);
        }
        internal void Attachment(string name, string type, DateTimeOffset utc, byte[] payload) =>
            Record(9, b =>
            {
                var at = Timestamp(utc);
                b.Write(at); b.Write(0UL); // Original creation time is unknown.
                Text(b, name); Text(b, type);
                b.Write((ulong)payload.Length); b.Write(payload); b.Write(0u);
            });
    }
}

internal sealed record WindowsMatchPlacementSendRecord(
    string Episode,
    uint Counter,
    string Team,
    double XMetres,
    double YMetres,
    string Result,
    DateTimeOffset? SendCompletedAtUtc,
    int? SentBytes,
    int? DockerExitCode)
{
    /// <summary>得点後の中央戻しを判断した時点の STOP です。その他の配置送信では null。</summary>
    internal RefereeCommandSnapshot? GoalStop { get; init; }
}

/// <summary>試合用録画で表示する、初回キックオフの提示待ち一周回の記録です。</summary>
/// <param name="Iteration">待ち始めてから 1 始まりの周回番号。</param>
/// <param name="AtUtc">録画へ記す観測または処理の UTC 時刻。</param>
/// <param name="ApiAcquiredAtUtc">管理 API の状態を取得した UTC 時刻。未取得なら null。</param>
/// <param name="Record">周回に使った値と判定を含む表示用の記録。</param>
/// <param name="Omitted">サイズ上限などにより取得値の詳細を省いたか。</param>
internal sealed record WindowsKickoffOfferRecord(
    long Iteration, DateTimeOffset AtUtc, DateTimeOffset? ApiAcquiredAtUtc, object Record, bool Omitted);
/// <summary>試合進行の終了判定と、その発生時刻です。</summary>
/// <param name="Status">試合の終了結果。</param>
/// <param name="Stage">結果が確定した試合進行の段階。</param>
/// <param name="AtUtc">結果を確定した UTC 時刻。</param>
internal sealed record WindowsMatchOutcome(string Status, string Stage, DateTimeOffset AtUtc);

internal sealed class WindowsMatchMcapArchiveEvidence
{
    private readonly object sync = new();
    private readonly List<WindowsMatchPlacementSendRecord> placementSends = [];
    private bool officialPlacementMonitoringStarted;
    private readonly List<WindowsKickoffOfferRecord> kickoffOffers = [];

    /// <summary>主録画に保存する試合 ID です。指定がなければ試行ディレクトリの名前を使います。</summary>
    internal string? RunId { get; init; }

    /// <summary>得点検証専用の試合結果を録画と照合する。</summary>
    internal bool VerifyScore { get; init; }
    /// <summary>原本と台帳を照合し、完成した主録画へ元の順序で写せる補助診断です。</summary>
    internal IReadOnlyList<VerifiedRuntimeLoopRecord>? VerifiedRuntimeLoops { get; set; }
    /// <summary>主録画にも保存する終了判定です。まだ確定していない場合は null。</summary>
    internal WindowsMatchOutcome? Outcome { get; private set; }

    /// <summary>試合用録画に書く終了判定を記録します。</summary>
    /// <param name="status">試合の終了結果。</param>
    /// <param name="stage">結果が確定した段階。</param>
    /// <param name="atUtc">結果を確定した UTC 時刻。</param>
    internal void RecordOutcome(string status, string stage, DateTimeOffset atUtc) =>
        Outcome = new(status, stage, atUtc);

    /// <summary>初回キックオフの提示を待つ一周回から、録画の表示に使う入力と判定を取り出します。</summary>
    /// <param name="iteration">待ち始めてから 1 始まりの周回番号。</param>
    /// <param name="startedAtUtc">周回を始めた UTC 時刻。</param>
    /// <param name="initial">初回キックオフの予告を確認した審判パケット。</param>
    /// <param name="sample">今回の管理 API の取得結果。未取得なら null。</param>
    /// <param name="readEndedAtUtc">管理 API の読み取りが戻った UTC 時刻。</param>
    /// <param name="readStatus">読み取りで報告された状態。</param>
    /// <param name="decision">この周回で決まった結果。</param>
    /// <param name="firstRejectionReason">提示が成立しなかった最初の条件。</param>
    /// <param name="failureStage">失敗した処理の段階。</param>
    /// <param name="errorType">失敗した場合の例外型名。</param>
    /// <param name="failedAtUtc">失敗を確認した UTC 時刻。</param>
    internal void RecordKickoffOffer(long iteration, DateTimeOffset startedAtUtc, RefereeCommandSnapshot initial,
        GameControllerContinuationStateReadResult? sample, DateTimeOffset? readEndedAtUtc, string? readStatus,
        string? decision, string? firstRejectionReason, string? failureStage, string? errorType, DateTimeOffset? failedAtUtc)
    {
        // 開始待ちの上限は2分、再読取りは250ms間隔。判定に使う値だけを切り出す。
        var state = sample?.State;
        var observedAtUtc = state is null ? null : sample?.AcquiredAtUtc;
        var at = observedAtUtc ?? readEndedAtUtc ?? failedAtUtc ?? startedAtUtc;
        JsonElement? controller = null;
        string? omission = null;
        try
        {
            if (state is not null)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    state.Command, state.Phase, state.Stage, state.NextCommand, state.NextCommandForTeam,
                    continueActions = state.ContinueActions.Select(a => new
                        { a.Type, a.ForTeam, a.State, a.HasContinuationIssues }),
                }, JsonSerializerOptions.Web);
                if (bytes.Length <= 8 * 1024) controller = JsonSerializer.Deserialize<JsonElement>(bytes);
                else omission = "size_limit";
            }
        }
        catch (Exception error)
        {
            omission = error.GetType().Name;
        }
        AddKickoffOffer(new(iteration, at, observedAtUtc, new
        {
            startedAtUtc, apiAcquiredAtUtc = observedAtUtc, readEndedAtUtc, readStatus, decision, firstRejectionReason,
            failureStage, errorType, failedAtUtc, udpNextCommand = initial.NextCommand?.ToString(),
            udpPacketTimestampUs = initial.PacketTimestamp, udpReceivedAtTimestamp = initial.ReceivedAtTimestamp,
            controller, omission,
        }, omission is not null));
    }

    /// <summary>表示用の初回キックオフ待ちの記録を、試合用録画の確定まで保持します。</summary>
    /// <param name="row">追加する一周回分の表示用記録。</param>
    internal void AddKickoffOffer(WindowsKickoffOfferRecord row)
    {
        lock (sync) kickoffOffers.Add(row);
    }

    /// <summary>録画の確定に使うため、保持した初回キックオフ待ちを取り出します。</summary>
    /// <returns>取得時点までに追加した周回記録の複製。</returns>
    internal IReadOnlyList<WindowsKickoffOfferRecord> KickoffOffers()
    {
        lock (sync) return kickoffOffers.ToArray();
    }

    internal void MarkOfficialPlacementMonitoringStarted()
    {
        lock (sync) officialPlacementMonitoringStarted = true;
    }

    internal void RecordPlacementSend(WindowsMatchPlacementSendRecord record)
    {
        lock (sync)
        {
            officialPlacementMonitoringStarted = true;
            placementSends.Add(record);
        }
    }

    internal (bool MonitoringStarted, IReadOnlyList<WindowsMatchPlacementSendRecord> PlacementSends) Snapshot()
    {
        lock (sync) return (officialPlacementMonitoringStarted, placementSends.ToArray());
    }
}
