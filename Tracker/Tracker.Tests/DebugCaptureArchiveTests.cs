using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Fizzy.McapSharp;
using Tracker.Core;
using Tracker.DebugHost.Capture;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>DebugHost の録画が単独で確定し、中断した回が完成品にならないことを確認します。</summary>
public sealed partial class DebugCaptureArchiveTests: IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("duck-capture-b2-").FullName;

    /// <summary>Viewerの実効値、壊れた生パケット、標本と外部追跡の対応が一つの録画に残ります。</summary>
    [Fact]
    public void CaptureReadsBackAppliedSettingsRawBytesAndExactSampleReferences()
    {
        var recorder = Create();
        using (recorder)
        {
            var toggle = new VisionPacketCaptureRuntimeControl(false, changeCapture: recorder.SetRecording);
            Assert.True(toggle.SetEnabled(true));
            Assert.EndsWith(".mcap.partial", Assert.Single(Directory.GetFiles(folder)));
            var now = DateTimeOffset.UtcNow;
            byte[] badVision = [255, 0, 255];
            // 切り替え済みの旧受信口から遅着したパケットは、現世代の録画に混ぜない。
            recorder.Capture([9], new IPEndPoint(IPAddress.Loopback, 9010), now, new CancellationToken(canceled: true));
            recorder.Capture(badVision, new IPEndPoint(IPAddress.Loopback, 9010), now);
            var packet = new TrackerWrapperPacket { SourceName = "ER", Uuid = "external-one",
                TrackedFrame = new TrackedFrame { FrameNumber = 5, Timestamp = 3 } };
            recorder.CapturePacket(packet, now, "127.0.0.1:1", "external", "ER");
            // 標本中のパケットより新しいものが先に記録されても、古い表示値の参照先を変えません。
            var newer = packet.Clone();
            newer.TrackedFrame.FrameNumber++;
            recorder.CapturePacket(newer, now.AddTicks(1), "127.0.0.1:1", "external", "ER");
            var source = new ExternalTrackerReadSideSnapshot(packet, now, "external", "ER", "ER", "external-one", "127.0.0.1:1");
            recorder.CaptureSample(() => VisionLiveDisplayRenderSnapshot.Empty with
            {
                SampledAt = now, ExternalTrackerSnapshots = [source, source with { RemoteEndpoint = "127.0.0.1:2" }]
            });
            Assert.True(toggle.SetEnabled(false), toggle.LastError);
        }
        var path = Assert.Single(Directory.GetFiles(folder));
        Assert.EndsWith(".mcap", path);
        var records = Read(path);
        var settings = Assert.Single(records, r => r.Kind == "settings").Content.GetProperty("data");
        Assert.Equal("viewer", settings.GetProperty("settingsScope").GetString());
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("externalTrackerSettings").ValueKind);
        Assert.False(settings.TryGetProperty("engine", out _));
        Assert.Equal(10010, settings.GetProperty("trackerReceive").GetProperty("port").GetInt32());
        Assert.Equal(100, settings.GetProperty("sampleIntervalMilliseconds").GetDouble());
        Assert.Equal(0.75, settings.GetProperty("ballDistanceGateMeters").GetDouble());
        Assert.DoesNotContain(folder, settings.GetRawText());
        Assert.Equal(new byte[]{255, 0, 255}, records.Single(r => r.Kind == "vision").Content.GetProperty("data").GetProperty("payload").GetBytesFromBase64());
        var alignments = records.Where(r => r.Kind == "alignment").Select(r => r.Content.GetProperty("data")).ToArray();
        Assert.Equal(2, alignments.Length);
        Assert.Equal(records.First(r => r.Kind == "tracker").Content.GetProperty("sequence").GetUInt32(), alignments[0].GetProperty("trackerSequence").GetUInt32());
        Assert.Equal(JsonValueKind.Null, alignments[1].GetProperty("trackerSequence").ValueKind);
        Assert.All(alignments, a => Assert.Equal(records.Single(r => r.Kind == "sample").Content.GetProperty("sequence").GetUInt32(), a.GetProperty("sampleSequence").GetUInt32()));
        Assert.Single(records, r => r.Kind == "render");
        Assert.Equal(Enumerable.Range(0, records.Length), records.Select(r => r.Content.GetProperty("sequence").GetInt32()));
    }

    /// <summary>入力前の停止は件数ゼロで正常終了し、続く録画の識別子や件数とは混ざりません。</summary>
    [Fact]
    public void EmptyCapturesAreCompleteButHaveSeparateIdentities()
    {
        var r = Create(); using var recorder = r;
        for (int i = 0; i < 2; i++) { recorder.SetRecording(true); recorder.SetRecording(false); }
        var batches = Directory.GetFiles(folder).Select(Read).ToArray();
        Assert.Equal(2, batches.Length);
        Assert.NotEqual(batches[0][0].Content.GetProperty("recordingId").GetString(), batches[1][0].Content.GetProperty("recordingId").GetString());
        foreach (var records in batches)
        {
            Assert.Equal(new[]{"manifest","settings","manifest"}, records.Select(r => r.Kind));
            var counts = records[^1].Content.GetProperty("data").GetProperty("counts");
            Assert.All(new[]{"vision","sample","render","tracker","alignment"}, k => Assert.Equal(0, counts.GetProperty(k).GetInt32()));
        }
    }

    /// <summary>録画の確定中も生視覚と外部追跡の記録経路を止めず、停止した録画と次の録画を混ぜないことを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureOffDoesNotBlockLiveInputsOrMixRecordings(bool settingsChanged)
    {
        using var template = Create();
        template.SetRecording(true); template.SetRecording(false);
        var templatePath = Assert.Single(Directory.GetFiles(folder));
        var settings = Read(templatePath).Single(row => row.Kind == "settings").Content.GetProperty("data").Clone();
        File.Delete(templatePath);
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(5);
        var settingsReads = 0;
        using var recorder = new DebugCaptureRecorder(folder, "capture", () =>
        {
            if (Interlocked.Increment(ref settingsReads) != 2)
                return (0L, settings);

            checking.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("確定の再開を受け取れませんでした。");
            return (settingsChanged ? 1L : 0L, settings);
        });
        var capture = new VisionPacketCaptureRuntimeControl(false, changeCapture: recorder.SetRecording);
        var endpoint = new IPEndPoint(IPAddress.Loopback, 1);
        Assert.True(capture.SetEnabled(true));
        recorder.Capture([1], endpoint, DateTimeOffset.UtcNow);

        var stop = Task.Factory.StartNew(() => capture.SetEnabled(false), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? received = null;
        try
        {
            await checking.Task.WaitAsync(timeout);
            received = Task.Run(() =>
            {
                recorder.Capture([2], endpoint, DateTimeOffset.UtcNow);
                recorder.CapturePacket(new TrackerWrapperPacket { Uuid = "during-stop" }, DateTimeOffset.UtcNow,
                    endpoint.ToString(), "external", "during-stop");
            });
            await received.WaitAsync(timeout);
            Assert.False(stop.IsCompleted);
            Assert.Empty(Directory.GetFiles(folder, "*.mcap"));
            Assert.Single(Directory.GetFiles(folder, "*.mcap.partial"));
        }
        finally
        {
            resume.Set();
            await stop.WaitAsync(timeout);
            if (received is not null)
                await received.WaitAsync(timeout);
        }

        Assert.Equal(!settingsChanged, await stop);
        Assert.False(capture.Enabled);
        var previous = Directory.GetFiles(folder, "*.mcap");
        if (settingsChanged)
        {
            Assert.NotNull(capture.LastError);
            Assert.Empty(previous);
            Assert.Single(Directory.GetFiles(folder, "*.mcap.partial"));
        }
        else
        {
            Assert.Null(capture.LastError);
            var rows = Read(Assert.Single(previous));
            Assert.DoesNotContain(rows, row => row.Kind == "tracker");
            Assert.Equal((byte)1, ReadOnlyVisionByte(rows));
        }

        if (settingsChanged)
        {
            Assert.False(capture.SetEnabled(true));
            Assert.True(capture.ApplyAction(CaptureAction.StartAfterUnsaved, capture.GetActions().Version));
        }
        else
            Assert.True(capture.SetEnabled(true));
        recorder.Capture([3], endpoint, DateTimeOffset.UtcNow);
        Assert.True(capture.SetEnabled(false));
        var nextRows = Read(Assert.Single(Directory.GetFiles(folder, "*.mcap").Except(previous)));
        Assert.DoesNotContain(nextRows, row => row.Kind == "tracker");
        Assert.Equal((byte)3, ReadOnlyVisionByte(nextRows));
    }

    private static byte ReadOnlyVisionByte((string Kind, JsonElement Content)[] rows) =>
        Assert.Single(Assert.Single(rows, row => row.Kind == "vision").Content.GetProperty("data")
            .GetProperty("payload").GetBytesFromBase64());

    /// <summary>別の録画への切替にまたがった標本を混ぜず、新しい録画の標本だけを保存します。</summary>
    [Fact]
    public void SampleTakenAcrossOffAndNewOnIsNotAddedToEitherRecording()
    {
        var r = Create();
        using var recorder = r;
        var capture = new VisionPacketCaptureRuntimeControl(false, changeCapture: recorder.SetRecording);
        Assert.True(capture.SetEnabled(true));
        recorder.CaptureSample(() =>
        {
            var old = VisionLiveDisplayRenderSnapshot.Empty with { SampledAt = DateTimeOffset.UtcNow, RenderTickId = 1 };
            Assert.True(capture.SetEnabled(false));
            Assert.True(capture.SetEnabled(true));
            return old;
        });
        recorder.CaptureSample(() => VisionLiveDisplayRenderSnapshot.Empty with { SampledAt = DateTimeOffset.UtcNow, RenderTickId = 2 });
        Assert.True(capture.SetEnabled(false));

        var recordings = Directory.GetFiles(folder).Select(Read).ToArray();
        Assert.Equal(2, recordings.Length);
        Assert.Single(recordings, rows => rows.All(r => r.Kind != "sample"));
        var row = Assert.Single(recordings.SelectMany(rows => rows), row => row.Kind == "sample");
        Assert.Equal(2L, row.Content.GetProperty("data").GetProperty("renderTickId").GetInt64());
    }

    /// <summary>読み込む比較距離を途中で変更して戻した録画は未確定にし、再読込み後の新しい録画は確定します。</summary>
    [Fact]
    public void ReloadedComparisonSettingsRemainDetectableAfterValueIsRestored()
    {
        var configPath = Path.Combine(folder, "config");
        Directory.CreateDirectory(configPath);
        var json = Path.Combine(configPath, "comparison.json");
        File.WriteAllText(json, """{"TrackerComparison":{"BallDistanceGateMeters":0.5}}""");
        using var provider = (ConfigurationRoot)new ConfigurationBuilder().AddJsonFile(json).Build();
        var r = Create(configuration: provider);
        using var recorder = r;
        var capture = new VisionPacketCaptureRuntimeControl(false, changeCapture: recorder.SetRecording);
        Assert.True(capture.SetEnabled(true));

        File.WriteAllText(json, """{"TrackerComparison":{"BallDistanceGateMeters":0.75}}""");
        provider.Reload();
        Assert.Equal(0.75, provider.GetValue<double>("TrackerComparison:BallDistanceGateMeters"));
        recorder.CaptureSample(() => VisionLiveDisplayRenderSnapshot.Empty with { SampledAt = DateTimeOffset.UtcNow });
        File.WriteAllText(json, """{"TrackerComparison":{"BallDistanceGateMeters":0.5}}""");
        provider.Reload();
        Assert.Equal(0.5, provider.GetValue<double>("TrackerComparison:BallDistanceGateMeters"));

        Assert.False(capture.SetEnabled(false));
        Assert.NotNull(capture.LastError);
        Assert.Single(Directory.GetFiles(folder, "*.mcap.partial"));
        Assert.Empty(Directory.GetFiles(folder, "*.mcap"));
        Assert.False(capture.SetEnabled(true));
        Assert.True(capture.ApplyAction(CaptureAction.StartAfterUnsaved, capture.GetActions().Version));
        Assert.True(capture.SetEnabled(false));
        Assert.Single(Directory.GetFiles(folder, "*.mcap"));
    }

    /// <summary>中断、個別書込みの失敗、既存完成名との衝突を別々に起こし、不正な完成名や上書きがないことを確かめます。</summary>
    [Theory]
    [InlineData("interrupted")]
    [InlineData("bad-packet-time")]
    [InlineData("collision")]
    public void UnfinishedRecordingNeverPublishesOrOverwrites(string failure)
    {
        var r = Create(); using var recorder = r;
        recorder.SetRecording(true);
        string partial = Assert.Single(Directory.GetFiles(folder)), final = partial[..^".partial".Length];
        if (failure == "interrupted") recorder.Dispose();
        else if (failure == "bad-packet-time")
        {
            recorder.Capture([1], new IPEndPoint(IPAddress.Loopback, 1), DateTimeOffset.MinValue);
            Assert.Throws<InvalidDataException>(() => recorder.SetRecording(false));
        }
        else
        {
            File.WriteAllText(final,"既存の録画");
            Assert.Throws<IOException>(() => recorder.SetRecording(false));
            Assert.Equal("既存の録画", File.ReadAllText(final));
        }
        Assert.True(File.Exists(partial));
        if (failure != "collision") Assert.False(File.Exists(final));
    }

    /// <summary>同時に届いた生パケットを漏らさず記録し、同じ時刻でも通し番号が重複しないことを確認します。</summary>
    [Fact]
    public void ConcurrentVisionAcceptsEachPacketExactlyOnce()
    {
        var r = Create();
        using var recorder = r;
        recorder.SetRecording(true);
        var now = DateTimeOffset.UtcNow;
        var endpoint = new IPEndPoint(IPAddress.Loopback, 1);
        Parallel.For(0, 64, i => recorder.Capture([(byte)i], endpoint, now));
        recorder.SetRecording(false);
        var records = Read(Assert.Single(Directory.GetFiles(folder)));
        var ids = records.Where(x => x.Kind == "vision").Select(x =>
            (int)Assert.Single(x.Content.GetProperty("data").GetProperty("payload").GetBytesFromBase64())).Order().ToArray();
        Assert.Equal(Enumerable.Range(0, 64), ids);
        Assert.Equal(Enumerable.Range(0, records.Length), records.Select(r => r.Content.GetProperty("sequence").GetInt32()));
    }

    /// <summary>保存後にデータ部の値が一文字だけ変わった録画と、要約部の検査値が壊れた録画をいずれも拒否します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StructuralValidationRejectsCorruptDataAndSummary(bool summary)
    {
        var r = Create();
        using var recorder = r;
        recorder.SetRecording(true);
        recorder.Capture([1, 2, 3, 4, 5, 6], new IPEndPoint(IPAddress.Loopback, 1), DateTimeOffset.UtcNow);
        recorder.SetRecording(false);
        var path = Assert.Single(Directory.GetFiles(folder));
        var rows = Read(path);
        var id = rows[0].Content.GetProperty("recordingId").GetString()!;
        var counts = rows[^1].Content.GetProperty("data").GetProperty("counts").Deserialize<Dictionary<string,int>>()!;
        var bytes = File.ReadAllBytes(path);
        var index = summary ? bytes.Length - 9 : bytes.AsSpan().IndexOf("AQIDBAUG"u8);
        Assert.True(index > 0);
        if (summary) bytes[index] ^= 1;
        else bytes[index] = (byte)'B';
        File.WriteAllBytes(path, bytes);
        Assert.ThrowsAny<Exception>(() => DebugCaptureValidation.Check(path, id, counts, rows[1].Content.GetProperty("data")));
    }

    private DebugCaptureRecorder Create(IConfiguration? configuration = null, double ballGate = .75)
    {
        var options = Options.Create(new TrackerOptions { ActiveProfileName = "fast", Receive = new() { Port = 10010 } });
        var vision = Options.Create(new VisionReceiverOptions { PacketCapture = new() { DirectoryPath = folder } });
        var config = configuration ?? new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TrackerComparison:BallDistanceGateMeters"] = ballGate.ToString(System.Globalization.CultureInfo.InvariantCulture) }).Build();
        return new DebugCaptureRecorder(options, vision, new VisionReceiverRuntimeOptionsStore(
            VisionReceiverConfigurationResolver.Resolve(vision.Value, "fast")), new TrackerPublisherOptions(), config);
    }

    /// <summary>書込み側の内部状態ではなく、完成後のファイルを別の読取り器で検証します。</summary>
    private static (string Kind, JsonElement Content)[] Read(string path)
    {
        var reader = new McapReaderFactory(path);
        reader.Validate();
        return reader.ReadMessages(new McapMessageFilter()).Select(m => (m.Channel.Topic[DebugCaptureArchive.Prefix.Length..],
            JsonSerializer.Deserialize<JsonElement>(m.Data))).ToArray();
    }

    /// <summary>この試験で作成した一時フォルダーだけを削除します。</summary>
    public void Dispose() => Directory.Delete(folder, true);
}
