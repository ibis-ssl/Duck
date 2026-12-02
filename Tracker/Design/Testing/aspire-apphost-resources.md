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

### 試合の開始・配置・終了

この経路は DCP の `match` 実行で、AppHost が開始前の証拠をそろえ、Game Controller と審判情報を照合しながら試合を進め、結果を保存する流れです。`passed` は試合終了と最終証拠まで確認できた場合だけです。[配置案](aspire-simulation-test-environment.md#配置案)の DCP ブリッジ内で実行します。

| 設定 | 対戦への影響 |
| --- | --- |
| `Testing:Mode=match` | 対戦資源を登録する。 |
| `Testing:MatchReadinessOnly=false` | `match-controller` を登録して試合を進行する。`true` の場合は同資源を登録せず、準備確認だけを行う。 |
| `MatchController:ReadinessTimeout=00:02:00` | 未指定時の準備・開始シーケンスの上限。 |
| `MatchController:MaximumDuration=00:05:00` | 未指定時の試合時間上限。新しい `NORMAL_START` を確認した後から数える。 |

![DCP 対戦の開始・配置・終了](aspire-apphost-match-lifecycle.dio.svg)

| 図 | 関数・責務 | 判定または処理 |
| --- | --- | --- |
| 1 | [`Program.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.AppHost/Program.cs#L699-L708), [同ファイルの対戦登録](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.AppHost/Program.cs#L1088-L1105) | `match` を選び、準備確認だけでない場合に `match-controller` と既定期限を登録する。 |
| 2 | `WaitForInitialReadinessAsync` ([`MatchControllerWorker.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L91-L107)) | 参加資源、Game Controller API と最新審判情報、Duck の `/health/vision` を照合。欠落・不一致なら開始せず失敗を保存する。 |
| 3 | `RunMatchAsync` ([`MatchControllerWorker.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L310-L356)); `DriveToActiveAsync` ([`RefereeDriver.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L141-L176)) | `autoContinue=false` を確認する。初期状態が `HALT` なら `RESUME_FROM_HALT` 後の新しい `STOP` を待ち、`STOP` 以外は失敗。 |
| 4 | `SendInitialOwnHalfSetupAsync` ([`SimulatorBallPlacementFixture.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L52-L99), [所有識別確認](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L277-L295), [送信と観測](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L108-L159)) | 確認済み `STOP` で、最初の `NEXT_COMMAND` より前に一度だけ送信する。中央の球、各チーム11台を自陣側に置き、すべて速度0にする。対象 Simulator の所有識別を送信前後に照合する。受信応答は診断用で、適用確認にはしない。 |
| 5 | `DriveToActiveAsync` / `WaitForNormalStartReadinessAsync` ([`RefereeDriver.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L176-L228), [開始条件](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L290-L327)) | `NEXT_COMMAND` 後の新しい `PREPARE_KICKOFF` と API・審判情報の一致を確認する。`NORMAL_START` が `READY_AUTO` で続行理由に問題がなければ送り、新しい審判情報の `NORMAL_START` を確認する。すでに開始済みなら重ねて送らない。 |
| 6 | `ContinueMatchUntilPostGameAsync` / `ObserveAsync` ([`RefereeDriver.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L497-L605), [`SimulatorBallPlacementFixture.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L297-L415)) | 新しい審判状態を監視する。公式の球配置が UDP・API・続行状態で一致した場合だけ、同じ Simulator に球のみを送る。新しい一致観測で確認されるまで未確認として保持する。 |
| 7 | `RunMatchAsync` と `ReadFinalReadinessAsync` ([終了判定](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L397-L420), [最終証拠](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L110-L134)) | 上限前の `POST_GAME`、最終審判情報と API の一致、参加資源と Duck の `/health/vision` 確認、未確認の球のみ配置がないことをすべて確認した場合だけ `passed`。時間切れまたは不足は `failed`。 |
| 8 | `PersistAsync` ([`MatchControllerWorker.cs`](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L542-L567)) | `match-result.json` に結果と部分証跡を保存する。例外時も `failed` と診断情報を記録する。 |

| 具体例 | 入力と期待する処理 |
| --- | --- |
| 初期配置 | `STOP` の `blueTeamOnPositiveHalf` に従い、球を `(0,0)`、青・黄各11台を各自陣側に置き、速度を0にする。初期配置への Simulator 応答があっても適用確認とは数えない。 |
| 試合中の公式配置 | 新しい `BALL_PLACEMENT_YELLOW` と Game Controller の `BallPlacement` / `YELLOW` が一致し、UDP の `(2500,-1250)` mm と API の `(2.5,-1.25)` m が一致する例では、Simulator に球だけを送る。直後は `sent_unconfirmed`。後続の新しい一致状態が来るまで確認済みにしない（[テスト例](https://github.com/ibis-ssl/Duck/blob/534d2d3050ebffe26207419192819378006c1b22/Tracker/Tracker.Tests/SimulatorBallPlacementFixtureTests.cs#L457-L517)）。 |
| 終了 | `POST_GAME` 後に最終証拠が一致し、未確認の球配置がなければ `passed`。`POST_GAME` 前に5分の既定上限へ達した場合は、試合を止めて `failed` を保存する。 |

### 視覚入力だけの準備確認

- 視覚入力から `Tracker.RuntimeHost` の準備完了までを単独で確認する場合は、`Testing:VisionSimulationOnly=true` を明示する。
- この選択では `simulator` と `duck` の2資源だけを Aspire 標準 `ContainerResource` として登録し、既定の基本構成・比較構成は変更しない。
- 既存の `RuntimeHostOnly` は Duck だけの1資源選択として維持する。
- simulator は `linux-image-lock.json` の `framework-simulator` 一覧ダイジェストを使い、Dockerイメージの `Entrypoint=["tini","--"]` と `Cmd=["./bin/simulator-cli"]` に対応するよう、`tini` と `-- ./bin/simulator-cli -g 2020B --realism None --ibis-port 12346 --ibis-team-color yellow` を指定する。
- 追加の `tini` を起動引数に重ねない。
- UDP は公開せず、ホストネットワークも使わない。
- simulator が起動した後に Duck を開始し、Duck 自身の `/health/vision` が復号済み視覚入力を確認する。
- これは最小の視覚入力経路の検証であり、比較資源やその他の外部サービスを含む全体構成の受入を意味しない。
- 固定イメージの実行、同一 DCP ブリッジ内のマルチキャスト到達、厳格な準備確認の成功は実測で確認する。

### 対戦時の CM4 通信経路

- `match` は `cm4-sim` を使う。
- Crane のロボット単位65バイトコマンドを `CraneIbisPacketAdapter` が11スロット715バイトの Ibis 入力 frame に包んで `cm4-sim` の12345番へ送り、CM4 simulator が Simulator 向け mode 3 形式に変換する。
- Crane の設定 datagram は同 adapter が `cm4-sim` の12350番へ転送する。
- Simulator への直送 adapter は match の配線に使わない。

### 試合遷移の記録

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
