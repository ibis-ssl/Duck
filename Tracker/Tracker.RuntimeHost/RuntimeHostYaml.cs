using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Configuration.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using Tracker.Core;

namespace Tracker.RuntimeHost;

/// <summary>単体起動の YAML を合成し、既存の上書きより前に一度だけ読み込みます。</summary>
internal sealed class RuntimeHostYaml : ConfigurationProvider, IConfigurationSource
{
    private readonly Dictionary<string, ValueOrigin> origins = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<(int Order, bool IsIncluded)> VisionPortSteps { get; private set; } = [];

    /// <summary>上書き後の起動設定を検証し、選択プロファイルの YAML 設計値と起動時実効値を別々に保持する。</summary>
    internal static async Task<HostApplicationBuilder> CreateBuilderAsync(
        string[] args, CancellationToken cancellationToken = default)
    {
        // 標準ビルダーは生成中に JSON を開く。後から提供元を削除しても、壊れた旧ファイルを避けられない。
        var configuration = new ConfigurationManager();
        if (!OperatingSystem.IsWindows()
            || !string.Equals(Environment.CurrentDirectory, Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase))
        {
            configuration[HostDefaults.ContentRootKey] = Environment.CurrentDirectory;
        }
        configuration.AddEnvironmentVariables("DOTNET_");
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            Configuration = configuration,
            Args = args,
        });

        // 入口は環境変数・引数から決める。合成結果の優先度はその両方より低くする。
        var yamlIndex = configuration.Sources.Count;
        configuration.AddEnvironmentVariables();
        RuntimeHostCommandLine.ApplyOverrides(configuration, args);
        var root = builder.Environment.ContentRootPath;
        var path = configuration["RuntimeYaml"] is { } file
            ? Path.GetFullPath(file, root)
            : Path.Combine(File.Exists(Path.Combine(root, "appsettings.yaml")) ? root : AppContext.BaseDirectory,
                "appsettings.yaml");
        var request = new CompositionRequest(path, new Dictionary<string, ScalarValue>(),
            new CompositionLimits(), [Path.GetDirectoryName(path)!]);
        var result = await new YamlConfigurationComposer().ComposeAsync(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.IsSuccess)
        {
            var code = result.Diagnostics[0].Code;
            if (code is CompositionErrorCode.FileNotFound or CompositionErrorCode.IoError)
            {
                throw new IOException(code.ToString());
            }
            throw new InvalidDataException(code.ToString());
        }

        var resolved = result.Configuration!;
        if (resolved.Instances.Count != 1 || resolved.Instances.Values.Single() is not { Kind: "duck.runtime" } instance
            || instance.Settings.Values.Count == 0)
        {
            throw new InvalidDataException();
        }

        var yaml = new RuntimeHostYaml();
        yaml.AddMapping(instance.Settings, resolved, $"/instances/{Escape(instance.Name)}/settings", "", null);

        configuration.Sources.Insert(yamlIndex, yaml);
        RuntimeHostConfigurationInspection.ValidateVisionPort(configuration);
        var tracker = Validate(configuration);
        var profileName = tracker.EngineSettings.ProfileName;
        builder.Services.AddSingleton(new RuntimeBallModelStartupValues(
            profileName, yaml.ResolveDesignBallModel(profileName), tracker.SelectedWorld!));
        ConfigureHostServices(builder);
        return builder;
    }

    // 空のホストでもログの設定・出力先、計測、開発時のサービス検証は標準起動とそろえる。
    private static void ConfigureHostServices(HostApplicationBuilder builder)
    {
        if (OperatingSystem.IsWindows())
        {
            builder.Logging.AddFilter<EventLogLoggerProvider>(level => level >= LogLevel.Warning);
            builder.Logging.AddEventLog();
        }
        builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"))
            .AddConsole().AddDebug().AddEventSourceLogger()
            .Configure(options => options.ActivityTrackingOptions =
                ActivityTrackingOptions.SpanId | ActivityTrackingOptions.TraceId | ActivityTrackingOptions.ParentId);
        builder.Metrics.AddConfiguration(builder.Configuration.GetSection("Metrics"));
        if (builder.Environment.IsDevelopment())
        {
            builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true,
            }));
        }
    }

    /// <summary>ER-Force単一周期世界の構成・受信送信の値を起動前に検査する。</summary>
    private static TrackerRuntimeResolvedOptions Validate(IConfiguration configuration)
    {
        ValidateRemovedModeSettings(configuration);
        ValidateBallModelShape(configuration);
        var vision = configuration.GetSection(RuntimeVisionReceiverOptions.SectionName).Get<RuntimeVisionReceiverOptions>() ?? new();
        var receive = configuration.GetSection(RuntimeTrackerReceiveOptions.SectionName).Get<RuntimeTrackerReceiveOptions>() ?? new();
        var host = configuration.GetSection(RuntimeHostOptions.SectionName).Get<RuntimeHostOptions>() ?? new();
        var tracker = RuntimeTrackerConfigurationResolver.Resolve(
            configuration.GetSection(RuntimeTrackerOptions.SectionName).Get<RuntimeTrackerOptions>() ?? new(),
            RuntimeTrackerConfigurationResolver.ReadStartupRegion(configuration));
        static bool IsIPv4(string? address) =>
            IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;
        static bool IsOptionalIPv4(string? address) => string.IsNullOrWhiteSpace(address) || IsIPv4(address);

        if (vision.Port is < 1 or > 65535 || (receive.Enabled && receive.Port is < 1 or > 65535)
            || host.OperationLoopIntervalMilliseconds <= 0
            || tracker.PublisherOptions.Port is < 1 or > 65535
            || !IsIPv4(tracker.PublisherOptions.MulticastAddress)
            || (vision.Enabled && (!IsIPv4(vision.MulticastAddress) || !IsIPv4(vision.ListenAddress)
                || !IsOptionalIPv4(vision.InterfaceAddress)))
            || (receive.Enabled && (!IsIPv4(receive.MulticastAddress) || !IsOptionalIPv4(receive.InterfaceAddress))))
        {
            throw new InvalidDataException();
        }

        return tracker;
    }

    /// <summary>起動に採用したプロファイルについて、上書きを含まない YAML の球モデルを解決する。</summary>
    private ErForceBallModel? ResolveDesignBallModel(string profileName)
    {
        using var configuration = new ConfigurationRoot([this]);
        try
        {
            var model = configuration.GetSection($"Tracker:Profiles:{profileName}:ErForceBallModel")
                .Get<RuntimeErForceBallModelOptions>();
            return RuntimeTrackerConfigurationResolver.ResolveSelectedModel(profileName, model);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // 上書きで不足や範囲外を修正した起動は維持し、YAML 単独の有効な設計値だけを未取得とする。
            return null;
        }
    }

    /// <summary>YAML合成結果を型に応じた構成値と来歴へ変換する。</summary>
    private void AddMapping(ConfigValue.Mapping map, ResolvedConfiguration resolved, string pointer,
        string prefix, Type? parent)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in map.Values)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Contains(':') || !names.Add(name))
            {
                throw new InvalidDataException();
            }

            var key = prefix + name;
            if (IsRemovedModeKey(key))
                throw new InvalidDataException(MovedModeMessage);
            var path = $"{pointer}/{Escape(name)}";
            var expected = key switch
            {
                "VisionReceiver" => typeof(RuntimeVisionReceiverOptions),
                "Tracker" => typeof(RuntimeTrackerOptions),
                RuntimeTrackerConfigurationResolver.ObservationRegionKey => typeof(TrackerObservationRegion),
                "Tracker:Receive" => typeof(RuntimeTrackerReceiveOptions),
                "Tracker:Diagnostics" => typeof(Dictionary<string, string>),
                "RuntimeHost" => typeof(RuntimeHostOptions),
                "RuntimeHost:MatchRecording" => typeof(RuntimeMatchRecordingOptions),
                "Logging" => typeof(Dictionary<string, Dictionary<string, string>>),
                _ when parent?.IsGenericType == true && parent.GetGenericTypeDefinition() == typeof(Dictionary<,>)
                    => parent.GetGenericArguments()[1],
                _ => parent?.GetProperty(name)?.PropertyType ?? throw new InvalidDataException()
            };
            expected = Nullable.GetUnderlyingType(expected) ?? expected;
            if (node is ConfigValue.Mapping child && expected.IsClass && expected != typeof(string))
            {
                if (expected == typeof(TrackerObservationRegion) && child.Values.Count == 0)
                {
                    throw new InvalidDataException("Tracker:ObservationRegion が空です。");
                }
                if (expected == typeof(RuntimeErForceBallModelOptions) && child.Values.Count == 0)
                {
                    throw new InvalidDataException("ErForceBallModel は空の設定にせず、3係数を指定してください。");
                }
                AddMapping(child, resolved, path, key + ":", expected);
                continue;
            }

            if (node is not ConfigValue.Scalar scalar)
            {
                throw new InvalidDataException();
            }

            var value = scalar.Value;
            Data.Add(key, value.Kind switch
            {
                ScalarValueKind.Boolean when expected == typeof(bool) => value.Boolean.ToString(),
                ScalarValueKind.Integer when expected == typeof(long) || expected == typeof(int)
                    || ((parent == typeof(TrackerObservationRegion) || parent == typeof(RuntimeErForceBallModelOptions)) && expected == typeof(double))
                    => value.Integer.ToString(CultureInfo.InvariantCulture),
                ScalarValueKind.Double when expected == typeof(double) => value.Double.ToString("R", CultureInfo.InvariantCulture),
                ScalarValueKind.String when expected == typeof(string) => value.String,
                _ => throw new InvalidDataException()
            });
            var trace = resolved.Values[path];
            origins.Add(key, trace.AdoptedFrom);
            if (key == RuntimeHostConfigurationInspection.VisionPortKey)
            {
                VisionPortSteps = trace.Candidates.Select(candidate =>
                    (candidate.Origin.ApplicationOrder, candidate.Origin.IncludePath.Count > 1)).ToArray();
            }
        }
    }

    internal const string MovedModeMessage = "RuntimeHost:TrackingWorld と RuntimeHost:PublicationMode は廃止されました。ER-Forceの定期配信を使用します。設定から削除してください。";

    /// <summary>YAML、環境変数、引数などに残る旧方式の切替設定を起動前に拒否する。</summary>
    internal static void ValidateRemovedModeSettings(IConfiguration configuration)
    {
        if (configuration.GetSection("RuntimeHost").GetChildren().Any(section => IsRemovedModeKey(section.Path)))
            throw new InvalidDataException(MovedModeMessage);
    }

    /// <summary>明示した球モデルには3つのスカラー係数が必要。YAML、引数、環境変数の合成後に検査する。</summary>
    internal static void ValidateBallModelShape(IConfiguration configuration)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { nameof(RuntimeErForceBallModelOptions.RollingDeceleration), nameof(RuntimeErForceBallModelOptions.XyDamping), nameof(RuntimeErForceBallModelOptions.ZDamping) };
        foreach (var profile in configuration.GetSection("Tracker:Profiles").GetChildren())
        foreach (var model in profile.GetChildren().Where(section => string.Equals(section.Key, nameof(RuntimeTrackerProfileOptions.ErForceBallModel), StringComparison.OrdinalIgnoreCase)))
        {
            var coefficients = model.GetChildren().ToArray();
            if (model.Value is not null || coefficients.Length != names.Count
                || coefficients.Any(coefficient => !names.Contains(coefficient.Key) || coefficient.Value is null || coefficient.GetChildren().Any()))
                throw new InvalidDataException("ErForceBallModel には地上減速度・水平・垂直速度倍率の3係数を指定してください。");
        }
    }

    /// <summary>旧方式の切替キーかどうかを設定名の大文字小文字によらず判定する。</summary>
    private static bool IsRemovedModeKey(string key) =>
        string.Equals(key, "RuntimeHost:TrackingWorld", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "RuntimeHost:PublicationMode", StringComparison.OrdinalIgnoreCase);

    internal ValueOrigin Origin(string key) => origins[key];

    private static string Escape(string name) => name.Replace("~", "~0").Replace("/", "~1");

    IConfigurationProvider IConfigurationSource.Build(IConfigurationBuilder builder) => this;
}

/// <summary>起動時に選ばれたプロファイルの設計値と実効値。YAML の明示モデルが不正なら設計値は未取得になる。</summary>
internal sealed record RuntimeBallModelStartupValues(string ProfileName, ErForceBallModel? DesignModel, ErForceBallModel StartupModel);
