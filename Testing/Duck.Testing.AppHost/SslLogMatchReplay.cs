using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Duck.Testing.AppHost;

/// <summary>確定した SSL ログから再生に必要な数値と列挙値だけを一試合の JSON に取り出す。</summary>
internal sealed class SslLogMatchReplay
{
    private readonly List<(DateTimeOffset At, object Row)> observations = [];
    private readonly Dictionary<(string Uuid, string Name), string> sources = [];
    private readonly SortedDictionary<uint, double[]?> cameras = [];
    private double[]? field;
    private DateTimeOffset? firstPosition;
    private bool hasPositionSequence;
    private (DateTimeOffset At, global::Referee Packet)? lastReferee;

    internal static void Write(Stream archive, Stream output, string runId, string commit, JsonElement result)
    {
        if (!Regex.IsMatch(runId, @"\Agha-[0-9]{1,20}-[0-9]{1,8}\z") ||
            !Regex.IsMatch(commit, @"\A[0-9a-f]{40}\z"))
            throw new InvalidDataException("Invalid workflow identity.");

        var match = new SslLogMatchReplay();
        var evidence = SslLogRecordReader.ReadPackets(archive, (at, _, message, _) =>
        {
            switch (message)
            {
                case global::Referee { HasCommand: true, HasCommandCounter: true } referee:
                    match.AddReferee(at, referee);
                    break;
                case global::SSL_WrapperPacket vision:
                    match.AddVision(at, vision);
                    break;
                case global::TrackerWrapperPacket { TrackedFrame: { } frame } tracker:
                    match.AddTracker(at, tracker, frame);
                    break;
            }
            if (match.observations.Count > 500_000)
                throw new InvalidDataException("Replay exceeds the upload limit.");
        });

        if (!evidence.ReachedDecompressedEof || evidence.ReadFailure is not null ||
            !match.hasPositionSequence || match.lastReferee is not { } last)
            throw new InvalidDataException("Replay needs a complete archive, referee and positions.");
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("fullMatchPassed", out var passed) ||
            passed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Missing match status.");
        if (passed.GetBoolean() && (last.Packet.Stage != global::Referee.Types.Stage.PostGame ||
            !ScoreMatches(result, "finalBlueScore", last.Packet.Blue) ||
            !ScoreMatches(result, "finalYellowScore", last.Packet.Yellow)))
            throw new InvalidDataException("Final referee packet does not match the match result.");

        JsonSerializer.Serialize(output, new
        {
            run_id = runId,
            source_commit = commit,
            time_origin_utc = match.observations.Min(row => row.At).UtcDateTime,
            position_unit = "m",
            frame_hold_s = 0.20,
            summary_ja = passed.GetBoolean() ? "Linux 短縮試合" : "Linux 短縮試合（未完走または判定失敗）",
            match_settings = new
            {
                vision_field_m = match.field,
                vision_camera_layout = match.cameras.Select(camera => new { id = camera.Key, xyz_m = camera.Value }),
            },
            observations = match.observations.OrderBy(row => row.At).Select(row => row.Row),
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
    }

    private static bool ScoreMatches(JsonElement result, string key, global::Referee.Types.TeamInfo? team) =>
        team is { HasScore: true } && result.TryGetProperty(key, out var score) &&
        score.ValueKind == JsonValueKind.Number && score.TryGetUInt32(out var expected) && expected == team.Score;

    private static object? Stats(global::Referee.Types.TeamInfo? team) => team is null ? null : new
    {
        score = team.HasScore ? (uint?)team.Score : null,
        fouls = team.HasFoulCounter ? (uint?)team.FoulCounter : null,
        red_cards = team.HasRedCards ? (uint?)team.RedCards : null,
        yellow_cards = team.HasYellowCards ? (uint?)team.YellowCards : null,
    };

    private void AddReferee(DateTimeOffset at, global::Referee packet)
    {
        if (lastReferee is null || lastReferee.Value.At <= at)
            lastReferee = (at, packet);

        observations.Add((at, new
        {
            utc = at.UtcDateTime,
            kind = "gc_command",
            counter = packet.CommandCounter,
            command = JsonNamingPolicy.SnakeCaseUpper.ConvertName(packet.Command.ToString()),
            stage = packet.HasStage ? JsonNamingPolicy.SnakeCaseUpper.ConvertName(packet.Stage.ToString()) : null,
            team_stats = new { blue = Stats(packet.Blue), yellow = Stats(packet.Yellow) },
            designated_xy_m = packet.DesignatedPosition is { HasX: true, HasY: true } target && Valid(target.X, target.Y, 1000)
                ? new[] { target.X / 1000d, target.Y / 1000d } : null,
        }));
    }

    private void AddVision(DateTimeOffset at, global::SSL_WrapperPacket packet)
    {
        if (packet.Geometry is { } geometry)
        {
            if (geometry.Field is { FieldLength: > 0 and <= 200_000, FieldWidth: > 0 and <= 200_000 } size)
                field = [size.FieldLength / 1000d, size.FieldWidth / 1000d];
            foreach (var c in geometry.Calib)
                if (c.HasCameraId && c.HasDerivedCameraWorldTx && c.HasDerivedCameraWorldTy && c.HasDerivedCameraWorldTz &&
                    Valid(c.DerivedCameraWorldTx, c.DerivedCameraWorldTy, 1000) && Math.Abs(c.DerivedCameraWorldTz) <= 200_000)
                    cameras[c.CameraId] = [c.DerivedCameraWorldTx / 1000d, c.DerivedCameraWorldTy / 1000d, c.DerivedCameraWorldTz / 1000d];
        }
        if (packet.Detection is not { HasCameraId: true } frame)
            return;

        cameras.TryAdd(frame.CameraId, null);
        double?[][] Robots(IEnumerable<global::SSL_DetectionRobot> robots) => robots
            .Where(r => r.HasX && r.HasY && Valid(r.X, r.Y, 1000))
            .Select(r => new double?[] { r.HasRobotId && r.RobotId <= 31 ? r.RobotId : null,
                r.X / 1000d, r.Y / 1000d, r.HasOrientation && Math.Abs(r.Orientation) <= 2 * Math.PI ? r.Orientation : null, frame.CameraId })
            .ToArray();
        var yellow = Robots(frame.RobotsYellow);
        var blue = Robots(frame.RobotsBlue);
        var balls = frame.Balls.Where(b => b.HasX && b.HasY && Valid(b.X, b.Y, 1000))
            .Select(b => new[] { b.X / 1000d, b.Y / 1000d, frame.CameraId }).ToArray();
        if (yellow.Length + blue.Length + balls.Length > 0)
            NotePosition(at);
        observations.Add((at, new
        {
            utc = at.UtcDateTime, kind = "tracker_frame", tracker_source = "Vision（生座標）",
            vision_camera_id = frame.CameraId, vision_cameras = 1,
            vision_yellow_robots = yellow, vision_blue_robots = blue, vision_balls = balls,
        }));
    }

    private void AddTracker(DateTimeOffset at, global::TrackerWrapperPacket source, global::TrackedFrame frame)
    {
        // UUID は同じ送信元を束ねるためだけに使う。送信者名から運用中のエンジンを推測しない。
        var key = (source.Uuid, string.IsNullOrWhiteSpace(source.Uuid) ? source.SourceName : "");
        if (!sources.TryGetValue(key, out var label))
        {
            label = string.IsNullOrWhiteSpace(source.Uuid) && string.IsNullOrWhiteSpace(source.SourceName)
                ? "送信元情報なし" : $"送信元不明 {sources.Count + 1}";
            sources.Add(key, label);
        }
        double[][] Robots(global::Team team) => frame.Robots
            .Where(r => r.RobotId is { HasId: true, Id: <= 31 } id && id.Team == team &&
                r.Pos is { HasX: true, HasY: true } p && Valid(p.X, p.Y, 1) && (!r.HasVisibility || r.Visibility > 0))
            .Select(r => r.HasOrientation && Math.Abs(r.Orientation) <= 2 * Math.PI
                ? new double[] { r.RobotId.Id, r.Pos.X, r.Pos.Y, r.Orientation }
                : new double[] { r.RobotId.Id, r.Pos.X, r.Pos.Y })
            .ToArray();
        var yellow = Robots(global::Team.Yellow);
        var blue = Robots(global::Team.Blue);
        var ball = frame.Balls.FirstOrDefault(b => b.Pos is { HasX: true, HasY: true } p &&
            Valid(p.X, p.Y, 1) && (!b.HasVisibility || b.Visibility > 0));
        if (yellow.Length + blue.Length > 0 || ball is not null)
            NotePosition(at);
        observations.Add((at, new
        {
            utc = at.UtcDateTime, kind = "tracker_frame", tracker_source = label,
            tracker_frame = frame.HasFrameNumber ? (uint?)frame.FrameNumber : null,
            yellow_robot_xy_m = yellow, blue_robot_xy_m = blue,
            ball_xy_m = ball is null ? null : new[] { ball.Pos.X, ball.Pos.Y },
        }));
    }

    private void NotePosition(DateTimeOffset at)
    {
        firstPosition ??= at;
        hasPositionSequence |= firstPosition != at;
    }

    private static bool Valid(float x, float y, int unitsPerMetre) =>
        Math.Abs(x) <= 200 * unitsPerMetre && Math.Abs(y) <= 200 * unitsPerMetre;
}
