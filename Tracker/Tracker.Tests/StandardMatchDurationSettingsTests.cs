using Duck.Testing.AppHost;

namespace Tracker.Tests;

public sealed class StandardMatchDurationSettingsTests
{
    [Fact]
    public void DefaultsToTheShortDurationAndUsesThirtyMinutesForNormalMatch()
    {
        var defaults = StandardMatchDurationSettings.FromConfiguration(_ => null);
        Assert.Equal(45, defaults.HalfSeconds);
        Assert.Equal(2, defaults.HalfTimeSeconds);
        Assert.Equal(TimeSpan.FromMinutes(5), defaults.MaximumDuration);

        var normal = StandardMatchDurationSettings.FromConfiguration(key => key switch
        {
            "Testing:Match:HalfSeconds" => "300",
            "Testing:Match:HalfTimeSeconds" => "0",
            _ => null,
        });
        Assert.Equal(300, normal.HalfSeconds);
        Assert.Equal(0, normal.HalfTimeSeconds);
        Assert.Equal(TimeSpan.FromMinutes(30), normal.MaximumDuration);
    }

    [Theory]
    [InlineData("0", "2")]
    [InlineData("301", "2")]
    [InlineData("45", "-1")]
    [InlineData("45", "61")]
    [InlineData("x", "2")]
    public void RejectsInvalidDurationInputs(string halfSeconds, string halfTimeSeconds)
    {
        Assert.Throws<InvalidOperationException>(() => StandardMatchDurationSettings.FromConfiguration(key => key switch
        {
            "Testing:Match:HalfSeconds" => halfSeconds,
            "Testing:Match:HalfTimeSeconds" => halfTimeSeconds,
            _ => null,
        }));
    }

    [Fact]
    public void RejectsAnExplicitMaximumThatConflictsWithNormalMatchDuration()
    {
        var error = Assert.Throws<InvalidOperationException>(() => StandardMatchDurationSettings.FromConfiguration(key => key switch
        {
            "Testing:Match:HalfSeconds" => "300",
            "Testing:Match:HalfTimeSeconds" => "0",
            "MatchController:MaximumDuration" => "00:05:00",
            _ => null,
        }));

        Assert.Contains("conflicts with the requested match duration", error.Message, StringComparison.Ordinal);
        Assert.Contains("00:30:00", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsMalformedOrNonPositiveMaximumDuration()
    {
        foreach (var value in new[] { "invalid", "00:00:00", "-00:01:00" })
        {
            Assert.Throws<InvalidOperationException>(() => StandardMatchDurationSettings.FromConfiguration(key =>
                key == "MatchController:MaximumDuration" ? value : null));
        }
    }

    [Fact]
    public void GeneratesRunScopedYamlWithoutChangingOtherFixtureSettings()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "match", "ssl-game-controller-match.yaml");
        var original = File.ReadAllBytes(fixture);
        var directory = Directory.CreateTempSubdirectory("duck-standard-match-");
        try
        {
            var settings = new StandardMatchDurationSettings(300, 0, TimeSpan.FromMinutes(30));
            var path = StandardMatchInputs.PrepareGameControllerConfiguration(directory.FullName, fixture, settings);
            var generated = File.ReadAllText(path);

            Assert.StartsWith(directory.FullName, path, StringComparison.Ordinal);
            Assert.Contains("half-duration: 300s", generated, StringComparison.Ordinal);
            Assert.Contains("half-time-duration: 0s", generated, StringComparison.Ordinal);
            Assert.Contains("half-duration: 30s", generated, StringComparison.Ordinal);
            Assert.Contains("half-time-duration: 2s", generated, StringComparison.Ordinal);
            Assert.Contains("prepare-timeout: 10s", generated, StringComparison.Ordinal);
            Assert.Equal(original, File.ReadAllBytes(fixture));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
