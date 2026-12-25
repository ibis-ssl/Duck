using System.IO.Compression;
using System.Text.Json;
using Tracker.Core;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>#413 の受信記録を選択世界の周期配信経路へ与える、手動実行用の検証。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>元の受信順と相対時刻を保ち、10 ms ごとの配信結果と最初の障害位置を集計する。</summary>
    [Fact]
    public void ReplayIssue413ReceivedVision()
    {
        var logPath = Environment.GetEnvironmentVariable("DUCK413_REPLAY_LOG") ?? throw new InvalidOperationException("入力ログのパスが必要です。");
        var resultPath = Environment.GetEnvironmentVariable("DUCK413_REPLAY_RESULT") ?? throw new InvalidOperationException("結果の保存先が必要です。");
        using var file = File.OpenRead(logPath);
        using var input = new GZipStream(file, CompressionMode.Decompress);
        using var lines = new StreamReader(input);
        var clock = new Clock();
        var store = new TrackedSnapshotStore();
        var sink = new Sink(false);
        var options = new TrackerRuntimeResolvedOptions
        {
            Enabled = true, SelectedWorld = new(.35, .71, .57), PublisherOptions = SelectedOptions(true).PublisherOptions
        };
        var coordinator = CreateCoordinator(options, clock, store, sink);
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, recordingSession: null, timeProvider: clock);
        var outcomes = new Dictionary<string, int>();
        long nextTick = 10_000_000;
        int packets = 0, geometry = 0, periods = 0, ball = 0, robot = 0;
        DateTimeOffset? origin = null;
        uint? lastFrame = null;
        string? firstFault = null, reason = null;

        void Publish()
        {
            clock.Advance(nextTick - clock.GetTimestamp());
            loop.PublishPeriodic();
            periods++;
            var output = store.GetSnapshot().LatestSelectedOutput;
            var status = output?.Outcome.ToString() ?? "none";
            outcomes[status] = outcomes.GetValueOrDefault(status) + 1;
            if (output?.Outcome == SelectedPublicationOutcome.Fault && firstFault is null)
            {
                firstFault = $"{nextTick}ns after frame {lastFrame}";
                reason = output.Reason;
            }
            var frame = output?.ReadPacket()?.TrackedFrame;
            if (frame?.Balls.Count > 0) ball++;
            if (frame?.Robots.Count > 0) robot++;
            nextTick += 10_000_000;
        }

        while (lines.ReadLine() is { } line)
        {
            using var json = JsonDocument.Parse(line);
            var record = json.RootElement;
            var utc = record.GetProperty("receivedUtc").GetDateTimeOffset();
            origin ??= utc;
            long elapsed = (utc - origin.Value).Ticks * 100;
            while (nextTick <= elapsed) Publish();
            Assert.True(elapsed >= clock.GetTimestamp(), "受信時計が逆行しました。");
            clock.Advance(elapsed - clock.GetTimestamp());
            var packet = SSL_WrapperPacket.Parser.ParseFrom(record.GetProperty("payloadBase64").GetBytesFromBase64());
            buffer.StorePacket(packet, utc);
            if (packet.Detection is { } detection) lastFrame = detection.FrameNumber;
            if (packet.Geometry is not null) geometry++;
            packets++;
        }
        Publish();
        var health = loop.GetSelectedInputHealth();
        var result = new { packets, geometry, periods, sent = sink.Attempts, ball, robot, outcomes,
            firstFault, reason, rejections = health.Rejections, resets = health.Resets,
            dropped = buffer.GetSelectedQueueHealth().DiscardedCount, lastFrame };
        File.WriteAllText(resultPath, JsonSerializer.Serialize(result));
        Assert.Equal(3828, packets);
    }
}
