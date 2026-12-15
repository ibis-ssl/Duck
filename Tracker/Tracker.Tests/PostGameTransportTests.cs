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

    /// <summary>標準 Windows 試合で明示的に指定したときだけ、追加観測を行う。</summary>
    [Theory]
    [InlineData(true, null, false)]
    [InlineData(true, "true", false)]
    [InlineData(true, "0", false)]
    [InlineData(false, "1", false)]
    [InlineData(true, "1", true)]
    public void ExplicitWindowsOptInOnly(bool standard, string? flag, bool expected) =>
        Assert.Equal(expected, PostGameTransport.Enabled(standard, flag));

    /// <summary>タイムアウト、別の段階、送信時刻のないパケットを終了証拠にしない。</summary>
    [Fact]
    public void ObservationStartsOnlyOnConfirmedPostGame()
    {
        var packet = new RefereeCommandSnapshot(Referee.Types.Command.Halt, 6, Teams.Yellow, Referee.Types.Stage.PostGame,
            PacketTimestamp: 100, BlueScore: 8, YellowScore: 10, BlueTeamName: Teams.Blue,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true);
        var confirmed = new RefereeMatchTerminationResult(RefereeMatchTerminationKind.PostGame, packet,
            RefereeMatchTerminationCause.ScoreDifference);
        Assert.Equal(Teams, PostGameTransport.RequirePostGame(confirmed, Teams.Yellow));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(
            confirmed with { Kind = RefereeMatchTerminationKind.MaximumTimeReached }, Teams.Yellow));
        foreach (var invalid in new[]
        {
            packet with { Stage = Referee.Types.Stage.NormalSecondHalf }, packet with { PacketTimestamp = null },
            packet with { HasBlueTeamInfo = false }, packet with { BlueTeamName = null }, packet with { BlueTeamName = "" },
            packet with { HasYellowTeamInfo = false }, packet with { YellowTeamName = "unrelated-club" },
            packet with { BlueTeamName = Teams.Yellow },
        })
            Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(
                confirmed with { LastSnapshot = invalid }, Teams.Yellow));
        Assert.Throws<InvalidDataException>(() => PostGameTransport.RequirePostGame(confirmed, ""));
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

    /// <summary>中継側で時計を読む専用の経路では、UDP やシミュレータの操作を要求しない。</summary>
    [Fact]
    public async Task ClockProbeUsesTheReadOnlyTransferCommand()
    {
        var udp = new ComposeMatchUdp((_, args) =>
        {
            Assert.Equal(["exec", "-T", "development-udp-transfer", "dotnet",
                "/app/Duck.Testing.DevelopmentUdpTransfer.dll", "--post-game-clock"], args);
            return Task.FromResult("time:[123] 1000000\n");
        });
        Assert.Equal(Lower, await udp.ReadPostGameClockAsync(CancellationToken.None));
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
            PostGameTransport.Confirm(Start, Health(), baseline, final, Lower, receipt, upper, Start.AddSeconds(4), after);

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
            PostGameTransport.Confirm(Start, Health(), Ibis, Next, Lower, receipt, end, Start.AddSeconds(4),
                Health(vision: 5, tracker: 5, frame: 100));
        Assert.Throws<InvalidDataException>(() => Confirm(upper with { MonotonicNs = 1_005_000 }));
        Assert.Throws<InvalidDataException>(() => Confirm(upper with { TimeNamespace = "time:[999]" }));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        const string ordinary = "{\"runId\":\"abc\", \"termination\":{\"cause\":1}}";
        Assert.Equal(ordinary, PostGameTransport.WithEvidence(ordinary, null, options));
        using var json = JsonDocument.Parse(PostGameTransport.WithEvidence(ordinary, Confirm(upper), options));
        Assert.Equal("abc", json.RootElement.GetProperty("runId").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("termination").GetProperty("cause").GetInt32());
        Assert.Equal(1_000_001, json.RootElement.GetProperty("postGameTransportEvidence").GetProperty("crane")
            .GetProperty("receivedNs").GetInt64());
    }

    private static RuntimeVisionHealthResponse Health(int vision = 1, int tracker = 1, uint frame = 41) =>
        new(17, true, new(null, "vision", 1, "", null, null, "127.0.0.1:1234", 17, 0,
            Start.AddSeconds(vision), TimeSpan.Zero, DiagnosticDecodeStatus.Succeeded, true, "Ready"), [])
        { TrackerOutput = new("sim", 14, 0, frame, 1, 1, Start.AddSeconds(tracker)) };
}
