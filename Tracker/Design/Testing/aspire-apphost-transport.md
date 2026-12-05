# CM4 の転送・所有照合・再作成

## この文書の目的

資源間の転送、所有確認、宛先更新、再作成後の観測を説明します。

## 全体のどこか

転送・観測は資源の登録と起動後に始まり、準備判定や試験と並行します。図では起動後の主な進行を上から下へ示し、転送と資源状態の観測を並行する経路として描いています。

[試験環境の全体設計](aspire-simulation-test-environment.md)

![試験環境の全体の進行](aspire-apphost-flow-overview.dio.svg)

## 転送の流れ

下図は、資源起動後の入力転送・診断の大枠です。各主体間の呼び出しやポート、再作成時の条件は後段の詳細図と表で示します。

![転送と観測の処理順](aspire-apphost-transport-flow.dio.svg)

## 全体通信と詳細図の対応

全体通信図は、Windows・DCP 資源間の接続とプロトコルの位置を示します。下の各詳細節は、図に示す資源や通信経路の順序が必要な場合は、対応する詳細節を参照してください。

![AppHost の全体通信](aspire-apphost-communication.dio.svg)

| 配置図の経路 | 構成・条件 | 詳細 |
| --- | --- | --- |
| Crane と制御 UDP | CM4 選択時は Crane から CM4 経由で Simulator へ送る。 | [Crane の起動先を確定](#crane-起動時の宛先設定) |
| CM4 と Simulator の制御・応答 UDP | CM4 を選択した構成で使用する。 | [転送先の初期適用と再設定](#cm4-転送先設定)、[CM4 再作成後の初期適用](#cm4-再作成)、[マルチキャスト送信インターフェース](#cm4-udp-送信口) |
| ビジョンと追跡情報 | 比較構成では Duck・TIGERs・ER-Force が追跡し、DebugHost が入力と追跡結果を受信する。 | [準備判定と停止・回収](aspire-apphost-readiness.md) |
| 審判情報と操作 API | 明示設定で起動する RefereeDriver が審判 UDP を受信し、Game Controller の WebSocket API に接続する。 | [RefereeDriver の実行と内部診断](aspire-apphost-diagnostics.md#refereedriver-の実行と内部診断) |

[試験環境の配置案](aspire-simulation-test-environment.md#配置案)にある DCP 経路の、Crane 起動時宛先と CM4 の UDP 転送制御を説明する。標準 DCP の登録・準備判定、停止・回収は[準備判定と停止・回収](aspire-apphost-readiness.md)を参照。

## Crane 起動時の宛先設定

標準 DCP では AppHost が選択資源を宛先として Crane に渡す。起動時の補助処理がその資源名を解決し、元イメージを変更せず一時コピーの `crane.launch.xml` に反映する。明示設定を使う場合も、選択資源名だけを指定できる。

![Crane 起動時の宛先設定とアダプター経路](aspire-apphost-crane-target.dio.svg)

解決先が一意な安全 IPv4 なら一時起動設定に反映し、条件を満たさなければ起動を止めます。

| 図 | 処理と実装 |
| --- | --- |
| 1 | [`CraneTargetAddressSettings.FromConfiguration`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/CraneTargetAddressSettings.cs#L19-L75) は標準 DCP の既定宛先を選択資源名にする。明示値も選択資源名（`simulator` または `cm4-sim`）だけで、選択された計画方法と一致しなければ拒否する。`useComposeProfile` を使う登録経路ではこの設定を使わない。 |
| 2 | [`BaseSimulationResourceRegistration.Add`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L490-L513) は設定と選択資源を環境変数に渡し、補助実行物を読み取り専用で接続する。 |
| 3 | [`CraneLaunchOverlayProgram.Main`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/Program.cs#L17-L40) が起動設定と宛先ポートを確認し、先に資源名解決へ進む。 |
| 4–5 | [`ResolveTargetAddressAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/Program.cs#L80-L117) が選択資源名を解決し、一意な安全 IPv4 だけを返す。 |
| 6 | アダプター設定が有効な場合だけ [`CraneIbisPacketAdapter.Start`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/CraneIbisPacketAdapter.cs#L78-L88) を実行する。無効なら起動せず、解決済み資源への直接経路を使う。 |
| 7 | [`CreateOverlay`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/Program.cs#L49-L52) と [`PatchSimulatorTarget`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/Program.cs#L120-L153) が XML 項目を検査し一時コピーへ反映する。アダプター有効時の宛先は `127.0.0.1:12345`、無効時は解決した IPv4 と設定済みポート。 |
| 8 | [`StartRosLaunch`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/Program.cs#L231-L244) が一時の検索領域を `AMENT_PREFIX_PATH` の先頭にし、`ros2 launch` を開始する。 |
| 9 | アダプター無効時は ROS 2 が解決済み資源へ直接送信する（[`CraneLaunchOverlayProgram.Main`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/Program.cs#L49-L59)）。 |
| 10–11 | 試合構成で CM4 が選択されると [`BaseSimulationResourceRegistration.Add`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L511-L513) がアダプターを有効化する。ROS 2 は [`CraneIbisPacketAdapter`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/CraneIbisPacketAdapter.cs#L29-L91) の `loopback` UDP `12345` / `12350` に送り、[`ForwardCommandsAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/CraneIbisPacketAdapter.cs#L116-L135) と [`ForwardConfigurationAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.CraneLaunchOverlay/CraneIbisPacketAdapter.cs#L137-L153) が選択 CM4 の UDP `12345` / `12350` へ転送する。 |

標準 DCP の `Testing:Crane:TargetAddress` に任意 IP や `127.0.0.1` は指定できない。補助処理が解決する資源名は一意な安全 IPv4 でなければ起動を失敗させる。`useComposeProfile` が有効な登録経路は標準 DCP の一時検索先を使わない。

<a id="cm4-転送先設定"></a>

## 稼働中 CM4 の転送先を初期適用・再設定する

AppHost は所有確認済みの CM4 と Simulator に限って転送先を制御する。初回は前景サーバーの起動後に直接適用し、再作成時は旧転送先の無効化応答を確認してから資源を交換する。制御要求ごとの3秒期限と、再作成操作全体の45秒期限は別である。

### 制御要求と応答

現行の所有世代が確認できた CM4 へ、転送先の適用または無効化を要求します。

![CM4 転送制御の要求・応答](aspire-apphost-cm4-control.dio.svg)

応答と現行所有世代が一致した場合に制御結果を受理します。

| 図 | 処理と実装 |
| --- | --- |
| 1–3 | [`OwnedCm4TransportTargetController.ApplyCurrentTargetAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4TransportTargetController.cs#L163-L180) または [`InvalidateCurrentTargetAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4TransportTargetController.cs#L128-L160) が現在の所有情報を確認し、Docker CLI の標準入力付きコンテナ実行で CM4 完全 ID を対象に要求を送る。 |
| 4 | [`cm4_transport_run_control_cli`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/native/cm4-transport/transport_server_posix.c#L750-L753) は JSONL を受け、`/tmp/duck-cm4-transport/control.sock` を通じて要求・応答を中継する。 |
| 5–7 | [`cm4_transport_run_server`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/native/cm4-transport/transport_server_posix.c#L512-L550) が前景サーバーを実行し、[`handle_control_connection`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/native/cm4-transport/transport_server_posix.c#L401-L455) が `applyTarget` / `invalidateTarget` を処理する。条件を満たす要求だけ `applied` / `invalidated` を返す。 |
| 8–10 | 応答は同じ CLI・Docker 経路で AppHost に戻る。制御器は応答と現行所有世代を照合する。各制御呼出しの期限は [`OperationLimit`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4TransportTargetController.cs#L95-L116) の3秒。 |

### 遠隔転送先の無効化要求

既存の`applyTarget` 13項目JSONL契約は維持する。

新しい`invalidateTarget`要求も同じ13項目を使い、より大きい`configEpoch`と無効化を示す`targetAddress`を含める。

固定CM4内の前景サーバーは、`runId`、Docker実行環境、CM4とSimulatorの資源ID・完全な実体IDおよび世代、補助プログラム起動IDが現在の所有状態と一致する場合だけ処理する。

ホスト側の状態を消すだけでは、遠隔無効化成功とみなさない。

サーバーは要求された世代の転送先を先に無効化してから、旧UDP受信待ち行列を排出する。

排出に成功し、要求と現在の所有世代が引き続き一致した場合だけ`invalidated`応答を返す。

排出失敗、所有不一致、同じか古い世代、未知の要求では応答を成功扱いにせず、旧転送先へ戻さない。

適用・再無効化・停止で以前の排出完了記録を失効させる。

ホスト側は、要求に一致する応答と応答後のDocker実行環境・両資源の完全な実体ID・世代の再確認が揃った場合に限り、状態を`Invalidated`として記録する。

送信後の取消し、期限切れ、不正または遅れて届いた応答、最終確認での世代変更は結果を`Unknown`として扱い、旧宛先と適用済み状態を復元しない。`Invalidated` は旧宛先の無効化を確認した状態である。再設定操作ではこの確認を受けて、Simulator 単独の再作成、または CM4 を先に再作成してから Simulator を交換する経路へ進む。既存`applyTarget`の遅い応答も、新しい無効化操作の状態を再公開できない。

### 初回適用と CM4 再作成

新しい前景サーバーへの初回適用と、既存資源を交換する再作成の経路を示します。

![CM4 初回適用と再作成の順序](aspire-apphost-cm4-recreate.dio.svg)

再作成は旧宛先の無効化応答を確認して進み、新しい CM4 と Simulator の所有確認後に宛先を適用します。

| 図 | 処理と実装 |
| --- | --- |
| 1 | [`OwnedCm4TransportServerSessionManager.ReconcileAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L850-L980) が現所有 CM4 を確認し、`DockerCliCommandRunner.StartForegroundSession` で前景 `--server` を開始する。 |
| 2–3 | 同じ `ReconcileAsync` はセッション開始後、Simulator も現所有の場合に [`OwnedCm4TransportTargetController.ApplyCurrentTargetAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L948-L997) を直接呼ぶ。初回は `invalidateTarget` を挟まず `applyTarget` する。|
| 4a | 前景サーバーが `applied` 応答を制御器へ返す。 |
| 4b | 制御器が適用結果をセッション管理の `ReconcileAsync` へ返す。 |
| 5–7 | [`OwnedCm4SimulatorReconfigurationCoordinator.ExecuteCm4RestartAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4SimulatorReconfiguration.cs#L177-L238) が旧宛先の無効化応答を確認し、DCP の CM4 再作成を呼ぶ。 |
| 8a | 置換後の資源通知を受け、所有再検証後にセッション管理の [`ReconcileAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L850-L980) が新 CM4 の前景サーバーを開始する。 |
| 8b | [`DcpOwnedCm4SimulatorReconfigurationAdapter.WaitForCm4ReplacementAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4SimulatorReconfiguration.cs#L692-L712) は新 CM4 の前景サーバー開始を [`OwnedCm4TransportServerSessionManager.WaitForSessionStartedAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L756-L787) で待ち、所有を再照合してから 再設定処理に返す。 |
| 9–10 | 再設定処理は新 CM4 のセッション開始・所有確認後に DCP で Simulator を再作成し、新 Simulator の完全 ID・世代・所有を確認する（[`ExecuteCm4RestartAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4SimulatorReconfiguration.cs#L239-L261)）。 |
| 11–12 | 再設定処理が [`ApplyCurrentTargetAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4SimulatorReconfiguration.cs#L264-L269) を呼び、新しい CM4/Simulator 対の `applied` 応答と所有世代を照合する。 |
| 13 | `restartCraneCommand` が指定された場合だけ、現所有 Crane を再確認して再起動する（[`ExecuteCm4RestartAsync`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4SimulatorReconfiguration.cs#L271-L294)）。 |

再作成全体の45秒期限は [`DefaultOperationLimit`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/Testing/Duck.Testing.AppHost/OwnedCm4SimulatorReconfiguration.cs#L29-L35) で設定する。無効化応答や新世代の所有確認に失敗した場合は後続の再作成・適用へ進まず、旧転送先を復元しない。`applied` は前景サーバーが転送先を受理した確認であり、アプリケーションの準備完了を示さない。

### 選択CM4の再設定操作

標準構成でCM4を選択したときに限り、Simulatorへ `reconfigure-cm4-transport` 操作を登録する。

既存の現在資源・完全コンテナID・世代と所有確認、`OwnedCm4TransportTargetController`、`ResourceCommandService`、`ResourceNotificationService` を使い、遠隔の無効化応答を確認してからSimulatorを再起動する。

通知から新しいSimulatorの完全IDと世代を取得し、同じ実行環境で所有とネットワークを再確認してから新しい送信先を適用する。

取消し、結果不明、所有情報の変化、無効化未確認では再起動せず、旧送信先を復活させない。

標準構成で選択されたCM4の標準再起動命令は、対象Simulatorの開始前に資源単位の公開イベントで保護処理へ置き換える。

全資源の作成完了イベントを待たず、依存資源の準備待ち中も未保護で露出させない。

命令の表示・更新状態など公開情報を保ち、捕捉した元処理を既存の命令実行サービスへ再送せず一度だけ呼び出す。

既存の再設定処理で作った同じ45秒期限と、呼出時の引数・サービス・記録先を引き継ぎ、遠隔無効化の確認後に再起動し、新しい識別情報と所有を確認してから送信先を再適用する。

無効化応答不明、取消し、所有変更、補助処理の未配置では元処理を呼ばず、旧送信先を復元しない。

公開APIで保持できない追加引数や進行表示を持つ命令は置換に失敗する。

直接停止やほかの再作成命令はこの保護処理の対象外である。

標準DCPの実起動、補助処理の配置、実通信とUDP通信は未検証であり、この単体検証は実行時の成立を示さない。

審判管理資源の動的なホスト内HTTP公開はホスト向けであり、既存の審判情報受信プログラムが使う `ws://game-controller:8082/api/control` はコンテナ内名前解決経路として維持する。

標準構成の審判管理資源の準備確認は、登録済みの動的なホスト内公開先を解決し、接続前後に現在の所有資源と世代を再確認したうえで、既存の2秒期限内に制御APIへの接続を確認する。

命令やデータは送信しない。

この確認は制御APIへの接続だけを示し、審判UDPの受信・復号や全体受入を示さない。

### UDP データ経路

前景サーバーが宛先を適用済みの場合の双方向 UDP 経路を示します。

![CM4 前景サーバーの UDP 転送条件](aspire-apphost-cm4-udp.dio.svg)

送信元とロボット ID を方向ごとの条件で確認し、条件外のデータは破棄します。

| 図 | 処理と実装 |
| --- | --- |
| 1–2 | Simulator の UDP 応答は CM4 側の `50100–50110` で受信し、[`cm4_transport_route_simulator_feedback`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/native/cm4-transport/transport_core.c#L569-L580) が `target_valid`、送信元 IPv4 = 適用済み IPv4、ロボット ID `0–10` を確認して CM4 内プログラムの `127.0.0.1:50100+id` へ渡す。 |
| 3–4 | CM4 内プログラムは任意のローカル UDP 送信元ポートから前景サーバー受信先 `127.0.0.1:12346` へ送る。サーバーの [`cm4_transport_run_server`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/native/cm4-transport/transport_server_posix.c#L549-L553) は `127.0.0.1:12346` で受信し、[`cm4_transport_route_cm4_outbound`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/native/cm4-transport/transport_core.c#L583-L595) で送信元 IPv4 が `127.0.0.1` かを確認し、適用済み Simulator IPv4 の `12346` へ転送する。 |
| 5 | `target_valid` が無効なら両方向を破棄する。CM4側の許容送信元 IPv4 は `127.0.0.1` のみ。Simulator側は送信元 IPv4 が適用済み IPv4 と異なる場合、またはロボット ID が範囲外の場合も [`forward_datagram`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/native/cm4-transport/transport_server_posix.c#L457-L481) / [`cm4_transport_route_simulator_feedback`](https://github.com/ibis-ssl/Duck/blob/c6c3c886bdc16b98b5405c645c5ea7134101b6eb/native/cm4-transport/transport_core.c#L569-L580) で破棄する。 |

## DCP 経路の標準資源登録と準備確認

`Program.cs` が通常構成で選んだ `simulator`、Game Controller、Crane と、`planner` が選んだ場合の `cm4-sim` を標準 `ContainerResource` として登録する。DCP 比較構成でも共通資源は標準コンテナとして登録する。

標準資源には共通の実行IDと資源ごとの役割を付ける。

UDPをホストへ公開せず、既存のGame Controller操作用 TCP 通信は `127.0.0.1` の動的ポートに限定する。

既定の計画手法やCM4選択条件、各プログラムの起動引数は変えない。

`ResourceNotificationService` の実イベントと現在状態を同じ資源・資源キーで照合し、登録済み資源に限って完全なコンテナID候補と世代を記録する。古い資源キーの遅着通知は再採用しない。置換キーを先に観測した場合は、旧キーの終了が確認されるまでIDを曖昧として公開せず、旧キーの終了後に現在状態を再取得する。曖昧な状態では資源キーとコンテナIDを空にし、準備確認を未完了に保つ。

この通知はDCPから得たID候補であり、Docker実行環境、実行ID・役割ラベル、ネットワーク、またはアプリケーションの準備完了を照合した証明ではない。

初期起動時に資源名または不透明なキーで届く `Starting` 通知に完全な `container.id` がない場合、その最初のキーだけを未確定 仮登録 として扱う。完全IDを一度も観測していない間に実行時キーへ移ったときは仮登録を退役させ、実行時キーのIDを待つ。状態は元の通知内容から保持し、IDがない通知を `Unknown` へ置き換えない。

完全IDを一度でも観測した後の `Unknown` またはID欠落は仮登録への昇格に使わない。非終端の完全ID候補Aと別キー候補Bが同時に観測された場合は、Aの再通知だけで曖昧状態を解除せず、Aの終端通知と一意なBの現在状態を再取得してからBへ移る。退役したAの遅着通知は拒否する。複数の後継候補が残る場合もIDを公開しない。

## 通常構成の所有照合と準備状態の分離

通常構成では Simulator、Game Controller、Crane、Duck の4資源を照合する。CM4 を選択した場合は CM4 を加えた5資源を照合する。登録した `ContainerResource` の通知から現在の完全コンテナID候補を得る。

既存の `Testing:IdentityControl:DockerContext` と `Testing:IdentityControl:ExpectedEngineId` を使い、同じ接続先の `docker info` と、通知に対応する完全IDだけを指定したDockerの読み取り専用検査を行う。

実行状態と実行ID・役割・実行の所属を示す識別子・資源名ラベルを照合した後、同じ資源キーの最新通知、完全ID、世代を再確認してから検査結果を記録する。

設定不足、曖昧なキー、所有情報の不一致、期限切れ、取消、候補変更では結果を昇格せず、資源準備状態を未完了のままにする。

`HostConfig.NetworkMode` と `NetworkSettings.Networks` から得る値は観測結果として記録できるが、同じネットワーク名や有効なIPv4だけではDCP由来を証明しない。

原設計は独立したネットワーク識別ラベルや別IDを要求せず、標準DCP資源が同じ既定ブリッジへ所属することを求める。

標準 DCP 資源の所有照合は、標準 `AddContainer` 登録にネットワーク上書きがないことを前提に、DCP通知の現在の完全IDを同じDocker接続先で読み取り、各資源の実行状態・所有ラベル・単一の有効IPv4ネットワーク添付と `NetworkMode` の一致、および全登録対象の同じネットワーク所属を照合する。

反映前に現在の資源キー・完全ID・世代も再確認し、全条件が一致した場合だけ `NetworkVerified` と `OwnershipVerified` を成立させる。

未登録資源、ホスト・コンテナ共有など許可されない形、複数または不一致の添付、設定不足、取消、期限切れ、候補変更では成立させない。

これは標準登録と実際の所属確認を合わせた照合であり、別のネットワーク識別ラベルを追加条件にしない。

サービス準備状態は所有確認と分け、サービス別の確認が完了するまで準備完了にしない。

`Running` 通知だけから準備完了を推定しない。

標準DCP資源のネットワーク検査では、単一添付の完全な `NetworkID` があり、`NetworkMode` が `default`、その添付名、または同じ完全IDのいずれかである場合だけ照合する。従来のGame Controller再構成経路では従来どおり `NetworkMode` と唯一の添付名の一致を使い、`NetworkID` がない場合もこの条件で扱う。標準DCP用の追加許容形をこの旧経路へ広げない。

所有証明を再利用するときも、現在の通知が同じ資源キー、完全ID、実行状態、世代を示すことを再確認する。状態が同じ完全IDのまま `Running` から `Starting` に変わった場合も既存証明を失効させる。通知の取込みはDocker検査の完了待ちで止めず、単一の有界検査処理が検査後に最新キーと世代を照合する。停止時はその処理を取り消して完了を待ち、古い通知や検査結果で証明を復活させない。

## 通常構成の段階起動とSimulator準備確認

通常構成ではDuckにSimulatorの`WaitForStart`を設定し、Simulatorの資源が起動した後にDuckを起動する。Simulatorのサービス準備完了をDuckの起動条件にしない。比較構成の既存依存関係は維持する。これにより両サービスが互いの準備完了を待って起動できなくなる依存循環を避ける。

所有確認は登録済み全資源の起動を待たず、現在実行中で一意な完全IDを持つDCP候補から段階的に行う。未起動または起動中の候補は未準備のままとし、既存の実行環境・所有ラベル・状態・標準ネットワークの照合と現在キー・世代の再確認を省かない。後続資源は起動後に同じ所有確認を受ける。

Simulatorのサービス準備確認には、既存Duckの診断API `/health/vision` から取得する診断を使う。

応答の識別情報は、Duck自身の現在の受渡し識別情報と照合し、Simulatorの識別情報として扱わない。

現在のSimulatorとDuckについて、所有情報と世代が一致していることを確認する。

画像診断入力の受信結果では、受信側の世代値、正常な復号数、既存の5秒鮮度条件を確認する。

Simulatorの世代と受信識別情報ごとに記録した基準値と比べ、復号数が増えた場合に準備完了を記録する。

診断取得中に世代、受渡し識別情報、キー、完全IDのいずれかが変わった場合は、古い応答を採用しない。

Duckには既存の画像診断の正常性確認を保ち、重複するDCPの資源別サービス正常性確認を追加しない。診断不足、取得失敗、期限切れ、取消、所有失効はSimulatorの準備を未成立へ戻す。準備判定は資源の起動や所有確認とは別の条件である。

通常構成のDuck登録にも、`duck.aspire.stack`、`duck.aspire.resource`、`duck.aspire.run`の既存所有ラベルを付け、DCP通知から取得した現在の完全IDを使う所有確認へ接続する。所有確認だけではサービス準備完了にしない。

画像診断の鮮度判定では、診断に含まれる復号経過時間へ、HTTP要求開始から応答本文の読取と現在世代の再確認までの単調経過時間を加える。合計が既存の5秒窓を超えた応答は準備完了にしない。これは読取中に期限を超えた診断を拒否する実装契約であり、実配置や実通信の確認を意味しない。

## 通常構成Craneの準備確認

通常構成の標準 `ContainerResource` として登録したCraneの準備確認は、既存のROS診断引数生成と結果判定をDCPの正常性確認へ接続する。

現在の通知候補が曖昧でなく、`Running`、完全なコンテナID、既存の実行環境・所有ラベル・共通ネットワーク確認を満たす場合だけ、その完全IDを指定して診断する。

診断成功後にも資源キー、完全ID、世代、所有確認を再照合してから準備状態を記録する。

失敗、期限切れ、取消、未所有、または診断中の世代変更では準備状態を未完了に保ち、未所有資源へ診断コマンドを実行しない。

共有するDocker命令は一度に1件だけ実行し、待機時間も元の呼出し期限に含める。期限切れまたは取消し時は子プロセスを起動せず、終了未確認の子が残る間は次の命令を拒否する。Craneの診断応答後と準備完了を反映する直前・直後に、呼出し元の取消しと既存の12秒期限を再確認する。取消し時は準備状態を解除して取消しを伝え、期限切れ時は未準備で返す。

## CM4前景サーバーの所有と回収

標準CM4資源の既存通知経路で、現在の所有確認済み完全IDと世代に結び付いた前景サーバープロセスを一つだけ開始する。ホスト側Docker CLIの終了は既存の所有確認を再開する通知であり、遠隔サーバー停止の証明ではない。プロセスの解放と次世代の開始には、対象資源の停止通知と所有子プロセスの終了確認の両方を要する。停止通知がなく終了も確認できない場合はプロセスを未確認のまま保持し、別プロセスを重ねて開始しない。

前景サーバーの開始後、現在の所有確認済みCM4とSimulatorの組が確認でき、転送先制御器が初期状態の場合に限り、既存の適用要求を一度送る。確認応答は転送先設定の受理を示すだけで、CM4サービスの準備完了やアプリケーションによる受信・復号を証明しない。接続前に同一環境内の制御ソケットがまだ受け付けていない場合の再接続待ちは、既存の3秒期限内で送信前に限って行う。要求送信後は再送せず、結果不明は不明状態のままにする。

標準構成ではCraneのCM4依存を開始待ちとし、CM4のサービス準備完了待ちとは分ける。この開始順はCrane開始直後のUDP受信成功や通信安定性を保証しない。

終端通知は、通知が示す完全コンテナ実体IDが所有中の前景処理のIDと一致する場合に限り、その処理の停止確認として扱う。別IDまたはID不明の通知では所有状態を解放せず、後続処理を開始しない。通知と起動処理終了の同時通知は、容量1の再検証通知にまとめ、既に待機済みの通知の重複で監視処理を失敗させない。

## CM4補助実行物の供給と読み取り専用配置

Linux向けの既存静的ビルドで生成した`cm4-transport-control`を、AppHostの通常の実行資材配置先へ同じ内容で供給する。標準資源として登録したCM4に限り、この資材を`/opt/duck/cm4-transport-control`へ読み取り専用で接続し、資材がない場合はCM4の開始前に失敗させる。比較構成や固定イメージの内容は変更しない。

<a id="cm4-再作成"></a>

## CM4再作成後の初期適用

前景サーバーを再作成するとき、既存転送先制御器が前のCM4を`Applied`として保持していても、その記録を新CM4に流用しない。既存通知から前の完全コンテナIDに一致する停止を確認し、前景実行物の終了と破棄が完了した後に限り、現在所有中の新CM4の完全IDとより新しい世代を再確認して制御器を初期状態へ戻す。制御器の世代を更新するため、遅れて戻った旧操作の結果は新状態に反映されない。

新しい前景サーバーの開始後は、既存の適用要求を現在のCM4とSimulatorの所有組に対して一度だけ行う。

前景サーバーを開始できなかった場合は適用要求を行わず、失敗した開始候補の記録を維持する。

停止通知の完全ID不一致、実行物の終了・破棄未確認、所有候補の曖昧さ、現在世代の不一致では再初期化せず、適用結果を不明のまま保持する。

古いSimulator識別情報との一致を追加条件にせず、現在の両資源の所有と世代確認を用いる。

この処理は転送先の再適用であり、CM4の準備完了やアプリケーションの受信・復号を証明しない。

<a id="cm4-udp-送信口"></a>

## 標準CM4のマルチキャスト送信インターフェース

比較構成を含む標準 DCP 経路で CM4 を選択した場合、固定 CM4 イメージの `--multicast-if` 引数に `0.0.0.0` を指定する。固定実装はこの値をIPv4の `INADDR_ANY` として `IP_MULTICAST_IF` に渡すため、マルチキャスト用インターフェースの選択をOSに委ねる。引数を空にするとAppHostの資源仕様が拒否するので、引数名と値を保持する。

## 標準構成の初期接続先

標準構成では、CM4 の開始を Simulator のサービス準備完了まで待たず、Simulator は既存の開始待ちで CM4 の開始後に起動する。比較構成と既存の他の依存関係は変更しない。これにより、互いのサービス準備完了を待つ起動の循環を避ける。開始順の変更は、CM4 のサービス準備や受信・復号の確認を成立させるものではない。

Simulator の既存引数生成時に、現在の CM4 通知、完全なコンテナ ID、世代、所有確認を照合し、確認した現在の数値 IPv4 アドレスを `--ibis-feedback-addr` に渡す。確認が欠落、取消し、期限切れ、または照合不一致なら引数を生成せず、既定の宛先へ置き換えない。引数の受渡しは通信成立の証明とは別である。

CM4 の補助処理が先に始まり Simulator の所有確認がまだ得られない間は、既存の初期段階を保ち、未確認の宛先を適用しない。後から Simulator の現在の所有確認が得られた場合に限り、既存の処理で現在の組合せを適用する。同じ組合せへの重複適用を行わず、不明な結果を一般的に初期状態へ戻さない。所有確認だけでサービス準備完了とはしない。

## 標準 CM4 再起動時の安全な再設定

標準 CM4 資源の開始前に 再起動命令を保護する。

実行時は既存の45秒予算を一度だけ使い、旧 補助プログラム の無効化 確認応答 を確認してから、捕捉済みの CM4 再起動命令を一度実行する。

旧 CM4 の完全な実体 ID に一致する停止通知と、ホスト側 補助プログラム の終了・回収を確認し、新しい所有確認済み CM4 と 補助プログラム の開始を待ってから、無効化状態を保ったまま捕捉済み Simulator 再起動命令を一度実行する。

新しい Simulator の所有確認を終えた後に限り、新しい組合せへの適用 確認応答 を確認する。

命令を再送して保護処理へ戻ることはしない。

所有証明の再検証で世代番号が更新されても、実体が同じ Simulator（実行識別子、実行環境識別子、資源名、資源キー、完全なコンテナ ID）なら、古い証明を使わず現在の証明を取り直して続行できる。物理的な Simulator の入替え、所有不明、取消し、期限切れ、旧 CM4 の停止または 補助プログラム 回収を確認できない場合は処理を失敗として扱い、旧宛先を復元しない。

新 補助プログラム の開始失敗は開始成功とみなさない。同じ CM4 実体に対する開始失敗を待機処理へ返し、Simulator 再起動と宛先適用を行わない。固定 補助プログラム の初期宛先が空であることと、旧 補助プログラム から得た無効化 確認応答 は別の事実であり、新 補助プログラム の 確認応答 として扱わない。

所有確認の世代と補助プログラムの起動時に受け取った CM4 世代は別の情報として扱う。

制御要求には、現在生存している補助プログラムが起動時に受け取った世代を使う。

要求の前後では現在の CM4 と Simulator の所有確認を取り直し、実行識別子、実行環境識別子、資源名、資源キー、完全なコンテナ ID が同じ実体であることを確認する。

世代だけが再検証で進んだ場合は新しい所有確認を用いて続行できるが、完全な ID など実体を識別する値が変わった場合は拒否する。

補助プログラムの起動 ID と要求の応答は既存の共有要求入力例で照合し、固定実装と通信形式は変更しない。

開始通知を受けた時点で所有確認や補助プログラムの開始がまだ完了していない場合は、既存の開始成功・開始失敗通知と現在状態を同じ45秒予算内で再確認する。

通知の取りこぼしで待機を続けたり、開始失敗を成功扱いしたりしない。

処理を取消しまたは結果不明とした場合に一般的な初期状態へ戻して再試行せず、旧宛先も復元しない。

Crane の再設定、CM4 サービスの準備完了、アプリケーションによる受信・復号は、CM4 と Simulator の宛先再設定とは別の判定である。

## 待機した CM4 実体の再照合

CM4 交換待機が開始成功を待った候補と、所有確認の再検証後に得た現在の組合せは、CM4 の実体（実行識別子、実行環境識別子、資源名、資源キー、完全なコンテナ ID）で照合する。

世代番号だけが再検証で進んだ同じ実体は、新しく得た所有証明を使って続行する。

別の CM4 実体が現在の候補になった場合、または待機対象の開始成功を確認できない場合は置換結果を返さず、後続の Simulator 再起動や宛先適用へ進まない。

この照合を CM4 交換待機の両入口に適用する。

## Crane のCM4宛先追従

標準構成で利用者設定がない場合に限り、走行計画 `visibility_graph` は既存の読取専用起動設定を使って `cm4-sim` を選ぶ。利用者が宛先を明示した場合はその値を保ち、比較構成と従来構成の選択は変更しない。

標準CM4再起動処理では、CM4とSimulatorの現在の所有確認、および再起動後の新しい宛先への適用確認が成功した後、捕捉済みCrane再起動処理を同じ45秒予算内で一度実行する。いずれかの段階で失敗、取消し、期限超過、所有確認不能となった場合はCraneを再起動しない。

## Crane 再起動の現在通知照合

Crane の元の再起動処理を呼び出す直前に、登録済みの所有確認に加えて資源通知サービスの最新状態を照合する。資源名、通知キー、状態、完全なコンテナ ID が登録済みの所有情報と一致する場合だけ再起動を一度呼び出す。停止通知、通知キーまたは ID の不一致、所有情報の確認不能では呼び出さない。

既存の DCP 準備確認通知は `IHostedLifecycleService.StartingAsync` で、資源準備を待つサービスより前に開始する。追加の監視サービスは設けない。CM4 と Simulator の現在の所有確認が揃った後に、同じ実行内の初回宛先適用を一度行う。適用の確認応答は設定が受理されたことを示すものであり、CM4 サービスの準備完了や固定アプリケーションの受信・復号を示すものではない。

`docker inspect --format` のテンプレート出力には、Docker CLI が各結果の後に改行を加える。所有情報の読取では、末尾の空行だけを複数除去してから、6項目、完全なコンテナ ID、実行ラベル、役割名、ネットワーク名とアドレスを厳密に検査する。余分な項目や異なる所有情報を許容しない。

初回適用の記録番号は `Cm4InitialTargetApplyDiagnosticCode` の固定値を使う。

`Unknown=0`、`Applied=1`、`Rejected=2`、`OutcomeUnknown=3` とし、記録には番号と名前、段階、宛先、実行 ID、CM4 と Simulator の完全な ID と世代、結果、理由、時刻を含める。

これらは診断用であり、拒否や結果不明を成功として扱わず、別の自動再適用もしない。
