using Duck.Testing.RefereeDriver;
using Duck.Testing.DevelopmentUdpTransfer;
using Microsoft.Extensions.Logging;

namespace Duck.Testing.AppHost;

internal sealed record WindowsGoalPlacementEvidence(uint BlueScore, uint YellowScore, string ExpectedTeam,
    RefereeCommandSnapshot? Stop, WindowsMatchVisionSample? Baseline = null,
    WindowsMatchVisionSample? Center = null, WindowsMatchVisionSample? LastBallSample = null, RefereeCommandSnapshot? Prepare = null,
    RefereeCommandSnapshot? NormalStart = null, SimulatorControlSendEvidence? Send = null,
    RefereeCommandSnapshot? Running = null, RefereeCommandSnapshot? ClockDecreased = null, RefereeCommandSnapshot? FirstScoreObservation = null);

/// <summary>Observational only: a measured center and the actual kickoff are independent evidence.</summary>
internal sealed class WindowsGoalPlacementObservation(RefereeCommandSnapshot baseline)
{
    private uint blue = baseline.BlueScore, yellow = baseline.YellowScore;
    private bool prepareArmed;
    private uint? promotedStopCounter;
    private RefereeLifecycleObservation? previousObservation;
    internal List<WindowsGoalPlacementEvidence> Events { get; } = [];
    internal WindowsGoalPlacementEvidence? Current => Events.LastOrDefault();
    internal bool NeedsCenterSample { get; private set; }

    internal bool Observe(RefereeLifecycleObservation observation)
    {
        var previous = previousObservation;
        previousObservation = observation;
        var udp = observation.Udp;
        if (!MatchesMatch(baseline, udp))
        {
            previousObservation = null;
            promotedStopCounter = null;
            prepareArmed = false;
            NeedsCenterSample = false;
            return false;
        }
        var api = observation.ApiSnapshot;
        var expectedTeam = udp.BlueScore > blue && udp.YellowScore == yellow ? "YELLOW" :
            udp.YellowScore > yellow && udp.BlueScore == blue ? "BLUE" : null;
        var changed = udp.BlueScore != blue || udp.YellowScore != yellow;
        if (changed)
        {
            blue = udp.BlueScore; yellow = udp.YellowScore;
            promotedStopCounter = null;
            prepareArmed = false;
            NeedsCenterSample = false;
            if (expectedTeam is not null)
                Events.Add(new(blue, yellow, expectedTeam, null, FirstScoreObservation: udp));
        }
        if (Current is not { } current || current.BlueScore != udp.BlueScore || current.YellowScore != udp.YellowScore ||
            current.FirstScoreObservation is not { } first || first.Stage != udp.Stage ||
            udp.PacketTimestamp is not { } stamp || first.PacketTimestamp is not { } prior || stamp < prior)
        {
            promotedStopCounter = null;
            NeedsCenterSample = false;
            prepareArmed = false;
            return false;
        }
        if (current.Stop is null && first.Command == Referee.Types.Command.Halt)
        {
            if (IsAdjacentScoredHaltToStop(first, previous, observation))
                promotedStopCounter = udp.CommandCounter;
            else if (udp.Command != Referee.Types.Command.Stop || promotedStopCounter != udp.CommandCounter ||
                udp.NextCommand != first.NextCommand || previous is not { } previousStop ||
                previousStop.RequestSequence >= observation.RequestSequence ||
                previousStop.Udp.PacketTimestamp is not { } previousStamp || stamp <= previousStamp)
                promotedStopCounter = null;
        }
        var scoredStop = first.Command == Referee.Types.Command.Halt
            ? promotedStopCounter == udp.CommandCounter
            : first.CommandCounter == udp.CommandCounter;
        if (current.Stop is null && scoredStop && udp.Stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf &&
            udp.Command == Referee.Types.Command.Stop &&
            udp.NextCommand == (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow) &&
            api is { Command: GameControllerCommandKind.Stop, Phase: GameControllerMatchPhase.Stop, NextCommand: "KICKOFF" } &&
            api.NextCommandForTeam == current.ExpectedTeam && api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore &&
            api.PlacementX is { } x && api.PlacementY is { } y && float.IsFinite(x) && float.IsFinite(y) &&
            Math.Abs(x) <= 0.001f && Math.Abs(y) <= 0.001f)
        {
            Events[^1] = current with { Stop = udp };
            NeedsCenterSample = true;
            return true;
        }
        if (udp.Command == (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow) &&
            api?.Phase == GameControllerMatchPhase.Kickoff && api.PhaseForTeam == current.ExpectedTeam && (current.Stop is null || udp.CommandCounter > current.Stop.CommandCounter))
        {
            if (!prepareArmed) Events[^1] = current = current with { Prepare = udp };
            prepareArmed = true;
        }
        if (udp.Command == Referee.Types.Command.NormalStart && prepareArmed && current.NormalStart is null && current.Prepare is { } prepare &&
            udp.CommandCounter > prepare.CommandCounter && udp.PacketTimestamp > prepare.PacketTimestamp &&
            api is { Command: GameControllerCommandKind.NormalStart } &&
            (api.Phase == GameControllerMatchPhase.Running ||
             api.Phase == GameControllerMatchPhase.Kickoff && api.PhaseForTeam == current.ExpectedTeam))
            Events[^1] = current = current with
            {
                NormalStart = udp,
                Running = api.Phase == GameControllerMatchPhase.Running && udp.StageTimeLeftMicroseconds is > 0 ? udp : null,
            };
        if (current.NormalStart is { } normalStart && udp.Command == normalStart.Command &&
            udp.CommandCounter == normalStart.CommandCounter && udp.PacketTimestamp > normalStart.PacketTimestamp &&
            udp.SourceIdentifier == normalStart.SourceIdentifier &&
            api?.Phase == GameControllerMatchPhase.Running)
        {
            if (current.Running is null && udp.StageTimeLeftMicroseconds is > 0)
                Events[^1] = current = current with { Running = udp };
            else if (current.ClockDecreased is null && current.Running is { } running &&
                udp.PacketTimestamp > running.PacketTimestamp && running.StageTimeLeftMicroseconds is { } before && udp.StageTimeLeftMicroseconds is { } after && after < before)
                Events[^1] = current = current with { ClockDecreased = udp };
        }
        if (udp.Command != (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow))
            prepareArmed = false;
        NeedsCenterSample = current.Stop is not null && current.Center is null && (udp.Command == Referee.Types.Command.Stop &&
            udp.NextCommand == (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow) ||
            udp.Command == (current.ExpectedTeam == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow));
        return false;
    }

    internal void RecordSend(SimulatorControlSendEvidence? send)
    {
        if (Current is { } current) Events[^1] = current with { Send = send };
    }

    internal void RecordBaseline(WindowsMatchVisionSample? sample)
    {
        if (Current is { } current) Events[^1] = current with { Baseline = sample };
    }
    internal void RecordCenterSample(WindowsMatchVisionSample? sample)
    {
        if (NeedsCenterSample && Current is { } latest && sample is not null)
            Events[^1] = latest with { LastBallSample = sample };
        // GC fixture tolerance is 0.15 m; SSL Vision positions are mm.
        if (NeedsCenterSample && Current is { Baseline: { } baselineSample } current &&
            sample is { Balls.Count: 1 } && double.IsFinite(sample.CaptureTime) &&
            sample.CaptureTime > baselineSample.CaptureTime &&
            sample.Balls[0] is { } ball && float.IsFinite(ball.Xmm) && float.IsFinite(ball.Ymm) &&
            Math.Sqrt((double)ball.Xmm * ball.Xmm + (double)ball.Ymm * ball.Ymm) <= 150)
        {
            Events[^1] = current with { Center = sample };
            NeedsCenterSample = false;
        }
    }
    internal static bool MatchesMatch(RefereeCommandSnapshot initial, RefereeCommandSnapshot sample) =>
        initial.SourceIdentifier == sample.SourceIdentifier && initial.BlueTeamName == sample.BlueTeamName &&
        initial.YellowTeamName == sample.YellowTeamName;

    internal static bool IsAdjacentScoredHaltToStop(RefereeCommandSnapshot halt,
        RefereeLifecycleObservation? previous, RefereeLifecycleObservation current)
    {
        var stop = current.Udp;
        return previous is { } prior && MatchesMatch(halt, prior.Udp) && MatchesMatch(halt, stop) && prior.RequestSequence < current.RequestSequence &&
            halt.Command == Referee.Types.Command.Halt && stop.Command == Referee.Types.Command.Stop &&
            halt.CommandCounter < uint.MaxValue && stop.CommandCounter == halt.CommandCounter + 1 &&
            prior.Udp.Command == Referee.Types.Command.Halt && prior.Udp.CommandCounter == halt.CommandCounter &&
            prior.Udp.Stage == halt.Stage && stop.Stage == halt.Stage &&
            prior.Udp.BlueScore == halt.BlueScore && prior.Udp.YellowScore == halt.YellowScore &&
            stop.BlueScore == halt.BlueScore && stop.YellowScore == halt.YellowScore &&
            prior.Udp.NextCommand == halt.NextCommand && stop.NextCommand == halt.NextCommand &&
            halt.PacketTimestamp is { } first && prior.Udp.PacketTimestamp is { } latest &&
            stop.PacketTimestamp is { } after && latest >= first && after > latest;
    }


    private readonly Dictionary<(ulong? GoalPacket, uint Blue, uint Yellow, uint StopCounter), int> centerAttempts = [];
    private readonly Dictionary<(ulong? GoalPacket, uint Blue, uint Yellow, uint StopCounter),
        (long RequestSequence, ulong PacketTimestamp)> lastCenterAttemptObservations = [];

    private static (ulong? GoalPacket, uint Blue, uint Yellow, uint StopCounter) CenterAttemptKey(WindowsGoalPlacementEvidence goal) =>
        (goal.FirstScoreObservation?.PacketTimestamp, goal.BlueScore, goal.YellowScore, goal.Stop!.CommandCounter);

    internal bool HasCenterAttempt(WindowsGoalPlacementEvidence goal) =>
        goal.Stop is not null &&
        (goal.Send is null || goal.Send.Result is "goal_center_permission_missing" or "goal_center_deadline_expired") &&
        centerAttempts.GetValueOrDefault(CenterAttemptKey(goal)) < 3;

    internal bool CanAttemptCenter(WindowsGoalPlacementEvidence goal, RefereeCommandSnapshot initial,
        RefereeLifecycleObservation sample)
    {
        if (!HasCenterAttempt(goal) || goal.Stop is not { } stop ||
            !MatchesMatch(initial, sample.Udp) || !MatchesMatch(initial, stop) ||
            sample.Udp.Command != Referee.Types.Command.Stop || sample.Udp.CommandCounter != stop.CommandCounter ||
            sample.Udp.Stage != stop.Stage || sample.Udp.CommandTimestamp != stop.CommandTimestamp ||
            sample.Udp.BlueScore != goal.BlueScore || sample.Udp.YellowScore != goal.YellowScore ||
            stop.BlueScore != goal.BlueScore || stop.YellowScore != goal.YellowScore ||
            sample.Udp.NextCommand != stop.NextCommand ||
            stop.NextCommand != (goal.ExpectedTeam == "BLUE"
                ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow) ||
            stop.PacketTimestamp is not { } stopPacket || sample.Udp.PacketTimestamp is not { } packetTimestamp ||
            packetTimestamp < stopPacket)
            return false;

        var key = CenterAttemptKey(goal);
        if (lastCenterAttemptObservations.TryGetValue(key, out var previous) &&
            (sample.RequestSequence <= previous.RequestSequence || packetTimestamp <= previous.PacketTimestamp))
            return false;

        return true;
    }

    internal bool TryBeginCenterAttempt(WindowsGoalPlacementEvidence goal, RefereeCommandSnapshot initial,
        RefereeLifecycleObservation sample)
    {
        if (!CanAttemptCenter(goal, initial, sample)) return false;
        var key = CenterAttemptKey(goal);
        var attempts = centerAttempts.GetValueOrDefault(key);
        centerAttempts[key] = attempts + 1;
        lastCenterAttemptObservations[key] = (sample.RequestSequence, sample.Udp.PacketTimestamp!.Value);
        return true;
    }

    internal static bool IsMatchingRecheck(RefereeLifecycleObservation sample, RefereeLifecycleObservation fresh,
        RefereeCommandSnapshot stop, WindowsGoalPlacementEvidence goal, GameControllerContinuationState? state) =>
        fresh.RequestSequence > sample.RequestSequence && fresh.Udp.PacketTimestamp > sample.Udp.PacketTimestamp &&
        fresh.Udp.Command == stop.Command && fresh.Udp.CommandCounter == stop.CommandCounter &&
        fresh.Udp.Stage == stop.Stage && MatchesMatch(stop, fresh.Udp) &&
        fresh.Udp.BlueScore == goal.BlueScore && fresh.Udp.YellowScore == goal.YellowScore &&
        IsBlockedAtCenter(fresh, state, goal.ExpectedTeam);

    internal static bool IsBlockedAtCenter(RefereeLifecycleObservation sample, GameControllerContinuationState? state, string team) =>
        sample.Udp.Command == Referee.Types.Command.Stop &&
        sample.Udp.NextCommand == (team == "BLUE" ? Referee.Types.Command.PrepareKickoffBlue : Referee.Types.Command.PrepareKickoffYellow) &&
        sample.ApiSnapshot is { Command: GameControllerCommandKind.Stop, Phase: GameControllerMatchPhase.Stop,
            NextCommand: "KICKOFF" } api && api.NextCommandForTeam == team &&
        api.BlueScore == sample.Udp.BlueScore && api.YellowScore == sample.Udp.YellowScore &&
        api.BlueTeamName == sample.Udp.BlueTeamName && api.YellowTeamName == sample.Udp.YellowTeamName &&
        api.PlacementX is { } x && api.PlacementY is { } y && Math.Abs(x) <= 0.001f && Math.Abs(y) <= 0.001f &&
        state is { Command: "Stop", Phase: "Stop", NextCommand: "KICKOFF" } &&
        state.Stage == api.Stage && state.NextCommandForTeam == team &&
        state.BlueScore == api.BlueScore && state.YellowScore == api.YellowScore &&
        state.PlacementX is { } sx && state.PlacementY is { } sy && Math.Abs(sx - x) <= 0.001f && Math.Abs(sy - y) <= 0.001f &&
        state.ContinueActions.Any(action => action.Type == "NEXT_COMMAND" && action.ForTeam == team &&
            action.State == "BLOCKED" && action.ContinuationIssues is { } issues &&
            issues.Any(issue => issue.Contains("away from placement pos", StringComparison.OrdinalIgnoreCase)));
}


internal sealed class WindowsGoalCenterTrace(string runId, ILogger logger)
{
    private (uint Blue, uint Yellow, ulong? Packet)? episode;
    private readonly Dictionary<string, (string Reason, string? Next, bool? Distance)> lastByPhase = [];

    internal void ReportGc(WindowsGoalPlacementEvidence goal, string phase, GameControllerContinuationState? state, bool eligible)
    {
        var offer = state?.ContinueActions.FirstOrDefault(action => action.Type == "NEXT_COMMAND" && action.ForTeam == goal.ExpectedTeam);
        var next = offer?.State switch
        {
            "BLOCKED" => "BLOCKED",
            "READY_AUTO" => "READY_AUTO",
            "READY_MANUAL" => "READY_MANUAL",
            null => "missing",
            _ => "other",
        };
        var distance = offer?.ContinuationIssues?.Any(issue =>
            issue.Contains("away from placement pos", StringComparison.OrdinalIgnoreCase)) == true;
        var reason = eligible ? "matched" : state is null ? "gc_unavailable" : offer is null ? "next_command_missing" :
            next != "BLOCKED" ? "next_command_not_blocked" : !distance ? "blocked_for_other_reason" : "context_mismatch";
        Report(goal, phase, reason, next, distance);
    }

    internal void Report(WindowsGoalPlacementEvidence goal, string phase, string reason,
        string? next = null, bool? distance = null, double? elapsedMs = null, bool force = false,
        uint? counter = null, double? budgetMs = null, double? parentResultReceivedMs = null,
        double? refereeWaitMs = null, double? udpSendProcessingMs = null)
    {
        var key = (goal.BlueScore, goal.YellowScore, goal.FirstScoreObservation?.PacketTimestamp);
        if (episode != key)
        {
            episode = key;
            lastByPhase.Clear();
        }
        var value = (reason, next, distance);
        if (!force && lastByPhase.TryGetValue(phase, out var last) && last == value) return;
        lastByPhase[phase] = value;
        WindowsDevelopmentMatch.TryLog(() => logger.LogInformation(
            "WINDOWS_MATCH_GOAL_CENTER run={RunId} blue={Blue} yellow={Yellow} goal_packet_us={GoalPacket} stop_counter={StopCounter} phase={Phase} reason={Reason} next_command={Next} center_distance={Distance} ownership_ms={OwnershipMs} elapsed_ms={ElapsedMs} budget_ms={BudgetMs} parent_result_received_ms={ParentResultReceivedMs} referee_wait_ms={RefereeWaitMs} udp_send_processing_ms={UdpSendProcessingMs}",
            runId, goal.BlueScore, goal.YellowScore, key.Item3, counter ?? goal.Stop?.CommandCounter,
            phase, reason, next, distance, phase == "ownership" ? elapsedMs : null, elapsedMs, budgetMs,
            parentResultReceivedMs, refereeWaitMs, udpSendProcessingMs));
    }
}
