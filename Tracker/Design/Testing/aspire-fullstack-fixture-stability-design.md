# 全体受入試験におけるチーム認識と審判状態の設計

## 目的

全体受入試験では、同じ試行でチーム名の一致、初期配置、審判の進行状態、黄色ロボットの移動と追跡結果の比較を確認します。移動・比較中も進行指令を監視し、終了時に結果を保存して試行が所有する資源だけを片付けます。

対象は試験用構成と受入判定です。本番の試合設定、Game Controller・AutoRef 本体、追跡画面は含みません。

## 現行の全体受入試験の構成

**構成図：同一 AppHost の資源と通信**

![全体受入試験の起動・観測境界](tracker-tests-fullstack-overview.dio.svg)

- 青は AppHost の資源、黄は枠外から操作・観測する受入試験。破線枠は同じ実行の境界。
- 矢印は通信の向きを示し、処理順ではない。

**実行順：準備から後始末まで**

実行順を示す概念図。実際の関数と判定の対応は次の詳細図と表を参照する。

![全体受入試験の実行順](tracker-tests-fullstack-run-order.dio.svg)

比較受入では `DriveToActiveAsync` が `NORMAL_START` までの状態遷移を確認する。

- 通常開始: 現在の準備指令・指令番号・段階・チーム名・得点・次指令を保つ。審判情報の `PREPARE_KICKOFF_BLUE` または `PREPARE_KICKOFF_YELLOW` と、API の指令と状態がともに `Kickoff` であること、前半または後半の開始前の準備段階、得点、対象チームの一致を確認する。審判情報の次指令は `NORMAL_START`、API の次指令は `KICKOFF` と対象チームである。送信前に現在の API 情報を再読し、対応する段階・指令・状態・得点・次指令が一致し、`NORMAL_START` の対象 `UNKNOWN`、`READY_AUTO`、継続を妨げる条件なしの場合に送信する。
- 開始済み: 準備の直後の指令番号で `NormalStart`、前半または後半、チーム名・得点が同じで、先行する時刻がある場合は新しい時刻を持ち、API の段階が対応し、`GameControllerStateMapping.MatchesUdpCommand(api, active)` が真なら再送しない。この経路では API の指令が `NormalStart`、状態が `Kickoff` または `Running` となる場合が例であり、判定の一般条件は対応する指令・状態の組である。
- 試合継続: `ContinueMatchUntilPostGameAsync` は通常開始とは別の機能である。休憩段階 `NormalHalfTime` は残時間にかかわらず他の操作より先に扱い、審判の `STOP` または `HALT` で残時間が 0 以下の場合に限り `NEXT_STAGE`、それ以外は待機する。休憩段階以外の `HALT` は API の `Halt` と対応し、`RESUME_FROM_HALT` を選ぶ。審判の `HALT` と API の `Stop` は対応しない。
- 試合継続の `FORCE_START`: 前半・後半の残時間による段階移行が優先されず、審判の `STOP` と API の `Stop` が対応し、次の審判指令と API の次指令が `FORCE_START` で一致する場合に選ぶ。現在の API 状態と観測の段階・指令・状態の一致、次指令と操作の対象チーム `UNKNOWN`、操作の `READY_MANUAL`、継続を妨げる条件がないことを確認して送信する。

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

横方向の「並行」は審判監視の開始を示し、破線は待機の中断を示す。3 つの中断経路は接続点で共通の破線に合流し、移動・比較・最終確認の終了へ進む。灰色の箱は状態や処理結果の合流も示す。

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 進行状態の確認 → `ACTIVE` | —（状態） | 全体の実行順の「進行状態の確認」から、「移動・比較・最終審判」へ進む。共通の 60 秒の期限を開始する。 |
| `ACTIVE` 観測時刻あり？ | [`TryGetObservationTime`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1953) | 進行指令番号の観測時刻を取得できなければ `REFEREE_FIXTURE_FAILURE`。再開後もここから始める。 |
| `ACTIVE` 後の `Yellow Vision` を待つ | [`WaitForYellowVisionAfterActiveObservationAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1640) | 観測時刻より新しく、黄色ロボットの検出がある情報を待つ。期限切れは `VISION_INGRESS_FAILURE`。 |
| 移動の基準を記録 | [`CaptureBaseline`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/RobotMotionAcceptanceVerifier.cs#L18) | 黄色ロボットの ID ごとに基準位置を記録し、直近の検出と受信時刻を更新する。 |
| 移動・比較・最終確認の並行待機を開始 | [`WaitForMotionWhileActiveAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L400) | 移動・比較・最終確認を行う側と審判監視側を並行して待つ。 |
| 進行指令の喪失を待つ | [`WaitForStateLossAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L760)、[`WaitForChangeAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1977) | 次の指令を監視する。欠番は状態喪失と区別する。 |
| 新しい `Vision` を待つ | [`WaitForNewVisionAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1622) | 直前の受信時刻より新しい検出を待つ。 |
| 同じ `Yellow` ロボット ID で 100 mm 以上移動？ | [`FindMovementFromFreshVision`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1368)、[`FindMovement`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/RobotMotionAcceptanceVerifier.cs#L36) | 進行指令の観測時刻より新しい検出で、基準と同じ黄色ロボット ID の移動を判定する。未成立なら新しい検出を待つ。 |
| 比較が準備完了で Duck・ER-Force・TIGERs の 3 役割一致・3 組すべて `Compared`？ | [`WaitForLiveComparisonAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1675) | Duck、ER-Force、TIGERs の 3 役割と 3 組すべての比較成立を待つ。移動への再判定には戻らない。 |
| 最終審判取得 | [`ReadCurrentAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L2031) | 比較成立後に `HttpRefereeCommandSource` で最終審判を読み取る。 |
| 最終審判は準備完了・時刻ありで指令・指令番号が一致？ | [`ValidateFinalActiveSnapshot`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1376) | 準備完了、観測時刻、指令と指令番号の一致を検証する。不一致は例外となる。 |
| 移動・比較・最終確認の終了 | —（状態） | 試験側の待機が成功または例外で完了する。待機中断もこの経路に入る。 |
| `Task.WhenAny` 後の判定：監視側が選ばれた、または `refereeLossTask.IsCompleted`？ | [`WaitForMotionWhileActiveAsync`](https://github.com/ibis-ssl/Duck/blob/e5483ef97a3e8e0522d9d8632e5fed8ab17a9d4e/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L423-L437) | 先に完了した待機を受け取った後、監視側が選ばれたか、判定時点で監視側が完了済みかを確認する。どちらかを満たす場合は監視側を優先する。 |
| 試験側の結果を確定／監視側の結果を確定 | [`await motionTask`](https://github.com/ibis-ssl/Duck/blob/e5483ef97a3e8e0522d9d8632e5fed8ab17a9d4e/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L436)、[`await refereeLossTask`](https://github.com/ibis-ssl/Duck/blob/e5483ef97a3e8e0522d9d8632e5fed8ab17a9d4e/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L432-L433) | 選ばれた側の結果または例外を確定する。監視側の状態喪失は `RefereeStateLostException` となる。 |
| `finally`：結果を保持し残る待機を中断／試験側と監視側の終了を待つ | [`waitCancellation.Cancel()`](https://github.com/ibis-ssl/Duck/blob/e5483ef97a3e8e0522d9d8632e5fed8ab17a9d4e/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L440)、[`ObserveCompletionAsync`](https://github.com/ibis-ssl/Duck/blob/e5483ef97a3e8e0522d9d8632e5fed8ab17a9d4e/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L777) | 確定した結果を保持したまま残る待機を中断し、試験側、監視側の順に両方の終了を待つ。 |
| 呼出元へ確定した結果を伝える | —（状態） | 両方の終了を待った後、確定済みの戻り値または例外を呼出元で処理する。 |
| 試験側は成功？／監視結果は状態喪失？ | —（条件） | 試験側の結果が採用され、成功なら受入成功。監視側の状態喪失は下の共通処理へ進む。欠番や中断は失敗とする。 |
| 状態喪失の共通処理 | [`RecordActiveStopVision`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AcceptanceRefereeCommandTestSupport.cs#L188) | 移動中・比較中の喪失と最終審判確認側の終了後の優先判定時点で監視側が観測済みの喪失は同じ `RefereeStateLostException` の処理へ進む。`STOP` の場合は検出の診断を残す。 |
| `HALT` または直接再開の `STOP` かつ残り時間あり？ | —（条件） | `STOP` は次の指令が直接の再開指令の場合だけが対象。診断の取得後に共通期限を確認する。 |
| 状態喪失診断 | [`RecordRefereeHealthAtFailure`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AcceptanceRefereeCommandTestSupport.cs#L107)、[`CreateMotionFailure`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Tracker/Tracker.Tests/AcceptanceRefereeCommandTestSupport.cs#L217) | 再開対象外または残り時間なしなら `REFEREE_STATE_LOSS`。 |
| 残り時間で再開 | [`DriveToActiveAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L141)、[`WaitForDirectFreeAfterStopAsync`](https://github.com/ibis-ssl/Duck/blob/f9540343aba7b437106b58d92eb8ec25fa18c205/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L235) | 対象指令に応じて復帰を待つ。成功時は同じ期限で観測時刻の取得に戻り、待機中の期限切れは `DCP_MOTION_FAILURE`。 |
| 受入成功／各失敗（結果） | —（結果） | 各経路で結果を区別する。主な失敗の条件は下表に示す。 |

全体の信号待機期限は 2 分とする。`ACTIVE` 観測後の移動、比較、最終審判確認には共通の 60 秒の期限を使う。進行指令の監視は移動、比較、最終審判確認と並行する。監視の `IsActive` は `NormalStart`、`ForceStart`、`DirectFreeBlue`、`DirectFreeYellow` を進行中と判定する。[`WaitForMotionWhileActiveAsync` の並行待機と終了処理](https://github.com/ibis-ssl/Duck/blob/e5483ef97a3e8e0522d9d8632e5fed8ab17a9d4e/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L423-L443) では、`Task.WhenAny` の後に `completed == refereeLossTask || refereeLossTask.IsCompleted` を評価する。この判定時点で監視側が完了済みなら、試験側が先に完了していても監視側の結果を優先する。結果または例外を確定した後、`finally` で残る待機を中断し、`ObserveCompletionAsync` で試験側と監視側の終了を待つ。両方の終了後に呼出元へ戻り値または例外を伝え、成功または同じ状態喪失処理などへ進む。再開せず失敗した場合、`failure` に `REFEREE_STATE_LOSS`、`refereeStateLoss` に喪失時の審判情報を記録する。指令と指令番号は受信値のまま残す。並行監視中の指令番号の不連続は状態喪失とは別の失敗であり、再開可否の判定へ進まない。再開では同じ期限を使い、進行指令の新しい観測時刻と、それより新しい黄色ロボットの検出を再取得する。

| 事象 | 条件・期待する結果 |
| --- | --- |
| `ACTIVE` 後に新しい `Yellow` `Vision` がない | 期限までに取得できなければ `VISION_INGRESS_FAILURE`。 |
| ロボットの移動 | 同じ `Yellow` のロボット ID が 100 mm 以上移動したことを確認する。 |
| 比較・最終状態 | 移動成立後に比較の準備完了、Duck、ER-Force、TIGERs の 3 役割の一致、3 組すべての `Compared` を待つ。比較の未成立では移動判定に戻らない。その後に最終審判状態の準備完了と、進行指令・指令番号の一致を確認する。 |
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
| 進行指令の観測時刻の欠落 | 時刻を取得できない場合は `REFEREE_FIXTURE_FAILURE` とする。実装は [`FullStack_ReachesActiveRefereeAndMovesCraneRobot`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L655-L659)。 | 直接の確認なし。[`HttpRefereeSourceSerializesGuardAndFinalReadAndDetectsPendingChange`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1245-L1288) は時刻を取得できる場合を確認する。 |
| 初回の `Yellow Vision` の期限切れ | 進行指令の観測後、基準となる新しい検出を期限までに取得できなければ `VISION_INGRESS_FAILURE` とする。実装は [`FullStack_ReachesActiveRefereeAndMovesCraneRobot`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L662-L673)。 | 直接の確認なし。[`PreActiveCachedYellowFrameCannotSatisfyMotionAfterActiveBaseline`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L1202-L1220) は新しい基準の選択と古い移動入力の除外を確認する。 |
| 比較待ちの期限超過 | 最後の観測応答を失敗診断に含める。 | 同上の `LiveComparisonWaitIncludesLastHealthResponseWhenPredicateTimesOut` |
| 並行監視の指令番号の不連続に関係する入力境界 | 指令番号が飛んだ場合に失敗とし、別送信元の履歴を使わない。最終状態の再読とは別の検査。 | 同上の `HttpRefereeCommandSourceFailsClosedWhenCommandCounterSkips`、`HttpRefereeCommandSourceDoesNotFillCounterGapFromAnotherUdpSource` |
| 最終状態の不一致 | 未準備、指令変更、指令番号欠番の理由を区別する。 | 同上の `FinalRefereeCheckRejectsNonReadyOrChangedActiveSnapshot` |
| 審判状態の喪失 | 試験用 UDP で進行中に `HALT` を受けると移動待ちを期限前に中断し、指令と指令番号を診断に残す。 | [`InjectedHaltStopsRecordedYellowMotionBeforeTimeoutAndPreservesDiagnosticHistory`](../../Tracker.Tests/ActiveRefereeMotionWaitTests.cs#L64) |
| 並行する待機が両方とも完了済み | 移動側が成功していても監視側の状態喪失を優先し、喪失時の審判情報を伝える。 | [`PrefersStateLossWhenMotionAndLossAreAlreadyComplete`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/ActiveRefereeMotionWaitTests.cs#L269-L283) |
| 移動待ちの成功 | 移動結果を返すまでに、残る審判監視を中断する。 | [`ReturnsMovementAndCancelsTheRefereeMonitor`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/ActiveRefereeMotionWaitTests.cs#L183-L199) |
| 移動待ちの期限切れ | 期限による中断を例外で伝え、残る審判監視を中断する。 | [`PreservesMotionTimeoutCancellationWithoutReportingStateLoss`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/ActiveRefereeMotionWaitTests.cs#L286-L302) |
| 進行状態への遷移 | `HALT` から停止・準備を経て `NORMAL_START` を確認し、準備なしの `FORCE_START` は拒否する。 | [`RefereeDriverFixtureTests.cs`](../../Tracker.Tests/RefereeDriverFixtureTests.cs) の `DriveToActiveAsyncResumesFromHaltThenAdvancesFromStop`、`DriveToActiveAsyncUsesNormalStartAfterPreparationCommand`、`DriveToActiveAsyncWaitsForCurrentNormalStartReadyAutoAction`、`DriveToActiveAsyncRejectsForceStartWithoutObservedPreparation` |
| 既に通常開始済み | 準備の直後に対応する開始済みの状態を取得した場合は再送しない。試験例は指令番号 11 の準備から 12 の `NormalStart` を取得し、送信操作は `NextCommand` のみ、準備確認の読み取りは 0 回と判定する。 | [`HttpLifecycleWaitsForFreshMatchedKickoffAndReadyAutoBeforeNormalStart`](../../Tracker.Tests/AspireFullStackAcceptanceTests.cs#L231-L249) |
| 直接の再開指令 | 公式の配置指令を観測し、進行指令を受け付ける。 | [`RefereeDriverFixtureTests.cs`](../../Tracker.Tests/RefereeDriverFixtureTests.cs) の `WaitForDirectFreeAfterStopAsyncObservesOfficialPlacementBeforeDirectFree`、`WaitForMotionWhileActiveAsyncAcceptsDirectFreeCommand` |
| 再開後の共通期限 | 共通の 60 秒の期限を最初に設定し、再開の待機と再開後の判定でも同じ期限を使う。実装は [`FullStack_ReachesActiveRefereeAndMovesCraneRobot`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L650-L666) の期限設定と [`FullStack_ReachesActiveRefereeAndMovesCraneRobot`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L784-L815) の再開処理。 | 直接の確認なし。[`DriveToActiveAsyncResumesFromHaltThenAdvancesFromStop`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/RefereeDriverFixtureTests.cs#L155-L187) と [`WaitForDirectFreeAfterStopAsyncObservesOfficialPlacementBeforeDirectFree`](https://github.com/ibis-ssl/Duck/blob/e83bc3d0ad1d466fff271a9af0194b70128de008/Tracker/Tracker.Tests/RefereeDriverFixtureTests.cs#L100-L139) は再開の指令遷移を確認する。 |
| 試合継続の開始指令 | API と審判の一致、手動操作の準備完了を確認する。 | 同上の `ContinueMatchIssuesReadyManualForceStartForStoppedNextCommandEvenWhileClockHasTimeLeft`、`ContinueMatchWaitsWhenForceStartDoesNotMatchLatestApiContext`、`ContinueMatchWaitsWhenForceStartIsNotUnblockedManual` |
| 休憩段階の待機と段階移行 | 残り 5 秒の `HALT` では待機し、残時間が -1 秒となったときに `NEXT_STAGE` を選ぶ。期待する操作列と試合終了を確認する。 | [`ContinueMatchUntilPostGameUsesFreshManualActionsAcrossBothNormalHalves`](../../Tracker.Tests/RefereeDriverFixtureTests.cs#L313-L354) |
| 残時間が 0 の段階移行 | 前半の `STOP` で残時間が 0 のとき、次指令が `FORCE_START` であっても操作列は `NextStage` のみとし、その後は期限到達となることを確認する。 | [`ContinueMatchUsesOfferedNextStageAtRoundedZeroAndDoesNotChooseLaterKickoff`](../../Tracker.Tests/RefereeDriverFixtureTests.cs#L806-L828) |
| 審判と API の不一致 | 審判の `HALT` と API の指令・状態 `Stop` の組を拒否し、明示的に対応する組だけを受け付ける。 | [`MatchesOnlyExplicitCommandAndPhasePairs`](../../Tracker.Tests/GameControllerStateMappingTests.cs#L150-L188) |
| 所有者の異なる資源と後始末 | 所有資源だけを停止・削除する。 | [`DockerContainerWrapperLifecycleTests.cs`](../../Tracker.Tests/DockerContainerWrapperLifecycleTests.cs) の `GracefulShutdownStopsAndRemovesOnlyTheVerifiedOwnedContainer`、`OwnershipMismatchFailsReadinessAndLeavesTheForeignContainerUntouched` |
| 同一実行の全体受入 | 起動後のチーム名、初期配置、進行状態、移動、比較、最終状態の順で確認する。 | [`AspireFullStackAcceptanceTests.cs`](../../Tracker.Tests/AspireFullStackAcceptanceTests.cs) の `FullStack_ReachesActiveRefereeAndMovesCraneRobot` |

機能単位のテストは全体受入試験の代替としない。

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

## 検証順序

機能単位では`TeamName`の既定値・非既定値、`TeamColor=BLUE`拒否、準備判定、再試行期限、最終送信後の確認猶予を検証する。起動制御の稼働経路で準備完了→欠落→復旧、永続不一致による期限超過、回復中断時の後始末、期待プロセス終了、所有者不一致を確認する。全体受入試験では移動前のチーム名、審判状態、移動距離、追跡入力、後始末を確認する。

## 対象外

比較画面で扱うスナップショットの組、分割表示と重ね合わせ表示、数値差分の共有、時刻差表示、試験専用 AutoRef の設定・制御は対象外とする。依存追加、権限変更、ネットワーク設定変更、Game Controller/AutoRef本体の改変も対象外とする。

## 実行ごとの設定ファイル共有

AppHostは設定の優先順位に従って決めたチーム名と色を、実行識別子付きの設定ファイルへ原子的に出力する。CIと開発環境での全体受入では、AppHostと受入プロセスに同じ識別子と設定ファイルの場所を渡す。開発環境では実行ごとに別の場所を割り当て、過去のファイルを再利用しない。受入試験は設定ファイル内の識別子一致を必須とし、欠落、破損、不正値、別の実行向けのファイルを拒否する。
