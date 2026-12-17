using Aspire.Hosting.ApplicationModel;
using Duck.Testing.AppHost;
using Duck.Testing.Diagnostics;
using System.Net;
using System.Text.Json;

namespace Tracker.Tests;

/// <summary>試合参加者の状態ファイルの更新と、参加者ごとの準備完了条件を検証します。</summary>
public sealed class MatchParticipantStatusProjectionTests
{
    /// <summary>Windows で読み取り中は旧状態を保ち、ロックが外れると新しい状態に置き換わることを確認します。</summary>
    [WindowsStatusSharingFact]
    public async Task AtomicStatusWriteRecoversAfterBriefWindowsReaderLock()
    {
        var directory = Path.Combine(Path.GetTempPath(), "duck-status-sharing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "participant-status.json");
        try
        {
            await File.WriteAllTextAsync(path, "old");
            Task writing;
            using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                writing = MatchParticipantStatusProjection.WriteStatusSnapshotAsync(path, "new", CancellationToken.None);
                await Task.WhenAny(writing, Task.Delay(100));
                Assert.Equal("old", await File.ReadAllTextAsync(path));
            }
            await writing.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("new", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path); File.Delete(path + ".tmp"); Directory.Delete(directory);
        }
    }

    /// <summary>Windows でロックが続くと書き込みは時間内にアクセス拒否で終わり、旧状態が残ることを確認します。</summary>
    [WindowsStatusSharingFact]
    public async Task AtomicStatusWriteDoesNotWaitForeverForPersistentWindowsReaderLock()
    {
        var directory = Path.Combine(Path.GetTempPath(), "duck-status-sharing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "participant-status.json");
        try
        {
            await File.WriteAllTextAsync(path, "old");
            using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    MatchParticipantStatusProjection.WriteStatusSnapshotAsync(path, "new", CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("old", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path); File.Delete(path + ".tmp"); Directory.Delete(directory);
        }
    }

    /// <summary>取り消し済みの書き込みはキャンセルされ、旧状態が残ることを確認します。</summary>
    [Fact]
    public async Task AtomicStatusWriteHonorsCancellationWithoutReplacingCurrentSnapshot()
    {
        var directory = Path.Combine(Path.GetTempPath(), "duck-status-sharing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "participant-status.json");
        try
        {
            await File.WriteAllTextAsync(path, "old");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                MatchParticipantStatusProjection.WriteStatusSnapshotAsync(path, "new", cancellation.Token));
            Assert.Equal("old", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path); File.Delete(path + ".tmp"); Directory.Delete(directory);
        }
    }

    /// <summary>参加状態を JSON から復元しても Duck の送信元と世代情報が残り、試合 ID と資源 ID がともに異なる送信元は採用しないことを確認します。</summary>
    [Fact]
    public void ParticipantStatusSnapshotRetainsDuckTrackerSourcesAndGenerationEvidence()
    {
        var containerId = new string('a', 64);
        const string duckResourceName = "duck";
        const string duckResourceId = "duck-wdmzzrcw";
        Assert.NotEqual(duckResourceName, duckResourceId);
        var observedAt = DateTimeOffset.Parse("2026-11-08T12:00:00Z");
        var receiveSources = new ServiceReceiveSnapshot[]
        {
            new(new ResourceDiagnosticIdentity("run-53", duckResourceId, containerId, 7),
                "tracker", 3, "autoref-key", "AutoRef", "autoref-uuid", "172.20.0.5:11010",
                42, 1, observedAt, TimeSpan.FromMilliseconds(25),
                DiagnosticDecodeStatus.Succeeded, true, "Fresh"),
            new(new ResourceDiagnosticIdentity("run-53", duckResourceId, containerId, 7),
                "tracker", 3, "sumatra-key", "Sumatra", "sumatra-uuid", "172.20.0.6:11010",
                21, 0, observedAt, TimeSpan.FromMilliseconds(40),
                DiagnosticDecodeStatus.Succeeded, true, "Fresh"),
            new(new ResourceDiagnosticIdentity("run-53", duckResourceId, containerId, 7),
                "tracker", 3, "ibisduck-tracker", "Duck", "duck-uuid", "172.20.0.2:11010",
                8, 2, observedAt, TimeSpan.FromMilliseconds(15), DiagnosticDecodeStatus.Succeeded, true, "Fresh"),
        };
        var notReady = MatchParticipantStatusProjection.TigersTrackerOutputResult.NotReady(
            "A fresh tracker packet has not arrived yet.", receiveSources, observedAt.AddMilliseconds(-20));
        Assert.False(notReady.Ready);
        var (observedSources, diagnosticsObservedAtUtc) =
            MatchParticipantStatusProjection.PreserveTrackerDiagnostics(null, null, notReady);
        var duckContainerId = containerId;
        var duckEvidence = new MatchParticipantStatusProjection.TigersTrackerOutputResult(
            false, null, "fresh output observed", receiveSources, observedAt,
            duckContainerId, new string('c', 64), "172.20.0.2", DuckResourceId: duckResourceId);
        var duckSelfSources = MatchParticipantStatusProjection.SelectDuckSelfDecodedTrackerSources(
            duckEvidence, "run-53");
        var autoRefResource = new MatchParticipantResourceStatus(
            "autoref-tigers", "Running", "Healthy", "autoref-resource", containerId,
            "run-53", true, observedAt, null, null,
            "Fresh output matched to this participant's current network address.",
            new string('d', 64), "172.20.0.5", receiveSources[0]);
        var snapshot = new MatchParticipantStatusSnapshot(
            observedAt, [autoRefResource], observedSources, diagnosticsObservedAtUtc,
            duckContainerId, new string('c', 64), "172.20.0.2", duckSelfSources);

        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var restored = JsonSerializer.Deserialize<MatchParticipantStatusSnapshot>(
            json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(restored);
        Assert.Equal(observedAt.AddMilliseconds(-20), restored.DuckTrackerDiagnosticsObservedAtUtc);
        Assert.Equal(3, restored.DuckTrackerReceiveSources?.Count);
        var autoRef = Assert.Single(restored.DuckTrackerReceiveSources!, source => source.SourceKey == "autoref-key");
        Assert.Equal(42, autoRef.SuccessfullyDecodedCount);
        Assert.Equal("AutoRef", autoRef.SourceName);
        Assert.Equal("autoref-uuid", autoRef.SourceUuid);
        Assert.Equal("172.20.0.5:11010", autoRef.RemoteEndpoint);
        Assert.Equal("run-53", autoRef.Identity?.RunId);
        Assert.Equal(duckResourceId, autoRef.Identity?.ResourceId);
        Assert.Equal(containerId, autoRef.Identity?.ContainerId);
        Assert.Equal(7, autoRef.Identity?.Generation);
        Assert.Equal(3, autoRef.ReceiverEpoch);
        var sumatra = Assert.Single(restored.DuckTrackerReceiveSources!, source => source.SourceKey == "sumatra-key");
        Assert.Equal(21, sumatra.SuccessfullyDecodedCount);
        Assert.Equal("Sumatra", sumatra.SourceName);
        Assert.Equal("sumatra-uuid", sumatra.SourceUuid);
        Assert.Equal("172.20.0.6:11010", sumatra.RemoteEndpoint);
        var duckSource = Assert.Single(restored.DuckTrackerReceiveSources!, source => source.SourceKey == "ibisduck-tracker");
        Assert.Equal(8, duckSource.SuccessfullyDecodedCount);
        Assert.Equal("Duck", duckSource.SourceName);
        Assert.Equal("duck-uuid", duckSource.SourceUuid);
        var resourceEvidence = Assert.Single(restored.Resources, resource => resource.ResourceId == "autoref-tigers");
        Assert.Equal("172.20.0.5:11010", resourceEvidence.MatchedTrackerReceiveSource?.RemoteEndpoint);
        Assert.Equal("autoref-uuid", resourceEvidence.MatchedTrackerReceiveSource?.SourceUuid);
        Assert.Equal(42, resourceEvidence.MatchedTrackerReceiveSource?.SuccessfullyDecodedCount);
        Assert.Equal(new string('d', 64), resourceEvidence.TrackerOutputNetworkId);
        Assert.Equal("172.20.0.5", resourceEvidence.TrackerOutputNetworkAddress);
        Assert.Equal(duckContainerId, restored.DuckContainerId);
        Assert.Equal(new string('c', 64), restored.DuckNetworkId);
        Assert.Equal("172.20.0.2", restored.DuckNetworkAddress);
        Assert.Single(restored.DuckSelfDecodedTrackerSources!, source => source.SourceKey == "ibisduck-tracker");
        Assert.Single(duckSelfSources!, source => source.SourceKey == "ibisduck-tracker");
        Assert.Null(MatchParticipantStatusProjection.SelectDuckSelfDecodedTrackerSources(
            duckEvidence with { DuckResourceId = null }, "run-53"));
        Assert.Single(MatchParticipantStatusProjection.SelectCurrentDecodedSourcesFromAddress(
            [duckSource with
            {
                SuccessfullyDecodedCount = 3,
                DecodeStatus = DiagnosticDecodeStatus.Succeeded,
                RemoteEndpoint = "172.20.0.2:11010",
            }], "172.20.0.2", "run-53", duckResourceId, duckContainerId));
        Assert.Empty(MatchParticipantStatusProjection.SelectCurrentDecodedSourcesFromAddress(
            [duckSource with
            {
                SuccessfullyDecodedCount = 3,
                DecodeStatus = DiagnosticDecodeStatus.Succeeded,
                RemoteEndpoint = "172.20.0.2:11010",
            }], "172.20.0.2", "another-run", "duck-instance", duckContainerId));
    }

    /// <summary>現在の Duck の送信元を選び、アドレスや試合の不一致、重複、古い情報、未来の受信時刻を拒むことを確認します。</summary>
    [Fact]
    public void TigersTrackerOutputRequiresFreshCountedDecodeFromCurrentDuckAndNetworkSource()
    {
        var containerId = new string('a', 64);
        var endpoint = new IPEndPoint(IPAddress.Parse("172.20.0.4"), 11010).ToString();
        var observedAt = DateTimeOffset.UtcNow;
        var valid = TrackerSnapshot(containerId, endpoint) with { LastReceivedAt = observedAt };

        Assert.True(NativeTrackerOutputReadiness.TrySelectFreshCurrentSource(
            [valid], "run-1", "duck-instance", containerId, IPAddress.Parse("172.20.0.4"),
            TimeSpan.FromMilliseconds(100), observedAt, out var selected, out _));
        Assert.Same(valid, selected);

        var otherTigersPublisher = valid with
        {
            SourceKey = "autoref-tigers",
            SourceUuid = "autoref-uuid",
            RemoteEndpoint = "172.20.0.5:11010",
        };
        Assert.True(NativeTrackerOutputReadiness.TrySelectFreshCurrentSource(
            [valid, otherTigersPublisher], "run-1", "duck-instance", containerId,
            IPAddress.Parse("172.20.0.4"), TimeSpan.FromMilliseconds(100), observedAt,
            out selected, out _));
        Assert.Same(valid, selected);

        Assert.False(NativeTrackerOutputReadiness.TrySelectFreshCurrentSource(
            [valid with { RemoteEndpoint = "172.20.0.9:11010" }], "run-1", "duck-instance", containerId,
            IPAddress.Parse("172.20.0.4"), TimeSpan.Zero, observedAt, out _, out _));
        Assert.False(NativeTrackerOutputReadiness.TrySelectFreshCurrentSource(
            [valid with { Identity = new ResourceDiagnosticIdentity("other-run", "duck-instance", containerId, 2) }],
            "run-1", "duck-instance", containerId, IPAddress.Parse("172.20.0.4"),
            TimeSpan.Zero, observedAt, out _, out _));
        Assert.False(NativeTrackerOutputReadiness.TrySelectFreshCurrentSource(
            [valid with { DecodeAgeUpperBound = TimeSpan.FromSeconds(4.95) }],
            "run-1", "duck-instance", containerId, IPAddress.Parse("172.20.0.4"),
            TimeSpan.FromMilliseconds(100), observedAt, out _, out _));
        Assert.False(NativeTrackerOutputReadiness.TrySelectFreshCurrentSource(
            [valid, valid with { SourceUuid = "duplicate" }],
            "run-1", "duck-instance", containerId, IPAddress.Parse("172.20.0.4"),
            TimeSpan.Zero, observedAt, out _, out _));
        Assert.False(NativeTrackerOutputReadiness.TrySelectFreshCurrentSource(
            [valid with { LastReceivedAt = observedAt.AddSeconds(2) }],
            "run-1", "duck-instance", containerId, IPAddress.Parse("172.20.0.4"),
            TimeSpan.Zero, observedAt, out _, out _));
    }

    /// <summary>コンテナの完全な ID が一致すれば作成時刻を読み取れ、別の ID なら照合に失敗することを確認します。</summary>
    [Fact]
    public void DockerInspectEvidenceRequiresCurrentFullIdLabelsAndNetwork()
    {
        var target = new MatchParticipantCurrentTarget("resource-instance", new string('a', 64), "Running");

        Assert.True(VerifiedContainerLogEvidence.TryParse(
            InspectJson(target.ContainerId, "2026-11-04T11:59:00.000000000Z"),
            target,
            "run-1",
            "stack-1",
            "tigers-blue",
            out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(DateTimeOffset.Parse("2026-11-04T11:59:00Z"), parsed.CreatedAtUtc);

        Assert.False(VerifiedContainerLogEvidence.TryParse(
            InspectJson(new string('b', 64), "2026-11-04T11:59:00.000000000Z"),
            target,
            "run-1",
            "stack-1",
            "tigers-blue",
            out _));
    }

    /// <summary>コンテナ作成後にたまった起動ログは準備の根拠になり、作成前のログは根拠にならないことを確認します。</summary>
    [Fact]
    public void DockerGenerationTimestampAcceptsNewStartupBacklogAndRejectsOldTimestamp()
    {
        var resource = new ContainerResource("tigers-blue", "tigers-image");
        var created = DateTimeOffset.Parse("2026-11-04T12:00:00Z");
        var tracker = new MatchParticipantLogEvidenceTracker(
            [resource], "run-1", new TestTimeProvider(created.AddSeconds(5)));
        var target = new MatchParticipantCurrentTarget("resource-instance", new string('c', 64), "Running");
        tracker.SetCurrentTarget(resource, target, generationBoundaryUtc: created);

        tracker.ObserveLogLine(resource, "2026-11-04T12:00:00.100000000Z INFO Received geometry from vision", 1);
        tracker.ObserveLogLine(resource, "2026-11-04T12:00:00.200000000Z INFO Publishing vision tracking packets to 224.5.23.2:11010", 2);
        Assert.True(tracker.GetEvidence(resource).IsReady);

        tracker.SetCurrentTarget(resource, target with { ContainerId = new string('d', 64) },
            generationBoundaryUtc: created.AddSeconds(3));
        tracker.ObserveLogLine(resource, "2026-11-04T12:00:01.100000000Z INFO Received geometry from vision", 1);
        tracker.ObserveLogLine(resource, "2026-11-04T12:00:01.200000000Z INFO Publishing vision tracking packets to 224.5.23.2:11010", 2);
        Assert.False(tracker.GetEvidence(resource).IsReady);
    }

    /// <summary>同一のコンテナ ID でも作成時刻とネットワーク情報が変われば別世代と判定することを確認します。</summary>
    [Fact]
    public void DockerGenerationRevalidationRejectsChangedCreatedOrNetworkIdentity()
    {
        var target = new MatchParticipantCurrentTarget("resource-instance", new string('e', 64), "Running");
        Assert.True(VerifiedContainerLogEvidence.TryParse(
            InspectJson(target.ContainerId, "2026-11-04T11:59:00Z"), target, "run-1", "stack-1", "tigers-blue", out var before));
        Assert.True(VerifiedContainerLogEvidence.TryParse(
            InspectJson(target.ContainerId, "2026-11-04T11:59:01Z", networkId: new string('f', 64)), target,
            "run-1", "stack-1", "tigers-blue", out var after));

        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.False(before.IsSameGeneration(after));
    }

    /// <summary>コンテナ ID・作成時刻・ネットワークが同じでも、起動時刻と再起動回数が変わると別世代と判定することを確認します。</summary>
    [Fact]
    public void DockerRestartIsANewGenerationEvenWhenIdCreatedAndNetworkAreUnchanged()
    {
        var target = new MatchParticipantCurrentTarget("resource-instance", new string('e', 64), "Running");
        Assert.True(VerifiedContainerLogEvidence.TryParse(
            InspectJson(target.ContainerId, "2026-11-04T11:50:00Z", startedAt: "2026-11-04T11:59:00Z"),
            target, "run-1", "stack-1", "tigers-blue", out var before));
        Assert.True(VerifiedContainerLogEvidence.TryParse(
            InspectJson(target.ContainerId, "2026-11-04T11:50:00Z", startedAt: "2026-11-04T12:01:00Z", restartCount: 1),
            target, "run-1", "stack-1", "tigers-blue", out var after));

        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.False(before.IsSameGeneration(after));
        Assert.Equal(DateTimeOffset.Parse("2026-11-04T12:01:00Z"), after.StartedAtUtc);
    }

    /// <summary>フィールド情報の受信と追跡結果の配信で準備完了となり、コンテナ交代後の受信だけでは準備完了にならないことを確認します。</summary>
    [Fact]
    public void ServiceReadinessRequiresCurrentIdentityAndAllMarkers()
    {
        var resource = new ContainerResource("tigers-blue", "tigers-image");
        var clock = new TestTimeProvider(DateTimeOffset.Parse("2026-11-04T12:00:00Z"));
        var tracker = new MatchParticipantLogEvidenceTracker([resource], "run-1", clock);
        var target = new MatchParticipantCurrentTarget("opaque-instance", new string('a', 64), "Running");

        tracker.ObserveLogLine(resource, "2026-11-04 12:00:00,500 INFO Received geometry from vision", 1);
        tracker.SetCurrentTarget(resource, target, minimumLineNumber: 1);
        Assert.False(tracker.GetEvidence(resource).IsReady);

        tracker.ObserveLogLine(resource, "2026-11-04 12:00:01,000 INFO Received geometry from vision", 2);
        tracker.ObserveLogLine(resource, "2026-11-04 12:00:01,100 INFO Publishing vision tracking packets to 224.5.23.2:11010", 3);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(tracker.GetEvidence(resource).IsReady);

        tracker.SetCurrentTarget(resource, target with { ContainerId = new string('b', 64) }, minimumLineNumber: 3);
        tracker.ObserveLogLine(resource, "2026-11-04 12:00:02,000 INFO Received geometry from vision", 4);
        Assert.False(tracker.GetEvidence(resource).IsReady);
    }

    /// <summary>交代前の時刻の受信ログだけでは準備完了にならず、交代後の受信・配信ログで準備完了になることを確認します。</summary>
    [Fact]
    public void ReplacementGenerationRejectsPriorTimestampedLogs()
    {
        var resource = new ContainerResource("tigers-blue", "tigers-image");
        var clock = new TestTimeProvider(DateTimeOffset.Parse("2026-11-04T12:00:00Z"));
        var tracker = new MatchParticipantLogEvidenceTracker([resource], "run-1", clock);
        var first = new MatchParticipantCurrentTarget("instance-1", new string('1', 64), "Running");
        tracker.SetCurrentTarget(resource, first);
        tracker.ObserveLogLine(resource, "2026-11-04 12:00:00,100 INFO Received geometry from vision", 1);
        tracker.ObserveLogLine(resource, "2026-11-04 12:00:00,200 INFO Publishing vision tracking packets to 224.5.23.2:11010", 2);
        Assert.True(tracker.GetEvidence(resource).IsReady);

        clock.Advance(TimeSpan.FromSeconds(2));
        var replacement = first with { ResourceId = "instance-2", ContainerId = new string('2', 64) };
        tracker.SetCurrentTarget(resource, replacement, minimumLineNumber: 2, generationBoundaryUtc: clock.GetUtcNow());
        tracker.ObserveLogLine(resource, "2026-11-04 12:00:00,300 INFO Received geometry from vision", 3);
        Assert.False(tracker.GetEvidence(resource).IsReady);

        tracker.ObserveLogLine(resource, "2026-11-04 12:00:03,000 INFO Received geometry from vision", 4);
        tracker.ObserveLogLine(resource, "2026-11-04 12:00:03,100 INFO Publishing vision tracking packets to 224.5.23.2:11010", 5);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(tracker.GetEvidence(resource).IsReady);
    }

    /// <summary>正常稼働中でもコンテナ ID が未設定または短い自動審判は準備完了にならないことを確認します。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("short")]
    public void ExternalServiceReadinessRejectsMissingOrPartialContainerIdentity(string? containerId)
    {
        var status = new MatchParticipantResourceStatus(
            "autoref-tigers", "Running", "Healthy", "opaque-instance", containerId, "run-1",
            true, DateTimeOffset.UtcNow, null, null);

        Assert.False(status.IsReady);
    }

    /// <summary>自動審判はフィールド情報の受信と有効化に加えて登録成功で準備完了となり、時間がたつと再び未完了になることを確認します。</summary>
    [Fact]
    public void AutoRefRequiresEveryObservedPositiveMarker()
    {
        var resource = new ContainerResource("autoref-tigers", "autoref-image");
        var clock = new TestTimeProvider(DateTimeOffset.Parse("2026-11-04T12:00:00Z"));
        var tracker = new MatchParticipantLogEvidenceTracker([resource], "run-1", clock);
        tracker.SetCurrentTarget(resource, new MatchParticipantCurrentTarget("id", new string('c', 64), "Running"));

        tracker.ObserveLogLine(resource, "2026-11-04 12:00:00,100 INFO Received geometry from vision", 1);
        tracker.ObserveLogLine(resource, "2026-11-04 12:00:00,200 INFO Changed AutoRef mode to ACTIVE", 2);
        Assert.False(tracker.GetEvidence(resource).IsReady);

        tracker.ObserveLogLine(resource, "2026-11-04 12:00:00,300 INFO Successfully registered AutoRef", 3);
        Assert.True(tracker.GetEvidence(resource).IsReady);

        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.False(tracker.GetEvidence(resource).IsReady);
    }

    /// <summary>Crane は健全性が未指定または異常なら準備未完了で、正常と明示すると準備完了になることを確認します。</summary>
    [Fact]
    public void GenericParticipantRequiresExplicitHealthyStatus()
    {
        var status = new MatchParticipantResourceStatus(
            "crane", "Running", null, "id", new string('d', 64), "run-1",
            false, null, null, null);

        Assert.False(status.IsReady);
        Assert.False((status with { HealthStatus = "Unhealthy" }).IsReady);
        Assert.True((status with { HealthStatus = "Healthy" }).IsReady);
    }

    /// <summary>記録サービスの準備完了には、直近の稼働記録とアーカイブのサイズ情報・直近の更新時刻が必要なことを確認します。</summary>
    [Fact]
    public void RecorderRequiresFreshDecodedRecordsAndCurrentArchive()
    {
        var now = DateTimeOffset.UtcNow;
        var fresh = new MatchParticipantResourceStatus(
            "ssl-log-recorder", "Running", "Healthy", "resource-1", new string('e', 64), "run-1",
            true, now.AddSeconds(-1), 100, now.AddSeconds(-1));

        Assert.True(fresh.IsReady);
        Assert.False((fresh with { ServiceEvidenceReady = false }).IsReady);
        Assert.False((fresh with { ServiceEvidenceObservedAtUtc = now.AddSeconds(-16) }).IsReady);
        Assert.False((fresh with { RecorderArchiveBytes = null }).IsReady);
        Assert.False((fresh with { RecorderArchiveLastWriteUtc = now.AddSeconds(-16) }).IsReady);
    }

    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        internal void Advance(TimeSpan amount) => current += amount;
    }

    private static string InspectJson(
        string id,
        string created,
        string? networkId = null,
        string startedAt = "2026-11-04T11:59:00Z",
        int restartCount = 0) => JsonSerializer.Serialize(new
    {
        Id = id,
        Created = created,
        State = new { Status = "running", StartedAt = startedAt },
        RestartCount = restartCount,
        Config = new
        {
            Labels = new Dictionary<string, string>
            {
                ["duck.aspire.stack"] = "stack-1",
                ["duck.aspire.resource"] = "tigers-blue",
                ["duck.aspire.run"] = "run-1",
            },
        },
        HostConfig = new { NetworkMode = "duck-network" },
        NetworkSettings = new
        {
            Networks = new Dictionary<string, object>
            {
                ["duck-network"] = new { NetworkID = networkId ?? new string('1', 64), IPAddress = "172.20.0.3" },
            },
        },
    });

    private static ServiceReceiveSnapshot TrackerSnapshot(string containerId, string endpoint) =>
        new(new ResourceDiagnosticIdentity("run-1", "duck-instance", containerId, 2),
            "tracker", 5, "tigers-key", "TIGERs", "tigers-uuid", endpoint,
            100, 0, DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(150),
            DiagnosticDecodeStatus.Succeeded, true, "Fresh");
}

public sealed class WindowsStatusSharingFactAttribute : FactAttribute
{
    public WindowsStatusSharingFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Exercises Windows file replacement sharing semantics.";
    }
}
