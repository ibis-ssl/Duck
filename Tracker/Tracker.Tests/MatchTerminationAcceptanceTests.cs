using System.Collections.Concurrent;
using Duck.Testing.RefereeDriver;
using Duck.Testing.RefereeDriver.Hosting;

namespace Tracker.Tests;

/// <summary>試合の初期設定と終了判定の根拠が結果にどう記録されるかを検証します。</summary>
public sealed class MatchTerminationAcceptanceTests
{
    /// <summary>青チームの初期陣地と、シミュレーターへの設定送信先・応答元・応答サイズ・受信時刻を結果に残すことを確認します。</summary>
    [Fact]
    public async Task InitialSimulatorSetupResponseIsPersistedWithDestinationAndTiming()
    {
        var writer = new AspireAcceptanceResultWriter(new ConcurrentQueue<RefereeCommandSnapshot>());
        writer.RecordInitialSetupBlueTeamOnPositiveHalf(false);
        writer.RecordInitialSetupSimulatorResponse(new SimulatorResponseObservation(
            "response_received", "172.18.0.5:10300", 2, [], "response observed",
            "172.18.0.5", 10300,
            DateTimeOffset.Parse("2026-11-10T12:00:00Z"),
            DateTimeOffset.Parse("2026-11-10T12:00:00.001Z"),
            DateTimeOffset.Parse("2026-11-10T12:00:00.002Z")));
        using var artifacts = new TemporaryDirectory();
        var path = Path.Combine(artifacts.Path, "acceptance-result.json");

        await writer.WriteAsync(path, "initial_simulator_setup", null, null, null, null, null, null);

        using var result = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var observation = result.RootElement.GetProperty("initialSetupSimulatorResponse");
        Assert.False(result.RootElement.GetProperty("initialSetupBlueTeamOnPositiveHalf").GetBoolean());
        Assert.Equal("response_received", observation.GetProperty("Status").GetString());
        Assert.Equal("172.18.0.5", observation.GetProperty("DestinationIp").GetString());
        Assert.Equal(10300, observation.GetProperty("DestinationPort").GetInt32());
        Assert.Equal("172.18.0.5:10300", observation.GetProperty("RemoteEndpoint").GetString());
        Assert.Equal(2, observation.GetProperty("DatagramBytes").GetInt32());
        Assert.Equal("2026-11-10T12:00:00.002+00:00", observation.GetProperty("ResponseReceivedAtUtc").GetString());
    }

    /// <summary>試合終了時の入力がすべてそろうと成功を記録し、最後の審判指示と時刻も残すことを確認します。</summary>
    [Fact]
    public async Task PostGameIsSuccessfulAndPersistsCompleteFinalInputEvidence()
    {
        var source = new SequenceRefereeCommandSource(
            new RefereeCommandSnapshot(
                Referee.Types.Command.Stop, 10, Stage: Referee.Types.Stage.PostGame, PacketTimestamp: 101));
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 10, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 100);
        var termination = await RefereeDriverFixture.WaitForMatchTerminationAsync(
            source, initial, TimeSpan.FromSeconds(1), CancellationToken.None);
        var snapshots = new ConcurrentQueue<RefereeCommandSnapshot>([initial, termination.LastSnapshot]);
        var writer = new AspireAcceptanceResultWriter(snapshots);
        writer.RecordMatchTermination(
            termination,
            new MatchFinalInputEvidence(true, true, true, true));
        using var artifacts = new TemporaryDirectory();
        var path = Path.Combine(artifacts.Path, "acceptance-result.json");

        await writer.WriteAsync(path, "post_game", 2, 1, 1, null, null, null);

        using var result = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("passed", result.RootElement.GetProperty("status").GetString());
        var match = result.RootElement.GetProperty("matchTermination");
        Assert.Equal("PostGame", match.GetProperty("kind").GetString());
        Assert.Equal("Stop", match.GetProperty("command").GetString());
        Assert.Equal("PostGame", match.GetProperty("stage").GetString());
        Assert.Equal(10u, match.GetProperty("CommandCounter").GetUInt32());
        Assert.Equal(101ul, match.GetProperty("PacketTimestamp").GetUInt64());
        Assert.True(match.GetProperty("finalInputEvidence").GetProperty("IsComplete").GetBoolean());
    }

    /// <summary>制限時間に達すると失敗を記録し、最後の審判指示を残して終了時の入力証拠は空にすることを確認します。</summary>
    [Fact]
    public async Task MaximumTimeIsFailureAndPersistsLastPartialEvidence()
    {
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 20);
        var source = new BlockingRefereeCommandSource();
        var termination = await RefereeDriverFixture.WaitForMatchTerminationAsync(
            source, initial, TimeSpan.FromMilliseconds(30), CancellationToken.None);
        var snapshots = new ConcurrentQueue<RefereeCommandSnapshot>([initial]);
        var writer = new AspireAcceptanceResultWriter(snapshots);
        writer.RecordMatchTermination(termination, null);
        using var artifacts = new TemporaryDirectory();
        var path = Path.Combine(artifacts.Path, "acceptance-result.json");

        await writer.WriteAsync(path, "maximum_time", 1, null, null, null, null, null);

        using var result = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("failed", result.RootElement.GetProperty("status").GetString());
        Assert.Contains("MATCH_MAXIMUM_TIME_REACHED", result.RootElement.GetProperty("failure").GetString());
        var match = result.RootElement.GetProperty("matchTermination");
        Assert.Equal("MaximumTimeReached", match.GetProperty("kind").GetString());
        Assert.Equal("NormalStart", match.GetProperty("command").GetString());
        Assert.Equal(20u, match.GetProperty("CommandCounter").GetUInt32());
        Assert.Single(result.RootElement.GetProperty("refereeCommands").EnumerateArray());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, match.GetProperty("finalInputEvidence").ValueKind);
    }

    /// <summary>試合終了を受信しても最終入力の一部が欠ければ、審判指示の履歴を残して失敗と記録することを確認します。</summary>
    [Fact]
    public async Task PostGameWithoutAllFreshFinalInputsIsFailure()
    {
        var source = new SequenceRefereeCommandSource(
            new RefereeCommandSnapshot(
                Referee.Types.Command.NormalStart, 31, Stage: Referee.Types.Stage.PostGame, PacketTimestamp: 301));
        var initial = new RefereeCommandSnapshot(Referee.Types.Command.NormalStart, 30);
        var termination = await RefereeDriverFixture.WaitForMatchTerminationAsync(
            source, initial, TimeSpan.FromSeconds(1), CancellationToken.None);
        var writer = new AspireAcceptanceResultWriter(
            new ConcurrentQueue<RefereeCommandSnapshot>([initial, termination.LastSnapshot]));
        writer.RecordMatchTermination(
            termination,
            new MatchFinalInputEvidence(true, true, false, true));
        using var artifacts = new TemporaryDirectory();
        var path = Path.Combine(artifacts.Path, "acceptance-result.json");

        await writer.WriteAsync(path, "post_game", 2, 0, 1, null, null, null);

        using var result = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("failed", result.RootElement.GetProperty("status").GetString());
        Assert.Contains("MATCH_FINAL_EVIDENCE_MISSING", result.RootElement.GetProperty("failure").GetString());
        Assert.False(result.RootElement.GetProperty("matchTermination")
            .GetProperty("finalInputEvidence").GetProperty("IsComplete").GetBoolean());
        Assert.Equal(2, result.RootElement.GetProperty("refereeCommands").GetArrayLength());
    }

    /// <summary>試合終了を示すパケットでも、時刻が直前と同じなら新しい終了通知として受け付けないことを確認します。</summary>
    [Fact]
    public async Task PostGameWithUnchangedPacketTimestampIsRejectedAsStale()
    {
        var initial = new RefereeCommandSnapshot(
            Referee.Types.Command.Stop, 40, Stage: Referee.Types.Stage.NormalFirstHalf, PacketTimestamp: 400);
        var source = new SequenceRefereeCommandSource(
            new RefereeCommandSnapshot(
                Referee.Types.Command.Stop, 40, Stage: Referee.Types.Stage.PostGame, PacketTimestamp: 400));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RefereeDriverFixture.WaitForMatchTerminationAsync(
                source, initial, TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.Contains("was not newer", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>終了の根拠がないまま最終段階の結果を書き込むと、終了情報の欠落を示す失敗になることを確認します。</summary>
    [Fact]
    public async Task FinalStageCannotBePersistedAsPassedWithoutTerminationEvidence()
    {
        var writer = new AspireAcceptanceResultWriter(new ConcurrentQueue<RefereeCommandSnapshot>());
        using var artifacts = new TemporaryDirectory();
        var path = Path.Combine(artifacts.Path, "acceptance-result.json");

        await writer.WriteAsync(path, "post_game", 0, null, null, null, null, null);

        using var result = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("failed", result.RootElement.GetProperty("status").GetString());
        Assert.Contains("MATCH_TERMINATION_MISSING", result.RootElement.GetProperty("failure").GetString());
    }

    private sealed class SequenceRefereeCommandSource(params RefereeCommandSnapshot[] snapshots)
        : IRefereeCommandSource
    {
        private readonly Queue<RefereeCommandSnapshot> remaining = new(snapshots);

        public ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (remaining.TryDequeue(out var snapshot))
            {
                return ValueTask.FromResult(snapshot);
            }

            throw new InvalidOperationException("No referee command remains in the test sequence.");
        }
    }

    private sealed class BlockingRefereeCommandSource : IRefereeCommandSource
    {
        public async ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
            uint? previousCommandCounter,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The timeout should cancel the blocked source.");
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("issue49-termination-");

        public string Path => directory.FullName;

        public void Dispose()
        {
            if (directory.Exists)
            {
                directory.Delete(recursive: true);
            }
        }
    }
}
