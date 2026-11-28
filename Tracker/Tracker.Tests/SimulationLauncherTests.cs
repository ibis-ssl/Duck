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
        var options = Launcher.Options.Parse(["--play-match", "--half-seconds", value]);
        Assert.Equal(int.Parse(value), options.HalfSeconds);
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
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--helper-free-compose", "--half-seconds", "60"]));
    }

    [Fact]
    public void StandardMatchEntryInvokesSharedInputPreparationAndOnlyExplicitOptionGrantsFetch()
    {
        var standard = Launcher.BuildMatchPreparationArguments("/repo", Launcher.Options.Parse(["--play-match"]), allowFetch: false);
        Assert.Equal(new[] { "run", "--file", Path.Combine("/repo", "scripts", "prepare-match-inputs.cs"), "--", "--windows-match",
            "--output", Path.Combine("/repo", "Testing", "Duck.Testing.AppHost", "bin", "Debug", "net10.0") }, standard);

        var approved = Launcher.BuildMatchPreparationArguments("/repo",
            Launcher.Options.Parse(["--play-match"]), allowFetch: true);
        Assert.Equal([.. standard, "--allow-fetch"], approved);
        Assert.Empty(Launcher.BuildMatchPreparationArguments("/repo", Launcher.Options.Parse([]), allowFetch: true));
    }

    [Fact]
    public async Task CombinedMatchPlanListsProtoAssetsAndImagesBeforeARefusalStartsAnyWork()
    {
        var proto = new Launcher.ProtoPreparationReadOnlyPlan(
            [new Launcher.ProtoPreparationTarget("ssl-simulation-protocol", "fixed-commit",
                "https://github.com/RoboCup-SSL/ssl-simulation-protocol", "/repo/.git/modules/proto", "/repo/SslProto/proto")],
            []);
        var inputs = new Launcher.MatchPreparationReadOnlyPlan(
            ["CM4 Linux helper: /repo/bin/cm4-transport-control and /repo/bin/cm4-transport-control.sha256"],
            ["generate CM4 Linux helper", "builder image fixed/ref@sha256:builder", "runtime image fixed/ref@sha256:runtime"],
            ["fixed/ref@sha256:runtime"], ["fixed/ref@sha256:builder"]);
        var targets = Launcher.BuildCombinedPreparationTargets(proto, inputs);
        var displayed = new List<string>();
        Launcher.DisplayMatchPreparationPlan(proto, inputs, displayed.Add);
        var writes = 0;
        var result = await Launcher.ConfirmMatchPreparationAsync(targets, () => false, () => "no",
            displayed.Add, _ => { });
        if (result) writes++;

        Assert.False(result);
        Assert.Equal(0, writes);
        Assert.Contains(targets, target => target.Contains("fixed-commit", StringComparison.Ordinal));
        Assert.Contains(targets, target => target.Contains("builder", StringComparison.Ordinal));
        Assert.Contains(targets, target => target.Contains("runtime", StringComparison.Ordinal));
        Assert.Contains(displayed, line => line.Contains("CM4 Linux helper", StringComparison.Ordinal));
        Assert.Contains(displayed, line => line.Contains("Enter FETCH", StringComparison.Ordinal));
    }

    [Fact]
    public void HalfSecondsRequiresMatch() =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--half-seconds", "60"]));

    /// <summary>引数なしでは Windows native session が選ばれ、明示指定と同じ設定になることを確認します。</summary>
    [Fact]
    public void NoArgumentsSelectTheWindowsNativeSession()
    {
        var options = Launcher.Options.Parse([]);

        Assert.True(options.HostRuntime);
        Assert.False(options.Persistent);
        Assert.False(options.StopPersistent);
        Assert.Equal(options, Launcher.Options.Parse(["--host-runtime"]));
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
