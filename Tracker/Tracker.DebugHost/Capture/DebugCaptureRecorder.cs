using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Tracker.Core;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;

namespace Tracker.DebugHost.Capture;

/// <summary>解析前の視覚パケットを書き込む記録先。</summary>
public interface IVisionCaptureInput
{
    /// <summary>不正なパケットも含め、到着順のバイト列を保存します。</summary>
    void Capture(ReadOnlySpan<byte> payload, EndPoint remoteEndpoint, DateTimeOffset receivedAt);
}

/// <summary>比較用の追跡パケットを書き込む記録先。</summary>
public interface ITrackerCaptureInput
{
    /// <summary>送信元、受信時刻、追跡時刻を持つパケットを保存します。</summary>
    void CapturePacket(TrackerWrapperPacket packet, DateTimeOffset receivedAt, string? remoteEndpoint, string sourceRole, string? sourceLabel);
}

/// <summary>同一の表示標本に属する追跡結果と比較元を書き込む記録先。</summary>
public interface ISampleCaptureInput
{
    /// <summary>現在の録画が採取の前後で同じときに限り、標本を保存します。</summary>
    void CaptureSample(Func<VisionLiveDisplayRenderSnapshot> acquire);
    /// <summary>録画が無効な期間の通知です。録画全体の確定は行いません。</summary>
    void CaptureOff();
}

/// <summary>設定固定から排他的な記録、明示停止時の確定までを一回の録画として扱います。</summary>
internal sealed class DebugCaptureRecorder : IVisionCaptureInput, ITrackerCaptureInput, ISampleCaptureInput, IDisposable
{
    private readonly object gate = new();
    private readonly Func<(long Revision, JsonElement Value)> settings;
    private readonly string directory;
    private readonly string prefix;
    private readonly Func<IChangeToken>? getReloadToken;
    private ActiveRecording? active;

    private sealed record ActiveRecording(DebugCaptureArchive Archive, long AppliedRevision, IChangeToken? ReloadToken);

    public DebugCaptureRecorder(IOptions<TrackerOptions> tracker, IOptions<VisionReceiverOptions> vision,
        TrackerCoordinator coordinator, TrackerPublisherOptions initialPublisher, IConfiguration configuration)
        : this(VisionPacketCaptureFile.ResolveDirectoryPath(vision.Value.PacketCapture.DirectoryPath),
            vision.Value.PacketCapture.FilePrefix, () =>
            {
                var (version, options, overrides) = coordinator.CaptureAppliedConfiguration();
                var profile = options.EngineSettings.ProfileName;
                if (!tracker.Value.Profiles.ContainsKey(profile))
                    throw new InvalidDataException($"適用済みのプロファイル {profile} の定義が見つかりません。");
                // 外部追跡の受信ポートは起動時に固定され、視覚受信と配信先のみが切り替わる。
                var trackerReceive = TrackerReceiveEndpointResolver.Resolve(tracker.Value.Receive, initialPublisher);
                var values = new
                {
                    profiles = tracker.Value.Profiles, appliedProfile = profile,
                    runtimeOverrides = overrides ?? tracker.Value.RuntimeOverrides, trackingEnabled = options.Enabled,
                    units = new { distance = "mm", speed = "mm/s", angle = "rad", angularSpeed = "rad/s",
                        timeWindow = "ns", visibilityHalfLife = "s", sampleInterval = "ms", comparisonDistance = "m",
                        gateMultiplier = "ratio", visibility = "ratio" },
                    engine = options.EngineSettings, observationRegion = options.EngineSettings.ObservationRegion,
                    effective = TrackerEngine.GetEffectiveThresholds(options.EngineSettings),
                    visionReceive = VisionReceiverConfigurationResolver.Resolve(vision.Value, profile), visionReceiveEnabled = true,
                    trackerReceive, trackerReceiveEnabled = tracker.Value.Receive.Enabled, publish = options.PublisherOptions,
                    sampleIntervalMilliseconds = DiagnosticsSampleHostedService.ResolveSampleInterval(vision.Value.PacketCapture).TotalMilliseconds,
                    ballDistanceGateMeters = configuration.GetValue<double>("TrackerComparison:BallDistanceGateMeters", 0.5)
                };
                var value = JsonSerializer.SerializeToElement(values, DebugCaptureArchive.Json);
                return (version, value);
            }, configuration.GetReloadToken) { }

    internal DebugCaptureRecorder(string directory, string prefix, Func<(long Revision, JsonElement Value)> settings,
        Func<IChangeToken>? getReloadToken = null)
    {
        this.directory = directory;
        this.prefix = prefix;
        this.settings = settings;
        this.getReloadToken = getReloadToken;
    }

    internal void SetRecording(bool on)
    {
        lock (gate)
        {
            if (on)
            {
                if (active is not null) return;
                var token = getReloadToken?.Invoke();
                var initial = settings();
                DebugCaptureValidation.CheckSettings(initial.Value);
                active = new ActiveRecording(new DebugCaptureArchive(directory, prefix, DateTimeOffset.UtcNow, initial.Value),
                    initial.Revision, token);
                return;
            }
            if (active is not { } recording) return;
            active = null;
            using (recording.Archive)
            {
                var final = settings();
                if (final.Revision != recording.AppliedRevision || recording.ReloadToken?.HasChanged == true)
                    throw new InvalidDataException("録画中に設定が変わったか、再読み込みされたため確定しません。");
                recording.Archive.Complete(DateTimeOffset.UtcNow, final.Value);
            }
        }
    }

    public void Capture(ReadOnlySpan<byte> payload, EndPoint endpoint, DateTimeOffset time)
    {
        lock (gate)
        {
            if (active?.Archive is not { } archive) return;
            try { archive.Vision(payload.ToArray(), endpoint.ToString(), time); }
            catch (Exception e) when (e is not OutOfMemoryException) { archive.RecordFailure(e); }
        }
    }

    public void CapturePacket(TrackerWrapperPacket packet, DateTimeOffset time, string? endpoint, string role, string? label) =>
        Record(a => a.Tracker(TrackerPacketSnapshotRecord.FromPacket(packet, time, endpoint, role, label)));

    public void CaptureSample(Func<VisionLiveDisplayRenderSnapshot> acquire)
    {
        ActiveRecording? startedIn;
        lock (gate) startedIn = active;
        if (startedIn is null) return;

        // 採取中は書き込みや停止を待たせず、完了後も同じ録画のときだけ受け付ける。
        var snapshot = acquire();
        Record(a => a.Sample(snapshot), startedIn);
    }

    // 各入力の停止は録画全体の停止ではない。Capture Off の一箇所だけが確定する。
    public void CaptureOff() { }

    private void Record(Action<DebugCaptureArchive> append, ActiveRecording? expected = null)
    {
        lock (gate)
        {
            if (active?.Archive is not { } archive || (expected is not null && !ReferenceEquals(active, expected))) return;
            try { append(archive); }
            catch (Exception e) when (e is not OutOfMemoryException) { archive.RecordFailure(e); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            active?.Archive.Dispose();
            active = null;
        }
    }
}
