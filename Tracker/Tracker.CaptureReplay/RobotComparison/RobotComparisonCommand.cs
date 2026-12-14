using System.Globalization;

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
            var internalTrace = args is [.., "--trace", "internal"];
            if (internalTrace)
            {
                args = args[..^2];
            }

            if (args is not [var path, "--parts", "er", "--parameters", "native"])
            {
                errors.WriteLine("compare-robots 入力.tsv --parts er --parameters native [--trace internal]");
                return 2;
            }

            output.WriteLine(internalTrace ? InternalHeader : OutputHeader);
            ComparisonStep active = default;
            RobotComparisonTracker? tracker = null;
            foreach (var step in ReadSteps(path))
            {
                active = step;
                if (step.Index == 1)
                {
                    tracker = new RobotComparisonTracker(internalTrace ? row => WriteInternal(output, active, row) : null);
                }

                var (result, updates) = tracker!.Step(step.QueryNs, step.Sample);
                if (!internalTrace)
                {
                    WriteRows(output, step, result, updates);
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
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
        TextWriter output, ComparisonStep step, Kinematics? result, IReadOnlyList<Correction> updates)
    {
        RobotSample? last = null;
        foreach (var update in updates)
        {
            last = update.Observation;
            Write("obs", update.Observation.Value);
            Write("pred", update.Prior);
            Write("post", update.Posterior);
        }

        Write(result is null ? "absent" : "out", result.GetValueOrDefault());

        void Write(string stage, Kinematics value)
        {
            output.Write(FormattableString.Invariant(
                $"{step.Case}\t{step.Index}\t{last?.SourceNs ?? 0}\t{step.QueryNs}\t{last?.Camera ?? -1}\t{step.Team}\t{step.Id}\t{stage}\t"));
            output.WriteLine(Format(value));
        }
    }
}
