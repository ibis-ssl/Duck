namespace Tracker.DebugHost.Tracking;

/// <summary>旧ローカル追跡の設定変更要求に移行方法を返す。</summary>
internal static class TrackerProfileEndpoints
{
    internal static void MapTrackerProfileSwitch(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
            "/api/tracker/profile-switch/{profileName}",
            (string profileName) => Results.Conflict(
                "DebugHost は受信・表示専用です。RuntimeHost の設定を変更して再起動してください。"));
    }
}
