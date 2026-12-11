using System.Text.Json;
using Duck.Testing.DevelopmentUdpTransfer;
using Google.Protobuf;

namespace Tracker.Tests;

public sealed class WindowsMatchRecordingTests
{
    [Fact]
    public void DefaultWindowsRecordingListIncludesAllFiveFeedEndpoints()
    {
        Assert.Equal(new[]
        {
            ("vision", "ssl-vision", 10020),
            ("tracker", "ibis", 11010),
            ("tracker", "tigers", 11011),
            ("tracker", "er-force", 11012),
            ("referee", "game-controller", 11003),
        }, WindowsMatchRecording.Feeds.Select(feed => (feed.Kind, feed.Source, feed.Endpoint.Port)));
    }

    [Theory]
    [InlineData("ibis")]
    [InlineData("tigers")]
    [InlineData("er-force")]
    public void SameTeamIdInDifferentFeedsKeepsItsSourceAndMeasuredPose(string source)
    {
        var feed = WindowsMatchRecording.Feeds.Single(f => f.Source == source);
        var frame = new TrackedFrame { FrameNumber = 25 };
        frame.Robots.Add(new TrackedRobot
        {
            RobotId = new RobotId { Team = Team.Blue, Id = 3 },
            Pos = new Vector2 { X = -0.5f, Y = 0.75f },
            Orientation = -1.25f,
        });
        var packet = new TrackerWrapperPacket { TrackedFrame = frame };
        var bytes = packet.ToByteArray();
        var utc = new DateTimeOffset(2026, 12, 12, 1, 0, 0, TimeSpan.Zero);
        var json = JsonSerializer.SerializeToElement(WindowsMatchRecording.Decode(feed, bytes, utc));
        Assert.Equal(source, json.GetProperty("source").GetString());
        Assert.Equal(utc, json.GetProperty("receivedUtc").GetDateTimeOffset());
        Assert.Equal(Convert.ToBase64String(bytes), json.GetProperty("payloadBase64").GetString());
        var pose = Assert.Single(json.GetProperty("robots").EnumerateArray());
        Assert.Equal("Blue", pose.GetProperty("team").GetString());
        Assert.Equal(-1.25f, pose.GetProperty("orientation").GetSingle());
    }

    [Fact]
    public void InvalidDatagramIsPreservedWithoutCreatingAReplayFrame()
    {
        var packet = new byte[] { 0xFF };
        var feed = WindowsMatchRecording.Feeds.Single(f => f.Source == "tigers");
        var json = JsonSerializer.SerializeToElement(WindowsMatchRecording.Decode(feed, packet, DateTimeOffset.UnixEpoch));
        Assert.Equal("tracker_unparsed", json.GetProperty("kind").GetString());
        Assert.Equal(Convert.ToBase64String(packet), json.GetProperty("payloadBase64").GetString());
        Assert.False(json.TryGetProperty("robots", out _));
    }
}
