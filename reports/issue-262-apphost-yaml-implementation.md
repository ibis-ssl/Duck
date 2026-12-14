# 開発用 AppHost の設定を YAML に移行

[課題 #262](https://github.com/ibis-ssl/Duck/issues/262) ／ [PR #263](https://github.com/ibis-ssl/Duck/pull/263) ／ [設定と起動対象](../Tracker/Design/Testing/aspire-apphost-yaml.md)

比較元は `24681b0`（実装前の空コミット `8bde259` と同じ内容）、実装は `c690cff`、確認を追加した版は `b050624`。
設計書の編集前に main を再取得し、対象文書に変更がないことを確認した。

## 結果

従来は起動処理の各分岐に既定値が分散していた。
今回は既存の Configuration.Composition で20項目を読み、AppHost の設定の先頭（最低優先）へ追加した。
既存の設定元より後に追加すると、起動ツールが選んだモードやポートまで YAML で上書きしてしまうためである。

| 対象 | 変更前 → 変更後の提供元 | 確認した結果 |
| --- | --- | --- |
| モード・シミュレーター | コードの既定値 → 入口 YAML | 指定なしは base。2020B、None、12346、yellow |
| プランナー・チーム名 | モード分岐 → 条件が成立した子 YAML | 通常・比較は visibility_graph / crane、試合は rvo2 / ibis |
| Windows 試合設定 | コードの既定値 → 入口 YAML | 45 秒、2 台、ノイズ on。起動ツールが値を渡す場合はそちらを優先 |
| 上書き | 既存設定、環境変数、起動引数 → 変更なし | ポートは既存設定より環境変数を優先。モードは環境変数より引数を優先し、選択した子も一致 |
| RuntimeHost | AppHost の環境変数 → 変更なし | sim、Vision 224.5.23.2:10020。試合だけ追跡結果の受信を追加 |

標準ビルドで移行前の AppHost モデル試験は **127/127** 通過。
移行後は同じ127件、資源集合の比較4件、YAML の試験15件、RuntimeHost の回帰11件の **157/157** が通過した。
標準資源はモード未指定・base が各5、comparison が8、match が9。
件数だけではなく名前の集合と Duck への引き渡しも検査した。

## 再現手順

Windows、.NET SDK 10.0.405。リポジトリの最上位から実行する。

```sh
dotnet build Tracker/Tracker.Tests -m:2
dotnet test Tracker/Tracker.Tests --no-build --filter "FullyQualifiedName~AppHostApplicationModelTests|FullyQualifiedName~AppHostYamlTests|FullyQualifiedName~RuntimeHostYamlTests"
```

モデル試験全体では `DuckHostRuntimeProfile=true` を指定しない。
移行前にこの指定で29件失敗した。Linux 向けの Crane 起動補助が出力されないためで、通常ビルドで解消した。

### 配布物からモデルだけを生成

```sh
dotnet publish Testing/Duck.Testing.RefereeDriver.Host -c Release -m:2
dotnet publish Testing/Duck.Testing.AppHost -c Debug -p:DuckHostRuntimeProfile=true -p:IsPublishable=true -m:2
dotnet Testing/Duck.Testing.AppHost/bin/Debug/net10.0/publish/Duck.Testing.AppHost.dll --Testing:NamespaceProbe:GenerateModel=true --Testing:StackOwnership:LockPath=pr263-probe-published.log --Testing:Diagnostics:RunId=pr263-yaml
```

Aspire の通常設定は `IsPublishable=false` なので、この確認だけ有効にした。
配布先の3ファイルは元と SHA-256 が一致した。
ビルド先・配布先とも `namespace-probe-owner` と `namespace-probe-follower` の2資源を出力し、起動せずに終了した。

### 異常時

```sh
dotnet test Tracker/Tracker.Tests --no-build --filter "FullyQualifiedName~InvalidYamlFailsBeforeAppHostRegistration"
```

実際の AppHost の入口を使い、型、範囲、未知キー、欠落、子ファイル不在、条件、構文、容量の異常を検査した。
壊れた配列で YamlDotNet の読み取り処理が直接例外を送出したケースも、設定値を含まない共通エラーに変換した。
配布物でも先頭行が `version: [` のファイルを前述のモデル生成コマンドに `--AppHostYaml=ファイルの絶対パス` で指定し、未使用のロックパスで試した。
結果は `Invalid AppHost YAML`、非ゼロ終了、指定したファイルパス・識別用の値の出力なし、ロック生成なし。

### 上書き後の組み合わせ（独立レビュー対応）

個々の値が有効でも、Windows 上で RuntimeHost を使う設定に比較モードや `rvo2` を組み合わせると、
資源登録中に初めて失敗し、ロックと Crane の設定ファイルが残る経路があった。
通常起動だけで両条件とチーム設定を Docker の照会前に検査するよう移した。
不正なポートやチーム色は項目名と制約だけを表示する。専用のモデル生成経路は変更していない。

```sh
dotnet test Tracker/Tracker.Tests --no-build --filter "FullyQualifiedName~InvalidEffectiveSettingsLeaveNoStartupFiles|FullyQualifiedName~CraneFixtureSettingsTests"
```

- 入口 YAML の `RuntimeHostOnWindows` を有効にし、引数で比較モード、`rvo2`、不正ポート、不正なチーム色を個別に指定。4件ともモデルを返さず、ロック・設定ファイルの生成なし、不正値の出力なし。
- 標準ビルドの DLL を直接起動し、同じ設定を環境変数 `Testing__RuntimeHostOnWindows=true` で指定した場合も4件とも非ゼロ終了し、同じ結果を確認した。終了コードの共通化は行っていない。
- 修正後、上記の AppHost・RuntimeHost 試験は追加4件を含め **161/161**、チーム設定は別途 **5/5** 通過した。

## 対象外

Docker の資源起動、実機・試合の完走、Linux 上の実行は検証していない。
既存依存の NuGet 警告は残る。追加パッケージ、イメージ変更、永続設定の変更、追跡アルゴリズムや ER-Force 由来の変更はない。
