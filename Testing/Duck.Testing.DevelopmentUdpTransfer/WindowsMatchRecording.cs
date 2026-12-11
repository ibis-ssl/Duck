using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Google.Protobuf;

namespace Duck.Testing.DevelopmentUdpTransfer;

/// <summary>Windows開発試合の同一名前空間を、試合制御と独立した受信専用ソケットで記録する。</summary>
internal static class WindowsMatchRecording
{
    internal const string DirectoryVariable = UdpTransfer.WindowsMatchRecordingDirectoryVariable;
    private static readonly IPAddress VisionGroup = IPAddress.Parse("224.5.23.2");

    internal static IReadOnlyList<RecordingFeed> Feeds { get; } =
    [
        new("vision", "ssl-vision", UdpTransfer.Vision),
        new("tracker", "ibis", UdpTransfer.Tracker),
        new("tracker", "tigers", new(VisionGroup, 11011)),
        new("tracker", "er-force", new(VisionGroup, 11012)),
        new("referee", "game-controller", new(IPAddress.Parse("224.5.23.1"), 11003)),
    ];

    internal static async Task CaptureAsync(
        string directory, IPAddress interfaceAddress, CancellationToken cancellationToken)
    {
        var partial = Path.Combine(directory, "match-capture.jsonl.partial");
        var completed = Path.Combine(directory, "match-capture.jsonl");
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var counts = new long[Feeds.Count];
        StreamWriter? writer = null;
        var sockets = new List<UdpClient>();
        try
        {
            writer = new StreamWriter(new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false), 65536);
            var sync = new object();
            void Write(object record)
            {
                lock (sync)
                    writer.WriteLine(JsonSerializer.Serialize(record));
            }
            Write(new { kind = "observer_started", utc = DateTimeOffset.UtcNow,
                feeds = Feeds.Select(f => new { f.Kind, f.Source, port = f.Endpoint.Port }) });
            for (var i = 0; i < Feeds.Count; i++)
            {
                var socket = UdpTransfer.ListenMulticast(Feeds[i].Endpoint, interfaceAddress);
                sockets.Add(socket);
                socket.Client.ReceiveBufferSize = 1 << 20;
            }
            var tasks = Feeds.Select((feed, i) => ReceiveAsync(feed, sockets[i], i)).ToArray();
            await Task.WhenAny(tasks);
            await stopping.CancelAsync();
            await Task.WhenAll(tasks);
            var allReceived = counts.All(n => n > 0);
            Write(new { kind = "observer_stopped", utc = DateTimeOffset.UtcNow, allReceived, counts =
                Feeds.Select((feed, i) => new { feed.Kind, feed.Source, count = counts[i] }) });
            await writer.DisposeAsync();
            writer = null;
            if (allReceived)
                File.Move(partial, completed);
            else
                Console.Error.WriteLine("Match recording incomplete: one or more configured feeds returned no packets. See match-capture.jsonl.partial.");

            async Task ReceiveAsync(RecordingFeed feed, UdpClient socket, int index)
            {
                try
                {
                    while (true)
                    {
                        var packet = await socket.ReceiveAsync(stopping.Token);
                        var utc = DateTimeOffset.UtcNow;
                        Write(Decode(feed, packet.Buffer, utc));
                        Interlocked.Increment(ref counts[index]);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Match recording did not finish: {ex.Message}");
        }
        finally
        {
            await stopping.CancelAsync();
            foreach (var socket in sockets)
                socket.Dispose();
            if (writer is not null)
            {
                try { await writer.DisposeAsync(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not flush the partial match recording: {ex.Message}");
                }
            }
        }
    }

    internal static object Decode(RecordingFeed feed, byte[] bytes, DateTimeOffset at)
    {
        var raw = Convert.ToBase64String(bytes);
        try
        {
            switch (feed.Kind)
            {
                case "vision":
                    var vision = SSL_WrapperPacket.Parser.ParseFrom(bytes);
                    return new { kind = "vision", source = feed.Source, receivedUtc = at,
                        frame = vision.Detection?.FrameNumber, payloadBase64 = raw };
                case "tracker":
                    var wrapped = TrackerWrapperPacket.Parser.ParseFrom(bytes);
                    if (wrapped.TrackedFrame is not { } track)
                        return new { kind = "tracker_unparsed", source = feed.Source, receivedUtc = at, payloadBase64 = raw };
                    return new { kind = "tracker", source = feed.Source, receivedUtc = at, frame = track.FrameNumber,
                        balls = track.Balls.Where(b => b.Pos is not null && float.IsFinite(b.Pos.X) && float.IsFinite(b.Pos.Y))
                            .Select(b => new { x = b.Pos.X, y = b.Pos.Y, visibility = b.HasVisibility ? Finite(b.Visibility) : null }),
                        robots = track.Robots.Where(r => r.RobotId is not null && r.Pos is not null &&
                                float.IsFinite(r.Pos.X) && float.IsFinite(r.Pos.Y))
                            .Select(r => new { id = r.RobotId.Id, team = r.RobotId.Team.ToString(), x = r.Pos.X,
                                y = r.Pos.Y, orientation = Finite(r.Orientation) }), payloadBase64 = raw };
                case "referee":
                    var r = Referee.Parser.ParseFrom(bytes);
                    return new { kind = "referee", source = feed.Source, receivedUtc = at,
                        counter = r.CommandCounter, command = r.Command.ToString(), stage = r.Stage.ToString(),
                        stageTimeLeftUs = r.StageTimeLeft, packetTimestamp = r.PacketTimestamp,
                        designatedPosition = r.DesignatedPosition is { } pos ? new { x = Finite(pos.X), y = Finite(pos.Y) } : null,
                        payloadBase64 = raw };
                default:
                    throw new ArgumentException("Unknown recording feed.");
            }
        }
        catch (InvalidProtocolBufferException)
        {
            return new { kind = feed.Kind + "_unparsed", source = feed.Source, receivedUtc = at, payloadBase64 = raw };
        }
    }

    private static float? Finite(float value) => float.IsFinite(value) ? value : null;

    internal sealed record RecordingFeed(string Kind, string Source, IPEndPoint Endpoint);
}
