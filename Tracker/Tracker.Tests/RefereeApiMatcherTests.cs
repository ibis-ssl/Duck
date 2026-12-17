using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;
using System.Text;
using Duck.Testing.Diagnostics;
using Duck.Testing.RefereeDriver;
using Duck.Testing.RefereeDriver.Hosting;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Http;

namespace Tracker.Tests;

/// <summary>審判情報の照合と、試合の開始時・終了時に必要な各入力の準備状況を検証します。</summary>
public sealed class RefereeApiMatcherTests
{
    /// <summary>試合終了時に UDP と API の段階を照合し、既知の得点が異なれば拒否すること。</summary>
    [Theory]
    [InlineData("POST_GAME", null, null, true)]
    [InlineData("POST_GAME", 0u, 0u, true)]
    [InlineData("NORMAL_SECOND_HALF", null, null, false)]
    [InlineData("POST_GAME", 10u, 9u, false)]
    public async Task LinuxMatcherRequiresAlignedPostGameAndRejectsKnownScoreConflicts(
        string apiStage, uint? udpBlue, uint? apiBlue, bool matched)
    {
        await using var fixture = await MatchFixture.CreateAsync(Referee.Types.Command.Stop);
        var packet = CreatePacket(8, Referee.Types.Command.Stop);
        packet.Stage = Referee.Types.Stage.PostGame;
        packet.PacketTimestamp = 2;
        if (udpBlue is { } score)
            packet.Blue.Score = score;
        else
            packet.Blue.ClearScore();
        await fixture.SupplyBytesAsync(packet.ToByteArray());
        fixture.Api.Queue(new ApiSocket("STOP", "STOP", stage: apiStage, blueScore: apiBlue));

        var result = await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(matched, result.IsReady);
        Assert.Equal(matched ? "Matched" : "PostGameMismatch", result.Reason);
    }

    /// <summary>Linux で新しく届いた一致する試合終了だけを確定すること。</summary>
    [Theory]
    [InlineData(false, false, "POST_GAME", 4u, true)]
    [InlineData(false, true, "POST_GAME", 4u, false)]
    [InlineData(false, true, "NORMAL_SECOND_HALF", 4u, false)]
    [InlineData(true, false, "POST_GAME", 4u, true)]
    [InlineData(true, true, "POST_GAME", 4u, true)]
    [InlineData(true, true, "POST_GAME", 3u, false)]
    [InlineData(true, true, "NORMAL_SECOND_HALF", 4u, false)]
    [InlineData(true, false, "POST_GAME", 3u, false)]
    [InlineData(true, false, "POST_GAME", 4u, false, 1u)]
    public async Task LinuxDriverConfirmsOnlyFreshMatchingPostGame(
        bool clockEnd, bool missing, string apiStage, uint timestamp, bool success, uint apiBlue = 0)
    {
        await using var fixture = await MatchFixture.CreateAsync(Referee.Types.Command.Stop);
        var control = new ClockEndControl();
        var stops = new Queue<RefereeLifecycleObservation>();
        var postGameIndex = clockEnd ? 4 : 1;
        long sequence = 0;
        for (var index = 1; index <= postGameIndex; index++)
        {
            var stop = index < postGameIndex;
            var packet = CreatePacket((uint)(7 + index), Referee.Types.Command.Stop);
            packet.Stage = stop ? Referee.Types.Stage.NormalSecondHalf : Referee.Types.Stage.PostGame;
            packet.PacketTimestamp = stop ? (ulong)index : timestamp;
            packet.StageTimeLeft = 0;
            if (!stop && missing)
                packet.Blue.ClearScore();
            await fixture.SupplyBytesAsync(packet.ToByteArray());
            fixture.Api.Queue(new ApiSocket("STOP", "STOP",
                continueActions: stop ? ClockEndControl.Continuation.ContinueActions : [],
                stage: stop ? "NORMAL_SECOND_HALF" : apiStage,
                blueScore: !stop && missing ? null : stop ? 0u : apiBlue));
            var pair = await fixture.ReadAsync();
            if (stop)
            {
                Assert.True(pair.IsReady, pair.Reason);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var matched = await fixture.Matcher.WaitForNextAsync(sequence, timeout.Token);
                stops.Enqueue(matched);
                sequence = matched.RequestSequence;
            }
        }

        var source = new PreparedStopSource(stops, fixture.Matcher);
        var driver = new RefereeDriverFixture(fixture.Service, control, source);

        var result = await driver.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 7, YellowTeamName: "yellow",
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 0),
            TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(clockEnd ? 1 : 0, control.SendCount);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(success
            ? clockEnd ? RefereeMatchTerminationCause.ClockExpiry : RefereeMatchTerminationCause.Unknown
            : RefereeMatchTerminationCause.MaximumDuration, result.Cause);
    }

    /// <summary>Linux で UDP、試合状態、続行候補の一つでも期限切れなら送信しないこと。</summary>
    [Theory]
    [InlineData("udp")]
    [InlineData("matchState")]
    [InlineData("continuation")]
    public async Task LinuxDriverDoesNotSendWhenOneMatchedEvidenceTimestampExpires(string expiredEvidence)
    {
        await using var fixture = await MatchFixture.CreateAsync(Referee.Types.Command.Stop);
        var control = new ClockEndControl();
        var source = new DrivenLifecycleSource(async (index, token) =>
        {
            var stop = index <= 3;
            if (!stop && index != 4)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);

            var packet = CreatePacket((uint)(7 + index), Referee.Types.Command.Stop);
            packet.Stage = stop ? Referee.Types.Stage.NormalSecondHalf : Referee.Types.Stage.PostGame;
            packet.PacketTimestamp = (ulong)index;
            packet.StageTimeLeft = 0;
            await fixture.SupplyBytesAsync(packet.ToByteArray());
            fixture.Api.Queue(new ApiSocket("STOP", "STOP",
                continueActions: stop ? ClockEndControl.Continuation.ContinueActions : [],
                stage: stop ? "NORMAL_SECOND_HALF" : "POST_GAME"));
            await fixture.ReadAsync();
        }, fixture.Matcher, (index, observation) => index == 3 ? expiredEvidence switch
        {
            "udp" => observation with { UdpReceivedAtTimestamp = -TimeSpan.FromSeconds(6).Ticks },
            "matchState" => observation with { ApiMatchStateParsedAtTimestamp = -TimeSpan.FromSeconds(6).Ticks },
            _ => observation with { ApiContinuationParsedAtTimestamp = -TimeSpan.FromSeconds(6).Ticks },
        } : observation);
        var driver = new RefereeDriverFixture(fixture.Service, control, source);
        using var cancellation = new CancellationTokenSource();
        var continuation = driver.ContinueMatchUntilPostGameAsync(
            new(Referee.Types.Command.NormalStart, 7, YellowTeamName: "yellow",
                Stage: Referee.Types.Stage.NormalSecondHalf, PacketTimestamp: 0),
            TimeSpan.FromSeconds(10), cancellation.Token);

        try
        {
            var completed = await Task.WhenAny(control.SocketGuardValidation.Task, continuation)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(control.SocketGuardValidation.Task, completed);
            Assert.False(await control.SocketGuardValidation.Task);
            Assert.Equal(0, control.SendCount);
        }
        finally
        {
            await cancellation.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await continuation.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>試合の制限時間に入力の準備を含めず、停止の照合結果を順に返した後は実際の照合器で試合終了を待つ。</summary>
    private sealed class PreparedStopSource(Queue<RefereeLifecycleObservation> stops, RefereeApiMatcher matcher)
        : IRefereeLifecycleObservationSource
    {
        /// <summary>準備した停止情報を使い切ったら、直前より新しい審判情報を待つ。</summary>
        public Task<RefereeLifecycleObservation> WaitForNextAsync(long sequence, CancellationToken token) =>
            stops.TryDequeue(out var stop) ? Task.FromResult(stop) : matcher.WaitForNextAsync(sequence, token);
    }

    private sealed class DrivenLifecycleSource(
        Func<int, CancellationToken, Task> supply, RefereeApiMatcher matcher,
        Func<int, RefereeLifecycleObservation, RefereeLifecycleObservation>? transform = null) : IRefereeLifecycleObservationSource
    {
        private int index;

        public async Task<RefereeLifecycleObservation> WaitForNextAsync(long sequence, CancellationToken token)
        {
            await supply(++index, token);
            var observation = await matcher.WaitForNextAsync(sequence, token);
            return transform?.Invoke(index, observation) ?? observation;
        }
    }

    private sealed class ClockEndControl : IGameControllerControlClient
    {
        internal static readonly GameControllerContinuationState Continuation =
            new("Stop", "Stop", "NORMAL_SECOND_HALF", TimeSpan.Zero,
                [new("END_GAME", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)]);

        public int SendCount { get; private set; }
        public TaskCompletionSource<bool> SocketGuardValidation { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken token) =>
            Task.FromResult<GameControllerContinuationState?>(Continuation);

        public Task SendContinueActionAsync(GameControllerContinueAction action, CancellationToken token)
        {
            Assert.Equal(GameControllerContinueAction.EndGame, action);
            SendCount++;
            return Task.CompletedTask;
        }

        public async Task<bool> SendContinueActionAsync(GameControllerContinueAction action,
            Func<CancellationToken, Task<bool>> validateAfterInitialOutput, CancellationToken token)
        {
            var isValid = await validateAfterInitialOutput(token);
            SocketGuardValidation.TrySetResult(isValid);
            if (!isValid)
                return false;
            await SendContinueActionAsync(action, token);
            return true;
        }
    }

    /// <summary>稼働と健全性だけでは不十分で、識別情報とサービスの動作記録がそろえば準備完了となり、実行 ID が混在すると拒否することを確認します。</summary>
    [Fact]
    public void ParticipantReadinessRequiresPositiveIdentityAndServiceEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var expected = new[] { "tigers-blue", "autoref-tigers", "ssl-log-recorder", "crane" };
        var valid = expected.Select(resource => new MatchParticipantResourceEvidence(
            resource, "Running", "Healthy", $"instance-{resource}", new string('a', 64), "run-1",
            resource is "tigers-blue" or "autoref-tigers" or "ssl-log-recorder",
            resource is "tigers-blue" or "autoref-tigers" or "ssl-log-recorder" ? now : null,
            resource == "ssl-log-recorder" ? 1234 : null,
            resource == "ssl-log-recorder" ? now : null)).ToArray();

        Assert.False(new MatchParticipantResourceEvidence("tigers-blue", "Running", "Healthy").IsReady);
        Assert.True(MatchControllerReadinessProbe.IsParticipantEvidenceReady(
            new MatchParticipantStatusEvidence(now, valid), expected, now));
        Assert.False(MatchControllerReadinessProbe.IsParticipantEvidenceReady(
            new MatchParticipantStatusEvidence(now, valid.Select(resource =>
                resource with { RunId = resource.ResourceId == "crane" ? "other-run" : "run-1" }).ToArray()),
            expected, now));
    }

    /// <summary>参加状態の JSON に対象サービスの動作記録があれば、その健全性欄が未設定でも初期準備が完了することを確認します。</summary>
    [Fact]
    public async Task InitialReadinessConsumesPositiveAppHostServiceEvidenceFromParticipantStatusJson()
    {
        await using var fixture = await MatchFixture.CreateAsync(global::Referee.Types.Command.Stop);
        fixture.Api.Queue(new ApiSocket("STOP", "STOP"));
        Assert.True((await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5))).IsReady);

        var now = DateTimeOffset.UtcNow;
        var fullContainerId = new string('a', 64);
        MatchParticipantResourceEvidence Evidence(string resourceId) => new(
            resourceId,
            "Running",
            resourceId is "tigers-blue" or "autoref-tigers" or "ssl-log-recorder" ? null : "Healthy",
            $"current-{resourceId}",
            fullContainerId,
            "run-114",
            resourceId is "tigers-blue" or "autoref-tigers" or "ssl-log-recorder",
            resourceId is "tigers-blue" or "autoref-tigers" or "ssl-log-recorder" ? now : null,
            resourceId == "ssl-log-recorder" ? 1234 : null,
            resourceId == "ssl-log-recorder" ? now : null);
        var expected = new[] { "tigers-blue", "autoref-tigers", "ssl-log-recorder", "crane" };
        var evidence = new MatchParticipantStatusEvidence(now, expected.Select(Evidence).ToArray());
        var statusPath = Path.Combine(Path.GetTempPath(), $"issue49-participant-status-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(statusPath, System.Text.Json.JsonSerializer.Serialize(evidence,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

        try
        {
            using var clients = new CallbackHttpClientFactory(_ => Task.FromResult(VisionResponse()));
            var probe = CreateReadinessProbe(fixture.Matcher, clients, statusPath);

            var readiness = await probe.WaitForInitialReadinessAsync(CancellationToken.None);

            Assert.True(readiness.ParticipantResourcesReady);
            Assert.True(readiness.IsComplete);
            Assert.Equal(expected, readiness.ParticipantEvidence!.Resources.Select(resource => resource.ResourceId));
            Assert.All(readiness.ParticipantEvidence.Resources.Where(resource =>
                resource.ResourceId is "tigers-blue" or "autoref-tigers" or "ssl-log-recorder"),
                resource => Assert.Null(resource.HealthStatus));
        }
        finally
        {
            File.Delete(statusPath);
        }
    }

    /// <summary>現在の指示番号が待機条件に合えば、API の接続1回・送信なしで準備済みの結果を返すことを確認します。</summary>
    [Fact]
    public async Task WaitForCurrentCanRequireTheFinalRefereeCommandWithoutStartingAnotherRead()
    {
        await using var fixture = await MatchFixture.CreateAsync(global::Referee.Types.Command.Halt);
        fixture.Api.Queue(new ApiSocket("HALT", "HALT"));
        var initial = await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var final = await fixture.Matcher.WaitForCurrentAsync(
            TimeSpan.FromSeconds(1), TimeProvider.System,
            result => result.Udp?.Command.CommandCounter == initial.Udp?.Command.CommandCounter,
            CancellationToken.None);

        Assert.True(final.IsReady);
        Assert.Equal(1, fixture.Api.ConnectCalls);
        Assert.Equal(0, fixture.Api.SendCalls);
    }

    /// <summary>照合した試合状態と同じ API 読み取りから続行候補を受け取ること。</summary>
    [Fact]
    public async Task MatchedLifecycleObservationCarriesContinueActionsFromTheSameApiRead()
    {
        await using var fixture = await MatchFixture.CreateAsync(global::Referee.Types.Command.Stop);
        fixture.Api.Queue(new ApiSocket("STOP", "STOP", continueActions:
        [
            new("END_GAME", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false),
        ]));

        var result = await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var observation = await fixture.Matcher.WaitForNextAsync(0, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.IsReady);
        Assert.Equal(1, fixture.Api.ConnectCalls);
        Assert.Equal(result.Api!.Continuation, observation.ApiContinuation);
        Assert.Equal(fixture.Clock.GetTimestamp(), observation.ObservationClock!.GetTimestamp());
        Assert.NotNull(observation.UdpReceivedAtTimestamp);
        Assert.NotNull(observation.ApiMatchStateParsedAtTimestamp);
        Assert.NotNull(observation.ApiContinuationParsedAtTimestamp);
        Assert.InRange(observation.UdpReceivedAtTimestamp!.Value, 0, fixture.Clock.GetTimestamp());
        Assert.InRange(observation.ApiMatchStateParsedAtTimestamp!.Value, 0, fixture.Clock.GetTimestamp());
        Assert.Equal("END_GAME", Assert.Single(observation.ApiContinuation!.ContinueActions).Type);
    }

    /// <summary>Linux で試合状態と続行候補の受信フレームごとに解析時刻を保持すること。</summary>
    [Fact]
    public async Task LinuxMatcherCarriesSeparateMatchAndContinuationFrameTimestamps()
    {
        await using var fixture = await MatchFixture.CreateAsync(Referee.Types.Command.Stop);
        fixture.Api.Queue(new ApiSocket("STOP", "STOP", clock: fixture.Clock,
            advance: TimeSpan.FromSeconds(2), stage: "NORMAL_FIRST_HALF", separateFrames: true,
            continueActions: [new("END_GAME", "UNKNOWN", "READY_MANUAL", HasContinuationIssues: false)]));

        var result = await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var observation = await fixture.Matcher.WaitForNextAsync(0, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.IsReady);
        Assert.NotNull(observation.ApiContinuationParsedAtTimestamp);
        Assert.True(observation.ApiContinuationParsedAtTimestamp < observation.ApiMatchStateParsedAtTimestamp);
        Assert.Same(fixture.Clock, observation.ObservationClock);
    }

    /// <summary>Vision の確認中に審判の UDP と API の指示が一致しなくなると、照合をやり直して初期準備を未完了とすることを確認します。</summary>
    [Fact]
    public async Task InitialReadinessRechecksRefereeEvidenceAfterVisionProbe()
    {
        await using var fixture = await MatchFixture.CreateAsync(global::Referee.Types.Command.Stop);
        fixture.Api.Queue(new ApiSocket("STOP", "STOP"));
        Assert.True((await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5))).IsReady);
        var requests = 0;
        using var clients = new CallbackHttpClientFactory(async cancellationToken =>
        {
            if (Interlocked.Increment(ref requests) == 2)
            {
                fixture.Api.Queue(new ApiSocket("HALT", "HALT"));
                await fixture.SupplyAsync(global::Referee.Types.Command.Stop, 8);
                await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            return VisionResponse();
        });
        var probe = CreateReadinessProbe(fixture.Matcher, clients);

        var readiness = await probe.WaitForInitialReadinessAsync(CancellationToken.None);

        Assert.False(readiness.GameControllerApiAndRefereeReady);
        Assert.False(readiness.IsComplete);
    }

    /// <summary>Vision の準備待ちが時間切れになっても、参加者の情報を残したまま初期準備を未完了として返すことを確認します。</summary>
    [Fact]
    public async Task InitialVisionTimeoutReturnsIncompleteReadinessWithParticipantEvidence()
    {
        await using var fixture = await MatchFixture.CreateAsync(global::Referee.Types.Command.Stop);
        fixture.Api.Queue(new ApiSocket("STOP", "STOP"));
        Assert.True((await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5))).IsReady);
        var statusPath = Path.Combine(Path.GetTempPath(), $"issue49-participants-{Guid.NewGuid():N}.json");
        var expected = new[] { "tigers-blue", "autoref-tigers", "ssl-log-recorder", "crane" };
        var evidence = new MatchParticipantStatusEvidence(DateTimeOffset.UtcNow,
            expected.Select(resource => new MatchParticipantResourceEvidence(resource, "Running", null)).ToArray());
        await File.WriteAllTextAsync(statusPath, System.Text.Json.JsonSerializer.Serialize(evidence,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        using var clients = new CallbackHttpClientFactory(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var probe = CreateReadinessProbe(fixture.Matcher, clients, statusPath, readinessTimeout: "00:00:01");

        var readiness = await probe.WaitForInitialReadinessAsync(CancellationToken.None);

        Assert.False(readiness.IsComplete);
        Assert.False(readiness.VisionReady);
        Assert.NotNull(readiness.ParticipantEvidence);
        Assert.Equal(expected, readiness.ParticipantEvidence!.Resources.Select(resource => resource.ResourceId));
    }

    /// <summary>終了時の Vision 確認中に別の有効な審判情報へ切り替わると、終了時点の情報が変わったことを示して準備未完了とすることを確認します。</summary>
    [Fact]
    public async Task FinalReadinessRejectsAHealthyReplacementCommandDuringVisionProbe()
    {
        await using var fixture = await MatchFixture.CreateAsync(global::Referee.Types.Command.Stop);
        fixture.Api.Queue(new ApiSocket("STOP", "STOP"));
        var original = await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(original.IsReady);
        var finalSnapshot = original.Udp!.Command;
        using var clients = new CallbackHttpClientFactory(async cancellationToken =>
        {
            fixture.Api.Queue(new ApiSocket("STOP", "STOP"));
            await fixture.SupplyAsync(global::Referee.Types.Command.Stop, 8);
            await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return VisionResponse();
        });
        var probe = CreateReadinessProbe(fixture.Matcher, clients);

        var readiness = await probe.ReadFinalReadinessAsync(finalSnapshot, CancellationToken.None);

        Assert.False(readiness.GameControllerApiAndRefereeReady);
        Assert.False(readiness.IsComplete);
        Assert.Contains("FinalRefereeSnapshotChanged", readiness.FailureReason, StringComparison.Ordinal);
    }

    /// <summary>実serviceの復号と実client/Observerを通り、同packetの証跡と明示状態対応だけで一致する。</summary>
    [Theory]
    [InlineData("HALT", "HALT", global::Referee.Types.Command.Halt)]
    [InlineData("STOP", "STOP", global::Referee.Types.Command.Stop)]
    [InlineData("NORMAL_START", "RUNNING", global::Referee.Types.Command.NormalStart)]
    [InlineData("FORCE_START", "RUNNING", global::Referee.Types.Command.ForceStart)]
    public async Task MatchesFreshActualReceiveAndApiPaths(
        string apiCommand, string apiPhase, global::Referee.Types.Command command)
    {
        await using var fixture = await MatchFixture.CreateAsync(command);
        fixture.Api.Queue(new ApiSocket(apiCommand, apiPhase));
        var result = await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.IsReady);
        Assert.Equal("Matched", result.Reason);
        Assert.NotNull(result.Udp);
        Assert.NotNull(result.Api);
        Assert.Equal(command, result.Udp.Command.Command);
        Assert.Equal((uint)7, result.Udp.Command.CommandCounter);
        Assert.Equal(2, result.Udp.Diagnostic.SuccessfullyDecodedCount);
        Assert.Equal(1, result.Udp.Diagnostic.ReceiverEpoch);
        Assert.Equal(fixture.Identity, result.Udp.Diagnostic.Identity);
        Assert.Equal("192.0.2.70:11003", result.Udp.Diagnostic.SourceKey);
        Assert.Equal(1, result.Api.RequestSequence);
        Assert.Equal(1, result.Api.EndpointGeneration);
        Assert.Equal(MatchFixture.Endpoint, result.Api.Endpoint);
        Assert.Equal(0, fixture.Api.SendCalls);
        Assert.Equal(1, fixture.Api.DisposeCalls);
        Assert.Equal(3, fixture.Receiver.ReceiveCalls);
        Assert.Equal(1, fixture.Receiver.MaxActiveReceives);
        Assert.True(fixture.Matcher.GetCurrent().IsReady);
    }

    /// <summary>無入力、owner欠落、不明age、復号失敗は、GCと同じ名前の指令を与えても準備完了にしない。</summary>
    [Theory]
    [InlineData("NoInput")]
    [InlineData("MissingOwner")]
    [InlineData("UnknownAge")]
    [InlineData("DecodeFailure")]
    public async Task UnusableUdpDoesNotMatch(string condition)
    {
        await using var fixture = await MatchFixture.CreateAsync(
            global::Referee.Types.Command.Halt,
            withOwner: condition != "MissingOwner",
            initialPackets: condition == "NoInput" ? 0 : 2);
        if (condition == "UnknownAge")
        {
            fixture.Clock.Advance(TimeSpan.FromTicks(-1));
            Assert.Null(Assert.Single(fixture.Diagnostics.GetSnapshots(RefereeReceiveService.InputId)).DecodeAgeUpperBound);
        }
        if (condition == "DecodeFailure")
        {
            await fixture.SupplyBytesAsync(new byte[] { 0xff });
            Assert.Equal(DiagnosticDecodeStatus.Failed,
                Assert.Single(fixture.Diagnostics.GetSnapshots(RefereeReceiveService.InputId)).DecodeStatus);
        }
        var result = await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.IsReady);
        Assert.False(fixture.Matcher.GetCurrent().IsReady);
        Assert.Equal(0, fixture.Api.SendCalls);
        Assert.Equal(1, fixture.Receiver.MaxActiveReceives);
    }

    /// <summary>双方が正常で新しくても、HALTとSTOPの不一致を一致成功に変換しない。</summary>
    [Fact]
    public async Task DifferentApiCommandIsNotReady()
    {
        await using var fixture = await MatchFixture.CreateAsync();
        fixture.Api.Queue(new ApiSocket("STOP", "STOP"));
        Assert.False((await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5))).IsReady);
        Assert.False(fixture.Matcher.GetCurrent().IsReady);
    }

    /// <summary>APIの取得失敗を新しい正常UDPだけで補完しない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrExpiredApiReadIsNotReady(bool expires)
    {
        await using var fixture = await MatchFixture.CreateAsync();
        fixture.Api.Queue(new ApiSocket("HALT", "HALT", close: !expires,
            clock: fixture.Clock, advance: expires ? MatchFixture.ApiWindow : TimeSpan.Zero));
        Assert.False((await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5))).IsReady);
        Assert.False(fixture.Matcher.GetCurrent().IsReady);
        Assert.Equal(1, fixture.Api.ConnectCalls);
        Assert.Equal(1, fixture.Api.DisposeCalls);
        Assert.Equal(0, fixture.Api.SendCalls);
    }

    /// <summary>pollでAPIやUDPのageを延ばさず、有限窓の境界と直後を区別する。</summary>
    [Fact]
    public async Task PollingDoesNotRefreshEitherEvidence()
    {
        await using var fixture = await MatchFixture.CreateAsync();
        Assert.True((await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5))).IsReady);
        var receivedAt = Assert.Single(fixture.Diagnostics.GetSnapshots(RefereeReceiveService.InputId)).LastReceivedAt;
        fixture.Clock.Advance(MatchFixture.ApiWindow);
        Assert.True(fixture.Matcher.GetCurrent().IsReady);
        fixture.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(fixture.Matcher.GetCurrent().IsReady);
        Assert.False(fixture.Matcher.GetCurrent().IsReady);
        var current = Assert.Single(fixture.Diagnostics.GetSnapshots(RefereeReceiveService.InputId));
        Assert.Equal(2, current.SuccessfullyDecodedCount);
        Assert.Equal(receivedAt, current.LastReceivedAt);
        Assert.Equal(1, fixture.Api.ConnectCalls);
        Assert.Equal(0, fixture.Api.SendCalls);
        Assert.Equal(3, fixture.Receiver.ReceiveCalls);
    }

    /// <summary>API取得中に新しいpacketを受理したら、同counterでも開始時の旧packetへ結果を対応付けない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UdpHeartbeatDuringApiReadKeepsSameCommandPairButCommandChangeInvalidatesIt(bool changesCommand)
    {
        await using var fixture = await MatchFixture.CreateAsync();
        var socket = new ApiSocket("HALT", "HALT", pending: true);
        fixture.Api.Queue(socket);
        var read = fixture.ReadAsync();
        await RequireApiEntryAsync(socket, read);
        var packet = CreatePacket(
            changesCommand ? 8u : 7u,
            changesCommand ? global::Referee.Types.Command.Stop : global::Referee.Types.Command.Halt);
        packet.PacketTimestamp = 2;
        await fixture.SupplyBytesAsync(packet.ToByteArray());
        Assert.Equal(3, Assert.Single(fixture.Diagnostics.GetSnapshots(RefereeReceiveService.InputId)).SuccessfullyDecodedCount);
        socket.Release.TrySetResult();

        var result = await read.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(!changesCommand, result.IsReady);
        Assert.Equal(!changesCommand, fixture.Matcher.GetCurrent().IsReady);
        if (!changesCommand)
        {
            Assert.Equal(2UL, result.Udp!.Command.PacketTimestamp);
            Assert.Equal(7U, result.Udp.Command.CommandCounter);
        }
        Assert.Equal(1, fixture.Receiver.MaxActiveReceives);
    }

    /// <summary>API待ちの間に受信機が再起動したら、同じ指令でも旧受信世代へ結果を公開しない。</summary>
    [Fact]
    public async Task RestartedReceiveEpochRejectsPendingApiPair()
    {
        await using var fixture = await MatchFixture.CreateAsync();
        var socket = new ApiSocket("HALT", "HALT", pending: true);
        fixture.Api.Queue(socket);
        var read = fixture.ReadAsync();
        await RequireApiEntryAsync(socket, read);
        await fixture.RestartAsync();
        var restarted = Assert.Single(fixture.Diagnostics.GetSnapshots(RefereeReceiveService.InputId));
        Assert.Equal(2, restarted.ReceiverEpoch);
        Assert.Equal(4, restarted.SuccessfullyDecodedCount);
        socket.Release.TrySetResult();

        Assert.False((await read.WaitAsync(TimeSpan.FromSeconds(5))).IsReady);
        Assert.False(fixture.Matcher.GetCurrent().IsReady);
    }

    /// <summary>接続先世代を変更した後に旧URL応答が届いても照合値を復活させない。</summary>
    [Fact]
    public async Task ChangedApiEndpointRejectsPendingPair()
    {
        await using var fixture = await MatchFixture.CreateAsync();
        var socket = new ApiSocket("HALT", "HALT", pending: true);
        fixture.Api.Queue(socket);
        var read = fixture.ReadAsync();
        await RequireApiEntryAsync(socket, read);
        fixture.Observer.Reconfigure(new Uri("ws://replacement-controller:8082/api/control"));
        socket.Release.TrySetResult();

        Assert.False((await read.WaitAsync(TimeSpan.FromSeconds(5))).IsReady);
        Assert.False(fixture.Matcher.GetCurrent().IsReady);
    }

    /// <summary>新packetと新requestのSTOP一致後、遅い旧HALT要求で新しい一致を解除も上書きもしない。</summary>
    [Fact]
    public async Task OlderApiCompletionCannotOverwriteNewPacketMatch()
    {
        await using var fixture = await MatchFixture.CreateAsync();
        var oldSocket = new ApiSocket("HALT", "HALT", pending: true);
        fixture.Api.Queue(oldSocket);
        var oldRead = fixture.ReadAsync();
        await RequireApiEntryAsync(oldSocket, oldRead);
        await fixture.SupplyAsync(global::Referee.Types.Command.Stop, 8);
        fixture.Api.Queue(new ApiSocket("STOP", "STOP"));
        var latest = await fixture.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(latest.IsReady);
        Assert.Equal(3, latest.Udp!.Diagnostic.SuccessfullyDecodedCount);
        Assert.Equal(2, latest.Api!.RequestSequence);
        oldSocket.Release.TrySetResult();

        Assert.False((await oldRead.WaitAsync(TimeSpan.FromSeconds(5))).IsReady);
        var current = fixture.Matcher.GetCurrent();
        Assert.True(current.IsReady);
        Assert.Equal(global::Referee.Types.Command.Stop, current.Udp!.Command.Command);
        Assert.Equal(3, current.Udp.Diagnostic.SuccessfullyDecodedCount);
        Assert.Equal(2, current.Api!.RequestSequence);
    }

    /// <summary>新packetの診断受理とcommand公開の隙間で、旧commandと新しいageを組み合わせない。</summary>
    [Fact]
    public async Task AtomicAccessorDoesNotMixCommandWithNextPacketDiagnostics()
    {
        await using var fixture = await MatchFixture.CreateAsync();
        using var release = new ManualResetEventSlim();
        var accepted = NewSignal();
        var before = fixture.Service.GetCurrentObservation();
        Assert.NotNull(before);
        Assert.Equal(2, before.Diagnostic.SuccessfullyDecodedCount);
        Assert.Equal(global::Referee.Types.Command.Halt, before.Command.Command);
        fixture.PublicationHook = boundary =>
        {
            if (boundary != RefereeReceiveBoundary.BeforeCommandPublish) return;
            accepted.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("公開境界fixtureの解放が届かなかった。");
        };
        try
        {
            fixture.Receiver.Supply(CreatePacket(8, global::Referee.Types.Command.Stop).ToByteArray());
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, Assert.Single(fixture.Diagnostics.GetSnapshots(RefereeReceiveService.InputId)).SuccessfullyDecodedCount);
            Assert.Null(fixture.Service.GetCurrentObservation());
        }
        finally
        {
            release.Set();
            fixture.PublicationHook = null;
        }
        await fixture.Receiver.AtReceiveCall(4).WaitAsync(TimeSpan.FromSeconds(5));
        var after = fixture.Service.GetCurrentObservation();
        Assert.NotNull(after);
        Assert.Equal(global::Referee.Types.Command.Stop, after.Command.Command);
        Assert.Equal(3, after.Diagnostic.SuccessfullyDecodedCount);
        Assert.Equal(before.Diagnostic.ReceiverEpoch, after.Diagnostic.ReceiverEpoch);
        Assert.Equal(before.Diagnostic.SourceKey, after.Diagnostic.SourceKey);
    }

    /// <summary>no-opの完了をtimeoutにせず、APIを開始していない具体assertionで識別する。</summary>
    private static async Task RequireApiEntryAsync(ApiSocket socket, Task operation)
    {
        await Task.WhenAny(socket.Entered.Task, operation).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(socket.Entered.Task.IsCompleted, "照合は注入されたAPI観測を開始する。");
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class MatchFixture : IAsyncDisposable
    {
        public static readonly Uri Endpoint = new("ws://game-controller:8082/api/control");
        public static readonly TimeSpan ApiWindow = TimeSpan.FromSeconds(3);
        public MatchClock Clock { get; } = new();
        public ResourceDiagnosticIdentity Identity { get; } =
            new("run-referee-match", "referee-driver", new string('b', 64), 1);
        public ServiceReceiveDiagnostics Diagnostics { get; }
        public MatchReceiver Receiver { get; } = new();
        public RefereeReceiveService Service { get; }
        public ApiSource Api { get; } = new();
        public GameControllerStateObserver Observer { get; }
        public RefereeApiMatcher Matcher { get; }
        public Action<RefereeReceiveBoundary>? PublicationHook { get; set; }
        private CancellationTokenSource runCancellation = new();
        private readonly CancellationTokenSource operationsCancellation = new();
        private readonly List<Task> operations = [];
        private Task run;

        private MatchFixture(bool withOwner)
        {
            Diagnostics = new(withOwner ? Identity : null, Clock);
            Service = new(Receiver, Diagnostics) { BoundaryObserver = boundary => PublicationHook?.Invoke(boundary) };
            Observer = new(Endpoint, (uri, token) =>
                new GameControllerStateClient(uri, Api.ConnectAsync, timeProvider: Clock).ReadLifecycleStateAsync(token),
                ApiWindow, Clock);
            Matcher = new(Service, Observer);
            run = Service.RunAsync(runCancellation.Token);
        }

        public static async Task<MatchFixture> CreateAsync(
            global::Referee.Types.Command command = global::Referee.Types.Command.Halt,
            bool withOwner = true, int initialPackets = 2)
        {
            var fixture = new MatchFixture(withOwner);
            try
            {
                for (var i = 0; i < initialPackets; i++)
                    fixture.Receiver.Supply(CreatePacket(7, command).ToByteArray());
                await fixture.Receiver.AtReceiveCall(initialPackets + 1).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(fixture.run.IsCompleted);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public Task<RefereeApiMatchResult> ReadAsync()
        {
            var task = Matcher.ReadAsync(operationsCancellation.Token);
            operations.Add(task);
            return task;
        }

        public Task SupplyAsync(global::Referee.Types.Command command, uint counter) =>
            SupplyBytesAsync(CreatePacket(counter, command).ToByteArray());

        public async Task SupplyBytesAsync(ReadOnlyMemory<byte> bytes)
        {
            var next = Receiver.ReceiveCalls + 1;
            Receiver.Supply(bytes);
            await Receiver.AtReceiveCall(next).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(run.IsCompleted);
        }

        public async Task RestartAsync()
        {
            await runCancellation.CancelAsync();
            _ = await Record.ExceptionAsync(async () => await run.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(run.IsCompleted);
            runCancellation.Dispose();
            runCancellation = new();
            var target = Receiver.ReceiveCalls + 3;
            run = Service.RunAsync(runCancellation.Token);
            Receiver.Supply(CreatePacket(7, global::Referee.Types.Command.Halt).ToByteArray());
            Receiver.Supply(CreatePacket(7, global::Referee.Types.Command.Halt).ToByteArray());
            await Receiver.AtReceiveCall(target).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(run.IsCompleted);
        }

        public async ValueTask DisposeAsync()
        {
            Api.ReleaseAll();
            await operationsCancellation.CancelAsync();
            await runCancellation.CancelAsync();
            var all = Task.WhenAll(operations.Append(run));
            _ = await Record.ExceptionAsync(async () => await all.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(all.IsCompleted, "照合fixtureの受信/API全Taskを回収する。");
            await Service.DisposeAsync();
            Api.DisposeAll();
            runCancellation.Dispose();
            operationsCancellation.Dispose();
        }
    }

    private sealed class ApiSource
    {
        private readonly Queue<ApiSocket> queued = new();
        private readonly List<ApiSocket> sockets = [];
        public int ConnectCalls { get; private set; }
        public int SendCalls => sockets.Sum(s => s.SendCalls);
        public int DisposeCalls => sockets.Sum(s => s.DisposeCalls);
        public void Queue(ApiSocket socket) { queued.Enqueue(socket); sockets.Add(socket); }
        public Task<WebSocket> ConnectAsync(Uri endpoint, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ConnectCalls++;
            if (queued.TryDequeue(out var socket)) return Task.FromResult<WebSocket>(socket);
            socket = new ApiSocket("HALT", "HALT");
            sockets.Add(socket);
            return Task.FromResult<WebSocket>(socket);
        }
        public void ReleaseAll() { foreach (var socket in sockets) socket.Release.TrySetResult(); }
        public void DisposeAll() { foreach (var socket in sockets) socket.Dispose(); }
    }

    private sealed class ApiSocket : WebSocket
    {
        private readonly byte[][] payloads;
        private readonly bool close;
        private readonly bool separateFrames;
        private readonly MatchClock? clock;
        private readonly TimeSpan advance;
        private int payloadIndex;
        private bool disposed;
        public TaskCompletionSource Entered { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();
        public int SendCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public ApiSocket(string command, string phase, bool pending = false, bool close = false,
            MatchClock? clock = null, TimeSpan advance = default,
            IReadOnlyList<GameControllerContinueActionStatus>? continueActions = null,
            string? stage = null, uint? blueScore = null, bool separateFrames = false)
        {
            var matchState = new
            {
                matchState = new
                {
                    command = new { type = command, forTeam = "UNKNOWN" },
                    gameState = new { type = phase },
                    stage,
                    teamState = new Dictionary<string, object>
                    {
                        ["BLUE"] = new { goals = blueScore },
                        ["YELLOW"] = new { goals = 0u },
                    },
                }
            };
            var gcState = new
            {
                gcState = new
                {
                    continueActions = (continueActions ?? Array.Empty<GameControllerContinueActionStatus>())
                        .Select(action => new
                        {
                            type = action.Type,
                            forTeam = action.ForTeam,
                            state = action.State,
                            continuationIssues = action.ContinuationIssues ?? Array.Empty<string>(),
                        }).ToArray(),
                },
            };
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            payloads = separateFrames
                ? [System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(gcState, options),
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(matchState, options)]
                : [System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { matchState = matchState.matchState, gcState = gcState.gcState }, options)];
            this.separateFrames = separateFrames;
            this.close = close;
            this.clock = clock;
            this.advance = advance;
            if (!pending) Release.TrySetResult();
        }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            if (!separateFrames || payloadIndex > 0)
                clock?.Advance(advance);
            token.ThrowIfCancellationRequested();
            if (close) return new(0, WebSocketMessageType.Close, true);
            var payload = payloads[payloadIndex++];
            payload.AsSpan().CopyTo(buffer.AsSpan());
            return new(payload.Length, WebSocketMessageType.Text, true);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type,
            bool endOfMessage, CancellationToken token)
        {
            SendCalls++;
            throw new InvalidOperationException("観測専用fixtureで書込みを行わない。");
        }
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            Task.CompletedTask;
        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            DisposeCalls++;
        }
    }

    private static global::Referee CreatePacket(uint counter, global::Referee.Types.Command command) => new()
    {
        PacketTimestamp = 1,
        Stage = global::Referee.Types.Stage.NormalFirstHalf,
        Command = command,
        CommandCounter = counter,
        CommandTimestamp = 1,
        Yellow = CreateTeam("yellow"),
        Blue = CreateTeam("blue"),
    };

    private static global::Referee.Types.TeamInfo CreateTeam(string name) => new()
    {
        Name = name,
        Score = 0,
        RedCards = 0,
        YellowCards = 0,
        Timeouts = 0,
        TimeoutTime = 0,
        Goalkeeper = 0,
    };

    private static MatchControllerReadinessProbe CreateReadinessProbe(
        RefereeApiMatcher matcher, IHttpClientFactory httpClientFactory,
        string? participantStatusPath = null, string readinessTimeout = "00:00:01")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MatchController:VisionHealthUri"] = "http://vision.test/health/vision",
            ["MatchController:ParticipantResources"] = "tigers-blue,autoref-tigers,ssl-log-recorder,crane",
            ["MatchController:ParticipantStatusPath"] = participantStatusPath ?? Path.Combine(Path.GetTempPath(), "issue49-participant-status-test.json"),
            ["MatchController:ReadinessTimeout"] = readinessTimeout,
        }).Build();
        return new(matcher, httpClientFactory, configuration, TimeProvider.System);
    }

    private static HttpResponseMessage VisionResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"IsReady\":true}", Encoding.UTF8, "application/json"),
    };

    private sealed class CallbackHttpClientFactory(
        Func<CancellationToken, Task<HttpResponseMessage>> callback) : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient client = new(new CallbackHttpMessageHandler(callback));

        public HttpClient CreateClient(string name) => client;
        public void Dispose() => client.Dispose();
    }

    private sealed class CallbackHttpMessageHandler(
        Func<CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => callback(cancellationToken);
    }

    private sealed class MatchReceiver : IRefereeDatagramReceiver
    {
        private readonly Channel<ReadOnlyMemory<byte>> packets = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> calls = new();
        private int receiveCalls;
        private int activeReceives;
        private int maxActiveReceives;

        public int ReceiveCalls => Volatile.Read(ref receiveCalls);
        public int MaxActiveReceives => Volatile.Read(ref maxActiveReceives);

        public Task AtReceiveCall(int number) => GetSignal(number).Task;

        public void Supply(ReadOnlyMemory<byte> packet)
        {
            if (!packets.Writer.TryWrite(packet))
                throw new InvalidOperationException("競合fixtureへpacketを供給できなかった。");
        }

        public async ValueTask<RefereeReceivedDatagram> ReceiveAsync(
            Func<ServiceReceiveDiagnostics.ReceiveAttempt> captureReceive,
            CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref activeReceives);
            Interlocked.Exchange(ref maxActiveReceives, Math.Max(active, MaxActiveReceives));
            GetSignal(Interlocked.Increment(ref receiveCalls)).TrySetResult();
            try
            {
                var packet = await packets.Reader.ReadAsync(cancellationToken);
                return new(packet, new IPEndPoint(IPAddress.Parse("192.0.2.70"), 11003), captureReceive());
            }
            finally
            {
                Interlocked.Decrement(ref activeReceives);
            }
        }

        private TaskCompletionSource GetSignal(int number) => calls.GetOrAdd(number, _ => NewSignal());
    }

    /// <summary>読取期限用の単発timerを実時間に依存せず進める。</summary>
    private sealed class MatchClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ReadTimer> timers = [];
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (gate) return timestamp; }
        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 10, 22, 0, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ReadTimer(this, callback, state);
            lock (gate) timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            List<Action> callbacks = [];
            lock (gate)
            {
                timestamp += elapsed.Ticks;
                foreach (var timer in timers)
                    if (timer.TakeDueCallback(timestamp) is { } callback)
                        callbacks.Add(callback);
            }
            foreach (var callback in callbacks) callback();
        }

        private sealed class ReadTimer(MatchClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long due = long.MaxValue;
            private bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                    throw new NotSupportedException("読取期限fixtureは単発timerだけを使用する。");
                lock (clock.gate)
                {
                    if (disposed) return false;
                    due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.timestamp + dueTime.Ticks;
                    return true;
                }
            }
            public Action? TakeDueCallback(long now)
            {
                if (disposed || now < due) return null;
                due = long.MaxValue;
                return () => callback(state);
            }
            public void Dispose() { lock (clock.gate) { disposed = true; due = long.MaxValue; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
