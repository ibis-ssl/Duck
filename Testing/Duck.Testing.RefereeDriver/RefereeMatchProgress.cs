using System.Text.Json.Serialization;

namespace Duck.Testing.RefereeDriver;

/// <summary>審判の指令と残り時間を比較し、試合の時計が進んだことを確認するための一観測です。</summary>
/// <param name="CommandCounter">審判パケットの指令番号。</param>
/// <param name="PacketTimestamp">審判パケットの送信時刻（マイクロ秒）。</param>
/// <param name="Stage">試合の進行段階。</param>
/// <param name="RefereeCommand">審判パケットの現在の指令。</param>
/// <param name="GameControllerPhase">管理 API の試合状態。</param>
/// <param name="StageTimeLeft">試合の段階に残る時間。</param>
/// <param name="ApiCommand">管理 API の現在の指令。</param>
/// <param name="RequestSequence">この観測要求の通し番号。</param>
/// <param name="UdpReceivedAtUtc">審判パケットを受信した UTC 時刻。</param>
/// <param name="ApiAcquiredAtUtc">管理 API の状態を取得した UTC 時刻。</param>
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
    /// <summary>時計が減ったかを検証するときの比較元です。条件を満たす観測がまだなければ null。</summary>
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
    /// <summary>前半開始の観測を取り込み、審判が同じ指令のまま時計を進めたかを判定します。</summary>
    /// <param name="observation">審判パケットと管理 API の指令・時計を含む現在の観測。</param>
    /// <returns>観測を採用できなかった理由。比較元に採用したか、時計の進みが確認済みの場合は null。</returns>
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
