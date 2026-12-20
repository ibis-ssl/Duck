namespace Duck.Testing.AppHost;

/// <summary>最初のキックオフ提示からの単調時計で、準備の判断とローカル送信を区別して記録する。</summary>
internal sealed record InitialKickoffTrace(
    string? OfferedCommand, uint OfferCounter, double OrdinaryLimitMs, double EffectiveLimitMs,
    double? FirstFreshWaitingMs = null, double? LastFreshWaitingMs = null, double? ReadyMs = null,
    uint? PreparationCounter = null, int WireAttempts = 0, double? WireStartedMs = null,
    double? LocalSendCompletedMs = null, double? PreparationDeadlineObservedMs = null)
{
    // 「送信」はローカルの完了であり、相手の受理や試合時計の始動ではない。
    public string Decision => (FirstFreshWaitingMs is not null, WireAttempts,
        LocalSendCompletedMs, PreparationDeadlineObservedMs) switch
    {
        (_, > 0, _, not null) => "deadline_after_wire_start",
        (true, 1, not null, null) when ReadyMs is not null => "extended_sent_locally",
        (false, 1, not null, null) when ReadyMs is not null => "sent_without_extension",
        (_, > 0, _, _) => "wire_outcome_unproven",
        (true, 0, _, not null) => "extended_expired_without_send",
        (false, 0, _, not null) => "expired_without_extension_or_send",
        _ => "preparation_outcome_unproven",
    };
}
