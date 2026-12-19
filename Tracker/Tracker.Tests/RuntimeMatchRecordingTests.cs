using System.Text.Json;
using System.Text.Json.Nodes;
using Duck.Testing.Diagnostics;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.CaptureReplay;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>試合録画の開始・停止時に記録する範囲と、保存結果の再生および入力からの再計算を検証します。</summary>
public sealed class RuntimeMatchRecordingTests
{
    /// <summary>ホストの実行と停止が成功した場合だけ再生可能な録画を確定し、実行中の致命的エラーや停止失敗では未完了ファイルだけを残すことを確認します。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task HostShutdown_OnlyPublishesAfterSuccessfulExecutionAndShutdown(
        bool fatalServiceFailure, bool stopFailure)
    {
        using var directory = new TemporaryDirectory();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var resolved = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions());
        var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(resolved);
                services.AddSingleton<McapHostExecutionFailure>();
                services.AddSingleton<RuntimeMatchRecordingSession>();
                services.AddSingleton(provider => new RuntimeHostOperationLoop(
                    new RuntimeVisionPacketBuffer(), CreateCoordinator(new TrackerEngine(), resolved), resolved,
                    provider.GetRequiredService<RuntimeMatchRecordingSession>()));
                services.AddSingleton<IOptions<RuntimeMatchRecordingOptions>>(
                    Options.Create(new RuntimeMatchRecordingOptions { DirectoryPath = directory.Path }));
                services.AddHostedService<RuntimeMatchRecordingHostedService>();
                services.AddHostedService(provider => new StopTestHost(
                    provider.GetRequiredService<IHostApplicationLifetime>(),
                    provider.GetRequiredService<McapHostExecutionFailure>(),
                    fatalServiceFailure,
                    stopFailure));
            })
            .Build();

        var run = RuntimeMatchRecordingHostRunner.RunAsync(host).WaitAsync(TimeSpan.FromSeconds(10));
        if (stopFailure)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            Assert.Equal("test shutdown failed", error.Message);
        }
        else
        {
            await run;
        }

        if (fatalServiceFailure || stopFailure)
        {
            Assert.Empty(Directory.GetFiles(directory.Path, "*.mcap"));
            var partial = Assert.Single(Directory.GetFiles(directory.Path, "*.mcap.partial"));
            Assert.Throws<InvalidDataException>(() => RecordingMcapReader.ReadForPlayback(partial));
        }
        else
        {
            var completed = Assert.Single(Directory.GetFiles(directory.Path, "*.mcap"));
            var expected = RecordingMcapReader.ReadForPlayback(completed);
            Assert.True(expected.HasRecordedResults);
            var bytesBeforeInterruption = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(completed));
            var partial = completed + ".partial";
            File.Move(completed, partial);
            var interrupted = RecordingMcapWriter.PreserveCompletedPartial(completed);
            var incomplete = completed + ".incomplete";
            Assert.Equal(bytesBeforeInterruption, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(incomplete)));
            Assert.Equal(expected.RawPackets.Count, interrupted.RawPackets.Count);
            Assert.Throws<InvalidDataException>(() => RecordingMcapReader.ReadForPlayback(incomplete));
            Assert.Equal(interrupted.RawPackets.Count, RecordingMcapReader.ValidateIncompleteArchive(incomplete).RawPackets.Count);
            Assert.Empty(Directory.GetFiles(directory.Path, "*.partial"));
        }
    }

    /// <summary>起動時の練習領域を再読込で変えず、コピーした MCAP だけで適用範囲と矩形外の元入力を復元する。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupRegion_SurvivesReloadAndTravelsWithUnfilteredPackets(bool enabled)
    {
        using var copy = new TemporaryDirectory();
        var file = Path.Combine(copy.Path, "match.mcap");
        var packets = new List<byte[]>();
        using (var capture = new TemporaryDirectory())
        {
            File.WriteAllText(Path.Combine(capture.Path, "appsettings.yaml"), """
                version: 1
                instances:
                  - name: tracker
                    kind: duck.runtime
                    settings:
                      Tracker:
                        PublishUdp: false
                        ObservationRegion: { MinXMm: -20, MaxXMm: 20.5, MinYMm: -30, MaxYMm: 30 }
                        Profiles:
                          default:
                            Engine: { ReorderWindowNs: 0, MergeWindowNs: 0 }
                """);
            var json = Path.Combine(capture.Path, "appsettings.json");
            if (!enabled)
            {
                File.WriteAllText(json, """{"Tracker":{"ObservationRegion":null}}""");
            }
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = capture.Path });
            await RuntimeHostYaml.ConfigureAsync(builder, []);
            var config = builder.Configuration;
            config["RuntimeHost:MatchRecording:DirectoryPath"] = capture.Path;
            var clock = new TestTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
            builder.Services.AddSingleton<TimeProvider>(clock).AddRuntimeHost(config);
            using var host = builder.Build();
            var recorder = host.Services.GetServices<IHostedService>().OfType<RuntimeMatchRecordingHostedService>().Single();
            var session = host.Services.GetRequiredService<RuntimeMatchRecordingSession>();
            var loop = host.Services.GetRequiredService<RuntimeHostOperationLoop>();
            var buffer = host.Services.GetRequiredService<RuntimeVisionPacketBuffer>();
            var diagnostics = host.Services.GetRequiredService<RuntimeVisionReceiverDiagnostics>();
            await recorder.StartAsync(CancellationToken.None);

            void Submit(uint number)
            {
                var packet = TrackerContractTestData.CreateDetectionPacket(number, 3,
                    robotsYellow: [TrackerContractTestData.CreateRobot(7, x: 10), TrackerContractTestData.CreateRobot(8, x: 200)],
                    balls: [TrackerContractTestData.CreateBall(x: 200), TrackerContractTestData.CreateBall(x: 10)],
                    captureTimeSeconds: 1 + number * 0.01, sentTimeSeconds: 1 + number * 0.01);
                packets.Add(packet.ToByteArray());
                clock.SetUtcNow(clock.GetUtcNow().AddMilliseconds(10));
                Assert.True(Receive(packet, clock.GetUtcNow(), buffer, diagnostics, session));
                Assert.True(loop.ProcessLatestPacket());
            }

            Submit(1);
            File.WriteAllText(json, """{"Tracker":{"ObservationRegion":{"MaxXMm":400}}}""");
            ((IConfigurationRoot)config).Reload();
            Submit(2);
            File.WriteAllText(json, """{"Tracker":{"ObservationRegion":{},"ErForceNearbyIdRejection":true}}""");
            ((IConfigurationRoot)config).Reload();
            Submit(3);
            await recorder.StopAsync(CancellationToken.None);
            File.Copy(Assert.Single(Directory.GetFiles(capture.Path, "*.mcap")), file);
        }

        Assert.Single(Directory.GetFiles(copy.Path));
        var snapshot = RecordingMcapReader.Read(file);
        Assert.Equal(packets.Count, snapshot.RawPackets.Count);
        for (var i = 0; i < packets.Count; i++)
        {
            Assert.Equal(packets[i], snapshot.RawPackets[i].Payload);
        }
        var settings = RecordingMcapSettingsValidator.ReadAll(snapshot);
        Assert.Equal(2, settings.Count);
        Assert.False(settings[snapshot.EffectiveConfigurations[0].GenerationId].ErForceNearbyIdRejection);
        Assert.True(settings[snapshot.EffectiveConfigurations[1].GenerationId].ErForceNearbyIdRejection);
        var expected = enabled ? new TrackerObservationRegion(-20, 20.5, -30, 30) : null;
        Assert.All(settings.Values, generation => Assert.Equal(expected, generation.ObservationRegion));
        var frames = snapshot.Results.SelectMany(result => result.Frames).ToArray();
        Assert.Equal(3, frames.Length);
        Assert.All(frames, frame =>
        {
            Assert.Equal(enabled ? 1 : 2, frame.Robots.Count);
            if (enabled)
            {
                Assert.Equal(10, Assert.Single(frame.Robots).XMm, precision: 3);
                Assert.Equal(10, Assert.Single(frame.Balls).XMm, precision: 3);
            }
            var source = Assert.Single(frame.SourceDetections);
            Assert.Equal([10f, 200f], source.RobotsYellow.Select(robot => robot.X));
            Assert.Equal([200f, 10f], source.Balls.Select(ball => ball.X));
        });

        var otherArea = JsonNode.Parse(snapshot.EffectiveConfigurations[1].Configuration.GetRawText())!.AsObject();
        otherArea["AreaSelection"] = RecordingMcapSettingsValidator.WriteAreaSelection(
            new TrackerObservationRegion(0, 10, 0, 10)).Deserialize<JsonNode>();
        var changed = snapshot.EffectiveConfigurations[1] with { Configuration = JsonSerializer.SerializeToElement(otherArea) };
        Assert.Throws<InvalidDataException>(() => RecordingMcapSettingsValidator.ReadAll(snapshot with
        {
            EffectiveConfigurations = [snapshot.EffectiveConfigurations[0], changed],
        }));
    }

    /// <summary>矩形の欠落・不正な座標・重複・無効と有効の矛盾は全域扱いにせず拒否する。</summary>
    [Theory]
    [InlineData("")]
    [InlineData(", \"Rectangle\":{\"MaxXMm\":1,\"MinYMm\":0,\"MaxYMm\":1}")]
    [InlineData(", \"Rectangle\":{\"MinXMm\":2,\"MaxXMm\":1,\"MinYMm\":0,\"MaxYMm\":1}")]
    [InlineData(", \"Rectangle\":{\"MinXMm\":0,\"MaxXMm\":1,\"MinYMm\":0,\"MaxYMm\":1,\"maxYMm\":2}")]
    [InlineData(", \"Enabled\":false, \"Rectangle\":{\"MinXMm\":0,\"MaxXMm\":1,\"MinYMm\":0,\"MaxYMm\":1}")]
    public void InvalidRecordedRegion_IsNotTreatedAsAllField(string suffix)
    {
        var settings = JsonNode.Parse(CreateEffectiveConfiguration().GetRawText())!.AsObject();
        settings.Remove("AreaSelection");
        var json = settings.ToJsonString()[..^1] + """
            , "AreaSelection":{"Enabled":true,"Scope":"rectangle","CoordinateSystem":"ssl-field-center","Units":"mm"
            """ + suffix + "}}";
        using var document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => RecordingMcapSettingsValidator.Read(
            new RecordingMcapEffectiveConfiguration("initial", document.RootElement, DateTimeOffset.UnixEpoch)));
    }

    /// <summary>設定変更前に受け取った2件目の入力を変更後の設定で処理し、移動した MCAP でも記録した2世代の設定で再計算できることを確認します。</summary>
    [Fact]
    public async Task Recalculation_UsesLiveReloadAtItsRecordedProcessingBoundary()
    {
        using var capture = new TemporaryDirectory();
        using var replay = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(startedAt);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Tracker:PublishUdp"] = "false",
                ["Tracker:Profiles:default:Engine:PublishOnCameraArrival"] = "false",
                ["Tracker:Profiles:default:Engine:ReorderWindowNs"] = "0",
                ["Tracker:Profiles:default:Engine:MergeWindowNs"] = "0",
                ["RuntimeHost:MatchRecording:DirectoryPath"] = capture.Path,
            }).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(clock)
            .AddSingleton<IConfiguration>(configuration).AddRuntimeHost(configuration);
        using var provider = services.BuildServiceProvider();
        var host = provider.GetServices<IHostedService>().OfType<RuntimeMatchRecordingHostedService>().Single();
        await host.StartAsync(CancellationToken.None);
        var session = provider.GetRequiredService<RuntimeMatchRecordingSession>();
        var buffer = provider.GetRequiredService<RuntimeVisionPacketBuffer>();
        var diagnostics = provider.GetRequiredService<RuntimeVisionReceiverDiagnostics>();
        var loop = provider.GetRequiredService<RuntimeHostOperationLoop>();
        var first = TrackerContractTestData.CreateDetectionPacket(1, 0, captureTimeSeconds: 1, sentTimeSeconds: 1);
        var second = TrackerContractTestData.CreateDetectionPacket(2, 0, captureTimeSeconds: 2, sentTimeSeconds: 2);
        clock.SetUtcNow(startedAt.AddMilliseconds(1));
        Assert.True(Receive(first, clock.GetUtcNow(), buffer, diagnostics, session));
        Assert.True(loop.ProcessLatestPacket());

        clock.SetUtcNow(startedAt.AddMilliseconds(2));
        Assert.True(Receive(second, clock.GetUtcNow(), buffer, diagnostics, session));
        configuration["Tracker:Profiles:default:Engine:ReorderWindowNs"] = "1000000000";
        configuration.Reload();
        clock.SetUtcNow(startedAt.AddMilliseconds(3));
        Assert.True(loop.ProcessLatestPacket());
        await host.StopAsync(CancellationToken.None);

        var file = Path.Combine(replay.Path, "match.mcap");
        File.Move(Assert.Single(Directory.GetFiles(capture.Path, "*.mcap")), file);
        var snapshot = RecordingMcapReader.Read(file);
        Assert.Equal(["runtime-initial", "runtime-2"], snapshot.EffectiveConfigurations.Select(item => item.GenerationId));
        Assert.Equal(1_000_000_000L,
            RecordingMcapSettingsValidator.Read(snapshot.EffectiveConfigurations[1]).ReorderWindowNs);
        Assert.Equal(2L, Assert.Single(snapshot.ControlEvents).EngineUpdateOrder);
        Assert.Equal(["runtime-initial", "runtime-2"], snapshot.PacketContexts.Select(item => item.ConfigurationGenerationId));
        Assert.Equal([1L, 2L, 3L], snapshot.Results.Select(item => item.EngineUpdateOrder));
        Assert.Equal(startedAt.AddMilliseconds(3), snapshot.Results[^1].RecordedAtUtc);

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(
            ["--capture", file, "--recalculate", "--expect", "committed-frames==1"], output, error));
        Assert.Equal(string.Empty, error.ToString());
        Assert.Contains("settingsSource=recording generations=2", output.ToString());
    }

    /// <summary>移動した MCAP だけで保存済みのフレームとキック判定を再生し、ボールの高さの未設定とゼロを区別できることを確認します。</summary>
    [Fact]
    public void NormalPlayback_ReadsSavedFrameAndDecisionFromOnlyTheMovedMcap()
    {
        using var capture = new TemporaryDirectory();
        using var playback = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        recording.Start(capture.Path, RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions()), startedAt);
        var packet = new SSL_WrapperPacket();
        var stamp = recording.WriteRaw(packet.ToByteArray(), startedAt, "camera");
        recording.WriteProcessed(stamp, packet, new TrackerUpdateResult
        {
            CommittedFrames =
            [
                new TrackerFrame
                {
                    FrameNumber = 72,
                    SourceDetections =
                    [
                        new TrackerSourceDetectionFrame
                        {
                            Balls =
                            [
                                new SSL_DetectionBall { Confidence = 1, X = 1, Y = 2, PixelX = 0, PixelY = 0 },
                                new SSL_DetectionBall { Confidence = 1, X = 3, Y = 4, Z = 0, PixelX = 0, PixelY = 0 },
                            ],
                        },
                    ],
                },
            ],
            EmittedEvents = [new TrackerEvent { Kind = TrackerEventKind.KickDetected, FrameNumber = 72 }],
        }, startedAt);
        recording.Complete(startedAt.AddSeconds(1));
        var file = Path.Combine(playback.Path, "match.mcap");
        File.Move(Assert.Single(Directory.GetFiles(capture.Path)), file);

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(["--capture", file], output, error));
        Assert.Equal(string.Empty, error.ToString());
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        using var header = JsonDocument.Parse(lines[0]);
        Assert.Equal("playback", header.RootElement.GetProperty("mode").GetString());
        using var entry = JsonDocument.Parse(Assert.Single(lines.Skip(1)));
        var result = entry.RootElement.GetProperty("result");
        Assert.Equal(1, result.GetProperty("engineUpdateOrder").GetInt64());
        Assert.Equal(startedAt, result.GetProperty("recordedAtUtc").GetDateTimeOffset());
        var frame = result.GetProperty("frames")[0];
        Assert.Equal(72u, frame.GetProperty("frameNumber").GetUInt32());
        var savedBalls = frame.GetProperty("sourceDetections")[0].GetProperty("balls");
        Assert.False(savedBalls[0].GetProperty("hasZ").GetBoolean());
        Assert.True(savedBalls[1].GetProperty("hasZ").GetBoolean());
        Assert.Equal(0, savedBalls[1].GetProperty("z").GetSingle());
        Assert.Equal((int)TrackerEventKind.KickDetected, result.GetProperty("events")[0].GetProperty("kind").GetInt32());
        Assert.Equal(0UL, entry.RootElement.GetProperty("input").GetProperty("sequence").GetUInt64());
    }

    /// <summary>必須の処理結果が欠けている録画は確定を拒否し、完成ファイルを作らないことを確認します。</summary>
    [Fact]
    public void Completion_RejectsMissingRequiredSavedResult()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "incomplete.mcap");
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        using var writer = new RecordingMcapWriter(path, "missing-result", now, CreateEffectiveConfiguration(),
            "runtime-initial", recordResults: true);
        writer.WriteRawPacket(new SSL_WrapperPacket().ToByteArray(), now, "camera", 0);
        writer.WritePacketContext(new RecordingMcapPacketContext(0, 1, "runtime-initial", true, true, null), now);
        Assert.Throws<InvalidDataException>(() => writer.Complete(now.AddSeconds(1)));
        Assert.False(File.Exists(path));
    }

    /// <summary>入力の受信順とエンジンの処理順が逆でも、それぞれの順序を区別して保存することを確認します。</summary>
    [Fact]
    public void Writer_SeparatesReceiveSequenceFromEngineProcessingOrder()
    {
        using var directory = new TemporaryDirectory();
        var recordingPath = Path.Combine(directory.Path, "order.mcap");
        var receivedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var packetFromCameraTwo = TrackerContractTestData.CreateDetectionPacket(frameNumber: 20, cameraId: 2).ToByteArray();
        var packetFromCameraOne = TrackerContractTestData.CreateDetectionPacket(frameNumber: 21, cameraId: 1).ToByteArray();
        using var writer = new RecordingMcapWriter(
            recordingPath,
            "receive-order",
            receivedAt,
            CreateEffectiveConfiguration(),
            "runtime-initial");

        writer.WriteRawPacket(packetFromCameraTwo, receivedAt, "camera-two", sequence: 0);
        writer.WriteRawPacket(packetFromCameraOne, receivedAt, "camera-one", sequence: 1);
        writer.WritePacketContext(new RecordingMcapPacketContext(0, 2, "runtime-initial", true, true, null), receivedAt);
        writer.WritePacketContext(new RecordingMcapPacketContext(1, 1, "runtime-initial", true, true, null), receivedAt);
        writer.Complete(receivedAt.AddSeconds(1));

        var snapshot = RecordingMcapReader.Read(recordingPath);
        Assert.Equal([0UL, 1UL], snapshot.RawPackets.Select(packet => packet.Sequence));
        Assert.Equal([2L, 1L], snapshot.PacketContexts.OrderBy(context => context.PacketSequence)
            .Select(context => context.EngineUpdateOrder));
    }

    /// <summary>遅れて届いた検出を追跡に使わない場合も、適用したフィールド形状の更新とリセットを記録することを確認します。</summary>
    [Fact]
    public void LateDetection_DoesNotDropAppliedGeometryUpdateOrReset()
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var geometryBeforeRecording = TrackerContractTestData.CreateGeometryPacket(fieldLength: 12000, fieldWidth: 9000).Geometry!;
        var geometryAppliedWithLatePacket = TrackerContractTestData.CreateGeometryPacket(fieldLength: 15000, fieldWidth: 11000).Geometry!;
        var packet = TrackerContractTestData.CreateDetectionPacket(frameNumber: 30, cameraId: 0);
        packet.Geometry = geometryAppliedWithLatePacket;
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        recording.Start(directory.Path, RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions()), startedAt, geometryBeforeRecording);
        var stamp = recording.WriteRaw(packet.ToByteArray(), startedAt.AddMilliseconds(1), "camera-zero");

        recording.WriteProcessed(
            stamp,
            packet,
            new TrackerUpdateResult
            {
                Diagnostics = new TrackerEngineDiagnostics { LatePacketDropCount = 1 },
                EmittedEvents = [new TrackerEvent { Kind = TrackerEventKind.GeometryReset }],
            },
            startedAt.AddMilliseconds(1));
        recording.Complete(startedAt.AddSeconds(1));

        var snapshot = RecordingMcapReader.Read(Assert.Single(Directory.GetFiles(directory.Path, "*.mcap")));
        Assert.False(Assert.Single(snapshot.PacketContexts).TrackingEnabled);
        Assert.Equal(["geometry-updated", "geometry-reset"], snapshot.ControlEvents.Select(item => item.EventKind));
        Assert.All(snapshot.ControlEvents, item => Assert.Null(item.PacketSequence));
        Assert.Equal(0UL, snapshot.ControlEvents[0].Payload.GetProperty("sourcePacketSequence").GetUInt64());
        Assert.Equal(Convert.ToBase64String(geometryBeforeRecording.ToByteArray()),
            snapshot.EffectiveConfigurations[0].InitialGeometryBase64);
    }

    /// <summary>録画前に適用済みのフィールド形状を初期情報に含め、その入力は録画中の受信データには数えないことを確認します。</summary>
    [Fact]
    public void Start_CapturesGeometryAlreadyAppliedBeforeRecording()
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var resolvedOptions = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions());
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        var packetBuffer = new RuntimeVisionPacketBuffer();
        var operationLoop = new RuntimeHostOperationLoop(packetBuffer, CreateCoordinator(new TrackerEngine(), resolvedOptions), resolvedOptions, recording);
        var diagnostics = new RuntimeVisionReceiverDiagnostics(new ServiceReceiveDiagnostics());
        var initialGeometry = TrackerContractTestData.CreateGeometryPacket(fieldLength: 12000, fieldWidth: 9000);

        Assert.True(Receive(initialGeometry, startedAt, packetBuffer, diagnostics, recording));
        Assert.True(operationLoop.ProcessLatestPacket());
        Assert.Equal(initialGeometry.Geometry, operationLoop.LastAppliedGeometry);
        recording.Start(directory.Path, resolvedOptions, startedAt.AddMilliseconds(1), operationLoop.LastAppliedGeometry);
        recording.Complete(startedAt.AddSeconds(1));

        var snapshot = RecordingMcapReader.Read(Assert.Single(Directory.GetFiles(directory.Path, "*.mcap")));
        Assert.Equal(Convert.ToBase64String(initialGeometry.Geometry!.ToByteArray()),
            snapshot.EffectiveConfigurations[0].InitialGeometryBase64);
        Assert.Empty(snapshot.RawPackets);
    }

    /// <summary>処理ループが取り出した入力の処理を待って停止し、受信データと追跡が有効な処理情報を一緒に残すことを確認します。</summary>
    [Fact]
    public async Task Stop_WaitsForPacketAlreadyTakenByOperationLoop()
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var resolvedOptions = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions());
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        var blockingEngine = new BlockingEngine();
        var packetBuffer = new RuntimeVisionPacketBuffer();
        var operationLoop = new RuntimeHostOperationLoop(packetBuffer, CreateCoordinator(blockingEngine, resolvedOptions), resolvedOptions, recording);
        var timeProvider = new TestTimeProvider(startedAt);
        var recordingHost = new RuntimeMatchRecordingHostedService(
            Options.Create(new RuntimeMatchRecordingOptions { DirectoryPath = directory.Path }),
            resolvedOptions,
            recording,
            timeProvider,
            operationLoop,
            NullLogger<RuntimeMatchRecordingHostedService>.Instance);
        await recordingHost.StartAsync(CancellationToken.None);
        var diagnostics = new RuntimeVisionReceiverDiagnostics(new ServiceReceiveDiagnostics());
        Assert.True(Receive(TrackerContractTestData.CreateDetectionPacket(frameNumber: 40, cameraId: 0), startedAt,
            packetBuffer, diagnostics, recording));

        var processTask = Task.Run(operationLoop.ProcessLatestPacket);
        await blockingEngine.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopTask = Task.Run(async () =>
        {
            stopStarted.SetResult();
            await recordingHost.StopAsync(CancellationToken.None);
        });
        await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.False(stopTask.IsCompleted);

        blockingEngine.Release.Set();
        Assert.True(await processTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        var snapshot = RecordingMcapReader.Read(Assert.Single(Directory.GetFiles(directory.Path, "*.mcap")));
        Assert.Single(snapshot.RawPackets);
        Assert.True(Assert.Single(snapshot.PacketContexts).TrackingEnabled);
    }

    /// <summary>復号済みの入力に処理結果も処理しなかった理由もない場合、録画の確定と未確定ファイルの検証で同じエラーを返すことを確認します。</summary>
    [Fact]
    public void CompletionAndReader_RejectDecodedInputWithoutProcessingResultOrReason()
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var recordingPath = Path.Combine(directory.Path, "missing-result.mcap");
        using var writer = new RecordingMcapWriter(recordingPath, "missing-result", startedAt,
            CreateEffectiveConfiguration(), "runtime-initial");
        writer.WriteRawPacket(new SSL_WrapperPacket().ToByteArray(), startedAt, "camera-zero", 0);
        writer.WritePacketContext(new RecordingMcapPacketContext(0, null, "runtime-initial", true, false, null), startedAt);

        var completionFailure = Assert.Throws<InvalidDataException>(() => writer.Complete(startedAt.AddSeconds(1)));
        var readFailure = Assert.Throws<InvalidDataException>(() => RecordingMcapReader.ValidateCompletedPartial(recordingPath + ".partial"));
        Assert.Equal("録画 MCAP の packet context が raw・設定世代・処理結果と整合しません。", completionFailure.Message);
        Assert.Equal(completionFailure.Message, readFailure.Message);
        Assert.False(File.Exists(recordingPath));
    }

    /// <summary>適用済みのフィールド形状について更新とリセットの記録が両方欠けている場合は録画の確定を拒否することを確認します。</summary>
    [Fact]
    public void Completion_RejectsAppliedGeometryWhenBothGeometryEventsAreMissing()
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var packet = TrackerContractTestData.CreateGeometryPacket(fieldLength: 12000, fieldWidth: 9000);
        using var writer = new RecordingMcapWriter(Path.Combine(directory.Path, "missing-geometry-events.mcap"),
            "missing-geometry-events", startedAt, CreateEffectiveConfiguration(), "runtime-initial");
        writer.WriteRawPacket(packet.ToByteArray(), startedAt, "camera-zero", 0);
        writer.WritePacketContext(new RecordingMcapPacketContext(0, 1, "runtime-initial", true, true, null), startedAt);

        var error = Assert.Throws<InvalidDataException>(() => writer.Complete(startedAt.AddSeconds(1)));

        Assert.Contains("geometry update", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(directory.Path, "missing-geometry-events.mcap")));
    }

    /// <summary>録画開始前から処理待ちの形状情報は先に適用して初期情報に含め、録画開始後の受信データとして扱わないことを確認します。</summary>
    [Fact]
    public async Task Start_DrainsPreexistingPacketBeforeOpeningRecordingBoundary()
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var resolvedOptions = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions());
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        var buffer = new RuntimeVisionPacketBuffer();
        var operationLoop = new RuntimeHostOperationLoop(buffer, CreateCoordinator(new TrackerEngine(), resolvedOptions), resolvedOptions, recording);
        var diagnostics = new RuntimeVisionReceiverDiagnostics(new ServiceReceiveDiagnostics());
        var preexistingGeometry = TrackerContractTestData.CreateGeometryPacket(fieldLength: 12000, fieldWidth: 9000);
        Assert.True(Receive(preexistingGeometry, startedAt, buffer, diagnostics, recording));
        var host = new RuntimeMatchRecordingHostedService(
            Options.Create(new RuntimeMatchRecordingOptions { DirectoryPath = directory.Path }), resolvedOptions, recording,
            new TestTimeProvider(startedAt.AddSeconds(1)), operationLoop, NullLogger<RuntimeMatchRecordingHostedService>.Instance);

        await host.StartAsync(CancellationToken.None);
        await host.StopAsync(CancellationToken.None);

        var snapshot = RecordingMcapReader.Read(Assert.Single(Directory.GetFiles(directory.Path, "*.mcap")));
        Assert.Empty(snapshot.RawPackets);
        Assert.Equal(Convert.ToBase64String(preexistingGeometry.Geometry!.ToByteArray()),
            snapshot.EffectiveConfigurations[0].InitialGeometryBase64);
    }

    /// <summary>受信データの記録とバッファーへの格納の間で停止を要求しても、処理情報が揃うまで待って録画を確定することを確認します。</summary>
    [Fact]
    public async Task Stop_WaitsForRawAdmissionAndBufferStoreToShareBoundary()
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var resolvedOptions = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions());
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        var buffer = new RuntimeVisionPacketBuffer();
        var operationLoop = new RuntimeHostOperationLoop(buffer, CreateCoordinator(new RecordingEngine(), resolvedOptions), resolvedOptions, recording);
        var timeProvider = new TestTimeProvider(startedAt);
        var host = new RuntimeMatchRecordingHostedService(
            Options.Create(new RuntimeMatchRecordingOptions { DirectoryPath = directory.Path }), resolvedOptions, recording,
            timeProvider, operationLoop, NullLogger<RuntimeMatchRecordingHostedService>.Instance);
        await host.StartAsync(CancellationToken.None);
        var packet = TrackerContractTestData.CreateDetectionPacket(frameNumber: 80, cameraId: 0);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var admissionTask = Task.Run(() => recording.RunAtAdmissionBoundary(() =>
        {
            var stamp = recording.WriteRaw(packet.ToByteArray(), startedAt.AddMilliseconds(1100), "camera-zero");
            admitted.SetResult();
            finishAdmission.Task.GetAwaiter().GetResult();
            buffer.StorePacket(packet, startedAt.AddMilliseconds(1100), stamp);
        }));
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopTask = Task.Run(() => host.StopAsync(CancellationToken.None));
        await Task.Delay(50);
        Assert.False(stopTask.IsCompleted);
        timeProvider.SetUtcNow(startedAt.AddSeconds(2));
        finishAdmission.SetResult();
        await admissionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        var snapshot = RecordingMcapReader.Read(Assert.Single(Directory.GetFiles(directory.Path, "*.mcap")));
        Assert.Single(snapshot.RawPackets);
        Assert.True(Assert.Single(snapshot.PacketContexts).TrackingEnabled);
    }

    /// <summary>再計算でプロファイル切り替えを両方の出力方式で反映し、切り替え後の旧設定世代への参照は拒否することを確認します。</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public void Replay_AppliesProfileSwitchAndRejectsOldGenerationReference(bool publishOnArrival, int expectedFrames)
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var fastConfiguration = CreateConfiguration("fast", publishOnArrival);
        using var writer = new RecordingMcapWriter(Path.Combine(directory.Path, "profile-switch.mcap"), "profile-switch",
            startedAt, CreateConfiguration("default", publishOnArrival), "runtime-initial");
        writer.WriteEffectiveConfiguration("runtime-fast", fastConfiguration, startedAt.AddMilliseconds(1));
        var first = TrackerContractTestData.CreateDetectionPacket(frameNumber: 90, cameraId: 0,
            balls: [TrackerContractTestData.CreateBall(x: 100)], captureTimeSeconds: 1.0);
        var second = TrackerContractTestData.CreateDetectionPacket(frameNumber: 91, cameraId: 0,
            balls: [TrackerContractTestData.CreateBall(x: 200)], captureTimeSeconds: 2.0);
        var third = TrackerContractTestData.CreateDetectionPacket(frameNumber: 92, cameraId: 0,
            balls: [TrackerContractTestData.CreateBall(x: 300)], captureTimeSeconds: 3.0);
        writer.WriteRawPacket(first.ToByteArray(), startedAt.AddMilliseconds(10), "camera-zero", 0);
        writer.WritePacketContext(new RecordingMcapPacketContext(0, 1, "runtime-initial", true, true, null), startedAt.AddMilliseconds(10));
        writer.WriteControlEvent(new RecordingMcapControlEvent(2, "profile-switch-applied", null, "runtime-fast",
            JsonSerializer.SerializeToElement(new { profileName = "fast" })), startedAt.AddMilliseconds(11));
        writer.WriteRawPacket(second.ToByteArray(), startedAt.AddMilliseconds(12), "camera-zero", 1);
        writer.WritePacketContext(new RecordingMcapPacketContext(1, 3, "runtime-fast", true, true, null), startedAt.AddMilliseconds(12));
        writer.WriteRawPacket(third.ToByteArray(), startedAt.AddMilliseconds(500), "camera-zero", 2);
        writer.WritePacketContext(new RecordingMcapPacketContext(2, 4, "runtime-fast", true, true, null), startedAt.AddMilliseconds(500));
        writer.Complete(startedAt.AddSeconds(1));
        var snapshot = RecordingMcapReader.Read(Path.Combine(directory.Path, "profile-switch.mcap"));

        Assert.Equal(expectedFrames, CaptureReplayRunner.Run(snapshot, [], 10, 16).CommittedFrameCount);

        var oldGenerationReference = snapshot with
        {
            PacketContexts = snapshot.PacketContexts.Select(context => context.PacketSequence == 1
                ? context with { ConfigurationGenerationId = "runtime-initial" }
                : context).ToArray(),
        };
        Assert.Throws<InvalidDataException>(() => CaptureReplayRunner.Run(oldGenerationReference, [], 10, 16));
    }

    /// <summary>トラッカーが無効なら試合録画を開始せず、ファイルを作らないことを確認します。</summary>
    [Fact]
    public async Task DisabledTracker_DoesNotStartMatchRecording()
    {
        using var directory = new TemporaryDirectory();
        var resolvedOptions = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions { Enabled = false });
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        var coordinator = new TrackerCoordinator(
            new TrackerEngine(),
            new TrackerPacketGenerator("runtime-source", "runtime-uuid"),
            resolvedOptions,
            new TrackedSnapshotStore(),
            new RecordingPublisher(),
            []);
        var operationLoop = new RuntimeHostOperationLoop(new RuntimeVisionPacketBuffer(), coordinator, resolvedOptions, recording);
        var recordingHost = new RuntimeMatchRecordingHostedService(
            Options.Create(new RuntimeMatchRecordingOptions { DirectoryPath = directory.Path }),
            resolvedOptions,
            recording,
            new TestTimeProvider(DateTimeOffset.UtcNow),
            operationLoop,
            NullLogger<RuntimeMatchRecordingHostedService>.Instance);

        await recordingHost.StartAsync(CancellationToken.None);
        await recordingHost.StopAsync(CancellationToken.None);

        Assert.False(recording.IsRecording);
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    /// <summary>撮影時刻の同値・不明時は後着優先とし、番号が巻き戻っても撮影時刻を優先する。</summary>
    [Theory]
    [InlineData(2, 2)]
    [InlineData(2, 0)]
    [InlineData(2, -1)]
    [InlineData(2, double.NaN)]
    [InlineData(double.PositiveInfinity, 1)]
    [InlineData(1, 2)]
    public void SameCamera_KeepsLaterArrivalUnlessCaptureIsKnownOlder(double firstTime, double secondTime)
    {
        var buffer = new RuntimeVisionPacketBuffer();
        var first = TrackerContractTestData.CreateDetectionPacket(uint.MaxValue, captureTimeSeconds: firstTime);
        var second = TrackerContractTestData.CreateDetectionPacket(0, captureTimeSeconds: secondTime);
        buffer.StorePacket(first, DateTimeOffset.UnixEpoch);
        buffer.StorePacket(second, DateTimeOffset.UnixEpoch.AddMilliseconds(1));

        Assert.True(buffer.TryTakeLatestBatch(out var batch));
        Assert.Equal(second, Assert.Single(batch).Packet);
    }

    /// <summary>古い撮影にだけ含まれる形状を失う場合は従来通り後着を丸ごと採用する。</summary>
    [Theory]
    [InlineData(12000, null, false)]
    [InlineData(12000, 12000, false)]
    [InlineData(null, 12000, true)]
    [InlineData(12000, 15000, true)]
    public void SameCamera_PreservesDistinctLateGeometry(int? firstLength, int? lateLength, bool keepLate)
    {
        var buffer = new RuntimeVisionPacketBuffer();
        var first = TrackerContractTestData.CreateDetectionPacket(0, captureTimeSeconds: 2);
        var late = TrackerContractTestData.CreateDetectionPacket(uint.MaxValue, captureTimeSeconds: 1);
        if (firstLength is int length)
        {
            first.Geometry = TrackerContractTestData.CreateGeometryPacket(length).Geometry;
        }
        if (lateLength is int otherLength)
        {
            late.Geometry = TrackerContractTestData.CreateGeometryPacket(otherLength).Geometry;
        }

        buffer.StorePacket(first, DateTimeOffset.UnixEpoch);
        buffer.StorePacket(late, DateTimeOffset.UnixEpoch.AddMilliseconds(1));

        Assert.True(buffer.TryTakeLatestBatch(out var batch));
        Assert.Equal(keepLate ? late : first, Assert.Single(batch).Packet);
    }

    /// <summary>順着・逆着の両方で生記録を到着順に保ち、新しい撮影だけを追跡・再生する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameCameraPackets_RecordBothButOnlyLatestIsTracked_AndMoveAsOneMcap(bool reversed)
    {
        using var directory = new TemporaryDirectory();
        var captureDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "recording")).FullName;
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var defaults = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions());
        var resolvedOptions = new TrackerRuntimeResolvedOptions
        {
            Enabled = defaults.Enabled,
            EngineSettings = new TrackerEngineSettings
            {
                ProfileName = defaults.EngineSettings.ProfileName,
                ObservationRegion = new TrackerObservationRegion(-20, 20, -20, 20),
            },
            PublisherOptions = defaults.PublisherOptions,
        };
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);

        var engine = new RecordingEngine();
        var coordinator = new TrackerCoordinator(
            engine,
            new TrackerPacketGenerator("runtime-source", "runtime-uuid"),
            resolvedOptions,
            new TrackedSnapshotStore(),
            new RecordingPublisher(),
            []);
        var packetBuffer = new RuntimeVisionPacketBuffer();
        var operationLoop = new RuntimeHostOperationLoop(packetBuffer, coordinator, resolvedOptions, recording);
        var timeProvider = new TestTimeProvider(startedAt);
        var recordingHost = new RuntimeMatchRecordingHostedService(
            Options.Create(new RuntimeMatchRecordingOptions { DirectoryPath = captureDirectory }),
            resolvedOptions,
            recording,
            timeProvider,
            operationLoop,
            NullLogger<RuntimeMatchRecordingHostedService>.Instance);
        await recordingHost.StartAsync(CancellationToken.None);
        var diagnostics = new RuntimeVisionReceiverDiagnostics(new ServiceReceiveDiagnostics());
        var older = TrackerContractTestData.CreateDetectionPacket(10, 2, captureTimeSeconds: 0.99);
        var latest = TrackerContractTestData.CreateDetectionPacket(11, 2, captureTimeSeconds: 1);
        var (first, second) = reversed ? (latest, older) : (older, latest);
        var firstAt = startedAt.AddMilliseconds(1);
        var secondAt = startedAt.AddMilliseconds(2);

        Assert.True(Receive(first, firstAt, packetBuffer, diagnostics, recording));
        Assert.True(Receive(second, secondAt, packetBuffer, diagnostics, recording));
        Assert.True(operationLoop.ProcessLatestPacket());
        timeProvider.SetUtcNow(startedAt.AddSeconds(1));
        await recordingHost.StopAsync(CancellationToken.None);

        var completedPath = Assert.Single(Directory.GetFiles(captureDirectory, "*.mcap"));
        var movedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "moved")).FullName;
        var movedPath = Path.Combine(movedDirectory, Path.GetFileName(completedPath));
        File.Move(completedPath, movedPath);
        Assert.Empty(Directory.GetFiles(captureDirectory));
        Assert.Single(Directory.GetFiles(movedDirectory));

        var recordingSnapshot = RecordingMcapReader.Read(movedPath);
        Assert.Equal([0UL, 1UL], recordingSnapshot.RawPackets.Select(packet => packet.Sequence));
        Assert.Equal(first.ToByteArray(), recordingSnapshot.RawPackets[0].Payload);
        Assert.Equal(second.ToByteArray(), recordingSnapshot.RawPackets[1].Payload);
        var contexts = recordingSnapshot.PacketContexts.ToDictionary(context => context.PacketSequence);
        var skipped = contexts[reversed ? 1UL : 0UL];
        Assert.False(skipped.TrackingEnabled);
        Assert.Equal("superseded-before-operation-loop", skipped.Reason);
        Assert.True(contexts[reversed ? 0UL : 1UL].TrackingEnabled);
        Assert.Equal(latest.ToByteArray(), Assert.Single(engine.Packets).ToByteArray());
        RecordingMcapReplayContractValidator.Validate(recordingSnapshot);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(
            ["--capture", movedPath, "--recalculate", "--expect", "packets==1"], stdout, stderr));
        Assert.Empty(stderr.ToString());

        var effectiveConfiguration = Assert.Single(recordingSnapshot.EffectiveConfigurations).Configuration;
        Assert.False(effectiveConfiguration.TryGetProperty("ObservationRegion", out _));
        var areaSelection = effectiveConfiguration.GetProperty("AreaSelection");
        Assert.True(areaSelection.GetProperty("Enabled").GetBoolean());
        Assert.Equal("rectangle", areaSelection.GetProperty("Scope").GetString());
        Assert.Equal(resolvedOptions.EngineSettings.ObservationRegion,
            RecordingMcapSettingsValidator.Read(recordingSnapshot.EffectiveConfigurations[0]).ObservationRegion);
        Assert.Equal("ssl-field-center", areaSelection.GetProperty("CoordinateSystem").GetString());
        Assert.Equal("mm", areaSelection.GetProperty("Units").GetString());

        var configurationWithoutAreaState = JsonNode.Parse(effectiveConfiguration.GetRawText())!.AsObject();
        configurationWithoutAreaState.Remove("AreaSelection");
        using var invalidConfigurationDocument = JsonDocument.Parse(configurationWithoutAreaState.ToJsonString());
        Assert.Throws<InvalidDataException>(() => RecordingMcapSettingsValidator.Read(
            recordingSnapshot.EffectiveConfigurations[0] with
            {
                Configuration = invalidConfigurationDocument.RootElement.Clone(),
            }));
    }

    /// <summary>同じ形状の逆着ペアに別形状が挟まる場合、従来の適用順と録画の採否を保つ。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameCamera_InterleavedGeometryKeepsArrivalOrder(bool otherCamera)
    {
        using var directory = new TemporaryDirectory();
        var start = DateTimeOffset.UnixEpoch.AddDays(1);
        var options = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions());
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        recording.Start(directory.Path, options, start);
        var buffer = new RuntimeVisionPacketBuffer();
        var loop = new RuntimeHostOperationLoop(buffer, CreateCoordinator(new TrackerEngine(), options), options, recording);
        var diagnostics = new RuntimeVisionReceiverDiagnostics(new ServiceReceiveDiagnostics());
        var first = TrackerContractTestData.CreateDetectionPacket(11, 2, captureTimeSeconds: 1);
        first.Geometry = TrackerContractTestData.CreateGeometryPacket(12000).Geometry;
        var middle = TrackerContractTestData.CreateGeometryPacket(15000);
        if (otherCamera)
        {
            middle.Detection = TrackerContractTestData.CreateDetectionPacket(11, 3).Detection;
        }

        var late = TrackerContractTestData.CreateDetectionPacket(10, 2, captureTimeSeconds: 0.99);
        late.Geometry = first.Geometry.Clone();
        Assert.True(Receive(first, start.AddMilliseconds(1), buffer, diagnostics, recording));
        Assert.True(Receive(middle, start.AddMilliseconds(2), buffer, diagnostics, recording));
        Assert.True(Receive(late, start.AddMilliseconds(3), buffer, diagnostics, recording));
        Assert.True(loop.ProcessLatestPacket());
        recording.Complete(start.AddSeconds(1));

        var snapshot = RecordingMcapReader.Read(Assert.Single(Directory.GetFiles(directory.Path, "*.mcap")));
        Assert.Equal([15000, 12000], snapshot.ControlEvents
            .Where(item => item.EventKind == "geometry-updated")
            .Select(item => SSL_GeometryData.Parser.ParseFrom(
                Convert.FromBase64String(item.Payload.GetProperty("protobufBase64").GetString()!)).Field.FieldLength));
        Assert.Equal(first.ToByteArray(), snapshot.RawPackets[0].Payload);
        Assert.Equal(middle.ToByteArray(), snapshot.RawPackets[1].Payload);
        Assert.Equal(late.ToByteArray(), snapshot.RawPackets[2].Payload);
        var contexts = snapshot.PacketContexts.ToDictionary(context => context.PacketSequence);
        Assert.False(contexts[0].TrackingEnabled);
        Assert.Equal("superseded-before-operation-loop", contexts[0].Reason);
        Assert.True(contexts[1].TrackingEnabled);
        // 別カメラの検出がある場合、Core は形状リセット後に古い検出だけを遅延破棄する。
        Assert.Equal(!otherCamera, contexts[2].TrackingEnabled);
        Assert.Equal(otherCamera ? "tracker-late-input-dropped" : null, contexts[2].Reason);
        RecordingMcapReplayContractValidator.Validate(snapshot);
        Assert.Equal(otherCamera ? 1 : 2, CaptureReplayRunner.Run(snapshot, [], 10, 16).PacketCount);
    }

    /// <summary>同じ処理周期の空パケットで置き換えられた形状も受信記録には残すが、再計算で適用する形状には含めないことを確認します。</summary>
    [Fact]
    public void SameTickGeometryThenEmptyPacket_RetainsRawButDoesNotApplyReplacedGeometry()
    {
        using var directory = new TemporaryDirectory();
        var startedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var resolvedOptions = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions());
        using var recording = new RuntimeMatchRecordingSession(NullLogger<RuntimeMatchRecordingSession>.Instance);
        recording.Start(directory.Path, resolvedOptions, startedAt);

        var coordinator = new TrackerCoordinator(
            new TrackerEngine(),
            new TrackerPacketGenerator("runtime-source", "runtime-uuid"),
            resolvedOptions,
            new TrackedSnapshotStore(),
            new RecordingPublisher(),
            []);
        var packetBuffer = new RuntimeVisionPacketBuffer();
        var operationLoop = new RuntimeHostOperationLoop(packetBuffer, coordinator, resolvedOptions, recording);
        var diagnostics = new RuntimeVisionReceiverDiagnostics(new ServiceReceiveDiagnostics());
        var geometryA = TrackerContractTestData.CreateGeometryPacket(fieldLength: 12000, fieldWidth: 9000);
        var geometryB = TrackerContractTestData.CreateGeometryPacket(fieldLength: 15000, fieldWidth: 11000);
        var geometryC = TrackerContractTestData.CreateGeometryPacket(fieldLength: 13000, fieldWidth: 10000);

        Assert.True(Receive(geometryA, startedAt.AddMilliseconds(1), packetBuffer, diagnostics, recording));
        Assert.True(operationLoop.ProcessLatestPacket());
        Assert.True(Receive(geometryB, startedAt.AddMilliseconds(2), packetBuffer, diagnostics, recording));
        Assert.True(Receive(new SSL_WrapperPacket(), startedAt.AddMilliseconds(3), packetBuffer, diagnostics, recording));
        Assert.True(operationLoop.ProcessLatestPacket());
        Assert.True(Receive(geometryC, startedAt.AddMilliseconds(4), packetBuffer, diagnostics, recording));
        Assert.True(operationLoop.ProcessLatestPacket());
        recording.Complete(startedAt.AddSeconds(1));

        var path = Assert.Single(Directory.GetFiles(directory.Path, "*.mcap"));
        var movedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "moved")).FullName;
        var movedPath = Path.Combine(movedDirectory, Path.GetFileName(path));
        File.Move(path, movedPath);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.mcap"));
        var snapshot = RecordingMcapReader.Read(movedPath);
        RecordingMcapReplayContractValidator.Validate(snapshot);
        var rawGeometryLengths = snapshot.RawPackets
            .Select(packet => SSL_WrapperPacket.Parser.ParseFrom(packet.Payload).Geometry?.Field?.FieldLength)
            .ToArray();
        Assert.Equal([12000, 15000, null, 13000], rawGeometryLengths);
        var contextsBySequence = snapshot.PacketContexts.ToDictionary(context => context.PacketSequence);
        Assert.True(contextsBySequence[0].TrackingEnabled);
        Assert.False(contextsBySequence[1].TrackingEnabled);
        Assert.Equal("superseded-before-operation-loop", contextsBySequence[1].Reason);
        Assert.True(contextsBySequence[2].TrackingEnabled);
        Assert.True(contextsBySequence[3].TrackingEnabled);
        Assert.Equal([1L, 3L], snapshot.ControlEvents
            .Where(item => item.EventKind == "geometry-updated")
            .Select(item => item.EngineUpdateOrder));
        Assert.Equal([3L], snapshot.ControlEvents
            .Where(item => item.EventKind == "geometry-reset")
            .Select(item => item.EngineUpdateOrder));
        Assert.Equal([12000, 13000], snapshot.ControlEvents
            .Where(item => item.EventKind == "geometry-updated")
            .Select(item => SSL_GeometryData.Parser.ParseFrom(
                Convert.FromBase64String(item.Payload.GetProperty("protobufBase64").GetString()!)).Field.FieldLength));

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = CaptureReplayCommand.Run(
            ["--capture", movedPath, "--recalculate", "--expect", "packets==3"],
            stdout,
            stderr);
        Assert.Equal(0, exitCode);
        Assert.Empty(stderr.ToString());
        Assert.Contains("settingsSource=recording generations=1", stdout.ToString());
        Assert.Contains("profile=default", stdout.ToString());
        Assert.Contains("packets=3 detections=0 geometries=2", stdout.ToString());
        Assert.Contains("expect packets==3: actual=3 result=ok", stdout.ToString());

        var missingAreaState = JsonNode.Parse(snapshot.EffectiveConfigurations[0].Configuration.GetRawText())!.AsObject();
        missingAreaState.Remove("AreaSelection");
        using var missingAreaDocument = JsonDocument.Parse(missingAreaState.ToJsonString());
        var missingSettings = snapshot with
        {
            EffectiveConfigurations =
            [
                snapshot.EffectiveConfigurations[0] with
                {
                    Configuration = missingAreaDocument.RootElement.Clone(),
                },
            ],
        };
        var settingsFailure = Assert.Throws<InvalidDataException>(() => CaptureReplayRunner.Run(
            missingSettings,
            [],
            maxDetails: 40,
            maxDetailRobots: 16));
        Assert.Equal("Recording MCAP effective tracker settings are missing required field 'AreaSelection'.", settingsFailure.Message);

        var missingGeometryEvents = snapshot with
        {
            ControlEvents = snapshot.ControlEvents.Where(item =>
                !(item.EngineUpdateOrder == 3 && item.EventKind is "geometry-updated" or "geometry-reset")).ToArray(),
        };
        var geometryFailure = Assert.Throws<InvalidDataException>(() => CaptureReplayRunner.Run(
            missingGeometryEvents,
            [],
            maxDetails: 40,
            maxDetailRobots: 16));
        Assert.Equal("Recording MCAP is missing geometry update for raw sequence 3.", geometryFailure.Message);
    }

    private static bool Receive(
        SSL_WrapperPacket packet,
        DateTimeOffset receivedAt,
        RuntimeVisionPacketBuffer packetBuffer,
        RuntimeVisionReceiverDiagnostics diagnostics,
        RuntimeMatchRecordingSession recording) =>
        RuntimeVisionReceiverService.ProcessDatagram(
            packet.ToByteArray(),
            receivedAt,
            packetBuffer,
            diagnostics,
            NullLogger.Instance,
            remoteEndpoint: "127.0.0.1:10020",
            recordingSession: recording);

    private static TrackerCoordinator CreateCoordinator(ITrackerEngine engine, TrackerRuntimeResolvedOptions resolvedOptions) =>
        new(
            engine,
            new TrackerPacketGenerator("runtime-source", "runtime-uuid"),
            resolvedOptions,
            new TrackedSnapshotStore(),
            new RecordingPublisher(),
            []);

    private static JsonElement CreateEffectiveConfiguration()
    {
        var settings = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions()).EngineSettings;
        var configuration = JsonNode.Parse(JsonSerializer.Serialize(settings))!.AsObject();
        configuration["AreaSelection"] = new JsonObject
        {
            ["Enabled"] = false,
            ["Scope"] = "all-field",
            ["CoordinateSystem"] = "ssl-field-center",
            ["Units"] = "mm",
        };
        using var document = JsonDocument.Parse(configuration.ToJsonString());
        return document.RootElement.Clone();
    }

    private static JsonElement CreateConfiguration(string profileName, bool publishOnArrival)
    {
        var settings = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions()).EngineSettings;
        var configuration = JsonNode.Parse(JsonSerializer.Serialize(settings))!.AsObject();
        configuration["ProfileName"] = profileName;
        configuration["PublishOnCameraArrival"] = publishOnArrival;
        configuration["AreaSelection"] = new JsonObject
        {
            ["Enabled"] = false,
            ["Scope"] = "all-field",
            ["CoordinateSystem"] = "ssl-field-center",
            ["Units"] = "mm",
        };
        using var document = JsonDocument.Parse(configuration.ToJsonString());
        return document.RootElement.Clone();
    }

    private sealed class RecordingEngine : ITrackerEngine
    {
        public List<SSL_WrapperPacket> Packets { get; } = [];

        public TrackerUpdateResult Update(
            SSL_WrapperPacket? packet,
            TrackerEngineSettings settings,
            TrackerProfileSwitchRequest? profileSwitchRequest = null)
        {
            if (packet is not null)
            {
                Packets.Add(packet.Clone());
            }

            return new TrackerUpdateResult();
        }
    }

    private sealed class BlockingEngine : ITrackerEngine
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new(false);

        public TrackerUpdateResult Update(
            SSL_WrapperPacket? packet,
            TrackerEngineSettings settings,
            TrackerProfileSwitchRequest? profileSwitchRequest = null)
        {
            Entered.SetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Test engine was not released before its deadline.");
            }

            return new TrackerUpdateResult();
        }
    }

    private sealed class RecordingPublisher : ITrackerPacketPublisher
    {
        public void ApplyConfiguration(TrackerPublisherOptions options)
        {
        }

        public void Publish(TrackerWrapperPacket packet)
        {
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"runtime-match-recording-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    private sealed class StopTestHost(
        IHostApplicationLifetime lifetime, McapHostExecutionFailure status,
        bool fatalServiceFailure, bool stopFailure) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (fatalServiceFailure)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => status.RunServiceAsync(
                    _ => throw new InvalidOperationException("test service failed"), cancellationToken));
            }

            lifetime.StopApplication();
        }

        public Task StopAsync(CancellationToken cancellationToken) =>
            stopFailure ? Task.FromException(new InvalidOperationException("test shutdown failed")) : Task.CompletedTask;
    }

    private sealed class TestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset currentUtcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => currentUtcNow;

        public void SetUtcNow(DateTimeOffset value) => currentUtcNow = value;
    }
}
