using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>試合の起動計画に必要な役割がそろっているかを検証します。</summary>
public sealed class MatchResourceRequirementsTests
{
    /// <summary>青チームの TIGERs または自動審判の一方が欠けると、不足した役割を示して起動前に拒否することを確認します。</summary>
    [Theory]
    [InlineData("tigers-blue")]
    [InlineData("autoref-tigers")]
    public void MissingEitherRequiredMatchRoleStopsBeforeStartup(string missingRole)
    {
        var registered = MatchResourceRequirements.RequiredRoles.Where(role => role != missingRole);

        var exception = Assert.Throws<InvalidOperationException>(
            () => MatchResourceRequirements.RequireMatchRoles(registered));

        Assert.Contains(missingRole, exception.Message);
        Assert.Contains("before startup", exception.Message);
    }

    /// <summary>シミュレーターと青チームの TIGERs、自動審判を含む標準構成が役割の検査を通ることを確認します。</summary>
    [Fact]
    public void StandardMatchPassesWhenBothRequiredRolesArePlanned() =>
        MatchResourceRequirements.RequireMatchRoles(["simulator", "tigers-blue", "autoref-tigers"]);
}
