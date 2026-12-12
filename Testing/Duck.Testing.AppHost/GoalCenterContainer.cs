using System.Text.Json;

namespace Duck.Testing.AppHost;

/// <summary>Identifies a single goal dispatch even if Docker creates it without starting it.</summary>
internal sealed record GoalCenterContainer(string StackId, string RunId, Guid Attempt)
{
    internal string Name => $"duck-goal-{Attempt:N}";
    private KeyValuePair<string, string>[] Labels =>
    [
        new(DockerContainerSpec.OwnerLabel, DockerContainerSpec.OwnerValue),
        new(DockerContainerSpec.StackLabel, StackId),
        new(DockerContainerSpec.RunLabel, RunId),
        new(DockerContainerSpec.ResourceLabel, "goal-center-dispatch"),
        new("duck.aspire.goal-attempt", Attempt.ToString("N")),
    ];

    internal string[] CreateOptions() =>
        ["--name", Name, .. Labels.SelectMany(label => new[] { "--label", $"{label.Key}={label.Value}" })];

    internal async Task CleanupAsync(ComposeSimulationStack stack, IComposeCommandRunner runner, CancellationToken token)
    {
        if (stack.WindowsMatchEngineId is null || StackId != stack.StackId || RunId != stack.RunId)
            throw new InvalidOperationException("Goal dispatch cleanup requires the verified Windows match Engine and run.");
        await stack.VerifyWindowsMatchEngineAsync(runner, token);
        Task<string> Run(params string[] args) => WindowsDevelopmentMatchInputs.RunDockerAsync(stack, runner, args, token);
        var listed = await Run("ps", "-aq", "--no-trunc", "--filter", $"name=^/{Name}$",
            "--filter", $"label=duck.aspire.goal-attempt={Attempt:N}");
        if (string.IsNullOrWhiteSpace(listed))
            return;
        if (listed.Length != 64 || !listed.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Docker returned an invalid goal dispatch container identity.");

        using var doc = JsonDocument.Parse(await Run("inspect", "--type", "container", "--format", "{{json .}}", listed));
        var root = doc.RootElement;
        if (root.GetProperty("Id").GetString() != listed ||
            root.GetProperty("Name").GetString() != "/" + Name ||
            Labels.Any(label => !root.GetProperty("Config").GetProperty("Labels")
                .TryGetProperty(label.Key, out var value) || value.GetString() != label.Value))
            throw new InvalidOperationException("Goal dispatch container ownership did not match.");
        await stack.VerifyWindowsMatchEngineAsync(runner, token);
        await Run("rm", "-f", listed);
    }
}
