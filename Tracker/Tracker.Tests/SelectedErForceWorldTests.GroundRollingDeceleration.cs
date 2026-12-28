using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.Core.Balls;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>選択世界の地上減速度が受信準備と実周期の境界だけで変わることを確認する。</summary>
public sealed partial class SelectedErForceWorldTests
{
    /// <summary>実 UDP 待受後、未観測の変更が周期を作らず、先行する校正を使う初回追跡を変更後の固定モデルと一致させる。</summary>
    [Fact]
    public async Task GroundRollingDecelerationBeforeFirstDetectionUsesInitialModel()
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        using var sender = new UdpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var original = CreateRollingDecelerationFixture(clock, .33);
        var expected = CreateRollingDecelerationFixture(clock, .26);
        var live = CreateRollingDecelerationFixture(clock, .33);
        var diagnostics = new RuntimeVisionReceiverDiagnostics();
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance, clock);
        using var receiver = new RuntimeVisionReceiverService(Options.Create(new RuntimeVisionReceiverOptions
        {
            ListenAddress = "127.0.0.1", MulticastAddress = "127.0.0.1", Port = port
        }), live.Buffer, diagnostics, recording, NullLogger<RuntimeVisionReceiverService>.Instance,
            new McapHostExecutionFailure(), live.Loop);
        Assert.Null(await live.Loop.RequestGroundRollingDecelerationAsync(.26f));

        await receiver.StartAsync(deadline.Token);
        try
        {
            while (!live.Loop.VisionReceiverReady) await Task.Delay(5, deadline.Token);
            var geometry = Geometry();
            await Send(geometry);
            Assert.True(live.Loop.ProcessLatestPacket());
            Assert.Equal(geometry.Geometry, live.Loop.LastAppliedGeometry);

            var invalid = Packet(1, double.MaxValue);
            await Send(invalid);
            Assert.True(live.Loop.ProcessLatestPacket());
            Assert.Equal("erforce-invalid-detection-clock", live.Loop.GetSelectedInputHealth().LastRejection);

            // 登録済みの校正に加え、FIFOに残ったGeometryも変更要求で取り出さない。
            await Send(geometry);
            var applied = await live.Loop.RequestGroundRollingDecelerationAsync(.26f).WaitAsync(deadline.Token);
            Assert.Equal(new GroundRollingDecelerationApplication(.33f, .26f, null), applied);
            Assert.Null(live.Store.GetSnapshot().LatestSelectedOutput);
            Assert.Equal(0, live.Sink.Attempts);
            Assert.Equal(1, live.Buffer.GetSelectedQueueHealth().Depth);
            Assert.Equal(geometry.Geometry, live.Loop.LastAppliedGeometry);

            foreach (var control in new[] { original, expected })
                control.Buffer.StorePacket(geometry, clock.Utc);
            for (uint i = 0; i < 6; i++)
            {
                var packet = Packet(2 + i, 100 + i * .01);
                packet.Detection.Balls[0].Y = -20 * i;
                foreach (var control in new[] { original, expected })
                    control.Buffer.StorePacket(packet, clock.Utc);
                await Send(packet);
                clock.Advance(10_000_000);
                foreach (var item in new[] { live, original, expected }) item.Loop.PublishPeriodic();
                var current = Assert.IsType<PublishedTrackerOutput>(live.Store.GetSnapshot().LatestSelectedOutput);
                Assert.Equal(i + 1, current.FrameNumber);
                Assert.Equal(i + 1, current.PeriodSequence);
                Assert.Equal(0, current.WorldGeneration);
                Assert.Equal(current.Payload, expected.Store.GetSnapshot().LatestSelectedOutput!.Payload);
                Assert.Equal(current.Payload, live.Sink.Last!.ToByteString());
            }

            Assert.Equal(6, live.Sink.Attempts);
            Assert.Single(live.Sink.Last!.TrackedFrame.Balls);
            Assert.NotEqual(original.Sink.Last!.TrackedFrame.Balls, live.Sink.Last.TrackedFrame.Balls);
        }
        finally { await receiver.StopAsync(CancellationToken.None); }

        Assert.False(live.Loop.VisionReceiverReady);
        Assert.Null(await live.Loop.RequestGroundRollingDecelerationAsync(.33f));

        async Task Send(SSL_WrapperPacket packet)
        {
            var count = diagnostics.DecodedWrapperPacketsReceivedTotal;
            await sender.SendAsync(packet.ToByteArray(), new IPEndPoint(IPAddress.Loopback, port), deadline.Token);
            while (diagnostics.DecodedWrapperPacketsReceivedTotal == count) await Task.Delay(5, deadline.Token);
        }
    }

    /// <summary>内部時計を再確立しても実周期だけが変更を受理し、その周期・UDP成否と次周期の予測を分離する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroundRollingDecelerationUsesExistingInternalCutoff(bool failAtCutoff)
    {
        var clock = new Clock();
        var failSend = false;
        var fixedModel = CreateRollingDecelerationFixture(clock, .33);
        var live = CreateRollingDecelerationFixture(clock, .33,
            () => { if (failSend) throw new IOException("fixture send failure"); });
        using var receiverLifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(receiverLifetime.Token);

        // 最初の検出が受信済みなら、まだ世界に未登録でも初期値の変更として追い越さない。
        Send(1, 100, includeGeometry: true);
        var firstChange = live.Loop.RequestGroundRollingDecelerationAsync(.33f);
        Assert.False(firstChange.IsCompleted);
        Publish();
        Assert.True(firstChange.IsCompleted);
        Assert.Equal(new GroundRollingDecelerationApplication(.33f, .33f, 100_000_000_000L), await firstChange);

        clock.Advance(300_000_000);
        Send(2, 101.3); Publish();
        clock.Advance(150_000_000);
        Send(3, 101.45); Publish();
        clock.Advance(100_000_000);
        Send(4, 101.55, includeGeometry: true); Publish();
        for (uint i = 1; i <= 6; i++)
        {
            clock.Advance(10_000_000);
            Send(4 + i, 101.55 + i * .01, -20 * i);
            Publish();
        }
        Assert.Equal(1, live.Coordinator.SelectedWorldGeneration);

        var previous = live.Store.GetSnapshot().LatestSelectedOutput!;
        var change = live.Loop.RequestGroundRollingDecelerationAsync(.26f);
        Assert.False(change.IsCompleted);
        Assert.Null(await live.Loop.RequestGroundRollingDecelerationAsync(.10f));
        Publish(); // 同じ単調時刻では既存周期を重複実行しない。
        Assert.False(change.IsCompleted);
        Assert.Same(previous, live.Store.GetSnapshot().LatestSelectedOutput);

        failSend = failAtCutoff;
        clock.Advance(5_000_000);
        Publish();
        var boundary = live.Store.GetSnapshot().LatestSelectedOutput!;
        Assert.True(change.IsCompleted);
        Assert.Equal(new GroundRollingDecelerationApplication(.33f, .26f, 101_615_000_000L), await change);
        Assert.Equal(fixedModel.Store.GetSnapshot().LatestSelectedOutput!.Payload, boundary.Payload);
        Assert.Equal(101_615_000_000L, boundary.InternalQueryNs);
        Assert.Equal(100_615_000_000L, boundary.PublicQueryNs);
        Assert.Equal(previous.PeriodSequence + 1, boundary.PeriodSequence);
        Assert.Equal(previous.FrameNumber + 1, boundary.FrameNumber);
        Assert.Equal(previous.WorldGeneration, boundary.WorldGeneration);
        Assert.Empty(boundary.Resets);
        Assert.Equal(failAtCutoff ? SelectedPublicationOutcome.SendFailed : SelectedPublicationOutcome.Sent, boundary.Outcome);

        failSend = false;
        clock.Advance(10_000_000);
        Publish();
        var next = live.Store.GetSnapshot().LatestSelectedOutput!;
        var reference = fixedModel.Store.GetSnapshot().LatestSelectedOutput!.ReadPacket()!.TrackedFrame;
        var actual = next.ReadPacket()!.TrackedFrame;
        Assert.Equal(next.Payload, live.Sink.Last!.ToByteString());
        Assert.Equal(reference.Robots, actual.Robots);
        var a = Assert.Single(reference.Balls);
        var b = Assert.Single(actual.Balls);
        Assert.InRange(Math.Sqrt(Math.Pow(a.Vel.X - b.Vel.X, 2) + Math.Pow(a.Vel.Y - b.Vel.Y, 2)), .000697, .000703);
        Assert.InRange(Math.Abs(a.Pos.Y - b.Pos.Y), .000003, .000004);
        Assert.Equal(boundary.PublicQueryNs + 10_000_000, next.PublicQueryNs);
        Assert.Equal(boundary.WorldGeneration, next.WorldGeneration);
        Assert.Empty(next.Resets);

        var interrupted = live.Loop.RequestGroundRollingDecelerationAsync(.10f);
        receiverLifetime.Cancel();
        clock.Advance(10_000_000);
        Publish();
        Assert.True(interrupted.IsCompleted);
        Assert.Null(await interrupted);

        void Send(uint number, double sent, float position = 0, bool includeGeometry = false)
        {
            var packet = Packet(number, sent);
            packet.Detection.Balls[0].Y = position;
            if (includeGeometry) packet.Geometry = Geometry().Geometry;
            foreach (var item in new[] { fixedModel, live }) item.Buffer.StorePacket(packet, clock.Utc);
        }

        void Publish()
        {
            fixedModel.Loop.PublishPeriodic();
            live.Loop.PublishPeriodic();
        }
    }

    /// <summary>起動時録画先を指定した実DIで、録画失敗後や最終確定前にも編集を受け付けない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroundRollingDecelerationRejectsConfiguredRecordingEvenWithoutActiveWriter(bool failStart)
    {
        var directory = Directory.CreateTempSubdirectory("duck-recording-lock-");
        var filePath = Path.Combine(directory.FullName, "not-a-directory");
        try
        {
            if (failStart) await File.WriteAllTextAsync(filePath, "fixture");
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tracker:Enabled"] = "true",
                ["Tracker:PublishUdp"] = "false",
                ["RuntimeHost:MatchRecording:DirectoryPath"] = failStart ? filePath : directory.FullName
            });
            var clock = new Clock();
            builder.Services.AddLogging().AddSingleton<TimeProvider>(clock);
            builder.Services.AddRuntimeHost(builder.Configuration);
            using var host = builder.Build();
            var provider = host.Services;
            var session = provider.GetRequiredService<RuntimeMatchRecordingSession>();
            var loop = provider.GetRequiredService<RuntimeHostOperationLoop>();
            var recording = provider.GetServices<IHostedService>().OfType<RuntimeMatchRecordingHostedService>().Single();
            loop.SetVisionReceiverLifetime(CancellationToken.None);

            Assert.Null(await loop.RequestGroundRollingDecelerationAsync(.30f));
            await recording.StartAsync(CancellationToken.None);
            Assert.Equal(!failStart, session.IsRecording);
            Assert.Null(await loop.RequestGroundRollingDecelerationAsync(.30f));
            var pending = session.DetachPendingCompletion(clock.Utc);
            try
            {
                Assert.Equal(!failStart, pending is not null);
                Assert.False(session.IsRecording);
                Assert.Null(await loop.RequestGroundRollingDecelerationAsync(.30f));
            }
            finally { session.Discard(pending); }
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>初期値の変更が入力・調停ロックを待つ間に停止した場合と、変更を確定してから停止した場合を区別する。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GroundRollingDecelerationInitialStopOrder(bool stopFirst)
    {
        var live = CreateRollingDecelerationFixture(new Clock(), .33);
        using var lifetime = new CancellationTokenSource();
        live.Loop.SetVisionReceiverLifetime(lifetime.Token);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var inputGate = typeof(RuntimeVisionPacketBuffer).GetField("gate", flags)!.GetValue(live.Buffer)!;
        var coreGate = typeof(TrackerCoordinator).GetField("gate", flags)!.GetValue(live.Coordinator)!;
        Task<GroundRollingDecelerationApplication?> change;
        if (stopFirst)
        {
            lock (coreGate)
            {
                change = Task.Run(() => live.Loop.RequestGroundRollingDecelerationAsync(.26f));
                // 入力ロックを取得した要求が調停ロックを待つ間に取消を確定する。
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    if (!Monitor.TryEnter(inputGate)) return true;
                    Monitor.Exit(inputGate);
                    return false;
                }, TimeSpan.FromSeconds(2)));
                lifetime.Cancel();
            }
        }
        else
        {
            change = live.Loop.RequestGroundRollingDecelerationAsync(.26f);
            Assert.True(change.IsCompletedSuccessfully);
            lifetime.Cancel();
        }

        var result = await change.WaitAsync(TimeSpan.FromSeconds(2));
        if (stopFirst) Assert.Null(result);
        else Assert.Equal(new GroundRollingDecelerationApplication(.33f, .26f, null), result);
        Assert.Null(live.Store.GetSnapshot().LatestSelectedOutput);
        Assert.Equal(0, live.Sink.Attempts);
        Assert.False(live.Loop.VisionReceiverReady);
        // 原点も周期も作らず、モデルに残った実効値を同値設定で確認する。
        var expected = stopFirst ? .33f : .26f;
        Assert.Equal(new GroundRollingDecelerationApplication(expected, expected, null),
            live.Coordinator.TrySetSelectedInitialRollingDeceleration(expected, CancellationToken.None));
    }

    /// <summary>実受信サービスの停止が周期凍結前なら旧値を保持し、適用が先なら送信中の停止でも成功と新値を保持する。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GroundRollingDecelerationPeriodicRealReceiverStopOrder(bool stopFirst)
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        using var sender = new UdpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var fixedModel = CreateRollingDecelerationFixture(clock, .33);
        Action? onPublish = null;
        var live = CreateRollingDecelerationFixture(clock, .33, () => onPublish?.Invoke());
        var diagnostics = new RuntimeVisionReceiverDiagnostics();
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance, clock);
        using var receiver = new RuntimeVisionReceiverService(Options.Create(new RuntimeVisionReceiverOptions
        {
            ListenAddress = "127.0.0.1", MulticastAddress = "127.0.0.1", Port = port
        }), live.Buffer, diagnostics, recording, NullLogger<RuntimeVisionReceiverService>.Instance,
            new McapHostExecutionFailure(), live.Loop);
        await receiver.StartAsync(deadline.Token);
        try
        {
            while (!live.Loop.VisionReceiverReady) await Task.Delay(5, deadline.Token);
            for (uint i = 0; i < 6; i++)
            {
                var packet = Packet(i + 1, 100 + i * .01);
                packet.Detection.Balls[0].Y = -20 * i;
                if (i == 0) packet.Geometry = Geometry().Geometry;
                fixedModel.Buffer.StorePacket(packet, clock.Utc);
                var received = diagnostics.DecodedWrapperPacketsReceivedTotal;
                await sender.SendAsync(packet.ToByteArray(), new IPEndPoint(IPAddress.Loopback, port), deadline.Token);
                while (received == diagnostics.DecodedWrapperPacketsReceivedTotal)
                    await Task.Delay(5, deadline.Token);
                clock.Advance(10_000_000);
                fixedModel.Loop.PublishPeriodic();
                live.Loop.PublishPeriodic();
            }

            var change = live.Loop.RequestGroundRollingDecelerationAsync(.26f);
            Assert.False(change.IsCompleted);
            Task? stop = null;
            bool? completedAtStop = null;
            bool? readyAtStop = null;
            // 空の受信束を取り出した後の時計変換、または適用済みの送信呼出しで停止を要求する。
            void Stop()
            {
                completedAtStop = change.IsCompletedSuccessfully;
                stop = receiver.StopAsync(deadline.Token);
                readyAtStop = live.Loop.VisionReceiverReady;
            }

            clock.Advance(10_000_000);
            fixedModel.Loop.PublishPeriodic();
            if (stopFirst) clock.OnNextFrequency = Stop;
            else onPublish = Stop;
            live.Loop.PublishPeriodic();
            onPublish = null;
            Assert.NotNull(stop);
            Assert.Equal(!stopFirst, completedAtStop);
            Assert.False(readyAtStop);
            await stop.WaitAsync(deadline.Token);
            var result = await change.WaitAsync(deadline.Token);
            var boundary = live.Store.GetSnapshot().LatestSelectedOutput!;
            Assert.Equal(fixedModel.Store.GetSnapshot().LatestSelectedOutput!.Payload, boundary.Payload);
            Assert.Equal(7u, boundary.FrameNumber);
            Assert.Equal(7, boundary.PeriodSequence);
            Assert.Equal(SelectedPublicationOutcome.Sent, boundary.Outcome);
            if (stopFirst) Assert.Null(result);
            else Assert.Equal(new GroundRollingDecelerationApplication(.33f, .26f, boundary.InternalQueryNs), result);

            // 既存の次周期で実効物理モデルを照合する。停止そのものでは周期を追加しない。
            clock.Advance(10_000_000);
            fixedModel.Loop.PublishPeriodic();
            live.Loop.PublishPeriodic();
            var actual = live.Store.GetSnapshot().LatestSelectedOutput!;
            var reference = fixedModel.Store.GetSnapshot().LatestSelectedOutput!;
            Assert.Equal(8u, actual.FrameNumber);
            Assert.Equal(8, actual.PeriodSequence);
            Assert.Single(actual.ReadPacket()!.TrackedFrame.Balls);
            if (stopFirst) Assert.Equal(reference.Payload, actual.Payload);
            else Assert.NotEqual(reference.ReadPacket()!.TrackedFrame.Balls, actual.ReadPacket()!.TrackedFrame.Balls);
        }
        finally { await receiver.StopAsync(CancellationToken.None); }
    }

    /// <summary>既存の単調時計・送信観測器で実際の選択調停経路を組み立てる。</summary>
    private static (RuntimeHostOperationLoop Loop, RuntimeVisionPacketBuffer Buffer, TrackerCoordinator Coordinator,
        TrackedSnapshotStore Store, Sink Sink) CreateRollingDecelerationFixture(Clock clock, double value, Action? beforeSend = null)
    {
        var original = SelectedOptions(true);
        var options = new TrackerRuntimeResolvedOptions
        {
            Enabled = true, SelectedWorld = original.SelectedWorld! with { RollingDeceleration = value },
            EngineSettings = original.EngineSettings, PublisherOptions = original.PublisherOptions
        };
        var store = new TrackedSnapshotStore();
        var sink = new Sink(false, beforeSend);
        var coordinator = CreateCoordinator(options, clock, store, sink);
        var buffer = new RuntimeVisionPacketBuffer(clock, true, 10);
        var loop = new RuntimeHostOperationLoop(buffer, coordinator, options, recordingSession: null, timeProvider: clock);
        return (loop, buffer, coordinator, store, sink);
    }
}
