# 準備判定の条件と実装

[通知監視・準備確認・停止の全体図に戻る](aspire-apphost-readiness.md)

## 資源登録と通知監視

登録後、通知監視、CM4 の処理の完了通知、所有再検証は並行して動きます。通知監視と完了通知の要求は一つにまとめます。検証中にも次の要求を1件保持できます。

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 共通資源と起動依存を登録 | [`BaseSimulationResourceRegistration.Add`](../../../Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs) | 標準資源の場合は Duck が Simulator の開始を待つように構成する。 |
| 準備確認を登録 | [`DcpBaseResourceReadinessRegistration.Add`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 通知監視、所有照合、資源別の準備確認を登録する。 |
| 資源通知を監視 | [`DcpBaseResourceReadinessObserver.ExecuteAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 通知対象の役割と現行状態を取得できた場合だけ「資源通知を反映」を呼ぶ。「資源通知を反映」から戻った後、CM4 実行管理があれば `ObserveResourceEvent` を呼び、その後に「再検証要求」を呼ぶ。いずれかを取得できなければ次の通知へ進む。 |
| 資源通知を反映 | [`DcpBaseResourceReadinessEventConsumer.Observe`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) |「資源通知を監視」から呼ばれ、役割と現行状態に基づいて登録状態を更新し、呼出し元へ戻る。 |
| 再検証要求 | [`RequestVerification`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | `ExecuteAsync` 内の関数。「資源通知を反映」から戻った後に「資源通知を監視」が呼ぶ。CM4 実行完了時の `SessionCompleted` も独立して同じ関数を呼び、同時要求は容量1へまとめる。 |
| 再検証要求を待つ | [`DcpBaseResourceReadinessObserver.VerifyRequestedOwnershipAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 要求を受けたら、現行状態を取得する関数を渡して所有情報を再検証する。 |
| 所有情報を照合 | [`DcpBaseResourceOwnershipEventConsumer.VerifyCurrentAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceOwnershipEventConsumer.cs) | 再検証処理から呼ばれ、現在の所有情報を照合する。完了後、CM4 実行管理があれば `ReconcileAsync` を呼び、次の要求待ちに戻る。 |

### 審判だけを調べる場合の起動順

`GameControllerVisionOnly` で `Testing:IdentityControl:DesktopBridgeEnabled=true` の場合、Game Controller は Duck の開始だけを `WaitForStart` で待ちます。Duck の診断識別子が未確定な間は `/health/vision` が未準備となるため、健康状態を待つ依存にすると Game Controller と RefereeDriver の起動が止まります。RefereeDriver は Game Controller の開始後に起動し、Game Controller API の状態と審判情報を照合します。デスクトップブリッジを無効にする従来経路では、Game Controller の Duck 健康状態待ちを維持します。

## 準備判定の条件

Simulator の復号診断は、役割が `simulator` で `hostRuntimeProfile` が偽のときに登録します。Crane と Game Controller の確認処理は、それぞれの役割に対して登録します。

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 準備確認の呼び出しを振り分け | [`DcpBaseResourceReadinessHealthCheck.CheckHealthAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | `simulatorVisionProbe`、`craneReadinessProbe`、`gameControllerReadinessProbe` の順に登録の有無を確認し、最初に登録されている確認処理の結果をそのまま返す。失敗結果、取消、例外では次の方法へ移らない。3種類すべて未登録の場合だけ、取消を確認してから登録状態を取得する。 |
| Simulator の準備を判定 | [`DcpBaseSimulatorVisionReadinessProbe.CheckAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 現在の Simulator と Duck の所有情報を照合し、Duck の `/health/vision` に HTTP で問い合わせて新しい復号診断を検査する。取得後に現行世代・識別・稼働と診断の新しさを再照合し、すべて成立した場合だけ「復号進行を記録」を呼ぶ。 |
| 復号進行を記録 | [`DcpBaseResourceReadinessRegistry.ObserveSimulatorVision`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 同じ資源世代の復号数が増えたことを確認する。初回の観測だけでは準備完了にしない。 |
| Crane の準備を判定 | [`DcpBaseCraneReadinessProbe.CheckAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 現在の所有資源を照合し、`docker exec` で ROS 診断を実行して応答を判定する。 |
| Game Controller の準備を判定 | [`DcpBaseGameControllerReadinessProbe.CheckAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 現在の所有資源を照合し、Game Controller の WebSocket 制御 API が接続を受け付けるか確認する。 |
| 登録状態を取得 | [`DcpBaseResourceReadinessRegistry.Get`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 3種類すべて未登録であり、取消が成立していない場合だけ現在の登録状態を取得する。 |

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

固定定義による条件の根拠: [選択と登録状態](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs)、[Simulator](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs)、[復号数](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs)、[Crane](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs)、[Game Controller](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs)。

## 回収時の処理

![停止通知の照合と CM4 の回収条件](aspire-apphost-shutdown.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| CM4 の停止通知を照合 | [`OwnedCm4TransportServerSessionManager.ObserveResourceEvent`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 現行の終端通知と対象の資源 ID・完全なコンテナ ID が一致するときだけ、対象前景実行の停止確認を記録する。 |
| 通知監視を停止 | [`DcpBaseResourceReadinessObserver.StopAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 監視の停止後、CM4 前景実行管理がある場合だけ回収処理を呼び出す。 |
| 停止確認済み前景実行を回収 | [`OwnedCm4TransportServerSessionManager.ReapConfirmedStoppedSessionAsync`](../../../Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs) | 前景実行の存在（`session is not null`）、同じ資源の停止確認（`sessionResourceStopped`）、終了処理の正常完了（`session.Completion.IsCompletedSuccessfully`）の3条件がすべて成立した場合だけ対象前景実行を回収する。いずれかが不成立なら回収せず戻る。終了値が0であることは条件に含まれない。 |
| 終了済み実行を解放 | [`DockerCliForegroundSession.DisposeAsync`](../../../Testing/Duck.Testing.AppHost/ContainerIdentityExecHandoff.cs) | ホスト側の実行の終了を確認し、出力の処理完了後にプロセスの保持情報を解放する。 |

- 排他を待つ間に取消があれば、`reconcileGate.WaitAsync` が中断します。排他を取得していないため、回収も解除も行いません。
- 排他を取得した後は、条件不成立や例外があっても `finally` で解除します。
- `DisposeAsync` が例外を返した場合は管理情報を残し、呼び出し元へ例外を伝えます。正常終了時も `ReferenceEquals(session, completedSession)` が真の場合だけ管理情報を解除します。
