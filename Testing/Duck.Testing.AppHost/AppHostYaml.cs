using Configuration.Composition;
using Microsoft.Extensions.Configuration;
using System.Globalization;

namespace Duck.Testing.AppHost;

/// <summary>資源登録前に開発用の既定値だけを読み、既存の起動引数や環境変数を優先します。</summary>
internal sealed class AppHostYaml : ConfigurationProvider, IConfigurationSource
{
    internal const string WindowsMatchCraneRecordingEnabledKey = "Testing:WindowsMatch:CraneRecordingEnabled";
    /// <summary>Windows の標準試合で得点後の中央戻しを有効にする設定キーです。</summary>
    internal const string GoalCenterPlacementKey = "Testing:WindowsMatch:GoalCenterPlacement";
    /// <summary>Windows の標準試合で審判の正式な配置指令に従うかを指定する設定キーです。</summary>
    internal const string OfficialBallPlacementKey = "Testing:WindowsMatch:OfficialBallPlacement";
    private readonly Dictionary<string, IReadOnlyList<ValueOrigin>> origins = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task ConfigureAsync(
        IConfigurationManager configuration, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = configuration["Testing:Mode"];
        var arguments = new Dictionary<string, ScalarValue>();
        if (mode is not (null or "base" or "comparison" or "match"))
            throw new InvalidOperationException("Unsupported Testing:Mode. Expected base, comparison or match.");
        if (mode is not null)
            arguments.Add("mode", ScalarValue.FromString(mode));

        AppHostYaml yaml = new();
        try
        {
            string path = configuration["AppHostYaml"] is { } file
                ? Path.GetFullPath(file)
                : Path.Combine(AppContext.BaseDirectory, "apphost.yaml");
            var request = new CompositionRequest(path, arguments, new CompositionLimits(), [Path.GetDirectoryName(path)!]);
            var result = await new YamlConfigurationComposer().ComposeAsync(request, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!result.IsSuccess || result.Configuration is not { } resolved ||
                resolved.Instances.Count != 1 || !resolved.Instances.TryGetValue("apphost", out var instance) ||
                instance.Kind != "duck.apphost")
                throw new InvalidDataException();

            yaml.AddSettings(instance.Settings, resolved, "");
            if (Schema.Keys.Any(key => key is not ("Testing:WindowsMatch:HalfTimeSeconds" or WindowsMatchCraneRecordingEnabledKey
                    or GoalCenterPlacementKey or OfficialBallPlacementKey) && !yaml.Data.ContainsKey(key))
                || mode != null && yaml.Data["Testing:Mode"] != mode)
                throw new InvalidDataException();
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException
            or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Invalid AppHost YAML. Check the settings, conditions and limits.");
        }

        // AppHost の既存のプロバイダー順を変えない。明示指定がないときだけ YAML を参照する。
        cancellationToken.ThrowIfCancellationRequested();
        configuration.Sources.Insert(0, yaml);
    }

    private void AddSettings(ConfigValue.Mapping map, ResolvedConfiguration resolved, string prefix)
    {
        if (map.Values.Count == 0)
            throw new InvalidDataException();
        foreach (var (name, node) in map.Values)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Contains(':'))
                throw new InvalidDataException();
            var key = prefix + name;
            if (node is ConfigValue.Mapping child)
            {
                AddSettings(child, resolved, key + ":");
                continue;
            }
            if (node is not ConfigValue.Scalar scalar)
                throw new InvalidDataException();

            Data.Add(key, ConvertSetting(key, scalar.Value));
            var trace = resolved.Values["/instances/apphost/settings/" + key.Replace(':', '/')];
            origins.Add(key, trace.Candidates.Select(candidate => candidate.Origin).ToArray());
        }
    }

    private static string ConvertSetting(string key, ScalarValue value)
    {
        if (!Schema.TryGetValue(key, out var valid) || !valid(value))
            throw new InvalidDataException();
        return value.Kind switch
        {
            ScalarValueKind.Integer => value.Integer.ToString(CultureInfo.InvariantCulture),
            ScalarValueKind.Boolean => value.Boolean ? "true" : "false",
            _ => value.String!
        };
    }

    private static readonly Dictionary<string, Func<ScalarValue, bool>> Schema = new(StringComparer.Ordinal)
    {
        ["Testing:Mode"] = v => v.String is "base" or "comparison" or "match",
        ["Testing:ContainerLifetime:Mode"] = v => v.String is "session" or "persistent",
        [AppHostEffectiveSettings.PlannerKey] = v => AppHostEffectiveSettings.IsSupportedPlanner(v.String),
        ["Testing:Crane:TeamName"] = IsName,
        ["Testing:Crane:TeamColor"] = v => v.String == "YELLOW",
        ["Testing:Simulator:Geometry"] = IsName,
        ["Testing:Simulator:Realism"] = IsName,
        ["Testing:Simulator:IbisTeamColor"] = v => v.String is "yellow" or "blue",
        [AppHostEffectiveSettings.SimulatorPortKey] = v => v.Kind == ScalarValueKind.Integer && v.Integer is >= 1 and <= 65535,
        ["Testing:WindowsMatch:HalfSeconds"] = v => v.Kind == ScalarValueKind.Integer && v.Integer is >= 1 and <= 300,
        ["Testing:WindowsMatch:HalfTimeSeconds"] = v => v.Kind == ScalarValueKind.Integer && v.Integer is >= 0 and <= 60,
        ["Testing:WindowsMatch:CameraCount"] = v => v.Kind == ScalarValueKind.Integer && v.Integer is 1 or 2,
        ["Testing:WindowsMatch:VisionNoise"] = v => v.String is "on" or "coordinates" or "off",
        [WindowsMatchCraneRecordingEnabledKey] = IsBoolean,
        [GoalCenterPlacementKey] = IsBoolean,
        [OfficialBallPlacementKey] = IsBoolean,
        ["Testing:RuntimeHostOnWindows"] = IsBoolean,
        ["Testing:DebugHost:VisionObserverEnabled"] = IsBoolean,
        ["Testing:MatchReadinessOnly"] = IsBoolean,
        ["Testing:MatchRecording:Enabled"] = IsBoolean,
        ["RefereeDriver:Enabled"] = IsBoolean,
        ["MatchController:RequireInPlayProgress"] = IsBoolean,
        ["MatchController:MaximumDuration"] = IsDuration,
        ["MatchController:ReadinessTimeout"] = IsDuration,
    };

    private static bool IsBoolean(ScalarValue value) => value.Kind == ScalarValueKind.Boolean;

    private static bool IsName(ScalarValue value) => !string.IsNullOrEmpty(value.String) &&
        value.String.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool IsDuration(ScalarValue value) =>
        TimeSpan.TryParseExact(value.String, "c", CultureInfo.InvariantCulture, out var duration) && duration > TimeSpan.Zero;

    internal ValueOrigin Origin(string key) => origins[key][^1];

    internal IReadOnlyList<ValueOrigin> OriginsFor(string key) => origins[key];

    IConfigurationProvider IConfigurationSource.Build(IConfigurationBuilder builder) => this;
}
