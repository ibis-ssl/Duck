using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting;

namespace Tracker.RuntimeHost;

/// <summary>単体起動と、通信を開始しない設定確認の呼び出しを区別します。</summary>
internal enum ConfigInspectionKind
{
    None,
    Check,
    ExplainPort,
    Invalid,
}

/// <summary>単体起動の設定確認で、公開を許可した値と出典だけを表示します。</summary>
internal static class RuntimeHostConfigurationInspection
{
    internal const string VisionPortKey = "VisionReceiver:Port";

    private enum OverrideForm
    {
        Unrecognized,
        InlineValue,
        FollowingValue,
    }

    internal static (ConfigInspectionKind Kind, string[] HostArguments) Parse(string[] args)
    {
        if (args.Length == 0 || !IsConfig(args[0]))
        {
            return ContainsMisplacedConfig(args) ? (ConfigInspectionKind.Invalid, []) : (ConfigInspectionKind.None, args);
        }

        (ConfigInspectionKind Kind, string[] HostArguments) invocation = args switch
        {
            [_, "check", .. var forwarded] => (ConfigInspectionKind.Check, forwarded),
            [_, "explain", "--key", VisionPortKey, .. var forwarded] => (ConfigInspectionKind.ExplainPort, forwarded),
            _ => (ConfigInspectionKind.Invalid, []),
        };
        return HasValidOverrides(invocation.HostArguments) ? invocation : (ConfigInspectionKind.Invalid, []);
    }

    private static bool ContainsMisplacedConfig(string[] args)
    {
        var isValue = false;
        for (var i = 0; i < args.Length; i++)
        {
            // 単独の設定値 config は維持するが、確認操作の並びは通常起動に渡さない。
            if (IsConfig(args[i]) && (!isValue || (i + 1 < args.Length && IsInspectionOperation(args[i + 1]))))
            {
                return true;
            }
            isValue = !isValue && ClassifyOverride(args[i], out _) == OverrideForm.FollowingValue;
        }
        return false;
    }

    private static bool HasValidOverrides(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var form = ClassifyOverride(args[i], out var name);
            if (form == OverrideForm.Unrecognized || name.Equals("key", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (form == OverrideForm.FollowingValue)
            {
                if (i + 1 == args.Length || CannotBeFollowingValue(name, args[i + 1]))
                {
                    return false;
                }
                i++;
            }
        }
        return true;
    }

    private static bool IsConfig(string value) => string.Equals(value, "config", StringComparison.OrdinalIgnoreCase);

    private static bool IsInspectionOperation(string value) =>
        string.Equals(value, "check", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "explain", StringComparison.OrdinalIgnoreCase);

    private static bool CannotBeFollowingValue(ReadOnlySpan<char> valueKey, string token)
    {
        var form = ClassifyOverride(token, out var name);
        if (form == OverrideForm.Unrecognized)
        {
            return false;
        }

        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var dashSwitch = token.StartsWith("--", comparison);
        var slashPrefix = token.StartsWith('/');
        var firstSeparator = name.IndexOfAny('/', '\\');
        var colon = name.IndexOf(':');
        var drivePath = !dashSwitch && !slashPrefix && colon == 1 && firstSeparator == 2 && char.IsAsciiLetter(name[0]);
        var hierarchy = colon >= 0 && (firstSeparator < 0 || colon < firstSeparator) && !drivePath;

        // 設定の階層名は、後ろにパスの区切りがあっても前の引数の値にしない。
        if (hierarchy || name.Equals("key", comparison) || name.Equals("profile", comparison)
            || name.Equals("RuntimeYaml", comparison) || name.Equals(HostDefaults.ApplicationKey, comparison)
            || name.Equals(HostDefaults.EnvironmentKey, comparison) || name.Equals(HostDefaults.ContentRootKey, comparison))
        {
            return true;
        }

        if (form != OverrideForm.InlineValue)
        {
            return false; // --literal のような文字列の値は維持する。
        }

        // /設定=値 と区別できる絶対パス、およびパス項目の区切り付き相対パスだけを値にする。
        var absolutePath = drivePath || (slashPrefix && firstSeparator >= 0) || token.StartsWith(@"\\", comparison);
        var pathValue = TakesPath(valueKey) && token.AsSpan(slashPrefix ? 1 : 0).IndexOfAny('/', '\\') >= 0;
        return dashSwitch || (!absolutePath && !pathValue);
    }

    private static bool TakesPath(ReadOnlySpan<char> key)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return key.Equals("RuntimeYaml", comparison) || key.Equals(HostDefaults.ContentRootKey, comparison)
            || key.Equals("Tracker:Diagnostics:DirectoryPath", comparison)
            || key.Equals("RuntimeHost:MatchRecording:DirectoryPath", comparison);
    }

    private static OverrideForm ClassifyOverride(string token, out ReadOnlySpan<char> name)
    {
        var prefixLength = token.StartsWith("--", StringComparison.Ordinal) ? 2 : token.StartsWith('/') ? 1 : 0;
        var body = token.AsSpan(prefixLength);
        var separator = body.IndexOf('=');
        name = separator < 0 ? body : body[..separator];
        if (name.IsWhiteSpace() || (prefixLength == 0 && token.StartsWith('-')))
        {
            return OverrideForm.Unrecognized;
        }

        return separator >= 0 ? OverrideForm.InlineValue
            : prefixLength > 0 ? OverrideForm.FollowingValue : OverrideForm.Unrecognized;
    }

    private static void ValidatePortShape(IConfigurationRoot configuration, string key)
    {
        foreach (var provider in configuration.Providers.Reverse())
        {
            // 採用元に子項目や空の値があれば、下位の値や既定値へ読み替えない。
            var hasValue = provider.TryGet(key, out var value);
            if (provider.GetChildKeys([], key).Any() || (hasValue && string.IsNullOrEmpty(value)))
            {
                throw new InvalidDataException();
            }
            if (hasValue)
            {
                return;
            }
        }
    }

    internal static void ValidateDiagnosticsPort(IConfigurationRoot configuration)
    {
        // コンテナーではこの項目を使わず、常に決まったポートで待ち受ける。
        if (configuration.GetValue<bool>("Testing:ContainerMode"))
        {
            return;
        }

        ValidatePortShape(configuration, RuntimeVisionDiagnosticsHttpService.LoopbackPortKey);
        if (RuntimeVisionDiagnosticsHttpService.ReadLoopbackPort(configuration) is < 1 or > 65535)
        {
            throw new InvalidDataException();
        }
    }

    internal static void WriteResult(ConfigInspectionKind kind, HostApplicationBuilder builder, TextWriter output)
    {
        var configuration = (IConfigurationRoot)builder.Configuration;
        ValidatePortShape(configuration, VisionPortKey);
        if (kind == ConfigInspectionKind.Check)
        {
            output.WriteLine("RuntimeHost: 設定は有効です。トラッカーは起動していません。");
            return;
        }

        var vision = configuration.GetSection(RuntimeVisionReceiverOptions.SectionName).Get<RuntimeVisionReceiverOptions>() ?? new();
        var environmentJson = $"appsettings.{builder.Environment.EnvironmentName}.json";
        var sources = new List<string>();
        var hasValue = false;
        foreach (var provider in configuration.Providers)
        {
            if (!provider.TryGet(VisionPortKey, out var value))
            {
                continue;
            }

            hasValue = value is not null;
            if (provider is RuntimeHostYaml yaml)
            {
                foreach (var (order, isIncluded) in yaml.VisionPortSteps)
                {
                    sources.Add($"{(isIncluded ? "取り込み YAML" : "入口 YAML")}（順番 {order}）");
                }
                continue;
            }

            // ソースを表示名へ変換し、値・ファイル名・環境変数名を出さない。
            var source = provider switch
            {
                JsonConfigurationProvider json when json.Source.Path == "appsettings.json" => "JSON",
                JsonConfigurationProvider json when json.Source.Path == environmentJson => "環境別 JSON",
                EnvironmentVariablesConfigurationProvider => "環境変数",
                CommandLineConfigurationProvider => "起動引数",
                _ => "その他の設定",
            };
            // ホストとアプリの両方にある提供元は、優先される方の位置にだけ表示する。
            sources.Remove(source);
            sources.Add(source);
        }

        if (!hasValue)
        {
            sources.Add("コード既定値");
        }

        output.WriteLine($"{VisionPortKey} = {vision.Port}\n採用元: {sources[^1]}\n適用順: {string.Join(" → ", sources)}");
    }
}
