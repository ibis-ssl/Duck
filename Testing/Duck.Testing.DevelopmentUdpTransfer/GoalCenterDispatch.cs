using Google.Protobuf;

namespace Duck.Testing.DevelopmentUdpTransfer;

internal sealed record GoalCenterDispatch(
    DateTimeOffset DeadlineUtc, ulong PacketTimestamp, string SourceIdentifier,
    string BlueTeam, string YellowTeam, uint BlueScore, uint YellowScore,
    Referee.Types.Stage Stage, uint StopCounter, ulong? CommandTimestamp, Referee.Types.Command NextCommand)
{
    internal const string Option = "--send-goal-center-if-stop";

    internal async Task<SimulatorControlSendEvidence> RunAsync(
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> receive,
        Func<CancellationToken, Task<SimulatorControlSendEvidence>> send,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        var remaining = DeadlineUtc - clock.GetUtcNow();
        const string expired = "goal_center_deadline_expired";
        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(1))
            return NoSend(expired);

        using var timer = new CancellationTokenSource(remaining, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                var packet = Referee.Parser.ParseFrom((await receive(linked.Token)).Span);
                if (packet.SourceIdentifier != SourceIdentifier || string.IsNullOrWhiteSpace(SourceIdentifier) ||
                    packet.Blue?.Name != BlueTeam || packet.Yellow?.Name != YellowTeam)
                    return NoSend("goal_center_referee_changed");
                if (!packet.HasPacketTimestamp || packet.PacketTimestamp <= PacketTimestamp)
                    continue;

                if (!packet.HasCommand || packet.Command != Referee.Types.Command.Stop ||
                    !packet.HasCommandCounter || packet.CommandCounter != StopCounter ||
                    !packet.HasStage || packet.Stage != Stage ||
                    CommandTimestamp is not { } issued || !packet.HasCommandTimestamp || packet.CommandTimestamp != issued ||
                    packet.Blue is not { HasScore: true } blue || blue.Score != BlueScore ||
                    packet.Yellow is not { HasScore: true } yellow || yellow.Score != YellowScore ||
                    !packet.HasNextCommand || packet.NextCommand != NextCommand ||
                    NextCommand is not (Referee.Types.Command.PrepareKickoffBlue or Referee.Types.Command.PrepareKickoffYellow) ||
                    packet.DesignatedPosition is not { HasX: true, HasY: true } position ||
                    !float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
                    Math.Abs(position.X) > 1 || Math.Abs(position.Y) > 1)
                    return NoSend("goal_center_referee_changed");

                linked.Token.ThrowIfCancellationRequested();
                if (clock.GetElapsedTime(started) >= remaining || clock.GetUtcNow() >= DeadlineUtc)
                    return NoSend(expired);
                break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timer.IsCancellationRequested)
        {
            return NoSend(expired);
        }

        // A cancellation or exception from the send itself leaves its outcome unknown.
        cancellationToken.ThrowIfCancellationRequested();
        return await send(linked.Token);
    }

    private static SimulatorControlSendEvidence NoSend(string reason) => new(reason, null, null, null, null);
}
