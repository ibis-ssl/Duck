using System.Buffers.Binary;
using System.Security.Cryptography;
using Duck.Testing.AppHost;
using static Tracker.Tests.LocalAppHostAssetStaging;

namespace Tracker.Tests;

/// <summary>ネットワークや実行資源を使わず受入資料の組と一時配置を検証します。</summary>
public sealed class LocalAppHostAssetStagingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("duck-local-assets-").FullName;
    private string Output => Path.Combine(root, "test-output", "Debug", "net10.0");
    private string Bundle => Path.Combine(root, "artifacts", "issue81-runtime-bundle", "Duck.Testing.AppHost");
    private string Helper => Path.Combine(Bundle, "cm4-transport-control");
    private string Destination => Path.Combine(Output, "cm4-transport-control");

    /// <summary>同梱された補助実行ファイルとチェックサムの組を取得でき、存在しない明示指定は例外になることを確認します。</summary>
    [Fact]
    public void ResolvesCompleteBundlePairAndRejectsInvalidOverride()
    {
        CreatePair(Helper);
        Assert.Equal(Helper, ResolveCm4TransportHelperSource(root, Output, null));
        Assert.Equal(Helper, ResolveCm4TransportHelperSource(root, Output, Helper));
        var ex = Assert.Throws<FileNotFoundException>(() => ResolveCm4TransportHelperSource(root, Output, Path.Combine(root, "missing")));
        Assert.Contains("Configured CM4 transport helper does not exist", ex.Message);
    }

    /// <summary>優先する配置先に実行ファイルかチェックサムの片方しかないとき、別の候補で補わずに拒否し、既存ファイルも変更しないことを確認します。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartialHigherPriorityPairNeverFallsBackOrMerges(bool helperOnly)
    {
        CreatePair(Helper);
        Directory.CreateDirectory(Output);
        File.Copy(helperOnly ? Helper : Helper + ".sha256", helperOnly ? Destination : Destination + ".sha256");
        Assert.Throws<InvalidOperationException>(() => ResolveCm4TransportHelperSource(root, Output, null));
        Assert.Throws<InvalidOperationException>(() => StageLocalAppHostAssets(Helper, Overlay(), Output));
        Assert.Equal(helperOnly, File.Exists(Destination));
        Assert.Equal(!helperOnly, File.Exists(Destination + ".sha256"));
        Assert.False(File.Exists(Path.Combine(Output, "crane-launch-overlay")));
    }

    /// <summary>実行ファイル・チェックサム・起動用の追加ファイルを配置し、検証後の片付けでは元の実行ファイルとチェックサムを残すことを確認します。</summary>
    [Fact]
    public void StagesWholePairThenCleansOnlyOwnedFiles()
    {
        CreatePair(Helper);
        Directory.CreateDirectory(Output);
        var overlay = Overlay();
        var staged = StageLocalAppHostAssets(Helper, overlay, Output);
        Assert.Equal(3, staged.Count);
        Cm4HelperPreflight.Validate(Destination);
        Assert.Equal(GetSha256(Helper + ".sha256"), GetSha256(Destination + ".sha256"));
        CleanupStagedAppHostAssets(staged);
        Assert.Empty(Directory.EnumerateFiles(Output));
        Assert.True(File.Exists(Helper));
        Assert.True(File.Exists(Helper + ".sha256"));
    }

    /// <summary>既に同じファイルの組があれば維持し、既存チェックサムを異なる内容に変えた場合は上書きせずに配置を拒否することを確認します。</summary>
    [Fact]
    public void ExistingMatchingPairIsPreservedAndConflictingManifestIsRejected()
    {
        CreatePair(Helper);
        Directory.CreateDirectory(Output);
        File.Copy(Helper, Destination);
        File.Copy(Helper + ".sha256", Destination + ".sha256");
        var overlay = Overlay();
        var staged = StageLocalAppHostAssets(Helper, overlay, Output);
        Assert.Single(staged);
        CleanupStagedAppHostAssets(staged);
        Assert.Equal(GetSha256(Helper), GetSha256(Destination));
        Assert.Equal(GetSha256(Helper + ".sha256"), GetSha256(Destination + ".sha256"));
        File.AppendAllText(Destination + ".sha256", "existing changed manifest");
        var hash = GetSha256(Destination + ".sha256");
        Assert.Throws<InvalidOperationException>(() => StageLocalAppHostAssets(Helper, overlay, Output));
        Assert.Equal(hash, GetSha256(Destination + ".sha256"));
        Assert.Equal(GetSha256(Helper), GetSha256(Destination));
    }

    /// <summary>起動用の追加ファイルがなければ配置した組を戻し、配置後に別の処理が変更した実行ファイルは片付けで残すことを確認します。</summary>
    [Fact]
    public void MissingOverlayRollsBackPairAndChangedStagedFileIsNotRemoved()
    {
        CreatePair(Helper);
        Directory.CreateDirectory(Output);
        Assert.Throws<FileNotFoundException>(() => StageLocalAppHostAssets(Helper, Path.Combine(root,"missing-overlay"), Output));
        Assert.Empty(Directory.EnumerateFiles(Output));
        var staged = StageLocalAppHostAssets(Helper, Overlay(), Output);
        File.AppendAllText(Destination, "changed by another actor");
        CleanupStagedAppHostAssets(staged);
        Assert.True(File.Exists(Destination));
        Assert.False(File.Exists(Destination + ".sha256"));
    }

    /// <summary>元の実行ファイルがチェックサムと一致しない場合は、探索と配置の両方で拒否し、配置先にファイルを作らないことを確認します。</summary>
    [Fact]
    public void InvalidSourcePairIsRejectedBeforeAnyPlacement()
    {
        CreatePair(Helper);
        File.AppendAllText(Helper, "modified");
        Directory.CreateDirectory(Output);
        Assert.Throws<InvalidOperationException>(() => ResolveCm4TransportHelperSource(root, Output, null));
        Assert.Throws<InvalidOperationException>(() => StageLocalAppHostAssets(Helper, Overlay(), Output));
        Assert.Empty(Directory.EnumerateFiles(Output));
    }

    /// <summary>終了時の確認が失敗しても一時配置を片付け、元からあったファイルを残し、本処理の例外があればそちらを優先して伝えることを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFinalVerificationStillCleansOwnedPairAndPreservesPrimaryException(bool hasBodyFailure)
    {
        CreatePair(Helper);
        Directory.CreateDirectory(Output);
        var overlay = Overlay();
        var existingOverlay = Path.Combine(Output, "crane-launch-overlay");
        File.Copy(overlay, existingOverlay);
        var staged = StageLocalAppHostAssets(Helper, overlay, Output);
        Assert.Equal(2, staged.Count);
        var bodyFailure = new InvalidOperationException("original test failure");
        var shutdownFailure = new IOException("shutdown verification failed");
        var secondary = new List<string>();
        var released = false;
        async Task Exercise()
        {
            Exception? original = null;
            try { if (hasBodyFailure) throw bodyFailure; }
            catch (Exception exception) { original = exception; throw; }
            finally
            {
                await FinishWithStagedAssetCleanupAsync(
                    () => Task.FromException(shutdownFailure), staged, original,
                    () => released = true, secondary.Add);
            }
        }
        var observed = await Record.ExceptionAsync(Exercise);
        Assert.Same(hasBodyFailure ? (Exception)bodyFailure : shutdownFailure, observed);
        Assert.False(File.Exists(Destination));
        Assert.False(File.Exists(Destination + ".sha256"));
        Assert.True(released);
        Assert.True(File.Exists(existingOverlay));
        Assert.Equal(GetSha256(overlay), GetSha256(existingOverlay));
        Assert.Equal(hasBodyFailure, secondary.Any(message => message.Contains(shutdownFailure.Message)));
    }

    /// <summary>一つのファイルの読み取りまたは削除が失敗しても、他の未変更ファイルを片付け、変更されたファイルは残して、失敗したパスと原因を報告することを確認します。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CleanupContinuesAfterIndividualReadOrDeleteFailure(bool readFailure)
    {
        CreatePair(Helper);
        Directory.CreateDirectory(Output);
        var overlay = Overlay();
        var staged = StageLocalAppHostAssets(Helper, overlay, Output);
        var failedPath = Path.Combine(Output, "crane-launch-overlay");
        var changedPath = Destination + ".sha256";
        File.AppendAllText(changedPath, "changed");
        var changedHash = GetSha256(changedPath);
        var failure = new IOException("injected file failure");
        var observed = Assert.Throws<AggregateException>(() => CleanupStagedAppHostAssets(
            staged,
            path => readFailure && path == failedPath ? throw failure : GetSha256(path),
            path => { if (!readFailure && path == failedPath) throw failure; File.Delete(path); }));
        var detail = Assert.Single(observed.InnerExceptions);
        Assert.Same(failure, detail.InnerException);
        Assert.Contains(failedPath, detail.Message);
        Assert.True(File.Exists(failedPath));
        Assert.False(File.Exists(Destination));
        Assert.Equal(changedHash, GetSha256(changedPath));
        Assert.True(File.Exists(Helper));
    }

    /// <summary>起動用の追加ファイルがないため配置に失敗し、片付けの削除も失敗した場合、最初の配置エラーを例外として返し、削除の失敗は別に記録することを確認します。</summary>
    [Fact]
    public void RollbackFailureDoesNotReplacePlacementFailure()
    {
        CreatePair(Helper);
        Directory.CreateDirectory(Output);
        var missing = Path.Combine(root, "missing-overlay");
        var secondary = new IOException("rollback failed");
        var diagnostics = new List<string>();
        var primary = Assert.Throws<FileNotFoundException>(() => StageLocalAppHostAssets(
            Helper, missing, Output, GetSha256,
            path => { if (path == Destination + ".sha256") throw secondary; File.Delete(path); },
            diagnostics.Add));
        Assert.Contains(missing, primary.Message);
        Assert.Contains(secondary.Message, Assert.Single(diagnostics));
        Assert.False(File.Exists(Destination));
        Assert.True(File.Exists(Destination + ".sha256"));
    }

    private string Overlay()
    {
        var path = Path.Combine(root, "overlay");
        File.WriteAllText(path, "fixture only");
        return path;
    }

    private static void CreatePair(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Synthetic header for the format check; not an executable test.
        var elf = new byte[120];
        new byte[] { 0x7f, 0x45, 0x4c, 0x46, 2, 1, 1 }.CopyTo(elf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(18), 62);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(32), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(64), 1);
        File.WriteAllBytes(path, elf);
        const string prefix = "Cm4HelperSource.";
        var assembly = typeof(Cm4HelperPreflight).Assembly;
        var hashes = assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name => { using var stream = assembly.GetManifestResourceStream(name)!; return Convert.ToHexString(SHA256.HashData(stream)) + "  " + name[prefix.Length..]; }).ToList();
        hashes.Add(GetSha256(path) + "  cm4-transport-control");
        File.WriteAllLines(path + ".sha256", hashes);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
