# AppHost の診断記録を読む

## この文書の目的

一回の試行について、どの段階で止まったかを同じ `run-id` のログ・資源通知・診断結果から切り分けます。全体の配置は[試験環境の設計](aspire-simulation-test-environment.md)、資源とモードは[起動資源](aspire-apphost-resources.md)、準備判定は[準備確認設計](aspire-apphost-readiness.md)を参照してください。

![試験環境の全体の進行](aspire-apphost-flow-overview.dio.svg)

## 読む順番

| 順 | 見る記録 | 分かること |
| --- | --- | --- |
| 1. 起動先 | 起動ツール／AppHost のモード、Docker CLI・context・Engine ID | 資源登録前に止まったか、意図した Docker 環境を選んだか |
| 2. 資源所有 | `run-id`、資源 ID・役割、DCP 通知、完全コンテナ ID、所有ラベル | 通知された資源がこの試行の所有物か |
| 3. 通信・準備 | RuntimeHost、DebugHost、RefereeDriver の診断と準備確認 | 起動後に入力・復号・API 応答が進んだか |
| 4. 結果・回収 | 結果 JSON、AppHost と起動ツールの終了値、ログ回収記録 | 試験の判定と終了処理が完了したか |

資源通知は状態変化の記録であり、所有確認やサービス準備の成立を単独では示しません。成功ログの欠落だけで失敗とせず、明示された理由と同じ `run-id` の DCP 資源通知を照合します。

## 起動先と Docker 接続先

AppHost は分岐前に Docker CLI を選びます。明示した `DockerExecutable` を優先し、未指定なら Windows の Docker Desktop CLI（存在する場合）、それ以外は `PATH` 上の `docker` を使います。CLI のディレクトリ指定は AppHost プロセスの `PATH` にだけ反映します。

| モード／条件 | Docker への照会 | 接続先の決め方・理由 |
| --- | --- | --- |
| `base` / `comparison` / `match` | 常に照会 | 標準 DCP 資源の所有識別に使う。 |
| `RuntimeHostOnly` / `VisionSimulationOnly` | `DesktopBridgeEnabled=true` の時だけ | ブリッジが Docker 所有情報を使う場合に限る。 |
| `GameControllerVisionOnly` | `DesktopBridgeEnabled=true` の時だけ | 明示した識別ブリッジの所有照合に使う。 |
| 上記の診断モードでブリッジ無効 | 照会しない | Docker CLI の選択は行うが、所有ブリッジがないため `context show` / `info` を呼ばない。 |
| 所有再構成 | `GameControllerVisionOnly` とブリッジが必須 | 組合せが不足・不正なら照会前に起動を拒否する。 |

接続先は明示した `DockerContext`、または選択済み CLI の `docker context show` で解決します。`docker --context <context> info --format '{{.ID}}'` から得た Engine ID は、`ExpectedEngineId` があれば完全一致を確認します。CLI の失敗、15秒超過、空または複数行の値、1024文字を超える出力、ID 不一致は資源作成前に停止します。これらは意図しない Docker 接続先を避けるための照合で、DCP 内部のアドレスを保証するものではありません。

実装根拠: [モード分岐と照会](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L203-L224)、[接続先と Engine ID の解決](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/DockerIdentitySettingsResolver.cs#L82-L115)。

## 資源通知・通信・準備の切り分け

| 症状 | 最初に照合する証拠 | 読み方 |
| --- | --- | --- |
| 登録資源が見つからない | AppHost の登録ログ、同じ `run-id` の DCP 通知 | 資源作成前の失敗か、登録後の起動失敗かを分ける。 |
| 資源 ID が変わる／曖昧 | 資源 ID・役割・完全コンテナ ID・所有ラベル・世代 | 古い通知や他実行の資源なら、後段の成功診断として扱わない。 |
| ビジョン入力が進まない | `duck` / `duck-host-runtime` の `/health/vision` と受信・復号記録 | 資源の Running と、新しいビジョン受信・復号を分ける。 |
| 比較結果がない | DebugHost の入力件数、各追跡器の出力、比較診断 | 入力不足、追跡出力不足、比較処理を別々に見る。 |
| 試合開始／終了が成立しない | RefereeDriver の UDP、Game Controller API、試合結果 JSON | 審判 UDP の観測だけを API 指令 ACK や試合完走とみなさない。 |
| 終了後にログが欠ける | AppHost／起動ツール終了値、回収完了、子プロセス終了値 | 終了、証拠回収、子プロセス停止を別々に確認する。 |

Aspire の準備確認は DCP 通知とは独立しています。標準経路では Simulator は Duck の新しいビジョン復号、Crane は所有済みコンテナへの ROS 診断、Game Controller は WebSocket API 応答を確認します。失敗・取消・識別変更時に別の確認方式へフォールバックしません。期限や状態条件は[準備確認設計](aspire-apphost-readiness.md)にまとめています。

## 接続先を選ぶ理由

| 通信 | 接続先 | 確認点 |
| --- | --- | --- |
| コンテナ間 UDP | DCP ネットワーク内の資源名または実装で検証済みの端点 | 別コンテナの `127.0.0.1` は共有されない。再作成後は端点を取り直し、古い接続先を無効化する。固定外部イメージの名前解決条件は[転送の実装詳細](aspire-apphost-transport-details.md#標準構成の初期接続先)の受入事項。 |
| Game Controller API | 通常 `ws://game-controller:8082/api/control` | 同じ DCP ネットワーク上のサービス名を使う。所有再構成時のみ、検証済み IPv4 から作った接続先を使う。 |
| Windows の画面 | Dashboard が示す `game-controller` / `debug-host` URL | 動的ポートを使用し、ホスト側は `127.0.0.1` に限定する。コンテナ内部ポートと Windows のポートを混同しない。 |
| 準備確認 API | 対象コンテナ内の役割別 TCP ポート | 診断値は `run-id`・資源 ID・完全コンテナ ID に結び付ける。ポート一覧は[資源設計](aspire-apphost-resources.md#dcp-経路の対象資源)を参照。 |

## Game Controller と審判情報だけを診断する

Game Controller の API 応答と RefereeDriver の審判 UDP 観測を照合できます。

AppHost の起動時に `Testing:GameControllerVisionOnly=true` を指定します。Simulator、Duck、Game Controller、RefereeDriver が起動します。Game Controller の内部 HTTP 8082 は Windows のループバックに動的ポートで公開されます。

RefereeDriver は既定で観測専用です。審判 UDP は Windows に公開されず、観測結果だけでは制御指令の成立や試合完走を確認できません。

## DebugHost で追跡出力を比較する

画面で Duck、TIGERs、ER-Force の出力を比較し、入力を記録できます。結果が出ないときは `/health/vision`、各追跡器の受信、`/health/comparison` の順に確認します。

AppHost で `Testing:Mode=comparison` を指定し、Dashboard の `debug-host` の URL を開きます。

比較用の `Tracker.DebugHost` は自身の追跡計算と UDP 送信を無効にします。比較結果から試合進行や実機受入は判定できません。

## 所有再構成の診断

`OwnedReconfiguration` は明示設定かつ `GameControllerVisionOnly=true` と Desktop Bridge がそろう場合だけ動きます。状態は `Initial → Reconfiguring → Active` または `Suspended` です。

1. Docker Engine ID、Game Controller と RefereeDriver の DCP 資源、完全コンテナ ID、実行 ID／役割ラベルを照合します。不一致や完全 ID 欠落時は命令を出しません。
2. RefereeDriver を停止し、Game Controller を DCP で再作成します。新しい `Running` 通知と完全 ID を得てから、同じ Engine ID と所有ラベルを読み取り専用 `inspect` で確認します。
3. 同じ DCP ネットワーク上の一意な IPv4 を検証できた時だけ `ws://<IPv4>:8082/api/control` を有効にし、RefereeDriver を再作成します。

失敗・取消・期限切れ・遅れて到着した Running 通知では接続先を無効化し、名前や古い IP にフォールバックしません。Docker の直接 Stop/Delete は行いません。命令成功は Game Controller API の応答や実通信の受入証拠ではありません。

## 試験結果とログ回収

Windows `--play-match` の起動・通信・キックオフ・時計・終了の根拠は `artifacts/duck-simulation/<run-id>/windows-match-result.json` と同じ run のログを照合します。起動成功だけでは完走を意味しません。15秒のキックオフ準備、送信後5秒の UDP/API 照合、RUNNING確認10秒、RUNNINGからPOST_GAMEまで最大5分の期限と、PK戦非対応などの制限は[Windows試合設計](../../../Testing/duck-development-udp-design.md#実機記録と受入状況)を参照してください。

DCP `match` の結果 JSON はコンテナ内 `/match-results/match-result.json` に保存されます。終端遷移の `MATCH_TRANSITION` 行が回収成果物にない場合、成功とは扱いません。通常起動では所有資源を回収し、`--persistent` の保持と明示停止は別手順です。


## 設定例と記録の保存先

| 利用場面 | 設定・実例 | 記録の見方 |
| --- | --- | --- |
| RefereeDriver の審判 UDP と API を照合する | `RefereeDriver:Enabled=true`、`Testing:ContainerMode=true`、`RefereeDriver:GameControllerUri=ws://game-controller:8082/api/control`、`Testing:Diagnostics:RunId` と資源識別情報。`RefereeDriver:AutoDriveToActive=true` は制御を明示選択する場合だけ指定する。 | [ホストの構成検査](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/RefereeDriverApplication.cs#L20-L75) は API の `/api/control`、`ws` / `wss` とコンテナ内の自己・loopback 宛先を検査する。審判受信と API 観測は別々の証拠。 |
| DebugHost の比較結果を調べる | `Testing:Mode=comparison` の `debug-host` は vision `224.5.23.2:10020`、tracker `224.5.23.2:11010` を受信し、自身の追跡・UDP送信を無効にする。 | 入力、各追跡器の出力、比較診断を順に見る。[比較デバッグ設計](tracker-comparison-debug-design.md) が表示と受入の詳細。 |
| 保存済み記録だけを再生する | `Testing:DebugHost:ReplayOnly=true` と既存の絶対パス `Testing:DebugHost:ReplayDirectoryPath` を指定する。 | replay 入力は `/data/replay` へ読み取り専用で接続されます。再生専用モードは通常の AppHost モードと併用しません。[DebugHost UI・再生の詳細](../DebugHost/debug-host-cli-ui-detail-design.md)を参照。 |
| DebugHost の入力パケット記録を探す | 通常は `%LOCALAPPDATA%\Duck\Aspire\<run-id>\captures` を `/data/captures` に割り当てます。 | 同じ run ID の保存先を通常起動で再利用せず、reparse point を拒否します。[保存先の生成・検査](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/DebugHostCaptureMountSettings.cs#L34-L112) を参照。 |
| Windows `--play-match` の証拠を読む | `artifacts/duck-simulation/<run-id>/windows-match-result.json` | 起動・通信・キックオフ・時計・終了を分けて読みます。5分の試合上限や15秒の準備期限は[試合設計](../../../Testing/duck-development-udp-design.md#実機記録と受入状況)にあります。 |
