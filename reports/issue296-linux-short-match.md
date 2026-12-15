# Linux の手動短縮試合で結果を回収する（#296）

[起動方法と結果の読み方](../Tracker/Design/Testing/aspire-apphost-match.md#github-actions-で短縮試合を実行する) · [PR #297](https://github.com/ibis-ssl/Duck/pull/297)

## 変更点

`mode=match` で手動起動すると、Crane の別録画は既定でオフになる。試合時間は前後半各45秒・休憩2秒のまま。審判の時計進行を含めて試合完走を合格条件にするには、`require_full_match=true` を指定する。

| 指定 | 起動と確認 | 回収 |
| --- | --- | --- |
| `record_crane=false` | 試合用 AppHost に `Testing__Match__CraneRecordingEnabled=false` を渡す。今回の Crane の引数が `record:=false` で、録画プロセスと録画ファイルが見つからない場合だけ無効化を確認済みとする | 機密情報を除去した結果・診断のみ。復旧用を含む未加工の録画は送らない |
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

## 実行時に確認すること

GitHub Actions での手動試合はこの検証に含まない。固定イメージでの録画停止、実際の試合終了、成果物のダウンロードは未確認。Linux の試合では Duck の UDP 出力を停止しており、Crane が Duck の推定結果を使う試験ではない。
