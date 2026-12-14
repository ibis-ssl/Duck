using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tracker.Core;
using Tracker.Core.Robots;

namespace Tracker.CaptureReplay;

// 出力とともに計算直前の入力を残す。直前までの別方式の状態を再構成せず、1 行だけでも照合できる。
internal sealed class RobotBlockTape(TextWriter destination, RobotComparisonMode mode, Func<ComparisonStep> active) : IRobotBlockTrace
{
    private const string Format = "duck.robot-block.v2/ssl-mm-rad-ns";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        // record struct の欠落項目を 0 や null に補うと、実測 0 と区別できなくなる。
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            foreach (var property in info.Properties)
            {
                property.IsRequired = true;
            }
        }),
        RespectNullableAnnotations = true,
    };

    private readonly record struct Row(
        string Schema, string Case, int Step, long QueryNs, string Team, uint Id, long Sequence,
        string Block, string Parts, string Parameters, JsonElement Input, JsonElement Output);

    private long sequence;

    /// <summary>一つの計算に渡した入力と結果を同じ行に記録する。</summary>
    public void Write<TInput, TResult>(string block, TInput input, TResult result)
    {
        var step = active();
        var row = new Row(Format, step.Case, step.Index, step.QueryNs, step.Team, step.Id, ++sequence,
            block, mode.Label, mode.Aligned ? "aligned" : "native",
            JsonSerializer.SerializeToElement(input, Json), JsonSerializer.SerializeToElement(result, Json));
        destination.WriteLine(JsonSerializer.Serialize(row, Json));
    }

    internal static int Replay(string path, string block, string[] options, TextWriter output, TextWriter errors)
    {
        if (block is not ("observation" or "prediction" or "correction" or "output" or "all"))
        {
            throw new InvalidDataException("ブロックは observation、prediction、correction、output、all から指定してください。");
        }

        RobotTrackingParts? replacement = options switch
        {
            [] => null,
            ["--parts", var parts] => RobotComparisonMode.Parse(parts),
            _ => throw new InvalidDataException("単体再生の追加指定は --parts のみです。"),
        };

        long checkedRows = 0;
        long changedRows = 0;
        var cases = new HashSet<string>(StringComparer.Ordinal);
        Row? previous = null;
        foreach (var line in File.ReadLines(path))
        {
            var row = JsonSerializer.Deserialize<Row>(line, Json);
            if (row.Schema != Format || row.Team is not ("Y" or "B") || row.Step < 1 || row.Sequence < 1
                || row.QueryNs < 0 || string.IsNullOrWhiteSpace(row.Case)
                || row.Parameters is not ("native" or "aligned")
                || row.Block is not ("observation" or "prediction" or "correction" or "output")
                || (previous is { } last && last.Case == row.Case
                    ? row.Team != last.Team || row.Id != last.Id || row.Sequence <= last.Sequence
                        || row.Step < last.Step || row.QueryNs < last.QueryNs
                        || (row.Step == last.Step && row.QueryNs != last.QueryNs)
                    : !cases.Add(row.Case)))
            {
                throw new InvalidDataException($"単体再生の形式または順序が不正です: {row.Case}/{row.Sequence}");
            }

            previous = row;
            if (block != "all" && block != row.Block)
            {
                continue;
            }

            var original = RobotComparisonMode.Parse(row.Parts);
            var replay = new RobotComparisonMode(replacement ?? original, row.Parameters == "aligned");
            var actual = Recalculate(row, replay.Compose());
            checkedRows++;
            if (!JsonElement.DeepEquals(actual, row.Output))
            {
                if (changedRows++ == 0)
                {
                    errors.WriteLine($"最初の差: {row.Case} step={row.Step} seq={row.Sequence} {row.Block}");
                }
            }

            output.WriteLine(JsonSerializer.Serialize(row with { Parts = replay.Label, Output = actual }, Json));
        }

        if (checkedRows == 0)
        {
            throw new InvalidDataException("該当する処理の入力がありません。");
        }

        errors.WriteLine($"単体再生: {checkedRows} 行、差分 {changedRows} 行");
        return replacement is null && changedRows > 0 ? 1 : 0;
    }

    private static JsonElement Recalculate(Row row, RobotTrackingBlocks blocks)
    {
        var input = row.Input;
        bool Valid(RobotSample sample) =>
            sample.Camera >= 0 && sample.SourceNs > 0 && sample.SourceNs <= row.QueryNs;

        bool ValidTrack(int filter, int primary, long updatedNs) =>
            filter >= 1 && primary >= 0 && updatedNs > 0 && updatedNs <= row.QueryNs;

        bool ValidCandidates(ObservationInput observations)
        {
            // 製品の観測列だけを記録した場合、候補の一覧はない。
            if (observations.Candidates is null)
            {
                return true;
            }

            var ids = new HashSet<int>();
            foreach (var candidate in observations.Candidates)
            {
                // 未更新の主カメラに限り、最後の撮影時刻は 0 で表す。
                if (candidate.Filter < 1 || candidate.Filter >= observations.NextFilter || !ids.Add(candidate.Filter)
                    || candidate.Primary < 0 || candidate.LastPrimaryNs < 0 || candidate.LastPrimaryNs > row.QueryNs)
                {
                    return false;
                }
            }
            return true;
        }

        void ValidateState(int filter, int primary, long lastNs, RobotSample sample)
        {
            if (!ValidTrack(filter, primary, lastNs) || !Valid(sample))
            {
                throw new InvalidDataException("予測・補正に渡す候補、カメラまたは撮影時刻が不正です。");
            }
        }

        switch (row.Block)
        {
            case "observation":
                var observations = input.Deserialize<ObservationInput>(Json);
                if ((observations.Incoming is { } incoming && !Valid(incoming))
                    || observations.NextFilter < 1 || observations.PreviousCameraNs < 0
                    || observations.PreviousCameraNs > row.QueryNs || !observations.Product.All(Valid)
                    || !ValidCandidates(observations))
                {
                    throw new InvalidDataException("観測選択に渡す候補または撮影時刻が不正です。");
                }
                return JsonSerializer.SerializeToElement(blocks.Observation.Run(observations), Json);
            case "prediction":
                var state = input.Deserialize<PredictionInput>(Json);
                ValidateState(state.Filter, state.Primary, state.PreviousNs, state.Sample);
                return JsonSerializer.SerializeToElement(blocks.Prediction.Run(state), Json);
            case "correction":
                var prediction = input.Deserialize<Prediction>(Json);
                ValidateState(prediction.Filter, prediction.Primary, prediction.PreviousNs, prediction.Sample);
                return JsonSerializer.SerializeToElement(blocks.Correction.Run(prediction), Json);
            case "output":
                var read = input.Deserialize<OutputInput>(Json);
                if (read.QueryNs != row.QueryNs || !read.Published.All(Valid)
                    || (read.Track is { } track
                        ? !ValidTrack(track.Filter, track.Primary, track.UpdatedNs)
                        : read.Published.Count != 0))
                {
                    throw new InvalidDataException("出力候補、撮影時刻または照会時刻が不正です。");
                }
                return JsonSerializer.SerializeToElement(blocks.Output.Run(read), Json);
            default:
                throw new InvalidDataException("未知のブロックです。");
        }
    }
}
