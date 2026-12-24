# Issue #237 Windows 得点差終了の隔離検証

この手順は検証専用の Windows 試合で使う。通常試合は従来の入口を使う。

## 試験の境界

- Windows の試験専用入口を明示的に選ぶ。標準の `--play-match` は従来どおり。標準入口の [WindowsDevelopmentMatch](Duck.Testing.AppHost/WindowsDevelopmentMatch.cs) は `SetAutoContinueAsync(true)` の成功を記録してから継続処理に入る。この ACK は標準試行の設定確認に使える。診断では標準試行と並行して同じ GC を操作せず、準備担当だけが管理操作を行う。
- 試行所有の GC・relay・CM4 を単一の Run ID に結び付け、owner・stack・Run・Compose ラベル、固定イメージ ID、ループバック公開先を照合する。既存の `HasOwnedContainerLabels` と同じ所有条件を出発点にする。欠落、複数の一致、別 Run、期限切れでは管理操作を行わない。固定 GC 3.20.3 の実効 `autoContinue=false` を読み取る。
- GC の公式 API で中立の前半開始前 STOP・0–0 から後半へ移し、新しい後半 HALT を確認して中立 STOP を要求する。新しい後半 STOP と正の残り時間を確認してから黄8、青10の順に設定する。各操作直前に所有と実効設定を確認し、鮮度1秒以内の審判 UDP と新しく読んだ API の段階・指令・カウンター・得点・時計の整合を再確認する。次段階を確定できない場合は停止する。
- 準備側の書き込みを終了してから、同じ Run の新しい後半 STOP・10–8・正の時計と有効な中立 END_GAME 候補を製品側で再確認し、既存の [ContinueMatchUntilPostGameAsync](Duck.Testing.RefereeDriver/RefereeDriver.cs) に引き渡す。引き渡しの通知は Run を識別するために使い、GC の実状態は API と UDP で確かめる。準備側で許可する書き込みは後半移行、中立 STOP、2件の得点更新に限定する。製品側では既存の時計満了優先、送信直前の再確認、重複防止を使う。

AppHost は、得点検証時だけ、同じ Docker Engine と所有確認済みの中継コンテナの完全 ID に結び付けた[審判 UDP の読み取り専用セッション](Duck.Testing.AppHost/WindowsScoreRefereeSession.cs)を一度開く。要求ごとに新しく受信したパケットを使い、GC の API と照合する。切断や要求 ID の不一致が起きたセッションは再利用しない。準備クライアントの操作と通常試合の起動手順は従来どおり。

## 受入条件

1. オフライン回帰で、別 Run・異なる所有・古い UDP・API 不一致では管理操作や終了要求が発生しないことを確認する。10–9 または候補なしでは終了要求0回、有効な10–8では製品の送信境界で成功した END_GAME 1回と新しい POST_GAME を確認する。時計満了時は既存の時計終了が優先される。
2. 隔離実測では、同一 Run の製品終了理由 `ScoreDifference`、製品が正常に書き込んだ実 END_GAME 1回、GC が発行した新しい POST_GAME を別々に記録する。送信の成否や回数を観測できない場合は未確認とする。模擬での回数は実測とは別に残す。
3. 得点のみ確認する場合は score-only。終了後の Vision・Tracker・Crane 通信は未検証とし、得点差終了の判定に含めない。結果 JSON には `verificationScope: "score_only"` と `postGameTransport: "not_verified"` を記録する。
4. 証拠に対象コミット、Run ID、固定イメージ ID、各操作と観測の UTC 時刻、終了結果、当該 Run が作成した資源の片付け結果を残す。#128 の正式受入は別に扱う。

診断 `9819708393bddd826830775643984d92c0e930d2` の Run150953Z は上記経路の先例。得点差終了、新しい POST_GAME、後続通信が確認された一方、実 END_GAME の送信回数は未観測だった。公開基点の標準試行 Run185815Z では設定 ACK が出たが POST_GAME に到達していない。#237 の実測は新しい試験入口で採る。

## 同じ試行で終了後通信まで確認する

下記の第1端末で、起動前に `$env:DUCK237_POST_GAME_TRANSPORT = "1"` も指定する。得点確定時の STOP と新しい POST_GAME のチーム・審判送信元を照合し、同じ所有コンテナで終了後の Vision → ibis Tracker → Crane → 次の Vision を観測する。Vision の新着と観測確定時刻、Tracker の送信成功時刻 `trackerOutput.LastPublishedAt` を別々に確認し、Linux 側で受信した公式パケット番号は HTTP 診断の `trackerOutput.LatestPublishedFrameNumber`（成功した送信番号）と照合する。周期配信時に観測確定番号 `trackerOutput.LatestFrameNumber` と送信番号は別系列となる。従来の `PublishSuccessCount` は UDP 無効時の呼出し完了を含むため、実送信の証拠には送信番号・時刻を用いる。結果の `verificationScope` は `score_and_post_game_transport`。通信まで成功したときだけ `postGameTransport` が `verified` になり、`postGameTransportEvidence` に時系列と配信元を保存する。試行後は第1端末で `Remove-Item Env:DUCK237_POST_GAME_TRANSPORT` を実行する。

## AppHost の引き渡し契約

検証専用分岐は Windows の標準入口に環境変数 `DUCK237_SCORE_VERIFICATION=1` を明示した場合に有効。結果は `windows-score-verification-result.json` に保存する。AppHost は所有とループバック公開の照合後に、当該 Run ディレクトリへ `final-transport-ready.json` を原子的に発行する。

準備クライアントは、許可された4操作が完了し、最後の UDP/API と候補を照合し、書き込み用 WebSocket の正常クローズを受信して破棄した後で、同じディレクトリへ次の項目を持つ `score-preparation-complete.json` を一時ファイルからの上書きなしの移動で発行する。

- `runId` と `sourceCommit` は READY の値。
- `readyPacketTimestamp` は READY の `packetTimestamp`。
- `preparedPacketTimestamp` と `commandCounter` は、最後の得点更新後に一致を確認した UDP の値。

AppHost はこのファイルの値を引き渡しの照合に使い、所有と実効設定を再確認してから新しい観測を読む。クライアントは排他的な Run 内ロックを取り、既存マーカーや先行クライアントがあれば管理操作前に停止する。クローズに失敗した場合や最終観測が発行時に古い場合も発行しない。

## オフライン確認と隔離実測の入口

リポジトリルートから、固定 Proto と既存 NuGet キャッシュでビルドする。

```powershell
$client = 'Testing/Duck.Testing.WindowsScorePreparation/Duck.Testing.WindowsScorePreparation.csproj'
dotnet restore $client --source "$env:USERPROFILE\.nuget\packages" -p:NuGetAudit=false
dotnet build $client --no-restore
$dll = 'Testing/Duck.Testing.WindowsScorePreparation/bin/Debug/net10.0/Duck.Testing.WindowsScorePreparation.dll'
dotnet $dll --mock
```

隔離実測は別途承認された試行に限る。先に clean な同一コミット、固定 Proto、既存5イメージの ID とプラットフォーム、他の試合・Viewer・待受との競合なしを確認する。共通の UTC 開始時刻と正確な HEAD を控え、最初の端末で以下の検証入口を起動する。

```powershell
$commit = git rev-parse HEAD
$startedUtc = [DateTime]::UtcNow.ToString('o')
$env:DUCK237_SCORE_VERIFICATION = '1'
dotnet run --file scripts/start-duck-simulation.cs -- --play-match --half-seconds 45
```

2つ目の端末で、同じ checkout、`$commit`、`$startedUtc` を使って直ちに起動する。

```powershell
dotnet $dll --discover 'artifacts/duck-simulation' $startedUtc $commit
```

準備クライアントの全体期限は、コンテナ探索の開始から100秒。3資源を発見した後もこの期限内で同じ Run の READY を待つ。READY の Run・コミット・鮮度・接続先を照合してから、得点準備に最大25秒を割り当てる。全体期限の残りが短い場合はそちらが先に適用される。期限、所有違い、未確認の状態、閉鎖失敗や競合で停止した場合は、その Run の状態を書き換え直さず証拠を保存する。成功を評価する際は同じ Run の READY、完了マーカー、AppHost の結果 JSON、GC の終了観測を照合する。第2端末では第1端末の値を転記し、`$dll` も上記と同じパスで定義する。合格には `ScoreDifference`、新しい `POST_GAME`、END_GAME の `send_completed_locally` が1件かつ結果不明が0件、`verificationScope` と `postGameTransport` を確認する。第1端末の `DUCK237_SCORE_VERIFICATION` は試行終了後に `Remove-Item Env:DUCK237_SCORE_VERIFICATION` で解除する。両プロセスの終了後、当該 Run のラベルを照合し、試行が作成した資源のみ片付ける。

結果 JSON の `$.guardedSends` は再照合付き送信の結果。各要素の `commandName` が `END_GAME` のものを抽出し、`localSendOutcome` が `send_completed_locally` の件数を1、`_outcome_unknown` で終わる値の件数を0と照合する。ローカルの送信結果を記録した時刻は `resultAtUtc`。終了理由と POST_GAME は同じ結果の `termination` で照合する。

送信見送りの詳細が記録されたときは、検証結果の `scoreGuardRejection` で最初に見送った `stage`（段階）と `reason`（理由）を確認する。`windowElapsedMs` は該当する500ミリ秒の照合区間の開始から判定までの実測時間。例えば `score_sample / deadline` は、期限内に得点の照合が完了しなかったことを示す。観測値が空欄なら UDP の欠落や API の不一致までは特定できない。実際の送信回数は `guardedSends` で確認する。

終了後の照合と片付けは FA780 の `desktop-linux` コンテキストで行う。同じ Run の結果 JSON にある `preflight.engineId` を、`docker --context desktop-linux info --format '{{.ID}}'` の Engine ID と完全一致で照合する。照合時刻、コンテキスト、両方の ID、コマンドの終了コードを試行の証拠に記録する。結果 JSON や ID が読めない、値が空、コマンドが失敗、または ID が不一致の場合は中断し、片付けや「残存なし」の判定を行わない。片付け直前と残存の再確認前にも同じ照合を行う。

起動時に確定した Run ID と Compose プロジェクトで、停止済みコンテナを含む残存資源を列挙する。

```powershell
docker --context desktop-linux ps -a --no-trunc --filter "label=duck.aspire.run=$runId" --filter "label=com.docker.compose.project=$project"
docker --context desktop-linux network ls --no-trunc --filter "label=com.docker.compose.project=$project"
docker --context desktop-linux volume ls --filter "label=com.docker.compose.project=$project"
```

必要に応じて `docker --context desktop-linux container inspect`、`docker --context desktop-linux network inspect`、`docker --context desktop-linux volume inspect` で ID または名前とラベルを確認し、列挙結果を保存する。ネットワークとボリュームは起動時に当該 Run 専用と確認した識別子に照合する。片付けが必要な場合は、確認済みの資源だけを `docker --context desktop-linux container stop`、`docker --context desktop-linux container rm`、`docker --context desktop-linux network rm`、`docker --context desktop-linux volume rm` の該当コマンドで個別に処理する。帰属が確定しない資源は記録して残す。Engine ID の再照合後、上記の列挙を繰り返し、終了コードと残存の有無を記録する。列挙が失敗した場合は残存を未確認とする。

終了後通信の判定には Crane の受信チェックポイントが必要。WorldModel だけでは受信を立証できない。得点のみを検証する場合は後続通信を未確認とし、両方を検証する場合は上記の同一試行でチェックポイントを採る。

検証ランチャーは起動時に取得した Engine ID を `verification-docker-engine-id.txt` に記録し、同じ値を AppHost の preflight に渡す。失敗時回収でも同じ Engine ID が読めることを再照合し、変更コマンドの直前に再度確認する。

結果 JSON の `status: "passed"` は選んだ検証範囲（得点差終了、または得点差終了と終了後通信）の合格を表し、`cleanupEvidenceRequired: true` は片付けの証拠が別途必要であることを示す。試行全体は、ランチャー終了コード0、同じ Engine ID、当該 Run 専用資源の残存なしがそろった場合にのみ合格とする。Engine 不一致・読取失敗では片付けを中断し、試行全体も不合格とする。

得点差終了の実 JSON は `termination.cause == 1`（ScoreDifference）、`termination.lastSnapshot.stage == 13`（固定 GC Proto の POST_GAME）を確認する。`termination.lastSnapshot.packetTimestamp` は、同じ結果に保存した `scoreVerificationBaselinePacketTimestamp`（製品の継続処理に渡した後半の得点確定 STOP の UDP タイムスタンプ）より厳密に大きくなければならない。両値の単位はマイクロ秒。欠測や同値は不合格。

`--stop-persistent --stack-id <Run ID>` で検証 Run を明示停止すると、記録の Engine ID とローカル Docker Desktop の接続先を照合します。Run の資源をすべて確認してから、コンテナとネットワークを完全 ID で個別に削除し、同じ Engine で残存を確認します。所有が確定しない資源や他の接続先が見つかった場合は、最初の削除に入る前に中断します。既存の Compose マニフェストは使わず、イメージ、ボリューム、マニフェストは保持します。自動生成された `local-<UTC時刻>-<32桁GUID>` 形式の ID は、起動時の環境変数を解除した後も通常の永続停止と区別します。別の作業木などから呼び出して Engine ID 記録が見つからない場合は、Docker を操作せず停止を拒否します。この形式はセッション専用に予約しているため、永続スタックには別の名前を指定します。

Engine ID の不一致または取得不能で AppHost が down を拒否した場合、終了コード42を同じ Run のランチャーへ返す。ランチャーはこのコードを受けた Run の自動回収を中止する。元の Engine が復旧していても自動で片付けず、試行を不合格として証拠を保存する。

検証ランチャーは AppHost の非ゼロ終了やランチャー例外の後に自動回収しない。記録された Run・Compose プロジェクトについて、上記の同一 Engine と所有を確認する手順を使う。AppHost が自動で片付ける場合は、停止済みも含む Compose コンテナと対象ネットワークの所有を事前に照合する。不一致、欠測、照会失敗では変更を行わない。自動 down にイメージ・ボリューム・孤立コンテナを削除するオプションは付けない。Windows実測と片付けは対象コミット・試行ごとに記録する。
