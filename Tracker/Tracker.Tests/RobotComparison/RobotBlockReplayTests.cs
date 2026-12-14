using System.Text.Json.Nodes;
using Tracker.CaptureReplay;

namespace Tracker.Tests;

/// <summary>各ブロックの入出力を保存し、他の処理を動かさずに再計算できることを検証する。</summary>
public sealed class RobotBlockReplayTests
{
    /// <summary>非表示候補の更新を含め、1 行ずつ再計算すると記録時と同じ出力が得られる。</summary>
    [Theory]
    [InlineData("er", "native")]
    [InlineData("control", "aligned")]
    [InlineData("observation,velocity", "aligned")]
    public void EachRecordedBoundaryCanBeRunOnItsOwn(string parts, string parameters)
    {
        var tape = Record(parts, parameters);
        var replay = Replay(tape, "all");
        Assert.Equal(0, replay.Code);
        Assert.Equal(tape, replay.Output);
        foreach (var block in new[] { "observation", "prediction", "correction", "output" })
        {
            var rows = Lines(tape).Where(r => r["block"]!.GetValue<string>() == block);
            var one = rows.Last().ToJsonString() + Environment.NewLine;
            var isolated = Replay(one, block);
            Assert.Equal(0, isolated.Code);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(one), JsonNode.Parse(isolated.Output)));
        }
    }

    /// <summary>同じ系列で、予測の出力がそのまま補正の入力になり、補正後状態を選んで出力する。</summary>
    [Fact]
    public void PredictionAndCorrectionShareTheStateIncludingCovariance()
    {
        var tape = Lines(Record("er", "native")).ToArray();
        var count = 0;
        for (var i = 0; i < tape.Length; i++)
        {
            if (tape[i]["block"]!.GetValue<string>() != "prediction")
            {
                continue;
            }
            Assert.Equal("correction", tape[i + 1]["block"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(tape[i]["output"], tape[i + 1]["input"]));
            count++;
        }

        Assert.Equal(42, count);
        Assert.Contains(tape, r => r["block"]!.GetValue<string>() == "output" && r["output"] is null);
        Assert.True(JsonNode.DeepEquals(tape[2]["output"], tape[3]["input"]!["track"]));
    }

    /// <summary>単体で別方式に差し替えても、入力値や候補の順序が巻き戻らないことを検証する。</summary>
    [Theory]
    [InlineData("observation")]
    [InlineData("prediction")]
    [InlineData("correction")]
    [InlineData("output")]
    public void SwitchingOneBlockPreservesItsRecordedInputs(string block)
    {
        var tape = Record("er", "native");
        var original = Lines(tape).Where(r => r["block"]!.GetValue<string>() == block).ToArray();
        var changed = Replay(tape, block, "--parts", "control");
        Assert.Equal(0, changed.Code);
        Assert.Contains("最初の差", changed.Errors);
        var rows = Lines(changed.Output).ToArray();
        Assert.Equal(original.Length, rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.True(JsonNode.DeepEquals(original[i]["input"], rows[i]["input"]));
            Assert.True(JsonNode.DeepEquals(original[i]["sequence"], rows[i]["sequence"]));
        }
    }

    /// <summary>同じ補正前状態から、選択した成分だけが ER 方式に変わることを確かめる。</summary>
    [Fact]
    public void CorrectionCanSwitchPositionVelocityAndCovarianceIndependently()
    {
        var correction = Lines(Record("er", "native")).First(row => row["block"]!.GetValue<string>() == "correction");
        var input = correction["input"]!;
        input["measurement"]!["x"] = 100;
        input["previous_ns"] = 80_000_000;
        input["prior"]!["x"]!["cross"] = 12_000;
        var line = correction.ToJsonString();

        var duck = Axis("control");
        var er = Axis("er");
        Assert.Equal(100d, duck["position"]!.GetValue<double>());
        Assert.NotEqual(100d, er["position"]!.GetValue<double>());
        Assert.Equal(5000d, duck["velocity"]!.GetValue<double>());
        Assert.NotEqual(5000d, er["velocity"]!.GetValue<double>());
        Assert.NotEqual(0d, er["cross"]!.GetValue<double>());
        foreach (var choice in new[] { "position", "velocity", "variance" })
        {
            var mixed = Axis(choice);
            foreach (var key in new[] { "position", "velocity", "position_variance", "velocity_variance", "cross" })
            {
                var component = key is "position" or "velocity" ? key : "variance";
                var expected = choice == component ? er : duck;
                Assert.True(JsonNode.DeepEquals(expected[key], mixed[key]), $"{choice}: {key}");
            }
        }

        JsonNode Axis(string parts)
        {
            var result = Replay(line, "correction", "--parts", parts);
            Assert.True(result.Code == 0, result.Errors);
            return JsonNode.Parse(result.Output)!["output"]!["estimate"]!["x"]!;
        }
    }

    /// <summary>期待値が壊れていたら差のあった位置を示し、候補のない状態からの復元要求は拒否する。</summary>
    [Fact]
    public void VerifierRejectsBadExpectedOutputAndMissingHistory()
    {
        var first = Lines(Record("er", "native")).First();
        first["output"] = new JsonArray();
        var different = Replay(first.ToJsonString(), "observation");
        Assert.Equal(1, different.Code);
        Assert.Contains("backfill step=1 seq=1 observation", different.Errors);

        var unsupported = Replay(Record("control", "native"), "observation", "--parts", "er");
        Assert.Equal(2, unsupported.Code);
        Assert.Contains("復元できません", unsupported.Errors);
    }

    /// <summary>欠落した状態をゼロ扱いせず、時刻の不一致や二重定義も入力エラーにする。</summary>
    [Fact]
    public void InvalidStateOrClockIsNotSilentlyDefaulted()
    {
        var tape = Lines(Record("er", "native")).ToArray();
        var observation = tape[0].ToJsonString();
        var duplicate = observation.Replace("\"step\":1,", "\"step\":1,\"step\":1,", StringComparison.Ordinal);
        Assert.Equal(2, Replay(duplicate, "all").Code);
        tape[0]["input"]!["product"] = null;
        Assert.Equal(2, Replay(tape[0].ToJsonString(), "all").Code);

        var prediction = tape[1];
        prediction["query_ns"] = 100_000_001;
        Assert.Equal(2, Replay(observation + Environment.NewLine + prediction.ToJsonString(), "all").Code);
        prediction["input"]!["sample"]!["source_ns"] = 101_000_000;
        Assert.Equal(2, Replay(prediction.ToJsonString(), "prediction").Code);

        var correction = tape[2];
        correction["input"]!["previous"]!.AsObject().Remove("vx");
        Assert.Equal(2, Replay(correction.ToJsonString(), "correction").Code);
    }

    /// <summary>同じ候補の二重登録や未発行の番号、未来の主カメラ時刻を観測選択に渡さない。</summary>
    [Fact]
    public void ObservationRejectsDuplicateOrImpossibleCandidateHistory()
    {
        var row = Lines(Record("er", "native")).First(r => r["input"]!["candidates"] is JsonArray { Count: > 0 });
        AssertBadInput(row, i => i["candidates"]!.AsArray().Add(i["candidates"]![0]!.DeepClone()));
        AssertBadInput(row, i => i["candidates"]![0]!["filter"] = 0);
        AssertBadInput(row, i => i["candidates"]![0]!["filter"] = i["next_filter"]!.GetValue<int>());
        AssertBadInput(row, i => i["candidates"]![0]!["primary"] = -1);
        AssertBadInput(row, i => i["candidates"]![0]!["last_primary_ns"] = -1);
        AssertBadInput(row, i => i["candidates"]![0]!["last_primary_ns"] = row["query_ns"]!.GetValue<long>() + 1);
    }

    /// <summary>確定した候補の番号・時刻と、出力対象に紐づく公開観測の有無を検査する。</summary>
    [Fact]
    public void PublishedTrackRequiresValidIdentityAndUpdateTime()
    {
        var tape = Lines(Record("er", "native")).ToArray();
        var row = tape.First(r => r["input"]!["published"] is JsonArray { Count: > 0 });
        AssertBadInput(row, i => i["track"]!["filter"] = 0);
        AssertBadInput(row, i => i["track"]!["primary"] = -1);
        AssertBadInput(row, i => i["track"]!["updated_ns"] = -1);
        AssertBadInput(row, i => i["track"]!["updated_ns"] = 0);
        AssertBadInput(row, i => i["track"]!["updated_ns"] = row["query_ns"]!.GetValue<long>() + 1);
        AssertBadInput(row, i => i["track"] = null);
        foreach (var block in new[] { "prediction", "correction" })
        {
            AssertBadInput(tape.First(r => r["block"]!.GetValue<string>() == block), i => i["previous_ns"] = 0);
        }
    }

    private static void AssertBadInput(JsonNode row, Action<JsonNode> edit)
    {
        var copy = row.DeepClone();
        edit(copy["input"]!);
        var result = Replay(copy.ToJsonString(), "all");
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Output);
    }

    private static IEnumerable<JsonNode> Lines(string tape) =>
        tape.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!);

    private static string Record(string parts, string parameters)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var path = Path.Combine(AppContext.BaseDirectory, "RobotComparison", "candidates.tsv");
        var code = CaptureReplayCommand.Run(
            ["compare-robots", path, "--parts", parts, "--parameters", parameters, "--trace", "blocks"], output, errors);
        Assert.True(code == 0, errors.ToString());
        return output.ToString();
    }

    private static (int Code, string Output, string Errors) Replay(string tape, string block, params string[] flags)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, tape);
            using var output = new StringWriter();
            using var errors = new StringWriter();
            var code = CaptureReplayCommand.Run(["compare-robots", path, "--block", block, .. flags], output, errors);
            return (code, output.ToString(), errors.ToString());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
