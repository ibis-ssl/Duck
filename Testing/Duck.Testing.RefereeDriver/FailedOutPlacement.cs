using System.Text.Json;

namespace Duck.Testing.RefereeDriver;

// GC 3.20.3: after the second failure there is no third BALL_PLACEMENT.
// A STOP alone (even with a designated position) is not a request for help.
internal sealed record FailedOutPlacement(string EventId, string FirstId, string SecondId, string RestartTeam)
{
    internal static FailedOutPlacement? FromReferee(Referee packet)
    {
        var events = packet.GameEvents;
        if (packet.Command != Referee.Types.Command.Stop || !packet.HasCommandCounter ||
            !packet.HasPacketTimestamp || !packet.HasCommandTimestamp || !packet.HasStage ||
            packet.DesignatedPosition is not { HasX: true, HasY: true } ||
            events.Count < 3 || events.Count(e => e.Type == GameEvent.Types.Type.PlacementFailed) != 2)
            return null;

        var line = events[^3];
        var first = events[^2];
        var second = events[^1];
        var by = line.Type switch
        {
            GameEvent.Types.Type.BallLeftFieldGoalLine => line.BallLeftFieldGoalLine?.ByTeam,
            GameEvent.Types.Type.BallLeftFieldTouchLine => line.BallLeftFieldTouchLine?.ByTeam,
            _ => null,
        };
        if (by is not (Team.Blue or Team.Yellow) ||
            first.Type != GameEvent.Types.Type.PlacementFailed || second.Type != GameEvent.Types.Type.PlacementFailed ||
            second.PlacementFailed?.ByTeam != by ||
            first.PlacementFailed?.ByTeam != (by == Team.Blue ? Team.Yellow : Team.Blue) ||
            !ValidIds(line.Id, first.Id, second.Id) ||
            !(0 < line.CreatedTimestamp && line.CreatedTimestamp < first.CreatedTimestamp &&
              first.CreatedTimestamp < second.CreatedTimestamp && second.CreatedTimestamp < packet.CommandTimestamp &&
              packet.CommandTimestamp <= packet.PacketTimestamp))
            return null;

        return new(line.Id, first.Id, second.Id, by == Team.Blue ? "YELLOW" : "BLUE");
    }

    internal static FailedOutPlacement? FromMatchState(JsonElement state)
    {
        if (!state.TryGetProperty("gameEvents", out var events) || events.ValueKind != JsonValueKind.Array ||
            events.GetArrayLength() < 3 ||
            events.EnumerateArray().Count(e => Text(e, "type") == "PLACEMENT_FAILED") != 2)
            return null;
        var count = events.GetArrayLength();
        var line = events[count - 3];
        var first = events[count - 2];
        var second = events[count - 1];
        var by = Text(line, "type") switch
        {
            "BALL_LEFT_FIELD_GOAL_LINE" => ByTeam(line, "ballLeftFieldGoalLine"),
            "BALL_LEFT_FIELD_TOUCH_LINE" => ByTeam(line, "ballLeftFieldTouchLine"),
            _ => null,
        };
        var team = ByTeam(first, "placementFailed");
        var id = Text(line, "id");
        var a = Text(first, "id");
        var b = Text(second, "id");
        if ((by, team) is not (("BLUE", "YELLOW") or ("YELLOW", "BLUE")) ||
            Text(first, "type") != "PLACEMENT_FAILED" || Text(second, "type") != "PLACEMENT_FAILED" ||
            ByTeam(second, "placementFailed") != by || !ValidIds(id, a, b))
            return null;
        return new(id!, a!, b!, team!);

        static string? Text(JsonElement obj, string key) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) &&
            v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static string? ByTeam(JsonElement obj, string key) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) ? Text(v, "byTeam") : null;
    }

    private static bool ValidIds(string? id, string? a, string? b) =>
        !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        id != a && id != b && a != b;

    internal bool IsRequested(RefereeLifecycleObservation sample, float x, float y)
    {
        var udp = sample.Udp;
        if (udp.FailedPlacement != this || udp.Command != Referee.Types.Command.Stop ||
            udp.Stage is not (Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf) ||
            udp.StageTimeLeftMicroseconds is not > 0 ||
            !udp.HasBlueScore || !udp.HasYellowScore ||
            udp.NextCommand != (RestartTeam == "BLUE" ? Referee.Types.Command.DirectFreeBlue : Referee.Types.Command.DirectFreeYellow) ||
            udp.DesignatedPositionX is not { } dx || udp.DesignatedPositionY is not { } dy ||
            !(Math.Abs(x - dx / 1000f) <= 0.001f && Math.Abs(y - dy / 1000f) <= 0.001f) ||
            sample.ApiSnapshot is not { Command: GameControllerCommandKind.Stop, Phase: GameControllerMatchPhase.Stop,
                NextCommand: "DIRECT" } api ||
            api.StageTimeLeft is not { } left || left <= TimeSpan.Zero ||
            api.NextCommandForTeam != RestartTeam || api.BlueTeamName != udp.BlueTeamName || api.YellowTeamName != udp.YellowTeamName ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore || api.PlacementX != x || api.PlacementY != y ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var stage) || udp.Stage != stage ||
            sample.ApiContinuation is not { Command: "Stop", Phase: "Stop", NextCommand: "DIRECT" } gc ||
            gc.Stage != api.Stage || gc.BlueScore != udp.BlueScore || gc.YellowScore != udp.YellowScore ||
            gc.NextCommandForTeam != RestartTeam || gc.PlacementX != x || gc.PlacementY != y || gc.FailedPlacement != this ||
            !sample.RequiresFreshPacketTimestamp || sample.ObservationClock is null ||
            !RefereeDriverFixture.IsFreshLifecycleEvidence(sample))
            return false;

        // The hint is rounded display text, never a source of coordinates.
        return gc.ManualPlacementHint == FormattableString.Invariant($"Manually place the ball at x: {x:F2}m, y: {y:F2}m") &&
            gc.ContinueActions is [{ Type: "NEXT_COMMAND", State: "BLOCKED", HasContinuationIssues: true } next, ..] &&
            next.ForTeam == RestartTeam && next.ContinuationIssues?.Any(issue =>
                issue.EndsWith(" away from placement pos", StringComparison.Ordinal) ||
                issue.StartsWith("Ball is outside of field:", StringComparison.Ordinal)) == true;
    }
}
