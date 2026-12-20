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

`config check` は開発用 AppHost の設定を検査します。
`config explain` は同じ検査の後、指定した1項目の採用値・採用元・適用順を表示します。

`--key` で確認できるのは受信ポートとプランナーです。同梱の設定を上書きしない場合、次の値を使います。

| 確認する項目 | `--key` に指定する名前 | 採用値 | 採用元 |
| --- | --- | --- | --- |
| シミュレータの受信ポート | `Testing:Simulator:IbisPort` | `12346` | `apphost.yaml` |
| プランナー（通常・比較） | `Testing:Crane:Planner` | `visibility_graph` | `apphost-simulation.yaml` |
| プランナー（試合） | `Testing:Crane:Planner` | `rvo2` | `apphost-match.yaml` |

リポジトリの最上位から次のように実行します。

```sh
cd Testing/Duck.Testing.AppHost
dotnet run --no-launch-profile -- config check
dotnet run --no-launch-profile -- config explain --key Testing:Simulator:IbisPort
dotnet run --no-launch-profile -- config explain --key Testing:Crane:Planner --Testing:Mode=match
```

最後のコマンドでは `--Testing:Mode=match` で試合用の設定を選びます。

```text
Testing:Crane:Planner = rvo2
採用元: 取り込み YAML apphost-match.yaml（順番 2）
適用順: 取り込み YAML apphost-match.yaml（順番 2）
```

「適用順」の最後が採用元です。[上書きの例](#上書きの例)では環境変数より起動引数が優先され、ポートは `32346` です。

### 検査条件と終了時の動作

| 確認点 | 条件・結果 |
| --- | --- |
| 検査対象 | YAML の構成・型・上限と、上書き後の受信ポートとプランナーを検査します。 |
| 値の形式 | 採用元には子項目のない単一の値が必要です。優先度の低い設定元の子項目は無視します。 |
| Windows 上の RuntimeHost | `Testing:RuntimeHostOnWindows=true` なら `base` と `visibility_graph` の組み合わせが必要です。 |
| 別の設定ファイル | 入口を替える場合は末尾に `--AppHostYaml=ファイルのパス` を付けます。 |
| 引数 | `config` は先頭、`--key` は `explain` の直後に一度だけ置きます。引数と紛らわしい値は `--項目名=値` と書きます。 |
| 表示 | 同梱以外のファイル名、上書き前の値、秘密保存場所からの値は表示しません。失敗時は採用値を表示せず、通常起動にも進みません。 |
| 終了コード | `0` 成功、`1` 確認処理の失敗、`2` 引数や設定の誤り、`130` `Ctrl+C` による中止。 |

Docker への照会、イメージや通信の確認、ロックや試走用ファイルの作成、資源の登録、試走は行いません。
Windows の起動ツールや [RuntimeHost 単体の確認](../RuntimeHost/runtime-host-plan.md#起動せずに設定を確認する)とは別のコマンドです。

## 配布と制限

- ビルド出力の `apphost.yaml`、`apphost-simulation.yaml`、`apphost-match.yaml` は同じ場所に置きます。別の入口は環境変数 `AppHostYaml` または AppHost の `--AppHostYaml=絶対パス` で指定します。相対指定はプロセスの作業ディレクトリ基準です。
- 入口を替えるときも3ファイルを一緒にコピーします。子ファイルは記述元を基準に解決し、入口のディレクトリ外は参照できません。選んだ子がなくても配布版には戻りません。
- 起動時に一度だけ読みます。イメージの固定、実行ごとの識別子、Docker の所有確認、個別の診断モードは従来の処理が決めます。起動ツールが行う事前準備を YAML で変更するものではありません。
- [RuntimeHost 単体](../RuntimeHost/runtime-host-plan.md#単体起動と設定)の `appsettings.yaml` は別の設定です。AppHost 用の YAML を渡しません。
