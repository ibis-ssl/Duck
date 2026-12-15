# 開発用 AppHost の起動前設定確認

[課題 #276](https://github.com/ibis-ssl/Duck/issues/276) ／ [変更 #277](https://github.com/ibis-ssl/Duck/pull/277) ／ [確認手順](../Tracker/Design/Testing/aspire-apphost-yaml.md#起動せずに設定を確認する)

## 変更と対象

以前は設定元を調べるには起動処理に入る必要があった。既存のモデル表示は別の診断で、ロックを作り、ポートを無効にしても成功する場合があった。

AppHost の直接入口に `config check` と `config explain --key` を追加した。通常の設定構成と YAML ローダーを使い、ポートとプランナーの採用値を確認する。ポートと Windows のモード制約には通常起動と同じ検査を使う。ダッシュボードを無効にした設定構成だけを使い、資源登録や構築処理には進まない。設定元の表示は許可した名前と種類に限定し、候補値を列挙しない。

Windows の起動ツール、単体 RuntimeHost、試合時間、録画、既存の通常起動設定は変更していない。親課題 #150 の残件はこの変更では閉じない。

## 確認結果

基点は main `6a44de28cf28989f2f786c2d2aa90c924386fa9a`。検証対象の実装は `fd8f9c04cb3fb8123502b6da2256ff45faec8a9b`。FA780 の Windows、.NET SDK 10.0.405、ランタイム 10.0.16 で実行した。固定の通信定義は既存の作業環境から再利用した。

| 確認したこと | 結果 |
| --- | --- |
| 採用順 | 同梱 YAML 12346 → JSON 13346 → 環境変数 22346 → 起動引数 32346。各段で出典も一致。 |
| モードと由来 | 未指定・通常・比較は `visibility_graph`、試合は `rvo2`。取り込んだ YAML と明示上書きの順序を表示。 |
| 誤りと取消し | YAML の型・範囲違い、1 MiB 超過、無効なポートとプランナー、予約した引数の誤配置は終了2。取消し済みトークンを受けた確認は終了130。成功値は表示しない。 |
| 起動しない | 実際の子プロセスで、模擬 Docker 実行、ロック、試走用設定、秘密保存場所への追加がすべて0。模擬 Docker 単体は対照試験で呼び出しを記録し終了97。 |
| 機密情報 | 秘密保存場所から読んだポート値を非表示にした。独自 YAML のファイル名・絶対パス・古い候補値は出力しない。 |
| 回帰 | 新規30件。YAML、資源構成、単体 RuntimeHost を含む対象194件で失敗・省略0件。起動確認の3つの記載例は既存ビルドでも終了0。 |

### 再現

```sh
dotnet build Tracker/Tracker.Tests --no-restore -m:2
dotnet test Tracker/Tracker.Tests --no-build --filter "FullyQualifiedName~AppHostConfigurationInspectionTests|FullyQualifiedName~AppHostYamlTests|FullyQualifiedName~AppHostApplicationModelTests|FullyQualifiedName~RuntimeHostYamlTests"
```

初回の追加試験のビルドではデータ指定のコンパイル誤りを修正した。一度、先の検証が保持する DLL への書き込みが失敗したため、終了を確認してビルドと試験を順に実行した。最後のビルドに既存の Aspire 診断 `ASPIRE010` が1件あり、エラーは0件だった。

### 今回は確認していないこと

実際の Docker・通信・通常の試合起動、キーボードでの Ctrl+C、Linux の実行は確認していない。取消し検証は確認処理に取消しトークンを直接渡した。マージと手動 CI は実行していない。
