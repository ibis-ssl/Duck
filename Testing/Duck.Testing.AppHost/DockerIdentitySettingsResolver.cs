using System.ComponentModel;
using Microsoft.Extensions.Configuration;

namespace Duck.Testing.AppHost;

internal sealed record DockerIdentitySettings(string ContextName, string ExpectedEngineId);

/// <summary>Resolves the active Docker context and verifies its Engine identity without changing Docker configuration.</summary>
internal static class DockerIdentitySettingsResolver
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    internal static string ResolveExecutable(string? configuredExecutable)
    {
        if (!string.IsNullOrWhiteSpace(configuredExecutable))
            return configuredExecutable;

        var desktopExecutable = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "DockerDesktop", "resources", "bin", "docker.exe");
        return OperatingSystem.IsWindows() && File.Exists(desktopExecutable)
            ? desktopExecutable
            : "docker";
    }

    internal static void EnsureExecutableDirectoryOnProcessPath(string executable)
    {
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var updatedPath = PrependExecutableDirectoryToPath(executable, originalPath);
        if (!string.Equals(originalPath, updatedPath, StringComparison.Ordinal))
            Environment.SetEnvironmentVariable("PATH", updatedPath);
    }

    /// <summary>
    /// Resolves the exact executable DCP's exec.Command("docker") will find on the inherited PATH.
    /// Windows PATHEXT ordering follows Go os/exec's lookup used by DCP; the full resolved path must
    /// equal the CLI used for identity checks, not merely share its file name.
    /// </summary>
    internal static string ResolveDcpDockerExecutable(string configuredExecutable, string? path, string? pathExt = null,
        bool? isWindows = null, string? workingDirectory = null, bool? skipCurrentDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuredExecutable);
        var windows = isWindows ?? OperatingSystem.IsWindows();
        var token = configuredExecutable.Trim();
        var isNameOnly = !Path.IsPathRooted(token) &&
            !token.Contains(Path.DirectorySeparatorChar) && !token.Contains(Path.AltDirectorySeparatorChar) &&
            (!windows || !token.Contains('\\'));
        if (isNameOnly && !(windows
                ? token.Equals("docker", StringComparison.OrdinalIgnoreCase) || token.Equals("docker.exe", StringComparison.OrdinalIgnoreCase)
                : token.Equals("docker", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"The selected Docker CLI '{token}' is not the 'docker' command DCP starts; no Docker identity or match preparation was attempted.");
        }

        var skipCurrent = skipCurrentDirectory ?? Environment.GetEnvironmentVariable("NoDefaultCurrentDirectoryInExePath") is not null;
        if (windows && !skipCurrent && !string.IsNullOrWhiteSpace(workingDirectory) && !Path.IsPathRooted(workingDirectory))
            throw new InvalidOperationException("DCP's Windows working directory is not absolute; no Docker identity or match preparation was attempted.");
        var resolved = ResolveDcpCommandOnPath(path, pathExt, windows, workingDirectory, skipCurrent);
        if (resolved is null)
            throw new InvalidOperationException("DCP's 'docker' command could not be resolved from the AppHost child PATH; no Docker identity or match preparation was attempted.");

        if (isNameOnly)
            return resolved;

        var selected = NormalizeExecutablePath(token, windows);
        if (!ExecutablePathsEqual(selected, resolved, windows))
        {
            throw new InvalidOperationException(
                $"The selected Docker CLI '{selected}' differs from the executable DCP resolves as 'docker' ('{resolved}'); no Docker identity or match preparation was attempted.");
        }

        return resolved;
    }

    private static string? ResolveDcpCommandOnPath(string? path, string? pathExt, bool windows,
        string? workingDirectory, bool skipCurrentDirectory)
    {
        var extensions = windows ? ParseWindowsPathExtensions(pathExt) : Array.Empty<string>();
        if (windows && !skipCurrentDirectory && !string.IsNullOrWhiteSpace(workingDirectory))
        {
            var cwdMatch = FindWindowsCommand(workingDirectory, extensions);
            if (cwdMatch is not null)
                throw new InvalidOperationException(
                    $"DCP's Windows current-directory lookup resolves 'docker' to '{cwdMatch}', which Go os/exec rejects with ErrDot by default; no Docker identity or match preparation was attempted.");
        }

        var separator = windows ? ';' : ':';
        var entries = (path ?? string.Empty).Split(separator, StringSplitOptions.None);
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry)) continue;
            if (windows && entry.Contains('"'))
                throw new InvalidOperationException("DCP's Windows PATH contains a quoted entry before its Docker CLI can be proven; no Docker identity or match preparation was attempted.");
            if (windows && !Path.IsPathRooted(entry) && HasWindowsCommand(entry, extensions))
                throw new InvalidOperationException("DCP's Windows PATH resolves Docker through a relative entry, which Go os/exec rejects with ErrDot by default; no Docker identity or match preparation was attempted.");
            var candidate = Path.Combine(entry, "docker");
            if (windows)
            {
                var found = FindWindowsCommand(entry, extensions);
                if (found is not null) return found;
            }
            else if (File.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.Directory) == 0)
            {
                if (OperatingSystem.IsWindows()) return null;
                var mode = File.GetUnixFileMode(candidate);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return NormalizeExecutablePath(candidate, windows: false);
            }
        }

        return null;
    }

    private static string? FindWindowsCommand(string directory, IReadOnlyList<string> extensions)
    {
        foreach (var extension in extensions)
        {
            var candidate = Path.Combine(directory, "docker" + extension);
            if (File.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.Directory) == 0)
                return NormalizeExecutablePath(candidate, windows: true);
        }
        return null;
    }

    private static bool HasWindowsCommand(string directory, IReadOnlyList<string> extensions) =>
        extensions.Any(extension =>
        {
            var candidate = Path.Combine(directory, "docker" + extension);
            return File.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.Directory) == 0;
        });

    private static string[] ParseWindowsPathExtensions(string? pathExt)
    {
        if (string.IsNullOrWhiteSpace(pathExt)) return [".com", ".exe", ".bat", ".cmd"];
        var extensions = pathExt.ToLowerInvariant().Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (extensions.Any(extension => extension.Any(char.IsWhiteSpace)))
            throw new InvalidOperationException("DCP's Windows PATHEXT contains whitespace that cannot be proven equivalent to Windows command lookup; no Docker identity or match preparation was attempted.");
        return extensions
            .Select(extension => extension.StartsWith('.') ? extension : "." + extension)
            .ToArray();
    }

    private static string NormalizeExecutablePath(string path, bool windows) =>
        Path.GetFullPath(path.Trim());

    private static bool ExecutablePathsEqual(string left, string right, bool windows) =>
        string.Equals(left, right, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Uses Aspire's supported DcpPublisher setting to select the container runtime.</summary>
    internal static void ConfigureDcpContainerRuntime(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration["DcpPublisher:ContainerRuntime"] = "docker";
    }

    internal static string PrependExecutableDirectoryToPath(string executable, string? path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        var executableDirectory = Path.GetDirectoryName(executable);
        if (!Path.IsPathRooted(executable) && string.IsNullOrWhiteSpace(executableDirectory))
            return path ?? string.Empty;

        var fullDirectory = Path.GetDirectoryName(Path.GetFullPath(executable));
        if (string.IsNullOrWhiteSpace(fullDirectory))
            return path ?? string.Empty;

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var normalizedDirectory = NormalizePathEntry(fullDirectory);
        var existingEntries = (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.None);
        var matchingIndices = existingEntries
            .Select((entry, index) => (entry, index))
            .Where(item => PathEntriesEqual(item.entry, normalizedDirectory, comparison))
            .Select(item => item.index)
            .ToHashSet();

        if (matchingIndices.Contains(0) && matchingIndices.Count == 1)
            return path ?? string.Empty;

        var remainingEntries = existingEntries.Where((_, index) => !matchingIndices.Contains(index));
        return string.IsNullOrEmpty(path)
            ? fullDirectory
            : fullDirectory + Path.PathSeparator + string.Join(Path.PathSeparator, remainingEntries);
    }

    private static bool PathEntriesEqual(string entry, string normalizedDirectory, StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;

        try
        {
            return string.Equals(NormalizePathEntry(entry), normalizedDirectory, comparison);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string NormalizePathEntry(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    internal static async Task<DockerIdentitySettings> ResolveAsync(
        string? configuredContext,
        string? configuredEngineId,
        Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<DockerStdioCommandResult>> capture,
        CancellationToken cancellationToken,
        bool requireActiveContextForDcp = false)
    {
        ArgumentNullException.ThrowIfNull(capture);

        var context = configuredContext?.Trim();
        if (string.IsNullOrWhiteSpace(context)) context = null;
        string? activeContext = null;
        if (string.IsNullOrWhiteSpace(context) || requireActiveContextForDcp)
        {
            var contextResult = await CaptureAsync(
                capture,
                ["context", "show"],
                "Could not determine the active Docker context. Ensure the Docker CLI is available and run `docker context show` successfully.",
                cancellationToken).ConfigureAwait(false);
            activeContext = ReadSingleValue(contextResult, "active Docker context", "docker context show");
            context ??= activeContext;
        }
        if (requireActiveContextForDcp && !string.Equals(context, activeContext, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Aspire 13.5.4 can select the DCP container runtime but has no supported setting for a separate Docker context. The selected context '{context}' is not the active Docker CLI context '{activeContext}'; activate the intended context before match preparation. No fetch, generation, checkout, or match startup was attempted.");
        }

        var engineResult = await CaptureAsync(
            capture,
            ["--context", context, "info", "--format", "{{.ID}}"],
            $"Could not read Docker Engine identity for context '{context}'. Ensure Docker Desktop is running and `docker --context {context} info` succeeds.",
            cancellationToken).ConfigureAwait(false);
        var actualEngineId = ReadSingleValue(engineResult, "Docker Engine ID", $"docker --context {context} info");

        if (requireActiveContextForDcp)
        {
            var effectiveEngineResult = await CaptureAsync(
                capture,
                ["info", "--format", "{{.ID}}"],
                "Could not read the effective Docker Engine used by DCP. Ensure the Docker CLI's inherited environment selects the approved Engine.",
                cancellationToken).ConfigureAwait(false);
            var effectiveEngineId = ReadSingleValue(effectiveEngineResult, "effective Docker Engine ID", "docker info");
            if (!string.Equals(actualEngineId, effectiveEngineId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The explicit Docker context '{context}' resolves Engine '{actualEngineId}', but DCP's inherited Docker CLI environment resolves Engine '{effectiveEngineId}'. Remove or correct Docker endpoint overrides before match preparation. No fetch, generation, checkout, or match startup was attempted.");
            }
        }

        var expectedEngineId = configuredEngineId?.Trim();
        if (!string.IsNullOrWhiteSpace(expectedEngineId) &&
            !string.Equals(expectedEngineId, actualEngineId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The configured expected Docker Engine ID does not match the Engine selected by context '{context}'. Correct Testing:IdentityControl:DockerContext or Testing:IdentityControl:ExpectedEngineId.");
        }

        return new(context, string.IsNullOrWhiteSpace(expectedEngineId) ? actualEngineId : expectedEngineId);
    }

    private static async Task<DockerStdioCommandResult> CaptureAsync(
        Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<DockerStdioCommandResult>> capture,
        IReadOnlyList<string> arguments,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        DockerStdioCommandResult result;
        try
        {
            result = await capture(arguments, CommandTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or TimeoutException or OperationCanceledException or Win32Exception)
        {
            throw new InvalidOperationException(failureMessage, exception);
        }

        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{failureMessage} Docker CLI exited with code {result.ExitCode}.");

        return result;
    }

    private static string ReadSingleValue(DockerStdioCommandResult result, string description, string command)
    {
        var value = result.StandardOutput.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\n') || value.Contains('\r'))
            throw new InvalidOperationException($"Docker CLI returned no single {description} for `{command}`.");

        return value;
    }
}
