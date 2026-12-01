# 起動資源・対戦・配布

[試験環境の全体設計](aspire-simulation-test-environment.md)

## DCP 経路の対象資源

すべての UDP 送受信機能を同じブリッジ内に置く。各イメージの版とハッシュ値を固定し、起動時には完全なコンテナ ID、DCP 資源 ID、実行 ID、ネットワーク ID を記録する。

| 資源 | 配置と役割 |
| --- | --- |
| `simulator` | コンテナ。SSL-Vision `224.5.23.2:10020` の送信者。別の SSL-Vision プロセスは起動しない。 |
| `duck` | `Tracker.RuntimeHost` のコンテナ。視覚検出を受信する。基本・比較時は `sim` 設定で公式形式 `TrackerWrapperPacket` を `224.5.23.2:11010` へ送信する。対戦時は同じ宛先で受信し、Duck からの UDP 送信は無効にする。 |
| `game-controller` | コンテナ。審判情報 `224.5.23.1:11003` の唯一の送信者。視覚検出と追跡情報も入力する。画面と制御 API は内部 TCP 8082。 |
| `crane`、`cm4-sim` | コンテナ。必要なロボット制御と応答を同じブリッジ内で送受信する。`cm4-sim` は構成に応じて選ぶ。 |
| `referee-driver` | 選択時に起動するコンテナ。新しい実行プロジェクトの単一受信処理で11003を観測し、自身の診断と内部API状態を照合する。自動制御は明示選択時だけ行う。Windows に UDP 受信部を残さない。 |
| `tracker-tigers` | 比較時の Sumatra 追跡機能コンテナ。10020と11003を受信し、11010へ公式形式の追跡情報を送る。TIGERs AI と内蔵 Game Controller は起動しない。 |
| `tracker-erforce` | 比較時の ER-Force AutoRef 追跡機能コンテナ。同じ入力から11010へ公式形式の追跡情報を送る。 |
| `debug-host` | 比較時の `Tracker.DebugHost` コンテナ。自身の追跡・UDP送信を無効にし、10020と Duck / TIGERs / ER-Force の11010を受信する。表示・記録・再生をサーバー内で行い、Windows ブラウザーへ画面を返す。 |
| 各資源の準備確認機能 | 対象コンテナ内で UDP を受信し、対象サービス自身の復号件数と新しさを確認する。ホスト上の旧起動管理プログラムの受信数は代用しない。 |

比較モードは任意選択であり、選択した全資源を同じ AppHost 実行で管理する。三つの追跡器の識別と比較契約は[比較デバッグ設計](tracker-comparison-debug-design.md)に従う。Crane は追跡器ではない。対戦用の AI は対戦モードで起動する。

### Windows ホストでの自動試合の資源

- 標準のブリッジ構成と、Windows 上で RuntimeHost を動かす自動試合は区別する。
- [開発用 UDP 転送の全体図](../../../Testing/duck-development-udp-design.md)の Windows ホスト枠と Docker コンテナ枠が対応する配置である。
- [配置案](aspire-simulation-test-environment.md#配置案)の DCP ブリッジ内の Duck とは異なる。

次の表は、ある Windows の自動試合で提示された Docker 側の8サービスと、対応するホスト側の処理を整理したものである。サービス名はイメージ名や実行ごとに生成されるコンテナ名ではない。8件すべてを自動試合の必須資源とはしない。

| 配置 | サービス・処理 | 役割 | 起動条件 |
| --- | --- | --- | --- |
| Windows | AppHost | 資源の起動・管理、Windows 側の UDP 転送、試合進行制御 | ホスト構成を選択。試合進行制御は自動試合を明示した場合。 |
| Windows | `duck-host-runtime`（`Tracker.RuntimeHost`） | ビジョン受信、Duck のトラッカー出力 | ホスト構成を選択。Duck コンテナは起動しない。 |
| Docker | `simulator` | シミュレーション、ビジョン送信 | ホスト構成の基本資源。 |
| Docker | `game-controller` | 審判情報の送信、試合状態の管理 | ホスト構成の基本資源。 |
| Docker | `crane` | ロボットの制御 | ホスト構成の基本資源。 |
| Docker | `cm4-sim` | Crane と Simulator の指令・応答経路 | CM4 を使う構成を選択。 |
| Docker | `development-udp-transfer` | Linux 側のビジョン・トラッカー転送 | 開発用 UDP 転送を選択。 |
| Docker | `tigers-blue` | TIGERs の青チーム AI | 通常の `match` で登録。参照実装の Windows ホスト経路では登録しない。 |
| Docker | `autoref-tigers` | 自動審判 | 通常の `match` で登録。参照実装の Windows ホスト経路では登録しない。 |
| Docker | `match-controller` | 提示例：青 TIGERs の Simulator 指令転送のみ（`RefereeDriver__Enabled=false`）。通常の `match`：試合開始・進行の制御。 | 提示例では起動。通常の `match` では準備確認だけの実行を選ばない場合に登録。参照実装の Windows ホスト経路では登録せず、試合進行は AppHost 内で制御する。 |

- [Windows の自動試合で選ぶ設定](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/scripts/start-duck-simulation.cs#L86-L98)は `--play-match` でも `Testing:Mode=base` とし、[AppHost 内の試合進行制御](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/Testing/Duck.Testing.AppHost/Program.cs#L1071-L1084)を選ぶ。
- この実装では Docker 側の基本4資源に開発用 UDP 転送を加えた5サービスを登録する。
- `tigers-blue`、`autoref-tigers`、`ssl-log-recorder` は[通常の対戦モード用の資源登録](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L329-L415)に含まれ、Windows ホスト経路には登録されない。
- したがって、提示された一覧での `ssl-log-recorder` の欠落を、通常の `match` の記録資源を除く設計変更とはしない。

### 試合開始の確認

`match-controller` は開始前に Game Controller API の応答、最新の審判情報パケット、SSL-Vision 入力、対戦参加資源の準備状態を照合する。入力または準備状態を確認できない場合は開始指令を送らず、理由と部分証跡を残して失敗として扱う。

- 標準の試合開始では、審判情報パケットが `HALT` の場合に Game Controller API の `RESUME_FROM_HALT` を送り、操作前より新しいパケットで `STOP` への遷移を確認してから進める。
- `STOP` から `NEXT_COMMAND` を送り、さらに新しいパケットの `PREPARE_KICKOFF_BLUE` または `PREPARE_KICKOFF_YELLOW` を確認し、現在の API・審判情報が同じ準備状態を示し、Game Controller が提示する `NORMAL_START` が `READY_AUTO` で継続を妨げる理由がないことを確認してから `NORMAL_START` を送る。
- すでに準備中または開始後の場合は同じ指令を重ねず、観測した状態を記録する。
- 送信成功、固定時間の待機、または `FORCE_START` の受理だけでは試合開始の成立とはみなさない。
- `NORMAL_START` の後に届いた新しい審判情報パケットで開始指令を確認したとき、試合開始と判定する。
- 双方の実際の動きは `ASPIRE-MATCH-003` / #52 の別の実通信受入で確認するため、本項だけでは双方の動作や試合結果を証明しない。

- 初期配置試験では、固定イメージと無改変の Crane を使い、対象構成のフィールド形状とチームの自陣方向を既存の設定・実観測記録で確認する。
- 既存の開始期限と取消の範囲内で `autoContinue=false` を確認し、実際の `STOP` を取得・検証した後、最初の `NEXT_COMMAND` の直前に初期配置を一度だけ送る。
- 初期状態が `HALT` の場合は `RESUME_FROM_HALT` 後の新しい `STOP` を確認してから配置する。
- 現在所有する同じ Simulator・実行 ID を送信前後に照合し、既存の `10300/UDP` へのシミュレーション制御で球を中央、両軍各11台を自陣の中央円の外へ同じ要求で配置し、球とロボットの速度を0にする。
- 初期配置後にロボットを再配置して準備の失敗を隠さず、固定時間待機、強制開始、開始期限の延長は行わない。
- 全台を円外に置くのはこの初期条件の選択であり、公式規則が認める球を蹴る1台の例外を削除するものではない（[試合再開の規則](https://robocup-ssl.github.io/ssl-rules/sslrules.html#_kick_off)）。

- 配置が実際に反映されたかは、送信後から `PREPARE_KICKOFF` 前までの既存の ROS・Game Controller・記録資源による実観測で確認する。
- 現在の準備確認応答に位置やフィールド形状が含まれるとは仮定せず、送信成功や `READY_AUTO` を配置の受理・適用の確認応答として扱わない。
- 観測が欠けた事実は未確認として残す。
- `NORMAL_START` の確認と球が競技中の状態になったことは区別し、後者をこの開始確認の追加必須試験にしない。
- 片側チームの10秒不動または監視喪失による中止、記録資源への `SIGINT` と所有資源の回収は維持する。


`POST_GAME` と制限時間到達は別の終了経路として扱う。制限時間到達は実行を止める上限であり、それだけで試合成功とはしない。最終結果または得点を読む時点で Game Controller API、審判情報パケット、SSL-Vision 入力、対戦参加資源の新しい証拠が揃わない場合は入力または実行時の失敗とし、部分的な結果と診断記録を保持する。

- 視覚入力から `Tracker.RuntimeHost` の準備完了までを単独で確認する場合は、`Testing:VisionSimulationOnly=true` を明示する。
- この選択では `simulator` と `duck` の2資源だけを Aspire 標準 `ContainerResource` として登録し、既定の基本構成・比較構成は変更しない。
- 既存の `RuntimeHostOnly` は Duck だけの1資源選択として維持する。
- simulator は `linux-image-lock.json` の `framework-simulator` 一覧ダイジェストを使い、Dockerイメージの `Entrypoint=["tini","--"]` と `Cmd=["./bin/simulator-cli"]` に対応するよう、`tini` と `-- ./bin/simulator-cli -g 2020B --realism None --ibis-port 12346 --ibis-team-color yellow` を指定する。
- 追加の `tini` を起動引数に重ねない。
- UDP は公開せず、ホストネットワークも使わない。
- simulator が起動した後に Duck を開始し、Duck 自身の `/health/vision` が復号済み視覚入力を確認する。
- これは最小の視覚入力経路の検証であり、比較資源やその他の外部サービスを含む全体構成の受入を意味しない。
- 固定イメージの実行、同一 DCP ブリッジ内のマルチキャスト到達、厳格な準備確認の成功は実測で確認する。

- `match` は `cm4-sim` を使う。
- Crane のロボット単位65バイトコマンドを `CraneIbisPacketAdapter` が11スロット715バイトの Ibis 入力 frame に包んで `cm4-sim` の12345番へ送り、CM4 simulator が Simulator 向け mode 3 形式に変換する。
- Crane の設定 datagram は同 adapter が `cm4-sim` の12350番へ転送する。
- Simulator への直送 adapter は match の配線に使わない。

- `MatchControllerWorker` は readiness 通過、確認済み `NormalStart`、referee command/stage/score/restart の変化、placement の送信・確認・拒否、および実際に保存した終端結果を `MATCH_TRANSITION` 構造化行として出す。
- 観測pollごとの繰り返し行は出さない。
- CI は `docker logs --follow` を使い、当該 run の所有者・stack ラベルで一意に特定した `match-controller` のこの行だけを実行中の Actions job log に流す。
- tail は match 終了後の cleanup で停止し、全資源の sanitization 済み stdout/stderr は既存 artifact に保存する。
- 終端遷移行が artifact にない場合は match gate を失敗させ、成功に見せない。
- `status=passed` は `PostGame` 到達、配置fixture確認、終端 readiness のすべてを通過した結果にだけ付ける。

## 対戦用設定ファイル

対戦で使う設定を三つのファイルで管理する。Sumatra の審判情報受信設定、試合管理の設定、初期状態をそれぞれ[受信設定](../../../Testing/Duck.Testing.AppHost/Fixtures/match/simulation_protocol_tigers.xml)、[試合時間設定](../../../Testing/Duck.Testing.AppHost/Fixtures/match/ssl-game-controller-match.yaml)、[初期状態](../../../Testing/Duck.Testing.AppHost/Fixtures/match/state-store-initial.json.stream)に置く。

初期状態では青と黄のチーム名、親善試合の種別を固定し、操作指令と試合状態を停止にする。Sumatra はネットワークから審判情報を受け取り、11003 番ポートを使う。通常試合と延長試合の時間は試合時間設定に記載し、実行時に生成しない。

- 設定内容は[参照元の版](https://github.com/ibis-ssl/crane/tree/af6e0d3dec745415ce060ff5de2042afd3ec5145/docker/match-vs-tigers/config)に合わせる。
- #46 では `simulator` の固定引数と Game Controller の固定イメージ・APIを構成試験で固定し、`ssl-game-controller-match.yaml` を `/config/ssl-game-controller.yaml` に読み取り専用で、`state-store-initial.json.stream` の内容から AppHost が実行 ID ごとの書き込み可能な複製を作り、`/tmp/state-store.json.stream` に割り当てる。
- 元の初期状態ファイルは変更しない。
- 構成試験ではコンテナを起動せず、割り当て先と初期内容を確認する。
- Sumatra 設定 `simulation_protocol_tigers.xml` は内容を確認し、TIGERs が追加される #47 で同資源へ読み取り専用で割り当てする。
- TIGERs・AutoRef・記録資源の登録は #47、Crane・Duck の対戦設定は #48 で扱う。

### Linux 向けアプリケーションの配布出力（I81-04A）

次の既存プロジェクトを、復元済み依存を使い、.NET 10 の共有実行環境で動かす配布物として発行する。各出力は .NET アセンブリから起動し、OS 固有の実行ファイルと実行基盤資材を含めない。実行時は後続の I81-04B で確定する .NET 10 実行環境を使う。コンテナイメージの基底、外部イメージ、デバッグ専用資材の版とダイジェストは I81-04B で別に確定する。

| プロジェクト | 固定する配布出力 |
| --- | --- |
| `Tracker/Tracker.RuntimeHost` | `Tracker.RuntimeHost.dll`、対応する `.deps.json` と `.runtimeconfig.json`、`appsettings.json`。 |
| `Tracker/Tracker.DebugHost` | `Tracker.DebugHost.dll`、対応する `.deps.json` と `.runtimeconfig.json`、`appsettings.json`、`wwwroot/app.css`、`wwwroot/favicon.png`。画面に使う静的ファイルを配布先へ含める。 |
| `Testing/Duck.Testing.RefereeDriver.Host` | `Duck.Testing.RefereeDriver.Host.dll`、対応する `.deps.json` と `.runtimeconfig.json`。設定は環境変数で渡すため、追加の設定ファイルを要求しない。 |

自動検査では既存プロジェクトを実際に発行し、生成先の各ファイルと `.runtimeconfig.json` の .NET 10 の共有実行基盤を使う設定を検査する。新しい配布一覧だけの自己検査で代用しない。ここではイメージの取得・作成・起動、外部成果物の取得、実行中の依存導入、デバッグ資材の追加を行わない。

<a id="配布定義"></a>

### Linux 向け通常コンテナの配布定義（I81-04B2）

- `Testing/Duck.Testing.AppHost/linux-image-lock.json` は、AppHost が参照する固定済み外部イメージ8件と通常用の .NET 基底2件について、完全な参照値、`digest`、`mediaType`、公開情報で確認した `platforms` を固定する。
- manifest を確認できない参照は `unverifiedImages` に分離し、固定済み digest として扱わない。
- `otherDescriptors` の未識別項目は対象環境として数えない。
- GHCR の3件では公開手順から確認した `sourceCommit` も記録するが、元リポジトリの変更番号と配布イメージとの暗号学的な対応までは証明しない。
- 固定参照は最上位一覧のダイジェストを使い、公開情報の対象環境一覧から新しい利用者要件を追加しない。

| 管理プログラム | 固定基底 | 定義ファイルと入力元 | 実行入口 |
| --- | --- | --- | --- |
| `Tracker.RuntimeHost` | 固定した `mcr.microsoft.com/dotnet/runtime` 参照 | `Tracker/Tracker.RuntimeHost/Dockerfile`。実際の発行先を入力元にする。 | `dotnet Tracker.RuntimeHost.dll` |
| `Tracker.DebugHost` | 固定した `mcr.microsoft.com/dotnet/aspnet` 参照 | `Tracker/Tracker.DebugHost/Dockerfile`。実際の発行先を入力元にする。 | `dotnet Tracker.DebugHost.dll` |
| `Duck.Testing.RefereeDriver.Host` | 固定した `mcr.microsoft.com/dotnet/aspnet` 参照 | `Testing/Duck.Testing.RefereeDriver.Host/Dockerfile`。実際の発行先を入力元にする。 | `dotnet Duck.Testing.RefereeDriver.Host.dll` |

- 3つの `Dockerfile` は `COPY . /app` でそれぞれの発行先を取り込み、実行入口のアセンブリと共有実行基盤を発行出力に合わせる。
- RuntimeHostは `Microsoft.NETCore.App`、画面プログラムと審判情報受信プログラムは `Microsoft.AspNetCore.App` を使う。
- DebugHost用の追加デバッグ資材と事前配布するデバッガーはI81-04B3、AppHostから固定参照を選択する接続はI81-05に属する。
- ここでの検査は固定表と同じCI実行で生成した発行出力を照合するが、コンテナイメージの取得・作成・起動や実行環境での提供成立は証明しない。
