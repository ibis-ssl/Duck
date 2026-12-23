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
受信時刻とファイル順を使い、生Vision（種別4、検出とフィールド形状）のみをDuckに入力します。
審判情報や既存トラッカー出力は再計算の入力にしません。
ログにはDuckの設定がないため、比較に使う設定は `--settings` または `--profile` で指定します。
試合録画MCAPと違い、`--recalculate` は付けません。

## 試合録画の通常再生と再計算

試合録画の MCAP ファイルを指定すると、通常再生で保存時の追跡状態と判定イベントを処理順に出力する。記録時に適用した設定で再計算するには `--recalculate` を追加する。
再計算できるのは全期間の `RobotTrackingMode` が `ErForce` の録画です。`Duck` または方式を記録していない旧 MCAP は `--recalculate` を外して保存結果を見てください。旧方式の計算を ER 方式で代用しません。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay -- --capture match.mcap
dotnet run --project Tracker/Tracker.CaptureReplay -- --capture match.mcap --recalculate
```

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
その挙動を再現する場合は、比較用に 1 台を抽出せず、MCAP を `--recalculate` で読みます。

### 自チームの指令で追従が変わるかを調べる

同じ青 2 番の撮影列を、指令なし・ありで比較します。通常の起動設定は変えません。

```bash
dotnet run --no-build --project Tracker/Tracker.CaptureReplay -- compare-robots blue2.tsv --parts runtime --parameters sim > vision-only.tsv
dotnet run --no-build --project Tracker/Tracker.CaptureReplay -- compare-robots blue2.tsv --parts runtime --parameters sim --cm4-commands cm4.tsv --own-team B > with-commands.tsv
```

`cm4.tsv` は 1 ケース分のタブ区切りです。先頭行を次の列名にし、時刻の昇順に記録します。

| 列名 | 値 |
|---|---|
| `case` | 撮影列と同じケース名。録画を `--robot B2` で直接読む場合は `B2` |
| `effective_ns` | 撮影と同じ時計で、指令が機体に効き始める時刻（ns）。同時刻の重複不可 |
| `team` | 記録時に確定した宛先の色（`B` / `Y`）。`--own-team` には自チームの色を指定 |
| `payload_base64` | CM4 からシミュレーターへの 715 バイトを Base64 で表したもの |

速度を予測に使うのは、位置制御後の `mode 3` のみです。Crane の位置指令や機体からの返信ではありません。
**撮影の記録だけでは、指令の適用時刻や宛先は復元できません。** 別に記録した上の入力が必要です。
標準エラーの登録数が 0 件なら、指令は取り込めていません。
結果の読み方と制約は[指令あり・なしの比較](../../reports/issue-300-command-prediction-experiment.md)を参照してください。

### 短縮試合の物理位置と比べる

黄チームの速度指令と撮影を同じ順序で再生し、指令なし（`baseline`）とあり（`controlled`）を比べます。
過去の試合と同じ条件で採点するため、このコマンドは両方とも撮影をまとめてから計算します。通常のトラッカーの配信設定は変わりません。

```shell
dotnet run --project Tracker/Tracker.CaptureReplay -- compare-robots trial.pcap --cm4-match --own-team Y
```

試験用の Linux シミュレーター（`None`、黄、等速の時計）専用です。
同じ機器で同時記録した撮影・CM4 速度指令・物理位置の 3 系統が必要です。通常の試合録画や実機の記録は使えません。
採点用のユニキャストでは、シミュレーターの128バイト通知の旧形式・共通形式をどちらも扱います。形式に対応する物理位置だけを採点に使い、連番の欠落をまたいで補間しません。
帰還は、送信元を一つのシミュレーターに限定して採取した記録を使ってください。採点器は、同じ機体の帰還が別の送信元へ途中で切り替わっても検出しません。
`Ethernet / IPv4 / UDP` の記録には、`pcap`（`little-endian`）を使います。撮影が分割された場合、UDP ポートだけで絞ると後続断片が抜けるので、[取得条件](../../reports/issue-307-match-command-comparison.md#欠落を再現して直す)を確認してください。

| 集計結果 | 読み方 |
|---|---|
| 終了コード 0 かつ `comparable: true` | 指令を登録でき、動いている機体の撮影と物理位置の時刻が対応した |
| `results.all` | 位置の誤差（mm）、速度の遅れ（ms、正なら遅れ）、100 mm を超えた移動の数 |
| `start`、`brake`、`turn`、`stop`、`opposed` | 発進、減速、旋回、停止、指令に反して動かない場面。件数 0 や `null` は判定できない項目 |

[入力の条件と採点方法](../../reports/issue-307-match-command-comparison.md)を確認してください。指令を含む入力ファイルは公開せず、比較には集計値だけを使います。

主カメラ欠測時を比べるなら、末尾に `--camera-gaps` を加えます。
`cameraCoverage.primaryMissing` に、その間の撮影と物理位置がそろった点の誤差が出ます。
`start.count` は発進前後の採点点数で、発進の回数ではありません。
`onsets.confirmed` が 0 なら、その試合で主欠測中に始まった発進は確認できていません。
指令の有無を比べるときは、指令があり採点もできた同じ組を集める `onsets.firstOutputWithMovingCommand` を見ます。
そこの `count` が 0 なら、試合全体を比較できても主欠測中の発進に対する指令の効果は判定できません。
[試走への組み込み方と集計の読み方](../../reports/issue-322-match-camera-evidence.md)を確認してください。

同一試合を機体別に比較する場合は [2機の採点手順・判定・対照結果](../../reports/issue-322-match-camera-evidence.md#自チームの2機を同じ入力で比べる) を参照。採点対象を指定しても、推定器に入れるほかの機体の撮影や指令は取り除かない。

記録が完了した短縮試合の PCAP を、次のコマンドで採点する。入力 PCAP は書き換えない。

```bash
scripts/score-cm4-two-robot-match.sh ./artifacts/Tracker.CaptureReplay.dll ./records/trial.pcap
```

DLL と PCAP のパスは手元のファイルに合わせて置き換える。

採点を始める前に、撮影を記録したカメラが ID 0 と 1 の2台だけで、記録のコート寸法がすべて 9,000 × 6,000 mm と一致することを確認する。

| 終了コード | 意味 |
| --- | --- |
| 0 | 主カメラ欠測中の指令付き発進を採点できた機体が2台以上 |
| 2 | 入力を読めない・結果が不正、または対象の11台がすべて比較不能 |
| 3 | 比較可能な機体はあるが、主カメラ欠測中の指令付き発進を採点できた機体が2台未満 |
| 4 | カメラの構成が異なるか、ID を確認できない |
| 5 | コート寸法が異なるか、寸法を確認できない |

### Crane に届く機体通知を指令と見比べる

**通知が届いた時刻と、車輪が動いた時刻は別です。**
Crane 側で受けた CM4 の通知を、位置の採点とは別のファイルに記録します。
トラッカーや機体の設定は変えません。

1. 送信元の機体・色と、通知を受けている通信インターフェースを確認します。
2. 下の例では、黄の実機 0 番だけを記録します。試行後に `Ctrl+C` で終了し、取りこぼしがないか確認します。

```shell
umask 077
tcpdump -p -n -i eth0 -s 0 -w feedback.pcap \
  'ip and udp and src host 192.168.20.100 and dst host 224.5.20.100 and dst port 50100 and udp[4:2] = 136'
```

3. 記録元を指定し、通知 1 件を 1 行の JSON にします。**正常終了（戻り値 0）のときだけ**出力を使います。

```shell
dotnet build Tracker/Tracker.CaptureReplay -c Release
dotnet run --project Tracker/Tracker.CaptureReplay -c Release --no-build -- \
  compare-robots feedback.pcap --crane-feedback robot --own-team Y > feedback.jsonl
```

| 記録元の指定 | 抽出するもの |
|---|---|
| `robot` | 規定の CM4 送信元と機体番号を照合。指令の応答番号、車輪から推定した速度、床面の変位と品質 |
| `sim-common` | 共通形式のシミュレータ。自走番号と速度。指令の応答にはしません |
| `sim-legacy` | 旧形式のシミュレータ。速度の格納位置が共通形式と異なります |

色は `B`（青）か `Y`（黄）を指定します。シミュレータでは同じ試合の CM4 相当プロセスの送信元と
Crane 側の受信口を確認してください。採点用のユニキャストは使えません。
記録や出力には送信元が入るため公開せず、[値の読み方と照合の限界](../../reports/issue-307-crane-feedback.md)を確認してください。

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
