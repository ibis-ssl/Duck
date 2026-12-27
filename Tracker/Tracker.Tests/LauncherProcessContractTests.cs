using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace Tracker.Tests;

/// <summary>起動元の作業木選択、ログ確保、AppHost の終了値とログ回収を検証します。</summary>
public sealed class LauncherProcessContractTests
{
    /// <summary>Proto の準備計画では既存の保管先を使う入力と取得が必要な入力を区別し、ファイル構成や Git のインデックスを変えないことを確認します。</summary>
    [Fact]
    public async Task ProtoPreparationPlanIdentifiesLocalAndRemoteSourcesWithoutWriting()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var gameStore = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        Directory.Move(gameStore, Path.Combine(fixture.Root, ".git", "saved-game-controller-store"));
        var environment = Launcher.CreateRestrictedGitEnvironment();
        var filesBefore = Directory.EnumerateFileSystemEntries(fixture.Root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var indexPath = Path.Combine(fixture.Root, ".git", "index");
        var indexBefore = File.ReadAllBytes(indexPath);

        var targets = await Launcher.InspectProtoPreparationTargetsAsync(fixture.Root, environment);

        var remote = Assert.Single(targets, target => target.Fetch);
        Assert.Equal(gameStore, remote.ObjectStorePath);
        Assert.Equal(fixture.Worktree("ssl-game-controller"), remote.WorkingCopyPath);
        Assert.Equal("https://github.com/RoboCup-SSL/ssl-game-controller", remote.Url);
        var local = Assert.Single(targets, target => !target.Fetch);
        Assert.Equal(fixture.Worktree("ssl-simulation-protocol"), local.WorkingCopyPath);
        Assert.True(Directory.Exists(local.ObjectStorePath));
        Assert.Equal(filesBefore, Directory.EnumerateFileSystemEntries(fixture.Root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal).ToArray());
        Assert.Equal(indexBefore, File.ReadAllBytes(indexPath));
    }

    /// <summary>通常の準備で必要な Proto がなければ、外部から取得せず作業コピーも作らずに失敗することを確認します。</summary>
    [Fact]
    public async Task NormalPreparationNeverFetchesMissingProto()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        Directory.Move(store, Path.Combine(fixture.Root, ".git", "saved-game-controller-store"));
        var fetches = 0;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root,
                fetchMissing: (_, _, _) => { fetches++; return Task.CompletedTask; }));

        Assert.Contains("no network fetch was attempted", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, fetches);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>submodule.update の検査診断は終了値にかかわらず取得前に停止させます。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UpdateConfigDiagnosticStopsBeforeFetchAndStart(int exitCode)
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        Directory.Move(store, Path.Combine(fixture.Root, ".git", "saved-game-controller-store"));
        var fetches = 0;
        var starts = 0;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (_, _, _) => { fetches++; return Task.CompletedTask; },
                captureUpdateConfig: _ => Task.FromResult((exitCode, string.Empty, "synthetic config diagnostic")));
            starts++;
        });

        Assert.Contains("uninspectable update command", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, fetches);
        Assert.Equal(0, starts);
    }

    /// <summary>配置失敗時も全 staging 領域を回収し、元の失敗と配置済み先を報告します。</summary>
    [Fact]
    public async Task StagingCleanupFailurePreservesPlacementFailureAndAttemptsEveryArea()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var names = new[] { "ssl-game-controller", "ssl-simulation-protocol" };
        var savedStores = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", name);
            var saved = Path.Combine(fixture.Root, ".git", $"saved-{name}");
            Directory.Move(store, saved);
            savedStores[name] = saved;
        }

        var fetchCount = 0;
        var placementCount = 0;
        var cleanupAttempts = new List<string>();
        var placedDestination = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", names[0]);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (path, _, _) =>
                {
                    var name = names[fetchCount++];
                    Directory.Move(savedStores[name], path);
                    return Task.CompletedTask;
                },
                placeStagedStore: (source, destination) =>
                {
                    if (placementCount++ == 0) Directory.Move(source, destination);
                    else throw new IOException("synthetic second placement failure");
                },
                cleanupStagingArea: path =>
                {
                    cleanupAttempts.Add(path);
                    if (cleanupAttempts.Count == 1) throw new IOException("synthetic cleanup failure");
                    Directory.Delete(path, recursive: true);
                }));

        Assert.Contains("synthetic second placement failure", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains(placedDestination, failure.Message, StringComparison.Ordinal);
        Assert.Contains("Staging cleanup failed", failure.Message, StringComparison.Ordinal);
        Assert.Equal(2, cleanupAttempts.Count);
        Assert.True(Directory.Exists(placedDestination));
        Assert.True(Directory.Exists(cleanupAttempts[0]));
        Assert.False(Directory.Exists(cleanupAttempts[1]));
    }

    /// <summary>取得失敗と回収失敗が重なっても主原因と残留先を示し、全 staging 領域を回収します。</summary>
    [Fact]
    public async Task FetchFailureAndStagingCleanupFailurePreservePrimaryErrorAndTryEveryArea()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var names = new[] { "ssl-game-controller", "ssl-simulation-protocol" };
        var savedStores = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", name);
            var saved = Path.Combine(fixture.Root, ".git", $"saved-{name}");
            Directory.Move(store, saved);
            savedStores[name] = saved;
        }

        var fetchCount = 0;
        var starts = 0;
        var cleanupAttempts = new List<string>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: async (path, _, _) =>
                {
                    var name = names[fetchCount++];
                    if (fetchCount == 2)
                    {
                        Directory.CreateDirectory(path);
                        await File.WriteAllTextAsync(Path.Combine(path, "partial"), "synthetic partial acquisition");
                        throw new IOException("synthetic primary acquisition failure");
                    }
                    Directory.Move(savedStores[name], path);
                },
                cleanupStagingArea: path =>
                {
                    cleanupAttempts.Add(path);
                    if (cleanupAttempts.Count == 1) throw new IOException("synthetic staging cleanup failure");
                    Directory.Delete(path, recursive: true);
                });
            starts++;
        });

        Assert.Contains("synthetic primary acquisition failure", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("Staging cleanup failed", failure.Message, StringComparison.Ordinal);
        Assert.Contains(cleanupAttempts[0], failure.Message, StringComparison.Ordinal);
        Assert.Equal(2, fetchCount);
        Assert.Equal(0, starts);
        Assert.Equal(2, cleanupAttempts.Count);
        Assert.True(Directory.Exists(cleanupAttempts[0]));
        Assert.False(Directory.Exists(cleanupAttempts[1]));
    }

    /// <summary>二件目の取得失敗時は読み取り専用の Git pack を含む両方の一時領域だけを回収します。</summary>
    [Fact]
    public Task SecondFetchFailureRemovesOwnedReadOnlyPacks() => CheckSecondFetchCleanupAsync(linkOtherRun: false);

    /// <summary>一時領域にリンクがあっても別の取得先にあるファイルと属性は変更されません。</summary>
    [DirectorySymbolicLinksFact]
    public Task SecondFetchFailureLeavesLinkedOtherRunUntouched() => CheckSecondFetchCleanupAsync(linkOtherRun: true);

    private static async Task CheckSecondFetchCleanupAsync(bool linkOtherRun)
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var modules = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external");
        string[] names = ["ssl-game-controller", "ssl-simulation-protocol"];
        string Saved(string name) => Path.Combine(fixture.Root, ".git", $"saved-{name}");
        foreach (var name in names) Directory.Move(Path.Combine(modules, name), Saved(name));

        var otherRun = Directory.CreateDirectory(Path.Combine(modules, "duck-proto-other-run"));
        var sentinel = Path.Combine(otherRun.FullName, "keep.idx");
        await File.WriteAllTextAsync(sentinel, "keep me");
        File.SetAttributes(sentinel, File.GetAttributes(sentinel) | FileAttributes.ReadOnly);
        var otherAttributes = File.GetAttributes(sentinel);
        var areas = new List<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: async (store, _, _) =>
                {
                    areas.Add(Path.GetDirectoryName(store)!);
                    if (areas.Count == 2)
                    {
                        Directory.CreateDirectory(store);
                        await File.WriteAllTextAsync(Path.Combine(store, "partial"), "partial");
                        throw new IOException("second Proto fetch failed");
                    }

                    Directory.Move(Saved(names[0]), store);
                    var packFiles = Directory.GetFiles(Path.Combine(store, "objects", "pack"), "pack-*");
                    Assert.Contains(packFiles, f => f.EndsWith(".idx", StringComparison.Ordinal));
                    Assert.Contains(packFiles, f => f.EndsWith(".pack", StringComparison.Ordinal));
                    foreach (var file in packFiles)
                        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
                    if (linkOtherRun) CreateDirectoryLink(Path.Combine(store, "other-run"), otherRun.FullName);
                }));

        Assert.Contains("second Proto fetch failed", error.Message);
        Assert.Contains("Stores placed by this run: none", error.Message);
        Assert.DoesNotContain("Staging cleanup failed", error.Message);
        Assert.Equal(2, areas.Distinct().Count());
        Assert.All(areas, path => Assert.False(Directory.Exists(path)));
        Assert.All(names, name => Assert.False(Directory.Exists(Path.Combine(modules, name))));
        Assert.All(names, name => Assert.False(Directory.Exists(fixture.Worktree(name))));
        Assert.True(Directory.Exists(Saved(names[1])));
        AssertExternalTargetIsUnchanged(sentinel, otherAttributes);
    }

    /// <summary>取得中に同じ配置先へ別の保管領域が現れると、その領域を残して一時領域だけを片付け、作業コピーを作らずに中止することを確認します。</summary>
    [Fact]
    public async Task PreparedModePreservesStoreThatAppearsDuringFetch()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        var saved = Path.Combine(fixture.Root, ".git", "saved-game-controller-store");
        Directory.Move(store, saved);
        string? staging = null;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (path, _, _) =>
                {
                    staging = Path.GetDirectoryName(path);
                    Directory.Move(saved, store);
                    return Task.CompletedTask;
                }));

        Assert.Contains("Proto store appeared during preparation", failure.ToString(), StringComparison.Ordinal);
        Assert.True(Directory.Exists(store));
        Assert.NotNull(staging);
        Assert.False(Directory.Exists(staging));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
    }

    /// <summary>片方の store が欠けても既存 checkout の固定 Proto 内容を取得前と配置前に照合します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingStoreChecksAvailableMaterializedProtoBeforeAndAfterFetch(bool changeDuringFetch)
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var missingStore = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        var saved = Path.Combine(fixture.Root, ".git", "saved-game-controller-store");
        Directory.Move(missingStore, saved);
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-simulation-protocol");
        var simulation = fixture.Worktree("ssl-simulation-protocol");
        var excluded = new HashSet<string>(StringComparer.Ordinal)
        {
            "ssl_gc_common.proto", "ssl_vision_geometry.proto", "ssl_vision_detection.proto"
        };
        var proto = Directory.EnumerateFiles(Path.Combine(simulation, "proto"), "*.proto", SearchOption.AllDirectories)
            .First(path => !excluded.Contains(Path.GetFileName(path)));
        var original = await File.ReadAllTextAsync(proto);

        var fetches = 0;
        if (!changeDuringFetch) await File.AppendAllTextAsync(proto, "\n// local mismatch\n");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (path, _, _) =>
                {
                    fetches++;
                    Directory.Move(saved, path);
                    File.AppendAllText(proto, "\n// changed during fetch\n");
                    return Task.CompletedTask;
                }));

        Assert.Contains("differs from its pinned blob", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(changeDuringFetch ? 1 : 0, fetches);
        Assert.False(Directory.Exists(missingStore));
        await File.WriteAllTextAsync(proto, original);
    }

    /// <summary>ストアまたは作業木の祖先が不正なら、取得の前に停止します。</summary>
    [Theory]
    [InlineData("store")]
    [InlineData("worktree")]
    public async Task InvalidProtoPathAncestorStopsBeforeFetch(string invalidPath)
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        if (invalidPath == "store")
        {
            var external = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external");
            Directory.Move(external, external + "-saved");
            await File.WriteAllTextAsync(external, "not a directory");
        }
        else
        {
            var external = Path.Combine(fixture.Root, "SslProto", "src", "external");
            Directory.CreateDirectory(Path.GetDirectoryName(external)!);
            await File.WriteAllTextAsync(external, "not a directory");
        }
        var fetches = 0;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (_, _, _) => { fetches++; return Task.CompletedTask; }));

        Assert.Contains("non-directory ancestor", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, fetches);
    }

    /// <summary>不足 store と同時に既存の固定 Proto が読めない場合、取得・起動へ進まないことを確認します。</summary>
    [Fact]
    public async Task UnreadableAvailableProtoStopsBeforeFetchAndStart()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var missingStore = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        Directory.Move(missingStore, Path.Combine(fixture.Root, ".git", "saved-game-controller-store"));
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-simulation-protocol");
        var worktree = fixture.Worktree("ssl-simulation-protocol");
        var proto = Directory.EnumerateFiles(Path.Combine(worktree, "proto"), "*.proto", SearchOption.AllDirectories)
            .First(path => !new[] { "ssl_gc_common.proto", "ssl_vision_geometry.proto", "ssl_vision_detection.proto" }.Contains(Path.GetFileName(path), StringComparer.Ordinal));
        var fetches = 0;
        var starts = 0;

        async Task RunPreflightThenStartAsync()
        {
            await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (_, _, _) => { fetches++; return Task.CompletedTask; },
                readProtoFile: path => string.Equals(path, proto, StringComparison.Ordinal)
                    ? throw new UnauthorizedAccessException("synthetic unreadable Proto")
                    : File.ReadAllBytes(path));
            starts++;
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(RunPreflightThenStartAsync);

        Assert.Contains("could not be read", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, fetches);
        Assert.Equal(0, starts);
    }

    /// <summary>解決済み Directory.Build ファイルを検査できない場合、取得前と配置前に停止します。</summary>
    [Theory]
    [InlineData("Directory.Build.props", false)]
    [InlineData("Directory.Build.props", true)]
    [InlineData("Directory.Build.targets", false)]
    [InlineData("Directory.Build.targets", true)]
    public async Task UninspectableResolvedDirectoryBuildFileStopsBeforeFetchAndStart(string fileName, bool failAfterFetch)
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var missingStore = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        var saved = Path.Combine(fixture.Root, ".git", "saved-game-controller-store");
        Directory.Move(missingStore, saved);
        var buildFile = Path.Combine(fixture.Root, "SslProto", fileName);
        await File.WriteAllTextAsync(buildFile, "<Project />");
        var inspections = 0;
        var fetches = 0;
        var starts = 0;
        FileAttributes InspectPath(string path)
        {
            if (string.Equals(path, buildFile, StringComparison.Ordinal) && ++inspections == (failAfterFetch ? 2 : 1))
                throw new UnauthorizedAccessException($"synthetic unreadable {fileName}");
            return File.GetAttributes(path);
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (path, _, _) =>
                {
                    fetches++;
                    Directory.Move(saved, path);
                    return Task.CompletedTask;
                },
                inspectAttributes: InspectPath);
            starts++;
        });

        Assert.Contains(fileName, failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("could not be inspected", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(failAfterFetch ? 1 : 0, fetches);
        Assert.False(Directory.Exists(missingStore));
        Assert.Equal(0, starts);
    }

    /// <summary>配置先のパスまたは祖先へのアクセス拒否で、取得・起動を止めます。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccessDeniedProtoPlacementPathStopsBeforeFetchAndStart(bool denyAncestor)
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var missingStore = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        Directory.Move(missingStore, Path.Combine(fixture.Root, ".git", "saved-game-controller-store"));
        var deniedPath = denyAncestor
            ? Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external")
            : missingStore;
        FileAttributes InspectPath(string path) => string.Equals(path, deniedPath, StringComparison.Ordinal)
            ? throw new UnauthorizedAccessException("synthetic inaccessible Proto placement path")
            : File.GetAttributes(path);
        var fetches = 0;
        var starts = 0;

        async Task RunPreflightThenStartAsync()
        {
            await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (_, _, _) => { fetches++; return Task.CompletedTask; },
                inspectAttributes: InspectPath);
            starts++;
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(RunPreflightThenStartAsync);

        Assert.Contains("could not be inspected", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, fetches);
        Assert.Equal(0, starts);
    }

    /// <summary>取得後の再確認で Protobuf の対象指定に矛盾が見つかると、一時領域を片付けて保管先にも作業コピーにも配置しないことを確認します。</summary>
    [Fact]
    public async Task PreparedModeDoesNotPlaceStoreWhenPostFetchReinspectionFails()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        var saved = Path.Combine(fixture.Root, ".git", "saved-game-controller-store");
        Directory.Move(store, saved);
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        string? staging = null;
        var fetches = 0;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: async (path, _, _) =>
                {
                    fetches++;
                    staging = Path.GetDirectoryName(path);
                    Directory.Move(saved, path);
                    await File.WriteAllTextAsync(project, contents.Replace("</Project>", "<ItemGroup><Protobuf Remove=\"src/external/ssl-game-controller/proto/**/*.proto\" /></ItemGroup></Project>", StringComparison.Ordinal));
                }));

        Assert.Contains("Fixed Proto preparation stopped", failure.Message);
        Assert.Contains("updates or removes Protobuf items", failure.ToString());
        Assert.Equal(1, fetches);
        Assert.NotNull(staging);
        Assert.False(Directory.Exists(staging));
        Assert.False(Directory.Exists(store));
        Assert.False(Directory.Exists(saved));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
        await File.WriteAllTextAsync(project, contents);
    }

    /// <summary>取得に失敗すると一時領域を片付け、既存の Git 設定と作業コピーのコミットおよび未変更の状態を保つことを確認します。</summary>
    [Fact]
    public async Task PreparedModeFetchFailureKeepsExistingInputAndRemovesOnlyStaging()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        var saved = Path.Combine(fixture.Root, ".git", "mock-missing-store");
        Directory.Move(store, saved);
        var existing = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-simulation-protocol");
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-simulation-protocol");
        var config = await File.ReadAllBytesAsync(Path.Combine(existing, "config"));
        var worktree = fixture.Worktree("ssl-simulation-protocol");
        var before = await GitAsync(worktree, "rev-parse", "HEAD");
        string? staging = null;
        var calls = 0;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: async (path, _, _) =>
                {
                    calls++;
                    staging = Path.GetDirectoryName(path)!;
                    Directory.CreateDirectory(path);
                    await File.WriteAllTextAsync(Path.Combine(path, "partial"), "partial");
                    throw new IOException("synthetic acquisition failure");
                }));
        Assert.Contains("synthetic acquisition failure", failure.Message);
        Assert.Equal(1, calls);
        Assert.NotNull(staging);
        Assert.False(Directory.Exists(staging));
        Assert.False(Directory.Exists(store));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.True(Directory.Exists(saved));
        Assert.Equal(config, await File.ReadAllBytesAsync(Path.Combine(existing, "config")));
        Assert.Equal(before, await GitAsync(worktree, "rev-parse", "HEAD"));
        Assert.Empty(await GitAsync(worktree, "status", "--porcelain=v1"));
    }

    /// <summary>Protobuf の対象指定が事前に矛盾していれば、既存の設定を変えず外部取得や作業コピーの作成を行わないことを確認します。</summary>
    [Fact]
    public async Task PreparedModeDoesNotFetchWhenProtoRulesConflict()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        var existing = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-simulation-protocol");
        var before = await File.ReadAllBytesAsync(Path.Combine(existing, "config"));
        var saved = Path.Combine(fixture.Root, ".git", "mock-fetched-store");
        Directory.Move(store, saved);
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", "<ItemGroup><Protobuf Remove=\"src/external/ssl-game-controller/proto/**/*.proto\" /></ItemGroup></Project>", StringComparison.Ordinal));
        var calls = 0;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
                fetchMissing: (path, _, _) => { calls++; Directory.Move(saved, path); return Task.CompletedTask; }));
        Assert.Contains("updates or removes Protobuf items", failure.Message);
        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(saved));
        Assert.False(Directory.Exists(store));
        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(existing, "config")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>確認後に不足分だけを指定された取得元とコミットから1回取得し、既存分と合わせて2件の作業コピーを作って再実行時には取得しないことを確認します。</summary>
    [Fact]
    public async Task PreparedModeReusesExistingStoreAndPlacesOnlyTheMissingStore()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var store = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        var saved = Path.Combine(fixture.Root, ".git", "mock-fetched-store");
        Directory.Move(store, saved);
        var calls = 0;
        var environment = Launcher.CreateRestrictedGitEnvironment();
        await Launcher.PrepareMatchInputsAsync(
            async () =>
            {
                var plan = await Launcher.InspectProtoPreparationReadOnlyPlanAsync(fixture.Root, environment);
                return new Launcher.MatchPreparationPlan(plan.MissingStores.ToArray(),
                    new("engine-id|linux|amd64|version|Docker Desktop", string.Empty, [], []))
                { LocalWorkingCopies = plan.LocalWorkingCopies.ToArray() };
            },
            approved => Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, environment, prepareMissing: true,
                fetchMissing: (path, url, commit) =>
                {
                    calls++;
                    Assert.Equal("https://github.com/RoboCup-SSL/ssl-game-controller", url);
                    Assert.Equal("9b0765fe7a07a55124f6ee957d4559348462d227", commit);
                    Directory.Move(saved, path);
                    return Task.CompletedTask;
                }, approvedTargets: approved.Proto, approvedLocalWorkingCopies: approved.LocalWorkingCopies),
            _ => throw new Exception("No missing Docker image"),
            () => false, () =>
            {
                Assert.Equal(0, calls);
                Assert.False(Directory.Exists(store));
                Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
                Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
                return "OK";
            }, _ => { });
        Assert.Equal(1, calls);
        Assert.True(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.True(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
        await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, prepareMissing: true,
            fetchMissing: (_, _, _) => throw new InvalidOperationException("prepared input must not be fetched"));
    }

    /// <summary>生成セッションは記録と環境変数がなくても通常停止に切り替えず拒否します。</summary>
    [Theory]
    [InlineData("local-20261223T074800Z-0123456789abcdef0123456789abcdef")]
    [InlineData("LOCAL-20261223t074800z-0123456789ABCDEF0123456789ABCDEF")]
    public async Task VerificationExplicitCleanupRefusesUnrecordedGeneratedSession(string run)
    {
        using var directory = new TemporaryDirectory();
        var lockPath = Path.Combine(directory.Path, "stack.lock");
        var calls = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.StopSelectedStackAsync(
            run, directory.Path, lockPath, verifyScore: false, _ =>
            {
                calls++;
                return Task.FromResult((0, "", ""));
            }));
        Assert.Contains("expected Docker Engine ID missing", error.Message);
        Assert.Equal(0, calls);
        Assert.False(File.Exists(lockPath));
    }

    /// <summary>生成セッションと同じ形式だけを永続スタック名から除外します。</summary>
    [Theory]
    [InlineData("local-20261223T074800Z-0123456789abcdef0123456789abcdef", true)]
    [InlineData("LOCAL-20261223t074800z-0123456789ABCDEF0123456789ABCDEF", true)]
    [InlineData("local-practice-r2", false)]
    [InlineData("local-20261223T074800Z-0123456789abcdef0123456789abcdeg", false)]
    [InlineData("duck-local-development", false)]
    public void PersistentStackNameCannotCollideWithGeneratedSession(string name, bool reserved)
    {
        string[] args = ["--persistent", "--stack-id", name];
        if (reserved)
        {
            var error = Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(args));
            Assert.Contains("reserved for generated session IDs", error.Message);
        }
        else
            Assert.Equal(name, Launcher.Options.Parse(args).StackId);
        Assert.Equal(name, Launcher.Options.Parse(["--stop-persistent", "--stack-id", name]).StackId);
    }

    /// <summary>明示停止は残存マニフェストを使わず、所有・Engine を確認した完全 ID だけを片付けます。</summary>
    [Theory]
    [InlineData("owned", true)]
    [InlineData("without-manifest", true)]
    [InlineData("missing-engine", false)]
    [InlineData("initial-engine-changed", false)]
    [InlineData("final-engine-changed", false)]
    [InlineData("foreign-endpoint", false)]
    [InlineData("other-run", false)]
    [InlineData("wrong-role", false)]
    [InlineData("project-only-network", false)]
    [InlineData("foreign-network-client", false)]
    [InlineData("short-id", false)]
    [InlineData("inspect-error", false)]
    public async Task VerificationExplicitCleanupUsesOnlyProvenResourceIds(string scenario, bool succeeds)
    {
        using var directory = new TemporaryDirectory();
        var run = $"local-verification-{Guid.NewGuid():N}";
        var project = "duck-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{run}\0{run}"))).ToLowerInvariant()[..20];
        var networkName = $"{project}_duck-simulation";
        var manifest = Path.Combine(Path.GetTempPath(), $"{project}.compose.yaml");
        var manifestPresent = scenario != "without-manifest";
        if (manifestPresent) await File.WriteAllTextAsync(manifest, "unused fixture manifest");
        var container = new string('a', 64);
        var network = new string('b', 64);
        var hasContainer = true;
        var hasNetwork = true;
        var edits = new List<string>();
        var engineReads = 0;
        try
        {
            var cleanup = () => Launcher.StopVerificationAsync(run, Path.Combine(directory.Path, "stack.lock"),
                scenario == "missing-engine" ? null : "engine", Docker);
            if (succeeds)
                await cleanup();
            else
                await Assert.ThrowsAsync<InvalidOperationException>(cleanup);

            if (succeeds)
            {
                Assert.Equal(new[] { "container:" + container, "network:" + network }, edits);
                Assert.False(hasContainer);
                Assert.False(hasNetwork);
                Assert.Equal(4, engineReads);
            }
            else
            {
                Assert.Empty(edits);
                Assert.True(hasContainer);
                Assert.True(hasNetwork);
            }
            Assert.Equal(manifestPresent, File.Exists(manifest));
        }
        finally
        {
            File.Delete(manifest);
        }

        Task<(int ExitCode, string Stdout, string Stderr)> Docker(string[] args)
        {
            Assert.Equal(new[] { "--context", "desktop-linux" }, args[..2]);
            var result = args[2..] switch
            {
                ["context", "inspect", ..] => Ok(scenario == "foreign-endpoint"
                    ? "tcp://other:2375" : "npipe:////./pipe/dockerDesktopLinuxEngine"),
                ["info", ..] => Ok(++engineReads == 1 && scenario == "initial-engine-changed" ||
                    engineReads == 2 && scenario == "final-engine-changed" ? "other" : "engine"),
                ["ps", "-aq", "--no-trunc", ..] => Ok(hasContainer ? scenario == "short-id" ? container[..12] : container : ""),
                ["network", "ls", "--quiet", "--no-trunc", ..] => Ok(hasNetwork ? network : ""),
                ["container", "inspect", .., var id] when id == container => scenario == "inspect-error"
                    ? (7, "", "unavailable") : Ok(System.Text.Json.JsonSerializer.Serialize(ContainerLabels())),
                ["network", "inspect", .., var id] when id == network => Ok(System.Text.Json.JsonSerializer.Serialize(new
                {
                    Name = networkName,
                    Labels = scenario == "project-only-network"
                        ? new Dictionary<string, string> { ["com.docker.compose.project"] = project }
                        : NetworkLabels(),
                    Containers = new Dictionary<string, object>
                    {
                        [scenario == "foreign-network-client" ? new string('c', 64) : container] = new { },
                    },
                })),
                ["container", "rm", "--force", var id] when id == container => RemoveContainer(id),
                ["network", "rm", var id] when id == network => RemoveNetwork(id),
                _ => throw new ArgumentException($"Unexpected Docker command: {string.Join(' ', args)}"),
            };
            return Task.FromResult(result);

            static (int, string, string) Ok(string output) => (0, output, "");
            (int, string, string) RemoveContainer(string id)
            {
                hasContainer = false;
                edits.Add("container:" + id);
                return Ok("");
            }
            (int, string, string) RemoveNetwork(string id)
            {
                hasNetwork = false;
                edits.Add("network:" + id);
                return Ok("");
            }
        }

        Dictionary<string, string> ContainerLabels() => new()
        {
            ["duck.aspire.owner"] = "duck-apphost",
            ["duck.aspire.stack"] = run,
            ["duck.aspire.run"] = scenario == "other-run" ? "other" : run,
            ["duck.aspire.resource"] = scenario == "wrong-role" ? "compose-other" : "compose-cm4-sim",
            ["com.docker.compose.project"] = project,
            ["com.docker.compose.service"] = "cm4-sim",
        };

        Dictionary<string, string> NetworkLabels() => new()
        {
            ["duck.aspire.owner"] = "duck-apphost",
            ["duck.aspire.stack"] = run,
            ["duck.aspire.run"] = run,
            ["com.docker.compose.project"] = project,
            ["com.docker.compose.network"] = "duck-simulation",
        };
    }

    /// <summary>検証 AppHost の異常終了では、自動回収を起動しないことを確認します。</summary>
    [Theory]
    [InlineData(17, true, 0)]
    [InlineData(42, true, 0)]
    [InlineData(17, false, 1)]
    public async Task VerificationFailureCleanupDefersToExplicitStop(int exitCode, bool verification, int expectedCalls)
    {
        using var directory = new TemporaryDirectory();
        var calls = 0;
        var (exe, args) = Child($"exit {exitCode}", $"exit {exitCode}");
        using var log = new StringWriter();
        Assert.Equal(exitCode, await Launcher.RunAppHostAsync(exe, args, directory.Path,
            new Dictionary<string, string?>(), log, () => { calls++; return Task.CompletedTask; },
            deferVerificationEngineRefusal: verification));
        Assert.Equal(expectedCalls, calls);
    }

    /// <summary>両サブモジュールの配置前に、追跡ファイルを assume-unchanged にして隠した変更を検出し、他方も配置しないことを確認します。</summary>
    [Fact]
    public async Task AssumeUnchangedTrackedFileStopsBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-game-controller");
        var worktree = fixture.Worktree("ssl-game-controller");
        var tracked = Path.Combine(worktree, "README.md");
        var original = await File.ReadAllTextAsync(tracked);
        await File.AppendAllTextAsync(tracked, "// local fixture mutation\n");
        var changed = await File.ReadAllTextAsync(tracked);
        await GitAsync(worktree, "update-index", "--assume-unchanged", "README.md");
        Assert.Empty(await GitAsync(worktree, "status", "--porcelain=v1"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("saved index flags hide worktree changes", failure.Message, StringComparison.Ordinal);
        Assert.Contains("9b0765fe7a07a55124f6ee957d4559348462d227", failure.Message, StringComparison.Ordinal);
        Assert.NotEqual(original, changed);
        Assert.Equal(changed, await File.ReadAllTextAsync(tracked));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>プロジェクト条件が実効 Proto 入力を変える場合に、どちらのサブモジュールも配置しないことを確認します。</summary>
    [Fact]
    public async Task ConditionalProtoItemStopsBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("<Protobuf\n      Include=", "<Protobuf Condition=\"'$(Configuration)' == 'Debug'\"\n      Include=", StringComparison.Ordinal));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("gates a Protobuf declaration", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>大小文字を変えた protobuf Remove が固定入力を除外する場合、両配置前に停止することを確認します。</summary>
    [Fact]
    public async Task CaseInsensitiveProtobufRemoveStopsBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        var removal = """
          <ItemGroup><protobuf Remove="src/external/ssl-game-controller/proto/**/*.proto" /></ItemGroup>
        </Project>
        """;
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", removal, StringComparison.Ordinal));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("updates or removes Protobuf items", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>大小文字の異なる固定 protobuf 宣言も列挙し、両配置先の入力検査を完了することを確認します。</summary>
    [Fact]
    public async Task CaseInsensitiveProtobufDeclarationsAreEnumerated()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("<Protobuf\n", "<protobuf\n", StringComparison.Ordinal));

        await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root);

        Assert.True(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.True(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>ProtoCompile=false がコンパイル入力を除外するため、両配置より前に停止することを確認します。</summary>
    [Fact]
    public async Task ProtoCompileFalseStopsBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("<Protobuf\n      Include=", "<Protobuf ProtoCompile=\"false\"\n      Include=", StringComparison.Ordinal));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("changes ProtoCompile metadata to 'false'", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>無関係な条件と未ロードの上位 Directory.Build.props が通常入力を妨げないことを確認します。</summary>
    [Fact]
    public async Task UnrelatedBuildConditionsDoNotBlockProtoPreparation()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", "  <PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\"><UnrelatedFlag>true</UnrelatedFlag></PropertyGroup>\n</Project>", StringComparison.Ordinal));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "Directory.Build.props"), "<Project><ItemGroup><Protobuf Include=\"unloaded.proto\" /></ItemGroup></Project>");
        var nearestProps = Path.Combine(fixture.Root, "SslProto", "Directory.Build.props");
        await File.WriteAllTextAsync(nearestProps, "<Project><PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\"><UnrelatedFlag>true</UnrelatedFlag></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "Directory.Build.targets"), "<Project><ItemGroup><Protobuf Include=\"unloaded.proto\" /></ItemGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "SslProto", "Directory.Build.targets"), "<Project><PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\"><UnrelatedFlag>true</UnrelatedFlag></PropertyGroup></Project>");

        await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root);

        Assert.True(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.True(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>MSBuild が既定 Directory.Build.targets を無効化した場合、その未ロード内容で停止しないことを確認します。</summary>
    [Fact]
    public async Task DisabledDirectoryBuildTargetsAreNotInspected()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", "  <PropertyGroup><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets></PropertyGroup>\n</Project>", StringComparison.Ordinal));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "SslProto", "Directory.Build.targets"), "<Project><ItemGroup><Protobuf Include=\"not-loaded.proto\" /></ItemGroup></Project>");

        await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root);

        Assert.True(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.True(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>条件付き ImportGroup が Proto 関連の設定を変える場合、両配置より前に停止することを確認します。</summary>
    [Fact]
    public async Task ConditionalImportGroupProtoSettingStopsBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var imported = Path.Combine(fixture.Root, "SslProto", "conditional.targets");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", "  <ImportGroup Condition=\"'$(Configuration)' == 'Debug'\"><Import Project=\"conditional.targets\" /></ImportGroup>\n</Project>", StringComparison.Ordinal));
        await File.WriteAllTextAsync(imported, "<Project><PropertyGroup><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets></PropertyGroup></Project>");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("conditionally imports Proto-related settings", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>Proto 設定を含まない条件付き import は通常の配置を妨げないことを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConditionalImportWithUnrelatedSettingsDoesNotBlockPreparation(bool useImportGroup)
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var imported = Path.Combine(fixture.Root, "SslProto", "conditional.targets");
        var contents = await File.ReadAllTextAsync(project);
        var import = useImportGroup
            ? """<ImportGroup Condition="'$(Configuration)' == 'Debug'"><Import Project="conditional.targets" /></ImportGroup>"""
            : """<Import Project="conditional.targets" Condition="'$(Configuration)' == 'Debug'" />""";
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", $"  {import}\n</Project>", StringComparison.Ordinal));
        await File.WriteAllTextAsync(imported, "<Project><PropertyGroup><UnrelatedFlag>true</UnrelatedFlag></PropertyGroup></Project>");

        await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root);

        Assert.True(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.True(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>Import 自身の条件が最初の読み込みを左右する場合は、直前と同じ値でも両配置前に停止します。</summary>
    [Fact]
    public async Task ConditionalImportOfSameValueStopsBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var imported = Path.Combine(fixture.Root, "SslProto", "selector.props");
        var contents = await File.ReadAllTextAsync(project);
        var declarations = """
          <PropertyGroup><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets></PropertyGroup>
          <Import Project="selector.props" Condition="'$(Configuration)' == 'Debug'" />
          <PropertyGroup><ImportDirectoryBuildTargets /></PropertyGroup>
          <Import Project="selector.props" />
        </Project>
        """;
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", declarations, StringComparison.Ordinal));
        await File.WriteAllTextAsync(imported, "<Project><PropertyGroup><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets></PropertyGroup></Project>");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("conditionally imports Proto-related settings", failure.Message, StringComparison.Ordinal);
        Assert.Contains(imported, failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>既に読み込んだファイルの再指定で途中の空値代入が上書きされないことを確認します。</summary>
    [Theory]
    [InlineData("")]
    [InlineData(" Condition=\"'$(Configuration)' == 'Debug'\"")]
    public async Task DuplicateImportPreservesInterveningTargetsReset(string repeatCondition)
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var directory = Path.Combine(fixture.Root, "SslProto");
        var project = Path.Combine(directory, "SslProto.csproj");
        var defaultTargets = Path.Combine(directory, "Directory.Build.targets");
        var contents = await File.ReadAllTextAsync(project);
        var declarations = $"""
          <PropertyGroup><ImportDirectoryBuildTargets /></PropertyGroup>
          <Import Project="./selector.props"{repeatCondition} />
        </Project>
        """;
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", declarations, StringComparison.Ordinal));
        await File.WriteAllTextAsync(Path.Combine(directory, "Directory.Build.props"), """<Project><Import Project="selector.props" /></Project>""");
        await File.WriteAllTextAsync(Path.Combine(directory, "selector.props"), "<Project><PropertyGroup><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets></PropertyGroup></Project>");
        await File.WriteAllTextAsync(defaultTargets, """<Project><ItemGroup><Protobuf Include="extra.proto" /></ItemGroup></Project>""");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains(defaultTargets, failure.Message, StringComparison.Ordinal);
        Assert.Contains("declares Protobuf items", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>後続の空 DirectoryBuildTargetsPath が既定の最寄り targets 検査へ戻ることを確認します。</summary>
    [Fact]
    public async Task EmptyDirectoryBuildTargetsPathResetsEarlierOverride()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var defaultTargets = Path.Combine(fixture.Root, "SslProto", "Directory.Build.targets");
        var customTargets = Path.Combine(fixture.Root, "SslProto", "custom.targets");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", $"  <PropertyGroup><DirectoryBuildTargetsPath>{customTargets}</DirectoryBuildTargetsPath></PropertyGroup>\n  <PropertyGroup><DirectoryBuildTargetsPath></DirectoryBuildTargetsPath></PropertyGroup>\n</Project>", StringComparison.Ordinal));
        await File.WriteAllTextAsync(customTargets, "<Project />");
        await File.WriteAllTextAsync(defaultTargets, "<Project><ItemGroup><Protobuf Include=\"extra.proto\" /></ItemGroup></Project>");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains(defaultTargets, failure.Message, StringComparison.Ordinal);
        Assert.Contains("declares Protobuf items", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>後続の空 ImportDirectoryBuildTargets が既定の有効状態へ戻すことを確認します。</summary>
    [Fact]
    public async Task EmptyImportDirectoryBuildTargetsResetsEarlierDisable()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var defaultTargets = Path.Combine(fixture.Root, "SslProto", "Directory.Build.targets");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", "  <PropertyGroup><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets></PropertyGroup>\n  <PropertyGroup><ImportDirectoryBuildTargets></ImportDirectoryBuildTargets></PropertyGroup>\n</Project>", StringComparison.Ordinal));
        await File.WriteAllTextAsync(defaultTargets, "<Project><ItemGroup><Protobuf Include=\"extra.proto\" /></ItemGroup></Project>");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains(defaultTargets, failure.Message, StringComparison.Ordinal);
        Assert.Contains("declares Protobuf items", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>DirectoryBuildTargetsPath の固定置換先を検査し、Proto 項目の追加より前に停止することを確認します。</summary>
    [Fact]
    public async Task DirectoryBuildTargetsPathOverrideIsCheckedBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var customTargets = Path.Combine(fixture.Root, "SslProto", "custom.targets");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", $"  <PropertyGroup><DirectoryBuildTargetsPath>{customTargets}</DirectoryBuildTargetsPath></PropertyGroup>\n</Project>", StringComparison.Ordinal));
        await File.WriteAllTextAsync(customTargets, "<Project><ItemGroup><Protobuf Include=\"extra.proto\" /></ItemGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "SslProto", "Directory.Build.targets"), "<Project><PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\"><UnrelatedFlag>true</UnrelatedFlag></PropertyGroup></Project>");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains(customTargets, failure.Message, StringComparison.Ordinal);
        Assert.Contains("declares Protobuf items", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>Protobuf_StandardImportsPath の明示変更を検出し、両配置より前に停止することを確認します。</summary>
    [Fact]
    public async Task ExplicitProtobufStandardImportsPathStopsBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("</Project>", "  <PropertyGroup><Protobuf_StandardImportsPath>custom-standard-imports</Protobuf_StandardImportsPath></PropertyGroup>\n</Project>", StringComparison.Ordinal));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("Protobuf_StandardImportsPath is explicitly changed", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>保存 index の Git 読み取り失敗を共通診断にし、どちらの配置も行わないことを確認します。</summary>
    [Fact]
    public async Task UnreadableSavedIndexUsesLocalProtoAssetDiagnosticBeforePlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var gitDirectory = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-game-controller");
        var indexPath = Path.Combine(gitDirectory, "index");
        await File.WriteAllTextAsync(indexPath, "not a Git index");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("Local Proto asset check failed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ssl-game-controller", failure.Message, StringComparison.Ordinal);
        Assert.Contains("expected SHA 9b0765fe7a07a55124f6ee957d4559348462d227", failure.Message, StringComparison.Ordinal);
        Assert.Contains("actual local state:", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Testing/README.md", failure.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(indexPath));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>必須 Proto の読取失敗を共通診断にし、他方の未初期化 checkout を配置しないことを確認します。</summary>
    [Fact]
    public async Task UnreadableMaterializedProtoUsesLocalProtoAssetDiagnosticBeforeOtherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-game-controller");
        var path = Path.Combine(fixture.Worktree("ssl-game-controller"), "proto", "state", "ssl_gc_common.proto");
        using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<IOException>(() => File.ReadAllBytes(path));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("Local Proto asset check failed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ssl-game-controller", failure.Message, StringComparison.Ordinal);
        Assert.Contains("expected SHA 9b0765fe7a07a55124f6ee957d4559348462d227", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ssl_gc_common.proto", failure.Message, StringComparison.Ordinal);
        Assert.Contains("actual local state:", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Testing/README.md", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>両方の固定版が準備済みなら、ローカル検査が index と既存 checkout を変えないことを確認します。</summary>
    [Fact]
    public async Task PreparedProtoPreflightIsReadOnly()
    {
        var root = FindDuckRepositoryRoot();
        var headBefore = await GitAsync(root, ["rev-parse", "HEAD"]);
        var indexBefore = await GitAsync(root, "ls-files", "--stage", "--", "SslProto/src/external/ssl-game-controller", "SslProto/src/external/ssl-simulation-protocol");
        var submoduleBefore = await GitAsync(root, "submodule", "status", "--", "SslProto/src/external/ssl-game-controller", "SslProto/src/external/ssl-simulation-protocol");

        await Launcher.PrepareAndValidateProtoSubmodulesAsync(root);

        Assert.Equal(headBefore, await GitAsync(root, ["rev-parse", "HEAD"]));
        Assert.Equal(indexBefore, await GitAsync(root, "ls-files", "--stage", "--", "SslProto/src/external/ssl-game-controller", "SslProto/src/external/ssl-simulation-protocol"));
        Assert.Equal(submoduleBefore, await GitAsync(root, "submodule", "status", "--", "SslProto/src/external/ssl-game-controller", "SslProto/src/external/ssl-simulation-protocol"));
    }

    /// <summary>通常起動の Git 制約が個別 file.allow=always より優先し、外部照会を必要としないことを確認します。</summary>
    [Fact]
    public async Task RestrictedGitEnvironmentDeniesFileTransportDespiteProtocolOverride()
    {
        using var directory = new TemporaryDirectory();
        var remote = Path.Combine(directory.Path, "bare.git");
        await GitAsync(directory.Path, "init", "--quiet", "--bare", remote);
        var environment = Launcher.CreateRestrictedGitEnvironment();
        Assert.Equal(string.Empty, environment["GIT_ALLOW_PROTOCOL"]);
        Assert.Equal("1", environment["GIT_NO_LAZY_FETCH"]);

        var result = await RunGitProcessAsync(directory.Path,
            ["-c", "protocol.file.allow=always", "ls-remote", new Uri(remote).AbsoluteUri],
            environment);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("transport 'file' not allowed", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>partial clone の promisor blob 欠落を取得せず検出し、欠落 object を明示することを確認します。</summary>
    [Fact]
    public async Task ObjectClosureRejectsMissingPromisorBlobWithoutFetching()
    {
        using var directory = new TemporaryDirectory();
        var repo = Path.Combine(directory.Path, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "--quiet");
        await GitAsync(repo, "config", "user.name", "Duck test");
        await GitAsync(repo, "config", "user.email", "duck-test@example.invalid");
        Directory.CreateDirectory(Path.Combine(repo, "proto"));
        var blobPath = Path.Combine(repo, "proto", "missing.proto");
        await File.WriteAllTextAsync(blobPath, "syntax = \"proto3\";\n");
        var blob = (await GitAsync(repo, "hash-object", "-w", "proto/missing.proto")).Trim();
        await GitAsync(repo, "add", "proto/missing.proto");
        await GitAsync(repo, "commit", "--quiet", "-m", "fixture");
        var commit = (await GitAsync(repo, "rev-parse", "HEAD")).Trim();
        var gitDir = (await GitAsync(repo, "rev-parse", "--absolute-git-dir")).Trim();
        await GitAsync(repo, "config", "extensions.partialClone", "origin");
        await GitAsync(repo, "config", "remote.origin.promisor", "true");
        await GitAsync(repo, "config", "remote.origin.url", "https://127.0.0.1:1/duck-proto-preflight-missing-object");
        var looseBlob = Path.Combine(gitDir, "objects", blob[..2], blob[2..]);
        Assert.True(File.Exists(looseBlob));
        File.Delete(looseBlob);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.VerifyObjectClosureForTestsAsync(gitDir, "fixture", commit, Launcher.CreateRestrictedGitEnvironment()));

        Assert.Contains(blob, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(looseBlob));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task ObjectClosureRejectsCorruptBlobBeforeAnySubmodulePlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var gitDir = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-simulation-protocol");
        var pinned = "1e719a8d410cc84847ec69104da44fed13738291";
        var blob = (await GitAsync(fixture.Root, "--git-dir", gitDir, "rev-parse", $"{pinned}:proto/ssl_gc_common.proto")).Trim();
        var originalPayload = await GitAsync(fixture.Root, "--git-dir", gitDir, "cat-file", "blob", blob);
        var payload = Encoding.UTF8.GetBytes(originalPayload);
        var wrongPayload = payload.ToArray();
        wrongPayload[0] ^= 1;
        var objectFile = Path.Combine(gitDir, "objects", blob[..2], blob[2..]);
        Directory.CreateDirectory(Path.GetDirectoryName(objectFile)!);
        if (File.Exists(objectFile) && !OperatingSystem.IsWindows()) File.SetUnixFileMode(objectFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var header = Encoding.ASCII.GetBytes($"blob {payload.Length}\0");
        using (var output = File.Create(objectFile))
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal))
        {
            await zlib.WriteAsync(header);
            await zlib.WriteAsync(wrongPayload);
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains(blob, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hash check", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("expected SHA 1e719a8d410cc84847ec69104da44fed13738291", failure.Message, StringComparison.Ordinal);
        Assert.Contains("actual local state:", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Testing/README.md", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>必須 Proto 入力の欠落を読み取り検査で報告し、既存 checkout ともう一方の未配置状態を保つことを確認します。</summary>
    [Fact]
    public async Task MissingMaterializedProtoInputIsReportedByReadOnlyCheck()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-simulation-protocol");
        var path = Path.Combine(fixture.Worktree("ssl-simulation-protocol"), "proto", "ssl_simulation_robot_control.proto");
        File.Delete(path);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("ssl_simulation_robot_control.proto", failure.Message, StringComparison.Ordinal);
        Assert.True(failure.Message.Contains("missing required input", StringComparison.Ordinal), failure.Message);
        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
    }

    /// <summary>ピン留め SHA と異なる Proto 内容を読み取り検査で報告し、ローカル変更ともう一方の未配置状態を保つことを確認します。</summary>
    [Fact]
    public async Task MaterializedProtoContentMustMatchPinnedBlobBeforeStatusCheck()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-simulation-protocol");
        var path = Path.Combine(fixture.Worktree("ssl-simulation-protocol"), "proto", "ssl_simulation_robot_control.proto");
        await File.AppendAllTextAsync(path, "// local fixture mutation\n");
        var changedContent = await File.ReadAllTextAsync(path);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("differs from its pinned blob", failure.Message, StringComparison.Ordinal);
        Assert.Equal(changedContent, await File.ReadAllTextAsync(path));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task MissingSavedIndexIsAllowedOnlyInsideAnInspectableGitDirectory()
    {
        using var directory = new TemporaryDirectory();
        var existingGitDirectory = Path.Combine(directory.Path, "modules", "existing.git");
        Directory.CreateDirectory(existingGitDirectory);
        await Launcher.VerifyModuleIndexForTestsAsync(existingGitDirectory, "fixture", "0000000000000000000000000000000000000000",
            Launcher.CreateRestrictedGitEnvironment(), required: false);

        var unavailableGitDirectory = Path.Combine(directory.Path, "modules", "vanished.git");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.VerifyModuleIndexForTestsAsync(unavailableGitDirectory, "fixture", "0000000000000000000000000000000000000000",
                Launcher.CreateRestrictedGitEnvironment(), required: false));

        Assert.Contains("saved Git directory", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(unavailableGitDirectory));
        Assert.False(File.Exists(Path.Combine(unavailableGitDirectory, "index")));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task MalformedSavedIndexPathStopsBeforeEitherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var indexPath = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-simulation-protocol", "index");
        Directory.CreateDirectory(indexPath);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("reparse point or not a regular file", failure.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(indexPath));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>2つ目の事前検査が失敗した場合は、1つ目の未初期化 checkout も作成しないことを確認します。</summary>
    [Fact]
    public async Task AllSubmodulePrechecksFinishBeforeTheFirstPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var objectStore = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-simulation-protocol", "objects");
        var packDirectory = Path.Combine(objectStore, "pack");
        Directory.CreateDirectory(packDirectory);
        var packIndex = Path.Combine(packDirectory, "pack-fixture.idx");
        await File.WriteAllTextAsync(packIndex, "fixture");
        File.SetAttributes(packIndex, File.GetAttributes(packIndex) | FileAttributes.ReadOnly);

        fixture.RemoveObjectStore("ssl-simulation-protocol");
        Assert.False(File.Exists(packIndex));
        Assert.Empty(Directory.EnumerateFileSystemEntries(objectStore));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("ssl-simulation-protocol", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing, corrupt, or could not be verified", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>固定 object store からだけ初期化し、既存の hooksPath にある hook を起動しないことを確認します。</summary>
    [Fact]
    public async Task LocalPreparationDoesNotRunCustomPostCheckoutHook()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var hooks = Path.Combine(fixture.Root, "custom-hooks");
        Directory.CreateDirectory(hooks);
        var marker = Path.Combine(fixture.Root, "hook-ran.txt");
        var hook = Path.Combine(hooks, "post-checkout");
        var markerLiteral = marker.Replace("'", "'\\''", StringComparison.Ordinal);
        await File.WriteAllTextAsync(hook, $"#!/bin/sh\nprintf 'ran\\n' >> '{markerLiteral}'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await GitAsync(fixture.Root, "config", "core.hooksPath", hooks);
        await GitAsync(fixture.Root, "config", "protocol.https.allow", "always");

        await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root);

        Assert.True(File.Exists(Path.Combine(fixture.Worktree("ssl-game-controller"), ".git")));
        Assert.True(File.Exists(Path.Combine(fixture.Worktree("ssl-simulation-protocol"), ".git")));
        Assert.True(Directory.EnumerateFiles(Path.Combine(fixture.Worktree("ssl-game-controller"), "proto"), "*.proto", SearchOption.AllDirectories).Any());
        Assert.True(Directory.EnumerateFiles(Path.Combine(fixture.Worktree("ssl-simulation-protocol"), "proto"), "*.proto", SearchOption.AllDirectories).Any());
        Assert.False(File.Exists(marker));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task WorktreeFilterAttributeStopsBeforeStatusOrPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-simulation-protocol");
        var filter = await CreateGlobalLfsFilterEnvironmentAsync(fixture.Root, string.Empty);
        await File.WriteAllTextAsync(Path.Combine(fixture.Worktree("ssl-simulation-protocol"), ".gitattributes"), "proto/*.proto filter=lfs\n");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, filter.Environment));

        Assert.Contains("Checkout filter 'lfs'", failure.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(filter.MarkerPath));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.True(File.Exists(Path.Combine(fixture.Worktree("ssl-simulation-protocol"), ".gitattributes")));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task SavedSubmoduleIndexMismatchStopsBeforeOtherPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-game-controller");
        var worktree = fixture.Worktree("ssl-game-controller");
        await GitAsync(worktree, "update-index", "--add", "--cacheinfo", "100644,9b0765fe7a07a55124f6ee957d4559348462d227,unexpected.proto");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("saved index differs from pinned tree", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
        Assert.True(File.Exists(Path.Combine(worktree, ".git")));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task AlternateParentIndexStopsBeforeAnyPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var environment = new Dictionary<string, string?>(Launcher.CreateRestrictedGitEnvironment(), StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_INDEX_FILE"] = Path.Combine(fixture.Root, "alternate-index"),
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, environment));

        Assert.Contains("alternate parent index", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "alternate-index")));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task OrdinaryProtoInputsDoNotRequireNuGetAssetsOrCacheInspection()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var assets = Path.Combine(fixture.Root, "SslProto", "obj", "project.assets.json");
        if (File.Exists(assets)) File.Delete(assets);
        var environment = new Dictionary<string, string?>(Launcher.CreateRestrictedGitEnvironment(), StringComparer.OrdinalIgnoreCase)
        {
            ["NUGET_PACKAGES"] = Path.Combine(fixture.Root, "no-nuget-cache"),
        };

        await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, environment);

        Assert.False(File.Exists(assets));
        Assert.False(Directory.Exists(environment["NUGET_PACKAGES"]));
        Assert.True(Directory.EnumerateFiles(Path.Combine(fixture.Worktree("ssl-game-controller"), "proto"), "*.proto", SearchOption.AllDirectories).Any());
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task SubmoduleFixtureCleanupRemovesReadOnlyPackIndex()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var packDirectory = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-simulation-protocol", "objects", "pack");
        Directory.CreateDirectory(packDirectory);
        var packIndex = Path.Combine(packDirectory, "pack-fixture.idx");
        await File.WriteAllTextAsync(packIndex, "fixture");
        File.SetAttributes(packIndex, File.GetAttributes(packIndex) | FileAttributes.ReadOnly);

        Assert.True(File.GetAttributes(packIndex).HasFlag(FileAttributes.ReadOnly));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [DirectorySymbolicLinksFact]
    public async Task SubmoduleFixtureRemovalAndCleanupDoNotFollowReparsePointTargets()
    {
        using var external = new TemporaryDirectory();
        var externalFile = Path.Combine(external.Path, "keep.txt");
        await File.WriteAllTextAsync(externalFile, "keep me");
        File.SetAttributes(externalFile, FileAttributes.ReadOnly);
        var externalAttributes = File.GetAttributes(externalFile);

        string? fixtureRoot = null;
        try
        {
            using (var fixture = await SubmoduleFixture.CreateAsync())
            {
                fixtureRoot = fixture.Root;
                var objectStore = Path.Combine(fixture.Root, ".git", "modules", "SslProto", "src", "external", "ssl-simulation-protocol", "objects");
                CreateDirectoryLink(Path.Combine(objectStore, "external-target"), external.Path);
                fixture.RemoveObjectStore("ssl-simulation-protocol");

                AssertExternalTargetIsUnchanged(externalFile, externalAttributes);

                CreateDirectoryLink(Path.Combine(fixture.Root, "external-target"), external.Path);
            }

            Assert.False(Directory.Exists(fixtureRoot!));
            AssertExternalTargetIsUnchanged(externalFile, externalAttributes);
        }
        finally
        {
            if (File.Exists(externalFile))
            {
                var attributes = File.GetAttributes(externalFile);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(externalFile, attributes & ~FileAttributes.ReadOnly);
            }
        }
    }

    /// <summary>有効な smudge filter は変更前に拒否し、helper と checkout のどちらも実行しないことを確認します。</summary>
    [Fact]
    public async Task ExternalFilterConfigurationStopsBeforeAnyPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var filter = await CreateGlobalLfsFilterEnvironmentAsync(fixture.Root, "proto/ssl_gc_common.proto filter=lfs\n");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, filter.Environment));

        Assert.Contains("ssl-simulation-protocol/proto/ssl_gc_common.proto", failure.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(filter.MarkerPath));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task UnusedGlobalLfsFilterDefinitionsAllowLocalPreparationWithoutLaunchingHelpers()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var filter = await CreateGlobalLfsFilterEnvironmentAsync(fixture.Root, string.Empty);

        await Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, filter.Environment);

        Assert.True(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.True(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
        Assert.False(File.Exists(filter.MarkerPath));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task UnreadableAttributeSourceStopsBeforeEitherSubmoduleIsPlaced()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = await SubmoduleFixture.CreateAsync();
        var filter = await CreateGlobalLfsFilterEnvironmentAsync(fixture.Root, "proto/ssl_gc_common.proto filter=lfs\n");
        File.SetUnixFileMode(filter.AttributesPath, UnixFileMode.UserWrite);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root, filter.Environment));

        Assert.Contains("could not be inspected safely", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(filter.MarkerPath));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>起動処理の回帰条件と、既存のファイルやプロセスを保護する契約を確認します。</summary>
    [Fact]
    public async Task CommittedFilterAttributeIsReadFromTheFixedTreeWithoutRunningItsHelper()
    {
        using var directory = new TemporaryDirectory();
        var repo = Path.Combine(directory.Path, "attribute-repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "--quiet");
        await GitAsync(repo, "config", "user.name", "Duck test");
        await GitAsync(repo, "config", "user.email", "duck-test@example.invalid");
        Directory.CreateDirectory(Path.Combine(repo, "proto"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitattributes"), "*.proto filter=unset\n");
        await File.WriteAllTextAsync(Path.Combine(repo, "proto", "active.proto"), "syntax = \"proto3\";\n");
        await GitAsync(repo, "add", ".gitattributes", "proto/active.proto");
        await GitAsync(repo, "commit", "--quiet", "-m", "filter attributes");
        var gitDir = (await GitAsync(repo, "rev-parse", "--absolute-git-dir")).Trim();
        var commit = (await GitAsync(repo, "rev-parse", "HEAD")).Trim();
        var filter = await CreateGlobalLfsFilterEnvironmentAsync(repo, string.Empty);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.VerifyNoApplicableFiltersForTestsAsync(gitDir, commit, filter.Environment));

        Assert.Contains("cannot be distinguished", failure.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(filter.MarkerPath));
    }

    /// <summary>Git に登録されたカスタム submodule update helper を実行せず、配置前に停止することを確認します。</summary>
    [Fact]
    public async Task CustomSubmoduleUpdateHelperStopsBeforeAnyPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var marker = Path.Combine(fixture.Root, "update-helper-ran.txt");
        await GitAsync(fixture.Root, "config", $"submodule.SslProto/src/external/ssl-game-controller.update", $"!touch {marker}");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("non-checkout", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(marker));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>index gitlink の不一致を検出した場合に submodule 配置を開始しないことを確認します。</summary>
    [Fact]
    public async Task IndexGitlinkMismatchStopsBeforeAnyPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var otherCommit = (await GitAsync(fixture.Root, "rev-parse", "HEAD")).Trim();
        await GitAsync(fixture.Root, "update-index", "--cacheinfo", $"160000,{otherCommit},SslProto/src/external/ssl-game-controller");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("Index gitlink", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>既存 submodule の untracked ファイルを検出し、保持したまま起動前に停止することを確認します。</summary>
    [Fact]
    public async Task ExistingSubmoduleChangesStopWithoutOverwritingFiles()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        await GitAsync(fixture.Root, "submodule", "update", "--init", "--no-fetch", "--checkout", "--", "SslProto/src/external/ssl-game-controller");
        var sentinel = Path.Combine(fixture.Worktree("ssl-game-controller"), "user-file.txt");
        await File.WriteAllTextAsync(sentinel, "keep me");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("tracked, untracked, or ignored changes", failure.Message, StringComparison.Ordinal);
        Assert.Equal("keep me", await File.ReadAllTextAsync(sentinel));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>MSBuild Proto glob が設計と異なる場合に、submodule 配置前に停止することを確認します。</summary>
    [Fact]
    public async Task UnexpectedProtoGlobStopsBeforeAnyPlacement()
    {
        using var fixture = await SubmoduleFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, "SslProto", "SslProto.csproj");
        var contents = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, contents.Replace("ssl-game-controller/proto/**/*.proto", "ssl-game-controller/proto/**/*.txt", StringComparison.Ordinal));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.PrepareAndValidateProtoSubmodulesAsync(fixture.Root));

        Assert.Contains("include or ProtoRoot", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Worktree("ssl-game-controller")));
        Assert.False(Directory.Exists(fixture.Worktree("ssl-simulation-protocol")));
    }

    /// <summary>起動時の既定 ID と明示 ID のどちらも、停止時に同じ対象を選べることを確認します。</summary>
    [Theory]
    [InlineData("duck-local-development")]
    [InlineData("test-stack-130")]
    public void PersistentStopAcceptsEitherExplicitId(string id)
    {
        var start = Launcher.Options.Parse(id == "duck-local-development"
            ? ["--persistent"] : ["--persistent", "--stack-id", id]);
        var stop = Launcher.Options.Parse(["--stop-persistent", "--stack-id", id]);
        Assert.True(start.Persistent);
        Assert.True(stop.StopPersistent);
        Assert.Equal(id, start.StackId);
        Assert.Equal(start.StackId, stop.StackId);
    }

    /// <summary>停止用の排他ロックを取得できない場合に Docker を呼び出さないことを確認します。</summary>
    [Fact]
    public async Task StopDoesNotCallDockerWhileTheLockIsHeld()
    {
        using var directory = new TemporaryDirectory();
        var lockPath = Path.Combine(directory.Path, "stack.lock");
        using var lease = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher.StopPersistentAsync("test-stack", lockPath, _ =>
        {
            called = true;
            return Task.FromResult((0, "", ""));
        }));

        Assert.False(called);
    }

    /// <summary>取得した全コンテナの所有者・stack・run が一致するまで削除しないことを確認します。</summary>
    [Theory]
    [InlineData("owner")]
    [InlineData("stack")]
    [InlineData("run")]
    public async Task StopVerifiesAllLabelsBeforeDeleting(string mismatched)
    {
        using var directory = new TemporaryDirectory();
        var commands = new List<string>();
        var lockPath = Path.Combine(directory.Path, "stack.lock");

        Task<(int ExitCode, string Stdout, string Stderr)> Docker(string[] arguments)
        {
            commands.Add(arguments[0]);
            Assert.ThrowsAny<IOException>(() => File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            if (arguments[0] == "ps") return Task.FromResult((0, "owned\nforeign\n", ""));
            var labels = new Dictionary<string, string>
            {
                ["duck.aspire.owner"] = "duck-apphost",
                ["duck.aspire.stack"] = "test-stack",
                ["duck.aspire.run"] = "test-stack",
                ["duck.aspire.resource"] = "duck",
            };
            if (arguments[^1] == "foreign") labels[$"duck.aspire.{mismatched}"] = "different";
            return Task.FromResult((0, System.Text.Json.JsonSerializer.Serialize(labels), ""));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.StopPersistentAsync("test-stack", lockPath, Docker));

        Assert.Equal(new[] { "ps", "inspect", "inspect" }, commands);
    }

    /// <summary>別の作業木がカレントでも、起動ファイルが配置された作業木を選ぶことを確認します。</summary>
    [Fact]
    public void RootComesFromTheLauncherFile()
    {
        using var directory = new TemporaryDirectory();
        var other = directory.CreateRepo("other");
        var desired = directory.CreateRepo("desired");

        Assert.NotEqual(other, Launcher.FindRepositoryRoot(Path.Combine(desired, "scripts", "start.cs")));
        Assert.Equal(desired, Launcher.FindRepositoryRoot(Path.Combine(desired, "scripts", "start.cs")));
        Assert.Throws<InvalidOperationException>(() => Launcher.FindRepositoryRoot("relative.cs"));
    }

    /// <summary>停止 ID の省略と末尾 LF を拒否し、別のスタックを誤って選ぶのを防ぐことを確認します。</summary>
    [Fact]
    public void StopRequiresAnExplicitIdWithoutTrailingNewline()
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--stop-persistent"]));
        Assert.Throws<InvalidOperationException>(() => Launcher.Options.Parse(
            ["--stop-persistent", "--stack-id", "test-stack\n"]));
    }

    /// <summary>Docker の stack/run filter を通過する所有者混在を検出し、削除前に停止することを確認します。</summary>
    [Fact]
    public async Task StopRejectsMixedOwnersBeforeRemovingAnyContainer()
    {
        using var directory = new TemporaryDirectory();
        var commands = new List<string>();
        var lockPath = Path.Combine(directory.Path, "stack.lock");
        var stackId = $"test-stack-{Guid.NewGuid():N}";

        var resources = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            ["owned"] = new(StringComparer.Ordinal)
            {
                ["duck.aspire.owner"] = "duck-apphost",
                ["duck.aspire.stack"] = stackId,
                ["duck.aspire.run"] = stackId,
                ["duck.aspire.resource"] = "duck",
            },
            ["foreign"] = new(StringComparer.Ordinal)
            {
                ["duck.aspire.owner"] = "another-owner",
                ["duck.aspire.stack"] = stackId,
                ["duck.aspire.run"] = stackId,
                ["duck.aspire.resource"] = "debug-host",
            },
        };

        Task<(int ExitCode, string Stdout, string Stderr)> Docker(string[] arguments)
        {
            commands.Add(arguments[0]);
            Assert.ThrowsAny<IOException>(() => File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            if (arguments[0] == "ps")
            {
                var filters = arguments.Select((value, index) => (value, index))
                    .Where(item => item.value == "--filter" && item.index + 1 < arguments.Length)
                    .Select(item => arguments[item.index + 1])
                    .Where(value => value.StartsWith("label=", StringComparison.Ordinal))
                    .Select(value => value["label=".Length..].Split('=', 2))
                    .Select(parts => (Key: parts[0], Value: parts[1]))
                    .ToArray();
                var matches = resources.Where(pair => filters.All(filter =>
                    pair.Value.TryGetValue(filter.Key, out var value) && value == filter.Value))
                    .Select(pair => pair.Key);
                return Task.FromResult((0, string.Join('\n', matches), ""));
            }
            if (arguments[0] == "inspect")
                return Task.FromResult((0, System.Text.Json.JsonSerializer.Serialize(resources[arguments[^1]]), ""));
            return Task.FromResult((0, "", ""));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher.StopPersistentAsync(stackId, lockPath, Docker));

        Assert.Equal(new[] { "ps", "inspect", "inspect" }, commands);
    }

    /// <summary>マニフェストがある場合も、別 Compose project と別 role の同一 stack/run 異所有者を変更前に拒否します。</summary>
    [Fact]
    public async Task StopRejectsForeignOwnerAcrossComposeProjectsBeforeAnyMutation()
    {
        using var directory = new TemporaryDirectory();
        var lockPath = Path.Combine(directory.Path, "stack.lock");
        var stackId = $"test-stack-{Guid.NewGuid():N}";
        var projectHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{stackId}\0{stackId}"))).ToLowerInvariant()[..20];
        var project = $"duck-{projectHash}";
        var manifestPath = Path.Combine(Path.GetTempPath(), $"{project}.compose.yaml");
        var commands = new List<string>();
        var resources = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            ["compose-owned"] = new(StringComparer.Ordinal)
            {
                ["com.docker.compose.project"] = project,
                ["duck.aspire.owner"] = "duck-apphost",
                ["duck.aspire.stack"] = stackId,
                ["duck.aspire.run"] = stackId,
                ["duck.aspire.resource"] = "compose-cm4-sim",
            },
            ["duck-owned"] = new(StringComparer.Ordinal)
            {
                ["duck.aspire.owner"] = "duck-apphost",
                ["duck.aspire.stack"] = stackId,
                ["duck.aspire.run"] = stackId,
                ["duck.aspire.resource"] = "duck",
            },
            ["foreign-project"] = new(StringComparer.Ordinal)
            {
                ["com.docker.compose.project"] = "unrelated-compose-project",
                ["duck.aspire.owner"] = "another-owner",
                ["duck.aspire.stack"] = stackId,
                ["duck.aspire.run"] = stackId,
                ["duck.aspire.resource"] = "compose-other-role",
            },
        };
        await File.WriteAllTextAsync(manifestPath, "persistent manifest");
        try
        {
            Task<(int ExitCode, string Stdout, string Stderr)> Docker(string[] arguments)
            {
                commands.Add(arguments[0] == "network" ? "network ls" : arguments[0]);
                Assert.ThrowsAny<IOException>(() => File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                if (arguments[0] == "ps" || (arguments.Length > 1 && arguments[0] == "network" && arguments[1] == "ls"))
                {
                    var filters = arguments.Select((value, index) => (value, index))
                        .Where(item => item.value == "--filter" && item.index + 1 < arguments.Length)
                        .Select(item => arguments[item.index + 1])
                        .Where(value => value.StartsWith("label=", StringComparison.Ordinal))
                        .Select(value => value["label=".Length..].Split('=', 2))
                        .Select(parts => (Key: parts[0], Value: parts[1]))
                        .ToArray();
                    if (arguments[0] == "network")
                        return Task.FromResult((0, "", ""));
                    var matches = resources.Where(pair => filters.All(filter =>
                        pair.Value.TryGetValue(filter.Key, out var value) && value == filter.Value))
                        .Select(pair => pair.Key);
                    return Task.FromResult((0, string.Join('\n', matches), ""));
                }
                if (arguments[0] == "inspect")
                    return Task.FromResult((0, System.Text.Json.JsonSerializer.Serialize(resources[arguments[^1]]), ""));
                return Task.FromResult((0, "", ""));
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Launcher.StopPersistentAsync(stackId, lockPath, Docker));

            Assert.DoesNotContain("rm", commands);
            Assert.DoesNotContain("compose", commands);
            Assert.Equal(new[] { "ps", "inspect", "network ls", "ps", "inspect", "inspect", "inspect" }, commands);
        }
        finally
        {
            File.Delete(manifestPath);
        }
    }

    /// <summary>停止時の Compose down 失敗では再試行用マニフェストを保持し、成功した再試行後にだけ消すことを確認します。</summary>
    [Fact]
    public async Task StopKeepsManifestAfterDownFailureAndDeletesItAfterRetry()
    {
        using var directory = new TemporaryDirectory();
        var lockPath = Path.Combine(directory.Path, "stack.lock");
        var stackId = $"test-stack-{Guid.NewGuid():N}";
        var projectHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{stackId}\0{stackId}"))).ToLowerInvariant()[..20];
        var project = $"duck-{projectHash}";
        var manifestPath = Path.Combine(Path.GetTempPath(), $"{project}.compose.yaml");
        var resources = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            ["compose-owned"] = new(StringComparer.Ordinal)
            {
                ["com.docker.compose.project"] = project,
                ["duck.aspire.owner"] = "duck-apphost",
                ["duck.aspire.stack"] = stackId,
                ["duck.aspire.run"] = stackId,
                ["duck.aspire.resource"] = "compose-cm4-sim",
            },
            ["duck-owned"] = new(StringComparer.Ordinal)
            {
                ["duck.aspire.owner"] = "duck-apphost",
                ["duck.aspire.stack"] = stackId,
                ["duck.aspire.run"] = stackId,
                ["duck.aspire.resource"] = "duck",
            },
        };
        var failFirstDown = true;
        await File.WriteAllTextAsync(manifestPath, "persistent compose manifest");
        try
        {
            Task<(int ExitCode, string Stdout, string Stderr)> Docker(string[] arguments)
            {
                if (arguments[0] == "ps" || (arguments.Length > 1 && arguments[0] == "network" && arguments[1] == "ls"))
                {
                    var filters = arguments.Select((value, index) => (value, index))
                        .Where(item => item.value == "--filter" && item.index + 1 < arguments.Length)
                        .Select(item => arguments[item.index + 1])
                        .Where(value => value.StartsWith("label=", StringComparison.Ordinal))
                        .Select(value => value["label=".Length..].Split('=', 2))
                        .Select(parts => (Key: parts[0], Value: parts[1]))
                        .ToArray();
                    if (arguments[0] == "network")
                        return Task.FromResult((0, "", ""));
                    var matches = resources.Where(pair => filters.All(filter =>
                        pair.Value.TryGetValue(filter.Key, out var value) && value == filter.Value))
                        .Select(pair => pair.Key);
                    return Task.FromResult((0, string.Join('\n', matches), ""));
                }
                if (arguments[0] == "inspect")
                    return Task.FromResult((0, System.Text.Json.JsonSerializer.Serialize(resources[arguments[^1]]), ""));
                if (arguments[0] == "rm")
                {
                    resources.Remove(arguments[^1]);
                    return Task.FromResult((0, "", ""));
                }
                if (arguments[0] == "compose" && arguments.Contains("down", StringComparer.Ordinal))
                {
                    if (failFirstDown)
                    {
                        failFirstDown = false;
                        return Task.FromResult((17, "", "simulated Compose down failure"));
                    }
                    resources.Remove("compose-owned");
                    return Task.FromResult((0, "", ""));
                }
                return Task.FromResult((0, "", ""));
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Launcher.StopPersistentAsync(stackId, lockPath, Docker));
            Assert.True(File.Exists(manifestPath));

            await Launcher.StopPersistentAsync(stackId, lockPath, Docker);

            Assert.False(File.Exists(manifestPath));
            Assert.Empty(resources);
        }
        finally
        {
            File.Delete(manifestPath);
        }
    }

    /// <summary>新規一時起動の失敗は専用回収を行い、既存常駐スタックの失敗では全体回収を呼ばないことを確認します。</summary>
    [Fact]
    public async Task FailureCleanupIsLimitedToNewTemporaryLaunches()
    {
        using var directory = new TemporaryDirectory();
        var (exe, args) = Child("exit 23", "exit 23");
        var cleanupCalls = 0;
        Task Cleanup()
        {
            cleanupCalls++;
            return Task.CompletedTask;
        }

        var temporaryCleanup = Launcher.CreateFailureCleanup(persistent: false, Cleanup);
        Assert.NotNull(temporaryCleanup);
        Assert.Equal(23, await Launcher.RunLoggedAsync(
            exe, args, directory.Path, new Dictionary<string, string?>(),
            Path.Combine(directory.Path, "temporary.log"), temporaryCleanup));
        Assert.Equal(1, cleanupCalls);

        var persistentCleanup = Launcher.CreateFailureCleanup(persistent: true, Cleanup);
        Assert.Null(persistentCleanup);
        Assert.Equal(23, await Launcher.RunLoggedAsync(
            exe, args, directory.Path, new Dictionary<string, string?>(),
            Path.Combine(directory.Path, "persistent.log"), persistentCleanup));
        Assert.Equal(1, cleanupCalls);
    }

    /// <summary>ログを新規作成できない場合は、AppHost を開始せず既存記録も保持することを確認します。</summary>
    [Fact]
    public async Task AppHostStartsOnlyAfterLogIsOpened()
    {
        using var directory = new TemporaryDirectory();
        var marker = Path.Combine(directory.Path, "started");
        var (exe, args) = Child($"Set-Content -LiteralPath '{marker}' started", $"echo started > '{marker}'");
        var occupied = Path.Combine(directory.Path, "occupied.log");
        File.WriteAllText(occupied, "existing");

        await Assert.ThrowsAsync<IOException>(() => Launcher.RunLoggedAsync(
            exe, args, directory.Path, new Dictionary<string, string?>(), occupied));

        Assert.False(File.Exists(marker));
        Assert.Equal("existing", File.ReadAllText(occupied));
    }

    /// <summary>AppHost の終了値を保ち、終了前に標準出力と標準エラーをログへ回収することを確認します。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task AppHostReturnsTheChildExitAfterDrainingBothPipes(int exitCode)
    {
        using var directory = new TemporaryDirectory();
        var (exe, args) = Child(
            $"Write-Output final-out; [Console]::Error.WriteLine('final-err'); exit {exitCode}",
            $"echo final-out; echo final-err >&2; exit {exitCode}");
        var logPath = Path.Combine(directory.Path, "output.log");
        var cleanupCalled = false;

        Assert.Equal(exitCode, await Launcher.RunLoggedAsync(
            exe, args, directory.Path, new Dictionary<string, string?>(), logPath, () =>
            {
                cleanupCalled = true;
                return Task.CompletedTask;
            }));
        Assert.Equal(exitCode != 0, cleanupCalled);

        var lines = File.ReadAllLines(logPath);
        Assert.Contains("final-out", lines[..^1]);
        Assert.Contains("final-err", lines[..^1]);
        Assert.Equal($"AppHost exited with code {exitCode}; stdout and stderr drained.", lines[^1]);
    }

    /// <summary>診断の検証を起動できなくても試合結果と AppHost の終了コードを変更しないことを確認します。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task MatchRecordingVerifierStartFailurePreservesResultAndAppHostExit(int appHostExitCode)
    {
        using var directory = new TemporaryDirectory();
        var resultPath = Path.Combine(directory.Path, "windows-match-result.json");
        const string result = "{\"status\":\"start_failed\",\"runId\":\"same-run\"}";
        await File.WriteAllTextAsync(resultPath, result);

        var exit = await Launcher.VerifyLoopRecordingWithoutChangingMatchExitAsync(appHostExitCode,
            () => throw new System.ComponentModel.Win32Exception("simulated verifier process start failure"));

        Assert.Equal(appHostExitCode, exit);
        Assert.Equal(result, await File.ReadAllTextAsync(resultPath));
    }

    /// <summary>AppHost が外部から停止された検証 Run は、出力回収後も自動で片付けないことを確認します。</summary>
    [Fact]
    public async Task VerificationExternalKillWithCleanOutputDoesNotRecover()
    {
        using var directory = new TemporaryDirectory();
        var (exe, args) = Child("Write-Output $PID; Start-Sleep -Seconds 18", "echo $$; sleep 18");
        using var log = new ExternalKillWriter();
        var calls = 0;
        var exit = await Launcher.RunAppHostAsync(exe, args, directory.Path, new Dictionary<string, string?>(),
            log, () => { calls++; return Task.CompletedTask; }, deferVerificationEngineRefusal: true)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(log.Killed);
        Assert.NotEqual(0, exit);
        Assert.Equal(0, calls);
        Assert.Contains("automatic cleanup skipped", log.ToString());
    }

    /// <summary>出力から PID を受け取り、子プロセスの外部停止を再現します。</summary>
    private sealed class ExternalKillWriter : StringWriter
    {
        /// <summary>テストが外部停止を行ったかを示します。</summary>
        internal bool Killed { get; private set; }

        /// <summary>ログを記録し、最初の PID を読んだ時点で子プロセスを外部停止します。</summary>
        /// <param name="value">子プロセスから受信したログの一行です。</param>
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (!Killed && int.TryParse(value, out var pid))
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
                Killed = true;
            }
        }
    }

    /// <summary>ログ書き込み失敗時に AppHost と子孫を停止し、全プロセスを回収することを確認します。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogWriteFailureTerminatesTheChildAndDescendant(bool verification)
    {
        using var directory = new TemporaryDirectory();
        var writer = new FailingWriter();
        var cleanupCalled = false;
        var (exe, args) = Child(
            """$child = Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -ArgumentList @('-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 18') -WindowStyle Hidden -PassThru; Write-Output $child.Id; Write-Output $PID; Start-Sleep -Seconds 18""",
            """sleep 18 & child=$!; echo $child; echo $$; wait""");
        try
        {
            var action = Launcher.RunAppHostAsync(exe, args, directory.Path,
                new Dictionary<string, string?>
                {
                    ["Testing__Diagnostics__RunId"] = "log-failure-run",
                    ["Testing__StackOwnership__StackId"] = "log-failure-run",
                }, writer, () =>
                {
                    cleanupCalled = true;
                    return Task.CompletedTask;
                }, deferVerificationEngineRefusal: verification);
            await Assert.ThrowsAsync<IOException>(() => action.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(!verification, cleanupCalled);
            Assert.Equal(2, writer.ProcessIds.Count);
            foreach (var processId in writer.ProcessIds)
                await AssertProcessExitedAsync(processId);
        }
        finally
        {
            foreach (var processId in writer.ProcessIds)
            {
                try
                {
                    using var child = Process.GetProcessById(processId);
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                }
                catch (ArgumentException) { }
            }
        }
    }

    /// <summary>対象プロセスが終了するまで短時間確認します。</summary>
    private static async Task AssertProcessExitedAsync(int processId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited) return;
            }
            catch (ArgumentException) { return; }
            await Task.Delay(50);
        }
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(processId));
    }

    private static (string FileName, string[] Arguments) Child(string powershell, string shell) =>
        OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                ["-NoProfile", "-NonInteractive", "-Command", powershell])
            : ("/bin/sh", ["-c", shell]);

    private static string FindDuckRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Duck.slnx"))) current = current.Parent;
        return current?.FullName ?? throw new InvalidOperationException("Duck repository root was not found from the test output directory.");
    }

    private static async Task<string> GitAsync(string workingDirectory, params string[] arguments)
    {
        var result = await RunGitProcessAsync(workingDirectory, arguments, null);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {result.Stderr}");
        return result.Stdout;
    }

    private static async Task<SyntheticFilterEnvironment> CreateGlobalLfsFilterEnvironmentAsync(string root, string attributes)
    {
        var config = Path.Combine(root, "synthetic-global-gitconfig");
        var attributesPath = Path.Combine(root, "synthetic-global-attributes");
        var marker = Path.Combine(root, "filter-helper-started.txt");
        var helper = Path.Combine(root, OperatingSystem.IsWindows() ? "filter-helper.cmd" : "filter-helper.sh");
        var helperContents = OperatingSystem.IsWindows()
            ? "@echo off\r\necho started>\"%DUCK_FILTER_HELPER_MARKER%\"\r\n"
            : "#!/bin/sh\nprintf 'started\\n' > \"$DUCK_FILTER_HELPER_MARKER\"\n";
        await File.WriteAllTextAsync(attributesPath, attributes);
        await File.WriteAllTextAsync(helper, helperContents);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = OperatingSystem.IsWindows() ? $"cmd.exe /d /c call \"{helper}\"" : $"sh \"{helper}\"";
        await GitAsync(root, "config", "--file", config, "core.attributesFile", attributesPath);
        await GitAsync(root, "config", "--file", config, "filter.lfs.clean", command);
        await GitAsync(root, "config", "--file", config, "filter.lfs.smudge", command);
        await GitAsync(root, "config", "--file", config, "filter.lfs.process", command);
        await GitAsync(root, "config", "--file", config, "filter.lfs.required", "true");
        await GitAsync(root, "config", "--file", config, "filter.unset.smudge", command);
        await GitAsync(root, "config", "--file", config, "filter.unset.process", command);
        var environment = new Dictionary<string, string?>(Launcher.CreateRestrictedGitEnvironment(), StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_CONFIG_GLOBAL"] = config,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["DUCK_FILTER_HELPER_MARKER"] = marker,
        };
        return new SyntheticFilterEnvironment(environment, attributesPath, marker);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitProcessAsync(
        string workingDirectory,
        string[] arguments,
        IReadOnlyDictionary<string, string?>? environment)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                if (pair.Value is null) info.Environment.Remove(pair.Key);
                else info.Environment[pair.Key] = pair.Value;
            }
        }
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git for the launcher test.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout, await stderr);
    }

    private sealed record SyntheticFilterEnvironment(
        IReadOnlyDictionary<string, string?> Environment,
        string AttributesPath,
        string MarkerPath);

    /// <summary>テスト用の独立した最小リポジトリを作ります。</summary>
    private sealed class TemporaryDirectory : IDisposable
    {
        /// <summary>このテストだけが使用する一時領域です。</summary>
        public string Path { get; } = Directory.CreateTempSubdirectory("duck-launcher-test-").FullName;

        /// <summary>ランチャーが識別できる最小構成の作業木を作ります。</summary>
        public string CreateRepo(string name)
        {
            var root = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(System.IO.Path.Combine(root, "Testing", "Duck.Testing.AppHost"));
            Directory.CreateDirectory(System.IO.Path.Combine(root, "scripts"));
            File.Create(System.IO.Path.Combine(root, "Duck.slnx")).Dispose();
            return root;
        }

        /// <summary>テストで作成した一時領域を削除します。</summary>
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    /// <summary>実際の固定 Proto object を使う使い捨て親作業木を作ります。</summary>
    private sealed class SubmoduleFixture : IDisposable
    {
        private readonly TemporaryDirectory directory = new();
        private readonly string sourceRoot = FindDuckRepositoryRoot();

        public string Root { get; }

        private SubmoduleFixture()
        {
            Root = Path.Combine(directory.Path, "parent");
            Directory.CreateDirectory(Root);
        }

        public static async Task<SubmoduleFixture> CreateAsync()
        {
            var fixture = new SubmoduleFixture();
            var root = fixture.Root;
            await GitAsync(root, "init", "--quiet");
            await GitAsync(root, "config", "user.name", "Duck test");
            await GitAsync(root, "config", "user.email", "duck-test@example.invalid");
            foreach (var relative in new[] { ".gitmodules", "SslProto/SslProto.csproj" })
            {
                var destination = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(fixture.sourceRoot, relative.Replace('/', Path.DirectorySeparatorChar)), destination);
                await GitAsync(root, "add", relative);
            }

            var sourceAssets = Path.Combine(fixture.sourceRoot, "SslProto", "obj", "project.assets.json");
            if (File.Exists(sourceAssets))
            {
                var destination = Path.Combine(root, "SslProto", "obj", "project.assets.json");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(sourceAssets, destination);
            }

            await GitAsync(root, "update-index", "--add", "--cacheinfo", "160000,9b0765fe7a07a55124f6ee957d4559348462d227,SslProto/src/external/ssl-game-controller");
            await GitAsync(root, "update-index", "--add", "--cacheinfo", "160000,1e719a8d410cc84847ec69104da44fed13738291,SslProto/src/external/ssl-simulation-protocol");
            await GitAsync(root, "commit", "--quiet", "-m", "fixture");

            foreach (var name in new[] { "ssl-game-controller", "ssl-simulation-protocol" })
            {
                var path = name == "ssl-game-controller"
                    ? "SslProto/src/external/ssl-game-controller"
                    : "SslProto/src/external/ssl-simulation-protocol";
                var store = Path.Combine(root, ".git", "modules", path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(store)!);
                var commit = name == "ssl-game-controller"
                    ? "9b0765fe7a07a55124f6ee957d4559348462d227"
                    : "1e719a8d410cc84847ec69104da44fed13738291";
                await GitAsync(root, "init", "--quiet", "--bare", store);
                await GitAsync(root, "--git-dir", store, "fetch", Path.Combine(fixture.sourceRoot, path.Replace('/', Path.DirectorySeparatorChar)), commit);
                await GitAsync(root, "--git-dir", store, "config", "core.bare", "false");
            }
            return fixture;
        }

        public string Worktree(string name) => Path.Combine(Root, name == "ssl-game-controller"
            ? "SslProto/src/external/ssl-game-controller"
            : "SslProto/src/external/ssl-simulation-protocol");

        public void RemoveObjectStore(string name)
        {
            var gitDir = Path.Combine(Root, ".git", "modules", (name == "ssl-game-controller"
                ? "SslProto/src/external/ssl-game-controller"
                : "SslProto/src/external/ssl-simulation-protocol").Replace('/', Path.DirectorySeparatorChar));
            var objects = Path.Combine(gitDir, "objects");
            Assert.True(Directory.Exists(objects));
            DeleteFixtureTree(objects);
            Directory.CreateDirectory(objects);
        }

        public void Dispose()
        {
            DeleteFixtureTree(Root);
            Directory.Delete(directory.Path);
        }

        /// <summary>テストが作成した一時領域を、再解析ポイントのリンク先へ進まず削除します。</summary>
        private static void DeleteFixtureTree(string path)
        {
            DeleteFixtureEntry(new DirectoryInfo(path));
        }

        private static void DeleteFixtureEntry(FileSystemInfo entry)
        {
            var attributes = entry.Attributes;
            var isReparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;
            var isDirectory = (attributes & FileAttributes.Directory) != 0;

            if (isReparsePoint)
            {
                if (isDirectory)
                    Directory.Delete(entry.FullName);
                else
                    File.Delete(entry.FullName);
                return;
            }

            if (isDirectory)
            {
                foreach (var child in ((DirectoryInfo)entry).EnumerateFileSystemInfos().ToArray())
                    DeleteFixtureEntry(child);
            }

            if ((attributes & FileAttributes.ReadOnly) != 0)
                entry.Attributes = attributes & ~FileAttributes.ReadOnly;

            if (isDirectory)
                Directory.Delete(entry.FullName);
            else
                File.Delete(entry.FullName);
        }
    }

    private static void AssertExternalTargetIsUnchanged(string path, FileAttributes expectedAttributes)
    {
        Assert.True(File.Exists(path));
        Assert.Equal("keep me", File.ReadAllText(path));
        Assert.Equal(expectedAttributes, File.GetAttributes(path));
    }

    private static void CreateDirectoryLink(string linkPath, string targetPath)
    {
        Directory.CreateSymbolicLink(linkPath, targetPath);
    }

    /// <summary>二つのプロセス ID を記録してからログ書き込み失敗を再現します。</summary>
    private sealed class FailingWriter : StringWriter
    {
        /// <summary>障害前に受け取った AppHost と子孫の識別子です。</summary>
        public List<int> ProcessIds { get; } = [];

        /// <summary>二つ目の識別子を書き込む際に I/O 障害を発生させます。</summary>
        public override void WriteLine(string? value)
        {
            ProcessIds.Add(int.Parse(value!));
            if (ProcessIds.Count == 2) throw new IOException("Simulated logging failure.");
        }
    }
}

/// <summary>ディレクトリ シンボリックリンクを作れない環境では、xUnit 2 の静的 skip として報告します。</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class DirectorySymbolicLinksFactAttribute : FactAttribute
{
    /// <summary>リンクを作成できない環境では、テスト検出時にスキップ理由を設定します。</summary>
    public DirectorySymbolicLinksFactAttribute()
    {
        var reason = DirectorySymbolicLinkProbe.GetUnavailableReason();
        if (reason is not null)
            Skip = reason;
    }
}

/// <summary>テスト用のディレクトリ シンボリックリンク作成可否を確認します。</summary>
internal static class DirectorySymbolicLinkProbe
{
    /// <summary>一時領域でディレクトリ シンボリックリンクを作れるか確認し、未対応理由を返します。</summary>
    public static string? GetUnavailableReason()
    {
        var root = Directory.CreateTempSubdirectory("duck-link-capability-").FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        var link = Path.Combine(root, "link");

        try
        {
            Directory.CreateSymbolicLink(link, target);
            return null;
        }
        catch (UnauthorizedAccessException exception)
        {
            return $"Directory symbolic links are unavailable: {exception.Message}";
        }
        catch (PlatformNotSupportedException exception)
        {
            return $"Directory symbolic links are unavailable: {exception.Message}";
        }
        catch (IOException exception) when (IsLinkCapabilityError(exception))
        {
            return $"Directory symbolic links are unavailable: {exception.Message}";
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(target);
            Directory.Delete(root);
        }
    }

    private static bool IsLinkCapabilityError(IOException exception)
    {
        var errorCode = exception.HResult & 0xFFFF;
        return OperatingSystem.IsWindows()
            ? errorCode is 1 or 5 or 50 or 1314
            : errorCode is 1 or 13 or 38 or 95;
    }
}
