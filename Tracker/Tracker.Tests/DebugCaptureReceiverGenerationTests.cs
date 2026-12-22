using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Duck.Testing.Diagnostics;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.DebugHost.Capture;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;
using Tracker.Diagnostics.Mcap;

namespace Tracker.Tests;

/// <summary>録画に保存される配信元と、受信設定の切り替え時に保存される視覚入力を検証します。</summary>
public sealed partial class TrackerBallOutputThresholdTests
{
    /// <summary>上書きされた配信先と、実際のパケットに載る起動時の名前・識別子を録画から区別して読み戻します。</summary>
    [Fact]
    public void CaptureRestoresGeneratedPacketIdentityRatherThanRequestedIdentity()
    {
        var fixture = new Fixture();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var vision = Options.Create(new VisionReceiverOptions { PacketCapture = new() { DirectoryPath = directory.FullName } });
            using var recorder = new DebugCaptureRecorder(Options.Create(fixture.Options), vision, fixture.Coordinator,
                fixture.Publisher.Configuration, new ConfigurationBuilder().Build());
            Assert.True(fixture.Requests.RequestProfileSwitch("fast", runtimeOverrides: new TrackerRuntimeOverrides
                { Publish = new() { SourceName = "requested-name", Uuid = "requested-id", Port = 13451 } }));
            recorder.SetRecording(true);
            fixture.Sample();
            var packet = Assert.Single(fixture.Publisher.Packets);
            recorder.CapturePacket(packet, DateTimeOffset.UtcNow, null, "Self", "generated");
            recorder.SetRecording(false);

            var file = Assert.Single(directory.GetFiles("*.mcap"));
            using var stream = file.OpenRead();
            var settings = DebugCaptureReplay.Read(stream).Settings;
            var publish = settings.GetProperty("publish");
            var requested = settings.GetProperty("runtimeOverrides").GetProperty("publish");
            Assert.Equal("requested-name", requested.GetProperty("sourceName").GetString());
            Assert.Equal("requested-id", requested.GetProperty("uuid").GetString());
            Assert.Equal("test-source", packet.SourceName);
            Assert.Equal("test-uuid", packet.Uuid);
            Assert.Equal(packet.SourceName, publish.GetProperty("sourceName").GetString());
            Assert.Equal(packet.Uuid, publish.GetProperty("uuid").GetString());
            Assert.Equal(13451, publish.GetProperty("port").GetInt32());
            if (Environment.GetEnvironmentVariable("DUCK13_ARTIFACT_DIR") is string artifacts)
                file.CopyTo(Path.Combine(artifacts, "receiver-source.mcap"), true);
        }
        finally { directory.Delete(true); }
    }

    /// <summary>旧ポートで受信済みの通常パケットを切替後に記録先へ渡しても、新ポートから届く入力だけが保存されます。</summary>
    [Fact]
    public async Task OnlyCurrentSocketDatagramIsRecordedAfterChangingProfile()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var oldPortReservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var newPortReservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var oldPort = ((IPEndPoint)oldPortReservation.Client.LocalEndPoint!).Port;
            var newPort = ((IPEndPoint)newPortReservation.Client.LocalEndPoint!).Port;
            var options = Options.Create(new VisionReceiverOptions
            {
                MulticastAddress = "127.0.0.1", Port = oldPort, PacketCapture = new() { DirectoryPath = directory.FullName },
                Profiles = new() { ["fast"] = new() { Port = newPort } }
            });
            using var store = new VisionReceiverRuntimeOptionsStore(VisionReceiverConfigurationResolver.Resolve(options.Value, "default"));
            DebugCaptureRecorder? target = null;
            var control = new VisionPacketCaptureRuntimeControl(false, changeCapture: on => target!.SetRecording(on));
            var fixture = new Fixture(true, control, [new VisionReceiverProfileSwitchObserver(options, store)]);
            using var recorder = new DebugCaptureRecorder(Options.Create(fixture.Options), options, fixture.Coordinator,
                fixture.Publisher.Configuration, new ConfigurationBuilder().Build());
            target = recorder;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var release = new ManualResetEventSlim();
            var paused = new PausedVisionCapture(recorder, release, timeout.Token);
            var ready = new ReceiverReadyLog();
            using var service = new VisionReceiverService(store, Options.Create(fixture.Options), new(), fixture.Coordinator,
                paused, new ServiceReceiveDiagnostics(), ready, new McapHostExecutionFailure());
            using var sender = new UdpClient(AddressFamily.InterNetwork);
            static byte[] Frame(uint n) => new SSL_WrapperPacket { Detection = new SSL_DetectionFrame
                { FrameNumber = n, CameraId = 0, TCapture = n, TSent = n } }.ToByteArray();
            oldPortReservation.Close();
            await service.StartAsync(timeout.Token);
            try
            {
                Assert.Contains($":{oldPort}", await ready.Bound.Reader.ReadAsync(timeout.Token));
                await sender.SendAsync(Frame(11), new IPEndPoint(IPAddress.Loopback, oldPort), timeout.Token);
                await paused.ReceivedOld.Task.WaitAsync(timeout.Token);
                newPortReservation.Close();
                Assert.True(fixture.Requests.RequestProfileSwitch("fast"));
                Assert.True(control.SetEnabled(true));
                release.Set();
                Assert.Contains($":{newPort}", await ready.Bound.Reader.ReadAsync(timeout.Token));
                await sender.SendAsync(Frame(12), new IPEndPoint(IPAddress.Loopback, newPort), timeout.Token);
                await paused.DeliveredNew.Task.WaitAsync(timeout.Token);
                Assert.True(control.SetEnabled(false), control.LastError);
            }
            finally { release.Set(); await service.StopAsync(CancellationToken.None); }

            var file = Assert.Single(directory.GetFiles("*.mcap"));
            using var input = file.OpenRead();
            var payloads = new List<byte[]>();
            DebugCaptureValidation.Visit(input, (kind, _, _, row) =>
            {
                if (kind == "vision") payloads.Add(row.GetProperty("payload").GetBytesFromBase64());
                if (kind == "settings")
                    Assert.Equal(newPort, row.GetProperty("visionReceive").GetProperty("port").GetInt32());
            });
            Assert.Equal(Frame(12), Assert.Single(payloads));
            if (Environment.GetEnvironmentVariable("DUCK13_ARTIFACT_DIR") is string artifacts)
                file.CopyTo(Path.Combine(artifacts, "receiver-switch.mcap"), true);
        }
        finally { directory.Delete(true); }
    }

    /// <summary>ソケット受信と保存の間を一度だけ停止し、設定変更と普通の入力の順番を固定します。</summary>
    private sealed class PausedVisionCapture(IVisionCaptureInput destination, ManualResetEventSlim release,
        CancellationToken timeout) : IVisionCaptureInput
    {
        internal TaskCompletionSource ReceivedOld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DeliveredNew { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count;

        /// <inheritdoc/>
        public void Capture(ReadOnlySpan<byte> payload, EndPoint remoteEndpoint, DateTimeOffset receivedAt, CancellationToken receiverChanged)
        {
            bool old = Interlocked.Increment(ref count) == 1;
            if (old) { ReceivedOld.SetResult(); release.Wait(timeout); }
            destination.Capture(payload, remoteEndpoint, receivedAt, receiverChanged);
            if (!old) DeliveredNew.TrySetResult();
        }
    }

    /// <summary>受信ソケットの準備完了を通知し、データグラムを一度だけ送信できるようにします。</summary>
    private sealed class ReceiverReadyLog : ILogger<VisionReceiverService>
    {
        internal Channel<string> Bound { get; } = Channel.CreateUnbounded<string>();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            string message = format(state, error);
            if (message.StartsWith("Receiving SSL-Vision packets from ", StringComparison.Ordinal)) Bound.Writer.TryWrite(message);
        }
    }
}
