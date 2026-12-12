using Google.Protobuf;

namespace Duck.Testing.RefereeDriver;

internal static class OfficialBallPlacement
{
    internal static byte[] CreateBallPlacementCommand(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y))
            throw new ArgumentOutOfRangeException(nameof(x), "Ball placement coordinates must be finite.");
        return new SimulatorCommand
        {
            Control = new SimulatorControl
            {
                TeleportBall = new TeleportBall
                {
                    X = x,
                    Y = y,
                    Vx = 0,
                    Vy = 0,
                },
            },
        }.ToByteArray();
    }

    internal static bool IsEligibleOfficialPlacement(
        RefereeCommandSnapshot udp,
        GameControllerMatchSnapshot? api,
        GameControllerContinuationState? continuation,
        string expectedTeam,
        out float placementX,
        out float placementY,
        out string? expectedRestartTeam,
        out string reason,
        bool allowExtendedRestartCommands = false)
    {
        placementX = 0;
        placementY = 0;
        expectedRestartTeam = null;
        if (!TryGetPlacementTeam(udp.Command, out var udpTeam) || udpTeam != expectedTeam ||
            api is null || api.Command != GameControllerCommandKind.BallPlacement ||
            api.Phase != GameControllerMatchPhase.BallPlacement || api.CommandForTeam != expectedTeam ||
            api.PhaseForTeam != expectedTeam ||
            !GameControllerStateMapping.MatchesUdpCommand(api, udp) ||
            !GameControllerStateMapping.TryParseStage(api.Stage, out var apiStage) || udp.Stage != apiStage ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore ||
            !MatchesNextCommand(api, udp.NextCommand) ||
            (!allowExtendedRestartCommands && !MatchesDefaultRestart(api, udp.NextCommand)) ||
            udp.DesignatedPositionX is not { } udpX || udp.DesignatedPositionY is not { } udpY ||
            api.PlacementX is not { } apiX || api.PlacementY is not { } apiY ||
            !float.IsFinite(udpX) || !float.IsFinite(udpY) || !float.IsFinite(apiX) || !float.IsFinite(apiY) ||
            Math.Abs(apiX - udpX / 1000f) > 0.001f || Math.Abs(apiY - udpY / 1000f) > 0.001f)
        {
            reason = "Fresh UDP and Game Controller API do not agree on the official team and designated ball-placement position.";
            return false;
        }

        if (continuation is null || continuation.Command != nameof(GameControllerCommandKind.BallPlacement) ||
            continuation.Phase != nameof(GameControllerMatchPhase.BallPlacement) ||
            continuation.Stage != api.Stage || continuation.NextCommand != api.NextCommand ||
            continuation.NextCommandForTeam != api.NextCommandForTeam ||
            continuation.BlueScore != udp.BlueScore || continuation.YellowScore != udp.YellowScore ||
            continuation.PlacementX is not { } continuationX || continuation.PlacementY is not { } continuationY ||
            Math.Abs(continuationX - apiX) > 0.001f || Math.Abs(continuationY - apiY) > 0.001f)
        {
            reason = "A fresh control API read did not match the current UDP/API designated placement.";
            return false;
        }

        placementX = apiX;
        placementY = apiY;
        expectedRestartTeam = api.NextCommandForTeam;
        reason = $"Fresh official {expectedTeam} BALL_PLACEMENT designated position matches the current GC state.";
        return true;
    }

    private static bool MatchesNextCommand(GameControllerMatchSnapshot api, Referee.Types.Command? command) =>
        (api.NextCommand, api.NextCommandForTeam, command) switch
        {
            (null, null, null) => true,
            ("DIRECT", "BLUE", Referee.Types.Command.DirectFreeBlue) => true,
            ("DIRECT", "YELLOW", Referee.Types.Command.DirectFreeYellow) => true,
            ("KICKOFF", "BLUE", Referee.Types.Command.PrepareKickoffBlue) => true,
            ("KICKOFF", "YELLOW", Referee.Types.Command.PrepareKickoffYellow) => true,
            ("PENALTY", "BLUE", Referee.Types.Command.PreparePenaltyBlue) => true,
            ("PENALTY", "YELLOW", Referee.Types.Command.PreparePenaltyYellow) => true,
            ("FORCE_START", "UNKNOWN", Referee.Types.Command.ForceStart) => true,
            ("NORMAL_START", "UNKNOWN", Referee.Types.Command.NormalStart) => true,
            ("STOP", "UNKNOWN", Referee.Types.Command.Stop) => true,
            ("HALT", "UNKNOWN", Referee.Types.Command.Halt) => true,
            _ => false,
        };

    private static bool MatchesDefaultRestart(GameControllerMatchSnapshot api, Referee.Types.Command? command) =>
        (api.NextCommand, api.NextCommandForTeam, command) switch
        {
            ("DIRECT", "BLUE", Referee.Types.Command.DirectFreeBlue) => true,
            ("DIRECT", "YELLOW", Referee.Types.Command.DirectFreeYellow) => true,
            ("FORCE_START", "UNKNOWN", Referee.Types.Command.ForceStart) => true,
            _ => false,
        };

    internal static bool TryGetPlacementTeam(Referee.Types.Command command, out string? team)
    {
        team = command switch
        {
            Referee.Types.Command.BallPlacementBlue => "BLUE",
            Referee.Types.Command.BallPlacementYellow => "YELLOW",
            _ => null,
        };
        return team is not null;
    }
}
