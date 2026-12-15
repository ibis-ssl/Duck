# Docker 内で試合を進める仕組み

[起動構成を選ぶ](aspire-apphost-resources.md) → **Docker での試合** → [停止と回収](aspire-apphost-readiness.md#停止と回収)

対象は `--play-docker-match` です。Windows で Duck を動かす [`--play-match`](../../../Testing/duck-development-udp-design.md) とは、試合を進めるプログラムも結果の保存先も異なります。

[試合時間や初期状態を変更する](aspire-apphost-match-settings.md#試合の設定ファイル)

## 起動前の確認

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match
```

[起動ツール](../../../scripts/start-duck-simulation.cs) が試合に使うファイルと Docker の接続先を調べます。
不足分の準備を求められたら、表示された計画を確認します。`OK` を入力するまで取得しません。

[起動しないときに確認する入力と接続先](aspire-apphost-match-settings.md#起動しないときに確認する入力と接続先)

## 試合の開始から終了まで

AppHost が各サービスの状態を `participant-status.json` に書き込みます。
以降は `match-controller` が Game Controller から審判指令を受け、制御 API の状態と照合します。

![AppHost が準備状態を渡し、試合制御が開始、時計進行、終了を確認して結果を保存する](aspire-apphost-match-lifecycle.dio.svg)

| 図の処理 | 実装 | 確認すること |
| --- | --- | --- |
| 準備 | [`WaitForInitialReadinessAsync`](../../../Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs) | 参加サービス、Duck のビジョン復号、審判 UDP と API の一致 |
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
| Windows の自動試合で両チームが同じ場外の配置に失敗 | 最初の配置送信後、審判が `STOP` 中も同じ地点への手動配置を求め、位置が理由で再開できないと再確認したら、ボールだけを一度置き直す。再開は審判に任せる |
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
| 監視上限までに `POST_GAME` に到達しなかった | `MATCH_MAXIMUM_TIME_REACHED` |
| 送信したボール配置が未確認のまま残った | `MATCH_BALL_PLACEMENT_UNCONFIRMED` |
| 最後の審判情報・参加サービス・ビジョンがそろわなかった | `MATCH_FINAL_EVIDENCE_MISSING` または個別の理由 |
| 時計の進行を必須にしたのに前半の時計が進まなかった | `MATCH_IN_PLAY_PROGRESS_MISSING` |

いずれもなければ `passed` です。準備不足や実行中の例外でも、取得できた記録と理由を付けて `failed` の保存を試みます。

### 制限と確認範囲

- `MatchController:ReadinessTimeout` は既定2分です。各準備待ちと開始処理にそれぞれ適用します。
- `MatchController:MaximumDuration` は既定5分です。自動続行を確認して監視を始めた時点から計ります。試合時計とは別で、上限到達だけでは停止指令を出しません。
- `--play-docker-match` は `MatchController:RequireInPlayProgress=true` を渡します。AppHost 直接起動の既定は `false` です。
- [フル試合の CI](../../../.github/workflows/dotnet-test.yml) は `Testing:Mode=match` と `require_full_match=true` を指定し、時計の進行、終了、結果に加え、終端ログ、9資源のログ、SSL ログ、Crane の記録と資源回収も調べます。
- `fullMatchPassed=true` には、時計の進行と `POST_GAME` と合格結果のすべてが必要です。[MCAP 録画](../DebugHost/match-recording-design.md)は別の検査です。比較用の `CaptureOn` とは異なり、`Testing:Mode=match` に加え `Testing:MatchRecording:Enabled=true` を指定します。

[実際の通信で別に確認すること](aspire-apphost-match-settings.md#実際の通信で別に確認すること)
