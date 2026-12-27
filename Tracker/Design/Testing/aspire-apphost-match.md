# Docker 内で試合を進める仕組み

[起動構成を選ぶ](aspire-apphost-resources.md) → **Docker での試合** → [停止と回収](aspire-apphost-readiness.md#停止と回収)

対象は `--play-docker-match` と [GitHub Actions の Linux 短縮試合](#github-actions-で短縮試合を実行する)です。Windows で Duck を動かす [`--play-match`](../../../Testing/duck-development-udp-design.md) とは、試合を進めるプログラムも結果の保存先も異なります。

[試合時間や初期状態を変更する](aspire-apphost-match-settings.md#試合の設定ファイル)

## 起動前の確認

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match
```

[起動ツール](../../../scripts/start-duck-simulation.cs) が試合に使うファイルと Docker の接続先を調べます。
不足分の準備を求められたら、表示された計画を確認します。`OK` を入力するまで取得しません。

[起動しないときに確認する入力と接続先](aspire-apphost-match-settings.md#起動しないときに確認する入力と接続先)

## 試合の開始から終了まで

AppHost は [参加サービスごとの証拠](issue114-positive-readiness-tracking.md)を `participant-status.json` に書き込みます。
`match-controller` は参加サービス、Duck のビジョン復号、審判 UDP と API の一致を開始前に確認します。共有ファイルの観測時刻が2秒より古ければ使いません。

![AppHost が準備状態を渡し、試合制御が開始、時計進行、終了を確認して結果を保存する](aspire-apphost-match-lifecycle.dio.svg)

| 図の処理 | 実装 | 確認すること |
| --- | --- | --- |
| 準備 | [`WaitForInitialReadinessAsync`](../../../Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs) | 三つの条件がそろわなければ初期配置と開始指令へ進まない |
| 開始 | [`DriveToActiveAsync`](../../../Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs) | 初期配置後に開始を準備。開始済みなら開始指令を重ねない |
| 進行 | [`ContinueMatchUntilPostGameAsync`](../../../Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs) | ボール配置、時計の進行、前後半の切り替えを監視 |
| 終了 | [`RunMatchAsync` と `PersistAsync`](../../../Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs) | 終了条件と最終状態を照合し、[結果を保存](#試合結果を読む) |

[試合開始と前後半の切り替えが止まる条件](aspire-apphost-match-settings.md#試合開始と前後半の切り替えが止まる条件)

## ボールをどこに置くか

**開始前だけ**ボールと両チーム各11台を配置します。`blueTeamOnPositiveHalf` から自陣を決め、速度を0にします。
試合中の補助で動かすのは **ボールだけ** です。

![別々の場面の例。試合開始時は中央、公式配置では審判が指示した位置を使用](aspire-apphost-match-field.dio.svg)

| 場面 | 配置を送る条件 |
| --- | --- |
| 得点後 | 一方だけが加点し、次の `KICKOFF` が中央からの距離を理由に止まっている |
| 後半開始 | 得点が変わらず、休憩から後半準備に移り、青の `KICKOFF` が中央からの距離を理由に止まっている |
| 公式のボール配置 | 審判 UDP、API、続行状態でチーム・指令・指定点が一致する |
| 審判が停止中に手動でのボール配置を求める | 審判の最新の指令と API が同じ配置先を示すことを再確認したら、ボールだけを指令ごとに一度置く。直前の反則や配置の成否は問わない。再開は審判に任せる |
| 前後半の `PREPARE_PENALTY` | `STOP` 中で次のチームと指定点が一致し、指定点からの距離が再開を妨げている |

## 送信したのに配置が未確認なのはなぜか

下図は、黄への配置指令の後に `DIRECT_FREE` へ進む例です。
**送信は Simulator に対して行い、再開の確認には Game Controller の新しい状態を使います。**

![Game Controller の黄への配置指令から Simulator への送信と次の審判状態による確認まで](aspire-apphost-match-placement.dio.svg)

| 図の処理 | 実装 | 記録 |
| --- | --- | --- |
| 指定点を照合 | [`IsEligibleOfficialPlacement`](../../../Testing/Duck.Testing.RefereeDriver/OfficialBallPlacement.cs) | UDP の mm を m に直して比較。不一致なら送らない |
| ボールを送信 | [`ObserveAsync`](../../../Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs) | 送信前後で同じ Simulator か確認。`sent_unconfirmed` は確認待ち |
| 再開を確認 | [`ConfirmPlacementAsync`](../../../Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs) | 予定したチームの再開、または中立の `FORCE_START` への進行を照合して `confirmed` |

前の配置が未確認でも、同じ段階・得点で観測番号、指令カウンター、時刻が進んだ別の公式指令は再判定します。
新しい送信と所有確認が済むと、古い記録は `superseded`（置き換え）になります。成功とは数えません。

## 試合結果を読む

Windows の一時フォルダにある `duck-aspire-match-results/<stackId>/match-result.json` を開きます。
コンテナ側では `/match-results/match-result.json` です。`match-controller` の `MATCH_TRANSITION` は[状態が変わるたびに出ます](aspire-apphost-match-settings.md#試合経過を記録する条件)。

| 何が起きたか | 結果に残る理由 |
| --- | --- |
| 開始前に準備条件がそろわなかった | `stageReached` は `readiness`。取得できた証拠は `initialReadiness` に残る |
| 監視上限までに `POST_GAME` に到達しなかった | `MATCH_MAXIMUM_TIME_REACHED` |
| 送信したボール配置が未確認のまま残った | `MATCH_BALL_PLACEMENT_UNCONFIRMED` |
| 最後の審判情報・参加サービス・ビジョンがそろわなかった | `MATCH_FINAL_EVIDENCE_MISSING` または個別の理由。取得できた証拠は `finalReadiness` に残る |
| 時計の進行を必須にしたのに前半の時計が進まなかった | `MATCH_IN_PLAY_PROGRESS_MISSING` |

いずれもなければ `passed` です。準備不足や実行中の例外でも、取得できた記録と理由を付けて `failed` の保存を試みます。[開始前の準備不足を記録する試験](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.Tests/MatchControllerWorkerTests.cs#L346-L380)と[終了時の証拠不足を記録する試験](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.Tests/MatchControllerWorkerTests.cs#L528-L559)で、二つの場面を分けて確認します。

## GitHub Actions で短縮試合を実行する

1. [GitHub Actions の試験ページ](https://github.com/ibis-ssl/Duck/actions/workflows/dotnet-test.yml) で `Run workflow` を開き、試すブランチを選びます。
2. 次の値を指定して実行します。[試合時間](../../../Testing/Duck.Testing.AppHost/Fixtures/match/ssl-game-controller-match.yaml)は前後半各45秒、休憩2秒です。試合時計が止まっている間も、実行の監視時間は進みます。

| 入力 | 指定値 | 意味 |
| --- | --- | --- |
| `mode` | `match` | 比較試験ではなく試合を選ぶ |
| `require_full_match` | オン | 開始後の前半時計の進行と `POST_GAME` までの完走を必須にする。オフでは中断しても終了点・記録の検査だけは合格し得る |
| `record_crane` | オフ（既定） | Crane の別録画を止め、試合の再生用データと得点・診断を回収する。オンでは従来の録画を保存し、圧縮に失敗すると未加工の録画も回収する |

実行結果の概要には青・黄の得点、終了・中断の理由、記録と完走の判定が出ます。監視上限の15分に達した試合は完走ではありません。得点を確認できなかった場合は 0 点ではなく「未取得」です。

成果物の一覧から `aspire-full-stack-<実行ID>-<試行番号>` をダウンロードします（保存期間14日）。

| 知りたいこと | 確認する場所 |
| --- | --- |
| 終了・中断時の得点と理由 | `match/match-result.json` の `finalBlueScore`、`finalYellowScore`、`terminationCause`、`failure` |
| 時計が進み、試合が完走したか | `match/full-match-gate.txt` と概要の「時計進行を含む完走判定」。ファイルだけでは時計進行の検査結果は分かりません |
| どの場面で止まったか | `match/match-transitions.stdout.log` と `resource-logs/` |
| 試合終了と記録の確認 | `match/match-005-acceptance.txt`。録画なしで確認が済むと `craneBag=disabled` |
| 試合を再生したい | `match/replay.json`（Crane の別録画がオフのとき）。再生ページに渡すのはこのファイルだけです |

試合が失敗しても、取得済みの結果と診断を回収します。起動前に止まると得点のファイルはありません。機密情報を除去できなかった場合は結果と診断を公開しません。

`replay.json` は、確定した SSL ログの審判情報、カメラ別の観測、追跡結果を受信時刻順にまとめた表示用のデータです。追跡結果は送信元ごとに匿名で区別し、追跡結果がなければ観測だけを表示します。[Duck の試合 MCAP](../DebugHost/match-recording-design.md) とは異なり、記録時の設定を使った再計算には使えません。手動試合から再生ページへの自動登録は行いません。

完走時に最終得点や `POST_GAME` が一致しなければ、再生ファイルを残しません。再生用 JSON の検査（`Check the short match replay`）だけが失敗した場合、ジョブ全体は失敗ですが、得点・完走判定と診断は確認できます。

この試合では Duck のトラッカー出力を UDP 送信しないため、Crane が Duck の出力を使ってプレーしたことの確認には使えません。

## 制限と確認範囲

- `MatchController:ReadinessTimeout` は既定2分です。各準備待ちと開始処理にそれぞれ適用します。
- `MatchController:MaximumDuration` は既定5分です。自動続行を確認して監視を始めた時点から計ります。試合時計とは別で、上限到達だけでは停止指令を出しません。
- `--play-docker-match` は `MatchController:RequireInPlayProgress=true` を渡します。AppHost 直接起動の既定は `false` です。
- [Linux の試合](../../../.github/workflows/dotnet-test.yml)は、終了時のログ、9つのサービスのログ、SSL ログ、コンテナの回収を確認します。Crane の録画を止める場合は起動引数、録画プロセスと保存先を照合します。録画する場合は終了と保存を確認します。
- 時計の進行を必須にした場合、`fullMatchPassed=true` には時計の進行、`POST_GAME`、結果の合格が必要です。[MCAP 録画](../DebugHost/match-recording-design.md)は別の検査です。比較用の `CaptureOn` とは異なり、`Testing:Mode=match` に加え `Testing:MatchRecording:Enabled=true` を指定します。

[実際の通信で別に確認すること](aspire-apphost-match-settings.md#実際の通信で別に確認すること)
