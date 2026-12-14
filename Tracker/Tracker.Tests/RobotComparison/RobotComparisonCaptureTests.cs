using System.IO.Compression;
using System.Text.Json;
using Duck.Testing.AppHost;
using Google.Protobuf;
using Tracker.CaptureReplay;
using Tracker.Core;
using Tracker.Diagnostics.Mcap;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>実際の録画形式から比較対象を選び、同じ入力で各方式を検証できることを確認する。</summary>
public sealed class RobotComparisonCaptureTests
{
    /// <summary>先着・後着・対象なしを録画順に渡し、撮影時刻と照会時刻、機体の選択を確かめる。</summary>
    [Theory]
    [InlineData("match.mcap")]
    [InlineData("recording.mcap")]
    [InlineData("capture.jsonl.gz")]
    public void RecordingAndExportedStreamProduceTheSameTrace(string name)
    {
        var directory = Directory.CreateTempSubdirectory("duck-comparison-");
        try
        {
            var path = Path.Combine(directory.FullName, name);
            var frames = new[] { Frame(0, 1, -110), Frame(1, 0.95, 520), Frame(0, 1.05, null) };
            Write(path, frames);
            var normalized = Run(path, "--robot", "Y2", "--export-input");
            Assert.True(normalized.Code == 0, normalized.Errors);
            var rows = normalized.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(4, rows.Length);
            Assert.Equal("Y2\t1\t1000000000\t1000000000\t0\tY\t2\t-110\t30\t-0.5", rows[1]);
            Assert.Equal("Y2\t2\t950000000\t1000000000\t1\tY\t2\t520\t30\t-0.5", rows[2]);
            Assert.Equal("Y2\t3\t0\t1050000000\t-1\tY\t2\t0\t0\t0", rows[3]);
            var tab = Path.Combine(directory.FullName, "export.tsv");
            File.WriteAllText(tab, normalized.Output);
            var args = new[] { "--parts", "er", "--parameters", "native", "--trace", "blocks" };
            var direct = Run([path, "--robot", "Y2", .. args]);
            var converted = Run([tab, .. args]);
            Assert.True(direct.Code == 0, direct.Errors);
            Assert.True(converted.Code == 0, converted.Errors);
            Assert.Equal(direct.Output, converted.Output);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>同じ番号の複数観測は暗黙に間引かず、存在しない機体や未計測の向きも捏造しない。</summary>
    [Fact]
    public void AmbiguousOrUnknownRobotIsNotSilentlyReplaced()
    {
        var directory = Directory.CreateTempSubdirectory("duck-comparison-");
        try
        {
            var path = Path.Combine(directory.FullName, "capture.jsonl.gz");
            var frame = Frame(0, 1, 70);
            var yellow = frame.Detection.RobotsYellow;
            yellow.Add(yellow.Single().Clone());
            Write(path, [frame]);
            Assert.Equal(2, Run(path, "--robot", "Y2", "--export-input").Code);
            Assert.Equal(2, Run(path, "--robot", "Y7", "--export-input").Code);
            Assert.Equal(0, Run(path, "--robot", "B2", "--export-input").Code);
            yellow.RemoveAt(1);
            yellow[0].ClearOrientation();
            Write(path, [frame]);
            Assert.Equal(2, Run(path, "--robot", "Y2", "--export-input").Code);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>破損した録画を有効な空の比較結果として受理しない。</summary>
    [Fact]
    public void BrokenRecordingIsAnInputError()
    {
        var directory = Directory.CreateTempSubdirectory("duck-comparison-");
        try
        {
            var path = Path.Combine(directory.FullName, "broken.mcap");
            File.WriteAllBytes(path, [0, 1, 2, 3]);
            Assert.Equal(2, Run(path, "--robot", "Y2", "--export-input").Code);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>UNIX 時刻を使うときも製品が採用した撮影時刻は元の ns を 1 ns も失わない。</summary>
    [Fact]
    public void ProductTracePreservesEpochNanoseconds()
    {
        var path = Path.GetTempFileName();
        try
        {
            const long start = 1_797_299_000_000_000_001;
            using (var writer = File.CreateText(path))
            {
                writer.WriteLine("case\tstep\tsource_ns\tquery_ns\tcamera\tteam\tid\tx_mm\ty_mm\tangle_rad");
                for (var i = 0; i < 30; i++)
                {
                    var ns = start + i * 16_000_000;
                    writer.WriteLine($"epoch\t{i + 1}\t{ns}\t{ns}\t{i % 2}\tY\t3\t{i}\t10\t0");
                }
            }
            var trace = Run(path, "--parts", "runtime", "--parameters", "sim");
            Assert.True(trace.Code == 0, trace.Errors);
            var observations = trace.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Select(row => row.Split('\t')).Where(row => row[7] == "obs").ToArray();
            Assert.NotEmpty(observations);
            Assert.All(observations, row => Assert.Equal(0, (long.Parse(row[2]) - start) % 16_000_000));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SSL_WrapperPacket Frame(uint camera, double time, float? x)
    {
        var detection = new SSL_DetectionFrame { CameraId = camera, TCapture = time, TSent = time + 0.01 };
        detection.RobotsBlue.Add(new SSL_DetectionRobot { RobotId = 2, X = -300, Y = -10, Orientation = 1 });
        if (x is { } value)
        {
            detection.RobotsYellow.Add(new SSL_DetectionRobot { RobotId = 2, X = value, Y = 30, Orientation = -0.5f });
        }
        return new SSL_WrapperPacket { Detection = detection };
    }

    private static void Write(string path, SSL_WrapperPacket[] frames)
    {
        var at = DateTimeOffset.UnixEpoch.AddDays(20_000);
        if (path.EndsWith("match.mcap", StringComparison.Ordinal))
        {
            var dir = Path.GetDirectoryName(path)!;
            var file = Path.Combine(dir, "observer.jsonl");
            File.WriteAllLines(file,
            [
                JsonSerializer.Serialize(new { kind = "observer_started", utc = at }),
                .. frames.Select(f => JsonSerializer.Serialize(new
                {
                    kind = "vision", source = "ssl-vision", receivedUtc = at, payloadBase64 = f.ToByteArray(),
                })),
                JsonSerializer.Serialize(new { kind = "observer_stopped", utc = at.AddSeconds(2), allReceived = true }),
            ]);
            WindowsMatchMcapArchive.Write(dir, file, path, new WindowsMatchMcapArchiveEvidence());
        }
        else if (path.EndsWith(".mcap", StringComparison.Ordinal))
        {
            var config = RuntimeTrackerConfigurationResolver.Resolve(new RuntimeTrackerOptions()).EngineSettings;
            var settings = JsonSerializer.SerializeToNode(config)!.AsObject();
            settings["AreaSelection"] = JsonSerializer.SerializeToNode(
                new { Enabled = false, Scope = "all-field", CoordinateSystem = "ssl-field-center", Units = "mm" });
            using var writer = new RecordingMcapWriter(path, "robot", at, JsonSerializer.SerializeToElement(settings), "initial");
            for (var i = 0; i < frames.Length; i++)
            {
                writer.WriteRawPacket(frames[i].ToByteArray(), at, "camera", (ulong)i);
                writer.WritePacketContext(new RecordingMcapPacketContext((ulong)i, i + 1, "initial", true, true, null), at);
            }
            writer.Complete(at.AddSeconds(2));
        }
        else
        {
            using var writer = new StreamWriter(new GZipStream(File.Create(path), CompressionMode.Compress));
            foreach (var frame in frames)
            {
                writer.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, receivedAt = at, payloadBase64 = frame.ToByteArray() }));
            }
        }
    }

    private static (int Code, string Output, string Errors) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var code = CaptureReplayCommand.Run(["compare-robots", .. args], output, errors);
        return (code, output.ToString(), errors.ToString());
    }
}
