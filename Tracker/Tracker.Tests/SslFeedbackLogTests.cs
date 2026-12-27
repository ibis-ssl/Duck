using System.Buffers.Binary;
using System.Text;
using Google.Protobuf;
using SslGameLog;
using Tracker.CaptureReplay;
using Tracker.Core;
using Xunit;

namespace Tracker.Tests;

public sealed class SslFeedbackLogTests
{
    private const long Stamp = 1_797_792_560_533_200_835;
    private static readonly byte[] Json = Encoding.UTF8.GetBytes(
        "{\"bag\":\"example.mcap\",\"feedback_message\":1,\"log_ns\":\"1797792560540000000\",\"received_ns\":\"1797792560533200835\",\"robot_id\":8,\"data\":{\"robot_id\":8,\"odom_speed\":[3,4]}}");

    [Fact]
    public void ConvertedRosRecordRetainsIdentityTimeAndValues()
    {
        using var source = new MemoryStream();
        Header(source);
        WriteRecord(source, 1, Stamp, Envelope("ros2.crane.robot_feedback.json", Json));
        End(source);
        source.Position = 0;
        var record = Assert.Single(SslFeedbackLogReader.ReadEntries(source)).Record!;
        Assert.Equal(Stamp, record.ReceiverTimestampNs);
        Assert.Equal(1u, record.TeamColor);
        Assert.Equal(8u, record.RobotNumber);
        Assert.True(record.TryReadRosFeedback(out var ros));
        Assert.Equal(Stamp, ros!.ReceivedTimestampNs);
        Assert.Equal(5d, ros.OdomSpeedMps);
        Assert.Equal(8u, ros.Data.GetProperty("robot_id").GetUInt32());
    }

    [Fact]
    public void UnknownKindAndInvalidEnvelopeAreSkippedButOtherRecordsRemain()
    {
        using var source = new MemoryStream();
        Header(source);
        WriteRecord(source, 2, Stamp, [1, 2]);
        WriteRecord(source, 1, Stamp, [1, 2]);
        WriteRecord(source, 1, Stamp, Envelope("cm4.raw", new byte[128]));
        WriteRecord(source, 1, Stamp, Envelope("ros2.crane.robot_feedback.json", Json));
        End(source);
        source.Position = 0;
        var records = SslFeedbackLogReader.ReadEntries(source).ToArray();
        Assert.Equal("unknown-record-kind", records[0].SkipReason);
        Assert.Equal("invalid-feedback-record", records[1].SkipReason);
        Assert.False(records[2].Record!.TryReadRosFeedback(out _));
        Assert.True(records[3].Record!.TryReadRosFeedback(out _));
    }

    [Fact]
    public void MissingEndMarkerIsRejected()
    {
        using var source = new MemoryStream();
        Header(source);
        WriteRecord(source, 1, Stamp, Envelope("ros2.crane.robot_feedback.json", Json));
        source.Position = 0;
        Assert.Throws<EndOfStreamException>(() => SslFeedbackLogReader.ReadEntries(source).ToArray());
    }

    [Fact]
    public void ComparisonUsesOnlyFreshPastFeedbackAndDoesNotInventTrack()
    {
        var root = Path.Combine(Path.GetTempPath(), "ssl-feedback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var capture = Path.Combine(root, "match.log.gz");
            File.WriteAllBytes(capture, []);
            using (var f = File.Create(Path.Combine(root, "match.feedback")))
            {
                Header(f);
                WriteRecord(f, 1, Stamp, Envelope("ros2.crane.robot_feedback.json", Json));
                End(f);
            }

            var comparer = FeedbackReplayComparison.Open(capture, null)!;
            TrackerFrame Frame(uint id, long receive, bool track)
            {
                var d = new SSL_DetectionFrame { FrameNumber=id, CameraId=0, TCapture=id };
                comparer.RecordInput(new VisionPacketCaptureRecord(DateTimeOffset.UnixEpoch.AddTicks(receive / 100), null, [], receive),
                    new SSL_WrapperPacket { Detection=d });
                return new TrackerFrame
                {
                    SourceDetections = [new TrackerSourceDetectionFrame { SourceFrameNumber=id, CameraId=0, EventTimestampNs=id*1_000_000_000L }],
                    Robots = track ? [new TrackedRobotState { Team=TrackerTeam.Yellow, RobotId=8, VXMmPerS=3000, VYMmPerS=4000 }] : []
                };
            }

            var before = Frame(1, Stamp - 100_000_000, true);
            // Same 100ns DateTimeOffset tick as feedback, but 1ns later.
            var fresh = Frame(2, Stamp + 1, true);
            var missing = Frame(3, Stamp + 2, false);
            var stale = Frame(4, Stamp + 120_000_000, true);
            // Even if committed after 120ms, the first frame's source receive time is before feedback.
            comparer.Observe(before);
            comparer.Observe(fresh);
            comparer.Observe(missing);
            comparer.Observe(stale);
            using var output = new StringWriter();
            comparer.WriteSummary(output);
            Assert.Contains("records=1 rosDecoded=1 skipped=0 matchedRobotFrames=1 freshFeedbackWithoutTrack=1", output.ToString());
            Assert.Contains("feedbackSpeedDifferenceMps samples=1 median=0.0000", output.ToString());
            Assert.Contains("feedbackUsedForCorrection=false", output.ToString());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void LargeUnknownRecordDoesNotDiscardFollowingRecord()
    {
        using var source = new MemoryStream();
        Header(source);
        source.WriteByte(0x42);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, 16 * 1024 * 1024 + 1);
        source.Write(length);
        source.Position += 16 * 1024 * 1024 + 1;
        WriteRecord(source, 1, Stamp, Envelope("ros2.crane.robot_feedback.json", Json));
        End(source);
        source.Position = 0;
        var entries = SslFeedbackLogReader.ReadEntries(source).ToArray();
        Assert.Equal("unknown-record-kind", entries[0].SkipReason);
        Assert.True(entries[1].Record!.TryReadRosFeedback(out _));
    }

    [Fact]
    public void InvalidAutoSidecarKeepsVisionReadableAndExplicitSidecarFailsClearly()
    {
        var root = Path.Combine(Path.GetTempPath(), "ssl-feedback-invalid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var capture = Path.Combine(root, "match.log");
            File.WriteAllBytes(capture, [.. "SSL_LOG_FILE"u8, 0, 0, 0, 1]);
            var sidecar = Path.Combine(root, "match.feedback");
            File.WriteAllBytes(sidecar, [1, 2, 3]);
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, CaptureReplayCommand.Run(["--capture", capture, "--max-details", "0"], output, error));
            Assert.Contains("packets=0", output.ToString());
            Assert.Contains("帰還ログを同期できません", error.ToString());
            output.GetStringBuilder().Clear();
            error.GetStringBuilder().Clear();
            Assert.Equal(2, CaptureReplayCommand.Run(["--capture", capture, "--feedback", sidecar], output, error));
            Assert.Contains("帰還ログを同期できません", error.ToString());
            Assert.DoesNotContain("packets=", output.ToString());
        }
        finally { Directory.Delete(root, true); }
    }


    private static void Header(Stream sink) => sink.Write([.. "IBISFBLG"u8, 0, 0, 0, 1]);
    private static void End(Stream sink) => sink.Write([0x7f, 0, 0, 0, 0]);

    private static byte[] Envelope(string format, byte[] json)
    {
        using var mem = new MemoryStream();
        using (var w = new CodedOutputStream(mem, leaveOpen: true))
        {
            w.WriteTag(10); w.WriteString("ibis-ssl.matchlog.feedback");
            w.WriteTag(16); w.WriteUInt32(1);
            w.WriteTag(26); w.WriteString(format);
            w.WriteTag(32); w.WriteUInt32(1);
            w.WriteTag(40); w.WriteUInt32(0);
            w.WriteTag(50); w.WriteString("rosbag/example.mcap");
            w.WriteTag(56); w.WriteUInt32(1);
            w.WriteTag(64); w.WriteUInt32(8);
            w.WriteTag(82); w.WriteBytes(ByteString.CopyFrom(json));
            w.Flush();
        }
        return mem.ToArray();
    }

    private static void WriteRecord(Stream output, byte kind, long time, byte[] payload)
    {
        Span<byte> head = stackalloc byte[13];
        head[0] = kind;
        BinaryPrimitives.WriteUInt32BigEndian(head[1..], (uint)(8 + payload.Length));
        BinaryPrimitives.WriteInt64BigEndian(head[5..], time);
        output.Write(head);
        output.Write(payload);
    }
}
