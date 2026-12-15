# RuntimeHost の起動前設定確認

[#150](https://github.com/ibis-ssl/Duck/issues/150) の単体起動で、設定の誤りや受信ポートの上書きを通信開始前に確認できるようにした。開発用 AppHost、YAML 合成規則、通常起動は変更していない。

## 変更

- 既存の合成、上書き、ホスト構築を共用した。`config` はホストを開始する前に結果を返す。
- 表示対象は受信ポートだけ。出典は固定の名前と YAML の適用番号で示す。ファイルパス、候補値、設定原文は表示しない。

## 検証

Windows、.NET SDK `10.0.405`。既存の依存キャッシュと、この作業専用のビルド出力だけを使用した。

- `RuntimeHostYamlTests` と `RuntimeRobotTrackingSettingsTests` の計32件が成功。合成時の既定値、取り込みと入口、JSON、環境変数、起動引数の順、コード既定値、入力の拒否を確認した。
- UDP と診断 HTTP の予定ポートを別のテスト用ソケットで確保した状態で、`check` と `explain` が成功した。受信と診断の開始メッセージ、診断と録画のディレクトリはなかった。
- 同じ `Tracker.RuntimeHost.dll` を通常起動すると、ループバック UDP は待受を開始し、送った24バイトの Vision パケット1件を受信した。終了後、そのプロセスの待受は0件。
- 実行ファイルで `config check` と `config explain --key VisionReceiver:Port` を直接実行した。上書きしたポートの採用元は「起動引数」。順番は「入口 YAML → 起動引数」だった。

```bash
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --filter 'FullyQualifiedName~RuntimeHostYamlTests|FullyQualifiedName~RuntimeRobotTrackingSettingsTests' -p:DuckHostRuntimeProfile=true
```

標準の AppHost ビルドは、Windows の絶対パスを指定した出力で既存のパス結合エラー `MSB3191` が出る。上の指定では対象外の配布物作成を省いた。Docker、実機、AppHost の動作、文書検査は今回のローカル検証に含めていない。
