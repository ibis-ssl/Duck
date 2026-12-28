using System.Text.Json.Serialization;

namespace Tracker.RuntimeHost;

/// <summary>受付区間と区間内の操作を、文字列表記に依存せず識別する。</summary>
/// <param name="Intake">新規受付を許可する区間の識別子。</param>
/// <param name="Operation">要求元が区間内で一度だけ発行する操作識別子。</param>
internal readonly record struct GroundRollingOperationId(Guid Intake, Guid Operation)
{
    /// <summary>区間と操作の両方に識別子が指定されているか確認する。</summary>
    internal bool IsValid() => Intake != Guid.Empty && Operation != Guid.Empty;
}

/// <summary>明示設定と、値を指定せずに行う二つの復元を区別する。</summary>
internal enum GroundRollingOperationKind
{
    /// <summary>明示した値を設定する。</summary>
    Set = 1,
    /// <summary>起動時に確保した設計値へ戻す。</summary>
    RestoreDesign,
    /// <summary>指定した確定済みの実変更を取り消す値へ戻す。</summary>
    RestorePrevious
}

/// <summary>認可された設定元に対する正規化済みの要求。復元に目標値を含めない。</summary>
/// <param name="Id">受付区間を含む再送照合用の操作ID。</param>
/// <param name="Scope">呼び出し元で認可・正規化した設定元の識別子。</param>
/// <param name="Instance">要求の発行先である追跡処理個体。</param>
/// <param name="BaseGeneration">要求元が読み取った実効変更の世代。</param>
/// <param name="Value">明示設定の指定値（m/s²）。復元では null。</param>
/// <param name="Kind">明示設定・設計値復元・確定変更からの復元の区別。</param>
/// <param name="RestoreSource">復元元の確定変更ID。直前値復元以外では null。</param>
[method: JsonConstructor]
internal sealed record GroundRollingOperationRequest(
    GroundRollingOperationId Id, string Scope, Guid Instance, long BaseGeneration, float? Value,
    GroundRollingOperationKind Kind, GroundRollingOperationId? RestoreSource)
{
    /// <summary>地上減速度の値だけを明示して設定する要求を組み立てる。</summary>
    internal GroundRollingOperationRequest(GroundRollingOperationId id, string scope, Guid instance, long baseGeneration, float value)
        : this(id, scope, instance, baseGeneration, value, GroundRollingOperationKind.Set, null) { }

    /// <summary>永続記録と実効適用に渡せる形式・範囲か確認する。現行個体・世代の照合とは別に行う。</summary>
    internal bool IsValid() => Id.IsValid() && !string.IsNullOrWhiteSpace(Scope)
        && Instance != Guid.Empty && BaseGeneration >= 0 && BaseGeneration < long.MaxValue
        && Kind switch
        {
            GroundRollingOperationKind.Set => Value is { } value && IsValidValue(value) && RestoreSource is null,
            GroundRollingOperationKind.RestoreDesign => Value is null && RestoreSource is null,
            GroundRollingOperationKind.RestorePrevious => Value is null
                && RestoreSource is { } source && source.IsValid() && source != Id,
            _ => false
        };

    /// <summary>内部モデルと同じく、有限かつ非負の減速度だけを許す。</summary>
    internal static bool IsValidValue(float value) => float.IsFinite(value) && value >= 0;
}

/// <summary>B。設定変更の候補を有効化より先に固定する。これだけでは反映を認定しない。</summary>
/// <param name="Version">操作控えの形式版。</param>
/// <param name="Request">操作IDを含む正規化済みの要求。</param>
/// <param name="PreviousValue">受付時に確認した実効減速度（m/s²）。</param>
/// <param name="RecordedAtUtc">Bを書き始めたUTC時刻。</param>
/// <param name="SaveOrder">設定元内でのBの保存順。最初は1で、再起動しても引き継ぐ。</param>
/// <param name="TargetValue">受付側が確定した変更後の候補値（m/s²）。復元の要求値とは区別する。</param>
/// <param name="Continuity">変更受付時の受信連続区間。同じ受信状態に戻っても区間を再利用しない。</param>
internal sealed record GroundRollingOperationIntent(
    int Version, GroundRollingOperationRequest Request, float PreviousValue, DateTimeOffset RecordedAtUtc, long SaveOrder,
    float TargetValue, Guid Continuity);

/// <summary>適用処理が返した確定結果を分類する。</summary>
internal enum GroundRollingOutcome
{
    /// <summary>実効値を変更した。</summary>
    Applied = 1,
    /// <summary>受信停止・受信区間変更を確認し、旧値を保持した。</summary>
    Stopped,
    /// <summary>受信停止とは別の適用条件により、旧値を保持した。</summary>
    NotApplied
}

/// <summary>D。確定したBと追跡処理が返した実効値・世代を一緒に保持する。</summary>
/// <param name="Intent">照合対象のBの内容。</param>
/// <param name="Outcome">実効値の変更、停止、その他の未適用の区別。</param>
/// <param name="PreviousValue">適用処理が確認した変更前の実効減速度（m/s²）。</param>
/// <param name="Value">適用処理の結果として保持された実効減速度（m/s²）。</param>
/// <param name="Generation">適用処理の結果として確定した編集世代。</param>
/// <param name="InternalCutoffNs">実周期の内部適用時刻（ns）。未適用・原点なしの適用では null。</param>
/// <param name="ConfirmedAtUtc">適用処理の結果を受け取ったUTC時刻。</param>
internal sealed record GroundRollingOperationResult(
    GroundRollingOperationIntent Intent, GroundRollingOutcome Outcome,
    float PreviousValue, float Value, long Generation, long? InternalCutoffNs, DateTimeOffset ConfirmedAtUtc)
{
    /// <summary>保存済みの実効変更だけを履歴に渡せる。停止・未適用の操作控えは含まない。</summary>
    internal bool IsConfirmedChange() => Outcome == GroundRollingOutcome.Applied;
}

/// <summary>内部照合の結果。公開応答や保持の規約は定義しない。</summary>
internal enum GroundRollingOperationStatus
{
    /// <summary>B・Dの読戻しが一致した。適用されたかはDで判定する。</summary>
    Confirmed,
    /// <summary>現在の実行で適用処理が処理中。</summary>
    Pending,
    /// <summary>Bは保存済みだがDがなく、現在の実行に処理中の予約もない。</summary>
    Unconfirmed,
    /// <summary>保存または照合で障害があり、成否を確定できない。</summary>
    StorageUnavailable,
    /// <summary>同じIDは別の内容の要求に使用されている。</summary>
    DifferentRequest,
    /// <summary>認可済みの設定元と要求の設定元が異なる。</summary>
    WrongScope,
    /// <summary>要求の形式・指定値が不正なため適用できない。</summary>
    InvalidRequest,
    /// <summary>新規要求の発行個体または受付区間が現在のものと異なる。</summary>
    StaleInstance,
    /// <summary>新規要求の適用前世代が現在の編集世代と異なる。</summary>
    StaleGeneration,
    /// <summary>先行要求の適用・照合が未完了で、新規要求を開始できない。</summary>
    Busy,
    /// <summary>追跡の有効性・受信準備・録画の排他などの受付条件を満たさない。</summary>
    NotReady,
    /// <summary>新規要求が現在の実効値と同じで、変更を開始しない。</summary>
    Unchanged,
    /// <summary>既知の設計値または現在の実行に適用できる確定変更がない。</summary>
    RestoreUnavailable
}

/// <summary>永続確定済みのDだけを結果に含め、保存障害は別に保持する。</summary>
/// <param name="Status">受付・照合の状態。</param>
/// <param name="Result">読み戻して確認したD。未確定なら null。</param>
/// <param name="StorageError">保存・読取・照合で発生した内部障害。</param>
internal readonly record struct GroundRollingOperationReceipt(
    GroundRollingOperationStatus Status, GroundRollingOperationResult? Result = null, Exception? StorageError = null);

/// <summary>確定変更または反映未確認を表示するための行。復元可否はここでは決めない。</summary>
/// <param name="Intent">保存順・設定元・変更前後の値を保持するB。</param>
/// <param name="ConfirmedChange">実効値が変わったことを確認したD。Bだけの場合は null。</param>
/// <param name="IsCurrentRun">発行個体と受付区間が現在の実行と一致するときだけ true。</param>
internal sealed record GroundRollingHistoryEntry(
    GroundRollingOperationIntent Intent, GroundRollingOperationResult? ConfirmedChange, bool IsCurrentRun);

/// <summary>設定元の履歴読取結果。照合不能を空の履歴と区別する。</summary>
/// <param name="Entries">Bの保存順で並べた行。照合不能では null。</param>
/// <param name="StorageError">結果を読み取れなかった理由。正常時は null。</param>
internal sealed record GroundRollingHistoryRead(IReadOnlyList<GroundRollingHistoryEntry>? Entries, Exception? StorageError = null);
