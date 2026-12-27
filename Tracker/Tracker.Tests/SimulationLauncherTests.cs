namespace Tracker.Tests;

/// <summary>起動ランチャーの既定値、引数の組み合わせと永続スタックの停止条件を検証します。</summary>
public sealed class SimulationLauncherTests
{
    /// <summary>追加引数のない標準試合が共通形式の固定イメージ、自動審判、観測器の順に取得することを確認します。</summary>
    [Fact]
    public void PlayMatchPullsConfiguredInputsBeforeTheObservers()
    {
        var options = Launcher.Options.Parse(["--play-match"]);
        var commands = Launcher.BuildWindowsMatchPullCommands(options).ToArray();
        string[] expected =
        [
            "ghcr.io/ibis-ssl/framework-simulatorcli:c7a7f7d",
            "ghcr.io/ibis-ssl/orion-cm4-sim:5bd75c01a3bdb1aeacdf6a7e76524c623d841ba6",
            "robocupssl/ssl-game-controller:3.20.3",
            "ghcr.io/ibis-ssl/crane:match-20ea45aa78a973d7e7accabe59296f800bfa986c",
            FixedMatchDocker.FixedImages.Single(image => image.Service == "transfer-base").Reference,
            FixedMatchDocker.ActiveAutoRefReference,
        ];
        Assert.Equal(expected, commands.Take(expected.Length).Select(command => command[^1]));
        Assert.All(commands, command => Assert.Equal(new[] { "pull", "--platform", "linux/amd64" }, command[..^1]));
        Assert.Equal(3, commands.Length - expected.Length);
        Assert.Equal(commands.Skip(expected.Length).Select(command => command[^1]),
            Launcher.BuildWindowsMatchPullCommands(Launcher.Options.Parse(["--windows-match-diagnostic"])).Select(command => command[^1]));
    }

    /// <summary>標準試合の取得が共通形式と組み合わせられない Crane イメージを拒否することを確認します。</summary>
    [Fact]
    public void PlayMatchRejectsAnUnmatchedCraneImage() =>
        Assert.Throws<InvalidDataException>(() =>
            Launcher.BuildWindowsMatchPullCommands(Launcher.Options.Parse(["--play-match"]), "scenario-develop").ToArray());

    /// <summary>標準試合の廃止済みの形式指定が引数エラーになることを確認します。</summary>
    /// <param name="format">以前の形式指定に使えた値です。</param>
    [Theory]
    [InlineData("legacy")]
    [InlineData("common128")]
    public void PlayMatchRejectsRemovedFeedbackOption(string format)
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            Launcher.Options.Parse(["--play-match", "--feedback-profile", format]));
        Assert.Contains("Unknown argument '--feedback-profile'", exception.Message);
    }

    /// <summary>各半の秒数を1秒から300秒まで指定でき、Windows標準試合の起動モードが変わらないことを確認します。</summary>
    [Theory]
    [InlineData("1")]
    [InlineData("60")]
    [InlineData("148")]
    [InlineData("300")]
    public void MatchHalfSecondsAcceptsValidValues(string value)
    {
        var options = Launcher.Options.Parse(["--play-match", "--half-seconds", value]);
        Assert.Equal(int.Parse(value), options.HalfSeconds);
        Assert.True(options.PlayMatch);
        Assert.True(options.HostRuntime);
    }

    /// <summary>各半の秒数が範囲外か整数でない場合、起動引数を拒否することを確認します。</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("301")]
    [InlineData("abc")]
    public void MatchHalfSecondsRejectsInvalidValues(string value) =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds", value]));

    /// <summary>ハーフは既定45秒で、値の欠落・重複を拒否し、診断時は60秒指定を受け付けても --helper-free-compose との併用は拒否することを確認します。</summary>
    [Fact]
    public void MatchHalfSecondsDefaultsAndRejectsDuplicateOrMissingValue()
    {
        Assert.Equal(45, Launcher.Options.Parse(["--play-match"]).HalfSeconds);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--half-seconds", "45", "--half-seconds", "60"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--windows-match-diagnostic", "--helper-free-compose", "--half-seconds", "60"]));
        Assert.Equal(60, Launcher.Options.Parse(["--windows-match-diagnostic", "--half-seconds", "60"]).HalfSeconds);
    }

    /// <summary>休憩時間の範囲外、重複、値なし、対象外のモードを拒否します。</summary>
    [Theory]
    [InlineData("--play-match --half-time-seconds -1")]
    [InlineData("--play-match --half-time-seconds 61")]
    [InlineData("--play-match --half-time-seconds 0 --half-time-seconds 2")]
    [InlineData("--play-match --half-time-seconds")]
    [InlineData("--play-docker-match --half-time-seconds 2")]
    [InlineData("--half-time-seconds 2")]
    public void RejectsInvalidHalfTime(string arguments) =>
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(arguments.Split(' ')));

    /// <summary>試合モードを選ばずにハーフの秒数だけを指定すると引数エラーになることを確認します。</summary>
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

    /// <summary>Docker 試合の起動記録に自動操作、ソースと固定プロトコルのコミットを含め、ハーフの秒数は含めないことを確認します。</summary>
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

    /// <summary>Windows の標準試合と診断を起動記録のモードで区別し、どちらも自動操作とハーフ45秒を記録することを確認します。</summary>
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
        Assert.Contains("windows_match_feedback_profile=common128", normal);
        Assert.DoesNotContain(diagnostic, line => line.StartsWith("windows_match_feedback_profile=", StringComparison.Ordinal));
    }

    /// <summary>引数なしでは基本モードと手動操作を記録し、ソースやプロトコルのコミットを含めないことを確認します。</summary>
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

    /// <summary>標準試合・Docker 試合・Windows 診断のどの2つを組み合わせても、指定順を問わず拒否することを確認します。</summary>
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
