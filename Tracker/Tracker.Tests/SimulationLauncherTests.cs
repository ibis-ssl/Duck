namespace Tracker.Tests;

/// <summary>起動ランチャーの既定値、引数の組み合わせと永続スタックの停止条件を検証します。</summary>
public sealed class SimulationLauncherTests
{
    [Theory]
    [InlineData("1")]
    [InlineData("60")]
    [InlineData("148")]
    public void MatchHalfSecondsAcceptsValidValues(string value)
    {
        var options = Launcher.Options.Parse(["--windows-match-diagnostic", "--half-seconds", value]);
        Assert.Equal(int.Parse(value), options.HalfSeconds);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("149")]
    [InlineData("abc")]
    public void MatchHalfSecondsRejectsInvalidValues(string value) =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--half-seconds", value]));

    [Fact]
    public void MatchHalfSecondsDefaultsAndRejectsDuplicateOrMissingValue()
    {
        Assert.Equal(45, Launcher.Options.Parse(["--windows-match-diagnostic"]).HalfSeconds);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--half-seconds"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--half-seconds", "45", "--half-seconds", "60"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--helper-free-compose", "--half-seconds", "60"]));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("300")]
    public void StandardMatchHalfSecondsAcceptsItsInclusiveBoundaries(string value)
    {
        var options = Launcher.Options.Parse(["--play-match", "--half-seconds", value]);
        Assert.Equal(int.Parse(value), options.HalfSeconds);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("301")]
    [InlineData("abc")]
    public void StandardMatchHalfSecondsRejectsInvalidValues(string value) =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds", value]));

    [Theory]
    [InlineData("0")]
    [InlineData("60")]
    public void StandardMatchHalfTimeAcceptsItsInclusiveBoundaries(string value)
    {
        var options = Launcher.Options.Parse(["--play-match", "--half-time-seconds", value]);
        Assert.Equal(int.Parse(value), options.HalfTimeSeconds);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("61")]
    [InlineData("abc")]
    public void StandardMatchHalfTimeRejectsInvalidValues(string value) =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-time-seconds", value]));

    [Fact]
    public void StandardMatchUsesNormalDurationDefaultsAndShortDefaultWhenSelected()
    {
        var normal = Launcher.Options.Parse(["--play-match"]);
        Assert.Equal(300, normal.HalfSeconds);
        Assert.Equal(0, normal.HalfTimeSeconds);
        Assert.Equal("00:30:00", normal.MatchMaximumDuration);

        var shortMatch = Launcher.Options.Parse(["--play-match", "--half-seconds", "45", "--half-time-seconds", "2"]);
        Assert.Equal("00:05:00", shortMatch.MatchMaximumDuration);

        var settings = new Dictionary<string, string?>();
        Launcher.ApplyMatchSettings(settings, normal);
        Assert.Equal("300", settings["Testing__Match__HalfSeconds"]);
        Assert.Equal("0", settings["Testing__Match__HalfTimeSeconds"]);
        Assert.Equal("00:30:00", settings["MatchController__MaximumDuration"]);

        var shortSettings = new Dictionary<string, string?>();
        Launcher.ApplyMatchSettings(shortSettings, shortMatch);
        Assert.Equal("45", shortSettings["Testing__Match__HalfSeconds"]);
        Assert.Equal("2", shortSettings["Testing__Match__HalfTimeSeconds"]);
        Assert.Equal("00:05:00", shortSettings["MatchController__MaximumDuration"]);
    }

    [Fact]
    public void DiagnosticMatchKeepsItsLegacyDurationDefaultsAndBounds()
    {
        var diagnostic = Launcher.Options.Parse(["--windows-match-diagnostic"]);
        Assert.Equal(45, diagnostic.HalfSeconds);
        Assert.Equal("00:05:00", diagnostic.MatchMaximumDuration);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--half-seconds", "149"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--half-time-seconds", "0"]));
    }

    [Fact]
    public void HalfSecondsAndHalfTimeRequireAnExplicitMatchMode()
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--half-seconds", "60"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--half-time-seconds", "0"]));
    }

    [Fact]
    public void HalfSecondsRequiresMatch() =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--half-seconds", "60"]));

    /// <summary>引数なしの既存起動契約は Windows RuntimeHost の base であることを確認します。</summary>
    [Fact]
    public void NoArgumentsKeepTheExistingBaseMode()
    {
        var options = Launcher.Options.Parse([]);

        Assert.False(options.StandardMatch);
        Assert.True(options.HostRuntime);
        Assert.False(options.PlayMatch);
        Assert.False(options.Persistent);
        Assert.False(options.StopPersistent);
    }

    /// <summary>既存の --play-match が補助指定なしで標準 match を選び、診断と分離することを確認します。</summary>
    [Fact]
    public void PlayMatchSelectsTheStandardMatchWithoutExtraFlags()
    {
        var options = Launcher.Options.Parse(["--play-match"]);

        Assert.True(options.PlayMatch);
        Assert.True(options.StandardMatch);
        Assert.False(options.HostRuntime);
        Assert.False(options.PrepareMissing);
    }

    /// <summary>Windows RuntimeHost の通信診断は別の明示モードとして維持することを確認します。</summary>
    [Fact]
    public void WindowsRuntimeDiagnosticRemainsSeparateFromStandardMatch()
    {
        var options = Launcher.Options.Parse(["--windows-match-diagnostic"]);

        Assert.True(options.WindowsMatchDiagnostic);
        Assert.False(options.PlayMatch);
        Assert.False(options.StandardMatch);
        Assert.True(options.HostRuntime);
    }

    /// <summary>helper-free Compose 指定が Docker session を選び、native／persistent mode を有効にしないことを確認します。</summary>
    [Fact]
    public void HelperFreeComposeSelectsTheDockerSession()
    {
        var options = Launcher.Options.Parse(["--helper-free-compose"]);

        Assert.False(options.HostRuntime);
        Assert.False(options.Persistent);
        Assert.False(options.StopPersistent);
    }

    /// <summary>persistent stack が Docker mode を選び、生成時の既定 ID で停止できることを確認します。</summary>
    [Fact]
    public void PersistentStackUsesDockerAndCanBeStoppedUsingItsDefaultId()
    {
        var setup = Launcher.Options.Parse(["--persistent"]);
        var teardown = Launcher.Options.Parse(["--stop-persistent", "--stack-id", setup.StackId]);

        Assert.True(setup.Persistent);
        Assert.False(setup.HostRuntime);
        Assert.True(teardown.StopPersistent);
        Assert.False(teardown.HostRuntime);
        Assert.Equal(setup.StackId, teardown.StackId);
    }

    /// <summary>Windows native mode と両立しない Compose／persistent／stop 指定を拒否することを確認します。</summary>
    /// <param name="option">Windows の RuntimeHost と組み合わせられない起動オプションです。</param>
    [Theory]
    [InlineData("--persistent")]
    [InlineData("--helper-free-compose")]
    [InlineData("--stop-persistent")]
    public void ExplicitWindowsNativeModeRejectsConflictingOptions(string option)
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--host-runtime", option]));
    }

    /// <summary>persistent stack の停止には stack ID が必須であることを確認します。</summary>
    [Fact]
    public void StoppingAPersistentStackRequiresAnExplicitId()
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--stop-persistent"]));
    }
}
