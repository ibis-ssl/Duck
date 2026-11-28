using Duck.Testing.AppHost;
using System.Diagnostics;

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
    public async Task AspireDockerTargetUsesExplicitContextAcrossAChildProcessBoundary()
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = new Dictionary<string, string?>();
        DockerIdentitySettingsResolver.ConfigureAspireDockerTarget("selected-context", "engine-123",
            (key, value) => environment[key] = value);
        Assert.Equal("docker", environment["ASPIRE_CONTAINER_RUNTIME"]);
        Assert.Equal("selected-context", environment["DOCKER_CONTEXT"]);

        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("printf '%s|%s' \"$ASPIRE_CONTAINER_RUNTIME\" \"$DOCKER_CONTEXT\"");
        foreach (var setting in environment) start.Environment[setting.Key] = setting.Value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the synthetic child process.");
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.Equal(0, process.ExitCode);
        Assert.Empty(error);
        Assert.Equal("docker|selected-context", output);
    }

    [Fact]
    public void AspireDockerTargetRejectsMissingEngineIdentityBeforeConfiguringDescendants()
    {
        var environment = new Dictionary<string, string?>();

        var failure = Assert.Throws<ArgumentException>(() =>
            DockerIdentitySettingsResolver.ConfigureAspireDockerTarget("selected-context", " ",
                (key, value) => environment[key] = value));

        Assert.Equal("expectedEngineId", failure.ParamName);
        Assert.Empty(environment);
    }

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
}
