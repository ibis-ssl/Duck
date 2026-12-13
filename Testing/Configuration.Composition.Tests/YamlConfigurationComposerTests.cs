using Configuration.Composition;

namespace Configuration.Composition.Tests;

public sealed class YamlConfigurationComposerTests
{
    [Fact]
    public async Task Case_insensitive_arguments_do_not_override_a_differently_cased_default()
    {
        var result = await ComposeCaseSensitivePorts("{ type: int, default: 9000 }");

        var configuration = Assert.IsType<ResolvedConfiguration>(result.Configuration);
        var settings = configuration.Instances["worker"].Settings.Values;
        Assert.Equal(8001L, Assert.IsType<ConfigValue.Scalar>(settings["first"]).Value.Integer);
        Assert.Equal(9000L, Assert.IsType<ConfigValue.Scalar>(settings["second"]).Value.Integer);
    }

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

    [Fact]
    public async Task Rejects_a_quoted_true_condition_even_after_a_valid_include()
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
        Assert.Equal(CompositionErrorCode.UnsupportedCondition, Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public async Task Rejects_excessive_structure_depth_before_loading_the_document()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\ninstances: [[[[]]]]\n");
        var result = await Compose(files, "entry.yaml", new CompositionLimits(MaximumValueDepth: 2));
        Assert.Null(result.Configuration);
        Assert.Equal(CompositionErrorCode.ValueLimitExceeded, Assert.Single(result.Diagnostics).Code);
    }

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

    [Fact]
    public async Task Rejects_unsupported_when_without_opening_the_child()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nincludes:\n  - file: missing.yaml\n    when: false\n");

        var result = await Compose(files, "entry.yaml");

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.UnsupportedCondition);
    }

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

    [Fact]
    public async Task Rejects_duplicate_yaml_keys()
    {
        using var files = new TemporaryConfigurationFiles();
        files.Write("entry.yaml", "version: 1\nversion: 1\n");

        var result = await Compose(files, "entry.yaml");

        Assert.Null(result.Configuration);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == CompositionErrorCode.DuplicateKey);
    }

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
