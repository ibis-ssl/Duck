using Duck.Testing.AppHost;

namespace Tracker.Tests;

public sealed class MatchResourceRequirementsTests
{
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

    [Fact]
    public void StandardMatchPassesWhenBothRequiredRolesArePlanned() =>
        MatchResourceRequirements.RequireMatchRoles(["simulator", "tigers-blue", "autoref-tigers"]);
}
