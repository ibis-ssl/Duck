using Duck.Testing.Diagnostics;
using System.Text.Json.Serialization;

namespace Duck.Testing.RefereeDriver;

/// <summary>審判の指令と試合状況を、受信した一つのパケットから取り出した値です。</summary>
/// <param name="Command">現在の指令。</param>
/// <param name="CommandCounter">指令が更新されるたびに進む番号。</param>
/// <param name="YellowTeamName">黄チームの名前。</param>
/// <param name="Stage">試合の進行段階。</param>
/// <param name="PacketTimestamp">パケットの送信時刻（マイクロ秒）。</param>
/// <param name="BlueScore">青の得点。0 点と未取得は HasBlueScore で区別します。</param>
/// <param name="YellowScore">黄の得点。0 点と未取得は HasYellowScore で区別します。</param>
/// <param name="NextCommand">審判が予告した次の指令。</param>
/// <param name="DesignatedPositionX">ボール配置先の X 座標（ミリメートル）。</param>
/// <param name="DesignatedPositionY">ボール配置先の Y 座標（ミリメートル）。</param>
/// <param name="BlueTeamOnPositiveHalf">青が X 座標の正側を守る場合は true。</param>
/// <param name="StageTimeLeftMicroseconds">現在の段階の残り時間（マイクロ秒）。</param>
/// <param name="CommandTimestamp">現在の指令の発行時刻（マイクロ秒）。</param>
/// <param name="BlueTeamName">青チームの名前。</param>
/// <param name="SourceIdentifier">審判情報の送信元を識別する値。</param>
/// <param name="HasBlueTeamInfo">青のチーム情報が含まれていた場合は true。</param>
/// <param name="HasYellowTeamInfo">黄のチーム情報が含まれていた場合は true。</param>
/// <param name="HasBlueScore">青の得点が明示されていた場合は true。</param>
/// <param name="HasYellowScore">黄の得点が明示されていた場合は true。</param>
/// <param name="ReceivedAtUtc">パケットが受信された UTC 時刻。分からない場合は null。</param>
/// <param name="ReceivedAtUtcDiagnostic">受信時刻が不明な理由。理由を記録していなければ null。</param>
public sealed record RefereeCommandSnapshot(
    Referee.Types.Command Command,
    uint CommandCounter,
    string YellowTeamName = "",
    Referee.Types.Stage? Stage = null,
    ulong? PacketTimestamp = null,
    uint BlueScore = 0,
    uint YellowScore = 0,
    Referee.Types.Command? NextCommand = null,
    float? DesignatedPositionX = null,
    float? DesignatedPositionY = null,
    bool? BlueTeamOnPositiveHalf = null,
    long? StageTimeLeftMicroseconds = null,
    ulong? CommandTimestamp = null,
    string? BlueTeamName = null,
    string? SourceIdentifier = null,
    bool HasBlueTeamInfo = false,
    bool HasYellowTeamInfo = false,
    bool HasBlueScore = false,
    bool HasYellowScore = false,
    [property: JsonIgnore] DateTimeOffset? ReceivedAtUtc = null,
    [property: JsonIgnore] string? ReceivedAtUtcDiagnostic = null)
{
    internal string? OfficialPlacementEventId { get; init; }
    internal OfficialPlacementHandoffEvidence? OfficialPlacementHandoff { get; init; }
    internal bool HasCommandCounter { get; init; }
    internal long? ReceivedAtTimestamp { get; init; }
}

internal sealed record OfficialPlacementHandoffEvidence(string FailureEventId, Team FailedBy, ulong FailureTimestamp);

/// <summary>Send-time state needed to correlate one ball-only simulator placement with the SSL recording.</summary>
public sealed record SimulatorPlacementDispatchEvidence(
    string? RunId,
    long ObservationSequence,
    DateTimeOffset? SendStartedAtUtc,
    DateTimeOffset? SendCompletedAtUtc,
    string UdpCommand,
    uint CommandCounter,
    ulong? PacketTimestamp,
    string? UdpStage,
    string? UdpNextCommand,
    uint BlueScore,
    uint YellowScore,
    string ApiCommand,
    string ApiPhase,
    string? ApiStage,
    string? ApiNextCommand,
    string? ApiNextCommandForTeam,
    string? ApiCommandForTeam,
    uint? ApiBlueScore,
    uint? ApiYellowScore,
    float PlacementX,
    float PlacementY);

public enum GameControllerContinueAction
{
    ResumeFromHalt,
    NextCommand,
    ForceStart,
    NormalStart,
    StopGame,
    NextStage,
    EndGame,
}

public interface IRefereeCommandSource
{
    ValueTask<RefereeCommandSnapshot> WaitForChangeAsync(
        uint? previousCommandCounter,
        CancellationToken cancellationToken);
}

/// <summary>一回の周回で比較に使う審判パケットと管理 API の観測です。</summary>
/// <param name="RequestSequence">観測要求を識別する通し番号。</param>
/// <param name="Udp">同じ周回で参照した審判パケット。</param>
/// <param name="ApiCommand">API で観測した現在の指令。</param>
/// <param name="ApiPhase">API で観測した試合の状態。</param>
/// <param name="ApiStage">API で観測した試合の進行段階。</param>
/// <param name="ApiStageTimeLeft">API で観測した段階の残り時間。</param>
/// <param name="ApiSnapshot">取得できた場合の公開試合状態。</param>
/// <param name="ApiContinuation">取得できた場合の継続操作と試合の文脈。</param>
/// <param name="ApiAcquiredAtUtc">API の状態を取得した UTC 時刻。取得時刻が分からなければ null。</param>
public sealed record RefereeLifecycleObservation(
    long RequestSequence,
    RefereeCommandSnapshot Udp,
    string ApiCommand,
    string ApiPhase,
    string? ApiStage,
    TimeSpan? ApiStageTimeLeft,
    GameControllerMatchSnapshot? ApiSnapshot = null,
    GameControllerContinuationState? ApiContinuation = null,
    [property: JsonIgnore] DateTimeOffset? ApiAcquiredAtUtc = null)
{
    internal long? MatchedAtTimestamp { get; init; }
    internal long? UdpReceivedAtTimestamp { get; init; }
    internal long? ApiParsedAtTimestamp { get; init; }
    internal long? ApiMatchStateParsedAtTimestamp { get; init; }
    internal long? ApiContinuationParsedAtTimestamp { get; init; }
    internal TimeProvider? ObservationClock { get; init; }
    internal bool RequiresFreshPacketTimestamp { get; init; }
}

/// <summary>審判パケットを受信した時刻と、管理 API の値を取得した時刻を区別します。</summary>
/// <param name="UdpReceivedAtUtc">審判パケットの受信 UTC。未取得または不明なら null。</param>
/// <param name="ApiAcquiredAtUtc">API の値を取得した UTC。未取得なら null。</param>
/// <param name="UdpTimestampStatus">審判パケットの受信時刻が不明な理由。</param>
public sealed record RefereeLoopTimeEvidence(DateTimeOffset? UdpReceivedAtUtc, DateTimeOffset? ApiAcquiredAtUtc,
    string? UdpTimestampStatus = null);
/// <summary>周回の中で行った一つの読み取り・送信・待機の記録です。</summary>
/// <param name="Name">行った処理。</param>
/// <param name="StartedAtUtc">処理を始めた UTC 時刻。</param>
/// <param name="CompletedAtUtc">処理が終わった UTC 時刻。未完了なら null。</param>
/// <param name="Outcome">完了、失敗、取り消しなどの処理結果。</param>
public sealed record RefereeLoopOperationEvidence(string Name, DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc, string? Outcome);
/// <summary>周回の中で操作を選ぶか送るかを判断した時点の記録です。</summary>
/// <param name="EventName">判断または送信の段階。</param>
/// <param name="Action">候補または送信した操作。対象がなければ null。</param>
/// <param name="AtUtc">記録対象の UTC 時刻。</param>
/// <param name="Outcome">判断または送信の結果。</param>
public sealed record RefereeLoopActionEvidence(string EventName, string? Action, DateTimeOffset AtUtc, string? Outcome);

/// <summary>継続操作の送信直前または接続先の初回応答後に取り直した観測です。</summary>
/// <param name="RequestSequence">境界での観測要求番号。</param>
/// <param name="Command">審判パケットの指令。</param>
/// <param name="CommandCounter">審判パケットの指令番号。</param>
/// <param name="PacketTimestamp">審判パケットの送信時刻（マイクロ秒）。</param>
/// <param name="Stage">審判パケットの進行段階。</param>
/// <param name="UdpStageTimeLeftMicroseconds">審判パケットの残り時間（マイクロ秒）。</param>
/// <param name="UdpBlueScore">審判パケットで確認した青の得点。</param>
/// <param name="UdpYellowScore">審判パケットで確認した黄の得点。</param>
/// <param name="ApiCommand">API の指令。</param>
/// <param name="ApiPhase">API の試合状態。</param>
/// <param name="ApiStage">API の進行段階。</param>
/// <param name="ApiStageTimeLeft">API による残り時間。</param>
/// <param name="ApiBlueScore">API で確認した青の得点。</param>
/// <param name="ApiYellowScore">API で確認した黄の得点。</param>
/// <param name="Timestamps">この境界での UDP と API の時刻。</param>
/// <param name="Reason">境界で得た値を使った判断の理由。</param>
public sealed record RefereeLoopBoundaryEvidence(long RequestSequence, string Command, uint CommandCounter,
    ulong? PacketTimestamp, string? Stage, long? UdpStageTimeLeftMicroseconds, uint? UdpBlueScore,
    uint? UdpYellowScore, string ApiCommand, string ApiPhase, string? ApiStage, TimeSpan? ApiStageTimeLeft,
    uint? ApiBlueScore, uint? ApiYellowScore, RefereeLoopTimeEvidence Timestamps, string Reason);

/// <summary>継続操作の再判定に使う観測の取得箇所です。</summary>
internal enum RefereeLoopReadBoundary
{
    /// <summary>接続を開く前に送信可否を再判定した箇所です。</summary>
    PreSend,
    /// <summary>接続先の初回応答を受けた後で送信可否を再判定した箇所です。</summary>
    Socket
}

/// <summary>既存の審判判断を一周回分だけ、使った入力と判断結果を合わせて保存します。</summary>
/// <param name="LoopName">判断するループの名前。</param>
/// <param name="Iteration">同じループ内の 1 始まりの周回番号。</param>
/// <param name="StartedAtUtc">周回を始めた UTC 時刻。</param>
/// <param name="CompletedAtUtc">周回の記録を確定した UTC 時刻。</param>
/// <param name="PreviousRequestSequence">比較元の観測要求番号。</param>
/// <param name="ComparisonSnapshot">鮮度や変更の比較に使った以前の審判状態。</param>
/// <param name="ObservedSnapshot">今回の審判パケット。</param>
/// <param name="ComparisonRunningSample">時計進行の比較元。</param>
/// <param name="LifecycleObservation">今回の審判パケットと API の組。</param>
/// <param name="ContinuationState">再読み取りで得た継続状態。</param>
/// <param name="ContinuationReadAtUtc">継続状態を取得した UTC 時刻。</param>
/// <param name="PendingAction">前に送って効果の確認を待つ操作。</param>
/// <param name="PendingActionBeforeSnapshot">効果を確かめるための送信前の審判状態。</param>
/// <param name="PendingActionStage">送信前の進行段階。</param>
/// <param name="Decision">今回の周回の判定。</param>
/// <param name="FailureType">処理に失敗した場合の例外型名。</param>
/// <param name="PreviousCommandCounter">以前の審判指令番号。</param>
/// <param name="OperationName">判定の対象となった処理名。</param>
/// <param name="CandidateAction">審判に要求する候補の操作。</param>
/// <param name="FixturePreparation">シミュレーション準備の種類。</param>
/// <param name="FixturePreparationPerformed">準備を行ったか。該当しなければ null。</param>
/// <param name="FixturePreparationSendOutcome">準備指令の送信結果。</param>
/// <param name="ComparisonTimestamps">比較元の入力時刻。</param>
/// <param name="ObservedTimestamps">今回受けた審判パケットの時刻。</param>
/// <param name="LifecycleTimestamps">今回の審判パケットと API の時刻。</param>
/// <param name="RunningSampleTimestamps">時計進行の比較元を観測した時刻。</param>
/// <param name="Operations">周回中に実行した処理と時刻。</param>
/// <param name="ActionEvidence">操作の選択・送信に関する判断の記録。</param>
/// <param name="FirstRejectionReason">成立しなかった最初の条件。</param>
/// <param name="PendingActionBeforeTimestamps">効果確認の比較元を観測した時刻。</param>
/// <param name="ContinuationReadFailureAtUtc">継続状態の取得失敗を検出した UTC 時刻。</param>
/// <param name="ContinuationReadDiagnosticKind">継続状態を取得できなかった理由。</param>
/// <param name="PreSendBoundary">接続前の再判定で取り直した観測。</param>
/// <param name="SocketBoundary">接続先の初回応答後に取り直した観測。</param>
public sealed record RefereeLoopDecisionRecord(
    string LoopName,
    long Iteration,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    long? PreviousRequestSequence,
    RefereeCommandSnapshot? ComparisonSnapshot,
    RefereeCommandSnapshot? ObservedSnapshot,
    RefereeRunningSample? ComparisonRunningSample,
    RefereeLifecycleObservation? LifecycleObservation,
    GameControllerContinuationState? ContinuationState,
    DateTimeOffset? ContinuationReadAtUtc,
    string? PendingAction,
    RefereeCommandSnapshot? PendingActionBeforeSnapshot,
    string? PendingActionStage,
    string Decision,
    string? FailureType,
    uint? PreviousCommandCounter,
    string? OperationName,
    string? CandidateAction,
    string? FixturePreparation,
    bool? FixturePreparationPerformed,
    string? FixturePreparationSendOutcome,
    RefereeLoopTimeEvidence? ComparisonTimestamps = null,
    RefereeLoopTimeEvidence? ObservedTimestamps = null,
    RefereeLoopTimeEvidence? LifecycleTimestamps = null,
    RefereeLoopTimeEvidence? RunningSampleTimestamps = null,
    IReadOnlyList<RefereeLoopOperationEvidence>? Operations = null,
    IReadOnlyList<RefereeLoopActionEvidence>? ActionEvidence = null,
    string? FirstRejectionReason = null,
    RefereeLoopTimeEvidence? PendingActionBeforeTimestamps = null,
    DateTimeOffset? ContinuationReadFailureAtUtc = null,
    GameControllerStateReadDiagnosticKind? ContinuationReadDiagnosticKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RefereeLoopBoundaryEvidence? PreSendBoundary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RefereeLoopBoundaryEvidence? SocketBoundary = null);

/// <summary>審判の判断に使った入力と結果を一周回分だけ集めます。</summary>
/// <param name="loopName">判断するループの名前。</param>
/// <param name="iteration">同じループ内の 1 始まりの周回番号。</param>
/// <param name="previousRequestSequence">比較元の観測要求番号。</param>
/// <param name="comparisonSnapshot">今回と比較する以前の審判状態。</param>
/// <param name="pendingAction">送信済みで効果の確認を待つ操作。</param>
/// <param name="pendingActionBeforeSnapshot">効果確認に使う送信前の状態。</param>
/// <param name="pendingActionStage">送信前の進行段階。</param>
public sealed class RefereeLoopDecisionCapture(
    string loopName, long iteration, long? previousRequestSequence,
    RefereeCommandSnapshot? comparisonSnapshot = null,
    string? pendingAction = null,
    RefereeCommandSnapshot? pendingActionBeforeSnapshot = null,
    string? pendingActionStage = null)
{
    private readonly DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
    private long? priorRequestSequence = previousRequestSequence;
    private RefereeLifecycleObservation? lifecycleObservation;
    private RefereeLoopBoundaryEvidence? preSendBoundary;
    private RefereeLoopBoundaryEvidence? socketBoundary;
    private RefereeCommandSnapshot? observedSnapshot;
    private RefereeRunningSample? comparisonRunningSample;
    private GameControllerContinuationState? continuationState;
    private DateTimeOffset? continuationReadAtUtc;
    private DateTimeOffset? continuationReadFailureAtUtc;
    private GameControllerStateReadDiagnosticKind? continuationReadDiagnosticKind;
    private string? failureType;
    private readonly List<RefereeLoopOperationEvidence> operations = [];
    private readonly List<RefereeLoopActionEvidence> actionEvidence = [];
    private int? activeOperationIndex;
    /// <summary>今回の周回の判定です。</summary>
    public string? Decision { get; set; }
    /// <summary>現在または最後に開始した処理の名前です。</summary>
    public string? OperationName { get; private set; }
    /// <summary>直近に選んだ操作の候補です。</summary>
    public string? CandidateAction { get; private set; }
    /// <summary>試行したシミュレーション準備の種類です。</summary>
    public string? FixturePreparation { get; private set; }
    /// <summary>シミュレーション準備を行ったかを表します。</summary>
    public bool? FixturePreparationPerformed { get; private set; }
    /// <summary>シミュレーション準備の送信結果です。</summary>
    public string? FixturePreparationSendOutcome { get; private set; }
    /// <summary>成立しなかった最初の条件です。</summary>
    public string? FirstRejectionReason { get; set; }

    /// <summary>今回の審判パケットと対応する API の観測を記録します。</summary>
    /// <param name="observation">実際に判断に使った同じ周回の観測。</param>
    public void Observed(RefereeLifecycleObservation observation) => lifecycleObservation = observation;
    /// <summary>今回の審判パケットを記録します。</summary>
    /// <param name="snapshot">実際に判断に使った審判の状態。</param>
    public void Observed(RefereeCommandSnapshot snapshot) => observedSnapshot = snapshot;
    /// <summary>継続操作の再判定で取り直した観測を、最初の観測と別に記録します。</summary>
    /// <param name="boundary">どの再判定で取得したかを示す境界。</param>
    /// <param name="sample">再判定で使った審判パケットと API の観測。</param>
    internal void ObserveBoundary(RefereeLoopReadBoundary boundary, RefereeLifecycleObservation sample)
    {
        var udp = sample.Udp;
        var evidence = new RefereeLoopBoundaryEvidence(sample.RequestSequence, udp.Command.ToString(),
            udp.CommandCounter, udp.PacketTimestamp, udp.Stage?.ToString(), udp.StageTimeLeftMicroseconds,
            udp.HasBlueTeamInfo && udp.HasBlueScore ? udp.BlueScore : null,
            udp.HasYellowTeamInfo && udp.HasYellowScore ? udp.YellowScore : null,
            sample.ApiCommand, sample.ApiPhase, sample.ApiStage, sample.ApiStageTimeLeft,
            sample.ApiSnapshot?.BlueScore, sample.ApiSnapshot?.YellowScore,
            new(udp.ReceivedAtUtc, sample.ApiAcquiredAtUtc, udp.ReceivedAtUtcDiagnostic), "observation_received");
        if (boundary == RefereeLoopReadBoundary.PreSend) preSendBoundary = evidence;
        else socketBoundary = evidence;
    }

    /// <summary>指定した境界の観測に再判定の理由を付けます。</summary>
    /// <param name="boundary">理由を付ける境界。</param>
    /// <param name="reason">その観測を使った再判定の理由。</param>
    internal void ResolveBoundary(RefereeLoopReadBoundary boundary, string reason)
    {
        if (boundary == RefereeLoopReadBoundary.PreSend && preSendBoundary is { } preSend)
            preSendBoundary = preSend with { Reason = reason };
        else if (boundary == RefereeLoopReadBoundary.Socket && socketBoundary is { } socket)
            socketBoundary = socket with { Reason = reason };
    }
    /// <summary>時計の進行を照合した比較元を記録します。</summary>
    /// <param name="sample">比較に使った以前の観測。なければ null。</param>
    public void ComparedRunningSample(RefereeRunningSample? sample) => comparisonRunningSample = sample;
    /// <summary>追加で取得した継続状態と、その取得時刻を記録します。</summary>
    /// <param name="state">実際に読み取れた継続状態。</param>
    /// <param name="acquiredAtUtc">状態を取得した UTC 時刻。分からなければ null。</param>
    public void ContinuationRead(GameControllerContinuationState? state, DateTimeOffset? acquiredAtUtc = null)
    {
        continuationState = state;
        continuationReadAtUtc = state is null ? null : acquiredAtUtc;
        continuationReadFailureAtUtc = null;
        continuationReadDiagnosticKind = null;
    }
    /// <summary>継続状態の取得結果を、失敗時の理由と時刻も含めて記録します。</summary>
    /// <param name="read">継続状態の読み取り結果。</param>
    public void ContinuationRead(GameControllerContinuationStateReadResult read)
    {
        continuationState = read.State;
        continuationReadAtUtc = read.State is null ? null : read.AcquiredAtUtc;
        continuationReadFailureAtUtc = read.State is null ? read.FailureObservedAtUtc : null;
        continuationReadDiagnosticKind = read.State is null ? read.DiagnosticKind : null;
    }
    /// <summary>先行処理を閉じ、次の処理が指定されていれば開始時刻を記録します。</summary>
    /// <param name="operationName">次の処理名。null の場合は先行処理を閉じるだけ。</param>
    public void SetOperation(string? operationName)
    {
        if (operationName is null)
        {
            CompleteOperation("completed");
            return;
        }
        CompleteOperation("completed");
        OperationName = operationName;
        operations.Add(new(operationName, DateTimeOffset.UtcNow, null, null));
        activeOperationIndex = operations.Count - 1;
    }
    /// <summary>比較元の観測要求番号を記録します。</summary>
    /// <param name="requestSequence">比較元の番号。比較元がなければ null。</param>
    public void SetPreviousRequestSequence(long? requestSequence) => priorRequestSequence = requestSequence;
    /// <summary>継続操作の候補を選んだ時点を記録します。</summary>
    /// <param name="action">選んだ候補。未選択なら null。</param>
    /// <param name="eventName">候補を選んだ判断の名前。</param>
    public void SetCandidateAction(GameControllerContinueAction? action, string eventName = "candidate_selected")
    {
        CandidateAction = action?.ToString();
        actionEvidence.Add(new(eventName, CandidateAction, DateTimeOffset.UtcNow, null));
    }
    /// <summary>操作を選択または送信した経過を記録します。</summary>
    /// <param name="eventName">判断または送信の段階。</param>
    /// <param name="action">対象の操作。該当しなければ null。</param>
    /// <param name="outcome">その段階で分かった結果。</param>
    public void RecordActionEvent(string eventName, GameControllerContinueAction? action, string? outcome = null) =>
        actionEvidence.Add(new(eventName, action?.ToString(), DateTimeOffset.UtcNow, outcome));
    /// <summary>シミュレーション準備の有無と送信結果を記録します。</summary>
    /// <param name="name">準備の種類。</param>
    /// <param name="performed">準備を行ったか。該当しなければ null。</param>
    /// <param name="sendOutcome">準備の送信結果。</param>
    public void SetFixturePreparation(string name, bool? performed, string? sendOutcome)
    {
        FixturePreparation = name;
        FixturePreparationPerformed = performed;
        FixturePreparationSendOutcome = sendOutcome;
        actionEvidence.Add(new("fixture_preparation", name, DateTimeOffset.UtcNow, sendOutcome));
    }
    /// <summary>周回で失敗した処理と例外の種類を記録します。</summary>
    /// <param name="exception">周回で発生した例外。</param>
    public void Failure(Exception exception)
    {
        if (GameControllerStateClient.TryGetReadDiagnostic(exception, out var readDiagnostic))
        {
            continuationReadFailureAtUtc = readDiagnostic!.ObservedAtUtc;
            continuationReadDiagnosticKind = readDiagnostic.Kind;
        }
        if (Decision is not ("send_outcome_unknown" or "kickoff_command_counter_changed"))
            Decision = "failed";
        failureType = exception.GetType().Name;
        CompleteOperation(exception is OperationCanceledException ? "cancelled" : "failed");
    }
    private void CompleteOperation(string outcome)
    {
        if (activeOperationIndex is not { } index) return;
        operations[index] = operations[index] with { CompletedAtUtc = DateTimeOffset.UtcNow, Outcome = outcome };
        activeOperationIndex = null;
    }
    /// <summary>判断の記録を確定して通知します。通知先の例外は試合進行に戻しません。</summary>
    /// <param name="observer">確定した記録を受け取る処理。省略時は通知しません。</param>
    public void Emit(Action<RefereeLoopDecisionRecord>? observer)
    {
        if (observer is null) return;
        CompleteOperation("incomplete");
        try
        {
            static RefereeLoopTimeEvidence? Times(RefereeCommandSnapshot? udp, DateTimeOffset? api = null) =>
                udp?.ReceivedAtUtc is { } received || api is not null || udp?.ReceivedAtUtcDiagnostic is not null
                    ? new(udp?.ReceivedAtUtc, api, udp?.ReceivedAtUtcDiagnostic)
                    : null;
            observer(new(loopName, iteration, startedAtUtc, DateTimeOffset.UtcNow, priorRequestSequence, comparisonSnapshot,
                observedSnapshot, comparisonRunningSample,
                lifecycleObservation, continuationState, continuationReadAtUtc, pendingAction,
                pendingActionBeforeSnapshot, pendingActionStage, Decision ?? "incomplete", failureType,
                comparisonSnapshot?.CommandCounter, OperationName, CandidateAction, FixturePreparation,
                FixturePreparationPerformed, FixturePreparationSendOutcome,
                Times(comparisonSnapshot), Times(observedSnapshot),
                lifecycleObservation is null ? null : Times(lifecycleObservation.Udp, lifecycleObservation.ApiAcquiredAtUtc),
                comparisonRunningSample is null ? null : new(comparisonRunningSample.UdpReceivedAtUtc,
                    comparisonRunningSample.ApiAcquiredAtUtc), operations.ToArray(), actionEvidence.ToArray(), FirstRejectionReason,
                Times(pendingActionBeforeSnapshot), continuationReadFailureAtUtc,
                continuationReadDiagnosticKind, preSendBoundary, socketBoundary));
        }
        catch { }
    }
}

/// <summary>Bounded diagnostics for one STOP/NEXT FORCE_START decision and its observed result.</summary>
public sealed record RefereeContinuationDiagnostic(
    string EventName,
    string Reason,
    DateTimeOffset ObservedAtUtc,
    long RequestSequence,
    RefereeCommandSnapshot Udp,
    string ApiCommand,
    string ApiPhase,
    string? ApiStage,
    TimeSpan? ApiStageTimeLeft,
    GameControllerMatchSnapshot? ApiSnapshot,
    GameControllerContinuationState? ContinuationState,
    string UdpCommandName,
    string? UdpStageName,
    string? UdpNextCommandName,
    string? Action,
    uint? RelatedCommandCounter = null,
    string? ErrorType = null,
    string? RunId = null);

/// <summary>Waits on the existing RefereeObservationWorker updates; it does not start another poller.</summary>
public interface IRefereeLifecycleObservationSource
{
    Task<RefereeLifecycleObservation> WaitForNextAsync(
        long previousRequestSequence,
        CancellationToken cancellationToken);
}

public sealed record GameControllerContinueActionStatus(
    string Type,
    string ForTeam,
    string State,
    bool HasContinuationIssues,
    IReadOnlyList<string>? ContinuationIssues = null);

public sealed record GameControllerContinuationState(
    string Command,
    string Phase,
    string? Stage,
    TimeSpan? StageTimeLeft,
    IReadOnlyList<GameControllerContinueActionStatus> ContinueActions,
    string? NextCommand = null,
    string? NextCommandForTeam = null,
    uint? BlueScore = null,
    uint? YellowScore = null,
    float? PlacementX = null,
    float? PlacementY = null)
{
    internal string? ManualPlacementHint { get; init; }
}

public sealed record RefereeStateLossEvent(RefereeCommandSnapshot Snapshot)
{
    public const string ActiveCommandLostFailureReason = "REFEREE_STATE_LOSS";

    public string FailureReason => ActiveCommandLostFailureReason;

    public string ToFailureMessage() =>
        $"{FailureReason}: active referee command was lost during Yellow motion; " +
        $"observed {Snapshot.Command} at counter {Snapshot.CommandCounter}.";
}

internal sealed record RefereeMatchDeadline(TimeProvider Time, long StartedAt, TimeSpan Duration)
{
    internal TimeSpan Remaining => Duration - Time.GetElapsedTime(StartedAt);
}

public enum RefereeMatchTerminationKind
{
    PostGame,
    MaximumTimeReached,
}

/// <summary>試合の監視を終えた理由を表します。</summary>
public enum RefereeMatchTerminationCause
{
    /// <summary>試合終了を確認しましたが、終了理由を特定できません。</summary>
    Unknown,
    /// <summary>一方が 10 点以上かつ 2 点差以上となり、終了指令の送信後に試合終了を確認しました。</summary>
    ScoreDifference,
    /// <summary>試合時計の満了による終了指令の送信後に試合終了を確認しました。</summary>
    ClockExpiry,
    /// <summary>試合終了の確認前に、試験の待ち時間が上限に達しました。</summary>
    MaximumDuration,
}

/// <summary>試合終了を確認できたかどうかと、監視を終えた理由を返します。</summary>
/// <param name="Kind">試合終了の確認と時間上限への到達を区別する結果。</param>
/// <param name="LastSnapshot">判定時の最後の審判情報。</param>
/// <param name="Cause">監視を終えた理由。理由を指定しない場合は null。</param>
public sealed record RefereeMatchTerminationResult(
    RefereeMatchTerminationKind Kind,
    RefereeCommandSnapshot LastSnapshot,
    RefereeMatchTerminationCause? Cause = null)
{
    /// <summary>審判の試合終了状態を確認した場合に限り true を返します。</summary>
    public bool IsSuccess => Kind == RefereeMatchTerminationKind.PostGame;
}

public sealed class RefereeStateLostException(RefereeCommandSnapshot snapshot)
    : InvalidOperationException($"The referee left an active command: {snapshot.Command} ({snapshot.CommandCounter}).")
{
    public RefereeStateLossEvent StateLoss { get; } = new(snapshot);
}

public interface IGameControllerControlClient
{
    Task<bool?> ReadAutoContinueAsync(CancellationToken cancellationToken) =>
        Task.FromResult<bool?>(null);

    Task<bool> SetAutoContinueAsync(bool enabled, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken);

    Task SendContinueActionAsync(
        GameControllerContinueAction action,
        CancellationToken cancellationToken);

    /// <summary>送信直前の再判定に通った場合にだけ操作を送ります。既定実装は送信しません。</summary>
    /// <param name="action">試合を進めるために審判へ要求する操作。</param>
    /// <param name="validateAfterInitialOutput">接続先の初回応答を受信した後に、送信してよいかを再判定する処理。</param>
    /// <param name="cancellationToken">処理の取り消しを通知するトークン。</param>
    /// <returns>送信を完了した場合は true。審判が操作を適用したことまでは示しません。既定実装は false を返します。</returns>
    Task<bool> SendContinueActionAsync(
        GameControllerContinueAction action,
        Func<CancellationToken, Task<bool>> validateAfterInitialOutput,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(validateAfterInitialOutput);
        cancellationToken.ThrowIfCancellationRequested();
        // A legacy client cannot place this validation between its initial server output and
        // the actual send. Fail closed; implementations with a real send boundary override this.
        return Task.FromResult(false);
    }
}

/// <summary>継続状態の読み取り結果と、取得または失敗を観測した時刻です。</summary>
/// <param name="State">読み取った継続状態。取得できなければ null。</param>
/// <param name="AcquiredAtUtc">継続状態を取得した UTC 時刻。</param>
/// <param name="DiagnosticKind">取得できなかった理由。区別できない場合は null。</param>
/// <param name="FailureObservedAtUtc">失敗を検出した UTC 時刻。</param>
public sealed record GameControllerContinuationStateReadResult(
    GameControllerContinuationState? State, DateTimeOffset? AcquiredAtUtc,
    GameControllerStateReadDiagnosticKind? DiagnosticKind = null,
    DateTimeOffset? FailureObservedAtUtc = null);

/// <summary>継続状態を、その状態を取得した時刻とともに読めるクライアントです。</summary>
public interface ITimedGameControllerControlClient
{
    /// <summary>次の操作を検討するための状態を時刻付きで読み取ります。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <returns>値がある場合は取得時刻、失敗した場合は取得できなかった理由と時刻を含む結果。</returns>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
        CancellationToken cancellationToken);
}

/// <summary>開発試合の開始と再開を、審判からの観測で確認しながら進めます。</summary>
public sealed class RefereeDriverFixture
{
    private readonly IRefereeCommandSource commandSource;
    private readonly IGameControllerControlClient controlClient;
    private readonly IRefereeLifecycleObservationSource? lifecycleObservations;

    public RefereeDriverFixture(
        IRefereeCommandSource commandSource,
        IGameControllerControlClient controlClient,
        IRefereeLifecycleObservationSource? lifecycleObservations = null)
    {
        this.commandSource = commandSource;
        this.controlClient = controlClient;
        this.lifecycleObservations = lifecycleObservations;
    }

    public Task<bool?> ReadAutoContinueAsync(CancellationToken cancellationToken) =>
        controlClient.ReadAutoContinueAsync(cancellationToken);

    public Task<bool> SetAutoContinueAsync(bool enabled, CancellationToken cancellationToken) =>
        controlClient.SetAutoContinueAsync(enabled, cancellationToken);

    public Task<GameControllerContinuationState?> ReadContinuationStateAsync(CancellationToken cancellationToken) =>
        controlClient.ReadContinuationStateAsync(cancellationToken);

    /// <summary>キックオフを準備し、新しい試合開始指令を観測するまで待ちます。</summary>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <param name="beforeNextCommand">次の指令を要求する前に実行する任意の処理。</param>
    /// <param name="observeLifecycle">取得した途中の試合状態を受け取る処理。</param>
    /// <param name="onLoopDecision">周回ごとの判断を診断目的で受け取る処理。</param>
    /// <returns>開始を確認した審判パケット。</returns>
    /// <exception cref="InvalidOperationException">必要な新しい指令を確認できないとき。</exception>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    public async Task<RefereeCommandSnapshot> DriveToActiveAsync(
        CancellationToken cancellationToken,
        Func<RefereeCommandSnapshot, CancellationToken, Task>? beforeNextCommand = null,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? observeLifecycle = null,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null)
    {
        var (preparation, _, receiveIteration) = await PrepareAndSendNormalStartAsync(cancellationToken, beforeNextCommand, observeLifecycle, onLoopDecision: onLoopDecision);
        var capture = new RefereeLoopDecisionCapture("start_initial", receiveIteration, null, preparation);
        try
        {
            var active = await commandSource.WaitForChangeAsync(
                preparation.CommandCounter,
                cancellationToken);
            capture.Observed(active);
            EnsureNewerSnapshot(preparation, active, "NORMAL_START");
            if (active.Command != Referee.Types.Command.NormalStart)
            {
                throw new InvalidOperationException(
                    $"Game Controller did not reach NORMAL_START after NORMAL_START; observed {active.Command}.");
            }

            capture.Decision = "normal_start_received";
            return active;
        }
        catch (Exception exception)
        {
            capture.Failure(exception);
            throw;
        }
        finally
        {
            capture.Emit(onLoopDecision);
        }
    }

    internal async Task<RefereeCommandSnapshot?> SendInitialKickoffAsync(
        Func<RefereeCommandSnapshot, CancellationToken, Task> sendNormalStart, CancellationToken cancellationToken,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null)
    {
        var (_, sentAfter, _) = await PrepareAndSendNormalStartAsync(cancellationToken, null, null, sendNormalStart, onLoopDecision);
        return sentAfter;
    }

    private async Task<(RefereeCommandSnapshot Preparation, RefereeCommandSnapshot? SentAfter, long ReceiveIteration)> PrepareAndSendNormalStartAsync(
        CancellationToken cancellationToken,
        Func<RefereeCommandSnapshot, CancellationToken, Task>? beforeNextCommand,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? observeLifecycle,
        Func<RefereeCommandSnapshot, CancellationToken, Task>? sendNormalStart = null,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null)
    {
        RefereeCommandSnapshot initial;
        var initialCapture = new RefereeLoopDecisionCapture("start_initial", 1, null);
        try
        {
            initial = await commandSource.WaitForChangeAsync(null, cancellationToken);
            initialCapture.Observed(initial);
            if (initial.Command is not (Referee.Types.Command.Halt or Referee.Types.Command.Stop))
                throw new InvalidOperationException(
                    $"Expected initial referee command HALT or STOP, but observed {initial.Command}.");
            initialCapture.Decision = initial.Command == Referee.Types.Command.Halt
                ? "initial_halt_received"
                : "initial_stop_received";
        }
        catch (Exception exception)
        {
            initialCapture.Failure(exception);
            throw;
        }
        finally
        {
            initialCapture.Emit(onLoopDecision);
        }
        var stop = initial;
        if (initial.Command == Referee.Types.Command.Halt)
        {
            var stopCapture = new RefereeLoopDecisionCapture("start_initial", 2, null, initial);
            stopCapture.SetCandidateAction(GameControllerContinueAction.ResumeFromHalt);
            stopCapture.SetOperation("send_continue_action");
            try
            {
                await controlClient.SendContinueActionAsync(
                    GameControllerContinueAction.ResumeFromHalt,
                    cancellationToken);
                stopCapture.Decision = "send_completed_locally";
                stopCapture.SetOperation(null);
            }
            catch (Exception exception)
            {
                stopCapture.Failure(exception);
                stopCapture.Decision = "send_outcome_unknown";
                throw;
            }
            finally
            {
                stopCapture.Emit(onLoopDecision);
            }

            stopCapture = new RefereeLoopDecisionCapture("start_initial", 3, null, initial);
            stopCapture.SetOperation("wait_for_referee_command");
            try
            {
                stop = await commandSource.WaitForChangeAsync(
                    initial.CommandCounter,
                    cancellationToken);
                stopCapture.SetOperation(null);
                stopCapture.Observed(stop);
                EnsureNewerSnapshot(initial, stop, "RESUME_FROM_HALT");
                if (stop.Command != Referee.Types.Command.Stop)
                    throw new InvalidOperationException(
                        $"Game Controller did not reach STOP after RESUME_FROM_HALT; observed {stop.Command}.");
                stopCapture.Decision = "stop_after_resume_from_halt";
            }
            catch (Exception exception)
            {
                stopCapture.Failure(exception);
                throw;
            }
            finally
            {
                stopCapture.Emit(onLoopDecision);
            }
        }

        if (beforeNextCommand is not null)
            await beforeNextCommand(stop, cancellationToken).ConfigureAwait(false);

        var nextCommandSend = new RefereeLoopDecisionCapture("next_command_send", 1, null, stop);
        nextCommandSend.SetCandidateAction(GameControllerContinueAction.NextCommand);
        nextCommandSend.SetOperation("send_continue_action");
        try
        {
            await controlClient.SendContinueActionAsync(
                GameControllerContinueAction.NextCommand,
                cancellationToken);
            nextCommandSend.Decision = "send_completed_locally";
            nextCommandSend.SetOperation(null);
        }
        catch (Exception exception)
        {
            nextCommandSend.Failure(exception);
            nextCommandSend.Decision = "send_outcome_unknown";
            throw;
        }
        finally
        {
            nextCommandSend.Emit(onLoopDecision);
        }

        var previous = stop;
        var lifecycleRequestSequence = 0L;
        RefereeCommandSnapshot preparation;
        long preparationIteration = 0;
        while (true)
        {
            preparationIteration++;
            var preparationCapture = new RefereeLoopDecisionCapture("start_preparation",
                preparationIteration, null, previous);
            try
            {
                preparationCapture.SetOperation("wait_for_referee_command");
                var next = await commandSource.WaitForChangeAsync(previous.CommandCounter, cancellationToken)
                    .ConfigureAwait(false);
                preparationCapture.SetOperation(null);
                preparationCapture.Observed(next);
                EnsureNewerSnapshot(previous, next, "NEXT_COMMAND");
                if (IsPreparation(next.Command))
                {
                    preparation = next;
                    preparationCapture.Decision = "preparation_received";
                    break;
                }

                if (!IsBallPlacement(next.Command) || observeLifecycle is null || lifecycleObservations is null)
                    throw new InvalidOperationException(
                        $"Game Controller did not reach a PREPARE_KICKOFF command after NEXT_COMMAND; observed {next.Command}.");

                preparationCapture.SetOperation("wait_for_lifecycle_observation");
                preparationCapture.SetPreviousRequestSequence(lifecycleRequestSequence);
                var observation = await lifecycleObservations.WaitForNextAsync(
                    lifecycleRequestSequence, cancellationToken).ConfigureAwait(false);
                preparationCapture.SetOperation(null);
                preparationCapture.Observed(observation);
                if (observation.RequestSequence <= lifecycleRequestSequence)
                    throw new InvalidOperationException(
                        "Game Controller lifecycle observation sequence did not advance while matching official ball placement after NEXT_COMMAND.");
                lifecycleRequestSequence = observation.RequestSequence;
                if (observation.Udp.CommandCounter != next.CommandCounter ||
                    observation.Udp.Command != next.Command ||
                    !IsAlignedLifecycleObservation(observation) ||
                    !GameControllerStateMapping.MatchesUdpCommand(observation.ApiSnapshot, observation.Udp))
                    throw new InvalidOperationException(
                        $"Could not match official {next.Command} counter {next.CommandCounter} to the current Game Controller lifecycle before continuing kickoff setup.");

                preparationCapture.SetOperation("observe_lifecycle_callback");
                await observeLifecycle(observation, cancellationToken).ConfigureAwait(false);
                preparationCapture.SetOperation(null);
                previous = next;
                preparationCapture.Decision = "continue_matched_ball_placement";
            }
            catch (Exception exception)
            {
                preparationCapture.Failure(exception);
                throw;
            }
            finally
            {
                preparationCapture.Emit(onLoopDecision);
            }
        }

        var ready = await WaitForNormalStartReadinessAsync(
            preparation, lifecycleRequestSequence, cancellationToken, onLoopDecision).ConfigureAwait(false);

        if (ready is not null)
        {
            var normalStartSend = new RefereeLoopDecisionCapture("normal_start_send", 1,
                lifecycleRequestSequence, preparation);
            normalStartSend.SetCandidateAction(GameControllerContinueAction.NormalStart);
            normalStartSend.SetOperation("send_continue_action");
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sendNormalStart is null)
                    await controlClient.SendContinueActionAsync(GameControllerContinueAction.NormalStart, cancellationToken);
                else
                    await sendNormalStart(ready, cancellationToken);
                normalStartSend.Decision = "send_completed_locally";
                normalStartSend.SetOperation(null);
            }
            catch (Exception exception)
            {
                normalStartSend.Failure(exception);
                normalStartSend.Decision = "send_outcome_unknown";
                throw;
            }
            finally
            {
                normalStartSend.Emit(onLoopDecision);
            }
        }

        return (preparation, ready, initial.Command == Referee.Types.Command.Halt ? 4 : 2);
    }

    /// <summary>新しい STOP の後で、審判が予告した直接フリーキックを実際に指令するまで待ちます。</summary>
    /// <param name="stop">次の指令が直接フリーキックである STOP の観測。</param>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <param name="observeLifecycle">途中の状態を受け取る任意の処理。</param>
    /// <returns>再開を確認した審判パケット。</returns>
    /// <exception cref="ArgumentNullException">STOP の観測が null のとき。</exception>
    /// <exception cref="ArgumentException">STOP でないか、次の指令が直接フリーキックでないとき。</exception>
    /// <exception cref="InvalidOperationException">状態の観測元がない、観測が後退した、または再開前に試合が終了したとき。</exception>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    public async Task<RefereeCommandSnapshot> WaitForDirectFreeAfterStopAsync(
        RefereeCommandSnapshot stop,
        CancellationToken cancellationToken,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? observeLifecycle = null)
    {
        ArgumentNullException.ThrowIfNull(stop);
        if (stop.Command != Referee.Types.Command.Stop || !IsDirectFree(stop.NextCommand))
            throw new ArgumentException(
                "A fresh STOP snapshot with a direct-free next command is required before waiting for the official restart.",
                nameof(stop));
        if (lifecycleObservations is null)
            throw new InvalidOperationException(
                "A current Game Controller lifecycle observer is required before waiting for a restart after STOP.");

        long requestSequence = 0;
        while (true)
        {
            var observation = await lifecycleObservations.WaitForNextAsync(
                requestSequence, cancellationToken).ConfigureAwait(false);
            if (observation.RequestSequence <= requestSequence)
                throw new InvalidOperationException(
                    "Game Controller lifecycle observation sequence did not advance while waiting for a restart after STOP.");
            requestSequence = observation.RequestSequence;

            if (observation.Udp.CommandCounter <= stop.CommandCounter)
                continue;
            EnsureNonRegressingSnapshot(stop, observation.Udp);

            // Let a caller apply an existing, evidence-gated fixture to official
            // intermediate states (for example BALL_PLACEMENT) while this method
            // continues to wait for the referee's own direct-free transition.
            if (observeLifecycle is not null)
                await observeLifecycle(observation, cancellationToken).ConfigureAwait(false);

            if (observation.Udp.Stage == Referee.Types.Stage.PostGame)
                throw new InvalidOperationException(
                    "The referee reached POST_GAME before an active command resumed after STOP.");
            if (observation.Udp.Command != stop.NextCommand || !IsAlignedLifecycleObservation(observation))
                continue;

            if (!GameControllerStateMapping.MatchesUdpCommand(observation.ApiSnapshot, observation.Udp))
                continue;

            var continuationRead = await ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false);
            var continuation = continuationRead.State;
            if (!IsCurrentContinuationContext(continuation, observation) ||
                continuation!.Stage != observation.ApiStage ||
                continuation.BlueScore != observation.Udp.BlueScore ||
                continuation.YellowScore != observation.Udp.YellowScore)
                continue;

            return observation.Udp;
        }
    }

    private async Task<RefereeCommandSnapshot?> WaitForNormalStartReadinessAsync(
        RefereeCommandSnapshot preparation,
        long previousRequestSequence,
        CancellationToken cancellationToken,
        Action<RefereeLoopDecisionRecord>? onLoopDecision)
    {
        if (lifecycleObservations is null)
            throw new InvalidOperationException(
                "A current Game Controller lifecycle observer is required before NORMAL_START.");

        var requestSequence = previousRequestSequence;
        long iteration = 0;
        while (true)
        {
            iteration++;
            var capture = new RefereeLoopDecisionCapture("normal_start_readiness", iteration, requestSequence, preparation);
            capture.SetCandidateAction(GameControllerContinueAction.NormalStart);
            try
            {
            capture.SetOperation("wait_for_lifecycle_observation");
            var observation = await lifecycleObservations.WaitForNextAsync(requestSequence, cancellationToken).ConfigureAwait(false);
            capture.SetOperation(null);
            capture.Observed(observation);
            if (observation.RequestSequence <= requestSequence)
                throw new InvalidOperationException(
                    "Game Controller lifecycle observation sequence did not advance before NORMAL_START.");
            requestSequence = observation.RequestSequence;

            if (IsAlreadyStartedAfterPreparation(preparation, observation))
            {
                capture.Decision = "already_started_after_preparation";
                return null;
            }

            EnsurePreparationContext(preparation, observation.Udp);
            if (!IsAlignedLifecycleObservation(observation) ||
                !IsKickoffLifecycleContext(preparation, observation))
            {
                capture.Decision = "continue_api_udp_or_kickoff_context_mismatch";
                continue;
            }

            capture.SetOperation("read_continuation_state");
            var continuationRead = await ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false);
            var current = continuationRead.State;
            capture.SetOperation(null);
            capture.ContinuationRead(continuationRead);
            if (!IsCurrentKickoffContinuationContext(preparation, observation, current))
            {
                capture.Decision = "continue_continuation_context_mismatch";
                continue;
            }

            if (current!.ContinueActions.Any(action =>
                    string.Equals(action.Type, "NORMAL_START", StringComparison.Ordinal) &&
                    string.Equals(action.ForTeam, "UNKNOWN", StringComparison.Ordinal) &&
                    string.Equals(action.State, "READY_AUTO", StringComparison.Ordinal) &&
                    !action.HasContinuationIssues))
            {
                capture.Decision = "normal_start_ready_auto";
                return observation.Udp;
            }
            capture.Decision = "continue_normal_start_not_ready";
            }
            catch (Exception exception)
            {
                capture.Failure(exception);
                throw;
            }
            finally
            {
                capture.Emit(onLoopDecision);
            }
        }
    }

    private static bool IsAlreadyStartedAfterPreparation(
        RefereeCommandSnapshot preparation,
        RefereeLifecycleObservation observation)
    {
        var active = observation.Udp;
        var api = observation.ApiSnapshot;
        return active.Command == Referee.Types.Command.NormalStart &&
            active.CommandCounter == unchecked(preparation.CommandCounter + 1) &&
            active.Stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf &&
            active.YellowTeamName == preparation.YellowTeamName &&
            active.BlueScore == preparation.BlueScore && active.YellowScore == preparation.YellowScore &&
            (preparation.PacketTimestamp is not { } previousTimestamp ||
                active.PacketTimestamp is { } currentTimestamp && currentTimestamp > previousTimestamp) &&
            api is not null && api.Stage == observation.ApiStage &&
            GameControllerStateMapping.MatchesUdpCommand(api, active);
    }

    private async Task<GameControllerContinuationStateReadResult> ReadContinuationStateWithTimingAsync(
        CancellationToken cancellationToken)
    {
        if (controlClient is ITimedGameControllerControlClient timed)
            return await timed.ReadContinuationStateWithTimingAsync(cancellationToken).ConfigureAwait(false);
        var state = await controlClient.ReadContinuationStateAsync(cancellationToken).ConfigureAwait(false);
        return new(state, state is null ? null : DateTimeOffset.UtcNow);
    }

    private static void EnsurePreparationContext(
        RefereeCommandSnapshot preparation,
        RefereeCommandSnapshot current)
    {
        if (current.Command != preparation.Command || current.CommandCounter != preparation.CommandCounter ||
            current.Stage != preparation.Stage || current.YellowTeamName != preparation.YellowTeamName ||
            current.BlueScore != preparation.BlueScore || current.YellowScore != preparation.YellowScore ||
            current.NextCommand != preparation.NextCommand ||
            preparation.PacketTimestamp is { } previousTimestamp &&
                current.PacketTimestamp is { } currentTimestamp && currentTimestamp < previousTimestamp)
            throw new InvalidOperationException(
                "The referee preparation context changed before the Game Controller offered NORMAL_START.");
    }

    private static bool IsKickoffLifecycleContext(
        RefereeCommandSnapshot preparation,
        RefereeLifecycleObservation observation)
    {
        if (observation.ApiSnapshot is not { } api ||
            preparation.Command is not (Referee.Types.Command.PrepareKickoffBlue or Referee.Types.Command.PrepareKickoffYellow))
            return false;

        if (preparation.Stage is not (Referee.Types.Stage.NormalFirstHalfPre or Referee.Types.Stage.NormalSecondHalfPre))
            return false;

        var expectedTeam = preparation.Command == Referee.Types.Command.PrepareKickoffBlue ? "BLUE" : "YELLOW";
        // Desktop GC 3.20.3 emits the team-specific PREPARE_KICKOFF command here;
        // Linux match GC e267c58 overrides UDP next_command to NORMAL_START. Both
        // require the same fresh API KICKOFF/team context before starting.
        var validPreparationNextCommand = observation.Udp.NextCommand == preparation.Command ||
            observation.Udp.NextCommand == Referee.Types.Command.NormalStart;
        return api.Command == GameControllerCommandKind.Kickoff &&
            api.Phase == GameControllerMatchPhase.Kickoff &&
            api.Stage == observation.ApiStage &&
            validPreparationNextCommand &&
            api.NextCommand == "KICKOFF" && api.NextCommandForTeam == expectedTeam &&
            api.CommandForTeam == expectedTeam && api.PhaseForTeam == expectedTeam &&
            api.BlueScore == preparation.BlueScore && api.YellowScore == preparation.YellowScore;
    }

    private static bool IsCurrentKickoffContinuationContext(
        RefereeCommandSnapshot preparation,
        RefereeLifecycleObservation observation,
        GameControllerContinuationState? context)
    {
        if (context is null || !IsCurrentContinuationContext(context, observation) ||
            !IsKickoffLifecycleContext(preparation, observation))
            return false;

        var expectedTeam = preparation.Command == Referee.Types.Command.PrepareKickoffBlue ? "BLUE" : "YELLOW";
        return context.NextCommand == "KICKOFF" && context.NextCommandForTeam == expectedTeam &&
            context.BlueScore == preparation.BlueScore && context.YellowScore == preparation.YellowScore;
    }

    public static async Task<T> WaitForMotionWhileActiveAsync<T>(
        IRefereeCommandSource commandSource,
        RefereeCommandSnapshot activeSnapshot,
        TimeSpan motionTimeout,
        Func<CancellationToken, Task<T>> waitForMotionAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commandSource);
        ArgumentNullException.ThrowIfNull(activeSnapshot);
        ArgumentNullException.ThrowIfNull(waitForMotionAsync);
        if (motionTimeout <= TimeSpan.Zero || motionTimeout == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(motionTimeout));
        }

        if (!IsActive(activeSnapshot.Command))
        {
            throw new ArgumentException("The initial referee snapshot must be active.", nameof(activeSnapshot));
        }

        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var motionCancellation = CancellationTokenSource.CreateLinkedTokenSource(waitCancellation.Token);
        motionCancellation.CancelAfter(motionTimeout);
        var refereeLossTask = WaitForStateLossAsync(commandSource, activeSnapshot, waitCancellation.Token);
        var motionTask = RunMotionWaitAsync(waitForMotionAsync, motionCancellation.Token);

        try
        {
            var completed = await Task.WhenAny(motionTask, refereeLossTask);
            // Preserve a loss that was already observed when both waits finish concurrently.
            if (completed == refereeLossTask || refereeLossTask.IsCompleted)
            {
                var lostSnapshot = await refereeLossTask;
                throw new RefereeStateLostException(lostSnapshot);
            }

            return await motionTask;
        }
        finally
        {
            waitCancellation.Cancel();
            await ObserveCompletionAsync(motionTask);
            await ObserveCompletionAsync(refereeLossTask);
        }
    }

    public static async Task<RefereeMatchTerminationResult> WaitForMatchTerminationAsync(
        IRefereeCommandSource commandSource,
        RefereeCommandSnapshot latestSnapshot,
        TimeSpan maximumDuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commandSource);
        ArgumentNullException.ThrowIfNull(latestSnapshot);
        if (maximumDuration <= TimeSpan.Zero || maximumDuration == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDuration));
        }

        var lastSnapshot = latestSnapshot;
        if (lastSnapshot.Stage == Referee.Types.Stage.PostGame)
        {
            return new(RefereeMatchTerminationKind.PostGame, lastSnapshot);
        }

        using var maximumDurationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        maximumDurationCancellation.CancelAfter(maximumDuration);

        while (true)
        {
            RefereeCommandSnapshot next;
            try
            {
                next = await commandSource.WaitForChangeAsync(
                    lastSnapshot.CommandCounter,
                    maximumDurationCancellation.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
            }

            EnsureNewerSnapshot(lastSnapshot, next, "match termination");

            lastSnapshot = next;
            if (next.Stage == Referee.Types.Stage.PostGame)
            {
                return new(RefereeMatchTerminationKind.PostGame, next);
            }
        }
    }

    /// <summary>前後半の通常試合を進め、試合終了か規定時間の到達を観測します。</summary>
    /// <param name="latestSnapshot">比較に使う最後に確認した審判の状態。</param>
    /// <param name="maximumDuration">試合を進める最大時間。</param>
    /// <param name="cancellationToken">呼び出し元の取り消しを通知するトークン。</param>
    /// <param name="onObservation">各周回の審判パケットと API の観測を受け取る処理。</param>
    /// <param name="onDiagnostic">継続操作の診断を受け取る処理。</param>
    /// <param name="onLoopDecision">確定した各周回の判断を受け取る処理。</param>
    /// <param name="onLoopObservation">観測を扱い、その判断材料を同じ周回に追加する処理。</param>
    /// <returns>終了理由と最後に確認した審判の状態。</returns>
    /// <exception cref="ArgumentNullException">比較元の状態が null のとき。</exception>
    /// <exception cref="ArgumentOutOfRangeException">最大時間が正の有限値ではないとき。</exception>
    /// <exception cref="InvalidOperationException">観測元がない、または審判の状態が進行の前提に反するとき。</exception>
    /// <exception cref="OperationCanceledException">呼び出し元が処理を取り消したとき。</exception>
    public Task<RefereeMatchTerminationResult> ContinueMatchUntilPostGameAsync(
        RefereeCommandSnapshot latestSnapshot,
        TimeSpan maximumDuration,
        CancellationToken cancellationToken,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? onObservation = null,
        Action<RefereeContinuationDiagnostic>? onDiagnostic = null,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null,
        Func<RefereeLifecycleObservation, RefereeLoopDecisionCapture, CancellationToken, Task>? onLoopObservation = null) =>
        ContinueMatchUntilPostGameAsync(latestSnapshot, maximumDuration, cancellationToken, onObservation, onDiagnostic, null, onLoopDecision, onLoopObservation);

    internal async Task<RefereeMatchTerminationResult> ContinueMatchUntilPostGameAsync(
        RefereeCommandSnapshot latestSnapshot,
        TimeSpan maximumDuration,
        CancellationToken cancellationToken,
        Func<RefereeLifecycleObservation, CancellationToken, Task>? onObservation,
        Action<RefereeContinuationDiagnostic>? onDiagnostic,
        RefereeMatchDeadline? absoluteDeadline,
        Action<RefereeLoopDecisionRecord>? onLoopDecision = null,
        Func<RefereeLifecycleObservation, RefereeLoopDecisionCapture, CancellationToken, Task>? onLoopObservation = null,
        Action<string?, RefereeLifecycleObservation>? onEndGameDecision = null)
    {
        ArgumentNullException.ThrowIfNull(latestSnapshot);
        if (lifecycleObservations is null)
            throw new InvalidOperationException("A current Game Controller lifecycle observer is required to continue a match.");
        if (maximumDuration <= TimeSpan.Zero || maximumDuration == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(maximumDuration));

        var lastSnapshot = latestSnapshot;
        var remaining = absoluteDeadline?.Remaining ?? maximumDuration;
        if (remaining <= TimeSpan.Zero)
            return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
        if (lastSnapshot.Stage == Referee.Types.Stage.PostGame)
            return new(RefereeMatchTerminationKind.PostGame, lastSnapshot);

        // MatchController calls this only after observing NORMAL_START. From that point,
        // ordinary stoppages and restarts remain part of the match's maximum-duration budget.
        using var maximumDurationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        maximumDurationCancellation.CancelAfter(remaining);
        var attemptedActions = new HashSet<string>(StringComparer.Ordinal);
        long loopIteration = 0;
        var emittedForceStartStates = new HashSet<string>(StringComparer.Ordinal);
        long requestSequence = 0;
        RefereeLifecycleObservation? lastForceStartObservation = null;
        RefereeMatchTerminationCause? pendingEndGameCause = null;
        (GameControllerContinueAction Action, RefereeCommandSnapshot Before, string? Stage,
            RefereeCommandSnapshot? UnconfirmedYellowPlacement)? pendingAction = null;

        void Report(
            string eventName,
            string reason,
            RefereeLifecycleObservation observation,
            GameControllerContinuationState? continuationState = null,
            GameControllerContinueAction? action = null,
            uint? relatedCommandCounter = null,
            string? errorType = null,
            bool deduplicateState = false)
        {
            if (onDiagnostic is null)
                return;

            if (deduplicateState)
            {
                var api = observation.ApiSnapshot;
                var key = string.Join('|', eventName, reason, observation.Udp.CommandCounter,
                    observation.Udp.Stage, observation.Udp.BlueScore, observation.Udp.YellowScore,
                    observation.ApiCommand, observation.ApiPhase, observation.ApiStage,
                    api?.NextCommand, api?.NextCommandForTeam, api?.BlueScore, api?.YellowScore,
                    continuationState?.Command,
                    continuationState?.Phase, continuationState?.NextCommand,
                    continuationState?.NextCommandForTeam,
                    continuationState?.ContinueActions is null ? null : string.Join(',', continuationState.ContinueActions.Select(
                        status => $"{status.Type}:{status.ForTeam}:{status.State}:{status.HasContinuationIssues}")));
                if (!emittedForceStartStates.Add(key))
                    return;
            }

            try
            {
                onDiagnostic(new(eventName, reason, DateTimeOffset.UtcNow, observation.RequestSequence,
                    observation.Udp, observation.ApiCommand, observation.ApiPhase, observation.ApiStage,
                    observation.ApiStageTimeLeft, observation.ApiSnapshot, continuationState,
                    observation.Udp.Command.ToString(), observation.Udp.Stage?.ToString(),
                    observation.Udp.NextCommand?.ToString(),
                    action is { } selectedAction ? ToGameControllerActionName(selectedAction) : null,
                    relatedCommandCounter, errorType));
            }
            catch
            {
                // Diagnostic consumers must not change match progression.
            }
        }

        try
        {
            while (true)
            {
                loopIteration++;
                var pendingAtLoopStart = pendingAction;
                var loopCapture = new RefereeLoopDecisionCapture("continuation", loopIteration, requestSequence,
                    lastSnapshot, pendingAtLoopStart?.Action.ToString(), pendingAtLoopStart?.Before, pendingAtLoopStart?.Stage);
                try
                {
                loopCapture.SetOperation("wait_for_lifecycle_observation");
                var observation = await lifecycleObservations.WaitForNextAsync(
                    requestSequence, maximumDurationCancellation.Token).ConfigureAwait(false);
                loopCapture.SetOperation(null);
                loopCapture.Observed(observation);

            if (absoluteDeadline is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (absoluteDeadline.Remaining <= TimeSpan.Zero)
                {
                    loopCapture.Decision = "maximum_duration_reached";
                    return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
                }
            }
            if (observation.RequestSequence <= requestSequence)
                throw new InvalidOperationException("Game Controller lifecycle observation sequence did not advance.");
            requestSequence = observation.RequestSequence;

            // Unconfirmed placement still establishes packet order. An older UDP delivery must not
            // confirm the pending resume, but a later complete packet for the same command can.
            if (pendingAction is { UnconfirmedYellowPlacement: { } unconfirmedPlacement } &&
                (observation.Udp.CommandCounter < unconfirmedPlacement.CommandCounter ||
                 !IsNewerSnapshot(unconfirmedPlacement, observation.Udp)))
            {
                loopCapture.Decision = "continue_yellow_placement_observation_not_newer";
                continue;
            }

            EnsureNonRegressingSnapshot(lastSnapshot, observation.Udp);

            // A missing proto2 score reads as zero. Wait for the next packet without
            // confirming the yellow placement or issuing RESUME_FROM_HALT a second time.
            if (pendingAction is { Action: GameControllerContinueAction.ResumeFromHalt } resume &&
                observation.Udp.Command == Referee.Types.Command.BallPlacementYellow &&
                !HasMatchingPlacementScores(observation) &&
                IsExpectedContinueActionEffect(resume.Action, resume.Before, observation))
            {
                pendingAction = (resume.Action, resume.Before, resume.Stage, observation.Udp);
                loopCapture.Decision = "continue_yellow_placement_scores_not_confirmed";
                continue;
            }

            var isForceStartBoundary = observation.Udp.Command == Referee.Types.Command.Stop &&
                observation.Udp.NextCommand == Referee.Types.Command.ForceStart;
            if (isForceStartBoundary)
                lastForceStartObservation = observation;

            async Task ReportObservationAsync(RefereeLifecycleObservation observed, CancellationToken token)
            {
                if (onLoopObservation is not null)
                    await onLoopObservation(observed, loopCapture, token).ConfigureAwait(false);
                else if (onObservation is not null)
                    await onObservation(observed, token).ConfigureAwait(false);
            }

            if (onLoopObservation is not null || onObservation is not null)
            {
                loopCapture.SetOperation(onLoopObservation is not null
                    ? "invoke_loop_observation_callback" : "invoke_observation_callback");
                await ReportObservationAsync(observation, maximumDurationCancellation.Token).ConfigureAwait(false);
                loopCapture.SetOperation(null);
            }
            if (absoluteDeadline?.Remaining <= TimeSpan.Zero)
            {
                loopCapture.Decision = "maximum_duration_reached";
                return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
            }
            if (observation.Udp.Stage == Referee.Types.Stage.PostGame &&
                !IsConfirmedPostGame(lastSnapshot, observation,
                    allowMissingScores: pendingEndGameCause == RefereeMatchTerminationCause.ClockExpiry &&
                        pendingAction is { Action: GameControllerContinueAction.EndGame,
                            Before.StageTimeLeftMicroseconds: <= 0 }))
            {
                loopCapture.Decision = "continue_post_game_not_confirmed";
                continue;
            }

            if (pendingAction is { } pending)
            {
                if (IsExpectedContinueActionEffect(pending.Action, pending.Before, observation))
                {
                    loopCapture.RecordActionEvent("pending_effect", pending.Action, "observed");
                    loopCapture.Decision = "pending_action_effect_observed";
                    if (pending.Action == GameControllerContinueAction.ForceStart)
                        Report("force_start_observed", "fresh_referee_force_start_received", observation,
                            action: pending.Action, relatedCommandCounter: pending.Before.CommandCounter);
                    pendingAction = null;
                }
                else if (HasNewerRefereeState(pending.Before, observation.Udp))
                {
                    loopCapture.RecordActionEvent("pending_effect", pending.Action, "mismatch");
                    if (pending.Action == GameControllerContinueAction.ForceStart)
                        Report("force_start_observation_mismatch", "newer_referee_state_was_not_force_start",
                            observation, action: pending.Action, relatedCommandCounter: pending.Before.CommandCounter);
                    throw new InvalidOperationException(
                        $"Game Controller action {pending.Action} did not produce its required fresh state; " +
                        $"observed {observation.Udp.Command}/{observation.Udp.Stage} after {pending.Before.Command}/{pending.Stage}.");
                }
                else
                {
                    loopCapture.RecordActionEvent("pending_effect", pending.Action, "not_observed");
                    lastSnapshot = observation.Udp;
                    loopCapture.Decision = "continue_pending_action_effect_not_observed";
                    continue;
                }
            }

            if (observation.Udp.Stage == Referee.Types.Stage.PostGame)
            {
                if (absoluteDeadline?.Remaining <= TimeSpan.Zero)
                {
                    loopCapture.Decision = "maximum_duration_reached";
                    return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
                }
                EnsureNewerSnapshot(lastSnapshot, observation.Udp, "POST_GAME");
                loopCapture.Decision = "post_game_termination";
                return new(RefereeMatchTerminationKind.PostGame, observation.Udp,
                    pendingEndGameCause ?? RefereeMatchTerminationCause.Unknown);
            }

            var previousSnapshot = lastSnapshot;
            lastSnapshot = observation.Udp;

            if (!IsAlignedLifecycleObservation(observation))
            {
                loopCapture.Decision = "continue_lifecycle_alignment_mismatch";
                if (isForceStartBoundary)
                    Report("force_start_blocked", "udp_api_lifecycle_mismatch", observation, deduplicateState: true);
                continue;
            }

            var candidate = SelectNormalMatchContinueAction(observation);
            loopCapture.SetCandidateAction(candidate, "initial_candidate_selected");
            if (candidate is null)
            {
                loopCapture.Decision = "continue_no_action_selected";
                if (isForceStartBoundary)
                    Report("force_start_blocked", "no_continue_action_selected", observation, deduplicateState: true);
                continue;
            }

            var scoreDifferenceCandidate = candidate == GameControllerContinueAction.EndGame &&
                IsScoreDifferenceEndGameCandidate(observation);
            if (scoreDifferenceCandidate && !IsNewerSnapshot(previousSnapshot, observation.Udp))
            {
                loopCapture.Decision = "continue_score_end_game_snapshot_not_newer";
                Report("score_end_game_blocked", "referee_snapshot_not_newer", observation,
                    action: candidate, deduplicateState: true);
                continue;
            }

            var initiallySelectedAction = candidate.Value;
            var initiallySelectedForceStart = isForceStartBoundary &&
                initiallySelectedAction == GameControllerContinueAction.ForceStart;

            GameControllerContinuationState? actionContext;
            try
            {
                loopCapture.SetOperation("read_continuation_state");
                var continuationRead = await ReadContinuationStateWithTimingAsync(
                    maximumDurationCancellation.Token).ConfigureAwait(false);
                actionContext = continuationRead.State;
                loopCapture.ContinuationRead(continuationRead);
                loopCapture.SetOperation(null);
            }
            catch (Exception exception)
            {
                if (isForceStartBoundary)
                    Report(initiallySelectedForceStart ? "force_start_blocked" : "continuation_action_blocked",
                        "continuation_state_read_failed", observation,
                        action: candidate, errorType: exception.GetType().Name, deduplicateState: true);
                throw;
            }
            if (!IsCurrentContinuationContext(actionContext, observation))
            {
                loopCapture.Decision = "continue_context_mismatch";
                if (isForceStartBoundary)
                Report(initiallySelectedForceStart ? "force_start_blocked" : "continuation_action_blocked",
                        "continuation_context_mismatch", observation, actionContext,
                        candidate, deduplicateState: true);
                continue;
            }

            if (candidate == GameControllerContinueAction.ForceStart &&
                !IsCurrentForceStartContext(actionContext!, observation))
            {
                loopCapture.RecordActionEvent("force_start_recheck", candidate, "context_mismatch_before_api_reselection");
                loopCapture.Decision = "continue_force_start_context_mismatch";
                if (isForceStartBoundary)
                    Report("force_start_blocked", "api_force_start_context_mismatch", observation, actionContext,
                        candidate, deduplicateState: true);
                continue;
            }

            candidate = SelectNormalMatchContinueAction(
                observation with { ApiStageTimeLeft = actionContext!.StageTimeLeft });
            loopCapture.SetCandidateAction(candidate, "api_reselected_candidate");
            if (candidate is null)
            {
                loopCapture.Decision = "continue_action_not_selected_after_reread";
                if (isForceStartBoundary)
                    Report("force_start_blocked", "action_not_selected_from_current_api_clock", observation,
                        actionContext, deduplicateState: true);
                continue;
            }

            scoreDifferenceCandidate = candidate == GameControllerContinueAction.EndGame &&
                IsScoreDifferenceEndGameCandidate(observation with { ApiStageTimeLeft = actionContext.StageTimeLeft });
            if (scoreDifferenceCandidate &&
                !ContinuationScoreContextMatches(actionContext, observation))
            {
                loopCapture.Decision = "continue_score_end_game_scores_missing_or_mismatched";
                Report("score_end_game_blocked", "pre_send_scores_missing_or_mismatched", observation,
                    actionContext, candidate, deduplicateState: true);
                continue;
            }

            if (candidate == GameControllerContinueAction.EndGame)
            {
                // The continuation API read may take long enough for another referee packet to arrive.
                // Reacquire the paired UDP/API observation immediately before sending and decide again
                // from that evidence. Both the Linux matcher and Windows compose source implement this
                // contract by returning a newer matched lifecycle observation.
                var latest = await lifecycleObservations.WaitForNextAsync(
                    observation.RequestSequence, maximumDurationCancellation.Token).ConfigureAwait(false);
                loopCapture.ObserveBoundary(RefereeLoopReadBoundary.PreSend, latest);
                if (absoluteDeadline?.Remaining <= TimeSpan.Zero)
                {
                    loopCapture.Decision = "maximum_duration_reached";
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "deadline_reached");
                    return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
                }
                if (latest.RequestSequence <= observation.RequestSequence)
                {
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "sequence_not_advanced");
                    throw new InvalidOperationException("Game Controller pre-send observation sequence did not advance.");
                }
                requestSequence = latest.RequestSequence;
                EnsureNonRegressingSnapshot(observation.Udp, latest.Udp);
                await ReportObservationAsync(latest, maximumDurationCancellation.Token).ConfigureAwait(false);
                if (absoluteDeadline?.Remaining <= TimeSpan.Zero)
                {
                    loopCapture.Decision = "maximum_duration_reached";
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "deadline_reached");
                    return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot);
                }
                if (!IsFreshLifecycleEvidence(latest))
                {
                    loopCapture.Decision = "continue_pre_send_observation_stale";
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "observation_stale");
                    lastSnapshot = latest.Udp;
                    continue;
                }

                if (latest.Udp.Stage == Referee.Types.Stage.PostGame)
                {
                    if (!IsConfirmedPostGame(lastSnapshot, latest, allowMissingScores: false))
                    {
                        loopCapture.Decision = "continue_pre_send_post_game_not_confirmed";
                        loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "post_game_not_confirmed");
                        continue;
                    }
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "post_game_confirmed_no_send");
                    loopCapture.Decision = "pre_send_post_game_confirmed_no_send";
                    return new(RefereeMatchTerminationKind.PostGame, latest.Udp,
                        pendingEndGameCause ?? RefereeMatchTerminationCause.Unknown);
                }

                var latestContinuation = latest.ApiContinuation;
                if (!IsNewerSnapshot(observation.Udp, latest.Udp) ||
                    !IsAlignedLifecycleObservation(latest) ||
                    !IsCurrentContinuationContext(actionContext, latest) ||
                    latestContinuation is null ||
                    !IsCurrentContinuationContext(latestContinuation, latest))
                {
                    loopCapture.Decision = "continue_pre_send_observation_mismatched";
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "observation_mismatched");
                    Report("score_end_game_blocked", "pre_send_lifecycle_observation_stale_or_mismatched",
                        latest, latestContinuation, candidate, deduplicateState: true);
                    lastSnapshot = latest.Udp;
                    continue;
                }

                var latestDecisionObservation = latest with
                {
                    ApiStageTimeLeft = latestContinuation.StageTimeLeft,
                    ApiContinuation = latestContinuation,
                };
                candidate = SelectNormalMatchContinueAction(latestDecisionObservation);
                if (candidate is null)
                {
                    loopCapture.Decision = "continue_pre_send_action_no_longer_selected";
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "action_no_longer_selected");
                    Report("score_end_game_blocked", "pre_send_action_no_longer_selected",
                        latestDecisionObservation, latestContinuation, deduplicateState: true);
                    lastSnapshot = latest.Udp;
                    continue;
                }

                var latestScoreDifferenceCandidate = candidate == GameControllerContinueAction.EndGame &&
                    IsScoreDifferenceEndGameCandidate(latestDecisionObservation);
                if (candidate == GameControllerContinueAction.EndGame &&
                    (latestScoreDifferenceCandidate &&
                        (!ContinuationScoreContextMatches(actionContext, latestDecisionObservation) ||
                         !ContinuationScoreContextMatches(latestContinuation, latestDecisionObservation)) ||
                     !ContinuationActionContextMatches(actionContext, latestDecisionObservation) ||
                     !ContinuationActionContextMatches(latestContinuation, latestDecisionObservation)))
                {
                    loopCapture.Decision = "continue_pre_send_scores_missing_or_mismatched";
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "scores_missing_or_mismatched");
                    Report("score_end_game_blocked", "pre_send_scores_missing_or_mismatched",
                        latestDecisionObservation, latestContinuation, candidate, deduplicateState: true);
                    lastSnapshot = latest.Udp;
                    continue;
                }

                loopCapture.ResolveBoundary(RefereeLoopReadBoundary.PreSend, "validated");
                observation = latestDecisionObservation;
                actionContext = latestContinuation;
                isForceStartBoundary = observation.Udp.Command == Referee.Types.Command.Stop &&
                    observation.Udp.NextCommand == Referee.Types.Command.ForceStart;
                if (isForceStartBoundary)
                    lastForceStartObservation = observation;
                lastSnapshot = observation.Udp;
                scoreDifferenceCandidate = candidate == GameControllerContinueAction.EndGame &&
                    IsScoreDifferenceEndGameCandidate(observation);
            }

            var isForceStartAction = isForceStartBoundary &&
                candidate == GameControllerContinueAction.ForceStart;
            if (isForceStartBoundary && candidate.Value != initiallySelectedAction)
                Report("force_start_not_selected", $"post_read_selected:{candidate}", observation,
                    actionContext, candidate, deduplicateState: true);

            if (isForceStartAction && !IsCurrentForceStartContext(actionContext!, observation))
            {
                loopCapture.RecordActionEvent("force_start_recheck", candidate, "context_mismatch_after_api_reselection");
                loopCapture.Decision = "continue_force_start_context_mismatch_after_recheck";
                Report("force_start_context_mismatch_observed", "api_force_start_context_mismatch_after_recheck", observation,
                    actionContext, candidate, deduplicateState: true);
                continue;
            }
            else if (isForceStartAction)
                loopCapture.RecordActionEvent("force_start_recheck", candidate, "context_confirmed_after_api_reselection");

            var actionName = ToGameControllerActionName(candidate.Value);
            if (!actionContext!.ContinueActions.Any(action =>
                    string.Equals(action.Type, actionName, StringComparison.Ordinal) &&
                    string.Equals(action.ForTeam, "UNKNOWN", StringComparison.Ordinal) &&
                    string.Equals(action.State, "READY_MANUAL", StringComparison.Ordinal) &&
                    !action.HasContinuationIssues))
            {
                loopCapture.Decision = "continue_action_not_ready_manual_or_has_issues";
                if (isForceStartBoundary)
                    Report(isForceStartAction ? "force_start_blocked" : "continuation_action_blocked",
                        isForceStartAction
                            ? "force_start_not_ready_manual_or_has_issues"
                            : "selected_action_not_ready_manual_or_has_issues", observation,
                        actionContext, candidate, deduplicateState: true);
                continue;
            }

            var socketBoundaryTerminal = (RefereeMatchTerminationResult?)null;
            async Task<bool> ValidateAtSocketBoundaryAsync(CancellationToken token)
            {
                if (candidate != GameControllerContinueAction.EndGame && !isForceStartAction)
                {
                    return true;
                }

                var latest = await lifecycleObservations.WaitForNextAsync(observation.RequestSequence, token)
                    .ConfigureAwait(false);
                loopCapture.ObserveBoundary(RefereeLoopReadBoundary.Socket, latest);
                bool Decision(string reason, string loopReason)
                {
                    if (candidate == GameControllerContinueAction.EndGame)
                        onEndGameDecision?.Invoke(reason, latest);
                    return RejectSocket(loopReason);
                }

                bool RejectLatest(string reason, string loopReason)
                {
                    lastSnapshot = latest.Udp;
                    return Decision(reason, loopReason);
                }

                if (absoluteDeadline?.Remaining <= TimeSpan.Zero)
                    return Decision("match_deadline_after_read", "deadline_reached");
                if (latest.RequestSequence <= observation.RequestSequence)
                {
                    loopCapture.ResolveBoundary(RefereeLoopReadBoundary.Socket, "sequence_not_advanced");
                    throw new InvalidOperationException("Game Controller socket-boundary observation sequence did not advance.");
                }
                requestSequence = latest.RequestSequence;
                EnsureNonRegressingSnapshot(observation.Udp, latest.Udp);
                await ReportObservationAsync(latest, token).ConfigureAwait(false);
                if (absoluteDeadline?.Remaining <= TimeSpan.Zero)
                    return Decision("match_deadline_after_observer", "deadline_reached");
                if (!IsFreshLifecycleEvidence(latest))
                {
                    lastSnapshot = latest.Udp;
                    return Decision("lifecycle_stale", "observation_stale");
                }
                if (latest.Udp.Stage == Referee.Types.Stage.PostGame)
                {
                    if (!IsConfirmedPostGame(observation.Udp, latest, allowMissingScores: false))
                        return Decision("post_game_unconfirmed", "post_game_not_confirmed");
                    socketBoundaryTerminal = new(RefereeMatchTerminationKind.PostGame, latest.Udp,
                        pendingEndGameCause ?? RefereeMatchTerminationCause.Unknown);
                    lastSnapshot = latest.Udp;
                    return Decision("post_game_confirmed", "post_game_confirmed_no_send");
                }

                var latestContinuation = latest.ApiContinuation;
                if (!IsNewerSnapshot(observation.Udp, latest.Udp))
                    return RejectLatest("snapshot_not_newer", "observation_mismatched");
                if (!IsAlignedLifecycleObservation(latest))
                    return RejectLatest("lifecycle_misaligned", "observation_mismatched");
                if (latestContinuation is null)
                    return RejectLatest("continuation_missing", "observation_mismatched");
                if (!IsCurrentContinuationContext(latestContinuation, latest))
                    return RejectLatest("continuation_misaligned", "observation_mismatched");

                var latestDecision = latest with { ApiStageTimeLeft = latestContinuation.StageTimeLeft };
                var latestAction = SelectNormalMatchContinueAction(latestDecision);
                if (candidate == GameControllerContinueAction.EndGame)
                {
                    if (latestAction != GameControllerContinueAction.EndGame)
                    {
                        return RejectLatest("action_changed", "action_no_longer_selected");
                    }
                    if (HasReportedScoreConflict(latest.Udp, latest.ApiSnapshot))
                    {
                        return RejectLatest("score_conflict", "reported_score_conflict");
                    }
                    var latestIsScoreEnd = IsScoreDifferenceEndGameCandidate(latestDecision);
                    if (latestIsScoreEnd && !ContinuationScoreContextMatches(latestContinuation, latestDecision))
                        return RejectLatest("continuation_score_conflict", "score_context_mismatched");
                    if (latestIsScoreEnd && scoreDifferenceCandidate &&
                        !SelectedScoreContextMatches(observation, actionContext!, latestDecision, latestContinuation))
                        return RejectLatest("selected_score_changed", "score_context_mismatched");
                    if (!ContinuationActionContextMatches(latestContinuation, latestDecision))
                    {
                        return RejectLatest("continuation_action_misaligned", "action_context_mismatched");
                    }
                    scoreDifferenceCandidate = latestIsScoreEnd;
                }
                else if (latestAction != GameControllerContinueAction.ForceStart ||
                         !IsCurrentForceStartContext(latestContinuation, latestDecision))
                {
                    lastSnapshot = latest.Udp;
                    return RejectSocket("force_start_context_mismatched");
                }

                var latestActionName = ToGameControllerActionName(candidate.Value);
                if (!latestContinuation.ContinueActions.Any(action =>
                        action.Type == latestActionName && action.ForTeam == "UNKNOWN" &&
                        action.State == "READY_MANUAL" && !action.HasContinuationIssues))
                {
                    return RejectLatest("action_not_ready_manual", "action_not_ready_manual_or_has_issues");
                }

                observation = latestDecision;
                actionContext = latestContinuation;
                lastSnapshot = latest.Udp;
                var attemptKey = $"{candidate}:{observation.Udp.CommandCounter}:{observation.ApiStage}";
                if (!attemptedActions.Add(attemptKey))
                    return Decision("duplicate_attempt", "action_already_attempted");
                if (candidate == GameControllerContinueAction.EndGame) onEndGameDecision?.Invoke(null, latest);
                loopCapture.ResolveBoundary(RefereeLoopReadBoundary.Socket, "validated");
                loopCapture.RecordActionEvent("socket_boundary_validation", candidate, "approved");
                return true;
            }

            bool RejectSocket(string reason)
            {
                loopCapture.ResolveBoundary(RefereeLoopReadBoundary.Socket, reason);
                return false;
            }

            if (candidate is not GameControllerContinueAction.EndGame && !isForceStartAction)
            {
                var attemptKey = $"{candidate}:{observation.Udp.CommandCounter}:{observation.ApiStage}";
                if (!attemptedActions.Add(attemptKey))
                {
                    loopCapture.Decision = "continue_action_already_attempted";
                    if (isForceStartBoundary)
                        Report("continuation_action_blocked", "action_already_attempted_for_counter", observation,
                            actionContext, candidate, deduplicateState: true);
                    continue;
                }
            }

            if (isForceStartAction)
                Report("force_start_send_started", "local_send_started", observation, actionContext,
                    candidate, observation.Udp.CommandCounter);
            try
            {
                loopCapture.SetOperation("send_continue_action");
                var wasSent = await controlClient.SendContinueActionAsync(candidate.Value,
                    ValidateAtSocketBoundaryAsync, maximumDurationCancellation.Token).ConfigureAwait(false);
                loopCapture.SetOperation(null);
                loopCapture.Decision = wasSent ? "continue_action_sent"
                    : socketBoundaryTerminal is not null ? "socket_post_game_confirmed_no_send"
                    : "continue_socket_validation_rejected";
                if (wasSent)
                    loopCapture.RecordActionEvent("send_result", candidate, "completed_locally");
                if (socketBoundaryTerminal is { } terminal)
                    return terminal;
                if (!wasSent)
                    continue;
                if (candidate == GameControllerContinueAction.EndGame)
                {
                    pendingEndGameCause = scoreDifferenceCandidate
                        ? RefereeMatchTerminationCause.ScoreDifference
                        : RefereeMatchTerminationCause.ClockExpiry;
                }
                if (isForceStartAction)
                    Report("force_start_send_returned", "local_send_completed_no_gc_ack", observation,
                        actionContext, candidate, observation.Udp.CommandCounter);
            }
            catch (Exception exception)
            {
                loopCapture.Failure(exception);
                loopCapture.RecordActionEvent("send_result", candidate, "outcome_unknown");
                loopCapture.Decision = "send_outcome_unknown";
                if (isForceStartAction)
                    Report("force_start_send_exception", "local_send_outcome_unknown", observation,
                        actionContext, candidate, observation.Udp.CommandCounter, exception.GetType().Name);
                throw;
            }
                pendingAction = (candidate.Value, observation.Udp, observation.ApiStage, null);
            if (loopCapture.Decision is null) loopCapture.Decision = "continue_pending_effect_or_action_gate";
                }
                catch (Exception exception)
                {
                    loopCapture.Failure(exception);
                    throw;
                }
                finally
                {
                    loopCapture.Emit(onLoopDecision);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (pendingAction is { Action: GameControllerContinueAction.ForceStart } pending &&
                lastForceStartObservation is { } observed)
                Report("force_start_not_observed_at_timeout", "no_fresh_force_start_before_match_timeout",
                    observed, action: pending.Action, relatedCommandCounter: pending.Before.CommandCounter);
            return new(RefereeMatchTerminationKind.MaximumTimeReached, lastSnapshot,
                RefereeMatchTerminationCause.MaximumDuration);
        }
    }

    private static bool IsAlignedLifecycleObservation(RefereeLifecycleObservation observation)
    {
        if (!GameControllerStateMapping.TryParseStage(observation.ApiStage, out var apiStage) ||
            apiStage != observation.Udp.Stage ||
            !Enum.TryParse<GameControllerCommandKind>(observation.ApiCommand, out var apiCommand) ||
            !Enum.TryParse<GameControllerMatchPhase>(observation.ApiPhase, out var apiPhase))
            return false;

        return GameControllerStateMapping.MatchesUdpCommand(
            new(apiCommand, apiPhase), observation.Udp.Command);
    }

    /// <summary>Check UDP receipt and each API part independently against the existing 5s freshness window.</summary>
    internal static bool IsFreshLifecycleEvidence(RefereeLifecycleObservation observation)
    {
        var hasTimestamps = observation.UdpReceivedAtTimestamp.HasValue ||
            observation.ApiMatchStateParsedAtTimestamp.HasValue ||
            observation.ApiContinuationParsedAtTimestamp.HasValue ||
            observation.ApiParsedAtTimestamp.HasValue;
        if (!hasTimestamps)
            return observation.ObservationClock is null;
        if (observation.ObservationClock is not { } clock ||
            observation.UdpReceivedAtTimestamp is not { } udpAt ||
            observation.ApiMatchStateParsedAtTimestamp is not { } matchAt ||
            (observation.ApiContinuation is not null &&
                observation.ApiContinuationParsedAtTimestamp is not { }))
            return false;

        var now = clock.GetTimestamp();
        return IsFreshUdp(udpAt) && IsFreshApi(matchAt) &&
            (observation.ApiContinuation is null || IsFreshApi(observation.ApiContinuationParsedAtTimestamp!.Value)) &&
            (!observation.RequiresFreshPacketTimestamp ||
                observation.Udp.PacketTimestamp is { } packetTimestamp &&
                IsFreshPacketTimestamp(packetTimestamp, clock.GetUtcNow()));

        bool IsFreshUdp(long timestamp)
        {
            var age = clock.GetElapsedTime(timestamp, now);
            return age >= TimeSpan.Zero && age <= ServiceReceiveDiagnostics.FreshnessWindow;
        }

        bool IsFreshApi(long timestamp)
        {
            var age = clock.GetElapsedTime(timestamp, now);
            return age >= TimeSpan.Zero && age <= ServiceReceiveDiagnostics.FreshnessWindow;
        }

        static bool IsFreshPacketTimestamp(ulong timestamp, DateTimeOffset now)
        {
            // SSL GC defines packet_timestamp as UNIX microseconds at the sender. This is
            // intentionally an absolute wall-clock check only for guarded actions; local
            // monotonic receive age above remains a separate, required check.
            var seconds = timestamp / 1_000_000;
            if (seconds > (ulong)DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                return false;
            DateTimeOffset sentAt;
            try
            {
                sentAt = DateTimeOffset.FromUnixTimeSeconds((long)seconds)
                    .AddTicks(checked((long)(timestamp % 1_000_000) * 10));
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
            var age = now - sentAt;
            return age >= TimeSpan.Zero && age <= ServiceReceiveDiagnostics.FreshnessWindow;
        }
    }

    // The controller can pass through STOP between observations. Only a matching
    // placement command and game state confirm that the yellow team is placing.
    private static bool IsConfirmedYellowPlacement(RefereeLifecycleObservation observation) =>
        observation.Udp.Command == Referee.Types.Command.BallPlacementYellow &&
        IsFreshLifecycleEvidence(observation) &&
        IsAlignedLifecycleObservation(observation) &&
        observation.ApiSnapshot?.Stage == observation.ApiStage &&
        GameControllerStateMapping.MatchesUdpCommand(observation.ApiSnapshot, observation.Udp);

    private static bool HasMatchingPlacementScores(RefereeLifecycleObservation observation) =>
        observation.Udp is { HasBlueTeamInfo: true, HasYellowTeamInfo: true,
            HasBlueScore: true, HasYellowScore: true } udp && observation.ApiSnapshot is { } api &&
        api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore;

    private static bool IsConfirmedPostGame(
        RefereeCommandSnapshot previous,
        RefereeLifecycleObservation observation,
        bool allowMissingScores) =>
        previous.YellowTeamName == observation.Udp.YellowTeamName &&
        previous.PacketTimestamp is { } before && observation.Udp.PacketTimestamp is { } after &&
        after > before &&
        IsAlignedLifecycleObservation(observation) &&
        GameControllerStateMapping.MatchesPostGame(observation.ApiSnapshot, observation.Udp, allowMissingScores);

    private static bool HasReportedScoreConflict(
        RefereeCommandSnapshot udp,
        GameControllerMatchSnapshot? api) =>
        api is not null &&
        ((udp.HasBlueTeamInfo && udp.HasBlueScore && api.BlueScore is { } blue && blue != udp.BlueScore) ||
         (udp.HasYellowTeamInfo && udp.HasYellowScore && api.YellowScore is { } yellow && yellow != udp.YellowScore));

    private static bool IsCurrentContinuationContext(
        GameControllerContinuationState? context,
        RefereeLifecycleObservation observation)
    {
        if (context is null || context.Stage != observation.ApiStage ||
            context.Command != observation.ApiCommand || context.Phase != observation.ApiPhase)
            return false;

        return Enum.TryParse<GameControllerCommandKind>(context.Command, out var command) &&
            Enum.TryParse<GameControllerMatchPhase>(context.Phase, out var phase) &&
            GameControllerStateMapping.MatchesUdpCommand(new(command, phase), observation.Udp.Command);
    }

    private static bool IsCurrentForceStartContext(
        GameControllerContinuationState context,
        RefereeLifecycleObservation observation)
    {
        var api = observation.ApiSnapshot;
        return observation.Udp.NextCommand == Referee.Types.Command.ForceStart &&
            api is not null && api.NextCommand == "FORCE_START" &&
            api.NextCommandForTeam == "UNKNOWN" &&
            context.NextCommand == api.NextCommand &&
            context.NextCommandForTeam == api.NextCommandForTeam;
    }

    private static GameControllerContinueAction? SelectNormalMatchContinueAction(
        RefereeLifecycleObservation observation)
    {
        var udp = observation.Udp;
        var stage = udp.Stage;

        // The pinned controller exposes NEXT_STAGE, not RESUME_FROM_HALT, during the
        // paused half-time stage. Wait for its clock to expire before advancing.
        if (stage == Referee.Types.Stage.NormalHalfTime)
        {
            return udp.Command is Referee.Types.Command.Stop or Referee.Types.Command.Halt &&
                observation.ApiStageTimeLeft is { } halfTimeRemaining && halfTimeRemaining <= TimeSpan.Zero
                    ? GameControllerContinueAction.NextStage
                    : null;
        }

        if (udp.Command == Referee.Types.Command.Halt && observation.ApiPhase == nameof(GameControllerMatchPhase.Halt))
            return GameControllerContinueAction.ResumeFromHalt;

        var stopped = udp.Command is Referee.Types.Command.Stop or Referee.Types.Command.Halt;
        var stageTimeLeft = GetTerminationStageTimeLeft(observation);
        if (stopped && stageTimeLeft is { } elapsedStageTime &&
            elapsedStageTime <= TimeSpan.Zero &&
            stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf)
        {
            return stage == Referee.Types.Stage.NormalFirstHalf
                ? GameControllerContinueAction.NextStage
                : GameControllerContinueAction.EndGame;
        }

        if (udp.Command == Referee.Types.Command.Stop &&
            stageTimeLeft is { } scoreTimeLeft && scoreTimeLeft > TimeSpan.Zero &&
            IsScoreDifferenceEndGameCandidate(observation))
            return GameControllerContinueAction.EndGame;

        if (stopped && udp.NextCommand == Referee.Types.Command.ForceStart &&
            observation.ApiPhase == nameof(GameControllerMatchPhase.Stop))
            return GameControllerContinueAction.ForceStart;

        if (stageTimeLeft is not { } remaining)
            return null;

        if (stage is Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf &&
            observation.ApiPhase == nameof(GameControllerMatchPhase.Running) && remaining < TimeSpan.Zero)
            return GameControllerContinueAction.StopGame;

        if (!stopped)
            return null;

        if (remaining > TimeSpan.Zero)
            return null;

        return stage switch
        {
            Referee.Types.Stage.NormalFirstHalf => GameControllerContinueAction.NextStage,
            Referee.Types.Stage.NormalSecondHalf => GameControllerContinueAction.EndGame,
            _ => null,
        };
    }

    private static bool IsScoreDifferenceEndGameCandidate(RefereeLifecycleObservation observation)
    {
        var udp = observation.Udp;
        var api = observation.ApiSnapshot;
        if (udp.Command != Referee.Types.Command.Stop ||
            udp.Stage is not (Referee.Types.Stage.NormalFirstHalf or Referee.Types.Stage.NormalSecondHalf) ||
            GetTerminationStageTimeLeft(observation) is not { } remaining || remaining <= TimeSpan.Zero ||
            api is null || api.Stage != observation.ApiStage ||
            api.Command != GameControllerCommandKind.Stop || api.Phase != GameControllerMatchPhase.Stop ||
            !HasReadyManualEndGame(observation.ApiContinuation) ||
            !udp.HasBlueTeamInfo || !udp.HasYellowTeamInfo || !udp.HasBlueScore || !udp.HasYellowScore ||
            api.BlueScore != udp.BlueScore || api.YellowScore != udp.YellowScore)
            return false;

        return IsScoreDifference(udp.BlueScore, udp.YellowScore);
    }

    private static bool IsScoreDifference(uint blueScore, uint yellowScore) =>
        (blueScore >= 10 && blueScore >= yellowScore && blueScore - yellowScore >= 2) ||
        (yellowScore >= 10 && yellowScore >= blueScore && yellowScore - blueScore >= 2);

    private static bool ContinuationScoreContextMatches(
        GameControllerContinuationState continuation,
        RefereeLifecycleObservation observation)
    {
        var udp = observation.Udp;
        var api = observation.ApiSnapshot;
        return continuation.Command == observation.ApiCommand &&
            continuation.Phase == observation.ApiPhase &&
            continuation.Stage == observation.ApiStage &&
            api is not null && api.Command == GameControllerCommandKind.Stop &&
            api.Phase == GameControllerMatchPhase.Stop && api.Stage == observation.ApiStage &&
            HasReadyManualEndGame(continuation) &&
            continuation.BlueScore == udp.BlueScore && continuation.YellowScore == udp.YellowScore &&
            udp.HasBlueTeamInfo && udp.HasYellowTeamInfo && udp.HasBlueScore && udp.HasYellowScore &&
            api.BlueScore == udp.BlueScore && api.YellowScore == udp.YellowScore;
    }

    private static bool ContinuationActionContextMatches(
        GameControllerContinuationState continuation,
        RefereeLifecycleObservation observation) =>
        continuation.Command == observation.ApiCommand && continuation.Phase == observation.ApiPhase &&
        continuation.Stage == observation.ApiStage && observation.ApiSnapshot is { } api &&
        api.Command == GameControllerCommandKind.Stop && api.Phase == GameControllerMatchPhase.Stop &&
        api.Stage == observation.ApiStage && HasReadyManualEndGame(continuation);

    private static bool SelectedScoreContextMatches(
        RefereeLifecycleObservation selected,
        GameControllerContinuationState selectedContinuation,
        RefereeLifecycleObservation latest,
        GameControllerContinuationState latestContinuation)
    {
        var selectedUdp = selected.Udp;
        var latestUdp = latest.Udp;
        var selectedApi = selected.ApiSnapshot;
        var latestApi = latest.ApiSnapshot;
        return selectedUdp.HasBlueTeamInfo && selectedUdp.HasYellowTeamInfo &&
            selectedUdp.HasBlueScore && selectedUdp.HasYellowScore &&
            latestUdp.HasBlueTeamInfo && latestUdp.HasYellowTeamInfo &&
            latestUdp.HasBlueScore && latestUdp.HasYellowScore &&
            selectedUdp.BlueScore == latestUdp.BlueScore && selectedUdp.YellowScore == latestUdp.YellowScore &&
            selectedApi is not null && latestApi is not null &&
            selectedApi.BlueScore == selectedUdp.BlueScore && selectedApi.YellowScore == selectedUdp.YellowScore &&
            latestApi.BlueScore == selectedUdp.BlueScore && latestApi.YellowScore == selectedUdp.YellowScore &&
            selectedContinuation.BlueScore == selectedUdp.BlueScore &&
            selectedContinuation.YellowScore == selectedUdp.YellowScore &&
            latestContinuation.BlueScore == selectedUdp.BlueScore &&
            latestContinuation.YellowScore == selectedUdp.YellowScore;
    }

    // The GC API rounds stageTimeLeft to whole seconds. The referee packet retains microseconds;
    // when present, its sign is the authoritative distinction between a live clock and expiry.
    private static TimeSpan? GetTerminationStageTimeLeft(RefereeLifecycleObservation observation) =>
        observation.Udp.StageTimeLeftMicroseconds is { } microseconds
            ? TimeSpan.FromTicks(Math.Sign(microseconds))
            : observation.Udp.Stage == Referee.Types.Stage.NormalSecondHalf &&
              observation.ApiStageTimeLeft == TimeSpan.Zero
                ? null
                : observation.ApiStageTimeLeft;

    private static bool HasReadyManualEndGame(GameControllerContinuationState? continuation) =>
        continuation?.ContinueActions.Any(action =>
            action.Type == "END_GAME" &&
            action.ForTeam == "UNKNOWN" &&
            action.State == "READY_MANUAL" &&
            !action.HasContinuationIssues) == true;

    private static bool IsNewerSnapshot(
        RefereeCommandSnapshot previous,
        RefereeCommandSnapshot current)
    {
        var newer = previous.PacketTimestamp is { } previousTimestamp &&
            current.PacketTimestamp is { } currentTimestamp
                ? currentTimestamp > previousTimestamp
                : current.CommandCounter > previous.CommandCounter;
        return newer;
    }

    private static string ToGameControllerActionName(GameControllerContinueAction action) => action switch
    {
        GameControllerContinueAction.ResumeFromHalt => "RESUME_FROM_HALT",
        GameControllerContinueAction.ForceStart => "FORCE_START",
        GameControllerContinueAction.StopGame => "STOP_GAME",
        GameControllerContinueAction.NextStage => "NEXT_STAGE",
        GameControllerContinueAction.EndGame => "END_GAME",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private static void EnsureNonRegressingSnapshot(
        RefereeCommandSnapshot previous,
        RefereeCommandSnapshot current)
    {
        var timestampRegressed = previous.PacketTimestamp is { } previousTimestamp &&
            current.PacketTimestamp is { } currentTimestamp && currentTimestamp < previousTimestamp;
        if (current.CommandCounter < previous.CommandCounter || timestampRegressed)
            throw new InvalidOperationException("Current referee lifecycle observation regressed in counter or packet timestamp.");
    }

    private static bool HasNewerRefereeState(
        RefereeCommandSnapshot previous,
        RefereeCommandSnapshot current) =>
        current.Command != previous.Command ||
        current.Stage != previous.Stage;

    private static bool IsExpectedContinueActionEffect(
        GameControllerContinueAction action,
        RefereeCommandSnapshot previous,
        RefereeLifecycleObservation observation)
    {
        var current = observation.Udp;
        try { EnsureNewerSnapshot(previous, current, action.ToString()); }
        catch (InvalidOperationException) { return false; }
        return action switch
        {
            GameControllerContinueAction.ResumeFromHalt =>
                previous.Command == Referee.Types.Command.Halt &&
                current.CommandCounter > previous.CommandCounter &&
                current.Stage == previous.Stage &&
                (current.Command is Referee.Types.Command.Stop or Referee.Types.Command.BallPlacementBlue ||
                    IsConfirmedYellowPlacement(observation)),
            GameControllerContinueAction.ForceStart =>
                current.Command == Referee.Types.Command.ForceStart && current.Stage == previous.Stage,
            GameControllerContinueAction.StopGame =>
                current.Command is Referee.Types.Command.Stop or Referee.Types.Command.Halt && current.Stage == previous.Stage,
            GameControllerContinueAction.NextStage => previous.Stage switch
            {
                Referee.Types.Stage.NormalFirstHalf => current.Stage == Referee.Types.Stage.NormalHalfTime,
                Referee.Types.Stage.NormalHalfTime => current.Stage == Referee.Types.Stage.NormalSecondHalfPre,
                _ => false,
            },
            GameControllerContinueAction.EndGame => current.Stage == Referee.Types.Stage.PostGame,
            _ => false,
        };
    }

    private static async Task<T> RunMotionWaitAsync<T>(
        Func<CancellationToken, Task<T>> waitForMotionAsync,
        CancellationToken cancellationToken)
    {
        return await waitForMotionAsync(cancellationToken);
    }

    private static async Task<RefereeCommandSnapshot> WaitForStateLossAsync(
        IRefereeCommandSource commandSource,
        RefereeCommandSnapshot activeSnapshot,
        CancellationToken cancellationToken)
    {
        var previousCounter = activeSnapshot.CommandCounter;
        while (true)
        {
            var snapshot = await commandSource.WaitForChangeAsync(previousCounter, cancellationToken);
            previousCounter = snapshot.CommandCounter;
            if (!IsActive(snapshot.Command))
            {
                return snapshot;
            }
        }
    }

    private static async Task ObserveCompletionAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // The winning task determines the result; always observe the cancelled peer task.
        }
    }

    private static bool IsActive(Referee.Types.Command command)
    {
        return command is Referee.Types.Command.NormalStart or Referee.Types.Command.ForceStart or
            Referee.Types.Command.DirectFreeBlue or Referee.Types.Command.DirectFreeYellow;
    }

    private static bool IsDirectFree(Referee.Types.Command? command) =>
        command is Referee.Types.Command.DirectFreeBlue or Referee.Types.Command.DirectFreeYellow;

    private static bool IsPreparation(Referee.Types.Command command) =>
        command is Referee.Types.Command.PrepareKickoffYellow or
            Referee.Types.Command.PrepareKickoffBlue;

    private static bool IsBallPlacement(Referee.Types.Command command) =>
        command is Referee.Types.Command.BallPlacementBlue or
            Referee.Types.Command.BallPlacementYellow;

    private static void EnsureNewerSnapshot(
        RefereeCommandSnapshot previous,
        RefereeCommandSnapshot current,
        string transition)
    {
        if (!IsNewerSnapshot(previous, current))
        {
            throw new InvalidOperationException(
                $"Referee evidence for {transition} was not newer; observed timestamp " +
                $"{current.PacketTimestamp?.ToString() ?? "unavailable"}, counter {current.CommandCounter} after " +
                $"timestamp {previous.PacketTimestamp?.ToString() ?? "unavailable"}, counter {previous.CommandCounter}.");
        }
    }
}
