using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Duck.Testing.RefereeDriver;
using Tracker.RuntimeHost;
using YamlDotNet.RepresentationModel;

namespace Duck.Testing.AppHost;

internal sealed record PostGameClock(string TimeNamespace, long MonotonicNs);
internal sealed record PostGameTeams(string Yellow, string Blue);
internal sealed record PostGameRefereeIdentity(PostGameTeams Teams, string SourceIdentifier, ulong PacketTimestamp);
internal sealed record PostGameRefereeEvidence(PostGameTeams Teams, string SourceIdentifier, ulong KickoffPacketTimestamp,
    ulong PostGamePacketTimestamp, long TerminalObservationSequence, DateTimeOffset VerifiedAtUtc);
internal sealed record PostGameCraneBoundary(PostGameClock Clock, PostGameTeams Teams);
internal sealed record PostGameReceipt(string TimeNamespace, long ReceivedNs, int ParsedUs, int PublishedUs);
internal sealed record PostGameTransportEvidence(
    PostGameRefereeEvidence Referee, DateTimeOffset VisionBoundaryUtc, RuntimeVisionHealthResponse Vision, WindowsMatchTrackerSample TrackerBaseline,
    PostGameClock AfterTracker, PostGameReceipt Crane, PostGameClock AfterCrane, DateTimeOffset SubsequentVisionBoundaryUtc);

/// <summary>終了後の通信だけを観測する。得点差終了の判定や END_GAME の回数はここでは判定しない。</summary>
internal static class PostGameTransport
{
    internal static bool Enabled(bool standardWindowsMatch, string? flag) => standardWindowsMatch && flag == "1";

    internal static PostGameRefereeIdentity? CaptureKickoff(RefereeLifecycleObservation running, string expectedYellowTeam)
    {
        if (running is not
            {
                Udp.Stage: Referee.Types.Stage.NormalFirstHalf,
                ApiSnapshot: { Stage: "NORMAL_FIRST_HALF", Phase: GameControllerMatchPhase.Running },
            } || !IsFreshMatchEvidence(running))
            return null;

        var identity = ReadIdentity(running);
        return identity?.Teams.Yellow == expectedYellowTeam ? identity : null;
    }

    /// <summary>後半の得点準備が確定した STOP から、終了後観測で照合する審判と両チームを確定します。</summary>
    internal static PostGameRefereeIdentity? CapturePreparedScore(RefereeLifecycleObservation scoredStop, string expectedYellowTeam)
    {
        if (scoredStop is not { Udp: { Stage: Referee.Types.Stage.NormalSecondHalf, Command: Referee.Types.Command.Stop, BlueScore: 10, YellowScore: 8 },
                ApiSnapshot: { Stage: "NORMAL_SECOND_HALF", Command: GameControllerCommandKind.Stop, Phase: GameControllerMatchPhase.Stop, BlueScore: 10, YellowScore: 8 } } ||
            !IsFreshMatchEvidence(scoredStop)) return null;
        var identity = ReadIdentity(scoredStop);
        return identity?.Teams.Yellow == expectedYellowTeam ? identity : null;
    }

    internal static PostGameRefereeEvidence RequirePostGame(RefereeMatchTerminationResult result,
        PostGameRefereeIdentity? kickoff, RefereeLifecycleObservation? terminal)
    {
        if (!result.IsSuccess || terminal is not
            {
                Udp.Stage: Referee.Types.Stage.PostGame,
                ApiSnapshot.Stage: "POST_GAME",
                ObservationClock: { } clock,
            } || !ReferenceEquals(result.LastSnapshot, terminal.Udp))
            throw new InvalidDataException("Missing the matched UDP/API observation that confirmed POST_GAME.");
        if (!IsFreshMatchEvidence(terminal))
            throw new InvalidDataException("The confirmed POST_GAME observation is not fresh.");

        var end = ReadIdentity(terminal);
        if (kickoff is null || end is null || end.Teams != kickoff.Teams ||
            end.SourceIdentifier != kickoff.SourceIdentifier || end.PacketTimestamp <= kickoff.PacketTimestamp)
            throw new InvalidDataException("The confirmed POST_GAME does not match the kickoff teams and referee source.");

        return new(end.Teams, end.SourceIdentifier, kickoff.PacketTimestamp, end.PacketTimestamp,
            terminal.RequestSequence, clock.GetUtcNow());
    }

    private static bool IsFreshMatchEvidence(RefereeLifecycleObservation observation) =>
        observation is { ObservationClock: not null, RequiresFreshPacketTimestamp: true } &&
        RefereeDriverFixture.IsFreshLifecycleEvidence(observation);

    private static PostGameRefereeIdentity? ReadIdentity(RefereeLifecycleObservation observation)
    {
        var udp = observation.Udp;
        var blue = udp.BlueTeamName;
        var source = udp.SourceIdentifier;
        if (!udp.HasBlueTeamInfo || !udp.HasYellowTeamInfo ||
            string.IsNullOrWhiteSpace(udp.YellowTeamName) || string.IsNullOrWhiteSpace(blue) ||
            string.IsNullOrWhiteSpace(source) || blue == udp.YellowTeamName ||
            udp.PacketTimestamp is not { } timestamp || timestamp == 0 ||
            observation.ApiSnapshot is not { } api || api.YellowTeamName != udp.YellowTeamName || api.BlueTeamName != blue)
            return null;

        return new(new(udp.YellowTeamName, blue), source, timestamp);
    }

    // Windows の時刻どうしだけを比較する。Linux で記録する Crane の時刻とは引き算しない。
    internal static bool IsNewVision(RuntimeVisionHealthResponse sample, DateTimeOffset boundary, DateTimeOffset now)
    {
        var output = sample.TrackerOutput;
        var received = output?.TrackingWorld == "ErForce" ? output.LastAcceptedDetectionReceivedAt : output?.LastFrameReceivedAt;
        return sample.Diagnostics.LastReceivedAt > boundary && sample.Diagnostics.LastReceivedAt <= now &&
            received > boundary && received <= now && output?.LastPublishedAt > boundary && output.LastPublishedAt <= now;
    }

    internal static void RequireAdvance(RuntimeVisionHealthResponse vision, WindowsMatchTrackerSample previous,
        WindowsMatchTrackerSample current)
    {
        if (previous is not { SourceName: "ibis", Uuid: "ibis", Timestamp: > 0 } ||
            current is not { SourceName: "ibis", Uuid: "ibis" } ||
            !double.IsFinite(current.Timestamp) || current.Timestamp <= previous.Timestamp ||
            current.FrameNumber <= previous.FrameNumber ||
            vision.TrackerOutput?.LatestPublishedFrameNumber is not { } sent || previous.FrameNumber < sent)
            throw new InvalidDataException("No advancing ibis frames after the post-game Vision observation.");
    }

    // Docker Desktop ではネットワークを共有していても各コンテナの時計が同じとは限らない。
    // Crane の受信前後を同じコンテナの CLOCK_MONOTONIC で挟む。時計を読めなければ代用しない。
    internal static async Task<PostGameClock> ReadCraneClockAsync(
        Func<CancellationToken, string[], Task<string>> compose, CancellationToken token)
    {
        const string probe = """printf "%s %.0f\n", readlink("/proc/self/ns/time"), clock_gettime(CLOCK_MONOTONIC) * 1e9""";
        return ParseClock(await compose(token, ["exec", "-T", "crane", "/usr/bin/perl",
            "-MTime::HiRes=clock_gettime,CLOCK_MONOTONIC", "-e", probe]));
    }

    internal static PostGameClock ParseClock(string output)
    {
        var fields = output.Trim().Split(' ');
        if (fields.Length != 2 || !Regex.IsMatch(fields[0], @"\Atime:\[[1-9][0-9]*\]\z") ||
            !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ns) || ns <= 0)
            throw new InvalidDataException("Missing Linux monotonic clock or time namespace.");
        return new(fields[0], ns);
    }

    // Crane は最初のチェックポイントに UDP 受信の絶対時刻を置く。古い入力の遅い公開を数えない。
    internal static PostGameReceipt? ReadReceipt(string output, PostGameCraneBoundary boundary)
    {
        var newline = output.IndexOf('\n');
        var timeNamespace = newline < 0 ? null : output[..newline].TrimEnd('\r');
        if (timeNamespace is null || timeNamespace != boundary.Clock.TimeNamespace)
            throw new InvalidDataException("The Crane observation does not match the verified Crane time namespace.");
        var message = output[(newline + 1)..].TrimEnd();
        if (message.EndsWith("\n---", StringComparison.Ordinal))
            message = message[..^3];
        var stream = new YamlStream();
        stream.Load(new StringReader(message));
        if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root ||
            !MatchesCraneTeams(root, boundary.Teams) ||
            Get(root, "ball_info") is not YamlMappingNode ball || Scalar(ball, "tracker_detected") != "true" ||
            !(HasRobot(root, "robot_info_ours") || HasRobot(root, "robot_info_theirs")) ||
            Get(root, "delay_checkpoints") is not YamlMappingNode delay ||
            !long.TryParse(Scalar(delay, "reference_timestamp_ns"), NumberStyles.None, CultureInfo.InvariantCulture, out var ns) ||
            ns <= boundary.Clock.MonotonicNs || Get(delay, "checkpoints") is not YamlSequenceNode points)
            return null;

        int? parsed = null, published = null;
        for (var index = 0; index < points.Children.Count; index++)
        {
            if (points[index] is not YamlMappingNode point || Scalar(point, "name") is not { } name ||
                !int.TryParse(Scalar(point, "relative_time_us"), NumberStyles.None, CultureInfo.InvariantCulture, out var us))
                return null;
            if (index == 0 && name != "tracker_udp_received")
                return null;
            switch (name)
            {
                case "tracker_udp_received" when index != 0 || us != 0:
                    return null;
                case "tracker_parsed":
                    if (parsed is not null) return null;
                    parsed = us;
                    break;
                case "world_model_published":
                    if (published is not null || parsed is null || us < parsed) return null;
                    published = us;
                    break;
            }
        }
        return parsed.HasValue && published.HasValue ? new(timeNamespace, ns, parsed.Value, published.Value) : null;
    }

    internal static PostGameTransportEvidence Confirm(PostGameRefereeEvidence referee, DateTimeOffset first,
        RuntimeVisionHealthResponse vision, WindowsMatchTrackerSample trackerBaseline, WindowsMatchTrackerSample finalTracker,
        PostGameClock lower,
        PostGameReceipt receipt, PostGameClock upper, DateTimeOffset last, RuntimeVisionHealthResponse visionAfter)
    {
        RequireAdvance(vision, trackerBaseline, finalTracker);
        // 周期配信でも、観測確定番号ではなく送信成功した公式パケットの連番と比較する。
        if (visionAfter.TrackerOutput?.LatestPublishedFrameNumber is not { } latest || finalTracker.FrameNumber > latest)
            throw new InvalidDataException("The latest RuntimeHost frame does not cover the observed ibis frames.");

        if (lower.TimeNamespace != receipt.TimeNamespace || receipt.TimeNamespace != upper.TimeNamespace ||
            receipt.ReceivedNs <= lower.MonotonicNs ||
            receipt.ReceivedNs > upper.MonotonicNs || receipt.PublishedUs > (upper.MonotonicNs - receipt.ReceivedNs) / 1_000 ||
            last <= first)
            throw new InvalidDataException("Crane checkpoints fall outside the observed post-game interval.");
        return new(referee, first, vision, trackerBaseline, lower, receipt, upper, last);
    }

    internal static string WithEvidence(string result, PostGameTransportEvidence? evidence, JsonSerializerOptions options,
        IReadOnlyList<WindowsMatchGuardedSend>? guardedSends = null)
    {
        if (evidence is null && guardedSends is null) return result;
        var document = JsonNode.Parse(result)!.AsObject();
        if (evidence is not null)
            document["postGameTransportEvidence"] = JsonSerializer.SerializeToNode(evidence, options);
        if (guardedSends is not null)
            document["guardedSends"] = JsonSerializer.SerializeToNode(guardedSends, options);
        return document.ToJsonString(options);
    }

    private static bool MatchesCraneTeams(YamlMappingNode root, PostGameTeams teams) =>
        Scalar(root, "is_yellow") == "true" &&
        Get(root, "play_situation") is YamlMappingNode situation &&
        Get(situation, "referee_raw") is YamlMappingNode referee &&
        Get(referee, "yellow") is YamlMappingNode yellow && Scalar(yellow, "name") == teams.Yellow &&
        Get(referee, "blue") is YamlMappingNode blue && Scalar(blue, "name") == teams.Blue;

    private static YamlNode? Get(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
    private static string? Scalar(YamlMappingNode node, string key) => (Get(node, key) as YamlScalarNode)?.Value;
    private static bool HasRobot(YamlMappingNode root, string key) => Get(root, key) is YamlSequenceNode list &&
        list.Children.OfType<YamlMappingNode>().Any(robot => Scalar(robot, "available_tracker") == "true");
}
