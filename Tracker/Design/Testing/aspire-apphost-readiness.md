# 準備判定と停止・回収

## この文書の目的

通信準備の判定、起動待ち、失敗後の停止と資源回収の順序・条件を説明します。

AppHost は論理資源を登録し、DCP はそのコンテナを管理します。DCP の資源通知は起動・停止などの状態変化を伝えるもので、通信やサービスの準備完了そのものではありません。

たとえば `Testing:Mode=comparison` で起動したら、Aspire Dashboard で Simulator の準備状態を確認します。Duck が同じ実行のビジョンを受信し、復号件数が増えると準備完了になります。

## 全体のどこか

資源の起動依存、サービス別の準備確認、試験終了と回収が全体のどこに位置するかを示します。

[試験環境の全体設計](aspire-simulation-test-environment.md)

![試験環境の全体の進行](aspire-apphost-flow-overview.dio.svg)

DCP は資源状態を AppHost に通知し、Aspire の `ResourceHealthCheckService` は別に登録済み HealthCheck を呼び出します。通知から所有再検証までを次の図に、HealthCheck の呼び出しと共有状態を後段の図に示します。

![資源通知から所有再検証まで](aspire-apphost-readiness.dio.svg)

`GameControllerVisionOnly` で `Testing:IdentityControl:DesktopBridgeEnabled=true` の場合、Game Controller は Duck の開始だけを `WaitForStart` で待ちます。Duck の診断識別子が未確定な間は `/health/vision` が未準備となるため、健康状態を待つ依存にすると Game Controller と RefereeDriver の起動が止まります。RefereeDriver は Game Controller の開始後に起動し、Game Controller API の状態と審判情報を照合します。デスクトップブリッジを無効にする従来経路では、Game Controller の Duck 健康状態待ちを維持します。

HealthCheck の方法は資源ごとに異なります。Simulator は `/health/vision` の HTTP 応答、Crane は Docker exec で実行する ROS 診断、Game Controller は WebSocket API を確認します。DCP の通知そのものがこれらの HealthCheck を実行するわけではありません。旧ホスト起動管理のマルチキャスト監視は使わず、診断の期限切れ、復号失敗、対象 ID の変更では準備未完了とします。

ここで説明する準備判定は設計上の処理です。実機での受入は、対象の実行記録で確認します。

図の資源登録は配置図の AppHost と DCP に対応します。通知監視と準備確認は所有情報を共有し、別々に呼び出されます。準備確認は一回の呼び出しで、対象に登録された処理を一つ選びます。

Simulator の復号診断は、役割が `simulator` で `hostRuntimeProfile` が偽のときに登録します。Crane と Game Controller の確認処理は、それぞれの役割に対して登録します。

### 通知監視と所有再検証

登録後、通知監視、CM4 セッションの完了通知、所有再検証は並行して動きます。通知監視と完了通知の要求は容量 1 のシグナルに合流します。検証中にも次の要求を1件保持できます。

### 独立した準備確認

`HealthCheck` は再検証ループの後続呼び出しではありません。Aspire `ResourceHealthCheckService` が独立して呼び出し、共有する現行状態を使って資源ごとの準備を判定します。準備確認の選択順と結果は次の表を参照してください。

![AppHost の ResourceHealthCheckService が独立に呼ぶ準備確認と共有状態](aspire-apphost-health-check.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 共通資源と起動依存を登録 | [`BaseSimulationResourceRegistration.Add`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L132) | 標準資源の場合は Duck が Simulator の開始を待つように構成する。 |
| 準備確認を登録 | [`DcpBaseResourceReadinessRegistration.Add`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1271) | 通知監視、所有照合、資源別の準備確認を登録する。 |
| 資源通知を監視 | [`DcpBaseResourceReadinessObserver.ExecuteAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1189) | 通知対象の役割と現行状態を取得できた場合だけ「資源通知を反映」を呼ぶ。「資源通知を反映」から戻った後、CM4 セッション管理があれば `ObserveResourceEvent` を呼び、その後に「再検証要求」を呼ぶ。いずれかを取得できなければ次の通知へ進む。 |
| 資源通知を反映 | [`DcpBaseResourceReadinessEventConsumer.Observe`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L632) |「資源通知を監視」から呼ばれ、役割と現行状態に基づいて登録状態を更新し、呼出し元へ戻る。 |
| 再検証要求 | [`RequestVerification`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1194) | `ExecuteAsync` 内のローカル関数。「資源通知を反映」から戻った後に「資源通知を監視」が呼ぶ。CM4 セッション完了時の `SessionCompleted` も独立して同じ関数を呼び、同時要求は容量1へまとめる。 |
| 再検証要求を待つ | [`DcpBaseResourceReadinessObserver.VerifyRequestedOwnershipAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1246) | 要求を受けたら、現行状態を取得する関数を渡して所有情報を再検証する。 |
| 所有情報を照合 | [`DcpBaseResourceOwnershipEventConsumer.VerifyCurrentAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceOwnershipEventConsumer.cs#L38) | 再検証処理から呼ばれ、現在の所有情報を照合する。完了後、CM4 セッション管理があれば `ReconcileAsync` を呼び、次の要求待ちに戻る。 |
| 準備確認の呼び出しを振り分け | [`DcpBaseResourceReadinessHealthCheck.CheckHealthAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1675) | `simulatorVisionProbe`、`craneReadinessProbe`、`gameControllerReadinessProbe` の順に登録の有無を確認し、最初に登録されている確認処理の結果をそのまま返す。失敗結果、取消、例外では次の方法へ移らない。3種類すべて未登録の場合だけ、取消を確認してから登録状態を取得する。 |
| Simulator の準備を判定 | [`DcpBaseSimulatorVisionReadinessProbe.CheckAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1892) | 現在の Simulator と Duck の所有情報を照合し、Duck の `/health/vision` に HTTP で問い合わせて新しい復号診断を検査する。取得後に現行世代・識別・稼働と診断の新しさを再照合し、すべて成立した場合だけ「復号進行を記録」を呼ぶ。 |
| 復号進行を記録 | [`DcpBaseResourceReadinessRegistry.ObserveSimulatorVision`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L552) | 同じ資源世代の復号数が増えたことを確認する。初回の観測だけでは準備完了にしない。 |
| Crane の準備を判定 | [`DcpBaseCraneReadinessProbe.CheckAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1447) | 現在の所有資源を照合し、Docker exec で ROS 診断を実行して応答を判定する。 |
| Game Controller の準備を判定 | [`DcpBaseGameControllerReadinessProbe.CheckAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1713) | 現在の所有資源を照合し、Game Controller の WebSocket 制御 API が接続を受け付けるか確認する。 |
| 登録状態を取得 | [`DcpBaseResourceReadinessRegistry.Get`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L344) | 3種類すべて未登録であり、取消が成立していない場合だけ現在の登録状態を取得する。 |

準備判定の結果は資源ごとに異なる条件で決まる。開始済みの状態だけを準備完了と扱わない。

| 選択肢 | 条件 | 判定結果 |
| --- | --- | --- |
| Simulator の準備を判定 | Simulator と Duck が現行の所有済み稼働資源であり、Duck の識別引き渡しが実行 ID・資源 ID・完全なコンテナ ID に一致する。成立しない場合。 | `Unhealthy`。復号進行の記録へ進まない。 |
| Simulator の準備を判定 | Duck の `/health/vision` を2秒の期限と16384バイトの応答上限で取得する。HTTP 200、準備状態、識別一致、入力 `vision`、正の受信世代と復号数、復号成功、新しさ5秒以内をすべて確認する。応答取得・復号・条件のいずれかが失敗する場合。 | `Unhealthy`。復号進行の記録へ進まない。 |
| Simulator の準備を判定 | 取得後に両資源の識別・世代・所有・稼働状態と引き渡しを再照合し、応答取得の経過時間を加えた新しさが期限内であることを確認する。不一致や期限切れの場合。 | `Unhealthy`。復号進行の記録へ進まない。 |
| 復号進行を記録 | 有効な診断を渡すが、登録資源の現行世代、所有・稼働状態、受信世代、復号数の条件を満たさない。 | `Unhealthy`。 |
| 復号進行を記録 | 初回、資源世代・受信識別・受信世代が変化した場合。 | 現在の復号数を基準値として記録し、`Unhealthy`。 |
| 復号進行を記録 | 同じ識別・世代で復号数が基準値より増加した場合。 | 基準値を更新し、`Healthy`。 |
| 復号進行を記録 | 同じ識別・世代で復号数が基準値より減少した場合。 | `Unhealthy`。基準値は変更しない。 |
| 復号進行を記録 | 同じ識別・世代で復号数が基準値と等しい場合。 | 既存の `IsReady` が真なら `Healthy`、偽なら `Unhealthy`。 |
| Simulator の準備を判定 | 呼び出し元からの取消を検知した場合。 | 準備状態を無効として取消を伝え、中断する。内部の期限切れは `Unhealthy`。 |
| Crane の準備を判定 | 現行の所有済み稼働資源と Docker 接続先を確認し、対象の完全な ID に対する ROS 診断で調整役と期待するチームを確認する。12秒の期限内に同じ識別・世代・所有状態を再照合し、準備状態を登録できた場合。 | `Healthy`。 |
| Crane の準備を判定 | 所有不成立、接続先未指定、ROS 診断不成立、識別・世代の変化、状態登録失敗、期限切れ、診断取得の例外。 | `Unhealthy`。 |
| Crane の準備を判定 | 呼び出し元からの取消を検知した場合。 | 取消を記録して中断する。 |
| Game Controller の準備を判定 | 現行の所有済み稼働資源の制御 API への WebSocket 接続を2秒以内で確認する。接続前後および結果を返す前に識別・所有状態を照合し、準備状態を登録できた場合。 | `Healthy`。 |
| Game Controller の準備を判定 | 所有不成立、接続不成立、識別・所有の変化、状態登録失敗、期限切れ、接続先取得や接続の例外。 | `Unhealthy`。 |
| Game Controller の準備を判定 | 呼び出し元からの取消を検知した場合。 | 準備状態を無効として取消を伝え、中断する。 |
| 登録状態を取得 | 資源別の確認方法が未登録であり、登録状態の `IsReady` が真の場合。 | `Healthy`。 |
| 登録状態を取得 | 登録状態がない、または `IsReady` が偽の場合。 | `Unhealthy`。 |
| 登録状態を取得 | 状態取得前に呼び出し元からの取消を検知した場合。 | 中断する。 |

固定定義による条件の根拠: [選択と登録状態](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1675-L1700)、[Simulator](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1892-L1993)、[復号数](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L552-L601)、[Crane](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1447-L1587)、[Game Controller](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1713-L1827)。

## 停止と回収

次の図は標準 DCP 資源の停止境界と、AppHost が管理する CM4 前景実行の終了処理を示す。

DCP 内部の停止・削除は外部機構であり、Duck が実装した関数としては扱わない。

停止結果と証跡を返し、別所有者と Windows 保存記録を保護することは設計上の契約である。

停止通知の監視とホストの停止時処理は独立して呼び出されるため、通知の到着順や回収成功は保証しない。

図中の DCP / Docker Engine は配置図の同名の資源管理機構、`DcpBaseResourceReadinessObserver.ExecuteAsync` は準備判定図の通知監視に対応する。

![標準 DCP 資源の停止と回収](aspire-apphost-shutdown.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| CM4 の停止通知を照合 | [`OwnedCm4TransportServerSessionManager.ObserveResourceEvent`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L813) | 現行の終端通知と対象の資源 ID・完全なコンテナ ID が一致するときだけ、対象前景実行の停止確認を記録する。 |
| 通知監視を停止 | [`DcpBaseResourceReadinessObserver.StopAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1180) | 監視の停止後、CM4 前景実行管理がある場合だけ回収処理を呼び出す。 |
| 停止確認済み前景実行を回収 | [`OwnedCm4TransportServerSessionManager.ReapConfirmedStoppedSessionAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1040) | 前景実行の存在（`session is not null`）、同じ資源の停止確認（`sessionResourceStopped`）、終了処理の正常完了（`session.Completion.IsCompletedSuccessfully`）の3条件がすべて成立した場合だけ対象前景実行を回収する。いずれかが不成立なら回収せず戻る。終了値が0であることは条件に含まれない。 |
| 終了済み実行を解放 | [`DockerCliForegroundSession.DisposeAsync`](https://github.com/ibis-ssl/Duck/blob/f71a597f7aa7ed95dc97415bb76a6a5f182b8174/Testing/Duck.Testing.AppHost/ContainerIdentityExecHandoff.cs#L545) | ホスト側の実行の終了を確認し、出力の処理完了後にプロセスの保持情報を解放する。 |

回収の排他待ち中に取消が成立した場合、`reconcileGate.WaitAsync` が中断され、回収処理を開始せず取消を伝える。

この場合は排他を取得していないため解除しない。

`DisposeAsync` が例外で終了した場合、管理情報を解除する処理へ進まず、例外を呼び出し元へ伝える。

正常終了後も `ReferenceEquals(session, completedSession)` が成立する場合だけ管理情報を解除する。

取得済みの排他は、条件不成立、例外、正常終了のいずれの場合も `finally` で解除する。
