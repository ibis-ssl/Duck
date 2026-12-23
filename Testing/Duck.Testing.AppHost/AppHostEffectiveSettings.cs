using Duck.Testing.DevelopmentUdpTransfer;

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

    internal static bool IsReservedSimulatorPort(int port, bool hostNetwork, WindowsMatchFeedback? feedback)
    {
        bool common = feedback == WindowsMatchFeedback.Common128;
        if (!hostNetwork && !common) return false;
        // 従来のホスト構成だけが固定指令ポートを使う。共通形式の指令は機体別。
        if (port == 12345) return hostNetwork;
        if (port is 10020 or 11003 or 11010 or (>= 10300 and <= 10302) or (>= 50100 and <= 50110))
            return true;
        if (!common) return false;

        // 録画・転送・対戦参加者の宛先は、実際の Windows 標準試合の構成と共有する。
        if (WindowsMatchRecording.Feeds.Any(feed => feed.Endpoint.Port == port) ||
            port is UdpTransfer.LinuxTrackerTransportPort or WindowsDevelopmentMatchInputs.BlueTrackerPort or
                WindowsDevelopmentMatchInputs.AutoRefTrackerPort or WindowsDevelopmentMatchInputs.PassiveRefereePort)
            return true;

        // 固定 CM4 の設定・機体指令は ID 0～10。固定 Crane は ID 11 まで購読・状態受信する。
        return port is 12350 or (>= 12360 and <= 12371) or (>= 12400 and <= 12410) or
            (>= 50200 and <= 50211) or (>= 50300 and <= 50311) or
            (>= 50400 and <= 50411) or (>= 50900 and <= 50911);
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
