using Google.Protobuf;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>ゲームコントローラーの審判信号と黄チーム名による準備判定、および名前を再設定する条件を検証します。</summary>
public sealed class RefereeReadinessStateTests
{
    /// <summary>最初の HALT を受信するまでは準備不可とし、受信後は既知の命令が有効期間内に届けば準備済みを維持することを確認します。</summary>
    [Fact]
    public void GameControllerRequiresInitialHaltThenAcceptsKnownTransitionsWhileFresh()
    {
        var state = new RefereeReadinessState(expectedInitialCommand: 0, TimeSpan.FromSeconds(3));
        var now = DateTimeOffset.UtcNow;

        state.Observe(command: 1, now);
        Assert.False(state.InitialCommandObserved);
        Assert.False(state.IsHealthy(now));

        state.Observe(command: 0, now);
        Assert.True(state.InitialCommandObserved);
        Assert.True(state.IsHealthy(now));

        state.Observe(command: 2, now.AddSeconds(1));
        Assert.True(state.InitialCommandObserved);
        Assert.True(state.IsHealthy(now.AddSeconds(1)));
    }

    /// <summary>審判命令が有効でも、黄チーム名が大文字と小文字を含めて設定値と一致するまでは準備済みにならないことを確認します。</summary>
    [Fact]
    public void GameControllerWaitsForExactYellowTeamNameBeforeReportingHealthy()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new RefereeReadinessState(
            expectedInitialCommand: 0,
            freshnessWindow: TimeSpan.FromSeconds(3),
            expectedYellowTeamName: "crane");

        state.Observe(command: 0, now, yellowTeamName: "Unknown");
        Assert.True(state.IsCommandHealthy(now));
        Assert.False(state.HasExpectedYellowTeamName);
        Assert.False(state.IsHealthy(now));

        state.Observe(command: 0, now.AddSeconds(1), yellowTeamName: "Crane");
        Assert.False(state.HasExpectedYellowTeamName);
        Assert.False(state.IsHealthy(now.AddSeconds(1)));

        state.Observe(command: 1, now.AddSeconds(2), yellowTeamName: "crane");
        Assert.True(state.HasExpectedYellowTeamName);
        Assert.True(state.IsHealthy(now.AddSeconds(2)));
    }

    /// <summary>黄チーム情報のない HALT では準備不可となり、次の有効な命令に正しい黄チーム名があれば準備済みに戻ることを確認します。</summary>
    [Fact]
    public void MissingYellowTeamPacketIsUnhealthyAndAValidPacketRecoversReadiness()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new RefereeReadinessState(
            expectedInitialCommand: (int)Referee.Types.Command.Halt,
            expectedYellowTeamName: "crane");
        var missingYellowPacket = global::Referee.Parser.ParseFrom(
            new global::Referee { Command = Referee.Types.Command.Halt }.ToByteArray());

        GameControllerReadinessMonitor.ObserveRefereePacket(state, missingYellowPacket, now);

        Assert.True(state.IsCommandHealthy(now));
        Assert.False(state.HasExpectedYellowTeamName);
        Assert.False(state.IsHealthy(now));

        var validPacket = new global::Referee
        {
            Command = Referee.Types.Command.NormalStart,
            Yellow = new global::Referee.Types.TeamInfo { Name = "crane" },
        };
        GameControllerReadinessMonitor.ObserveRefereePacket(state, validPacket, now.AddSeconds(1));

        Assert.True(state.HasExpectedYellowTeamName);
        Assert.True(state.IsHealthy(now.AddSeconds(1)));
    }

    /// <summary>黄チーム名の設定要求は 1 秒以上空けて最大 3 回まで送り、規定の名前を確認した後は再送しないことを確認します。</summary>
    [Fact]
    public void TeamNameConfigurationRetriesAtIntervalsThenStopsAndConfirmationSuppressesFurtherSends()
    {
        var policy = new GameControllerTeamNameRetryPolicy();
        var now = DateTimeOffset.UtcNow;

        Assert.True(policy.TryBeginSend(now, expectedNameObserved: false));
        Assert.False(policy.TryBeginSend(now.AddMilliseconds(999), expectedNameObserved: false));
        Assert.True(policy.TryBeginSend(now.AddSeconds(1), expectedNameObserved: false));
        Assert.True(policy.TryBeginSend(now.AddSeconds(2), expectedNameObserved: false));
        Assert.False(policy.TryBeginSend(now.AddSeconds(3), expectedNameObserved: false));
        Assert.False(policy.TryBeginSend(now.AddSeconds(4), expectedNameObserved: true));
    }

    /// <summary>1 回目の設定要求の後に正しい黄チーム名を確認した場合、再送の時刻になっても追加の要求を送らないことを確認します。</summary>
    [Fact]
    public void TeamNameConfigurationSuppressesRetryImmediatelyAfterExpectedNameIsObserved()
    {
        var policy = new GameControllerTeamNameRetryPolicy();
        var now = DateTimeOffset.UtcNow;

        Assert.True(policy.TryBeginSend(now, expectedNameObserved: false));
        Assert.False(policy.TryBeginSend(now.AddSeconds(1), expectedNameObserved: true));
    }

    /// <summary>黄チーム名の復旧要求を 1 秒間隔で 3 回許可し、要求を送ったかどうかにかかわらず、復旧開始から 10 秒で確認の期限に達することを確認します。</summary>
    [Fact]
    public void TeamNameRecoveryAllowsThreeOneSecondRequestsAndFinalConfirmationGrace()
    {
        var policy = new GameControllerTeamNameRetryPolicy(
            maximumAttempts: 3,
            retryInterval: TimeSpan.FromSeconds(1),
            requestTimeout: TimeSpan.FromSeconds(2));
        var firstRecovery = DateTimeOffset.UtcNow;

        Assert.True(policy.TryBeginSend(firstRecovery, expectedNameObserved: false));
        policy.RecordSendCompleted(firstRecovery);
        Assert.True(policy.TryBeginSend(firstRecovery.AddSeconds(1), expectedNameObserved: false));
        policy.RecordSendCompleted(firstRecovery.AddSeconds(1));
        Assert.True(policy.TryBeginSend(firstRecovery.AddSeconds(2), expectedNameObserved: false));
        policy.RecordSendCompleted(firstRecovery.AddSeconds(2));
        Assert.False(policy.IsRecoveryExpired(firstRecovery, firstRecovery.AddSeconds(3)));
        Assert.False(policy.IsRecoveryExpired(firstRecovery, firstRecovery.AddSeconds(9.999)));
        Assert.True(policy.IsRecoveryExpired(firstRecovery, firstRecovery.AddSeconds(10)));

        var laterRecovery = firstRecovery.AddSeconds(20);
        Assert.False(policy.IsRecoveryExpired(laterRecovery, laterRecovery.AddMilliseconds(999)));
        Assert.False(policy.IsRecoveryExpired(laterRecovery, laterRecovery.AddSeconds(9)));

        var noRequestPolicy = new GameControllerTeamNameRetryPolicy();
        Assert.False(noRequestPolicy.IsRecoveryExpired(firstRecovery, firstRecovery.AddSeconds(9.999)));
        Assert.True(noRequestPolicy.IsRecoveryExpired(firstRecovery, firstRecovery.AddSeconds(10)));
    }

    /// <summary>起動時に名前の設定を 2 回試みた場合、復旧中に残り 1 回だけ送信でき、復旧期限の 10 秒までは確認を待つことを確認します。</summary>
    [Fact]
    public void StartupAttemptsConsumeTheSameBudgetUsedByLaterRecovery()
    {
        var policy = new GameControllerTeamNameRetryPolicy();
        var startup = DateTimeOffset.UtcNow;
        Assert.True(policy.TryBeginSend(startup, expectedNameObserved: false));
        policy.RecordSendCompleted(startup);
        Assert.True(policy.TryBeginSend(startup.AddSeconds(1), expectedNameObserved: false));
        policy.RecordSendCompleted(startup.AddSeconds(1));

        var recovery = startup.AddSeconds(3);
        Assert.True(policy.TryBeginSend(recovery, expectedNameObserved: false, recovery));
        policy.RecordSendCompleted(recovery);
        Assert.False(policy.TryBeginSend(recovery.AddSeconds(1), expectedNameObserved: false, recovery));
        Assert.False(policy.IsRecoveryExpired(recovery, recovery.AddSeconds(9)));
        Assert.True(policy.IsRecoveryExpired(recovery, recovery.AddSeconds(10)));
    }

    /// <summary>前回の要求が完了してから 1 秒が経ち確認猶予も取れる場合は再送を許可し、復旧期限までに要求と確認を終えられない場合は再送しないことを確認します。</summary>
    [Fact]
    public void RecoveryDoesNotStartARequestThatCannotFinishWithConfirmationGrace()
    {
        var policy = new GameControllerTeamNameRetryPolicy();
        var started = DateTimeOffset.UtcNow;
        Assert.True(policy.TryBeginSend(started, expectedNameObserved: false, started));
        policy.RecordSendCompleted(started.AddSeconds(2));

        Assert.True(policy.TryBeginSend(started.AddSeconds(3), expectedNameObserved: false, started));

        var nearDeadlinePolicy = new GameControllerTeamNameRetryPolicy();
        Assert.True(nearDeadlinePolicy.TryBeginSend(started, expectedNameObserved: false, started));
        nearDeadlinePolicy.RecordSendCompleted(started.AddSeconds(2));
        Assert.False(nearDeadlinePolicy.TryBeginSend(started.AddSeconds(7.001), expectedNameObserved: false, started));
    }

    /// <summary>未知の命令や有効期間切れは準備不可となり、再起動後は最初の HALT を確認し直すことを確認します。</summary>
    [Fact]
    public void UnknownOrStaleCommandIsUnhealthyAndNewGenerationMustSeeHaltAgain()
    {
        var now = DateTimeOffset.UtcNow;
        var generation = new RefereeReadinessState(expectedInitialCommand: 0, TimeSpan.FromSeconds(3));
        generation.Observe(command: 0, now);
        Assert.True(generation.IsHealthy(now));

        generation.Observe(command: 22, now.AddSeconds(1));
        Assert.False(generation.IsHealthy(now.AddSeconds(1)));

        generation.Observe(command: 1, now.AddSeconds(2));
        Assert.True(generation.IsHealthy(now.AddSeconds(2)));
        Assert.False(generation.IsHealthy(now.AddSeconds(6)));

        var restartedGeneration = new RefereeReadinessState(expectedInitialCommand: 0);
        restartedGeneration.Observe(command: 1, now.AddSeconds(7));
        Assert.False(restartedGeneration.InitialCommandObserved);
        Assert.False(restartedGeneration.IsHealthy(now.AddSeconds(7)));
        restartedGeneration.Observe(command: 0, now.AddSeconds(8));
        Assert.True(restartedGeneration.InitialCommandObserved);
        Assert.True(restartedGeneration.IsHealthy(now.AddSeconds(8)));
    }
}
