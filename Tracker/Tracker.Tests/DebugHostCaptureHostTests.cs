using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Google.Protobuf;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;

namespace Tracker.Tests;

/// <summary>製品の録画ホスト、外部 RuntimeHost、再生ホストの境界を確認します。</summary>
[Collection("Process environment")]
public sealed class DebugHostCaptureHostTests
{
    /// <summary>UDP の三つの配信元と Viewer 設定を一つの録画で別の受信設定へ持ち運べることを確認します。</summary>
    [Fact]
    public async Task ExternalUdpAndViewerSettingsTravelWithTheSingleCapture()
    {
        var root = Directory.CreateTempSubdirectory("duck-viewer-");
        var recording = root.CreateSubdirectory("recording");
        var replay = root.CreateSubdirectory("replay");
        var visionPort = FreeUdpPort();
        var trackerPort = FreeUdpPort();
        while (trackerPort == visionPort) trackerPort = FreeUdpPort();
        string[] Args(string folder, bool replayOnly) => [
            "--applicationName=Tracker.DebugHost", $"--contentRoot={root.FullName}", "--urls=http://127.0.0.1:0",
            "--Tracker:Enabled=false", "--Tracker:SourceName=shared", "--Tracker:Uuid=own-A",
            "--Tracker:ActiveProfileName=default", "--Tracker:Profiles:default:Publish:Port=10010",
            "--Tracker:Receive:Enabled=true", "--Tracker:Receive:MulticastAddress=127.0.0.1", $"--Tracker:Receive:Port={trackerPort}",
            "--VisionReceiver:MulticastAddress=127.0.0.1", $"--VisionReceiver:Port={visionPort}",
            $"--VisionReceiver:PacketCapture:DirectoryPath={folder}", "--VisionReceiver:PacketCapture:DiagnosticsSampleIntervalMilliseconds=25",
            $"--Tracker:Diagnostics:DirectoryPath={Path.Combine(root.FullName, "diagnostics")}",
            $"--TrackerComparison:BallDistanceGateMeters={(replayOnly ? "3.5" : "0.75")}", $"--Testing:DebugHost:ReplayOnly={replayOnly}"];
        try
        {
            await WithHost(Args(recording.FullName, false), async host =>
            {
                var control = host.Services.GetRequiredService<VisionPacketCaptureRuntimeControl>();
                Assert.True(control.SetEnabled(true), control.LastError);
                var frame = new SSL_DetectionFrame { CameraId = 1, FrameNumber = 72, TCapture = 11, TSent = 11.1 };
                frame.Balls.Add(new SSL_DetectionBall { X = 2345, Y = 35, Confidence = .95f, PixelX = 1, PixelY = 2 });
                await Send(visionPort, new SSL_WrapperPacket { Detection = frame }.ToByteArray());
                foreach (var (uuid, x) in new[] { ("own-A", 1.5f), ("other-B", 2.75f) })
                {
                    var tracked = new TrackedFrame { FrameNumber = 12, Timestamp = 11.25 };
                    tracked.Balls.Add(new TrackedBall { Pos = new Vector3 { X = x, Y = 0.5f, Z = 0 } });
                    await Send(trackerPort, new TrackerWrapperPacket { Uuid = uuid, SourceName = "shared", TrackedFrame = tracked }.ToByteArray());
                }
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var display = host.Services.GetRequiredService<VisionLiveDisplaySnapshotProvider>();
                while (display.CaptureRenderTickSnapshot().ExternalTrackerSnapshots.Count < 2 || display.CaptureRenderTickSnapshot().RawSnapshot.PacketCount == 0)
                    await Task.Delay(25, deadline.Token);
                await AddRuntimeHostPackets(root.FullName, trackerPort, visionPort, display);
                await Task.Delay(150);
                Assert.True(control.SetEnabled(false), control.LastError);
                Assert.Equal(CaptureStopOutcome.Saved, control.LastStopOutcome);
            });
            var source = Assert.Single(recording.GetFiles());
            Assert.Equal(".mcap", source.Extension);
            var copy = source.CopyTo(Path.Combine(replay.FullName, "moved.mcap"));
            var before = SHA256.HashData(await File.ReadAllBytesAsync(copy.FullName));
            await WithHost(Args(replay.FullName, true), async host =>
            {
                var services = host.Services.GetServices<IHostedService>();
                Assert.DoesNotContain(services, s => s is VisionReceiverService or TrackerConnectionLibReceiverHostedService);
                var control = host.Services.GetRequiredService<VisionPacketCaptureRuntimeControl>();
                Assert.False(control.CanEnable);
                var url = Assert.Single(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
                using var client = new HttpClient { BaseAddress = new Uri(url) };
                using var result = await client.PostAsync("/api/tracker/profile-switch/fast", null);
                Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
                var reader = host.Services.GetRequiredService<TrackerDiagnosticsLogReader>();
                Assert.Contains(reader.ListFiles(), e => e.FullPath == copy.FullName);
                var opened = reader.ReadFile(copy.FullName);
                Assert.Null(opened.Error);
                var archive = Assert.IsType<Tracker.DebugHost.Capture.DebugCaptureReplay>(opened.Capture);
                Assert.Equal(.75, archive.BallGate);
                Assert.Equal(visionPort, archive.Settings.GetProperty("visionReceive").GetProperty("port").GetInt32());
                Assert.Equal(trackerPort, archive.Settings.GetProperty("trackerReceive").GetProperty("port").GetInt32());
                var sample = archive.Samples.Last(s => s.Sources.Any(src => src.Packet?.Summary.SourceUuid == "actual-runtime"));
                Assert.Equal(2345d, Assert.Single(sample.Observation.RawSemanticSummary!.Balls).XMm);
                var runtime = Assert.Single(sample.Sources, s => s.Packet?.Summary.SourceUuid == "actual-runtime");
                Assert.NotNull(runtime.Packet!.Frame);
                var sources = sample.Sources.Where(s => s.Packet?.Summary.SourceName == "shared").ToArray();
                Assert.All(sources, s => Assert.Equal("shared", s.Packet!.Summary.SourceName));
                Assert.Equal(new[] { "other-B", "own-A" }, sources.Select(s => s.Packet!.Summary.SourceUuid).Order(StringComparer.Ordinal).ToArray());
                Assert.Equal("own-A", sample.Observation.TrackedSemanticSummary!.SourceUuid);
                Assert.Equal(1_500d, sample.Observation.TrackedSemanticSummary.Balls[0].XMm);
                var own = Assert.Single(sources, s => s.Packet!.Summary.SourceUuid == "own-A");
                Assert.Equal(sample.Observation.SampleReceivedAt.AddTicks(-own.DeltaTicks!.Value), sample.Observation.TrackedReceivedAt);
                Assert.Equal(2, sources.Select(s => s.Key).Distinct().Count());
                Assert.Equal(new[] { 1.5f, 2.75f }, sources.Select(s => s.Packet!.Frame!.Balls[0].Pos.X).Order().ToArray());
                Assert.All(sources, s => { Assert.NotNull(s.DeltaTicks); Assert.Equal(11.25, s.Packet!.Frame!.Timestamp); });
            });
            Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(copy.FullName)));
        }
        finally { root.Delete(recursive: true); }
    }

    private static int FreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private static async Task Send(int port, byte[] bytes)
    {
        using var udp = new UdpClient();
        await udp.SendAsync(bytes, new IPEndPoint(IPAddress.Loopback, port));
    }

    // 位置・時刻の既知の比較パケットとは別に、本物の RuntimeHost からの公式出力も同じ録画へ取り込む。
    private static async Task AddRuntimeHostPackets(string folder, int trackerPort, int viewerVisionPort, VisionLiveDisplaySnapshotProvider display)
    {
        int runtimePort;
        do { runtimePort = FreeUdpPort(); } while (runtimePort == trackerPort || runtimePort == viewerVisionPort);
        var dotnetRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var start = new ProcessStartInfo(Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var value in new[] {"exec", "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "Tracker.Tests.runtimeconfig.json"),
            "--depsfile", Path.Combine(AppContext.BaseDirectory, "Tracker.Tests.deps.json"), Path.Combine(AppContext.BaseDirectory, "Tracker.RuntimeHost.dll"),
            "--Tracker:Uuid=actual-runtime", "--Tracker:SourceName=runtime", "--profile=default", "--Tracker:PublishUdp=true",
            "--VisionReceiver:MulticastAddress=127.0.0.1", "--VisionReceiver:ListenAddress=127.0.0.1", $"--VisionReceiver:Port={runtimePort}",
            "--Tracker:Profiles:default:Publish:MulticastAddress=127.0.0.1", $"--Tracker:Profiles:default:Publish:Port={trackerPort}",
            $"--Tracker:Diagnostics:DirectoryPath={Path.Combine(folder, "runtime-diag")}", "--Tracker:Receive:Enabled=false"})
            start.ArgumentList.Add(value);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        var elapsed = Stopwatch.StartNew();
        try
        {
            for (uint i = 0; elapsed.Elapsed < TimeSpan.FromSeconds(15) && !process.HasExited; i++)
            {
                var seconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
                var detection = new SSL_DetectionFrame { CameraId = 1, FrameNumber = 100 + i, TCapture = seconds, TSent = seconds };
                detection.Balls.Add(new SSL_DetectionBall { X = 2345, Y = 35, Confidence = .95f, PixelX = 1, PixelY = 2 });
                await Send(runtimePort, new SSL_WrapperPacket { Detection = detection }.ToByteArray());
                await Task.Delay(30);
                if (display.CaptureRenderTickSnapshot().ExternalTrackerSnapshots.Any(s => s.SourceUuid == "actual-runtime" && s.Packet.TrackedFrame != null)) return;
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        Assert.Fail("別プロセスの RuntimeHost から追跡パケットが届きませんでした。\n" + await errors + await output);
    }

    private static async Task WithHost(string[] args, Func<IHost, Task> verify)
    {
        var started = new TaskCompletionSource<IHost>(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? events = null;
        using var listeners = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener =>
        {
            if (listener.Name != "Microsoft.Extensions.Hosting") return;
            events = listener.Subscribe(new Observer<KeyValuePair<string, object?>>(evt =>
            {
                if (evt is { Key: "HostBuilt", Value: IHost host })
                    host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.Register(() => started.TrySetResult(host));
            }));
        }));
        var app = Task.Run(() => typeof(TrackerDiagnosticsLogReader).Assembly.EntryPoint!.Invoke(null, [args]));
        try
        {
            if (await Task.WhenAny(started.Task, app).WaitAsync(TimeSpan.FromSeconds(25)) == app) { await app; throw new InvalidOperationException("Host exited before startup."); }
            var host = await started.Task;
            try { await verify(host); }
            finally
            {
                host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                await app.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally { events?.Dispose(); }
    }

    private sealed class Observer<T>(Action<T> next) : IObserver<T>
    {
        public void OnNext(T value) => next(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
