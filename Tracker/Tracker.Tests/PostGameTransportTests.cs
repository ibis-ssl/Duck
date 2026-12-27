using System.Text.Json;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>試合後の観測が、終了前のデータや別の時計を根拠にしないことを確認する。</summary>
public sealed class PostGameTransportTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly PostGameClock Lower = new("time:[123]", 1_000_000);
    private static readonly PostGameTeams Teams = new("ibis", "TIGERs");
    private static readonly PostGameCraneBoundary Boundary = new(Lower, Teams);
    private static readonly WindowsMatchTrackerSample Ibis = new("ibis", "ibis", 42, 5);
    private static readonly WindowsMatchTrackerSample Next = new("ibis", "ibis", 43, 6);
    private const string Sample = """
        time:[123]
        is_yellow: true
        play_situation:
          referee_raw:
            yellow:
              name: ibis
            blue:
              name: TIGERs
        ball_info:
          tracker_detected: true
        robot_info_ours: []
        robot_info_theirs:
        - id: 6
          available_tracker: true
        delay_checkpoints:
          reference_timestamp_ns: 1000001
          checkpoints:
          - name: tracker_udp_received
            relative_time_us: 0
            value: ''
          - name: tracker_parsed
            relative_time_us: 2
            value: ''
          - name: post_processed
            relative_time_us: 4
            value: ''
          - name: world_model_published
            relative_time_us: 5
            value: ''
        ---
        """;

    /// <summary>準備済みの後半 STOP と終了後の観測を、キックオフと取り違えず同じ審判・チームで照合します。</summary>
    [Fact]
    public void PreparedScoreAnchorsTheSameRefereeAndTeamsWithoutAKickoff()
    {
        var start = Match(false);
        var scored = start with { Udp = start.Udp with { Stage = Referee.Types.Stage.NormalSecondHalf, Command = Referee.Types.Command.Stop, BlueScore = 10, YellowScore = 8 },
            ApiSnapshot = start.ApiSnapshot! with { Stage = "NORMAL_SECOND_HALF", Phase = GameControllerMatchPhase.Stop, Command = GameControllerCommandKind.Stop, BlueScore = 10, YellowScore = 8 } };
        var anchor = PostGameTransport.CapturePreparedScore(scored, Teams.Yellow);
        Assert.NotNull(anchor);
        var end = Match(true);
        Assert.Equal(Teams, PostGameTransport.RequirePostGame(Termination(end), anchor, end).Teams);
        Assert.Null(PostGameTransport.CapturePreparedScore(scored with { Udp = scored.Udp with { YellowScore = 9 } }, Teams.Yellow));
        Assert.Null(PostGameTransport.CapturePreparedScore(scored, "other"));
        Assert.Null(PostGameTransport.CapturePreparedScore(start, Teams.Yellow));
    }

    /// <summary>標準 Windows 試合で明示的に指定したときだけ、追加観測を行う。</summary>
    [Theory]
    [InlineData(true, null, false)]
    [InlineData(true, "true", false)]
    [InlineData(true, "0", false)]
    [InlineData(false, "1", false)]
    [InlineData(true, "1", true)]
    public void ExplicitWindowsOptInOnly(bool standard, string? flag, bool expected) =>
        Assert.Equal(expected, PostGameTransport.Enabled(standard, flag));

    /// <summary>確定した終了結果と対になった UDP/API だけで、終了後通信の観測を許可する。</summary>
    [Fact]
    public void RequiresTheMatchedPostGameResult()
    {
        var kickoff = PostGameTransport.CaptureKickoff(Match(isPostGame: false), Teams.Yellow);
        Assert.NotNull(kickoff);
        var terminal = Match(isPostGame: true);
        var result = Termination(terminal);
        var evidence = PostGameTransport.RequirePostGame(result, kickoff, terminal);
        Assert.Equal(Teams, evidence.Teams);
        Assert.Equal("gc", evidence.SourceIdentifier);
        Assert.Equal(terminal.Udp.PacketTimestamp, evidence.PostGamePacketTimestamp);
        Assert.Equal(terminal.RequestSequence, evidence.TerminalObservationSequence);

        Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(
            result with { Kind = RefereeMatchTerminationKind.MaximumTimeReached }, kickoff, terminal));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(
            result with { LastSnapshot = terminal.Udp with { } }, kickoff, terminal));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(result, null, terminal));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(result, kickoff, null));
        Assert.Null(PostGameTransport.CaptureKickoff(Match(isPostGame: false), "other"));
    }

    /// <summary>終了側だけ変わった青チーム、審判送信元、古い・未来のパケットを採用しない。</summary>
    [Theory]
    [InlineData("TIGERs", "TIGERs", "gc", -10, true)]
    [InlineData("Other", "TIGERs", "gc", -10, false)]
    [InlineData("TIGERs", "Other", "gc", -10, false)]
    [InlineData("Other", "Other", "gc", -10, false)]
    [InlineData("TIGERs", "TIGERs", "unknown", -10, false)]
    [InlineData("TIGERs", "TIGERs", "gc", -5_500, false)]
    [InlineData("TIGERs", "TIGERs", "gc", 50_000, false)]
    public void ChecksCurrentTeamsAndSignedPacketAtPostGame(string udpBlue, string apiBlue, string source,
        int packetOffsetMs, bool accepted)
    {
        var kickoff = PostGameTransport.CaptureKickoff(Match(isPostGame: false), Teams.Yellow);
        var terminal = Match(isPostGame: true, udpBlue, apiBlue, source, packetOffsetMs);
        var result = Termination(terminal);
        if (accepted)
            Assert.Equal(Teams, PostGameTransport.RequirePostGame(result, kickoff, terminal).Teams);
        else
            Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(result, kickoff, terminal));
    }

    /// <summary>時刻や両チーム名を採取できなければ、正常な終了結果でも通信の根拠にしない。</summary>
    [Fact]
    public void NeitherKickoffNorTerminalCanUseIncompleteMatchEvidence()
    {
        var start = Match(isPostGame: false);
        var kickoff = PostGameTransport.CaptureKickoff(start, Teams.Yellow);
        Assert.Null(PostGameTransport.CaptureKickoff(start with { ObservationClock = null }, Teams.Yellow));
        Assert.Null(PostGameTransport.CaptureKickoff(start with { Udp = start.Udp with { SourceIdentifier = null } }, Teams.Yellow));
        var end = Match(isPostGame: true);
        foreach (var invalid in new[]
        {
            end with { ApiSnapshot = null },
            end with { RequiresFreshPacketTimestamp = false },
            end with { UdpReceivedAtTimestamp = null },
            end with { ApiMatchStateParsedAtTimestamp = null },
            end with { Udp = end.Udp with { PacketTimestamp = null } },
            end with { Udp = end.Udp with { HasYellowTeamInfo = false } },
            end with { Udp = end.Udp with { HasBlueTeamInfo = false } },
            end with { Udp = end.Udp with { BlueTeamName = "" } },
            end with { Udp = end.Udp with { SourceIdentifier = "" } },
        })
            Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(Termination(invalid), kickoff, invalid));
    }

    /// <summary>Vision と Tracker の両方が観測開始より後、かつ読み取り時刻以前に進む必要がある。</summary>
    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(0, 1, false)]
    [InlineData(1, 0, false)]
    [InlineData(-1, 1, false)]
    [InlineData(3, 1, false)]
    [InlineData(1, 3, false)]
    public void WindowsClockBoundaries(int vision, int tracker, bool expected) =>
        Assert.Equal(expected, PostGameTransport.IsNewVision(Health(vision, tracker), Start, Start.AddSeconds(2)));

    /// <summary>他の送信元、再送、古いフレーム、数値でない時刻では新着の証明にならない。</summary>
    [Fact]
    public void BothIbisSamplesMustAdvance()
    {
        var next = Ibis with { FrameNumber = 43, Timestamp = 6 };
        PostGameTransport.RequireAdvance(Health(), Ibis, next);
        foreach (var invalid in new[]
        {
            next with { SourceName = "foreign" }, next with { Uuid = "other" }, next with { FrameNumber = 42 },
            next with { Timestamp = 5 }, next with { Timestamp = double.NaN }, next with { Timestamp = double.PositiveInfinity },
        })
            Assert.Throws<InvalidDataException>(() => PostGameTransport.RequireAdvance(Health(), Ibis, invalid));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.RequireAdvance(Health(), Ibis with { Timestamp = double.NaN }, next));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.RequireAdvance(Health(frame: 43), Ibis,
            next with { FrameNumber = 44 }));
    }

    /// <summary>周期配信の観測確定番号と公式パケット番号が別系列でも、新しい送信だけを照合する。</summary>
    [Fact]
    public void PeriodicPublicationUsesOnlySuccessfulWireSequence()
    {
        var first = Health(frame: 6200, published: 3304);
        var after = Health(vision: 5, tracker: 5, frame: 6523, published: 3609);
        var baseline = Ibis with { FrameNumber = 3305 };
        var final = Next with { FrameNumber = 3306 };
        var receipt = Assert.IsType<PostGameReceipt>(PostGameTransport.ReadReceipt(Sample, Boundary));
        var upper = Lower with { MonotonicNs = 3_000_000 };
        PostGameTransportEvidence Confirm(RuntimeVisionHealthResponse start, RuntimeVisionHealthResponse end,
            WindowsMatchTrackerSample a, WindowsMatchTrackerSample b) =>
            PostGameTransport.Confirm(VerifiedReferee(), Start, start, a, b, Lower, receipt, upper, Start.AddSeconds(4), end);

        Assert.Equal(3305u, Confirm(first, after, baseline, final).TrackerBaseline.FrameNumber);
        Assert.Throws<InvalidDataException>(() => Confirm(first, after, baseline with { FrameNumber = 3303 }, final));
        Assert.Throws<InvalidDataException>(() => Confirm(first, after, baseline, final with { FrameNumber = 360_000 }));
        Assert.Throws<InvalidDataException>(() => Confirm(first, after, baseline, final with { FrameNumber = 3305 }));
        Assert.Throws<InvalidDataException>(() => Confirm(first with { TrackerOutput = first.TrackerOutput! with { LatestPublishedFrameNumber = null } }, after, baseline, final));
        Assert.Throws<InvalidDataException>(() => Confirm(first, after with { TrackerOutput = after.TrackerOutput! with { LatestPublishedFrameNumber = null } }, baseline, final));
    }

    /// <summary>生 Vision、観測確定時刻、送信成功時刻のいずれかが古い場合は終了後の新着に数えない。</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(3, false)]
    public void PublishSuccessMustAlsoBeWithinWindowsBoundary(int seconds, bool accepted)
    {
        var health = Health();
        Assert.Equal(accepted, PostGameTransport.IsNewVision(health with
        {
            TrackerOutput = health.TrackerOutput! with { LastPublishedAt = Start.AddSeconds(seconds) },
        }, Start, Start.AddSeconds(2)));
        Assert.False(PostGameTransport.IsNewVision(health with
        {
            TrackerOutput = health.TrackerOutput! with { LastPublishedAt = null },
        }, Start, Start.AddSeconds(2)));
    }

    /// <summary>中継の時計が異なる場合でも、受信前後の境界と世界モデルは Crane の時計だけで照合する。</summary>
    [Fact]
    public async Task BothClockBoundsBelongToCrane()
    {
        var readings = new Queue<string>(["time:[123] 1000000\n", "time:[123] 1005001\n"]);
        Task<string> Compose(CancellationToken _, string[] args)
        {
            Assert.Equal(["exec", "-T", "crane"], args[..3]);
            Assert.Contains("CLOCK_MONOTONIC", args[^1]);
            return Task.FromResult(readings.Dequeue());
        }

        var lower = await PostGameTransport.ReadCraneClockAsync(Compose, CancellationToken.None);
        var receipt = Assert.IsType<PostGameReceipt>(PostGameTransport.ReadReceipt(Sample, new(lower, Teams)));
        var upper = await PostGameTransport.ReadCraneClockAsync(Compose, CancellationToken.None);
        var evidence = PostGameTransport.Confirm(VerifiedReferee(), Start, Health(), Ibis, Next, lower, receipt,
            upper, Start.AddSeconds(4), Health(vision: 5, tracker: 5, frame: 100));
        Assert.Equal(Lower, evidence.AfterTracker);
        Assert.Equal(1_005_001, evidence.AfterCrane.MonotonicNs);
    }

    /// <summary>時計が不明なときは UTC やネットワーク名前空間で代用しない。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("1000000")]
    [InlineData("net:[123] 1000000")]
    [InlineData("time:[123] 0")]
    [InlineData("time:[123] -1")]
    [InlineData("time:[123] 1.5")]
    [InlineData("time:[123] 1000000 extra")]
    public void MissingClockIsNotEvidence(string clock) =>
        Assert.Throws<InvalidDataException>(() => PostGameTransport.ParseClock(clock));

    /// <summary>同じ名前空間上で受信、解析、公開の順に並んだ一つの世界モデルのみを採用する。</summary>
    [Fact]
    public void UsesOneWorldModelInTheSameTimeNamespace()
    {
        Assert.Equal(new PostGameReceipt("time:[123]", 1_000_001, 2, 5),
            PostGameTransport.ReadReceipt(Sample.Replace("\n", "\r\n"), Boundary));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.ReadReceipt(Sample, Boundary with { Clock = Lower with { TimeNamespace = "time:[124]" } }));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.ReadReceipt(Sample["time:[123]\n".Length..], Boundary));
        Assert.Null(PostGameTransport.ReadReceipt(Sample + "\n" + Sample["time:[123]\n".Length..], Boundary));
    }

    /// <summary>同じ時計と新しい受信でも、今の試合と矛盾する Crane の色やチームを採用しない。</summary>
    [Theory]
    [InlineData("is_yellow: true", "is_yellow: false")]
    [InlineData("is_yellow: true", "color_missing: true")]
    [InlineData("name: ibis", "name: unrelated-club")]
    [InlineData("name: TIGERs", "name: ibis")]
    [InlineData("name: TIGERs", "name: ''")]
    [InlineData("referee_raw:", "referee_missing:")]
    public void RejectsWrongOrMissingMatchIdentity(string from, string to) =>
        Assert.Null(PostGameTransport.ReadReceipt(Sample.Replace(from, to), Boundary));

    /// <summary>同じ ibis 名でも、RuntimeHost の観測区間に入らないフレームは終了後の証拠にしない。</summary>
    [Theory]
    [InlineData(42u, 43u, 100u, true)]
    [InlineData(41u, 43u, 43u, true)]
    [InlineData(5_000_000u, 5_000_001u, 100u, false)]
    [InlineData(42u, 101u, 100u, false)]
    [InlineData(42u, 43u, null, false)]
    [InlineData(40u, 43u, 100u, false)]
    [InlineData(42u, 42u, 100u, false)]
    public async Task ObservedTrackerFramesMustBeInsideRuntimeInterval(uint firstFrame, uint finalFrame,
        uint? latestFrame, bool accepted)
    {
        static string Packet(uint frame, double timestamp) => Convert.ToBase64String(new TrackerWrapperPacket
        {
            SourceName = "ibis", Uuid = "ibis", TrackedFrame = new TrackedFrame { FrameNumber = frame, Timestamp = timestamp },
        }.ToByteArray());

        var packets = new Queue<string>([Packet(firstFrame, 5), Packet(finalFrame, 6)]);
        var udp = new ComposeMatchUdp((_, _) => Task.FromResult(packets.Dequeue()));
        var baseline = await WindowsDevelopmentMatch.ReadLinuxTrackerAsync(udp, CancellationToken.None);
        var final = await WindowsDevelopmentMatch.ReadLinuxTrackerAsync(udp, CancellationToken.None);
        var receipt = Assert.IsType<PostGameReceipt>(PostGameTransport.ReadReceipt(Sample, Boundary));
        var after = latestFrame is { } number
            ? Health(vision: 5, tracker: 5, frame: number)
            : Health(vision: 5, tracker: 5) with { TrackerOutput = null };
        var upper = Lower with { MonotonicNs = 3_000_000 };
        PostGameTransportEvidence Confirm() =>
            PostGameTransport.Confirm(VerifiedReferee(), Start, Health(), baseline, final, Lower, receipt, upper, Start.AddSeconds(4), after);

        if (accepted)
            Assert.Equal(firstFrame, Confirm().TrackerBaseline.FrameNumber);
        else
            Assert.Throws<InvalidDataException>(() => Confirm());
    }

    /// <summary>古い受信からの遅い公開、処理の欠落、重複や逆転を合格にしない。</summary>
    [Theory]
    [InlineData("1000001", "1000000")]
    [InlineData("1000001", "999999")]
    [InlineData("tracker_detected: true", "tracker_detected: false")]
    [InlineData("available_tracker: true", "available_tracker: false")]
    [InlineData("tracker_udp_received", "vision_packet_received")]
    [InlineData("relative_time_us: 0", "relative_time_us: 1")]
    [InlineData("tracker_parsed", "not_parsed")]
    [InlineData("relative_time_us: 2", "relative_time_us: -2")]
    [InlineData("world_model_published", "not_published")]
    [InlineData("relative_time_us: 5", "relative_time_us: 1")]
    [InlineData("post_processed", "tracker_parsed")]
    [InlineData("post_processed", "tracker_udp_received")]
    [InlineData("post_processed", "world_model_published")]
    public void RejectsOldOrIncompleteEvidence(string from, string to) =>
        Assert.Null(PostGameTransport.ReadReceipt(Sample.Replace(from, to), Boundary));

    /// <summary>公開時刻が観測区間を超える、または途中で時計が変わると記録を確定しない。</summary>
    [Fact]
    public void RequiresTheSameClockUntilPublication()
    {
        var receipt = Assert.IsType<PostGameReceipt>(PostGameTransport.ReadReceipt(Sample, Boundary));
        var upper = Lower with { MonotonicNs = 1_005_001 };
        PostGameTransportEvidence Confirm(PostGameClock end) =>
            PostGameTransport.Confirm(VerifiedReferee(), Start, Health(), Ibis, Next, Lower, receipt, end, Start.AddSeconds(4),
                Health(vision: 5, tracker: 5, frame: 100));
        Assert.Throws<InvalidDataException>(() => Confirm(upper with { MonotonicNs = 1_005_000 }));
        Assert.Throws<InvalidDataException>(() => Confirm(upper with { TimeNamespace = "time:[999]" }));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        const string ordinary = "{\"runId\":\"abc\", \"termination\":{\"cause\":1}}";
        Assert.Equal(ordinary, PostGameTransport.WithEvidence(ordinary, null, options));
        using var json = JsonDocument.Parse(PostGameTransport.WithEvidence(ordinary, Confirm(upper), options,
            [new("END_GAME", "send_completed_locally", Start)]));
        var send = Assert.Single(json.RootElement.GetProperty("guardedSends").EnumerateArray());
        Assert.Equal("END_GAME", send.GetProperty("commandName").GetString());
        Assert.Equal("abc", json.RootElement.GetProperty("runId").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("termination").GetProperty("cause").GetInt32());
        var referee = json.RootElement.GetProperty("postGameTransportEvidence").GetProperty("referee");
        Assert.Equal("gc", referee.GetProperty("sourceIdentifier").GetString());
        Assert.Equal(Teams.Blue, referee.GetProperty("teams").GetProperty("blue").GetString());
        Assert.Equal(1_000_001, json.RootElement.GetProperty("postGameTransportEvidence").GetProperty("crane")
            .GetProperty("receivedNs").GetInt64());
    }

    private static PostGameRefereeEvidence VerifiedReferee()
    {
        var kickoff = PostGameTransport.CaptureKickoff(Match(isPostGame: false), Teams.Yellow);
        var terminal = Match(isPostGame: true);
        return PostGameTransport.RequirePostGame(Termination(terminal), kickoff, terminal);
    }

    private static RefereeMatchTerminationResult Termination(RefereeLifecycleObservation terminal) =>
        new(RefereeMatchTerminationKind.PostGame, terminal.Udp, RefereeMatchTerminationCause.ScoreDifference);

    private static RefereeLifecycleObservation Match(bool isPostGame, string udpBlue = "TIGERs", string apiBlue = "TIGERs",
        string source = "gc", int packetOffsetMs = -10)
    {
        var clock = new MatchClock();
        var sentAt = clock.GetUtcNow().AddMilliseconds(isPostGame ? packetOffsetMs : -1500);
        var receivedAt = clock.GetTimestamp();
        var udp = new RefereeCommandSnapshot(isPostGame ? Referee.Types.Command.Halt : Referee.Types.Command.NormalStart,
            isPostGame ? 6u : 2u, Teams.Yellow, isPostGame ? Referee.Types.Stage.PostGame : Referee.Types.Stage.NormalFirstHalf,
            PacketTimestamp: checked((ulong)sentAt.ToUnixTimeMilliseconds() * 1000),
            BlueScore: 8, YellowScore: 10, BlueTeamName: udpBlue, SourceIdentifier: source,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true);
        var stage = isPostGame ? "POST_GAME" : "NORMAL_FIRST_HALF";
        var api = new GameControllerMatchSnapshot(
            isPostGame ? GameControllerCommandKind.Halt : GameControllerCommandKind.NormalStart,
            isPostGame ? GameControllerMatchPhase.Halt : GameControllerMatchPhase.Running, stage,
            BlueTeamName: apiBlue, YellowTeamName: Teams.Yellow);
        return new(isPostGame ? 6 : 2, udp, api.Command.ToString(), api.Phase.ToString(), stage, null, api)
        {
            MatchedAtTimestamp = receivedAt, UdpReceivedAtTimestamp = receivedAt, ApiMatchStateParsedAtTimestamp = receivedAt,
            ObservationClock = clock, RequiresFreshPacketTimestamp = true,
        };
    }

    private sealed class MatchClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Start.AddSeconds(10);
        public override long GetTimestamp() => 100_000;
    }

    private static RuntimeVisionHealthResponse Health(int vision = 1, int tracker = 1, uint frame = 41, uint? published = null) =>
        new(17, true, new(null, "vision", 1, "", null, null, "127.0.0.1:1234", 17, 0,
            Start.AddSeconds(vision), TimeSpan.Zero, DiagnosticDecodeStatus.Succeeded, true, "Ready"), [])
        { TrackerOutput = new("sim", 14, 0, frame, 1, 1, Start.AddSeconds(tracker))
            { LatestPublishedFrameNumber = published ?? frame, LastPublishedAt = Start.AddSeconds(tracker) } };
}
