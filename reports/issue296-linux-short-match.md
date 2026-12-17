# Linux の手動短縮試合で結果を回収する（#296）

[起動方法と結果の読み方](../Tracker/Design/Testing/aspire-apphost-match.md#github-actions-で短縮試合を実行する) · [PR #297](https://github.com/ibis-ssl/Duck/pull/297)

## 変更点

`mode=match` で手動起動すると、Crane の別録画は既定でオフになる。試合時間は前後半各45秒・休憩2秒のまま。審判の時計進行を含めて試合完走を合格条件にするには、`require_full_match=true` を指定する。

| 指定 | 起動と確認 | 回収 |
| --- | --- | --- |
| `record_crane=false` | 試合用 AppHost に `Testing__Match__CraneRecordingEnabled=false` を渡す。今回の Crane の引数が `record:=false` で、録画プロセスと録画ファイルが見つからない場合だけ無効化を確認済みとする | 再生用の `match/replay.json` と機密情報を除去した結果・診断。復旧用を含む未加工の録画は送らない |
| `record_crane=true` | 従来の手順で録画を終了し、保存と圧縮を確認する | 従来の録画を含める。圧縮に失敗した場合は未加工の録画も復旧用に回収する |

審判が報告した終了時点または監視上限到達時点の得点を `match-result.json` に保存する。得点が不明な場合は `null` とし、試合開始時の得点や 0 で補わない。記録を回収できたことと、試合が完走したことは別々に表示する。

## 実装時の確認

基点 `8784a56`、起動前の検査修正 `066bea6`、動作の変更 `fe2e323`。下表は Linux 上の検査で、実際の試合の得点ではない。

| 対象 | 結果 |
| --- | --- |
| 起動前の `scripts/tests/test_*.py` | 基点は101件中100件成功。YAML 移行で消えた C# の文字列を探して1件失敗。既定のプランナーを2つの配布 YAML と照合するようにして101件成功。モード別の採用値と読込元は既存の `AppHostYamlTests` でも確認した |
| .NET 10 の対象テスト | 66件成功。未指定・録画あり・録画なしの起動引数、終了時 2 対 0、監視上限 0 対 0、準備失敗時の得点未取得を確認 |
| .NET 10 の関連テストに拡大 | 227件中226件成功。通常起動の `BaseModeDoesNotAddComparisonOnlyResources` は、確認環境に Docker CLI がなく `docker context show` を実行できず失敗 |
| `bash scripts/tests/test-full-match-gate.sh` | ワークフロー本体から判定と要約を取り出して30条件を検証。監視上限や時計停止は完走にせず、録画無効の確証なし、記録欠落、機密除去の失敗を拒否。録画なしの送信対象から圧縮録画・MCAP・DB3 を除外する例も確認 |
| `bash scripts/tests/test-match-recording-preservation.sh` | Docker の応答を模擬。起動引数の誤り、録画プロセスの存在、録画ファイルの存在、プロセスとファイルの検索失敗を拒否。録画ありでの復旧用コピーも確認 |
| ワークフローの構文 | YamlDotNet で解析。試合ジョブの Bash 15箇所を `bash -n` で検査し、送信の3条件と録画の既定値を確認 |

## 再生用データの回収

[初回試走](https://github.com/ibis-ssl/Duck/actions/runs/49748867588) は青 0 対 黄 1 で終了した。SSL ログは確定したが、録画オフの成果物には一試合分の観測・追跡記録がなく、試合を再生できなかった。

試合後に `--export-match-replay` で審判・観測・追跡の各記録を受信時刻順にまとめる。送信者名、UUID、チーム名、通信内容の原文は書き出さない。Linux では Duck の UDP 出力を停止している。匿名の追跡結果は Duck が生成した証拠にはならない。

| 確認 | 結果 |
| --- | --- |
| .NET 10 と成果物の選別 | 関連テスト 41 件成功。完走時の得点不一致では再生ファイルを保存せず、送信対象に作成途中のファイルや録画を含めない |
| 初回試走の `match-acceptance.json` と同数の合成データ | 審判 13,035 件、観測 20,204 件、追跡 52,285 件を 1 ファイルに出力。機密情報の除去処理と公開ツールの `--extract` の前後で同一内容 |
| 再生処理 | HTTP 通信をローカルで代替して梱包した 43 ブロックを復号し、計 85,524 件、22 台、終端 92 秒を確認。再生ページと同じ関数で 2 カメラの同時表示を確認 |

合成データは初回試走の復元ではない。修正後の手動試合での回収と再生ページへの登録は未確認。

## 試合の判定と再生の判定を分ける

[手動試走](https://github.com/ibis-ssl/Duck/actions/runs/49748867588) は `2f483e8` で実行した。再生データの追加より前の版で、現在の候補の実試合ではない。[回収した ZIP](https://github.com/ibis-ssl/Duck/actions/runs/49748867588/artifacts/16975288899) の SHA-256 は `0d6994043f267fd7d7b1d9e02b46f81342c8d6ff2bb54d9bddc8a87640b66890`。132 ファイルを収録し、未加工録画と `replay.json` は含まない。

| 確認対象 | 回収した証拠 |
| --- | --- |
| 試合結果 | `match-result.json` は青 0 対 黄 1、前半の時計は 20 秒から 19 秒へ進行。`ClockExpiry`、`PostGame`、`fullMatchPassed=true` |
| 終了点と診断 | `match-005-acceptance.txt` は9資源のログを確認し、SSL ログを確定。`craneBag=disabled`。時計進行の検査も成功 |
| 得点の照合 | `motion-acceptance.json` の最後の審判情報も `PostGame`、青 0 対 黄 1 |

`f8414cb` では、再生データの出力失敗を SSL ログの確定失敗として扱っていた。試合の判定まで失敗するため、再生ファイルの有無を独立した検査に移した。再生ファイルがない場合もジョブ全体は不合格とし、機密情報を除去した結果と診断を回収する。

### 再現手順

1. `bash scripts/tests/test-full-match-gate.sh` で時計停止、監視上限、得点未取得、録画無効の確認、再生ファイルが未完成・空・今回の出力記録なし・確定の各条件を確認する。`bash scripts/tests/test-match-recording-preservation.sh` で録画の無効化と復旧を確認する。
2. [手動試走の手順](../Tracker/Design/Testing/aspire-apphost-match.md#github-actions-で短縮試合を実行する)で対象ブランチを選ぶ。`mode=match`、`require_full_match=true`、`record_crane=false` とする。
3. 実行したコミットと試行番号を確認する。**Summary** の得点と終了理由を ZIP 内の `match/match-result.json` と照合する。完走判定は時計進行の検査、再生可否は **Check the short match replay** で別々に見る。

現行 main `5e48c45` との統合候補では、上表の試走結果と、カメラ2台を含む合成 SSL ログを使って実際の `--export-match-replay` を実行した。終端が青 0 対 黄 1 なら出力し、機密情報の除去前後で内容は一致。青 0 対 黄 2 に変えると出力せず、証跡と時計進行は合格、再生の検査だけが不合格となった。これは旧版の試合を復元したものではない。

起動前検査101件、試合判定30条件と再生ファイルの検査、録画保存の検査、関連 .NET テスト187件が成功。ビルド警告は40件（`ASPIRE010`、`CS0618`、`CS8602`、`CS8604`、`xUnit2012`、`xUnit2031`）。今回追加した行を指すものはない。Docker を使った候補の手動試合と再生ページへの登録は未確認。
