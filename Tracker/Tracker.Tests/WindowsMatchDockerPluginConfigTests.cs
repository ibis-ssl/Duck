using System.Text.Json.Nodes;

namespace Tracker.Tests;

/// <summary>Windows の試合用に Docker CLI の設定を複製する際の優先順と認証情報の扱いを検証します。</summary>
public sealed class WindowsMatchDockerPluginConfigTests
{
    /// <summary>元の設定を変更せず、認証設定と追加ディレクトリ・ユーザー・システムの順でのプラグイン探索を維持することを確認します。</summary>
    [Theory]
    [InlineData(false, false, true, "system")]
    [InlineData(false, true, true, "source")]
    [InlineData(true, true, true, "extra")]
    [InlineData(false, true, false, "source")]
    public void PreservesDockerPluginPriorityAndAuthentication(bool extraPlugin, bool sourcePlugin, bool hasConfig, string selected)
    {
        var trial = Directory.CreateTempSubdirectory("duck-plugin-test-");
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(trial.FullName, "source config")).FullName;
            var destination = Directory.CreateDirectory(Path.Combine(trial.FullName, "trial config")).FullName;
            var sourcePlugins = Path.Combine(source, "cli-plugins");
            var firstExtra = Directory.CreateDirectory(Path.Combine(trial.FullName, "extra")).FullName;
            var secondExtra = Path.Combine(trial.FullName, "other extra");
            var system = Path.Combine(trial.FullName, "system");
            var config = new JsonObject
            {
                ["cliPluginsExtraDirs"] = new JsonArray(firstExtra, secondExtra),
                ["credsStore"] = "desktop",
                ["credHelpers"] = new JsonObject { ["registry.example"] = "custom-helper" },
                ["auths"] = new JsonObject { ["registry.example"] = new JsonObject { ["auth"] = "fixture-token" } }
            };
            var sourceFile = Path.Combine(source, "config.json");
            var original = config.ToJsonString();
            if (hasConfig) File.WriteAllText(sourceFile, original);
            if (extraPlugin) AddCompose(firstExtra);
            if (sourcePlugin) AddCompose(sourcePlugins);
            AddCompose(system);

            Launcher.PrepareWindowsMatchDockerCliConfig(source, destination);

            var copied = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "config.json")))!;
            var extraDirectories = copied["cliPluginsExtraDirs"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
            string[] expectedDirectories = hasConfig ? [firstExtra, secondExtra] : [];
            if (sourcePlugin) expectedDirectories = [.. expectedDirectories, sourcePlugins];
            Assert.Equal(expectedDirectories, extraDirectories);
            var found = extraDirectories.Append(Path.Combine(destination, "cli-plugins")).Append(system)
                .First(dir => File.Exists(Path.Combine(dir, "docker-compose.exe")));
            Assert.Equal(selected switch { "extra" => firstExtra, "source" => sourcePlugins, _ => system }, found);
            if (hasConfig)
            {
                foreach (var setting in new[] { "credsStore", "credHelpers", "auths" })
                    Assert.True(JsonNode.DeepEquals(config[setting], copied[setting]));
                Assert.Equal(original, File.ReadAllText(sourceFile));
            }
            else
                Assert.False(File.Exists(sourceFile));
            Assert.False(Directory.Exists(Path.Combine(destination, "cli-plugins")));
        }
        finally { trial.Delete(recursive: true); }
    }

    /// <summary>不正な設定は複製せず、エラーに元のパスやテスト用のトークンを含めないことを確認します。</summary>
    [Fact]
    public void InvalidConfigurationDiagnosticOmitsPathsAndContents()
    {
        var trial = Directory.CreateTempSubdirectory("duck-plugin-test-");
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(trial.FullName, "private-config")).FullName;
            Directory.CreateDirectory(Path.Combine(source, "cli-plugins"));
            File.WriteAllText(Path.Combine(source, "config.json"), """{"cliPluginsExtraDirs":"fixture-token"}""");

            var error = Assert.Throws<InvalidOperationException>(() =>
                Launcher.PrepareWindowsMatchDockerCliConfig(source, trial.FullName));
            Assert.DoesNotContain(source, error.ToString());
            Assert.DoesNotContain("fixture-token", error.ToString());
            Assert.False(File.Exists(Path.Combine(trial.FullName, "config.json")));
        }
        finally { trial.Delete(recursive: true); }
    }

    private static void AddCompose(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "docker-compose.exe"), "fake Compose");
    }
}
