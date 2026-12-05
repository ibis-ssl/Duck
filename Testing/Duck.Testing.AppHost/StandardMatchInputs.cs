using System.Globalization;
using System.Text;

namespace Duck.Testing.AppHost;

internal static class StandardMatchInputs
{
    internal static string PrepareGameControllerConfiguration(
        string outputDirectory,
        string sharedFixturePath,
        StandardMatchDurationSettings settings)
    {
        Directory.CreateDirectory(outputDirectory);
        var text = File.ReadAllText(sharedFixturePath);
        var lines = text.Split('\n');
        var normal = Array.FindIndex(lines, line => line.TrimEnd('\r') == "  normal:");
        var overtime = Array.FindIndex(lines, line => line.TrimEnd('\r') == "  overtime:");
        if (normal < 0 || overtime <= normal)
            throw new InvalidDataException("The shared Game Controller fixture has no normal half section.");

        var halfDuration = FindSingle(lines, normal + 1, overtime, "    half-duration:", "The normal half duration is missing or ambiguous.");
        var halfTimeDuration = FindSingle(lines, normal + 1, overtime, "    half-time-duration:", "The normal half-time duration is missing or ambiguous.");
        lines[halfDuration] = "    half-duration: " + settings.HalfSeconds.ToString(CultureInfo.InvariantCulture) + "s";
        lines[halfTimeDuration] = "    half-time-duration: " + settings.HalfTimeSeconds.ToString(CultureInfo.InvariantCulture) + "s";

        var path = Path.Combine(outputDirectory, "ssl-game-controller.yaml");
        File.WriteAllText(path, string.Join('\n', lines), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static int FindSingle(string[] lines, int start, int end, string prefix, string error)
    {
        var matches = Enumerable.Range(start, end - start)
            .Where(index => lines[index].StartsWith(prefix, StringComparison.Ordinal))
            .ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException(error);
    }
}
