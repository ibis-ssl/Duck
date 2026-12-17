namespace Duck.Testing.AppHost;

/// <summary>通常起動と起動前の確認で共通する、有効値の検証を定義します。</summary>
internal static class AppHostEffectiveSettings
{
    internal const string SimulatorPortKey = "Testing:Simulator:IbisPort";
    internal const string PlannerKey = "Testing:Crane:Planner";

    internal static bool IsSupportedPlanner(string? value) => value is "visibility_graph" or "rvo2";

    internal static int ReadSimulatorPort(string? value)
    {
        if (!int.TryParse(value, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("Testing:Simulator:IbisPort must be a valid UDP port number.");
        return port;
    }

    internal static void ValidateWindowsProfile(string mode, string planner)
    {
        if (mode != "base")
            throw new InvalidOperationException(
                "Testing:RuntimeHostOnWindows is currently supported only with Testing:Mode=base.");
        if (!BaseSimulationResourceRegistration.UsesCm4Simulator(planner))
            throw new InvalidOperationException(
                "Testing:RuntimeHostOnWindows currently requires the CM4 simulator profile (visibility_graph).");
    }
}
