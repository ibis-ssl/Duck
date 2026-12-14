using Configuration.Composition;

namespace Configuration.Composition.Tests;

/// <summary>実際の YAML ファイルを使い、設定の合成結果と出典、失敗時の診断を検証します。</summary>
public sealed class YamlConfigurationComposerTests
{
    /// <summary>入力辞書が大小文字を区別しなくても、<c>port</c> の指定で <c>Port</c> の既定値が変わらないことを確認します。</summary>
    [Fact]
    public async Task Case_insensitive_arguments_do_not_override_a_differently_cased_default()
    {
        var result = await ComposeCaseSensitivePorts("{ type: int, default: 9000 }");

        var configuration = Assert.IsType<ResolvedConfiguration>(result.Configuration);
        var settings = configuration.Instances["worker"].Settings.Values;
        Assert.Equal(8001L, Assert.IsType<ConfigValue.Scalar>(settings["first"]).Value.Integer);
        Assert.Equal(9000L, Assert.IsType<ConfigValue.Scalar>(settings["second"]).Value.Integer);
    }

    /// <summary>必須の <c>Port</c> に対して <c>port</c> だけを渡すと、未指定として構成を返さないことを確認します。</summary>
    [Fact]
    public async Task Case_insensitive_arguments_do_not_satisfy_a_differently_cased_required_parameter()
    {
        var result = await ComposeCaseSensitivePorts("{ type: int }");

        Assert.Null(result.Configuration);
        Assert.Equal(CompositionErrorCode.InvalidArgument, Assert.Single(result.Diagnostics).Code);
    }

    private static async Task<CompositionResult> ComposeCaseSensitivePorts(string secondDeclaration)
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", $$"""
            version: 1
            parameters:
              port: { type: int }
              Port: {{secondDeclaration}}
            instances:
              - name: worker
                kind: service
                settings:
                  first: { parameter: port }
                  second: { parameter: Port }
            """);
        var arguments = new Dictionary<string, ScalarValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["port"] = ScalarValue.FromInteger(8001)
        };
        return await new YamlConfigurationComposer().ComposeAsync(
            Request(files, "entry.yaml", new CompositionLimits(), arguments), CancellationToken.None);
    }

    /// <summary>空写像を重ねる順序にかかわらず、残ったポート番号とその出典だけを記録することを確認します。</summary>
    /// <param name="first">先に適用する子ファイルのネットワーク設定。</param>
    /// <param name="second">後から適用する入口ファイルのネットワーク設定。</param>
    /// <param name="expectedSource">ポート番号を指定したファイル名。</param>
    [Theory]
    [InlineData("{ port: 80 }", "{}", "base.yaml")]
    [InlineData("{}", "{ port: 80 }", "entry.yaml")]
    public async Task Tracks_only_final_mapping_leaves_regardless_of_empty_mapping_order(
        string first, string second, string expectedSource)
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("base.yaml", NetworkSettings(first));
        files.Write("entry.yaml", NetworkSettings(second) + "\nincludes: [{ file: base.yaml }]");

        var configuration = Assert.IsType<ResolvedConfiguration>((await Compose(files, "entry.yaml")).Configuration);
        var network = Assert.IsType<ConfigValue.Mapping>(configuration.Instances["worker"].Settings.Values["network"]);
        Assert.Equal(80L, Assert.IsType<ConfigValue.Scalar>(network.Values["port"]).Value.Integer);
        Assert.False(configuration.Values.ContainsKey("/instances/worker/settings/network"));
        var port = configuration.Values["/instances/worker/settings/network/port"];
        Assert.Equal(network.Values["port"], port.AdoptedValue);
        Assert.Equal(expectedSource, Path.GetFileName(port.AdoptedFrom.File));
        Assert.Equal(port.AdoptedFrom, Assert.Single(port.Candidates).Origin);
    }

    /// <summary>空写像同士を合成すると、空の設定と両方の出典が残り、後の指定を採用することを確認します。</summary>
    [Fact]
    public async Task Preserves_both_origins_when_the_merged_mapping_stays_empty()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("base.yaml", NetworkSettings("{}"));
        files.Write("entry.yaml", NetworkSettings("{}") + "\nincludes: [{ file: base.yaml }]");

        var configuration = Assert.IsType<ResolvedConfiguration>((await Compose(files, "entry.yaml")).Configuration);
        var network = Assert.IsType<ConfigValue.Mapping>(configuration.Instances["worker"].Settings.Values["network"]);
        Assert.Empty(network.Values);
        var trace = configuration.Values["/instances/worker/settings/network"];
        Assert.Equal(network, trace.AdoptedValue);
        Assert.Equal(new[] { "base.yaml", "entry.yaml" }, trace.Candidates.Select(c => Path.GetFileName(c.Origin.File)));
        Assert.Equal(trace.Candidates[1].Origin, trace.AdoptedFrom);
    }

    private static string NetworkSettings(string mapping) => $"""
        version: 1
        instances:
          - name: worker
            kind: service
            settings:
              network: {mapping}
        """;

    /// <summary>正しい取り込みの後でも、真の条件で存在しない子を開いたら部分構成を返さないことを確認します。</summary>
    [Fact]
    public async Task Opens_a_missing_child_only_if_the_condition_is_true()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", """
            version: 1
            includes:
              - file: child.yaml
              - file: missing.yaml
                when: 'true'
            """);
        files.Write("child.yaml", "version: 1\n");
        var result = await Compose(files, "entry.yaml");
        Assert.Null(result.Configuration);
        Assert.Equal(CompositionErrorCode.FileNotFound, Assert.Single(result.Diagnostics).Code);
    }

    /// <summary>文書内の入れ子が深さの上限を超えると、構成を返さず上限超過を通知することを確認します。</summary>
    [Fact]
    public async Task Rejects_excessive_structure_depth_before_loading_the_document()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\ninstances: [[[[]]]]\n");
        var result = await Compose(files, "entry.yaml", new CompositionLimits(MaximumValueDepth: 2));
        Assert.Null(result.Configuration);
        Assert.Equal(CompositionErrorCode.ValueLimitExceeded, Assert.Single(result.Diagnostics).Code);
    }

    /// <summary>同じ子を異なる引数で二度取り込んでも循環とせず、同値の上書きを含む全候補と出典を適用順に残すことを確認します。</summary>
    [Fact]
    public async Task Reuses_one_child_with_distinct_arguments_and_keeps_equal_candidates()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", """
            version: 1
            parameters:
              first: { type: int, default: 8000 }
              next: { type: int, default: 8001 }
            includes:
              - file: parts/base.yaml
                args: { port: { parameter: first } }
              - file: parts/base.yaml
                args: { port: { parameter: next } }
            instances:
              - name: worker
                kind: service
                settings: { port: 8001 }
            """);
        files.Write("parts/base.yaml", """
            version: 1
            parameters:
              port: { type: int }
            instances:
              - name: worker
                kind: service
                settings: { port: { parameter: port }, enabled: true }
            """);

        var configuration = Assert.IsType<ResolvedConfiguration>((await Compose(files, "entry.yaml")).Configuration);
        var port = configuration.Values["/instances/worker/settings/port"];
        Assert.Equal(new long[] { 8000, 8001, 8001 },
            port.Candidates.Select(c => Assert.IsType<ConfigValue.Scalar>(c.Value).Value.Integer));
        var origins = port.Candidates.Select(c => c.Origin).ToArray();
        Assert.Equal(new[] { "base.yaml", "base.yaml", "entry.yaml" }, origins.Select(o => Path.GetFileName(o.File)));
        Assert.Equal(new[] { 7, 7, 13 }, origins.Select(o => o.Line));
        Assert.All(origins, o => Assert.True(o.Column > 0));
        Assert.Equal(new[] { "entry.yaml", "base.yaml" }, origins[0].IncludePath.Select(Path.GetFileName));
        Assert.True(origins[0].ApplicationOrder < origins[1].ApplicationOrder);
        Assert.True(origins[1].ApplicationOrder < origins[2].ApplicationOrder);
        Assert.Equal(origins[2], port.AdoptedFrom);
        Assert.Equal(new[] { 6, 8 }, configuration.Includes.Select(i => i.Line));
        Assert.Equal(2, configuration.Sources.Count);
        Assert.True(Assert.IsType<ConfigValue.Scalar>(configuration.Instances["worker"].Settings.Values["enabled"]).Value.Boolean);
    }

    /// <summary>入口と子のノード数を通算し、合計が上限を超えると構成を返さないことを確認します。</summary>
    [Fact]
    public async Task Counts_yaml_nodes_across_the_entire_request()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes: [{ file: child.yaml }]\n");
        files.Write("child.yaml", "version: 1\n");
        var result = await Compose(files, "entry.yaml", new CompositionLimits(MaximumValues: 8));
        Assert.Null(result.Configuration);
        Assert.Equal(CompositionErrorCode.ValueLimitExceeded, Assert.Single(result.Diagnostics).Code);
    }

    /// <summary>写像の合成キーや、アンカーまたはタグの付いたキーを拒否することを確認します。</summary>
    /// <param name="setting">未対応のキー表現を含む設定項目。</param>
    [Theory]
    [InlineData("<<: { port: 8001 }")]
    [InlineData("&anchor port: 8001")]
    [InlineData("!!str port: 8001")]
    public async Task Rejects_unsupported_mapping_keys(string setting)
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", $"version: 1\ninstances:\n  - name: worker\n    kind: service\n    settings:\n      {setting}\n");
        var result = await Compose(files, "entry.yaml");
        Assert.Null(result.Configuration);
        Assert.NotEmpty(result.Diagnostics);
    }

    /// <summary>入口の整数引数で子のポート番号だけを上書きし、有効フラグと上書き前後の出典が残ることを確認します。</summary>
    [Fact]
    public async Task Reads_typed_yaml_and_tracks_composition_candidates_and_sources()
    {
        var fixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures", "TypedArguments");
        var result = await new YamlConfigurationComposer().ComposeAsync(
            new CompositionRequest(
                Path.Combine(fixtureRoot, "entry.yaml"),
                new Dictionary<string, ScalarValue> { ["entryPort"] = ScalarValue.FromInteger(8001) },
                new CompositionLimits(),
                [fixtureRoot]),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        var configuration = Assert.IsType<ResolvedConfiguration>(result.Configuration);
        var worker = configuration.Instances["worker"];
        var settings = Assert.IsType<ConfigValue.Mapping>(worker.Settings);
        Assert.Equal(8001L, Assert.IsType<ConfigValue.Scalar>(settings.Values["port"]).Value.Integer);
        Assert.True(Assert.IsType<ConfigValue.Scalar>(settings.Values["enabled"]).Value.Boolean);

        var port = configuration.Values["/instances/worker/settings/port"];
        Assert.Equal(8001L, Assert.IsType<ConfigValue.Scalar>(port.AdoptedValue).Value.Integer);
        Assert.Equal(2, port.Candidates.Count);
        Assert.Equal(8000L, Assert.IsType<ConfigValue.Scalar>(port.Candidates[0].Value).Value.Integer);
        Assert.Equal(8001L, Assert.IsType<ConfigValue.Scalar>(port.Candidates[1].Value).Value.Integer);
        Assert.EndsWith(Path.Combine("parts", "base.yaml"), port.Candidates[0].Origin.File, StringComparison.Ordinal);
        Assert.EndsWith("entry.yaml", port.AdoptedFrom.File, StringComparison.Ordinal);
        Assert.True(port.Candidates[0].Origin.Line > 0);
        Assert.True(port.AdoptedFrom.Line > 0);
        Assert.Single(configuration.Includes);
        Assert.Equal(2, configuration.Sources.Count);
    }

    /// <summary>子の整数を入口で文字列に置き換えると、型不一致となり途中の構成も返さないことを確認します。</summary>
    [Fact]
    public async Task Rejects_type_mismatch_without_returning_partial_configuration()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: child.yaml\ninstances:\n  - name: worker\n    kind: service\n    settings: { port: \"8001\" }\n");
        files.Write("child.yaml", "version: 1\ninstances:\n  - name: worker\n    kind: service\n    settings: { port: 8000 }\n");

        var result = await Compose(files, "entry.yaml");

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.TypeMismatch);
    }

    /// <summary><c>when: false</c> が付いた取り込みでは、子を開かず、除外の記録だけを返すことを確認します。</summary>
    [Fact]
    public async Task Skips_missing_child_for_false_condition()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: missing.yaml\n    when: false\n");

        var result = await Compose(files, "entry.yaml");

        var config = Assert.IsType<ResolvedConfiguration>(result.Configuration);
        Assert.Single(config.Sources);
        var decision = Assert.Single(config.Includes);
        Assert.False(decision.ConditionResult);
        Assert.Empty(decision.IncludedFile);
        Assert.Equal(3, decision.Line);
    }

    /// <summary>子が入口を再び取り込む場合、循環を検出して構成を返さないことを確認します。</summary>
    [Fact]
    public async Task Rejects_include_cycle_without_returning_partial_configuration()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: child.yaml\n");
        files.Write("child.yaml", "version: 1\nincludes:\n  - file: entry.yaml\n");

        var result = await Compose(files, "entry.yaml");

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.IncludeCycle);
    }

    /// <summary>相対パスで許可ディレクトリの外を指す場合、実在するファイルでも取り込まないことを確認します。</summary>
    [Fact]
    public async Task Rejects_include_outside_allowed_root()
    {
        using var files = new TemporaryConfigurationFiles();
        var outsideName = Path.GetFileName(files.Root) + "-outside.yaml";
        files.OutsideName = outsideName;
        files.Write("entry.yaml", $"version: 1\nincludes:\n  - file: ../{outsideName}\n");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(files.Root)!, outsideName), "version: 1\n");

        var result = await Compose(files, "entry.yaml");

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.IncludeOutsideAllowedRoot);
    }

    /// <summary>読込上限が一件なら入口だけで枠を使い切り、子を取り込むと構成を返さないことを確認します。</summary>
    [Fact]
    public async Task Rejects_file_limit_without_returning_partial_configuration()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: child.yaml\n");
        files.Write("child.yaml", "version: 1\n");

        var result = await Compose(files, "entry.yaml", new CompositionLimits(MaximumFiles: 1));

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.FileCountExceeded);
    }

    /// <summary>取り込みの深さ、合計バイト数、単一ファイルのバイト数、ノード数の各上限を超えると、構成を返さず、対応する診断を返すことを確認します。</summary>
    [Fact]
    public async Task Rejects_depth_byte_and_node_limits_without_returning_partial_configuration()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: child.yaml\n");
        files.Write("child.yaml", "version: 1\n");

        var depthResult = await Compose(files, "entry.yaml", new CompositionLimits(MaximumDepth: 0));
        var totalBytesResult = await Compose(files, "entry.yaml", new CompositionLimits(MaximumTotalBytes: 1));
        var fileBytesResult = await Compose(files, "entry.yaml", new CompositionLimits(MaximumFileBytes: 1));
        var valuesResult = await Compose(files, "entry.yaml", new CompositionLimits(MaximumValues: 1));

        Assert.Null(depthResult.Configuration);
        Assert.Contains(depthResult.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.DepthLimitExceeded);
        Assert.Null(totalBytesResult.Configuration);
        Assert.Contains(totalBytesResult.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.TotalBytesExceeded);
        Assert.Null(fileBytesResult.Configuration);
        Assert.Contains(fileBytesResult.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.FileTooLarge);
        Assert.Null(valuesResult.Configuration);
        Assert.Contains(valuesResult.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.ValueLimitExceeded);
    }

    /// <summary>子の引数が親の引数を明示的に参照した場合、親に渡した整数が子の設定に反映されることを確認します。</summary>
    [Fact]
    public async Task Passes_only_explicitly_referenced_parent_arguments_to_child_parameters()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nparameters:\n  port: { type: int }\nincludes:\n  - file: child.yaml\n    args:\n      port: { parameter: port }\n");
        files.Write("child.yaml", "version: 1\nparameters:\n  port: { type: int }\ninstances:\n  - name: worker\n    kind: service\n    settings: { port: { parameter: port } }\n");

        var result = await new YamlConfigurationComposer().ComposeAsync(
            Request(files, "entry.yaml", new CompositionLimits(), new Dictionary<string, ScalarValue> { ["port"] = ScalarValue.FromInteger(8001) }),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        var settings = Assert.IsType<ConfigValue.Mapping>(result.Configuration!.Instances["worker"].Settings);
        Assert.Equal(8001L, Assert.IsType<ConfigValue.Scalar>(settings.Values["port"]).Value.Integer);
    }

    /// <summary>開始前に取消を要求すると、構成を返さず取消の診断を返すことを確認します。</summary>
    [Fact]
    public async Task Reports_cancellation_without_returning_partial_configuration()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\n");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await new YamlConfigurationComposer().ComposeAsync(
            Request(files, "entry.yaml", new CompositionLimits()), cancellation.Token);

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.Cancelled);
    }

    /// <summary>同じ写像で同一キーを二度指定すると、値が同じでも重複として拒否することを確認します。</summary>
    [Fact]
    public async Task Rejects_duplicate_yaml_keys()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nversion: 1\n");

        var result = await Compose(files, "entry.yaml");

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.DuplicateKey);
    }

    /// <summary>整数型の入口引数に数字の文字列を渡しても、暗黙変換せず型不一致を返すことを確認します。</summary>
    [Fact]
    public async Task Rejects_request_argument_type_mismatch()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nparameters:\n  port: { type: int }\n");

        var result = await new YamlConfigurationComposer().ComposeAsync(
            Request(files, "entry.yaml", new CompositionLimits(), new Dictionary<string, ScalarValue> { ["port"] = ScalarValue.FromString("8001") }),
            CancellationToken.None);

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.TypeMismatch);
    }

    /// <summary>実 YAML で親の引数の上書き、スカラー比較、算術および論理演算を評価して子を取り込みます。</summary>
    [Theory]
    [InlineData("enabled && port >= 8000")]
    [InlineData("port + 1 == 8002 && -port < 0")]
    [InlineData("port % 2 == 1 && port / 2 == 4000 && 2 * (port - 8000) == 2")]
    [InlineData("0.5 + gain == 2.0 && gain / 2.0 == 0.75")]
    [InlineData("name == \"日本語\" && !false")]
    [InlineData("true || 1 / 0 > 0")]
    [InlineData("1 / 0 > 0 || true")]
    public async Task Selects_child_using_resolved_arguments(string expression)
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", $$"""
            version: 1
            parameters:
              enabled: { type: bool, default: true }
              port: { type: int, default: 1 }
              gain: { type: double, default: 1.5 }
              name: { type: string, default: "日本語" }
            includes:
              - file: child.yaml
                when: '{{expression}}'
            """);
        files.Write("child.yaml", NetworkSettings("{}"));
        var request = Request(files, "entry.yaml", new CompositionLimits(),
            new Dictionary<string, ScalarValue> { ["port"] = ScalarValue.FromInteger(8001) });
        var result = await new YamlConfigurationComposer().ComposeAsync(request, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Diagnostics.FirstOrDefault()?.ToString());
        var configuration = result.Configuration!;
        Assert.True(Assert.Single(configuration.Includes).ConditionResult);
        Assert.Equal(2, configuration.Sources.Count);
        Assert.Contains("worker", configuration.Instances.Keys);
    }

    /// <summary>構文・型・実行エラーと未許可の式は既に読み込んだ値や機密を含む診断を返しません。</summary>
    [Theory]
    [InlineData("secretKey")]
    [InlineData("false && secretKey")]
    [InlineData("true || 1 == \"secretKey\"")]
    [InlineData("1 == ")]
    [InlineData("1")]
    [InlineData("1 / 0 > 0")]
    [InlineData("9223372036854775807 + 1 < 0")]
    [InlineData("1.0 / 0.0 > 0.0")]
    [InlineData("1e308 * 1e308 > 0.0")]
    [InlineData("1 == 1.0")]
    [InlineData("size(\"secretKey\") > 0")]
    [InlineData("\"secretKey\" + \"!\" == \"x\"")]
    [InlineData("[1].exists(x, x == 1)")]
    public async Task Invalid_condition_returns_only_a_safe_diagnostic(string expression)
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("secretKey.yaml", $"version: 1\nincludes:\n  - file: first.yaml\n  - file: missing.yaml\n    when: '{expression}'\n");
        files.Write("first.yaml", NetworkSettings("{}"));
        var result = await Compose(files, "secretKey.yaml");
        Assert.Null(result.Configuration);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.True(diagnostic.Code is CompositionErrorCode.InvalidCondition or CompositionErrorCode.UnsupportedCondition);
        Assert.Equal(5, diagnostic.Line);
        Assert.DoesNotContain("secretKey", diagnostic.ToString());
    }

    /// <summary>親と子の予算は独立させず、偽の場合や短絡する枝でも上限超過を隠しません。</summary>
    [Fact]
    public async Task Nested_conditions_share_the_request_budget()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: child.yaml\n    when: '1 == 1'\n");
        files.Write("child.yaml", "version: 1\nincludes:\n  - file: missing.yaml\n    when: 'false && true'\n");
        var limited = await Compose(files, "entry.yaml", new CompositionLimits { MaximumConditionCost = 5 });
        Assert.Null(limited.Configuration);
        Assert.Equal(CompositionErrorCode.ConditionLimitExceeded, Assert.Single(limited.Diagnostics).Code);
        var exact = await Compose(files, "entry.yaml", new CompositionLimits { MaximumConditionCost = 6 });
        Assert.Equal(new bool?[] { false, true }, exact.Configuration!.Includes.Select(x => x.ConditionResult));
    }

    /// <summary>条件が偽でも親に記述した取り込み先の形式は検証します。</summary>
    [Fact]
    public async Task False_still_requires_a_relative_file_name()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: /missing.yaml\n    when: false\n");
        var result = await Compose(files, "entry.yaml");
        Assert.Null(result.Configuration);
        Assert.Equal(CompositionErrorCode.InvalidStructure, Assert.Single(result.Diagnostics).Code);
    }

    /// <summary>台数と用途を組み合わせ、取り込みの選択と除外の境界を確認します。</summary>
    [Theory]
    [InlineData(3, "comparison", false)]
    [InlineData(4, "comparison", true)]
    [InlineData(3, "normal", false)]
    [InlineData(4, "normal", false)]
    public async Task Camera_mode_selects_only_the_comparison_input(int cameras, string mode, bool selected)
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", """
            version: 1
            parameters:
              cameraCount: { type: int }
              mode: { type: string }
            includes:
              - file: comparison.yaml
                when: 'cameraCount >= 4 && mode == "comparison"'
            """);
        files.Write("comparison.yaml", NetworkSettings("{}"));
        var request = Request(files, "entry.yaml", new CompositionLimits(),
            new Dictionary<string, ScalarValue>
            {
                ["cameraCount"] = ScalarValue.FromInteger(cameras),
                ["mode"] = ScalarValue.FromString(mode)
            });
        var result = await new YamlConfigurationComposer().ComposeAsync(request, CancellationToken.None);
        var config = Assert.IsType<ResolvedConfiguration>(result.Configuration);
        Assert.Equal(selected, Assert.Single(config.Includes).ConditionResult);
        Assert.Equal(selected, config.Instances.ContainsKey("worker"));
    }

    /// <summary>単一式の長さ、文字列バイト数、節点数、深さを短絡する枝でも制限します。</summary>
    [Fact]
    public async Task Rejects_excessive_expression_shapes()
    {
        using var files = new TemporaryConfigurationFiles();
        foreach (var expression in new[]
        {
            "false" + new string(' ', 4092),
            "false && \"" + new string('あ', 86) + "\" == \"\"",
            string.Join(" && ", Enumerable.Repeat("true", 34)),
            string.Concat(Enumerable.Repeat("!(", 17)) + "true" + new string(')', 17)
        })
        {
            files.Write("entry.yaml", $"version: 1\nincludes:\n  - file: missing.yaml\n    when: '{expression}'\n");
            var result = await Compose(files, "entry.yaml");
            Assert.Null(result.Configuration);
            Assert.Equal(CompositionErrorCode.ConditionLimitExceeded, Assert.Single(result.Diagnostics).Code);
        }
    }

    /// <summary>短絡する条件でも取消済みの要求からは設定を得られません。</summary>
    [Fact]
    public async Task Cancellation_is_not_a_false_decision()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: missing.yaml\n    when: 'false && true'\n");
        var result = await new YamlConfigurationComposer().ComposeAsync(Request(files, "entry.yaml", new CompositionLimits()),
            new CancellationToken(canceled: true));
        Assert.Null(result.Configuration);
        Assert.Equal(CompositionErrorCode.Cancelled, Assert.Single(result.Diagnostics).Code);
    }

    /// <summary>同じ合成器を再利用しても要求間で予算を共有せず、UTF-8 で文字列の大きさを数えます。</summary>
    [Fact]
    public async Task String_cost_is_per_reference_and_resets_for_each_request()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", """
            version: 1
            parameters:
              key: { type: string, default: "例" }
            includes:
              - file: missing.yaml
                when: 'key != "例"'
            """);
        var composer = new YamlConfigurationComposer();
        foreach (int limit in new[] { 9, 8, 9 })
        {
            var request = Request(files, "entry.yaml", new CompositionLimits { MaximumConditionCost = limit });
            var result = await composer.ComposeAsync(request, CancellationToken.None);
            if (limit == 9)
                Assert.False(Assert.Single(result.Configuration!.Includes).ConditionResult);
            else
            {
                Assert.Null(result.Configuration);
                Assert.Equal(CompositionErrorCode.ConditionLimitExceeded, Assert.Single(result.Diagnostics).Code);
            }
        }
    }

    /// <summary>条件がない既存文書は条件用の予算がゼロでも取り込み、判定は未指定とします。</summary>
    [Fact]
    public async Task Unconditional_include_needs_no_condition_budget()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes: [{ file: first.yaml }]\n");
        files.Write("first.yaml", NetworkSettings("{}"));
        var result = await Compose(files, "entry.yaml", new CompositionLimits { MaximumConditionCost = 0 });
        Assert.Null(Assert.Single(result.Configuration!.Includes).ConditionResult);
    }

    private static Task<CompositionResult> Compose(TemporaryConfigurationFiles files, string entry, CompositionLimits? limits = null) =>
        new YamlConfigurationComposer().ComposeAsync(Request(files, entry, limits ?? new CompositionLimits()), CancellationToken.None).AsTask();

    private static CompositionRequest Request(
        TemporaryConfigurationFiles files,
        string entry,
        CompositionLimits limits,
        IReadOnlyDictionary<string, ScalarValue>? arguments = null) =>
        new(Path.Combine(files.Root, entry), arguments ?? new Dictionary<string, ScalarValue>(), limits, [files.Root]);

    private sealed class TemporaryConfigurationFiles : IDisposable
    {
        public TemporaryConfigurationFiles()
        {
            Root = Path.Combine(Path.GetTempPath(), "configuration-composition-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }
        public string? OutsideName { get; set; }

        public void Write(string path, string content)
        {
            var fullPath = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
        }

        public void Dispose()
        {
            Directory.Delete(Root, recursive: true);
            var outside = OutsideName is null ? null : Path.Combine(Path.GetDirectoryName(Root)!, OutsideName);
            if (outside is not null && File.Exists(outside)) File.Delete(outside);
        }
    }
}
