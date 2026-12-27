using Aspire.Hosting.Testing;
using Duck.Testing.AppHost;
using Microsoft.Extensions.Configuration;

namespace Tracker.Tests;

/// <summary>開発用起動設定を配布された YAML から読み、従来の優先順と異常時の境界を検証します。</summary>
public sealed class AppHostYamlTests
{
    /// <summary>通常戦の試合時計を読み、休憩と Crane の録画を省略した旧設定でも既定値を維持することを確認します。</summary>
    [Theory]
    [InlineData(300, "HalfTimeSeconds: 0", 0, false, 30)]
    [InlineData(300, "", 2, false, 30)]
    [InlineData(45, "", 2, true, 5)]
    public async Task WindowsClockUsesYamlWithoutLauncher(int halves, string breakSetting, int expectedPause,
        bool omitCraneRecording, int expectedMaximumMinutes)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, "custom.yaml");
            var yaml = ReadEntry().Replace("HalfSeconds: 45", $"HalfSeconds: {halves}")
                .Replace("HalfTimeSeconds: 2", breakSetting);
            File.WriteAllText(file, omitCraneRecording ? yaml.Replace("CraneRecordingEnabled: false", "") : yaml);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "apphost-simulation.yaml"), Path.Combine(directory.FullName, "apphost-simulation.yaml"));
            using var configuration = new ConfigurationManager();
            configuration.AddCommandLine(["--AppHostYaml=" + file]);
            await AppHostYaml.ConfigureAsync(configuration);
            Assert.Equal((halves, expectedPause, TimeSpan.FromMinutes(expectedMaximumMinutes)),
                WindowsDevelopmentMatchInputs.ReadTiming(configuration));
            Assert.False(WindowsDevelopmentMatchInputs.ReadCraneRecordingEnabled(configuration));
        }
        finally { directory.Delete(true); }
    }

    /// <summary>指定なしと各モードで移行前の既定値と採用元が一致することを確認します。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("base")]
    [InlineData("comparison")]
    [InlineData("match")]
    public async Task DefaultsAndSourcesMatchOriginalModes(string? mode)
    {
        using var configuration = new ConfigurationManager();
        if (mode != null)
            configuration.AddCommandLine([$"--Testing:Mode={mode}"]);
        await AppHostYaml.ConfigureAsync(configuration);

        var match = mode == "match";
        var defaults = new Dictionary<string, string>
        {
            ["Testing:Mode"] = mode ?? "base",
            ["Testing:ContainerLifetime:Mode"] = "session",
            ["Testing:Simulator:Geometry"] = "2020B",
            ["Testing:Simulator:Realism"] = "None",
            ["Testing:Simulator:IbisPort"] = "12346",
            ["Testing:Simulator:IbisTeamColor"] = "yellow",
            ["Testing:Crane:Planner"] = match ? "rvo2" : "visibility_graph",
            ["Testing:Crane:TeamName"] = match ? "ibis" : "crane",
            ["Testing:Crane:TeamColor"] = "YELLOW",
            ["Testing:RuntimeHostOnWindows"] = "false",
            ["Testing:DebugHost:VisionObserverEnabled"] = "false",
            ["Testing:MatchReadinessOnly"] = "false",
            ["Testing:MatchRecording:Enabled"] = "false",
            ["Testing:WindowsMatch:HalfSeconds"] = "45",
            ["Testing:WindowsMatch:HalfTimeSeconds"] = "2",
            ["Testing:WindowsMatch:CameraCount"] = "2",
            ["Testing:WindowsMatch:VisionNoise"] = "on",
            [AppHostYaml.WindowsMatchCraneRecordingEnabledKey] = "false",
            [AppHostYaml.GoalCenterPlacementKey] = "true",
            [AppHostYaml.OfficialBallPlacementKey] = "true",
            ["RefereeDriver:Enabled"] = "false",
            ["MatchController:MaximumDuration"] = "00:05:00",
            ["MatchController:ReadinessTimeout"] = "00:02:00",
            ["MatchController:RequireInPlayProgress"] = "false"
        };
        var yaml = Assert.Single(((IConfigurationRoot)configuration).Providers.OfType<AppHostYaml>());
        foreach (var (key, expected) in defaults)
        {
            Assert.Equal(expected, configuration[key]);
            var source = key is "Testing:Crane:Planner" or "Testing:Crane:TeamName"
                ? match ? "apphost-match.yaml" : "apphost-simulation.yaml"
                : "apphost.yaml";
            Assert.Equal(source, Path.GetFileName(yaml.Origin(key).File));
        }
        Assert.Null(configuration["Testing:Compose:StandardBaseEnabled"]);
        Assert.Null(configuration["Testing:IdentityControl:DesktopBridgeEnabled"]);
    }

    /// <summary>明示したファイルを使い、既存設定、環境変数、コマンドラインの順で上書きします。</summary>
    [Fact]
    public async Task ExistingProvidersOverrideSelectedYaml()
    {
        var prefix = "DUCK_TEST_" + Guid.NewGuid().ToString("N") + "_";
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var entry = Path.Combine(directory.FullName, "custom.yaml");
            File.WriteAllText(entry, ReadEntry().Replace("12346", "12347").Replace("2020B", "Custom"));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "apphost-match.yaml"), Path.Combine(directory.FullName, "apphost-match.yaml"));
            Environment.SetEnvironmentVariable(prefix + "Testing__Mode", "comparison");
            Environment.SetEnvironmentVariable(prefix + "Testing__Simulator__IbisPort", "12349");
            Environment.SetEnvironmentVariable(prefix + "Testing__WindowsMatch__CraneRecordingEnabled", "true");
            Environment.SetEnvironmentVariable(prefix + "Testing__WindowsMatch__OfficialBallPlacement", "false");
            using var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Testing:Simulator:IbisPort"] = "12348",
                ["Testing:Crane:TeamName"] = "custom_team"
            });
            configuration.AddEnvironmentVariables(prefix);
            configuration.AddCommandLine(["--Testing:Mode=match", "--AppHostYaml=" + entry]);
            await AppHostYaml.ConfigureAsync(configuration);
            Assert.Equal("match", configuration["Testing:Mode"]);
            Assert.Equal("rvo2", configuration["Testing:Crane:Planner"]);
            Assert.Equal("custom_team", configuration["Testing:Crane:TeamName"]);
            Assert.Equal("Custom", configuration["Testing:Simulator:Geometry"]);
            Assert.Equal("12349", configuration["Testing:Simulator:IbisPort"]);
            Assert.True(WindowsDevelopmentMatchInputs.ReadCraneRecordingEnabled(configuration));
            Assert.False(WindowsDevelopmentMatchInputs.ReadOfficialBallPlacement(configuration, true));
            Assert.True(WindowsDevelopmentMatchInputs.ReadOfficialBallPlacement(configuration, false));
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "Testing__Mode", null);
            Environment.SetEnvironmentVariable(prefix + "Testing__Simulator__IbisPort", null);
            Environment.SetEnvironmentVariable(prefix + "Testing__WindowsMatch__CraneRecordingEnabled", null);
            Environment.SetEnvironmentVariable(prefix + "Testing__WindowsMatch__OfficialBallPlacement", null);
            directory.Delete(true);
        }
    }

    /// <summary>不正な型、範囲、条件、構文、上限を資源登録より前に拒否し、値を例外に含めません。</summary>
    [Theory]
    [InlineData("IbisPort: 12346", "IbisPort: \"12346\"")]
    [InlineData("HalfSeconds: 45", "HalfSeconds: 301")]
    [InlineData("HalfTimeSeconds: 2", "HalfTimeSeconds: 61")]
    [InlineData("CameraCount: 2", "CameraCount: 3")]
    [InlineData("CraneRecordingEnabled: false", "CraneRecordingEnabled: \"false\"")]
    [InlineData("GoalCenterPlacement: true", "GoalCenterPlacement: \"true\"")]
    [InlineData("OfficialBallPlacement: true", "OfficialBallPlacement: \"true\"")]
    [InlineData("Enabled: false", "Enabled: 1")]
    [InlineData("VisionNoise: \"on\"", "Other: true")]
    [InlineData("mode !=", "missing ==")]
    [InlineData("version: 1", "version: [")]
    [InlineData("version: 1", "oversize")]
    [InlineData("apphost-simulation.yaml", "missing.yaml")]
    [InlineData("IbisPort: 12346", "")]
    [InlineData("IbisPort: 12346", "IbisPort: [1]")]
    public async Task InvalidYamlFailsBeforeAppHostRegistration(string before, string after)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string entry = Path.Combine(directory.FullName, "private-marker.yaml");
            string yaml = ReadEntry().Replace("2020B", "private-marker");
            File.WriteAllText(entry, after == "oversize" ? yaml + "#" + new string('x', 1048576) : yaml.Replace(before, after));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "apphost-simulation.yaml"), Path.Combine(directory.FullName, "apphost-simulation.yaml"));
            var lockPath = Path.Combine(directory.FullName, "stack.lock");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var host = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                    ["--AppHostYaml=" + entry, "--Testing:Mode=base", "--Testing:Simulator:IbisPort=12346",
                     "--Testing:NamespaceProbe:GenerateModel=true", "--Testing:StackOwnership:LockPath=" + lockPath,
                     "--Testing:IdentityControl:DockerExecutable=should-not-run"]);
            });
            Assert.Contains("Invalid AppHost YAML", error.Message);
            Assert.DoesNotContain("private-marker", error.ToString());
            Assert.False(File.Exists(lockPath));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>通常起動では YAML と上書きの組合せをロック取得や資源登録より先に検査し、不正な値は表示しません。</summary>
    [Theory]
    [InlineData("--Testing:Mode=comparison", "supported only with Testing:Mode=base")]
    [InlineData("--Testing:Crane:Planner=rvo2", "requires the CM4 simulator profile")]
    [InlineData("--Testing:Simulator:IbisPort=private-marker", "Testing:Simulator:IbisPort")]
    [InlineData("--Testing:Crane:TeamColor=private-marker", "Testing:Crane:TeamColor")]
    public async Task InvalidEffectiveSettingsLeaveNoStartupFiles(string argument, string expected)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var entry = Path.Combine(directory.FullName, "apphost.yaml");
            var child = "apphost-simulation.yaml";
            File.WriteAllText(entry, ReadEntry().Replace("RuntimeHostOnWindows: false", "RuntimeHostOnWindows: true"));
            File.Copy(Path.Combine(AppContext.BaseDirectory, child), Path.Combine(directory.FullName, child));
            var lockPath = Path.Combine(directory.FullName, "stack.lock");
            var manifest = Path.Combine(directory.FullName, "fixture.json");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var host = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Duck_Testing_AppHost>(
                    ["--AppHostYaml=" + entry, argument, "--Testing:StackOwnership:LockPath=" + lockPath,
                     "--Testing:Crane:FixtureManifestPath=" + manifest,
                     "--Testing:IdentityControl:DockerExecutable=should-not-run"]);
            });
            Assert.Contains(expected, error.Message);
            Assert.DoesNotContain("private-marker", error.ToString());
            Assert.False(File.Exists(lockPath));
            Assert.False(File.Exists(manifest));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>以前の YAML で試走の追加項目がなくても、配置補助は有効、Crane の別録画は無効になります。</summary>
    [Fact]
    public async Task MissingWindowsMatchSettingsKeepPlacementOnAndSeparateRecordingOff()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var entry = Path.Combine(directory.FullName, "custom.yaml");
            File.WriteAllText(entry, ReadEntry().Replace("CraneRecordingEnabled: false", "")
                .Replace("GoalCenterPlacement: true", "").Replace("OfficialBallPlacement: true", ""));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "apphost-simulation.yaml"),
                Path.Combine(directory.FullName, "apphost-simulation.yaml"));
            using var configuration = new ConfigurationManager();
            configuration.AddCommandLine([$"--AppHostYaml={entry}"]);
            await AppHostYaml.ConfigureAsync(configuration);
            Assert.False(WindowsDevelopmentMatchInputs.ReadCraneRecordingEnabled(configuration));
            Assert.True(WindowsDevelopmentMatchInputs.ReadGoalCenterPlacement(configuration, true));
            Assert.False(WindowsDevelopmentMatchInputs.ReadGoalCenterPlacement(configuration, false));
            Assert.True(WindowsDevelopmentMatchInputs.ReadOfficialBallPlacement(configuration, true));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>Crane の別録画に真偽値以外を指定すると、値の内容を明かさずに拒否することを確認します。</summary>
    [Fact]
    public async Task InvalidCraneRecordingOverrideIsRejected()
    {
        using var configuration = new ConfigurationManager();
        configuration.AddCommandLine([$"--{AppHostYaml.WindowsMatchCraneRecordingEnabledKey}=private-marker"]);
        await AppHostYaml.ConfigureAsync(configuration);
        var error = Assert.Throws<InvalidOperationException>(() =>
            WindowsDevelopmentMatchInputs.ReadCraneRecordingEnabled(configuration));
        Assert.Contains(AppHostYaml.WindowsMatchCraneRecordingEnabledKey, error.Message);
        Assert.DoesNotContain("private-marker", error.ToString());
    }

    /// <summary>配置補助に真偽値以外を指定すると、値の内容を明かさずに拒否します。</summary>
    [Theory]
    [InlineData(AppHostYaml.GoalCenterPlacementKey)]
    [InlineData(AppHostYaml.OfficialBallPlacementKey)]
    public async Task PlacementSwitchRejectsNonBooleanOverride(string key)
    {
        using var configuration = new ConfigurationManager();
        configuration.AddCommandLine([$"--{key}=private-marker"]);
        await AppHostYaml.ConfigureAsync(configuration);
        var error = Assert.Throws<InvalidOperationException>(() =>
            key == AppHostYaml.GoalCenterPlacementKey
                ? WindowsDevelopmentMatchInputs.ReadGoalCenterPlacement(configuration, true)
                : WindowsDevelopmentMatchInputs.ReadOfficialBallPlacement(configuration, true));
        Assert.Contains(key, error.Message);
        Assert.DoesNotContain("private-marker", error.ToString());
    }

    private static string ReadEntry() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apphost.yaml"));
}
