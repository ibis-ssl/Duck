namespace Tracker.Core;

/// <summary>
/// TrackerCoordinator の profile switch 要求昇格と適用タイミングを担当する partial class。
/// </summary>
public sealed partial class TrackerCoordinator
{
    /// <summary>
    /// ProfileSwitched 受信後にだけ applied/current 設定と publisher / snapshot store を新 profile へ同期する。
    /// </summary>
    private void ApplyProfileSwitch(string profileName)
    {
        appliedRevision++;
        appliedSettingsKnown = inFlightRequest is not null;
        var applying = inFlightRequest;
        try
        {
            if (inFlightRequest is not null)
            {
                appliedRuntimeOverrides = TrackerRuntimeOptionsCloner.CloneRuntimeOverrides(inFlightRequest.RuntimeOverrides);
                appliedOptions = TrackerRuntimeOptionsCloner.CloneResolvedOptions(inFlightRequest.TargetOptions);
                desiredOptions = TrackerRuntimeOptionsCloner.CloneResolvedOptions(inFlightRequest.TargetOptions);
                desiredRuntimeOverrides = TrackerRuntimeOptionsCloner.CloneRuntimeOverrides(inFlightRequest.RuntimeOverrides);
                currentSettings = TrackerRuntimeOptionsCloner.CloneSettings(inFlightRequest.TargetOptions.EngineSettings);
                currentPublisherOptions = TrackerRuntimeOptionsCloner.ClonePublisherOptions(inFlightRequest.TargetOptions.PublisherOptions);
                publisher.ApplyConfiguration(currentPublisherOptions);
                snapshotStore.SwitchActiveProfile(profileName);
                inFlightRequest = null;
            }
            else
            {
                snapshotStore.SwitchActiveProfile(profileName);
            }

            NotifyObservers(observer => observer.OnProfileSwitched(profileName));
            RecordGuardedSwitchResult(applying?.Permit, completed: true);
        }
        catch
        {
            RecordGuardedSwitchResult(applying?.Permit, completed: false);
            throw;
        }
        finally
        {
            if (applying?.Permit is { } permit)
            {
                if (ReferenceEquals(inFlightRequest, applying)) inFlightRequest = null;
                permit.Dispose();
            }
        }
    }

    private void RecordGuardedSwitchResult(ITrackerProfileSwitchPermit? permit, bool completed)
    {
        if (permit is null) return;

        guardedSwitchNeedsRecovery = !completed;
        permit.RecordApplicationResult(completed);
    }

    /// <summary>
    /// pending 要求を engine 投入中の要求へ昇格し、ProfileSwitched まで read-side / publisher 側の反映を遅延させる。
    /// </summary>
    private TrackerProfileSwitchRequest? PromotePendingRequest()
    {
        if (inFlightRequest is not null || pendingRequest is null)
        {
            return null;
        }

        // 待機中に前提が変わった要求はエンジンに渡さず、後から再実行もしない。
        if (pendingRequest.Permit is { CanApply: false } denied)
        {
            pendingRequest = null;
            denied.Dispose();
            return null;
        }

        inFlightRequest = pendingRequest;
        pendingRequest = null;
        return new TrackerProfileSwitchRequest
        {
            RequestVersion = inFlightRequest.RequestVersion,
            ProfileName = inFlightRequest.TargetOptions.EngineSettings.ProfileName,
            ResolvedBaseSettings = TrackerRuntimeOptionsCloner.CloneSettings(inFlightRequest.TargetOptions.EngineSettings),
            RuntimeOverrides = TrackerRuntimeOptionsCloner.CloneRuntimeOverrides(inFlightRequest.RuntimeOverrides),
        };
    }

    /// <summary>
    /// engine へ投入済みまたは投入待ちの profile switch 要求を保持する。
    /// </summary>
    private sealed record PendingProfileSwitchRequest(
        int RequestVersion,
        TrackerRuntimeResolvedOptions TargetOptions,
        TrackerRuntimeOverrides RuntimeOverrides,
        ITrackerProfileSwitchPermit? Permit);
}
