namespace Tracker.DebugHost.Tracking;

/// <summary>既存の設定切り替え API で、受付と画面操作との競合を区別します。</summary>
internal static class TrackerProfileEndpoints
{
    internal static void MapTrackerProfileSwitch(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
            "/api/tracker/profile-switch/{profileName}",
            (string profileName, TrackerProfileRequestService service) =>
                service.RequestProfileSwitch(profileName)
                    ? Results.Accepted($"/api/tracker/profile-switch/{profileName}")
                    : Results.Conflict("録画または別の設定操作と重なったため受け付けませんでした。終了後に再度要求してください。"));
    }
}
