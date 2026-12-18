using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tracker.Core;
using Tracker.DebugHost.Tracking;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>単体起動時の YAML の既定値、出典、上書き順と異常時の停止を検証します。</summary>
public sealed class RuntimeHostYamlTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("duck-yaml-");

    /// <summary>従来の値を維持し、全プロファイルがカメラ受信ごとの出力を有効にすることを確認します。</summary>
    [Fact]
    public async Task ShippedYamlPreservesLegacyValuesAndEnablesCameraUpdatesInAllProfiles()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo != null && !File.Exists(Path.Combine(repo.FullName, "Duck.slnx")))
        {
            repo = repo.Parent;
        }
        Assert.NotNull(repo);
        var baseline = new ConfigurationBuilder().AddJsonFile(
            Path.Combine(repo.FullName, "tools", "Tracker.Performance", "runtimehost-baseline.json")).Build();
        var builder = CreateBuilder([]);
        await RuntimeHostYaml.ConfigureAsync(builder, []);
        var yaml = Assert.Single(((IConfigurationRoot)builder.Configuration).Providers.OfType<RuntimeHostYaml>());
        foreach (var (key, expected) in baseline.AsEnumerable().Where(pair => pair.Value != null))
        {
            Assert.True(yaml.TryGet(key, out var actual), key);
            if (double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                Assert.Equal(number, double.Parse(actual!, CultureInfo.InvariantCulture));
            }
            else
            {
                Assert.Equal(expected, actual);
            }
            Assert.Equal("appsettings.yaml", Path.GetFileName(yaml.Origin(key).File));
        }

        foreach (var profile in new[] { "sim", "default", "fast" })
        {
            static string Resolve(IConfiguration config, string name)
            {
                var options = config.GetSection("Tracker").Get<RuntimeTrackerOptions>()!;
                return JsonSerializer.Serialize(RuntimeTrackerConfigurationResolver.Resolve(
                    new RuntimeTrackerOptions
                    {
                        ActiveProfileName = name, Profiles = options.Profiles, SourceName = options.SourceName,
                        Uuid = options.Uuid, Enabled = options.Enabled, PublishUdp = options.PublishUdp
                    }));
            }
            Assert.Equal(Resolve(baseline, profile), Resolve(builder.Configuration, profile));
            var key = $"Tracker:Profiles:{profile}:Engine:PublishOnCameraArrival";
            Assert.True(builder.Configuration.GetValue<bool>(key));
        }
    }

    /// <summary>両ホストともカスタム設定での省略時は先行出力し、明示的に無効化できる。</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("false", false)]
    public void CameraUpdatesRespectProfileOverrideInBothHosts(string? value, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ActiveProfileName"] = "custom";
        config["Profiles:custom:Engine:ReorderWindowNs"] = "10000000";
        if (value != null)
        {
            config["Profiles:custom:Engine:PublishOnCameraArrival"] = value;
        }
        var runtime = RuntimeTrackerConfigurationResolver.Resolve(config.Get<RuntimeTrackerOptions>()!);
        var debug = TrackerConfigurationResolver.Resolve(config.Get<TrackerOptions>()!);
        Assert.Equal(expected, runtime.EngineSettings.PublishOnCameraArrival);
        Assert.Equal(expected, debug.EngineSettings.PublishOnCameraArrival);
    }

    /// <summary>条件付きの子、親、互換 JSON、CLI を重ね、最終値を決めた提供元を検証します。</summary>
    [Fact]
    public async Task LaterOverridesWinWithoutLosingYamlOrigin()
    {
        Write("child.yaml", """
            version: 1
            instances:
              - name: tracker
                kind: duck.runtime
                settings:
                  VisionReceiver: { Port: 19200, Enabled: false }
            """);
        Write("entry.yaml", """
            version: 1
            parameters:
              useChild: { type: bool, default: true }
            includes:
              - file: child.yaml
                when: 'useChild'
            instances:
              - name: tracker
                kind: duck.runtime
                settings:
                  VisionReceiver: { Port: 19201 }
                  Tracker: { ActiveProfileName: default }
            """);
        Write("appsettings.json", """{"VisionReceiver":{"Port":19202}}""");
        string[] args = ["--RuntimeYaml=entry.yaml", "--profile=default"];
        var builder = CreateBuilder(args);
        await RuntimeHostYaml.ConfigureAsync(builder, args);
        var config = (IConfigurationRoot)builder.Configuration;
        var yaml = Assert.Single(config.Providers.OfType<RuntimeHostYaml>());
        Assert.Equal("child.yaml", Path.GetFileName(yaml.Origin("VisionReceiver:Enabled").File));
        Assert.Equal("entry.yaml", Path.GetFileName(yaml.Origin("VisionReceiver:Port").File));
        Assert.True(yaml.TryGet("VisionReceiver:Port", out var port));
        Assert.Equal("19201", port);
        Assert.Equal("19202", config["VisionReceiver:Port"]);
        Assert.IsAssignableFrom<JsonConfigurationProvider>(config.Providers.Last(p => p.TryGet("VisionReceiver:Port", out _)));
        Assert.IsType<CommandLineConfigurationProvider>(config.Providers.Last(p => p.TryGet("Tracker:ActiveProfileName", out _)));
    }

    /// <summary>AppHost の match 用環境変数が既定設定と環境別 JSON に優先し、CLI が最後に採用されることを確認します。</summary>
    [Fact]
    public async Task MatchEnvironmentPreservesProfileAndOverrides()
    {
        Write("appsettings.json", """{"VisionReceiver":{"Port":19000}}""");
        Write("appsettings.Testing.json", """{"VisionReceiver":{"Port":19001},"Tracker":{"ActiveProfileName":"fast"}}""");
        var prefix = $"DUCK_TEST_{Guid.NewGuid():N}_";
        var variables = new Dictionary<string, string>
        {
            ["Tracker__ActiveProfileName"] = "sim",
            ["Tracker__PublishUdp"] = "false",
            ["Tracker__Receive__Enabled"] = "true",
            ["Tracker__Receive__Port"] = "11010",
            ["VisionReceiver__Port"] = "10020",
        };

        try
        {
            foreach (var (name, value) in variables)
            {
                Environment.SetEnvironmentVariable(prefix + name, value);
            }

            string[] args = ["--VisionReceiver:Port=19002"];
            var builder = CreateBuilder(args);
            builder.Configuration.AddEnvironmentVariables(prefix);
            await RuntimeHostYaml.ConfigureAsync(builder, args);
            var config = (IConfigurationRoot)builder.Configuration;
            var tracker = RuntimeTrackerConfigurationResolver.Resolve(config.GetSection("Tracker").Get<RuntimeTrackerOptions>()!);
            Assert.Equal("sim", tracker.EngineSettings.ProfileName);
            Assert.Equal(10_000_000, tracker.EngineSettings.ReorderWindowNs);
            Assert.Equal(11010, tracker.PublisherOptions.Port);
            Assert.False(tracker.PublisherOptions.PublishUdp);
            var receive = config.GetSection("Tracker:Receive").Get<RuntimeTrackerReceiveOptions>()!;
            Assert.True(receive.Enabled);
            Assert.Equal(11010, receive.Port);
            Assert.Equal("19002", config["VisionReceiver:Port"]);
            Assert.IsType<Microsoft.Extensions.Configuration.EnvironmentVariables.EnvironmentVariablesConfigurationProvider>(
                config.Providers.Last(provider => provider.TryGet("Tracker:ActiveProfileName", out _)));
        }
        finally
        {
            foreach (var name in variables.Keys)
            {
                Environment.SetEnvironmentVariable(prefix + name, null);
            }
        }
    }

    /// <summary>環境別 JSON と標準 JSON を再読込しても、明示した値以外の YAML 設定を維持します。</summary>
    [Fact]
    public async Task JsonOverlayCanReloadOverYaml()
    {
        Write("appsettings.json", """{"Tracker":{"ActiveProfileName":"default"}}""");
        Write("appsettings.Testing.json", """{"Tracker":{"ActiveProfileName":"fast"}}""");
        var builder = CreateBuilder([]);
        await RuntimeHostYaml.ConfigureAsync(builder, []);
        var config = (IConfigurationRoot)builder.Configuration;
        Assert.Equal("fast", config["Tracker:ActiveProfileName"]);
        Assert.True(config.Providers.OfType<JsonConfigurationProvider>()
            .Single(p => p.Source.Path == "appsettings.Testing.json").Source.ReloadOnChange);
        Write("appsettings.Testing.json", "{}");
        config.Reload();
        Assert.Equal("default", config["Tracker:ActiveProfileName"]);
        Assert.Equal("11010", config["Tracker:Profiles:sim:Publish:Port"]);
    }

    /// <summary>壊れた文書、型違い、条件評価失敗、累積上限超過ではホストを構築せず停止します。</summary>
    [Theory]
    [InlineData("secret: [")]
    [InlineData("instances: [{ name: tracker, kind: duck.runtime, settings: { VisionReceiver: { Port: '10020' } } }]")]
    [InlineData("includes: [{ file: child.yaml, when: 'secret' }]")]
    [InlineData("many")]
    public async Task InvalidInputsDoNotStart(string body)
    {
        if (body == "many")
        {
            Write("child.yaml", "version: 1\ninstances: [{name: tracker, kind: duck.runtime, settings: {Tracker: {Enabled: true}}}]");
            body = "includes:\n" + string.Concat(Enumerable.Repeat("  - file: child.yaml\n", 256));
        }
        Write("appsettings.yaml", "version: 1\n" + body);
        var builder = CreateBuilder([]);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => RuntimeHostYaml.ConfigureAsync(builder, []));
        Assert.DoesNotContain("secret", error.Message);
        if (body.StartsWith("includes:\n", StringComparison.Ordinal))
        {
            Assert.Equal("FileCountExceeded", error.Message);
        }
        Assert.DoesNotContain(((IConfigurationRoot)builder.Configuration).Providers, p => p is RuntimeHostYaml);
    }

    /// <summary>観測領域に欠落、余分な座標、型違い、非有限値、逆転があれば起動の前に拒否する。</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{ MaxXMm: 1, MinYMm: 0, MaxYMm: 1 }")]
    [InlineData("{ MinXMm: 0, MaxXMm: 1, MinYMm: 0, MaxYMm: 1, Height: 1 }")]
    [InlineData("{ MinXMm: '0', MaxXMm: 1, MinYMm: 0, MaxYMm: 1 }")]
    [InlineData("{ MinXMm: 1, MaxXMm: 1, MinYMm: 0, MaxYMm: 1 }")]
    [InlineData("{ MinXMm: 0, MaxXMm: 1, MinYMm: 2, MaxYMm: 1 }")]
    [InlineData("{ MinXMm: 0, MaxXMm: 1, MinYMm: 0, MaxYMm: 1 }", "NaN")]
    public async Task InvalidObservationRegionStopsStartup(string region, string? maxX = null)
    {
        Write("appsettings.yaml", $$"""
            version: 1
            instances:
              - name: tracker
                kind: duck.runtime
                settings:
                  Tracker:
                    ObservationRegion: {{region}}
            """);
        var builder = CreateBuilder(maxX is null ? [] : [$"--Tracker:ObservationRegion:MaxXMm={maxX}"]);
        var error = await Record.ExceptionAsync(() => RuntimeHostYaml.ConfigureAsync(builder, []));
        Assert.True(error is InvalidDataException or ArgumentException, error?.ToString());
    }

    /// <summary>JSON で全域に戻した後に一辺だけを指定しても、消した矩形の他の三辺は使わない。</summary>
    [Fact]
    public async Task PartialOverrideAfterNullCannotReviveOldBounds()
    {
        Write("appsettings.yaml", """
            version: 1
            instances:
              - name: tracker
                kind: duck.runtime
                settings:
                  Tracker:
                    ObservationRegion: { MinXMm: 0, MaxXMm: 1, MinYMm: 0, MaxYMm: 1 }
            """);
        Write("appsettings.json", """{"Tracker":{"ObservationRegion":null}}""");
        var args = new[] { "--Tracker:ObservationRegion:MaxXMm=2" };
        await Assert.ThrowsAsync<InvalidDataException>(() => RuntimeHostYaml.ConfigureAsync(CreateBuilder(args), args));
    }

    /// <summary>互換 JSON の空や型違いの領域を全域とみなさず、実際の起動で受信・録画前に拒否します。</summary>
    [Theory]
    [InlineData("""{"Tracker":{"ObservationRegion":{}}}""", true)]
    [InlineData("""{"Tracker":{"ObservationRegion":{}}}""", false)]
    [InlineData("""{"Tracker":{"ObservationRegion":[]}}""", true)]
    [InlineData("""{"Tracker":{"ObservationRegion":[1,2,3,4]}}""", true)]
    [InlineData("""{"Tracker":{"ObservationRegion":"secretprobe_region"}}""", true)]
    [InlineData("""{"Tracker":{"ObservationRegion":{"MinXMm":{}}}}""", true)]
    [InlineData("""{"Tracker":{"ObservationRegion":{"MinXMm":[]}}}""", true)]
    [InlineData("""{"Tracker":{"ObservationRegion":{}}}""", true, true)]
    [InlineData("""{"tracker:observationregion":{}}""", true)]
    public async Task InvalidObservationRegionJsonStopsBeforeStartingServices(
        string json, bool hasYamlRegion, bool inEnvironmentFile = false)
    {
        WriteRegionYaml(hasYamlRegion);
        Write(inEnvironmentFile ? "appsettings.Testing.json" : "appsettings.json", json);
        await AssertStopsBeforeStartingServices("secretprobe_region");
    }

    /// <summary>JSON で四辺の一部を上書き、省略、または明示 null で全域へ戻せることを確認します。</summary>
    [Theory]
    [InlineData("{}", 1.0)]
    [InlineData("{}", null, false)]
    [InlineData("""{"Tracker":{}}""", 1.0)]
    [InlineData("""{"Tracker":{"ObservationRegion":null}}""", null)]
    [InlineData("""{/* 領域の一部だけ変更 */"tracker":{"observationregion":{"MaxXMm":2.5,}},}""", 2.5)]
    [InlineData("""{"tracker:observationregion:MaxXMm":2.5}""", 2.5)]
    public async Task ValidObservationRegionJsonKeepsOverrideOrder(string json, double? maxX, bool hasYamlRegion = true)
    {
        WriteRegionYaml(hasYamlRegion);
        Write("appsettings.Testing.json", json);
        var builder = CreateBuilder([]);
        await RuntimeHostYaml.ConfigureAsync(builder, []);
        builder.Services.AddRuntimeHost(builder.Configuration);
        using var host = builder.Build();
        var region = host.Services.GetRequiredService<TrackerRuntimeResolvedOptions>().EngineSettings.ObservationRegion;
        Assert.Equal(maxX is { } value ? new TrackerObservationRegion(0, value, 0, 1) : null, region);
    }

    private void WriteRegionYaml(bool hasRegion)
    {
        var yaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.yaml"));
        if (hasRegion)
        {
            const string tracker = "      Tracker:";
            Assert.Contains(tracker, yaml);
            yaml = yaml.Replace(tracker,
                tracker + "\n        ObservationRegion: { MinXMm: 0, MaxXMm: 1, MinYMm: 0, MaxYMm: 1 }",
                StringComparison.Ordinal);
        }
        Write("appsettings.yaml", yaml);
    }

    /// <summary>実際の起動で YAML・JSON・CLI のログレベルが不正なら、値を漏らさず受信・録画の開始前に終了します。</summary>
    [Theory]
    [InlineData("yaml")]
    [InlineData("json")]
    [InlineData("cli")]
    public async Task InvalidLoggingLevelStopsBeforeStartingServices(string source)
    {
        const string marker = "secretprobe_yaml";
        var yaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.yaml"));
        if (source == "yaml")
        {
            yaml = yaml.Replace("Default: \"Warning\"", $"Default: \"{marker}\"", StringComparison.Ordinal);
            Assert.Contains(marker, yaml);
        }
        Write("appsettings.yaml", yaml);
        if (source == "json")
        {
            Write("appsettings.json", """{"Logging":{"LogLevel":{"Default":"secretprobe_yaml"}}}""");
        }
        await AssertStopsBeforeStartingServices(marker, source == "cli" ? "--Logging:LogLevel:Default=" + marker : null);
    }

    private async Task AssertStopsBeforeStartingServices(string privateValue, string? cli = null)
    {
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = root.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                // テスト出力では Hosting が共有フレームワークにあるため、テストの依存関係で実行します。
                "exec",
                "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "Tracker.Tests.runtimeconfig.json"),
                "--depsfile", Path.Combine(AppContext.BaseDirectory, "Tracker.Tests.deps.json"),
                typeof(RuntimeHostCommandLine).Assembly.Location,
                "--Tracker:PublishUdp=false",
                "--VisionReceiver:ListenAddress=127.0.0.1",
                "--VisionReceiver:MulticastAddress=127.0.0.1",
                "--Logging:LogLevel:Tracker.RuntimeHost=Information",
                "--Tracker:Diagnostics:DirectoryPath=diagnostics",
                "--RuntimeHost:MatchRecording:DirectoryPath=recordings"
            }
        };
        start.Environment["DOTNET_ENVIRONMENT"] = "Testing";
        if (cli is not null)
        {
            start.ArgumentList.Add(cli);
        }

        using var child = System.Diagnostics.Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await child.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
        Assert.DoesNotContain(privateValue, await output);
        Assert.DoesNotContain(privateValue, await error);
        Assert.Contains("RuntimeHost:", await error);
        Assert.Equal(2, child.ExitCode);
        Assert.DoesNotContain("receiving SSL-Vision", await output);
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "diagnostics")));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "recordings")));
    }

    private HostApplicationBuilder CreateBuilder(string[] args) => Host.CreateApplicationBuilder(
        new HostApplicationBuilderSettings { ContentRootPath = root.FullName, EnvironmentName = "Testing", Args = args });

    private void Write(string name, string data) => File.WriteAllText(Path.Combine(root.FullName, name), data);

    /// <summary>このテストが作成した一時設定のみを削除します。</summary>
    public void Dispose() => root.Delete(recursive: true);
}
