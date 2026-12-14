# #260 RuntimeHost 単体の YAML 移行

[Issue #260](https://github.com/ibis-ssl/Duck/issues/260) / [PR #261](https://github.com/ibis-ssl/Duck/pull/261)。
比較元は `078105e`、実装は `a95724b`、互換性のテストを追加した版は `55305ea`。
設計書を編集する前に main を取得し直し、比較元からの対象文書の変更がないことを確認した。

## 使い方

```sh
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- --profile sim
```

[配布用 YAML](../Tracker/Tracker.RuntimeHost/appsettings.yaml) で既定値を決める。
別の入口は `--RuntimeYaml=/config/field.yaml`。取り込みと上書き順は[単体起動と設定](../Tracker/Design/RuntimeHost/runtime-host-plan.md#単体起動と設定)を参照。
設定の合成は既存の Configuration.Composition に任せた。パッケージの新規指定なし。追跡アルゴリズムや ER-Force 由来の処理の変更はない。

## 変わらない値と変わる出典

[回帰テスト](../Tracker/Tracker.Tests/RuntimeHostYamlTests.cs)で旧 JSON の非 null 末端 102 項目を照合した。
数値は表記ではなく値を比較し、`sim`、`default`、`fast` は解決後の追跡・送信設定も比較した。
旧 `VisionReceiver:InterfaceAddress` の null は YAML で省略し、未指定を維持した。

| 対象 | 値を決めるもの | 確認結果 |
| --- | --- | --- |
| 既定値 | 旧 JSON → YAML | `sim`、受信 10020、送信 11010、周期 16 ms |
| 条件付き取り込み | 子 → 親 → 互換 JSON | 受信ポート 19200 → 19201 → 19202 |
| 環境別 JSON | 標準 JSON → Testing 環境 → 環境別指定を除いて再読込 | `default` → `fast` → `default`。YAML の sim 送信 11010 は維持 |
| AppHost の match 相当 | `Tracker__ActiveProfileName` ほか実際のキーで環境変数を注入 | `sim`、順序補正幅 10 ms、送信無効・受信有効、受信 11010 |
| コマンドライン | 環境変数 → `--VisionReceiver:Port` | 10020 → 19002。短縮引数 `--profile` の提供元も確認 |

`RuntimeHostYaml.Origin` は YAML 内だけで採用されたファイルと位置を示す。
最終的な提供元は `IConfigurationRoot.Providers` のうち、そのキーを持つ最後の提供元で照合した。値や出典の一括ログは追加していない。

## 配布と既存利用者

- [準備済み入力の確認](../Testing/Duck.Testing.AppHost/MatchPreparedInputs.cs)と[配布物確認](../scripts/verify_aspire_match_publish_contexts.py)は JSON の存在・非空を調べる。上書き用に `{}` を残し、[Linux 発行確認](../scripts/tests/verify-linux-publish-outputs.sh)では YAML も必須にした。
- [AppHost](../Testing/Duck.Testing.AppHost/Program.cs) は RuntimeHost に環境変数を渡す。AppHost 自体の設定形式は変更していない。
- [性能測定 CLI](../tools/Tracker.Performance/ReplayConfiguration.cs) は JSON の値を直接読む。測定時の `--settings` は[固定サンプル](../tools/Tracker.Performance/runtimehost-baseline.json)を指定する。移行前ファイルと同一の Git blob `c5a92e6deee6378cd585da23b7e9f883bb9762db`。
- JSON の `ReloadOnChange` 設定と明示再読込後の値を確認した。YAML は起動時のみ。ファイル変更通知の実時間測定はしていない。

## 検証

Windows / .NET SDK 10.0.405。RuntimeHost 関連 54 件、設定合成 53 件、既存 AppHost モデル 3 件が成功。復元時には既存 Aspire・MessagePack の警告あり。

```sh
dotnet test Tracker/Tracker.Tests --filter "FullyQualifiedName~RuntimeHost|FullyQualifiedName~RuntimeTracker"
dotnet test Testing/Configuration.Composition.Tests
dotnet test Tracker/Tracker.Tests --filter "FullyQualifiedName~ComparisonDuckUsesTheSimVisionProfileAndStartsWithSimulator|FullyQualifiedName~ExplicitVisionSimulationModeUsesPinnedSimulatorAndDuckContainersOnly|FullyQualifiedName~StandardBaseDuckStartsAfterSimulatorStartsBeforeVisionReadiness"
dotnet publish Tracker/Tracker.RuntimeHost -p:PublishProfile=LinuxContainer -o .check261
```

実プロセスでは送信を無効にし、Vision の送信元指定と待受先をループバックに限定した。
起動確認後に検証プロセスを停止した。受信開始ログで次を確認した。

| 経路 | 受信ポート |
| --- | --- |
| ソースから `dotnet run`、プロファイル指定なし | CLI の 51683 |
| 発行 DLL、環境変数のみ → CLI でも指定 | 51681 → 51682 |
| 発行 DLL、別の作業ディレクトリに標準 JSON → `--environment Testing` と環境別 JSON | 51684 → 51685 |

壊れた YAML、ポートの文字列指定、未定義名の `when`、入口と子の累積 257 読込、未知のプロファイルは、それぞれ発行 DLL が終了コード 2 で停止。
正常時に生成する録画・診断ディレクトリを指定したが、異常時は両方ともなく、受信開始ログもなく、投入した識別文字列は標準出力・標準エラーに現れなかった。
[起動処理](../Tracker/Tracker.RuntimeHost/Program.cs)ではこの時点で `AddRuntimeHost` を呼ばずに戻るため、UDP 受信・録画サービスを登録しない。

Docker 実行、実機、Crane、実試合、AppHost 自体の YAML 移行は対象外。LinuxContainer は発行プロファイル名で、今回の手元の DLL 実行は Windows。最終版の CI と独立レビューは PR 側で別途確認する。

## 独立レビュー指摘の修正

`2c89c59` の main を通常マージした `90861a0` で、ログレベルの不正値が例外の原文に含まれることを再現した。
合成時は文字列として正しくても、ログレベルの妥当性は .NET がホストを構築した時点で判明する。
`7e8b39e` でサービス登録と `Build()` を設定エラーの処理範囲に移した。起動後の実行処理は範囲外に残した。

実行テストの初回はテスト出力だけから Hosting を解決できなかったため、`dotnet exec` にテスト側の実行設定・依存定義を渡した。
その経路とは別に、再発行した DLL 単体でも次を確認した。

- YAML・JSON・CLI それぞれに不正な `Logging:LogLevel:Default` を指定し、3 経路とも終了 2、入力値の出力なし、受信開始ログなし、診断・録画ディレクトリなし。
- 上記の異常 5 種も同じ停止条件を満たした。正常時は環境変数 51681、CLI 優先 51682 で受信を開始し、診断・録画ディレクトリを作成した。
- RuntimeHost 関連 57 件と AppHost モデル 3 件の計 60 件、設定合成 53 件が成功。検証後の再取得時点でも main は `2c89c59`。
