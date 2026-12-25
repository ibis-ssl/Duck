# Tracker.CaptureReplay

`Tracker.CaptureReplay` は、保存データを CLI から再生し、再現確認や自動検証に使うツールです。Codex などのエージェントも利用できます。人が時系列を目で追う場合は `Tracker.DebugHost` の `/diagnostics` を使います。

本書の raw vision は SSL-Vision の検出情報を指します。カメラの画像や動画そのものではありません。

## 基本実行

session folder を指定すると、そのフォルダの capture metadata からキャプチャーファイルと保存時に確定したトラッカー設定を取得します。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj -- \
  --capture <session-folder>
```

キャプチャーファイルと設定ファイルを明示する場合:

```bash
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj -- \
  --capture <session-folder>/<capture>.jsonl.gz \
  --settings <session-folder>/<capture>.metadata.json \
  --profile sim
```

## SSL公式ゲームログを再計算する

```sh
dotnet run -c Release --project Tracker/Tracker.CaptureReplay -- --capture match.log.gz
```

`.log` と `.log.gz` に対応します。外側がZIPの場合は、対象のログを取り出して指定します。
受信時刻とファイル順を使い、生 Vision（種別4、検出とフィールド形状）をRuntimeHostと同じER-Force周期世界に入力します。10msごとに公式結果を一度確定し、受信時間軸の末尾を次の周期まで進めます。
審判情報や既存トラッカー出力は再計算の入力にしません。
比較条件の球モデルは `--profile sim` の既定 0.35/0.71/0.57、他のプロファイルは 0.26/0.69/0.43 です。JSON設定のプロファイルで `ErForceBallModel` の三係数を明示できます。
試合録画MCAPと違い、`--recalculate` は付けません。
`committedFrames` は公式周期結果の件数です。raw の最大値は周期内の受信検出数で、特定の候補を生成した原観測の帰属を意味しません。
`--analyze-latency` は受信間隔と周期時刻を出力します。原観測から確定結果への正確な対応付けを持たないため、旧方式の commit lag は非提供です。
帰還ログの比較時刻は周期の受信時計です。帰還を追跡の補正には使用しません。従来方式の gate・reorder・merge などの調整引数は新規周期再計算では移行エラーになります。

## 試合録画の通常再生と再計算

試合録画の MCAP ファイルを指定すると、保存時の追跡状態と判定イベントを処理順に出力します。
通常世界の旧録画は保存結果の再生を使用します。生 Vision を取り出して新規に計算する場合は ER-Force 周期世界の入力にします。記録当時の旧方式の計算は研究用の比較入口に限定されます。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay -- --capture match.mcap
```

起動時にER-Force周期世界を選択した録画は、同じ通常再生命令で保存した公式周期結果（payloadと送信成否）を出力します。選択拡張v2を読むには対応版が必要です。原Visionも同じ録画に保持されます。完全な選択世界の再計算には録画開始以前の候補履歴等が必要なため、初版の選択録画は保存済み結果の再生を利用してください。

試合録画の取り扱いは[試合録画と通常再生の設計](../Design/DebugHost/match-recording-design.md)を参照する。

## ロボット追跡を部分ごとに比較する

同じ試合の青 0 番を例に、標準の確定処理と撮影ごとに計算する ER-Force 方式で結果が分かれる処理を調べます。
`--robot Y3` なら黄 3 番です。通常の再生やサービスの設定は変わりません。

```bash
dotnet build Tracker/Tracker.CaptureReplay
dotnet run --no-build --project Tracker/Tracker.CaptureReplay -- compare-robots match.mcap --robot B0 --export-input > blue0.tsv
dotnet run --no-build --project Tracker/Tracker.CaptureReplay -- compare-robots blue0.tsv --parts matrix --parameters aligned > result.tsv
```

`matrix` は次の 6 か所を切り替えた 64 構成と、標準の確定処理を使う `runtime` 列を出します。
全構成が不要なときは、たとえば `--parts observation,velocity` で観測の選択と速度補正だけを ER 方式にします。

| 調べたいこと | 指定 |
|---|---|
| 本家と同じ方式で照合する | `--parts er --parameters native` |
| 観測選択、予測、位置・速度・共分散の補正、出力を選ぶ | `--parts observation,prediction,position,velocity,variance,output` から必要な名前だけを指定 |
| 共通の雑音条件で全項目を対照にする | `--parts control --parameters aligned` |
| 標準の確定処理で採用した観測と出力を確認する | `--parts runtime --parameters sim` |

最初に、同じ `case` の同じ `step` で、採用したカメラと撮影時刻（`obs`）を比べます。
その後、予測（`pred`）、補正（`post`）、照会結果（`out` または `absent`）の順で見ます。
`runtime` は ER 方式のトラッカーが採用した観測と確定した出力だけを記録し、比較用の内部状態は作りません。
対象の機体を検出しなかった照会では、`runtime` は最後の確定値を保持し、`er` は有効な候補を照会時刻まで進めます。
同じ `step` でも、出力が表す時刻まで同じとは限りません。
旧比較コマンドの `--parts duck` は廃止し、指定すると終了コード 2 を返します。
標準の RuntimeHost は `er` と同じ処理を使いますが、撮影をまとめてから出力します。
製品経路は、生 Vision のログを通常の `--capture` で指定して再計算します。MCAP の保存済み結果は通常再生で閲覧します。

### 補正だけを再計算する例

```bash
dotnet run --no-build --project Tracker/Tracker.CaptureReplay -- compare-robots blue0.tsv --parts er --parameters native --trace blocks > blocks.jsonl
dotnet run --no-build --project Tracker/Tracker.CaptureReplay -- compare-robots blocks.jsonl --block correction --parts position,variance > without-er-velocity.jsonl
```

`--block` は `observation`、`prediction`、`correction`、`output` または `all`。1 行だけ切り出しても再計算できます。
例では位置と共分散を ER 方式のまま残し、速度だけ対照に替えます。後の行の入力は記録したままです。

`--parts` を省くと元の方式で照合し、差があれば終了コード 1 を返します。方式の変更時は差を表示し、再計算できれば 0。
入力エラーは 2 です。途中まで出力されていても、終了コード 2 の結果は使用しないでください。

[追跡の比較設計と制限](../Design/Core/Details/tracker-robot-comparison.md) · [本家との照合結果](../../reports/pr-264-er-force-robot-comparison.md)

## 遅延分析

raw vision に対して自前トラッカーが遅れて見える場合は、キャプチャーファイルを直接読む代わりに `--analyze-latency` を使います。未加工の検出情報の受信周期と、再生後に追跡フレームが確定するまでの `ReceivedAt` 基準の遅延を同じ出力で確認できます。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj -- \
  --capture <session-folder> \
  --analyze-latency \
  --skip-tracker-snapshots \
  --max-latency-frames 8
```

`--reorder-window-ns 0` のように追跡エンジンの設定を一時的に上書きして対照実行すると、reorder window が遅延に与える影響を切り分けられます。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj -- \
  --capture <session-folder> \
  --analyze-latency \
  --skip-tracker-snapshots \
  --max-latency-frames 8 \
  --reorder-window-ns 0
```

## よく使うコマンドラインオプション

| コマンドラインオプション | 用途 |
| --- | --- |
| `--capture <path>` | `*.jsonl.gz` のキャプチャーファイル、公式の `*.log` / `*.log.gz`、試合録画 `*.mcap`、または session folder。 |
| `--settings <file>` | `Tracker.DebugHost/appsettings.json` 形式の設定、または capture metadata。session folder を入力する場合は省略できます。 |
| `--profile <name>` | 設定から選ぶトラッカーの設定プロファイル。既定は `sim`。 |
| `--analyze-latency` | raw vision の受信周期と、トラッカーの確定遅延を出力します。 |
| `--max-latency-frames <count>` | 追跡フレームごとの遅延詳細の最大出力数。 |
| `--skip-tracker-snapshots` | capture metadata に基づく `trackerSnapshot` / `trackerComparison` 行を出力しません。 |
| `--detail-filter <condition>` | 条件に合う確定済みの追跡フレームの詳細を出力します。複数指定できます。 |
| `--expect <condition>` | 集計指標を検証し、失敗時は exit code を 1 にします。 |
| `--merge-window-ns <value>` | 再生中だけ `Engine.MergeWindowNs` を上書きします。 |
| `--reorder-window-ns <value>` | 再生中だけ `Engine.ReorderWindowNs` を上書きします。 |

## 出力の見方

- `capture=...`: 実際に再生したキャプチャーファイル。
- `settingsFile=...`: 実際に使った設定または付随情報。
- `settings=...`: 再生に適用した主なトラッカー設定。
- `packets=... committedFrames=...`: 再生結果の概要。
- `trackerSnapshot ...` / `trackerComparison ...`: capture metadata が参照する補助ファイルから復元した、保存時の tracker snapshot と比較結果。
- `latencySummary ...`: 未加工入力の受信周期とトラッカーの確定遅延の概要。
- `latencyFrame ...`: 出力数を制限した追跡フレームごとの遅延詳細。

`latencySummary` の確定遅延はキャプチャーの `ReceivedAt` と、追跡フレームが確定したパケットの `ReceivedAt` の差です。イベント時刻の差ではなく、保存記録の再生上で「raw vision が見えた時刻」と「トラッカーの確定結果が出た時刻」の差を見る指標です。`--reorder-window-ns` や `--merge-window-ns` を変えた対照実行で遅延が下がる場合、その対象時間幅の設定が見かけの遅れに寄与しています。

## 自動検証

`--expect` には、集計指標が満たすべき条件を指定します。条件を満たさない場合は exit code 1 で終了するため、自動検証に利用できます。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj -- \
  --capture <session-folder> \
  --expect committed-frames\>0 \
  --expect max-balls\<=1
```

利用できる集計指標は `--help` で確認できます。


## SSLログと機体帰還ログの照合

変換済みのROS帰還ログ（IBISFBLG v1、ros2.crane.robot_feedback.json 1.x）を読み取ります。
同じディレクトリの同じ共通名の .feedback を自動で読み、改名・移動した場合は --feedback <file> を指定します。
同名の .log と .log.gz が両方ある場合は --feedback で明示してください。

帰還の受信時刻を基準に、フレームを構成する最新の元Vision受信時点から過去50ms以内の同じチーム・機体の帰還を選び、オドメトリ速度の大きさと追跡速度、および最も近い生Vision位置との差を集計します。
新鮮な帰還のある追跡フレーム数、無効速度、帰還はあるが追跡がない件数を区別し、時刻や値を補間しません。
この比較は追跡アルゴリズムの補正に帰還を投入する処理とは独立です。帰還の速度も独立した正解値として扱いません。
不完全なログは同期再生の入力に使わず、未知形式は集計の読み飛ばし件数に含めます。
