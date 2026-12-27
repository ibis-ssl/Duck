using Microsoft.Extensions.Configuration;

namespace Tracker.DebugHost;

internal static class DebugHostReplayOnlyConfiguration
{
    /// <summary>旧ローカル追跡を明示指定した構成を、外部受信への移行方法とともに拒否する。</summary>
    internal static void RequireViewerMode(IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("Tracker:Enabled"))
            throw new InvalidOperationException("DebugHost のローカル追跡は終了しました。Tracker:Enabled=false とし、RuntimeHost を起動して Tracker:Receive:Enabled=true で公式 UDP を受信してください。");
    }

    internal static void Apply(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration["VisionReceiver:PacketCapture:Enabled"] = "false";
        configuration["Tracker:Enabled"] = "false";
        configuration["Tracker:PublishUdp"] = "false";
        configuration["Tracker:Receive:Enabled"] = "false";
    }
}
