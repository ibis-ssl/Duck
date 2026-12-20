using System.Globalization;
using Tracker.Core;
using Tracker.Core.Robots;

namespace Tracker.CaptureReplay;

internal readonly record struct ComparisonStep(
    string Case, int Index, long QueryNs, string Team, uint Id, RobotSample? Sample);

internal static class RobotComparisonCommand
{
    private const string InputHeader = "case\tstep\tsource_ns\tquery_ns\tcamera\tteam\tid\tx_mm\ty_mm\tangle_rad";
    private const string OutputHeader =
        "case\tstep\tsource_ns\tquery_ns\tcamera\tteam\tid\tstage\tx_mm\ty_mm\tvx_mm_s\tvy_mm_s\tangle_rad\tomega_rad_s";

    private const string InternalHeader =
        "case\tstep\tsource_ns\tquery_ns\tcamera\tteam\tid\tfilter\tprimary\tswitch\tR_mm2\tQxx_mm2\tQxv_mm2_s\tQvv_mm2_s2"
        + "\tpred_x_mm\tpred_y_mm\tpred_vx_mm_s\tpred_vy_mm_s\tpred_angle_rad\tpred_omega_rad_s"
        + "\tpost_x_mm\tpost_y_mm\tpost_vx_mm_s\tpost_vy_mm_s\tpost_angle_rad\tpost_omega_rad_s";

    internal static int Run(string[] args, TextWriter output, TextWriter errors)
    {
        try
        {
            if (args is [var trial, "--cm4-trial-profile"])
            {
                return Cm4MatchTrialProfile.Run(trial, output);
            }
            if (args is [var match, "--cm4-match", "--own-team", "Y"])
            {
                return Cm4MatchComparison.Run(match, output);
            }
            if (args is [var cameraMatch, "--cm4-match", "--own-team", "Y", "--camera-gaps"])
            {
                return Cm4MatchComparison.Run(cameraMatch, output, cameraCoverage: true);
            }
            if (args is [var selectedMatch, "--cm4-match", "--own-team", "Y", "--camera-gaps", "--score-robot", var selectedId]
                && uint.TryParse(selectedId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && id < Cm4VelocitySlot.Robots)
            {
                return Cm4MatchComparison.Run(selectedMatch, output, cameraCoverage: true, scoredRobot: id);
            }
            if (args is [var relay, "--crane-feedback", "robot" or "sim-legacy" or "sim-common", "--own-team", "B" or "Y"])
            {
                return CraneFeedbackLog.Run(relay, args[2], args[4], output);
            }
            if (args is [var tapePath, "--block", var block, .. var options])
            {
                return RobotBlockTape.Replay(tapePath, block, options, output, errors);
            }

            IEnumerable<ComparisonStep>? recording = null;
            if (args is [var capture, "--robot", var robot, .. var rest])
            {
                recording = RobotCaptureInput.Read(capture, robot);
                if (rest is ["--export-input"])
                {
                    output.WriteLine(InputHeader);
                    foreach (var step in recording)
                    {
                        var point = step.Sample.GetValueOrDefault().Value;
                        output.WriteLine(FormattableString.Invariant(
                            $"{step.Case}\t{step.Index}\t{step.Sample?.SourceNs ?? 0}\t{step.QueryNs}\t{step.Sample?.Camera ?? -1}\t{step.Team}\t{step.Id}\t{point.X:R}\t{point.Y:R}\t{point.Angle:R}"));
                    }
                    return 0;
                }
                args = [capture, .. rest];
            }

            string? commandsPath = null;
            var ownTeam = TrackerTeam.Unknown;
            if (args is [_, "--parts", "runtime", "--parameters", "sim", "--cm4-commands", var file, "--own-team", "B" or "Y"])
            {
                commandsPath = file;
                ownTeam = args[^1] == "B" ? TrackerTeam.Blue : TrackerTeam.Yellow;
                args = args[..5];
            }

            var blocks = args is [.., "--trace", "blocks"];
            var internalTrace = args is [.., "--trace", "internal"];
            if (internalTrace || blocks)
            {
                args = args[..^2];
            }

            if (args is not [var path, "--parts", var parts, "--parameters", var parameters]
                || (parts == "runtime" ? parameters != "sim" : parameters is not ("native" or "aligned"))
                || ((internalTrace || blocks) && parts is "matrix" or "runtime"))
            {
                errors.WriteLine("compare-robots 入力.tsv --parts er|control|matrix|処理,... --parameters native|aligned [--trace internal|blocks]");
                errors.WriteLine("compare-robots 録画.mcap|録画.jsonl.gz --robot B0|Y0 --export-input または --parts 以下を指定");
                errors.WriteLine("compare-robots 入力.tsv --parts runtime --parameters sim [--cm4-commands 指令.tsv --own-team B|Y]");
                errors.WriteLine("compare-robots 短縮試合.pcap --cm4-match --own-team Y [--camera-gaps [--score-robot 0..10]] （Linux・None 専用）");
                errors.WriteLine("compare-robots 短縮試合.pcap --cm4-trial-profile");
                errors.WriteLine("compare-robots 通知.pcap --crane-feedback robot|sim-legacy|sim-common --own-team B|Y");
                errors.WriteLine("compare-robots 記録.jsonl --block all|observation|prediction|correction|output [--parts 処理,...]");
                return 2;
            }

            using var commands = commandsPath is null ? null : new Cm4CommandReplay(commandsPath, ownTeam);
            var matrix = parts == "matrix";
            var includeProduct = parts is "runtime" or "matrix";
            RobotTrackingParts[] combinations = parts switch
            {
                "runtime" => [],
                "matrix" => Enumerable.Range(0, (int)RobotTrackingParts.ErForce + 1).Select(i => (RobotTrackingParts)i).ToArray(),
                _ => [RobotComparisonMode.Parse(parts)],
            };
            var needsProduct = includeProduct || blocks || combinations.Any(p => !p.HasFlag(RobotTrackingParts.Observation));
            if (!blocks)
            {
                output.Write(matrix ? "mode\tparameters\t" : "");
                output.WriteLine(internalTrace ? InternalHeader : OutputHeader);
            }
            ComparisonStep active = default;
            ProductRobotTrace? product = null;
            var tracks = new List<(string Prefix, RobotTrackingPipeline Tracker)>();
            foreach (var step in recording ?? ReadSteps(path))
            {
                active = step;
                if (step.Index == 1)
                {
                    commands?.Begin(step.Case);
                    product = needsProduct ? new ProductRobotTrace(commands) : null;
                    tracks.Clear();
                    foreach (var selection in combinations)
                    {
                        var mode = new RobotComparisonMode(selection, parameters == "aligned");
                        var prefix = matrix ? $"{mode.Label}\t{parameters}\t" : "";
                        var tracker = new RobotTrackingPipeline(mode.Compose(),
                            internalTrace ? row => WriteInternal(output, active, row) : null,
                            blocks ? new RobotBlockTape(output, mode, () => active) : null);
                        tracks.Add((prefix, tracker));
                    }
                }

                var (baseline, accepted) = product?.Step(step) ?? (null, Array.Empty<RobotSample>());
                if (includeProduct)
                {
                    WriteProduct(output, step, baseline, accepted, matrix ? "runtime\tsim\t" : "");
                }

                foreach (var (prefix, tracker) in tracks)
                {
                    tracker.Expire(step.QueryNs);
                    var (result, updates) = tracker.Step(step.QueryNs, step.Sample, accepted);
                    if (!internalTrace && !blocks)
                    {
                        WriteRows(output, step, result, updates, prefix);
                    }
                }
            }

            commands?.Finish(errors);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException
            or FormatException or OverflowException)
        {
            errors.WriteLine(ex.Message);
            return 2;
        }
    }

    private static IEnumerable<ComparisonStep> ReadSteps(string path)
    {
        using var file = File.OpenText(path);
        if (file.ReadLine() != InputHeader)
        {
            throw new InvalidDataException("比較入力のヘッダーが一致しません。");
        }

        ComparisonStep previous = default;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var line = 1;
        while (file.ReadLine() is { } row)
        {
            line++;
            var f = row.Split('\t');
            if (f.Length != 10 || string.IsNullOrWhiteSpace(f[0])
                || !int.TryParse(f[1], CultureInfo.InvariantCulture, out var index)
                || !long.TryParse(f[2], CultureInfo.InvariantCulture, out var sourceNs)
                || !long.TryParse(f[3], CultureInfo.InvariantCulture, out var queryNs)
                || !int.TryParse(f[4], CultureInfo.InvariantCulture, out var camera)
                || f[5] is not ("B" or "Y")
                || !uint.TryParse(f[6], CultureInfo.InvariantCulture, out var id)
                || !ReadNumber(f[7], out var x) || !ReadNumber(f[8], out var y) || !ReadNumber(f[9], out var angle)
                || queryNs < sourceNs || sourceNs < 0 || camera < -1 || (camera == -1) != (sourceNs == 0))
            {
                throw new InvalidDataException($"比較入力 {line} 行目の時刻、カメラ、機体または観測値が不正です。");
            }

            if (f[0] != previous.Case
                ? !names.Add(f[0]) || index != 1
                : index != previous.Index + 1 || queryNs < previous.QueryNs || previous.Team != f[5] || previous.Id != id)
            {
                throw new InvalidDataException($"比較入力 {line} 行目はケース、連番、照会時刻または機体が連続していません。");
            }

            RobotSample? sample = camera < 0 ? null : new(sourceNs, camera, new(x, y, 0, 0, angle, 0));
            previous = new ComparisonStep(f[0], index, queryNs, f[5], id, sample);
            yield return previous;
        }

        if (line == 1)
        {
            throw new InvalidDataException("比較入力に照会がありません。");
        }
    }

    private static bool ReadNumber(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private static string Format(Kinematics value) => FormattableString.Invariant(
        $"{value.X:R}\t{value.Y:R}\t{value.Vx:R}\t{value.Vy:R}\t{value.Angle:R}\t{value.Omega:R}");

    private static void WriteInternal(TextWriter output, ComparisonStep step, FilterTrace row)
    {
        var sample = row.Update.Observation;
        var noise = row.Noise;
        output.Write(FormattableString.Invariant(
            $"{step.Case}\t{step.Index}\t{sample.SourceNs}\t{step.QueryNs}\t{sample.Camera}\t{step.Team}\t{step.Id}\t{row.Filter}\t{row.Primary}\t{(row.Switched ? 1 : 0)}\t"));
        output.Write(FormattableString.Invariant(
            $"{row.Variance:R}\t{noise.Position * noise.Position:R}\t{noise.Position * noise.Speed:R}\t{noise.Speed * noise.Speed:R}\t"));
        output.WriteLine($"{Format(row.Update.Prior)}\t{Format(row.Update.Posterior)}");
    }

    private static void WriteRows(
        TextWriter output, ComparisonStep step, Kinematics? result, IReadOnlyList<Correction> updates, string prefix)
    {
        RobotSample? last = null;
        foreach (var update in updates)
        {
            last = update.Observation;
            WriteRow(output, step, last, "obs", update.Observation.Value, prefix);
            WriteRow(output, step, last, "pred", update.Prior, prefix);
            WriteRow(output, step, last, "post", update.Posterior, prefix);
        }

        WriteRow(output, step, last, result is null ? "absent" : "out", result.GetValueOrDefault(), prefix);
    }

    private static void WriteProduct(
        TextWriter output, ComparisonStep step, Kinematics? result, IReadOnlyList<RobotSample> samples, string prefix)
    {
        RobotSample? last = null;
        foreach (var sample in samples)
        {
            last = sample;
            WriteRow(output, step, last, "obs", sample.Value, prefix);
        }

        WriteRow(output, step, last, result is null ? "absent" : "out", result.GetValueOrDefault(), prefix);
    }

    private static void WriteRow(
        TextWriter output, ComparisonStep step, RobotSample? last, string stage, Kinematics value, string prefix)
    {
        output.Write(prefix);
        output.Write(FormattableString.Invariant(
            $"{step.Case}\t{step.Index}\t{last?.SourceNs ?? 0}\t{step.QueryNs}\t{last?.Camera ?? -1}\t{step.Team}\t{step.Id}\t{stage}\t"));
        output.WriteLine(Format(value));
    }
}
