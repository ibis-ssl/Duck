using System.Diagnostics;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>開発用 AppHost の設定を、実際のコマンド入口で起動せずに検証します。</summary>
public sealed class AppHostConfigurationInspectionTests
{
    private const string Port = "Testing:Simulator:IbisPort";
    private const string Planner = "Testing:Crane:Planner";
    private const string Marker = "private-apphost-marker";

    /// <summary>配布 YAML、JSON、環境変数、起動引数の各段階で採用値と出典が一致します。</summary>
    [Theory]
    [InlineData(0, 12346, "入口 YAML apphost.yaml")]
    [InlineData(1, 13346, "JSON")]
    [InlineData(2, 22346, "環境変数")]
    [InlineData(3, 32346, "起動引数")]
    public async Task ExplainPortShowsWinningSource(int layer, int port, string origin)
    {
        using var fixture = new InspectionProcess();
        if (layer >= 1)
            fixture.Write("appsettings.json", """{"Testing":{"Simulator":{"IbisPort":13346}}}""");
        if (layer >= 2)
            fixture.Environment["Testing__Simulator__IbisPort"] = "22346";

        var args = new[] { "config", "explain", "--key", Port };
        var result = await fixture.RunAsync(layer == 3 ? [.. args, $"--{Port}=32346"] : args);

        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        Assert.Contains($"{Port} = {port}", result.Output);
        Assert.Contains($"採用元: {origin}", result.Output);
        Assert.Contains("適用順: 入口 YAML apphost.yaml", result.Output);
        if (layer == 3)
            Assert.Contains(" → JSON → 環境変数 → 起動引数", result.Output);
        Assert.DoesNotContain(Marker, result.Output);
    }

    /// <summary>モードに対応する同梱 YAML からプランナーを取得し、通常の設定と同じ上書きを行います。</summary>
    [Theory]
    [InlineData(null, "visibility_graph", "apphost-simulation.yaml")]
    [InlineData("base", "visibility_graph", "apphost-simulation.yaml")]
    [InlineData("comparison", "visibility_graph", "apphost-simulation.yaml")]
    [InlineData("match", "rvo2", "apphost-match.yaml")]
    public async Task ExplainPlannerReportsTheSelectedIncludedYaml(string? mode, string planner, string file)
    {
        using var fixture = new InspectionProcess();
        var args = new[] { "config", "explain", "--key", Planner };
        var result = await fixture.RunAsync(mode is null ? args : [.. args, "--Testing:Mode", mode]);

        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        Assert.Contains($"{Planner} = {planner}", result.Output);
        Assert.Contains($"採用元: 取り込み YAML {file}", result.Output);
    }

    /// <summary>試合用 YAML のプランナーを上書きした場合は、採用値と適用した両方の出典を示します。</summary>
    [Fact]
    public async Task ExplainPlannerReportsACommandLineOverride()
    {
        using var fixture = new InspectionProcess();
        var result = await fixture.RunAsync(
            ["config", "explain", "--key", Planner, "--Testing:Mode=match", $"--{Planner}=visibility_graph"]);

        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        Assert.Contains($"{Planner} = visibility_graph", result.Output);
        Assert.Contains("採用元: 起動引数", result.Output);
        Assert.Matches("適用順: 取り込み YAML apphost-match.yaml（順番 [0-9]+） → 起動引数", result.Output);
    }

    /// <summary>取り込んだ YAML の同じ項目を入口で上書きした場合は、両方の適用順を示します。</summary>
    [Fact]
    public async Task ExplainPortShowsBothYamlCandidatesWithoutNamingCustomFiles()
    {
        using var fixture = new InspectionProcess();
        var yamlPath = fixture.CopyYaml();
        File.AppendAllText(Path.Combine(fixture.Directory, "apphost-simulation.yaml"),
            "\n        Simulator:\n          IbisPort: 13346\n");

        var result = await fixture.RunAsync(["config", "explain", "--key", Port, $"--AppHostYaml={yamlPath}"]);

        Assert.Equal(0, result.Exit);
        Assert.Contains($"{Port} = 12346", result.Output);
        Assert.Matches("適用順: 取り込み YAML（順番 [0-9]+） → 入口 YAML（順番 [0-9]+）", result.Output);
        Assert.DoesNotContain("13346", result.Output);
        Assert.DoesNotContain(Marker, result.Output + result.Error);
        Assert.DoesNotContain(fixture.Directory, result.Output + result.Error);
    }

    /// <summary>秘密保存場所が指定されても起動前確認は秘密を作らず、既存の秘密由来の値を表示しません。</summary>
    [Fact]
    public async Task ExplainRedactsValuesFromTheUserSecretsProvider()
    {
        using var fixture = new InspectionProcess();
        var relativePath = Path.Combine("Microsoft", "UserSecrets", fixture.SecretsId, "secrets.json");
        var contents = """{"Testing":{"Simulator":{"IbisPort":13579}},"Other":"private-apphost-marker"}""";
        fixture.Write(relativePath, contents);

        var result = await fixture.RunAsync(["config", "explain", "--key", Port]);

        Assert.Equal(0, result.Exit);
        Assert.Contains($"{Port} = (非表示)", result.Output);
        Assert.Contains("採用元: その他の設定", result.Output);
        Assert.DoesNotContain("13579", result.Output + result.Error);
        Assert.DoesNotContain(Marker, result.Output + result.Error);
        Assert.Equal(contents, File.ReadAllText(Path.Combine(fixture.Directory, relativePath)));
    }

    /// <summary>YAML の型違い、範囲違い、単一ファイル上限超過は有効な上書きがあっても拒否します。</summary>
    [Theory]
    [InlineData("type")]
    [InlineData("range")]
    [InlineData("size")]
    public async Task CheckRejectsInvalidYamlBeforeStartup(string kind)
    {
        using var fixture = new InspectionProcess();
        var yamlPath = fixture.CopyYaml();
        var original = File.ReadAllText(yamlPath);
        var invalid = kind switch
        {
            "type" => original.Replace("IbisPort: 12346", "IbisPort: \"12346\"", StringComparison.Ordinal),
            "range" => original.Replace("CameraCount: 2", "CameraCount: 3", StringComparison.Ordinal),
            _ => original + "\n#" + new string('x', 1_048_576)
        };
        Assert.NotEqual(original, invalid);
        File.WriteAllText(yamlPath, invalid);

        var result = await fixture.RunAsync(["config", "check", $"--AppHostYaml={yamlPath}", $"--{Port}=32346"]);

        Assert.Equal(2, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains("AppHost: 設定を確認できません", result.Error);
        Assert.DoesNotContain(Marker, result.Error);
        Assert.DoesNotContain(fixture.Directory, result.Error);
    }

    /// <summary>確認対象の JSON に数値や名前ではなく物体や配列があると、既定値に戻さず異常とします。</summary>
    [Theory]
    [InlineData("Simulator", "IbisPort", "[12834]")]
    [InlineData("Simulator", "IbisPort", "{\"value\":12834}")]
    [InlineData("Simulator", "IbisPort", "[]")]
    [InlineData("Simulator", "IbisPort", "{}")]
    [InlineData("Simulator", "IbisPort", "null")]
    [InlineData("Crane", "Planner", "[\"rvo2\"]")]
    [InlineData("Crane", "Planner", "{\"select\":\"private-apphost-marker\"}")]
    [InlineData("Crane", "Planner", "[]")]
    [InlineData("Crane", "Planner", "{}")]
    [InlineData("Crane", "Planner", "null")]
    public async Task InspectionRejectsTheWinningNonScalarInJson(string section, string setting, string json)
    {
        using var fixture = new InspectionProcess();
        fixture.Write("appsettings.json", "{\"Testing\":{\"" + section + "\":{\"" + setting + "\":" + json + "}}}");

        // 別の項目を説明する場合にも、同じ設定検査を通します。
        var result = await fixture.RunAsync(["config", "explain", "--key", setting == "IbisPort" ? Planner : Port]);

        Assert.Equal(2, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains("AppHost: 設定を確認できません", result.Error);
        Assert.DoesNotContain(Marker, result.Error);
        Assert.DoesNotContain("12834", result.Error);
    }

    /// <summary>構造が違う下位 JSON より優先される有効な設定があれば、従来どおりそちらを使います。</summary>
    [Theory]
    [InlineData("環境別 JSON")]
    [InlineData("環境変数")]
    [InlineData("起動引数")]
    public async Task HigherScalarStillWinsOverAJsonObjectOrArray(string source)
    {
        using var fixture = new InspectionProcess();
        fixture.Write("appsettings.json", """{"Testing":{"Simulator":{"IbisPort":[12834]},"Crane":{"Planner":{"select":"rvo2"}}}}""");
        string[] args = ["config", "explain", "--key", Port];
        switch (source)
        {
            case "環境別 JSON":
                fixture.Write("appsettings.Development.json",
                    """{"Testing":{"Simulator":{"IbisPort":32346},"Crane":{"Planner":"rvo2"}}}""");
                break;
            case "環境変数":
                fixture.Environment["Testing__Simulator__IbisPort"] = "32346";
                fixture.Environment["Testing__Crane__Planner"] = "rvo2";
                break;
            default:
                args = [.. args, $"--{Port}=32346", $"--{Planner}=rvo2"];
                break;
        }

        var result = await fixture.RunAsync(args);

        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        Assert.Contains($"{Port} = 32346", result.Output);
        Assert.Contains($"採用元: {source}", result.Output);
    }

    /// <summary>採用元の子キーは、同じ設定元に単一値もある場合を含め、既定値や単一値に読み替えません。</summary>
    [Theory]
    [InlineData("JSON", true)]
    [InlineData("環境変数", false)]
    [InlineData("環境変数", true)]
    [InlineData("起動引数", false)]
    [InlineData("起動引数", true)]
    [InlineData("秘密保存場所", false)]
    public async Task WinningProviderCannotSupplyChildren(string source, bool withScalar)
    {
        using var fixture = new InspectionProcess();
        string[] args = ["config", "check"];
        switch (source)
        {
            case "JSON":
                fixture.Write("appsettings.json",
                    """{"Testing:Simulator:IbisPort":32346,"Testing:Simulator:IbisPort:0":33346}""");
                break;
            case "環境変数":
                fixture.Environment["Testing__Simulator__IbisPort__0"] = "33346";
                if (withScalar)
                    fixture.Environment["Testing__Simulator__IbisPort"] = "32346";
                break;
            case "起動引数":
                args = [.. args, $"--{Planner}:0=rvo2"];
                if (withScalar)
                    args = [.. args, $"--{Planner}=visibility_graph"];
                break;
            default:
                fixture.Write(Path.Combine("Microsoft", "UserSecrets", fixture.SecretsId, "secrets.json"),
                    """{"Testing:Simulator:IbisPort:0":"private-apphost-marker"}""");
                break;
        }

        var result = await fixture.RunAsync(args);

        Assert.Equal(2, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains("AppHost: 設定を確認できません", result.Error);
        Assert.DoesNotContain("33346", result.Error);
        Assert.DoesNotContain(Marker, result.Error);
    }

    /// <summary>より上位の単一値があれば、下位の設定元で単一値と子キーが併存していても妨げません。</summary>
    [Theory]
    [InlineData(false, "環境変数")]
    [InlineData(true, "起動引数")]
    public async Task HigherScalarWinsOverChildrenInALowerProvider(bool lowerIsEnvironment, string source)
    {
        using var fixture = new InspectionProcess();
        string[] args = ["config", "explain", "--key", Port];
        if (lowerIsEnvironment)
        {
            fixture.Environment["Testing__Simulator__IbisPort__0"] = "33346";
            fixture.Environment["Testing__Simulator__IbisPort"] = "32346";
            args = [.. args, $"--{Port}=35000"];
        }
        else
        {
            fixture.Write("appsettings.json",
                """{"Testing:Simulator:IbisPort":32346,"Testing:Simulator:IbisPort:0":33346}""");
            fixture.Environment["Testing__Simulator__IbisPort"] = "35000";
        }

        var result = await fixture.RunAsync(args);

        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        Assert.Contains($"{Port} = 35000", result.Output);
        Assert.Contains($"採用元: {source}", result.Output);
    }

    /// <summary>有効な YAML でも上書きで確認対象を無効にした場合は、値を表示せず設定確認を失敗させます。</summary>
    [Theory]
    [InlineData("--Testing:Simulator:IbisPort=0")]
    [InlineData("--Testing:Simulator:IbisPort=65536")]
    [InlineData("--Testing:Crane:Planner=private-apphost-marker")]
    public async Task CheckRejectsInvalidEffectiveSetting(string argument)
    {
        using var fixture = new InspectionProcess();
        var result = await fixture.RunAsync(["config", "check", argument]);

        Assert.Equal(2, result.Exit);
        Assert.Empty(result.Output);
        Assert.DoesNotContain(Marker, result.Error);
    }

    /// <summary>Windows RuntimeHost と比較モードの組み合わせは、通常起動と同じ制約で拒否します。</summary>
    [Fact]
    public async Task CheckRejectsAnIncompatibleWindowsProfile()
    {
        using var fixture = new InspectionProcess();
        var result = await fixture.RunAsync(["config", "check", "--Testing:RuntimeHostOnWindows=true", "--Testing:Mode=comparison"]);

        Assert.Equal(2, result.Exit);
        Assert.Empty(result.Output);
    }

    /// <summary>確認コマンドの誤配置・無効な引数では通常起動に戻らず、使い方だけを示します。</summary>
    [Theory]
    [InlineData("--Testing:Mode=base", "config", "check")]
    [InlineData("--Testing:Mode", "config", "check")]
    [InlineData("--", "config", "check")]
    [InlineData("config", "wrong")]
    [InlineData("config", "check", "--key", "private-apphost-marker")]
    [InlineData("config", "check", "--key=private-apphost-marker")]
    [InlineData("config", "check", "/KEY=private-apphost-marker")]
    [InlineData("config", "check", "KEY=private-apphost-marker")]
    [InlineData("config", "explain", "--key", Port, "--key", Planner)]
    [InlineData("config", "explain", "--key", Port, "--KEY=private-apphost-marker")]
    [InlineData("config", "explain", "--key", Port, "--Other", "/KEY=private-apphost-marker")]
    [InlineData("config", "explain", "--key", Port, "--Other", "/Testing:Simulator:IbisPort=35000")]
    [InlineData("config", "explain", "--key", Port, "--Other", "/Testing:Crane:Planner:0=rvo2")]
    [InlineData("config", "check", "--Other", "/key", "private-apphost-marker")]
    [InlineData("config", "check", "--Other", "/Testing:Mode=match")]
    [InlineData("config", "check", "--Other", "AppHostYaml=private-apphost-marker")]
    [InlineData("config", "check", "--AppHostYaml")]
    [InlineData("config", "check", "--AppHostYaml", "--Testing:Mode=base")]
    [InlineData("config", "check", "--=private-apphost-marker")]
    [InlineData("config", "check", "-AppHostYaml", "private-apphost-marker")]
    [InlineData("config", "explain", "--key", "private-apphost-marker")]
    public async Task MalformedInspectionNeverFallsBackToStartup(params string[] args)
    {
        using var fixture = new InspectionProcess();
        var result = await fixture.RunAsync(args);

        Assert.Equal(2, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains("config explain --key", result.Error);
        Assert.DoesNotContain(Marker, result.Error);
    }

    /// <summary>通常起動が受け取る設定に config が含まれていても予約コマンドと誤認しません。</summary>
    [Fact]
    public void OrdinarySettingsRemainStartupArguments()
    {
        Assert.Null(AppHostConfigurationInspection.Parse(["--Testing:Crane:TeamName", "config"]));
        Assert.Null(AppHostConfigurationInspection.Parse(["--Testing:Crane:TeamName=config"]));
        Assert.Null(AppHostConfigurationInspection.Parse(["--config", "some-config.yaml"]));
    }

    /// <summary>設定の確認は成功時も試合・ダッシュボードを起動せず、上書きの値 config も使えます。</summary>
    [Fact]
    public async Task CheckSupportsAnOrdinaryValueNamedConfig()
    {
        using var fixture = new InspectionProcess();
        var result = await fixture.RunAsync(["config", "check", "--Testing:Crane:TeamName", "config", "--Other:Key=--key", "--Other:Name", "key"]);

        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        Assert.Contains("試合は起動していません", result.Output);
    }

    /// <summary>通常のパス、明示した値、確認対象外の子設定は検査コマンドと衝突しません。</summary>
    [Fact]
    public async Task ExplicitValuesAndUnrelatedChildrenAreAllowed()
    {
        using var fixture = new InspectionProcess();
        var result = await fixture.RunAsync(["config", "explain", "--key", Port,
            "--Other:Path", "/tmp/path", "--Other:Name", "key", "--Other:Inline=--key",
            "--Other:InlineAgain=/Testing:Simulator:IbisPort=35000", "--Other:Sequence:0=value"]);

        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        Assert.Contains($"{Port} = 12346", result.Output);
    }

    /// <summary>別の設定の値として置かれていなければ、スラッシュ形式も従来どおり設定に使えます。</summary>
    [Fact]
    public async Task ASeparateSlashOverrideIsStillApplied()
    {
        using var fixture = new InspectionProcess();
        var result = await fixture.RunAsync(["config", "explain", "--key", Port, $"/{Port}=35000"]);

        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        Assert.Contains($"{Port} = 35000", result.Output);
        Assert.Contains("採用元: 起動引数", result.Output);
    }

    /// <summary>確認を取り消すと成功値を出さず、取消しを示す終了コードを返します。</summary>
    [Fact]
    public async Task CancelledInspectionDoesNotReportASuccess()
    {
        var inspection = Assert.IsType<AppHostConfigurationInspection>(AppHostConfigurationInspection.Parse(["config", "check"]));
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(130, await inspection.RunAsync(output, error, new CancellationToken(canceled: true)));
        Assert.Empty(output.ToString());
        Assert.Contains("中止", error.ToString());
    }

    private sealed class InspectionProcess : IDisposable
    {
        private readonly DirectoryInfo scratch = System.IO.Directory.CreateTempSubdirectory("duck-apphost-config-");
        private readonly string fakeDocker = AppHostApplicationModelTests.CreateFakeDockerExecutable("must-not-be-queried");
        internal string Directory => scratch.FullName;
        internal string SecretsId { get; } = "duck-apphost-config-" + Guid.NewGuid().ToString("N");
        internal Dictionary<string, string> Environment { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal void Write(string relativePath, string contents)
        {
            var path = Path.Combine(Directory, relativePath);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }

        internal string CopyYaml()
        {
            var yamlPath = Path.Combine(Directory, Marker + ".yaml");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "apphost.yaml"), yamlPath);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "apphost-simulation.yaml"),
                Path.Combine(Directory, "apphost-simulation.yaml"));
            return yamlPath;
        }

        internal async Task<(int Exit, string Output, string Error)> RunAsync(string[] args)
        {
            var start = new ProcessStartInfo(System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = Directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var name in start.Environment.Keys.Where(IsAppHostSetting).ToArray())
                start.Environment.Remove(name);
            start.Environment["APPDATA"] = Directory;
            start.Environment["HOME"] = Directory;
            start.Environment["USERPROFILE"] = Directory;
            start.Environment["DOTNET_ENVIRONMENT"] = "Development";
            start.Environment["ASPIRE_USER_SECRETS_ID"] = SecretsId;
            foreach (var (name, value) in Environment)
                start.Environment[name] = value;

            var dockerMarker = Path.Combine(Directory, "docker-called");
            var lockPath = Path.Combine(Directory, "stack.lock");
            var fixturePath = Path.Combine(Directory, "fixture.json");
            start.Environment["DUCK_TEST_FAIL_DOCKER_ON_CALL"] = dockerMarker;
            start.Environment["Testing__IdentityControl__DockerExecutable"] = fakeDocker;
            start.Environment["Testing__StackOwnership__LockPath"] = lockPath;
            start.Environment["Testing__Crane__FixtureManifestPath"] = fixturePath;
            var expectedFiles = Snapshot();
            start.ArgumentList.Add(typeof(AppHostConfigurationInspection).Assembly.Location);
            foreach (var arg in args)
                start.ArgumentList.Add(arg);

            using var process = Process.Start(start)!;
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }

            var output = await outputTask;
            var error = await errorTask;
            Assert.False(File.Exists(dockerMarker), "Docker の検査用実行ファイルが呼び出されました。");
            Assert.False(File.Exists(lockPath), "起動用のロックが作成されました。");
            Assert.False(File.Exists(fixturePath), "起動用の設定ファイルが作成されました。");
            Assert.Equal(expectedFiles, Snapshot());
            return (process.ExitCode, output, error);
        }

        private string[] Snapshot() =>
            [.. System.IO.Directory.EnumerateFileSystemEntries(Directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];

        private static bool IsAppHostSetting(string name) =>
            new[] { "ASPIRE_", "DOTNET_ENVIRONMENT", "DCP_", "AppHostYaml", "Testing", "RefereeDriver", "MatchController" }
                .Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        /// <summary>検証のために作成した設定と Docker の模擬実行ファイルを片付けます。</summary>
        public void Dispose()
        {
            scratch.Delete(recursive: true);
            System.IO.Directory.Delete(Path.GetDirectoryName(fakeDocker)!, recursive: true);
        }
    }
}
