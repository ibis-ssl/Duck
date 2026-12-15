using System.Globalization;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Configuration.Composition;

internal sealed class CompositionFailure(CompositionErrorCode code, YamlNode? node = null) : Exception
{
    public CompositionErrorCode Code { get; } = code;
    public int? Line { get; } = node?.Start.Line > 0 ? checked((int)node.Start.Line) : null;
    public int? Column { get; } = node?.Start.Column > 0 ? checked((int)node.Start.Column) : null;

    public CompositionFailure(CompositionErrorCode code, Mark mark) : this(code)
    {
        Line = mark.Line > 0 ? checked((int)mark.Line) : null;
        Column = mark.Column > 0 ? checked((int)mark.Column) : null;
    }
}

internal sealed record ParameterDeclaration(string Name, ScalarValueKind Kind, ScalarValue? DefaultValue, YamlNode? DeclarationNode);
internal sealed record IncludeDeclaration(string File, IReadOnlyDictionary<string, YamlNode> Arguments, YamlNode Node, YamlScalarNode? Condition);
internal sealed record InstanceDeclaration(YamlNode Name, YamlNode Kind, YamlMappingNode Settings, YamlNode Node);

internal sealed record CompositionYamlDocument(
    string File,
    string Hash,
    long Length,
    IReadOnlyDictionary<string, ParameterDeclaration> Parameters,
    IReadOnlyList<IncludeDeclaration> Includes,
    IReadOnlyList<InstanceDeclaration> Instances)
{
    private static readonly Regex IntegerPattern = new(@"^[+-]?(?:0|[1-9][0-9]*)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DoublePattern = new(@"^[+-]?(?:(?:0|[1-9][0-9]*)(?:\.[0-9]*)?[eE][+-]?[0-9]+|(?:0|[1-9][0-9]*)\.[0-9]+|\.[0-9]+)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static CompositionYamlDocument Parse(string file, byte[] bytes, CompositionLimits limits, ref int nodeCount)
    {
        var text = new System.Text.UTF8Encoding(false, true).GetString(bytes);
        ValidateEvents(text, limits, ref nodeCount);

        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(text);
            stream.Load(reader);
        }
        catch (YamlException exception)
        {
            throw new CompositionFailure(ClassifyYamlError(exception), exception.Start);
        }

        if (stream.Documents.Count != 1)
            throw new CompositionFailure(CompositionErrorCode.InvalidYaml);

        var root = stream.Documents[0].RootNode;
        var rootMap = AsMapping(root);
        RequireOnlyKeys(rootMap, "version", "parameters", "includes", "instances");

        if (!TryGet(rootMap, "version", out var versionNode))
            throw new CompositionFailure(CompositionErrorCode.InvalidStructure, root);
        if (!TryReadScalar(versionNode, out var version) || version.Kind != ScalarValueKind.Integer || version.Integer != 1)
            throw new CompositionFailure(CompositionErrorCode.InvalidStructure, versionNode);

        var parameters = ParseParameters(TryGet(rootMap, "parameters", out var parameterNode) ? parameterNode : null);
        var includes = ParseIncludes(TryGet(rootMap, "includes", out var includeNode) ? includeNode : null);
        var instances = ParseInstances(TryGet(rootMap, "instances", out var instanceNode) ? instanceNode : null);
        return new(file, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(), bytes.LongLength, parameters, includes, instances);
    }

    private static void ValidateEvents(string text, CompositionLimits limits, ref int nodeCount)
    {
        try
        {
            var parser = new Parser(new StringReader(text));
            if (!parser.MoveNext() || parser.Current is not StreamStart || !parser.MoveNext() || parser.Current is not DocumentStart)
                throw new CompositionFailure(CompositionErrorCode.InvalidYaml);
            parser.MoveNext();
            InspectNode(parser, limits, 0, ref nodeCount);
            if (parser.Current is not DocumentEnd || !parser.MoveNext() || parser.Current is not StreamEnd)
                throw new CompositionFailure(CompositionErrorCode.InvalidYaml);
        }
        catch (YamlException exception)
        {
            throw new CompositionFailure(ClassifyYamlError(exception), exception.Start);
        }
    }

    private static void InspectNode(IParser parser, CompositionLimits limits, int depth, ref int nodeCount)
    {
        if (depth > limits.MaximumValueDepth || ++nodeCount > limits.MaximumValues)
            throw new CompositionFailure(CompositionErrorCode.ValueLimitExceeded, parser.Current?.Start ?? default);
        if (parser.Current is AnchorAlias)
            throw new CompositionFailure(CompositionErrorCode.InvalidYaml);
        if (parser.Current is not ParsingEvent current || current is not NodeEvent node || !node.Anchor.IsEmpty)
            throw new CompositionFailure(CompositionErrorCode.InvalidYaml);
        if ((current is Scalar scalar && !scalar.Tag.IsEmpty) ||
            (current is SequenceStart sequence && !sequence.Tag.IsEmpty) ||
            (current is MappingStart mapping && !mapping.Tag.IsEmpty))
            throw new CompositionFailure(CompositionErrorCode.InvalidYaml);

        switch (current)
        {
            case Scalar:
                parser.MoveNext();
                return;
            case SequenceStart:
                parser.MoveNext();
                while (parser.Current is not SequenceEnd)
                    InspectNode(parser, limits, depth + 1, ref nodeCount);
                parser.MoveNext();
                return;
            case MappingStart:
                var keys = new HashSet<string>(StringComparer.Ordinal);
                parser.MoveNext();
                while (parser.Current is not MappingEnd)
                {
                    if (parser.Current is not Scalar key)
                        throw new CompositionFailure(CompositionErrorCode.InvalidStructure);
                    if (!keys.Add(key.Value))
                        throw new CompositionFailure(CompositionErrorCode.DuplicateKey, key.Start);
                    if (key.Value == "<<")
                        throw new CompositionFailure(CompositionErrorCode.InvalidStructure, key.Start);
                    InspectNode(parser, limits, depth + 1, ref nodeCount);
                    InspectNode(parser, limits, depth + 1, ref nodeCount);
                }
                parser.MoveNext();
                return;
            default:
                throw new CompositionFailure(CompositionErrorCode.InvalidYaml);
        }
    }

    private static IReadOnlyDictionary<string, ParameterDeclaration> ParseParameters(YamlNode? node)
    {
        if (node is null) return new Dictionary<string, ParameterDeclaration>(StringComparer.Ordinal);
        var map = AsMapping(node);
        var result = new Dictionary<string, ParameterDeclaration>(StringComparer.Ordinal);
        foreach (var pair in map)
        {
            var name = ScalarKey(pair.Key);
            var declaration = AsMapping(pair.Value);
            RequireOnlyKeys(declaration, "type", "default");
            if (!TryGet(declaration, "type", out var typeNode))
                throw new CompositionFailure(CompositionErrorCode.InvalidStructure, pair.Value);
            var typeName = ReadString(typeNode);
            var kind = typeName switch
            {
                "bool" => ScalarValueKind.Boolean,
                "int" => ScalarValueKind.Integer,
                "double" => ScalarValueKind.Double,
                "string" => ScalarValueKind.String,
                _ => throw new CompositionFailure(CompositionErrorCode.InvalidStructure, typeNode)
            };

            ScalarValue? defaultValue = null;
            if (TryGet(declaration, "default", out var defaultNode))
            {
                if (!TryReadScalar(defaultNode, out var parsed) || parsed.Kind != kind)
                    throw new CompositionFailure(CompositionErrorCode.TypeMismatch, defaultNode);
                defaultValue = parsed;
            }
            result.Add(name, new(name, kind, defaultValue, pair.Value));
        }
        return result;
    }

    private static IReadOnlyList<IncludeDeclaration> ParseIncludes(YamlNode? node)
    {
        if (node is null) return Array.Empty<IncludeDeclaration>();
        if (node is not YamlSequenceNode sequence)
            throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);

        var includes = new List<IncludeDeclaration>(sequence.Children.Count);
        foreach (var includeNode in sequence.Children)
        {
            var map = AsMapping(includeNode);
            RequireOnlyKeys(map, "file", "args", "when");
            YamlScalarNode? condition = null;
            if (TryGet(map, "when", out var whenNode))
                condition = whenNode as YamlScalarNode ?? throw new CompositionFailure(CompositionErrorCode.InvalidCondition, whenNode);
            if (!TryGet(map, "file", out var fileNode))
                throw new CompositionFailure(CompositionErrorCode.InvalidStructure, includeNode);

            var file = ReadString(fileNode);
            if (Path.IsPathRooted(file) || file.StartsWith('/') || file.StartsWith('\\') ||
                file.Contains(':', StringComparison.Ordinal) || file.Contains('*', StringComparison.Ordinal) || file.Contains('?', StringComparison.Ordinal) ||
                file.Contains('$', StringComparison.Ordinal) || file.Contains('%', StringComparison.Ordinal) || string.IsNullOrWhiteSpace(file))
                throw new CompositionFailure(CompositionErrorCode.InvalidStructure, fileNode);

            var arguments = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
            if (TryGet(map, "args", out var argsNode))
            {
                var args = AsMapping(argsNode);
                foreach (var pair in args)
                    arguments.Add(ScalarKey(pair.Key), pair.Value);
            }
            includes.Add(new(file, arguments, includeNode, condition));
        }
        return includes;
    }

    private static IReadOnlyList<InstanceDeclaration> ParseInstances(YamlNode? node)
    {
        if (node is null) return Array.Empty<InstanceDeclaration>();
        if (node is not YamlSequenceNode sequence)
            throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);

        var instances = new List<InstanceDeclaration>(sequence.Children.Count);
        foreach (var instanceNode in sequence.Children)
        {
            var map = AsMapping(instanceNode);
            RequireOnlyKeys(map, "name", "kind", "settings");
            if (!TryGet(map, "name", out var nameNode) ||
                !TryGet(map, "kind", out var kindNode) ||
                !TryGet(map, "settings", out var settingsNode))
                throw new CompositionFailure(CompositionErrorCode.InvalidStructure, instanceNode);
            instances.Add(new(nameNode, kindNode, AsMapping(settingsNode), instanceNode));
        }
        return instances;
    }

    internal static ConfigValue ParseValue(
        YamlNode node,
        IReadOnlyDictionary<string, ScalarValue> arguments,
        int maximumDepth,
        IDictionary<string, YamlNode>? origins = null,
        string relativePath = "",
        int depth = 0)
    {
        if (depth > maximumDepth)
            throw new CompositionFailure(CompositionErrorCode.ValueLimitExceeded, node);

        if (node is YamlScalarNode scalar)
        {
            origins?.TryAdd(relativePath, node);
            return new ConfigValue.Scalar(ParseScalar(scalar));
        }
        if (node is YamlSequenceNode sequence)
        {
            origins?.TryAdd(relativePath, node);
            return new ConfigValue.Sequence(Array.AsReadOnly(sequence.Children.Select((child, index) => ParseValue(child, arguments, maximumDepth, origins, $"{relativePath}/{index}", depth + 1)).ToArray()));
        }
        if (node is not YamlMappingNode map)
            throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);

        var containsParameterReference = map.Children.Keys.OfType<YamlScalarNode>().Any(key => key.Value == "parameter");
        if (containsParameterReference)
        {
            if (map.Children.Count != 1)
                throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);
            origins?.TryAdd(relativePath, node);
            var parameterName = ReadString(map.Children.Values.Single());
            if (!arguments.TryGetValue(parameterName, out var value))
                throw new CompositionFailure(CompositionErrorCode.InvalidArgument, node);
            return new ConfigValue.Scalar(value);
        }

        if (map.Children.Count == 0)
            origins?.TryAdd(relativePath, node);
        return new ConfigValue.Mapping(new ReadOnlyDictionary<string, ConfigValue>(new Dictionary<string, ConfigValue>(ParseMappingValues(map, arguments, maximumDepth, origins, relativePath, depth), StringComparer.Ordinal)));
    }

    private static IReadOnlyDictionary<string, ConfigValue> ParseMappingValues(
        YamlMappingNode map,
        IReadOnlyDictionary<string, ScalarValue> arguments,
        int maximumDepth = 64,
        IDictionary<string, YamlNode>? origins = null,
        string parentPath = "",
        int depth = 0)
    {
        var result = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (var pair in map)
        {
            var key = ScalarKey(pair.Key);
            result.Add(key, ParseValue(pair.Value, arguments, maximumDepth, origins, $"{parentPath}/{Escape(key)}", depth + 1));
        }
        return result;
    }

    private static ScalarValue ParseScalar(YamlScalarNode node)
    {
        if (!TryReadScalar(node, out var value))
            throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);
        return value;
    }

    internal static bool TryReadScalar(YamlNode node, out ScalarValue value)
    {
        if (node is not YamlScalarNode scalar)
        {
            value = null!;
            return false;
        }
        if (scalar.Style != ScalarStyle.Plain)
        {
            value = ScalarValue.FromString(scalar.Value ?? string.Empty);
            return true;
        }

        if (scalar.Value is null)
        {
            value = null!;
            return false;
        }
        var text = scalar.Value ?? string.Empty;
        if (text.Length == 0)
        {
            value = null!;
            return false;
        }
        if (text is "true" or "True" or "TRUE" or "false" or "False" or "FALSE")
        {
            value = ScalarValue.FromBoolean(text is "true" or "True" or "TRUE");
            return true;
        }
        if (IntegerPattern.IsMatch(text))
        {
            if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
            {
                value = ScalarValue.FromInteger(integer);
                return true;
            }
            value = null!;
            return false;
        }
        if (DoublePattern.IsMatch(text))
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var floating) && double.IsFinite(floating))
            {
                value = ScalarValue.FromDouble(floating);
                return true;
            }
            value = null!;
            return false;
        }
        if (text == "~" || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, ".nan", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text.TrimStart('+', '-'), ".inf", StringComparison.OrdinalIgnoreCase))
        {
            value = null!;
            return false;
        }

        value = ScalarValue.FromString(text);
        return true;
    }

    private static YamlMappingNode AsMapping(YamlNode node) => node as YamlMappingNode ?? throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);

    internal static string ReadString(YamlNode node)
    {
        if (node is YamlScalarNode scalar && TryReadScalar(node, out var value) && value.Kind == ScalarValueKind.String)
            return scalar.Value ?? string.Empty;
        throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);
    }

    private static string ScalarKey(YamlNode node)
    {
        if (node is not YamlScalarNode scalar || !TryReadScalar(node, out var keyValue) || keyValue.Kind != ScalarValueKind.String)
            throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);
        var key = scalar.Value ?? string.Empty;
        if (key == "<<")
            throw new CompositionFailure(CompositionErrorCode.InvalidStructure, node);
        return key;
    }

    private static CompositionErrorCode ClassifyYamlError(YamlException exception) =>
        exception.Message.Contains("same key", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("already been added", StringComparison.OrdinalIgnoreCase)
            ? CompositionErrorCode.DuplicateKey
            : CompositionErrorCode.InvalidYaml;

    private static bool TryGet(YamlMappingNode map, string key, out YamlNode value)
    {
        foreach (var pair in map.Children)
        {
            if (pair.Key is YamlScalarNode scalar && scalar.Value == key)
            {
                value = pair.Value;
                return true;
            }
        }
        value = null!;
        return false;
    }

    internal static string Escape(string value) => value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static void RequireOnlyKeys(YamlMappingNode map, params string[] allowed)
    {
        var allowedSet = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var key in map.Children.Keys)
        {
            var value = ScalarKey(key);
            if (!allowedSet.Contains(value))
                throw new CompositionFailure(CompositionErrorCode.InvalidStructure, key);
        }
    }
}
