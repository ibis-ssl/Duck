using Tracker.CaptureReplay;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>起動時選択の受信・時計・周期公開・録画の契約を実データ型で検証する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>省略時もER-Force世界を使い、明示モデルは三係数すべてを要求する。</summary>
    [Fact]
    public void ErForceSettingsUsePhysicalDefaultsAndRequireCompleteOverrides()
    {
        var optionsDefault = RuntimeTrackerConfigurationResolver.Resolve(new());
        Assert.Equal(new ErForceBallModel(.26,.69,.43), optionsDefault.SelectedWorld);
        Assert.Equal(new ErForceBallModel(.35,.71,.57), RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions { ActiveProfileName = "sim", Profiles = new() { ["sim"] = new() } }).SelectedWorld);
        Assert.Throws<InvalidOperationException>(() => RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions { Profiles = new() { ["default"] = new() { ErForceBallModel = new() { RollingDeceleration = .26 } } } }));
        var options = new RuntimeTrackerOptions
        {
            Profiles = new() { ["default"] = new() { ErForceBallModel = new() { RollingDeceleration = 0, XyDamping = 0, ZDamping = 0 } } }
        };
        Assert.Equal(new ErForceBallModel(0, 0, 0), RuntimeTrackerConfigurationResolver.Resolve(options).SelectedWorld);
        foreach (var model in new[] { new ErForceBallModel(-1, 0, 0), new(double.NaN, 0, 0), new(0, 1.1, 0), new(0, 0, double.PositiveInfinity), new(double.MaxValue, 0, 0) })
            Assert.Throws<ArgumentException>(model.Validate);
    }

    /// <summary>同カメラ・同時刻の受信を残し、件数と古さの境界を明示的に初期化する。</summary>
    [Fact]
    public void SelectedQueuePreservesOrderAndRecovers()
    {
        var clock = new Clock();
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        for (uint i = 0; i < 64; i++)
            Assert.Empty(buffer.StoreSelectedPacket(Packet(i), clock.GetUtcNow(), null, clock.GetTimestamp()));
        var overflow = buffer.StoreSelectedPacket(Packet(64), clock.GetUtcNow(), null, clock.GetTimestamp());
        Assert.Equal(Enumerable.Range(0, 65).Select(i => (uint)i), overflow.Select(x => x.Packet.Detection.FrameNumber));
        var reset = buffer.TakeSelectedBatch();
        Assert.Single(reset.ResetReasons, "erforce-queue-capacity-exceeded");
        Assert.Empty(reset.Packets);
        Assert.False(buffer.TryBeginSelectedInput(0));
        Assert.False(buffer.CommitSelected(0, x => x));
        buffer.StorePacket(Packet(70), clock.GetUtcNow());
        clock.Advance(250_000_000);
        var valid = buffer.TakeSelectedBatch();
        Assert.Single(valid.Packets);
        Assert.Equal(70u, valid.Packets[0].Packet.Detection.FrameNumber);
        Assert.True(buffer.CommitSelected(valid.Generation, x => x));
        buffer.StorePacket(Packet(71), clock.GetUtcNow());
        clock.Advance(250_000_001);
        var expired = buffer.TakeSelectedBatch();
        Assert.Single(expired.Dropped);
        Assert.Single(expired.ResetReasons, "erforce-queue-age-exceeded");
        clock.Advance(1_000_000_000);
        Assert.Empty(buffer.TakeSelectedBatch().ResetReasons);
        buffer.StorePacket(Packet(72), clock.GetUtcNow());
        buffer.StorePacket(Packet(73), clock.GetUtcNow().AddHours(-1));
        var next = buffer.TakeSelectedBatch();
        Assert.Equal(new uint[] {72,73}, next.Packets.Select(x=>x.Packet.Detection.FrameNumber));
        buffer.StorePacket(Packet(74), clock.GetUtcNow());
        Assert.Equal(2, next.Packets.Length);
        Assert.Equal(74u, Assert.Single(buffer.TakeSelectedBatch().Packets).Packet.Detection.FrameNumber);
    }

    /// <summary>時計断絶の確認と正常を挟む候補破棄・重複・空白・範囲外を検証する。</summary>
    [Fact]
    public void SelectedClockRequiresConsecutiveDistinctEvidence()
    {
        var clock = new SelectedWorldClock();
        bool Observe(double sent, long elapsed, out bool reset)
        {
            var packet = Packet(1, sent);
            return clock.TryObserve(packet.Detection, elapsed, out _, out _, out reset);
        }
        Assert.True(Observe(100, 0, out _));
        Assert.False(Observe(101, 100_000_000, out _));
        Assert.True(Observe(100.2, 200_000_000, out _)); // normal clears pending
        Assert.False(Observe(101.3, 300_000_000, out _));
        Assert.False(Observe(101.3, 400_000_000, out _)); // duplicate
        Assert.False(Observe(101.45, 450_000_000, out _));
        Assert.True(Observe(101.55, 550_000_000, out var reset));
        Assert.True(reset);
        Assert.Equal(100_000_000_000, clock.PublicOriginNs);
        Assert.NotEqual(clock.OriginNs, clock.PublicOriginNs);
        Assert.False(Observe(double.MaxValue, 560_000_000, out _));
        clock.Reset();
        Assert.Null(clock.OriginNs);
        Assert.NotNull(clock.PublicOriginNs);
    }

    /// <summary>原点と可視性未提供を維持し、UDP無効・例外でも同じ確定payloadを保持する。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SelectedPublicationHasIndependentOutcome(bool enabled, bool fail)
    {
        var clock = new Clock();
        var sink = new Sink(fail);
        var options = SelectedOptions(enabled);
        var store = new TrackedSnapshotStore();
        var coordinator = CreateCoordinator(options, clock, store, sink);
        coordinator.ProcessPacket(Geometry(), clock.GetUtcNow(), monotonicReceivedTimestamp: clock.GetTimestamp());
        for (uint i = 0; i < 8; i++)
        {
            coordinator.ProcessPacket(Packet(i, 100 + i * .01), clock.GetUtcNow(), monotonicReceivedTimestamp: clock.GetTimestamp());
            clock.Advance(10_000_000);
            coordinator.PublishPeriodic();
        }
        var current = store.GetSnapshot();
        Assert.Null(current.LatestFrame);
        var result = Assert.IsType<PublishedTrackerOutput>(current.LatestSelectedOutput);
        Assert.Equal(!enabled ? SelectedPublicationOutcome.UdpDisabled : fail ? SelectedPublicationOutcome.SendFailed : SelectedPublicationOutcome.Sent, result.Outcome);
        Assert.Equal(enabled && !fail ? result.FrameNumber : null, current.LatestPublishedFrameNumber);
        Assert.Equal(enabled && !fail ? clock.Utc : (DateTimeOffset?)null, current.LastPublishedAt);
        var frame = result.ReadPacket()!.TrackedFrame;
        Assert.Single(frame.Balls);
        Assert.Equal(0, frame.Balls[0].Pos.X);
        Assert.Equal(0, frame.Balls[0].Pos.Y);
        Assert.False(frame.Balls[0].HasVisibility);
        Assert.All(frame.Robots, robot => Assert.False(robot.HasVisibility));
        Assert.Single(frame.Capabilities, Capability.DetectFlyingBalls);
        Assert.Equal(enabled ? 8 : 0, sink.Attempts);
        if (enabled && !fail) Assert.Equal(result.Payload, sink.Last!.ToByteString());
        coordinator.PublishPeriodic();
        Assert.Equal(result, store.GetSnapshot().LatestSelectedOutput);
    }


    /// <summary>任意方位の省略と明示0は同じ機体観測・候補状態・公式出力にし、番号不足と非有限値を区別する。</summary>
    [Theory]
    [InlineData("normal", true)]
    [InlineData("zero", true)]
    [InlineData("omitted", true)]
    [InlineData("no-id", false)]
    [InlineData("both-omitted", false)]
    [InlineData("nonfinite", false)]
    public void SelectedOptionalRobotFieldsFollowReference(string condition, bool accepted)
    {
        var actual = Run(condition, accepted);
        if (condition == "omitted")
            Assert.Equal(Run("zero", true), actual);

        ByteString[] Run(string mode, bool validRobot)
        {
            var clock = new Clock();
            var options = SelectedOptions(true);
            var store = new TrackedSnapshotStore();
            var sink = new Sink(false);
            var engine = new TrackerEngine();
            var coordinator = new TrackerCoordinator(engine,
                new TrackerPacketGenerator(options.PublisherOptions.SourceName, options.PublisherOptions.Uuid),
                options, store, sink, [], true, clock);
            coordinator.ProcessPacket(Geometry(), clock.GetUtcNow(), monotonicReceivedTimestamp: clock.GetTimestamp());
            var published = new List<ByteString>();
            for (uint i = 0; i < 8; i++)
            {
                var packet = Packet(i, 100 + i * .01);
                var robot = packet.Detection.RobotsBlue[0];
                robot.X += 10 * i;
                robot.Y = 250;
                if (mode == "normal") robot.Orientation = .3f;
                if (mode == "nonfinite") robot.Orientation = float.NaN;
                if (mode is "no-id" or "both-omitted") robot.ClearRobotId();
                if (mode is "omitted" or "both-omitted") robot.ClearOrientation();
                var wire = SSL_WrapperPacket.Parser.ParseFrom(packet.ToByteArray());
                Assert.True(wire.IsInitialized());
                Assert.Equal(mode is not ("omitted" or "both-omitted"), wire.Detection.RobotsBlue[0].HasOrientation);
                Assert.Equal(mode is not ("no-id" or "both-omitted"), wire.Detection.RobotsBlue[0].HasRobotId);
                coordinator.ProcessPacket(wire, clock.GetUtcNow(), monotonicReceivedTimestamp: clock.GetTimestamp());
                clock.Advance(10_000_000);
                coordinator.PublishPeriodic();

                var snapshot = Assert.IsType<Tracker.Core.Balls.BallWorldComparisonSnapshot>(engine.LatestBallWorldComparison);
                Assert.Equal(1, snapshot.Packets);
                Assert.Equal(validRobot ? 1 : 0, snapshot.RobotObservations);
                Assert.Equal(validRobot ? 0 : 1, snapshot.InvalidRobotObservations);
                Assert.Equal(0, snapshot.RejectedWrappers);
                Assert.Equal(0, snapshot.BackwardsRobotObservations);
                Assert.Equal(0, snapshot.BackwardsRobotQueries);
                Assert.Null(engine.BallWorldComparisonFailure);
                var output = Assert.IsType<PublishedTrackerOutput>(store.GetSnapshot().LatestSelectedOutput);
                Assert.Equal(SelectedPublicationOutcome.Sent, output.Outcome);
                Assert.Equal(output.Payload, sink.Last!.ToByteString());
                var robots = output.ReadPacket()!.TrackedFrame.Robots;
                var observed = Assert.Single(snapshot.ObservationQueries);
                if (validRobot)
                {
                    var state = Assert.Single(snapshot.Robots);
                    Assert.Equal((int)i + 1, state.ObservationCount);
                    Assert.Single(observed.Robots);
                    var tracked = Assert.Single(robots);
                    Assert.Equal(8u, tracked.RobotId.Id);
                    Assert.Equal(Team.Blue, tracked.RobotId.Team);
                    Assert.InRange(Math.Abs(tracked.Orientation - (mode == "normal" ? .3f : 0)), 0, .00001f);
                    Assert.True(float.IsFinite(tracked.Pos.X) && float.IsFinite(tracked.Pos.Y));
                    Assert.True(float.IsFinite(tracked.Vel.X) && float.IsFinite(tracked.Vel.Y));
                    Assert.InRange(Math.Abs(tracked.VelAngular), 0, .00001f);
                }
                else
                {
                    Assert.Empty(snapshot.Robots);
                    Assert.Empty(observed.Robots);
                    Assert.Empty(robots);
                }
                published.Add(output.Payload!);
            }
            Assert.Equal(8, sink.Attempts);
            return published.ToArray();
        }
    }

    /// <summary>送信完了時刻と入力時刻を分け、送信失敗または受信世代変更の直後は以前の送信証跡を返さない。</summary>
    [Fact]
    public void SelectedHealthExposesOnlyCurrentSuccessfulSend()
    {
        var clock = new Clock();
        var fail = false;
        var sink = new Sink(false, () =>
        {
            clock.Utc = clock.Utc.AddMilliseconds(3);
            if (fail) throw new IOException("fixture send failure");
        });
        var options = SelectedOptions(true);
        var store = new TrackedSnapshotStore();
        var coordinator = CreateCoordinator(options, clock, store, sink);
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, recordingSession: null, timeProvider: clock);
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        RuntimeTrackerOutputHealth Health() => RuntimeVisionDiagnosticsHttpService.GetHealth(
            new RuntimeVisionReceiverDiagnostics(), config, store, buffer, loop).Response.TrackerOutput!;

        buffer.StorePacket(Packet(1, 100), clock.Utc);
        clock.Advance(10_000_000);
        var beforeSend = clock.Utc;
        loop.PublishPeriodic();
        var sent = Health();
        Assert.Equal(sink.Last!.TrackedFrame.FrameNumber, sent.LatestPublishedFrameNumber);
        Assert.Equal(beforeSend, sent.LastFrameReceivedAt);
        Assert.Equal(beforeSend.AddMilliseconds(3), sent.LastPublishedAt);

        fail = true;
        clock.Advance(10_000_000);
        loop.PublishPeriodic();
        var failed = Health();
        Assert.Equal("SendFailed", failed.SelectedOutcome);
        Assert.NotNull(failed.LatestFrameNumber);
        Assert.Null(failed.LatestPublishedFrameNumber);
        Assert.Null(failed.LastPublishedAt);
        Assert.Null(failed.LastAcceptedDetectionReceivedAt);

        fail = false;
        clock.Advance(10_000_000);
        loop.PublishPeriodic();
        Assert.NotNull(Health().LastPublishedAt);
        for (uint i = 0; i < 65; i++) buffer.StorePacket(Packet(10 + i, 100.05), clock.Utc);
        var reset = Health();
        Assert.Equal("SuppressedByReset", reset.SelectedOutcome);
        Assert.Null(reset.LatestPublishedFrameNumber);
        Assert.Null(reset.LastPublishedAt);
        Assert.Null(reset.LastAcceptedDetectionReceivedAt);
        coordinator.ResetSelectedWorld("fixture-reset");
        Assert.Null(store.GetSnapshot().LastPublishedAt);
    }

    /// <summary>境界前の Detection を周期再送しても、棄却 Detection や Geometry の受理を新規観測と誤認しない。</summary>
    [Fact]
    public void PostGameBoundaryRequiresRegisteredDetectionBehindThePublishedFrame()
    {
        var clock = new Clock();
        var options = SelectedOptions(true);
        var store = new TrackedSnapshotStore();
        var coordinator = CreateCoordinator(options, clock, store, new Sink(false));
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, recordingSession: null, timeProvider: clock);
        var receiver = new RuntimeVisionReceiverDiagnostics(new Duck.Testing.Diagnostics.ServiceReceiveDiagnostics(timeProvider: clock));
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        RuntimeVisionHealthResponse Health() => RuntimeVisionDiagnosticsHttpService.GetHealth(receiver, config, store, buffer, loop).Response;
        void Receive(SSL_WrapperPacket packet)
        {
            receiver.RecordPacketReceived(receiver.BeginReceive(), packet.Detection is not null, "127.0.0.1:10001");
            buffer.StorePacket(packet, clock.Utc);
        }

        var initial = Packet(1);
        initial.Geometry = Geometry().Geometry;
        var acceptedAt = clock.Utc;
        Receive(initial);
        clock.Advance(10_000_000);
        loop.PublishPeriodic();
        var previous = Health();
        Assert.Equal(acceptedAt, previous.TrackerOutput!.LastAcceptedDetectionReceivedAt);
        var boundary = clock.Utc;

        clock.Advance(10_000_000);
        var rejected = Packet(2, double.NaN);
        rejected.Geometry = Geometry().Geometry;
        Receive(rejected);
        clock.Advance(10_000_000);
        loop.PublishPeriodic();
        var stale = Health();
        Assert.True(stale.Diagnostics.LastReceivedAt > boundary);
        Assert.True(stale.TrackerOutput!.LastFrameReceivedAt > boundary);
        Assert.True(stale.TrackerOutput.LastPublishedAt > boundary);
        Assert.True(stale.TrackerOutput.LatestPublishedFrameNumber > previous.TrackerOutput.LatestPublishedFrameNumber);
        Assert.Equal(acceptedAt, stale.TrackerOutput.LastAcceptedDetectionReceivedAt);
        Assert.False(Duck.Testing.AppHost.PostGameTransport.IsNewVision(stale, boundary, clock.Utc));

        clock.Advance(10_000_000);
        var freshAt = clock.Utc;
        Receive(Packet(3, 100.04));
        clock.Advance(10_000_000);
        loop.PublishPeriodic();
        var fresh = Health();
        Assert.Equal(freshAt, fresh.TrackerOutput!.LastAcceptedDetectionReceivedAt);
        Assert.True(Duck.Testing.AppHost.PostGameTransport.IsNewVision(fresh, boundary, clock.Utc));
    }

    /// <summary>同じフレームに新しい球が混じっても、機体と主球を同一世代で毎周期配信する。</summary>
    [Fact]
    public void NewBallAlongsideTrackedBallKeepsPublishingRobotsAndPrimary()
    {
        var clock = new Clock();
        var store = new TrackedSnapshotStore();
        var sink = new Sink(false);
        var options = SelectedOptions(true);
        var coordinator = CreateCoordinator(options, clock, store, sink);
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, recordingSession: null, timeProvider: clock);
        buffer.StorePacket(Geometry(), clock.GetUtcNow());
        var generation = coordinator.SelectedWorldGeneration;
        for (uint i = 0; i < 9; i++)
        {
            var packet = Packet(i, 100 + i * .01);
            if (i == 4)
            {
                var extraBall = packet.Detection.Balls[0].Clone();
                extraBall.X = 1500;
                packet.Detection.Balls.Add(extraBall);
            }
            buffer.StorePacket(packet, clock.GetUtcNow());
            clock.Advance(10_000_000);
            loop.PublishPeriodic();

            var result = Assert.IsType<PublishedTrackerOutput>(store.GetSnapshot().LatestSelectedOutput);
            Assert.Equal(SelectedPublicationOutcome.Sent, result.Outcome);
            Assert.Equal(generation, result.WorldGeneration);
            Assert.Equal((int)i + 1, sink.Attempts);
            if (i >= 4)
            {
                var frame = result.ReadPacket()!.TrackedFrame;
                var ball = Assert.Single(frame.Balls);
                Assert.Equal(0, ball.Pos.X);
                Assert.Equal(0, ball.Pos.Y);
                Assert.Equal(8u, Assert.Single(frame.Robots).RobotId.Id);
            }
        }
        Assert.Empty(loop.GetSelectedInputHealth().Rejections);
        Assert.Empty(loop.GetSelectedInputHealth().Resets);
    }

    /// <summary>実UDPループバックの公式payload、原Vision、UTC逆行と選択録画を1fixtureで確かめる。</summary>
    [Fact]
    public async Task SelectedUdpRecordingRoundtripsOriginalRawAcrossUtcRegression()
    {
        var dir = Path.Combine(Path.GetTempPath(), "duck-selected-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var output = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)output.Client.LocalEndPoint!).Port;
            var clock = new Clock();
            var options = SelectedOptions(true, port);
            var store = new TrackedSnapshotStore();
            using var publisher = new UdpTrackerPacketPublisher(options.PublisherOptions);
            var coordinator = CreateCoordinator(options, clock, store, publisher);
            var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
            using var loggerFactory = LoggerFactory.Create(builder => builder.AddSimpleConsole());
            using var session = new RuntimeMatchRecordingSession(loggerFactory.CreateLogger<RuntimeMatchRecordingSession>(), clock);
            var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, session, timeProvider: clock);
            session.Start(dir, options, clock.GetUtcNow(), processOriginTimestamp: coordinator.SelectedProcessOriginTimestamp);
            var diagnostics = new RuntimeVisionReceiverDiagnostics();
            var originals = new List<(byte[] Raw, DateTimeOffset Utc)>();
            void Observe(SSL_WrapperPacket packet)
            {
                var raw = packet.ToByteArray();
                originals.Add((raw, clock.GetUtcNow()));
                Assert.True(RuntimeVisionReceiverService.ProcessDatagram(raw, clock.GetUtcNow(), buffer,
                    diagnostics, NullLogger.Instance, recordingSession: session, receivedTimestamp: clock.GetTimestamp()));
            }
            Observe(Geometry());
            Observe(Packet(0, 100));
            Assert.Null(store.GetSnapshot().LatestSelectedOutput); // notification/input alone is not a world
            var sent = new List<byte[]>();
            for (uint i = 1; i <= 8; i++)
            {
                clock.Advance(10_000_000);
                Observe(Packet(i, 100 + i * .01));
                if (i == 3) clock.Utc = clock.Utc.AddHours(-2);
                loop.PublishPeriodic();
                var udp = await output.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
                sent.Add(udp.Buffer);
                Assert.Equal(udp.Buffer, store.GetSnapshot().LatestSelectedOutput!.Payload!.ToByteArray());
            }
            var invalid = Packet(9, 100.09);
            invalid.Detection.RobotsBlue[0].ClearPixelX();
            Observe(invalid);
            clock.Advance(10_000_000);
            loop.PublishPeriodic();
            sent.Add((await output.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2))).Buffer);
            loop.RunRecordingBoundary(() =>
            {
                while (loop.ProcessLatestPacket()) { }
                loop.FlushSelectedRecordingResets();
                session.Complete(clock.GetUtcNow());
            });
            var path = Assert.Single(Directory.GetFiles(dir, "*.mcap"));
            var recording = RecordingMcapReader.ReadForPlayback(path);
            Assert.True(recording.IsSelectedWorld);
            Assert.Equal(originals.Count, recording.RawPackets.Count);
            Assert.Equal(originals.Select(x => x.Utc), recording.RawPackets.Select(x => x.ReceivedAtUtc));
            for (var i = 0; i < originals.Count; i++) Assert.Equal(originals[i].Raw, recording.RawPackets[i].Payload);
            Assert.All(recording.RawPackets, x => Assert.NotNull(x.ReceivedMonotonicNs));
            Assert.Single(recording.ControlEvents.Where(x => x.EventKind == "periodic-output-selected"));
            Assert.Equal(sent.Count, recording.PeriodicOutputs.Count);
            for (var i = 0; i < sent.Count; i++) Assert.Equal(sent[i], recording.PeriodicOutputs[i].Payload);
            Assert.All(recording.Results, x => Assert.Empty(x.Frames));
            Assert.Equal("erforce-invalid-wrapper", recording.PacketContexts.Last().Reason);
            using var replayOutput = new StringWriter();
            using var replayError = new StringWriter();
            Assert.Equal(0, CaptureReplayCommand.Run(["--capture", path], replayOutput, replayError));
            var playbackLines = replayOutput.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(sent.Count + 1, playbackLines.Length);
            for (var i = 0; i < sent.Count; i++)
            {
                using var line = JsonDocument.Parse(playbackLines[i + 1]);
                Assert.Equal(sent[i], line.RootElement.GetProperty("period").GetProperty("payload").GetBytesFromBase64());
                Assert.Equal("duck", line.RootElement.GetProperty("official").GetProperty("sourceName").GetString());
            }
            Assert.Equal(2, CaptureReplayCommand.Run(["--capture", path, "--recalculate"], new StringWriter(), replayError));
            Assert.Contains("完全な再計算は対象外", replayError.ToString(), StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(()=>CaptureReplayRunner.Run(recording, [], 0, 0));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>通常v2が選択開始印・未知kindを誤受理せず、選択v2でも未知kindを拒否する。</summary>
    [Theory]
    [InlineData(false, "periodic-output-selected")]
    [InlineData(false, "unknown-kind")]
    [InlineData(true, "unknown-kind")]
    public void ExistingControlKindRejectionRemains(bool selected, string kind)
    {
        var dir = Path.Combine(Path.GetTempPath(), "duck-selected-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var clock = new Clock();
            var config = System.Text.Json.JsonSerializer.SerializeToElement(new { });
            using var writer = new RecordingMcapWriter(Path.Combine(dir, "bad.mcap"), "bad",
                clock.GetUtcNow(), config, "initial", recordResults:true, selectedWorld:selected);
            writer.WriteControlEvent(new RecordingMcapControlEvent(1, kind, null, "initial", config), clock.GetUtcNow());
            writer.WriteResult(new RecordingMcapResult(1, clock.GetUtcNow(), [], []));
            var failure = Assert.Throws<InvalidDataException>(() => writer.Complete(clock.GetUtcNow()));
            Assert.Contains("unsupported control event", failure.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(dir, "*.mcap"));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>受信側過負荷と復帰を同じ配信名・世代・連番および原ログで区別する。</summary>
    [Fact]
    public void SelectedOverflowRecordingRecoversWithoutOldPayload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "duck-selected-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var clock = new Clock();
            var options = SelectedOptions(false);
            var sink = new Sink(false);
            var store = new TrackedSnapshotStore();
            var coordinator = CreateCoordinator(options, clock, store, sink);
            var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
            using var session = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance, clock);
            var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, session, timeProvider:clock);
            session.Start(dir, options, clock.GetUtcNow(), processOriginTimestamp: coordinator.SelectedProcessOriginTimestamp);
            var diagnostics = new RuntimeVisionReceiverDiagnostics();
            void Observe(SSL_WrapperPacket p) => Assert.True(RuntimeVisionReceiverService.ProcessDatagram(
                p.ToByteArray(), clock.GetUtcNow(), buffer, diagnostics, NullLogger.Instance,
                recordingSession: session, receivedTimestamp: clock.GetTimestamp()));
            Observe(Geometry()); Observe(Packet(0,100));
            clock.Advance(10_000_000); loop.PublishPeriodic();
            var first = store.GetSnapshot().LatestSelectedOutput!;
            for(uint i=0;i<65;i++) Observe(Packet(i+1,100.01));
            var stale = RuntimeVisionDiagnosticsHttpService.GetHealth(diagnostics,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), store, buffer, loop).Response.TrackerOutput!;
            Assert.Null(stale.LatestFrameNumber);
            clock.Advance(10_000_000); loop.PublishPeriodic();
            var waiting = store.GetSnapshot().LatestSelectedOutput!;
            Assert.Null(waiting.Payload);
            Assert.Single(waiting.Resets);
            Observe(Geometry());
            for(uint i=0;i<7;i++) { Observe(Packet(i+66,100.02+i*.01)); clock.Advance(10_000_000); loop.PublishPeriodic(); }
            var recovered = store.GetSnapshot().LatestSelectedOutput!;
            Assert.NotNull(recovered.Payload);
            Assert.True(recovered.FrameNumber > first.FrameNumber);
            Assert.True(recovered.PublicQueryNs > first.PublicQueryNs);
            Assert.Equal(first.ReadPacket()!.Uuid, recovered.ReadPacket()!.Uuid);
            Assert.Equal(first.ReadPacket()!.SourceName, recovered.ReadPacket()!.SourceName);
            Assert.Single(recovered.ReadPacket()!.TrackedFrame.Balls);
            session.Complete(clock.GetUtcNow());
            var saved = RecordingMcapReader.ReadForPlayback(Assert.Single(Directory.GetFiles(dir, "*.mcap")));
            Assert.Equal(75, saved.RawPackets.Count);
            Assert.Equal(65, saved.PacketContexts.Count(x=>!x.TrackingEnabled && x.Reason=="erforce-queue-capacity-exceeded"));
            Assert.Single(saved.PeriodicOutputs.SelectMany(x=>x.Resets));
            Assert.Contains(saved.PeriodicOutputs, x=>x.Payload is null && x.Outcome==SelectedPublicationOutcome.Waiting);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>実UDP受信ソケットの処理が選択FIFOへ受信単調時計を保存する。</summary>
    [Fact]
    public async Task SelectedReceiverSocketStoresArrivalWithoutWorldAdvance()
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) port=((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        using var sender = new UdpClient();
        var clock = new Clock();
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var diagnostics = new RuntimeVisionReceiverDiagnostics();
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance, clock);
        using var service = new RuntimeVisionReceiverService(Options.Create(new RuntimeVisionReceiverOptions {
            ListenAddress="127.0.0.1", MulticastAddress="127.0.0.1", Port=port }), buffer, diagnostics, recording,
            NullLogger<RuntimeVisionReceiverService>.Instance, new McapHostExecutionFailure());
        await service.StartAsync(CancellationToken.None);
        try
        {
            for (var i=0; i<20 && diagnostics.DecodedWrapperPacketsReceivedTotal==0; i++)
            {
                var packet = Packet(1).ToByteArray();
                await sender.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, port));
                await Task.Delay(10);
            }
            Assert.True(diagnostics.DecodedWrapperPacketsReceivedTotal>0);
            var first = buffer.TakeSelectedBatch();
            Assert.NotEmpty(first.Packets);
            Assert.All(first.Packets, p=>Assert.Equal(0, p.MonotonicReceivedTimestamp));
            clock.Advance(15_000_000); clock.Utc=clock.Utc.AddHours(-1);
            var last = Packet(2,100.015).ToByteArray();
            var previous = diagnostics.DecodedWrapperPacketsReceivedTotal;
            await sender.SendAsync(last, last.Length, new IPEndPoint(IPAddress.Loopback,port));
            for(var i=0;i<100&&diagnostics.DecodedWrapperPacketsReceivedTotal<=previous;i++) await Task.Delay(5);
            var second = buffer.TakeSelectedBatch();
            var input = Assert.Single(second.Packets);
            Assert.Equal(2u, input.Packet.Detection.FrameNumber);
            Assert.Equal(15_000_000, input.MonotonicReceivedTimestamp);
            Assert.Equal(clock.GetUtcNow(), input.ReceivedAt);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    /// <summary>実YAML合成とDIで明示係数（整数・小数）を選択時だけ採用する。</summary>
    [Fact]
    public async Task SelectedYamlResolvesActualModel()
    {
        var dir=Path.Combine(Path.GetTempPath(), "duck-selected-yaml-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path=Path.Combine(dir,"appsettings.yaml");
            await File.WriteAllTextAsync(path, """
                version: 1
                instances:
                  - name: tracker
                    kind: duck.runtime
                    settings:
                      Tracker:
                        Profiles:
                          default:
                            ErForceBallModel:
                              RollingDeceleration: 0
                              XyDamping: 0.69
                              ZDamping: 0.43
                """);
            var builder=await RuntimeHostYaml.CreateBuilderAsync(["--RuntimeYaml="+path]);
            builder.Services.AddRuntimeHost(builder.Configuration);
            using var provider=builder.Services.BuildServiceProvider();
            var options=provider.GetRequiredService<TrackerRuntimeResolvedOptions>();
            Assert.Equal(new ErForceBallModel(0,.69,.43), options.SelectedWorld);
            Assert.True(provider.GetRequiredService<RuntimeVisionPacketBuffer>().SelectedWorld);
        }
        finally { Directory.Delete(dir,true); }
    }

    /// <summary>通常v2の記録は選択markerと周期channelを付けずに完了・再生できる。</summary>
    [Fact]
    public void NormalRecordingRemainsVersionTwoWithoutSelectedExtensions()
    {
        var dir=Path.Combine(Path.GetTempPath(),"duck-normal-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var clock=new Clock();
            var options=RuntimeTrackerConfigurationResolver.ResolveHistorical(new RuntimeTrackerOptions { PublishUdp=false });
            using var session=new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance,clock);
            session.Start(dir,options,clock.GetUtcNow());
            var buffer=new RuntimeVisionPacketBuffer(clock);
            var coordinator=new TrackerCoordinator(new TrackerEngine(),new TrackerPacketGenerator(options.PublisherOptions.SourceName, options.PublisherOptions.Uuid),options,new TrackedSnapshotStore(),new Sink(false),[],true,clock);
            var loop=new RuntimeHostOperationLoop(buffer,coordinator,options,session,timeProvider:clock);
            var diagnostics=new RuntimeVisionReceiverDiagnostics();
            Assert.True(RuntimeVisionReceiverService.ProcessDatagram(Packet(1).ToByteArray(),clock.GetUtcNow(),buffer,diagnostics,NullLogger.Instance,recordingSession:session));
            loop.ProcessLatestPacket();
            session.Complete(clock.GetUtcNow());
            var file=Assert.Single(Directory.GetFiles(dir,"*.mcap"));
            var result=RecordingMcapReader.ReadForPlayback(file);
            Assert.False(result.IsSelectedWorld);
            Assert.Null(result.Manifest.RecordingClock);
            Assert.Empty(result.PeriodicOutputs);
            Assert.Single(result.RawPackets);
            Assert.Null(result.RawPackets[0].RecordedAtUtc);
            Assert.Null(result.RawPackets[0].ReceivedMonotonicNs);
            Assert.DoesNotContain(result.ControlEvents,x=>x.EventKind=="periodic-output-selected");
            using var output=new StringWriter();
            Assert.Equal(0, CaptureReplayCommand.Run(["--capture",file],output,new StringWriter()));
            Assert.Contains("\"mode\":\"playback\"",output.ToString(),StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir,true); }
    }

    /// <summary>有効なrequired項目を持つVision検出。</summary>
    private static SSL_WrapperPacket Packet(uint number, double timestamp = 100)
    {
        var frame = new SSL_DetectionFrame { FrameNumber = number, CameraId = 0, TCapture = timestamp, TSent = timestamp };
        frame.RobotsBlue.Add(new SSL_DetectionRobot { RobotId = 8, Confidence = 1, X = 1000, Y = 0, Orientation = 0, PixelX = 0, PixelY = 0 });
        frame.Balls.Add(new SSL_DetectionBall { Confidence = 1, X = 0, Y = 0, PixelX = 0, PixelY = 0 });
        return new SSL_WrapperPacket { Detection = frame };
    }

    /// <summary>地上球を校正済み条件で追跡するGeometry。</summary>
    private static SSL_WrapperPacket Geometry()
    {
        var geo = new SSL_GeometryData { Field = new SSL_GeometryFieldSize { FieldLength = 9000, FieldWidth = 6000, GoalWidth = 1000, GoalDepth = 180, BoundaryWidth = 300 } };
        geo.Calib.Add(new SSL_GeometryCameraCalibration { CameraId = 0, FocalLength = 1000, PrincipalPointX = 0, PrincipalPointY = 0, Distortion = 0,
            Q0 = 1, Q1 = 0, Q2 = 0, Q3 = 0, Tx = 0, Ty = 0, Tz = 0,
            DerivedCameraWorldTx = 0, DerivedCameraWorldTy = 0, DerivedCameraWorldTz = 4000 });
        return new SSL_WrapperPacket { Geometry = geo };
    }

    /// <summary>同一配信identityと明示モデルを持つ選択構成。</summary>
    private static TrackerRuntimeResolvedOptions SelectedOptions(bool enabled, int port = 11010) => new()
    {
        Enabled = true, SelectedWorld = new ErForceBallModel(.33, .60, .70),
        PublisherOptions = new TrackerPublisherOptions { PublishUdp = enabled, MulticastAddress = "127.0.0.1", Port = port, SourceName = "duck", Uuid = "selected-test" }
    };

    /// <summary>共通単調時計で駆動する選択調停役。</summary>
    private static TrackerCoordinator CreateCoordinator(TrackerRuntimeResolvedOptions options, Clock clock,
        TrackedSnapshotStore store, ITrackerPacketPublisher publisher) =>
        new(new TrackerEngine(), new TrackerPacketGenerator(options.PublisherOptions.SourceName, options.PublisherOptions.Uuid),
            options, store, publisher, [], true, clock);

    /// <summary>単調時計と原UTCを独立に変化させる試験時計。</summary>
    private sealed class Clock : TimeProvider
    {
        private long ns;
        /// <summary>試験の原UTC。</summary>
        internal DateTimeOffset Utc { get; set; } = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        /// <summary>単調時計の論理周波数（Hz）。</summary>
        public override long TimestampFrequency => 1_000_000_000;
        /// <summary>論理単調時刻。</summary>
        public override long GetTimestamp() => ns;
        /// <summary>原UTC。</summary>
        public override DateTimeOffset GetUtcNow() => Utc;
        /// <summary>選択周期を論理nsで進める。</summary>
        internal void Advance(long elapsed) { ns += elapsed; Utc = Utc.AddTicks(elapsed / 100); }
    }

    /// <summary>同期送信の成功／例外と実際のpayloadを観測する。</summary>
    private sealed class Sink(bool fail, Action? onPublish = null) : ITrackerPacketPublisher
    {
        /// <summary>送信呼出件数。</summary>
        internal int Attempts { get; private set; }
        /// <summary>直近の送信パケット。</summary>
        internal TrackerWrapperPacket? Last { get; private set; }
        /// <summary>設定適用の受け口。</summary>
        public void ApplyConfiguration(TrackerPublisherOptions options) { }
        /// <summary>同期送信に相当する成功または失敗を発生させる。</summary>
        public void Publish(TrackerWrapperPacket packet)
        {
            Attempts++;
            onPublish?.Invoke();
            if (fail) throw new IOException("test send failure");
            Last = packet.Clone();
        }
    }
}
