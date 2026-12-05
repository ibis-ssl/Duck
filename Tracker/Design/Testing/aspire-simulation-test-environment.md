# Aspire シミュレーション試験環境

## 目的と対象範囲

Duck の視覚入力、三つの追跡結果の比較、TIGERs 対 Crane の試合を、選択した構成で検証する。DCP 経路では Windows の AppHost が試験資源を定義し、Aspire 13.5.4 の DCP が利用者の Docker Desktop で作成から停止・削除までを管理する。

## 配置案

この図は DCP 経路の配置を示す。破線は未実装の管理・起動経路を表す。各資源内の UDP 準備確認機能もブリッジ内で動く。別所有者のコンテナはネットワークに加えない。

![AppHost の配置と資源の責務](aspire-apphost-placement.dio.svg)

Windows には AppHost、DCP、ブラウザーを置く。DCP は専用ブリッジを作り、標準の `AddContainer` で登録した資源を管理する。DCP 経路の UDP 参加者は同じ DCP 管理ブリッジ内に置き、画面と制御には Dashboard の動的 TCP 接続先を使う。

## 起動と利用の流れ

1. DCP 経路では `Testing:Mode` で構成を一つ選ぶ。省略時は `base`。Docker の接続先と実行環境の識別子 を確定し、所有を確認できる資源だけを扱う。
2. Simulator を開始し、Duck が受信を始める。準備確認はサービス自身の診断で判定する。
3. 比較時は Dashboard から DebugHost を開き、同じ時間窓の三つの追跡結果を比較する。対戦時は Game Controller API と新しい審判情報を照合して試合を進める。
4. 記録を終了して保存を確認し、当該実行の資源を停止・回収する。

| 起動経路 | Duck の配置と通信 |
| --- | --- |
| DCP `base` | `duck` コンテナが視覚検出を受信し、追跡情報を11010へ送信する。 |
| DCP `comparison` | Duck・TIGERs・ER-Force が11010へ送信し、DebugHost が三者を比較する。 |
| DCP `match` | `duck` コンテナは11010の受信側。Sumatra が送信し、Duck の追跡情報送信は無効。Crane の指令は CM4 を経由する。 |
| Windows の起動ツールの既定（引数なし・`--play-match`） | `base`。ホストの RuntimeHost と Docker Compose の周辺資源を開発用 UDP 転送で結ぶ。視覚検出は Docker → Windows、追跡情報は Windows → Docker。 |
| 補助なし Docker Compose（`--helper-free-compose`） | `base`。コンテナの Duck が Docker Compose ネットワークに参加する。Windows を経由する UDP 転送は使わない。 |

[構成別の資源](aspire-apphost-resources.md)・[Windows 開発用 UDP 転送図](../../../Testing/duck-development-udp-design.md)

## 動作・通信・制限

以下の通信表と図は DCP 経路を対象とする。UDP はブリッジ内で完結させる。コンテナ IP を固定せず、資源名から接続先を解決する。マルチキャストの宛先とポートは維持し、各受信側はコンテナ内の IPv4 インターフェースで参加する。Windows の NIC を `InterfaceAddress` に渡さない。送信側のインターフェース、同時受信、再参加の挙動は実機受入で確認する。

| 用途 | 送受信と接続先 |
| --- | --- |
| 視覚検出 | simulator → Duck / DebugHost / TIGERs / ER-Force / Game Controller。 `224.5.23.2:10020/UDP`。選択資源が同じ新しい入力を受ける。 |
| 審判情報 | Game Controller のみ → 比較追跡器、Crane、RefereeDriver、および必要な準備確認機能。 `224.5.23.1:11003/UDP`。各受信機能の実装は確認対象とする。 |
| 追跡情報 | 比較時は Duck / TIGERs / ER-Force → DebugHost と Game Controller 等の必要受信側。 `224.5.23.2:11010/UDP`。対戦時は Sumatra → Duck・AutoRef 等。比較時の三者は公式形式と独立した送信元識別を保持する。 |
| シミュレーション／チーム制御 | `10300/UDP`、`10301/UDP`、`10302/UDP`。構成で使う送信者・受信者を外部契約確認で確定する。 |
| Crane 経路 | `12345/UDP`、`12346/UDP`。報告された `12350/UDP` の使用有無も確認する。 |
| ロボット応答 | simulator の `50100 + robot-id/UDP` と、`224.5.20.(100 + robot-id):50100 + robot-id/UDP` の使用経路を確認する。 |
| 内部 Game Controller 制御 | RefereeDriver 等のコンテナ内利用者 → `ws://game-controller:8082/api/control`。 |
| Windows の Game Controller 画面・制御 | `http://127.0.0.1:<GC割当ポート>/` と同じポートの `ws://127.0.0.1:<GC割当ポート>/api/control`。 |
| Windows の比較画面 | `http://127.0.0.1:<DebugHost割当ポート>/`。DebugHost 内部は HTTP 8080 を設計値とする。既存の HTTPS 転送・待受設定の対応は実装前に確認する。 |
| HTTP 準備確認 | 各資源の限定された検証口を127.0.0.1の動的 TCP ポートへ対応付ける。UDP をホストで受信しない。待受範囲を確認してから公開する。 |

![AppHost の通信構成](aspire-apphost-communication.dio.svg)

破線は設計上の通信で、実測済みを示さない。準備確認は対応する資源内で行い、独立観測器の受信だけでサービス自身の受信を代用しない。10300、10301、10302等の未確定の制御契約を、図の既知経路へ推測で割り当てない。

DCP 経路では UDP公開、マルチキャスト中継、ホストネットワーク、固定コンテナIPを前提にしない。TCPの公開は127.0.0.1の画面・制御・用途を確定した準備確認だけとする。利用者管理Ubuntuの別Docker Engine、別所有者のコンテナ、既存の記録を変更しない。Docker Desktop、WSL、Docker接続先、`PATH`、認証、ネットワーク、ホスト設定の恒久変更は本設計の作業に含めない。

正常停止の上限は15秒とする。取消や部分失敗でも、別所有者の資源と Windows の保存記録を保護する。

| 詳細設計 | 主な受入条件 |
| --- | --- |
| [起動資源・対戦・配布](aspire-apphost-resources.md) | `ASPIRE-MATCH-001`〜`ASPIRE-MATCH-005`、`ASPIRE-NET-004`・007 |
| [接続先・RefereeDriver・DebugHost の診断と記録](aspire-apphost-diagnostics.md) | `ASPIRE-NET-002`〜`ASPIRE-NET-008`、`ASPIRE-HOST-001`、`ASPIRE-DEBUG-001`、`ASPIRE-CAPTURE-001` |
| [準備判定と停止・回収](aspire-apphost-readiness.md) | `ASPIRE-NET-001`・002・009 |
| [CM4 の転送・所有照合・再作成](aspire-apphost-transport.md) | `ASPIRE-NET-001`・007・009 |

過去の設計判断、検討案、版ごとの実測は[改訂履歴](aspire-simulation-test-environment-history.md)にまとめる。

## 優先受入条件

すべて将来の受入目標であり、実施済みの結果ではない。項目ごとに合格、失敗、未実施、阻害、未検証を記録する。Windows 上の AppHost と利用者の Docker Desktop で、対象の版と全選択資源を記録して実施する。

| ID | 必須条件 |
| --- | --- |
| `ASPIRE-NET-001` | 全選択資源、Duck、DebugHost、RefereeDriver、準備確認機能が同じ DCP ブリッジ内で動く。AppHost／DCPだけが所有・管理し、開始、取消、途中失敗、二重起動、個別再起動、一括停止でも別所有者を変えず、正常停止15秒以内を完全IDの前後比較で示す。 |
| `ASPIRE-NET-002` | 安定起動後5秒以内に Duck 自身の `VisionPacketsReceivedTotal` が新しい検出データ10件以上の復号を示す。Windows上の観測器や仮想環境内の独立観測器だけでは代用しない。 |
| `ASPIRE-NET-003` | Duck と DebugHost が同じ確認窓で同じ10020入力を受信する。受信件数、入力時刻、検出内容を記録する。 |
| `ASPIRE-NET-004` | TIGERs と ER-Force が同じ10020と Game Controller の11003を受信し、独立した追跡結果を生成する。Game Controller以外が11003を生成しない。 |
| `ASPIRE-NET-005` | DebugHost が TIGERs / ER-Force の11010を別 識別子 として受信し、同じ有限窓の新しさを確認する。 |
| `ASPIRE-NET-006` | Duck の11010も同じ DebugHost が同時受信し、三つの 比較対象の役割 が互いに別の 識別子 へ一意に対応する。Game Controller等の必要受信側にも届く。 |
| `ASPIRE-NET-007` | 観測専用のRefereeDriverを使い、Windows ブラウザーの Game Controller UI操作で `HALT` から `running` へ遷移し、API応答と内部11003受信で同じ遷移を確認する。Crane／cm4-sim／simulatorの必要UDP往復と、視覚検出データ上の100 mm以上の移動を示す。 |
| `ASPIRE-NET-008` | コンテナ内 `InterfaceAddress` 未指定と明示IPv4の両方で受信する。一受信者の開始・停止が他の件数を止めない。VPN、Tailscale、複数NIC等のホスト条件とコンテナ内の選択結果を分けて記録する。 |
| `ASPIRE-NET-009` | 単一AppHostの排他と制御ポート競合を確認する。共有マルチキャスト ポートの使用中判定だけで失敗にしない。個別再作成で新ID・接続先の再解決・応答先更新・マルチキャストの宛先再参加・準備復帰を示す。古いIPを使い続ける場合は失敗とする。 |
| `ASPIRE-HOST-001` | DashboardのGame Controller／DebugHost URLから画面と双方向接続が成立する。Game Controllerの操作、DebugHostの三者比較、127.0.0.1からの到達、127.0.0.1以外での待受なしを確認する。準備確認口を含む全ホストTCP接続先の待受範囲・割当・再割当てを記録する。 |
| `ASPIRE-DEBUG-001` | Windowsから当該所有IDのDebugHostへ標準入出力で接続し、同じ版のソースコード・デバッグ情報ファイルで停止／再開する。デバッグTCP公開なし、再作成後の対象更新、切断後のDCP管理を示す。 |
| `ASPIRE-CAPTURE-001` | CaptureOff後にWindows保存先へ全関連ファイルが残る。停止・再作成後も取り出して再生でき、三者の識別子と時刻対応を保持する。読み取り専用再生が元記録を変えない。 |

`ASPIRE-CAPTURE-001` は比較用 DebugHost CaptureOn の保存・再生条件であり、試合録画の単一 MCAP とは別契約である。試合録画は[録画設計](../DebugHost/match-recording-design.md#試合録画のデータ契約)を参照する。

RefereeDriverの確認では、有効・無効、帰属欠落・短いID、古い入力、API不一致、停止、明示した自動制御と既定の観測専用を分ける。`GET /health/referee` の本文と200／503を同じ対象の受信世代・件数・単調経過時間に結び付ける。無効時404、内部39110待受、将来のWindows限定公開を個別に確認し、CIの組成試験をWindows実機受入へ転用しない。

HTTP `GET` の400応答、ソケットの待受だけ、Linux別Docker Engineでの成功、WSL内での継続検証は Windows Docker Desktop の合格証拠ではない。macOSとmacOS Docker Desktopは非対応とし、`ASPIRE-007C`の実機受入は行わない。Linuxの対応は専用の実機受入で個別に確認し、Windowsの成功や未実施を代用しない。選択した版の外部接続契約、127.0.0.1限定待受、必要経路のいずれかが未確定なら受入を保留する。

### 対戦の受入条件

| ID | 確認内容 | 合格条件 |
| --- | --- | --- |
| `ASPIRE-MATCH-001` | 資源構成 | `simulator`、`game-controller`、`crane`、`cm4-sim`、`tigers-blue`、`autoref-tigers`、`ssl-log-recorder`、`match-controller`が存在し、各Docker資源に起動管理処理と準備完了条件がある。構成試験では準備完了を待つ`WaitFor`の依存関係を固定し、`tracker-tigers`、`tracker-erforce`、`debug-host`を起動対象に含めない。Crane のコマンドは CM4 simulator を経由して Simulator へ届ける。 |
| `ASPIRE-MATCH-002` | チームと審判情報の契約 | 青チーム=`TIGERs Mannheim`、黄チーム=`ibis`、Crane=`team:=ibis`、Sumatra=`--aiBlue`が一致し、11003の送信元は`game-controller`一つだけである。方式固有の準備確認で`match`の初期`STOP`を確かめる。 |
| `ASPIRE-MATCH-003` | 両チームの実動作 | 同じ進行中の審判状態の確認時間内に、SSL-Vision上で黄側のCraneロボットと青側のTIGERsロボット双方の位置変化を観測できる。片側だけの移動では合格にしない。 |
| `ASPIRE-MATCH-004` | AutoRefとトラッカーの経路 | `tigers-blue`が11010へトラッカーパケットを出力し、`autoref-tigers`が10020 / 11003 / 11010を使って動作する。Duckは11010へ送信せず、AutoRefのトラッカー入力に別の送信元を混在させない。通常対戦で得点が発生することは合格条件にしない。 |
| `ASPIRE-MATCH-005` | 試合終了と証跡 | `POST_GAME`または最大試合時間で終了し、対戦結果、全起動対象の標準出力・標準エラー、SSLログ、Craneの記録データ、試合管理機能 / AutoRef / Sumatraの診断情報を保存できる。通常対戦で得点が発生することは合格条件にしない。 |

- `ASPIRE-MATCH-005`の終了点・証跡保存の判定と、試合完了の判定は分けて記録する。
- `POST_GAME`、または設定済み最大実行時間のwatchdog終了は、試合結果と必要なログ・アーカイブが保存・最終化されている場合に、実行の終了点として扱える。
- watchdog終了は審判が管理する試合時計の最大時間到達を意味せず、`fullMatchPassed`を成立させない。
- この値は`POST_GAME`に到達し、試合結果も成功した場合だけtrueとする。
- 終了点の種別、設定時間、結果status、終了時の審判状態を記録し、時間切れ時に続行指令が阻害されていた場合も未完了の試合として分かるようにする。
