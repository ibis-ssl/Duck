using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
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

    /// <summary>切替なしなら本家の急停止軌跡、Duck 指定なら従来の軌跡を記録し、球は同じ結果に保つ。</summary>
    /// <param name="mode">検証する実効方式。ErForce のときは起動引数で方式を指定しない。</param>
    [Theory]
    [InlineData(RobotTrackingMode.ErForce)]
    [InlineData(RobotTrackingMode.Duck)]
    public async Task HostUsesSelectedModeForProcessingAndRecording(RobotTrackingMode mode)
    {
        var args = new List<string>
        {
            "--VisionReceiver:Enabled=false", "--Tracker:Receive:Enabled=false", "--Tracker:PublishUdp=false",
            "--RuntimeHost:OperationLoopIntervalMilliseconds=600000",
            "--Tracker:Profiles:sim:Engine:ReorderWindowNs=0", "--Tracker:Profiles:sim:Engine:MergeWindowNs=0",
            $"--RuntimeHost:MatchRecording:DirectoryPath={directory.FullName}",
        };
        if (mode == RobotTrackingMode.Duck)
        {
            args.Add("--Tracker:RobotTrackingMode=Duck");
        }
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = directory.FullName, EnvironmentName = "Testing", Args = [.. args],
        });
        await RuntimeHostYaml.ConfigureAsync(builder, [.. args]);
        builder.Services.AddRuntimeHost(builder.Configuration);
        using var host = builder.Build();
        await host.StartAsync();
        var session = host.Services.GetRequiredService<RuntimeMatchRecordingSession>();
        var buffer = host.Services.GetRequiredService<RuntimeVisionPacketBuffer>();
        var diagnostics = host.Services.GetRequiredService<RuntimeVisionReceiverDiagnostics>();
        var loop = host.Services.GetRequiredService<RuntimeHostOperationLoop>();
        var store = host.Services.GetRequiredService<TrackedSnapshotStore>();
        var settings = loop.AppliedOptions.EngineSettings;
        Assert.Equal(mode, settings.RobotTrackingMode);
        var legacy = new TrackerEngine();
        var legacySettings = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions
        {
            ActiveProfileName = "sim", RobotTrackingMode = "Duck",
            Profiles = builder.Configuration.GetSection("Tracker").Get<RuntimeTrackerOptions>()!.Profiles,
        }).EngineSettings;
        var reference = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "RobotComparison", "expected.tsv"))
            .Select(line => line.Split('\t')).Where(row => row[0] == "brake" && row[7] == "out").ToArray();
        Assert.Equal(12, reference.Length);
        for (var i = 0; i < reference.Length; i++)
        {
            var packet = RuntimeRobotTrackingTests.Packet(i);
            Assert.True(RuntimeVisionReceiverService.ProcessDatagram(packet.ToByteArray(), DateTimeOffset.UtcNow,
                buffer, diagnostics, NullLogger.Instance, remoteEndpoint: "127.0.0.1:10020", recordingSession: session));
            Assert.True(loop.ProcessLatestPacket());
            var frame = Assert.IsType<TrackerFrame>(store.GetSnapshot().LatestFrame);
            var old = Assert.Single(legacy.Update(packet, legacySettings).CommittedFrames);
            Assert.Single(frame.Balls);
            Assert.Equal(JsonSerializer.Serialize(old.Balls), JsonSerializer.Serialize(frame.Balls));

            var robot = Assert.Single(frame.Robots);
            if (mode == RobotTrackingMode.ErForce)
            {
                double Expected(int column) => double.Parse(reference[i][column], CultureInfo.InvariantCulture);
                Assert.InRange(Math.Abs(Expected(8) - robot.XMm), 0, 0.001);
                Assert.InRange(Math.Abs(Expected(9) - robot.YMm), 0, 0.001);
                Assert.InRange(Math.Abs(Expected(10) - robot.VXMmPerS), 0, 0.01);
                Assert.InRange(Math.Abs(Expected(11) - robot.VYMmPerS), 0, 0.01);
            }
            else
            {
                Assert.Equal(JsonSerializer.Serialize(old.Robots), JsonSerializer.Serialize(frame.Robots));
            }
        }
        await host.StopAsync();

        var file = Assert.Single(directory.GetFiles("*.mcap")).FullName;
        var recording = RecordingMcapReader.Read(file);
        Assert.Equal(reference.Length, recording.Results.Count);
        Assert.Equal(mode, RecordingMcapSettingsValidator.Read(Assert.Single(recording.EffectiveConfigurations)).RobotTrackingMode);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(
            ["--capture", file, "--recalculate", "--expect", "committed-frames==12"], output, error));
        Assert.Equal(string.Empty, error.ToString());
    }

    /// <summary>この検証用に作った録画だけを削除する。</summary>
    public void Dispose() => directory.Delete(recursive: true);
}
