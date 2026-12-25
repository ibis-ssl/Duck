using System.Text.Json;
using System.Text.Json.Serialization;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;

namespace Tracker.CaptureReplay;

/// <summary>録画の再生と比較コマンドの入口。</summary>
public static class CaptureReplayCommand
{
    private static readonly JsonSerializerOptions PlaybackJson = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>コマンドを実行し、結果と診断を標準出力・標準エラーへ書き出す。</summary>
    public static int Run(string[] args) => Run(args, Console.Out, Console.Error);

    /// <summary>コマンドを実行し、結果と診断を指定の出力先に分けて書き出す。</summary>
    public static int Run(string[] args, TextWriter output, TextWriter errorOutput)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(errorOutput);

        if (args is ["compare-robots", ..])
        {
            return RobotComparisonCommand.Run(args[1..], output, errorOutput);
        }

        var options = ReplayOptions.Parse(args);
        if (options.ShowHelp)
        {
            ReplayOptions.WriteUsage(output);
            return 0;
        }

        if (options.Error is not null)
        {
            errorOutput.WriteLine(options.Error);
            ReplayOptions.WriteUsage(errorOutput);
            return 2;
        }

        try
        {
            return Replay(options, output, errorOutput);
        }
        catch (NotSupportedException error)
        {
            errorOutput.WriteLine(error.Message);
            return 2;
        }
    }

    /// <summary>入力形式と保存結果・再計算の経路を選んで実行する。</summary>
    private static int Replay(ReplayOptions options, TextWriter output, TextWriter errorOutput)
    {
        var inputPaths = ReplayInputPathResolver.Resolve(options.CapturePath!, options.SettingsPath);
        if (inputPaths.CapturePath.EndsWith(".mcap", StringComparison.OrdinalIgnoreCase)
            || inputPaths.CapturePath.EndsWith(".mcap.partial", StringComparison.OrdinalIgnoreCase))
        {
            if (options.FeedbackPath is not null
                || options.SettingsPath is not null
                || options.ProfileWasSpecified
                || HasSettingsOverrides(options.SettingsOverrides)
                || options.AnalyzeLatency)
            {
                errorOutput.WriteLine("MCAP 録画は記録内の設定を使用します。--settings、--profile、tracker 設定 override、--analyze-latency は指定できません。");
                return 2;
            }

            if (!options.Recalculate)
            {
                if (options.Expectations.Count != 0 || options.DetailFilters.Count != 0)
                {
                    errorOutput.WriteLine("--expect and --detail-filter for match MCAP require --recalculate.");
                    return 2;
                }

                var playback = RecordingMcapReader.ReadForPlayback(inputPaths.CapturePath);
                if (!playback.HasRecordedResults)
                {
                    var canRecalculate = playback.EffectiveConfigurations.All(config =>
                        RecordingMcapSettingsValidator.Read(config).RobotTrackingMode == RobotTrackingMode.ErForce);
                    errorOutput.WriteLine(canRecalculate
                        ? "MCAP に通常再生用の結果がありません。再計算には --recalculate を指定してください。"
                        : "MCAP に通常再生用の結果がありません。従来方式 Duck の録画は再計算できません。");
                    return 2;
                }

                foreach (var configuration in playback.EffectiveConfigurations.Where(config => !config.HasRecordedAreaSelection))
                {
                    errorOutput.WriteLine($"観測領域は不明です（設定世代 {JsonSerializer.Serialize(configuration.GenerationId)}）。保存済み結果を表示します。");
                }

                WritePlayback(output, playback);
                return 0;
            }

            var recording = RecordingMcapReader.Read(inputPaths.CapturePath);
            if (recording.IsSelectedWorld)
            {
                errorOutput.WriteLine("選択世界の録画は保存済み周期結果を再生できます。録画開始前の候補履歴等が不足するため完全な再計算は対象外です。--recalculateを外してください。");
                return 2;
            }
            var settingsByGeneration = RecordingMcapSettingsValidator.ReadAll(recording);
            var summary = CaptureReplayRunner.Run(
                recording,
                options.DetailFilters,
                options.MaxDetails,
                options.MaxDetailRobots);
            WriteRecordingSummary(output, inputPaths.CapturePath, recording, settingsByGeneration, summary);
            return WriteExpectations(output, options.Expectations, summary);
        }

        if (options.Recalculate)
        {
            errorOutput.WriteLine("--recalculate requires a match recording MCAP.");
            return 2;
        }

        var settings = TrackerSettingsFactory.Create(options.ProfileName, inputPaths.SettingsPath, options.SettingsOverrides);
        if (settings.RobotTrackingMode != RobotTrackingMode.ErForce)
        {
            errorOutput.WriteLine("従来方式 Duck の設定では再計算できません。");
            return 2;
        }
        FeedbackReplayComparison? feedbackComparison;
        try
        {
            feedbackComparison = FeedbackReplayComparison.Open(inputPaths.CapturePath, options.FeedbackPath);
        }
        catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException)
        {
            errorOutput.WriteLine($"帰還ログを同期できません: {error.Message}");
            if (options.FeedbackPath is not null) return 2;
            feedbackComparison = null;
        }
        var legacySummary = CaptureReplayRunner.Run(
            inputPaths.CapturePath,
            settings,
            options.DetailFilters,
            options.MaxDetails,
            options.MaxDetailRobots,
            inputPaths.MetadataPath,
            options.AnalyzeLatency,
            options.MaxLatencyFrames,
            !options.SkipTrackerSnapshots,
            feedbackComparison);
        WriteExistingSummary(output, inputPaths.CapturePath, inputPaths.SettingsPath, options.ProfileName, settings, legacySummary);
        feedbackComparison?.WriteSummary(output);
        return WriteExpectations(output, options.Expectations, legacySummary);
    }

    /// <summary>録画した通常追跡結果または選択周期の公式結果を読み出す。</summary>
    private static void WritePlayback(TextWriter output, RecordingMcapSnapshot recording)
    {
        if (recording.IsSelectedWorld)
        {
            output.WriteLine(JsonSerializer.Serialize(new { mode = "selected-periodic-playback", manifest = recording.Manifest, initialConfiguration = recording.EffectiveConfigurations[0] }, PlaybackJson));
            foreach (var period in recording.PeriodicOutputs)
            {
                JsonElement? official = period.Payload is null ? null : JsonSerializer.Deserialize<JsonElement>(Google.Protobuf.JsonFormatter.Default.Format(TrackerWrapperPacket.Parser.ParseFrom(period.Payload)));
                output.WriteLine(JsonSerializer.Serialize(new { period, official }, PlaybackJson));
            }
            return;
        }
        var contexts = recording.PacketContexts.Where(context => context.EngineUpdateOrder.HasValue)
            .ToDictionary(context => context.EngineUpdateOrder!.Value);
        var raw = recording.RawPackets.ToDictionary(packet => packet.Sequence);
        var settings = recording.EffectiveConfigurations.ToDictionary(configuration => configuration.GenerationId);
        var controls = recording.ControlEvents.ToLookup(control => control.EngineUpdateOrder);
        output.WriteLine(JsonSerializer.Serialize(new { mode = "playback", manifest = recording.Manifest,
            initialConfiguration = recording.EffectiveConfigurations[0] }, PlaybackJson));
        foreach (var result in recording.Results)
        {
            var context = contexts.GetValueOrDefault(result.EngineUpdateOrder);
            var updateControls = controls[result.EngineUpdateOrder];
            var generation = context?.ConfigurationGenerationId ?? updateControls.First().ConfigurationGenerationId!;
            output.WriteLine(JsonSerializer.Serialize(new
            {
                result,
                input = context is null ? null : raw[context.PacketSequence],
                settings = settings[generation],
                controls = updateControls,
            }, PlaybackJson));
        }
    }

    private static bool HasSettingsOverrides(TrackerSettingOverrides overrides) =>
        overrides.BallGate is not null
        || overrides.BallOutlierLimitMm is not null
        || overrides.BallOutputVisibility is not null
        || overrides.BallTrackLifetimeNs is not null
        || overrides.MergeWindowNs is not null
        || overrides.ReorderWindowNs is not null;

    private static void WriteRecordingSummary(
        TextWriter output,
        string capturePath,
        RecordingMcapSnapshot recording,
        IReadOnlyDictionary<string, TrackerEngineSettings> settingsByGeneration,
        ReplaySummary summary)
    {
        output.WriteLine($"capture={capturePath}");
        output.WriteLine("settingsFile=(recorded MCAP)");
        output.WriteLine($"settingsSource=recording generations={recording.EffectiveConfigurations.Count}");
        output.WriteLine($"profile={settingsByGeneration[recording.EffectiveConfigurations[0].GenerationId].ProfileName}");
        foreach (var configuration in recording.EffectiveConfigurations)
        {
            var settings = settingsByGeneration[configuration.GenerationId];
            output.WriteLine(
                $"settingsGeneration={configuration.GenerationId} profile={settings.ProfileName} reorderWindowNs={settings.ReorderWindowNs} mergeWindowNs={settings.MergeWindowNs} geometryResetFieldLengthThresholdMm={settings.GeometryResetFieldLengthThresholdMm} geometryResetFieldWidthThresholdMm={settings.GeometryResetFieldWidthThresholdMm} ballGate={settings.BallTracker.Gate} ballOutlierLimitMm={settings.BallTracker.OutlierLimitMm} ballOutputVisibility={settings.BallTracker.OutputVisibilityThreshold} ballTrackLifetimeNs={settings.BallTracker.TrackLifetimeNs}");
        }

        WriteReplaySummary(output, summary);
    }

    private static void WriteExistingSummary(
        TextWriter output,
        string capturePath,
        string? settingsPath,
        string profileName,
        TrackerEngineSettings settings,
        ReplaySummary summary)
    {
        output.WriteLine($"capture={capturePath}");
        output.WriteLine($"settingsFile={settingsPath ?? "(built-in defaults)"}");
        output.WriteLine($"profile={profileName}");
        output.WriteLine(
            $"settings=reorderWindowNs={settings.ReorderWindowNs} mergeWindowNs={settings.MergeWindowNs} ballGate={settings.BallTracker.Gate} ballOutlierLimitMm={settings.BallTracker.OutlierLimitMm} ballOutputVisibility={settings.BallTracker.OutputVisibilityThreshold} ballTrackLifetimeNs={settings.BallTracker.TrackLifetimeNs}");
        WriteReplaySummary(output, summary);
    }

    private static void WriteReplaySummary(TextWriter output, ReplaySummary summary)
    {
        output.WriteLine(
            $"packets={summary.PacketCount} detections={summary.DetectionCount} geometries={summary.GeometryCount} committedFrames={summary.CommittedFrameCount}");
        output.WriteLine(
            $"maxBalls={summary.MaxBallCount} maxRobots={summary.MaxRobotCount} maxRawBalls={summary.MaxRawBallCount} maxRawYellow={summary.MaxRawYellowCount} maxRawBlue={summary.MaxRawBlueCount}");
        foreach (var frame in summary.DetailFrames)
        {
            output.WriteLine(frame);
        }

        foreach (var trackerSnapshotLine in summary.TrackerSnapshotLines)
        {
            output.WriteLine(trackerSnapshotLine);
        }

        foreach (var latencyLine in summary.LatencyLines)
        {
            output.WriteLine(latencyLine);
        }

        if (summary.OmittedDetailFrameCount > 0)
        {
            output.WriteLine($"... omitted {summary.OmittedDetailFrameCount} detail frames");
        }
    }

    private static int WriteExpectations(TextWriter output, IReadOnlyList<Condition> expectations, ReplaySummary summary)
    {
        var failed = false;
        foreach (var expectation in expectations)
        {
            var actual = summary.GetMetric(expectation.Metric);
            var passed = expectation.Evaluate(actual);
            output.WriteLine($"expect {expectation}: actual={actual} result={(passed ? "ok" : "failed")}");
            failed |= !passed;
        }

        return failed ? 1 : 0;
    }
}
