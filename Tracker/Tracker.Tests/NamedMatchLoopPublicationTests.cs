using System.Text;
using System.Text.Json;
using Fizzy.McapSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tracker.Diagnostics.Mcap;

namespace Tracker.Tests;

/// <summary>標準試走の名前付きMCAP確定と、通常ログ・ホストの終了結果を確認する。</summary>
public sealed class NamedMatchLoopPublicationTests
{
    private const string RunId = "trial-17";
    private const string Canonical = "duck-match-loop-trial-17.mcap";
    private const string OrdinaryLog = "現在の通常診断";
    private const string LogCategory = "Duck.Test.NamedLoop";
    private const string LoopTopic = "/duck/match/loop_diagnostic";
    private const string Metadata = "duck.match.loop_recording";

    /// <summary>既存の名前と衝突しても、旧ファイルを保ち、今回のログと周回を別名で読める。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedCollisionDoesNotFailHostOrLoseItsLog(bool appearsAfterReceipt)
    {
        var directory = Directory.CreateTempSubdirectory("duck-named-mcap-conflict-");
        try
        {
            var prior = await CreateOlderTrialAsync(directory.CreateSubdirectory("previous").FullName);
            var previousBytes = await File.ReadAllBytesAsync(prior);
            var expectedPath = Path.Combine(directory.FullName, Canonical);
            if (!appearsAfterReceipt) File.Copy(prior, expectedPath);
            using var provider = CreateRuntimeHostWriter(directory.FullName, RunId, Canonical);
            var oldGeneration = TrialMetadata(prior).Values["writerGeneration"];
            Assert.NotEqual(oldGeneration, provider.WriterGeneration);
            var receipt = MatchLoopRecordWriteResult.Failed;
            var started = false;
            var stopped = false;
            var exception = await Record.ExceptionAsync(() => RunHostAsync(provider, async (host, logger) =>
            {
                await host.StartAsync();
                started = true;
                logger.LogInformation(OrdinaryLog);
                receipt = WriteLoop(provider);
                if (appearsAfterReceipt) File.Copy(prior, expectedPath);
                await host.StopAsync();
                stopped = true;
            }));

            Assert.True(started && stopped);
            Assert.Equal(MatchLoopRecordWriteResult.Written, receipt);
            Assert.Equal(previousBytes, await File.ReadAllBytesAsync(expectedPath));
            Assert.Empty(directory.GetFiles("*.partial"));
            var recovered = CurrentCompletedFiles(directory);
            Assert.True(exception is null && recovered.Length == 1,
                $"Host error: {exception?.GetType().Name ?? "none"}; recoveries: {recovered.Length}");
            AssertRecorded(recovered[0].FullName, provider.WriterGeneration);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>標準名と一時名のみ通るLinuxの長いパスでも、今回の閉じた記録を別名で残す。</summary>
    [Fact]
    public async Task NamedCollisionAtLinuxPathLimitPreservesCurrentRecording()
    {
        if (!OperatingSystem.IsLinux()) return;

        var root = Directory.CreateTempSubdirectory("duck-loop-long-path-");
        try
        {
            var fullName = ExtendToUtf8Length(root.FullName, 4049);
            Directory.CreateDirectory(fullName);
            var previous = await CreateOlderTrialAsync(fullName);
            var oldBytes = await File.ReadAllBytesAsync(previous);
            var tooLongName = Path.Combine(fullName, $"duck-diagnostics-recovered-{new string('f', 32)}.mcap");
            Assert.Throws<PathTooLongException>(() => File.WriteAllText(tooLongName, "never written"));

            using var provider = CreateRuntimeHostWriter(fullName, RunId, Canonical);
            var receipt = MatchLoopRecordWriteResult.Failed;
            var error = await Record.ExceptionAsync(() => RunHostAsync(provider, async (host, logger) =>
            {
                await host.StartAsync();
                logger.LogInformation(OrdinaryLog);
                receipt = WriteLoop(provider);
                await host.StopAsync();
            }));

            Assert.Equal(MatchLoopRecordWriteResult.Written, receipt);
            Assert.Equal(oldBytes, await File.ReadAllBytesAsync(previous));
            var directory = new DirectoryInfo(fullName);
            var current = CurrentCompletedFiles(directory);
            Assert.True(error is null && current.Length == 1,
                $"Host error: {error?.GetType().Name ?? "none"}; current MCAP: {current.Length}; partial: {directory.GetFiles("*.partial").Length}");
            Assert.Empty(directory.GetFiles("*.partial"));
            AssertRecorded(current[0].FullName, provider.WriterGeneration);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>標準名を占有するディレクトリの中身を保ち、今回分は閉じて別名で残す。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryAtCanonicalNamePreservesPreviousResourceAndCurrentMcap(bool useLink)
    {
        if (useLink && !OperatingSystem.IsLinux()) return;

        var root = Directory.CreateTempSubdirectory("duck-loop-directory-destination-");
        try
        {
            var canonical = Path.Combine(root.FullName, Canonical);
            var previous = Directory.CreateDirectory(useLink ? Path.Combine(root.FullName, "old") : canonical);
            if (useLink) Directory.CreateSymbolicLink(canonical, previous.FullName);
            var marker = Path.Combine(previous.FullName, "keep.txt");
            await File.WriteAllTextAsync(marker, "既存ディレクトリの記録");

            using var provider = CreateRuntimeHostWriter(root.FullName, RunId, Canonical);
            var receipt = MatchLoopRecordWriteResult.Failed;
            var failure = await Record.ExceptionAsync(() => RunHostAsync(provider, async (host, logger) =>
            {
                await host.StartAsync();
                logger.LogInformation(OrdinaryLog);
                receipt = WriteLoop(provider);
                await host.StopAsync();
            }));

            Assert.Equal(MatchLoopRecordWriteResult.Written, receipt);
            Assert.True(Directory.Exists(canonical));
            if (useLink) Assert.Equal(previous.FullName, new DirectoryInfo(canonical).LinkTarget);
            Assert.Equal("既存ディレクトリの記録", await File.ReadAllTextAsync(marker));
            Assert.Single(previous.GetFiles());
            var current = CurrentCompletedFiles(root);
            Assert.True(failure is null && current.Length == 1,
                $"Host error: {failure?.GetType().Name ?? "none"}; current MCAP: {current.Length}; partial: {root.GetFiles("*.partial").Length}");
            Assert.Empty(root.GetFiles("*.partial"));
            AssertRecorded(current[0].FullName, provider.WriterGeneration);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>標準名が空でも出力先に書き込めなくなれば、閉じた記録を残して確定失敗を返す。</summary>
    [Fact]
    public async Task DeniedPublicationWithoutOccupiedNameKeepsSealedPartial()
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;

        var directory = Directory.CreateTempSubdirectory("duck-loop-denied-publication-");
        var originalMode = File.GetUnixFileMode(directory.FullName);
        try
        {
            using var provider = CreateRuntimeHostWriter(directory.FullName, RunId, Canonical);
            var receipt = MatchLoopRecordWriteResult.Failed;
            var hostStopped = false;
            var failure = await Record.ExceptionAsync(() => RunHostAsync(provider, async (host, logger) =>
            {
                await host.StartAsync();
                logger.LogInformation(OrdinaryLog);
                receipt = WriteLoop(provider);
                await host.StopAsync();
                hostStopped = true;
                File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }));

            Assert.True(hostStopped);
            Assert.Equal(MatchLoopRecordWriteResult.Written, receipt);
            Assert.True(failure is IOException or UnauthorizedAccessException, $"Host error: {failure?.GetType().Name ?? "none"}");
            Assert.Empty(directory.GetFiles("*.mcap"));
            var retained = Assert.Single(directory.GetFiles("*.partial"));
            AssertRecorded(retained.FullName, provider.WriterGeneration);
        }
        finally
        {
            File.SetUnixFileMode(directory.FullName, originalMode);
            directory.Delete(recursive: true);
        }
    }

    /// <summary>標準名と退避名の両方が埋まっていれば、失敗を返し、閉じた今回の一時ファイルも残す。</summary>
    [Fact]
    public async Task BlockedRecoveryKeepsSealedPartialAndReturnsFailure()
    {
        var directory = Directory.CreateTempSubdirectory("duck-loop-recovery-blocked-");
        try
        {
            var previous = await CreateOlderTrialAsync(directory.FullName);
            var oldBytes = await File.ReadAllBytesAsync(previous);
            using var provider = CreateRuntimeHostWriter(directory.FullName, RunId, Canonical);
            var occupied = new[]
            {
                Path.Combine(directory.FullName, $"duck-diagnostics-recovered-{provider.WriterGeneration}.mcap"),
                Path.Combine(directory.FullName, $"r-{provider.WriterGeneration[..16]}.mcap"),
            };
            foreach (var name in occupied) await File.WriteAllTextAsync(name, "他の成果物");
            var receipt = MatchLoopRecordWriteResult.Failed;
            var hostStopped = false;
            var error = await Record.ExceptionAsync(() => RunHostAsync(provider, async (host, logger) =>
            {
                await host.StartAsync();
                logger.LogInformation(OrdinaryLog);
                receipt = WriteLoop(provider);
                await host.StopAsync();
                hostStopped = true;
            }));

            Assert.True(hostStopped);
            Assert.Equal(MatchLoopRecordWriteResult.Written, receipt);
            Assert.Equal(oldBytes, await File.ReadAllBytesAsync(previous));
            foreach (var name in occupied) Assert.Equal("他の成果物", await File.ReadAllTextAsync(name));
            var partial = directory.GetFiles("*.partial");
            Assert.True(error is IOException && partial.Length == 1,
                $"Host error: {error?.GetType().Name ?? "none"}; partial: {partial.Length}");
            AssertRecorded(partial[0].FullName, provider.WriterGeneration);
            Assert.Equal(3, directory.GetFiles("*.mcap").Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>同じ試合IDで3回続けても各世代の通常ログと周回を識別して読める。</summary>
    [Fact]
    public async Task ThreeConsecutiveRecordingsKeepAllWriterGenerations()
    {
        var directory = Directory.CreateTempSubdirectory("duck-loop-three-generations-");
        try
        {
            var writerGenerations = new HashSet<string>(StringComparer.Ordinal);
            var canonical = Path.Combine(directory.FullName, Canonical);
            byte[]? original = null;
            for (var trial = 0; trial < 3; trial++)
            {
                using var provider = CreateRuntimeHostWriter(directory.FullName, RunId, Canonical);
                Assert.True(writerGenerations.Add(provider.WriterGeneration));
                await RunHostAsync(provider, async (host, logger) =>
                {
                    await host.StartAsync();
                    logger.LogInformation(OrdinaryLog);
                    Assert.Equal(MatchLoopRecordWriteResult.Written, WriteLoop(provider));
                    await host.StopAsync();
                });
                original ??= await File.ReadAllBytesAsync(canonical);
            }

            Assert.Equal(original, await File.ReadAllBytesAsync(canonical));
            Assert.Empty(directory.GetFiles("*.partial"));
            var results = directory.GetFiles("*.mcap");
            Assert.Equal(3, results.Length);
            foreach (var file in results)
            {
                var generation = TrialMetadata(file.FullName).Values["writerGeneration"];
                Assert.True(writerGenerations.Remove(generation));
                AssertRecorded(file.FullName, generation);
            }
            Assert.Empty(writerGenerations);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string ExtendToUtf8Length(string directory, int length)
    {
        var remaining = length - Encoding.UTF8.GetByteCount(directory);
        Assert.True(remaining >= 2);
        while (remaining > 0)
        {
            var component = Math.Min(180, remaining - 1);
            if (remaining - component == 2) component--;
            directory = Path.Combine(directory, new string('d', component));
            remaining -= component + 1;
        }
        return directory;
    }

    private static FileInfo[] CurrentCompletedFiles(DirectoryInfo directory) =>
        directory.GetFiles("*.mcap").Where(file => file.Name != Canonical).ToArray();

    /// <summary>衝突がなければ、標準名の一つのMCAPに診断と周回が入る。</summary>
    [Fact]
    public async Task NamedRecordingKeepsCanonicalFileWhenAvailable()
    {
        var directory = Directory.CreateTempSubdirectory("duck-named-mcap-success-");
        try
        {
            using var provider = CreateRuntimeHostWriter(directory.FullName, RunId, Canonical);
            await RunHostAsync(provider, async (host, logger) =>
            {
                await host.StartAsync();
                logger.LogInformation(OrdinaryLog);
                Assert.Equal(MatchLoopRecordWriteResult.Written, WriteLoop(provider));
                await host.StopAsync();
            });
            var result = Assert.Single(directory.GetFiles());
            Assert.Equal(Canonical, result.Name);
            AssertRecorded(result.FullName, provider.WriterGeneration);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>標準の試合名でない録画の確定エラーは引き続き呼び出し元に返す。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryFileCollisionStillFailsRecording(bool runIdPresent)
    {
        var directory = Directory.CreateTempSubdirectory("duck-ordinary-mcap-conflict-");
        try
        {
            const string unrelatedName = "ordinary.mcap";
            var previous = Path.Combine(directory.FullName, unrelatedName);
            await File.WriteAllTextAsync(previous, "通常側の既存ファイル");
            using var provider = CreateRuntimeHostWriter(directory.FullName, runIdPresent ? RunId : null, unrelatedName);
            await Assert.ThrowsAsync<IOException>(() => RunHostAsync(provider, async (host, logger) =>
            {
                await host.StartAsync();
                logger.LogInformation(OrdinaryLog);
                await host.StopAsync();
            }));
            Assert.Equal("通常側の既存ファイル", await File.ReadAllTextAsync(previous));
            Assert.Single(directory.GetFiles());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>通常起動の自動命名は、試合IDの設定が残っていても別名退避へ変わらない。</summary>
    [Fact]
    public async Task OrdinaryStartupKeepsItsAutomaticOutput()
    {
        var directory = Directory.CreateTempSubdirectory("duck-ordinary-mcap-success-");
        try
        {
            using var provider = CreateRuntimeHostWriter(directory.FullName, RunId, null);
            await RunHostAsync(provider, async (host, logger) =>
            {
                await host.StartAsync();
                logger.LogInformation(OrdinaryLog);
                await host.StopAsync();
            });
            var result = Assert.Single(directory.GetFiles());
            Assert.StartsWith("duck-diagnostics-", result.Name, StringComparison.Ordinal);
            AssertOrdinaryLog(result.FullName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>ホスト自身の失敗とキャンセルは別の診断ファイルで置き換えない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedPathPreservesActualHostFailure(bool canceled)
    {
        var directory = Directory.CreateTempSubdirectory("duck-named-mcap-host-failure-");
        try
        {
            var previous = await CreateOlderTrialAsync(directory.FullName);
            var bytes = await File.ReadAllBytesAsync(previous);
            using var provider = CreateRuntimeHostWriter(directory.FullName, RunId, Canonical);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Exception expected = canceled
                ? new OperationCanceledException(cancellation.Token)
                : new IOException("host failure");
            var observed = await Record.ExceptionAsync(() => RunHostAsync(provider, (_, _) => Task.FromException(expected)));
            Assert.Same(expected, observed);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(previous));
            Assert.Single(directory.GetFiles());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<string> CreateOlderTrialAsync(string directory)
    {
        using var provider = CreateRuntimeHostWriter(directory, RunId, Canonical);
        await RunHostAsync(provider, async (host, logger) =>
        {
            await host.StartAsync();
            logger.LogInformation("前回の診断");
            await host.StopAsync();
        });
        return Path.Combine(directory, Canonical);
    }

    private static McapDiagnosticsLoggerProvider CreateRuntimeHostWriter(string directory, string? runId, string? name)
    {
        var options = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tracker:Diagnostics:DirectoryPath"] = directory,
            ["Testing:Diagnostics:MatchLoop:RunId"] = runId,
            ["Tracker:Diagnostics:CompletedFileName"] = name,
        }).Build();
        return new McapDiagnosticsLoggerProvider(
            options["Tracker:Diagnostics:DirectoryPath"],
            matchLoopRunId: options["Testing:Diagnostics:MatchLoop:RunId"],
            completedFileName: options["Tracker:Diagnostics:CompletedFileName"]);
    }

    private static async Task RunHostAsync(McapDiagnosticsLoggerProvider provider, Func<IHost, ILogger, Task> run)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.AddFilter(LogCategory, LogLevel.Information);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        await McapDiagnosticsHostRunner.RunAsync(factory, provider,
            new McapHostExecutionFailure(), () => run(host, factory.CreateLogger(LogCategory)));
    }

    private static MatchLoopRecordWriteResult WriteLoop(McapDiagnosticsLoggerProvider provider)
    {
        var now = DateTimeOffset.UtcNow;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, kind = "loop", runId = RunId, loopName = "continuation",
            iteration = 1L, matchOutcome = "in_progress", observedAtUtc = now, record = new { step = 1 },
        });
        return provider.TryWriteMatchLoopRecord(new MatchLoopRecordId(RunId, "continuation", 1), payload, now);
    }

    private static McapMetadata TrialMetadata(string mcap)
        => Assert.Single(new McapReaderFactory(mcap).ReadMetadata().Where(item => item.Name == Metadata));

    private static void AssertRecorded(string mcap, string writerGeneration)
    {
        Assert.Equal(writerGeneration, TrialMetadata(mcap).Values["writerGeneration"]);
        Assert.Single(new McapReaderFactory(mcap).ReadMessages(new McapMessageFilter { Topic = LoopTopic }));
        AssertOrdinaryLog(mcap);
    }

    private static void AssertOrdinaryLog(string mcap)
    {
        var reader = new McapReaderFactory(mcap);
        Assert.Single(reader.ReadMessages(new McapMessageFilter { Topic = "/diagnostics" }).Where(message =>
        {
            using var data = JsonDocument.Parse(message.Data);
            return data.RootElement.GetProperty("message").GetString() == OrdinaryLog;
        }));
    }
}
