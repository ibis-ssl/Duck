namespace Duck.Testing.RefereeDriver;

internal sealed record ManualBallPlacement(string Source, uint Counter, ulong IssuedAt, float X, float Y)
{
    internal static ManualBallPlacement? FromObservation(RefereeLifecycleObservation sample)
    {
        var udp = sample.Udp;
        if (udp.Command != Referee.Types.Command.Stop || !udp.HasCommandCounter ||
            udp.SourceIdentifier is not { Length: > 0 } source || string.IsNullOrWhiteSpace(source) ||
            udp.CommandTimestamp is not > 0 || udp.PacketTimestamp is not > 0 || udp.CommandTimestamp > udp.PacketTimestamp ||
            udp.Stage is not (Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf) ||
            udp.StageTimeLeftMicroseconds is not > 0 ||
            !udp.HasBlueScore || !udp.HasYellowScore ||
            udp.DesignatedPositionX is not { } dx || udp.DesignatedPositionY is not { } dy ||
            !float.IsFinite(dx) || !float.IsFinite(dy) ||
            sample.ApiSnapshot is not { Command: GameControllerCommandKind.Stop, Phase: GameControllerMatchPhase.Stop,
                PlacementX: { } x, PlacementY: { } y } api ||
            !GameControllerStateMapping.MatchesPlacementNextCommand(udp.NextCommand, api.NextCommand, api.NextCommandForTeam) ||
            !(Math.Abs(x - dx / 1000f) <= 0.001f && Math.Abs(y - dy / 1000f) <= 0.001f) ||
            api.StageTimeLeft is not { } left || left <= TimeSpan.Zero ||
            api.BlueTeamName != udp.BlueTeamName || api.YellowTeamName != udp.YellowTeamName ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var stage) || udp.Stage != stage ||
            sample.ApiContinuation is not { Command: "Stop", Phase: "Stop" } gc ||
            gc.NextCommand != api.NextCommand || gc.NextCommandForTeam != api.NextCommandForTeam ||
            gc.Stage != api.Stage || gc.BlueScore != udp.BlueScore || gc.YellowScore != udp.YellowScore ||
            gc.PlacementX != x || gc.PlacementY != y ||
            !sample.RequiresFreshPacketTimestamp || sample.ObservationClock is null ||
            !RefereeDriverFixture.IsFreshLifecycleEvidence(sample))
            return null;

        // The hint is rounded display text, never a source of coordinates.
        var requested = gc.ManualPlacementHint == FormattableString.Invariant($"Manually place the ball at x: {x:F2}m, y: {y:F2}m");
        return requested ? new(source, udp.CommandCounter, udp.CommandTimestamp.Value, x, y) : null;
    }
}
