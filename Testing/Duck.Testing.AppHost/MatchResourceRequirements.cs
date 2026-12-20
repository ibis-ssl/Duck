namespace Duck.Testing.AppHost;

/// <summary>Verifies the two opposing-team participants before a standard match can be started.</summary>
internal static class MatchResourceRequirements
{
    internal static readonly string[] RequiredRoles = ["tigers-blue", "autoref-tigers"];

    internal static void RequireMatchRoles(IEnumerable<string> registeredServices)
    {
        ArgumentNullException.ThrowIfNull(registeredServices);
        var registered = registeredServices.ToHashSet(StringComparer.Ordinal);
        var missing = RequiredRoles.Where(role => !registered.Contains(role)).ToArray();
        if (missing.Length != 0)
        {
            throw new InvalidOperationException(
                $"Standard match configuration is incomplete. Required service role(s) missing before startup: {string.Join(", ", missing)}.");
        }
    }
}
