using Duck.Testing.AppHost;
using Microsoft.Extensions.Configuration;

namespace Tracker.Tests;

public sealed class DockerIdentitySettingsResolverTests
{
    [Fact]
    public void PrependExecutableDirectoryToPathAddsDirectoryBeforeExistingEntries()
    {
        var dockerDirectory = Path.Combine(Path.GetTempPath(), $"docker-bin-{Guid.NewGuid():N}");
        var existingDirectory = Path.Combine(Path.GetTempPath(), $"existing-bin-{Guid.NewGuid():N}");
        var executable = Path.Combine(dockerDirectory, OperatingSystem.IsWindows() ? "docker.exe" : "docker");

        var result = DockerIdentitySettingsResolver.PrependExecutableDirectoryToPath(executable, existingDirectory);

        Assert.Equal(string.Join(Path.PathSeparator, dockerDirectory, existingDirectory), result);
    }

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

    [Fact]
    public void PrependExecutableDirectoryToPathLeavesBareCommandResolutionAlone()
    {
        const string path = "existing-path";

        var result = DockerIdentitySettingsResolver.PrependExecutableDirectoryToPath(
            OperatingSystem.IsWindows() ? "docker.exe" : "docker",
            path);

        Assert.Equal(path, result);
    }

    [Fact]
    public void DcpDockerResolverMatchesTheSelectedExecutableAfterItsDirectoryIsPrepended()
    {
        using var directory = new TemporaryDirectory();
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "selected")).FullName;
        var decoyDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "decoy")).FullName;
        var selected = Path.Combine(selectedDirectory, "docker.exe");
        File.WriteAllText(selected, "selected");
        File.WriteAllText(Path.Combine(decoyDirectory, "docker.exe"), "decoy");
        var inheritedPath = string.Join(';', decoyDirectory, selectedDirectory);
        var childPath = DockerIdentitySettingsResolver.PrependExecutableDirectoryToPath(selected, inheritedPath);

        var resolved = DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(selected, childPath, null, isWindows: true);

        Assert.Equal(Path.GetFullPath(selected), resolved);
    }

    [Fact]
    public void DcpDockerResolverRejectsAnAliasOrDifferentPathEvenWhenBothFilesHaveTheDockerBasename()
    {
        using var directory = new TemporaryDirectory();
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "selected")).FullName;
        var otherDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "other")).FullName;
        var alias = Path.Combine(selectedDirectory, "docker-alt.exe");
        var otherDocker = Path.Combine(otherDirectory, "docker.exe");
        File.WriteAllText(alias, "alias");
        File.WriteAllText(Path.Combine(selectedDirectory, "docker.exe"), "different same-directory CLI");
        File.WriteAllText(otherDocker, "different same-name CLI");

        var aliasFailure = Assert.Throws<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(alias, selectedDirectory, null, isWindows: true));
        var pathFailure = Assert.Throws<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(otherDocker, selectedDirectory, null, isWindows: true));

        Assert.Contains("differs from the executable DCP resolves", aliasFailure.Message, StringComparison.Ordinal);
        Assert.Contains("differs from the executable DCP resolves", pathFailure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DcpDockerResolverRejectsDifferentCurrentDirectoryCommandBeforePathLookup()
    {
        using var directory = new TemporaryDirectory();
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "selected")).FullName;
        var selected = Path.Combine(selectedDirectory, "docker.exe");
        File.WriteAllText(selected, "selected");
        File.WriteAllText(Path.Combine(directory.Path, "docker.exe"), "current-directory shadow");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(selected, selectedDirectory, null,
                isWindows: true, workingDirectory: directory.Path, skipCurrentDirectory: false));

        Assert.Contains("ErrDot", failure.Message, StringComparison.Ordinal);
        var withSearchDisabled = DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(selected, selectedDirectory, null,
            isWindows: true, workingDirectory: directory.Path, skipCurrentDirectory: true);
        Assert.Equal(Path.GetFullPath(selected), withSearchDisabled);
    }

    [Fact]
    public void DcpDockerResolverRejectsPathextWhitespaceAndUsesGoExtensionOrdering()
    {
        using var directory = new TemporaryDirectory();
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "selected")).FullName;
        var selected = Path.Combine(selectedDirectory, "docker.exe");
        File.WriteAllText(selected, "selected");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(selected, selectedDirectory, ".exe ;.bat",
                isWindows: true, workingDirectory: directory.Path, skipCurrentDirectory: true));

        Assert.Contains("PATHEXT contains whitespace", failure.Message, StringComparison.Ordinal);
        var exactGoPathext = DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(selected, selectedDirectory, ".EXE;.BAT",
            isWindows: true, workingDirectory: directory.Path, skipCurrentDirectory: true);
        Assert.Equal(Path.GetFullPath(selected), exactGoPathext);
    }

    [Fact]
    public void DcpDockerResolverRejectsRelativeAndQuotedPathEntriesBeforeSearchingThem()
    {
        using var directory = new TemporaryDirectory();
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "selected")).FullName;
        var selected = Path.Combine(selectedDirectory, "docker.exe");
        File.WriteAllText(selected, "selected");
        var relativeDirectory = Path.GetRelativePath(Directory.GetCurrentDirectory(), selectedDirectory);

        var relativeFailure = Assert.Throws<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(selected,
                string.Join(';', relativeDirectory, selectedDirectory), null,
                isWindows: true, workingDirectory: directory.Path, skipCurrentDirectory: true));
        Assert.Contains("relative entry", relativeFailure.Message, StringComparison.Ordinal);

        var quotedFailure = Assert.Throws<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveDcpDockerExecutable(selected,
                string.Join(';', $"\"{selectedDirectory}\"", selectedDirectory), null,
                isWindows: true, workingDirectory: directory.Path, skipCurrentDirectory: true));
        Assert.Contains("quoted entry", quotedFailure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DcpDockerResolverRejectsCurrentDirectoryCandidateForDefaultDockerCommand()
    {
        using var directory = new TemporaryDirectory();
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "selected")).FullName;
        File.WriteAllText(Path.Combine(selectedDirectory, "docker.exe"), "selected docker");
        File.WriteAllText(Path.Combine(directory.Path, "docker.exe"), "current directory docker");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveDcpDockerExecutable("docker", selectedDirectory, ".exe",
                isWindows: true, workingDirectory: directory.Path, skipCurrentDirectory: false));

        Assert.Contains("ErrDot", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DcpRuntimeSelectorUsesBuilderConfigurationWithoutChangingProcessEnvironment()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var originalDockerContext = Environment.GetEnvironmentVariable("DOCKER_CONTEXT");

        DockerIdentitySettingsResolver.ConfigureDcpContainerRuntime(configuration);

        Assert.Equal("docker", configuration["DcpPublisher:ContainerRuntime"]);
        Assert.Equal(originalDockerContext, Environment.GetEnvironmentVariable("DOCKER_CONTEXT"));
        Assert.Null(configuration["DOCKER_CONTEXT"]);
    }

    [Fact]
    public async Task ResolvesActiveContextAndEngineWhenNeitherIsConfigured()
    {
        var calls = new List<IReadOnlyList<string>>();
        var results = new Queue<DockerStdioCommandResult>([
            new(0, "default\n", string.Empty),
            new(0, "engine-123\n", string.Empty),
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
            CancellationToken.None,
            requireActiveContextForDcp: true);

        Assert.Equal(new DockerIdentitySettings("default", "engine-123"), resolved);
        Assert.Equal(3, calls.Count);
        Assert.Equal(new[] { "context", "show" }, calls[0]);
        Assert.Equal(new[] { "--context", "default", "info", "--format", "{{.ID}}" }, calls[1]);
        Assert.Equal(new[] { "info", "--format", "{{.ID}}" }, calls[2]);
    }

    [Fact]
    public async Task TreatsWhitespaceContextAsUnspecifiedAndConfirmsTheEffectiveEngine()
    {
        var calls = new List<IReadOnlyList<string>>();
        var results = new Queue<DockerStdioCommandResult>([
            new(0, "default\n", string.Empty),
            new(0, "engine-123\n", string.Empty),
            new(0, "engine-123\n", string.Empty),
        ]);

        var resolved = await DockerIdentitySettingsResolver.ResolveAsync(
            " \t ",
            null,
            (arguments, _, _) =>
            {
                calls.Add(arguments);
                return Task.FromResult(results.Dequeue());
            },
            CancellationToken.None,
            requireActiveContextForDcp: true);

        Assert.Equal(new DockerIdentitySettings("default", "engine-123"), resolved);
        Assert.Equal(new[] { "context", "show" }, calls[0]);
        Assert.Equal(new[] { "--context", "default", "info", "--format", "{{.ID}}" }, calls[1]);
        Assert.Equal(new[] { "info", "--format", "{{.ID}}" }, calls[2]);
    }

    [Fact]
    public async Task RejectsEffectiveDcpEngineMismatchBeforeReturningIdentity()
    {
        var calls = new List<IReadOnlyList<string>>();
        var results = new Queue<DockerStdioCommandResult>([
            new(0, "default\n", string.Empty),
            new(0, "context-engine\n", string.Empty),
            new(0, "environment-engine\n", string.Empty),
        ]);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveAsync(
                null,
                null,
                (arguments, _, _) =>
                {
                    calls.Add(arguments);
                    return Task.FromResult(results.Dequeue());
                },
                CancellationToken.None,
                requireActiveContextForDcp: true));

        Assert.Contains("DCP's inherited Docker CLI environment resolves Engine", failure.Message, StringComparison.Ordinal);
        Assert.Contains("No fetch, generation, checkout, or match startup", failure.Message, StringComparison.Ordinal);
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public async Task RejectsNonActiveDcpContextBeforeReadingEngineIdentity()
    {
        var calls = new List<IReadOnlyList<string>>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DockerIdentitySettingsResolver.ResolveAsync(
                "desktop-linux",
                null,
                (arguments, _, _) =>
                {
                    calls.Add(arguments);
                    return Task.FromResult(new DockerStdioCommandResult(0, "default\n", string.Empty));
                },
                CancellationToken.None,
                requireActiveContextForDcp: true));

        Assert.Contains("has no supported setting for a separate Docker context", failure.Message, StringComparison.Ordinal);
        Assert.Contains("No fetch, generation, checkout, or match startup", failure.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "context", "show" }, Assert.Single(calls));
    }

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

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("duck-docker-identity-test-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
