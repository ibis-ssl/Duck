using System.Collections.ObjectModel;
using System.Security;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace Configuration.Composition;

/// <summary>ローカルの YAML ファイルを深さ優先で読み、子の設定を記述順に合成した後で親の設定を適用します。</summary>
public sealed class YamlConfigurationComposer : IConfigurationComposer
{
    /// <summary>相対取り込みと型付き引数を解決し、採用値と候補の出典を記録します。条件が偽なら子を開きません。</summary>
    /// <param name="request">入口の絶対パス、引数、読込上限と許可するディレクトリ。</param>
    /// <param name="cancellationToken">取消要求を検出すると、構成を返さず <see cref="CompositionErrorCode.Cancelled"/> を報告します。</param>
    /// <returns>成功時は確定した構成と出典、失敗時や取消時は構成を含まない診断結果。</returns>
    public async ValueTask<CompositionResult> ComposeAsync(CompositionRequest request, CancellationToken cancellationToken)
    {
        try
        {
            ValidateRequest(request);
            cancellationToken.ThrowIfCancellationRequested();
            var execution = new Execution(request, cancellationToken);
            await execution.ExpandAsync(ResolvePhysicalPath(request.EntryFile), request.Arguments, 0, Array.Empty<string>()).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new(execution.BuildResult(), Array.Empty<CompositionDiagnostic>());
        }
        catch (CompositionFailure failure)
        {
            return Failure(failure.Code, failure.Line, failure.Column);
        }
        catch (OperationCanceledException)
        {
            return Failure(CompositionErrorCode.Cancelled);
        }
        catch (FileNotFoundException)
        {
            return Failure(CompositionErrorCode.FileNotFound);
        }
        catch (DirectoryNotFoundException)
        {
            return Failure(CompositionErrorCode.FileNotFound);
        }
        catch (UnauthorizedAccessException)
        {
            return Failure(CompositionErrorCode.IoError);
        }
        catch (IOException)
        {
            return Failure(CompositionErrorCode.IoError);
        }
        catch (SecurityException)
        {
            return Failure(CompositionErrorCode.IoError);
        }
        catch (DecoderFallbackException)
        {
            return Failure(CompositionErrorCode.InvalidYaml);
        }
        catch (ArgumentException)
        {
            return Failure(CompositionErrorCode.InvalidRequest);
        }
    }

    private static CompositionResult Failure(CompositionErrorCode code, int? line = null, int? column = null) =>
        new(null, Array.AsReadOnly(new[] { new CompositionDiagnostic(code, line, column) }));

    private static void ValidateRequest(CompositionRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.EntryFile) || !Path.IsPathFullyQualified(request.EntryFile) ||
            request.Arguments is null || request.Limits is null || request.AllowedRoots is null || request.AllowedRoots.Count == 0)
            throw new CompositionFailure(CompositionErrorCode.InvalidRequest);
        var limits = request.Limits;
        if (limits.MaximumDepth < 0 || limits.MaximumFiles < 1 || limits.MaximumFileBytes < 1 ||
            limits.MaximumTotalBytes < 1 || limits.MaximumValueDepth < 1 || limits.MaximumValues < 1 || limits.MaximumConditionCost < 0)
            throw new CompositionFailure(CompositionErrorCode.InvalidRequest);
        if (request.AllowedRoots.Any(root => string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)))
            throw new CompositionFailure(CompositionErrorCode.InvalidRequest);
    }

    private static string ResolvePhysicalPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath) ?? throw new CompositionFailure(CompositionErrorCode.InvalidRequest);
        var current = root;
        var remainder = fullPath[root.Length..];
        var segments = remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            try
            {
                if (info.LinkTarget is not null)
                    current = info.ResolveLinkTarget(true)?.FullName ?? throw new CompositionFailure(CompositionErrorCode.IoError);
            }
            catch (IOException)
            {
                throw new CompositionFailure(CompositionErrorCode.IoError);
            }
        }
        return Path.GetFullPath(current);
    }

    private sealed class Execution(CompositionRequest request, CancellationToken cancellationToken)
    {
        private readonly List<string> _activePaths = [];
        private readonly Dictionary<string, MutableInstance> _instances = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ValueCandidate>> _candidateHistory = new(StringComparer.Ordinal);
        private readonly IncludeConditions _conditions = new(request.Limits.MaximumConditionCost, cancellationToken);
        private readonly List<IncludeDecision> _includes = [];
        private readonly List<SourceFileFingerprint> _sources = [];
        private long _totalBytes;
        private int _fileCount;
        private int _nodeCount;
        private int _applicationOrder;

        public async Task ExpandAsync(string file, IReadOnlyDictionary<string, ScalarValue> suppliedArguments, int depth, IReadOnlyList<string> chain)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > request.Limits.MaximumDepth)
                throw new CompositionFailure(CompositionErrorCode.DepthLimitExceeded);
            var canonicalFile = ResolvePhysicalPath(file);
            EnsureAllowed(canonicalFile);
            if (_activePaths.Contains(canonicalFile, PathComparer))
                throw new CompositionFailure(CompositionErrorCode.IncludeCycle);
            _fileCount++;
            if (_fileCount > request.Limits.MaximumFiles)
                throw new CompositionFailure(CompositionErrorCode.FileCountExceeded);

            var fileInfo = new FileInfo(canonicalFile);
            if (!fileInfo.Exists)
                throw new FileNotFoundException();
            if (fileInfo.Length > request.Limits.MaximumFileBytes)
                throw new CompositionFailure(CompositionErrorCode.FileTooLarge);
            var bytesBeforeRead = _totalBytes;
            if (checked(bytesBeforeRead + fileInfo.Length) > request.Limits.MaximumTotalBytes)
                throw new CompositionFailure(CompositionErrorCode.TotalBytesExceeded);

            var initialCapacity = (int)Math.Min(fileInfo.Length, Math.Min(request.Limits.MaximumFileBytes, 1_048_576));
            using var content = new MemoryStream(initialCapacity);
            await using (var input = new FileStream(canonicalFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81_920];
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    if (content.Length + read > request.Limits.MaximumFileBytes)
                        throw new CompositionFailure(CompositionErrorCode.FileTooLarge);
                    if (bytesBeforeRead + content.Length + read > request.Limits.MaximumTotalBytes)
                        throw new CompositionFailure(CompositionErrorCode.TotalBytesExceeded);
                    content.Write(buffer, 0, read);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = content.ToArray();
            _totalBytes = checked(bytesBeforeRead + bytes.LongLength);
            if (_totalBytes > request.Limits.MaximumTotalBytes)
                throw new CompositionFailure(CompositionErrorCode.TotalBytesExceeded);
            var document = CompositionYamlDocument.Parse(canonicalFile, bytes, request.Limits, ref _nodeCount);
            _sources.Add(new(document.File, document.Hash, document.Length));
            var arguments = BindArguments(document.Parameters, suppliedArguments);

            _activePaths.Add(canonicalFile);
            try
            {
                foreach (var include in document.Includes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool? decision = include.Condition is null ? null : _conditions.Evaluate(include.Condition, arguments);
                    if (decision is false)
                    {
                        _includes.Add(new(canonicalFile, string.Empty, checked((int)include.Node.Start.Line),
                            checked((int)include.Node.Start.Column), ++_applicationOrder) { ConditionResult = false });
                        continue;
                    }
                    if (depth + 1 > request.Limits.MaximumDepth)
                        throw Failure(CompositionErrorCode.DepthLimitExceeded, include.Node);
                    var childPath = ResolvePhysicalPath(Path.Combine(Path.GetDirectoryName(canonicalFile)!, include.File));
                    EnsureAllowed(childPath, include.Node);
                    var childArguments = BindIncludeArguments(include, arguments);
                    var nextChain = chain.Append(canonicalFile).ToArray();
                    await ExpandAsync(childPath, childArguments, depth + 1, nextChain).ConfigureAwait(false);
                    _includes.Add(new(canonicalFile, childPath, checked((int)include.Node.Start.Line), checked((int)include.Node.Start.Column), ++_applicationOrder) { ConditionResult = decision });
                }

                foreach (var declaration in document.Instances)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var nameValue = CompositionYamlDocument.ParseValue(declaration.Name, arguments, request.Limits.MaximumValueDepth);
                    if (nameValue is not ConfigValue.Scalar nameScalar || nameScalar.Value.Kind != ScalarValueKind.String)
                        throw Failure(CompositionErrorCode.InvalidStructure, declaration.Name);
                    var name = nameScalar.Value.String!;
                    var kind = CompositionYamlDocument.ReadString(declaration.Kind);
                    var settings = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
                    var origins = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
                    foreach (var pair in declaration.Settings.Children)
                    {
                        if (pair.Key is not YamlScalarNode key)
                            throw Failure(CompositionErrorCode.InvalidStructure, pair.Key);
                        var settingName = key.Value ?? string.Empty;
                        settings.Add(settingName, CompositionYamlDocument.ParseValue(pair.Value, arguments, request.Limits.MaximumValueDepth, origins, $"/{CompositionYamlDocument.Escape(settingName)}"));
                    }
                    ApplyInstance(name, kind, settings, origins, document.File, chain.Append(canonicalFile).ToArray());
                }
            }
            finally
            {
                _activePaths.RemoveAt(_activePaths.Count - 1);
            }
        }

        public ResolvedConfiguration BuildResult()
        {
            var instances = _instances.ToDictionary(
                pair => pair.Key,
                pair => new ResolvedInstance(pair.Key, pair.Value.Kind, new ConfigValue.Mapping(new ReadOnlyDictionary<string, ConfigValue>(pair.Value.Settings))),
                StringComparer.Ordinal);
            var traces = _candidateHistory.ToDictionary(
                pair => pair.Key,
                pair =>
                {
                    var candidates = Array.AsReadOnly(pair.Value.ToArray());
                    var last = candidates[^1];
                    return new ResolvedValueTrace(last.Value, last.Origin, candidates, last.Origin.ApplicationOrder);
                },
                StringComparer.Ordinal);
            var sources = _sources.GroupBy(source => source.File, PathComparer).Select(group => group.Last()).ToArray();
            return new(
                new ReadOnlyDictionary<string, ResolvedInstance>(instances),
                new ReadOnlyDictionary<string, ResolvedValueTrace>(traces),
                Array.AsReadOnly(_includes.ToArray()),
                Array.AsReadOnly(sources));
        }

        private IReadOnlyDictionary<string, ScalarValue> BindArguments(
            IReadOnlyDictionary<string, ParameterDeclaration> declarations,
            IReadOnlyDictionary<string, ScalarValue> supplied)
        {
            var values = new Dictionary<string, ScalarValue>(StringComparer.Ordinal);
            foreach (var (name, suppliedValue) in supplied)
                if (!declarations.ContainsKey(name) || !values.TryAdd(name, suppliedValue))
                    throw new CompositionFailure(CompositionErrorCode.InvalidArgument);

            foreach (var declaration in declarations.Values)
            {
                ScalarValue? value = values.TryGetValue(declaration.Name, out var explicitValue) ? explicitValue : declaration.DefaultValue;
                if (value is null)
                    throw new CompositionFailure(CompositionErrorCode.InvalidArgument, declaration.DeclarationNode);
                if (value.Kind != declaration.Kind)
                    throw new CompositionFailure(CompositionErrorCode.TypeMismatch, declaration.DeclarationNode);
                values[declaration.Name] = value;
            }
            return new ReadOnlyDictionary<string, ScalarValue>(values);
        }

        private static IReadOnlyDictionary<string, ScalarValue> BindIncludeArguments(
            IncludeDeclaration include,
            IReadOnlyDictionary<string, ScalarValue> parentArguments)
        {
            var values = new Dictionary<string, ScalarValue>(StringComparer.Ordinal);
            foreach (var pair in include.Arguments)
            {
                if (pair.Value is not YamlMappingNode reference || reference.Children.Count != 1 ||
                    reference.Children.First().Key is not YamlScalarNode key || key.Value != "parameter")
                    throw Failure(CompositionErrorCode.InvalidStructure, pair.Value);
                var name = CompositionYamlDocument.ReadString(reference.Children.First().Value);
                if (!parentArguments.TryGetValue(name, out var value))
                    throw Failure(CompositionErrorCode.InvalidArgument, pair.Value);
                values.Add(pair.Key, value);
            }
            return values;
        }

        private void ApplyInstance(
            string name,
            string kind,
            IReadOnlyDictionary<string, ConfigValue> incoming,
            IReadOnlyDictionary<string, YamlNode> origins,
            string file,
            IReadOnlyList<string> includePath)
        {
            if (!_instances.TryGetValue(name, out var instance))
            {
                instance = new MutableInstance(kind);
                _instances.Add(name, instance);
            }
            else if (!string.Equals(instance.Kind, kind, StringComparison.Ordinal))
            {
                throw new CompositionFailure(CompositionErrorCode.TypeMismatch);
            }

            foreach (var pair in incoming)
            {
                var localPath = $"/{CompositionYamlDocument.Escape(pair.Key)}";
                var fullPath = $"/instances/{CompositionYamlDocument.Escape(name)}/settings/{CompositionYamlDocument.Escape(pair.Key)}";
                instance.Settings[pair.Key] = MergeValue(
                    instance.Settings.TryGetValue(pair.Key, out var existing) ? existing : null,
                    pair.Value,
                    fullPath,
                    localPath,
                    origins,
                    file,
                    includePath);
            }
        }

        private ConfigValue MergeValue(
            ConfigValue? existing,
            ConfigValue incoming,
            string fullPath,
            string localPath,
            IReadOnlyDictionary<string, YamlNode> origins,
            string file,
            IReadOnlyList<string> includePath)
        {
            if (existing is ConfigValue.Mapping oldMap && incoming is ConfigValue.Mapping newMap)
            {
                var merged = new Dictionary<string, ConfigValue>(oldMap.Values, StringComparer.Ordinal);
                foreach (var pair in newMap.Values)
                {
                    var escaped = CompositionYamlDocument.Escape(pair.Key);
                    merged[pair.Key] = MergeValue(
                        merged.TryGetValue(pair.Key, out var old) ? old : null,
                        pair.Value,
                        $"{fullPath}/{escaped}",
                        $"{localPath}/{escaped}",
                        origins,
                        file,
                        includePath);
                }
                // Only an empty mapping is itself a leaf in the final trace.
                if (merged.Count == 0)
                {
                    RecordCandidate(fullPath, incoming, localPath, origins, file, includePath);
                    return incoming;
                }
                if (oldMap.Values.Count == 0)
                    _candidateHistory.Remove(fullPath);
                return new ConfigValue.Mapping(new ReadOnlyDictionary<string, ConfigValue>(merged));
            }

            if (existing is not null)
            {
                if (existing.Kind != incoming.Kind)
                    throw new CompositionFailure(CompositionErrorCode.TypeMismatch, origins.GetValueOrDefault(localPath));
                if (existing is ConfigValue.Scalar oldScalar && incoming is ConfigValue.Scalar newScalar && !oldScalar.Value.SameKind(newScalar.Value))
                    throw new CompositionFailure(CompositionErrorCode.TypeMismatch, origins.GetValueOrDefault(localPath));
            }

            if (incoming is ConfigValue.Mapping { Values.Count: > 0 } mapping)
            {
                var merged = existing is ConfigValue.Mapping prior
                    ? new Dictionary<string, ConfigValue>(prior.Values, StringComparer.Ordinal)
                    : new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
                foreach (var pair in mapping.Values)
                {
                    var escaped = CompositionYamlDocument.Escape(pair.Key);
                    merged[pair.Key] = MergeValue(null, pair.Value, $"{fullPath}/{escaped}", $"{localPath}/{escaped}", origins, file, includePath);
                }
                return new ConfigValue.Mapping(new ReadOnlyDictionary<string, ConfigValue>(merged));
            }

            RecordCandidate(fullPath, incoming, localPath, origins, file, includePath);
            return incoming;
        }

        private void RecordCandidate(
            string fullPath,
            ConfigValue value,
            string localPath,
            IReadOnlyDictionary<string, YamlNode> origins,
            string file,
            IReadOnlyList<string> includePath)
        {
            var node = origins.GetValueOrDefault(localPath);
            var origin = new ValueOrigin(
                file,
                node is null ? 0 : checked((int)node.Start.Line),
                node is null ? 0 : checked((int)node.Start.Column),
                Array.AsReadOnly(includePath.ToArray()),
                ++_applicationOrder);
            if (!_candidateHistory.TryGetValue(fullPath, out var history))
            {
                history = [];
                _candidateHistory.Add(fullPath, history);
            }
            history.Add(new(value, origin));
        }

        private void EnsureAllowed(string file, YamlNode? sourceNode = null)
        {
            foreach (var rootPath in request.AllowedRoots)
            {
                var root = ResolvePhysicalPath(rootPath);
                var relative = Path.GetRelativePath(root, file);
                if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison)))
                    return;
            }
            throw new CompositionFailure(CompositionErrorCode.IncludeOutsideAllowedRoot, sourceNode);
        }

        private static CompositionFailure Failure(CompositionErrorCode code, YamlNode node) => new(code, node);

        private sealed class MutableInstance(string kind)
        {
            public string Kind { get; } = kind;
            public Dictionary<string, ConfigValue> Settings { get; } = new(StringComparer.Ordinal);
        }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
