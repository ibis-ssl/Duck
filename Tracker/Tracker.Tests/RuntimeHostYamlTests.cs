using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting;
using Tracker.RuntimeHost;

namespace Tracker.Tests;

/// <summary>単体起動時の YAML の既定値、出典、上書き順と異常時の停止を検証します。</summary>
public sealed class RuntimeHostYamlTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("duck-yaml-");

    /// <summary>旧 JSON と各プロファイルの解決結果および全設定値が同じであることを確認します。</summary>
    [Fact]
    public async Task ShippedYamlMatchesLegacySettings()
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
        }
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
        Assert.IsType<JsonConfigurationProvider>(config.Providers.Last(p => p.TryGet("VisionReceiver:Port", out _)));
        Assert.IsType<CommandLineConfigurationProvider>(config.Providers.Last(p => p.TryGet("Tracker:ActiveProfileName", out _)));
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
        Assert.DoesNotContain(((IConfigurationRoot)builder.Configuration).Providers, p => p is RuntimeHostYaml);
    }

    private HostApplicationBuilder CreateBuilder(string[] args) => Host.CreateApplicationBuilder(
        new HostApplicationBuilderSettings { ContentRootPath = root.FullName, Args = args });

    private void Write(string name, string data) => File.WriteAllText(Path.Combine(root.FullName, name), data);

    /// <summary>このテストが作成した一時設定のみを削除します。</summary>
    public void Dispose() => root.Delete(recursive: true);
}
