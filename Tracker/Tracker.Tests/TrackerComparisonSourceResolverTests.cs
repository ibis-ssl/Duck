using Tracker.DebugHost.Tracking;

namespace Tracker.Tests;

/// <summary>トラッカーの送信元情報から、比較に使う名前と識別キーを決める処理を検証します。</summary>
public sealed class TrackerComparisonSourceResolverTests
{
    /// <summary>ibis、TIGERs、ER-FORCE をそれぞれ Duck、TIGERs、ER-Force として識別し、未知の名前には役割を割り当てないことを確認します。</summary>
    [Theory]
    [InlineData("ibis", "Duck")]
    [InlineData("TIGERs", "TIGERs")]
    [InlineData("ER-FORCE", "ER-Force")]
    [InlineData("unknown", null)]
    public void Resolve_MapsLogicalRoleFromSourceName(string sourceName, string? expectedRole)
    {
        var result = TrackerComparisonSourceResolver.Resolve(
            sourceName,
            sourceName,
            "source-uuid",
            "192.0.2.1:11010",
            "external");

        Assert.Equal(expectedRole, result.LogicalRole);
    }

    /// <summary>UUID が同じなら送信元が異なっても同じキーになり、UUID が空文字列または null なら送信元ごとにキーが決まることを確認します。</summary>
    [Fact]
    public void Resolve_PrefersUuidAndUsesEndpointWhenUuidIsMissing()
    {
        var sameUuidDifferentEndpoint = TrackerComparisonSourceResolver.Resolve(
            "TIGERs", "TIGERs", "tracker-id", "192.0.2.1:11010", "external");
        var sameUuidAnotherEndpoint = TrackerComparisonSourceResolver.Resolve(
            "TIGERs", "TIGERs", "tracker-id", "192.0.2.2:11010", "external");
        var noUuidEndpointOne = TrackerComparisonSourceResolver.Resolve(
            "TIGERs", "TIGERs", string.Empty, "192.0.2.1:11010", "external");
        var noUuidEndpointTwo = TrackerComparisonSourceResolver.Resolve(
            "TIGERs", "TIGERs", string.Empty, "192.0.2.2:11010", "external");

        Assert.Equal(sameUuidDifferentEndpoint.IdentityKey, sameUuidAnotherEndpoint.IdentityKey);
        Assert.NotEqual(noUuidEndpointOne.IdentityKey, noUuidEndpointTwo.IdentityKey);
        Assert.Equal(
            noUuidEndpointOne.IdentityKey,
            TrackerComparisonSourceResolver.Resolve(
                "TIGERs", "TIGERs", null, "192.0.2.1:11010", "external").IdentityKey);
    }

    /// <summary>保存された送信元情報に UUID がない場合も、TIGERs と識別し、名前と送信元アドレスから代替キーを作ることを確認します。</summary>
    [Fact]
    public void Resolve_ProducesTheComparisonRoleAndEndpointFallbackFromSavedSourceMetadata()
    {
        var saved = TrackerComparisonSourceResolver.Resolve(
            "TIGERs", "TIGERs", string.Empty, "192.0.2.77:11010", "external");

        Assert.Equal("TIGERs", saved.LogicalRole);
        Assert.Equal("comparison:fallback:TIGERs\u001f192.0.2.77:11010", saved.IdentityKey);
    }
}
