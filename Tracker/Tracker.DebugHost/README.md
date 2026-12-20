# Tracker.DebugHost

`Tracker.DebugHost` は SSL-Vision の UDP パケットを受信し、ブラウザで未加工入力と追跡結果の表示を確認しながら、必要に応じて公式形式の `TrackerWrapperPacket` を UDP で配信する ASP.NET Core アプリケーションです。

本書で raw vision は SSL-Vision の検出情報を指す。カメラの画像や動画そのものではない。

## できること

- `VisionReceiver` 設定に従って SSL-Vision パケットを受信する
- `Raw` 表示でカメラごとの検出結果と集約表示を確認する
- `Tracked` 表示でトラッカーの統合結果、キック・接触・フィールドの状態、送信関連カウンタを確認する
- 複数の設定プロファイルを定義し、UI または API から実行中の設定プロファイルを切り替える
- `Tracker:PublishUdp` が有効なら公式形式の `TrackerWrapperPacket` を UDP のマルチキャストまたはユニキャストで送信する
- 未加工の Vision、Duck の追跡結果、受信した外部トラッカーの結果を1本の MCAP に録画し、後から同じ標本で見比べる

## 前提

- .NET SDK `10.0`
- SSL-Vision パケットを送る送信元
- 外部トラッカーも比較する場合は、その `TrackerWrapperPacket` を受信できる接続先（Vision と Duck だけの録画には不要）
- ブラウザで `Tracker.DebugHost` の HTTP 接続先に接続できること

## 起動方法

リポジトリ直下から実行します。

```bash
dotnet run --project Tracker/Tracker.DebugHost --launch-profile https
```

既定の起動設定は次の URL を使います。

- `https://localhost:7042`
- `http://localhost:5289`

ブラウザを自動起動したくない場合は `--no-launch-profile` か `ASPNETCORE_URLS` を使ってください。

```bash
ASPNETCORE_URLS=http://0.0.0.0:5289 dotnet run --project Tracker/Tracker.DebugHost --no-launch-profile
```

## 画面の使い方

トップページは `/` です。

### 画面ヘッダー

- `Packets`: 受信した未加工パケット数です
- `Errors`: 受信・デコード・ソケット処理で記録されたエラー数です
- `Remote`: 直近のパケットの送信元の通信アドレスと通信ポートです
- `Received`: 現在表示中データの受信時刻です

### `Raw` モード

- 初期表示は `Raw` です
- フィールドに未加工の検出結果を描画します
- `Aggregate` とカメラごとの表示を切り替えられます
- 右側の表示領域で観測フレームの番号、カメラ ID、表示元、未加工 JSON を確認できます

### `Tracked` モード

- トラッカーが確定した追跡フレームを描画します
- 右側の表示領域で次を確認できます
- 有効な設定プロファイルの名前
- 送信成功数 / 失敗数
- 入力の観測を基準とするデータ時刻 / 追跡フレームの確定処理中に取得した時刻
- キック / 接触 / フィールドの状態
- primary ball（主対象のボール）/ secondary ball（主対象以外で追跡を続けるボール）
- 黄色 / 青色チームのロボット

トラッカー側で追跡フレームがまだ確定していない場合は `No tracked frame` が表示されます。

`Publish OK` / `Publish Fail` は現在実装の内部カウンタです。`PublishUdp=false` のときも追跡フレームの処理自体は成功扱いになり、`Publish OK` が増えることがあります。実送信の有無は `Tracker:PublishUdp` と送信先設定を合わせて判断してください。

### 実行時の設定プロファイルの切り替え

- `Tracked` モードの `Profile Control` から定義済みの設定プロファイルを選べます
- 切り替えを要求すると有効な設定プロファイルが切り替わり、古い追跡フレームは一度消去されます
- `VisionReceiver:Profiles` に同名の設定プロファイルがある場合は、受信処理のマルチキャスト用の通信アドレス、通信ポート、使用する IPv4 の通信アドレスもその設定プロファイルに追従します
- 新しい入力から追跡フレームが確定すると、新しい設定プロファイルに基づく追跡結果が再表示されます

画面と API の操作が重なったときは、DebugHost が先に受け付けた操作を優先します。
例えば、画面を開いた後に API で `fast` へ切り替わると、変更前のボタンを押しても設定は上書きされません。
画面にお知らせが出たら、現在の設定を確認して、必要なら選び直してください。拒否した操作は自動では再実行しません。

### ボールの追跡設定を一時変更

`Tracked` の `Profile Control` で「ボールの追跡設定を読み込む」を選び、変更したい値を入力して「適用」を押します。

| 項目 | 入力 | 何が変わるか |
| --- | --- | --- |
| 出力下限 | 0〜1 | 可視度がこの値を下回るボールを追跡結果と配信から外します。 |
| 半減期（秒） | 正の有限値。実効下限0.001秒 | ボールを見失った後の可視度の下がり方です。0.2秒なら、観測が途切れた0.2秒後に可視度が半分になります。 |
| 予測ノイズ | 正の有限値。実効下限0.001 | 大きいほど新しい観測で位置と速度を補正しやすくなります。観測ノイズは変わりません。 |
| 観測ノイズ | 正の有限値。実効下限0.001 | 大きいほど観測位置の不確かさを大きく見積もり、予測から外れた新しい観測への追従が緩やかになります。予測ノイズは変わりません。 |

新しく入力した予測ノイズや観測ノイズで分散を安全に計算できない場合は受け付けません。不正な入力があればすべての項目を未適用のままにします。設定名、配信先、設定ファイルは変わりません。

- 値が変わった場合だけ追跡状態を初期化します。「取消」は未適用の入力だけを取り消します。
- 録画中や保存の確定待ちの間は適用できません。設定が変わったとき、画面は最新の適用値と以前の下書きを分けて表示します。新しい適用値を確認する間は適用できません。確認できた値は自動で表示します。切り替えに失敗した場合は、使える設定を選び直すと編集を再開できます。読み直しても下書きは残ります。現在の設定に使うには「現在の設定で編集を続ける」を選び、その後「適用」を押します。
- 旧設定の半減期が0.001秒なら、0.0001秒の下書きは実効値が同じなので、切り替え先の半減期を上書きしません。どちらのノイズも同様です。ノイズを入力していなければ、読み込んだ旧設定値は検証や上書きの対象にせず、切り替え先の値を使います。不正な下書きは修正できるように残します。
- 編集できるのはボールの出力下限・半減期・予測ノイズ・観測ノイズだけです。ほかの数値、ロボット、HTTPの入力形式、ER-Force由来の計算式は変えていません。

### `Diagnostics` ページ

#### 起動ごとの診断ログを読む

`/diagnostics` のファイル一覧から、起動ごとの診断ログ（`.mcap`）を選びます。対象は `Tracker:Diagnostics:DirectoryPath` 配下の完成した MCAP です。実在するファイルを直接指定するには `Tracker:Diagnostics:FilePath` を使います。

行を選ぶと、記録時刻・重要度・発生元・本文を確認できます。画面上部では次の3つの件数を区別しています。

| 画面の表示 | 意味 |
| --- | --- |
| `Displayed` | 画面に表示した記録の件数（最大10,000件）。 |
| `Skipped` | 形式や内容を読み取れず、表示できなかった件数。 |
| `Omitted by display limit` | 読み取れたものの、上限を超えて表示しなかった件数。これらの記録は元の MCAP に残ります。 |

このログは閲覧専用です。追跡結果を比較するには、次の手順で作った録画を選んでください。

#### 1本の MCAP を録画・再生する

1. トップページで「録画を開始」を押します。録画には Vision の受信パケット、Duck の診断標本、受信した外部トラッカーのパケットと、録画開始時の設定が入ります。
2. 「録画を停止して保存」を押します。保存を確定できた場合だけ `*.mcap.partial` が `*.mcap` になります。保存先への移動に失敗した場合は「同じ録画の保存を再試行」を選べます。
3. `/diagnostics` の一覧で完成した録画を選びます。別の環境へ渡す場合は、完成した `.mcap` だけを再生先の `VisionReceiver:PacketCapture:DirectoryPath` 直下へコピーしてください。ファイル名は変えてもかまいません。
4. 「Settings」で録画時の設定を確認します。「表示元」で Vision・Duck・記録された外部トラッカーを選び、「前へ」「次へ」「再生」またはスライダーで同じ診断標本を見比べます。外部結果との対応は画面の「外部の追跡結果との対応」で確認してください。

診断標本がない録画は「標本なし」と表示します。設定は再生画面で使うだけで、稼働中のトラッカーや通信先は変更しません。形式と読み込みの条件は[単一 MCAP の録画・復元設計](../Design/DebugHost/capture-on-recording-design.md)を参照してください。

過去に作った JSONL と補助ファイルの組は[旧 CaptureOn 比較ログの設計](../Design/DebugHost/debug-host-cli-ui-detail-design.md)に従って読みます。現行の録画を再生するために、旧形式のフォルダや補助ファイルをそろえる必要はありません。

## API

設定プロファイルの切り替えは HTTP API からも要求できます。既定の起動設定では `UseHttpsRedirection()` が有効なため、通常は HTTPS の接続先を使ってください。

```bash
curl -k -X POST https://localhost:7042/api/tracker/profile-switch/fast
```

- URL 内のパラメータ `{profileName}` は `Tracker:Profiles` に定義した名前です
- 既定の起動設定の通常系では `202 Accepted` が返ります
- 画面からの切り替え中は `409 Conflict` が返ります。切り替えが済んでから届く POST は、新しい要求として扱います
- 存在しない設定プロファイルの名前を指定すると `Tracker:Profiles` の解決に失敗し、現状実装では 4xx ではなくサーバーエラーになります

## 設定ファイル

主な設定は [`appsettings.json`](./appsettings.json) にあります。

### `VisionReceiver`

未加工の SSL-Vision パケットの受信設定です。

| キー | 意味 |
| --- | --- |
| `MulticastAddress` | 受信対象のマルチキャスト宛先です。値がマルチキャスト範囲ならその宛先へ参加します。通常は SSL-Vision 側のマルチキャスト宛先を指定します。 |
| `Port` | SSL-Vision パケットの受信に使う通信ポートです。 |
| `InterfaceAddress` | マルチキャスト参加に使う、この端末の IPv4 の通信アドレスです。`null` の場合はこの端末で利用可能な IPv4 の通信アドレスを自動探索します。ネットワーク接続が複数ある環境や参加に失敗する場合は、明示指定すると安定します。 |
| `PacketCapture` | 受信した UDP パケットを後で再生できるように圧縮保存する設定です。 |
| `Profiles` | 設定プロファイルごとの受信処理の上書き設定です。`Tracker` 側の有効な設定プロファイルの名前と同名の項目があれば、起動時と実行中の設定プロファイルの切り替え後にその受信設定へ追従します。 |

### `VisionReceiver:PacketCapture`

AppHost の比較構成では、`Testing:DebugHost:CaptureRootPath` を任意の基準として指定できます。省略時は `%LOCALAPPDATA%` です。指定値を基準の場所として扱い、その配下に `Duck/Aspire/<run-id>/captures` を作成します。AppHost の構成試験では一時領域を指定し、ホストの既定保存先へ書き込みません。

後日の再生専用構成は `Testing:DebugHost:ReplayOnly=true` と、既存の保存先を絶対位置で示す `Testing:DebugHost:ReplayDirectoryPath` を指定します。この構成は `DebugHost` だけを起動し、既存の保存先を `/data/replay` へ読み取り専用で割り当てます。記録の有効化と視覚入力・追跡データのUDP送受信は行いません。再生元は変更・削除されず、`ReplayOnly` と他のAppHostモードを同時指定した場合は起動を拒否します。

Aspire の比較構成では `VisionReceiver:PacketCapture:DirectoryPath` をコンテナ内の `/data/captures` に設定します。

| キー | 現行の録画での役割 |
| --- | --- |
| `Enabled` | 起動時から録画するかどうか。既定は `false`。通常は必要な区間だけ画面で開始・停止します。 |
| `DirectoryPath` | 保存先・再生用一覧のフォルダ。相対パスは実行ファイルのディレクトリが基準です。既定値は `packet-captures`。 |
| `FilePrefix` | ファイル名の接頭辞。完成名は `<prefix>-<UTCの開始時刻・ミリ秒>-<GUID>.mcap` です。 |
| `DiagnosticsSampleIntervalMilliseconds` | 最新の Vision と Duck の状態を診断標本として採取する周期です。既定値は 100 ms。 |

`FlushEachPacket` は旧形式の JSONL 用の設定で、単一 MCAP の保存を確定する操作の代わりにはなりません。

#### 旧形式のログを CLI で調べる

以下の `*.jsonl.gz` と `*.metadata.json` は旧 CaptureOn の入力例です。現行の MCAP を画面で見るときに JSONL へ変換する必要はありません。

```bash
DOTNET_CLI_HOME="$PWD/.codex-dotnet-home" \
NUGET_PACKAGES="$PWD/.codex-nuget-packages" \
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj --no-restore -- \
  --capture Tracker/Tracker.DebugHost/bin/Debug/net10.0/packet-captures/ssl-vision-packets-<timestamp>-<guid>.jsonl.gz \
  --settings Tracker/Tracker.DebugHost/bin/Debug/net10.0/packet-captures/ssl-vision-packets-<timestamp>-<guid>.metadata.json \
  --profile sim
```

旧 CaptureOn 比較ログを CLI で検証する場合は、`--capture` に session folder またはその中の `*.jsonl.gz` を渡します。フォルダを渡した場合、CLI は同じフォルダの `*.metadata.json` からキャプチャーと解決済みのトラッカー設定を読み取ります。再生には記録時点で解決済みのトラッカー設定を使い、capture metadata に記録された相対パスから `tracker-packet-snapshots.jsonl` と `tracker-snapshot-alignment.jsonl` も解決します。出力に `trackerSnapshot ... rawPayloadRestored=True` と `trackerComparison ... rule=saved-session-alignment ...` が出れば、保存時対応表に基づく比較まで読み取れています。対応付けがない既存キャプチャーでは `legacy-nearest-timestamp` または非対応状態を確認してください。

raw vision に対して自前トラッカーが遅れて見える場合は、キャプチャーファイルを手作業で読む代わりに `--analyze-latency` を使います。これは未加工の検出結果の受信周期と、再生後に自前トラッカーの追跡フレームが確定されるまでのキャプチャー上の遅れを出力します。capture metadata 由来のスナップショット行が多いキャプチャーでは `--skip-tracker-snapshots` と `--max-latency-frames` で出力量を絞れます。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj --no-restore -- \
  --capture <session-folder> \
  --analyze-latency \
  --skip-tracker-snapshots \
  --max-latency-frames 8
```


自動テストや回帰検証では exit code を使えます。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj --no-restore -- \
  --capture <capture.jsonl.gz> \
  --profile sim \
  --expect 'committed-frames>0' \
  --expect 'max-balls<=1'
```

- `--expect <condition>`: 集計指標の期待条件です。失敗すると exit code `1` になります。
- `--detail-filter <condition>`: 条件に一致する確定済みの追跡フレームの詳細を出力します。複数指定した場合は、すべてを満たす条件として扱います。
- `--max-details <count>`: 詳細出力数を制限します。
- `--settings <file>`: `Tracker.DebugHost/appsettings.json` 形式、またはキャプチャーの `metadata.json` 形式からトラッカー設定を読み込みます。`Tracker.DebugHost/appsettings.json` 形式では `Tracker:RuntimeOverrides` も設定プロファイルへ反映します。

`--settings` はトラッカー設定の解決にも使われます。CaptureOn の capture metadata を渡す通常経路では、キャプチャー時に保存した解決済みの設定と補助ファイルの相対パスを使うため、当時の設定プロファイルと上書き設定を再現できます。手元の `Tracker.DebugHost/appsettings.json` を渡すのは、capture metadata がない古いキャプチャーを現在設定で再評価したい場合や、意図的に別設定で再生したい場合に限ります。手書きの capture metadata を作る場合は、キャプチャーと同じ session folder を基準に `PacketPath`、`MetadataPath`、`DiagnosticsLogPath`、`RenderSnapshotPath`、`DiagnosticsSampleSidecarPath`、`TrackerSnapshotSidecarPath`、`TrackerSnapshotAlignmentPath` と、`DiagnosticsSampleLog`、`TrackerSnapshotLog`、`TrackerSnapshotAlignmentLog` を矛盾なく入れてください。

利用できる集計指標は `packets`, `detections`, `geometries`, `committed-frames`, `max-balls`, `max-robots`, `max-raw-balls`, `max-raw-yellow`, `max-raw-blue` です。追跡フレームの詳細の絞り込みでは `balls`, `robots`, `raw-balls`, `raw-yellow`, `raw-blue` を使えます。未加工系の集計指標は、その確定済みの追跡フレームの元になった検出結果群から集計します。

例えば、未加工入力ではボールが 1 個なのに再生後の追跡フレームでボールが 2 個以上になる箇所を確認する場合は次のようにします。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay/Tracker.CaptureReplay.csproj --no-restore -- \
  --capture <capture.jsonl.gz> \
  --profile sim \
  --expect 'max-balls>=2' \
  --detail-filter 'raw-balls==1' \
  --detail-filter 'balls>=2'
```

テスト用のソースコードから直接扱う場合は `VisionPacketCaptureFile.ReadRecords(path)` で読み戻し、各記録の `ParsePacket()` を `TrackerCoordinator.ProcessPacket(packet, record.ReceivedAt)` または `TrackerEngine.Update(...)` へ順番に渡すことで再生できます。


### `VisionReceiver:Profiles:<name>`

受信処理の設定プロファイルの上書きです。未指定項目は最上位の `VisionReceiver` の値を引き継ぎます。

| キー | 意味 |
| --- | --- |
| `MulticastAddress` | 設定プロファイルの切り替え後に参加するマルチキャストグループの通信アドレスです。 |
| `Port` | 設定プロファイルの切り替え後にソケットを割り当て、受信に使う UDP の通信ポートです。 |
| `InterfaceAddress` | 設定プロファイルの切り替え後にマルチキャスト参加へ使う、この端末の IPv4 の通信アドレスです。 |

### `Tracker`

トラッカー全体の設定です。

| キー | 意味 |
| --- | --- |
| `Enabled` | `true` なら受信パケットを追跡エンジンに流します。`false` なら未加工入力の表示画面だけ動き、追跡結果の更新は行いません。 |
| `PublishUdp` | `true` ならトラッカーパケットの送信処理が UDP 送信します。`false` なら追跡結果の計算は続けますが UDP 送信は行いません。なお UI の `Publish OK` は送信保証カウンタではなく、無送信でも増えることがあります。 |
| `SourceName` | トラッカーパケットの表示元名です。設定プロファイルごとの送信設定と合わせてパケット生成処理に渡されます。 |
| `Uuid` | トラッカーパケットの UUID です。受信側で表示元の識別に使う値です。 |
| `ActiveProfileName` | 起動時に使う設定プロファイルの名前です。`Tracker:Profiles` に存在する必要があります。 |
| `Diagnostics` | トラッカーの未加工入力 / 追跡結果の診断ログ出力設定です。 |
| `Receive` | 録画に含める公式形式の `TrackerWrapperPacket` を受信する設定です。既定は無効です。 |
| `RuntimeOverrides` | 起動時に有効な設定プロファイルへ上書きする任意の設定群です。設定プロファイルの定義を変えずに、一時的な送信設定 / トラッカー調整値を差し込む用途です。 |
| `Profiles` | 設定プロファイルごとの送信 / 追跡エンジン / 調整値の設定です。UI と API の設定プロファイルの切り替え対象にもなります。 |

### `Tracker:Receive`

外部トラッカーとの比較に使うトラッカーパケット受信設定です。`Enabled=true` のときだけ `TrackerConnectionLib` の受信処理が起動します。`MulticastAddress` / `Port` が未指定なら、起動時に有効な設定プロファイルと `Tracker:RuntimeOverrides:Publish` から解決した自前トラッカーの送信先を監視します。`MulticastAddress` / `Port` を明示した場合は、受信処理独自の接続先を監視します。接続先の解決は起動時固定で、実行時の設定プロファイルの切り替え後に受信ソケットは再構成されません。受信した `TrackerWrapperPacket` は録画中の MCAP に保存します。

`Enabled=false` のままでは受信処理が起動しないため、外部トラッカーパケットは記録されません。外部の追跡結果が表示されない場合は、監視接続先、`InterfaceAddress`、OS のマルチキャスト経路、外部トラッカーの送信先が一致しているか確認してください。

| キー | 意味 |
| --- | --- |
| `Enabled` | `true` なら公式形式の `TrackerWrapperPacket` の受信処理を起動します。既定は `false` です。 |
| `MulticastAddress` | 受信処理が監視するマルチキャストグループの通信アドレスです。`null` の場合は起動時に解決済みの自前トラッカー送信先の通信アドレスを使います。 |
| `Port` | 受信処理が監視する UDP の通信ポートです。`null` の場合は起動時に解決済みの自前トラッカー送信先の通信ポートを使います。 |
| `InterfaceAddress` | マルチキャスト参加に使う、この端末の IPv4 の通信アドレスです。`null` の場合は受信処理実装の既定に任せます。複数 NIC がある環境では明示指定してください。 |

```json
"Receive": {
  "Enabled": true,
  "MulticastAddress": null,
  "Port": null,
  "InterfaceAddress": "192.0.2.10"
}
```

### `Tracker:Diagnostics`

トラッカーの調査用診断ログ設定です。起動ごとの新規診断ログは `DirectoryPath` 配下に MCAP 形式で1本保存します。既存の診断ログ（旧形式）を読む場合に限り `FilePath` を指定できます。`FilePath` は新しいログの出力先ではありません。

| キー | 意味 |
| --- | --- |
| `DirectoryPath` | 新しい MCAP 診断ログの保存ディレクトリです。相対パスは実行ファイルのディレクトリを起点に解決します。 |
| `FilePath` | 既存の診断ログを読むときに使う任意の指定先です。新しいログの書き込みには使いません。 |

現在の `appsettings.json` は、`diagnostic-logs` 配下へ起動ごとの MCAP を出力し、旧ファイルの直接指定は無効にする設定です。

```json
"Diagnostics": {
  "DirectoryPath": "diagnostic-logs",
  "FilePath": null
}
```

旧形式の診断ログを開くために `FilePath` を指定する例です。この指定は読み取りだけに使い、既存ファイルを書き換えません。

```json
"Diagnostics": {
  "DirectoryPath": "diagnostic-logs",
  "FilePath": "packet-captures/existing-diagnostics.log"
}
```

標準出力と MCAP に記録するログには `Logging:LogLevel` が適用されます。DebugHost の `appsettings.json` の既定値は `Warning` です。次の例は `Information` のログも記録する検証用の設定であり、既定値ではありません。MCAP の保存先は `Tracker:Diagnostics:DirectoryPath` で設定します。

```json
"Logging": {
  "LogLevel": {
    "Default": "Information",
    "Microsoft.AspNetCore": "Warning",
    "Tracker.DebugHost.Tracking.TrackerCoordinator": "Warning"
  }
}
```

全体の `Information` ログも止めたい場合は `Default` を `Warning` にします。

### `Tracker:RuntimeOverrides`

設定プロファイルの基本設定に対する「上書き」です。指定しない項目は設定プロファイルの値をそのまま使います。

| キー | 意味 |
| --- | --- |
| `Publish.MulticastAddress` | トラッカーパケットの送信先の通信アドレスを一時的に上書きします。 |
| `Publish.Port` | トラッカーパケットの送信先の通信ポートを一時的に上書きします。 |
| `Publish.SourceName` | トラッカーパケットの表示元名を一時的に上書きします。 |
| `Publish.Uuid` | トラッカーパケットの UUID を一時的に上書きします。 |
| `RobotTracker.*` | ロボット追跡の調整値を有効な設定プロファイルに対して上書きします。 |
| `BallTracker.*` | ボール追跡の調整値を有効な設定プロファイルに対して上書きします。 |
| `KickDetector.*` | キック判定の調整値を有効な設定プロファイルに対して上書きします。 |

現状の UI / HTTP API では個別の上書き値を入力する機能はなく、`appsettings.json` の起動時設定として使う想定です。

### `Tracker:Profiles:<name>:Publish`

トラッカーパケットの送信先設定です。

| キー | 意味 |
| --- | --- |
| `MulticastAddress` |公式形式の `TrackerWrapperPacket` の送信先の通信アドレスです。マルチキャスト / ユニキャストのどちらも指定できます。 |
| `Port` |公式形式の `TrackerWrapperPacket` の送信先の通信ポートです。設定プロファイルごとに切り替えられます。 |

### `Tracker:Profiles:<name>:Engine`

追跡エンジンの時系列処理設定です。

| キー | 単位 | 意味 |
| --- | --- | --- |
| `ReorderWindowNs` | ns | パケットの到着順とイベント時刻順がずれたとき、遅れて届くパケットを待ち、並べ替えるための猶予時間です。大きいほど並べ替えには強くなりますが、追跡フレームの確定は遅れます。 |
| `MergeWindowNs` | ns | 近接した時刻の検出結果を同じ追跡フレームにまとめる対象時間幅です。大きいほどカメラ間の統合はしやすくなりますが、別の追跡フレームまで混ざりやすくなります。 |
| `GeometryResetFieldLengthThresholdMm` | mm | フィールドの長さの変化により、追跡状態を初期化する閾値です。 |
| `GeometryResetFieldWidthThresholdMm` | mm | フィールドの幅の変化により、追跡状態を初期化する閾値です。 |
| `KalmanInitialVelocityVariance` | 任意係数 | 新規の追跡状態の速度不確かさです。大きいほど初期の観測揺れを速度として取り込みやすくなります。 |
| `KalmanProcessNoiseScale` | 任意係数 | `ProcessNoise` を Kalman filter の予測に用いる分散へ変換する係数です。大きいほど急な動きへ追従しやすく、停止時の揺れは増えやすくなります。 |
| `MeasurementNoiseVarianceScale` | 任意係数 | `MeasurementNoise` を観測分散へ変換するときの係数です。大きいほど観測値の重みを小さくし、未加工の検出結果の小刻みな揺れの影響を抑えます。 |

フィールド形状の変更により追跡状態を初期化するときは、未処理の検出情報も消去し、`TrackedSnapshotStore` に保持している、旧形状を前提とする最新の追跡フレームを消去します。

### `Tracker:Profiles:<name>:RobotTracker`

ロボット追跡の調整値です。

| キー | 単位 | 意味 |
| --- | --- | --- |
| `ProcessNoise` | 任意係数 | Kalman filter の予測で見込む process noise の大きさです。大きいほど素早い動きに追従しやすく、安定性は下がります。 |
| `MeasurementNoise` | 任意係数 | 観測の誤差として見込む measurement noise の大きさです。大きいほど観測値の重みを小さくします。 |
| `VisibilityHalfLifeSeconds` | s | 観測が来ない追跡状態の可視性をどの速度で減衰させるかです。 |
| `Gate` | 任意係数 | 既存の追跡状態と新観測を同一対象とみなす近傍判定の厳しさです。小さいほど厳しくなります。 |
| `OutlierLimitMm` | mm | 外れ値として弾く許容距離の上限です。 |
| `IdentitySwitchDistanceMm` | mm | 既存の別 ID の追跡状態の近傍へ突然現れたロボット ID 変更候補を抑制する距離です。`0` で無効化できます。 |
| `OrientationMeasurementNoiseRad` | rad | ロボットの向き観測に見込む観測誤差です。大きいほど向きの観測値の重みを小さくします。 |
| `OrientationProcessNoise` | 任意係数 | ロボットの向きを推定する Kalman filter で見込む process noise の大きさです。 |
| `InitialAngularVelocityVariance` | 任意係数 | 新規ロボット追跡状態の初期角速度不確かさです。 |
| `AngularVelocityLimitRadPerS` | rad/s | ロボット角速度推定の上限です。 |

### `Tracker:Profiles:<name>:BallTracker`

ボール追跡の調整値です。意味はロボット追跡とほぼ同じですが、ボール固有に `TrackLifetimeNs` を持ちます。

| キー | 単位 | 意味 |
| --- | --- | --- |
| `ProcessNoise` | 任意係数 | ボールの運動を推定する Kalman filter で見込む process noise の大きさです。 |
| `MeasurementNoise` | 任意係数 | ボールの観測に見込む measurement noise の大きさです。 |
| `VisibilityHalfLifeSeconds` | s | 観測が消えたボールの追跡状態の可視性をどの速度で減衰させるかです。 |
| `Gate` | 任意係数 | 既存のボール追跡状態と観測を結び付ける近傍判定の厳しさです。 |
| `OutlierLimitMm` | mm | 外れ値として弾く距離上限です。 |
| `TrackLifetimeNs` | ns | 観測消失後も追跡状態を保持する最長時間です。 |

### `Tracker:Profiles:<name>:KickDetector`

キック、浮き球、接触周辺の判定設定です。

| キー | 単位 | 意味 |
| --- | --- | --- |
| `KickSpeedThresholdMmPerS` | mm/s | この速度以上をキック検出候補とみなします。 |
| `ChipHeightThresholdMm` | mm | ボールの高さがこの値を超えると浮き球の判定に使われます。 |
| `ContactMarginMm` | mm | ロボットとボールの接触とみなす距離の余裕です。 |

## 設定プロファイルの考え方

- `default` と `fast` のように複数の設定プロファイルを置けます
- 設定プロファイルの切り替えでは、送信先の通信ポートだけでなく、追跡エンジン、ロボット追跡、ボール追跡、キック判定の調整値もまとめて切り替えます
- 同一の設定プロファイルの名前でも実行時の上書き設定が違えば別設定として適用されます

## 典型的な変更例

### SSL-Vision の受信 NIC を固定する

```json
{
  "VisionReceiver": {
    "MulticastAddress": "224.5.23.2",
    "Port": 10020,
    "InterfaceAddress": "192.168.10.5"
  }
}
```

### トラッカーの設定プロファイルに対応する受信処理の設定プロファイルを分ける

```json
{
  "VisionReceiver": {
    "MulticastAddress": "224.5.23.2",
    "Port": 10020,
    "InterfaceAddress": null,
    "Profiles": {
      "sim": {
        "MulticastAddress": "224.5.23.2",
        "Port": 12020,
        "InterfaceAddress": "10.0.0.5"
      }
    }
  },
  "Tracker": {
    "ActiveProfileName": "sim"
  }
}
```

### 追跡結果パケットの送信を止めて表示画面だけ使う

```json
{
  "Tracker": {
    "Enabled": true,
    "PublishUdp": false
  }
}
```

### 起動時の設定プロファイルを `fast` にする

```json
{
  "Tracker": {
    "ActiveProfileName": "fast"
  }
}
```

## 注意点

- `Tracker:ActiveProfileName` や設定プロファイルの切り替え先は、必ず `Tracker:Profiles` に定義した名前にしてください
- マルチキャスト受信に失敗する場合は `VisionReceiver:InterfaceAddress` の明示指定を優先してください
- 設定プロファイルの切り替え API は未知の設定プロファイルの名前に対して 4xx を返さずサーバーエラーになるため、呼び出し側で事前に設定プロファイルの一覧を一致させてください
- この手順を確認した実行環境では、`Duck.slnx` 全体のビルドに `-m:1 -p:BuildInParallel=false` が必要なことがありますが、`Tracker.DebugHost` の実行方法自体は上記のとおりです
