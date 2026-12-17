using Duck.Testing.Diagnostics;

namespace Tracker.Tests;

/// <summary>資源の準備判定が、正しい入力の復号進捗と鮮度に従うことを検証します。</summary>
public sealed class ResourceReadinessStateTests
{
    private static readonly ResourceDiagnosticIdentity Identity = new("run-a", "duck", new string('a', 64), 1);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    /// <summary>観測がない初期状態と、最初の観測を受け取っただけの状態では、準備完了としないことを確認します。</summary>
    [Fact]
    public void InitialStateAndFirstObservationRequireProgress()
    {
        var state = Create(out _);
        Assert.Equal(ResourceReadinessReason.NoObservation, state.GetReadiness().Reason);

        Assert.True(state.Observe(Snapshot(1, 10)));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.AwaitingProgress, state.GetReadiness().Reason);
    }

    /// <summary>同じ資源のサービス入力で復号成功数が増えると、準備完了になることを確認します。</summary>
    [Fact]
    public void MatchingServiceDecodeCountIncreaseBecomesReady()
    {
        var state = Ready(out _);
        Assert.True(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.Ready, state.GetReadiness().Reason);
    }

    /// <summary>実行 ID・資源 ID・コンテナ ID・世代のどれかが違う観測を拒否し、初期状態や準備完了を上書きしないことを確認します。</summary>
    [Theory]
    [InlineData("run-b", "duck", 'a', 1)]
    [InlineData("run-a", "other", 'a', 1)]
    [InlineData("run-a", "duck", 'b', 1)]
    [InlineData("run-a", "duck", 'a', 2)]
    public void IdentityMismatchCannotEstablishOrReplaceProgress(string run, string resource, char id, long generation)
    {
        var state = Create(out _);
        var foreign = new ResourceDiagnosticIdentity(run, resource, new string(id, 64), generation);
        Assert.False(state.Observe(Snapshot(1, 10, identity: foreign)));
        Assert.Equal(ResourceReadinessReason.NoObservation, state.GetReadiness().Reason);

        state = Ready(out _);
        Assert.False(state.Observe(Snapshot(3, 100, identity: foreign)));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>Vision を期待する場合に審判入力を受けても、観測なしのままになることを確認します。</summary>
    [Fact]
    public void WrongInputCannotSatisfyTheExpectedInput()
    {
        var state = Create(out _);
        Assert.False(state.Observe(Snapshot(1, 10) with { InputId = "referee" }));
        Assert.Equal(ResourceReadinessReason.NoObservation, state.GetReadiness().Reason);
    }

    /// <summary>空、短縮、または16進数ではないコンテナ ID で資源の識別情報を作れないことを確認します。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("aaaaaaaaaaaa")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void IdentityRequiresAFullContainerId(string containerId)
    {
        Assert.Throws<ArgumentException>(() => new ResourceDiagnosticIdentity("run", "resource", containerId, 1));
    }

    /// <summary>識別情報を完全一致で比較し、実行 ID の大小文字を区別して、空白の実行 ID・空の資源 ID・世代ゼロを拒むことを確認します。</summary>
    [Fact]
    public void IdentityValuesCompareExactly()
    {
        Assert.Equal(Identity, new ResourceDiagnosticIdentity("run-a", "duck", new string('a', 64), 1));
        Assert.NotEqual(Identity, new ResourceDiagnosticIdentity("RUN-A", "duck", new string('a', 64), 1));
        Assert.Throws<ArgumentException>(() => new ResourceDiagnosticIdentity(" ", "duck", new string('a', 64), 1));
        Assert.Throws<ArgumentException>(() => new ResourceDiagnosticIdentity("run", "", new string('a', 64), 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDiagnosticIdentity("run", "duck", new string('a', 64), 0));
    }

    /// <summary>補助観測や未知の種別は、準備完了だった場合でもサービス入力の証拠にならないことを確認します。</summary>
    [Theory]
    [InlineData(DiagnosticEvidenceKind.AuxiliaryObservation)]
    [InlineData(DiagnosticEvidenceKind.Unknown)]
    [InlineData((DiagnosticEvidenceKind)99)]
    public void AuxiliaryOrUnknownEvidenceCannotBecomeReady(DiagnosticEvidenceKind kind)
    {
        var state = Ready(out _);
        Assert.True(state.Observe(Snapshot(3, 11) with { EvidenceKind = kind }));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.NonServiceEvidence, state.GetReadiness().Reason);
    }

    /// <summary>復号失敗または状態不明の観測で準備完了を取り消し、次に復号成功数が増えると復帰することを確認します。</summary>
    [Theory]
    [InlineData(DiagnosticDecodeStatus.Failed)]
    [InlineData(DiagnosticDecodeStatus.Unknown)]
    [InlineData((DiagnosticDecodeStatus)99)]
    public void FailedOrUnknownDecodeInvalidatesReadiness(DiagnosticDecodeStatus status)
    {
        var state = Ready(out _);
        Assert.True(state.Observe(Snapshot(3, 11) with { DecodeStatus = status }));
        Assert.Equal(ResourceReadinessReason.DecodeUnsuccessful, state.GetReadiness().Reason);
        Assert.False(state.GetReadiness().IsReady);
        Assert.True(state.Observe(Snapshot(4, 12)));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>復号からの経過時間が不明な場合、読み取った時刻で代用せず、準備不可とすることを確認します。</summary>
    [Fact]
    public void UnknownAgeCannotBeReplacedByThePollTime()
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(state.Observe(Snapshot(3, 11) with { DecodeAgeUpperBound = null }));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.UnknownAge, state.GetReadiness().Reason);
    }

    /// <summary>復号からの経過時間が負なら、無効として準備不可とすることを確認します。</summary>
    [Fact]
    public void NegativeAgeIsNotFresh()
    {
        var state = Ready(out _);
        state.Observe(Snapshot(3, 11) with { DecodeAgeUpperBound = TimeSpan.FromTicks(-1) });
        Assert.Equal(ResourceReadinessReason.InvalidAge, state.GetReadiness().Reason);
        Assert.False(state.GetReadiness().IsReady);
    }

    /// <summary>復号からの経過2秒と受け取り後の3秒の合計は有効範囲内で、さらに1刻み経つと期限切れになることを確認します。</summary>
    [Fact]
    public void AgeAndLocalElapsedTimeShareOneFiniteWindow()
    {
        var state = Create(out var clock);
        state.Observe(Snapshot(1, 0));
        state.Observe(Snapshot(2, 1) with { DecodeAgeUpperBound = TimeSpan.FromSeconds(2) });
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(state.GetReadiness().IsReady);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.Expired, state.GetReadiness().Reason);
    }

    /// <summary>到着時点で復号からの経過時間が有効期間を超えている観測では、準備完了を維持できないことを確認します。</summary>
    [Fact]
    public void SnapshotThatIsAlreadyStaleCannotBecomeReady()
    {
        var state = Ready(out _);
        state.Observe(Snapshot(3, 11) with { DecodeAgeUpperBound = Window + TimeSpan.FromTicks(1) });
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.Expired, state.GetReadiness().Reason);
    }

    /// <summary>復号成功数が増えない新しい観測では鮮度を延長せず、期限切れからは成功数が増えて初めて復帰することを確認します。</summary>
    [Fact]
    public void RepeatedCountCannotExtendReadinessOrRecoverExpiredProgress()
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromSeconds(4));
        state.Observe(Snapshot(3, 10));
        clock.Advance(TimeSpan.FromSeconds(2));
        state.Observe(Snapshot(4, 10));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.Expired, state.GetReadiness().Reason);
        state.Observe(Snapshot(5, 11));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>同じか古い観測番号は、成功数が多くても受け付けず、準備の有効期間を延ばさないことを確認します。</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-1)]
    public void DuplicateOrOldObservationCannotExtendProgress(long sequence)
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(state.Observe(Snapshot(sequence, 100)));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(state.GetReadiness().IsReady);
    }

    /// <summary>遅れて届いた古い復号失敗を拒み、より新しい有効な観測に基づく準備完了を維持することを確認します。</summary>
    [Fact]
    public void LateFailureCannotOverwriteNewerValidEvidence()
    {
        var state = Ready(out _);
        Assert.False(state.Observe(Snapshot(1, 0) with { DecodeStatus = DiagnosticDecodeStatus.Failed }));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>最新の復号失敗より古い観測を拒み、より新しく復号成功数が増えた観測で準備完了に戻ることを確認します。</summary>
    [Fact]
    public void LatestFailureConsumesSequenceAndNeedsNewValidProgress()
    {
        var state = Ready(out _);
        state.Observe(Snapshot(4, 10) with { DecodeStatus = DiagnosticDecodeStatus.Failed });
        Assert.False(state.Observe(Snapshot(3, 11)));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(5, 10));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(6, 11));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>復号成功数の減少を世代の切り替わりと見なさず、減少前の成功数を超えるまで準備不可とすることを確認します。</summary>
    [Fact]
    public void CountRegressionIsNotAnImplicitGenerationReset()
    {
        var state = Ready(out _);
        state.Observe(Snapshot(3, 1));
        Assert.Equal(ResourceReadinessReason.CountRegressed, state.GetReadiness().Reason);
        state.Observe(Snapshot(4, 2));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(5, 11));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>負の復号成功数を無効として準備不可とすることを確認します。</summary>
    [Fact]
    public void NegativeCountIsInvalid()
    {
        var state = Ready(out _);
        state.Observe(Snapshot(3, -1));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.InvalidCount, state.GetReadiness().Reason);
    }

    /// <summary>復号成功数が long 型の上限の一つ手前から上限に増えても、準備完了になることを確認します。</summary>
    [Fact]
    public void LargeCountsAreComparedWithoutAnOverflowingDelta()
    {
        var state = Create(out _);
        state.Observe(Snapshot(1, long.MaxValue - 1));
        state.Observe(Snapshot(2, long.MaxValue));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>コンテナ ID が同じでも異なっていても、世代が進むと古い観測を拒み、新世代で復号成功数が増えるまで待つことを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdvancingGenerationClearsBaselineAndRejectsLateOldIdentity(bool sameContainer)
    {
        var state = Ready(out _);
        var next = new ResourceDiagnosticIdentity("run-a", "duck", new string(sameContainer ? 'a' : 'b', 64), 2);
        state.AdvanceGeneration(next);
        Assert.Equal(ResourceReadinessReason.NoObservation, state.GetReadiness().Reason);
        Assert.False(state.Observe(Snapshot(100, 100)));
        Assert.True(state.Observe(Snapshot(1, 1, identity: next)));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(2, 2, identity: next));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>同じ世代への更新、別実行や別資源への切り替えを拒み、準備状態を維持することを確認します。</summary>
    [Fact]
    public void GenerationCannotGoBackOrSwitchToAnotherResource()
    {
        var state = Ready(out _);
        Assert.Throws<ArgumentException>(() => state.AdvanceGeneration(Identity));
        Assert.Throws<ArgumentException>(() => state.AdvanceGeneration(new("other-run", "duck", new string('b', 64), 2)));
        Assert.Throws<ArgumentException>(() => state.AdvanceGeneration(new("run-a", "other-resource", new string('b', 64), 2)));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>ローカル時計が逆行すると、観測の鮮度を延ばさず、時計異常として準備不可にすることを確認します。</summary>
    [Fact]
    public void BackwardLocalClockDoesNotMakeEvidenceFresh()
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromTicks(-1));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.InvalidClock, state.GetReadiness().Reason);
    }

    /// <summary>成功数が変わらない観測の後に時計が逆行すると、時刻だけ戻しても復帰せず、復号成功数の増加を待つことを確認します。</summary>
    [Fact]
    public void BackwardClockAfterUnchangedPollInvalidatesReadiness()
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromSeconds(4));
        state.Observe(Snapshot(3, 10));
        clock.Advance(TimeSpan.FromSeconds(-1));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.InvalidClock, state.GetReadiness().Reason);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(4, 11));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>直前の照会時より時計が戻ると、直前の準備状態にかかわらず進捗を無効化し、時刻を戻した後も成功数の増加を待つことを確認します。</summary>
    [Theory]
    [InlineData(4, 3)]
    [InlineData(6, 4)]
    public void ReadToReadClockRegressionInvalidatesProgress(int firstReadSeconds, int secondReadSeconds)
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromSeconds(firstReadSeconds));
        Assert.Equal(firstReadSeconds <= 5, state.GetReadiness().IsReady);

        clock.Advance(TimeSpan.FromSeconds(secondReadSeconds - firstReadSeconds));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.InvalidClock, state.GetReadiness().Reason);

        clock.Advance(TimeSpan.FromSeconds(firstReadSeconds - secondReadSeconds));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(3, 10));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(4, 11));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>前回照会より早い時刻の観測は番号を消費しても準備完了にせず、時刻を戻した後は新しい観測で成功数が増えるまで待つことを確認します。</summary>
    [Theory]
    [InlineData(4, 3)]
    [InlineData(6, 4)]
    public void ObserveRejectsClockEarlierThanLastRead(int readSeconds, int observeSeconds)
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromSeconds(readSeconds));
        state.GetReadiness();

        clock.Advance(TimeSpan.FromSeconds(observeSeconds - readSeconds));
        Assert.True(state.Observe(Snapshot(3, 11)));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.InvalidClock, state.GetReadiness().Reason);

        clock.Advance(TimeSpan.FromSeconds(readSeconds - observeSeconds));
        Assert.False(state.GetReadiness().IsReady);
        Assert.False(state.Observe(Snapshot(3, 11)));
        state.Observe(Snapshot(4, 10));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(5, 11));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>観測がない状態での照会も時計の基準になるため、その照会時刻より早い観測では準備完了にならないことを確認します。</summary>
    [Fact]
    public void NonReadyReadAdvancesClockHighWaterMark()
    {
        var state = Create(out var clock);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(ResourceReadinessReason.NoObservation, state.GetReadiness().Reason);

        clock.Advance(TimeSpan.FromSeconds(-2));
        state.Observe(Snapshot(1, 10));
        Assert.False(state.GetReadiness().IsReady);
        Assert.Equal(ResourceReadinessReason.InvalidClock, state.GetReadiness().Reason);

        clock.Advance(TimeSpan.FromSeconds(2));
        state.Observe(Snapshot(2, 10));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(3, 11));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>世代を切り替えると時計の基準と進捗がリセットされ、旧世代は拒み、新世代の成功数が増えると準備完了になることを確認します。</summary>
    [Fact]
    public void NewGenerationResetsClockHighWaterMarkAndProgress()
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(ResourceReadinessReason.Expired, state.GetReadiness().Reason);
        clock.Advance(TimeSpan.FromSeconds(-2));
        Assert.Equal(ResourceReadinessReason.InvalidClock, state.GetReadiness().Reason);

        var next = new ResourceDiagnosticIdentity("run-a", "duck", new string('b', 64), 2);
        state.AdvanceGeneration(next);
        Assert.Equal(ResourceReadinessReason.NoObservation, state.GetReadiness().Reason);
        Assert.False(state.Observe(Snapshot(100, 100)));
        state.Observe(Snapshot(1, 0, identity: next));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(2, 1, identity: next));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>照会で期限切れになった後、継続する観測の成功数が同じでは復帰せず、成功数が増えると復帰することを確認します。</summary>
    [Fact]
    public void ExpiredReadNeedsNewCountBeforeReady()
    {
        var state = Ready(out var clock);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(ResourceReadinessReason.Expired, state.GetReadiness().Reason);
        state.Observe(Snapshot(3, 10));
        Assert.False(state.GetReadiness().IsReady);
        state.Observe(Snapshot(4, 11));
        Assert.True(state.GetReadiness().IsReady);
    }

    /// <summary>復号からの経過時間が TimeSpan の最大値でも、ローカル経過時間を加味した後に準備完了と誤判定しないことを確認します。</summary>
    [Fact]
    public void FreshnessAdditionDoesNotOverflow()
    {
        var state = Create(out var clock);
        state.Observe(Snapshot(1, 0));
        state.Observe(Snapshot(2, 1) with { DecodeAgeUpperBound = TimeSpan.MaxValue });
        Assert.False(state.GetReadiness().IsReady);
        clock.Advance(TimeSpan.FromDays(365));
        Assert.False(state.GetReadiness().IsReady);
    }

    /// <summary>有効期間がゼロまたは負、入力 ID が空白の設定を拒むことを確認します。</summary>
    [Fact]
    public void ConstructorRejectsNonPositiveWindowOrMissingInput()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceReadinessState(Identity, "vision", TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceReadinessState(Identity, "vision", TimeSpan.FromTicks(-1)));
        Assert.Throws<ArgumentException>(() => new ResourceReadinessState(Identity, " ", Window));
    }

    private static ResourceReadinessState Create(out ManualTimeProvider clock)
    {
        clock = new ManualTimeProvider();
        return new ResourceReadinessState(Identity, "vision", Window, clock);
    }

    private static ResourceReadinessState Ready(out ManualTimeProvider clock)
    {
        var state = Create(out clock);
        state.Observe(Snapshot(1, 9));
        state.Observe(Snapshot(2, 10));
        return state;
    }

    private static ResourceDiagnosticSnapshot Snapshot(long sequence, long count, ResourceDiagnosticIdentity? identity = null) =>
        new(identity ?? Identity, "vision", sequence, DiagnosticEvidenceKind.ServiceDecode,
            DiagnosticDecodeStatus.Succeeded, count, TimeSpan.Zero);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp = TimeSpan.TicksPerSecond;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public void Advance(TimeSpan elapsed) => timestamp += elapsed.Ticks;
    }
}
