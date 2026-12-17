# Docker 試合の設定と判定条件

[試合の流れに戻る](aspire-apphost-match.md) · [起動構成を選ぶ](aspire-apphost-resources.md)

## 試合の設定ファイル

| 変える内容 | 元ファイル | 読み込まれ方 |
| --- | --- | --- |
| 試合・延長の時間 | [`ssl-game-controller-match.yaml`](../../../Testing/Duck.Testing.AppHost/Fixtures/match/ssl-game-controller-match.yaml) | Game Controller の `/config/ssl-game-controller.yaml` に読み取り専用で割り当て |
| チーム名・親善試合・初期停止状態 | [`state-store-initial.json.stream`](../../../Testing/Duck.Testing.AppHost/Fixtures/match/state-store-initial.json.stream) | 試行ごとに複製し、Game Controller の `/tmp/state-store.json.stream` へ割り当て |
| TIGERs の審判受信 | [`simulation_protocol_tigers.xml`](../../../Testing/Duck.Testing.AppHost/Fixtures/match/simulation_protocol_tigers.xml) | Sumatra が UDP 11003 で受信 |

[参照した Crane の設定](https://github.com/ibis-ssl/crane/tree/af6e0d3dec745415ce060ff5de2042afd3ec5145/docker/match-vs-tigers/config)

## コンテナに入れるファイル

[固定イメージ一覧](../../../Testing/Duck.Testing.AppHost/linux-image-lock.json)には外部8件と .NET 基底2件の参照、ダイジェスト、`mediaType`、対象環境があります。
`unverifiedImages` は固定対象外です。GHCR の `sourceCommit` は公開情報であり、元の実装との一致を保証しません。

各 `Dockerfile` は発行先の内容を `/app` にコピーし、.NET 10 の共有実行基盤から `dotnet` で `DLL` を起動します。
各 `DLL` と同名の `.deps.json` と `.runtimeconfig.json` が必要です。

| `Dockerfile` | 基底 | 起動する `DLL` | 追加の入力 |
| --- | --- | --- | --- |
| [RuntimeHost](../../Tracker.RuntimeHost/Dockerfile) | `dotnet/runtime` | `Tracker.RuntimeHost.dll` | `appsettings.yaml`（実際に読み込む設定）、`appsettings.json`（起動前の存在確認用） |
| [DebugHost](../../Tracker.DebugHost/Dockerfile) | `dotnet/aspnet` | `Tracker.DebugHost.dll` | `appsettings.json`、`wwwroot/app.css`、`wwwroot/favicon.png` |
| [RefereeDriver](../../../Testing/Duck.Testing.RefereeDriver.Host/Dockerfile) | `dotnet/aspnet` | `Duck.Testing.RefereeDriver.Host.dll` | 環境変数で設定 |

配布物の検査は発行内容の確認までです。イメージの取得・起動や実通信は別に確認します。

## 起動しないときに確認する入力と接続先

- **生成物**：[検証手順](../../../.github/workflows/dotnet-test.yml)で生成する CM4 制御実行物、`autoref-game-log-agent.jar`、`crane-launch-overlay` が必要です。RuntimeHost と試合制御の発行物は同じ版の `bin/Release/net10.0/publish` にそろえます。
- **接続先**：`DOCKER_HOST` と `DOCKER_CONTEXT` で上書きしていない専用の端末を使います。`desktop-linux` の接続先は `npipe:////./pipe/dockerDesktopLinuxEngine`、実行環境は Linux/amd64 です。既定の接続先と `Engine ID` が一致しないと起動しません。
- **AppHost に渡す値**：`Testing:IdentityControl:DockerContext` と `Testing:IdentityControl:ExpectedEngineId` で接続先を再確認します。[Docker 接続の診断](aspire-apphost-diagnostics-details.md#docker-への接続を確認する)
- **試合開始時**：`Testing:Mode=match`、`Testing:MatchReadinessOnly=false` で試合制御を起動します。`Testing:Match:RequirePreparedInputs=true` では必要な入力がない場合や空の場合に登録を中止します。`Testing:Match:NeverPullExternalImages=true` が取得を止めるのは外部7イメージだけです。

## 試合開始と前後半の切り替えが止まる条件

開始時は `autoContinue=false` です。`HALT` なら `RESUME_FROM_HALT` 後の新しい `STOP` を待ちます。
初期配置は最初の `NEXT_COMMAND` の前に一度だけです。

| Game Controller の版 | UDP の指令 | UDP の次指令 |
| --- | --- | --- |
| Windows 3.20.3 | `PREPARE_KICKOFF_*` | 同じ色の `PREPARE_KICKOFF_*` |
| Linux 固定版 `e267c58` | `PREPARE_KICKOFF_*` | `NORMAL_START` |

両版とも API の指令・段階・次指令は `KICKOFF` です。対象チーム、試合の段階、得点が新しい審判情報と一致しなければ開始しません。
未開始なら `NORMAL_START` が `ForTeam=UNKNOWN`、`READY_AUTO` で阻害理由がないときだけ送信します。
新しい `NORMAL_START` を確認してから `autoContinue=true` に切り替えます。

前後半の残り時間が負で競技中なら `STOP_GAME`、時間切れで停止中なら前半終了・休憩終了で `NEXT_STAGE`、後半終了で `END_GAME` を使います。
試合制御がこれらを送るのは、UDP と API が一致し、対象操作が `ForTeam=UNKNOWN`、`READY_MANUAL` で阻害理由がない場合です。送信後は新しい状態で遷移を確認します。

### 試合中に `HALT` を解除した後

Windows の標準自動試合（`--play-match`）では、監視が `HALT` 解除直後の短い `STOP` を見逃すことがあります。次に Game Controller が黄のボール配置を指示した場合、次の条件をすべて満たせば解除を確認して監視を続けます。

| 確認すること | 黄の配置を受け入れる条件 |
| --- | --- |
| 審判 UDP の指令 | 解除前と同じハーフで、`BALL_PLACEMENT_YELLOW` の指令番号とパケット時刻がどちらも進んでいる |
| 審判 UDP の黄チーム名 | この試合に設定した黄チーム名と一致する。不一致の観測は使わない |
| UDP と API の一致 | API の指令と試合状態がともに黄の配置を示す。試合段階も UDP と一致する |
| 得点 | UDP と API が青・黄両方の得点を明示し、それぞれ一致する（0対0も可） |
| 観測の鮮度 | UDP の受信、API の読み取り、UDP の送信が、いずれも判定時点の過去5秒以内。未来時刻は受け入れない |

どちらかの得点が欠けた黄配置は、0点とはみなしません。解除を再送せず、同じ指令番号でも新しいパケットで得点がそろえば確認できます。UDP と API が一致しない観測は使いません。同じ番号、別ハーフ、古い送信時刻の黄配置や、配置を観測せずに進んだ直接フリーキックは、解除の確認になりません。

黄配置は解除の確認にだけ使います。`RESUME_FROM_HALT` を再送せず、配置の完了やプレーの再開とも判定しません。無効ゴールの履歴や配置先の座標は、この解除判定の条件ではありません。試合中の `STOP` と青配置、試合開始前に新しい `STOP` を待つ条件は変わりません。

[再現条件と未確認事項](../../../reports/issue232-halt-resume-yellow-placement.md)

## 実際の通信で別に確認すること

初期配置を送った直後から `PREPARE_KICKOFF` の前までに、固定イメージと無改変の Crane で ROS、Game Controller、記録の観測を照合します。
ボールが中央、各11台が自陣の中央円外にあることは送信結果だけでは分かりません。

`NORMAL_START` は競技中のボールや両チームの運動を保証しません。[動作確認](https://github.com/ibis-ssl/Duck/issues/52)では、監督付きの試験で各チームが動けるようになってから10秒以内に初動を一度確認します。
初動がない場合や監視を失った場合は中止し、正規の待機中は計り直しません。終了後は記録側へ `SIGINT` を送り、保存を確認してから当該試行の資源を回収します。

## 試合制御と実装の対応

| 確認点 | 処理 |
| --- | --- |
| [参加サービスの準備状態](../../../Testing/Duck.Testing.AppHost/MatchParticipantStatusProjection.cs) | `MatchParticipantStatusProjection` が共有ファイルに出力。試合開始の直前にも再照合します |
| [初期配置](../../../Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs) | `SendInitialOwnHalfSetupAsync` が最初の停止中に送信します。送信前後に Simulator の所有情報を照合しますが、`SimulatorResponse` だけでは適用を判定しません |
| [開始条件](../../../Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs) | `WaitForNormalStartReadinessAsync` で開始条件を待ち、開始後は `SetAutoContinueAsync` で自動続行を有効にします |
| [新しい公式配置](../../../Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs) | `IsNewOfficialPlacementEpisode` で直前の未確認配置から指令が更新されたか調べます |
| [終了と記録](../../../Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs) | 終了時も監視上限に達した時も `ReadFinalReadinessAsync` が最終状態を読みます。合格結果の保存中に例外が出た場合も、失敗結果の保存を試みます |

## 試合経過を記録する条件

実行 ID と`stackId` のラベルで対象の `match-controller` を特定します。
`MATCH_TRANSITION` が出るのは、準備の完了、開始の確認、指令・段階・得点・再開の変化、配置の送信・確認・拒否、試合の終了時です。同じ観測は繰り返し出力しません。

CI は `docker logs --follow` で終了まで追い、機密情報を除いた標準出力と標準エラーを保存します。結果が成功でも、終端行がなければ検査は失敗します。
