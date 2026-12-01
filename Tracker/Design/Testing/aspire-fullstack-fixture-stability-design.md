# 全体受入試験におけるチーム認識と審判状態の設計

## 目的

全体受入試験では、ロボット移動の開始前にGame ControllerとCraneのチーム名一致を確認する。この文書はその契約と今回の実装範囲を定める。移動中の審判状態監視は後続課題 #78 の子課題 #99 で扱う。

対象は試験用構成と受入検証である。本番の試合設定、Game Controller/AutoRef本体、追跡画面は変更しない。

## 実装範囲

今回の対象範囲は移動前のチーム認識とする。移動中の審判状態監視は子課題 #99 の設計契約に従う。

チーム名は設定値として管理し、Game Controllerの`Yellow`チーム状態とCraneの起動引数へ同じ値を伝える。色設定はチーム名と独立させる。

期待するチーム名が配信情報に現れ、CraneのROS設定値も一致するまで準備完了としない。準備未完了時はチーム名を設定し、配信状態の欠落や不一致を検出する。

専用失敗理由と詳細な履歴、試験専用AutoRef制御は後続課題 #78 の別範囲とし、この変更では着手しない。

次の #99 節は当初の契約である。現行の進行指令の判定は「移動・比較の判定」を参照する。

## #99: 移動中の審判状態監視

黄色ロボットの移動確認中は映像検出の受信を続けると同時に、直前に確認した進行中の審判指令も監視する。受信した審判情報の指令番号が変わった時点で最新状態を確認する。指令が`NORMAL_START`または`FORCE_START`以外へ変わっていたら、審判状態の喪失として移動待ちを直ちに取り消す。指令番号が変わらない受信情報の全件保存は行わない。受信が途絶えた場合に失効とみなす新しい時間基準は設けず、既存の移動期限と外側からの中断を使う。

審判指令が維持されたまま移動が完了したら、状態監視を中断する。状態喪失、移動完了、外側で設けた受入期限のどの経路でも、相手側の待機処理を中断して終了を待ち、受入試験の後処理へ監視処理を残さない。

状態喪失の発生時は、後続課題 #100 で詳細な失敗理由と履歴形式を決められるよう、審判情報の最新一件を呼び出し元へ渡す。指令番号の全履歴や専用理由の文章はここでは定めない。AutoRefの設定や動作制御も対象外とする。

## #100: 状態喪失診断

移動中に進行状態の審判指令を失った場合、受入診断の`failure`には専用理由`REFEREE_STATE_LOSS`を記録し、`refereeStateLoss`には#99から渡された最新の状態記録を一度だけ含める。その記録の`Command`と`CommandCounter`は受信した実値を保持し、専用理由と同じ診断出力で確認できるようにする。移動完了時は状態喪失理由を出さない。従来の UDP 移動経路の期限切れは`UDP_MOTION_FAILURE`、DCP 比較受入経路の移動失敗は`DCP_MOTION_FAILURE`として区別する。監視期限や停止動作は#99の契約を維持する。


## #101: 移動中の停止指令注入に対する回帰試験

自動回帰試験では、試験専用の `127.0.0.1` 上で `UDP` ソケットを空きポートに割り当て、審判 `protobuf` の `packet` を送信する。本番の `UdpRefereeCommandSource` で解析し、既存の受入試験と共用する記録用 `IRefereeCommandSource` 実装を通して履歴を保存する。移動待機と審判監視を並行して開始し、移動処理から開始通知を受けた後に `NormalStart` から別の有効指令への変化を記録して、移動中に新しい `Halt` を注入する。設定した `timeout` より前に移動を停止すること、最後の `command` と `counter` を含む `REFEREE_STATE_LOSS` 診断、指令履歴、ソケットの破棄を検証する。通常の移動完了は既存の移動監視試験で引き続き確認する。この回帰試験では Game Controller、AutoRef、Docker、`multicast`、Aspire 全体、映像、比較機能、100 mm 移動確認を起動せず、これらは個別に確認する証拠として扱う。

次の #102 節は過去の比較受入の設計履歴であり、現在の受入手順ではない。現在の手順は[現行の全体受入試験の構成](#現行の全体受入試験の構成)に示す。

## #102: DCP 比較モードの同一実行受入

Windows 上の `AppHost` と `Docker Desktop` の比較モードでは、同一実行の資源ラベルと動的な `HTTP` / `WebSocket` 接続先を使い、ホスト側で `UDP` / `multicast` を受信しない。受入は最初に準備完了した `HALT` と期待する `Yellow` チーム名を確認し、公式 `Game Controller` 操作で `HALT` から `FORCE_START` を要求する。`ForceStart` は移動開始前の状態遷移として扱い、初期 `HALT` より新しい `counter` を持つ準備完了済みの進行状態を実際に観測してから移動へ進む。チーム名の一致はこの初期・移動前確認で判定する。

進行状態を受信した後、その受信時刻より新しい `Yellow` 検出を移動の基準とする。同じ `Yellow` ロボット ID の後続検出だけで 100 mm 以上の移動を判定し、移動と比較確認の全期間に進行中の審判指令を監視し、状態喪失や `counter` の不連続を検出する。比較は Duck、TIGERs、ER-Force の三つの有効な役割と、三組すべての `Compared` 状態を要求する。比較完了後に現在の審判状態を再読し、準備完了・進行中で、`counter` と指令が確認済みの進行状態と一致することを確認する。失敗結果には該当する同一実行の審判、視覚検出、比較証拠を保存し、別実行の証拠を合成しない。

実行の終了後は同じ実行が所有するコンテナ、`AppHost` / DCP プロセス、排他ファイル、Dashboard と割当て接続先の待受停止を確認する。既存の DCP 所有境界を使い、別所有者の資源を停止・削除しない。当時の実行結果は[同一実行受入報告](../../../reports/issue102-103-same-run-acceptance-20261101.md)を参照する。

## 現行の全体受入試験の構成

**構成図：同一 AppHost の資源と通信**

![全体受入試験の起動・観測境界](tracker-tests-fullstack-overview.dio.svg)

- 青は AppHost の資源、黄は枠外から操作・観測する受入試験。破線枠は同じ実行の境界。
- 矢印は通信の向きを示し、処理順ではない。

**実行順：準備から後始末まで**

実行順を示す概念図。実際の関数と判定の対応は次の詳細図と表を参照する。

![全体受入試験の実行順](tracker-tests-fullstack-run-order.dio.svg)

上記の課題別の記述は各段階の設計契約を示す。現在の比較受入経路は以下の処理を行う。

現在の比較受入では `DriveToActiveAsync` が `NORMAL_START` までの状態遷移を確認する。

- 通常開始: 現在の準備指令・指令番号・段階・チーム名・得点・次指令を保つ。審判情報の `PREPARE_KICKOFF_BLUE` または `PREPARE_KICKOFF_YELLOW` と、API の指令と状態がともに `Kickoff` であること、前半または後半の開始前の準備段階、得点、対象チームの一致を確認する。審判情報の次指令は `NORMAL_START`、API の次指令は `KICKOFF` と対象チームである。送信前に現在の API 情報を再読し、対応する段階・指令・状態・得点・次指令が一致し、`NORMAL_START` の対象 `UNKNOWN`、`READY_AUTO`、継続を妨げる条件なしの場合に送信する。
- 開始済み: 準備の直後の指令番号で `NormalStart`、前半または後半、チーム名・得点が同じで、先行する時刻がある場合は新しい時刻を持ち、API の段階が対応し、`GameControllerStateMapping.MatchesUdpCommand(api, active)` が真なら再送しない。この経路では API の指令が `NormalStart`、状態が `Kickoff` または `Running` となる場合が例であり、判定の一般条件は対応する指令・状態の組である。
- 試合継続: `ContinueMatchUntilPostGameAsync` は通常開始とは別の機能である。休憩段階 `NormalHalfTime` は残時間にかかわらず他の操作より先に扱い、審判の `STOP` または `HALT` で残時間が 0 以下の場合に限り `NEXT_STAGE`、それ以外は待機する。休憩段階以外の `HALT` は API の `Halt` と対応し、`RESUME_FROM_HALT` を選ぶ。審判の `HALT` と API の `Stop` は対応しない。
- 試合継続の `FORCE_START`: 前半・後半の残時間による段階移行が優先されず、審判の `STOP` と API の `Stop` が対応し、次の審判指令と API の次指令が `FORCE_START` で一致する場合に選ぶ。現在の API 状態と観測の段階・指令・状態の一致、次指令と操作の対象チーム `UNKNOWN`、操作の `READY_MANUAL`、継続を妨げる条件がないことを確認して送信する。過去の #102 の開始手順とは別である。

通常の `Tracker.Tests` のビルドでは全体受入試験を含めない。`RunAspireFullStackAcceptance=true` を指定したときだけ対象の試験を含める。CI は AppHost を起動し、準備完了後に試験を実行する。開発環境でも起動担当が AppHost を起動する。

図は移動確認の `FullStack_ReachesActiveRefereeAndMovesCraneRobot` に限る。この試験メソッドは AppHost を起動せず、`DUCK_ASPIRE_STACK_ID` と実行ごとの設定ファイルから対象を特定する。動的な接続先を解決する。図の点線内は起動済み AppHost の同一実行に属する資源であり、試験の判定と診断出力はその外側で行う。

| 処理 | 試験側の操作と観測 |
| --- | --- |
| `HALT` とチーム名確認 | 試験 → Game Controller は `WebSocket` 操作。Game Controller → RefereeDriver は内部 `UDP` の審判情報、RefereeDriver → 試験は `HTTP` の観測結果。 |
| 初期配置と `Vision` 確認 | 試験 → `Simulator control relay` は `HTTP`、中継 → Simulator は内部 `UDP` の配置要求。DebugHost の観測結果を読む。 |
| `ACTIVE` へ移行 | Game Controller の状態遷移（`HALT`、`STOP`、`PREPARE`、`NORMAL_START`）を操作し、RefereeDriver で進行状態を確認する。 |
| 比較用入力と観測 | Simulator → Duck RuntimeHost・TIGERs・ER-Force・DebugHost は内部 `UDP` の `Vision`。Duck、TIGERs、ER-Force → DebugHost は追跡結果の内部 `UDP`。DebugHost は追跡処理・送信をせず、受信と比較の観測結果を `HTTP` で返す。 |
| 移動・比較・最終審判の判定 | 試験は DebugHost の新しい黄色ロボット検出から移動を判定し、比較結果の 3 役割・3 組を確認する。RefereeDriver の状態を再読し、移動・比較・最終審判の条件を判定する。全体図のこの処理を次の詳細図に示す。 |
| 結果と後始末 | 試験は受入結果と診断を保存する。起動担当は同一実行の資源の後始末を行う。 |
| 同一ロックの競合試験（図とは別） | `SecondAppHostWithSameLockIsRejectedWithoutDisruptingFirstStack` は CI の先行 AppHost を引き継ぎ、開発環境では先行側も起動する。両方で同じロックの 2 台目を起動し、競合による異常終了、2 台目の所有コンテナなし、先行プロセスとコンテナ ID の維持を確認する。別ロックの 2 試合の並列実行を確認する試験ではない。 |

### 移動・比較の判定

全体の実行順の「移動・比較・最終審判」の詳細。主経路を上から下へ読み、横に出る矢印は失敗・再開への分岐を示す。

- 青い長方形：実行する処理。
- 黄色のひし形：条件の判定。
- 角を丸めた箱：灰色は開始状態、緑は成功、赤は失敗。

![移動・比較・審判状態の判定](tracker-tests-fullstack-motion-detail.dio.svg)


| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| `ACTIVE` / 共通 60 秒（状態） | —（状態） | 進行状態を観測した後の共通の期限。 |
| `ACTIVE` 時刻・新しい `Yellow Vision` | [`TryGetObservationTime`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1953)、[`WaitForYellowVisionAfterActiveObservationAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1640)、[`CaptureBaseline`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/RobotMotionAcceptanceVerifier.cs#L18) | 審判の観測時刻を取得し、それより新しい黄色ロボットの検出を待ち、移動の基準を記録する。時刻を取得できない場合は `REFEREE_FIXTURE_FAILURE`。 |
| 基準 `Vision` 期限切れ（結果） | —（失敗結果） | 基準となる検出が期限内になければ `VISION_INGRESS_FAILURE`。 |
| 並行監視（移動・比較・最終） | [`WaitForMotionWhileActiveAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L400)、[`WaitForStateLossAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L760)、[`WaitForChangeAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1977) | 移動・比較・最終確認と並行して `HttpRefereeCommandSource` の次の指令を監視し、相手の待機を中断する。 |
| 監視の欠番（結果） | —（失敗結果） | 監視中の欠番による `REFEREE_COUNTER_GAP`。再開しない。 |
| 進行指令を失った？ | —（条件） | 並行監視の結果で状態喪失を扱う。 |
| 再開対象で残り時間あり？ | —（条件） | 再開可否の判定時点に残り時間がある対象指令だけを再開する。 |
| 100 mm・3役割・3組を満たす？ | [`WaitForNewVisionAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1622)、[`FindMovementFromFreshVision`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1368)、[`WaitForLiveComparisonAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1675) | 新しい検出で移動を判定し、100 mm 以上であれば 3 役割・3 組の比較成立を待つ。 |
| 状態喪失診断 | [`RecordRefereeHealthAtFailure`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AcceptanceRefereeCommandTestSupport.cs#L107)、[`CreateMotionFailure`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AcceptanceRefereeCommandTestSupport.cs#L217) | 最新審判状態を記録し、再開しない状態喪失を失敗とする。 |
| 期限内？ | —（条件） | 同じ期限内で移動・比較の待機を継続する。 |
| 残り時間で再開 | [`DriveToActiveAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L141)、[`WaitForDirectFreeAfterStopAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L235) | `HALT` と直接の再開指令を次に持つ `STOP` に応じて復帰を待つ。 |
| 期限切れ（結果） | —（失敗結果） | 移動・比較・最終確認中の期限切れは `DCP_MOTION_FAILURE`。 |
| 再開できた？ | —（条件） | 再開成功時は同じ期限内で新しい観測時刻と基準の取得に戻る。 |
| 最終審判取得（並行監視中） | [`ReadCurrentAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L2031) |  `HttpRefereeCommandSource` で最終審判状態を読み取る。監視も継続する。 |
| 再開期限切れ（結果） | —（失敗結果） | 再開待ち中の期限切れは `DCP_MOTION_FAILURE`。 |
| 最終審判は一致？ | [`ValidateFinalActiveSnapshot`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1376) | 準備完了と指令・指令番号の一致を検証する。 |
| 受入成功（結果） | —（結果） | 移動・比較・最終審判すべての条件を満たす。 |
| 最終: 未準備・変化 指令番号の不連続（結果） | —（失敗結果） | 最終確認で未準備、状態変化、指令番号不連続を判別する。 |

- 移動・比較・最終審判の確認と、審判状態の監視は並行する。
- 60 秒の期限は共通で、途中で再開しても延長しない。
- 状態喪失、期限切れ、指令番号の欠番は区別する。

全体の信号待機期限は 2 分とする。`ACTIVE` 観測後の移動、比較、最終審判確認には共通の 60 秒の期限を使う。進行指令の監視は移動、比較、最終審判確認と並行する。監視の `IsActive` は、当初の #99 の `NormalStart`、`ForceStart` に加え、`DirectFreeBlue` と `DirectFreeYellow` も進行中とする。状態喪失時に相手の待機を中断する契約は維持する。並行監視中の指令番号の不連続は状態喪失とは別の失敗であり、再開可否の判定へ進まない。再開では同じ期限を使い、進行指令の新しい観測時刻と、それより新しい黄色ロボットの検出を再取得する。

| 事象 | 条件・期待する結果 |
| --- | --- |
| `ACTIVE` 後に新しい `Yellow` `Vision` がない | 期限までに取得できなければ `VISION_INGRESS_FAILURE`。 |
| ロボットの移動 | 同じ `Yellow` のロボット ID が 100 mm 以上移動したことを確認する。 |
| 比較・最終状態 | Duck、ER-Force、TIGERs の 3 役割、3 組の `Compared`、最終審判状態の準備完了と、進行指令・指令番号の一致を確認する。 |
| 移動・比較・最終審判確認中の期限切れ | 期限による待機の中断は `DCP_MOTION_FAILURE` とする。最終審判確認中も進行指令を監視し、状態喪失と判定した場合は再開可否の判定へ進む。 |
| 並行監視中の指令番号の不連続 | `HttpRefereeCommandSource` が次の指令番号を待つとき、同じ送信元・受信世代の適切な履歴でも欠けた番号を埋められなければ `RefereeCommandCounterGapException`（`REFEREE_COUNTER_GAP`）。監視が失敗し、移動・比較・最終確認を中断して、観測された状態の診断を残す。状態喪失による再開とは別の経路である。 |
| 進行指令の喪失 | `HALT` または直接の再開指令を次に持つ `STOP` で、残り時間があれば再開を待つ。再開対象外、または再開可否の判定時点で `motionBudget.IsCancellationRequested` が真なら `REFEREE_STATE_LOSS`。状態喪失を観測した瞬間ではなく、診断の取得を含む処理後の判定時点で確認する。 |
| 再開待ちの期限切れ | 残り時間で進行状態へ戻れなければ `DCP_MOTION_FAILURE`。再開成功時は新しい観測時刻と `Vision` を基準に戻る。 |
| 進行指令の観測時刻の欠落 | `REFEREE_FIXTURE_FAILURE`。 |
| 最終審判情報が未準備・欠落 | `REFEREE_FINAL_STATE_NOT_READY`。 |
| 最終審判指令または直後の指令番号への変化 | `REFEREE_FINAL_STATE_CHANGED`。 |
| 最終審判指令番号の不連続 | 最終状態の再読結果が進行時の指令番号とその直後の番号のどちらでもない場合、`REFEREE_COUNTER_GAP`。並行監視の例外とは別の最終判定であり、再開しない。 |

### 受入条件とテストの対応

| 事象 | 受入条件 | 既存テスト |
| --- | --- | --- |
| 設定の欠落・不正値 | 別実行の設定ファイル、不正なチーム名、`BLUE` を拒否する。 | [`CraneFixtureSettingsTests.cs`](../../Tracker.Tests/CraneFixtureSettingsTests.cs)、[`CraneFixtureManifestTests.cs`](../../Tracker.Tests/CraneFixtureManifestTests.cs) |
| チーム情報の欠落と回復 | 最大 3 回の設定要求、1 秒の間隔と確認猶予、最大 10 秒の回復期限を守る。 | [`RefereeReadinessStateTests.cs`](../../Tracker.Tests/RefereeReadinessStateTests.cs) |
| 起動制御による回復 | チーム情報の欠落・不一致で準備未完了となり、有効な情報で復旧する。中断時は所有資源を後始末する。 | [`DockerContainerWrapperLifecycleTests.cs`](../../Tracker.Tests/DockerContainerWrapperLifecycleTests.cs) の `RealGameControllerMonitorDrivesWrapperThroughMissingMismatchRecoveryAndCancellationCleanup` |
| 起動制御の回復期限 | 3 回の設定要求の後も 10 秒の期限までは回復中とし、期限に達すると失敗終了して後始末する。 | 同上の `RealGameControllerMonitorKeepsWrapperRecoveringUntilTenSecondDeadline` |
| 移動の入力境界 | `Yellow` の検出なし、別 ID、100 mm 未満は移動成功と判定しない。 | [`RobotMotionAcceptanceVerifierTests.cs`](../../Tracker.Tests/RobotMotionAcceptanceVerifierTests.cs) の `FindMovement_DoesNotTreatAFrameWithoutYellowDetectionsAsMovement`、`FindMovement_RequiresTheSameTeamAndRobotIdentity`、`FindMovement_RequiresTheMinimumDistanceAndReportsObservedMovement` |
| 進行前の検出 | 古い検出では移動成功と判定せず、新しい基準からの移動だけを受け付ける。 | [`AspireFullStackAcceptanceTests.cs`](../../Tracker.Tests/AspireFullStackAcceptanceTests.cs) の `PreActiveCachedYellowFrameCannotSatisfyMotionAfterActiveBaseline` |
| 比較待ちの期限超過 | 最後の観測応答を失敗診断に含める。 | 同上の `LiveComparisonWaitIncludesLastHealthResponseWhenPredicateTimesOut` |
| 並行監視の指令番号の不連続に関係する入力境界 | 指令番号が飛んだ場合に失敗とし、別送信元の履歴を使わない。最終状態の再読とは別の検査。 | 同上の `HttpRefereeCommandSourceFailsClosedWhenCommandCounterSkips`、`HttpRefereeCommandSourceDoesNotFillCounterGapFromAnotherUdpSource` |
| 最終状態の不一致 | 未準備、指令変更、指令番号欠番の理由を区別する。 | 同上の `FinalRefereeCheckRejectsNonReadyOrChangedActiveSnapshot` |
| 審判状態の喪失 | 停止指令を受けた際に移動待ちを中断し、診断を返す。 | [`ActiveRefereeMotionWaitTests.cs`](../../Tracker.Tests/ActiveRefereeMotionWaitTests.cs) |
| 進行状態への遷移 | `HALT` から停止・準備を経て `NORMAL_START` を確認し、準備なしの `FORCE_START` は拒否する。 | [`RefereeDriverFixtureTests.cs`](../../Tracker.Tests/RefereeDriverFixtureTests.cs) の `DriveToActiveAsyncResumesFromHaltThenAdvancesFromStop`、`DriveToActiveAsyncUsesNormalStartAfterPreparationCommand`、`DriveToActiveAsyncWaitsForCurrentNormalStartReadyAutoAction`、`DriveToActiveAsyncRejectsForceStartWithoutObservedPreparation` |
| 既に通常開始済み | 準備の直後に対応する開始済みの状態を取得した場合は再送しない。試験例は指令番号 11 の準備から 12 の `NormalStart` を取得し、送信操作は `NextCommand` のみ、準備確認の読み取りは 0 回と判定する。 | [`HttpLifecycleWaitsForFreshMatchedKickoffAndReadyAutoBeforeNormalStart`](../../Tracker.Tests/AspireFullStackAcceptanceTests.cs#L231-L249) |
| 直接の再開指令 | 公式の配置指令を観測し、進行指令を受け付ける。 | [`RefereeDriverFixtureTests.cs`](../../Tracker.Tests/RefereeDriverFixtureTests.cs) の `WaitForDirectFreeAfterStopAsyncObservesOfficialPlacementBeforeDirectFree`、`WaitForMotionWhileActiveAsyncAcceptsDirectFreeCommand` |
| 試合継続の開始指令 | API と審判の一致、手動操作の準備完了を確認する。 | 同上の `ContinueMatchIssuesReadyManualForceStartForStoppedNextCommandEvenWhileClockHasTimeLeft`、`ContinueMatchWaitsWhenForceStartDoesNotMatchLatestApiContext`、`ContinueMatchWaitsWhenForceStartIsNotUnblockedManual` |
| 休憩段階の待機と段階移行 | 残り 5 秒の `HALT` では待機し、残時間が -1 秒となったときに `NEXT_STAGE` を選ぶ。期待する操作列と試合終了を確認する。 | [`ContinueMatchUntilPostGameUsesFreshManualActionsAcrossBothNormalHalves`](../../Tracker.Tests/RefereeDriverFixtureTests.cs#L313-L354) |
| 残時間が 0 の段階移行 | 前半の `STOP` で残時間が 0 のとき、次指令が `FORCE_START` であっても操作列は `NextStage` のみとし、その後は期限到達となることを確認する。 | [`ContinueMatchUsesOfferedNextStageAtRoundedZeroAndDoesNotChooseLaterKickoff`](../../Tracker.Tests/RefereeDriverFixtureTests.cs#L806-L828) |
| 審判と API の不一致 | 審判の `HALT` と API の指令・状態 `Stop` の組を拒否し、明示的に対応する組だけを受け付ける。 | [`MatchesOnlyExplicitCommandAndPhasePairs`](../../Tracker.Tests/GameControllerStateMappingTests.cs#L150-L188) |
| 所有者の異なる資源と後始末 | 所有資源だけを停止・削除する。 | [`DockerContainerWrapperLifecycleTests.cs`](../../Tracker.Tests/DockerContainerWrapperLifecycleTests.cs) の `GracefulShutdownStopsAndRemovesOnlyTheVerifiedOwnedContainer`、`OwnershipMismatchFailsReadinessAndLeavesTheForeignContainerUntouched` |
| 同一実行の全体受入 | 起動後のチーム名、初期配置、進行状態、移動、比較、最終状態の順で確認する。 | [`AspireFullStackAcceptanceTests.cs`](../../Tracker.Tests/AspireFullStackAcceptanceTests.cs) の `FullStack_ReachesActiveRefereeAndMovesCraneRobot` |

機能単位のテストは全体受入試験の成功を代替しない。次は追加の検証計画であり、上記の既存メソッドによる確認結果ではない。

| 事象 | 追加の検証計画 |
| --- | --- |
| 初回の検出が期限内に届かない | 共通の期限を消費し、`VISION_INGRESS_FAILURE` になることを確認する。 |
| 再開を含む共通期限 | 状態喪失から再開し、新しい基準を取得しても 60 秒の期限が補充されないことを確認する。 |
| 再開対象だが残り時間がない、または再開待ちで期限切れ | 再開可否の判定時点で期限超過済みの場合と再開待ち中の期限切れを区別する。 |
| 進行指令の観測時刻の欠落 | 対応する観測時刻を取得できない場合に `REFEREE_FIXTURE_FAILURE` となることを確認する。 |
| 並行監視中の指令番号不連続と他の処理の組み合わせ | 移動、比較、最終確認の各待機中に次の指令番号の欠落を検出し、`REFEREE_COUNTER_GAP` で失敗して相手の待機を中断する。再開可否へ進まないことと、最終確認自身の不連続による失敗経路とを区別する。 |
| 最終審判確認中の期限切れと状態喪失 | 応答待ちの期限切れは `DCP_MOTION_FAILURE`、並行監視で状態喪失を検出した場合は再開可否の判定へ進むことを確認する。 |

追加のテスト実装および実行は本整備の対象外とする。

## 設定契約

| 設定 | 既定値 | 用途 |
| --- | --- | --- |
| `Testing:Crane:TeamName` | `crane` | AppHostが解決した値を実行ごとの設定ファイルに保存し、CraneとGame Controllerの黄色チーム名に使う。 |
| `Testing:Crane:TeamColor` | `YELLOW` | 黄チーム専用試験環境の`team_color`引数。`BLUE`は起動前に拒否する。 |
| `Testing:Crane:FixtureManifestPath` | 実行識別子から決める一時領域のJSON | AppHostが確定した`TeamName`、`TeamColor`、`StackId`だけを原子的に出力し、既存ファイルを上書きしない。 |

受入プロセスは同じ実行識別子と設定ファイルの場所を使う。欠落、破損、不正値、別の実行向けのファイルは失敗とし、設定ファイルに秘密情報を含めない。


`TeamName`は空でない`ASCII`英数字、`_`、`-`だけを許可する（`[A-Za-z0-9_-]+`）。それ以外はAppHost起動時に拒否し、シェル構文を起動引数へ渡さない。試験環境は黄チーム専用とし、`TeamColor`は`YELLOW`だけを受け付ける。`BLUE`はリソース作成前に拒否し、青チーム対応へ範囲を広げない。

## 値の伝播と準備完了

Craneには `team:=<TeamName>` を渡し、色は独立して `team_color:=<TeamColor>` とする。Game Controllerには公式の `UpdateTeamState` APIで`Yellow`のチーム名を設定する。

審判情報の`Yellow`側 `team_name` と、Craneの `/world_model_publisher` にあるROS設定値 `team_name` が同じ期待値であることを確認する。両方が一致するまで準備完了にしない。色の一致だけでチーム認識済みと判断しない。

## 再試行と配信欠落

起動時に送った設定要求も3回の共有上限に数える。後続の回復では残り枠だけを使い、正常復旧後も試行枠を補充しない。各回復は開始から最大10秒で、送信の制限時間と最終完了後1秒の確認猶予を残せない場合は新しい送信を始めない。

一度準備完了した後の黄チーム情報の欠落・不一致は回復状態として扱う。回復中は`/health/ready`を未準備に保ち、起動制御とDocker実行資源を稼働させる。黄チーム名が一致すれば準備状態を復旧する。最後の設定要求完了後は少なくとも1秒の配信確認猶予を置き、全体の回復上限10秒を超えた場合に限り起動制御を失敗終了して所有する実行資源の後始末をする。所有者不一致と期待プロセスの終了は回復待ちに入れず、即時失敗とする。

`Yellow`側の審判情報が欠落した場合は準備未完了とする。`Yellow`情報を含む有効な配信情報が再び届き、チーム名が期待値と一致すれば準備状態を回復する。チーム名を確認できない場合は準備完了にしない。

## 受入条件

| 受入項目 | 条件 |
| --- | --- |
| 入力検証 | 不正な `TeamName` はAppHost起動時に拒否し、安全な値だけをCraneとGame Controllerへ渡す。`TeamColor=BLUE`もリソース作成前に拒否する。 |
| チーム認識 | Craneの `team` と`team_color=YELLOW`を設定する。Game Controllerの`Yellow`側 `team_name` とCraneのROS設定値は同じ設定値に一致する。 |
| 再試行 | 起動時の設定要求は1秒間隔で最大3回。一度準備完了した後も不一致・欠落時は未準備を保って最大10秒回復を待ち、最終要求後に1秒以上の確認猶予を設ける。上限後は失敗終了して後始末する。 |
| 配信回復 | `Yellow`情報を欠く配信情報で準備未完了となり、有効な一致配信情報の再受信で回復する。回復中に `/health/ready` を成功扱いにしない。 |
| 移動前確認 | 全体受入試験はAppHostの実行ごとの設定ファイルを読み、識別子、チーム名、色を検証する。JSON、コマンドライン、環境変数の解決結果を使い、受入プロセス側で期待名を別設定しない。 |
| 移動と入力 | `Yellow`ロボットが100 mm以上移動し、Duckの追跡入力、比較用入力、専用環境の後始末を確認する。 |
| 状態監視 | 黄色ロボット移動中に審判指令を同時監視する。進行指令の喪失時は移動期限より前に停止し、最新審判情報を呼び出し元へ渡す。 |
| AutoRef | 課題 #78 に分割し、この変更の受入条件に含めない。 |

## 検証順序

機能単位では`TeamName`の既定値・非既定値、`TeamColor=BLUE`拒否、準備判定、再試行期限、最終送信後の確認猶予を検証する。起動制御の稼働経路で準備完了→欠落→復旧、永続不一致による期限超過、回復中断時の後始末、期待プロセス終了、所有者不一致を確認する。全体受入試験では移動前のチーム名、審判状態、移動距離、追跡入力、後始末を確認する。検証結果は対象`HEAD`とともに実績報告へ記録し、未実装の条件を受入成功として記載しない。

## 対象外

比較画面で扱うスナップショットの組、分割表示と重ね合わせ表示、数値差分の共有、時刻差表示、課題 #78 の試験専用AutoRef対策は対象外とする。依存追加、権限変更、ネットワーク設定変更、Game Controller/AutoRef本体の改変も対象外とする。

## 実行ごとの設定ファイル共有

AppHostは設定の優先順位に従って決めたチーム名と色を、実行識別子付きの設定ファイルへ原子的に出力する。CIと開発環境での全体受入では、AppHostと受入プロセスに同じ識別子と設定ファイルの場所を渡す。開発環境では実行ごとに別の場所を割り当て、過去のファイルを再利用しない。受入試験は設定ファイル内の識別子一致を必須とし、欠落、破損、不正値、別の実行向けのファイルを拒否する。
