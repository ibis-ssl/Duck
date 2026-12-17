using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Google.Protobuf;
using Duck.Testing.AppHost;
using Duck.Testing.RefereeDriver;

namespace Tracker.Tests;

/// <summary>試合ログの読み取り、審判情報と観測の照合、両チームの移動とログの完全性に基づく合否を検証します。</summary>
public sealed class SslLogRecordReaderTests
{
    private static readonly DateTimeOffset StartedAt = new(2026, 11, 4, 2, 0, 0, TimeSpan.Zero);

    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    /// <summary>受信順が前後しても全カメラ・全周期と終了得点を一試合にまとめ、原文や送信元を公開しないことを確認する。</summary>
    [Fact]
    public void ExportsAnonymousReplayWithBothCamerasAndFinalScoreInReceiverTimeOrder()
    {
        var geometry = new SSL_WrapperPacket
        {
            Geometry = new SSL_GeometryData
            {
                Field = new SSL_GeometryFieldSize { FieldLength = 12000, FieldWidth = 9000 },
                Calib = { new SSL_GeometryCameraCalibration
                    { CameraId = 1, DerivedCameraWorldTx = -3000, DerivedCameraWorldTy = 250, DerivedCameraWorldTz = 4200 } },
            },
        };
        var vision = MotionPacket(1200, -300, 700, 600);
        vision.Detection.CameraId = 0;
        vision.Detection.RobotsYellow[0].Orientation = 900;
        vision.Detection.Balls.Add(new SSL_DetectionBall { X = 2000, Y = -1000 });
        var tracker = TrackerPacket();
        tracker.SourceName = "private-name";
        tracker.TrackedFrame.Robots.Add(new TrackedRobot
        {
            RobotId = new RobotId { Id = 5, Team = Team.Blue },
            Pos = new Vector2 { X = 1.5f, Y = -2 }, Orientation = .5f,
        });
        tracker.TrackedFrame.Balls.Add(new TrackedBall { Pos = new Vector3 { X = .5f, Y = .75f } });
        var second = tracker.Clone();
        second.TrackedFrame.FrameNumber = 2;
        second.SourceName = "Duck";
        var unnamed = tracker.Clone();
        unnamed.ClearUuid();
        unnamed.ClearSourceName();
        var start = RefereePacket(Referee.Types.Command.NormalStart);
        start.Stage = Referee.Types.Stage.NormalFirstHalf;
        start.SourceIdentifier = "private-referee";
        start.Yellow = new Referee.Types.TeamInfo { Name = "private-team", Score = 0 };
        start.Blue = new Referee.Types.TeamInfo { Score = 0 };
        var end = start.Clone();
        end.Stage = Referee.Types.Stage.PostGame;
        end.Yellow.Score = 1;
        var archive = CreateArchive(
            Record(4, StartedAt, geometry.ToByteArray()),
            Record(3, StartedAt, start.ToByteArray()),
            Record(4, StartedAt.AddMilliseconds(1), vision.ToByteArray()),
            Record(5, StartedAt.AddMilliseconds(4), second.ToByteArray()),
            Record(5, StartedAt.AddMilliseconds(3), tracker.ToByteArray()),
            Record(4, StartedAt.AddMilliseconds(4), new SSL_WrapperPacket { Detection = new SSL_DetectionFrame { CameraId = 1 } }.ToByteArray()),
            Record(5, StartedAt.AddMilliseconds(5), unnamed.ToByteArray()),
            Record(3, StartedAt.AddSeconds(92), end.ToByteArray()));
        using var replay = ExportReplay(archive);
        var root = replay.RootElement;
        Assert.Equal("gha-123-1", root.GetProperty("run_id").GetString());
        Assert.Equal(Commit, root.GetProperty("source_commit").GetString());
        Assert.Equal(StartedAt, root.GetProperty("time_origin_utc").GetDateTimeOffset());
        var settings = root.GetProperty("match_settings");
        Assert.Equal("[12,9]", settings.GetProperty("vision_field_m").GetRawText());
        var cameras = settings.GetProperty("vision_camera_layout");
        Assert.Equal(2, cameras.GetArrayLength());
        Assert.Equal("[-3,0.25,4.2]", cameras[1].GetProperty("xyz_m").GetRawText());
        var rows = root.GetProperty("observations");
        Assert.Equal(7, rows.GetArrayLength());
        Assert.Equal(0, rows[0].GetProperty("team_stats").GetProperty("yellow").GetProperty("score").GetInt32());
        Assert.Equal("[[1,1.2,-0.3,null,0]]", rows[1].GetProperty("vision_yellow_robots").GetRawText());
        Assert.Equal("[[2,-1,0]]", rows[1].GetProperty("vision_balls").GetRawText());
        Assert.Equal(StartedAt.AddMilliseconds(3), rows[2].GetProperty("utc").GetDateTimeOffset());
        Assert.Equal("[[5,1.5,-2,0.5]]", rows[2].GetProperty("blue_robot_xy_m").GetRawText());
        Assert.Equal("[0.5,0.75]", rows[2].GetProperty("ball_xy_m").GetRawText());
        Assert.Equal(2, rows[3].GetProperty("tracker_frame").GetInt32());
        Assert.Equal(1, rows[4].GetProperty("vision_camera_id").GetInt32());
        var source = rows[2].GetProperty("tracker_source").GetString();
        Assert.Equal(source, rows[3].GetProperty("tracker_source").GetString());
        Assert.Equal("送信元不明 1", source);
        Assert.Equal("送信元情報なし", rows[5].GetProperty("tracker_source").GetString());
        Assert.Equal("POST_GAME", rows[6].GetProperty("stage").GetString());
        Assert.Equal(1, rows[6].GetProperty("team_stats").GetProperty("yellow").GetProperty("score").GetInt32());
        foreach (var forbidden in new[] { "private-", "test-source", "payload", "Duck", "ibis", "ER-Force" })
            Assert.DoesNotContain(forbidden, root.GetRawText());
    }

    /// <summary>追跡結果がないときも実測した Vision のみを残し、未知の得点をゼロとして補わないことを確認する。</summary>
    [Fact]
    public void ExportsVisionWithoutInventingATrackerOrMissingScores()
    {
        var vision = VisionPacket(new SSL_DetectionBall { X = 500, Y = 400 }).ToByteArray();
        using var replay = ExportReplay(CreateArchive(
            Record(3, StartedAt, RefereePacket().ToByteArray()),
            Record(4, StartedAt.AddMilliseconds(1), vision),
            Record(4, StartedAt.AddMilliseconds(2), vision)), """{"fullMatchPassed":false}""");
        var rows = replay.RootElement.GetProperty("observations");
        Assert.Equal(3, rows.GetArrayLength());
        Assert.False(rows[0].GetProperty("team_stats").TryGetProperty("yellow", out _));
        Assert.Equal("Vision（生座標）", rows[1].GetProperty("tracker_source").GetString());
        Assert.Equal("Vision（生座標）", rows[2].GetProperty("tracker_source").GetString());
    }

    /// <summary>終端欠落・得点不一致・欠損アーカイブ・座標なしの記録は完走した再生ファイルとして出力しない。</summary>
    [Fact]
    public void RejectsUnverifiableMatchReplays()
    {
        var vision = VisionPacket(new SSL_DetectionBall { X = 500, Y = 400 }).ToByteArray();
        var referee = RefereePacket();
        referee.Stage = Referee.Types.Stage.NormalFirstHalf;
        referee.Blue = new Referee.Types.TeamInfo { Score = 0 };
        referee.Yellow = new Referee.Types.TeamInfo { Score = 1 };
        byte[] Archive() => CreateArchive(
            Record(4, StartedAt, vision),
            Record(4, StartedAt.AddMilliseconds(1), vision),
            Record(3, StartedAt.AddSeconds(10), referee.ToByteArray()));
        Assert.Throws<InvalidDataException>(() => ExportReplay(Archive()));
        referee.Stage = Referee.Types.Stage.PostGame;
        referee.Yellow.Score = 2;
        Assert.Throws<InvalidDataException>(() => ExportReplay(Archive()));
        referee.Yellow.Score = 1;
        Assert.Throws<InvalidDataException>(() => ExportReplay(CreateArchive(Record(3, StartedAt, referee.ToByteArray()))));
        Assert.Throws<InvalidDataException>(() => ExportReplay(Archive(), """{"fullMatchPassed":true,"finalBlueScore":null,"finalYellowScore":1}"""));
        Assert.Throws<InvalidDataException>(() => ExportReplay(CreateArchiveWithTrailingData(
            [1, 2], Record(4, StartedAt, vision), Record(4, StartedAt.AddSeconds(1), vision), Record(3, StartedAt, referee.ToByteArray()))));
    }

    private static JsonDocument ExportReplay(byte[] archive,
        string result = """{"fullMatchPassed":true,"finalBlueScore":0,"finalYellowScore":1}""")
    {
        using var source = new MemoryStream(archive);
        using var replay = new MemoryStream();
        using var match = JsonDocument.Parse(result);
        SslLogMatchReplay.Write(source, replay, "gha-123-1", Commit, match.RootElement);
        return JsonDocument.Parse(replay.ToArray());
    }

    /// <summary>試合結果の宛先ポートは整数で読み取り、データグラム長が null の場合と項目自体がない場合はどちらも null を返すことを確認します。</summary>
    [Fact]
    public void ReadsNullSimulatorResponseDatagramLengthAsUnavailable()
    {
        using var result = JsonDocument.Parse("""{"destinationPort":10300,"datagramBytes":null}""");

        Assert.Equal(10300, MatchResultJsonReader.ReadInt32(result.RootElement, "destinationPort"));
        Assert.Null(MatchResultJsonReader.ReadInt32(result.RootElement, "datagramBytes"));
        Assert.Null(MatchResultJsonReader.ReadInt32(result.RootElement, "missing"));
    }

    /// <summary>初期配置の応答がなくても、送信完了後の最初のフレームと最初にボールを検出したフレームを区別して記録することを確認します。</summary>
    [Fact]
    public void CorrelatesSimulatorSetupResponseWithFirstVisionBallAfterTheSingleSetupSend()
    {
        var setupStartedAt = StartedAt.AddSeconds(2);
        var setupCompletedAt = StartedAt.AddSeconds(2.5);
        var firstVisionAfterSetup = StartedAt.AddSeconds(3);
        var firstVisionBallAfterSetup = StartedAt.AddSeconds(4);
        var archive = CreateArchive(
            Record(4, StartedAt.AddSeconds(2), VisionPacket(new global::SSL_DetectionBall { X = 9, Y = 9 }).ToByteArray()),
            Record(4, firstVisionAfterSetup, VisionPacket().ToByteArray()),
            Record(4, firstVisionBallAfterSetup, VisionPacket(new global::SSL_DetectionBall
            {
                X = 0.3f,
                Y = -0.2f,
                Z = 0.04f,
                Confidence = 0.95f,
            }).ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream, new(
            setupStartedAt,
            setupCompletedAt,
            "no_response_observed",
            "172.18.0.5",
            10300,
            null,
            null,
            null));

        var correlation = Assert.IsType<InitialSetupVisionCorrelation>(report.InitialSetupVisionCorrelation);
        Assert.Equal("vision_ball_observed_after_setup", correlation.Status);
        Assert.Equal("no_response_observed", correlation.Setup.ResponseStatus);
        Assert.Equal("172.18.0.5", correlation.Setup.DestinationIp);
        Assert.Equal(10300, correlation.Setup.DestinationPort);
        Assert.Equal(firstVisionAfterSetup, correlation.FirstVisionFrameAfterSetup?.ReceivedAtUtc);
        Assert.Empty(correlation.FirstVisionFrameAfterSetup!.Balls);
        Assert.Equal(firstVisionBallAfterSetup, correlation.FirstVisionFrameWithBallAfterSetup?.ReceivedAtUtc);
        var ball = Assert.Single(correlation.FirstVisionFrameWithBallAfterSetup!.Balls);
        Assert.Equal(0.3f, ball.X);
        Assert.Equal(-0.2f, ball.Y);
        Assert.Equal(0.04f, ball.Z);
        Assert.Equal(0.95f, ball.Confidence);
    }

    /// <summary>ボール配置の送信を一致する審判パケットに対応付け、照合期間内のボールとロボットの観測および再開の進行を記録することを確認します。</summary>
    [Fact]
    public void CorrelatesBallPlacementSendWithExactRefereePacketAndShortVisionRobotWindow()
    {
        var sendStarted = StartedAt.AddSeconds(2);
        var sendCompleted = StartedAt.AddSeconds(2.1);
        var placement = PlacementDispatch(packetTimestamp: 444);
        var exactReferee = new global::Referee
        {
            PacketTimestamp = 444,
            Command = global::Referee.Types.Command.BallPlacementYellow,
            CommandCounter = 4,
            Stage = global::Referee.Types.Stage.NormalFirstHalf,
            NextCommand = global::Referee.Types.Command.DirectFreeBlue,
            SourceIdentifier = "gc-source",
            Blue = new global::Referee.Types.TeamInfo { Score = 0 },
            Yellow = new global::Referee.Types.TeamInfo { Score = 1 },
        };
        var staleReferee = exactReferee.Clone();
        staleReferee.PacketTimestamp = 443;
        var justBeforeSend = new global::SSL_DetectionFrame { FrameNumber = 9 };
        justBeforeSend.Balls.Add(new global::SSL_DetectionBall { X = 9, Y = 9 });
        var inWindow = new global::SSL_DetectionFrame { FrameNumber = 10 };
        inWindow.Balls.Add(new global::SSL_DetectionBall { X = 0.0358f, Y = 0.0129f });
        inWindow.RobotsYellow.Add(new global::SSL_DetectionRobot { RobotId = 8, X = -0.0854f, Y = -0.0225f });
        var afterWindow = new global::SSL_DetectionFrame { FrameNumber = 11 };
        afterWindow.Balls.Add(new global::SSL_DetectionBall { X = 1.5f, Y = 0.5f });
        var archive = CreateArchive(
            Record(3, sendStarted.AddMilliseconds(-50), staleReferee.ToByteArray()),
            Record(3, sendStarted.AddMilliseconds(20), exactReferee.ToByteArray()),
            Record(4, sendCompleted.AddMilliseconds(-1), new global::SSL_WrapperPacket { Detection = justBeforeSend }.ToByteArray()),
            Record(4, sendCompleted.AddMilliseconds(100), new global::SSL_WrapperPacket { Detection = inWindow }.ToByteArray()),
            Record(4, sendCompleted.AddSeconds(2).AddMilliseconds(1), new global::SSL_WrapperPacket { Detection = afterWindow }.ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream, ballPlacementEvents:
        [
            new("confirmed", placement, true),
        ]);

        var correlation = Assert.Single(report.BallPlacementCorrelations!);
        Assert.Equal("referee_packet_matched", correlation.Status);
        Assert.Equal("referee_restart_progression_observed", correlation.RestartEvidenceStatus);
        Assert.Equal(444UL, correlation.MatchedRefereePacket?.PacketTimestamp);
        Assert.Equal(4u, correlation.MatchedRefereePacket?.CommandCounter);
        var vision = Assert.Single(correlation.VisionFrames);
        Assert.Equal(10u, vision.FrameNumber);
        Assert.Equal(0.0358f, Assert.Single(vision.Balls).X);
        var robot = Assert.Single(vision.Robots!);
        Assert.Equal("Yellow", robot.Team);
        Assert.Equal(8u, robot.RobotId);
        Assert.Equal(-0.0854f, robot.X);
        Assert.False(correlation.VisionWindowTruncated);
    }

    /// <summary>試合結果の JSON から配置の状態・指令番号・パケット時刻・再開の進行を読み取り、イベント欄がなければ null を返すことを確認します。</summary>
    [Fact]
    public void ReadsPlacementDispatchEvidenceFromTheSameMatchResultJsonShape()
    {
        var matchResult = JsonSerializer.SerializeToDocument(new
        {
            ballPlacementFixtureEvents = new[]
            {
                new { status = "confirmed", dispatchEvidence = PlacementDispatch(444), restartProgressionObserved = true },
            },
        });

        var events = SslLogMotionAcceptanceVerifier.ReadBallPlacementEvents(matchResult.RootElement);

        var input = Assert.Single(events!);
        Assert.Equal("confirmed", input.Status);
        Assert.Equal(4u, input.DispatchEvidence?.CommandCounter);
        Assert.Equal(444UL, input.DispatchEvidence?.PacketTimestamp);
        Assert.True(input.RestartProgressionObserved);
        using var absentEvents = JsonDocument.Parse("{}");
        Assert.Null(SslLogMotionAcceptanceVerifier.ReadBallPlacementEvents(absentEvents.RootElement));
    }

    /// <summary>実行 ID や送信時刻の不備、時刻の逆転や範囲外、パケット時刻ゼロの場合は審判や Vision の記録を関連付けないことを確認します。</summary>
    [Fact]
    public void LeavesPlacementEvidenceUnconfirmedForMissingOrUnsafeDispatchIdentity()
    {
        var valid = PlacementDispatch(444);
        var invalidDispatches = new[]
        {
            valid with { RunId = "" },
            valid with { SendStartedAtUtc = null },
            valid with { SendCompletedAtUtc = null },
            valid with { SendStartedAtUtc = StartedAt.AddSeconds(3), SendCompletedAtUtc = StartedAt.AddSeconds(2) },
            valid with { SendStartedAtUtc = DateTimeOffset.MinValue },
            valid with { SendCompletedAtUtc = DateTimeOffset.MaxValue },
            valid with
            {
                SendStartedAtUtc = DateTimeOffset.MinValue.AddTicks(TimeSpan.TicksPerSecond - 1),
                SendCompletedAtUtc = DateTimeOffset.MinValue.AddTicks(TimeSpan.TicksPerSecond - 1),
            },
            valid with
            {
                SendStartedAtUtc = DateTimeOffset.MaxValue.AddTicks(-TimeSpan.TicksPerSecond),
                SendCompletedAtUtc = DateTimeOffset.MaxValue.AddTicks(-TimeSpan.TicksPerSecond),
            },
            valid with { PacketTimestamp = 0 },
        };
        var frame = new global::SSL_DetectionFrame { FrameNumber = 10 };
        frame.Balls.Add(new global::SSL_DetectionBall { X = 0, Y = 0 });
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(2.05), RefereePacket().ToByteArray()),
            Record(4, StartedAt.AddSeconds(2.2), new global::SSL_WrapperPacket { Detection = frame }.ToByteArray()));

        foreach (var dispatch in invalidDispatches)
        {
            using var stream = new MemoryStream(archive, writable: false);
            var report = SslLogMotionAcceptanceVerifier.Read(stream, ballPlacementEvents:
            [
                new("sent_unconfirmed", dispatch),
            ]);

            var correlation = Assert.Single(report.BallPlacementCorrelations!);
            Assert.Equal("unconfirmed_dispatch_identity_incomplete", correlation.Status);
            Assert.Null(correlation.MatchedRefereePacket);
            Assert.Empty(correlation.VisionFrames);
        }
    }

    /// <summary>送信開始時刻を読み取れない場合も、その項目を null として正常な送信完了時刻を保持することを確認します。</summary>
    [Fact]
    public void LeavesOnlyPlacementCorrelationUnconfirmedForUnparseableDispatchTime()
    {
        foreach (var invalidTimestamp in new[]
        {
            "not-a-timestamp",
            "0001-01-01T00:00:00+14:00",
            "9999-12-31T23:59:59-14:00",
        })
        using (var matchResult = JsonDocument.Parse($$"""
            {
              "ballPlacementFixtureEvents": [{
                "status": "sent_unconfirmed",
                "dispatchEvidence": {
                  "runId": "run-a",
                  "observationSequence": 10,
                  "sendStartedAtUtc": "{{invalidTimestamp}}",
                  "sendCompletedAtUtc": "2026-11-04T02:00:02.1000000Z",
                  "udpCommand": "BallPlacementYellow",
                  "commandCounter": 4,
                  "packetTimestamp": 444
                }
              }]
            }
            """))
        {
            var events = SslLogMotionAcceptanceVerifier.ReadBallPlacementEvents(matchResult.RootElement);

            var dispatch = Assert.Single(events!).DispatchEvidence;
            Assert.NotNull(dispatch);
            Assert.Null(dispatch.SendStartedAtUtc);
            Assert.Equal("2026-11-04T02:00:02.1000000+00:00", dispatch.SendCompletedAtUtc?.ToString("O"));
        }
    }

    /// <summary>照合期間が UTC の下限または上限にちょうど収まる場合、時刻計算に失敗せず審判パケットの不一致を報告することを確認します。</summary>
    [Fact]
    public void AcceptsExactlySafeUtcTimestampLimitsWithoutOverflow()
    {
        var valid = PlacementDispatch(444);
        var safeTimestamps = new[]
        {
            DateTimeOffset.MinValue.AddTicks(TimeSpan.TicksPerSecond),
            DateTimeOffset.MaxValue.AddTicks(-TimeSpan.TicksPerSecond * 2),
        };
        var frame = new global::SSL_DetectionFrame { FrameNumber = 10 };
        frame.Balls.Add(new global::SSL_DetectionBall { X = 0, Y = 0 });
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(2), RefereePacket().ToByteArray()),
            Record(4, StartedAt.AddSeconds(3), new global::SSL_WrapperPacket { Detection = frame }.ToByteArray()));

        foreach (var safeTimestamp in safeTimestamps)
        {
            using var stream = new MemoryStream(archive, writable: false);
            var report = SslLogMotionAcceptanceVerifier.Read(stream, ballPlacementEvents:
            [
                new("sent_unconfirmed", valid with
                {
                    SendStartedAtUtc = safeTimestamp,
                    SendCompletedAtUtc = safeTimestamp,
                }),
            ]);

            var correlation = Assert.Single(report.BallPlacementCorrelations!);
            Assert.Equal("unconfirmed_referee_packet_not_matched", correlation.Status);
            Assert.Null(correlation.MatchedRefereePacket);
            Assert.Empty(correlation.VisionFrames);
        }
    }

    /// <summary>時差付きの送信時刻を UTC で照合し、開始1秒前の審判と完了2秒後の Vision は含め、その直後の観測は除くことを確認します。</summary>
    [Fact]
    public void UsesUtcTicksForOffsetDispatchAndIncludesExactWindowBoundaries()
    {
        var sendStartedUtc = StartedAt.AddSeconds(2);
        var sendCompletedUtc = StartedAt.AddMilliseconds(2100);
        var dispatch = PlacementDispatch(444) with
        {
            SendStartedAtUtc = sendStartedUtc.ToOffset(TimeSpan.FromHours(14)),
            SendCompletedAtUtc = sendCompletedUtc.ToOffset(TimeSpan.FromHours(14)),
        };
        var referee = new global::Referee
        {
            PacketTimestamp = 444,
            Command = global::Referee.Types.Command.BallPlacementYellow,
            CommandCounter = 4,
            Stage = global::Referee.Types.Stage.NormalFirstHalf,
            NextCommand = global::Referee.Types.Command.DirectFreeBlue,
            Blue = new global::Referee.Types.TeamInfo { Score = 0 },
            Yellow = new global::Referee.Types.TeamInfo { Score = 1 },
        };
        var firstFrame = new global::SSL_DetectionFrame { FrameNumber = 10 };
        firstFrame.Balls.Add(new global::SSL_DetectionBall { X = 0, Y = 0 });
        var boundaryFrame = new global::SSL_DetectionFrame { FrameNumber = 11 };
        boundaryFrame.Balls.Add(new global::SSL_DetectionBall { X = 1, Y = 0 });
        var afterBoundaryFrame = new global::SSL_DetectionFrame { FrameNumber = 12 };
        afterBoundaryFrame.Balls.Add(new global::SSL_DetectionBall { X = 2, Y = 0 });
        var archive = CreateArchive(
            Record(3, sendStartedUtc.AddSeconds(-1), referee.ToByteArray()),
            Record(4, sendCompletedUtc.AddSeconds(2), new global::SSL_WrapperPacket { Detection = boundaryFrame }.ToByteArray()),
            Record(4, sendCompletedUtc.AddSeconds(2).AddTicks(1), new global::SSL_WrapperPacket { Detection = afterBoundaryFrame }.ToByteArray()));
        using var stream = new MemoryStream(archive, writable: false);

        var report = SslLogMotionAcceptanceVerifier.Read(stream, ballPlacementEvents:
        [
            new("sent_unconfirmed", dispatch),
        ]);

        var correlation = Assert.Single(report.BallPlacementCorrelations!);
        Assert.Equal("referee_packet_matched", correlation.Status);
        Assert.Equal(444UL, correlation.MatchedRefereePacket?.PacketTimestamp);
        var observedFrame = Assert.Single(correlation.VisionFrames);
        Assert.Equal(11u, observedFrame.FrameNumber);
        Assert.Equal(sendCompletedUtc.AddSeconds(2), observedFrame.ReceivedAtUtc);
    }

    /// <summary>パケット時刻が欠落またはゼロの STOP 指令2件を審判記録に数える一方、黄チームのボール配置指示とは一致しないことを確認します。</summary>
    [Fact]
    public void DoesNotMatchRefereePacketWithoutAPresentPositivePacketTimestamp()
    {
        var sendAt = StartedAt.AddSeconds(2.05);
        var missingPacketTimestamp = new byte[]
        {
            0x10, 0x01, // stage = NORMAL_FIRST_HALF
            0x20, 0x01, // command = STOP
            0x28, 0x04, // command_counter = 4
        };
        var zeroPacketTimestamp = RefereePacket();
        zeroPacketTimestamp.PacketTimestamp = 0;
        var archive = CreateArchive(
            Record(3, sendAt, missingPacketTimestamp),
            Record(3, sendAt.AddMilliseconds(1), zeroPacketTimestamp.ToByteArray()));
        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream, ballPlacementEvents:
        [
            new("sent_unconfirmed", PlacementDispatch(444)),
        ]);

        var correlation = Assert.Single(report.BallPlacementCorrelations!);
        Assert.Equal("unconfirmed_referee_packet_not_matched", correlation.Status);
        Assert.Null(correlation.MatchedRefereePacket);
        Assert.Equal(2, report.RefereeRecords);
        Assert.True(report.RecordStreamComplete);
    }

    /// <summary>指令番号またはパケット時刻が異なる場合、Vision の観測を残しても配置指示との一致や再開の進行を認めないことを確認します。</summary>
    [Theory]
    [InlineData(5u, 444UL)]
    [InlineData(4u, 443UL)]
    public void LeavesBallPlacementUnconfirmedWhenRefereeCounterOrPacketIdentityDiffers(
        uint recordedCounter,
        ulong recordedTimestamp)
    {
        var sendStarted = StartedAt.AddSeconds(2);
        var placement = PlacementDispatch(packetTimestamp: 444);
        var referee = new global::Referee
        {
            PacketTimestamp = recordedTimestamp,
            Command = global::Referee.Types.Command.BallPlacementYellow,
            CommandCounter = recordedCounter,
            Stage = global::Referee.Types.Stage.NormalFirstHalf,
            NextCommand = global::Referee.Types.Command.DirectFreeBlue,
            Blue = new global::Referee.Types.TeamInfo { Score = 0 },
            Yellow = new global::Referee.Types.TeamInfo { Score = 1 },
        };
        var frame = new global::SSL_DetectionFrame { FrameNumber = 10 };
        frame.Balls.Add(new global::SSL_DetectionBall { X = 0, Y = 0 });
        var archive = CreateArchive(
            Record(3, sendStarted.AddMilliseconds(20), referee.ToByteArray()),
            Record(4, sendStarted.AddMilliseconds(200), new global::SSL_WrapperPacket { Detection = frame }.ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream, ballPlacementEvents:
        [
            new("sent_unconfirmed", placement),
        ]);

        var correlation = Assert.Single(report.BallPlacementCorrelations!);
        Assert.Equal("unconfirmed_referee_packet_not_matched", correlation.Status);
        Assert.Null(correlation.MatchedRefereePacket);
        Assert.Single(correlation.VisionFrames);
        Assert.Equal("restart_progression_not_confirmed", correlation.RestartEvidenceStatus);
    }

    /// <summary>配置指示の送信記録がなければ、ボールが観測されても配置と結び付けず再開の進行も未確認とすることを確認します。</summary>
    [Fact]
    public void LeavesPlacementEvidenceUnconfirmedWhenDispatchEvidenceIsMissing()
    {
        var frame = new global::SSL_DetectionFrame { FrameNumber = 10 };
        frame.Balls.Add(new global::SSL_DetectionBall { X = 0, Y = 0 });
        using var stream = new MemoryStream(CreateArchive(
            Record(4, StartedAt.AddSeconds(3), new global::SSL_WrapperPacket { Detection = frame }.ToByteArray())),
            writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream, ballPlacementEvents:
        [
            new("sent_unconfirmed", null),
        ]);

        var correlation = Assert.Single(report.BallPlacementCorrelations!);
        Assert.Equal("unconfirmed_dispatch_identity_incomplete", correlation.Status);
        Assert.Empty(correlation.VisionFrames);
        Assert.Equal("restart_progression_not_confirmed", correlation.RestartEvidenceStatus);
    }

    /// <summary>試合終了時の診断に最後の審判指令とボール観測を残し、指令番号42からの履歴にも反映することを確認します。</summary>
    [Fact]
    public void ReportsLastRefereePacketAndLastVisionBallForEndOfMatchDiagnosis()
    {
        var counter42At = StartedAt.AddSeconds(42);
        var finalVisionAt = StartedAt.AddSeconds(43);
        var finalRefereeAt = StartedAt.AddSeconds(44);
        var archive = CreateArchive(
            Record(3, counter42At, new global::Referee
            {
                PacketTimestamp = 1,
                Command = global::Referee.Types.Command.BallPlacementYellow,
                CommandCounter = 42,
                Stage = global::Referee.Types.Stage.NormalFirstHalf,
                NextCommand = global::Referee.Types.Command.NormalStart,
                DesignatedPosition = new global::Referee.Types.Point { X = -2500, Y = 934 },
            }.ToByteArray()),
            Record(3, StartedAt.AddSeconds(42.2), new global::Referee
            {
                PacketTimestamp = 2,
                Command = global::Referee.Types.Command.BallPlacementYellow,
                CommandCounter = 42,
                Stage = global::Referee.Types.Stage.NormalFirstHalf,
                NextCommand = global::Referee.Types.Command.NormalStart,
                DesignatedPosition = new global::Referee.Types.Point { X = -2500, Y = 934 },
            }.ToByteArray()),
            Record(4, StartedAt.AddSeconds(42.5), VisionPacket(new global::SSL_DetectionBall
            {
                X = -2.5f,
                Y = 0.934f,
                Confidence = 0.9f,
            }).ToByteArray()),
            Record(4, finalVisionAt, VisionPacket(new global::SSL_DetectionBall
            {
                X = -2.5f,
                Y = 0.934f,
                Confidence = 0.95f,
            }).ToByteArray()),
            Record(3, finalRefereeAt, RefereePacket(global::Referee.Types.Command.Stop, 43).ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.Equal(finalRefereeAt, report.LastRefereePacket?.ReceivedAtUtc);
        Assert.Equal(43u, report.LastRefereePacket?.CommandCounter);
        Assert.Equal("Stop", report.LastRefereePacket?.Command);
        Assert.Equal(finalVisionAt, report.LastVisionFrameWithBall?.ReceivedAtUtc);
        Assert.Equal(-2.5f, Assert.Single(report.LastVisionFrameWithBall!.Balls).X);
        Assert.Equal(new uint[] { 42, 43 }, report.RefereeTimelineAfterCounter42!.Select(packet => packet.CommandCounter));
        Assert.Equal(finalVisionAt, report.BallTraceAfterCounter42!.Last().ReceivedAtUtc);
    }

    /// <summary>指定位置の X 座標が有限でないときは X だけを null とし、Y を保持したまま診断結果を JSON に変換できることを確認します。</summary>
    [Fact]
    public void RefereeDiagnosticCoordinatesAreNullWhenNonFiniteAndReportRemainsJsonSerializable()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), new global::Referee
            {
                PacketTimestamp = 1,
                Command = global::Referee.Types.Command.BallPlacementYellow,
                CommandCounter = 42,
                Stage = global::Referee.Types.Stage.NormalSecondHalf,
                DesignatedPosition = new global::Referee.Types.Point { X = float.NaN, Y = float.PositiveInfinity },
            }.ToByteArray()),
            Record(3, StartedAt.AddSeconds(2), new global::Referee
            {
                PacketTimestamp = 2,
                Command = global::Referee.Types.Command.BallPlacementYellow,
                CommandCounter = 43,
                Stage = global::Referee.Types.Stage.NormalSecondHalf,
                DesignatedPosition = new global::Referee.Types.Point { X = float.NegativeInfinity, Y = 1 },
            }.ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.Null(report.LastRefereePacket?.DesignatedPositionXMillimeters);
        Assert.Equal(1f, report.LastRefereePacket?.DesignatedPositionYMillimeters);
        Assert.True(report.RecordStreamComplete);
        Assert.False(report.Passed);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(report));
        Assert.Equal(JsonValueKind.Null,
            json.RootElement.GetProperty("LastRefereePacket").GetProperty("DesignatedPositionXMillimeters").ValueKind);
    }

    /// <summary>最新の審判指令に空の指定位置が届くと、前回値やゼロで補わず両座標を null とすることを確認します。</summary>
    [Fact]
    public void RefereePointWithMissingRequiredCoordinateIsNotReportedAsZero()
    {
        var validPlacement = new global::Referee
        {
            PacketTimestamp = 1,
            Command = global::Referee.Types.Command.BallPlacementYellow,
            CommandCounter = 42,
            Stage = global::Referee.Types.Stage.NormalSecondHalf,
            DesignatedPosition = new global::Referee.Types.Point { X = -2500, Y = 934 },
        }.ToByteArray();
        var missingCoordinate = new global::Referee
        {
            PacketTimestamp = 2,
            Command = global::Referee.Types.Command.BallPlacementYellow,
            CommandCounter = 43,
            Stage = global::Referee.Types.Stage.NormalSecondHalf,
        }.ToByteArray().Concat(new byte[] { 0x4a, 0x00 }).ToArray();
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), validPlacement),
            Record(3, StartedAt.AddSeconds(2), missingCoordinate));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.Equal(43u, report.LastRefereePacket?.CommandCounter);
        Assert.Null(report.LastRefereePacket?.DesignatedPositionXMillimeters);
        Assert.Null(report.LastRefereePacket?.DesignatedPositionYMillimeters);
        JsonDocument.Parse(JsonSerializer.Serialize(report)).Dispose();
    }

    /// <summary>指令番号42以降にボールが見つからなければ、直前の観測を最後の検出として残しつつ指令以降の軌跡には含めないことを確認します。</summary>
    [Fact]
    public void Counter42BallTraceDoesNotReusePreCounterBallWhenNoLaterBallExists()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.Stop, 41).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), VisionPacket(new global::SSL_DetectionBall { X = 1, Y = 2 }).ToByteArray()),
            Record(3, StartedAt.AddSeconds(3), RefereePacket(global::Referee.Types.Command.BallPlacementYellow, 42).ToByteArray()),
            Record(4, StartedAt.AddSeconds(4), VisionPacket().ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.Equal(StartedAt.AddSeconds(2), report.LastVisionFrameWithBall?.ReceivedAtUtc);
        Assert.Empty(report.BallTraceAfterCounter42!);
    }

    /// <summary>指令番号42以降の審判履歴とボール軌跡を各256件までに抑え、最新の記録を残して上限超過時だけ省略を示すことを確認します。</summary>
    [Theory]
    [InlineData(256, false)]
    [InlineData(257, true)]
    [InlineData(300, true)]
    public void Counter42DiagnosticsStayBoundedAndRetainLatestEvidence(int evidenceCount, bool expectTruncated)
    {
        var records = new List<(int Type, DateTimeOffset AtUtc, byte[] Payload)>();
        for (var index = 0; index < evidenceCount; index++)
        {
            var at = StartedAt.AddSeconds(index * 11);
            records.Add(Record(3, at, new global::Referee
            {
                PacketTimestamp = (ulong)index + 1,
                Command = global::Referee.Types.Command.Stop,
                CommandCounter = 42,
                Stage = global::Referee.Types.Stage.NormalSecondHalf,
                Blue = new global::Referee.Types.TeamInfo { Score = (uint)index },
            }.ToByteArray()));
            records.Add(Record(4, at.AddSeconds(1), VisionPacket(
                new global::SSL_DetectionBall { X = index, Y = 0 }).ToByteArray()));
        }

        using var stream = new MemoryStream(CreateArchive([.. records]), writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.Equal(256, report.RefereeTimelineAfterCounter42!.Count);
        Assert.Equal(expectTruncated, report.RefereeTimelineAfterCounter42Truncated);
        Assert.Equal((uint)(evidenceCount - 1), report.RefereeTimelineAfterCounter42[^1].BlueScore);
        Assert.Equal(256, report.BallTraceAfterCounter42!.Count);
        Assert.Equal(expectTruncated, report.BallTraceAfterCounter42Truncated);
        Assert.Equal(StartedAt.AddSeconds((evidenceCount - 1) * 11 + 1),
            report.BallTraceAfterCounter42[^1].ReceivedAtUtc);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(report));
        Assert.Equal(expectTruncated,
            json.RootElement.GetProperty("RefereeTimelineAfterCounter42Truncated").GetBoolean());
        Assert.Equal(expectTruncated,
            json.RootElement.GetProperty("BallTraceAfterCounter42Truncated").GetBoolean());
    }

    /// <summary>ボール軌跡が256件に達していても、抽出間隔に満たない最後の観測を残し、記録の省略を示すことを確認します。</summary>
    [Fact]
    public void Counter42BallTraceKeepsUnsampledFinalBallWhenAlreadyAtCapacity()
    {
        var records = new List<(int Type, DateTimeOffset AtUtc, byte[] Payload)>();
        for (var index = 0; index < 256; index++)
        {
            var at = StartedAt.AddSeconds(index * 11);
            records.Add(Record(3, at, new global::Referee
            {
                PacketTimestamp = (ulong)index + 1,
                Command = global::Referee.Types.Command.Stop,
                CommandCounter = 42,
                Stage = global::Referee.Types.Stage.NormalSecondHalf,
                Blue = new global::Referee.Types.TeamInfo { Score = (uint)index },
            }.ToByteArray()));
            records.Add(Record(4, at.AddSeconds(1), VisionPacket(
                new global::SSL_DetectionBall { X = index, Y = 0 }).ToByteArray()));
        }

        var finalBallAt = StartedAt.AddSeconds(255 * 11 + 2);
        records.Add(Record(4, finalBallAt, VisionPacket(
            new global::SSL_DetectionBall { X = 999, Y = 1000 }).ToByteArray()));
        using var stream = new MemoryStream(CreateArchive([.. records]), writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.Equal(256, report.BallTraceAfterCounter42!.Count);
        Assert.True(report.BallTraceAfterCounter42Truncated);
        Assert.Equal(finalBallAt, report.BallTraceAfterCounter42[^1].ReceivedAtUtc);
        Assert.Equal(999f, Assert.Single(report.BallTraceAfterCounter42[^1].Balls).X);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(report));
        Assert.True(json.RootElement.GetProperty("BallTraceAfterCounter42Truncated").GetBoolean());
    }

    /// <summary>新しい審判・Vision 検出・トラッカーの記録を各1件復号し、3種類のうち最も古い時刻を返すことを確認します。</summary>
    [Fact]
    public void ReadsAndDecodesFreshRefereeVisionAndTrackerRecords()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket().ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), VisionPacket().ToByteArray()),
            Record(5, StartedAt.AddSeconds(3), TrackerPacket().ToByteArray()));

        var summary = Read(archive);

        Assert.True(summary.ReachedDecompressedEof);
        Assert.Equal(1, summary.RefereeRecords);
        Assert.Equal(1, summary.VisionDetectionRecords);
        Assert.Equal(1, summary.VisionTrackerRecords);
        Assert.True(summary.DecodedPayloadBytes > 0);
        Assert.True(summary.TryGetFreshEvidenceTime(
            StartedAt,
            StartedAt.AddSeconds(4),
            TimeSpan.FromSeconds(15),
            out var observedAtUtc));
        Assert.Equal(StartedAt.AddSeconds(1), observedAtUtc);
    }

    /// <summary>フィールド形状だけの入力や復号できない記録は Vision 検出に数えず、新しい入力が揃ったとは判定しないことを確認します。</summary>
    [Fact]
    public void DoesNotCountGeometryOnlyOrUndecodableRecordsAsFreshDetectionEvidence()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket().ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), new global::SSL_WrapperPacket
            {
                Geometry = new global::SSL_GeometryData(),
            }.ToByteArray()),
            Record(5, StartedAt.AddSeconds(3), TrackerPacket().ToByteArray()),
            Record(4, StartedAt.AddSeconds(4), [0xff]));

        var summary = Read(archive);

        Assert.True(summary.ReachedDecompressedEof);
        Assert.Equal(0, summary.VisionDetectionRecords);
        Assert.False(summary.TryGetFreshEvidenceTime(
            StartedAt,
            StartedAt.AddSeconds(5),
            TimeSpan.FromSeconds(15),
            out _));
    }

    /// <summary>両チームが別々のプレー区間でしか動かなければ、試合ログを最後まで読めても不合格とすることを確認します。</summary>
    [Fact]
    public void MotionAcceptanceRequiresBothTeamsToMoveInTheSameActiveCommandWindow()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), MotionPacket(0, 0, 10, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(3), MotionPacket(20, 0, 10, 0).ToByteArray()),
            Record(3, StartedAt.AddSeconds(4), RefereePacket(global::Referee.Types.Command.ForceStart, 8).ToByteArray()),
            Record(4, StartedAt.AddSeconds(5), MotionPacket(20, 0, 10, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(6), MotionPacket(20, 0, 30, 0).ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.Equal(2, report.ActiveWindows.Count);
        Assert.True(report.ActiveWindows[0].CraneMoved);
        Assert.False(report.ActiveWindows[0].TigersMoved);
        Assert.False(report.ActiveWindows[1].CraneMoved);
        Assert.True(report.ActiveWindows[1].TigersMoved);
    }

    /// <summary>同じプレー区間で両チームが移動した完全な試合ログを合格とすることを確認します。</summary>
    [Fact]
    public void MotionAcceptancePassesWhenBothTeamsMoveInOneActiveWindow()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), AddUnknownWrapperField(MotionPacket(0, 0, 10, 0).ToByteArray())),
            Record(4, StartedAt.AddSeconds(3), AddUnknownWrapperField(MotionPacket(20, 0, 30, 0).ToByteArray())));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.True(report.Passed);
        Assert.True(report.ActiveWindows.Single().CraneMoved);
        Assert.True(report.ActiveWindows.Single().TigersMoved);
    }

    /// <summary>分割された複数の検出フィールドを結合して両チームが移動したとは判定せず、不合格とすることを確認します。</summary>
    [Fact]
    public void MotionAcceptanceRejectsSplitDetectionFieldsThatWouldMergeIntoBothTeamsMoving()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), SplitMotionPackets(0, 10)),
            Record(4, StartedAt.AddSeconds(3), SplitMotionPackets(20, 30)));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.Equal(2, report.VisionRecords);
        Assert.False(report.ActiveWindows.Single().CraneMoved);
        Assert.False(report.ActiveWindows.Single().TigersMoved);
    }

    /// <summary>指令番号が最大値からゼロに戻ると新たなプレー区間として扱い、停止後に古い開始指令が届いても区間を増やさないことを確認します。</summary>
    [Fact]
    public void MotionAcceptanceAcceptsForwardCounterWrapAndDoesNotReopenStaleCommands()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, uint.MaxValue).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), MotionPacket(0, 0, 10, 0).ToByteArray()),
            Record(3, StartedAt.AddSeconds(3), RefereePacket(global::Referee.Types.Command.NormalStart, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(4), MotionPacket(0, 0, 10, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(5), MotionPacket(20, 0, 30, 0).ToByteArray()),
            Record(3, StartedAt.AddSeconds(6), RefereePacket(global::Referee.Types.Command.Stop, 1).ToByteArray()),
            Record(3, StartedAt.AddSeconds(7), RefereePacket(global::Referee.Types.Command.NormalStart, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(8), MotionPacket(20, 0, 30, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(9), MotionPacket(40, 0, 50, 0).ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.True(report.Passed);
        Assert.Equal(new uint[] { uint.MaxValue, 0 }, report.ActiveWindows.Take(2).Select(window => window.CommandCounter));
        Assert.Equal(2, report.ActiveWindows.Count);
        Assert.True(report.ActiveWindows[1].CraneMoved);
        Assert.True(report.ActiveWindows[1].TigersMoved);
    }

    /// <summary>不正な形式の Vision パケットからは両チームとも移動したロボットを数えず、不合格とすることを確認します。</summary>
    [Fact]
    public void MalformedVisionWrapperDoesNotProvideMotionEvidence()
    {
        var validPrefix = MotionPacket(0, 0, 10, 0).ToByteArray();
        var malformed = validPrefix.Concat(new byte[] { 0xff }).ToArray();
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), malformed),
            Record(4, StartedAt.AddSeconds(3), malformed));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.Equal(0, report.ActiveWindows.Single().CraneMovingRobotCount);
        Assert.Equal(0, report.ActiveWindows.Single().TigersMovingRobotCount);
    }

    /// <summary>ロボットの座標が欠けた記録を原点への移動とみなさず、両チームとも移動なしとすることを確認します。</summary>
    [Fact]
    public void MissingRobotCoordinatesCannotBeTreatedAsMovementToTheOrigin()
    {
        var first = new global::SSL_DetectionFrame();
        first.RobotsYellow.Add(new global::SSL_DetectionRobot { RobotId = 1, X = 200, Y = 300 });
        first.RobotsBlue.Add(new global::SSL_DetectionRobot { RobotId = 2, X = -200, Y = -300 });
        var missingCoordinates = new global::SSL_DetectionFrame();
        missingCoordinates.RobotsYellow.Add(new global::SSL_DetectionRobot { RobotId = 1 });
        missingCoordinates.RobotsBlue.Add(new global::SSL_DetectionRobot { RobotId = 2 });
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), new global::SSL_WrapperPacket { Detection = first }.ToByteArray()),
            Record(4, StartedAt.AddSeconds(3), new global::SSL_WrapperPacket { Detection = missingCoordinates }.ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.False(report.ActiveWindows.Single().CraneMoved);
        Assert.False(report.ActiveWindows.Single().TigersMoved);
    }

    /// <summary>末尾のレコードが途中で切れていると、そこまでの両チームの移動記録を残してもログは不完全として不合格にすることを確認します。</summary>
    [Fact]
    public void PartialRecordTailRetainsMotionEvidenceButCannotPassAcceptance()
    {
        var archive = CreateArchiveWithTrailingData(
            [0x01, 0x02],
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), MotionPacket(0, 0, 10, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(3), MotionPacket(20, 0, 30, 0).ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.False(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.True(report.PartialEvidencePreserved);
        Assert.True(report.ActiveWindows.Single().CraneMoved);
        Assert.True(report.ActiveWindows.Single().TigersMoved);
    }

    /// <summary>gzip の末尾情報が欠けていると、両チームの移動記録が残っていてもログは不完全として不合格にすることを確認します。</summary>
    [Fact]
    public void MissingGzipFooterCannotPassEvenWhenBothTeamsMoved()
    {
        var complete = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), MotionPacket(0, 0, 10, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(3), MotionPacket(20, 0, 30, 0).ToByteArray()));
        var truncated = complete[..^8];

        using var stream = new MemoryStream(truncated, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.False(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.True(report.PartialEvidencePreserved);
        Assert.True(report.ActiveWindows.Single().CraneMoved);
        Assert.True(report.ActiveWindows.Single().TigersMoved);
    }

    /// <summary>完全な gzip の後に余計なデータと複製した末尾情報があれば、両チームが移動してもログを不完全として扱うことを確認します。</summary>
    [Fact]
    public void TrailingBytesAndCopiedFooterCannotPassAsACompleteGzipMember()
    {
        var complete = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), MotionPacket(0, 0, 10, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(3), MotionPacket(20, 0, 30, 0).ToByteArray()));
        var trailing = new byte[complete.Length + 2 + 8];
        complete.CopyTo(trailing, 0);
        trailing[complete.Length] = 0x55;
        trailing[complete.Length + 1] = 0x66;
        complete.AsSpan(complete.Length - 8).CopyTo(trailing.AsSpan(complete.Length + 2));

        using var stream = new MemoryStream(trailing, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.False(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.True(report.ActiveWindows.Single().CraneMoved);
        Assert.True(report.ActiveWindows.Single().TigersMoved);
    }

    /// <summary>審判の指令番号が符号なし32ビットの範囲外ならプレー区間を開始せず、不合格とすることを確認します。</summary>
    [Fact]
    public void RefereeCounterOutsideUInt32RangeCannotOpenAnActiveWindow()
    {
        // Referee command=NORMAL_START (field 4), command_counter=0x1_0000_0000 (field 5).
        byte[] outOfRangeReferee = [0x20, 0x02, 0x28, 0x80, 0x80, 0x80, 0x80, 0x10];
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), outOfRangeReferee),
            Record(4, StartedAt.AddSeconds(2), MotionPacket(0, 0, 10, 0).ToByteArray()),
            Record(4, StartedAt.AddSeconds(3), MotionPacket(20, 0, 30, 0).ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.Empty(report.ActiveWindows);
    }

    /// <summary>同じフレーム内でロボット ID が重複しても移動の根拠にせず、両チームとも移動なしとすることを確認します。</summary>
    [Fact]
    public void MotionAcceptanceRejectsDuplicateRobotIdsWithinAFrame()
    {
        var duplicateFrame = new global::SSL_DetectionFrame();
        duplicateFrame.RobotsYellow.Add(new global::SSL_DetectionRobot { RobotId = 1, X = 0, Y = 0 });
        duplicateFrame.RobotsYellow.Add(new global::SSL_DetectionRobot { RobotId = 1, X = 1, Y = 0 });
        duplicateFrame.RobotsBlue.Add(new global::SSL_DetectionRobot { RobotId = 2, X = 0, Y = 0 });
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket(global::Referee.Types.Command.NormalStart, 7).ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), new global::SSL_WrapperPacket { Detection = duplicateFrame }.ToByteArray()));

        using var stream = new MemoryStream(archive, writable: false);
        var report = SslLogMotionAcceptanceVerifier.Read(stream);

        Assert.True(report.RecordStreamComplete);
        Assert.False(report.Passed);
        Assert.False(report.ActiveWindows.Single().CraneMoved);
        Assert.False(report.ActiveWindows.Single().TigersMoved);
    }

    /// <summary>Vision 検出がコンテナ起動の1秒前のため、起動4秒後も全入力の有効期限が切れた40秒後も、新しい3種類の記録が揃ったとは判定しないことを確認します。</summary>
    [Fact]
    public void RequiresAllThreeInputTypesToBeFreshWithinCurrentContainerGeneration()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket().ToByteArray()),
            Record(4, StartedAt.AddSeconds(-1), VisionPacket().ToByteArray()),
            Record(5, StartedAt.AddSeconds(3), TrackerPacket().ToByteArray()));

        var summary = Read(archive);

        Assert.False(summary.TryGetFreshEvidenceTime(
            StartedAt,
            StartedAt.AddSeconds(4),
            TimeSpan.FromSeconds(15),
            out _));
        Assert.False(summary.TryGetFreshEvidenceTime(
            StartedAt,
            StartedAt.AddSeconds(40),
            TimeSpan.FromSeconds(15),
            out _));
    }

    /// <summary>末尾の SSL レコードが不完全なら読み取りエラーを報告し、それ以前の完全な3種類の記録で鮮度を判定できることを確認します。</summary>
    [Fact]
    public void KeepsCompleteRecordsBeforeAnIncompleteSslRecordTail()
    {
        var completeArchive = CreateArchiveWithTrailingData(
            [0x01, 0x02],
            Record(3, StartedAt.AddSeconds(1), RefereePacket().ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), VisionPacket().ToByteArray()),
            Record(5, StartedAt.AddSeconds(3), TrackerPacket().ToByteArray()));

        var summary = Read(completeArchive);

        Assert.False(summary.ReachedDecompressedEof);
        Assert.Contains("partial record", summary.ReadFailure, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, summary.RefereeRecords);
        Assert.Equal(1, summary.VisionDetectionRecords);
        Assert.Equal(1, summary.VisionTrackerRecords);
        Assert.True(summary.TryGetFreshEvidenceTime(
            StartedAt,
            StartedAt.AddSeconds(4),
            TimeSpan.FromSeconds(15),
            out _));
    }

    /// <summary>追記で分割されたトラッカーの記録が揃うと1件として読み取り、次の追記を待ち続けてキャンセルで終了することを確認します。</summary>
    [Fact]
    public async Task LiveReaderCompletesSplitRecordAfterAppendAndWaitsForMore()
    {
        var archive = CreateArchive(
            Record(3, StartedAt.AddSeconds(1), RefereePacket().ToByteArray()),
            Record(4, StartedAt.AddSeconds(2), VisionPacket().ToByteArray()),
            Record(5, StartedAt.AddSeconds(3), TrackerPacket().ToByteArray()));
        var path = Path.Combine(Path.GetTempPath(), $"duck-ssl-log-{Guid.NewGuid():N}.log.gz");
        var splitOffset = 0;
        for (var candidate = 1; candidate < archive.Length - 8; candidate++)
        {
            var prefix = Read(archive[..candidate]);
            if (prefix.RefereeRecords == 1 && prefix.VisionDetectionRecords == 1 &&
                prefix.VisionTrackerRecords == 0 && prefix.ReadFailure is not null)
            {
                splitOffset = candidate;
                break;
            }
        }
        Assert.True(splitOffset > 0, "The fixture must split the compressed archive within the final tracker record.");

        var partialArchive = archive[..splitOffset];
        await File.WriteAllBytesAsync(path, partialArchive);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var latest = SslLogDecodedInputSummary.Empty;

        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var appendStream = new AppendWaitFileReadStream(file, path, cancellation.Token);
            var reader = Task.Run(() => SslLogRecordReader.ReadAppending(
                appendStream, summary => Volatile.Write(ref latest, summary), cancellation.Token));

            await WaitForSummaryConditionAsync(
                () => Volatile.Read(ref latest),
                summary => summary.RefereeRecords == 1 && summary.VisionDetectionRecords == 1 &&
                    summary.VisionTrackerRecords == 0,
                TimeSpan.FromSeconds(3));
            Assert.Equal(1, Volatile.Read(ref latest).RefereeRecords);
            Assert.Equal(1, Volatile.Read(ref latest).VisionDetectionRecords);
            Assert.Equal(0, Volatile.Read(ref latest).VisionTrackerRecords);

            await using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                await writer.WriteAsync(archive[splitOffset..]);
                await writer.FlushAsync();
            }

            await WaitForSummaryConditionAsync(
                () => Volatile.Read(ref latest),
                summary => summary.VisionTrackerRecords == 1,
                TimeSpan.FromSeconds(3));
            Assert.False(reader.IsCompleted, "The append reader must wait at the current file end after decoding the appended record.");
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SslLogDecodedInputSummary Read(byte[] archive)
    {
        using var stream = new MemoryStream(archive, writable: false);
        return SslLogRecordReader.Read(stream);
    }

    private static SimulatorPlacementDispatchEvidence PlacementDispatch(ulong? packetTimestamp) => new(
        "run-a",
        10,
        StartedAt.AddSeconds(2),
        StartedAt.AddSeconds(2.1),
        "BallPlacementYellow",
        4,
        packetTimestamp,
        "NormalFirstHalf",
        "DirectFreeBlue",
        0,
        1,
        "BallPlacement",
        "BallPlacement",
        "NORMAL_FIRST_HALF",
        "DIRECT",
        "BLUE",
        "YELLOW",
        0,
        1,
        0,
        0);

    private static async Task WaitForSummaryConditionAsync(
        Func<SslLogDecodedInputSummary> getSummary,
        Func<SslLogDecodedInputSummary, bool> condition,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var summary = getSummary();
            if (condition(summary))
                return;
            await Task.Delay(25);
        }
        throw new TimeoutException("The live SSL reader did not publish a complete record from each required type.");
    }

    private static byte[] CreateArchive(params (int Type, DateTimeOffset AtUtc, byte[] Payload)[] records)
        => CreateArchiveWithTrailingData([], records);

    private static byte[] CreateArchiveWithTrailingData(
        byte[] trailingData,
        params (int Type, DateTimeOffset AtUtc, byte[] Payload)[] records)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write("SSL_LOG_FILE"u8);
            WriteInt32(gzip, 1);
            foreach (var record in records)
            {
                WriteInt64(gzip, (record.AtUtc - DateTimeOffset.UnixEpoch).Ticks * 100);
                WriteInt32(gzip, record.Type);
                WriteInt32(gzip, record.Payload.Length);
                gzip.Write(record.Payload);
            }
            gzip.Write(trailingData);
        }
        return output.ToArray();
    }

    private static (int Type, DateTimeOffset AtUtc, byte[] Payload) Record(
        int type,
        DateTimeOffset atUtc,
        byte[] payload) => (type, atUtc, payload);

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static global::Referee RefereePacket(
        global::Referee.Types.Command command = global::Referee.Types.Command.Stop,
        uint counter = 1) => new()
    {
        PacketTimestamp = 1,
        Command = command,
        CommandCounter = counter,
    };

    private static global::SSL_WrapperPacket MotionPacket(float yellowX, float yellowY, float blueX, float blueY)
    {
        var frame = new global::SSL_DetectionFrame();
        frame.RobotsYellow.Add(new global::SSL_DetectionRobot { RobotId = 1, X = yellowX, Y = yellowY });
        frame.RobotsBlue.Add(new global::SSL_DetectionRobot { RobotId = 2, X = blueX, Y = blueY });
        return new global::SSL_WrapperPacket { Detection = frame };
    }

    private static byte[] SplitMotionPackets(float yellowX, float blueX)
    {
        var yellowFrame = new global::SSL_DetectionFrame();
        yellowFrame.RobotsYellow.Add(new global::SSL_DetectionRobot { RobotId = 1, X = yellowX, Y = 0 });
        var blueFrame = new global::SSL_DetectionFrame();
        blueFrame.RobotsBlue.Add(new global::SSL_DetectionRobot { RobotId = 2, X = blueX, Y = 0 });

        return new global::SSL_WrapperPacket { Detection = yellowFrame }.ToByteArray()
            .Concat(new global::SSL_WrapperPacket { Detection = blueFrame }.ToByteArray())
            .ToArray();
    }

    private static byte[] AddUnknownWrapperField(byte[] packet) =>
        [.. packet, 0xa0, 0x06, 0x07];

    private static global::SSL_WrapperPacket VisionPacket(params global::SSL_DetectionBall[] balls)
    {
        var frame = new global::SSL_DetectionFrame
        {
            FrameNumber = 1,
            TCapture = 1,
            TSent = 1,
            CameraId = 0,
        };
        frame.Balls.AddRange(balls);
        return new global::SSL_WrapperPacket { Detection = frame };
    }

    private static global::TrackerWrapperPacket TrackerPacket() => new()
    {
        Uuid = "test-source",
        TrackedFrame = new global::TrackedFrame { FrameNumber = 1, Timestamp = 1 },
    };
}
