using System.Text.Json.Serialization;

namespace Duck.Testing.RefereeDriver;

public sealed record RefereeRunningSample(uint CommandCounter, ulong PacketTimestamp, string Stage,
    string RefereeCommand, string GameControllerPhase, TimeSpan StageTimeLeft,
    string ApiCommand, long RequestSequence,
    [property: JsonIgnore] DateTimeOffset? UdpReceivedAtUtc = null,
    [property: JsonIgnore] DateTimeOffset? ApiAcquiredAtUtc = null);

internal sealed record RefereeMatchProgressEvidence(RefereeRunningSample First, RefereeRunningSample Later);

internal sealed record RefereeInitialKickoff(string RefereeCommand, string Stage, uint CommandCounter, ulong PacketTimestamp);

/// <summary>Records a decreasing first-half clock over two fresh packets for one referee command.</summary>
internal sealed class RefereeMatchProgress
{
    private RefereeRunningSample? first;
    private ulong latestPacketTimestamp;

    internal RefereeInitialKickoff? InitialKickoff { get; private set; }
    internal RefereeMatchProgressEvidence? Evidence { get; private set; }
    internal RefereeRunningSample? FirstSample => first;

    internal void RecordInitialKickoff(RefereeCommandSnapshot verifiedNormalStart)
    {
        if (InitialKickoff is null && verifiedNormalStart is
            {
                Command: Referee.Types.Command.NormalStart,
                Stage: Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalFirstHalfPre,
                PacketTimestamp: > 0 and var packetTimestamp,
            })
        {
            InitialKickoff = new(verifiedNormalStart.Command.ToString(), verifiedNormalStart.Stage.Value.ToString(),
                verifiedNormalStart.CommandCounter, packetTimestamp);
            latestPacketTimestamp = packetTimestamp;
        }
    }

    internal void RecordInitialRunning(RefereeLifecycleObservation verifiedRunning)
    {
        if (InitialKickoff is not null)
            return;

        RecordInitialKickoff(verifiedRunning.Udp);
        if (InitialKickoff is not null)
            Observe(verifiedRunning, kickoff: null, useUdpClock: true);
    }

    // Windows calls this during its initial kickoff window before enabling auto-continue.
    internal string? Observe(RefereeLifecycleObservation observation) => Observe(observation, kickoff: null);

    internal string? ObserveAfterKickoff(RefereeLifecycleObservation observation, bool allowNormalMatchRestarts = false,
        bool useUdpClock = false) =>
        InitialKickoff is { } kickoff ? Observe(observation, kickoff, allowNormalMatchRestarts, useUdpClock) : "initial_kickoff_missing";

    private string? Observe(RefereeLifecycleObservation observation, RefereeInitialKickoff? kickoff,
        bool allowNormalMatchRestarts = false, bool useUdpClock = false)
    {
        if (Evidence is not null)
            return null;

        var firstHalf = observation.Udp.Stage == Referee.Types.Stage.NormalFirstHalf && observation.ApiStage == "NORMAL_FIRST_HALF";
        var secondHalf = observation.Udp.Stage == Referee.Types.Stage.NormalSecondHalf && observation.ApiStage == "NORMAL_SECOND_HALF";
        if ((!firstHalf && !(allowNormalMatchRestarts && secondHalf)) ||
            observation.ApiPhase != nameof(GameControllerMatchPhase.Running))
            return "not_first_half_running";

        var stage = firstHalf ? "NORMAL_FIRST_HALF" : "NORMAL_SECOND_HALF";
        var command = observation.Udp.Command;
        var refereeCommand = command.ToString();
        var apiCommand = observation.ApiCommand;
        var matchingCommand = (command, apiCommand) is (Referee.Types.Command.NormalStart, nameof(GameControllerCommandKind.NormalStart)) ||
            allowNormalMatchRestarts && (command, apiCommand) is
                (Referee.Types.Command.DirectFreeBlue or Referee.Types.Command.DirectFreeYellow, nameof(GameControllerCommandKind.Direct)) ||
            kickoff is not null &&
            (command, apiCommand) is (Referee.Types.Command.ForceStart, nameof(GameControllerCommandKind.ForceStart));
        if (!matchingCommand)
            return "command_not_eligible_or_mismatched";

        var remaining = observation.ApiStageTimeLeft;
        if (useUdpClock)
        {
            // The GC API clock is rounded to seconds. The matched referee packet retains microseconds.
            remaining = observation.Udp.StageTimeLeftMicroseconds is >= long.MinValue / 10 and <= long.MaxValue / 10 and var microseconds
                ? TimeSpan.FromTicks(microseconds * 10) : null;
        }
        if (remaining is not { } timeLeft ||
            timeLeft <= TimeSpan.Zero && (!useUdpClock || first is null || first.CommandCounter != observation.Udp.CommandCounter ||
                first.RefereeCommand != refereeCommand || first.Stage != stage))
            return "clock_missing_or_nonpositive";

        if (observation.Udp.PacketTimestamp is not { } packetTimestamp ||
            kickoff is not null && packetTimestamp <= latestPacketTimestamp)
            return "packet_missing_or_stale";

        if (kickoff is not null)
        {
            if (observation.Udp.CommandCounter < kickoff.CommandCounter ||
                command != Referee.Types.Command.NormalStart && observation.Udp.CommandCounter == kickoff.CommandCounter)
                return "command_not_after_kickoff";
            latestPacketTimestamp = packetTimestamp;
        }

        var sample = new RefereeRunningSample(observation.Udp.CommandCounter, packetTimestamp,
            stage, refereeCommand, observation.ApiPhase, timeLeft, apiCommand, observation.RequestSequence, observation.Udp.ReceivedAtUtc, observation.ApiAcquiredAtUtc);
        if (first is null)
        {
            first = sample;
            return null;
        }
        if (sample.CommandCounter > first.CommandCounter)
        {
            first = sample;
            return "command_changed_between_samples";
        }
        if (sample.CommandCounter != first.CommandCounter || sample.RefereeCommand != first.RefereeCommand || sample.Stage != first.Stage)
            return "command_changed_between_samples";
        if (sample.PacketTimestamp <= first.PacketTimestamp)
            return "packet_missing_or_stale";
        if (sample.StageTimeLeft >= first.StageTimeLeft)
            return "clock_did_not_decrease";

        Evidence = new(first, sample);
        return null;
    }
}
