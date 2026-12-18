using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Configuration.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting;
using Tracker.Core;

namespace Tracker.RuntimeHost;

/// <summary>単体起動の YAML を合成し、既存の上書きより前に一度だけ読み込みます。</summary>
internal sealed class RuntimeHostYaml : ConfigurationProvider, IConfigurationSource
{
    private readonly Dictionary<string, ValueOrigin> origins = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<(int Order, bool IsIncluded)> VisionPortSteps { get; private set; } = [];

    internal static async Task ConfigureAsync(
        HostApplicationBuilder builder, string[] args, CancellationToken cancellationToken = default)
    {
        var configuration = builder.Configuration;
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

        // 従来の JSON 上書き、環境別 JSON、環境変数、CLI の優先順と再読込を維持します。
        var sources = configuration.Sources;
        var json = sources.OfType<JsonConfigurationSource>().First(source => source.Path == "appsettings.json");
        sources.Insert(sources.IndexOf(json), yaml);
        foreach (var source in sources.OfType<JsonConfigurationSource>().ToArray())
        {
            sources[sources.IndexOf(source)] = new RuntimeHostJsonSource(source);
        }
        Validate(configuration);
    }

    private static void Validate(IConfiguration configuration)
    {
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
    }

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
                    || (parent == typeof(TrackerObservationRegion) && expected == typeof(double))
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

    internal ValueOrigin Origin(string key) => origins[key];

    private static string Escape(string name) => name.Replace("~", "~0").Replace("/", "~1");

    IConfigurationProvider IConfigurationSource.Build(IConfigurationBuilder builder) => this;
}
