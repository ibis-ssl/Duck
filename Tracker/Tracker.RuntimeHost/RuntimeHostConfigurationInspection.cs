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

    internal static (ConfigInspectionKind Kind, string[] HostArguments) Parse(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "config", StringComparison.OrdinalIgnoreCase))
        {
            return (ConfigInspectionKind.None, args);
        }

        return args switch
        {
            [_, "check", .. var forwarded] => (ConfigInspectionKind.Check, forwarded),
            [_, "explain", "--key", VisionPortKey, .. var forwarded] => (ConfigInspectionKind.ExplainPort, forwarded),
            _ => (ConfigInspectionKind.Invalid, []),
        };
    }

    internal static void WriteResult(ConfigInspectionKind kind, HostApplicationBuilder builder, TextWriter output)
    {
        if (kind == ConfigInspectionKind.Check)
        {
            output.WriteLine("RuntimeHost: 設定は有効です。トラッカーは起動していません。");
            return;
        }

        var configuration = (IConfigurationRoot)builder.Configuration;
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
