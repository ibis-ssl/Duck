using System.Globalization;
using Aspire.Hosting;
using Configuration.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;

namespace Duck.Testing.AppHost;

/// <summary>資源を登録せずに、開発用の設定を検査して許可した項目の出典を表示します。</summary>
internal sealed class AppHostConfigurationInspection
{
    private const string Usage =
        "AppHost: config check または config explain --key Testing:Simulator:IbisPort|Testing:Crane:Planner を先頭に置き、設定引数には値を指定してください。";

    private readonly string? key;
    private readonly string[] settings;
    private readonly bool valid;

    private AppHostConfigurationInspection(string? key, string[] settings, bool valid = true)
        => (this.key, this.settings, this.valid) = (key, settings, valid);

    private enum OverrideForm { Invalid, InlineValue, FollowingValue }

    internal static AppHostConfigurationInspection? Parse(string[] args)
    {
        if (args.Length > 0 && IsConfig(args[0]))
        {
            var inspection = args switch
            {
                [_, "check", .. var settings] => new AppHostConfigurationInspection(null, settings),
                [_, "explain", "--key", AppHostEffectiveSettings.SimulatorPortKey or AppHostEffectiveSettings.PlannerKey,
                    .. var settings] => new AppHostConfigurationInspection(args[3], settings),
                _ => InvalidInvocation()
            };
            return HasValidOverrides(inspection.settings) ? inspection : InvalidInvocation();
        }

        var isValue = false;
        for (var i = 0; i < args.Length; i++)
        {
            // 設定の値が config でも許可し、確認コマンドの並びは通常起動に渡しません。
            if (IsConfig(args[i]) && (!isValue || i + 1 < args.Length && IsOperation(args[i + 1])))
                return InvalidInvocation();
            isValue = !isValue && ClassifyOverride(args[i], out _) == OverrideForm.FollowingValue;
        }
        return null;
    }

    private static AppHostConfigurationInspection InvalidInvocation() => new(null, [], valid: false);

    private static bool IsConfig(string token) => string.Equals(token, "config", StringComparison.OrdinalIgnoreCase);

    private static bool IsOperation(string token) =>
        string.Equals(token, "check", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "explain", StringComparison.OrdinalIgnoreCase);

    private static bool HasValidOverrides(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var form = ClassifyOverride(args[i], out var name);
            if (form == OverrideForm.Invalid || name.Equals("key", StringComparison.OrdinalIgnoreCase))
                return false;
            if (form == OverrideForm.FollowingValue &&
                (++i == args.Length || LooksLikeInspectionSetting(args[i])))
                return false;
        }
        return true;
    }

    private static bool LooksLikeInspectionSetting(string token)
    {
        if (token.StartsWith("--", StringComparison.Ordinal))
            return true;

        // /tmp/path のような値は許し、確認に関係する設定だけは値として飲み込まないようにします。
        if (ClassifyOverride(token, out var name) == OverrideForm.Invalid)
            return false;

        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return name.Equals("key", comparison) ||
            name.Equals("AppHostYaml", comparison) ||
            name.Equals("Testing:Mode", comparison) ||
            name.Equals("Testing:RuntimeHostOnWindows", comparison) ||
            name.Equals(AppHostEffectiveSettings.SimulatorPortKey, comparison) ||
            name.StartsWith(AppHostEffectiveSettings.SimulatorPortKey + ":", comparison) ||
            name.Equals(AppHostEffectiveSettings.PlannerKey, comparison) ||
            name.StartsWith(AppHostEffectiveSettings.PlannerKey + ":", comparison);
    }

    private static OverrideForm ClassifyOverride(string token, out ReadOnlySpan<char> name)
    {
        var prefixLength = token.StartsWith("--", StringComparison.Ordinal) ? 2 : token.StartsWith('/') ? 1 : 0;
        var body = token.AsSpan(prefixLength);
        var separator = body.IndexOf('=');
        name = separator < 0 ? body : body[..separator];
        if (name.IsWhiteSpace() || name.StartsWith("-", StringComparison.Ordinal) ||
            name.Trim().Length != name.Length)
            return OverrideForm.Invalid;
        return separator >= 0 ? OverrideForm.InlineValue
            : prefixLength > 0 ? OverrideForm.FollowingValue : OverrideForm.Invalid;
    }

    internal async Task<int> RunFromConsoleAsync()
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            return await RunAsync(Console.Out, Console.Error, cancellation.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    internal async Task<int> RunAsync(TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!valid)
        {
            error.WriteLine(Usage);
            return 2;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 通常と同じ設定を構成します。ダッシュボードの秘密情報生成、資源登録、Build は行いません。
            var builder = new DistributedApplicationBuilder(new DistributedApplicationOptions
            {
                Args = settings,
                DisableDashboard = true,
            });
            using var configuration = builder.Configuration;
            await AppHostYaml.ConfigureAsync(configuration, cancellationToken);

            var settingsRoot = (IConfigurationRoot)configuration;
            var port = AppHostEffectiveSettings.ReadSimulatorPort(
                ReadEffectiveScalar(settingsRoot, AppHostEffectiveSettings.SimulatorPortKey));
            var planner = ReadEffectiveScalar(settingsRoot, AppHostEffectiveSettings.PlannerKey);
            if (!AppHostEffectiveSettings.IsSupportedPlanner(planner))
                throw new InvalidDataException();
            if (!bool.TryParse(configuration["Testing:RuntimeHostOnWindows"], out var windowsRuntime))
                throw new InvalidDataException();
            if (windowsRuntime)
                AppHostEffectiveSettings.ValidateWindowsProfile(configuration["Testing:Mode"]!, planner!);

            var result = key is null
                ? "AppHost: YAML と対象設定は有効です。試合は起動していません。"
                : Describe(settingsRoot, key,
                    key == AppHostEffectiveSettings.SimulatorPortKey ? port.ToString(CultureInfo.InvariantCulture) : planner!);
            cancellationToken.ThrowIfCancellationRequested();
            output.WriteLine(result);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("AppHost: 設定の確認を中止しました。");
            return 130;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException or FormatException)
        {
            error.WriteLine("AppHost: 設定を確認できません。YAML、型、上限、上書き指定を確認してください。");
            return 2;
        }
        catch (Exception)
        {
            error.WriteLine("AppHost: 設定の確認を実行できません。");
            return 1;
        }
    }

    private static string? ReadEffectiveScalar(IConfigurationRoot configuration, string key)
    {
        foreach (var provider in configuration.Providers.Reverse())
        {
            // 採用元に子キーがあれば、同じ元に単一値もあっても構造が異常です。
            if (provider.GetChildKeys([], key).Any())
                throw new InvalidDataException();
            if (provider.TryGet(key, out var value))
                return value;
        }
        return null;
    }

    private static string Describe(IConfigurationRoot configuration, string key, string value)
    {
        var sources = new List<string>();
        var showValue = false;
        foreach (var provider in configuration.Providers)
        {
            if (!provider.TryGet(key, out _))
                continue;
            if (provider is AppHostYaml yaml)
            {
                sources.AddRange(yaml.OriginsFor(key).Select(DescribeYamlOrigin));
                showValue = true;
                continue;
            }

            // 設定の情報が漏れないよう、出典の種類だけを示します。
            var source = provider switch
            {
                JsonConfigurationProvider json when json.Source.Path == "appsettings.json" => "JSON",
                JsonConfigurationProvider json when json.Source.Path?.StartsWith("appsettings.", StringComparison.Ordinal) == true => "環境別 JSON",
                EnvironmentVariablesConfigurationProvider => "環境変数",
                CommandLineConfigurationProvider => "起動引数",
                _ => null
            };
            showValue = source is not null;
            source ??= "その他の設定";
            // Aspire が同じ種類の設定を複数回提供する場合は、最終位置を示します。
            sources.Remove(source);
            sources.Add(source);
        }

        return string.Join(Environment.NewLine, $"{key} = {(showValue ? value : "(非表示)")}", $"採用元: {sources[^1]}",
            $"適用順: {string.Join(" → ", sources)}");
    }

    private static string DescribeYamlOrigin(ValueOrigin origin)
    {
        var file = Path.GetFileName(origin.File);
        var kind = origin.IncludePath.Count > 1 ? "取り込み YAML" : "入口 YAML";
        // 記述元の名前は同梱する公開済みの3ファイルだけを許します。
        if (file is "apphost.yaml" or "apphost-simulation.yaml" or "apphost-match.yaml" &&
            string.Equals(origin.File, Path.Combine(AppContext.BaseDirectory, file),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return $"{kind} {file}（順番 {origin.ApplicationOrder}）";
        return $"{kind}（順番 {origin.ApplicationOrder}）";
    }
}
