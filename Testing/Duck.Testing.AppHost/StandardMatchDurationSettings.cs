using System.Globalization;

namespace Duck.Testing.AppHost;

internal sealed record StandardMatchDurationSettings(int HalfSeconds, int HalfTimeSeconds, TimeSpan MaximumDuration)
{
    internal const int DefaultHalfSeconds = 45;
    internal const int DefaultHalfTimeSeconds = 2;
    internal const int MaximumHalfSeconds = 300;
    internal const int MaximumHalfTimeSeconds = 60;
    private static readonly TimeSpan ShortMatchMaximumDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NormalMatchMaximumDuration = TimeSpan.FromMinutes(30);

    internal static StandardMatchDurationSettings FromConfiguration(Func<string, string?> get)
    {
        var halfSeconds = ReadInteger(get("Testing:Match:HalfSeconds"), DefaultHalfSeconds,
            "Testing:Match:HalfSeconds", 1, MaximumHalfSeconds);
        var halfTimeSeconds = ReadInteger(get("Testing:Match:HalfTimeSeconds"), DefaultHalfTimeSeconds,
            "Testing:Match:HalfTimeSeconds", 0, MaximumHalfTimeSeconds);
        var clockDuration = TimeSpan.FromSeconds((2L * halfSeconds) + halfTimeSeconds);
        var expectedMaximumDuration = clockDuration < ShortMatchMaximumDuration
            ? ShortMatchMaximumDuration
            : NormalMatchMaximumDuration;
        var configuredMaximumDuration = get("MatchController:MaximumDuration");
        var maximumDuration = ReadDuration(configuredMaximumDuration, expectedMaximumDuration);

        if (clockDuration >= ShortMatchMaximumDuration && maximumDuration != expectedMaximumDuration)
        {
            throw new InvalidOperationException(
                $"MatchController:MaximumDuration '{configuredMaximumDuration}' conflicts with the requested match duration ({halfSeconds}s halves, {halfTimeSeconds}s half-time); expected '{expectedMaximumDuration.ToString("c", CultureInfo.InvariantCulture)}'.");
        }

        return new(halfSeconds, halfTimeSeconds, maximumDuration);
    }

    private static int ReadInteger(string? value, int defaultValue, string setting, int minimum, int maximum)
    {
        if (value is null)
            return defaultValue;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"{setting} must be an integer from {minimum} to {maximum}.");
        return parsed;
    }

    private static TimeSpan ReadDuration(string? value, TimeSpan defaultValue)
    {
        if (value is null)
            return defaultValue;
        if (!TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed) || parsed <= TimeSpan.Zero)
            throw new InvalidOperationException("MatchController:MaximumDuration must be a positive finite duration.");
        return parsed;
    }
}
