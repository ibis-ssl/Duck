# RuntimeHost の起動前設定確認

[#150](https://github.com/ibis-ssl/Duck/issues/150) の単体起動で、設定の誤りや受信ポートの上書きを通信開始前に確認できるようにした。開発用 AppHost、YAML 合成規則、通常起動は変更していない。

## 変更

- 既存の合成、上書き、ホスト構築を共用した。`config` はホストを開始する前に結果を返す。
- 表示対象は受信ポートだけ。出典は固定の名前と YAML の適用番号で示す。ファイルパス、候補値、設定原文は表示しない。

## 検証

Windows、.NET SDK `10.0.405`。既存の依存キャッシュと、この作業専用のビルド出力だけを使用した。

- `RuntimeHostYamlTests` と `RuntimeRobotTrackingSettingsTests` の計69件が成功。合成時の既定値、取り込みと入口、JSON、環境変数、起動引数の順、コード既定値、入力の拒否を確認した。
- UDP と診断 HTTP の予定ポートを別のテスト用ソケットで確保した状態で、`check` と `explain` が成功した。受信と診断の開始メッセージ、診断と録画のディレクトリはなかった。
- 同じ `Tracker.RuntimeHost.dll` を通常起動すると、ループバック UDP は待受を開始し、送った24バイトの Vision パケット1件を受信した。終了後、そのプロセスの待受は0件。
- 実行ファイルで `config check` と `config explain --key VisionReceiver:Port` を直接実行した。上書きしたポートの採用元は「起動引数」。順番は「入口 YAML → 起動引数」だった。

```bash
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --filter 'FullyQualifiedName~RuntimeHostYamlTests|FullyQualifiedName~RuntimeRobotTrackingSettingsTests' -p:DuckHostRuntimeProfile=true
```

標準の AppHost ビルドは、Windows の絶対パスを指定した出力で既存のパス結合エラー `MSB3191` が出る。上の指定では対象外の配布物作成を省いた。Docker、実機、AppHost の動作、文書検査は今回のローカル検証に含めていない。

## レビュー指摘の再検証

修正前の実行ファイルで追加13件を実行し、指摘に対応する7件が失敗した。通常起動に進む可能性がある再現では、不正なログ設定を渡してサービスの開始前に止めた。

- `--profile sim config check` と `--profile=sim config check` は、通常起動ではなく使い方の案内を返し、終了コード `2` となった。
- `config check --RuntimeYaml` と `config explain --key VisionReceiver:Port --VisionReceiver:Port` は、値の不足で終了コード `2` となった。通常の引数の値としての `config` や、引数に見える文字列の解釈は変えていない。
- 非コンテナで使う診断ポートは `abc`、`0`、`65536` を拒否し、`1` と `65535` を受け付けた。診断を無効にした場合と、コンテナの固定ポートを使う場合は未使用のポート指定を検証しない。
- 修正後の通常起動で `--Tracker:SourceName config` を指定し、ループバックで Vision パケット1件を受信した。終了後の待受は0件。

### 名前のない引数

修正前の実行ファイルでは、追加7件のうち4件で、名前が空か空白だけの `--` と `/` が後続の `config` を値として扱い、通常起動の分岐へ進んだ。不正なログ設定でサービス開始前に止め、分岐先を確認した。
修正後は、どちらの接頭辞でも使い方を表示して終了コード `2` となった。実際に `dotnet run` から余分な `--` を渡す場合も終了コード `2`、`--Tracker:SourceName config` を渡して設定を確認する場合は `0` だった。共有の通信先や Docker は使用していない。

### 確認操作と設定値の区別

| 見直した前提 | 修正前の実行ファイルでの観測 | 修正後の境界 |
| --- | --- | --- |
| 通常の引数の値を読み飛ばせば誤起動を防げる | `--identity-control config check` と `--Tracker:SourceName config check` が通常起動側の検証へ進んだ | 独立した引数の `config` と確認操作名の組は、値の位置にあっても通常起動に渡さない |
| 設定提供元に黙殺される引数でも確認成功としてよい | `config check -RuntimeYaml missing.yaml` と `config check --=x` は終了コード `0`。`-VisionReceiver:Port 12026` を使った説明は既定値 `10020` を表示した | 確認時は、名前と値の組として読めない引数を終了コード `2` で拒否する |

修正前は追加18件のうち10件で失敗を再現し、8件の互換性確認は成功した。通常起動に分岐する再現では、不正なログ設定でサービス開始前に止めた。修正後は表の入力をすべて使い方の誤りとして拒否した。

値としての `config` と `"config check"` は維持した。受信ポートは `--名前 値`、`/名前 値`、`名前=値` の各形式で指定した値が採用された。単独の `--identity-control` は入力を閉じた場合に従来どおりソケット接続前に終了した。
