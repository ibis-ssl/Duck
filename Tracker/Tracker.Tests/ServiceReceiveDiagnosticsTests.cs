using Duck.Testing.Diagnostics;

namespace Tracker.Tests;

/// <summary>入力ごとの復号結果と受信時刻から準備状態を判定し、結果を正しい資源にひも付ける処理を検証します。</summary>
public sealed class ServiceReceiveDiagnosticsTests
{
    private static ResourceDiagnosticIdentity Identity(long generation = 1) =>
        new("run", "duck", new string('a', 64), generation);

    /// <summary>復号にかかった2秒を受信からの経過時間に含め、照会だけでは鮮度を更新せず準備不可になることを確認します。</summary>
    [Fact]
    public void ActualReceiveStampIncludesParseTimeAndPollingDoesNotRefreshIt()
    {
        var clock = new ManualClock();
        var diagnostics = new ServiceReceiveDiagnostics(Identity(), clock);
        var epoch = diagnostics.BeginEpoch("vision");
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch));
        var attempt = diagnostics.BeginReceive(epoch);
        clock.Advance(TimeSpan.FromSeconds(2));
        diagnostics.RecordSuccess(attempt);
        var first = Assert.Single(diagnostics.GetSnapshots("vision"));
        Assert.True(first.IsReady);
        Assert.Equal(2, first.SuccessfullyDecodedCount);
        Assert.Equal(TimeSpan.FromSeconds(2), first.DecodeAgeUpperBound);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(Assert.Single(diagnostics.GetSnapshots("vision")).IsReady);
    }

    /// <summary>所有情報がなければ、復号成功数が2件でも所属不明として準備不可になることを確認します。</summary>
    [Fact]
    public void MissingOwnerIdentityNeverMakesSelfReportedCountsReady()
    {
        var diagnostics = new ServiceReceiveDiagnostics();
        var epoch = diagnostics.BeginEpoch("vision");
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch));
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch));
        var snapshot = Assert.Single(diagnostics.GetSnapshots("vision"));
        Assert.Equal(2, snapshot.SuccessfullyDecodedCount);
        Assert.Null(snapshot.Identity);
        Assert.False(snapshot.IsReady);
        Assert.Equal("Unattributed", snapshot.Reason);
    }

    /// <summary>受信世代を切り替えると、旧世代から遅れて届いた成功・失敗の報告を拒み、成功数は引き継ぎつつ新世代で2回成功するまで待つことを確認します。</summary>
    [Fact]
    public void EpochRejectsLateCallbacksAndRequiresNewProgressWithoutResettingCounts()
    {
        var diagnostics = new ServiceReceiveDiagnostics(Identity());
        var oldEpoch = diagnostics.BeginEpoch("vision");
        diagnostics.RecordSuccess(diagnostics.BeginReceive(oldEpoch));
        diagnostics.RecordSuccess(diagnostics.BeginReceive(oldEpoch));
        var late = diagnostics.BeginReceive(oldEpoch);
        var epoch = diagnostics.BeginEpoch("vision");
        Assert.False(diagnostics.RecordSuccess(late));
        Assert.False(diagnostics.RecordFailure(late));
        Assert.False(Assert.Single(diagnostics.GetSnapshots("vision")).IsReady);
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch));
        Assert.False(Assert.Single(diagnostics.GetSnapshots("vision")).IsReady);
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch));
        var current = Assert.Single(diagnostics.GetSnapshots("vision"));
        Assert.Equal(4, current.SuccessfullyDecodedCount);
        Assert.Equal(epoch.Number, current.ReceiverEpoch);
        Assert.NotEqual(oldEpoch.Number, current.ReceiverEpoch);
        Assert.True(current.IsReady);
    }

    /// <summary>送信元ごとに準備状態を判定し、送信元不明の復号失敗で全送信元が準備不可になった後は、新たに復号できた送信元だけが復帰することを確認します。</summary>
    [Fact]
    public void SourcesHaveIndependentProgressAndFailureDoesNotInventASource()
    {
        var diagnostics = new ServiceReceiveDiagnostics(Identity());
        var epoch = diagnostics.BeginEpoch("tracker");
        for (var i = 0; i < 2; i++)
            diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch), "duck", "ibis", "id-a", "a:1");
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch), "tigers", "TIGERs", "id-b", "b:1");
        var snapshots = diagnostics.GetSnapshots("tracker");
        Assert.True(Assert.Single(snapshots, s => s.SourceKey == "duck").IsReady);
        Assert.False(Assert.Single(snapshots, s => s.SourceKey == "tigers").IsReady);
        diagnostics.RecordFailure(diagnostics.BeginReceive(epoch));
        Assert.All(diagnostics.GetSnapshots("tracker"), s => Assert.False(s.IsReady));
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch), "duck", "ibis", "id-a", "a:2");
        snapshots = diagnostics.GetSnapshots("tracker");
        Assert.True(Assert.Single(snapshots, s => s.SourceKey == "duck").IsReady);
        Assert.False(Assert.Single(snapshots, s => s.SourceKey == "tigers").IsReady);
        Assert.All(snapshots, s => Assert.Equal(1, s.DecodeFailureCount));
    }

    /// <summary>時計が逆行すると、照会や逆行前の受信処理の完了では鮮度が復帰せず、受信処理の途中で逆行した場合も経過時間は不明のままになることを確認します。</summary>
    [Fact]
    public void ClockRegressionCannotBeRepairedByPollingOrAnOldAttempt()
    {
        var clock = new ManualClock();
        var diagnostics = new ServiceReceiveDiagnostics(Identity(), clock);
        var epoch = diagnostics.BeginEpoch("vision");
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch));
        diagnostics.RecordSuccess(diagnostics.BeginReceive(epoch));
        clock.Advance(TimeSpan.FromSeconds(4));
        var attempt = diagnostics.BeginReceive(epoch);
        diagnostics.GetSnapshots("vision");
        clock.Advance(TimeSpan.FromSeconds(-1));
        Assert.False(Assert.Single(diagnostics.GetSnapshots("vision")).IsReady);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(Assert.Single(diagnostics.GetSnapshots("vision")).DecodeAgeUpperBound);
        diagnostics.RecordSuccess(attempt);
        Assert.Null(Assert.Single(diagnostics.GetSnapshots("vision")).DecodeAgeUpperBound);
        var invalid = diagnostics.BeginReceive(epoch);
        clock.Advance(TimeSpan.FromSeconds(-1));
        diagnostics.RecordSuccess(invalid);
        Assert.Null(Assert.Single(diagnostics.GetSnapshots("vision")).DecodeAgeUpperBound);
    }

    /// <summary>実行識別情報の欠落、短いコンテナ ID、世代ゼロでは、資源の識別情報を生成しないことを確認します。</summary>
    [Theory]
    [InlineData(null, "duck", null, null)]
    [InlineData("run", "duck", "short", "1")]
    [InlineData("run", "duck", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "0")]
    public void InvalidAttributionDoesNotCreateAnIdentity(string? run, string? resource, string? container, string? generation)
        => Assert.Null(ServiceReceiveDiagnostics.ParseIdentity(run, resource, container, generation));

    /// <summary>設定から読み取った資源の識別情報と世代が、受信診断の出力にもそのまま残ることを確認します。</summary>
    [Fact]
    public void ExplicitIdentityAndGenerationArePreserved()
    {
        var identity = Identity(2);
        Assert.Equal(identity, ServiceReceiveDiagnostics.ParseIdentity(identity.RunId, identity.ResourceId,
            identity.ContainerId, "2"));
        var diagnostics = new ServiceReceiveDiagnostics(identity);
        Assert.Equal(identity, Assert.Single(diagnostics.GetSnapshots("vision")).Identity);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks = TimeSpan.TicksPerSecond;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(TimeSpan duration) => ticks += duration.Ticks;
    }
}
