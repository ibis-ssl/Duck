using System.Globalization;
using System.Text.Json;
using Fizzy.McapSharp;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;
using Tracker.Core.Robots;

namespace Tracker.CaptureReplay;

// 各カメラの生データから 1 機体だけを抜き出し、共通の手動時計へ載せる。受信順の入替えや補間はしない。
internal static class RobotCaptureInput
{
    internal static IEnumerable<ComparisonStep> Read(string path, string robot)
    {
        if (robot.Length < 2 || robot[0] is not ('B' or 'Y')
            || !uint.TryParse(robot.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            throw new InvalidDataException("機体は B0（青 0 番）や Y3（黄 3 番）の形式で指定してください。");
        }

        var team = robot[..1];
        long queryNs = 0;
        var index = 0;
        var seen = false;
        foreach (var packet in ReadPackets(path))
        {
            if (packet.Detection is not { } frame)
            {
                continue;
            }

            index++;
            var source = checked((long)Math.Round(frame.TCapture * 1e9, MidpointRounding.AwayFromZero));
            if (source <= 0 || !frame.HasCameraId || frame.CameraId > int.MaxValue)
            {
                throw new InvalidDataException($"撮影 {index} の撮影時刻またはカメラ番号が不正です。");
            }
            queryNs = Math.Max(queryNs, source);

            RobotSample? sample = null;
            var detections = team == "B" ? frame.RobotsBlue : frame.RobotsYellow;
            foreach (var detection in detections)
            {
                if (!detection.HasRobotId || detection.RobotId != id)
                {
                    continue;
                }
                if (sample is not null || !detection.HasX || !detection.HasY || !detection.HasOrientation
                    || !float.IsFinite(detection.X) || !float.IsFinite(detection.Y) || !float.IsFinite(detection.Orientation))
                {
                    throw new InvalidDataException($"撮影 {index} の {robot} は重複または座標・向きの欠落があり、単一観測として扱えません。");
                }

                seen = true;
                sample = new RobotSample(source, (int)frame.CameraId,
                    new(detection.X, detection.Y, 0, 0, detection.Orientation, 0));
            }
            yield return new ComparisonStep(robot, index, queryNs, team, id, sample);
        }
        if (!seen)
        {
            throw new InvalidDataException($"録画に {robot} の有効な観測がありません。");
        }
    }

    private static IEnumerable<SSL_WrapperPacket> ReadPackets(string path)
    {
        if (path.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase))
        {
            return VisionPacketCaptureReader.ReadRecords(path).Select(record => record.ParsePacket());
        }
        if (!path.EndsWith(".mcap", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("録画には .mcap または .jsonl.gz を指定してください。");
        }

        var reader = new McapReaderFactory(Path.GetFullPath(path));
        _ = reader.Validate();
        if (reader.ReadChannels().Any(channel => channel.Topic == "/match/vision"))
        {
            return ReadMatch(reader);
        }

        return RecordingMcapReader.Read(path).RawPackets.Select(packet => SSL_WrapperPacket.Parser.ParseFrom(packet.Payload));
    }

    private static IEnumerable<SSL_WrapperPacket> ReadMatch(McapReaderFactory reader)
    {
        var complete = false;
        foreach (var message in reader.ReadMessages(new McapMessageFilter()))
        {
            if (message.Channel.Topic is not ("/match/vision" or "/match/manifest"))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(message.Data);
            var row = doc.RootElement;
            if (row.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("試合録画の行がオブジェクトではありません。");
            }
            if (message.Channel.Topic == "/match/manifest")
            {
                complete = row.TryGetProperty("completionStatus", out var status) && status.ValueKind == JsonValueKind.String && status.ValueEquals("complete");
                continue;
            }
            if (!row.TryGetProperty("payloadBase64", out var payload) || payload.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("試合録画の /match/vision に元の Vision パケットがありません。");
            }
            yield return SSL_WrapperPacket.Parser.ParseFrom(payload.GetBytesFromBase64());
        }

        if (!complete)
        {
            throw new InvalidDataException("未完了の試合録画は比較できません。");
        }
    }
}
