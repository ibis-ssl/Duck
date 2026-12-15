# 開発用 AppHost の設定

AppHost は、テストに使うサービスを組み立てる役目です。
例えば、比較するときだけ外部トラッカーを加えます。既定のポートやチーム名は [apphost.yaml](../../../Testing/Duck.Testing.AppHost/apphost.yaml) から読みます。

## 何が起動するか

以下は **AppHost を直接起動した場合** の標準構成です。
共通の5つはシミュレーター、ゲームコントローラー、Crane、CM4 シミュレーター、Duck です。

| `Testing:Mode` | 共通の5つに加えるもの | Crane のプランナー・チーム名 |
| --- | --- | --- |
| 指定なし・`base` | なし | `visibility_graph`・`crane` |
| `comparison` | TIGERs と ER-Force のトラッカー、DebugHost | `visibility_graph`・`crane` |
| `match` | 青チームの TIGERs、TIGERs 自動審判、試合記録、試合進行役 | `rvo2`・`ibis` |

比較用の3つは試合では起動しません。試合の青チームと比較用のトラッカーは別の役割です。
いずれも Duck には `sim` と Vision の `224.5.23.2:10020` を渡します。
直接起動の `match` では Duck の追跡結果の UDP 送信を止め、`224.5.23.2:11010` で追跡結果を受信します。

[Windows の起動ツール](../../../Testing/README.md) は別途、起動対象や値を明示します。
例として `--play-match` は `match` ではなく `base` と Windows 上の RuntimeHost を選び、対戦用の資源を追加します。
この表は起動ツールのオプション表ではありません。

## 決定の流れ

1. 既存の環境変数やコマンドラインからモードを取得します。指定がなければ入口の `mode` の既定値を使います。
2. [設定合成ライブラリ](../../../Configuration/Configuration.Composition/README.md) が `when` を評価し、[試合用](../../../Testing/Duck.Testing.AppHost/apphost-match.yaml) または [通常・比較用](../../../Testing/Duck.Testing.AppHost/apphost-simulation.yaml) からプランナーとチーム名を読みます。入口の共通設定と合成します。
3. [AppHostYaml](../../../Testing/Duck.Testing.AppHost/AppHostYaml.cs) が `apphost`（種類 `duck.apphost`）の設定を検証します。型の違い、未知の項目、必須項目の欠落、無効な条件、[合成上限](../../../Configuration/Design/configuration-composition-design.md)の超過は、資源を登録する前に値やパスを出さずに拒否します。
4. 検証済みの値を既存の設定より低い優先度で登録します。[通常の起動処理](../../../Testing/Duck.Testing.AppHost/Program.cs) は上書き後の組み合わせを確認してから、ロックを取得し、資源を登録します。

例えば `RuntimeHostOnWindows: true` で起動できるのは `base` と `visibility_graph` の組み合わせです。
引数で `comparison` に切り替えたり、プランナーを `rvo2` に変更したりすると、ロックも Crane のチーム設定ファイルも作らずに終了します。

## 上書きの例

優先度は低い順に **YAML → 既存のファイル設定 → 環境変数 → コマンドライン** です。
例えば YAML の `IbisPort: 12346` に対して、環境変数 `Testing__Simulator__IbisPort=22346` を指定すると 22346 を使います。
さらに `--Testing:Simulator:IbisPort=32346` を渡せば 32346 です。
YAML でポートを文字列にした場合は、後から正しい値を渡しても起動しません。

Windows 標準試走（`--play-match`）だけが `Testing:WindowsMatch:CraneRecordingEnabled` を使います。この項目を省略した場合は `false` です。`true` にすると Crane の別録画を追加します。Duck の試合録画はこの設定にかかわらず保存します。

## 起動せずに設定を確認する

リポジトリの最上位から、AppHost を直接呼び出します。最初に `config` を置いてください。

```sh
dotnet run --project Testing/Duck.Testing.AppHost --no-launch-profile -- config check
dotnet run --project Testing/Duck.Testing.AppHost --no-launch-profile -- config explain --key Testing:Simulator:IbisPort --Testing:Simulator:IbisPort=32346
dotnet run --project Testing/Duck.Testing.AppHost --no-launch-profile -- config explain --key Testing:Crane:Planner --Testing:Mode=match
```

- `check` は YAML の構成・型・上限と、上書き後のポート、プランナー、Windows で RuntimeHost を使うモードの組み合わせを検査します。失敗した場合は採用値を表示しません。
- `explain` は同じ検査を行い、指定した1項目の採用値、採用元、適用順を表示します。例えば試合のプランナーは `rvo2`、採用元は同梱の `apphost-match.yaml` です。同梱以外のファイル名や古い候補値、秘密保存場所からの値は表示しません。
- ポートとプランナーには、採用される設定元で単一の値を指定します。同じ設定元に子項目がある場合は、単一の値も指定されていたとしても異常とします。上位の設定元に正しい単一の値がある場合は、下位に子項目が残っていても上位の値を採用します。
- 入口 YAML を替えるには末尾に `--AppHostYaml=ファイルのパス` を渡します。`--key` は `explain` の直後に一度だけ使います。確認に関わる引数と同じ形の文字列を別の設定値にする場合は、`--項目名=値` のように1引数で指定します。確認コマンドの誤配置や無効な指定から試合の起動に切り替わることはありません。
- 成功は終了コード0、指定や設定の異常は2、確認処理の失敗は1、Ctrl+C の取消しは130です。Docker への照会、ロックや試走用ファイルの作成、資源の登録は行いません。イメージや通信、試走そのものは検査しません。

Windows 用起動ツールのオプションではありません。[RuntimeHost 単体の確認](../RuntimeHost/runtime-host-plan.md#単体起動と設定)とも別です。

## 配布と制限

- ビルド出力の `apphost.yaml`、`apphost-simulation.yaml`、`apphost-match.yaml` は同じ場所に置きます。別の入口は環境変数 `AppHostYaml` または AppHost の `--AppHostYaml=絶対パス` で指定します。相対指定はプロセスの作業ディレクトリ基準です。
- 入口を替えるときも3ファイルを一緒にコピーします。子ファイルは記述元を基準に解決し、入口のディレクトリ外は参照できません。選んだ子がなくても配布版には戻りません。
- 起動時に一度だけ読みます。イメージの固定、実行ごとの識別子、Docker の所有確認、個別の診断モードは従来の処理が決めます。起動ツールが行う事前準備を YAML で変更するものではありません。
- [RuntimeHost 単体](../RuntimeHost/runtime-host-plan.md#単体起動と設定)の `appsettings.yaml` は別の設定です。AppHost 用の YAML を渡しません。
