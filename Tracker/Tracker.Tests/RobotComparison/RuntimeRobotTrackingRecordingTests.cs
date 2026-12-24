using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Tracker.CaptureReplay;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>配布 YAML と標準のサービス構成で受信処理から録画再計算までを確認する。</summary>
public sealed class RuntimeRobotTrackingRecordingTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("duck-robot-mode-");

    /// <summary>標準起動と ErForce の明示指定で本家の急停止軌跡が記録され、再計算できることを確認する。</summary>
    /// <param name="explicitMode">起動引数で ErForce を明示するか。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostUsesErForceForProcessingAndRecording(bool explicitMode)
    {
        var args = new List<string>
        {
            "--VisionReceiver:Enabled=false", "--Tracker:Receive:Enabled=false", "--Tracker:PublishUdp=false",
            "--RuntimeHost:OperationLoopIntervalMilliseconds=600000",
            "--Tracker:Profiles:sim:Engine:ReorderWindowNs=0", "--Tracker:Profiles:sim:Engine:MergeWindowNs=0",
            $"--RuntimeHost:MatchRecording:DirectoryPath={directory.FullName}",
        };
        if (explicitMode)
        {
            args.Add("--Tracker:RobotTrackingMode=ErForce");
            args.Add("--Tracker:ErForceNearbyIdRejection=true");
        }
        // 旧ファイルの破損や無効値があっても、通常起動で配布 YAML の設定を使う。
        File.WriteAllText(Path.Combine(directory.FullName, "appsettings.json"), "{");
        File.WriteAllText(Path.Combine(directory.FullName, "appsettings.Testing.json"), """{"Tracker":{"RobotTrackingMode":"Duck"}}""");
        var builder = await RuntimeHostYaml.CreateBuilderAsync(
            [$"--contentRoot={directory.FullName}", "--environment=Testing", .. args]);
        builder.Services.AddRuntimeHost(builder.Configuration);
        using var host = builder.Build();
        await host.StartAsync();
        var session = host.Services.GetRequiredService<RuntimeMatchRecordingSession>();
        var buffer = host.Services.GetRequiredService<RuntimeVisionPacketBuffer>();
        var diagnostics = host.Services.GetRequiredService<RuntimeVisionReceiverDiagnostics>();
        var loop = host.Services.GetRequiredService<RuntimeHostOperationLoop>();
        var store = host.Services.GetRequiredService<TrackedSnapshotStore>();
        var settings = loop.AppliedOptions.EngineSettings;
        Assert.Equal(RobotTrackingMode.ErForce, settings.RobotTrackingMode);
        Assert.Equal(explicitMode, settings.ErForceNearbyIdRejection);
        var reference = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "RobotComparison", "expected.tsv"))
            .Select(line => line.Split('\t')).Where(row => row[0] == "brake" && row[7] == "out").ToArray();
        Assert.Equal(12, reference.Length);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var i = 0; i < reference.Length; i++)
        {
            var packet = RuntimeRobotTrackingTests.Packet(i);
            if (explicitMode && i == 2)
            {
                var wrongNumber = packet.Detection.RobotsBlue[0].Clone();
                wrongNumber.RobotId = 2;
                packet.Detection.RobotsBlue.Add(wrongNumber);
            }
            Assert.True(RuntimeVisionReceiverService.ProcessDatagram(packet.ToByteArray(), DateTimeOffset.UtcNow,
                buffer, diagnostics, NullLogger.Instance, remoteEndpoint: "127.0.0.1:10020", recordingSession: session));
            // 10 分の設定確認周期を待たず、実際の受信通知で各フレームが確定する。
            while (store.GetSnapshot().LatestFrame?.FrameNumber != (uint)(i + 1))
            {
                await Task.Delay(1, timeout.Token);
            }

            Assert.Equal(0, store.GetSnapshot().PublishSuccessCount);
            var frame = Assert.IsType<TrackerFrame>(store.GetSnapshot().LatestFrame);
            Assert.Single(frame.Balls);
            var robot = Assert.Single(frame.Robots);
            double Expected(int column) => double.Parse(reference[i][column], CultureInfo.InvariantCulture);
            Assert.InRange(Math.Abs(Expected(8) - robot.XMm), 0, 0.001);
            Assert.InRange(Math.Abs(Expected(9) - robot.YMm), 0, 0.001);
            Assert.InRange(Math.Abs(Expected(10) - robot.VXMmPerS), 0, 0.01);
            Assert.InRange(Math.Abs(Expected(11) - robot.VYMmPerS), 0, 0.01);
        }
        await host.StopAsync();

        var file = Assert.Single(directory.GetFiles("*.mcap")).FullName;
        var recording = RecordingMcapReader.Read(file);
        Assert.Equal(reference.Length, recording.Results.Count);
        var recorded = RecordingMcapSettingsValidator.Read(Assert.Single(recording.EffectiveConfigurations));
        Assert.Equal(RobotTrackingMode.ErForce, recorded.RobotTrackingMode);
        Assert.Equal(explicitMode, recorded.ErForceNearbyIdRejection);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(
            ["--capture", file, "--recalculate", "--expect", "committed-frames==12"], output, error));
        Assert.Equal(string.Empty, error.ToString());
    }

    /// <summary>標準の sim 設定で先着、同時刻の後着、撮影順の逆転を順に記録し、同じ出力数を再計算する。</summary>
    [Fact]
    public async Task RecordingRetainsPerCameraCorrectionsAndTheirTrigger()
    {
        string[] args =
        [
            "--VisionReceiver:Enabled=false", "--Tracker:Receive:Enabled=false", "--Tracker:PublishUdp=false",
            "--RuntimeHost:OperationLoopIntervalMilliseconds=600000",
            $"--RuntimeHost:MatchRecording:DirectoryPath={directory.FullName}",
        ];
        var builder = await RuntimeHostYaml.CreateBuilderAsync(
            [$"--contentRoot={directory.FullName}", "--environment=Testing", .. args]);
        builder.Services.AddRuntimeHost(builder.Configuration);
        using var host = builder.Build();
        await host.StartAsync();
        var session = host.Services.GetRequiredService<RuntimeMatchRecordingSession>();
        var buffer = host.Services.GetRequiredService<RuntimeVisionPacketBuffer>();
        var diagnostics = host.Services.GetRequiredService<RuntimeVisionReceiverDiagnostics>();
        var store = host.Services.GetRequiredService<TrackedSnapshotStore>();
        Assert.True(host.Services.GetRequiredService<RuntimeHostOperationLoop>().AppliedOptions.EngineSettings.PublishOnCameraArrival);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 4; i++)
        {
            var packet = RuntimeRobotTrackingTests.Packet(i / 2);
            packet.Detection.CameraId = (uint)(i % 2);
            packet.Detection.FrameNumber = (uint)i + 1;
            if (i == 3)
            {
                packet.Detection.TCapture -= 0.005;
            }
            Assert.True(RuntimeVisionReceiverService.ProcessDatagram(packet.ToByteArray(), DateTimeOffset.UtcNow,
                buffer, diagnostics, NullLogger.Instance, remoteEndpoint: "127.0.0.1:10020", recordingSession: session));
            while (store.GetSnapshot().LatestFrame?.FrameNumber != (uint)(i + 1))
            {
                await Task.Delay(1, timeout.Token);
            }
        }
        await host.StopAsync();

        var path = Assert.Single(directory.GetFiles("*.mcap")).FullName;
        var recording = RecordingMcapReader.Read(path);
        var recorded = RecordingMcapSettingsValidator.Read(Assert.Single(recording.EffectiveConfigurations));
        Assert.True(recorded.PublishOnCameraArrival);
        var frames = recording.Results.SelectMany(result => result.Frames).ToArray();
        Assert.Equal(new long[] { 100_000_000, 100_000_000, 116_000_000, 116_000_000 },
            frames.Select(frame => frame.DataTimestampNs));
        Assert.Equal(new uint[] { 1, 2, 3, 4 },
            frames.Select(frame => Assert.Single(frame.SourceDetections).SourceFrameNumber));
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(
            ["--capture", path, "--recalculate", "--expect", "committed-frames==4"], output, error));
        Assert.Equal(string.Empty, error.ToString());
    }

    /// <summary>方式記録の導入前後の旧録画を保存結果のまま再生し、再計算だけを拒否する。</summary>
    /// <param name="explicitMode">旧方式を明記した録画か。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyPlaybackKeepsSavedValuesAndRejectsRecalculation(bool explicitMode)
    {
        var settings = JsonSerializer.SerializeToNode(new TrackerEngineSettings())!.AsObject();
        settings.Remove("PublishOnCameraArrival");
        settings["AreaSelection"] = JsonSerializer.SerializeToNode(new
        {
            Enabled = false, Scope = "all-field", CoordinateSystem = "ssl-field-center", Units = "mm",
        });
        if (explicitMode)
        {
            settings["RobotTrackingMode"] = "Duck";
        }
        else
        {
            settings.Remove("RobotTrackingMode");
        }

        var file = Path.Combine(directory.FullName, "legacy.mcap");
        var at = DateTimeOffset.UnixEpoch.AddDays(20000);
        using (var writer = new RecordingMcapWriter(file, "legacy", at,
            JsonSerializer.SerializeToElement(settings), "initial", recordResults: true))
        {
            writer.WriteRawPacket(RuntimeRobotTrackingTests.Packet(0).ToByteArray(), at, "camera", 0);
            writer.WritePacketContext(new RecordingMcapPacketContext(0, 1, "initial", true, true, null), at);
            writer.WriteResult(new RecordingMcapResult(1, at,
                [new TrackerFrame { FrameNumber = 1, Robots = [new TrackedRobotState { RobotId = 3, XMm = 1234.5 }] }], []));
            writer.Complete(at.AddSeconds(1));
        }

        var recording = RecordingMcapReader.ReadForPlayback(file);
        var config = Assert.Single(recording.EffectiveConfigurations);
        Assert.Equal(RobotTrackingMode.Duck, RecordingMcapSettingsValidator.Read(config).RobotTrackingMode);
        Assert.False(RecordingMcapSettingsValidator.Read(config).PublishOnCameraArrival);
        Assert.Equal(explicitMode, config.Configuration.TryGetProperty("RobotTrackingMode", out _));
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(["--capture", file], output, error));
        Assert.Contains("1234.5", output.ToString());
        Assert.Equal(2, CaptureReplayCommand.Run(["--capture", file, "--recalculate"], output, error));
        Assert.Contains("Duck", error.ToString());
    }

    /// <summary>この検証用に作った録画だけを削除する。</summary>
    public void Dispose() => directory.Delete(recursive: true);
}
