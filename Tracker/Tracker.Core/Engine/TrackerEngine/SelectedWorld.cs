using Google.Protobuf;
using Tracker.Core.Balls;

namespace Tracker.Core;

/// <summary>独立ER-Force比較世界を選択時の追跡状態として所有する。</summary>
public sealed partial class TrackerEngine
{
    private SelectedWorldClock? selectedClock;
    private long selectedGeneration;
    private readonly List<SelectedWorldReset> selectedResets = [];
    private string? selectedFault;

    /// <summary>現在選択した追跡世界の世代。</summary>
    internal long SelectedGeneration => selectedGeneration;

    /// <summary>観測前に選択世界と明示モデルを設定する。</summary>
    internal void EnableSelectedWorld(ErForceBallModel model)
    {
        model.Validate();
        EnableBallWorldComparison((float)model.RollingDeceleration, (float)model.XyDamping, (float)model.ZDamping);
        selectedClock = new SelectedWorldClock();
    }

    /// <summary>選択世界以外の観測更新を行わず、受信を値として登録する。</summary>
    internal TrackerUpdateResult ReceiveSelectedWorld(SSL_WrapperPacket? packet, long elapsed, TrackerEngineSettings settings)
    {
        var world = worldComparison!;
        var clock = selectedClock!;
        var geometryReset = false;
        var initialResets = selectedResets.Count;
        if (packet is null) return new();
        if (!packet.IsInitialized())
        {
            world.RejectWrapper();
            return CreateResult(false, "erforce-invalid-wrapper");
        }
        if (world.Failure is not null || selectedFault is not null) return CreateResult(false, "erforce-world-fault");
        if (packet.Geometry is { Field: { } field } && (field.FieldLength <= 0 || field.FieldWidth <= 0
            || field.GoalWidth < 0 || field.GoalDepth < 0 || field.BoundaryWidth < 0))
            return CreateResult(false, "erforce-invalid-geometry");
        long sent = 0, processing = 0;
        bool reset = false;
        var validDetection = packet.Detection is { } detection
            && clock.TryObserve(detection, elapsed, out sent, out processing, out reset);
        if (reset) ResetSelectedWorld("erforce-clock-discontinuity", true, resetClock: false);
        if (packet.Geometry is { } geometry)
        {
            var updated = CreateGeometrySnapshot(geometry);
            if (ShouldResetForGeometryChange(ballWorldGeometrySnapshot, updated, settings))
            {
                geometryReset = true;
                ResetSelectedWorld("erforce-geometry-dimensions", false);
            }
            ballWorldGeometrySnapshot = updated;
            world.UpdateGeometry(geometry);
        }

        var registered = validDetection && world.EnqueueReceived(packet.Detection!, elapsed, sent, processing, settings.ObservationRegion);
        string? reason = packet.Detection is null ? null
            : !validDetection ? clock.RejectionReason
            : !registered ? world.Failure is null ? "erforce-camera-time-rejected" : "erforce-world-fault" : null;
        return CreateResult(registered || packet.Geometry is not null, reason, geometryReset, detectionRegistered: registered);

        TrackerUpdateResult CreateResult(bool registered, string? reason, bool geometryReset = false, bool detectionRegistered = false) => new()
        {
            EmittedEvents = geometryReset ? [new TrackerEvent { Kind = TrackerEventKind.GeometryReset, ProfileName = settings.ProfileName }] : [],
            Diagnostics = new TrackerEngineDiagnostics
            {
                SelectedInput = new SelectedInputResult(registered, reason ?? (registered ? null : "erforce-empty-wrapper"),
                    Array.AsReadOnly(selectedResets.Skip(initialResets).ToArray())) { DetectionRegistered = detectionRegistered }
            }
        };
    }

    /// <summary>選択世界の実計算障害を再起動まで保持する。</summary>
    internal void FaultSelectedWorld(string reason) => selectedFault ??= reason;

    /// <summary>世代を更新し、候補・校正・未適用観測を初期化する。</summary>
    internal void ResetSelectedWorld(string reason, bool resetOrigin, bool resetClock = true)
    {
        // 比較計算障害は過負荷回復と区別する。
        if (worldComparison!.Failure is not null || selectedFault is not null) return;
        worldComparison.Reset(resetOrigin);
        if (resetOrigin && resetClock) selectedClock!.Reset();
        ballWorldGeometrySnapshot = null;
        selectedResets.Add(new SelectedWorldReset(selectedGeneration, ++selectedGeneration, reason));
    }

    /// <summary>選択世代の記録未取得リセットを一度だけ回収する。</summary>
    internal IReadOnlyList<SelectedWorldReset> TakeSelectedResets()
    {
        var resets = selectedResets.AsReadOnly().ToArray();
        selectedResets.Clear();
        return resets;
    }

    /// <summary>障害がない選択世界だけで、原点なしまたは今回確定した内部周期時刻に地上減速度を設定する。</summary>
    internal GroundRollingDecelerationApplication? TrySetSelectedRollingDeceleration(float value, CancellationToken receiverStopping,
        long? cutoffNs = null, CancellationToken restorationRevoked = default) =>
        selectedFault is null ? worldComparison!.TrySetRollingDeceleration(value, cutoffNs, receiverStopping, restorationRevoked) : null;

    /// <summary>内部・公開時計で選択周期を確定し、公式パケットを凍結する。</summary>
    internal PublishedTrackerOutput PrepareSelectedWorld(long elapsed, long sequence, long receiveGeneration,
        uint frameNumber, TrackerEngineSettings settings, TrackerPublisherOptions publisher)
    {
        var world = worldComparison!;
        if (selectedFault is not null) return new(sequence, elapsed, null, null, selectedGeneration, receiveGeneration, null, settings.ProfileName, null, SelectedPublicationOutcome.Fault, selectedFault, TakeSelectedResets());
        world.AdvanceReceivedCycle(elapsed);
        var resets = TakeSelectedResets();
        if (world.Failure is { } failure) return Missing(SelectedPublicationOutcome.Fault, failure);
        if (world.Latest is not { } snapshot || selectedClock!.PublicOriginNs is not long publicOrigin)
            return Missing(SelectedPublicationOutcome.Waiting, "erforce-awaiting-valid-input");
        if ((Int128)elapsed + publicOrigin < long.MinValue || (Int128)elapsed + publicOrigin > long.MaxValue)
            return Missing(SelectedPublicationOutcome.Fault, selectedFault = "erforce-public-clock-overflow");
        var publicQueryNs = checked(elapsed + publicOrigin);
        var packet = ErForceBallComparisonOutput.CreatePacket(snapshot with { QueryNs = publicQueryNs },
            frameNumber, publisher.SourceName, publisher.Uuid, selectedWorld: true);
        return new PublishedTrackerOutput(sequence, elapsed, snapshot.QueryNs, publicQueryNs, selectedGeneration, receiveGeneration,
            frameNumber, settings.ProfileName, packet.ToByteString(), SelectedPublicationOutcome.Waiting, null, resets);

        PublishedTrackerOutput Missing(SelectedPublicationOutcome outcome, string? reason) =>
            new(sequence, elapsed, null, null, selectedGeneration, receiveGeneration, null, settings.ProfileName,
                null, outcome, reason, resets);
    }
}
