using Duck.Testing.RefereeDriver;

namespace Duck.Testing.AppHost;

internal sealed record WindowsScoreVerificationHandoff(string RunId, string SourceCommit,
    ulong ReadyPacketTimestamp, ulong PreparedPacketTimestamp, uint CommandCounter);

internal sealed record WindowsVerificationContainer(string Service, string? ContainerId, string? RuntimeImage);

internal static class WindowsScoreVerification
{
    internal static bool CanContinue(string runId, string sourceCommit, ulong baseline,
        WindowsScoreVerificationHandoff handoff, RefereeLifecycleObservation current, DateTimeOffset now) =>
        handoff.RunId == runId && handoff.SourceCommit == sourceCommit &&
        handoff.ReadyPacketTimestamp == baseline && handoff.PreparedPacketTimestamp > baseline &&
        current.Udp is { Stage: Referee.Types.Stage.NormalSecondHalf, Command: Referee.Types.Command.Stop,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true,
            BlueScore: 10, YellowScore: 8, StageTimeLeftMicroseconds: > 0, PacketTimestamp: { } stamp } &&
        stamp >= handoff.PreparedPacketTimestamp && IsFresh(stamp, now) &&
        current.Udp.CommandCounter == handoff.CommandCounter &&
        current is { ApiStage: "NORMAL_SECOND_HALF", ApiCommand: "Stop", ApiPhase: "Stop" } &&
        current.ApiStageTimeLeft > TimeSpan.Zero &&
        current.ApiSnapshot is { Stage: "NORMAL_SECOND_HALF", Command: GameControllerCommandKind.Stop,
            Phase: GameControllerMatchPhase.Stop, BlueScore: 10, YellowScore: 8 } &&
        current.ApiContinuation is { Stage: "NORMAL_SECOND_HALF", Command: "Stop", Phase: "Stop",
            BlueScore: 10, YellowScore: 8 } continuation &&
        continuation.StageTimeLeft > TimeSpan.Zero &&
        continuation.ContinueActions.Any(action => action is
            { Type: "END_GAME", ForTeam: "UNKNOWN", State: "READY_MANUAL", HasContinuationIssues: false });

    internal static async Task<bool> RecheckAsync(string runId, string sourceCommit, ulong baseline,
        WindowsScoreVerificationHandoff handoff, Func<CancellationToken, Task<bool?>> readAutoContinue,
        Func<CancellationToken, Task<RefereeLifecycleObservation>> readObservation, CancellationToken token)
    {
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            if (await readAutoContinue(deadline.Token) != false)
                return false;
            var current = await readObservation(deadline.Token);
            return !deadline.IsCancellationRequested &&
                System.Diagnostics.Stopwatch.GetElapsedTime(startedAt) <= TimeSpan.FromMilliseconds(500) &&
                CanContinue(runId, sourceCommit, baseline, handoff, current, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static bool IsFresh(ulong timestamp, DateTimeOffset now) =>
        now.ToUnixTimeMilliseconds() * 1000m - timestamp is >= -100_000 and <= 1_000_000;

    internal static void RequireTermination(RefereeCommandSnapshot scoredStop, RefereeMatchTerminationResult result,
        IReadOnlyList<WindowsMatchControlActionEvidence> actions, DateTimeOffset now)
    {
        if (!result.IsSuccess || result.Cause != RefereeMatchTerminationCause.ScoreDifference ||
            result.LastSnapshot is not { Stage: Referee.Types.Stage.PostGame, PacketTimestamp: { } stamp } ||
            scoredStop.PacketTimestamp is not { } before || stamp <= before || !IsFresh(stamp, now) ||
            actions.Count(action => action is { Action: nameof(GameControllerContinueAction.EndGame),
                LocalSendOutcome: "send_completed_locally" }) != 1 ||
            actions.Any(action => action.LocalSendOutcome.EndsWith("_outcome_unknown", StringComparison.Ordinal)))
            throw new InvalidDataException("Expected one completed END_GAME and a fresh score-difference POST_GAME.");
    }
}

internal sealed class WindowsScoreVerificationControl(IGameControllerControlClient inner,
    Func<CancellationToken, Task<bool>>? verify = null,
    Func<CancellationToken, Task<bool?>>? readFinalAutoContinue = null)
    : IGameControllerControlClient
{
    private bool attempted;

    public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
        inner.ReadContinuationStateAsync(cancellationToken);

    public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Score verification requires guarded END_GAME.");

    public Task<bool> SendContinueActionAsync(GameControllerContinueAction action,
        Func<CancellationToken, Task<bool>> validateAfterInitialOutput, CancellationToken cancellationToken)
    {
        if (action != GameControllerContinueAction.EndGame || attempted)
            throw new InvalidOperationException("Score verification permits only one guarded END_GAME attempt.");
        attempted = true;
        return inner.SendContinueActionAsync(action, async token =>
        {
            if (verify is null)
                return await validateAfterInitialOutput(token);
            using var freshness = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (!await verify(token))
                return false;
            freshness.CancelAfter(TimeSpan.FromMilliseconds(500));
            try
            {
                return await validateAfterInitialOutput(freshness.Token) &&
                    (readFinalAutoContinue is null || await readFinalAutoContinue(freshness.Token) == false) &&
                    !freshness.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return false;
            }
        }, cancellationToken);
    }
}
