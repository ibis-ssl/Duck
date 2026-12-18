using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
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
        var (exitCode, output, error) = await RunHostAsync(
            ["--Logging:LogLevel:Tracker.RuntimeHost=Information"], finalArgument: cli);
        Assert.DoesNotContain(privateValue, output);
        Assert.DoesNotContain(privateValue, error);
        Assert.Contains("RuntimeHost:", error);
        Assert.Equal(2, exitCode);
        AssertDoesNotStart(output);
    }

    /// <summary>実行ファイルで各上書きの採用値と順番を確かめ、入力パスと候補値が出ないことを確認します。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task ExplainPortShowsEffectiveSourceAndOrder(int highestLayer)
    {
        const string marker = "config-inspection-secret";
        Write(marker + "-child.yaml", """
            version: 1
            parameters:
              port: { type: int, default: 19200 }
            instances:
              - name: tracker
                kind: duck.runtime
                settings:
                  VisionReceiver: { Port: { parameter: port } }
            """);
        var entry = """
            version: 1
            includes: [{ file: config-inspection-secret-child.yaml }]
            instances:
              - name: tracker
                kind: duck.runtime
                settings:
                  Tracker: { SourceName: config-inspection-secret }
            """;
        if (highestLayer >= 1)
        {
            entry += "\n      VisionReceiver: { Port: 19201 }";
        }
        Write(marker + "-entry.yaml", entry);
        if (highestLayer >= 2)
        {
            Write("appsettings.json", """{"VisionReceiver":{"Port":19202}}""");
        }
        if (highestLayer >= 3)
        {
            Write("appsettings.Testing.json", """{"VisionReceiver":{"Port":19203}}""");
        }

        var args = new List<string> { "config", "explain", "--key", "VisionReceiver:Port",
            "--RuntimeYaml=" + Path.Combine(root.FullName, marker + "-entry.yaml") };
        if (highestLayer == 5)
        {
            args.Add("--VisionReceiver:Port=19205");
        }
        var (exitCode, output, error) = await RunHostAsync(args, highestLayer >= 4 ? "19204" : null);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.DoesNotContain(marker, output);
        Assert.DoesNotContain(root.FullName, output);
        string[] layers = ["取り込み YAML", "入口 YAML", "JSON", "環境別 JSON", "環境変数", "起動引数"];
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal($"VisionReceiver:Port = {19200 + highestLayer}", lines[0]);
        Assert.StartsWith($"採用元: {layers[highestLayer]}", lines[1]);
        Assert.Equal($"適用順: {string.Join(" → ", layers.Take(highestLayer + 1))}",
            Regex.Replace(lines[2], "（順番 [0-9]+）", ""));
        var orders = Regex.Matches(lines[2], "（順番 ([0-9]+)）")
            .Select(entry => int.Parse(entry.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(highestLayer == 0 ? 1 : 2, orders.Length);
        Assert.True(orders.Length == 1 || orders[0] < orders[1]);
        AssertDoesNotStart(output);
    }

    /// <summary>JSON の受信ポートが単一の数値でなければ、既定値で成功した扱いにしません。</summary>
    [Theory]
    [InlineData("[11456]")]
    [InlineData("""{"nested":"private-marker"}""")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task InspectionRejectsNonScalarJsonPort(string json)
    {
        Write("appsettings.json", """{"VisionReceiver":{"Port":""" + json + "}}");
        var (exitCode, output, error) = await RunHostAsync(["config", "explain", "--key", "VisionReceiver:Port"]);
        Assert.Equal((2, ""), (exitCode, output));
        Assert.Contains("設定を読み込めません", error);
        Assert.DoesNotContain("private-marker", error);
        AssertDoesNotStart(output);
    }

    /// <summary>環境変数や引数で受信ポートに子項目があると、同じ設定元に数値があっても拒否します。</summary>
    [Theory]
    [InlineData("15000", null)]
    [InlineData("15000", "15001")]
    [InlineData(null, null, "--VisionReceiver:Port:0=15000")]
    [InlineData(null, null, "--VisionReceiver:Port=15001", "--VisionReceiver:Port:0=15000")]
    public async Task CheckRejectsPortChildren(string? child, string? port, params string[] overrides)
    {
        var (exitCode, output, error) = await RunHostAsync(["config", "check", .. overrides], port, visionPortChild: child);
        Assert.Equal((2, ""), (exitCode, output));
        Assert.Contains("設定を読み込めません", error);
        AssertDoesNotStart(output);
    }

    /// <summary>下位の設定に受信ポートの子項目があっても、上位の数値を採用できます。</summary>
    [Theory]
    [InlineData("環境変数", "15002", null)]
    [InlineData("起動引数", null, "15000", "--VisionReceiver:Port=15002")]
    public async Task ExplainPortUsesHigherScalarOverLowerChildren(string source, string? port, string? child, params string[] overrides)
    {
        Write("appsettings.json", """{"VisionReceiver":{"Port":[11456]}}""");
        var (exitCode, output, error) = await RunHostAsync(
            ["config", "explain", "--key", "VisionReceiver:Port", .. overrides], port, visionPortChild: child);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Contains("VisionReceiver:Port = 15002", output);
        Assert.Contains($"採用元: {source}", output);
        Assert.DoesNotContain("11456", output);
        AssertDoesNotStart(output);
    }

    /// <summary>ポート指定がない場合、YAML や上書きの値ではなくコード既定値と表示します。</summary>
    [Fact]
    public async Task ExplainPortDistinguishesCodeDefault()
    {
        Write("appsettings.yaml", "version: 1\ninstances: [{ name: tracker, kind: duck.runtime, settings: { Tracker: { Enabled: true } } }]");
        var (exitCode, output, error) = await RunHostAsync(["config", "explain", "--key", "VisionReceiver:Port"]);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Contains("VisionReceiver:Port = 10006", output);
        Assert.Contains("採用元: コード既定値", output);
        AssertDoesNotStart(output);
    }

    /// <summary>受信と診断 HTTP を有効にしても待受を開始せず、録画や診断のファイルを作りません。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectionDoesNotStartNetworkOrRecording(bool explain)
    {
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        tcp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        tcp.Listen(1);
        var port = ((IPEndPoint)udp.LocalEndPoint!).Port;
        var httpPort = ((IPEndPoint)tcp.LocalEndPoint!).Port;
        var args = new List<string> { "config" };
        args.AddRange(explain ? ["explain", "--key", "VisionReceiver:Port"] : new[] { "check" });
        args.AddRange([$"--VisionReceiver:Port={port}", "--VisionReceiver:Enabled=true",
            "--Testing:Diagnostics:Http:Enabled=true", $"--Testing:Diagnostics:Http:Port={httpPort}"]);
        var (exitCode, output, error) = await RunHostAsync(args);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Contains(explain ? $"VisionReceiver:Port = {port}" : "設定は有効です。", output);
        AssertDoesNotStart(output);
    }

    /// <summary>不正な設定と公開対象外の項目を拒否し、診断に入力の値やパスを含めません。</summary>
    [Theory]
    [InlineData("yaml", 2)]
    [InlineData("port", 2)]
    [InlineData("profile", 2)]
    [InlineData("log", 2)]
    [InlineData("key", 2)]
    [InlineData("missing", 1)]
    public async Task InspectionRejectsInvalidOrPrivateInput(string kind, int expectedExitCode)
    {
        const string marker = "private-inspection-input";
        var args = new List<string> { "config", "check" };
        switch (kind)
        {
            case "yaml":
                Write("appsettings.yaml", "version: 1\n" + marker + ": [");
                break;
            case "port":
                args.Add("--VisionReceiver:Port=0");
                break;
            case "profile":
                args.Add("--profile=" + marker);
                break;
            case "log":
                args.Add("--Logging:LogLevel:Default=" + marker);
                break;
            case "key":
                args = ["config", "explain", "--key", "Tracker:Diagnostics:DirectoryPath",
                    "--Tracker:Diagnostics:DirectoryPath=" + marker];
                break;
            case "missing":
                args.Add("--RuntimeYaml=" + Path.Combine(root.FullName, marker + ".yaml"));
                break;
        }

        var (exitCode, output, error) = await RunHostAsync(args);
        Assert.Equal(expectedExitCode, exitCode);
        Assert.Empty(output);
        Assert.Contains("RuntimeHost:", error);
        Assert.DoesNotContain(marker, error);
        Assert.DoesNotContain(root.FullName, error);
        AssertDoesNotStart(output);
    }

    /// <summary>確認コマンドを起動引数の後ろに置いた場合も通常起動へ進みません。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MisplacedInspectionIsRejectedBeforeNormalStartup(bool inlineProfile)
    {
        // 旧実装で通常起動を選んでも、ログ設定が不正ならサービスは開始されない。
        string[] args = inlineProfile
            ? ["--profile=sim", "config", "check", "--Logging:LogLevel:Default=invalid"]
            : ["--profile", "sim", "config", "check", "--Logging:LogLevel:Default=invalid"];
        var (exitCode, output, error) = await RunHostAsync(args);
        Assert.Equal(2, exitCode);
        Assert.Empty(output);
        Assert.Contains("config check または config explain", error);
        AssertDoesNotStart(output);
    }

    /// <summary>設定値の位置にあっても、独立した確認操作の並びを通常起動に渡しません。</summary>
    [Theory]
    [InlineData("--identity-control", "config", "check")]
    [InlineData("--identity-control", "config", "explain")]
    [InlineData("--Tracker:SourceName", "config", "check")]
    [InlineData("/Tracker:SourceName", "CONFIG", "ExPLain")]
    public async Task ReservedInspectionSequenceDoesNotBecomeOptionValue(string option, string command, string operation)
    {
        // 修正前に通常起動へ分岐しても、ログ設定が不正ならサービスは開始されない。
        var (exitCode, output, error) = await RunHostAsync([option, command, operation, "--Logging:LogLevel:Default=invalid"]);
        Assert.Equal((2, ""), (exitCode, output));
        Assert.Contains("config check または config explain", error);
        AssertDoesNotStart(output);
    }

    /// <summary>名前のない接頭辞が後続の確認コマンドを設定値として消費しないことを確認します。</summary>
    [Theory]
    [InlineData("--")]
    [InlineData("/")]
    [InlineData("-- ")]
    [InlineData("/ ")]
    [InlineData("-")]
    public async Task NamelessSwitchBeforeInspectionDoesNotStartHost(string switchToken)
    {
        // 修正前に通常起動へ分岐しても、サービスの開始前に止める。
        var (exitCode, output, error) = await RunHostAsync([switchToken, "config", "check", "--Logging:LogLevel:Default=invalid"]);
        Assert.Equal(2, exitCode);
        Assert.Empty(output);
        Assert.Contains("config check または config explain", error);
        AssertDoesNotStart(output);
    }

    /// <summary>確認コマンドに名前のない起動引数を付けても、成功としません。</summary>
    [Theory]
    [InlineData("--")]
    [InlineData("/")]
    public async Task InspectionRejectsNamelessSwitch(string switchToken)
    {
        var (exitCode, output, error) = await RunHostAsync(["config", "check"], finalArgument: switchToken);
        Assert.Equal(2, exitCode);
        Assert.Empty(output);
        Assert.Contains("config check または config explain", error);
        AssertDoesNotStart(output);
    }

    /// <summary>設定値として渡した config は、確認コマンドとみなしません。</summary>
    [Theory]
    [InlineData("--Tracker:SourceName", "config")]
    [InlineData("/Tracker:SourceName", "config")]
    [InlineData("--Tracker:SourceName", "config check")]
    [InlineData("--Tracker:SourceName", "config", "--Tracker:Uuid", "check")]
    [InlineData("--Tracker:SourceName=config", "check=value")]
    public async Task ConfigOptionValueRetainsNormalArgumentMeaning(params string[] args)
    {
        var (exitCode, output, error) = await RunHostAsync([.. args, "--Logging:LogLevel:Default=invalid"]);
        Assert.Equal(2, exitCode);
        Assert.Empty(output);
        Assert.Contains("設定を読み込めません", error);
        Assert.DoesNotContain("config check または config explain", error);
        AssertDoesNotStart(output);
    }

    /// <summary>設定値の文字列が起動引数のように見えても、従来の設定値として受け取ります。</summary>
    [Fact]
    public async Task InspectionRetainsOptionLikeValue()
    {
        var (exitCode, output, error) = await RunHostAsync(["config", "check", "--Tracker:SourceName", "--literal"]);
        Assert.Equal(0, exitCode);
        Assert.Contains("設定は有効です。", output);
        Assert.Empty(error);
        AssertDoesNotStart(output);
    }

    /// <summary>設定提供元に黙って無視される形式を、設定確認の成功として扱いません。</summary>
    [Theory]
    [InlineData("check", "--key", "Tracker:SourceName")]
    [InlineData("explain", "--key", "Tracker:SourceName")]
    [InlineData("explain", "--KEY=Tracker:SourceName")]
    [InlineData("check", "--Tracker:SourceName", "/key=Tracker:SourceName")]
    [InlineData("check", "--Tracker:SourceName", "--VisionReceiver:Port=0")]
    [InlineData("check", "--Tracker:SourceName", "--RuntimeYaml=ignored.yaml")]
    [InlineData("explain", "--Tracker:SourceName", "VisionReceiver:Port=12020")]
    [InlineData("explain", "--Tracker:SourceName", "/visionreceiver:port:0=15000")]
    [InlineData("check", "--Tracker:SourceName", "--environment=Staging")]
    [InlineData("explain", "--Tracker:SourceName", "/CoNtEnTrOoT=missing")]
    [InlineData("check", "--Tracker:SourceName", "ApPlIcAtIoNnAmE=DuckInspectionFixture")]
    [InlineData("explain", "--Tracker:SourceName", "hostBuilder:reloadConfigOnChange=invalid")]
    [InlineData("check", "--Tracker:SourceName", "--OtherSetting=value")]
    [InlineData("explain", "--Tracker:SourceName", "--environment", "--VisionReceiver:Port=12026")]
    [InlineData("check", "--Tracker:SourceName", "--Other:Setting", "--VisionReceiver:Port=12026")]
    [InlineData("check", "--Tracker:SourceName", "/VisionReceiver:Port:a/b=0")]
    [InlineData("explain", "--RuntimeYaml", "/visionReceiver:Port:a/b=0")]
    [InlineData("check", "--Testing:Diagnostics:Http:Enabled=true", "--Tracker:SourceName", "/Testing:Diagnostics:Http:Port:a/b=0")]
    [InlineData("explain", "--RuntimeYaml", "/environment=Staging/path.yaml")]
    [InlineData("check", "--Tracker:SourceName", "x=y")]
    [InlineData("explain", "--Tracker:SourceName", "https://fixture.invalid/?x=y")]
    [InlineData("check", "-RuntimeYaml", "missing.yaml")]
    [InlineData("explain", "-VisionReceiver:Port", "12026")]
    [InlineData("check", "--=x")]
    [InlineData("check", "/=x")]
    [InlineData("check", "=x")]
    [InlineData("check", "bare")]
    public async Task InspectionRejectsUnconsumedOrEmptyKeyArguments(string operation, params string[] overrides)
    {
        string[] args = operation == "explain"
            ? ["config", "explain", "--key", "VisionReceiver:Port", .. overrides]
            : ["config", "check", .. overrides];
        var (exitCode, output, error) = await RunHostAsync(args);
        Assert.Equal((2, ""), (exitCode, output));
        Assert.Contains("config check または config explain", error);
        AssertDoesNotStart(output);
    }

    /// <summary>分割指定、スラッシュ付きの分割指定、等号付きの指定で採用値を確認できます。</summary>
    [Theory]
    [InlineData("12024", "--Tracker:SourceName=--environment=Staging", "--VisionReceiver:Port=12024")]
    [InlineData("12025", "--Tracker:SourceName=--key", "--VisionReceiver:Port=12025")]
    [InlineData("12026", "--VisionReceiver:Port", "12026")]
    [InlineData("12027", "/VisionReceiver:Port", "12027")]
    [InlineData("12028", "VisionReceiver:Port=12028")]
    public async Task InspectionRetainsNamedOverrideForms(string expected, params string[] overrides)
    {
        var (exitCode, output, error) = await RunHostAsync(["config", "explain", "--key", "VisionReceiver:Port", .. overrides]);
        Assert.Equal(0, exitCode);
        Assert.Contains($"VisionReceiver:Port = {expected}", output);
        Assert.Empty(error);
        AssertDoesNotStart(output);
    }

    /// <summary>独立した環境名とアプリ名の指定で、対応する JSON のポートを採用します。</summary>
    [Theory]
    [InlineData("--eNvIrOnMeNt=Staging", "appsettings.Staging.json")]
    [InlineData("/applicationName=DuckInspectionFixture", "DuckInspectionFixture.settings.json")]
    public async Task ExplainPortUsesHostSelectedJson(string argument, string jsonName)
    {
        Write(jsonName, """{"VisionReceiver":{"Port":12029}}""");
        var (exitCode, output, error) = await RunHostAsync(["config", "explain", "--key", "VisionReceiver:Port", argument]);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Contains("VisionReceiver:Port = 12029", output);
        AssertDoesNotStart(output);
    }

    /// <summary>絶対・相対の YAML パス内の等号を、別の設定の区切りと取り違えません。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("yaml=fixture/entry.yaml")]
    [InlineData("./yaml=fixture/entry.yaml")]
    [InlineData("yaml/entry=fixture.yaml")]
    [InlineData("./entry=fixture.yaml")]
    [InlineData("yaml=fixture\\entry.yaml")]
    public async Task ExplainPortRetainsYamlPathWithEquals(string? relative)
    {
        var yaml = Path.GetFullPath(relative ?? "yaml=fixture/entry.yaml", root.FullName);
        Directory.CreateDirectory(Path.GetDirectoryName(yaml)!);
        File.WriteAllText(yaml, "version: 1\ninstances: [{ name: tracker, kind: duck.runtime, settings: { VisionReceiver: { Port: 12029 } } }]\n");
        var (exitCode, output, error) = await RunHostAsync(
            ["config", "explain", "--key", "VisionReceiver:Port", "--RuntimeYaml", relative ?? yaml]);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Contains("VisionReceiver:Port = 12029", output);
        AssertDoesNotStart(output);
    }

    /// <summary>等号を含む相対パスで指定した作業ルートから、対象の JSON を読み込みます。</summary>
    [Fact]
    public async Task ExplainPortRetainsRelativeContentRootWithEquals()
    {
        var folder = root.CreateSubdirectory("content=root");
        File.WriteAllText(Path.Combine(folder.FullName, "appsettings.json"), """{"VisionReceiver":{"Port":12030}}""");
        var relative = Path.GetRelativePath(AppContext.BaseDirectory, folder.FullName);
        var (exitCode, output, error) = await RunHostAsync(
            ["config", "explain", "--key", "VisionReceiver:Port", "--contentRoot", relative]);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Contains("VisionReceiver:Port = 12030", output);
        AssertDoesNotStart(output);
    }

    /// <summary>診断・試合録画の保存先が等号を含むパスでも、確認だけを実行して保存先は作りません。</summary>
    [Theory]
    [InlineData("--Tracker:Diagnostics:DirectoryPath", "logs=qa/run")]
    [InlineData("--RuntimeHost:MatchRecording:DirectoryPath", "./mcap=qa/run")]
    [InlineData("--RuntimeHost:MatchRecording:DirectoryPath", "C:\\mcap=qa\\run")]
    public async Task InspectionRetainsOutputDirectoryWithEquals(string key, string path)
    {
        var (exitCode, output, error) = await RunHostAsync(["config", "check", key, path]);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Contains("設定は有効です。", output);
        AssertDoesNotStart(output);
    }

    /// <summary>確認する設定の起動引数に値がなければ、既定値で成功した扱いにしません。</summary>
    [Theory]
    [InlineData(false, "--RuntimeYaml")]
    [InlineData(true, "--VisionReceiver:Port")]
    public async Task InspectionRejectsTrailingOptionWithoutValue(bool explain, string option)
    {
        string[] args = explain ? ["config", "explain", "--key", "VisionReceiver:Port"] : ["config", "check"];
        var (exitCode, output, error) = await RunHostAsync(args, finalArgument: option);
        Assert.Equal(2, exitCode);
        Assert.Empty(output);
        Assert.Contains("config check または config explain", error);
        AssertDoesNotStart(output);
    }

    /// <summary>利用される診断 HTTP ポートだけを、待受を開始せずに検証します。</summary>
    [Theory]
    [InlineData("abc", false, true, 2)]
    [InlineData("0", false, true, 2)]
    [InlineData("65536", false, true, 2)]
    [InlineData("1", false, true, 0)]
    [InlineData("65535", false, true, 0)]
    [InlineData("abc", false, false, 0)]
    [InlineData("abc", true, true, 0)]
    public async Task InspectionChecksDiagnosticPortOnlyWhenUsed(string port, bool container, bool enabled, int expectedExitCode)
    {
        string[] args = ["config", "check", "--Testing:Mode=base",
            $"--Testing:Diagnostics:Http:Enabled={enabled}", $"--Testing:Diagnostics:Http:Port={port}"];
        var (exitCode, output, error) = await RunHostAsync(args, finalArgument: $"--Testing:ContainerMode={container}");
        Assert.Equal(expectedExitCode, exitCode);
        if (expectedExitCode == 0)
        {
            Assert.Contains("設定は有効です。", output);
            Assert.Empty(error);
        }
        else
        {
            Assert.Empty(output);
            Assert.Contains("設定を読み込めません", error);
            Assert.DoesNotContain($"={port}", error);
        }
        AssertDoesNotStart(output);
    }

    /// <summary>診断に実際に使うポートに子項目があれば、同じ設定元の数値や既定値で成功した扱いにしません。</summary>
    [Theory]
    [InlineData("base", false, true, 2, "--Testing:Diagnostics:Http:Port:0=0")]
    [InlineData("comparison", false, false, 2, "--Testing:Diagnostics:Http:Port:0=0")]
    [InlineData("base", false, true, 2, "--Testing:Diagnostics:Http:Port=39109", "--Testing:Diagnostics:Http:Port:0=0")]
    [InlineData("base", false, false, 0, "--Testing:Diagnostics:Http:Port:0=0")]
    [InlineData("base", true, true, 0, "--Testing:Diagnostics:Http:Port:0=0")]
    public async Task InspectionRejectsDiagnosticPortChildrenOnlyWhenUsed(
        string mode, bool container, bool enabled, int expectedExitCode, params string[] overrides)
    {
        var (exitCode, output, error) = await RunHostAsync(
            ["config", "check", $"--Testing:Mode={mode}", $"--Testing:Diagnostics:Http:Enabled={enabled}", .. overrides],
            finalArgument: $"--Testing:ContainerMode={container}");
        Assert.Equal(expectedExitCode, exitCode);
        if (expectedExitCode == 0)
        {
            Assert.Contains("設定は有効です。", output);
            Assert.Empty(error);
        }
        else
        {
            Assert.Empty(output);
            Assert.Contains("設定を読み込めません", error);
        }
        AssertDoesNotStart(output);
    }

    /// <summary>診断ポートの配列、オブジェクト、null は拒否し、より上位の数値があれば採用します。</summary>
    [Theory]
    [InlineData("[0]")]
    [InlineData("""{"nested":"private-marker"}""")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("\"\"")]
    public async Task ExplainRejectsNonScalarDiagnosticPortButRetainsHigherScalar(string json)
    {
        Write("appsettings.json", """{"Testing":{"Diagnostics":{"Http":{"Port":""" + json + "}}}}");
        string[] args = ["config", "explain", "--key", "VisionReceiver:Port", "--Testing:Diagnostics:Http:Enabled=true"];
        var (invalidExitCode, invalidOutput, invalidError) = await RunHostAsync(args);
        Assert.Equal((2, ""), (invalidExitCode, invalidOutput));
        Assert.Contains("設定を読み込めません", invalidError);
        Assert.DoesNotContain("private-marker", invalidError);
        AssertDoesNotStart(invalidOutput);

        var (validExitCode, validOutput, validError) = await RunHostAsync([.. args, "--Testing:Diagnostics:Http:Port=39109"]);
        Assert.Equal(0, validExitCode);
        Assert.Empty(validError);
        Assert.Contains("VisionReceiver:Port = 10020", validOutput);
        AssertDoesNotStart(validOutput);
    }

    private async Task<(int ExitCode, string Output, string Error)> RunHostAsync(
        IEnumerable<string> args, string? visionPortEnvironment = null, string? finalArgument = null,
        string? visionPortChild = null)
    {
        var start = new ProcessStartInfo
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
                typeof(RuntimeHostCommandLine).Assembly.Location
            }
        };
        start.Environment["DOTNET_ENVIRONMENT"] = "Testing";
        start.Environment.Remove("DOTNET_VisionReceiver__Port");
        if (visionPortEnvironment is null)
        {
            start.Environment.Remove("VisionReceiver__Port");
        }
        else
        {
            start.Environment["VisionReceiver__Port"] = visionPortEnvironment;
        }
        start.Environment.Remove("VisionReceiver__Port__0");
        if (visionPortChild is not null)
        {
            start.Environment["VisionReceiver__Port__0"] = visionPortChild;
        }
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        start.ArgumentList.Add("--Tracker:PublishUdp=false");
        start.ArgumentList.Add("--VisionReceiver:ListenAddress=127.0.0.1");
        start.ArgumentList.Add("--VisionReceiver:MulticastAddress=127.0.0.1");
        start.ArgumentList.Add("--Testing:ContainerMode=false");
        start.ArgumentList.Add("--Tracker:Diagnostics:DirectoryPath=diagnostics");
        start.ArgumentList.Add("--RuntimeHost:MatchRecording:DirectoryPath=recordings");
        if (finalArgument is not null)
        {
            start.ArgumentList.Add(finalArgument);
        }

        using var child = Process.Start(start)!;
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
        return (child.ExitCode, await output, await error);
    }

    private void AssertDoesNotStart(string output)
    {
        Assert.DoesNotContain("receiving SSL-Vision", output);
        Assert.DoesNotContain("receive diagnostics listening", output);
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "diagnostics")));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "recordings")));
    }

    private HostApplicationBuilder CreateBuilder(string[] args) => Host.CreateApplicationBuilder(
        new HostApplicationBuilderSettings { ContentRootPath = root.FullName, EnvironmentName = "Testing", Args = args });

    private void Write(string name, string data) => File.WriteAllText(Path.Combine(root.FullName, name), data);

    /// <summary>このテストが作成した一時設定のみを削除します。</summary>
    public void Dispose() => root.Delete(recursive: true);
}
