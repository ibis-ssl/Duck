using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>選択入力の異常・初期化・録画の時間境界を検証する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>異常寸法を隔離し、同束後続・有効Geometry・時計理由・実初期化を保存する。</summary>
    [Fact]
    public void SelectedInvalidGeometryRetainsSuffixAndLinksReset()
    {
        var dir = Path.Combine(Path.GetTempPath(), "duck-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var clock = new Clock();
            var options = SelectedOptions(false);
            var store = new TrackedSnapshotStore();
            var coordinator = CreateCoordinator(options, clock, store, new Sink(false));
            var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
            using var session = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance, clock);
            var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, session, timeProvider: clock);
            session.Start(dir, options, clock.GetUtcNow(), processOriginTimestamp: coordinator.SelectedProcessOriginTimestamp);
            var diag = new RuntimeVisionReceiverDiagnostics();
            void Observe(SSL_WrapperPacket p) => Assert.True(RuntimeVisionReceiverService.ProcessDatagram(p.ToByteArray(), clock.GetUtcNow(),
                buffer, diag, NullLogger.Instance, recordingSession: session, receivedTimestamp: clock.GetTimestamp()));
            Observe(Geometry()); Observe(Packet(1, 100));
            clock.Advance(10_000_000); loop.PublishPeriodic();
            var first = store.GetSnapshot().LatestSelectedOutput!;
            var bad = Geometry(); bad.Geometry.Field.FieldLength = unchecked(9000 + int.MinValue);
            Observe(bad); Observe(Packet(2, 100.01));
            clock.Advance(10_000_000); loop.PublishPeriodic();
            var next = store.GetSnapshot().LatestSelectedOutput!;
            Assert.Equal(first.FrameNumber!.Value + 1, next.FrameNumber);
            Assert.Equal(0L, buffer.GetSelectedQueueHealth().DiscardedCount);
            Assert.Equal(1L, loop.GetSelectedInputHealth().Rejections["erforce-invalid-geometry"]);
            var validGeometryBadTime = Geometry();
            validGeometryBadTime.Detection = Packet(3, 100.05).Detection;
            validGeometryBadTime.Detection.TCapture = .000000001;
            Observe(validGeometryBadTime);
            clock.Advance(10_000_000); loop.PublishPeriodic();
            Assert.Equal("erforce-restored-source-out-of-range", loop.GetSelectedInputHealth().LastRejection);
            Assert.Equal(first.WorldGeneration, coordinator.SelectedWorldGeneration);
            var changed = Geometry(); changed.Geometry.Field.FieldLength = 12000;
            Observe(changed); Observe(Packet(4, 100.03));
            clock.Advance(10_000_000); loop.PublishPeriodic();
            var resetOutput = store.GetSnapshot().LatestSelectedOutput!;
            Assert.Equal(first.WorldGeneration + 1, resetOutput.WorldGeneration);
            Assert.Equal("erforce-geometry-dimensions", Assert.Single(resetOutput.Resets).Reason);
            Assert.Equal(1L, loop.GetSelectedInputHealth().Resets["erforce-geometry-dimensions"]);
            session.Complete(clock.GetUtcNow());
            var rec = RecordingMcapReader.ReadForPlayback(Assert.Single(Directory.GetFiles(dir, "*.mcap")));
            Assert.Equal(7, rec.RawPackets.Count);
            Assert.Equal("erforce-invalid-geometry", rec.PacketContexts[2].Reason);
            Assert.False(rec.PacketContexts[2].TrackingEnabled);
            Assert.True(rec.PacketContexts[3].TrackingEnabled);
            Assert.True(rec.PacketContexts[4].TrackingEnabled);
            Assert.Equal("erforce-restored-source-out-of-range", rec.PacketContexts[4].Reason);
            var control = Assert.Single(rec.ControlEvents.Where(x => x.EventKind == "geometry-reset"));
            Assert.Equal(resetOutput.WorldGeneration, control.Payload.GetProperty("worldGeneration").GetInt64());
            Assert.Equal(first.WorldGeneration, control.Payload.GetProperty("previousWorldGeneration").GetInt64());
            Assert.Single(rec.PeriodicOutputs.SelectMany(x => x.Resets));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>録画無しでも時計棄却、世代抑止、選択世界の停止を旧payloadと区別する。</summary>
    [Fact]
    public void SelectedHealthShowsRejectionsAndFaultWithoutRecording()
    {
        var clock = new Clock();
        var options = SelectedOptions(false);
        var store = new TrackedSnapshotStore();
        var coordinator = CreateCoordinator(options, clock, store, new Sink(false));
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options);
        var diag = new RuntimeVisionReceiverDiagnostics();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        RuntimeTrackerOutputHealth Health() => RuntimeVisionDiagnosticsHttpService.GetHealth(diag, config, store, buffer, loop).Response.TrackerOutput!;
        clock.Advance(1); loop.PublishPeriodic();
        Assert.Equal("erforce-awaiting-valid-input", Health().SelectedReason);
        buffer.StorePacket(Packet(1,100), clock.GetUtcNow());
        clock.Advance(10_000_000); loop.PublishPeriodic();
        var invalid = Packet(2,100.05); invalid.Detection.TCapture = .000000001;
        buffer.StorePacket(invalid, clock.GetUtcNow());
        clock.Advance(10_000_000); loop.PublishPeriodic();
        Assert.Equal(1L, Health().SelectedInput!.Rejections["erforce-restored-source-out-of-range"]);
        Assert.NotNull(Health().LatestFrameNumber);
        for (uint i = 0; i < 65; i++) buffer.StorePacket(Packet(10 + i,100.05), clock.GetUtcNow());
        Assert.Equal(SelectedPublicationOutcome.SuppressedByReset.ToString(), Health().SelectedOutcome);
        Assert.Null(Health().LatestFrameNumber);
        clock.Advance(10_000_000); loop.PublishPeriodic();
        Assert.Equal(1L, Health().SelectedInput!.Resets.Values.Sum());
        coordinator.FaultSelectedWorld("fixture-fault");
        buffer.StorePacket(Packet(99,100.07), clock.GetUtcNow());
        buffer.StorePacket(Packet(100,100.08), clock.GetUtcNow());
        clock.Advance(10_000_000); loop.PublishPeriodic();
        Assert.Equal(SelectedPublicationOutcome.Fault.ToString(), Health().SelectedOutcome);
        Assert.Equal("fixture-fault", Health().SelectedReason);
        Assert.Null(Health().LatestFrameNumber);
        Assert.Equal(2L, Health().SelectedInput!.Rejections["erforce-world-fault"]);
    }

    /// <summary>未来世代、重複・範囲外ID、連番、公開時計、raw時刻、Geometry参照の矛盾を拒否する。</summary>
    [Theory]
    [InlineData("future-reset")]
    [InlineData("duplicate-id")]
    [InlineData("invalid-id")]
    [InlineData("frame-gap")]
    [InlineData("public-origin")]
    [InlineData("raw-future")]
    [InlineData("period-future")]
    [InlineData("geometry-reference")]
    [InlineData("geometry-late-reset")]
    public void SelectedRecordingRejectsContradictoryMetadata(string kind)
    {
        var dir = Path.Combine(Path.GetTempPath(), "duck-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var clock = new Clock(); var options = SelectedOptions(false);
            var store = new TrackedSnapshotStore(); var coordinator = CreateCoordinator(options, clock, store, new Sink(false));
            using var session = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance, clock);
            session.Start(dir, options, clock.GetUtcNow(), processOriginTimestamp: coordinator.SelectedProcessOriginTimestamp);
            var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
            var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, session, timeProvider: clock);
            for (uint i = 0; i < 4; i++)
            {
                buffer.StorePacket(Packet(i, 100 + i*.01), clock.GetUtcNow());
                clock.Advance(10_000_000); loop.PublishPeriodic();
            }
            session.Complete(clock.GetUtcNow());
            var valid = RecordingMcapReader.ReadForPlayback(Assert.Single(Directory.GetFiles(dir, "*.mcap")));
            var marker = valid.ControlEvents.Single(x => x.EventKind == "periodic-output-selected");
            var cfg = valid.EffectiveConfigurations[0]; var start = valid.Manifest.StartedAtUtc;
            var periods = valid.PeriodicOutputs.Where(x => TrackerWrapperPacket.Parser.ParseFrom(x.Payload!).TrackedFrame.Robots.Count > 0).Take(2).ToArray();
            Assert.Equal(2, periods.Length);
            using var wr = new RecordingMcapWriter(Path.Combine(dir, "bad.mcap"), "bad", start, cfg.Configuration, cfg.GenerationId, recordResults:true, selectedWorld:true);
            wr.WriteControlEvent(marker, start); wr.WriteResult(new RecordingMcapResult(1, start, [], []));
            var a = periods[0]; var b = periods[1];
            switch (kind)
            {
                case "future-reset":
                    wr.WritePeriodicOutput(a with { WorldGeneration = 1 });
                    wr.WritePeriodicOutput(b with { WorldGeneration = 1, Resets = [new SelectedWorldReset(0,1,"erforce-clock-discontinuity")] });
                    break;
                case "duplicate-id": case "invalid-id":
                    var packet = TrackerWrapperPacket.Parser.ParseFrom(a.Payload!);
                    if (kind == "duplicate-id") packet.TrackedFrame.Robots.Add(packet.TrackedFrame.Robots[0].Clone());
                    else packet.TrackedFrame.Robots[0].RobotId.Id = 16;
                    wr.WritePeriodicOutput(a with { Payload = packet.ToByteArray() }); break;
                case "frame-gap": case "public-origin":
                    wr.WritePeriodicOutput(a);
                    var modified = TrackerWrapperPacket.Parser.ParseFrom(b.Payload!);
                    if (kind == "frame-gap") { modified.TrackedFrame.FrameNumber++; b = b with { FrameNumber = modified.TrackedFrame.FrameNumber }; }
                    else { b = b with { PublicQueryNs = b.PublicQueryNs + 1000 }; modified.TrackedFrame.Timestamp = b.PublicQueryNs!.Value/1e9; }
                    wr.WritePeriodicOutput(b with { Payload = modified.ToByteArray() }); break;
                case "raw-future":
                    wr.WriteRawPacket(Packet(1).ToByteArray(), start, "test", 0, 20_000_000, start.AddMilliseconds(1));
                    wr.WritePacketContext(new RecordingMcapPacketContext(0,null,cfg.GenerationId,true,false,"test-rejected"),start.AddMilliseconds(1));
                    break;
                case "period-future":
                    wr.WritePeriodicOutput(a with { MonotonicNs = a.MonotonicNs + 100_000_000 }); break;
                case "geometry-reference": case "geometry-late-reset":
                    wr.WriteControlEvent(new RecordingMcapControlEvent(2,"geometry-updated",null,cfg.GenerationId,
                        JsonSerializer.SerializeToElement(new {protobufBase64=Convert.ToBase64String(Geometry().Geometry.ToByteArray())})),start);
                    wr.WriteControlEvent(new RecordingMcapControlEvent(2,"geometry-reset",null,cfg.GenerationId,
                        JsonSerializer.SerializeToElement(new { previousWorldGeneration = kind == "geometry-reference" ? 1 : 0, worldGeneration = kind == "geometry-reference" ? 2 : 1 })),start);
                    wr.WriteResult(new RecordingMcapResult(2,start,[],[new TrackerEvent{Kind=TrackerEventKind.GeometryReset}]));
                    if (kind == "geometry-late-reset")
                    {
                        wr.WritePeriodicOutput(a);
                        wr.WritePeriodicOutput(b with { WorldGeneration=1, Resets=[new SelectedWorldReset(0,1,"erforce-geometry-dimensions")] });
                    }
                    else wr.WritePeriodicOutput(a with {WorldGeneration=1,Resets=[new SelectedWorldReset(0,1,"erforce-geometry-dimensions")]});
                    break;
            }
            Assert.Throws<InvalidDataException>(() => wr.Complete(start.AddSeconds(1)));
            Assert.False(File.Exists(Path.Combine(dir,"bad.mcap")));
        }
        finally { Directory.Delete(dir,true); }
    }

    /// <summary>寸法初期化の登録成功を保存し、通知例外後の同束入力を一件ずつ非採用にする。</summary>
    [Fact]
    public void SelectedNotificationFaultRetainsRegisteredGeometryAndRejectsSuffix()
    {
        var dir = Path.Combine(Path.GetTempPath(), "duck-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var clock = new Clock(); var options = SelectedOptions(false);
            var store = new TrackedSnapshotStore();
            var coordinator = new TrackerCoordinator(new TrackerEngine(),
                new TrackerPacketGenerator(options.PublisherOptions.SourceName, options.PublisherOptions.Uuid),
                options, store, new Sink(false), [new FaultingGeometryObserver()], true, clock);
            var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
            using var session = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance, clock);
            var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, session, timeProvider: clock);
            session.Start(dir, options, clock.GetUtcNow(), processOriginTimestamp: coordinator.SelectedProcessOriginTimestamp);
            var diag = new RuntimeVisionReceiverDiagnostics();
            void Observe(SSL_WrapperPacket p) => Assert.True(RuntimeVisionReceiverService.ProcessDatagram(
                p.ToByteArray(), clock.GetUtcNow(), buffer, diag, NullLogger.Instance,
                recordingSession: session, receivedTimestamp: clock.GetTimestamp()));
            Observe(Geometry()); Observe(Packet(1, 100));
            clock.Advance(10_000_000); loop.PublishPeriodic();
            var prior = store.GetSnapshot().LatestSelectedOutput!;
            Assert.Equal(SelectedPublicationOutcome.UdpDisabled, prior.Outcome);
            var changed = Geometry(); changed.Geometry.Field.FieldLength = 12000;
            Observe(changed); Observe(Packet(2, 100.01)); Observe(Packet(3, 100.02));
            clock.Advance(10_000_000); loop.PublishPeriodic();
            var output = store.GetSnapshot().LatestSelectedOutput!;
            Assert.Equal(SelectedPublicationOutcome.Fault, output.Outcome);
            Assert.Null(output.ReadPacket());
            Assert.Equal(prior.WorldGeneration + 1, output.WorldGeneration);
            Assert.Equal("erforce-geometry-dimensions", Assert.Single(output.Resets).Reason);
            Assert.Equal(3L, loop.GetSelectedInputHealth().Rejections["erforce-world-fault"]);
            Assert.Equal(1L, loop.GetSelectedInputHealth().Resets["erforce-geometry-dimensions"]);
            Assert.Equal(0L, buffer.GetSelectedQueueHealth().DiscardedCount);
            session.Complete(clock.GetUtcNow());
            var recording = RecordingMcapReader.ReadForPlayback(Assert.Single(Directory.GetFiles(dir, "*.mcap")));
            Assert.Equal(5, recording.RawPackets.Count);
            Assert.True(recording.PacketContexts[2].TrackingEnabled);
            Assert.Equal("erforce-world-fault", recording.PacketContexts[2].Reason);
            Assert.All(recording.PacketContexts.Skip(3), context =>
            {
                Assert.False(context.TrackingEnabled);
                Assert.Equal("erforce-world-fault", context.Reason);
            });
            var reset = Assert.Single(recording.ControlEvents.Where(x => x.EventKind == "geometry-reset"));
            Assert.Equal(output.WorldGeneration, reset.Payload.GetProperty("worldGeneration").GetInt64());
            Assert.Equal(SelectedPublicationOutcome.Fault, recording.PeriodicOutputs.Last().Outcome);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>寸法初期化後の通知で障害を発生させる観測者。</summary>
    private sealed class FaultingGeometryObserver : ITrackerObserver
    {
        /// <summary>プロファイル更新通知の受け口。</summary>
        public void OnProfileSwitched(string profileName) { }
        /// <summary>寸法初期化後の障害を再現する。</summary>
        public void OnGeometryReset() => throw new ArithmeticException("fixture notification");
        /// <summary>確定世界通知の受け口。</summary>
        public void OnWorldFrameCommitted(TrackerFrame frame) { }
        /// <summary>キック通知の受け口。</summary>
        public void OnKickDetected(KickEventState kick, TrackerFrame frame) { }
        /// <summary>接触通知の受け口。</summary>
        public void OnContactChanged(TrackerFrame frame) { }
        /// <summary>球退出通知の受け口。</summary>
        public void OnBallLeftField(BallLeftFieldState state, TrackerFrame frame) { }
    }
}
