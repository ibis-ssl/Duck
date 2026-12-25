using System.Text.Json;
using Google.Protobuf;
using Tracker.Core;

namespace Tracker.Diagnostics.Mcap;

/// <summary>選択録画拡張の時計、制御、公式出力の契約検査。</summary>
public static partial class RecordingMcapReader
{
    /// <summary>MCAPの実記録連番、ヘッダー時刻と読み出したレコード。</summary>
    private sealed record SelectedMessageStamp(uint Sequence, ulong LogTime, ulong PublishTime, object? Value);

    /// <summary>選択拡張の連続記録時刻がMCAPヘッダーと一致するか検査する。</summary>
    private static void ValidateMessageRecordedTime(DateTimeOffset time, ulong logTime, ulong publishTime)
    {
        var ns = checked((ulong)(time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
        if (ns != logTime || ns != publishTime) throw new InvalidDataException("選択録画の記録時刻とMCAPヘッダーが不整合です。");
    }

    /// <summary>選択録画の開始印・世代・周期結果・原入力の整合を確認する。</summary>
    private static void ValidateSelectedRecording(RecordingMcapSnapshot recording, bool periodicChannel,
        IReadOnlyList<SelectedMessageStamp> messageOrder)
    {
        var markers = recording.ControlEvents.Where(x => x.EventKind == "periodic-output-selected").ToArray();
        if (!recording.IsSelectedWorld)
        {
            if (periodicChannel || recording.PeriodicOutputs.Count != 0 || markers.Length != 0)
                throw new InvalidDataException("通常録画に選択周期channelがあります。");
            return;
        }
        if (!periodicChannel || !recording.Manifest.RequiredChannels.Contains(RecordingMcapWriter.PeriodicOutputTopic)
            || !recording.HasRecordedResults || markers.Length != 1 || markers[0].EngineUpdateOrder != 1
            || markers[0].PacketSequence is not null || recording.EffectiveConfigurations.Count != 1
            || recording.Results.Count == 0 || recording.Results[0].EngineUpdateOrder != 1
            || recording.Results.Any(x => x.Frames.Count != 0) || recording.Results[0].Events.Count != 0)
            throw new InvalidDataException("選択録画の開始印または結果channelが不整合です。");
        var marker = markers[0];
        if (recording.ControlEvents.Any(c => c.EventKind == "profile-switch-applied") || recording.Results.Any(r => r.Events.Any(e => e.Kind != TrackerEventKind.GeometryReset)))
            throw new InvalidDataException("選択録画に旧世界の制御または通知が含まれます。");
        var config = recording.EffectiveConfigurations[0].Configuration;
        if (config.GetProperty("TrackingWorld").GetString() != "ErForce"
            || marker.Payload.GetProperty("trackingWorld").GetString() != "ErForce"
            || !JsonElement.DeepEquals(config.GetProperty("ErForceBallModel"), marker.Payload.GetProperty("model")))
            throw new InvalidDataException("選択世界の実効モデルと開始印が一致しません。");
        var model = config.GetProperty("ErForceBallModel");
        new ErForceBallModel(model.GetProperty("RollingDeceleration").GetDouble(), model.GetProperty("XyDamping").GetDouble(),
            model.GetProperty("ZDamping").GetDouble()).Validate();
        var initialGeneration = marker.Payload.GetProperty("worldGeneration").GetInt64();
        var initialReceiveGeneration = marker.Payload.GetProperty("receiveGeneration").GetInt64();
        var processElapsedAtStart = marker.Payload.GetProperty("processElapsedNsAtStart").GetInt64();
        if (initialGeneration < 0 || initialReceiveGeneration < 0 || processElapsedAtStart < 0)
            throw new InvalidDataException("選択録画の開始世代または時計が不正です。");
        if (recording.RawPackets.Any(x => x.ReceivedMonotonicNs is null or < 0 || x.RecordedAtUtc is null
            || x.RecordedAtUtc < recording.Manifest.StartedAtUtc || x.RecordedAtUtc > recording.Manifest.StoppedAtUtc
            || x.ReceivedMonotonicNs > RecordingElapsedNs(recording, x.RecordedAtUtc!.Value) + 99)
            || !recording.RawPackets.Select(x => x.ReceivedMonotonicNs).SequenceEqual(recording.RawPackets.Select(x => x.ReceivedMonotonicNs).Order())
            || !recording.RawPackets.Select(x => x.RecordedAtUtc).SequenceEqual(recording.RawPackets.Select(x => x.RecordedAtUtc).Order()))
            throw new InvalidDataException("選択録画の raw 単調時刻が不整合です。");
        foreach (var result in recording.Results)
        {
            var expected = recording.ControlEvents.Count(x => x.EngineUpdateOrder == result.EngineUpdateOrder && x.EventKind == "geometry-reset");
            if (expected != result.Events.Count(x => x.Kind == TrackerEventKind.GeometryReset))
                throw new InvalidDataException("選択録画のGeometry初期化通知が制御と不整合です。");
        }

        // Writerの単一記録連番で確認する。世代だけで整列した未来の初期化を許容しない。
        var ordered = messageOrder.OrderBy(x => x.Sequence).ToArray();
        ulong previousLogTime = 0;
        var generation = initialGeneration;
        var geometryReferences = new Dictionary<long, long>();
        bool markerSeen = false;
        RecordingMcapPeriodicOutput? previous = null;
        uint? frameNumber = null;
        Int128? publicOrigin = null;
        var startTicks = checked((ulong)(recording.Manifest.StartedAtUtc.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
        var stopTicks = checked((ulong)(recording.Manifest.StoppedAtUtc!.Value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
        for (int index = 0; index < ordered.Length; index++)
        {
            var stamp = ordered[index];
            if (stamp.Sequence != (uint)index || stamp.Value is null || stamp.LogTime < startTicks
                || stamp.LogTime > stopTicks || stamp.LogTime < previousLogTime || stamp.PublishTime != stamp.LogTime)
                throw new InvalidDataException("選択録画の MCAP記録順・時刻が不整合です。");
            previousLogTime = stamp.LogTime;
            switch (stamp.Value)
            {
                case RecordingMcapManifest manifest:
                    ValidateMessageRecordedTime(manifest.StoppedAtUtc ?? manifest.StartedAtUtc, stamp.LogTime, stamp.PublishTime);
                    break;
                case RecordingMcapEffectiveConfiguration effective:
                    ValidateMessageRecordedTime(effective.EffectiveAtUtc, stamp.LogTime, stamp.PublishTime);
                    break;
                case RecordingMcapControlEvent control when control.EventKind == "periodic-output-selected":
                    if (markerSeen || stamp.LogTime != startTicks) throw new InvalidDataException("選択開始印の順序が不正です。");
                    markerSeen = true;
                    break;
                case RecordingMcapResult result:
                    ValidateMessageRecordedTime(result.RecordedAtUtc, stamp.LogTime, stamp.PublishTime);
                    if (!markerSeen) throw new InvalidDataException("選択開始前の処理結果です。");
                    break;
                case RecordingMcapControlEvent control when control.EventKind == "selected-world-reset":
                    if (!markerSeen) throw new InvalidDataException("選択開始前の初期化です。");
                    ApplyResets(control.Payload.GetProperty("resets").Deserialize<SelectedWorldReset[]>(JsonOptions)
                        ?? throw new InvalidDataException("選択録画の初期化が不正です。"));
                    break;
                case RecordingMcapControlEvent control when control.EventKind == "geometry-reset":
                    var before = control.Payload.GetProperty("previousWorldGeneration").GetInt64();
                    var after = control.Payload.GetProperty("worldGeneration").GetInt64();
                    if (!markerSeen || before < generation || after != checked(before + 1) || !geometryReferences.TryAdd(after, before))
                        throw new InvalidDataException("選択録画のGeometry初期化参照が不整合です。");
                    break;
                case RecordingMcapPeriodicOutput output:
                    if (!markerSeen) throw new InvalidDataException("選択開始前の周期出力です。");
                    ApplyResets(output.Resets);
                    if (geometryReferences.Count != 0)
                        throw new InvalidDataException("選択周期より前のGeometry初期化参照に対応する世代がありません。");
                    ValidateOutput(output);
                    break;
                default:
                    if (!markerSeen) throw new InvalidDataException("選択開始前の受信記録です。");
                    break;
            }
        }
        if (!markerSeen || geometryReferences.Count != 0)
            throw new InvalidDataException("選択録画のGeometry初期化参照に対応する世代がありません。");

        void ApplyResets(IReadOnlyList<SelectedWorldReset> resets)
        {
            foreach (var reset in resets)
            {
                if (reset.PreviousGeneration != generation || reset.Generation != checked(generation + 1) || string.IsNullOrWhiteSpace(reset.Reason))
                    throw new InvalidDataException("選択世界のリセット世代が不整合です。");
                var hasReference = geometryReferences.Remove(reset.Generation, out var before);
                if (hasReference != (reset.Reason == "erforce-geometry-dimensions") || (hasReference && before != reset.PreviousGeneration))
                    throw new InvalidDataException("選択録画のGeometry初期化理由が不整合です。");
                generation = reset.Generation;
            }
        }

        void ValidateOutput(RecordingMcapPeriodicOutput output)
        {
            if (output.PeriodSequence <= 0 || output.MonotonicNs < processElapsedAtStart
                || (Int128)output.MonotonicNs - processElapsedAtStart > RecordingElapsedNs(recording, output.RecordedAtUtc) + 99
                || output.RecordedAtUtc < recording.Manifest.StartedAtUtc || output.RecordedAtUtc > recording.Manifest.StoppedAtUtc
                || !Enum.IsDefined(output.Outcome) || output.WorldGeneration != generation || output.ReceiveGeneration < initialReceiveGeneration
                || output.ConfigurationGenerationId != recording.EffectiveConfigurations[0].GenerationId
                || output.ProfileName != config.GetProperty("ProfileName").GetString()
                || (previous is not null && (output.PeriodSequence != checked(previous.PeriodSequence + 1)
                    || output.MonotonicNs <= previous.MonotonicNs || output.RecordedAtUtc < previous.RecordedAtUtc
                    || output.ReceiveGeneration < previous.ReceiveGeneration)))
                throw new InvalidDataException("選択周期の順序・時刻・世代が不整合です。");
            var hasPayload = output.Outcome is SelectedPublicationOutcome.Sent or SelectedPublicationOutcome.UdpDisabled or SelectedPublicationOutcome.SendFailed;
            var requiresReason = output.Outcome is not (SelectedPublicationOutcome.Sent or SelectedPublicationOutcome.UdpDisabled);
            if (hasPayload != (output.Payload is { Length: > 0 }) || hasPayload != output.FrameNumber.HasValue
                || hasPayload != output.PublicQueryNs.HasValue || hasPayload != output.InternalQueryNs.HasValue
                || requiresReason == string.IsNullOrWhiteSpace(output.Reason))
                throw new InvalidDataException("選択周期の payload と結果が不整合です。");
            if (hasPayload)
            {
                var packet = TrackerWrapperPacket.Parser.ParseFrom(output.Payload);
                var origin = (Int128)output.PublicQueryNs!.Value - output.MonotonicNs;
                if (!packet.IsInitialized() || packet.TrackedFrame is not { } frame || frame.FrameNumber != output.FrameNumber
                    || output.FrameNumber == 0 || output.PublicQueryNs <= 0 || output.InternalQueryNs <= 0
                    || frame.Timestamp != output.PublicQueryNs!.Value / 1e9 || frame.Balls.Count > 1
                    || frame.Balls.Any(x => x.HasVisibility) || frame.Robots.Any(x => x.HasVisibility)
                    || frame.Balls.Any(x => x.Pos is null || x.Vel is null || !float.IsFinite(x.Pos.X) || !float.IsFinite(x.Pos.Y) || !float.IsFinite(x.Pos.Z) || x.Pos.Z < 0 || !float.IsFinite(x.Vel.X) || !float.IsFinite(x.Vel.Y) || !float.IsFinite(x.Vel.Z))
                    || frame.Robots.Any(x => x.RobotId is null || x.RobotId.Id >= 16 || x.RobotId.Team is not (Team.Blue or Team.Yellow)
                        || x.Pos is null || x.Vel is null || !float.IsFinite(x.Pos.X) || !float.IsFinite(x.Pos.Y) || !float.IsFinite(x.Vel.X) || !float.IsFinite(x.Vel.Y) || !float.IsFinite(x.Orientation) || !float.IsFinite(x.VelAngular))
                    || frame.Robots.Select(x => (x.RobotId.Team, x.RobotId.Id)).Distinct().Count() != frame.Robots.Count
                    || frame.Capabilities.Count != 1 || frame.Capabilities[0] != Capability.DetectFlyingBalls
                    || packet.SourceName != config.GetProperty("PublisherSourceName").GetString()
                    || packet.Uuid != config.GetProperty("PublisherUuid").GetString()
                    || (frameNumber.HasValue && output.FrameNumber != checked(frameNumber.Value + 1))
                    || (publicOrigin.HasValue && origin != publicOrigin.Value))
                    throw new InvalidDataException("選択周期の公式パケットが不整合です。");
                frameNumber = output.FrameNumber;
                publicOrigin = origin;
            }
            previous = output;
        }
    }

    /// <summary>連続録画時刻から記録開始の相対nsを精密に計算する。DateTimeOffsetの量子化は別に許容する。</summary>
    private static Int128 RecordingElapsedNs(RecordingMcapSnapshot recording, DateTimeOffset time) =>
        ((Int128)time.UtcTicks - recording.Manifest.StartedAtUtc.UtcTicks) * 100;
}
