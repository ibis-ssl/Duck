using Google.Protobuf;
using System.Text.Json;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;

namespace Tracker.RuntimeHost;

/// <summary>選択世界の開始印・連続録画時計・保存周期出力。</summary>
internal sealed partial class RuntimeMatchRecordingSession
{
    private bool selectedRecording;
    private long recordingStartTimestamp;

    /// <summary>調停と受信で共通の単調時計。</summary>
    private TimeProvider RecordingClock => timeProvider ?? TimeProvider.System;

    /// <summary>録画開始時のUTCへ単調経過時間を対応させる。</summary>
    private DateTimeOffset SelectedRecordingTime() =>
        startedAtUtc + RecordingClock.GetElapsedTime(recordingStartTimestamp, RecordingClock.GetTimestamp());

    /// <summary>録画時の選択・実効モデルと初期世代を真正な制御として一度記録する。</summary>
    private void WriteSelectedStart(TrackerRuntimeResolvedOptions settings, long generation, long receiveGeneration, long processOriginTimestamp)
    {
        var order = checked(++engineUpdateOrder);
        writer!.WriteControlEvent(new RecordingMcapControlEvent(order, "periodic-output-selected", null, configurationGenerationId,
            JsonSerializer.SerializeToElement(new { trackingWorld = "ErForce", model = settings.SelectedWorld,
                worldGeneration = generation, receiveGeneration, processElapsedNsAtStart = SelectedMonotonicClock.ElapsedNs(RecordingClock, processOriginTimestamp, recordingStartTimestamp) })), startedAtUtc);
        writer.WriteResult(new RecordingMcapResult(order, startedAtUtc, [], []));
    }

    /// <summary>録画制御境界で周期に付随しなかった初期化を記録する。</summary>
    internal void WriteSelectedControlResets(IReadOnlyList<SelectedWorldReset> resets)
    {
        lock (gate)
        {
            if (!selectedRecording || writer is null || failed || resets.Count == 0) return;
            try
            {
                var order = checked(++engineUpdateOrder);
                var timestamp = SelectedRecordingTime();
                writer.WriteControlEvent(new RecordingMcapControlEvent(order, "selected-world-reset", null,
                    configurationGenerationId, JsonSerializer.SerializeToElement(new { resets })), timestamp);
                writer.WriteResult(new RecordingMcapResult(order, timestamp, [], []));
                lastResultAtUtc = timestamp;
            }
            catch (Exception ex) { Fail(ex); }
        }
    }

    /// <summary>録画開始前のrawが遅れて登録された場合も実際のGeometry初期化制御を保存する。</summary>
    internal void WriteSelectedControlGeometry(SSL_GeometryData geometry, TrackerUpdateResult result)
    {
        lock (gate)
        {
            if (!selectedRecording || writer is null || failed) return;
            try
            {
                var reset = result.Diagnostics.SelectedInput!.Resets.Single(x => x.Reason == "erforce-geometry-dimensions");
                var order = checked(++engineUpdateOrder);
                var at = SelectedRecordingTime();
                writer.WriteControlEvent(new RecordingMcapControlEvent(order, "geometry-updated", null, configurationGenerationId,
                    JsonSerializer.SerializeToElement(new { protobufBase64 = Convert.ToBase64String(geometry.ToByteArray()) })), at);
                writer.WriteControlEvent(new RecordingMcapControlEvent(order, "geometry-reset", null, configurationGenerationId,
                    JsonSerializer.SerializeToElement(new { worldGeneration = reset.Generation, previousWorldGeneration = reset.PreviousGeneration })), at);
                writer.WriteResult(new RecordingMcapResult(order, at, [], result.EmittedEvents));
                lastResultAtUtc = at;
            }
            catch (Exception ex) { Fail(ex); }
        }
    }

    /// <summary>同一確定値の公式payloadと送信成否を周期順に保存する。</summary>
    internal void WriteSelectedPeriodic(PublishedTrackerOutput output)
    {
        lock (gate)
        {
            if (!selectedRecording || writer is null || failed) return;
            try
            {
                writer.WritePeriodicOutput(new RecordingMcapPeriodicOutput(SelectedRecordingTime(), configurationGenerationId,
                    output.PeriodSequence, output.MonotonicNs, output.InternalQueryNs, output.PublicQueryNs,
                    output.WorldGeneration, output.ReceiveGeneration, output.FrameNumber, output.ProfileName,
                    output.Payload?.ToByteArray(), output.Outcome, output.Reason, output.Resets));
            }
            catch (Exception ex) { Fail(ex); }
        }
    }
}
