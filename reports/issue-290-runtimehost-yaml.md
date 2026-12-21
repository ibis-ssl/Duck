# #290 RuntimeHost の起動設定を YAML に統一する

旧設定を残したまま移行すると、YAML を変更しても受信ポートが変わらないことがあった。原因は、.NET の標準ホストが起動時に JSON を先に開き、設定を重ねる段階でその値を YAML より優先していたこと。

利用者向けの変更点と手順は[旧 JSON からの移行](../Tracker/Design/RuntimeHost/runtime-host-plan.md#旧-json-から移行する)を参照。

## 起動して確認した差

受信ポートを配布 YAML で `10020`、旧 JSON で `11600`、旧環境別 JSON で `11601` とし、環境名に `Testing` を使った。

| 条件 | #274 単独 | #290 の変更後 |
| --- | --- | --- |
| 両方の JSON が残っている | `11601` を採用 | `10020` を採用 |
| 旧 JSON の内容が `{` だけ | `config check` は終了コード 2 | `config check` は終了コード 0。通常起動と停止も成功 |

変更後の `config explain --key VisionReceiver:Port` では、環境変数 `VisionReceiver__Port=11020` で `11020`、続けて引数 `--VisionReceiver:Port=12020` を渡すと `12020` となった。旧ファイルを適用順に含めない。

## 実装と対象範囲

- [ホスト生成](../Tracker/Tracker.RuntimeHost/RuntimeHostYaml.cs)では JSON の読み込みを後から外すのではなく、最初から登録しない。コンテンツルート、環境名、ログ出力、計測、開発時のサービス検証は引き続き設定する。
- [通常起動と設定確認](../Tracker/Tracker.RuntimeHost/Program.cs)は設定解決とホスト構築まで共通。受信・診断ポートの形式を判定してから、通常起動だけがサービスを開始する。
- 配布していた旧 JSON は空の `{}`。起動値はすでに [YAML](../Tracker/Tracker.RuntimeHost/appsettings.yaml) にある。`sim`、`default`、`fast` の値と設定項目を[比較用の固定データ](../tools/Tracker.Performance/runtimehost-baseline.json)と照合した。
- [AppHost](../Testing/Duck.Testing.AppHost/Program.cs) はコンテナの RuntimeHost、Windows 実行ファイルの双方に環境変数を渡す。[試合準備の検査](../Testing/Duck.Testing.AppHost/MatchPreparedInputs.cs)では空でない配布 YAML を必須にし、空の JSON を要求しない。
- AppHost 自体の JSON 設定と起動スクリプトの検査、DebugHost、MCAP・通信・診断のデータ形式、.NET の `.deps.json` と `.runtimeconfig.json` は変更していない。

## 検証

| 対象 | 結果 |
| --- | --- |
| [RuntimeHost の設定](../Tracker/Tracker.Tests/RuntimeHostYamlTests.cs)、AppHost、記録・比較の関連テスト | .NET 10.0.401、Linux、Release で 198 件成功、失敗・スキップなし |
| Linux 配布と試合用コンテキストの検査 | 既存の配布定義テスト 48 件、試合準備テスト 19 件成功 |
| Linux 用 RuntimeHost 出力 | `appsettings.yaml` は 5,062 バイト。旧ファイルなし。送受信と録画を無効化して通常起動・停止を確認 |
| リリース対象の入力一覧 | Git アーカイブに含める設定ファイルが YAML のみであることを確認。サブモジュールのライセンス照合は対象外 |
| [実装コミットの自動 CI](https://github.com/ibis-ssl/Duck/actions/runs/50026303443) | `30b0103` の `test` が成功。手動試合と GHCR 公開は実行していない |
| 統合候補 | `main` の `c069711` に #274（`b23d886`）の全 9 ファイルの差分、その後に本 PR を重ねた。競合なし。#361 の空 YAML 検出と main の XML 要約も保持。同じ 198 件が成功 |

ローカルのテスト用ビルドはコンパイラーの強制終了（137）のため、依存先を先にビルドし、テストプロジェクトの解析器を無効化して実行した。GitHub の自動 CI は通常の手順で実行した。Windows 実機、Docker 試合、イメージ公開は今回の検証に含めていない。

## 取り込み時の確認

#274 への変更は含めない。#274 取り込み後は、本 PR の基点を main に変更し、最新の差分と自動検査を再確認する。特にイメージの検査は main 向けの PR で実行される。
