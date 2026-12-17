using System.Text.Json;
using System.Text.Json.Serialization;
using Tracker.Core;

namespace Tracker.Diagnostics.Mcap;

/// <summary>Shared required-field validation and deserialization for recorded tracker settings.</summary>
public static class RecordingMcapSettingsValidator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private sealed record AreaSelection(bool Enabled, string Scope, string CoordinateSystem, string Units,
        TrackerObservationRegion? Rectangle = null);

    private static readonly JsonSerializerOptions AreaOptions = new(JsonOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static JsonElement WriteAreaSelection(TrackerObservationRegion? region) =>
        JsonSerializer.SerializeToElement(new AreaSelection(region is not null,
            region is null ? "all-field" : "rectangle", "ssl-field-center", "mm", region), AreaOptions);

    /// <summary>Validate and parse one recorded settings generation using the replay contract.</summary>
    public static TrackerEngineSettings Read(RecordingMcapEffectiveConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var json = configuration.Configuration;
        RequireProperties(json,
        [
            "ProfileName",
            "ReorderWindowNs",
            "MergeWindowNs",
            "GeometryResetFieldLengthThresholdMm",
            "GeometryResetFieldWidthThresholdMm",
            "KalmanInitialVelocityVariance",
            "KalmanProcessNoiseScale",
            "MeasurementNoiseVarianceScale",
            "RobotTracker",
            "BallTracker",
            "KickDetector",
            "AreaSelection",
        ]);
        RequireProperties(GetRequiredProperty(json, "RobotTracker"),
        [
            "ProcessNoise", "MeasurementNoise", "VisibilityHalfLifeSeconds", "OutputVisibilityThreshold",
            "Gate", "OutlierLimitMm", "IdentitySwitchDistanceMm", "OrientationMeasurementNoiseRad",
            "OrientationProcessNoise", "InitialAngularVelocityVariance", "AngularVelocityLimitRadPerS",
        ]);
        RequireProperties(GetRequiredProperty(json, "BallTracker"),
        [
            "ProcessNoise", "MeasurementNoise", "VisibilityHalfLifeSeconds", "OutputVisibilityThreshold",
            "Gate", "OutlierLimitMm", "TrackLifetimeNs",
        ]);
        RequireProperties(GetRequiredProperty(json, "KickDetector"),
            ["KickSpeedThresholdMmPerS", "ChipHeightThresholdMm", "ContactMarginMm"]);

        var region = ReadAreaSelection(json);

        // 旧録画ではこの欄がない。未知の方式を従来方式に読み替えて再計算しない。
        var modes = json.EnumerateObject()
            .Where(p => p.Name.Equals(nameof(TrackerEngineSettings.RobotTrackingMode), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (modes.Length > 1 || modes.Length == 1 && (modes[0].Value.ValueKind != JsonValueKind.String
            || modes[0].Value.GetString() is not (nameof(RobotTrackingMode.Duck) or nameof(RobotTrackingMode.ErForce))))
        {
            throw new InvalidDataException("録画のロボット追跡方式が不正です。");
        }

        // 欄がない録画は方式記録の導入前。保存した JSON は書き換えず、読取結果だけに当時の方式を補う。
        if (modes.Length == 0)
        {
            var historical = json.Deserialize<System.Text.Json.Nodes.JsonObject>()!;
            historical[nameof(TrackerEngineSettings.RobotTrackingMode)] = nameof(RobotTrackingMode.Duck);
            json = JsonSerializer.SerializeToElement(historical);
        }

        var settings = json.Deserialize<TrackerEngineSettings>(JsonOptions)
            ?? throw new InvalidDataException("Recording MCAP effective configuration is empty.");
        if (string.IsNullOrWhiteSpace(settings.ProfileName))
        {
            throw new InvalidDataException("Recording MCAP effective configuration has no profile name.");
        }

        return region is null ? settings : settings.WithObservationRegion(region);
    }

    private static TrackerObservationRegion? ReadAreaSelection(JsonElement json)
    {
        if (json.EnumerateObject().Count(p => p.Name.Equals("AreaSelection", StringComparison.OrdinalIgnoreCase)) != 1
            || json.EnumerateObject().Any(p => p.Name.Equals("ObservationRegion", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("録画の観測領域が一意に決まりません。");
        }

        try
        {
            var area = GetRequiredProperty(json, "AreaSelection").Deserialize<AreaSelection>(AreaOptions);
            if (area is not { CoordinateSystem: "ssl-field-center", Units: "mm" }
                || area.Enabled != (area.Rectangle is not null)
                || area.Scope != (area.Enabled ? "rectangle" : "all-field"))
            {
                throw new InvalidDataException("録画の観測領域と有効状態が一致しません。");
            }
            return area.Rectangle;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("録画の観測領域が不正です。", ex);
        }
    }

    /// <summary>Reject a profile-switch event whose payload disagrees with the selected stored settings generation.</summary>
    public static void ValidateAppliedProfileSwitch(
        RecordingMcapControlEvent controlEvent,
        JsonElement effectiveConfiguration)
    {
        ArgumentNullException.ThrowIfNull(controlEvent);
        var eventProfileName = TryGetStringProperty(controlEvent.Payload, "profileName");
        var settingsProfileName = TryGetStringProperty(effectiveConfiguration, "ProfileName");
        if (!string.Equals(controlEvent.EventKind, "profile-switch-applied", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(eventProfileName)
            || string.IsNullOrWhiteSpace(settingsProfileName)
            || !string.Equals(eventProfileName, settingsProfileName, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Recording MCAP applied profile-switch event does not match its effective settings profile name.");
        }
    }

    /// <summary>Validate that all effective generations in a recording satisfy the replay contract.</summary>
    public static void Validate(RecordingMcapSnapshot recording) => _ = ReadAll(recording);

    /// <summary>Validate and parse all effective generations in a recording.</summary>
    public static IReadOnlyDictionary<string, TrackerEngineSettings> ReadAll(RecordingMcapSnapshot recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        var settingsByGeneration = new Dictionary<string, TrackerEngineSettings>(StringComparer.Ordinal);
        TrackerObservationRegion? initialRegion = null;
        foreach (var configuration in recording.EffectiveConfigurations)
        {
            var settings = Read(configuration);
            if (settingsByGeneration.Count == 0)
            {
                initialRegion = settings.ObservationRegion;
            }
            else if (settings.ObservationRegion != initialRegion)
            {
                throw new InvalidDataException("録画の途中で観測領域が変更されています。");
            }
            if (!settingsByGeneration.TryAdd(configuration.GenerationId, settings))
            {
                throw new InvalidDataException($"Recording MCAP repeats configuration generation '{configuration.GenerationId}'.");
            }
        }

        return settingsByGeneration;
    }

    private static void RequireProperties(JsonElement element, IReadOnlyList<string> names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Recording MCAP effective tracker settings must contain JSON objects.");
        }

        foreach (var name in names)
        {
            if (!element.EnumerateObject().Any(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"Recording MCAP effective tracker settings are missing required field '{name}'.");
            }
        }
    }

    private static JsonElement GetRequiredProperty(JsonElement element, string name) =>
        element.EnumerateObject()
            .First(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            .Value;

    private static string? TryGetStringProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }
}
