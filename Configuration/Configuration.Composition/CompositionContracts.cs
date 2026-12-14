namespace Configuration.Composition;

/// <summary>設定の単一値を暗黙に別の型へ変換せずに扱うための型区分です。</summary>
public enum ScalarValueKind
{
    /// <summary>真または偽を表す論理値です。</summary>
    Boolean,
    /// <summary>符号付き 64 ビット整数です。</summary>
    Integer,
    /// <summary>有限の倍精度浮動小数点数です。</summary>
    Double,
    /// <summary>数値のように見えても文字列として扱う値です。</summary>
    String
}

/// <summary>引数や設定項目に使う型付きの単一値です。<see cref="Kind"/> に対応するプロパティを参照してください。</summary>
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

    /// <summary>格納した値の型を示します。</summary>
    public ScalarValueKind Kind { get; }
    /// <summary>論理値を返します。他の型では常に偽です。</summary>
    public bool Boolean { get; }
    /// <summary>符号付き 64 ビット整数を返します。他の型では 0 です。</summary>
    public long Integer { get; }
    /// <summary>有限の倍精度浮動小数点数を返します。他の型では 0 です。</summary>
    public double Double { get; }
    /// <summary>文字列を返します。他の型では <see langword="null"/> です。</summary>
    public string? String { get; }

    /// <summary>真偽を表す値を作成します。</summary>
    /// <param name="value">設定に渡す真偽値。</param>
    /// <returns>論理型の単一値。</returns>
    public static ScalarValue FromBoolean(bool value) => new(ScalarValueKind.Boolean, value, 0, 0, null);
    /// <summary>整数の精度を保ったまま設定値を作成します。</summary>
    /// <param name="value">設定に渡す符号付き 64 ビット整数。</param>
    /// <returns>整数型の単一値。</returns>
    public static ScalarValue FromInteger(long value) => new(ScalarValueKind.Integer, false, value, 0, null);
    /// <summary>有限の実数を設定値にします。</summary>
    /// <param name="value">設定に渡す倍精度浮動小数点数。</param>
    /// <returns>倍精度の単一値。</returns>
    /// <exception cref="ArgumentOutOfRangeException">値が非数または無限大です。</exception>
    public static ScalarValue FromDouble(double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return new(ScalarValueKind.Double, false, 0, value, null);
    }
    /// <summary>文字列を数値や真偽値に変換せずに保持します。</summary>
    /// <param name="value">設定に渡す文字列。空文字列も指定できます。</param>
    /// <returns>文字列型の単一値。</returns>
    /// <exception cref="ArgumentNullException">文字列が <see langword="null"/> です。</exception>
    public static ScalarValue FromString(string value) => new(ScalarValueKind.String, false, 0, 0, value ?? throw new ArgumentNullException(nameof(value)));

    internal bool SameKind(ScalarValue other) => Kind == other.Kind;
}

/// <summary>設定を合成するときの処理を決める値の形です。</summary>
public enum ConfigValueKind
{
    /// <summary>後から指定した同じ型の単一値を採用します。</summary>
    Scalar,
    /// <summary>名前が同じ項目を再帰的に合成する写像です。</summary>
    Mapping,
    /// <summary>後から指定した配列で全体を置き換えます。</summary>
    Sequence
}

/// <summary>引数を解決した後の設定値を表します。</summary>
/// <param name="Kind">単一値、写像、配列のいずれかを示す区分。</param>
public abstract record ConfigValue(ConfigValueKind Kind)
{
    /// <summary>設定の末端にある単一値です。</summary>
    /// <param name="Value">型と値を保持する設定項目。</param>
    public sealed record Scalar(ScalarValue Value) : ConfigValue(ConfigValueKind.Scalar);
    /// <summary>名前ごとに設定値を保持する写像です。</summary>
    /// <param name="Values">大文字と小文字を区別した項目名から設定値への対応。</param>
    public sealed record Mapping(IReadOnlyDictionary<string, ConfigValue> Values) : ConfigValue(ConfigValueKind.Mapping);
    /// <summary>記述順に並ぶ設定値の配列です。</summary>
    /// <param name="Values">先頭から順に並べた要素。合成時は添字ごとではなく配列全体を置き換えます。</param>
    public sealed record Sequence(IReadOnlyList<ConfigValue> Values) : ConfigValue(ConfigValueKind.Sequence);
}

/// <summary>一度の合成で読み込めるファイルと YAML 構造の上限です。</summary>
/// <param name="MaximumDepth">入口を深さ 0 とした取り込みの最大深さ。0 なら入口だけを許可します。</param>
/// <param name="MaximumFiles">入口を含む最大読込回数。同じファイルの再利用もその都度数えます。</param>
/// <param name="MaximumFileBytes">各ファイルの最大バイト数。</param>
/// <param name="MaximumTotalBytes">再読込を含め、要求全体で読み込む最大バイト数。</param>
/// <param name="MaximumValueDepth">各 YAML 文書のルートを深さ 0 としたノードの最大深さ。</param>
/// <param name="MaximumValues">写像のキーも含め、全読込文書を通算した最大ノード数。</param>
public sealed record CompositionLimits(
    int MaximumDepth = 32,
    int MaximumFiles = 256,
    long MaximumFileBytes = 1_048_576,
    long MaximumTotalBytes = 8_388_608,
    int MaximumValueDepth = 64,
    int MaximumValues = 100_000)
{
    /// <summary>一回の合成で使える条件の全節点数と参照文字列の UTF-8 バイト数の合計です。</summary>
    public int MaximumConditionCost { get; init; } = 65536;
}

/// <summary>設定を読み込む入口と、合成に使う引数・制約をまとめます。</summary>
/// <param name="EntryFile">入口となるローカル YAML ファイルの絶対パス。</param>
/// <param name="Arguments">入口に渡す型付き引数。呼出側の辞書の比較方法にかかわらず名前の大文字と小文字を区別し、宣言の既定値より優先します。</param>
/// <param name="Limits">ファイルの展開と文書の解析に適用する上限。</param>
/// <param name="AllowedRoots">入口と取り込み先の読込を許可するディレクトリの絶対パス。少なくとも一つ必要です。</param>
public sealed record CompositionRequest(
    string EntryFile,
    IReadOnlyDictionary<string, ScalarValue> Arguments,
    CompositionLimits Limits,
    IReadOnlyList<string> AllowedRoots);

/// <summary>複数の設定ファイルから、採用値とその出典をまとめて取得するためのインターフェイスです。</summary>
public interface IConfigurationComposer
{
    /// <summary>入口とその参照先を読み込み、型付き引数を解決して設定を合成します。</summary>
    /// <param name="request">入口の絶対パス、引数、上限、読込を許可するディレクトリ。</param>
    /// <param name="cancellationToken">読込や取り込み処理の中止を要求するトークン。</param>
    /// <returns>成功時は確定した構成と出典、失敗時や取消時は途中の構成を含まない診断結果。</returns>
    ValueTask<CompositionResult> ComposeAsync(CompositionRequest request, CancellationToken cancellationToken);
}

/// <summary>合成を完了できなかった理由を入力本文に依存せず識別するための区分です。</summary>
public enum CompositionErrorCode
{
    /// <summary>入口や許可範囲の指定、上限などが要求の条件を満たしません。</summary>
    InvalidRequest,
    /// <summary>文書数や文字コード、YAML の構文、アンカーやタグなどが読込条件を満たしません。</summary>
    InvalidYaml,
    /// <summary>構造キー、設定値の形、取り込み先の指定などが設定形式に合いません。</summary>
    InvalidStructure,
    /// <summary>同じ写像に同一のキーが複数あります。</summary>
    DuplicateKey,
    /// <summary>必須引数の不足、未宣言の引数指定、参照先のない引数などがあります。</summary>
    InvalidArgument,
    /// <summary>引数や設定値の型、値の形、または同名インスタンスの種別が一致しません。</summary>
    TypeMismatch,
    /// <summary>許可されていない式を含む条件指定 <c>when</c> が取り込みに含まれます。</summary>
    UnsupportedCondition,
    /// <summary>現在の取り込み経路にあるファイルを再び参照しています。</summary>
    IncludeCycle,
    /// <summary>入口または取り込み先が、許可したディレクトリのいずれにも収まりません。</summary>
    IncludeOutsideAllowedRoot,
    /// <summary>指定された入力ファイルまたはそのディレクトリが見つかりません。</summary>
    FileNotFound,
    /// <summary>単一ファイルのバイト数が上限を超えました。</summary>
    FileTooLarge,
    /// <summary>読み込むファイルの合計バイト数が上限を超えました。</summary>
    TotalBytesExceeded,
    /// <summary>取り込みの深さが上限を超えました。</summary>
    DepthLimitExceeded,
    /// <summary>入口を含めたファイルの読込回数が上限を超えました。</summary>
    FileCountExceeded,
    /// <summary>文書の構造が深すぎるか、累計ノード数が上限を超えました。</summary>
    ValueLimitExceeded,
    /// <summary>取消要求を受け、合成を中止しました。</summary>
    Cancelled,
    /// <summary>アクセス権やリンクの解決など、ファイルの入出力に関する問題が発生しました。</summary>
    IoError,
    /// <summary>条件の構文、型または実行結果が不正です。</summary>
    InvalidCondition,
    /// <summary>条件の大きさ、深さまたは累積評価量が上限を超えました。</summary>
    ConditionLimitExceeded
}

/// <summary>入力の原文や値を含めずにエラーの種類と位置を示します。</summary>
/// <param name="Code">合成を中止した理由。</param>
/// <param name="Line">文書内の行番号。1 から数え、位置が不明なら <see langword="null"/> です。</param>
/// <param name="Column">行内の列番号。1 から数え、位置が不明なら <see langword="null"/> です。</param>
public sealed record CompositionDiagnostic(CompositionErrorCode Code, int? Line = null, int? Column = null);

/// <summary>確定した設定または合成できなかった理由を返します。</summary>
/// <param name="Configuration">成功時の構成。失敗時や取消時は <see langword="null"/> で、途中の設定は返しません。</param>
/// <param name="Diagnostics">失敗理由と特定できた位置。成功時は空です。</param>
public sealed record CompositionResult(ResolvedConfiguration? Configuration, IReadOnlyList<CompositionDiagnostic> Diagnostics)
{
    /// <summary>構成があり、診断が一件もない場合だけ真になります。</summary>
    public bool IsSuccess => Configuration is not null && Diagnostics.Count == 0;
}

/// <summary>全ファイルを合成した設定と、値が決まるまでの記録です。</summary>
/// <param name="Instances">インスタンス名をキーとした確定設定。</param>
/// <param name="Values">最終的な単一値、配列、空写像ごとの採用値と候補。パスは <c>/instances/worker/settings/port</c> の形式で、名前中の <c>~</c> と <c>/</c> はそれぞれ <c>~0</c> と <c>~1</c> に置き換えます。</param>
/// <param name="Includes">子の展開が完了した順の取り込み記録。除外した子は判定時に記録します。同じファイルを二度取り込むと二件になります。</param>
/// <param name="Sources">入力パスごとに最後に読み込んだ内容のハッシュとバイト数。</param>
public sealed record ResolvedConfiguration(
    IReadOnlyDictionary<string, ResolvedInstance> Instances,
    IReadOnlyDictionary<string, ResolvedValueTrace> Values,
    IReadOnlyList<IncludeDecision> Includes,
    IReadOnlyList<SourceFileFingerprint> Sources);

/// <summary>同じ名前と種別の設定を合成した一つのインスタンスです。</summary>
/// <param name="Name">引数参照を解決したインスタンス名。</param>
/// <param name="Kind">同名の設定を合成できるか判定する種別名。</param>
/// <param name="Settings">共通設定と上書きする項目を合成した後の設定。</param>
public sealed record ResolvedInstance(string Name, string Kind, ConfigValue.Mapping Settings);

/// <summary>値がどの文書のどの位置から、どの順で取り込まれたかを示します。</summary>
/// <param name="File">設定値または引数参照を記述したファイルの絶対パス。</param>
/// <param name="Line">値の開始行。1 から数え、位置を取得できない場合は 0 です。</param>
/// <param name="Column">値の開始列。1 から数え、位置を取得できない場合は 0 です。</param>
/// <param name="IncludePath">入口からこの値を記述したファイルまでの絶対パスを順に並べた経路。</param>
/// <param name="ApplicationOrder">候補の適用と子の展開完了に共通の、1 から始まる通し番号。大きいほど後に適用されます。</param>
public sealed record ValueOrigin(
    string File,
    int Line,
    int Column,
    IReadOnlyList<string> IncludePath,
    int ApplicationOrder);

/// <summary>合成時にある設定パスへ指定された値とその出典の組です。</summary>
/// <param name="Value">引数を解決した時点の候補値。後で上書きされた値も含みます。</param>
/// <param name="Origin">この候補の記述位置、取り込み経路と適用順。</param>
public sealed record ValueCandidate(ConfigValue Value, ValueOrigin Origin);

/// <summary>一つの設定パスについて最終的な値と、そこに至る候補を示します。</summary>
/// <param name="AdoptedValue">同じパスに最後に適用された値。</param>
/// <param name="AdoptedFrom">採用した候補の記述位置、取り込み経路と適用順。</param>
/// <param name="Candidates">適用順に並べた候補。採用した値も同じ値の繰り返しも省きません。</param>
/// <param name="ApplicationOrder">採用した候補の通し番号。候補リスト内の添字ではありません。</param>
public sealed record ResolvedValueTrace(
    ConfigValue AdoptedValue,
    ValueOrigin AdoptedFrom,
    IReadOnlyList<ValueCandidate> Candidates,
    int ApplicationOrder);

/// <summary>相対取り込みを採用または除外した記録です。</summary>
/// <param name="ParentFile">取り込みを記述した親ファイルの絶対パス。</param>
/// <param name="IncludedFile">親ファイルの位置を基準に解決した子ファイルの絶対パス。条件が偽なら空文字列。</param>
/// <param name="Line">親の取り込み項目が始まる行番号。1 から数えます。</param>
/// <param name="Column">親の取り込み項目が始まる列番号。1 から数えます。</param>
/// <param name="ApplicationOrder">子の展開または除外が完了したときの通し番号。値の候補と共通で、1 から数えます。</param>
public sealed record IncludeDecision(string ParentFile, string IncludedFile, int Line, int Column, int ApplicationOrder)
{
    /// <summary>条件なしは null、条件ありはその判定です。偽なら子を開かず IncludedFile は空文字列です。</summary>
    public bool? ConditionResult { get; init; }
}

/// <summary>合成時に読み込んだファイルの内容を後から照合するための記録です。</summary>
/// <param name="File">読み込んだファイルの絶対パス。</param>
/// <param name="Sha256">読み込んだバイト列の SHA-256 を小文字の 16 進数で表した文字列。</param>
/// <param name="Length">読み込んだファイルのバイト数。</param>
public sealed record SourceFileFingerprint(string File, string Sha256, long Length);
