using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>プロファイル切り替え要求の解決と適用、および未知のプロファイルの拒否を検証します。</summary>
public class TrackerProfileRequestServiceTests : IClassFixture<TrackerContractFixture>
{
    private readonly TrackerContractFixture fixture;

    /// <summary>プロファイル切り替えの検証に使う共通フィクスチャを受け取ります。</summary>
    /// <param name="fixture">Tracker のエンジンとパケット生成処理を用意するフィクスチャです。</param>
    public TrackerProfileRequestServiceTests(TrackerContractFixture fixture)
    {
        this.fixture = fixture;
    }

    /// <summary>
    /// profile switch request が named profile を解決し coordinator 経由で反映されること。
    /// </summary>
    [Fact]
    public void RequestProfileSwitch_ResolvesNamedProfileAndAppliesItThroughCoordinator()
    {
        var snapshotStore = new TrackedSnapshotStore();
        var publisher = new RecordingTrackerPacketPublisher();
        var coordinator = new TrackerCoordinator(
            fixture.CreateEngine(),
            fixture.CreatePacketGenerator(),
            new TrackerRuntimeResolvedOptions
            {
                Enabled = true,
                EngineSettings = fixture.CreateSettings(profileName: "default", reorderWindowNs: 0, mergeWindowNs: 0),
                PublisherOptions = fixture.CreatePublisherOptions(port: 10010),
            },
            snapshotStore,
            publisher,
            []);
        var service = new TrackerProfileRequestService(
            Options.Create(new TrackerOptions
            {
                ActiveProfileName = "default",
                Profiles = new Dictionary<string, TrackerProfileOptions>(StringComparer.OrdinalIgnoreCase)
                {
                    ["default"] = new(),
                    ["fast"] = new()
                    {
                        Publish = new TrackerPublishProfileOptions
                        {
                            MulticastAddress = "239.1.2.3",
                            Port = 12000,
                        },
                        Engine = new TrackerEngineProfileOptions
                        {
                            ReorderWindowNs = 0,
                            MergeWindowNs = 0,
                            GeometryResetFieldLengthThresholdMm = 500,
                            GeometryResetFieldWidthThresholdMm = 500,
                        },
                    },
                },
            }),
            coordinator,
            snapshotStore,
            new VisionPacketCaptureRuntimeControl(initialEnabled: false));

        Assert.True(service.RequestProfileSwitch("fast", new DateTimeOffset(2026, 5, 10, 9, 10, 0, TimeSpan.Zero)));

        var snapshot = snapshotStore.GetSnapshot();

        Assert.Equal("fast", snapshot.ActiveProfileName);
        Assert.Equal(12000, publisher.CurrentOptions.Port);
        Assert.Equal("239.1.2.3", publisher.CurrentOptions.MulticastAddress);
    }

    /// <summary>
    /// unknown profile への切り替え要求が profile 名付きで失敗すること。
    /// </summary>
    [Fact]
    public void RequestProfileSwitch_WithUnknownProfile_Throws()
    {
        var snapshotStore = new TrackedSnapshotStore();
        var publisher = new RecordingTrackerPacketPublisher();
        var coordinator = new TrackerCoordinator(
            fixture.CreateEngine(),
            fixture.CreatePacketGenerator(),
            new TrackerRuntimeResolvedOptions
            {
                Enabled = true,
                EngineSettings = fixture.CreateSettings(profileName: "default", reorderWindowNs: 0, mergeWindowNs: 0),
                PublisherOptions = fixture.CreatePublisherOptions(port: 10010),
            },
            snapshotStore,
            publisher,
            []);
        var service = new TrackerProfileRequestService(
            Options.Create(new TrackerOptions()),
            coordinator,
            snapshotStore,
            new VisionPacketCaptureRuntimeControl(initialEnabled: false));

        var ex = Assert.Throws<InvalidOperationException>(() => service.RequestProfileSwitch("missing"));

        Assert.Contains("missing", ex.Message);
    }

    /// <summary>profile 切替で適用された設定を記録する試験用 publisher です。</summary>
    private sealed class RecordingTrackerPacketPublisher : ITrackerPacketPublisher
    {
        /// <summary>profile 切替後に適用された publish 設定を保持します。</summary>
        public TrackerPublisherOptions CurrentOptions { get; private set; } = new();

        /// <summary>適用された publish 設定を複製して保持します。</summary>
        /// <param name="options">送信先や送信元識別に使う Tracker の配信設定です。</param>
        public void ApplyConfiguration(TrackerPublisherOptions options)
        {
            CurrentOptions = new TrackerPublisherOptions
            {
                PublishUdp = options.PublishUdp,
                MulticastAddress = options.MulticastAddress,
                Port = options.Port,
                InterfaceName = options.InterfaceName,
                SourceName = options.SourceName,
                Uuid = options.Uuid,
            };
        }

        /// <summary>この試験用 publisher では packet を送信しません。</summary>
        /// <param name="packet">送信する Tracker パケットです。</param>
        public void Publish(TrackerWrapperPacket packet)
        {
        }
    }
}
