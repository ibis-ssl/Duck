namespace Tracker.Tests;

/// <summary>起動ランチャーの既定値、引数の組み合わせと永続スタックの停止条件を検証します。</summary>
public sealed class SimulationLauncherTests
{
    [Fact]
    public void WindowsMatchPenaltyModeDefaultsToStopAndAcceptsAnExplicitChoice()
    {
        Assert.Equal("stop", Launcher.Options.Parse(["--play-match"]).OnPenalty);
        Assert.Equal("stop", Launcher.Options.Parse(["--play-match", "--on-penalty", "stop"]).OnPenalty);
        Assert.Equal("continue", Launcher.Options.Parse(["--play-match", "--on-penalty", "continue"]).OnPenalty);
    }

    [Fact]
    public void WindowsMatchPenaltyModeRejectsMissingInvalidDuplicateAndOtherModes()
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--on-penalty"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--on-penalty", "invalid"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--on-penalty", "stop", "--on-penalty", "continue"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--on-penalty", "continue"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--on-penalty", "stop"]));
    }

    [Fact]
    public void PlayMatchPullsConfiguredInputsBeforeTheObservers()
    {
        var options = Launcher.Options.Parse(["--play-match"]);
        var commands = Launcher.BuildWindowsMatchPullCommands(options).ToArray();
        var expected = FixedMatchDocker.CreateConfiguredTagImages(
            FixedMatchDocker.ResolveStandardImageSettings(_ => null) with { Crane = "scenario-develop" });
        Assert.Equal(expected.Select(image => image.Reference), commands.Take(expected.Count).Select(command => command[^1]));
        Assert.All(commands, command => Assert.Equal(new[] { "pull", "--platform", "linux/amd64" }, command[..^1]));
        Assert.Equal(FixedMatchDocker.ActiveAutoRefReference, commands[expected.Count][^1]);
        Assert.Equal(4, commands.Length - expected.Count);
        Assert.Equal(commands.Skip(expected.Count + 1).Select(command => command[^1]),
            Launcher.BuildWindowsMatchPullCommands(Launcher.Options.Parse(["--windows-match-diagnostic"])).Select(command => command[^1]));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("60")]
    [InlineData("148")]
    public void MatchHalfSecondsAcceptsValidValues(string value)
    {
        var options = Launcher.Options.Parse(["--play-match", "--half-seconds", value]);
        Assert.Equal(int.Parse(value), options.HalfSeconds);
        Assert.True(options.PlayMatch);
        Assert.True(options.HostRuntime);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("149")]
    [InlineData("abc")]
    public void MatchHalfSecondsRejectsInvalidValues(string value) =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds", value]));

    [Fact]
    public void MatchHalfSecondsDefaultsAndRejectsDuplicateOrMissingValue()
    {
        Assert.Equal(45, Launcher.Options.Parse(["--play-match"]).HalfSeconds);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds", "45", "--half-seconds", "60"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--helper-free-compose", "--half-seconds", "60"]));
        Assert.Equal(60, Launcher.Options.Parse(["--windows-match-diagnostic", "--half-seconds", "60"]).HalfSeconds);
    }

    [Fact]
    public void HalfSecondsRequiresMatch() =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--half-seconds", "60"]));

    /// <summary>引数なしの既存起動契約は Windows RuntimeHost の base であることを確認します。</summary>
    [Fact]
    public void NoArgumentsKeepTheExistingBaseMode()
    {
        var options = Launcher.Options.Parse([]);

        Assert.False(options.DockerMatch);
        Assert.True(options.HostRuntime);
        Assert.False(options.PlayMatch);
        Assert.False(options.Persistent);
        Assert.False(options.StopPersistent);
    }

    /// <summary>既存の --play-match が Windows RuntimeHost の試合を選び、Docker match と診断から分離することを確認します。</summary>
    [Fact]
    public void PlayMatchSelectsTheWindowsHostMatchWithoutExtraFlags()
    {
        var options = Launcher.Options.Parse(["--play-match"]);

        Assert.True(options.PlayMatch);
        Assert.False(options.DockerMatch);
        Assert.True(options.HostRuntime);
        Assert.False(options.PrepareMissing);
        Assert.False(options.WindowsMatchDiagnostic);
    }

    /// <summary>Docker 内 RuntimeHost の標準 match は明示名でのみ選べることを確認します。</summary>
    [Fact]
    public void PlayDockerMatchSelectsTheDockerRuntimeHost()
    {
        var options = Launcher.Options.Parse(["--play-docker-match"]);

        Assert.True(options.DockerMatch);
        Assert.False(options.PlayMatch);
        Assert.False(options.HostRuntime);
        Assert.False(options.WindowsMatchDiagnostic);
        Assert.True(options.RequiresCleanCheckout);
    }

    [Fact]
    public void DockerMatchStartupRecordIncludesSourceAndFixedProtoCommitsAndAutomaticControl()
    {
        var options = Launcher.Options.Parse(["--play-docker-match"]);
        var lines = Launcher.BuildStartupModeLines(options, "session", "stack", "run",
            DateTime.Parse("2026-12-06T12:00:00Z"), "source-sha");

        Assert.Contains("testing_mode=match", lines);
        Assert.Contains("game_controller_ui=automated", lines);
        Assert.Contains("source_commit=source-sha", lines);
        Assert.Contains("proto_ssl-game-controller=9b0765fe7a07a55124f6ee957d4559348462d227", lines);
        Assert.Contains("proto_ssl-simulation-protocol=1e719a8d410cc84847ec69104da44fed13738291", lines);
        Assert.DoesNotContain(lines, line => line.StartsWith("match_half_seconds=", StringComparison.Ordinal));
    }

    [Fact]
    public void WindowsMatchStartupRecordsDistinguishNormalMatchFromDiagnostic()
    {
        var normal = Launcher.BuildStartupModeLines(Launcher.Options.Parse(["--play-match"]),
            "session", "stack", "run", DateTime.Parse("2026-12-06T12:00:00Z"), "source-sha");
        var diagnostic = Launcher.BuildStartupModeLines(Launcher.Options.Parse(["--windows-match-diagnostic"]),
            "session", "stack", "run", DateTime.Parse("2026-12-06T12:00:00Z"), "source-sha");

        Assert.Contains("testing_mode=windows-host-match", normal);
        Assert.Contains("testing_mode=windows-match-diagnostic", diagnostic);
        Assert.Contains("game_controller_ui=automated", normal);
        Assert.Contains("game_controller_ui=automated", diagnostic);
        Assert.Contains("match_half_seconds=45", normal);
        Assert.Contains("match_half_seconds=45", diagnostic);
    }

    [Fact]
    public void NoArgumentsStartupRecordKeepsBaseModeAndManualControlWithoutSourceIdentity()
    {
        var lines = Launcher.BuildStartupModeLines(Launcher.Options.Parse([]), "session", "stack", "run",
            DateTime.Parse("2026-12-06T12:00:00Z"), null);

        Assert.Contains("testing_mode=base-host-runtime", lines);
        Assert.Contains("game_controller_ui=manual", lines);
        Assert.DoesNotContain(lines, line => line.StartsWith("source_commit=", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("proto_", StringComparison.Ordinal));
    }

    /// <summary>Windows RuntimeHost の通信診断は別の明示モードとして維持することを確認します。</summary>
    [Fact]
    public void WindowsRuntimeDiagnosticRemainsSeparateFromStandardMatch()
    {
        var options = Launcher.Options.Parse(["--windows-match-diagnostic"]);

        Assert.True(options.WindowsMatchDiagnostic);
        Assert.False(options.PlayMatch);
        Assert.False(options.DockerMatch);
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

    [Theory]
    [InlineData("--play-match", "--play-docker-match")]
    [InlineData("--play-match", "--windows-match-diagnostic")]
    [InlineData("--play-docker-match", "--windows-match-diagnostic")]
    public void MatchModesRejectMutualCombination(string first, string second)
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse([first, second]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse([second, first]));
    }

    /// <summary>persistent stack の停止には stack ID が必須であることを確認します。</summary>
    [Fact]
    public void StoppingAPersistentStackRequiresAnExplicitId()
    {
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--stop-persistent"]));
    }
}
