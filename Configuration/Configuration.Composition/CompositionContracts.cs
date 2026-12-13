namespace Configuration.Composition;

public enum ScalarValueKind
{
    Boolean,
    Integer,
    Double,
    String
}

public sealed record ScalarValue
{
    private ScalarValue(ScalarValueKind kind, bool boolean, long integer, double floating, string? text)
    {
        Kind = kind;
        Boolean = boolean;
        Integer = integer;
        Double = floating;
        String = text;
    }

    public ScalarValueKind Kind { get; }
    public bool Boolean { get; }
    public long Integer { get; }
    public double Double { get; }
    public string? String { get; }

    public static ScalarValue FromBoolean(bool value) => new(ScalarValueKind.Boolean, value, 0, 0, null);
    public static ScalarValue FromInteger(long value) => new(ScalarValueKind.Integer, false, value, 0, null);
    public static ScalarValue FromDouble(double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return new(ScalarValueKind.Double, false, 0, value, null);
    }
    public static ScalarValue FromString(string value) => new(ScalarValueKind.String, false, 0, 0, value ?? throw new ArgumentNullException(nameof(value)));

    internal bool SameKind(ScalarValue other) => Kind == other.Kind;
}

public enum ConfigValueKind
{
    Scalar,
    Mapping,
    Sequence
}

public abstract record ConfigValue(ConfigValueKind Kind)
{
    public sealed record Scalar(ScalarValue Value) : ConfigValue(ConfigValueKind.Scalar);
    public sealed record Mapping(IReadOnlyDictionary<string, ConfigValue> Values) : ConfigValue(ConfigValueKind.Mapping);
    public sealed record Sequence(IReadOnlyList<ConfigValue> Values) : ConfigValue(ConfigValueKind.Sequence);
}

public sealed record CompositionLimits(
    int MaximumDepth = 32,
    int MaximumFiles = 256,
    long MaximumFileBytes = 1_048_576,
    long MaximumTotalBytes = 8_388_608,
    int MaximumValueDepth = 64,
    int MaximumValues = 100_000);

public sealed record CompositionRequest(
    string EntryFile,
    IReadOnlyDictionary<string, ScalarValue> Arguments,
    CompositionLimits Limits,
    IReadOnlyList<string> AllowedRoots);

public interface IConfigurationComposer
{
    ValueTask<CompositionResult> ComposeAsync(CompositionRequest request, CancellationToken cancellationToken);
}

public enum CompositionErrorCode
{
    InvalidRequest,
    InvalidYaml,
    InvalidStructure,
    DuplicateKey,
    InvalidArgument,
    TypeMismatch,
    UnsupportedCondition,
    IncludeCycle,
    IncludeOutsideAllowedRoot,
    FileNotFound,
    FileTooLarge,
    TotalBytesExceeded,
    DepthLimitExceeded,
    FileCountExceeded,
    ValueLimitExceeded,
    Cancelled,
    IoError
}

public sealed record CompositionDiagnostic(CompositionErrorCode Code, int? Line = null, int? Column = null);

public sealed record CompositionResult(ResolvedConfiguration? Configuration, IReadOnlyList<CompositionDiagnostic> Diagnostics)
{
    public bool IsSuccess => Configuration is not null && Diagnostics.Count == 0;
}

public sealed record ResolvedConfiguration(
    IReadOnlyDictionary<string, ResolvedInstance> Instances,
    IReadOnlyDictionary<string, ResolvedValueTrace> Values,
    IReadOnlyList<IncludeDecision> Includes,
    IReadOnlyList<SourceFileFingerprint> Sources);

public sealed record ResolvedInstance(string Name, string Kind, ConfigValue.Mapping Settings);

public sealed record ValueOrigin(
    string File,
    int Line,
    int Column,
    IReadOnlyList<string> IncludePath,
    int ApplicationOrder);

public sealed record ValueCandidate(ConfigValue Value, ValueOrigin Origin);

public sealed record ResolvedValueTrace(
    ConfigValue AdoptedValue,
    ValueOrigin AdoptedFrom,
    IReadOnlyList<ValueCandidate> Candidates,
    int ApplicationOrder);

public sealed record IncludeDecision(string ParentFile, string IncludedFile, int Line, int Column, int ApplicationOrder);

public sealed record SourceFileFingerprint(string File, string Sha256, long Length);
