using System.Globalization;
using Google.Protobuf;

namespace Duck.Testing.DevelopmentUdpTransfer;

internal sealed record GoalCenterDispatch(
    ulong PacketTimestamp, string SourceIdentifier,
    string BlueTeam, string YellowTeam, uint BlueScore, uint YellowScore,
    Referee.Types.Stage Stage, uint StopCounter, ulong? CommandTimestamp, Referee.Types.Command NextCommand)
{
    private const int MaximumQueuedPackets = 64;
    internal const string Option = "--send-goal-center-if-stop";
    internal const string Ready = "goal-center-ready";
    private static readonly TimeSpan MaximumBudget = TimeSpan.FromSeconds(1);

    internal async Task<SimulatorControlSendEvidence> RunWithPermissionAsync(
        TextReader input, TextWriter output,
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> receive,
        Func<ReadOnlyMemory<byte>?> tryReceiveQueued,
        Func<CancellationToken, Task<SimulatorControlSendEvidence>> send,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        using var timer = new CancellationTokenSource(MaximumBudget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var token = linked.Token;
        var frame = new char[9]; // Eight decimal TimeSpan ticks and a required LF.
        int read;
        try
        {
            await output.WriteLineAsync(Ready.AsMemory(), token);
            await output.FlushAsync(token);
            read = await input.ReadBlockAsync(frame.AsMemory(), token).AsTask().WaitAsync(token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timer.IsCancellationRequested)
        {
            return NoSend("goal_center_permission_missing");
        }
        if (read != frame.Length || frame[^1] != '\n' ||
            !int.TryParse(frame.AsSpan(0, 8), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
            return NoSend("goal_center_permission_missing");

        var permissionReceived = clock.GetTimestamp();
        var parentBudget = TimeSpan.FromTicks(ticks);
        var helperRemaining = MaximumBudget - clock.GetElapsedTime(started, permissionReceived);
        var effectiveBudget = parentBudget < helperRemaining ? parentBudget : helperRemaining;
        var evidence = await RunAsync(receive, tryReceiveQueued, send, clock, cancellationToken,
            permissionReceived, effectiveBudget);
        return evidence with
        {
            GoalCenterPermissionWaitMilliseconds = clock.GetElapsedTime(started, permissionReceived).TotalMilliseconds,
            GoalCenterParentBudgetMilliseconds = parentBudget.TotalMilliseconds,
            GoalCenterEffectiveBudgetMilliseconds = Math.Max(0, effectiveBudget.TotalMilliseconds),
            GoalCenterRefereeWaitMilliseconds = clock.GetElapsedTime(permissionReceived).TotalMilliseconds,
        };
    }

    internal async Task<SimulatorControlSendEvidence> RunAsync(
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> receive,
        Func<ReadOnlyMemory<byte>?> tryReceiveQueued,
        Func<CancellationToken, Task<SimulatorControlSendEvidence>> send,
        TimeProvider clock, CancellationToken cancellationToken, long started, TimeSpan budget)
    {
        var remaining = budget - clock.GetElapsedTime(started);
        const string expired = "goal_center_deadline_expired";
        if (remaining <= TimeSpan.Zero || budget > MaximumBudget)
            return NoSend(expired);

        using var timer = new CancellationTokenSource(remaining, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            var matchedStop = false;
            var queuedCount = 0;
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (clock.GetElapsedTime(started) >= budget)
                    return NoSend(expired);

                ReadOnlyMemory<byte> datagram;
                if (matchedStop)
                {
                    if (tryReceiveQueued() is not { } queued)
                        break;
                    if (++queuedCount > MaximumQueuedPackets)
                        return NoSend("goal_center_referee_changed");
                    datagram = queued;
                }
                else
                {
                    datagram = await receive(linked.Token);
                }

                var packet = Referee.Parser.ParseFrom(datagram.Span);
                if (packet.SourceIdentifier != SourceIdentifier || string.IsNullOrWhiteSpace(SourceIdentifier) ||
                    packet.Blue?.Name != BlueTeam || packet.Yellow?.Name != YellowTeam)
                    return NoSend("goal_center_referee_changed");
                if (!packet.HasPacketTimestamp)
                    return NoSend("goal_center_referee_changed");
                // Compare every queued packet with the original recheck. A reordered STOP
                // cannot erase an intervening change observed after that recheck.
                if (packet.PacketTimestamp <= PacketTimestamp)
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

                matchedStop = true;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timer.IsCancellationRequested)
        {
            return NoSend(expired);
        }

        catch (InvalidProtocolBufferException)
        {
            return NoSend("goal_center_referee_changed");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (timer.IsCancellationRequested || clock.GetElapsedTime(started) >= budget)
            return NoSend(expired);
        // A cancellation or exception from the send itself leaves its outcome unknown.
        return await send(linked.Token);
    }

    private static SimulatorControlSendEvidence NoSend(string reason) => new(reason, null, null, null, null);
}
