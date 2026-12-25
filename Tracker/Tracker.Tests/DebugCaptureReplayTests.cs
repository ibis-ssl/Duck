using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fizzy.McapSharp;
using Google.Protobuf;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Tracker.Core;
using Tracker.DebugHost.Capture;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;
using DiagnosticsPage = Tracker.DebugHost.Components.Pages.Diagnostics;

namespace Tracker.Tests;

public sealed partial class DebugCaptureArchiveTests
{
    /// <summary>完成ファイルだけを移し、記録順・座標・同時刻の対応番号と録画側の比較距離を復元します。</summary>
    [Fact]
    public async Task PortableCaptureRestoresRecordedValuesAndExactFramesWithoutWritingBack()
    {
        var original = RecordFixture(samples: 3);
        var directory = Directory.CreateDirectory(Path.Combine(folder, "elsewhere")).FullName;
        var copy = Path.Combine(directory, "arbitrary-name.mcap");
        File.Copy(original, copy);
        File.SetAttributes(copy, FileAttributes.ReadOnly);
        try
        {
            var digest = SHA256.HashData(File.ReadAllBytes(copy));
            var reader = CreateReplayReader(directory);
            Assert.Equal(copy, Assert.Single(reader.ListFiles()).FullPath);
            var result = reader.ReadFile(copy);
            Assert.Null(result.Error);
            var replay = Assert.IsType<DebugCaptureReplay>(result.Capture);
            Assert.Equal("fast", replay.Settings.GetProperty("appliedProfile").GetString());
            Assert.Equal(JsonValueKind.Null, replay.Settings.GetProperty("externalTrackerSettings").ValueKind);
            Assert.Equal(.75, replay.BallGate);
            Assert.Equal([0, 1, 2], replay.Samples.Select(s => s.Observation.SampleIndex).ToArray());
            Assert.Equal([10d, 20d, 30d], replay.Samples.Select(s => s.Observation.RawSemanticSummary!.Balls[0].XMm).ToArray());
            Assert.All(replay.Samples, s => Assert.Null(s.Frame));
            Assert.Equal(["first", "first", "first"], replay.Samples.Select(s => Assert.Single(s.Geometry!.Field.FieldLines).Name).ToArray());
            var sample = replay.Samples[0];
            Assert.False(sample.Geometry!.Field.HasBoundaryWidthGoalLine);
            var source = Assert.Single(sample.Sources, s => s.Packet is not null);
            Assert.NotNull(source.Sequence);
            Assert.Equal(7u, source.Packet!.Frame!.FrameNumber);
            Assert.Null(Assert.Single(sample.Sources, s => s.Packet is null).Sequence);
            Assert.Equal(.6f, Assert.Single(source.Packet.Frame.Balls).Pos.X);
            var html = await RenderDiagnostics(reader);
            Assert.Contains("Settings：fast", html);
            Assert.Contains("診断標本 1 / 3", html);
            Assert.Contains("外部トラッカーの計算設定", html);
            Assert.Contains("配信元から未提供", html);
            Assert.Contains("対応なし", html);
            Assert.Contains("ER（external / UUID: a / 送信元: 127.0.0.1:1）", html);
            Assert.Contains("ER（external / UUID: a / 送信元: 127.0.0.1:2）", html);
            Assert.Contains("SSL-Vision field", html);
            Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(copy)));
            Assert.Equal(copy, Assert.Single(Directory.GetFiles(directory)));
        }
        finally { File.SetAttributes(copy, FileAttributes.Normal); }
    }

    /// <summary>複数の正常録画が同じ名前で入れ替わっても、各読取はその回に開いた録画だけを返します。</summary>
    [Fact]
    public void ReplayUsesTheOpenedRecordingUntilTheNextRead()
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "replay")).FullName;
        var path = Path.Combine(directory, "selected.mcap");
        File.Move(RecordFixture(samples: 2, ballGate: .63), path);
        var replacement = RecordFixture(samples: 3, ballGate: .78, rawBallOffsetMm: 1000);
        bool replaced = false;
        var reader = CreateReplayReader(directory, selected =>
        {
            var opened = File.ReadAllBytes(selected);
            if (!replaced)
            {
                File.Move(replacement, selected, overwrite: true);
                replaced = true;
            }
            return new MemoryStream(opened, writable: false);
        });

        var first = reader.ReadFile(path);
        Assert.Null(first.Error);
        var a = Assert.IsType<DebugCaptureReplay>(first.Capture);
        Assert.Equal(.63, a.BallGate);
        Assert.Equal([10d, 20d], a.Samples.Select(s => s.Observation.RawSemanticSummary!.Balls[0].XMm).ToArray());
        var second = reader.ReadFile(path);
        Assert.Null(second.Error);
        var b = Assert.IsType<DebugCaptureReplay>(second.Capture);
        Assert.Equal(.78, b.BallGate);
        Assert.Equal([1010d, 1020d, 1030d], b.Samples.Select(s => s.Observation.RawSemanticSummary!.Balls[0].XMm).ToArray());
    }

    /// <summary>同じ送信元・受信時刻・パケットを復元し、記録順や似た別パケットを対応の根拠にしません。</summary>
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("missing")]
    [InlineData("other-time")]
    [InlineData("other-source")]
    [InlineData("other-payload")]
    public void ReplayMatchesOnlyTheExactExternalFrameRecordedBeforeOrAfterTheSample(string order)
    {
        var recorder = Create();
        using (recorder)
        {
            recorder.SetRecording(true);
            var t = DateTimeOffset.UtcNow;
            const string endpoint = "127.0.0.1:1";
            var packet = new TrackerWrapperPacket
                { SourceName = "ER", Uuid = "a", TrackedFrame = new TrackedFrame { FrameNumber = 5 } };
            packet.TrackedFrame.Balls.Add(new TrackedBall { Pos = new global::Vector3 { X = .6f }, Visibility = 1 });
            var source = new ExternalTrackerReadSideSnapshot(packet, t, "external", "ER", "ER", "a", endpoint);
            var other = packet.Clone();
            other.Uuid = "b";
            other.TrackedFrame.FrameNumber = 6;
            const string otherEndpoint = "127.0.0.1:3";
            recorder.CapturePacket(other, t, otherEndpoint, "external", "ER");
            if (order == "before") recorder.CapturePacket(packet, t, endpoint, "external", "ER");

            foreach (int tick in new[] { 1, 2 })
                recorder.CaptureSample(() => VisionLiveDisplayRenderSnapshot.Empty with
                {
                    SampledAt = t.AddMilliseconds(tick), RenderTickId = tick,
                    ExternalTrackerSnapshots = [source, source with { Packet = other, SourceUuid = "b", RemoteEndpoint = otherEndpoint }]
                });

            if (order == "after") recorder.CapturePacket(packet, t, endpoint, "external", "ER");
            if (order == "other-time") recorder.CapturePacket(packet, t.AddTicks(1), endpoint, "external", "ER");
            if (order == "other-source") recorder.CapturePacket(packet, t, "127.0.0.1:2", "external", "ER");
            if (order == "other-payload")
            {
                var changed = packet.Clone();
                changed.TrackedFrame.Balls[0].Pos.X = 2f;
                recorder.CapturePacket(changed, t, endpoint, "external", "ER");
            }
            recorder.SetRecording(false);
        }

        var reader = CreateReplayReader(folder);
        var capturePath = Assert.Single(Directory.GetFiles(folder));
        Assert.EndsWith(".mcap", capturePath);
        var result = reader.ReadFile(capturePath);
        Assert.Null(result.Error);
        var replay = Assert.IsType<DebugCaptureReplay>(result.Capture);
        Assert.Equal(2, replay.Samples.Count);
        foreach (var sample in replay.Samples)
            Assert.Collection(sample.Sources, frame =>
            {
                if (order is "before" or "after")
                {
                    Assert.NotNull(frame.Sequence);
                    Assert.Equal(TimeSpan.FromMilliseconds(sample.Observation.SampleIndex + 1).Ticks, frame.DeltaTicks);
                    Assert.Equal(5u, frame.Packet!.Frame!.FrameNumber);
                    Assert.Equal(.6f, Assert.Single(frame.Packet.Frame.Balls).Pos.X);
                }
                else
                {
                    Assert.Null(frame.Sequence);
                    Assert.Null(frame.DeltaTicks);
                    Assert.Null(frame.Packet);
                }
            }, known => Assert.Equal(6u, known.Packet!.Frame!.FrameNumber));
    }

    /// <summary>対応待ちの比較元がある録画を確定せずに閉じても、一時の対応表を残しません。</summary>
    [Fact]
    public void AbandonedCaptureWithDeferredAlignmentLeavesOnlyItsPartialRecording()
    {
        var recorder = Create();
        using (recorder)
        {
            recorder.SetRecording(true);
            var received = DateTimeOffset.UtcNow;
            var packet = new TrackerWrapperPacket { SourceName = "ER", Uuid = "a", TrackedFrame = new TrackedFrame { FrameNumber = 5 } };
            recorder.CaptureSample(() => VisionLiveDisplayRenderSnapshot.Empty with
            {
                SampledAt = received.AddTicks(1),
                ExternalTrackerSnapshots = [new ExternalTrackerReadSideSnapshot(packet, received, "external", "ER", "ER", "a", "127.0.0.1:1")]
            });
        }

        Assert.EndsWith(".mcap.partial", Assert.Single(Directory.GetFiles(folder)));
    }

    /// <summary>録画開始より前の自チームの受信値が標本に残り、パケットの対応番号と混同されないことを確認します。</summary>
    [Fact]
    public async Task ViewerOwnSampleCanBeSelectedWithoutACapturedOwnPacket()
    {
        using (var recorder = Create())
        {
            var received = DateTimeOffset.UtcNow.AddSeconds(-1);
            var own = new TrackerWrapperPacket { SourceName = "ER", Uuid = "own-A", TrackedFrame = new TrackedFrame { FrameNumber = 5 } };
            own.TrackedFrame.Balls.Add(new TrackedBall { Pos = new global::Vector3 { X = 1.5f, Y = 2.25f }, Visibility = 1 });
            recorder.SetRecording(true);
            var now = DateTimeOffset.UtcNow;
            var external = own.Clone();
            external.Uuid = "other-B";
            external.TrackedFrame.Balls[0].Pos.X = 3;
            const string endpoint = "127.0.0.1:1";
            recorder.CapturePacket(external, now, endpoint, "external", "ER");
            var otherSource = new ExternalTrackerReadSideSnapshot(external, now, "external", "ER", "ER", "other-B", endpoint);
            recorder.CaptureSample(() => VisionLiveDisplayRenderSnapshot.Empty with
            {
                SampledAt = now.AddTicks(1),
                ExternalTrackerSnapshots = [new ExternalTrackerReadSideSnapshot(own, received, "own", "ER", "ER", "own-A", endpoint), otherSource]
            });
            recorder.CaptureSample(() => VisionLiveDisplayRenderSnapshot.Empty with
            {
                SampledAt = now.AddTicks(2),
                ExternalTrackerSnapshots = [otherSource]
            });
            recorder.SetRecording(false);
        }

        var path = Assert.Single(Directory.GetFiles(folder));
        var reader = CreateReplayReader(folder);
        var capture = Assert.IsType<DebugCaptureReplay>(reader.ReadFile(path).Capture);
        var sample = capture.Samples[0];
        var ownMatch = Assert.Single(sample.Sources, source => source.DisplayName.Contains("UUID: own-A"));
        Assert.Null(ownMatch.Sequence);
        Assert.Null(ownMatch.Packet);
        Assert.Equal(1500, sample.Observation.TrackedSemanticSummary!.Balls[0].XMm);
        var externalMatch = Assert.Single(sample.Sources, source => source.DisplayName.Contains("UUID: other-B"));
        Assert.NotNull(externalMatch.Sequence);

        await using var services = CreateDiagnosticsServices(reader, new FieldCanvasScript());
        await using var page = new ReplayPageRenderer(services);
        await page.Dispatcher.InvokeAsync(async () =>
        {
            await page.Show();
            await page.Select(path);
            await page.SelectSource("own");
            var displayed = page.Read();
            Assert.Contains("自チーム表示標本：ER（ER / UUID: own-A）", displayed.Text);
            Assert.Contains("対応なし", page.ReadAlignment("ER（own / UUID: own-A / 送信元: 127.0.0.1:1）"));
            Assert.Equal(["1500", "2250"], Assert.Single(displayed.BallRows)[1..]);
            await page.SelectSource(externalMatch.SelectionKey);
            Assert.Equal(["3000", "2250"], Assert.Single(page.Read().BallRows)[1..]);
            await page.SelectSource("own");
            await page.Next();
            Assert.Contains("自チーム表示標本（この標本には記録なし）", page.Read().Text);
            Assert.Empty(page.Read().BallRows);
        });
    }

    /// <summary>同じ表示で前後のボタンを続けて押しても、標本番号は先頭と末尾の範囲内に保たれます。</summary>
    [Fact]
    public async Task RepeatedStepFromSameRenderStaysWithinSamples()
    {
        var path = RecordFixture(samples: 2);
        await using var services = CreateDiagnosticsServices(CreateReplayReader(folder), new FieldCanvasScript());
        await using var page = new ReplayPageRenderer(services);
        await page.Dispatcher.InvokeAsync(async () =>
        {
            await page.Show();
            await page.Select(path);

            await page.RepeatStepFromSameRender("次へ");
            var last = page.Read();
            Assert.Contains("診断標本 2 / 2", last.Text);
            Assert.Equal(["20", "0"], Assert.Single(last.BallRows)[1..]);

            await page.RepeatStepFromSameRender("前へ");
            var first = page.Read();
            Assert.Contains("診断標本 1 / 2", first.Text);
            Assert.Equal(["10", "0"], Assert.Single(first.BallRows)[1..]);
        });
    }

    /// <summary>最初の採取前に終了した録画は、同じ形式で設定と標本なしを表示します。</summary>
    [Fact]
    public async Task EmptyCaptureShowsSettingsAndNoSamplesRatherThanAnEmptyDiagnosticsLog()
    {
        var path = RecordFixture(samples: 0);
        var reader = CreateReplayReader(folder);
        Assert.Empty(reader.ReadFile(path).Capture!.Samples);
        var html = await RenderDiagnostics(reader);
        Assert.Contains("Settings：fast", html);
        Assert.Contains("標本なし", html);
        Assert.DoesNotContain("Displayed:", html);
    }

    /// <summary>CRC が正しくても内容に矛盾する録画や、中断名・破損した完成ファイルは部分復元しません。</summary>
    [Theory]
    [InlineData("version")]
    [InlineData("missing-setting")]
    [InlineData("receive-port")]
    [InlineData("mixed-versions")]
    [InlineData("unknown-external-settings")]
    [InlineData("duplicate-settings")]
    [InlineData("wrong-id")]
    [InlineData("counts")]
    [InlineData("bad-reference")]
    [InlineData("missing-coordinates")]
    [InlineData("missing-x")]
    [InlineData("missing-geometry-x")]
    [InlineData("vision-missing-payload")]
    [InlineData("vision-non-base64")]
    [InlineData("source-payload-disagrees")]
    [InlineData("owned-sample-disagrees")]
    [InlineData("no-data-crc")]
    [InlineData("no-summary-crc")]
    [InlineData("no-crcs")]
    [InlineData("missing-completion")]
    [InlineData("partial")]
    [InlineData("crc")]
    public void InvalidCaptureAfterGoodCaptureCannotReturnPriorOrPartialSettings(string fault)
    {
        var original = RecordFixture(samples: 1, includeVision: fault.StartsWith("vision-", StringComparison.Ordinal), owned: fault == "owned-sample-disagrees");
        var reader = CreateReplayReader(folder);
        Assert.NotNull(reader.ReadFile(original).Capture);
        var broken = Path.Combine(folder, fault == "partial" ? "bad.mcap.partial" : "bad.mcap");
        if (fault is "partial" or "crc")
        {
            var bytes = File.ReadAllBytes(original);
            if (fault == "crc") bytes[^9] ^= 1;
            File.WriteAllBytes(broken, bytes);
        }
        else WriteInvalidCapture(original, broken, fault);
        var result = reader.ReadFile(broken);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Null(result.Capture);
        Assert.Empty(result.Entries);
    }

    /// <summary>件数不一致や未対応の版は前の表示を残さず拒否し、正常な録画は先頭から再生できます。</summary>
    [Theory]
    [InlineData("counts", "sample の記録件数・省略数・失敗数が一致しません。")]
    [InlineData("version-both", "未対応の録画形式です。")]
    public async Task DiagnosticsRestartsReplayAfterRejectingInvalidCapture(string fault, string error)
    {
        const int samples = 19;
        var original = RecordFixture(samples);
        var broken = Path.Combine(folder, $"bad-{fault}.mcap");
        WriteInvalidCapture(original, broken, fault);

        await using var services = CreateDiagnosticsServices(CreateReplayReader(folder), new FieldCanvasScript());
        await using var page = new ReplayPageRenderer(services);
        await page.Dispatcher.InvokeAsync(async () =>
        {
            void AssertSample(int index, string ballX)
            {
                var (text, slider, field, ballRows) = page.Read();
                Assert.Contains("Settings：fast", text);
                Assert.Contains($"診断標本 {index} / {samples}", text);
                Assert.Contains($"標本 #{index - 1} ·", text);
                Assert.Equal([ballX, "0"], Assert.Single(ballRows)[1..]);
                Assert.DoesNotContain(error, text);
                Assert.True(slider);
                Assert.True(field);
            }

            await page.Show();
            await page.Select(original);
            AssertSample(1, "10");
            await page.Next();
            AssertSample(2, "20");

            await page.Select(broken);
            var (text, slider, field, ballRows) = page.Read();
            Assert.Contains(error, text);
            foreach (var previous in new[] { "Settings：", "診断標本", "標本 #", "フレーム #", "座標（mm）", "次へ", "前へ", "再生" })
                Assert.DoesNotContain(previous, text);
            Assert.Empty(ballRows);
            Assert.False(field);
            Assert.False(slider);

            await page.Select(original);
            AssertSample(1, "10");
            await page.Next();
            AssertSample(2, "20");
        });
    }

    /// <summary>末尾を失った録画を拒否し、別の録画を選ぶと先頭の標本とその録画時の実効設定を表示します。</summary>
    [Fact]
    public async Task DiagnosticsOpensDifferentCaptureAfterTruncatedRecording()
    {
        var first = RecordFixture(samples: 19, ballGate: .61, rawBallOffsetMm: 1000);
        var broken = Path.Combine(folder, "truncated.mcap");
        File.Copy(first, broken);
        using (var truncated = File.OpenWrite(broken))
            truncated.SetLength(truncated.Length - 16);
        var other = Path.Combine(folder, "portable-v1.mcap");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "DebugHostCapture", "portable-v1.mcap"), other);

        var reader = CreateReplayReader(folder);
        var rejected = reader.ReadFile(broken);
        Assert.Contains("middle of a record", rejected.Error!);
        Assert.Null(rejected.Capture);
        await using var services = CreateDiagnosticsServices(reader, new FieldCanvasScript());
        await using var page = new ReplayPageRenderer(services);
        await page.Dispatcher.InvokeAsync(async () =>
        {
            await page.Show();
            await page.Select(first);
            await page.Next();
            var initial = page.Read();
            Assert.Contains("診断標本 2 / 19", initial.Text);
            Assert.Contains("0.61 m", initial.Text);
            Assert.True(initial.Field);
            Assert.Equal(["1020", "0"], Assert.Single(initial.BallRows)[1..]);

            await page.Select(broken);
            var stopped = page.Read();
            Assert.Contains(rejected.Error!, stopped.Text);
            Assert.DoesNotContain("Settings：", stopped.Text);
            Assert.DoesNotContain("適用したエンジン設定", stopped.Text);
            Assert.DoesNotContain("診断標本", stopped.Text);
            Assert.False(stopped.Field);
            Assert.False(stopped.Slider);
            Assert.Empty(stopped.BallRows);

            await page.Select(other);
            Assert.Contains("診断標本 1 / 3", page.Read().Text);
            Assert.Equal(.70, page.ReadAppliedRobotGate());
            await page.Next();
            var recovered = page.Read();
            Assert.Contains("診断標本 2 / 3", recovered.Text);
            Assert.DoesNotContain(rejected.Error!, recovered.Text);
            Assert.True(recovered.Field);
            Assert.Equal(["20", "0"], Assert.Single(recovered.BallRows)[1..]);
        });
    }

    /// <summary>添付した持ち運び用の実データを、現在の書き手を動かさずに単体で開けます。</summary>
    [Fact]
    public void PublishedFixtureReadsWithoutRecordingOrSidecars()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "DebugHostCapture", "portable-v1.mcap");
        var path = Path.Combine(folder, "moved.mcap");
        File.Copy(source, path);
        var result = CreateReplayReader(folder + Path.DirectorySeparatorChar).ReadFile(path);
        Assert.Null(result.Error);
        var replay = Assert.IsType<DebugCaptureReplay>(result.Capture);
        Assert.Equal("fast", replay.Settings.GetProperty("appliedProfile").GetString());
        Assert.Equal(3, replay.Samples.Count);
        Assert.Equal(30, replay.Samples[^1].Observation.RawSemanticSummary!.Balls[0].XMm);
        Assert.False(replay.Settings.GetProperty("engine").TryGetProperty("publishOnCameraArrival", out _));
        Assert.All(replay.Settings.GetProperty("profiles").EnumerateObject(), profile =>
            Assert.False(profile.Value.GetProperty("engine").TryGetProperty("publishOnCameraArrival", out _)));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(path));
    }

    // 記録側と読み戻し側には異なる保存先・ポートを与え、比較距離と幾何は実際の記録から取得する。
    private static TrackerDiagnosticsLogReader CreateReplayReader(string directory, Func<string, Stream>? openMcap = null) => new(
        Options.Create(new VisionReceiverOptions { Port = 12222, PacketCapture = new() { DirectoryPath = directory } }),
        new TrackerDiagnosticsOptions { DirectoryPath = Path.Combine(directory, "no-diagnostics") },
        Directory.EnumerateFiles, openMcap: openMcap);

    private string RecordFixture(int samples, bool includeVision = false, bool owned = false, double ballGate = .75, int rawBallOffsetMm = 0)
    {
        var recorder = Create(ballGate: ballGate);
        using (recorder)
        {
            recorder.SetRecording(true);
            var t = DateTimeOffset.UtcNow;
            if (includeVision) recorder.Capture(new SSL_WrapperPacket { Detection = new SSL_DetectionFrame { FrameNumber = 9, TCapture = 1.5, TSent = 1.5, CameraId = 0 } }.ToByteArray(), new IPEndPoint(IPAddress.Loopback, 10006), t);
            var packet = new TrackerWrapperPacket { SourceName = "ER", Uuid = "a",
                TrackedFrame = new TrackedFrame { FrameNumber = 7 } };
            packet.TrackedFrame.Balls.Add(new TrackedBall { Pos = new global::Vector3 { X = .6f }, Visibility = 1 });
            var role = owned ? "own" : "external";
            if (samples > 0)
            {
                recorder.CapturePacket(packet, t, "127.0.0.1:1", role, "ER");
                var other = packet.Clone();
                other.TrackedFrame.FrameNumber = 8;
                other.TrackedFrame.Balls[0].Pos.X = 2;
                recorder.CapturePacket(other, t, "127.0.0.1:1", role, "ER");
            }
            var source = new ExternalTrackerReadSideSnapshot(packet, t, role, "ER", "ER", "a", "127.0.0.1:1");
            var geometry = new SSL_GeometryData { Field = new SSL_GeometryFieldSize { FieldLength = 9000, FieldWidth = 6000 } };
            geometry.Field.FieldLines.Add(new SSL_FieldLineSegment { Name = "first", P1 = new Vector2f(), P2 = new Vector2f() });
            var empty = VisionLiveDisplayRenderSnapshot.Empty;
            for (int i = 0; i < samples; i++)
            {
                var time = t.AddMilliseconds(100 * i);
                recorder.CaptureSample(() => empty with {
                    SampledAt = time, RenderTickId = i, ExternalTrackerSnapshots = owned ? [source] : [source, source with { RemoteEndpoint = "127.0.0.1:2" }],
                    ComparisonSnapshot = empty.ComparisonSnapshot with { Geometry = geometry },
                    RawSnapshot = empty.RawSnapshot with { AggregateDetection = VisionAggregateDetectionSnapshot.Empty with
                        { Balls = [new SSL_DetectionBall { X = rawBallOffsetMm + 10 * (1 + i), Confidence = 1 }] } }
                });
            }
            recorder.SetRecording(false);
        }
        return Assert.Single(Directory.GetFiles(folder, "*.mcap"));
    }

    /// <summary>同じ書き直し器で内容を変えずに保存した対照例は、元の録画と同じ 3 標本を復元します。</summary>
    [Fact]
    public void ReencodedControlWithBothChecksumsRestoresAllSamples()
    {
        var original = RecordFixture(samples: 3);
        var output = Path.Combine(folder, "control.mcap");
        WriteInvalidCapture(original, output, "none");
        var result = CreateReplayReader(folder).ReadFile(output);
        Assert.Null(result.Error);
        Assert.Equal(3, result.Capture!.Samples.Count);
    }

    // CRC の有無以外を試す条件では検査値を付け直し、形式でなく内容の検査を独立に試す。
    private static void WriteInvalidCapture(string original, string output, string fault)
    {
        using var stream = File.Create(output);
        using var writer = new McapWriter(stream, new McapWriterOptions { UseChunks = false, EmitSummaryRecords = true,
            CalculateDataSectionCrc = fault is not ("no-data-crc" or "no-crcs"),
            CalculateSummarySectionCrc = fault is not ("no-summary-crc" or "no-crcs") });
        var kinds = DebugCaptureArchive.DataKinds.Prepend("manifest").ToDictionary(
            k => k, k => writer.RegisterChannel(DebugCaptureArchive.Prefix + k, "json", 0, null));
        foreach (var message in new McapReaderFactory(original).ReadMessages(new McapMessageFilter()))
        {
            var kind = message.Channel.Topic[DebugCaptureArchive.Prefix.Length..];
            var row = JsonNode.Parse(message.Data)!;
            var data = row["data"]!;
            var seq = (uint)row["sequence"]!;
            var topic = kind;
            if (seq == 0 && fault == "version") data["schemaVersion"] = 99;
            if (kind == "manifest" && fault == "version-both") data["schemaVersion"] = 99;
            if (seq == 1 && fault == "missing-setting") data.AsObject().Remove("settingsScope");
            if (kind == "sample" && fault == "missing-x") data["rawSemanticSummary"]!["balls"]![0]!.AsObject().Remove("xMm");
            if (kind == "render" && fault == "missing-geometry-x") data["geometry"]!["field"]!["fieldLines"]![0]!["p1"]!.AsObject().Remove("x");
            if (kind == "vision" && fault == "vision-missing-payload") data.AsObject().Remove("payload");
            if (kind == "vision" && fault == "vision-non-base64") data["payload"] = "!";
            if (kind == "tracker" && fault == "source-payload-disagrees") data["semanticSummary"]!["balls"]![0]!["xMm"] = 7777;
            if (kind == "sample" && fault == "owned-sample-disagrees") data["trackedSemanticSummary"]!["balls"]![0]!["xMm"] = 8888;
            if (seq == 2 && fault == "duplicate-settings") topic = "settings";
            if (kind == "sample" && fault == "missing-coordinates") data["rawSemanticSummary"]!["balls"] = null;
            if (kind == "settings" && fault == "receive-port") data["trackerReceive"]!["port"] = 0;
            if (kind == "manifest" && seq != 0 && fault == "mixed-versions") data["schemaVersion"] = 1;
            if (kind == "settings" && fault == "unknown-external-settings") data["externalTrackerSettings"] = new JsonObject();
            if (kind == "sample" && fault == "wrong-id") row["recordingId"] = Guid.Empty.ToString("N");
            if (kind == "alignment" && fault == "bad-reference") data["trackerSequence"] = 999;
            if (kind == "manifest" && seq != 0 && fault == "counts") data["counts"]!["sample"] = 55;
            if (kind == "manifest" && seq != 0 && fault == "missing-completion") continue;
            var header = new McapMessageHeader(kinds[topic], message.Sequence, message.LogTime, message.PublishTime);
            writer.WriteToKnownChannel(in header, JsonSerializer.SerializeToUtf8Bytes(row));
        }
        writer.Complete();
    }

    // 静的HTMLでは使えない選択・標本移動のイベントを、製品コンポーネントの描画から取得する。
    #pragma warning disable BL0006
    private sealed class ReplayPageRenderer(IServiceProvider services)
        : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        private int root;
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task Show()
        {
            root = AssignRootComponentId(InstantiateComponent(typeof(DiagnosticsPage)));
            return RenderRootComponentAsync(root);
        }

        public Task Select(string path)
        {
            var picker = Elements(Frames(root), "select")
                .Single(e => e.Any(f => HasAttribute(f, "aria-label", "Diagnostics log file")));
            Assert.Contains(picker, f => HasAttribute(f, "value", path));
            return DispatchEventAsync(Handler(picker, "onchange"), null, new ChangeEventArgs { Value = path });
        }

        /// <summary>再生画面で表示元を選び、変更イベントを送ります。</summary>
        /// <param name="source">表示元の選択キー。</param>
        /// <returns>描画更新を待機する処理。</returns>
        public Task SelectSource(string source)
        {
            var picker = Elements(Frames(root), "select")
                .Single(e => e.Any(f => HasAttribute(f, "aria-label", "表示元")));
            Assert.Contains(picker, f => HasAttribute(f, "value", source));
            return DispatchEventAsync(Handler(picker, "onchange"), null, new ChangeEventArgs { Value = source });
        }

        public Task Next()
        {
            var button = Elements(Frames(root), "button").Single(e => e.Any(f => Text(f).Trim() == "次へ"));
            Assert.DoesNotContain(button, f => HasAttribute(f, "disabled", true));
            return DispatchEventAsync(Handler(button, "onclick"), null, new MouseEventArgs());
        }

        public async Task RepeatStepFromSameRender(string label)
        {
            var button = Elements(Frames(root), "button").Single(e => e.Any(f => Text(f).Trim() == label));
            Assert.DoesNotContain(button, f => HasAttribute(f, "disabled", true));
            var handler = Handler(button, "onclick");
            await DispatchEventAsync(handler, null, new MouseEventArgs());
            await DispatchEventAsync(handler, null, new MouseEventArgs());
        }

        public (string Text, bool Slider, bool Field, string[][] BallRows) Read()
        {
            var frames = Frames(root);
            var ballRows = Elements(frames, "tr")
                .Select(row => Elements(row.ToArray(), "td").Select(cell => string.Concat(cell.Select(Text)).Trim()).ToArray())
                .Where(cells => cells.Length > 0 && cells[0].StartsWith("ボール #", StringComparison.Ordinal))
                .ToArray();
            return (string.Concat(frames.Select(Text)), frames.Any(f => HasAttribute(f, "type", "range")),
                frames.Any(f => HasAttribute(f, "aria-label", "SSL-Vision field")), ballRows);
        }

        /// <summary>指定した配信元の対応行を取得します。</summary>
        /// <param name="name">対応表の配信元表示名。</param>
        /// <returns>配信元と対応状態を含む行の文字列。</returns>
        public string ReadAlignment(string name) => Assert.Single(Elements(Frames(root), "p")
            .Select(p => string.Concat(p.Select(Text))), text => text.Contains(name, StringComparison.Ordinal));

        public double ReadAppliedRobotGate()
        {
            var section = Elements(Frames(root), "details").Single(details =>
                Elements(details.ToArray(), "summary").Take(1)
                    .Any(summary => summary.Any(frame => Text(frame) == "適用したエンジン設定")));
            var json = Assert.Single(Elements(section.ToArray(), "pre"));
            using var settings = JsonDocument.Parse(string.Concat(json.Select(Text)));
            return settings.RootElement.GetProperty("robotTracker").GetProperty("gate").GetDouble();
        }

        private RenderTreeFrame[] Frames(int component)
        {
            var tree = GetCurrentRenderTreeFrames(component);
            var frames = tree.Array.Take(tree.Count).ToArray();
            return frames.Concat(frames.Where(f => f.FrameType == RenderTreeFrameType.Component)
                .SelectMany(f => Frames(f.ComponentId))).ToArray();
        }

        private static IEnumerable<ArraySegment<RenderTreeFrame>> Elements(RenderTreeFrame[] frames, string tag)
        {
            for (int i = 0; i < frames.Length; i++)
                if (frames[i].FrameType == RenderTreeFrameType.Element && frames[i].ElementName == tag)
                    yield return new(frames, i + 1, frames[i].ElementSubtreeLength - 1);
        }

        private static ulong Handler(IEnumerable<RenderTreeFrame> frames, string name) =>
            Assert.Single(frames, f => f.FrameType == RenderTreeFrameType.Attribute && f.AttributeName == name)
                .AttributeEventHandlerId;

        private static bool HasAttribute(RenderTreeFrame frame, string name, object value) =>
            frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == name && Equals(frame.AttributeValue, value);

        private static string Text(RenderTreeFrame frame) => frame.FrameType switch
        {
            RenderTreeFrameType.Text => frame.TextContent,
            RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => string.Empty,
        };

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        protected override void HandleException(Exception exception) =>
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
    }
    #pragma warning restore BL0006

    // 描画完了後のライフサイクルは実行し、ブラウザーでのサイズ監視だけを置き換える。
    private sealed class FieldCanvasScript : IJSRuntime, IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => identifier switch
        {
            "import" when args is ["./Components/Vision/VisionFieldCanvas.razor.js"] =>
                ValueTask.FromResult((TValue)(object)new FieldCanvasScript()),
            "observeSize" or "unobserveSize" => ValueTask.FromResult(default(TValue)!),
            _ => throw new NotSupportedException(identifier),
        };

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken token, object?[]? args) =>
            token.IsCancellationRequested ? ValueTask.FromCanceled<TValue>(token) : InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static ServiceProvider CreateDiagnosticsServices(TrackerDiagnosticsLogReader reader, IJSRuntime? script = null) =>
        new ServiceCollection().AddLogging().AddSingleton(reader)
            .AddSingleton<TrackerRenderSnapshotLogReader>().AddSingleton<TrackerDiagnosticsComparisonViewStateReader>()
            .AddSingleton(script ?? new NoScript()).BuildServiceProvider();

    private static async Task<string> RenderDiagnostics(TrackerDiagnosticsLogReader reader)
    {
        await using var provider = CreateDiagnosticsServices(reader);
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<Tracker.DebugHost.Components.Pages.Diagnostics>(ParameterView.Empty)).ToHtmlString());
        return WebUtility.HtmlDecode(html);
    }

    private sealed class NoScript : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken token, object?[]? args) => throw new NotSupportedException();
    }
}
