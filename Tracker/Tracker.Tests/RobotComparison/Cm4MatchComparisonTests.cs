using System.Buffers.Binary;
using System.Text.Json;
using Google.Protobuf;
using Tracker.CaptureReplay;
using Tracker.Core;

namespace Tracker.Tests;

/// <summary>試合の時刻のずれ、機体ごとの指令、物理位置を含むデータから実際の比較コマンドを実行する。</summary>
public sealed class Cm4MatchComparisonTests
{
    /// <summary>同じ連番の黄2台を別々に扱い、時計を合わせた位置と指令に反して動かない時間を確認する。</summary>
    [Fact]
    public void ClockAndRobotIdsAreMatchedBeforeScoring()
    {
        var (code, json, error) = Run();
        Assert.True(code == 0, error + json);
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.True(root.GetProperty("comparable").GetBoolean());
        Assert.Equal(0, root.GetProperty("wireJitterP95Ms").GetDouble());
        Assert.Equal(2, root.GetProperty("cameras").GetInt32());
        Assert.Equal(0, root.GetProperty("breaks").GetInt32());
        Assert.True(root.GetProperty("registered").GetInt32() > root.GetProperty("commandPackets").GetInt32());
        Assert.True(root.GetProperty("changed").GetInt32() > 0);
        var result = root.GetProperty("results");
        Assert.True(result.GetProperty("scoredWithCommandEffect").GetInt32() > 0);
        Assert.InRange(result.GetProperty("alignedRmsMm").GetDouble(), 0, 0.01);
        Assert.True(result.GetProperty("unalignedRmsMm").GetDouble() > 20);
        foreach (var step in new[] { "start", "turn", "brake", "stop", "opposed" })
        {
            Assert.True(result.GetProperty(step).GetProperty("count").GetInt32() > 0, step + json);
        }
        Assert.Contains("lagMs", json);
        Assert.DoesNotContain("payload", json);
    }

    /// <summary>16 ms 間隔の撮影をまとめても、等速で進む機体を 16 mm 先行していると誤判定しない。</summary>
    [Fact]
    public void RobotOutputIsScoredAtTheLastCaptureOfTheGroup()
    {
        var (code, json, error) = Run("steady");
        Assert.True(code == 0, error + json);
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        var baseline = root.GetProperty("results").GetProperty("all").GetProperty("baseline");
        Assert.InRange(baseline.GetProperty("rmsPositionMm").GetDouble(), 0, 2);
        Assert.True(root.GetProperty("groupedOutputs").GetInt32() > 50);
        Assert.Equal(16, root.GetProperty("meanOutputOffsetMs").GetDouble());
    }

    /// <summary>既知の加速度に対する速度の遅れを符号付きで測り、一度の外れと元の位置への復帰を数える。</summary>
    [Fact]
    public void DelayIsComparedToTheIndependentTrajectoryNotProcessingTime()
    {
        var scores = new Cm4MatchScores();
        var robot = new Cm4MatchScores.Robot();
        for (int ms = 0; ms <= 2400; ms += 8)
        {
            var feedback = new byte[128];
            (feedback[0], feedback[1], feedback[2], feedback[3]) = (0xab, 0xea, 10, (byte)(ms / 8));
            BinaryPrimitives.WriteSingleLittleEndian(feedback.AsSpan(44), ms * ms / 2_000_000f);
            robot.Reference.Add(ms * 1_000_000L, feedback);
        }
        for (int ms = 800; ms <= 2000; ms += 16)
        {
            var x = ms * ms / 2000d;
            scores.Add(robot, ms * 1_000_000L, null,
                new TrackedRobotState { XMm = x + (ms == 1200 ? 250 : 0), VXMmPerS = ms - 48 },
                new TrackedRobotState { XMm = x, VXMmPerS = ms + 16 }, null);
        }
        var result = JsonSerializer.SerializeToElement(scores.Result()).GetProperty("all");
        Assert.Equal(48, result.GetProperty("baseline").GetProperty("lagMs").GetInt32());
        Assert.Equal(-16, result.GetProperty("controlled").GetProperty("lagMs").GetInt32());
        Assert.Equal(2, result.GetProperty("baseline").GetProperty("jumps").GetInt32());
        var steps = JsonSerializer.SerializeToElement(scores.Result()).GetProperty("allOutputSteps");
        Assert.Equal(2, steps.GetProperty("over100Baseline").GetInt32());
        Assert.Equal(0, steps.GetProperty("over100Controlled").GetInt32());
        Assert.Equal(0, result.GetProperty("controlled").GetProperty("jumps").GetInt32());
    }

    /// <summary>微小な位置の丸めがあっても、等速運動から遅れの符号や大きさを断定しない。</summary>
    [Theory]
    [InlineData(0d)]
    [InlineData(0.0001)]
    [InlineData(0.0002)]
    public void ConstantSpeedCannotIdentifyDelay(double offsetMm)
    {
        var scores = new Cm4MatchScores();
        var robot = new Cm4MatchScores.Robot();
        for (var ms = 0; ms <= 2400; ms += 8)
        {
            var feedback = new byte[128];
            (feedback[0], feedback[1], feedback[2], feedback[3]) = (0xab, 0xea, 10, (byte)(ms / 8));
            BinaryPrimitives.WriteSingleLittleEndian(feedback.AsSpan(44), (float)((ms + offsetMm) / 1000));
            robot.Reference.Add(ms * 1_000_000L, feedback);
        }
        for (var ms = 800; ms <= 2000; ms += 16)
        {
            scores.Add(robot, ms * 1_000_000L, null,
                new TrackedRobotState { XMm = ms - 48, VXMmPerS = 1000 },
                new TrackedRobotState { XMm = ms + 16, VXMmPerS = 1000 }, null);
        }
        var all = JsonSerializer.SerializeToElement(scores.Result()).GetProperty("all");
        Assert.Equal(JsonValueKind.Null, all.GetProperty("baseline").GetProperty("lagMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, all.GetProperty("controlled").GetProperty("lagMs").ValueKind);
    }

    /// <summary>指令に反して動かない機体の速度誤差は、短い中断をまたいで合算しない。</summary>
    [Fact]
    public void FalseMotionEndsWhenTheErrorOrCommandDisappears()
    {
        var scores = new Cm4MatchScores();
        var robot = new Cm4MatchScores.Robot();
        for (int ms = 0; ms <= 1000; ms += 8)
        {
            var feedback = new byte[128];
            (feedback[0], feedback[1], feedback[2], feedback[3]) = (0xab, 0xea, 10, (byte)(ms / 8));
            robot.Reference.Add(ms * 1_000_000L, feedback);
        }
        for (int ms = 200; ms <= 600; ms += 20)
        {
            scores.Add(robot, ms * 1_000_000L, ms == 320 ? null : 500,
                new TrackedRobotState(), new TrackedRobotState { VXMmPerS = ms == 440 ? 0 : 180 }, null);
        }
        var result = JsonSerializer.SerializeToElement(scores.Result());
        var slow = result.GetProperty("slowDespiteCommand");
        Assert.Equal(20, slow.GetProperty("samples").GetInt32());
        Assert.Equal(0, slow.GetProperty("longestBaselineErrorMs").GetDouble());
        Assert.Equal(140, slow.GetProperty("longestControlledErrorMs").GetDouble());
        Assert.Equal(8, result.GetProperty("opposed").GetProperty("count").GetInt32());
    }

    /// <summary>位置通知が一度だけ欠けたときに、その前後をつないで人工的な速度を作らない。</summary>
    [Fact]
    public void AFeedbackGapExcludesTheWholeLagWindow()
    {
        using var complete = JsonDocument.Parse(Run().Json);
        using var gapped = JsonDocument.Parse(Run("gap").Json);
        Assert.Equal(1, gapped.RootElement.GetProperty("breaks").GetInt32());
        Assert.True(gapped.RootElement.GetProperty("results").GetProperty("scored").GetInt32()
            < complete.RootElement.GetProperty("results").GetProperty("scored").GetInt32());
    }

    /// <summary>複数の IPv4 断片に分かれた撮影も、分割前と同一の機体・時刻・採点結果に戻る。</summary>
    [Fact]
    public void FragmentedVisionProducesExactlyTheSameComparison()
    {
        var whole = Run();
        var parts = Run("fragmented");
        Assert.True(parts.Code == 0, parts.Error);
        Assert.Equal(whole.Json, parts.Json);
    }

    /// <summary>断片が欠けた、重複した、または別の送信元・識別子を持つ撮影を補完せずに拒否する。</summary>
    /// <param name="defect">分割した撮影に加える不整合。</param>
    [Theory]
    [InlineData("fragmentHeadOnly")]
    [InlineData("fragmentTailOnly")]
    [InlineData("fragmentDuplicate")]
    [InlineData("fragmentOverlap")]
    [InlineData("fragmentGap")]
    [InlineData("fragmentOtherSource")]
    [InlineData("fragmentOtherId")]
    [InlineData("fragmentWrongPort")]
    [InlineData("fragmentTimeReverse")]
    [InlineData("fragmentOverdue")]
    [InlineData("fragmentLastMissing")]
    [InlineData("fragmentNonMulticast")]
    public void BrokenFragmentsFailBeforeScoring(string defect)
    {
        var result = Run(defect);
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Json);
        Assert.Contains("断片", result.Error);
        Assert.DoesNotContain("224.5.", result.Error);
    }

    /// <summary>採点時刻では失効済みでも、同じ機体の推定状態に残る指令の差は比較できる。</summary>
    /// <param name="mode">単発指令または撮影の間で失効する間欠指令。</param>
    [Theory]
    [InlineData("expiredCommand")]
    [InlineData("intermittentCommand")]
    public void ScoredEffectOutlivesCommandFreshness(string mode)
    {
        var (code, json, error) = Run(mode);
        Assert.True(code == 0, error + json);
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.True(root.GetProperty("comparable").GetBoolean());
        var scores = root.GetProperty("results");
        Assert.Equal(136, scores.GetProperty("scored").GetInt32());
        Assert.Equal(0, scores.GetProperty("scoredWithCommand").GetInt32());
        Assert.True(scores.GetProperty("scoredWithCommandEffect").GetInt32() > 0);
    }

    /// <summary>別の撮影条件、対応しない位置、指令なし、破損したパケットは有効な比較として報告しない。</summary>
    /// <param name="defect">比較が成立しない条件。</param>
    [Theory]
    [InlineData("processing")]
    [InlineData("wrongClock")]
    [InlineData("noCommands")]
    [InlineData("afterVision")]
    [InlineData("unscoredCommand")]
    [InlineData("otherRobotCommand")]
    [InlineData("unmatchedCommand")]
    [InlineData("incomplete")]
    [InlineData("wrongTeam")]
    public void InvalidMatchIsRejected(string defect)
    {
        var result = Run(defect);
        Assert.Equal(2, result.Code);
        Assert.NotEmpty(result.Error);
        if (defect is "wrongClock" or "noCommands" or "afterVision" or "unscoredCommand" or "otherRobotCommand" or "unmatchedCommand")
        {
            using var diagnostic = JsonDocument.Parse(result.Json);
            Assert.False(diagnostic.RootElement.GetProperty("comparable").GetBoolean());
            if (defect is "afterVision" or "unscoredCommand" or "otherRobotCommand")
            {
                var root = diagnostic.RootElement;
                Assert.True(root.GetProperty("registered").GetInt32() > 0);
                if (defect == "otherRobotCommand") Assert.True(root.GetProperty("changed").GetInt32() > 0);
                Assert.Equal(0, root.GetProperty("results").GetProperty("scoredWithCommandEffect").GetInt32());
                Assert.True(root.GetProperty("results").GetProperty("scored").GetInt32() > 0);
            }
        }
    }

    /// <summary>同じ試合の既存採点を変えず、1機体の片側欠測・両側欠測・復帰を別に数える。</summary>
    [Theory]
    [InlineData("cameraGap0")]
    [InlineData("cameraGap1")]
    public void MatchCameraCoverageSeparatesMissingAndReturnedCameras(string input)
    {
        var plain = Run(input);
        var classified = Run(input, cameraCoverage: true);
        Assert.Equal(0, plain.Code);
        Assert.Equal(0, classified.Code);
        using var before = JsonDocument.Parse(plain.Json);
        using var after = JsonDocument.Parse(classified.Json);
        Assert.False(before.RootElement.TryGetProperty("cameraCoverage", out _));
        Assert.Equal(before.RootElement.GetProperty("results").GetRawText(), after.RootElement.GetProperty("results").GetRawText());
        var coverage = after.RootElement.GetProperty("cameraCoverage");
        Assert.True(Count("bothFresh") > 0);
        Assert.True(Count("primaryMissing") > 0);
        Assert.True(Count("bothMissing") > 0);
        Assert.True(Count("primaryReturned") > 0);
        Assert.True(coverage.GetProperty("primaryMissing").GetProperty("maxSelectedPrimaryAgeMs").GetDouble() >= 42);
        Assert.True(coverage.GetProperty("primaryMissing").GetProperty("maxCorrectionAgeMs").GetDouble() >= 0);
        Assert.Equal(after.RootElement.GetProperty("onlyBaseline").GetInt32(),
            coverage.EnumerateObject().Sum(p => p.Value.GetProperty("onlyBaseline").GetInt32()));
        Assert.Equal(after.RootElement.GetProperty("onlyControlled").GetInt32(),
            coverage.EnumerateObject().Sum(p => p.Value.GetProperty("onlyControlled").GetInt32()));
        Assert.Equal(after.RootElement.GetProperty("results").GetProperty("scored").GetInt32(),
            coverage.EnumerateObject().Sum(p => p.Value.GetProperty("all").GetProperty("count").GetInt32()));

        int Count(string phase) => coverage.GetProperty(phase).GetProperty("all").GetProperty("count").GetInt32();
    }

    /// <summary>主カメラ欠測と発進が重なった場合だけ、欠測中の発進として採点する。</summary>
    [Theory]
    [InlineData("cameraStart", "primaryMissing")]
    [InlineData("cameraSecondary", "secondaryMissing")]
    public void MatchScoresStartsInTheRightMissingCameraCategory(string input, string phase)
    {
        var result = Run(input, cameraCoverage: true);
        Assert.Equal(0, result.Code);
        using var data = JsonDocument.Parse(result.Json);
        var coverage = data.RootElement.GetProperty("cameraCoverage");
        var category = coverage.GetProperty(phase);
        var missing = category.GetProperty("start");
        Assert.True(missing.GetProperty("count").GetInt32() > 0);
        Assert.True(category.GetProperty("startsWithMovingCommand").GetInt32() > 0);
        Assert.True(double.IsFinite(missing.GetProperty("controlled").GetProperty("rmsVelocityMmS").GetDouble()));
        var opposite = phase == "primaryMissing" ? "secondaryMissing" : "primaryMissing";
        Assert.Equal(0, coverage.GetProperty(opposite).GetProperty("start").GetProperty("count").GetInt32());
    }

    /// <summary>カメラが1台しか見ていない記録には、片側欠測や復帰を作らない。</summary>
    [Fact]
    public void OneCameraIsNotMistakenForOneCameraMissing()
    {
        var result = Run("oneCamera", cameraCoverage: true);
        Assert.Equal(0, result.Code);
        using var data = JsonDocument.Parse(result.Json);
        var coverage = data.RootElement.GetProperty("cameraCoverage");
        Assert.Equal(0, coverage.GetProperty("primaryMissing").GetProperty("paired").GetInt32());
        Assert.Equal(0, coverage.GetProperty("primaryReturned").GetProperty("paired").GetInt32());
        Assert.True(coverage.GetProperty("unknown").GetProperty("paired").GetInt32() > 0);
    }

    /// <summary>同じ番号が1枚に重複しても、欠測した側の観測を復活させない。</summary>
    [Fact]
    public void AmbiguousRobotDetectionDoesNotRefreshCamera()
    {
        var without = Run("cameraGap0", cameraCoverage: true);
        var duplicates = Run("cameraDuplicate", cameraCoverage: true);
        Assert.Equal(0, without.Code);
        Assert.Equal(0, duplicates.Code);
        using var a = JsonDocument.Parse(without.Json);
        using var b = JsonDocument.Parse(duplicates.Json);
        Assert.Equal(a.RootElement.GetProperty("cameraCoverage").GetRawText(),
            b.RootElement.GetProperty("cameraCoverage").GetRawText());
    }

    /// <summary>欠測区分を追加しても、撮影と物理位置の時刻が合わない入力を採点済みとしない。</summary>
    [Fact]
    public void CameraCoverageDoesNotOverrideTheClockCheck()
    {
        var result = Run("wrongClock", cameraCoverage: true);
        Assert.Equal(2, result.Code);
        using var data = JsonDocument.Parse(result.Json);
        Assert.False(data.RootElement.GetProperty("comparable").GetBoolean());
    }

    /// <summary>欠測より前に動き始めた場合と、主カメラが戻ったあとに動き始めた場合を発進点に数えない。</summary>
    [Theory]
    [InlineData("gapAfterMotion", 1)]
    [InlineData("gapBeforeMotion", 2)]
    public void SamplesAroundTheStartAreNotOnsetsDuringCameraLoss(string fixture, int oldCount)
    {
        var result = Run(fixture, cameraCoverage: true);
        Assert.Equal(0, result.Code);
        using var data = JsonDocument.Parse(result.Json);
        var missing = data.RootElement.GetProperty("cameraCoverage").GetProperty("primaryMissing");
        Assert.Equal(oldCount, missing.GetProperty("start").GetProperty("count").GetInt32());
        Assert.Equal(oldCount, missing.GetProperty("startsWithMovingCommand").GetInt32());
        Assert.Equal(0, missing.GetProperty("onsets").GetProperty("confirmed").GetInt32());
        Assert.Equal(0, missing.GetProperty("onsets").GetProperty("firstOutput").GetProperty("count").GetInt32());
    }

    /// <summary>物理位置の発進区間全体が主側欠測に入るときだけ1回と数え、後着の指令は発進に結びつけない。</summary>
    [Theory]
    [InlineData("onsetInGap", 1, 1)]
    [InlineData("onsetInGapLateCommand", 1, 0)]
    [InlineData("onsetStraddlesGap", 0, 0)]
    [InlineData("onsetCreptBeforeGap", 0, 0)]
    [InlineData("onsetBothGap", 0, 0)]
    [InlineData("onsetReturnsInside", 0, 0)]
    public void OnsetNeedsCoverageAcrossThePhysicalStartBracket(string fixture, int expected, int withCommand)
    {
        var result = Run(fixture, cameraCoverage: true);
        Assert.Equal(0, result.Code);
        using var data = JsonDocument.Parse(result.Json);
        var missing = data.RootElement.GetProperty("cameraCoverage").GetProperty("primaryMissing");
        var onsets = missing.GetProperty("onsets");
        Assert.Equal(expected, onsets.GetProperty("confirmed").GetInt32());
        Assert.Equal(withCommand, onsets.GetProperty("withMovingCommand").GetInt32());
        Assert.Equal(expected, onsets.GetProperty("firstOutput").GetProperty("count").GetInt32());
    }

    /// <summary>移動指令があった発進と初回出力を採点できた発進が同じときだけ、指令付きの誤差を出す。</summary>
    [Theory]
    [InlineData("mixedOnsetMissingCommandTruth", 1, 0)]
    [InlineData("mixedOnsetMissingOtherTruth", 1, 1)]
    [InlineData("mixedOnsetBothScorable", 2, 1)]
    public void MovingCommandAndScorableFirstOutputMustBelongToTheSameOnset(string fixture, int allScored, int commandScored)
    {
        var result = Run(fixture, cameraCoverage: true);
        Assert.True(result.Code == 0, result.Error + result.Json);
        using var document = JsonDocument.Parse(result.Json);
        var root = document.RootElement;
        Assert.True(root.GetProperty("comparable").GetBoolean());
        var onsets = root.GetProperty("cameraCoverage").GetProperty("primaryMissing").GetProperty("onsets");
        Assert.Equal(2, onsets.GetProperty("confirmed").GetInt32());
        Assert.Equal(1, onsets.GetProperty("withMovingCommand").GetInt32());
        var firstOutput = onsets.GetProperty("firstOutput");
        Assert.Equal(allScored, firstOutput.GetProperty("count").GetInt32());

        // 真値欠落ありの2例はここまで同じ。採点できた機体と移動指令があった機体を確かめる。
        var withCommand = onsets.GetProperty("firstOutputWithMovingCommand");
        Assert.Equal(commandScored, withCommand.GetProperty("count").GetInt32());
        if (commandScored == 0)
        {
            Assert.Equal(JsonValueKind.Null, withCommand.GetProperty("baseline").ValueKind);
            Assert.Equal(JsonValueKind.Null, withCommand.GetProperty("controlled").ValueKind);
        }
        else
        {
            var onlyMovingCommandWasScorable = allScored == commandScored ? firstOutput : ReadCommandOnlyResult();
            Assert.Equal(onlyMovingCommandWasScorable.GetRawText(), withCommand.GetRawText());
            Assert.True(double.IsFinite(withCommand.GetProperty("controlled").GetProperty("rmsVelocityMmS").GetDouble()));
        }

        static JsonElement ReadCommandOnlyResult()
        {
            var single = Run("mixedOnsetMissingOtherTruth", cameraCoverage: true);
            Assert.True(single.Code == 0, single.Error + single.Json);
            using var document = JsonDocument.Parse(single.Json);
            return document.RootElement.GetProperty("cameraCoverage").GetProperty("primaryMissing")
                .GetProperty("onsets").GetProperty("firstOutput").Clone();
        }
    }

    /// <summary>同じ試合を各機について採点し、別の機体の指令や物理位置で欠測の発進を補わない。</summary>
    /// <param name="fixture">両機の指令・真値が揃う場合と、片方の指令のみ・真値欠測の場合。</param>
    /// <param name="y2">黄2番で比較対象となる組数。</param>
    /// <param name="y7">黄7番で比較対象となる組数。</param>
    [Theory]
    [InlineData("mixedOnsetBothCommands", 1, 1)]
    [InlineData("mixedOnsetBothScorable", 1, 0)]
    [InlineData("mixedOnsetMissingCommandTruth", 0, 0)]
    public void SameMatchSeparatesOwnRobotScores(string fixture, int y2, int y7)
    {
        var combined = Read(null);
        var two = Read("2");
        var seven = Read("7");
        Assert.False(combined.TryGetProperty("scoredRobotId", out _));
        Assert.Equal(2, two.GetProperty("scoredRobotId").GetInt32());
        Assert.Equal(7, seven.GetProperty("scoredRobotId").GetInt32());
        var perCamera = two.GetProperty("framesPerCamera");
        Assert.Equal(seven.GetProperty("framesPerCamera").GetRawText(), perCamera.GetRawText());
        Assert.Equal(two.GetProperty("frames").GetInt32(), perCamera.GetProperty("0").GetInt32() + perCamera.GetProperty("1").GetInt32());
        Assert.Equal(y2, Count(two));
        Assert.Equal(y7, Count(seven));
        Assert.Equal(y2 + y7, Count(combined));
        foreach (var key in new[] { "frames", "cameras", "outputs", "commandPackets" })
        {
            Assert.Equal(combined.GetProperty(key).GetInt32(), two.GetProperty(key).GetInt32());
            Assert.Equal(combined.GetProperty(key).GetInt32(), seven.GetProperty(key).GetInt32());
        }
        foreach (var key in new[] { "feedback", "registered", "changed" })
        {
            Assert.Equal(combined.GetProperty(key).GetInt32(), two.GetProperty(key).GetInt32() + seven.GetProperty(key).GetInt32());
        }

        JsonElement Read(string? id)
        {
            var result = Run(fixture, cameraCoverage: true, scoreRobot: id);
            Assert.True(result.Code == 0, result.Error + result.Json);
            using var document = JsonDocument.Parse(result.Json);
            return document.RootElement.Clone();
        }

        static int Count(JsonElement root) => root.GetProperty("cameraCoverage").GetProperty("primaryMissing")
            .GetProperty("onsets").GetProperty("firstOutputWithMovingCommand").GetProperty("count").GetInt32();
    }

    /// <summary>存在しない機体を指定しても、ほかの機体の成績を返さない。</summary>
    [Fact]
    public void AnAbsentRobotCannotBorrowAnotherRobotsEvidence()
    {
        var result = Run("mixedOnsetBothCommands", cameraCoverage: true, scoreRobot: "3");
        Assert.Equal(2, result.Code);
        using var json = JsonDocument.Parse(result.Json);
        Assert.False(json.RootElement.GetProperty("comparable").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("feedback").GetInt32());
        Assert.Equal(0, json.RootElement.GetProperty("registered").GetInt32());
    }

    /// <summary>静止中に有効な停止指令を受けた機体は、以後の運動で時計を照合できれば、同じ推定結果も採点できる。</summary>
    [Fact]
    public void AScoredCommandDoesNotNeedToChangeTheSelectedRobot()
    {
        var result = Run("stopWhileStill", cameraCoverage: true, scoreRobot: "7");
        using var document = JsonDocument.Parse(result.Json);
        var root = document.RootElement;
        var scores = root.GetProperty("results");
        Assert.True(scores.GetProperty("scoredWithCommand").GetInt32() > 0);
        Assert.Equal(0, scores.GetProperty("scoredWithCommandEffect").GetInt32());
        Assert.Equal(scores.GetProperty("all").GetProperty("baseline").GetRawText(),
            scores.GetProperty("all").GetProperty("controlled").GetRawText());
        Assert.True(root.GetProperty("comparable").GetBoolean(), result.Error);
        Assert.Equal(0, result.Code);
    }

    /// <summary>組に対応する指令が撮影の間で失効しても比較でき、採点範囲外の指令や時刻のずれでは比較できない。</summary>
    [Theory]
    [InlineData("expiredCommand", 0)]
    [InlineData("intermittentCommand", 0)]
    [InlineData("afterVision", 2)]
    [InlineData("unscoredCommand", 2)]
    [InlineData("noCommands", 2)]
    [InlineData("wrongClock", 2)]
    public void SelectedRobotNeedsCommandAndSynchronizedTruth(string fixture, int expectedCode)
    {
        var result = Run(fixture, cameraCoverage: true, scoreRobot: "7");
        Assert.Equal(expectedCode, result.Code);
        using var json = JsonDocument.Parse(result.Json);
        Assert.Equal(expectedCode == 0, json.RootElement.GetProperty("comparable").GetBoolean());
    }

    /// <summary>発進区間を覆った指令が初回出力までに失効しても、物理位置と両方式の出力が揃えば差ゼロを採点する。</summary>
    [Theory]
    [InlineData(true, 1, true)]
    [InlineData(true, 0, false)]
    [InlineData(false, 1, false)]
    public void SameOutputAtCommandedOnsetNeedsPairedTruth(bool hasTruth, int withCommand, bool expected)
    {
        var scores = new Cm4MatchScores(cameraCoverage: true);
        var robot = new Cm4MatchScores.Robot();
        if (hasTruth) AddStationaryTruth(robot);
        var sameOutput = new TrackedRobotState { XMm = 1 };
        scores.Add(robot, 200_000_000L, null, sameOutput, sameOutput, null,
            new(Cm4MatchCameraGaps.Phase.PrimaryMissing, null, null, false), new(1, withCommand));
        Assert.Equal(expected, scores.HasPairedCommand);
        var pair = JsonSerializer.SerializeToElement(scores.CameraResult()).GetProperty("primaryMissing")
            .GetProperty("onsets").GetProperty("firstOutputWithMovingCommand");
        Assert.Equal(expected ? 1 : 0, pair.GetProperty("count").GetInt32());
        Assert.Equal(pair.GetProperty("baseline").GetRawText(), pair.GetProperty("controlled").GetRawText());
    }

    /// <summary>有効期限内の出力がない指令は、出力の長い途切れをまたいで採点の根拠にしない。</summary>
    [Theory]
    [InlineData(16, true)]
    [InlineData(80, false)]
    public void ExpiredCommandOnlyCountsAcrossConsecutivePairedOutputs(int gapMs, bool expected)
    {
        var scores = new Cm4MatchScores();
        var robot = new Cm4MatchScores.Robot();
        AddStationaryTruth(robot);
        var same = new TrackedRobotState();
        scores.Add(robot, 180_000_000L, null, same, same, null);
        scores.Add(robot, (180 + gapMs) * 1_000_000L, null, same, same, null, commandBetweenOutputs: true);
        Assert.Equal(expected, scores.HasPairedCommand);
    }

    private static void AddStationaryTruth(Cm4MatchScores.Robot robot)
    {
        for (var ms = 0; ms <= 400; ms += 8)
        {
            var feedback = new byte[128];
            (feedback[0], feedback[1], feedback[2], feedback[3]) = (0xab, 0xea, 10, (byte)(ms / 8));
            robot.Reference.Add(ms * 1_000_000L, feedback);
        }
    }

    /// <summary>片側欠測直後の復帰と、両側欠測を挟んだ再検出は混ぜない。</summary>
    [Theory]
    [InlineData("returnAfterPrimaryGap", 2)]
    [InlineData("returnAfterBothGap", 0)]
    public void ImmediatePrimaryReturnDoesNotIncludeRecoveryFromBothCamerasMissing(string fixture, int expected)
    {
        var result = Run(fixture, cameraCoverage: true);
        Assert.Equal(0, result.Code);
        using var data = JsonDocument.Parse(result.Json);
        var coverage = data.RootElement.GetProperty("cameraCoverage");
        Assert.Equal(expected, coverage.GetProperty("primaryReturned").GetProperty("all").GetProperty("count").GetInt32());
    }

    /// <summary>寸法の不足や混在、想定外のカメラを採点より先に検出する。</summary>
    [Theory]
    [InlineData("trialProfile", 0, "verified_profile")]
    [InlineData("fragmentTrialProfile", 0, "verified_profile")]
    [InlineData("trialWrong", 5, "wrong_field_geometry")]
    [InlineData("trialMixed", 5, "wrong_field_geometry")]
    [InlineData("trialPartial", 5, "unknown_field_geometry")]
    [InlineData(null, 5, "unknown_field_geometry")]
    [InlineData("trialOneCamera", 4, "wrong_camera_profile")]
    [InlineData("trialUnknownCamera", 4, "wrong_camera_profile")]
    public void ChecksFieldAndCamerasBeforeScoring(string? fixture, int code, string reason)
    {
        var path = Path.GetTempFileName();
        try
        {
            WriteMatch(path, fixture);
            using var output = new StringWriter();
            using var errors = new StringWriter();
            Assert.Equal(code, CaptureReplayCommand.Run(["compare-robots", path, "--cm4-trial-profile"], output, errors));
            using var report = JsonDocument.Parse(output.ToString());
            Assert.Equal(reason, report.RootElement.GetProperty("result").GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static (int Code, string Json, string Error) Run(string? defect = null, bool cameraCoverage = false, string? scoreRobot = null)
    {
        var path = Path.GetTempFileName();
        try
        {
            WriteMatch(path, defect);
            using var output = new StringWriter();
            using var errors = new StringWriter();
            var color = defect == "wrongTeam" ? "B" : "Y";
            string[] args = ["compare-robots", path, "--cm4-match", "--own-team", color];
            if (cameraCoverage) args = [.. args, "--camera-gaps"];
            if (scoreRobot is not null) args = [.. args, "--score-robot", scoreRobot];
            var code = CaptureReplayCommand.Run(args, output, errors);
            return (code, output.ToString(), errors.ToString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void WriteMatch(string path, string? defect)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0xa1b23c4d);
        writer.Write((ushort)2);
        writer.Write((ushort)4);
        writer.Write(0L);
        writer.Write(65535);
        writer.Write(1);

        var mixedOnsets = defect is "mixedOnsetMissingCommandTruth" or "mixedOnsetMissingOtherTruth" or "mixedOnsetBothScorable" or "mixedOnsetBothCommands";
        for (int t = 0; t <= 2400; t++)
        {
            if (t % 8 == 0)
            {
                foreach (var id in new[] { 2, 7 })
                {
                    var missingPhysicalSample = (defect, t, id) is
                        ("mixedOnsetMissingCommandTruth", 464, 2) or ("mixedOnsetMissingOtherTruth", 464, 7);
                    if (missingPhysicalSample || (id == 2 && t == 920 && defect == "gap")
                        || (id == 7 && defect == "otherRobotCommand")) continue;
                    var (x, y) = Position(t, id);
                    var data = new byte[128];
                    (data[0], data[1], data[2], data[3]) = (0xab, 0xea, 10, (byte)(t / 8));
                    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(44), MeasuredX(t, id, x) / 1000f);
                    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(48), y / 1000f);
                    Write(t, 50100 + id, data);
                }
            }
            if (t % 4 == 0 && (defect switch
                {
                    "noCommands" => false,
                    "stopWhileStill" => t is >= 160 and <= 320,
                    "afterVision" => t == 2400,
                    "unscoredCommand" => t == 2300,
                    "expiredCommand" => t == 628,
                    "intermittentCommand" => t % 32 == 20,
                    _ => true,
                }))
            {
                var data = new byte[715];
                foreach (var id in new[] { 2, 7 })
                {
                    var (x, y) = Position(t, id);
                    if (id == 2 && defect == "otherRobotCommand") continue;
                    var slot = data.AsSpan(id * 65, 65);
                    (slot[0], slot[2], slot[23], slot[24]) = ((byte)id, (byte)(t / 4), 1, 3);
                    Encode(slot[3..], defect == "unmatchedCommand" ? x + 1000 : x);
                    Encode(slot[5..], y);
                    Encode(slot[13..], 4000);
                    Encode(slot[15..], 3000);
                    var goalStart = defect switch
                    {
                        "gapBeforeMotion" or "onsetStraddlesGap" => 280,
                        "onsetInGapLateCommand" => 416,
                        _ when mixedOnsets && id == 7 && defect != "mixedOnsetBothCommands" => 432,
                        _ => 400,
                    };
                    Encode(slot[25..], t >= goalStart && t < 1500 || t >= 1800 ? 1000 : 0);
                    Encode(slot[27..], t < 1000 ? 0 : 1571);
                }
                Write(t, 12346, data);
            }
            var insideReturn = defect == "onsetReturnsInside" && t == 443;
            if (insideReturn || t >= 35 && (t - 35) % 16 == 0)
            {
                var source = t - 35;
                var delayed = defect == "wrongClock" ? 120 : 0;
                var frame = new SSL_DetectionFrame
                {
                    CameraId = defect == "trialUnknownCamera" && source == 0 ? 2u
                        : defect is "oneCamera" or "trialOneCamera" || insideReturn ? 0u : (uint)((source / 16 + (defect == "cameraGap1" ? 1 : 0)) % 2),
                    FrameNumber = (uint)(source / 16),
                    TCapture = 100 + (source + 30) / 1000d,
                    TSent = 100 + (t + (defect == "processing" ? 5 : 0)) / 1000d,
                };
                foreach (var id in new[] { 2, 7 })
                {
                    var onsetDrop = id == 2 && frame.CameraId == 0 && (defect switch
                    {
                        "gapAfterMotion" => source == 448,
                        "gapBeforeMotion" => source is 320 or 352,
                        "onsetInGap" or "onsetInGapLateCommand" or "onsetStraddlesGap" or "onsetBothGap" or "onsetCreptBeforeGap"
                            or "onsetReturnsInside" => source is 384 or 416,
                        "returnAfterPrimaryGap" or "returnAfterBothGap" => source is 704 or 736 or 768 or 800,
                        _ => false,
                    });
                    var secondaryDrop = id == 2 && frame.CameraId == 1 && (defect switch
                    {
                        "onsetBothGap" => source is 368 or 400,
                        "returnAfterBothGap" => source is 752 or 784 or 816,
                        _ => false,
                    });
                    var mixedOnsetDrop = mixedOnsets && frame.CameraId == 0 && source is 352 or 384 or 416 or 448;
                    if (onsetDrop || secondaryDrop || mixedOnsetDrop)
                    {
                        continue;
                    }
                    var atStart = id == 2 && source is >= 320 and < 512
                        && (defect == "cameraStart" && frame.CameraId == 0 || defect == "cameraSecondary" && frame.CameraId == 1);
                    if (atStart)
                    {
                        continue;
                    }
                    var gapTest = id == 2 && defect is "cameraGap0" or "cameraGap1" or "cameraDuplicate";
                    var oneSide = source is >= 608 and < 816 && frame.CameraId == (defect == "cameraGap1" ? 1 : 0);
                    if (gapTest && (source is >= 880 and < 1040 || oneSide && defect != "cameraDuplicate"))
                    {
                        continue;
                    }
                    var (x, y) = Position(source - delayed, id);
                    var detection = new SSL_DetectionRobot
                    {
                        RobotId = (uint)id, Confidence = 1, Orientation = 0, X = MeasuredX(source - delayed, id, x), Y = y,
                    };
                    frame.RobotsYellow.Add(detection);
                    if (gapTest && oneSide && defect == "cameraDuplicate")
                    {
                        frame.RobotsYellow.Add(detection.Clone());
                    }
                }
                var wrapper = new SSL_WrapperPacket { Detection = frame };
                if (t == 35 && (defect?.StartsWith("trial", StringComparison.Ordinal) == true || defect == "fragmentTrialProfile")
                    || t == 51 && defect == "trialMixed")
                {
                    var wrong = defect == "trialWrong" || t == 51;
                    var field = new SSL_GeometryFieldSize { FieldLength = wrong ? 12040 : 9000 };
                    if (defect != "trialPartial") field.FieldWidth = wrong ? 9020 : 6000;
                    wrapper.Geometry = new SSL_GeometryData { Field = field };
                }
                Write(t, 10020, wrapper.ToByteArray());
            }
        }
        if (defect == "incomplete") writer.Write(42);

        (int X, int Y) Position(int t, int id) =>
            defect == "steady" ? (t, id == 7 ? -1000 : 0) :
            (Math.Clamp(t - (id == 2 && defect == "onsetStraddlesGap" ? 392 : 400), 0, 600),
                (id == 7 ? -1000 : 0) + Math.Clamp(t - 1000, 0, 500));
        float MeasuredX(int t, int id, int x) => id == 2 && defect == "onsetCreptBeforeGap"
            ? x + Math.Clamp(t - 360, 0, 40) * 0.06f : x;
        static void Encode(Span<byte> dest, int value) => BinaryPrimitives.WriteUInt16BigEndian(dest, (ushort)(value + 32767));

        void Write(int t, int port, byte[] data)
        {
            var datagram = new byte[8 + data.Length];
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), (ushort)port);
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(4), (ushort)datagram.Length);
            data.CopyTo(datagram, 8);
            if (port != 10020 || defect?.StartsWith("fragment", StringComparison.Ordinal) != true)
            {
                WritePart(0, datagram);
                return;
            }

            // 後続の IPv4 断片には UDP ヘッダーがない。オフセットは 8 バイト単位。
            if (defect == "fragmentWrongPort") datagram[3]++;
            if (defect != "fragmentTailOnly") WritePart(0x2000, datagram.AsSpan(0, 40));
            if (defect == "fragmentDuplicate") WritePart(0x2000, datagram.AsSpan(0, 40));
            if (defect == "fragmentHeadOnly") return;
            WritePart(0x2005, datagram.AsSpan(40, 24));
            if (defect == "fragmentLastMissing" && t + 16 > 2400) return;
            WritePart(defect switch { "fragmentOverlap" => 7, "fragmentGap" => 9, _ => 8 }, datagram.AsSpan(64));

            void WritePart(ushort fragment, ReadOnlySpan<byte> part)
            {
                writer.Write(1_700_000_000 + t / 1000);
                var extraNs = (defect, fragment) switch
                {
                    ("fragmentTimeReverse", 0x2005) => 1,
                    ("fragmentOverdue", 8) => 100_000_001,
                    _ => 0,
                };
                writer.Write(t % 1000 * 1_000_000 + extraNs);
                writer.Write(part.Length + 34);
                writer.Write(part.Length + 34);
                var header = new byte[34];
                (header[12], header[14], header[23]) = (8, 0x45, 17);
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(16), (ushort)(part.Length + 20));
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(18), (ushort)t);
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(20), fragment);
                if (port == 10020 && defect != "fragmentNonMulticast")
                {
                    BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(30), 0xe0051702);
                }
                if (fragment == 8 && defect == "fragmentOtherSource") header[29]++;
                if (fragment == 8 && defect == "fragmentOtherId") header[19]++;
                writer.Write(header);
                writer.Write(part);
            }
        }
    }
}
