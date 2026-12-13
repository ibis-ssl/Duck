# 起動資源・対戦・配布

## この文書の目的

DCP 経路の資源登録、モード別構成、試合進行と受け入れ条件を説明します。

AppHost は起動資源を登録し、DCP はその資源に対応するコンテナを作成・監視します。ここでいう Duck トラッカー本体は `Tracker.RuntimeHost`（`duck` または `duck-host-runtime`）です。`debug-host` は別プロジェクト `Tracker.DebugHost` の表示・記録・比較用 Web サービスで、トラッカー本体ではありません。

## 全体のどこか

この文書は全体の資源登録・起動と試験ブロックを詳しく示します。

[試験環境の全体設計](aspire-simulation-test-environment.md)

![試験環境の全体の進行](aspire-apphost-flow-overview.dio.svg)

## 配置図から詳細へ

配置図は主体とネットワーク上の責務を示し、フロー図は処理の順序と並行性を示します。資源ブロックはこの文書の登録・試合詳細、転送ブロックは[転送設計](aspire-apphost-transport.md)、準備確認と回収ブロックは[準備判定設計](aspire-apphost-readiness.md)で説明します。

![AppHost 資源の配置](aspire-apphost-placement.dio.svg)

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
| `debug-host` | `Tracker.DebugHost` の別コンテナ。比較時は自身の追跡・UDP送信を無効にし、10020と Duck / TIGERs / ER-Force の11010を受信して比較・表示・記録・再生する。Windows ブラウザーへ画面を返す。Duck の `Tracker.RuntimeHost` とは別プロセス・別役割。 |
| 各資源の準備確認機能 | 対象コンテナ内で UDP を受信し、対象サービス自身の復号件数と新しさを確認する。ホスト上の旧起動管理プログラムの受信数は代用しない。 |

比較モードは任意選択であり、選択した全資源を同じ AppHost 実行で管理する。三つの追跡器の識別と比較契約は[比較デバッグ設計](tracker-comparison-debug-design.md)に従う。Crane は追跡器ではない。対戦用の AI は対戦モードで起動する。

### Windows ホストでの自動試合の資源

- 標準のブリッジ構成と、Windows 上で RuntimeHost を動かす自動試合は区別する。
- [開発用 UDP 転送の全体図](../../../Testing/duck-development-udp-design.md)の Windows ホスト枠と Docker コンテナ枠が対応する配置である。
- [全体配置](aspire-simulation-test-environment.md#構成と起動場所)の DCP ブリッジ内の Duck とは異なる。

`--play-match` は Windows 上で RuntimeHost を動かし、AppHost の `WindowsDevelopmentMatch` が試合進行を制御する。Docker 側の現在の登録は次のとおり。サービス名はイメージ名や実行ごとのコンテナ名ではない。

| 配置 | サービス・処理 | 役割 | 起動条件 |
| --- | --- | --- | --- |
| Windows | AppHost / `WindowsDevelopmentMatch` | 資源の起動・管理、Windows 側の UDP 転送、試合進行制御 | `--play-match` で選択。別の `match-controller` コンテナは登録しない。 |
| Windows | `duck-host-runtime`（`Tracker.RuntimeHost`） | ビジョン受信、Duck のトラッカー出力 | ホスト構成を選択。Duck コンテナは起動しない。 |
| Docker | `simulator` | シミュレーション、ビジョン送信 | `--play-match` の基本資源。 |
| Docker | `game-controller` | 審判情報の送信、試合状態の管理 | `--play-match` の基本資源。 |
| Docker | `crane` | ロボットの制御 | `--play-match` の基本資源。 |
| Docker | `cm4-sim` | Crane と Simulator の指令・応答経路 | `--play-match` の基本資源。 |
| Docker | `development-udp-transfer` | Linux 側のビジョン・トラッカー転送 | Windows ホスト構成で登録。発行済み転送資材から構築する。 |
| Docker | `tigers-blue` | 青側の対戦 AI。試合制御に参加する。 | Windows `--play-match` の標準試合で登録。`BaseSimulationResourceRegistration` の `MatchMode` 条件による。 |
| Docker | `autoref-tigers` | 対戦用の自動審判 | `--play-match` で登録。 |
| Docker | `vision-viewer` | 試合中の視覚・追跡・審判情報の表示 | `--play-match` で登録する表示用資源。 |
| Docker | `tracker-tigers`、`tracker-erforce` | 受動追跡出力。各自の UDP ポート `11011`、`11012` を使い、対戦 AI や審判制御は行わない。TIGERs は `tigers-blue` と同じ固定イメージ参照だが別コンテナ・別サービス。 | Windows `--play-match` は両追跡器を表示・比較用に追加する。`Testing:Mode=comparison` も `tracker-tigers` を登録するが、対戦 AI の `tigers-blue` はこの分岐では登録しない。 |

- ここでいう「9参照」は、[Windows 標準試合のイメージ参照の内訳](../../../Testing/duck-development-udp-design.md#windows-標準起動での試合確認)で照合するイメージ参照の総数である。9つのイメージ使用サービスが共有する異なる外部イメージ参照8件（`tigers-blue` と受動観測器 `tracker-tigers` が同じ参照を共有）に、転送イメージの構築に使う固定 .NET 基底イメージ1件を加える。転送サービス自体は発行物から構築され、9つのイメージ使用サービスには含まれない。
- [Windows 標準試合の登録と分岐](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L1090-L1135)、[Windows 試合の追加資源](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatchInputs.cs#L89-L139)、[対戦資源の登録条件](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L346-L445)を区別して参照する。Windows `--play-match` では対戦用 `tigers-blue` と観測用 `tracker-tigers` が現在も同時に登録される。両者は役割が異なり、統合済みではない。通常の DCP `Testing:Mode=match` では `ssl-log-recorder` と、準備確認専用でない場合の `match-controller` も追加される。この構成は Windows ホストの `--play-match` と同一ではない。
- TIGERs の二つの役割のコード根拠: [`BaseSimulationResourceRegistration`](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L346-L428) は Windows 試合または DCP `match` で AI サービス `tigers-blue` を登録し、[Windows 試合の観測器登録](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L1106-L1110) は別資源 `tracker-tigers` を追加する。[比較モード](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L1259-L1280) も `tracker-tigers` を登録するが、同じ `MatchMode` 分岐ではない。
- `debug-host` は [`Tracker.DebugHost` の比較登録](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L1324-L1361) で自身の追跡・送信を無効にし、vision `10020` と tracker `11010` を受信する。任意の base vision observer は[別分岐](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L1364-L1395)で tracker 受信も無効にする。
- #241 の固定実機記録はその時点で検査・取得した9参照と結果を示す履歴であり、今後の既定資源表として読むものではない。現在の登録条件は上表と実装箇所の参照に従う。

### Windows Docker Desktop からの準備済み DCP `match`

この節は Linux コンテナ内で `Tracker.RuntimeHost` を動かす DCP `Testing:Mode=match` 経路を扱う。Windows 標準 `--play-match` はホスト上で RuntimeHost を動かす別モードである。`--play-docker-match` は固定入力の準備を確認してから DCP `match` を起動する入口で、明示承認と期限・制限は [Testing README](../../../Testing/README.md) を参照する。

| 段階 | 確認・処理 | 不成立時 |
| --- | --- | --- |
| 入力を準備 | [既存の検証手順](../../../.github/workflows/dotnet-test.yml)に従い CM4 制御実行物、`autoref-game-log-agent.jar`、`crane-launch-overlay` を生成する。RuntimeHost と試合制御用実行物は同じ版から `Release` 発行し、AppHost が読む各 `bin/Release/net10.0/publish` に置く。固定イメージの参照は [一覧](../../../Testing/Duck.Testing.AppHost/linux-image-lock.json)に従う。空ファイルで代用しない。 | 起動前に生成・発行を完了する。準備物の欠落は実行時に補わない。 |
| Docker 接続を照合・引き渡す | 専用端末で `DOCKER_HOST` と `DOCKER_CONTEXT` の上書きがないこと、`desktop-linux` の接続先が `npipe:////./pipe/dockerDesktopLinuxEngine`、実行対象が Linux/amd64 であることを確認する。明示した接続先の ID と端末既定の接続先／ID も照合する。確認した値を同じ AppHost 起動プロセスへ `Testing:IdentityControl:DockerContext=desktop-linux` と `Testing:IdentityControl:ExpectedEngineId=<照合済み接続先 ID>` として渡す。AppHost はこの値を使って接続先と ID を再確認し、明示設定を識別ブリッジの選択にも使う（[解決処理と選択条件](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L205-L227)、[ブリッジ選択](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L860-L865)）。 | 起動しない。接続設定を変更せず、正しい接続先の新しい端末で確認し直す。 |
| 対戦モードを選択 | `Testing:Mode=match`、`Testing:MatchReadinessOnly=false`、`Testing:Match:NeverPullExternalImages=true`、`Testing:Match:RequirePreparedInputs=true` をこの AppHost 起動プロセスだけに明示する。 | いずれかの入力・条件が満たせなければ起動前に失敗させる。 |

`NeverPullExternalImages` が取得を抑止する対象は固定一覧の外部7イメージだけで、AppHost 発行物は別に準備する。`RequirePreparedInputs` は必要ファイルの存在と空でないことをコンテナ登録前に確認する。どちらも明示設定時だけ働き、通常起動と CI の既定値を変えない。準備後はリポジトリ最上位から `dotnet run --no-build --no-restore --project Testing/Duck.Testing.AppHost/Duck.Testing.AppHost.csproj` を実行し、同じ実行の識別子、試合状態、結果、録画、ログ、所有資源の回収結果を記録する。

### 試合の開始・配置・終了

AppHost は対戦資源を登録し、参加資源の準備状態を出力する。コンテナ内の `MatchControllerWorker` がその証拠を使って準備を照合し、Game Controller を操作して結果を保存する。

| 設定 | 対戦への影響 |
| --- | --- |
| `Testing:Mode=match` | DCP 経路の対戦資源を登録する。 |
| `Testing:MatchReadinessOnly=false`（既定） | `match-controller` を登録する。`true` では登録を省き、準備確認だけを行う。 |
| `MatchController:ReadinessTimeout`（既定2分） | 参加資源、Duck の視覚入力、API と審判情報の一致を順に待つ。各待機に個別の期限を設ける。開始処理にも同じ長さの別の期限を設ける。 |
| `MatchController:MaximumDuration`（既定5分） | `autoContinue=true` の確認後、`ContinueMatchUntilPostGameAsync` が監視を始める時点から適用する。 |

開始前の UDP `command` は両版とも対象チーム別の `PREPARE_KICKOFF_BLUE` または `PREPARE_KICKOFF_YELLOW` である。異なるのは `next_command` の版別表現で、API 側は同じ新しい `KICKOFF` 状態を要求する（[準備照合](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L407-L444)）。

| Game Controller | UDP `command` | 新しい審判情報の `next_command` | 同じ新しい API 観測に必要な `KICKOFF` 条件 |
| --- | --- | --- | --- |
| Windows 3.20.3 | 対象チーム別 `PREPARE_KICKOFF_*` | `PREPARE_KICKOFF_*`（UDP `command` と同色） | `command` / `phase` が `KICKOFF`、`nextCommand=KICKOFF` とチーム、`commandForTeam`、`phaseForTeam` が対象チームと一致し、段階と両チームの得点が UDP 観測と一致する。 |
| Linux 用固定版 `e267c58` | 対象チーム別 `PREPARE_KICKOFF_*` | `NORMAL_START` | 同上。API の次指令は対象チームの `KICKOFF`。 |

組合せが不一致、古い、または対象チーム・得点が違う場合は開始しない。どちらの版でも API の `ContinueActions` に `Type=NORMAL_START`、`ForTeam=UNKNOWN`、`State=READY_AUTO` があり、阻害理由がない場合だけ `NORMAL_START` を一度送信する。新しい `NORMAL_START` の受信を開始確認とする（[送信条件](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L336-L372)）。

![DCP 対戦の開始・進行・終了](aspire-apphost-match-lifecycle.dio.svg)

[図のファイルを開く](aspire-apphost-match-lifecycle.dio.svg)

| 段階 | 実装と根拠 | 判定と結果 |
| --- | --- | --- |
| 資源登録 | [`Program.cs`](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.AppHost/Program.cs#L1148-L1180) / `MatchParticipantStatusProjection` | AppHost が対戦資源を登録し、参加資源の状態を共有先の `participant-status.json` に出力する。 |
| 初期準備 | `WaitForInitialReadinessAsync`（[初期確認](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L91-L107)） | 参加資源の新しい状態、Duck の `/health/vision`、Game Controller API と審判情報の一致を待ち、開始直前に再照合する。証拠がそろわなければ `failed` を保存する。 |
| 試合開始 | `RunMatchAsync` / `DriveToActiveAsync`（[開始処理](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L332-L374)） | `autoContinue=false` を確認する。初期 `STOP` を使うか、`HALT` なら `RESUME_FROM_HALT` で新しい `STOP` を確認する。最初の `NEXT_COMMAND` の前に `SendInitialOwnHalfSetupAsync` で一度だけ初期配置する。 |
| キックオフ確認 | `WaitForNormalStartReadinessAsync` / `SetAutoContinueAsync`（[開始条件](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L336-L430)、[自動続行の確認](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L376-L380)） | 版別の UDP 表現と API の状態・段階・対象チーム・得点を照合する。未開始なら `READY_AUTO` と阻害理由なしを確認して `NORMAL_START` を送り、新しい審判情報で確認する。すでに開始済みなら重ねて送らない。その後 `autoContinue=true` を設定し、確認する。送信・確認の例外では `failed` の保存を試みる。 |
| 試合進行 | `ContinueMatchUntilPostGameAsync`（[続行処理](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L544-L710)、[`READY_MANUAL` 照合](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L742-L755)、[段階選択](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L836-L887)） | [球配置の詳細](#球配置の詳細)を処理しながら監視する。現在の API・審判情報が一致し、選択した操作の `ForTeam=UNKNOWN` / `READY_MANUAL` と阻害理由なしを確認できた場合だけ操作する。前半または後半の残り時間が負で `Running` の場合は先に `STOP_GAME` を送る。段階の時間が切れた停止状態では、前半終了と前後半の休憩終了で `NEXT_STAGE`、後半終了で `END_GAME` を送る。操作後の新しい審判状態で遷移を確認する。 |
| 最終確認 | `ReadFinalReadinessAsync`（[最終証拠](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L110-L134)、[終了判定](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L413-L422)） | `POST_GAME` 到達時も上限到達時も、最終審判情報に対応する API・参加資源・視覚入力の証拠を読み取る。試合全体の監視上限では監視を終了し、停止指令は送らない。 |
| 合格保存 | `RunMatchAsync` / `PersistAsync`（[結果保存](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L424-L433)） | 上限前の `POST_GAME`、完全な最終証拠、試合中の未確認配置なしをすべて満たせば `passed` を保存する。保存中に例外が出れば `failed` の保存を試みる。 |
| 失敗保存 | `PersistAsync`（[例外時の保存](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L435-L447)） | 準備不足、開始条件の不一致や期限切れ、実行中の例外、試合時間上限または最終判定の不成立では、取得済みの証拠と理由を付けて `failed` の保存を試みる。どちらも保存先は `/match-results/match-result.json`。 |

#### 球配置の詳細

`RunMatchAsync` が初期 `STOP` を確認した後、`SendInitialOwnHalfSetupAsync` で試合前の球と両チーム11台を配置します。試合中は `ContinueMatchUntilPostGameAsync` が新しい UDP・API・続行状態を照合し、`ObserveAsync` から球だけを配置します。どちらも所有確認済み Simulator の `10300/UDP` へ送り、配置成立は新しい観測で確認します。

![DCP 対戦の球配置](aspire-apphost-match-placement.dio.svg)

[図のファイルを開く](aspire-apphost-match-placement.dio.svg)。原寸はファイル画面で `Raw` を開く。

| 処理 | 実装と根拠 | 条件と結果 |
| --- | --- | --- |
| 試合前の初期配置 | `SendInitialOwnHalfSetupAsync`（[Simulator 所有照合と初期配置](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L246-L264)） | 初期 `STOP` にある `blueTeamOnPositiveHalf` から自陣を決め、球を中央、青・黄各11台を自陣側に置き、速度を0にする。送信前後で Simulator の所有識別を照合する。送信結果と `SimulatorResponse` は診断記録であり、配置の適用は実観測で確認する。正常に戻った後は`RunMatchAsync` の初期配置後に `NEXT_COMMAND` を送って `WaitForNormalStartReadinessAsync` へ進む。 |
| 試合中の配置要求 | `ObserveAsync`（[選択と送信](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L266-L365)） | 新しい UDP・API・続行状態を照合する。下表の条件と Simulator の所有識別がそろえば球だけを送り、`sent_unconfirmed` を記録する。不一致なら送らない。 |
| 配置の実観測確認 | `ConfirmPlacementAsync`（[新しい観測による確認](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L675-L840)） | 同じ Simulator に対する新しい一致観測で確認する。未確認なら監視を続ける。監視が終了した時点で未確認の配置が残っていれば、`ReadFinalReadinessAsync` で最終証拠を読み、結果保存へ進む。 |
| 後発の公式配置 | `IsNewOfficialPlacementEpisode`（[後発配置の条件](https://github.com/ibis-ssl/Duck/blob/def7de8f52033ca2ec6df087feec2950b0269ccc/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L661-L674)） | 未確認の公式球配置と同じ段階・得点で、観測番号・指令カウンター・時刻が進んだ別の公式球配置だけを再判定する。`ObserveAsync` の照合と送信、送信後の所有照合を通過した時点で旧記録を `superseded` とし、新しい配置の確認を待つ。 |

| 試合中の配置 | 一致を確認する条件の例 |
| --- | --- |
| 得点後の中央配置 | 片方だけが加点し、停止状態で次の `KICKOFF`を待つ。中央への距離を理由に `NEXT_COMMAND` が止まっている。 |
| 後半の `KICKOFF` | 得点が変わらず、前後半の休憩から後半準備へ進み、青の `KICKOFF`が中央への距離を理由に止まっている。 |
| 公式球配置 | 例として `BALL_PLACEMENT_YELLOW` の指定位置 `(2500,-1250)` mm と API の `(2.5,-1.25)` m、続行状態が一致する。 |
| `PREPARE_PENALTY` | 前半または後半の `STOP` で、次の `PENALTY` のチームと指定位置が一致し、球と指定位置の距離を理由に `NEXT_COMMAND` が止まっている。 |

#### 実通信で確認する試験条件

| 確認時点 | 条件 |
| --- | --- |
| 初期配置 | 固定イメージと無改変の Crane を使用する。フィールド形状と自陣方向を照合し、球が中央、各11台が自陣の中央円外にあることを、送信後から `PREPARE_KICKOFF` 前までに ROS、Game Controller、記録資源の実観測で確認する。観測が欠けた場合は未確認とする。 |
| 開始と運動 | `NORMAL_START` は開始指令の確認。球が競技中になることとは区別し、後者を開始判定の必須条件には加えない。両チームの実際の運動は [別の実通信受入（#52）](https://github.com/ibis-ssl/Duck/issues/52) で確認する。 |
| 中止と回収 | 監督付き試験では、各チームの初動をそれぞれ一度、動ける状態になってから10秒以内に確認する。初動を確認できない場合や監視を失った場合は中止する。正規の待機に入っても10秒の確認を再開しない。終了後は記録資源に `SIGINT` を送り、保存を確認して [当該実行の所有資源を回収する](aspire-apphost-readiness.md)。 |

### 統合版の対戦受入

**利用場面。** Linux コンテナ内の DCP `match` を CI で最後まで進め、試合結果と資源回収を確認します。Windows ホスト `--play-match` の受入とは別経路です。

**設定例。** 既存の [.NET 検証ワークフロー](../../../.github/workflows/dotnet-test.yml)で `Testing:Mode=match` と `require_full_match=true` を明示します。録画が必要な別検査では `Testing:MatchRecording:Enabled=true` も明示します。

**実際の動作。** `NORMAL_START` 後の審判時計進行、`POST_GAME`、結果 JSON の合格、9資源のログ回収、SSL ログと Crane 試合記録の確定保存、所有資源回収と検査成功を確認します。`POST_GAME`・進行証拠・合格結果がそろった場合だけ `fullMatchPassed=true` です。最大時間で終わった試合は未完走として記録し、フル試合 CI は MCAP の生成・検証を行いません。

録画は別契約です。`Testing:MatchRecording:Enabled=true` と `Testing:Mode=match` が必要で、生成後の単一 MCAP・通常再生・記録条件での再計算は[録画設計](../DebugHost/match-recording-design.md)に従います。`require_full_match=true` 単独では録画を有効化しません。比較時の `CaptureOn` 保存物や RefereeDriver の診断応答・ログとも別です。

### 視覚入力だけの準備確認

次の図の Simulator から Duck への視覚入力が確認対象です。対戦時は同じ図の Crane・CM4・Simulator 間が制御経路になり、試合遷移は後段の試合進行図の処理に対応します。

![視覚入力と Crane・CM4・Simulator の接続](aspire-apphost-communication.dio.svg)

**利用場面。** 比較や試合制御を含めず、Simulator から Duck の視覚入力復号までを確認します。

**設定例。** AppHost のプロジェクト `Testing/Duck.Testing.AppHost/Duck.Testing.AppHost.csproj` の起動引数に `--Testing:VisionSimulationOnly=true` を渡します。既存の `RuntimeHostOnly` は Duck だけを起動する別の1資源選択です。

**実際の動作。** `simulator` と `duck` の2資源を標準 Aspire `ContainerResource` として登録し、UDP はホストへ公開しません。Simulator は `linux-image-lock.json` の `framework-simulator` 一覧ダイジェストを使用し、既存イメージの `Entrypoint=["tini","--"]` / `Cmd=["./bin/simulator-cli"]` に合わせて `tini` と `-- ./bin/simulator-cli -g 2020B --realism None --ibis-port 12346 --ibis-team-color yellow` を指定します。`tini` を二重起動引数にしません。Simulator 起動後に Duck を開始し、Duck の `/health/vision` で復号済み入力を確認します。これは比較や全体構成の受入ではありません。

### 対戦時の CM4 通信経路

**利用場面。** DCP `match` で Crane のロボット制御と Simulator の応答を `cm4-sim` 経由で送ります。

**設定例。** 同じ AppHost の起動引数に `--Testing:Mode=match` を渡すと `cm4-sim` を含む対戦経路が選ばれます。CM4 simulator へはコマンド `12345/UDP`、設定データグラム `12350/UDP`、Simulator 方向には `mode 3` を使用します。

**実際の動作。** `CraneIbisPacketAdapter` はロボット単位65バイトのコマンドを11スロットの715バイト `Ibis` 入力フレームへ包み、`cm4-sim:12345` へ送ります。CM4 simulator が Simulator 向け `mode 3` に変換します。設定データグラムも `cm4-sim:12350` へ送り、同じアダプターが転送します。Simulator への直送アダプターは `match` に配線しません。

### 試合遷移の記録

図の準備・開始・進行・結果保存を、`match-controller` のログで追います。

![試合開始から結果保存まで](aspire-apphost-match-lifecycle.dio.svg)

**利用場面。** CI または DCP `match` のログから、準備・開始・進行・終了のどこまで成立したかを判定します。

**設定例。** 同じ AppHost に起動引数 `--Testing:Mode=match --Testing:MatchReadinessOnly=false` を渡します。試行の所有者・スタックラベルで `match-controller` を特定します。

**実際の動作。** `MatchControllerWorker` は準備通過、確認済み `NormalStart`、審判指令・ステージ・得点・再開、配置の送信・確認・拒否、終端結果を `MATCH_TRANSITION` 構造化行として出します。観測ごとの反復行は出しません。CI は試合終了後まで `docker logs --follow` でこの行を追い、終了後に追従を止め、無害化済み stdout/stderr を成果物に保存します。終端行がなければ失敗扱いです。`status=passed` は `PostGame`、配置確認、終端準備確認のすべてが成立した場合だけです。

## 対戦用設定ファイル

**利用場面。** TIGERs 対戦の初期状態、審判情報受信、試合時間を再現可能にします。

**設定例。** 参照元の版は[固定した Crane 設定](https://github.com/ibis-ssl/crane/tree/af6e0d3dec745415ce060ff5de2042afd3ec5145/docker/match-vs-tigers/config)。各入力の正本は次のとおりです。

| 用途 | ファイル |
| --- | --- |
| Sumatra 審判情報受信 | [simulation_protocol_tigers.xml](../../../Testing/Duck.Testing.AppHost/Fixtures/match/simulation_protocol_tigers.xml) |
| 試合時間 | [ssl-game-controller-match.yaml](../../../Testing/Duck.Testing.AppHost/Fixtures/match/ssl-game-controller-match.yaml) |
| 初期状態 | [state-store-initial.json.stream](../../../Testing/Duck.Testing.AppHost/Fixtures/match/state-store-initial.json.stream) |

**実際の動作。** 初期状態は青・黄チーム名、親善試合種別、停止中の試合状態を固定します。Sumatra はネットワークから `11003/UDP` を受信します。通常試合・延長試合の時間は YAML に置き、実行時には生成しません。Game Controller 設定は `/config/ssl-game-controller.yaml` に読み取り専用で割当て、初期状態は実行 ID ごとの書込み可能な複製を `/tmp/state-store.json.stream` に割当てます。元ファイルは変更しません。#46 の構成試験はコンテナを起動せず割当て先と内容を確認し、#47/#48 が TIGERs・AutoRef・記録資源と Crane・Duck の対戦設定を扱います。

### Linux 向けアプリケーションの配布出力（I81-04A）

**利用場面。** DCP が Linux コンテナ内で Duck、DebugHost、RefereeDriver の .NET 実行物を起動します。

**設定例。** 既存プロジェクトを復元済み依存で発行し、.NET 10 の共有実行基盤を使う配布形にします。OS 固有実行ファイル・実行基盤資材は含めません。

| プロジェクト | 発行物 |
| --- | --- |
| `Tracker/Tracker.RuntimeHost` | `Tracker.RuntimeHost.dll`、対応する `.deps.json` / `.runtimeconfig.json`、`appsettings.json` |
| `Tracker/Tracker.DebugHost` | `Tracker.DebugHost.dll`、対応する `.deps.json` / `.runtimeconfig.json`、`appsettings.json`、`wwwroot/app.css`、`wwwroot/favicon.png` |
| `Testing/Duck.Testing.RefereeDriver.Host` | `Duck.Testing.RefereeDriver.Host.dll`、対応する `.deps.json` / `.runtimeconfig.json`。設定ファイルは要求せず環境変数で渡す。 |

**実際の動作。** 自動検査は各既存プロジェクトを実際に発行し、必要ファイルと .NET 10 の共有実行基盤設定を確認します。ここではイメージ取得・作成・起動、外部成果物の取得、実行中の依存導入、デバッグ資材追加は行いません。

<a id="配布定義"></a>

### Linux 向け通常コンテナの配布定義（I81-04B2）

**利用場面。** AppHost が使う外部イメージと Duck の .NET 実行環境を固定し、検査対象を特定します。

**設定例。** [`linux-image-lock.json`](../../../Testing/Duck.Testing.AppHost/linux-image-lock.json) は固定済み外部イメージ8件と通常用 .NET 基底2件の完全参照、ダイジェスト、`mediaType`、確認済みプラットフォームを記録します。未確認参照は `unverifiedImages` に分け、固定ダイジェストとみなしません。GHCR 3件の `sourceCommit` は公開情報由来で、元ソースとの暗号学的対応までは証明しません。

**実際の動作。** `Tracker.RuntimeHost`、`Tracker.DebugHost`、RefereeDriver は各プロジェクトの Linux 向け発行物をイメージへ配置し、共有 .NET 実行基盤から DLL を起動します。発行物一覧は I81-04A の表、固定版とダイジェストは上記ロックファイルが正本です。外部イメージの取得可能性や実通信はこの配布定義だけでは受入になりません。

| 管理プログラム | 固定基底 | 定義ファイルと入力元 | 実行入口 |
| --- | --- | --- | --- |
| `Tracker.RuntimeHost` | 固定 `mcr.microsoft.com/dotnet/runtime` 参照 | `Tracker/Tracker.RuntimeHost/Dockerfile`。発行先を入力にする。 | `dotnet Tracker.RuntimeHost.dll` |
| `Tracker.DebugHost` | 固定 `mcr.microsoft.com/dotnet/aspnet` 参照 | `Tracker/Tracker.DebugHost/Dockerfile`。発行先を入力にする。 | `dotnet Tracker.DebugHost.dll` |
| `Duck.Testing.RefereeDriver.Host` | 固定 `mcr.microsoft.com/dotnet/aspnet` 参照 | `Testing/Duck.Testing.RefereeDriver.Host/Dockerfile`。発行先を入力にする。 | `dotnet Duck.Testing.RefereeDriver.Host.dll` |

3つの Dockerfile は `COPY . /app` で発行物を配置します。RuntimeHost は `Microsoft.NETCore.App`、DebugHost と RefereeDriver は `Microsoft.AspNetCore.App` を使います。追加デバッグ資材は I81-04B3、AppHost が固定参照を選ぶ接続は I81-05 の範囲です。検査は発行物と固定表を照合しますが、イメージ取得・作成・起動や実行環境での提供成立を証明しません。
