# 起動資源・対戦・配布

## この文書の目的

DCP 経路の資源登録、モード別構成、試合進行と受け入れ条件を説明します。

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
| `debug-host` | 比較時の `Tracker.DebugHost` コンテナ。自身の追跡・UDP送信を無効にし、10020と Duck / TIGERs / ER-Force の11010を受信する。表示・記録・再生をサーバー内で行い、Windows ブラウザーへ画面を返す。 |
| 各資源の準備確認機能 | 対象コンテナ内で UDP を受信し、対象サービス自身の復号件数と新しさを確認する。ホスト上の旧起動管理プログラムの受信数は代用しない。 |

比較モードは任意選択であり、選択した全資源を同じ AppHost 実行で管理する。三つの追跡器の識別と比較契約は[比較デバッグ設計](tracker-comparison-debug-design.md)に従う。Crane は追跡器ではない。対戦用の AI は対戦モードで起動する。

### Windows ホストでの自動試合の資源

- 標準のブリッジ構成と、Windows 上で RuntimeHost を動かす自動試合は区別する。
- [開発用 UDP 転送の全体図](../../../Testing/duck-development-udp-design.md)の Windows ホスト枠と Docker コンテナ枠が対応する配置である。
- [配置案](aspire-simulation-test-environment.md#配置案)の DCP ブリッジ内の Duck とは異なる。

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
| Docker | `tigers-blue` | 青 TIGERs の対戦 AI | `--play-match` で登録。`Tracker` 専用の受動観測器とは別資源。 |
| Docker | `autoref-tigers` | 対戦用の自動審判 | `--play-match` で登録。 |
| Docker | `vision-viewer` | 試合中の視覚・追跡・審判情報の表示 | `--play-match` で登録する表示用資源。 |
| Docker | `tracker-tigers`、`tracker-erforce` | TIGERs と ER-Force の受動追跡出力。各自の専用 UDP ポート `11011`、`11012` を使い、対戦 AI や審判制御は行わない。 | `--play-match` の観測用資源。 |

- ここでいう「9参照」は、[Windows 試合の準備確認](../../../Testing/README.md#windows-の開発用試合を起動)で照合するイメージ参照の総数である。9つのイメージ使用サービスが共有する異なる外部イメージ参照8件（`tigers-blue` と受動観測器 `tracker-tigers` が同じ参照を共有）に、転送イメージの構築に使う固定 .NET 基底イメージ1件を加える。転送サービス自体は発行物から構築され、9つのイメージ使用サービスには含まれない。
- `[--play-match の登録と分岐](https://github.com/ibis-ssl/Duck/blob/8451d9d4b5c207d443bdb4a74364490f8ecaf8c4/Testing/Duck.Testing.AppHost/Program.cs#L1090-L1135)`、[Windows 試合の追加資源](https://github.com/ibis-ssl/Duck/blob/8451d9d4b5c207d443bdb4a74364490f8ecaf8c4/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatchInputs.cs#L89-L139)、[対戦資源の登録条件](https://github.com/ibis-ssl/Duck/blob/8451d9d4b5c207d443bdb4a74364490f8ecaf8c4/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L346-L445)を区別して参照する。通常の DCP `Testing:Mode=match` では `ssl-log-recorder` と、準備確認専用でない場合の `match-controller` も追加される。この構成は Windows ホストの `--play-match` と同一ではない。
- #241 の固定実機記録はその時点で検査・取得した9参照と結果を示す履歴であり、今後の既定資源表として読むものではない。現在の登録条件は上表と実装箇所の参照に従う。

### Windows Docker Desktop からの準備済み DCP `match`

これは前節の Windows ホスト `RuntimeHost`（`--play-match`）経路とは別の起動である。DCP の Linux コンテナによる対戦資源を Windows から起動する場合だけ、次の準備条件を使う。

| 段階 | 確認・処理 | 不成立時 |
| --- | --- | --- |
| 入力を準備 | [既存の検証手順](../../../.github/workflows/dotnet-test.yml)に従い CM4 制御実行物、`autoref-game-log-agent.jar`、`crane-launch-overlay` を生成する。RuntimeHost と試合制御用実行物は同じ版から `Release` 発行し、AppHost が読む各 `bin/Release/net10.0/publish` に置く。固定イメージの参照は [一覧](../../../Testing/Duck.Testing.AppHost/linux-image-lock.json)に従う。空ファイルで代用しない。 | 起動前に生成・発行を完了する。準備物の欠落は実行時に補わない。 |
| Docker 接続を照合・引き渡す | 専用端末で `DOCKER_HOST` と `DOCKER_CONTEXT` の上書きがないこと、`desktop-linux` の接続先が `npipe:////./pipe/dockerDesktopLinuxEngine`、実行対象が Linux/amd64 であることを確認する。明示した接続先の ID と端末既定の接続先／ID も照合する。確認した値を同じ AppHost 起動プロセスへ `Testing:IdentityControl:DockerContext=desktop-linux` と `Testing:IdentityControl:ExpectedEngineId=<照合済み接続先 ID>` として渡す。AppHost はこの値を使って接続先と ID を再確認し、明示設定を識別ブリッジの選択にも使う（[解決処理と選択条件](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.AppHost/Program.cs#L205-L227)、[ブリッジ選択](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.AppHost/Program.cs#L860-L865)）。 | 起動しない。接続設定を変更せず、正しい接続先の新しい端末で確認し直す。 |
| 対戦モードを選択 | `Testing:Mode=match`、`Testing:MatchReadinessOnly=false`、`Testing:Match:NeverPullExternalImages=true`、`Testing:Match:RequirePreparedInputs=true` をこの AppHost 起動プロセスだけに明示する。 | いずれかの入力・条件が満たせなければ起動前に失敗させる。 |

`NeverPullExternalImages` が取得を抑止する対象は固定一覧の外部7イメージだけで、AppHost 発行物は別に準備する。`RequirePreparedInputs` は必要ファイルの存在と空でないことをコンテナ登録前に確認する。どちらも明示設定時だけ働き、通常起動と CI の既定値を変えない。準備後はリポジトリ最上位から `dotnet run --no-build --no-restore --project Testing/Duck.Testing.AppHost/Duck.Testing.AppHost.csproj` を実行し、同じ実行の識別子、試合状態、結果、録画、ログ、所有資源の回収結果を記録する。

### 試合の開始・配置・終了

[全体設計の試合開始確認](aspire-simulation-test-environment.md#試合開始の確認)に対応する。AppHost は対戦資源を登録し、参加資源の準備状態を出力する。コンテナ内の `MatchControllerWorker` がその証拠を使って準備を照合し、Game Controller を操作して結果を保存する。

| 設定 | 対戦への影響 |
| --- | --- |
| `Testing:Mode=match` | DCP 経路の対戦資源を登録する。 |
| `Testing:MatchReadinessOnly=false`（既定） | `match-controller` を登録する。`true` では登録を省き、準備確認だけを行う。 |
| `MatchController:ReadinessTimeout`（既定2分） | 参加資源、Duck の視覚入力、API と審判情報の一致を順に待つ。各待機に個別の期限を設ける。開始処理にも同じ長さの別の期限を設ける。 |
| `MatchController:MaximumDuration`（既定5分） | `autoContinue=true` の確認後、`ContinueMatchUntilPostGameAsync` が監視を始める時点から適用する。 |

開始前の UDP `command` は両版とも対象チーム別の `PREPARE_KICKOFF_BLUE` または `PREPARE_KICKOFF_YELLOW` である。異なるのは `next_command` の版別表現で、API 側は同じ新しい `KICKOFF` 状態を要求する（[準備照合](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L407-L444)）。

| Game Controller | UDP `command` | 新しい審判情報の `next_command` | 同じ新しい API 観測に必要な `KICKOFF` 条件 |
| --- | --- | --- | --- |
| Windows 3.20.3 | 対象チーム別 `PREPARE_KICKOFF_*` | `PREPARE_KICKOFF_*`（UDP `command` と同色） | `command` / `phase` が `KICKOFF`、`nextCommand=KICKOFF` とチーム、`commandForTeam`、`phaseForTeam` が対象チームと一致し、段階と両チームの得点が UDP 観測と一致する。 |
| Linux 用固定版 `e267c58` | 対象チーム別 `PREPARE_KICKOFF_*` | `NORMAL_START` | 同上。API の次指令は対象チームの `KICKOFF`。 |

組合せが不一致、古い、または対象チーム・得点が違う場合は開始しない。どちらの版でも API の `ContinueActions` に `Type=NORMAL_START`、`ForTeam=UNKNOWN`、`State=READY_AUTO` があり、阻害理由がない場合だけ `NORMAL_START` を一度送信する。新しい `NORMAL_START` の受信を開始確認とする（[送信条件](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L336-L372)）。

![DCP 対戦の開始・進行・終了](aspire-apphost-match-lifecycle.dio.svg)

[図のファイルを開く](aspire-apphost-match-lifecycle.dio.svg)

| 図 | 処理 | 判定と結果 |
| --- | --- | --- |
| 1 | [`Program.cs`](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.AppHost/Program.cs#L1148-L1180) / `MatchParticipantStatusProjection` | AppHost が対戦資源を登録し、参加資源の状態を共有先の `participant-status.json` に出力する。 |
| 2 | `WaitForInitialReadinessAsync`（[初期確認](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L91-L107)） | 参加資源の新しい状態、Duck の `/health/vision`、Game Controller API と審判情報の一致を待ち、開始直前に再照合する。証拠がそろわなければ 8 へ進む。 |
| 3 | `RunMatchAsync` / `DriveToActiveAsync`（[開始処理](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L332-L374)） | `autoContinue=false` を確認する。初期 `STOP` を使うか、`HALT` なら `RESUME_FROM_HALT` で新しい `STOP` を確認する。最初の `NEXT_COMMAND` の前に `SendInitialOwnHalfSetupAsync` で一度だけ初期配置する。 |
| 4 | `WaitForNormalStartReadinessAsync` / `SetAutoContinueAsync`（[開始条件](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L336-L430)、[自動続行の確認](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L376-L380)） | 版別の UDP 表現と API の状態・段階・対象チーム・得点を照合する。未開始なら `READY_AUTO` と阻害理由なしを確認して `NORMAL_START` を送り、新しい審判情報で確認する。すでに開始済みなら重ねて送らない。その後 `autoContinue=true` を設定し、確認する。送信・確認の例外は 8 で `failed` の保存を試みる。 |
| 5 | `ContinueMatchUntilPostGameAsync`（[続行処理](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L544-L710)、[`READY_MANUAL` 照合](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L742-L755)、[段階選択](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L836-L887)） | [球配置の詳細](#球配置の詳細)を処理しながら監視する。現在の API・審判情報が一致し、選択した操作の `ForTeam=UNKNOWN` / `READY_MANUAL` と阻害理由なしを確認できた場合だけ操作する。前半または後半の残り時間が負で `Running` の場合は先に `STOP_GAME` を送る。段階の時間が切れた停止状態では、前半終了と前後半の休憩終了で `NEXT_STAGE`、後半終了で `END_GAME` を送る。操作後の新しい審判状態で遷移を確認する。 |
| 6 | `ReadFinalReadinessAsync`（[最終証拠](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L110-L134)、[終了判定](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L413-L422)） | `POST_GAME` 到達時も上限到達時も、最終審判情報に対応する API・参加資源・視覚入力の証拠を読み取る。試合全体の監視上限では監視を終了し、停止指令は送らない。 |
| 7 | `RunMatchAsync` / `PersistAsync`（[結果保存](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L424-L433)） | 上限前の `POST_GAME`、完全な最終証拠、試合中の未確認配置なしをすべて満たせば `passed` を保存する。保存中に例外が出れば 8 で `failed` の保存を試みる。 |
| 8 | `PersistAsync`（[例外時の保存](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L435-L447)） | 準備不足、開始条件の不一致や期限切れ、実行中の例外、試合時間上限または最終判定の不成立では、取得済みの証拠と理由を付けて `failed` の保存を試みる。7・8 とも保存先は `/match-results/match-result.json`。 |

#### 球配置の詳細

主図の 3 は試合前の一括配置、5 は試合中の球だけの配置を呼ぶ。配置要求は同じ所有 Simulator の `10300/UDP` に送る。

![DCP 対戦の球配置](aspire-apphost-match-placement.dio.svg)

[図のファイルを開く](aspire-apphost-match-placement.dio.svg)。原寸はファイル画面で `Raw` を開く。

| 図 | 処理 | 条件と結果 |
| --- | --- | --- |
| A | `SendInitialOwnHalfSetupAsync`（[Simulator 所有照合と初期配置](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L246-L264)） | 3 の `STOP` にある `blueTeamOnPositiveHalf` から自陣を決め、球を中央、青・黄各11台を自陣側に置き、速度を0にする。送信前後で Simulator の所有識別を照合する。送信結果と `SimulatorResponse` は診断記録であり、配置の適用は実観測で確認する。正常に戻った後は主図 3 で `NEXT_COMMAND` を送って 4 へ進む。 |
| B | `ObserveAsync`（[選択と送信](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L266-L365)） | 5 の新しい UDP・API・続行状態を照合する。下表の条件と Simulator の所有識別がそろえば球だけを送り、`sent_unconfirmed` を記録する。不一致なら送らない。 |
| C | `ConfirmPlacementAsync`（[新しい観測による確認](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L675-L840)） | 同じ Simulator に対する新しい一致観測で確認する。未確認なら監視を続ける。監視が終了した時点で未確認の配置が残っていれば、主図 6 で最終証拠を読んで 8 へ進む。 |
| D | `IsNewOfficialPlacementEpisode`（[後発配置の条件](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs#L661-L674)） | 未確認の公式球配置と同じ段階・得点で、観測番号・指令カウンター・時刻が進んだ別の公式球配置だけを再判定する。B の照合と送信、送信後の所有照合を通過した時点で旧記録を `superseded` とし、新しい配置の確認を待つ。 |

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

#### 統合版の対戦受入

Linux フル試合 CI は[既存の検証設定](../../../.github/workflows/dotnet-test.yml)で `mode=match` と `require_full_match=true` を明示する。`NORMAL_START` 後の審判時計の進行、`POST_GAME`、合格結果を確認し、全9資源のログ、SSL ログ記録と Crane の試合記録の確定保存、所有資源の回収と全検査の成功を保持する。`POST_GAME`、進行証拠、合格結果がそろった場合だけ `fullMatchPassed=true` とし、時間上限による終了は未完走として記録する（[フル試合判定](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/.github/workflows/dotnet-test.yml#L1899-L1932)）。この CI 判定は試合 MCAP の生成・検証を含まない。

試合 MCAP は別の受入条件である。生成には `Testing:MatchRecording:Enabled=true` を `Testing:Mode=match` とともに明示し（[録画設定の検査と登録](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.AppHost/Program.cs#L717-L727)、[録画先の設定](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Testing/Duck.Testing.AppHost/Program.cs#L1124-L1132)）、生成後の検査・単一 MCAP・通常再生・記録条件での再計算は[課題 #177 の録画設計](../DebugHost/match-recording-design.md)を正本とする。`require_full_match=true` 単独では録画を有効化せず、比較時の `CaptureOn` 保存物や RefereeDriver の診断応答・ログとも別の契約である。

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
- Crane のロボット単位65バイトコマンドを `CraneIbisPacketAdapter` が11スロット715バイトの `Ibis` 入力フレーム に包んで `cm4-sim` の12345番へ送り、CM4 simulator が Simulator 向け `mode 3` 形式に変換する。
- Crane の設定用データグラム は同じアダプターが `cm4-sim` の12350番へ転送する。
- Simulator への直送アダプターは `match` の配線に使わない。

### 試合遷移の記録

- `MatchControllerWorker` は 準備確認の通過、確認済み `NormalStart`、審判指令・ステージ・得点・再開 の変化、ボール配置の送信・確認・拒否、および実際に保存した終端結果を `MATCH_TRANSITION` 構造化行として出す。
- 観測確認ごとの繰り返し行は出さない。
- CI は `docker logs --follow` を使い、当該 run の所有者・スタック識別ラベルで一意に特定した `match-controller` のこの行だけを実行中の CI ジョブログへ流す。
- ログ追従は試合終了後の後片付けで停止し、全資源の無害化済み標準出力・標準エラーは既存成果物に保存する。
- 終端遷移行が成果物にない場合は試合判定を失敗させ、成功に見せない。
- `status=passed` は `PostGame` 到達、ボール配置処理の確認、終端の準備確認のすべてを通過した結果にだけ付ける。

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
- イメージ一覧を確認できない参照は `unverifiedImages` に分離し、固定済みダイジェスト として扱わない。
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
