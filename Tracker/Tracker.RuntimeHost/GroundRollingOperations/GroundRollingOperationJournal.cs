using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tracker.RuntimeHost;

/// <summary>呼び出し元が確保した設定元専用ディレクトリに、変更意図と反映根拠を別々に追記する。</summary>
internal sealed class GroundRollingOperationJournal(string directory, string scope)
{
    /// <summary>操作種別・復元元・解決済み候補値・受信連続区間を必須とする未公開の操作控え形式版。</summary>
    internal const int Version = 3;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>BとDを検査する。欠落、Bのみ、確定はそれぞれ別の結果。読取・検証エラーは伝える。</summary>
    internal (GroundRollingOperationIntent? Intent, GroundRollingOperationResult? Result) Read(GroundRollingOperationId id)
    {
        var intent = ReadFile<GroundRollingOperationIntent>(RecordPath(id, "intent"));
        var result = ReadFile<GroundRollingOperationResult>(RecordPath(id, "result"));
        if (intent is not null && (intent.Version != Version || intent.Request is null || !intent.Request.IsValid()
            || intent.Request.Id != id || intent.Request.Scope != scope || intent.RecordedAtUtc.Offset != TimeSpan.Zero || intent.SaveOrder <= 0
            || intent.Continuity == Guid.Empty || !GroundRollingOperationRequest.IsValidValue(intent.PreviousValue)
            || !GroundRollingOperationRequest.IsValidValue(intent.TargetValue) || intent.PreviousValue == intent.TargetValue
            || intent.Request.Kind == GroundRollingOperationKind.Set && intent.Request.Value != intent.TargetValue
            || intent.Request.RestoreSource is { } source && source.Intake != id.Intake))
            throw new InvalidDataException("地上減速度の変更意図を検証できません。");
        if (result is not null && (intent is null || !Matches(intent, result)))
            throw new InvalidDataException("地上減速度の反映根拠と変更意図が一致しません。");
        return (intent, result);
    }

    /// <summary>専用ディレクトリの確定名を列挙する。名前が不正な控えやディレクトリ読取障害も伝える。</summary>
    internal IEnumerable<(GroundRollingOperationId Id, bool IsIntent)> EnumerateRecordNames()
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var name = Path.GetFileName(path);
            var hasIntent = name.EndsWith(".intent.json", StringComparison.OrdinalIgnoreCase);
            var hasResult = name.EndsWith(".result.json", StringComparison.OrdinalIgnoreCase);
            if (!hasIntent && !hasResult) continue;

            if (name.Length != 65 + ".intent.json".Length || name[32] != '-'
                || !Guid.TryParseExact(name.AsSpan(0, 32), "N", out var intake)
                || !Guid.TryParseExact(name.AsSpan(33, 32), "N", out var operation))
                throw new InvalidDataException("地上減速度の操作記録の確定名を解釈できません。");

            var id = new GroundRollingOperationId(intake, operation);
            if (!id.IsValid() || name != Path.GetFileName(RecordPath(id, hasIntent ? "intent" : "result")))
                throw new InvalidDataException("地上減速度の操作記録の確定名が正規形ではありません。");
            yield return (id, hasIntent);
        }
    }

    /// <summary>読取障害時にB・Dそれぞれの確定名の有無を調べる。不明な場合は例外を伝える。</summary>
    internal (bool HasIntent, bool HasResult, bool IntentIsFile) ReadRecordPresence(GroundRollingOperationId id)
    {
        var intent = ReadAttributes(RecordPath(id, "intent"));
        var result = ReadAttributes(RecordPath(id, "result"));
        return (intent.HasValue, result.HasValue, intent.HasValue
            && (intent.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory);
    }

    /// <summary>名前の存在と内容の確定を区別し、アクセス不能を欠落とみなさない。</summary>
    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) when (new FileInfo(path).LinkTarget is null) { return null; }
    }

    /// <summary>適用に先立ち、元の意図を上書きせずに作成する。</summary>
    internal void WriteIntent(GroundRollingOperationIntent intent) =>
        WriteNew(RecordPath(intent.Request.Id, "intent"), intent);

    /// <summary>実効適用の成否を、元の意図とは別の確定名に追加する。</summary>
    internal void WriteResult(GroundRollingOperationResult result) =>
        WriteNew(RecordPath(result.Intent.Request.Id, "result"), result);

    /// <summary>元の意図と照合し、実変更と未適用それぞれの実効値・世代の組を検査する。</summary>
    internal static bool Matches(GroundRollingOperationIntent intent, GroundRollingOperationResult result)
    {
        if (result.Intent != intent || result.ConfirmedAtUtc.Offset != TimeSpan.Zero
            || result.PreviousValue != intent.PreviousValue) return false;

        return result.Outcome switch
        {
            GroundRollingOutcome.Applied =>
                result.Value == intent.TargetValue && result.Generation == intent.Request.BaseGeneration + 1,
            GroundRollingOutcome.Stopped or GroundRollingOutcome.NotApplied =>
                result.Value == intent.PreviousValue && result.Generation == intent.Request.BaseGeneration && result.InternalCutoffNs is null,
            _ => false
        };
    }

    /// <summary>正規化した区間と操作のIDから、設定元のディレクトリ内の確定名を得る。</summary>
    private string RecordPath(GroundRollingOperationId id, string kind) =>
        Path.Combine(directory, $"{id.Intake:N}-{id.Operation:N}.{kind}.json");

    /// <summary>確定名の欠落だけを未登録とし、壊れたリンクやデータの読取障害は伝える。</summary>
    private static T? ReadFile<T>(string path) where T : class
    {
        FileStream stream;
        try { stream = File.OpenRead(path); }
        catch (FileNotFoundException) when (new FileInfo(path).LinkTarget is null) { return null; }
        using (stream)
            return JsonSerializer.Deserialize<T>(stream, JsonOptions)
                ?? throw new InvalidDataException("地上減速度の操作記録に内容がありません。");
    }

    /// <summary>同じディレクトリの一時ファイルを同期してから、上書きせずに確定名へ移す。</summary>
    private static void WriteNew<T>(string path, T record)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        var ownsTemporary = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                JsonSerializer.Serialize(stream, record, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: false);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
