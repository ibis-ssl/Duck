using System.Text.Json;
using Google.Protobuf;
using Tracker.Core;

namespace Tracker.Diagnostics.Mcap;

/// <summary>選択録画拡張の時計、制御、公式出力の契約検査。</summary>
public static partial class RecordingMcapReader
{
    /// <summary>選択拡張の連続記録時刻がMCAPヘッダーと一致するか検査する。</summary>
    private static void ValidateMessageRecordedTime(DateTimeOffset time, ulong logTime, ulong publishTime)
    {
        var ns = checked((ulong)(time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
        if (ns != logTime || ns != publishTime) throw new InvalidDataException("選択録画の記録時刻とMCAPヘッダーが不整合です。");
    }

    /// <summary>選択録画の開始印・世代・周期結果・原入力の整合を確認する。</summary>
    private static void ValidateSelectedRecording(RecordingMcapSnapshot recording, bool periodicChannel)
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
            || recording.Results.Any(x => x.Frames.Count != 0)
            || recording.Results[0].Events.Count != 0)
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
        if (initialGeneration < 0 || initialReceiveGeneration < 0) throw new InvalidDataException("選択録画の開始世代が不正です。");
        if (recording.RawPackets.Any(x => x.ReceivedMonotonicNs is null or < 0 || x.RecordedAtUtc is null
            || x.RecordedAtUtc < recording.Manifest.StartedAtUtc || x.RecordedAtUtc > recording.Manifest.StoppedAtUtc)
            || !recording.RawPackets.Select(x => x.ReceivedMonotonicNs).SequenceEqual(recording.RawPackets.Select(x => x.ReceivedMonotonicNs).Order())
            || !recording.RawPackets.Select(x => x.RecordedAtUtc).SequenceEqual(recording.RawPackets.Select(x => x.RecordedAtUtc).Order()))
            throw new InvalidDataException("選択録画の raw 単調時刻が不整合です。");
        var resets = recording.PeriodicOutputs.SelectMany(x => x.Resets)
            .Concat(recording.ControlEvents.Where(x => x.EventKind == "selected-world-reset").SelectMany(x =>
                x.Payload.GetProperty("resets").Deserialize<SelectedWorldReset[]>(JsonOptions)
                ?? throw new InvalidDataException("選択録画のリセットが不正です。")))
            .OrderBy(x => x.Generation).ToArray();
        var generation = initialGeneration;
        foreach (var reset in resets)
        {
            if (reset.PreviousGeneration != generation || reset.Generation != checked(generation + 1) || string.IsNullOrWhiteSpace(reset.Reason))
                throw new InvalidDataException("選択世界のリセット世代が不整合です。");
            generation = reset.Generation;
        }

        RecordingMcapPeriodicOutput? previous = null;
        uint? frameNumber = null;
        long? publicQuery = null;
        foreach (var output in recording.PeriodicOutputs)
        {
            if (output.PeriodSequence <= 0 || output.MonotonicNs < 0 || output.RecordedAtUtc < recording.Manifest.StartedAtUtc
                || output.RecordedAtUtc > recording.Manifest.StoppedAtUtc || !Enum.IsDefined(output.Outcome)
                || output.WorldGeneration < initialGeneration || output.WorldGeneration > generation || output.ReceiveGeneration < initialReceiveGeneration
                || output.ConfigurationGenerationId != recording.EffectiveConfigurations[0].GenerationId
                || output.ProfileName != config.GetProperty("ProfileName").GetString()
                || (previous is not null && (output.PeriodSequence != checked(previous.PeriodSequence + 1)
                    || output.MonotonicNs <= previous.MonotonicNs || output.RecordedAtUtc < previous.RecordedAtUtc
                    || output.WorldGeneration < previous.WorldGeneration || output.ReceiveGeneration < previous.ReceiveGeneration)))
                throw new InvalidDataException("選択周期の順序・時刻・世代が不整合です。");
            var hasPayload = output.Outcome is SelectedPublicationOutcome.Sent or SelectedPublicationOutcome.UdpDisabled or SelectedPublicationOutcome.SendFailed;
            if (hasPayload != (output.Payload is { Length: > 0 }) || hasPayload != output.FrameNumber.HasValue
                || hasPayload != output.PublicQueryNs.HasValue || hasPayload != output.InternalQueryNs.HasValue)
                throw new InvalidDataException("選択周期の payload と結果が不整合です。");
            if (hasPayload)
            {
                var packet = TrackerWrapperPacket.Parser.ParseFrom(output.Payload);
                if (!packet.IsInitialized() || packet.TrackedFrame is not { } frame || frame.FrameNumber != output.FrameNumber
                    || frame.Timestamp != output.PublicQueryNs!.Value / 1e9 || frame.Balls.Count > 1
                    || frame.Balls.Any(x => x.HasVisibility) || frame.Robots.Any(x => x.HasVisibility)
                    || frame.Balls.Any(x => x.Pos is null || x.Vel is null || !float.IsFinite(x.Pos.X) || !float.IsFinite(x.Pos.Y) || !float.IsFinite(x.Pos.Z) || x.Pos.Z < 0 || !float.IsFinite(x.Vel.X) || !float.IsFinite(x.Vel.Y) || !float.IsFinite(x.Vel.Z))
                    || frame.Robots.Any(x => x.Pos is null || x.Vel is null || !float.IsFinite(x.Pos.X) || !float.IsFinite(x.Pos.Y) || !float.IsFinite(x.Vel.X) || !float.IsFinite(x.Vel.Y) || !float.IsFinite(x.Orientation) || !float.IsFinite(x.VelAngular))
                    || frame.Capabilities.Count != 1 || frame.Capabilities[0] != Capability.DetectFlyingBalls
                    || packet.SourceName != config.GetProperty("PublisherSourceName").GetString()
                    || packet.Uuid != config.GetProperty("PublisherUuid").GetString()
                    || (frameNumber.HasValue && output.FrameNumber <= frameNumber)
                    || (publicQuery.HasValue && output.PublicQueryNs <= publicQuery))
                    throw new InvalidDataException("選択周期の公式パケットが不整合です。");
                frameNumber = output.FrameNumber;
                publicQuery = output.PublicQueryNs;
            }
            previous = output;
        }
    }
}
