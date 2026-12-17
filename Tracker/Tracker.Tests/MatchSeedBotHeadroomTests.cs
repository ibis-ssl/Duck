using System.Text.Json;

namespace Tracker.Tests;

/// <summary>試合の初期設定にあるロボットの出場上限と予備枠を検証します。</summary>
public sealed class MatchSeedBotHeadroomTests
{
    private const int ActiveRobotsPerTeam = 11;
    private const int ConfiguredBotAllowance = 16;

    /// <summary>共通の上限と青・黄両チームの出場上限がいずれも16台であることを確認します。</summary>
    [Fact]
    public void MatchSeed_ConfiguresSixteenBotsForBothTeams()
    {
        using var fixture = LoadInitialMatchState();
        var state = fixture.RootElement.GetProperty("state");
        var teamState = state.GetProperty("teamState");

        Assert.Equal(ConfiguredBotAllowance, state.GetProperty("maxBotsPerTeam").GetInt32());
        Assert.Equal(ConfiguredBotAllowance, teamState.GetProperty("BLUE").GetProperty("maxAllowedBots").GetInt32());
        Assert.Equal(ConfiguredBotAllowance, teamState.GetProperty("YELLOW").GetProperty("maxAllowedBots").GetInt32());
    }

    /// <summary>イエローカード1枚分を引いても出場上限が15台で、11台を出場させられることを確認します。</summary>
    [Fact]
    public void MatchSeed_LeavesRoomForElevenRobotsAfterOneYellowCard()
    {
        using var fixture = LoadInitialMatchState();
        var state = fixture.RootElement.GetProperty("state");
        var maxBotsPerTeam = state.GetProperty("maxBotsPerTeam").GetInt32();
        const int activeYellowCards = 1;

        // The Game Controller recalculates the allowance as maxBotsPerTeam minus active cards.
        var allowanceAfterOneCard = maxBotsPerTeam - activeYellowCards;

        Assert.Equal(15, allowanceAfterOneCard);
        Assert.True(allowanceAfterOneCard >= ActiveRobotsPerTeam);
    }

    private static JsonDocument LoadInitialMatchState()
    {
        var path = Path.Combine(
            AppContext.BaseDirectory,
            "Fixtures",
            "match",
            "state-store-initial.json.stream");

        return JsonDocument.Parse(File.ReadAllText(path));
    }
}
