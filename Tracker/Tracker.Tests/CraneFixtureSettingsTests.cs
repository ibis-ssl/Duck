using Duck.Testing.AppHost;
using Microsoft.Extensions.Configuration;

namespace Tracker.Tests;

/// <summary>環境変数を変更するテストが他のテストと並行して動かないようにするコレクションです。</summary>
[CollectionDefinition("Process environment", DisableParallelization = true)]
public sealed class ProcessEnvironmentTestCollection
{
}

/// <summary>Crane のチーム名とチーム色の設定が受け入れ試験にどう反映されるかを検証します。</summary>
[Collection("Process environment")]
public sealed class CraneFixtureSettingsTests
{
    /// <summary>設定を省略すると、黄チームの名前に <c>crane</c> が使われ、別の名前は一致しないことを確認します。</summary>
    [Fact]
    public void DefaultsToCraneAndYellow()
    {
        var settings = CraneFixtureSettings.FromConfiguration(new ConfigurationBuilder().Build());

        Assert.Equal("crane", settings.TeamName);
        Assert.Equal("YELLOW", settings.TeamColor);
        Assert.True(settings.MatchesExpectedYellowTeamName("crane"));
        Assert.False(settings.MatchesExpectedYellowTeamName("custom-team"));
    }

    /// <summary>チーム名を変更すると、黄チームの照合に指定した名前を使い、既定の <c>crane</c> は受け付けないことを確認します。</summary>
    [Fact]
    public void UsesTheConfiguredCustomTeamNameForAcceptanceChecks()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [CraneFixtureSettings.TeamNameConfigurationKey] = "custom-team_7",
            })
            .Build();
        var settings = CraneFixtureSettings.FromConfiguration(configuration);

        Assert.Equal("custom-team_7", settings.TeamName);
        Assert.True(settings.MatchesExpectedYellowTeamName("custom-team_7"));
        Assert.False(settings.MatchesExpectedYellowTeamName("crane"));
    }

    /// <summary>JSON の <c>Testing:Crane:TeamName</c> に指定した名前が既定値に代わって使われることを確認します。</summary>
    [Fact]
    public void ResolvesNondefaultTeamNameFromJsonConfiguration()
    {
        using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            """{"Testing":{"Crane":{"TeamName":"json_crane"}}}"""));
        var configuration = new ConfigurationBuilder().AddJsonStream(json).Build();

        Assert.Equal("json_crane", CraneFixtureSettings.FromConfiguration(configuration).TeamName);
    }

    /// <summary>環境変数 <c>Testing__Crane__TeamName</c> に指定した名前が既定値に代わって使われることを確認します。</summary>
    [Fact]
    public void ResolvesNondefaultTeamNameFromEnvironmentConfiguration()
    {
        const string variable = "Testing__Crane__TeamName";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "environment_crane");
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            Assert.Equal("environment_crane", CraneFixtureSettings.FromConfiguration(configuration).TeamName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    /// <summary>青を指定すると、設定の読み込み時に黄チームだけが対象だと示すエラーになることを確認します。</summary>
    [Fact]
    public void RejectsBlueBeforeTheAppHostCreatesResources()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [CraneFixtureSettings.TeamColorConfigurationKey] = "BLUE",
            })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(
            () => CraneFixtureSettings.FromConfiguration(configuration));

        Assert.Contains("supports Testing:Crane:TeamColor=YELLOW only", exception.Message);
    }
}
