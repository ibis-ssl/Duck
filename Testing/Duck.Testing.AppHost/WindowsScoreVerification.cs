using System.Diagnostics;
using Duck.Testing.RefereeDriver;

namespace Duck.Testing.AppHost;

/// <summary>得点準備ツールと AppHost の間で試行と審判観測を照合する完了記録です。</summary>
/// <param name="RunId">対象の検証 Run ID です。</param>
/// <param name="SourceCommit">対象ソースのコミットです。</param>
/// <param name="ReadyPacketTimestamp">準備開始時の審判パケット時刻です。</param>
/// <param name="PreparedPacketTimestamp">得点確定後の審判パケット時刻です。</param>
/// <param name="CommandCounter">得点確定 STOP の審判命令番号です。</param>
internal sealed record WindowsScoreVerificationHandoff(string RunId, string SourceCommit,
    ulong ReadyPacketTimestamp, ulong PreparedPacketTimestamp, uint CommandCounter);

/// <summary>得点検証で照合する Compose コンテナの識別情報です。</summary>
/// <param name="Service">Compose サービス名です。</param>
/// <param name="ContainerId">確認したコンテナ ID です。</param>
/// <param name="RuntimeImage">実行中のイメージの識別子です。</param>
internal sealed record WindowsVerificationContainer(string Service, string? ContainerId, string? RuntimeImage);

/// <summary>得点準備、終了操作前の状態、同じ審判の終了結果を照合します。</summary>
internal static class WindowsScoreVerification
{
    /// <summary>準備記録と最新の UDP・審判 API が同じ後半 STOP と得点を示すかを判定します。</summary>
    internal static bool CanContinue(string runId, string sourceCommit, ulong baseline,
        WindowsScoreVerificationHandoff handoff, RefereeLifecycleObservation current, DateTimeOffset now) =>
        RejectionReason(runId, sourceCommit, baseline, handoff, current, now) is null;

    /// <summary>従来の送信条件を順に評価し、最初に成立しなかった条件を返します。</summary>
    private static string? RejectionReason(string runId, string sourceCommit, ulong baseline,
        WindowsScoreVerificationHandoff handoff, RefereeLifecycleObservation current, DateTimeOffset now)
    {
        if (handoff.RunId != runId || handoff.SourceCommit != sourceCommit ||
            handoff.ReadyPacketTimestamp != baseline || handoff.PreparedPacketTimestamp <= baseline)
            return "handoff";
        if (current.Udp is not { Stage: Referee.Types.Stage.NormalSecondHalf, Command: Referee.Types.Command.Stop,
            HasBlueTeamInfo: true, HasYellowTeamInfo: true, HasBlueScore: true, HasYellowScore: true,
            BlueScore: 10, YellowScore: 8, StageTimeLeftMicroseconds: > 0, PacketTimestamp: { } stamp })
            return "udp_state";
        if (stamp < handoff.PreparedPacketTimestamp || !IsFresh(stamp, now))
            return "udp_timestamp";
        if (current.Udp.CommandCounter != handoff.CommandCounter)
            return "udp_counter";
        if (current is not { ApiStage: "NORMAL_SECOND_HALF", ApiCommand: "Stop", ApiPhase: "Stop",
                ApiStageTimeLeft: { } apiTime } || apiTime <= TimeSpan.Zero ||
            current.ApiSnapshot is not { Stage: "NORMAL_SECOND_HALF", Command: GameControllerCommandKind.Stop,
                Phase: GameControllerMatchPhase.Stop, BlueScore: 10, YellowScore: 8 })
            return "api_state";
        if (current.ApiContinuation is not { Stage: "NORMAL_SECOND_HALF", Command: "Stop", Phase: "Stop",
                BlueScore: 10, YellowScore: 8, StageTimeLeft: { } remaining } continuation || remaining <= TimeSpan.Zero)
            return "continuation_state";
        return HasReadyEndGame(continuation) ? null : "end_game_not_ready";
    }

    /// <summary>対象チーム未指定で手動実行できる END_GAME 候補があるかを返します。</summary>
    internal static bool HasReadyEndGame(GameControllerContinuationState state) =>
        state.ContinueActions.Any(action => action is
            { Type: "END_GAME", ForTeam: "UNKNOWN", State: "READY_MANUAL", HasContinuationIssues: false });

    /// <summary>送信直前に手動進行と審判状態を制限時間付きで再照合します。</summary>
    internal static async Task<bool> RecheckAsync(string runId, string sourceCommit, ulong baseline,
        WindowsScoreVerificationHandoff handoff, Func<CancellationToken, Task<bool?>> readAutoContinue,
        Func<CancellationToken, Task<RefereeLifecycleObservation>> readObservation, CancellationToken token,
        WindowsScoreGuardTrace? trace = null)
    {
        var startedAt = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        var stage = "initial_manual";
        try
        {
            var automatic = await readAutoContinue(deadline.Token);
            if (automatic != false)
                return Reject(automatic is null ? "manual_unknown" : "automatic");
            stage = "score_sample";
            var current = await readObservation(deadline.Token);
            if (deadline.IsCancellationRequested || Stopwatch.GetElapsedTime(startedAt) > TimeSpan.FromMilliseconds(500))
                return Reject(token.IsCancellationRequested ? "caller_canceled" : "deadline", current);
            return RejectionReason(runId, sourceCommit, baseline, handoff, current, DateTimeOffset.UtcNow) is not { } reason ||
                Reject(reason, current);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return Reject("deadline");
        }

        bool Reject(string reason, RefereeLifecycleObservation? sample = null)
        {
            trace?.Record(stage, reason, startedAt, sample);
            return false;
        }
    }

    /// <summary>審判パケット時刻が許容する前後の時刻差に収まるかを判定します。</summary>
    internal static bool IsFresh(ulong timestamp, DateTimeOffset now) =>
        now.ToUnixTimeMilliseconds() * 1000m - timestamp is >= -100_000 and <= 1_000_000;

    /// <summary>準備後の新しい POST_GAME、得点差終了、確定した END_GAME 送信一件を要求します。</summary>
    internal static void RequireTermination(RefereeCommandSnapshot scoredStop, RefereeMatchTerminationResult result,
        IReadOnlyList<WindowsMatchGuardedSend> actions, DateTimeOffset now)
    {
        if (!result.IsSuccess || result.Cause != RefereeMatchTerminationCause.ScoreDifference ||
            result.LastSnapshot is not { Stage: Referee.Types.Stage.PostGame, PacketTimestamp: { } stamp } ||
            scoredStop.PacketTimestamp is not { } before || stamp <= before || !IsFresh(stamp, now) ||
            actions.Count(action => action is { CommandName: "END_GAME",
                LocalSendOutcome: "send_completed_locally" }) != 1 ||
            actions.Any(action => action.LocalSendOutcome.EndsWith("_outcome_unknown", StringComparison.Ordinal)))
            throw new InvalidDataException("Expected one completed END_GAME and a fresh score-difference POST_GAME.");
    }
}

/// <summary>得点検証で最初に送信を見送った段階と、その段階が実際に受け取った観測だけを保存します。</summary>
internal sealed class WindowsScoreGuardTrace
{
    /// <summary>最初に確定した見送りだけを保持します。</summary>
    internal WindowsScoreGuardRejection? Rejection { get; private set; }
    /// <summary>製品ガードの観測通知で受け取ったサンプルです。</summary>
    internal RefereeLifecycleObservation? ProductSample { get; private set; }
    /// <summary>製品側の実際の拒否分岐が通知した理由です。</summary>
    internal string? ProductReason { get; private set; }

    /// <summary>製品判定が使用したサンプルとその判定理由を保持します。</summary>
    internal void ObserveProduct(string? reason, RefereeLifecycleObservation sample)
    {
        ProductReason = reason;
        ProductSample = sample;
    }

    /// <summary>ガードが判定した瞬間の時刻と既存の観測を記録します。</summary>
    internal void Record(string stage, string reason, long start, RefereeLifecycleObservation? sample)
    {
        Rejection ??= new(stage, reason, DateTimeOffset.UtcNow, Stopwatch.GetElapsedTime(start).TotalMilliseconds, sample?.RequestSequence,
            sample?.Udp.PacketTimestamp, sample?.Udp.CommandCounter,
            sample?.Udp is { HasBlueScore: true } uBlue ? uBlue.BlueScore : null,
            sample?.Udp is { HasYellowScore: true } uYellow ? uYellow.YellowScore : null,
            sample?.ApiSnapshot?.BlueScore, sample?.ApiSnapshot?.YellowScore, sample?.ApiContinuation is { } state
                ? WindowsScoreVerification.HasReadyEndGame(state) : null);
    }
}

/// <summary>経過時間は該当する500msの窓の開始から計測し、観測前の見送りではサンプル欄を空にします。</summary>
internal sealed record WindowsScoreGuardRejection(string Stage, string Reason, DateTimeOffset DecisionAtUtc, double WindowElapsedMs,
    long? RequestSequence, ulong? UdpTimestamp, uint? CommandCounter, uint? UdpBlue, uint? UdpYellow,
    uint? ApiBlue, uint? ApiYellow, bool? ReadyManualEndGame);

/// <summary>得点検証では照合を経た END_GAME 一回だけを審判クライアントへ渡します。</summary>
/// <param name="inner">審判 API を操作する実際のクライアントです。</param>
/// <param name="verify">送信境界で得点状態と所有を再確認する処理です。</param>
/// <param name="readFinalAutoContinue">送信直前に手動進行を再確認する処理です。</param>
/// <param name="trace">検証結果へ見送りの根拠を渡す記録先です。</param>
internal sealed class WindowsScoreVerificationControl(IGameControllerControlClient inner,
    Func<CancellationToken, Task<bool>>? verify = null,
    Func<CancellationToken, Task<bool?>>? readFinalAutoContinue = null, WindowsScoreGuardTrace? trace = null)
    : IGameControllerControlClient
{
    /// <summary>このインスタンスで終了操作を試みたかを保持します。</summary>
    private bool attempted;

    /// <summary>審判 API から現在の継続候補を読み取ります。</summary>
    /// <param name="cancellationToken">読み取りの中断を通知します。</param>
    /// <returns>取得した継続候補、または取得できなかった場合は null です。</returns>
    public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
        inner.ReadContinuationStateAsync(cancellationToken);

    /// <summary>照合を伴わない継続操作を拒否します。</summary>
    /// <param name="action">適用を要求された継続操作です。</param>
    /// <param name="cancellationToken">呼び出し元の中断通知です。</param>
    /// <returns>送信は実行されず、呼び出し時に例外が発生します。</returns>
    /// <exception cref="InvalidOperationException">許可された再照合付き END_GAME 以外の操作です。</exception>
    public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Score verification requires guarded END_GAME.");

    /// <summary>照合を通過した一回目の END_GAME を送信します。</summary>
    /// <param name="action">要求する継続操作です。</param>
    /// <param name="validateAfterInitialOutput">接続後に製品の送信条件を照合する処理です。</param>
    /// <param name="cancellationToken">送信の中断を通知します。</param>
    /// <returns>送信した場合は true、照合が成立しなければ false です。</returns>
    /// <exception cref="InvalidOperationException">許可された再照合付き END_GAME 以外の操作です。</exception>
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
            var startedAt = Stopwatch.GetTimestamp();
            freshness.CancelAfter(TimeSpan.FromMilliseconds(500));
            var stage = "product_recheck";
            try
            {
                if (!await validateAfterInitialOutput(freshness.Token))
                    return Reject(trace?.ProductReason ?? "product_decision_unreported");
                stage = "final_manual";
                if (readFinalAutoContinue is not null)
                {
                    var automatic = await readFinalAutoContinue(freshness.Token);
                    if (automatic != false)
                        return Reject(automatic is null ? "manual_unknown" : "automatic");
                }
                return !freshness.IsCancellationRequested || Reject(token.IsCancellationRequested ? "caller_canceled" : "deadline");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return Reject(freshness.IsCancellationRequested ? "deadline" : "operation_canceled");
            }

            bool Reject(string reason)
            {
                trace?.Record(stage, reason, startedAt, trace.ProductSample);
                return false;
            }
        }, cancellationToken);
    }
}
