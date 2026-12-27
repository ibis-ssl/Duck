# Issue #237 Windows 得点差終了の隔離検証

同じ Windows 隔離試合で、製品の得点差終了と、終了後の Vision・Tracker・Crane の通信を検証する。通常試合は従来の入口を使う。実測結果は[得点差終了の送信記録](../reports/issue-237-guarded-send-evidence.md)にまとめる。

## 試験の境界

- 環境変数 `DUCK237_SCORE_VERIFICATION=1` を設定して検証専用分岐を選ぶ。標準の `--play-match` では、[WindowsDevelopmentMatch](Duck.Testing.AppHost/WindowsDevelopmentMatch.cs) が `SetAutoContinueAsync(true)` の成功を記録してから継続処理に入る。検証では固定 GC 3.20.3 の実効 `autoContinue=false` を読み取り、隔離試合の準備担当だけが管理操作を行う。
- GC・中継・CM4 が単一の Run ID に属することを、owner・stack・Run・Compose ラベル、固定イメージ ID、ループバック公開先で照合する。既存の `HasOwnedContainerLabels` と同じ所有条件を使う。欠落、複数の一致、別 Run、期限切れでは管理操作を停止する。
- GC の公式 API で、中立の前半開始前 STOP・0–0 から後半に移す。新しい後半 HALT を確認し、中立 STOP を要求する。新しい後半 STOP と正の残り時間を確認した後、黄8、青10の順に設定する。各操作直前に所有と実効設定を確認し、審判 UDP と新しい API 応答の段階・指令・カウンター・得点・時計の整合を再確認する。取得時刻から審判 UDP のタイムスタンプを引いた値は −100 ms 以上、1秒以下とし、API 応答の取得からも1秒以内に照合する。次段階を確定できない場合は停止する。
- 準備側の書き込みは後半移行、中立 STOP、2件の得点更新の計4操作。書き込みの終了後、同じ Run の新しい後半 STOP・10–8・正の時計と有効な中立 END_GAME 候補を製品側で再確認し、既存の [ContinueMatchUntilPostGameAsync](Duck.Testing.RefereeDriver/RefereeDriver.cs) に引き渡す。引き渡し通知は Run の識別に使い、GC の実状態は API と UDP で確かめる。製品側では既存の時計満了優先、送信直前の再確認、重複防止を使う。

AppHost は、得点検証時に同じ Docker Engine と所有確認済みの中継コンテナの完全 ID に結び付けた[審判 UDP の読み取り専用セッション](Duck.Testing.AppHost/WindowsScoreRefereeSession.cs)を一度開く。各要求の後に受信した新しいパケットを GC の API と照合する。中継は Linux で UDP を受信した UTC の ticks と Base64 本文を一行で返す。AppHost と準備クライアントは時刻と本文を分離し、時刻欠落・不正な時刻・本文を拒否する。AppHost は Linux の受信 UTC を診断へ記録し、審判パケット自身の時刻を使う鮮度判定とは区別する。切断や要求 ID の不一致が起きたセッションは使用を打ち切る。準備クライアントの操作と通常試合の起動手順は従来どおり。

## 受入条件

1. オフライン回帰で、有効な10–8では製品の送信境界で成功した END_GAME 1回と新しい POST_GAME を確認する。10–9・候補なしの対照では終了要求0回、別 Run・異なる所有・古い UDP・API 不一致の対照では管理操作と終了要求0回を確認する。時計満了時は既存の時計終了が優先される。
2. 隔離実測では、同一 Run の製品終了理由 `ScoreDifference`、製品が正常に書き込んだ実 END_GAME 1回、GC が発行した新しい POST_GAME をそれぞれ記録する。送信の成否や回数が観測できない場合は未確認とする。模擬での回数は実測と分けて記録する。
3. 得点のみを確認する場合の検証範囲は score-only。結果 JSON に `verificationScope: "score_only"` と `postGameTransport: "not_verified"` を記録する。終了後の Vision・Tracker・Crane 通信は未検証として別に扱う。
4. 対象コミット、Run ID、固定イメージ ID、各操作と観測の UTC 時刻、終了結果、当該 Run が作成した資源の片付け結果を保存する。#128 の正式受入は別に扱う。

診断 `9819708393bddd826830775643984d92c0e930d2` の Run150953Z は得点差終了、新しい POST_GAME、後続通信の先例で、実 END_GAME の送信回数は未観測だった。公開基点の標準試行 Run185815Z は設定 ACK まで確認した記録で、POST_GAME は未確認だった。#237 の受入証拠は検証専用入口で採る。

## 同じ試行で終了後通信まで確認する

第1端末で、起動前に `$env:DUCK237_POST_GAME_TRANSPORT = "1"` も指定する。得点確定時の STOP と新しい POST_GAME のチーム・審判送信元を照合し、同じ所有コンテナで終了後の Vision → ibis Tracker → Crane → 次の Vision を順に観測する。

ER-Force の周期配信では、Detection の受理、周期出力の確定、公式 UDP の送信成功を区別する。HTTP 診断の `trackerOutput` では次の値を使う。

| フィールド | 意味と使い方 |
| --- | --- |
| `latestFrameNumber`、`lastFrameReceivedAt` | 周期出力のフレーム番号と周期処理時刻。過去の観測を使った再送でも進む |
| `lastAcceptedDetectionReceivedAt` | 送信成功した出力の周期確定前に、同世代で最後に登録した Detection の受信時刻。新規観測の判定に使う |
| `latestPublishedFrameNumber`、`lastPublishedAt` | 現世代で公式 UDP 送信が成功したパケット番号と、送信完了直後の Windows 時刻。UDP 無効・送信失敗・世代変更時は空欄 |
| `publishSuccessCount` | 公式 UDP 送信の累積成功件数。どのフレームをいつ送ったかは上の送信成功番号・時刻で確認する |

終了後の最初の HTTP 観測では、生 Vision の受信件数と配信件数が前進したことを確認する。生 Vision の最終受信時刻、同世代で登録した Detection の受信時刻、公式 UDP の送信成功時刻がすべて観測開始より後、読み取り時刻以前にあることも確認する。Linux で受信した ibis の2つの公式パケットは、名前と UUID が ibis であり、公式パケットのタイムスタンプは有限の正の値から厳密に前進し、番号も厳密に前進することを確認する。番号の照合には、最初の HTTP の送信成功番号を下限とし、後続 Vision の HTTP の送信成功番号を上限とする。すなわち、最初の送信成功番号 ≤ 1番目の受信番号 < 2番目の受信番号 ≤ 最後の送信成功番号とする。Crane の有効なボール・ロボットの Tracker 観測を含む WorldModel で、同一単調時計上の新しい受信・解析・公開を照合し、後続 Vision の前進を確認する。WorldModel の表示だけは受信の証拠に含めない。

結果の `verificationScope` は `score_and_post_game_transport`。通信まで合格した場合は `postGameTransport: "verified"` と `postGameTransportEvidence` に時系列・配信元を保存する。結果 JSON では、HTTP 診断の各フィールド名を camelCase で記録する。試行後は第1端末で `Remove-Item Env:DUCK237_POST_GAME_TRANSPORT` を実行する。

## AppHost の引き渡し契約

検証専用分岐は Windows の標準入口に環境変数 `DUCK237_SCORE_VERIFICATION=1` を明示した場合に有効。結果は `windows-score-verification-result.json` に保存する。AppHost は所有とループバック公開の照合後に、当該 Run ディレクトリへ `final-transport-ready.json` を原子的に発行する。

準備クライアントは、許可された4操作と最後の UDP/API・操作候補の照合を完了する。書き込み用 WebSocket の正常クローズを受信して破棄した後、同じディレクトリへ次の項目を持つ `score-preparation-complete.json` を一時ファイルから原子的に移動する。既存マーカーは保持する。

- `runId` と `sourceCommit` は READY の値。
- `readyPacketTimestamp` は READY の `packetTimestamp`。
- `preparedPacketTimestamp` と `commandCounter` は、最後の得点更新後に一致を確認した UDP の値。

AppHost は引き渡しマーカーの値を照合に使い、所有と実効設定を再確認してから新しい観測を読む。クライアントは排他的な Run 内ロックを確保して操作する。既存マーカーや先行クライアントがあれば管理操作前に停止する。正常クローズと発行時の最終観測の鮮度がそろった場合だけマーカーを発行する。

## オフライン確認と隔離実測の入口

リポジトリルートから、固定 Proto と既存 NuGet キャッシュを使ってビルドする。

```powershell
$client = 'Testing/Duck.Testing.WindowsScorePreparation/Duck.Testing.WindowsScorePreparation.csproj'
dotnet restore $client --source "$env:USERPROFILE\.nuget\packages" -p:NuGetAudit=false
dotnet build $client --no-restore
$dll = 'Testing/Duck.Testing.WindowsScorePreparation/bin/Debug/net10.0/Duck.Testing.WindowsScorePreparation.dll'
dotnet $dll --mock
```

隔離実測は別途承認された試行に限る。同一コミットで clean な作業木、固定 Proto・specs、既存5イメージの ID とプラットフォーム、他の試合・Viewer・待受との競合なしを確認する。共通の UTC 開始時刻と正確な HEAD を控え、第1端末で以下の検証入口を起動する。

```powershell
$commit = git rev-parse HEAD
$startedUtc = [DateTime]::UtcNow.ToString('o')
$env:DUCK237_SCORE_VERIFICATION = '1'
dotnet run --file scripts/start-duck-simulation.cs -- --play-match --half-seconds 45
```

第2端末も同じ作業木を使う。第1端末から `$commit`、`$startedUtc` を転記し、`$dll` を上記と同じパスで定義して直ちに起動する。

```powershell
dotnet $dll --discover 'artifacts/duck-simulation' $startedUtc $commit
```

準備クライアントの全体期限はコンテナ探索の開始から100秒。3資源を発見した後も、この期限内で同じ Run の READY を待つ。READY の Run・コミット・鮮度・接続先を照合してから、得点準備に最大25秒を割り当てる。全体期限の残りが短い場合はそちらを優先する。期限、所有違い、状態未確認、閉鎖失敗や競合で停止した場合は、当該 Run の状態を保持して証拠を保存する。

成功を評価する際は同じ Run の READY、完了マーカー、AppHost の結果 JSON、GC の終了観測を照合する。合格条件は `ScoreDifference`、新しい `POST_GAME`、END_GAME の `send_completed_locally` 1件と結果不明0件、選択した `verificationScope` と `postGameTransport` の一致。第1端末の `DUCK237_SCORE_VERIFICATION` は試行終了後に `Remove-Item Env:DUCK237_SCORE_VERIFICATION` で解除する。

## 結果 JSON と試行資源の片付け

結果 JSON の `$.guardedSends` は再照合付き送信の結果。各要素の `commandName` が `END_GAME` のものを抽出し、`localSendOutcome` が `send_completed_locally` の件数1、`_outcome_unknown` で終わる値の件数0を確認する。`resultAtUtc` はローカルの送信結果を記録した時刻。終了理由と POST_GAME は同じ結果の `termination` で照合する。

送信見送り時は、検証結果の `scoreGuardRejection` で最初に見送った `stage`（段階）と `reason`（理由）を確認する。`windowElapsedMs` は該当する500ミリ秒の照合区間の開始から判定までの実測時間。例えば `score_sample / deadline` は、期限内に得点の照合が完了しなかったことを示す。観測値が空欄のときは UDP 欠落や API 不一致の有無を未確定とする。実際の送信回数は `guardedSends` で確認する。

終了後の照合と片付けは、両プロセスの終了を確かめてから FA780 の `desktop-linux` コンテキストで行う。同じ Run の結果 JSON の `preflight.engineId` と `docker --context desktop-linux info --format '{{.ID}}'` の Engine ID が完全一致する場合だけ作業を進める。照合時刻、コンテキスト、両方の ID、コマンドの終了コードを証拠に記録する。結果 JSON や ID の欠落・空値・読取失敗・不一致の場合は中断して残存を未確認とする。片付け直前と残存の再確認前にも同じ照合を行う。

起動時に確定した Run ID と Compose プロジェクトで、停止済みコンテナを含む残存資源を列挙する。

```powershell
docker --context desktop-linux ps -a --no-trunc --filter "label=duck.aspire.run=$runId" --filter "label=com.docker.compose.project=$project"
docker --context desktop-linux network ls --no-trunc --filter "label=com.docker.compose.project=$project"
docker --context desktop-linux volume ls --filter "label=com.docker.compose.project=$project"
```

必要に応じて `docker --context desktop-linux container inspect`、`docker --context desktop-linux network inspect`、`docker --context desktop-linux volume inspect` で ID または名前とラベルを確認し、列挙結果を保存する。ネットワークとボリュームは起動時に当該 Run 専用と確認した識別子に照合する。片付けが必要な場合は、確認済みの資源だけを `docker --context desktop-linux container stop`、`docker --context desktop-linux container rm`、`docker --context desktop-linux network rm`、`docker --context desktop-linux volume rm` の該当コマンドで個別に処理する。帰属未確定の資源は記録して保持する。Engine ID の再照合後に上記の列挙を繰り返し、終了コードと残存の有無を記録する。列挙失敗時は残存を未確認とする。

検証ランチャーは起動時に取得した Engine ID を `verification-docker-engine-id.txt` に記録し、AppHost の preflight に渡す。失敗時回収でも同じ Engine ID が読めることを確認し、変更コマンドの直前に再照合する。

結果 JSON の `status: "passed"` は選んだ検証範囲（得点差終了、または得点差終了と終了後通信）の合格を表す。`cleanupEvidenceRequired: true` は片付けの証拠が別途必要であることを示す。試行全体の合格にはランチャー終了コード0、同じ Engine ID、当該 Run 専用資源の残存0件をそろえる。Engine 不一致・読取失敗では片付けを中断し、試行全体を不合格とする。

得点差終了の実 JSON では、`termination.cause == 1`（ScoreDifference）、`termination.lastSnapshot.stage == 13`（固定 GC Proto の POST_GAME）、`termination.lastSnapshot.packetTimestamp > scoreVerificationBaselinePacketTimestamp` を確認する。最後の値は、製品の継続処理に渡した後半の得点確定 STOP の UDP タイムスタンプとの比較である。両方の単位はマイクロ秒。欠測や同値は不合格とする。

通常試合がキックオフから始まるのに対し、得点検証は照合済みの後半 STOP を継続処理に渡した時点で始まる。得点結果の `scoreHandoffAccepted` がこの境界を記録する。引渡し前の失敗は MCAP の `match_start_failed`、引渡し後の得点検証・終了後通信の失敗は `match_failed` として照合する。

ER-Force 方式では、RuntimeHost の `latestPublishedFrameNumber` と `lastPublishedAt` は、同じ受信世代で公式 UDP 送信が成功したフレームと、送信呼び出しが戻った直後の Windows 時刻を示す。この出力の周期確定時点で、同世代の Detection 受理に最後に成功したパケットの受信時刻を `lastAcceptedDetectionReceivedAt` に保持する。終了後の新規観測には境界を越えた受理が必要となる。棄却 Detection と同居する Geometry の登録や、過去の観測を使った周期再送は、新規観測に数えない。UDP 無効・送信失敗・世代変更時は空欄とする。Linux 側の ibis 受信と Crane 適用は後段の独立した証拠で照合する。

## 明示停止と失敗時回収

`--stop-persistent --stack-id <Run ID>` で検証 Run を明示停止する場合は、記録の Engine ID とローカル Docker Desktop の接続先を照合する。Run の資源をすべて確認した後、コンテナとネットワークを完全 ID で個別に削除し、同じ Engine で残存を確認する。所有が確定しない資源や他の接続先があれば、最初の削除前に中断する。個別操作を使い、既存の Compose マニフェスト、イメージ、ボリュームを保持する。

自動生成された `local-<UTC時刻>-<32桁GUID>` 形式の ID は検証セッション専用として予約する。起動時の環境変数を解除した後も、通常の永続停止と区別する。永続スタックには別の名前を指定する。別の作業木などで Engine ID 記録が見つからない場合は停止を拒否し、Docker の状態を保持する。

Engine ID の不一致または取得不能で AppHost が down を拒否した場合は、終了コード42を同じ Run のランチャーへ返す。ランチャーは当該 Run の自動回収を中止する。元の Engine が復旧した場合も、試行を不合格として証拠を保存し、手動の同一 Engine・所有照合に従って回収を判断する。

AppHost の非ゼロ終了やランチャー例外の後は、記録された Run・Compose プロジェクトに対して上記の手動回収手順を使う。AppHost が自動で片付ける場合も、停止済みを含む Compose コンテナと対象ネットワークの所有を事前に照合する。一致、必要な証拠、照会成功がそろった場合だけ変更を行う。自動 down はイメージ・ボリューム・孤立コンテナを保持する。Windows 実測と片付けは対象コミット・試行ごとに記録する。
