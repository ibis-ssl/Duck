using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>Docker 実行ファイルの検索順と、接続先のコンテキスト・エンジンを決める処理を検証します。</summary>
public sealed class DockerIdentitySettingsResolverTests
{
    /// <summary>Docker の実行ファイルのディレクトリが、既存の PATH の先頭に追加されることを確認します。</summary>
    [Fact]
    public void PrependExecutableDirectoryToPathAddsDirectoryBeforeExistingEntries()
    {
        var dockerDirectory = Path.Combine(Path.GetTempPath(), $"docker-bin-{Guid.NewGuid():N}");
        var existingDirectory = Path.Combine(Path.GetTempPath(), $"existing-bin-{Guid.NewGuid():N}");
        var executable = Path.Combine(dockerDirectory, OperatingSystem.IsWindows() ? "docker.exe" : "docker");

        var result = DockerIdentitySettingsResolver.PrependExecutableDirectoryToPath(executable, existingDirectory);

        Assert.Equal(string.Join(Path.PathSeparator, dockerDirectory, existingDirectory), result);
    }

    /// <summary>Docker のディレクトリが既に PATH にある場合、重複を除いて先頭に移し、他の項目の順序は維持することを確認します。</summary>
    [Fact]
    public void PrependExecutableDirectoryToPathMovesExistingDirectoryToFrontAndDeduplicatesIt()
    {
        var dockerDirectory = Path.Combine(Path.GetTempPath(), $"docker-bin-{Guid.NewGuid():N}");
        var firstDirectory = Path.Combine(Path.GetTempPath(), $"first-bin-{Guid.NewGuid():N}");
        var lastDirectory = Path.Combine(Path.GetTempPath(), $"last-bin-{Guid.NewGuid():N}");
        var executable = Path.Combine(dockerDirectory, OperatingSystem.IsWindows() ? "docker.exe" : "docker");
        var path = string.Join(Path.PathSeparator, firstDirectory, dockerDirectory, lastDirectory, dockerDirectory);

        var result = DockerIdentitySettingsResolver.PrependExecutableDirectoryToPath(executable, path);

        Assert.Equal(string.Join(Path.PathSeparator, dockerDirectory, firstDirectory, lastDirectory), result);
    }

    /// <summary>ディレクトリのない Docker コマンド名を指定した場合、既存の PATH を変更しないことを確認します。</summary>
    [Fact]
    public void PrependExecutableDirectoryToPathLeavesBareCommandResolutionAlone()
    {
        const string path = "existing-path";

        var result = DockerIdentitySettingsResolver.PrependExecutableDirectoryToPath(
            OperatingSystem.IsWindows() ? "docker.exe" : "docker",
            path);

        Assert.Equal(path, result);
    }

    /// <summary>コンテキストとエンジン ID が未指定なら、現在のコンテキストを調べ、その接続先のエンジン ID を返すことを確認します。</summary>
    [Fact]
    public async Task ResolvesActiveContextAndEngineWhenNeitherIsConfigured()
    {
        var calls = new List<IReadOnlyList<string>>();
        var results = new Queue<DockerStdioCommandResult>([
            new(0, "desktop-linux\n", string.Empty),
            new(0, "engine-123\n", string.Empty),
        ]);

        var resolved = await DockerIdentitySettingsResolver.ResolveAsync(
            null,
            null,
            (arguments, _, _) =>
            {
                calls.Add(arguments);
                return Task.FromResult(results.Dequeue());
            },
            CancellationToken.None);

        Assert.Equal(new DockerIdentitySettings("desktop-linux", "engine-123"), resolved);
        Assert.Equal(2, calls.Count);
        Assert.Equal(new[] { "context", "show" }, calls[0]);
        Assert.Equal(new[] { "--context", "desktop-linux", "info", "--format", "{{.ID}}" }, calls[1]);
    }

    /// <summary>明示したコンテキストで照会したエンジン ID が設定値と一致すると、設定どおりの組を返すことを確認します。</summary>
    [Fact]
    public async Task PreservesExplicitContextAndExpectedEngineWhenTheyMatch()
    {
        IReadOnlyList<string>? capturedArguments = null;

        var resolved = await DockerIdentitySettingsResolver.ResolveAsync(
            "named-context",
            "engine-123",
            (arguments, _, _) =>
            {
                capturedArguments = arguments;
                return Task.FromResult(new DockerStdioCommandResult(0, "engine-123\n", string.Empty));
            },
            CancellationToken.None);

        Assert.Equal(new DockerIdentitySettings("named-context", "engine-123"), resolved);
        Assert.Equal(new[] { "--context", "named-context", "info", "--format", "{{.ID}}" }, capturedArguments);
    }

    /// <summary>選んだコンテキストのエンジン ID が設定値と違う場合は例外を返し、そのメッセージに双方の ID を含めないことを確認します。</summary>
    [Fact]
    public async Task RejectsConfiguredEngineThatDoesNotMatchSelectedContext()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveAsync(
                "named-context",
                "stale-engine",
                (_, _, _) => Task.FromResult(new DockerStdioCommandResult(0, "current-engine\n", string.Empty)),
                CancellationToken.None));

        Assert.Contains("does not match", exception.Message);
        Assert.DoesNotContain("stale-engine", exception.Message);
        Assert.DoesNotContain("current-engine", exception.Message);
    }

    /// <summary>現在のコンテキストを調べるコマンドが終了コード1で失敗すると、コンテキストの照会失敗と終了コードを含む例外を返すことを確認します。</summary>
    [Fact]
    public async Task ReportsContextLookupFailureWithoutReturningPartialIdentity()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveAsync(
                null,
                null,
                (_, _, _) => Task.FromResult(new DockerStdioCommandResult(1, string.Empty, "daemon unavailable")),
                CancellationToken.None));

        Assert.Contains("active Docker context", exception.Message);
        Assert.Contains("exited with code 1", exception.Message);
    }

    /// <summary>指定コンテキストのエンジン ID が空白だけなら、有効な ID がない理由と、確認に使える Docker コマンドを例外に含めることを確認します。</summary>
    [Fact]
    public async Task ReportsEmptyEngineIdentityAsActionableFailure()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveAsync(
                "desktop-linux",
                null,
                (_, _, _) => Task.FromResult(new DockerStdioCommandResult(0, " \r\n", string.Empty)),
                CancellationToken.None));

        Assert.Contains("no single Docker Engine ID", exception.Message);
        Assert.Contains("docker --context desktop-linux info", exception.Message);
    }
}
