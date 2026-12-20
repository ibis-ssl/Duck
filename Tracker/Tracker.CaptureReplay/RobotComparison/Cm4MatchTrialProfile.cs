using System.Text.Json;
using static Tracker.CaptureReplay.Cm4MatchTape;

namespace Tracker.CaptureReplay;

// 機体ごとの採点を始める前に、採取済みの Vision に試走の前提がそろっているか確かめる。
internal static class Cm4MatchTrialProfile
{
    private readonly record struct FieldSize(int Length, int Width);

    internal static int Run(string path, TextWriter output)
    {
        var frames = new SortedDictionary<uint, int>();
        var unknownCameraFrames = 0;
        var hasExpectedSize = false;
        var hasIncompleteSize = false;
        FieldSize? firstWrongSize = null;
        foreach (var packet in Read(path))
        {
            if (packet.Port != VisionPort) continue;

            var vision = SSL_WrapperPacket.Parser.ParseFrom(packet.Data.Span);
            if (vision.Detection is { } detection)
            {
                if (detection.HasCameraId && detection.CameraId <= 1)
                {
                    frames[detection.CameraId] = frames.GetValueOrDefault(detection.CameraId) + 1;
                }
                else
                {
                    unknownCameraFrames++;
                }
            }

            if (vision.Geometry is not { } geometry) continue;
            if (geometry.Field is not { HasFieldLength: true, HasFieldWidth: true } field)
            {
                hasIncompleteSize = true;
            }
            else if (field is { FieldLength: 9000, FieldWidth: 6000 })
            {
                hasExpectedSize = true;
            }
            else
            {
                firstWrongSize ??= new FieldSize(field.FieldLength, field.FieldWidth);
            }
        }

        var (exitCode, result) = (frames.Count, unknownCameraFrames, firstWrongSize, hasExpectedSize, hasIncompleteSize) switch
        {
            (not 2, _, _, _, _) or (_, > 0, _, _, _) => (4, "wrong_camera_profile"),
            (_, _, not null, _, _) => (5, "wrong_field_geometry"),
            (_, _, _, false, _) or (_, _, _, _, true) => (5, "unknown_field_geometry"),
            _ => (0, "verified_profile"),
        };
        output.WriteLine(JsonSerializer.Serialize(new
        {
            result,
            framesPerCamera = frames,
            unknownCameraFrames,
            wrongFieldMm = firstWrongSize is { } wrong ? new { length = wrong.Length, width = wrong.Width } : null,
        }));
        return exitCode;
    }
}
