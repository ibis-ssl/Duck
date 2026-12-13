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
        out string reason)
    {
        placementX = 0;
        placementY = 0;
        expectedRestartTeam = null;
        if (!IsObservedOfficialPlacement(udp, api, expectedTeam, out var observedX, out var observedY,
                out var observedRestartTeam, out reason))
            return false;

        var matchedApi = api!;
        if (continuation is null || continuation.Command != nameof(GameControllerCommandKind.BallPlacement) ||
            continuation.Phase != nameof(GameControllerMatchPhase.BallPlacement) ||
            continuation.Stage != matchedApi.Stage || continuation.NextCommand != matchedApi.NextCommand ||
            continuation.NextCommandForTeam != matchedApi.NextCommandForTeam ||
            continuation.BlueScore != udp.BlueScore || continuation.YellowScore != udp.YellowScore ||
            continuation.PlacementX is not { } continuationX || continuation.PlacementY is not { } continuationY ||
            Math.Abs(continuationX - observedX) > 0.001f || Math.Abs(continuationY - observedY) > 0.001f)
        {
            reason = "A fresh control API read did not match the current UDP/API designated placement.";
            return false;
        }

        placementX = observedX;
        placementY = observedY;
        expectedRestartTeam = observedRestartTeam;
        reason = $"Fresh official {expectedTeam} BALL_PLACEMENT designated position matches the current GC state.";
        return true;
    }

    internal static bool IsObservedOfficialPlacement(
        RefereeCommandSnapshot udp,
        GameControllerMatchSnapshot? api,
        string expectedTeam,
        out float placementX,
        out float placementY,
        out string? expectedRestartTeam,
        out string reason)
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
            !((api.NextCommand == "DIRECT" && api.NextCommandForTeam is "BLUE" or "YELLOW" &&
                udp.NextCommand == (api.NextCommandForTeam == "BLUE"
                    ? Referee.Types.Command.DirectFreeBlue : Referee.Types.Command.DirectFreeYellow)) ||
              (api.NextCommand == "FORCE_START" && api.NextCommandForTeam == "UNKNOWN" &&
                udp.NextCommand == Referee.Types.Command.ForceStart)) ||
            udp.DesignatedPositionX is not { } udpX || udp.DesignatedPositionY is not { } udpY ||
            api.PlacementX is not { } apiX || api.PlacementY is not { } apiY ||
            !float.IsFinite(udpX) || !float.IsFinite(udpY) || !float.IsFinite(apiX) || !float.IsFinite(apiY) ||
            Math.Abs(apiX - udpX / 1000f) > 0.001f || Math.Abs(apiY - udpY / 1000f) > 0.001f)
        {
            reason = "UDP and Game Controller API do not agree on the observed official team and designated ball-placement position.";
            return false;
        }

        placementX = apiX;
        placementY = apiY;
        expectedRestartTeam = api.NextCommandForTeam;
        reason = $"Observed official {expectedTeam} BALL_PLACEMENT designated position matches the UDP/API pair.";
        return true;
    }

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
