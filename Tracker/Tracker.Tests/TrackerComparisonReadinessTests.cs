using Google.Protobuf;
using Tracker.DebugHost.Tracking;

namespace Tracker.Tests;

/// <summary>Duck、TIGERs、ER-Force の受信状況から、3 者を比較できるかどうかの判定を検証します。</summary>
public sealed class TrackerComparisonReadinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 18, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Duck、TIGERs、ER-Force から 5 秒以内にそれぞれ異なる UUID のデータが届くと、欠落も競合もなく比較できることを確認します。</summary>
    [Fact]
    public void Evaluate_RequiresThreeDistinctFreshDecodableRoleSources()
    {
        var result = TrackerComparisonReadiness.Evaluate(
            [Source("ibis", "duck-id"), Source("TIGERs", "tigers-id"), Source("ER-FORCE", "erforce-id")],
            Now,
            TimeSpan.FromSeconds(5));

        Assert.True(result.IsReady);
        Assert.Empty(result.MissingRoles);
        Assert.Empty(result.ConflictingRoles);
        Assert.Equal(new[] { "Duck", "ER-Force", "TIGERs" }, result.Sources.Select(source => source.LogicalRole).Order(StringComparer.Ordinal));
        Assert.Contains(result.Sources, source => source.LogicalRole == "TIGERs" && source.SourceUuid == "tigers-id");
    }

    /// <summary>いずれかの最新データが欠けた場合、期限切れの Duck のデータでは不足を補えず、欠落した相手が示されることを確認します。</summary>
    [Theory]
    [InlineData("Duck")]
    [InlineData("TIGERs")]
    [InlineData("ER-Force")]
    public void Evaluate_MissingOrStaleRoleIsNotReady(string missingRole)
    {
        var sources = new List<ExternalTrackerReadSideSnapshot>
        {
            Source("ibis", "duck-id"), Source("TIGERs", "tigers-id"), Source("ER-FORCE", "erforce-id"),
        };
        sources.RemoveAt(missingRole switch { "Duck" => 0, "TIGERs" => 1, _ => 2 });
        sources.Add(Source("ibis", "old-duck", Now.AddSeconds(-6)));

        var result = TrackerComparisonReadiness.Evaluate(sources, Now, TimeSpan.FromSeconds(5));

        Assert.False(result.IsReady);
        Assert.Contains(missingRole, result.MissingRoles);
    }

    /// <summary>Duck と TIGERs が同じ UUID を使うと、両者が競合として報告され、比較できないことを確認します。</summary>
    [Fact]
    public void Evaluate_RejectsOneIdentityClaimedByMultipleLogicalRoles()
    {
        var result = TrackerComparisonReadiness.Evaluate(
            [Source("ibis", "shared"), Source("TIGERs", "shared"), Source("ER-FORCE", "erforce-id")],
            Now,
            TimeSpan.FromSeconds(5));

        Assert.False(result.IsReady);
        Assert.Contains("Duck", result.ConflictingRoles);
        Assert.Contains("TIGERs", result.ConflictingRoles);
    }

    /// <summary>TIGERs の送信元が複数でも、UUID が同じなら比較でき、異なると競合することを確認します。</summary>
    [Fact]
    public void Evaluate_GroupsSameUuidAcrossEndpointsButRejectsOneRoleWithMultipleIdentities()
    {
        var result = TrackerComparisonReadiness.Evaluate(
            [Source("ibis", "duck-id"), Source("TIGERs", "tigers-id", endpoint: "192.0.2.2:11010"),
             Source("TIGERs", "tigers-id", endpoint: "192.0.2.3:11010"), Source("ER-FORCE", "erforce-id")],
            Now,
            TimeSpan.FromSeconds(5));

        Assert.True(result.IsReady);
        Assert.Empty(result.ConflictingRoles);

        result = TrackerComparisonReadiness.Evaluate(
            [Source("ibis", "duck-id"), Source("TIGERs", "tigers-a"), Source("TIGERs", "tigers-b"), Source("ER-FORCE", "erforce-id")],
            Now,
            TimeSpan.FromSeconds(5));

        Assert.False(result.IsReady);
        Assert.Contains("TIGERs", result.ConflictingRoles);
    }

    /// <summary>UUID のない TIGERs のデータが異なる送信元から届くと、競合のため比較できないことを確認します。</summary>
    [Fact]
    public void Evaluate_RejectsOneRoleClaimedByMultipleUuidlessEndpoints()
    {
        var result = TrackerComparisonReadiness.Evaluate(
            [Source("ibis", "duck-id"),
             Source("TIGERs", string.Empty, endpoint: "192.0.2.2:11010"),
             Source("TIGERs", string.Empty, endpoint: "192.0.2.3:11010"),
             Source("ER-FORCE", "erforce-id")],
            Now,
            TimeSpan.FromSeconds(5));

        Assert.False(result.IsReady);
        Assert.Contains("TIGERs", result.ConflictingRoles);
    }

    private static ExternalTrackerReadSideSnapshot Source(
        string sourceName,
        string uuid,
        DateTimeOffset? receivedAt = null,
        string endpoint = "192.0.2.1:11010") =>
        new(
            new TrackerWrapperPacket { SourceName = sourceName, Uuid = uuid },
            receivedAt ?? Now,
            "external",
            sourceName,
            sourceName,
            uuid,
            endpoint);
}
