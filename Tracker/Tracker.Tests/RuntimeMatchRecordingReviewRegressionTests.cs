using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duck.Testing.Diagnostics;
using Fizzy.McapSharp;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracker.CaptureReplay;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;
using Tracker.RuntimeHost;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>
/// Duck #177: independent normal-review reproductions from candidate 6159543.
/// These are regression expectations, intentionally red on that exact candidate.
/// </summary>
public sealed class RuntimeMatchRecordingReviewRegressionTests
{
    private static readonly DateTimeOffset StartTime = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    // NR-177-02: reproduce the actual late detection + applied geometry, and remove
    // both control records at the third engine update, retaining the original raw/context.
    /// <summary>遅れて届いた入力に対応する形状の更新とリセットがどちらも欠けた場合は録画を確定せず、完成ファイルを作らないことを確認します。</summary>
    [Fact]
    public async Task NR17702_CompletionRejectsLateGeometryWithBothEventsOmitted()
    {
        using var fixture = new RuntimeFixture();
        var original = await CaptureActualLateGeometry(fixture);
        var badPath = Path.Combine(fixture.DirectoryPath, "missing-both.mcap");
        var configuration = Assert.Single(original.EffectiveConfigurations);
        using var writer = new RecordingMcapWriter(badPath, "omitted-events",
            original.Manifest.StartedAtUtc, configuration.Configuration, configuration.GenerationId);

        foreach (var raw in original.RawPackets)
        {
            writer.WriteRawPacket(raw.Payload, raw.ReceivedAtUtc, raw.Source, raw.Sequence);
        }
        foreach (var context in original.PacketContexts)
        {
            writer.WritePacketContext(context,
                original.RawPackets.Single(raw => raw.Sequence == context.PacketSequence).ReceivedAtUtc);
        }
        foreach (var control in original.ControlEvents.Where(item => item.EngineUpdateOrder != 3))
        {
            writer.WriteControlEvent(control, original.RawPackets[0].ReceivedAtUtc);
        }

        Assert.Throws<InvalidDataException>(() => writer.Complete(original.Manifest.StoppedAtUtc));
        Assert.False(File.Exists(badPath));
    }

    /// <summary>完全な録画から入力3件を読み取れる一方、遅れて届いた入力の形状更新とリセットの両方を除いた MCAP は拒否することを確認します。</summary>
    [Fact]
    public async Task NR17702_ReaderRejectsCompleteMcapWithBothLateGeometryEventsOmitted()
    {
        using var fixture = new RuntimeFixture();
        var original = await CaptureActualLateGeometry(fixture);
        var badPath = Path.Combine(fixture.DirectoryPath, "missing-both-reader.mcap");
        WriteUncheckedMcap(badPath, original, omitLateGeometryEvents: true);

        // An otherwise identical MCAP produced by the same test helper must be valid.
        var intactPath = Path.Combine(fixture.DirectoryPath, "intact-reader.mcap");
        WriteUncheckedMcap(intactPath, original, omitLateGeometryEvents: false);
        Assert.Equal(3, RecordingMcapReader.Read(intactPath).RawPackets.Count);
        Assert.Throws<InvalidDataException>(() => RecordingMcapReader.Read(badPath));
    }

    /// <summary>再計算コマンドが正常な録画では成功し、遅れた入力の形状更新とリセットがともに欠けていれば例外または非ゼロの終了値で失敗することを確認します。</summary>
    [Fact]
    public async Task NR17702_CliRejectsCompleteMcapWithBothLateGeometryEventsOmitted()
    {
        using var fixture = new RuntimeFixture();
        var original = await CaptureActualLateGeometry(fixture);
        var badPath = Path.Combine(fixture.DirectoryPath, "missing-both-cli.mcap");
        WriteUncheckedMcap(badPath, original, omitLateGeometryEvents: true);
        var intactPath = Path.Combine(fixture.DirectoryPath, "intact-cli.mcap");
        WriteUncheckedMcap(intactPath, original, omitLateGeometryEvents: false);

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(["--capture", intactPath, "--recalculate"], output, error));
        output.GetStringBuilder().Clear();
        error.GetStringBuilder().Clear();
        int? exitCode = null;
        var failure = Record.Exception(() =>
        {
            exitCode = CaptureReplayCommand.Run(["--capture", badPath, "--recalculate"], output, error);
        });
        // The command may reject via InvalidDataException or a nonzero exit status,
        // but must not report a successful recomputation of the incomplete recording.
        Assert.True(failure is InvalidDataException || (failure is null && exitCode != 0),
            $"Incomplete MCAP accepted: exit={exitCode}, output={output}, error={error}, failure={failure}");
    }

    /// <summary>設定項目や形状の更新・リセットの記録を欠く場合、録画の確定・通常再生・診断が同じ理由で拒否することを確認します。</summary>
    [Theory]
    [InlineData("settings")]
    [InlineData("geometry-updated")]
    [InlineData("geometry-reset")]
    [InlineData("geometry-reset-both")]
    public async Task MissingRecordingInformation_IsRejectedForTheSameReasonByAllThreePaths(string missing)
    {
        using var fixture = new RuntimeFixture();
        var original = await CaptureActualLateGeometry(fixture);
        var configuration = Assert.Single(original.EffectiveConfigurations);
        var controls = original.ControlEvents;
        if (missing == "settings")
        {
            var settings = JsonNode.Parse(configuration.Configuration.GetRawText())!.AsObject();
            Assert.True(settings.Remove("ReorderWindowNs"));
            configuration = configuration with { Configuration = JsonSerializer.SerializeToElement(settings) };
        }
        else
        {
            var omittedEvent = missing == "geometry-reset-both" ? "geometry-reset" : missing;
            controls = controls.Where(item => item.EngineUpdateOrder != 3 || item.EventKind != omittedEvent).ToArray();
        }

        var results = original.Results;
        if (missing == "geometry-reset-both")
        {
            var update = Assert.Single(results, result => result.EngineUpdateOrder == 3);
            Assert.Contains(update.Events, item => item.Kind == TrackerEventKind.GeometryReset);
            results = results.Select(result => result.EngineUpdateOrder == 3
                ? result with { Events = result.Events.Where(item => item.Kind != TrackerEventKind.GeometryReset).ToArray() }
                : result).ToArray();
        }

        var invalid = original with
        {
            EffectiveConfigurations = [configuration],
            ControlEvents = controls,
            Results = results,
        };
        var diagnostics = new TrackerDiagnosticsLogReader(Options.Create(new VisionReceiverOptions()),
            new TrackerDiagnosticsOptions { DirectoryPath = fixture.DirectoryPath });
        var intact = Path.Combine(fixture.DirectoryPath, "control.mcap");
        WriteUncheckedMcap(intact, original, omitLateGeometryEvents: false);
        Assert.Null(diagnostics.ReadFile(intact).Error);
        Assert.Equal(3, RecordingMcapReader.ReadForPlayback(intact).RawPackets.Count);

        var bad = Path.Combine(fixture.DirectoryPath, "missing.mcap");
        WriteUncheckedMcap(bad, invalid, omitLateGeometryEvents: false);
        var attempted = Path.Combine(fixture.DirectoryPath, "completion.mcap");
        using var completion = new RecordingMcapWriter(attempted, "completion",
            original.Manifest.StartedAtUtc, configuration.Configuration, configuration.GenerationId,
            recordResults: true);
        foreach (var raw in invalid.RawPackets)
        {
            completion.WriteRawPacket(raw.Payload, raw.ReceivedAtUtc, raw.Source, raw.Sequence);
        }
        foreach (var context in invalid.PacketContexts)
        {
            completion.WritePacketContext(context, invalid.RawPackets[(int)context.PacketSequence].ReceivedAtUtc);
        }
        foreach (var control in controls)
        {
            completion.WriteControlEvent(control, original.Manifest.StartedAtUtc);
        }
        foreach (var result in invalid.Results)
        {
            completion.WriteResult(result);
        }

        var completionError = Assert.Throws<InvalidDataException>(() => completion.Complete(original.Manifest.StoppedAtUtc));
        Assert.False(File.Exists(attempted));
        var playbackError = Record.Exception(() =>
            CaptureReplayCommand.Run(["--capture", bad], TextWriter.Null, TextWriter.Null));
        var diagnosticError = diagnostics.ReadFile(bad).Error;
        Assert.True(playbackError is InvalidDataException && playbackError.Message == completionError.Message
            && diagnosticError == completionError.Message,
            $"Completion: {completionError.Message}; playback: {playbackError?.Message ?? "accepted"}; diagnostics: {diagnosticError ?? "accepted"}");
    }

    // NR-177-03: a datagram arrives while the start boundary is draining shape A.
    // The receive timestamp (-1 ms) is before the eventual start timestamp, as in
    // the review probe; the gate delays its admission until after StartTime.
    /// <summary>録画開始前の入力を処理中に次の入力が届いても、2つの形状を順に適用し、読み取り可能な録画が1件残ることを確認します。</summary>
    [Fact]
    public async Task NR17703_ArrivalDuringStartDrainDoesNotInvalidateRecording()
    {
        using var fixture = new RuntimeFixture();
        Assert.True(fixture.Receive(Geometry(9000), -100));
        fixture.Engine.Block = true;
        var starting = Task.Run(() => fixture.Host.StartAsync(CancellationToken.None));
        Task<bool>? arriving = null;
        try
        {
            Assert.True(fixture.Engine.Entered.Wait(Deadline), "Start drain did not enter the engine.");
            var receiveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            arriving = Task.Run(() =>
            {
                receiveStarted.SetResult();
                return fixture.Receive(Geometry(11000), -1);
            });
            await receiveStarted.Task.WaitAsync(Deadline);
            // Same bounded overlap used by the independent review. The timestamp
            // is fixed before the gate even if task scheduling differs.
            await Task.Delay(100);
        }
        finally
        {
            fixture.Engine.Release.Set();
        }

        await starting.WaitAsync(Deadline);
        Assert.True(await arriving!.WaitAsync(Deadline));
        _ = fixture.Loop.ProcessLatestPacket();
        fixture.Recording.Complete(StartTime.AddSeconds(1));

        // The recording may exclude pre-boundary input or keep it under a
        // consistent boundary, but must not disrupt A -> B live processing.
        Assert.Equal([9000, 11000], fixture.Engine.AppliedGeometryWidths);
        var completed = Directory.GetFiles(fixture.DirectoryPath, "*.mcap");
        Assert.True(completed.Length == 1,
            $"Expected a completed recording but got {completed.Length}; recording logs: {string.Join(" | ", fixture.RecordingLog.Messages)}");
        _ = RecordingMcapReader.Read(Assert.Single(completed));
    }

    /// <summary>停止時に残った入力の処理で例外が起きても録画を閉じ、完成ファイルを作らず、その後の検出を処理できることを確認します。</summary>
    [Fact]
    public async Task NR17703_StopClosesRecordingEvenIfEngineThrowsWhileDraining()
    {
        using var fixture = new RuntimeFixture();
        await fixture.Host.StartAsync(CancellationToken.None);
        Assert.True(fixture.Receive(Detection(1, 1), 1));
        fixture.Engine.ThrowNext = true;

        await fixture.Host.StopAsync(CancellationToken.None).WaitAsync(Deadline);
        var stillOpen = fixture.Recording.IsRecording;

        // As in the original review, prove normal processing subsequently works.
        Assert.True(fixture.Receive(Detection(2, 2), 2));
        Assert.True(fixture.Loop.ProcessLatestPacket());
        Assert.Equal([2u], fixture.Engine.ProcessedDetectionFrames);
        Assert.False(stillOpen, "Recording was still open when StopAsync returned after the engine exception.");
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, "*.mcap"));
        Assert.False(fixture.Recording.IsRecording);
    }

    // NR-177-05: exact values/order from the review's switch-merge-window probe.
    /// <summary>入力をまとめる時間幅を変更した場合、記録した2世代の設定を使った再計算の確定フレーム数が実行時と一致することを確認します。</summary>
    [Fact]
    public void NR17705_CliMatchesLiveSwitchWhenMergeWindowChanges()
    {
        using var fixture = new RuntimeFixture();
        var oldSettings = new TrackerEngineSettings
        {
            ProfileName = "previous", ReorderWindowNs = 1_000_000_000, MergeWindowNs = 0,
            GeometryResetFieldLengthThresholdMm = 500, GeometryResetFieldWidthThresholdMm = 500,
        };
        var newSettings = new TrackerEngineSettings
        {
            ProfileName = "next", ReorderWindowNs = 0, MergeWindowNs = 100_000_000,
            GeometryResetFieldLengthThresholdMm = 500, GeometryResetFieldWidthThresholdMm = 500,
        };
        var early = Detection(1, 1);
        var close = Detection(2, 1.05);
        var later = Detection(3, 1.5);

        // Live TrackerEngine uses the *previous* settings when clearing the
        // pre-switch pending state; the switch request supplies the new settings.
        var live = new TrackerEngine();
        var first = live.Update(early, oldSettings);
        var switched = live.Update(null, oldSettings, new TrackerProfileSwitchRequest
        {
            RequestVersion = 1, ProfileName = newSettings.ProfileName, ResolvedBaseSettings = newSettings,
        });
        var next = live.Update(close, newSettings);
        var last = live.Update(later, newSettings);
        Assert.Equal(0, next.Diagnostics.LatePacketDropCount);
        var liveFrames = first.CommittedFrames.Count + switched.CommittedFrames.Count
            + next.CommittedFrames.Count + last.CommittedFrames.Count;
        Assert.Equal(1, liveFrames);

        var path = Path.Combine(fixture.DirectoryPath, "merge-switch.mcap");
        using (var writer = new RecordingMcapWriter(path, "merge-switch", StartTime,
            Configuration(oldSettings), "G0"))
        {
            writer.WriteRawPacket(early.ToByteArray(), StartTime.AddMilliseconds(1), "source", 0);
            writer.WritePacketContext(new RecordingMcapPacketContext(0, 1, "G0", true, true, null),
                StartTime.AddMilliseconds(1));
            writer.WriteEffectiveConfiguration("G1", Configuration(newSettings), StartTime.AddMilliseconds(2));
            writer.WriteControlEvent(new RecordingMcapControlEvent(2, "profile-switch-applied", null, "G1",
                JsonSerializer.SerializeToElement(new { profileName = newSettings.ProfileName })),
                StartTime.AddMilliseconds(2));
            writer.WriteRawPacket(close.ToByteArray(), StartTime.AddMilliseconds(3), "source", 1);
            writer.WritePacketContext(new RecordingMcapPacketContext(1, 3, "G1", true, true, null),
                StartTime.AddMilliseconds(3));
            writer.WriteRawPacket(later.ToByteArray(), StartTime.AddMilliseconds(4), "source", 2);
            writer.WritePacketContext(new RecordingMcapPacketContext(2, 4, "G1", true, true, null),
                StartTime.AddMilliseconds(4));
            writer.Complete(StartTime.AddSeconds(1));
        }

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(["--capture", path, "--recalculate"], output, error));
        Assert.Contains("settingsSource=recording generations=2", output.ToString(), StringComparison.Ordinal);
        Assert.True(output.ToString().Contains($"committedFrames={liveFrames}", StringComparison.Ordinal),
            $"Live engine committedFrames={liveFrames}; CLI output: {output}");
    }

    /// <summary>記録領域の有無にかかわらず結果を絞り直さず、不明な世代だけを通知する。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("G0")]
    [InlineData("G1")]
    [InlineData("G0,G1,G2")]
    public void SavedPlayback_PreservesResultsWhenAreaSelectionIsAbsent(string missingGenerations)
    {
        using var fixture = new RuntimeFixture();
        var original = CaptureWithRegion(fixture.DirectoryPath);
        var missing = missingGenerations.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var configurations = original.EffectiveConfigurations.Select(config =>
            missing.Contains(config.GenerationId, StringComparer.Ordinal)
                ? EditConfiguration(config, json => json.Remove("AreaSelection"))
                : config).ToArray();
        var file = Path.Combine(fixture.DirectoryPath, "playback.mcap");
        WriteUncheckedMcap(file, original with { EffectiveConfigurations = configurations }, omitLateGeometryEvents: false);
        var originalBytes = File.ReadAllBytes(file);

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CaptureReplayCommand.Run(["--capture", file], output, error));
        Assert.Equal(missing.Select(id => $"観測領域は不明です（設定世代 \"{id}\"）。保存済み結果を表示します。"),
            error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        using var header = JsonDocument.Parse(lines[0]);
        Assert.Equal("playback", header.RootElement.GetProperty("mode").GetString());
        for (var index = 0; index < configurations.Length; index++)
        {
            using var line = JsonDocument.Parse(lines[index + 1]);
            var result = line.RootElement.GetProperty("result");
            Assert.Equal(index + 1, result.GetProperty("engineUpdateOrder").GetInt64());
            var robot = result.GetProperty("frames")[0].GetProperty("robots")[0];
            Assert.Equal(9u, robot.GetProperty("robotId").GetUInt32());
            Assert.Equal(765, robot.GetProperty("xMm").GetDouble());
            var settings = line.RootElement.GetProperty("settings").GetProperty("configuration");
            Assert.Equal(configurations[index].Configuration.GetRawText(), settings.GetRawText());
        }

        if (missing.Length > 0)
        {
            Assert.Throws<InvalidDataException>(() => CaptureReplayCommand.Run(
                ["--capture", file, "--recalculate"], TextWriter.Null, TextWriter.Null));
            var partial = Path.Combine(fixture.DirectoryPath, "recovery.mcap.partial");
            File.Copy(file, partial);
            Assert.Throws<InvalidDataException>(() => RecordingMcapReader.ValidateCompletedPartial(partial));
            var diagnostics = new TrackerDiagnosticsLogReader(Options.Create(new VisionReceiverOptions()),
                new TrackerDiagnosticsOptions { DirectoryPath = fixture.DirectoryPath });
            Assert.Contains("AreaSelection", diagnostics.ReadFile(file).Error);
        }
        else
        {
            Assert.Equal(0, CaptureReplayCommand.Run(
                ["--capture", file, "--recalculate", "--expect", "max-robots==1", "--expect", "max-raw-yellow==2"],
                TextWriter.Null, TextWriter.Null));
        }

        Assert.Equal(originalBytes, File.ReadAllBytes(file));
    }

    /// <summary>領域の未記録を許容しても、ほかの必須項目・不正な領域・保存結果の欠落は拒否する。</summary>
    [Theory]
    [InlineData("setting", "ReorderWindowNs")]
    [InlineData("rectangle", "観測領域と有効状態が一致しません")]
    [InlineData("units", "観測領域と有効状態が一致しません")]
    [InlineData("changed-region", "録画の途中で観測領域が変更されています")]
    [InlineData("result", "missing or invalid saved results")]
    [InlineData("no-results", "AreaSelection")]
    public void SavedPlayback_RejectsDamageEvenWhenAnAreaSelectionIsAbsent(string damage, string expectedError)
    {
        using var fixture = new RuntimeFixture();
        var original = CaptureWithRegion(fixture.DirectoryPath);
        var configurations = original.EffectiveConfigurations.ToArray();
        configurations[1] = EditConfiguration(configurations[1], json => json.Remove("AreaSelection"));
        configurations[2] = EditConfiguration(configurations[2], json =>
        {
            switch (damage)
            {
                case "setting": json.Remove("ReorderWindowNs"); break;
                case "rectangle": json["AreaSelection"]!.AsObject().Remove("Rectangle"); break;
                case "units": json["AreaSelection"]!["Units"] = "m"; break;
                case "changed-region": json["AreaSelection"]!["Rectangle"]!["MaxXMm"] = 100; break;
            }
        });

        var input = original with { EffectiveConfigurations = configurations };
        if (damage == "result")
        {
            input = input with { Results = original.Results.SkipLast(1).ToArray() };
        }
        else if (damage == "no-results")
        {
            input = input with
            {
                Manifest = original.Manifest with
                {
                    RequiredChannels = original.Manifest.RequiredChannels.Where(topic => topic != RecordingMcapWriter.ResultTopic).ToArray(),
                },
                Results = [],
            };
        }

        var file = Path.Combine(fixture.DirectoryPath, "damaged.mcap");
        WriteUncheckedMcap(file, input, omitLateGeometryEvents: false);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exception = Assert.Throws<InvalidDataException>(() => CaptureReplayCommand.Run(["--capture", file], output, error));
        Assert.Contains(expectedError, exception.Message);
        Assert.Empty(output.ToString());
        Assert.Empty(error.ToString());
    }

    private static RecordingMcapSnapshot CaptureWithRegion(string directory)
    {
        var path = Path.Combine(directory, "with-region.mcap");
        var region = new TrackerObservationRegion(-20, 20, -30, 30);
        var settings = new TrackerEngineSettings { ProfileName = "initial", ReorderWindowNs = 0, MergeWindowNs = 0 };
        using var writer = new RecordingMcapWriter(path, "with-region", StartTime, Configuration(settings, region), "G0",
            recordResults: true);
        for (var index = 0; index < 3; index++)
        {
            var at = StartTime.AddMilliseconds(index + 1);
            var order = index + 1;
            var generation = $"G{index}";
            var packet = TrackerContractTestData.CreateDetectionPacket((uint)order, 3,
                robotsYellow: [TrackerContractTestData.CreateRobot(7, x: 10), TrackerContractTestData.CreateRobot(8, x: 200)],
                captureTimeSeconds: 1 + order * 0.01, sentTimeSeconds: 1 + order * 0.01);
            writer.WriteRawPacket(packet.ToByteArray(), at, "test-camera", (ulong)index);
            if (index != 0)
            {
                var profile = $"profile-{index}";
                writer.WriteEffectiveConfiguration(generation, Configuration(new TrackerEngineSettings
                {
                    ProfileName = profile, ReorderWindowNs = 0, MergeWindowNs = 0,
                }, region), at);
                writer.WriteControlEvent(new RecordingMcapControlEvent(order, "profile-switch-applied", (ulong)index, generation,
                    JsonSerializer.SerializeToElement(new { profileName = profile })), at);
            }

            writer.WritePacketContext(new RecordingMcapPacketContext((ulong)index, order, generation, true, true, null), at);
            writer.WriteResult(new RecordingMcapResult(order, at,
            [
                new TrackerFrame
                {
                    FrameNumber = (uint)order,
                    Robots = [new TrackedRobotState { Team = TrackerTeam.Yellow, RobotId = 9, XMm = 765 }],
                },
            ], []));
        }

        writer.Complete(StartTime.AddSeconds(1));
        return RecordingMcapReader.Read(path);
    }

    private static RecordingMcapEffectiveConfiguration EditConfiguration(
        RecordingMcapEffectiveConfiguration configuration, Action<JsonObject> edit)
    {
        var json = JsonNode.Parse(configuration.Configuration.GetRawText())!.AsObject();
        edit(json);
        return configuration with { Configuration = JsonSerializer.SerializeToElement(json) };
    }

    private static async Task<RecordingMcapSnapshot> CaptureActualLateGeometry(RuntimeFixture fixture)
    {
        await fixture.Host.StartAsync(CancellationToken.None);
        Assert.True(fixture.Receive(Geometry(9000), 1));
        Assert.True(fixture.Loop.ProcessLatestPacket());
        Assert.True(fixture.Receive(Detection(10, 10), 2));
        Assert.True(fixture.Loop.ProcessLatestPacket());
        var late = Detection(2, 2);
        late.Geometry = Geometry(11000).Geometry;
        Assert.True(fixture.Receive(late, 3));
        Assert.True(fixture.Loop.ProcessLatestPacket());
        Assert.Equal(1, fixture.Engine.LastResult!.Diagnostics.LatePacketDropCount);
        Assert.Single(fixture.Engine.LastResult.EmittedEvents.Where(item => item.Kind == TrackerEventKind.GeometryReset));
        fixture.Recording.Complete(StartTime.AddSeconds(1));

        var original = RecordingMcapReader.Read(Assert.Single(Directory.GetFiles(fixture.DirectoryPath, "*.mcap")));
        Assert.Equal([0UL, 1UL, 2UL], original.RawPackets.Select(raw => raw.Sequence));
        var lateContext = Assert.Single(original.PacketContexts.Where(item => item.PacketSequence == 2));
        Assert.Equal("tracker-late-input-dropped", lateContext.Reason);
        Assert.False(lateContext.TrackingEnabled);
        Assert.Equal(["geometry-updated", "geometry-reset"],
            original.ControlEvents.Where(item => item.EngineUpdateOrder == 3).Select(item => item.EventKind));
        return original;
    }

    // A structurally complete, CRC-valid test fixture independent of production
    // RecordingMcapWriter's rejection. Same payloads as the actual recording.
    // This lets Reader and CLI negative tests continue after the writer is fixed.
    private static void WriteUncheckedMcap(string path, RecordingMcapSnapshot source, bool omitLateGeometryEvents)
    {
        using var writer = new McapWriter(File.Create(path), new McapWriterOptions
        {
            UseChunks = false, EmitSummaryRecords = true,
            CalculateDataSectionCrc = true, CalculateSummarySectionCrc = true,
        });
        var manifest = writer.RegisterChannel(RecordingMcapWriter.ManifestTopic, "json", 0, null);
        var raw = writer.RegisterChannel(RecordingMcapWriter.RawVisionTopic, "json", 0, null);
        var config = writer.RegisterChannel(RecordingMcapWriter.EffectiveConfigurationTopic, "json", 0, null);
        var context = writer.RegisterChannel(RecordingMcapWriter.PacketContextTopic, "json", 0, null);
        var control = writer.RegisterChannel(RecordingMcapWriter.ControlEventTopic, "json", 0, null);
        var results = writer.RegisterChannel(RecordingMcapWriter.ResultTopic, "json", 0, null);
        uint sequence = 0;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        void Write<T>(ushort channel, T value, DateTimeOffset time, JsonSerializerOptions? options = null)
        {
            var nanoseconds = checked((ulong)((time - DateTimeOffset.UnixEpoch).Ticks * 100));
            var header = new McapMessageHeader(channel, sequence++, nanoseconds, nanoseconds);
            writer.WriteToKnownChannel(in header, JsonSerializer.SerializeToUtf8Bytes(value, options ?? json));
        }

        Write(manifest, source.Manifest with { StoppedAtUtc = null }, source.Manifest.StartedAtUtc);
        foreach (var configuration in source.EffectiveConfigurations)
        {
            Write(config, configuration, configuration.EffectiveAtUtc);
        }
        foreach (var packet in source.RawPackets)
        {
            Write(raw, packet, packet.ReceivedAtUtc);
        }
        foreach (var packetContext in source.PacketContexts)
        {
            Write(context, packetContext,
                source.RawPackets.Single(packet => packet.Sequence == packetContext.PacketSequence).ReceivedAtUtc);
        }
        foreach (var item in source.ControlEvents.Where(item => !omitLateGeometryEvents || item.EngineUpdateOrder != 3))
        {
            Write(control, item, source.RawPackets[0].ReceivedAtUtc);
        }
        foreach (var result in source.Results)
        {
            Write(results, result, result.RecordedAtUtc, RecordingMcapResultJson.Options);
        }
        Write(manifest, source.Manifest, source.Manifest.StoppedAtUtc!.Value);
        writer.Complete();
    }

    private static JsonElement Configuration(TrackerEngineSettings settings, TrackerObservationRegion? region = null)
    {
        var configuration = JsonNode.Parse(JsonSerializer.Serialize(settings))!.AsObject();
        configuration["AreaSelection"] = RecordingMcapSettingsValidator.WriteAreaSelection(region).Deserialize<JsonNode>();
        return JsonSerializer.SerializeToElement(configuration);
    }

    private static SSL_WrapperPacket Detection(uint frame, double seconds) =>
        TrackerContractTestData.CreateDetectionPacket(frame, 0, captureTimeSeconds: seconds, sentTimeSeconds: seconds);

    private static SSL_WrapperPacket Geometry(int fieldWidth) =>
        TrackerContractTestData.CreateGeometryPacket(fieldLength: 12000, fieldWidth: fieldWidth);

    private sealed class RuntimeFixture : IDisposable
    {
        private readonly RuntimeVisionPacketBuffer buffer = new();
        private readonly RuntimeVisionReceiverDiagnostics diagnostics = new(new ServiceReceiveDiagnostics());

        public RuntimeFixture()
        {
            DirectoryPath = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
                $"duck177-review-{Guid.NewGuid():N}")).FullName;
            var resolved = RuntimeTrackerConfigurationResolver.ResolveHistorical(new RuntimeTrackerOptions
            {
                Profiles = new()
                {
                    ["default"] = new()
                    {
                        Engine = new()
                        {
                            ReorderWindowNs = 0, MergeWindowNs = 0,
                            GeometryResetFieldLengthThresholdMm = 500, GeometryResetFieldWidthThresholdMm = 500,
                        },
                    },
                },
            });
            Recording = new RuntimeMatchRecordingSession(RecordingLog);
            Engine = new TraceEngine();
            var coordinator = new TrackerCoordinator(Engine, new TrackerPacketGenerator("runtime-source", "runtime-uuid"),
                resolved, new TrackedSnapshotStore(), new RecordingPublisher(), []);
            Loop = new RuntimeHostOperationLoop(buffer, coordinator, resolved, Recording);
            Host = new RuntimeMatchRecordingHostedService(
                Options.Create(new RuntimeMatchRecordingOptions { DirectoryPath = DirectoryPath }), resolved,
                Recording, new FixedBoundaryClock(), Loop, NullLogger<RuntimeMatchRecordingHostedService>.Instance);
        }

        public string DirectoryPath { get; }
        public RuntimeMatchRecordingSession Recording { get; }
        public TestLogger<RuntimeMatchRecordingSession> RecordingLog { get; } = new();
        public RuntimeHostOperationLoop Loop { get; }
        public RuntimeMatchRecordingHostedService Host { get; }
        public TraceEngine Engine { get; }

        public bool Receive(SSL_WrapperPacket packet, int milliseconds) =>
            RuntimeVisionReceiverService.ProcessDatagram(packet.ToByteArray(), StartTime.AddMilliseconds(milliseconds),
                buffer, diagnostics, NullLogger.Instance, remoteEndpoint: "127.0.0.1:10020", recordingSession: Recording);

        public void Dispose()
        {
            Engine.Release.Set();
            Recording.Dispose();
            Engine.Entered.Dispose();
            Engine.Release.Dispose();
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    // Delegate to the real engine. Synchronization and a one-shot injected
    // exception are the only test controls, matching the earlier review probes.
    private sealed class TraceEngine : ITrackerEngine
    {
        private readonly TrackerEngine inner = new();
        public bool Block { get; set; }
        public bool ThrowNext { get; set; }
        public ManualResetEventSlim Entered { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(false);
        public List<int> AppliedGeometryWidths { get; } = [];
        public List<uint> ProcessedDetectionFrames { get; } = [];
        public TrackerUpdateResult? LastResult { get; private set; }

        public TrackerUpdateResult Update(SSL_WrapperPacket? packet, TrackerEngineSettings settings,
            TrackerProfileSwitchRequest? profileSwitchRequest = null)
        {
            if (ThrowNext)
            {
                ThrowNext = false;
                throw new InvalidOperationException("injected engine exception");
            }
            if (Block)
            {
                Entered.Set();
                if (!Release.Wait(Deadline))
                {
                    throw new TimeoutException("test engine was not released");
                }
            }
            var result = inner.Update(packet, settings, profileSwitchRequest);
            LastResult = result;
            if (packet?.Geometry is { } geometry)
            {
                AppliedGeometryWidths.Add(geometry.Field.FieldWidth);
            }
            if (packet?.Detection is { } detection)
            {
                ProcessedDetectionFrames.Add(detection.FrameNumber);
            }
            return result;
        }
    }

    private sealed class TestLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue($"{formatter(state, exception)} {exception?.Message}");
    }

    private sealed class FixedBoundaryClock : TimeProvider
    {
        private int calls;
        public override DateTimeOffset GetUtcNow() =>
            Interlocked.Increment(ref calls) == 1 ? StartTime : StartTime.AddSeconds(1);
    }

    private sealed class RecordingPublisher : ITrackerPacketPublisher
    {
        public void ApplyConfiguration(TrackerPublisherOptions options) { }
        public void Publish(TrackerWrapperPacket packet) { }
    }
}
