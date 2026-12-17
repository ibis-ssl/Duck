using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>DebugHost の記録先と再生元をコンテナに割り当てる際の作成条件とアクセス権を検証します。</summary>
public sealed class DebugHostCaptureMountSettingsTests
{
    /// <summary>ローカルアプリデータ配下に実行 ID ごとの記録先を作り、コンテナから書き込める設定にすることを確認します。</summary>
    [Fact]
    public void CreateCapture_UsesRunScopedLocalAppDataAndCreatesOnlyNewDirectory()
    {
        var testRoot = CreateTestRoot();
        var localAppData = Path.Combine(testRoot, "LocalAppData");
        Directory.CreateDirectory(localAppData);
        var runId = Guid.NewGuid().ToString("N");

        try
        {
            var settings = DebugHostCaptureMountSettings.CreateCapture(localAppData, runId);

            Assert.Equal(
                Path.GetFullPath(Path.Combine(localAppData, "Duck", "Aspire", runId, "captures")),
                settings.HostDirectory);
            Assert.Equal("/data/captures", settings.ContainerDirectory);
            Assert.False(settings.IsReadOnly);
            Assert.True(Directory.Exists(settings.HostDirectory));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    /// <summary>安全でない実行 ID を拒否し、ローカルアプリデータの内外に新しい項目を作らないことを確認します。</summary>
    [Theory]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("run/id")]
    [InlineData("run\\id")]
    [InlineData("run:id")]
    public void CreateCapture_RejectsUnsafeRunIdBeforeWritingOutsideLocalAppData(string runId)
    {
        var testRoot = CreateTestRoot();
        var localAppData = Path.Combine(testRoot, "LocalAppData");
        Directory.CreateDirectory(localAppData);

        try
        {
            Assert.Throws<ArgumentException>(() => DebugHostCaptureMountSettings.CreateCapture(localAppData, runId));
            Assert.Empty(Directory.EnumerateFileSystemEntries(localAppData));
            Assert.Equal(localAppData, Assert.Single(Directory.EnumerateFileSystemEntries(testRoot)));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    /// <summary>実行 ID のディレクトリが既にあれば、既存のファイルを保ち、記録先を新設せずに拒否することを確認します。</summary>
    [Fact]
    public void CreateCapture_RejectsPreexistingRunDirectoryWithoutChangingItsContents()
    {
        var testRoot = CreateTestRoot();
        var localAppData = Path.Combine(testRoot, "LocalAppData");
        var runId = Guid.NewGuid().ToString("N");
        var runDirectory = Path.Combine(localAppData, "Duck", "Aspire", runId);
        Directory.CreateDirectory(runDirectory);
        var sentinelPath = Path.Combine(runDirectory, "owner-data.bin");
        var sentinel = new byte[] { 1, 3, 5, 7, 11 };
        File.WriteAllBytes(sentinelPath, sentinel);

        try
        {
            Assert.Throws<InvalidOperationException>(() => DebugHostCaptureMountSettings.CreateCapture(localAppData, runId));
            Assert.Equal(sentinel, File.ReadAllBytes(sentinelPath));
            Assert.False(Directory.Exists(Path.Combine(runDirectory, "captures")));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    /// <summary>再生元には既存の絶対パスを読み取り専用で割り当て、存在しないディレクトリは作成しないことを確認します。</summary>
    [Fact]
    public void CreateReplay_UsesExistingAbsoluteDirectoryReadOnlyAndNeverCreatesOrChangesSource()
    {
        var testRoot = CreateTestRoot();
        var replayDirectory = Path.Combine(testRoot, "saved-capture");
        Directory.CreateDirectory(replayDirectory);
        var sentinelPath = Path.Combine(replayDirectory, "record.bin");
        var sentinel = new byte[] { 2, 4, 6, 8 };
        File.WriteAllBytes(sentinelPath, sentinel);

        try
        {
            var settings = DebugHostCaptureMountSettings.CreateReplay(replayDirectory);

            Assert.Equal(Path.GetFullPath(replayDirectory), settings.HostDirectory);
            Assert.Equal("/data/replay", settings.ContainerDirectory);
            Assert.True(settings.IsReadOnly);
            Assert.Equal(sentinel, File.ReadAllBytes(sentinelPath));
            Assert.Throws<ArgumentException>(() => DebugHostCaptureMountSettings.CreateReplay("relative-capture-path"));
            Assert.Throws<DirectoryNotFoundException>(() =>
                DebugHostCaptureMountSettings.CreateReplay(Path.Combine(testRoot, "missing")));
            Assert.False(Directory.Exists(Path.Combine(testRoot, "missing")));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    /// <summary>上位ディレクトリが外部を指すシンボリックリンクなら、リンク先の内容を変えずに記録先の作成を拒否することを確認します。</summary>
    [Fact]
    public void CreateCapture_RejectsReparsePointAncestorWithoutChangingExternalTarget()
    {
        var testRoot = CreateTestRoot();
        var localAppData = Path.Combine(testRoot, "LocalAppData");
        var externalTarget = Path.Combine(testRoot, "external-target");
        Directory.CreateDirectory(localAppData);
        Directory.CreateDirectory(externalTarget);
        var sentinelPath = Path.Combine(externalTarget, "owner-data.bin");
        var sentinel = new byte[] { 13, 17, 19, 23 };
        File.WriteAllBytes(sentinelPath, sentinel);
        var linkedDuckDirectory = Path.Combine(localAppData, "Duck");

        try
        {
            try
            {
                Directory.CreateSymbolicLink(linkedDuckDirectory, externalTarget);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw Xunit.Sdk.SkipException.ForSkip($"Directory symbolic links are unavailable: {exception.Message}");
            }
            catch (PlatformNotSupportedException exception)
            {
                throw Xunit.Sdk.SkipException.ForSkip($"Directory symbolic links are unavailable: {exception.Message}");
            }

            Assert.Throws<InvalidOperationException>(() =>
                DebugHostCaptureMountSettings.CreateCapture(localAppData, Guid.NewGuid().ToString("N")));
            Assert.Equal(sentinel, File.ReadAllBytes(sentinelPath));
            Assert.Equal(new[] { sentinelPath }, Directory.GetFileSystemEntries(externalTarget));
        }
        finally
        {
            if (Directory.Exists(linkedDuckDirectory))
            {
                Directory.Delete(linkedDuckDirectory);
            }
            Directory.Delete(testRoot, recursive: true);
        }
    }

    private static string CreateTestRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "duck-debug-host-capture-mount-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
