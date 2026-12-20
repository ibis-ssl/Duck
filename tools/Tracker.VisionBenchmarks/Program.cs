using System.Globalization;
using System.Net;
using System.Net.Sockets;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Tracker.Core;
using Tracker.RuntimeHost;

var results = BenchmarkSwitcher.FromAssembly(typeof(VisionBenchmarks).Assembly).Run(args);
var reports = results.SelectMany(result => result.Reports).ToArray();
return reports.Length > 0 && reports.All(report => report.Success) ? 0 : 1;

/// <summary>同じ Vision 列から、追跡計算のみと受信後からローカル UDP 到着までを分けて計測する。</summary>
[MemoryDiagnoser]
public class VisionBenchmarks
{
    private const int Count = 4096;
    private readonly SSL_WrapperPacket[] packets = Enumerable.Range(1, Count).Select(CreatePacket).ToArray();
    private byte[][] datagrams = [];
    private IHost host = null!;
    private ITrackerEngine engine = null!;
    private TrackerEngineSettings settings = null!;
    private RuntimeVisionPacketBuffer buffer = null!;
    private RuntimeVisionReceiverDiagnostics diagnostics = null!;
    private RuntimeMatchRecordingSession session = null!;
    private UdpClient receiver = null!;
    private CancellationTokenSource timeout = null!;
    private byte[]? lastOutput;

    /// <summary>同じ単眼入力で、順序補正を待たずに確定する方式と標準の sim の先行出力を比べる。</summary>
    [Params(false, true)]
    public bool PublishOnCameraArrival { get; set; }

    /// <summary>受信に使うバイト列を計測前に固定する。</summary>
    [GlobalSetup]
    public void Prepare() => datagrams = packets.Select(packet => packet.ToByteArray()).ToArray();

    /// <summary>反復ごとに状態を初期化し、撮影を確定するための追加待ちがない条件にそろえる。</summary>
    [IterationSetup]
    public void Reset()
    {
        receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["VisionReceiver:Enabled"] = "false";
        builder.Configuration["Tracker:Receive:Enabled"] = "false";
        builder.Configuration["Tracker:PublishUdp"] = "true";
        builder.Configuration["Tracker:Profiles:default:Publish:MulticastAddress"] = "127.0.0.1";
        builder.Configuration["Tracker:Profiles:default:Publish:Port"] = port.ToString(CultureInfo.InvariantCulture);
        builder.Configuration["Tracker:Profiles:default:Engine:PublishOnCameraArrival"] = PublishOnCameraArrival.ToString();
        builder.Configuration["Tracker:Profiles:default:Engine:ReorderWindowNs"] = PublishOnCameraArrival ? "10000000" : "0";
        builder.Configuration["Tracker:Profiles:default:Engine:MergeWindowNs"] = PublishOnCameraArrival ? "20000000" : "0";
        builder.Services.AddRuntimeHost(builder.Configuration);
        host = builder.Build();
        settings = host.Services.GetRequiredService<TrackerRuntimeResolvedOptions>().EngineSettings;
        engine = host.Services.GetRequiredService<ITrackerEngine>();
        buffer = host.Services.GetRequiredService<RuntimeVisionPacketBuffer>();
        diagnostics = host.Services.GetRequiredService<RuntimeVisionReceiverDiagnostics>();
        session = host.Services.GetRequiredService<RuntimeMatchRecordingSession>();
        lastOutput = null;
        timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        host.Start();
    }

    /// <summary>復号済みの撮影を入力し、追跡エンジンが結果を確定するまでの計算量を測る。</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public int EngineUpdate()
    {
        var committed = 0;
        TrackerUpdateResult? result = null;
        foreach (var packet in packets)
        {
            result = engine.Update(packet, settings);
            committed += result.CommittedFrames.Count;
        }

        if (committed != Count || result?.CommittedFrames.Single().Robots.Count != 22)
        {
            throw new InvalidOperationException("確定したフレーム数、または最終フレームのロボット台数が不正です。");
        }

        return committed;
    }

    /// <summary>受信済みデータの復号開始から、別のソケットに対応する結果が届くまでを測る。</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task ReceiveToUdp()
    {
        foreach (var bytes in datagrams)
        {
            if (!RuntimeVisionReceiverService.ProcessDatagram(bytes, DateTimeOffset.UtcNow, buffer, diagnostics,
                    NullLogger.Instance, remoteEndpoint: "127.0.0.1:10020", recordingSession: session))
            {
                throw new InvalidOperationException("Vision を復号できません。");
            }

            lastOutput = (await receiver.ReceiveAsync(timeout.Token)).Buffer;
        }
    }

    /// <summary>配信数と最後の出力を計測外で確認し、ホストとソケットを閉じる。</summary>
    [IterationCleanup]
    public void Finish()
    {
        using (receiver)
        using (timeout)
        using (host)
        {
            host.StopAsync(timeout.Token).GetAwaiter().GetResult();
            if (lastOutput is null)
            {
                return;
            }

            var snapshot = host.Services.GetRequiredService<TrackedSnapshotStore>().GetSnapshot();
            var frame = TrackerWrapperPacket.Parser.ParseFrom(lastOutput).TrackedFrame;
            if (snapshot.PublishSuccessCount != Count || snapshot.PublishFailureCount != 0 || frame.Robots.Count != 22)
            {
                throw new InvalidOperationException(
                    $"UDP 配信: 成功 {snapshot.PublishSuccessCount} 件、失敗 {snapshot.PublishFailureCount} 件、最終 {frame.Robots.Count} 台。");
            }
        }
    }

    private static SSL_WrapperPacket CreatePacket(int number)
    {
        var frame = new SSL_DetectionFrame
        {
            CameraId = 0, FrameNumber = (uint)number, TCapture = number / 60.0, TSent = number / 60.0,
        };
        var shift = (float)(400 * Math.Sin(number / 30.0));
        for (uint id = 0; id < 11; id++)
        {
            var robot = new SSL_DetectionRobot { RobotId = id, Confidence = 1, Orientation = 0, X = -2000 + shift, Y = id * 350f - 1750 };
            frame.RobotsBlue.Add(robot);
            var opponent = robot.Clone();
            opponent.X = 2000 - shift;
            frame.RobotsYellow.Add(opponent);
        }

        frame.Balls.Add(new SSL_DetectionBall { Confidence = 1, X = shift, Y = 0 });
        return new SSL_WrapperPacket { Detection = frame };
    }
}
