using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Duck.Testing.RefereeDriver;
using Tracker.RuntimeHost;
using YamlDotNet.RepresentationModel;

namespace Duck.Testing.AppHost;

/// <summary>Crane の時刻名前空間と、その中で取得した単調時刻です。</summary>
/// <param name="TimeNamespace">Linux の時刻名前空間。</param>
/// <param name="MonotonicNs">単調時計のナノ秒値。</param>
internal sealed record PostGameClock(string TimeNamespace, long MonotonicNs);
/// <summary>試合中と終了後で照合する両チームの名前です。</summary>
/// <param name="Yellow">黄色チーム名。</param>
/// <param name="Blue">青色チーム名。</param>
internal sealed record PostGameTeams(string Yellow, string Blue);
/// <summary>開始時または得点準備時に観測した照合基準です。</summary>
/// <param name="Teams">両チーム名。</param>
/// <param name="SourceIdentifier">審判 UDP の送信元識別子。</param>
/// <param name="PacketTimestamp">基準となる審判パケットの時刻。</param>
internal sealed record PostGameRefereeIdentity(PostGameTeams Teams, string SourceIdentifier, ulong PacketTimestamp);
/// <summary>同じ審判とチームによる新しい POST_GAME が確認できた証拠です。</summary>
/// <param name="Teams">確認した両チーム名。</param>
/// <param name="SourceIdentifier">確認した審判送信元。</param>
/// <param name="KickoffPacketTimestamp">開始時または得点確定 STOP の基準パケット時刻。</param>
/// <param name="PostGamePacketTimestamp">終了を確認した審判パケットの時刻。</param>
/// <param name="TerminalObservationSequence">終了を確認した観測の要求番号。</param>
/// <param name="VerifiedAtUtc">審判観測を照合した UTC 時刻。</param>
internal sealed record PostGameRefereeEvidence(PostGameTeams Teams, string SourceIdentifier, ulong KickoffPacketTimestamp,
    ulong PostGamePacketTimestamp, long TerminalObservationSequence, DateTimeOffset VerifiedAtUtc);
/// <summary>Crane の終了後受信を照合する時計とチームの境界です。</summary>
/// <param name="Clock">受信観測開始前の Crane 単調時計。</param>
/// <param name="Teams">審判と照合済みの両チーム名。</param>
internal sealed record PostGameCraneBoundary(PostGameClock Clock, PostGameTeams Teams);
/// <summary>Crane における新しい受信、解析、公開の証跡です。</summary>
/// <param name="TimeNamespace">受信と時刻観測が共有する名前空間。</param>
/// <param name="ReceivedNs">受信時の単調時計ナノ秒値。</param>
/// <param name="ParsedUs">受信から解析までのマイクロ秒。</param>
/// <param name="PublishedUs">受信から公開までのマイクロ秒。</param>
internal sealed record PostGameReceipt(string TimeNamespace, long ReceivedNs, int ParsedUs, int PublishedUs);
/// <summary>審判の終了と、その後の Vision・ibis Tracker・Crane 通信を順に確認した証拠です。</summary>
/// <param name="Referee">審判の終了証拠。</param>
/// <param name="VisionBoundaryUtc">最初の Vision 観測の開始時刻。</param>
/// <param name="Vision">新しい Vision と Tracker 配信の診断。</param>
/// <param name="TrackerBaseline">最初に受信した ibis の公式パケット。</param>
/// <param name="AfterTracker">Tracker 観測後の Crane 時計。</param>
/// <param name="Crane">Crane の受信・解析・公開の証跡。</param>
/// <param name="AfterCrane">Crane 観測後の同じ単調時計。</param>
/// <param name="SubsequentVisionBoundaryUtc">後続 Vision 観測の開始時刻。</param>
internal sealed record PostGameTransportEvidence(
    PostGameRefereeEvidence Referee, DateTimeOffset VisionBoundaryUtc, RuntimeVisionHealthResponse Vision, WindowsMatchTrackerSample TrackerBaseline,
    PostGameClock AfterTracker, PostGameReceipt Crane, PostGameClock AfterCrane, DateTimeOffset SubsequentVisionBoundaryUtc);

/// <summary>終了後の通信だけを観測する。得点差終了の判定や END_GAME の回数はここでは判定しない。</summary>
internal static class PostGameTransport
{
    /// <summary>標準 Windows 試合で明示的に選択された追加検証だけを有効にします。</summary>
    internal static bool Enabled(bool standardWindowsMatch, string? flag) => standardWindowsMatch && flag == "1";

    /// <summary>新しい前半開始の UDP と審判 API を照合し、終了後の基準を取得します。</summary>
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

    /// <summary>確定した終了結果と同じ新しい POST_GAME の観測から、両チームと審判送信元を照合します。</summary>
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

    /// <summary>観測時計を備え、パケット時刻の鮮度を検証した審判観測か判定します。</summary>
    private static bool IsFreshMatchEvidence(RefereeLifecycleObservation observation) =>
        observation is { ObservationClock: not null, RequiresFreshPacketTimestamp: true } &&
        RefereeDriverFixture.IsFreshLifecycleEvidence(observation);

    /// <summary>UDP と管理 API で一致するチーム名および UDP の送信元とパケット時刻を取得します。</summary>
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

    /// <summary>Windows の観測区間内で、新しい Vision・受理 Detection・公式 UDP 送信成功を確認します。</summary>
    /// <remarks>Linux の Crane 時計との時刻差には使用しません。</remarks>
    internal static bool IsNewVision(RuntimeVisionHealthResponse sample, DateTimeOffset boundary, DateTimeOffset now)
    {
        var output = sample.TrackerOutput;
        var received = output?.TrackingWorld == "ErForce" ? output.LastAcceptedDetectionReceivedAt : output?.LastFrameReceivedAt;
        return sample.Diagnostics.LastReceivedAt > boundary && sample.Diagnostics.LastReceivedAt <= now &&
            received > boundary && received <= now && output?.LastPublishedAt > boundary && output.LastPublishedAt <= now;
    }

    /// <summary>同じ ibis 配信元から受け取った二つの公式パケットの番号と時刻が前進したことを確認します。</summary>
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

    /// <summary>Crane コンテナ内で時刻名前空間と CLOCK_MONOTONIC を同時に取得します。</summary>
    /// <remarks>受信観測の前後を同じ時計で挟むため、別コンテナの時計は代用しません。</remarks>
    internal static async Task<PostGameClock> ReadCraneClockAsync(
        Func<CancellationToken, string[], Task<string>> compose, CancellationToken token)
    {
        const string probe = """printf "%s %.0f\n", readlink("/proc/self/ns/time"), clock_gettime(CLOCK_MONOTONIC) * 1e9""";
        return ParseClock(await compose(token, ["exec", "-T", "crane", "/usr/bin/perl",
            "-MTime::HiRes=clock_gettime,CLOCK_MONOTONIC", "-e", probe]));
    }

    /// <summary>時刻名前空間と正の単調時刻を形式ごとに検証して読み取ります。</summary>
    internal static PostGameClock ParseClock(string output)
    {
        var fields = output.Trim().Split(' ');
        if (fields.Length != 2 || !Regex.IsMatch(fields[0], @"\Atime:\[[1-9][0-9]*\]\z") ||
            !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ns) || ns <= 0)
            throw new InvalidDataException("Missing Linux monotonic clock or time namespace.");
        return new(fields[0], ns);
    }

    /// <summary>同じ時刻名前空間と両チームで、境界後の UDP 受信から解析・公開までを確認します。</summary>
    /// <remarks>最初のチェックポイントで受信時刻を照合するため、古い入力の遅い公開は対象外です。</remarks>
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

    /// <summary>Tracker の送信成功番号と Crane の受信区間、および後続 Vision が前進した境界を照合して証拠を確定します。</summary>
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

    /// <summary>試合結果 JSON に取得済みの終了後通信と再照合付き送信の証拠を追加します。</summary>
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

    /// <summary>Crane が黄色側として、照合済みの両チームの審判状態を保持しているか判定します。</summary>
    private static bool MatchesCraneTeams(YamlMappingNode root, PostGameTeams teams) =>
        Scalar(root, "is_yellow") == "true" &&
        Get(root, "play_situation") is YamlMappingNode situation &&
        Get(situation, "referee_raw") is YamlMappingNode referee &&
        Get(referee, "yellow") is YamlMappingNode yellow && Scalar(yellow, "name") == teams.Yellow &&
        Get(referee, "blue") is YamlMappingNode blue && Scalar(blue, "name") == teams.Blue;

    /// <summary>YAML のマッピングから指定キーの要素を取得します。</summary>
    private static YamlNode? Get(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
    /// <summary>指定キーの YAML スカラー値を取得します。</summary>
    private static string? Scalar(YamlMappingNode node, string key) => (Get(node, key) as YamlScalarNode)?.Value;
    /// <summary>指定したロボット一覧に使用可能な Tracker 観測があるか判定します。</summary>
    private static bool HasRobot(YamlMappingNode root, string key) => Get(root, key) is YamlSequenceNode list &&
        list.Children.OfType<YamlMappingNode>().Any(robot => Scalar(robot, "available_tracker") == "true");
}
