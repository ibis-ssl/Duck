using Google.Protobuf;
using System.Net;
using System.Net.Sockets;
using Tracker.Core;
using static Tracker.Tests.Contracts.TrackerContractTestData;

namespace Tracker.Tests.Contracts;

/// <summary>実エンジンの到着処理、時計の対応付けと公式パケットの配信境界を確認する。</summary>
public sealed partial class PeriodicPublicationTests
{
    private sealed class Sink : ITrackerPacketPublisher
    {
        internal List<TrackedFrame> Frames { get; } = [];
        internal bool Fail { get; set; }
        public void ApplyConfiguration(TrackerPublisherOptions options) { }
        public void Publish(TrackerWrapperPacket packet)
        {
            if (Fail) throw new InvalidOperationException("test publication failure");
            Frames.Add(TrackerWrapperPacket.Parser.ParseFrom(packet.ToByteArray()).TrackedFrame);
        }
    }

    /// <summary>成功しなかった周期配信で診断上の送信番号や時刻を進めない。</summary>
    [Fact]
    public void FailedPublicationDoesNotAdvanceSuccessfulWireEvidence()
    {
        var (coordinator, sink, store, clock) = Create(true);
        var time = Receive(10);
        clock.At(time);
        coordinator.ProcessPacket(CreateDetectionPacket(0, 0, [CreateBall(100)], [CreateRobot(8, 10)],
            captureTimeSeconds: 10, sentTimeSeconds: 10.02), time);
        coordinator.PublishPeriodic();
        var before = store.GetSnapshot();
        Assert.Equal(Assert.Single(sink.Frames).FrameNumber, before.LatestPublishedFrameNumber);
        sink.Fail = true;
        clock.At(Receive(10.1));
        coordinator.PublishPeriodic();
        var failed = store.GetSnapshot();
        Assert.Equal(before.LatestPublishedFrameNumber, failed.LatestPublishedFrameNumber);
        Assert.Equal(before.LastPublishedAt, failed.LastPublishedAt);
        Assert.Equal(before.PublishSuccessCount, failed.PublishSuccessCount);
        Assert.Equal(before.PublishFailureCount + 1, failed.PublishFailureCount);
        sink.Fail = false;
        clock.At(Receive(10.2));
        coordinator.PublishPeriodic();
        Assert.Equal(sink.Frames[^1].FrameNumber, store.GetSnapshot().LatestPublishedFrameNumber);
        Assert.Equal(clock.GetUtcNow(), store.GetSnapshot().LastPublishedAt);
    }

    /// <summary>UDP 受信が成立した場合だけ送信済み番号を記録し、送信を無効化しても観測は確定する。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SuccessfulWireEvidenceRequiresEnabledUdp(bool periodic, bool enabled)
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var publisherOptions = new TrackerPublisherOptions
        {
            PublishUdp = enabled,
            MulticastAddress = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port,
        };
        using var publisher = new UdpTrackerPacketPublisher(publisherOptions);
        var store = new TrackedSnapshotStore("sim");
        var clock = new Clock();
        var options = new TrackerRuntimeResolvedOptions
        {
            Enabled = true,
            EngineSettings = new() { PublishOnCameraArrival = true, ReorderWindowNs = 10_000_000, MergeWindowNs = 20_000_000 },
            PublisherOptions = publisherOptions,
        };
        var coordinator = new TrackerCoordinator(new TrackerEngine(), new("ibis", "ibis"), options, store, publisher, [], periodic, clock);
        var time = Receive(10);
        clock.At(time);
        coordinator.ProcessPacket(CreateDetectionPacket(0, 0, [CreateBall(100)], [CreateRobot(8, 10)],
            captureTimeSeconds: 10, sentTimeSeconds: 10.02), time);
        coordinator.PublishPeriodic();
        var snapshot = store.GetSnapshot();
        Assert.NotNull(snapshot.LatestFrame);
        Assert.Equal(0, snapshot.PublishFailureCount);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(enabled ? 2 : 0.1));
        if (!enabled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await receiver.ReceiveAsync(timeout.Token));
            Assert.Equal(1, snapshot.PublishSuccessCount);
            Assert.Null(snapshot.LatestPublishedFrameNumber);
            Assert.Null(snapshot.LastPublishedAt);
            return;
        }
        var datagram = await receiver.ReceiveAsync(timeout.Token);
        var packet = TrackerWrapperPacket.Parser.ParseFrom(datagram.Buffer);
        Assert.Equal("ibis", packet.SourceName);
        Assert.Equal(1, snapshot.PublishSuccessCount);
        Assert.Equal(packet.TrackedFrame.FrameNumber, snapshot.LatestPublishedFrameNumber);
        Assert.Equal(clock.GetUtcNow(), snapshot.LastPublishedAt);
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public TimeSpan UtcAdjustment { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Elapsed + UtcAdjustment;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
        public void At(DateTimeOffset t) => Elapsed = t - DateTimeOffset.UnixEpoch;
    }

    private static (TrackerCoordinator Coordinator, Sink Output, TrackedSnapshotStore Store, Clock Clock) Create(bool periodic)
    {
        var sink = new Sink();
        var store = new TrackedSnapshotStore();
        var options = new TrackerRuntimeResolvedOptions
        {
            Enabled = true,
            EngineSettings = new()
            {
                PublishOnCameraArrival = true, ReorderWindowNs = 10_000_000, MergeWindowNs = 20_000_000,
                BallTracker = new() { TrackLifetimeNs = 500_000_000 }
            }
        };
        var clock = new Clock();
        return (new(new TrackerEngine(), new("ibis", "source"), options, store, sink, [], periodic, clock), sink, store, clock);
    }

    // 受信時計は Vision 時計から 123 秒ずれる。送信時刻は撮影の 20ms 後。
    private static DateTimeOffset Receive(double visionSeconds) =>
        DateTimeOffset.UnixEpoch.AddMilliseconds(Math.Round((123 + visionSeconds + .02) * 1000));

    /// <summary>同じ撮影列から、未受信の間だけ周期側が移動・個別失効を配信し、次の観測で両方式が復帰する。</summary>
    [Fact]
    public void BothModesPreserveObservationsWhileOnlyPeriodicPredictsAndExpiresInSilence()
    {
        var periodic = Create(true);
        var arrival = Create(false);
        periodic.Clock.At(Receive(1)); periodic.Coordinator.PublishPeriodic();
        Assert.Empty(periodic.Output.Frames);
        for (uint i = 0; i < 15; i++)
        {
            var t = 10d + i * .02;
            var p = CreateDetectionPacket(i, 0, [CreateBall(100 + 10 * i)], [CreateRobot(8, 10 * i)],
                captureTimeSeconds: t, sentTimeSeconds: t + .02);
            var received = Receive(t);
            periodic.Clock.At(received);
            var live = arrival.Coordinator.ProcessPacket(p, received);
            var ticking = periodic.Coordinator.ProcessPacket(p, received);
            Assert.Equal(Assert.Single(live.CommittedFrames).Robots.Select(r => r.XMm),
                Assert.Single(ticking.CommittedFrames).Robots.Select(r => r.XMm));
            arrival.Coordinator.PublishPeriodic();
            periodic.Coordinator.PublishPeriodic();
        }
        Assert.Equal(15, arrival.Output.Frames.Count);
        Assert.Equal(15, periodic.Output.Frames.Count);
        var reference = Assert.IsType<TrackerFrame>(periodic.Store.GetSnapshot().LatestFrame);
        var last = periodic.Output.Frames[^1];
        Assert.Equal(10.30, last.Timestamp, 6);
        foreach (var t in new[]{10.28, 10.27, 10.40, 10.85, 11.45})
        {
            periodic.Clock.At(Receive(t));
            periodic.Coordinator.PublishPeriodic();
        }
        Assert.Equal(18, periodic.Output.Frames.Count);
        Assert.True(Assert.Single(periodic.Output.Frames[15].Robots).Pos.X > Assert.Single(last.Robots).Pos.X);
        Assert.True(Assert.Single(periodic.Output.Frames[15].Balls).Pos.X > Assert.Single(last.Balls).Pos.X);
        Assert.Single(periodic.Output.Frames[16].Robots);
        Assert.Empty(periodic.Output.Frames[16].Balls);
        Assert.Empty(periodic.Output.Frames[17].Robots);
        Assert.Empty(periodic.Output.Frames[17].Balls);
        Assert.Same(reference, periodic.Store.GetSnapshot().LatestFrame);
        Assert.Equal(periodic.Output.Frames[^1].FrameNumber, periodic.Store.GetSnapshot().LatestPublishedFrameNumber);
        Assert.NotEqual(reference.FrameNumber, periodic.Store.GetSnapshot().LatestPublishedFrameNumber);
        Assert.Equal(periodic.Clock.GetUtcNow(), periodic.Store.GetSnapshot().LastPublishedAt);
        Assert.Equal(arrival.Output.Frames[^1].FrameNumber, arrival.Store.GetSnapshot().LatestPublishedFrameNumber);
        for (uint i = 0; i < 8; i++)
        {
            var t = 11.5 + i * .02;
            var p = CreateDetectionPacket(20 + i, 0, [CreateBall(50)], [CreateRobot(8, 50)], captureTimeSeconds: t, sentTimeSeconds: t + .02);
            arrival.Coordinator.ProcessPacket(p, Receive(t));
            periodic.Clock.At(Receive(t));
            periodic.Coordinator.ProcessPacket(p, Receive(t));
            periodic.Coordinator.PublishPeriodic();
        }
        Assert.Single(periodic.Output.Frames[^1].Robots);
        Assert.Single(periodic.Output.Frames[^1].Balls);
        Assert.Equal(Enumerable.Range(1, 26).Select(i => (uint)i), periodic.Output.Frames.Select(frame => frame.FrameNumber));
        Assert.Equal(23, arrival.Output.Frames.Count);
    }

    /// <summary>受信UTCの段差と一枚の遅着を区別し、正常に見えている機体と球を周期照会から失わない。</summary>
    [Theory]
    [InlineData(-2)]
    [InlineData(2)]
    public void WallClockStepsDoNotExpireFreshTracksOrRewindTheWire(int stepSeconds)
    {
        var (coordinator, output, _, clock) = Create(true);
        for (uint i = 0; i < 16; i++)
        {
            var t = 10d + i * .02;
            var arrival = Receive(t);
            clock.At(arrival);
            // 1枚だけ送信・撮影が15ms古く、受信UTCは途中から±2秒変わる。
            var sent = t + .02 - (i == 8 ? .015 : 0);
            var packet = CreateDetectionPacket(i, 0, [CreateBall(100)], [CreateRobot(8)], captureTimeSeconds: sent - .02, sentTimeSeconds: sent);
            clock.UtcAdjustment = TimeSpan.FromSeconds(i >= 7 ? stepSeconds : 0);
            coordinator.ProcessPacket(packet, clock.GetUtcNow(),
                monotonicReceivedTimestamp: clock.GetTimestamp());
            coordinator.PublishPeriodic();
            if (i < 6) continue;
            Assert.Equal(t + .02, output.Frames[^1].Timestamp, 6);
            Assert.Single(output.Frames[^1].Robots);
            Assert.Single(output.Frames[^1].Balls);
        }
        Assert.Equal(16, output.Frames.Count);
    }

    /// <summary>一枚の大きな遅着と送信時計の持続的段差を区別し、旧時計より先へ戻った後に配信を再開する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VisionClockRecoversAfterPersistentBackwardStep(bool step)
    {
        var (coordinator, output, _, clock) = Create(true);
        for (uint i = 0; i < 350; i++)
        {
            var normal = 100 + i * .02;
            var capture = normal - (step ? (i >= 30 ? 2 : 0) : (i == 30 ? 2 : 0));
            var sent = capture + .02;
            clock.At(Receive(normal));
            var update = coordinator.ProcessPacket(CreateDetectionPacket(i, 0, [CreateBall(i)],
                [CreateRobot(8, i)], captureTimeSeconds: capture, sentTimeSeconds: sent), clock.GetUtcNow(),
                monotonicReceivedTimestamp: clock.GetTimestamp());
            coordinator.PublishPeriodic();

            if (!step || i >= 150)
                Assert.Equal(step ? sent : normal + .02, output.Frames[^1].Timestamp, 6);
            if (i < 10 || step && i < 150) continue;
            if (i != 30) Assert.NotEmpty(update.CommittedFrames);
            Assert.Single(output.Frames[^1].Robots);
            Assert.Single(output.Frames[^1].Balls);
        }
        Assert.All(output.Frames.Zip(output.Frames.Skip(1)), pair =>
        {
            Assert.True(pair.Second.Timestamp > pair.First.Timestamp);
            Assert.Equal(pair.First.FrameNumber + 1, pair.Second.FrameNumber);
        });
        clock.Elapsed += TimeSpan.FromSeconds(1.2);
        coordinator.PublishPeriodic();
        Assert.Empty(output.Frames[^1].Robots);
        Assert.Empty(output.Frames[^1].Balls);
    }

    /// <summary>接触・キック通知は観測でのみ確定し、周期でキック元時刻を保存し、球が失効したら消す。</summary>
    [Fact]
    public void TickCarriesConfirmedKickWithoutCreatingObservations()
    {
        var (coordinator, output, store, clock) = Create(true);
        int contactChanges = 0, kicks = 0;
        for (uint i = 0; i < 4; i++)
        {
            var t = 1 + i * .1;
            clock.At(Receive(t));
            for (uint cam = 0; cam < 2; cam++)
            {
                var packet = CreateDetectionPacket(i, cam, balls: [CreateBall(i == 0 ? 0 : 110)],
                    robotsYellow: i == 0 ? [CreateRobot(4, 80)] : [], captureTimeSeconds: t, sentTimeSeconds: t + .02);
                var update = coordinator.ProcessPacket(packet, Receive(t));
                contactChanges += update.EmittedEvents.Count(e => e.Kind == TrackerEventKind.ContactChanged);
                kicks += update.EmittedEvents.Count(e => e.Kind == TrackerEventKind.KickDetected);
            }
            coordinator.PublishPeriodic();
            Assert.Equal(i >= 2, output.Frames[^1].KickedBall != null);
        }
        Assert.Equal(2, contactChanges);
        Assert.Equal(1, kicks);
        var lastObservation = store.GetSnapshot().LatestFrame;
        var kick = output.Frames[^1].KickedBall;
        clock.At(Receive(1.32)); coordinator.PublishPeriodic();
        Assert.Equal(kick, output.Frames[^1].KickedBall);
        clock.At(Receive(2)); coordinator.PublishPeriodic();
        Assert.Null(output.Frames[^1].KickedBall);
        Assert.Empty(output.Frames[^1].Balls);
        Assert.Same(lastObservation, store.GetSnapshot().LatestFrame);
    }
}
