# Tracker.RuntimeHost 設計

## 目的

SSL-Vision を受信した時点で追跡状態を更新し、選んだ方式で結果を送信する。この処理を画面表示や診断データの再生から分離する。単体でも開発環境でも同じ実行体を使い、実時間処理に専念できる構造にする。

## 実装方針

図では処理名の下に実装関数名を示す。表の関数名から定義を参照できる。同名の関数は表の定義が示す型で区別する。外部実装や概念上の分岐結果には関数名を作らない。

![Duck 内の RuntimeHost の位置](runtime-host-overview.dio.svg)

| 図の処理名 | 実装関数名（定義への参照） | 説明 |
| --- | --- | --- |
| SSL-Vision / Simulator | 外部実装 | 検出情報の送信元。Duck 内に送信元の実装定義はない。 |
| AppHost | [`Add`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L132) | 開発構成の資源を登録する。 |
| Tracker.RuntimeHost | [`AddRuntimeHost`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeHostServiceCollectionExtensions.cs#L19)、[`ProcessLatestPacket`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeHostOperationLoop.cs#L75) | 受信・追跡処理・送信の実行体。 |
| `Tracker.Core` | [`ProcessPacket`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L51) | 共通の追跡処理を呼ぶ。 |
| Game Controller Crane | 外部実装 | 追跡結果の受信先。Duck 内に受信処理の実装定義はない。 |
| Tracker.DebugHost | [`CaptureRenderTickSnapshot`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.DebugHost/Vision/VisionLiveDisplaySnapshotProvider.cs#L36) | 表示用の読み取り状態を固定する代表関数。 |

`Tracker.RuntimeHost` は画面を持たない .NET 10 の実行体である。`Tracker.Core` を同一プロセス内で利用し、公式形式の追跡結果を通信先へ送る。将来の AutoRef mode も同一プロセスに置ける境界を残すが、判定処理の実装は対象外とする。`Tracker.Executer` / `Tracker.Executor` はトラッカー専用の名称になるため採らない。

| 構成要素 | 責務 | 境界 |
| --- | --- | --- |
| RuntimeHost | 受信・設定の解決・追跡処理・送信 | DebugHost の型や画面を参照しない |
| `Tracker.Core` | 追跡状態、設定に従う実行処理、公式形式への変換 | 画面・診断ログの保存と再生を参照しない |
| DebugHost（旧 Tracker.Server） | 検出情報・追跡結果の表示、キャプチャー、再生、比較 | UDP の購読または `Tracker.Core` の読み取り用スナップショットを使う |
| AppHost | 開発環境の起動と通信経路の準備 | 製品の追跡処理を変更しない |

raw vision は SSL-Vision の検出情報を指し、カメラの画像や動画そのものではない。

## 実装詳細

### 単体起動と設定

リポジトリの最上位から起動する例（[README の単体起動](../../../README.md#trackerruntimehost)）。

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- --profile sim
```

ロボット追跡は [ER-Force 方式](../Core/Details/tracker-robot-comparison.md)に統一した。`settings.Tracker.RobotTrackingMode` は省略するか `ErForce` を指定する。旧方式の `Duck` は指定できない。ボール追跡は変更しない。

ER 方式の予測・補正には本家に合わせた定数を使う。従来のロボット用雑音や外れ値の設定は使わない。
送信時期とロボットを出力する条件は、選んだプロファイルに従う。
方式の指定が不正な場合は起動前に終了コード 2 で停止する。

`RuntimeHostCommandLine` は .NET のコマンドライン設定と対応表を使って `--profile <name>` または `--profile=<name>` を `Tracker:ActiveProfileName` に反映する。環境変数・設定ファイルからも設定を受け、`RuntimeTrackerConfigurationResolver` が既存の設定プロファイルを解決し、`TrackerRuntimeResolvedOptions` を生成する。CLI から設定プロファイルの定義は作らない。

単体起動では [appsettings.yaml](../../Tracker.RuntimeHost/appsettings.yaml) を一度だけ読み込む。
例えば、送信先を変えずに実験用の受信ポートだけ変えるなら、`VisionReceiver__Port=11020` を環境変数に指定する。
このとき `--VisionReceiver:Port=12020` も渡すと、受信ポートは `12020` になる。

| 適用順（後が優先） | 処理 |
| --- | --- |
| YAML | [合成ライブラリ](../../../Configuration/Configuration.Composition/README.md)が `when` を評価し、子を記述順に取り込んでから親の値を重ねる |
| 環境変数 | AppHost の `Tracker__ActiveProfileName=sim` などを反映する |
| 起動引数 | `--profile fast` など、今回の起動に限った変更を反映する |

別ファイルは `--RuntimeYaml=/config/field.yaml` で指定する。相対パスはホストのコンテンツルート基準。
指定がなければ同ルートの `appsettings.yaml`、なければ実行ファイルと同じディレクトリを使う。
明示指定したファイルが読めない場合は既定ファイルで代用しない。

[RuntimeHostYaml](../../Tracker.RuntimeHost/RuntimeHostYaml.cs) は `kind: duck.runtime` の一つの構成を受け取り、
`settings` 配下を .NET の設定キーに変換する。例えば受信ポートは整数で指定し、引用符付き文字列にはしない。
取り込み先は入口のディレクトリ内に限る。配布に含める部品は `config/` 以下に `.yaml` で置く。

合成失敗や型違い、不明なプロファイルでは、受信・録画のサービスを登録する前に終了コード 2 で停止する。
ログレベルなど、ホスト構築時に初めて判明する設定エラーも、受信・録画を開始せず終了コード 2 で停止する。
いずれも設定値や例外の原文は表示しない。起動後の実行障害はこの設定エラーに含めない。

YAML の変更は次回起動時に反映する。実行中の自動再読込は行わない。

| 入力・操作 | 条件 | 採用値・結果 |
| --- | --- | --- |
| 引数なし | 設定ファイルの値を変更しない | `sim`、送信先 `224.5.23.2:11010` |
| `--profile=default` | 既存の名前 | `224.5.23.2:10010` |
| `--profile fast` | 既存の名前 | `224.5.23.2:10011` |
| `--profile=` または値なし | 不正な CLI 指定 | 起動失敗。既定値で代用しない |
| `--profile unknown` | 名前が設定にない | 設定解決で失敗 |
| 設定の `ActiveProfileName` が空 | CLI の空指定とは別 | `default` が存在すれば採用、なければ失敗 |
| `RuntimeHost:PublicationMode` | 既定値 `Periodic` | 定期周期で配信する。カメラ到着時に配信するには `CameraArrival` を指定する |
| `RuntimeHost:OperationLoopIntervalMilliseconds` | 既定値 10 ms | 定期周期方式の配信間隔。両方式で設定変更の確認にも使う。0 以下は起動時に拒否 |

Vision の取り出しは、設定変更を確認する時刻まで待たない。`sim` の 10 ms（`ReorderWindowNs=10000000`）は先行出力の後で補正できる撮影時刻の差であり、配信までの待ち時間ではない。

運用時に調整する値は設定に出す。通信形式の項目名など、固定すべき契約は設定化しない。

### 旧 JSON から移行する

**古いファイルを残しても設定は反映されない。** RuntimeHost は `appsettings.json` と
`appsettings.{環境名}.json` を開かない。内容が壊れていても起動を妨げず、YAML の代わりにも使わない。

1. [配布 YAML](../../Tracker.RuntimeHost/appsettings.yaml) をコピーする。旧ファイルが空の `{}` だけなら移行は不要。
2. `kind: duck.runtime` の `settings` の中で、変更していた項目を置き換える。
3. [設定を確認](#起動せずに設定を確認する)してから、同じ `--RuntimeYaml` と引数で起動し直す。

| 旧ファイルの使い方 | 移行先 |
| --- | --- |
| 受信ポートを変更 | `settings` → `VisionReceiver` の `Port: 12020`。数値は引用符で囲まない。 |
| 環境名ごとに設定を変更 | 環境ごとの YAML を `--RuntimeYaml=/config/field.yaml` で選ぶ。環境名からは自動選択しない。 |
| その場だけプロファイルを変更 | 環境変数 `Tracker__ActiveProfileName=fast` または起動引数 `--profile fast`。 |
| `ObservationRegion: null` で全域に戻す | 取り込み先を含めて [観測領域](../Core/Details/tracker-architecture-observation-region.md) の指定を省く。 |

AppHost 経由でも、RuntimeHost が読む設定ファイルは YAML のみ。AppHost 自体の設定や録画形式は変わらない。

### 起動せずに設定を確認する

リポジトリの最上位で実行する。どちらのコマンドも結果を表示して終了し、受信、送信、録画、診断を開始しない。

#### 設定ファイルを編集したら

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- config check
```

成功すると「設定は有効です。トラッカーは起動していません。」と表示する。
ポートの空きや通信の可否は検査しない。

#### 受信ポートが想定と違ったら

`config explain` で実際の採用値と、その値を決めた設定元を調べる。

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- config explain --key VisionReceiver:Port
```

表示例：末尾に `--VisionReceiver:Port=12020` を加えた場合。

| 表示 | 読み方 |
| --- | --- |
| `VisionReceiver:Port = 12020` | この設定で起動すると `12020` で受信する。 |
| `採用元: 起動引数` | ファイルの値より起動引数を優先した。 |
| `適用順` | 受信ポートを指定した設定元が並ぶ。右端の `起動引数` が採用元。 |

`入口 YAML` と `取り込み YAML` の番号は合成順を表す。値の指定がなければ `コード既定値` と表示する。

表示対象は受信ポートだけ。ファイル名や不採用の値は表示しない。

#### 確認後の対応

| 終了コード | 意味 | 次にすること |
| --- | --- | --- |
| `0` | 設定は有効 | 動かす場合は[単体起動](#単体起動と設定)に進む。 |
| `1` | 検査を実行できない | 指定したファイルを読み取れるか確認する。 |
| `2` | 設定または引数が不正 | 設定値と指定方法を見直す。 |
| `130` | 確認を中断 | 必要ならもう一度実行する。 |

#### 引数を追加するとき

`--RuntimeYaml`、`--profile`、環境変数は通常起動と同じように使える。

- `dotnet run` の区切り `--` は一つだけ書き、その直後に確認コマンドを置く。
- `--key` は `explain` の直後に一度だけ指定する。
- 上書きする設定は確認コマンドの後に置く。例：`--VisionReceiver:Port 12020`。

| 項目 | 条件 |
| --- | --- |
| `VisionReceiver:Port` | `1` ～ `65535` の整数を一つだけ指定する。YAML で `Port: [11456]` と書くと配列になるため、`Port: 11456` と書く。 |
| `Testing:Diagnostics:Http:Port` | コンテナ外で診断を有効にした場合だけ、同じ範囲の整数を一つ指定する。省略時は `39108`。 |

等号を含む値は `--Tracker:SourceName=x=y` や `--RuntimeYaml=run=qa.yaml` のように一つの引数にまとめる。
[引数を誤った場合の動作](../../../reports/issue-150-runtimehost-config-inspection.md#確認操作と設定値の区別)と[等号を含むファイル名の例](../../../reports/issue-150-runtimehost-config-inspection.md#等号を含むパスと設定キーの区別)を参照。

### 単体起動時の受信から送信まで

**配信の既定は定期周期方式。** [配信方式の選び方と数値比較](tracker-publication-modes.md)を参照。

入力側では、先に届いたカメラの検出情報で追跡状態を更新し、別のカメラが後から届けば同じ撮影時刻の推定を更新する。接触、キック、場外は、後から同じ組に加わる撮影を受け付けなくなってから判定する。

| `Tracker:Profiles:<profile-name>:Engine:PublishOnCameraArrival` | 採用した検出情報 1 件あたりの Core の出力 |
| --- | --- |
| `true`（省略時も有効） | 1 件。未着側のロボットは前回の追跡状態から予測 |
| `false` | 0 件以上。従来どおり撮影時刻でまとめ、確定した追跡結果を順に返す |

[先着と後着の図・補正の条件](../Core/Details/tracker-core-engine-detail-design.md#カメラごとの先行出力)を参照。

#### 先行出力の採用理由と既知の欠点

先着カメラの観測をすぐに推定に取り込むため、実機・シミュレーションともに Core の先行出力を既定で有効にする。以下は Vision 到着時配信における測定結果。[比較試験](../../../reports/issue-317-camera-state-preview.md)では次の欠点も確認した。

- **停止中の移動指令**。[Crane の再生試験](../../../reports/issue-317-camera-state-preview.md#crane-で自機の指令まで届くか)では、停止境界でカメラの到着順によって一時的に 0.691 m/s の移動指令が出た。補正後は全 96 回で停止に戻った。実機の移動距離、振動の有無、試合中の発生頻度は未計測。
- **処理と通信の負荷**。後着時の再計算が増え、2 台のカメラの録画では従来設定の約 4 倍の出力があった。受け手にも同じ撮影時刻の更新が届く。
- **球の判定の遅れ**。接触・キック・場外の通知は観測の確定まで待つ。単眼で遠くへの再配置を検出した合成試験では、撮影間隔 16 ms で主球の交代まで 48 ms かかった。

カメラの観測をまとめてから Core で確定するには、対象プロファイルの `Engine` で `PublishOnCameraArrival: false` を指定する。タイマーと Vision のどちらを配信のきっかけにするかは、[配信方式](tracker-publication-modes.md)で選ぶ。

#### Vision 到着時方式の受信・送信経路

![単体起動の代表的な処理](runtime-host-standalone.dio.svg)

| 図の処理名 | 実装関数名（定義への参照） | 説明 |
| --- | --- | --- |
| 起動・設定解決 | [`ApplyOverrides`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeHostCommandLine.cs#L21)、[`Resolve`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeTrackerConfigurationResolver.cs#L17)、[`AddRuntimeHost`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeHostServiceCollectionExtensions.cs#L19) | CLI 設定、設定プロファイルの解決と実行処理の登録。 |
| 設定は有効？ | [`ValidateProfileArguments`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeHostCommandLine.cs#L41)、[`ResolveProfile`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeTrackerConfigurationResolver.cs#L55)、[`AddRuntimeHost`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeHostServiceCollectionExtensions.cs#L19) | CLI の指定と設定プロファイルの存在を検証する。設定確認間隔の検証は起動時に行う。 |
| 起動失敗 | 分岐結果 | 不正な設定で起動を拒否する結果。独立した関数ではない。 |
| 受信処理 | [`RunAsync`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeVisionReceiverService.cs#L55)（`RuntimeVisionReceiverService`） | 受信待ちを繰り返す。 |
| 追跡処理 | [`RunAsync`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeHostLifecycleService.cs#L42)（`RuntimeHostLifecycleService`） | 受信処理と並行して通知を待つ。 |
| SSL-Vision UDP 受信待ち | [`RunAsync`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeVisionReceiverService.cs#L55)（`RuntimeVisionReceiverService`） | UDP の受信を待つ。 |
| 復号できる？ | [`ProcessDatagram`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeVisionReceiverService.cs#L155) | 受信パケットの復号を試みる。 |
| 破棄・記録 受信継続 | [`RecordDecodeFailure`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeVisionReceiverService.cs#L441) | 復号失敗を記録し、受信待ちに戻る。 |
| 保存して通知 | [`StorePacket`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeVisionPacketBuffer.cs#L23) | カメラごとに最新分を選び、保存したときに追跡処理へ知らせる。 |
| 最新値バッファ カメラごと | [`StorePacket`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeVisionPacketBuffer.cs#L23)、[`TryTakeLatestBatch`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeVisionPacketBuffer.cs#L84) | 最新値を保持し、取り出した分を除く。検出情報なしは別枠。 |
| 受信通知待ち | [`WaitForPacketAsync`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeVisionPacketBuffer.cs#L16) | 待機前に届いた通知も受け取れる。複数の通知は一つにまとめる。 |
| 追跡有効・ 未処理あり？ | [`ProcessLatestPacket`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeHostOperationLoop.cs#L75) | 追跡の有効性と未処理分の有無を確認し、受信時刻順に取り出す。 |
| 処理なし 次の入力 | [`RunAsync`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeHostLifecycleService.cs#L42)（`RuntimeHostLifecycleService`） | 追跡せず、次の受信通知を待つ。 |
| 共通処理：追跡 | [`ProcessPacket`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L51) | 取り出した各パケットで追跡処理を呼ぶ。 |
| 確定あり？ | [`DispatchResult`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | 確定結果があるときだけ新規の追跡結果を更新する。 |
| 出力なし 次の入力 | 分岐結果 | 確定しなければ、送信せず次の入力へ進む。 |
| 最新状態を更新 | [`UpdateLatestFrame`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L44) | 確定した追跡結果の最新状態を更新する。 |
| パケット生成 | [`Generate`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L39) | 公式形式のパケットを作る。 |
| UDP 送信 有効？ | [`Publish`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L70) | UDP 送信設定を確認する。 |
| 非送信 次の入力 | [`Publish`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L70) | 送信無効なら UDP に送らず戻る。 |
| UDP 送信 次の入力 | [`Publish`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L70) | 確定した結果を送信し、次の入力へ進む。 |

`RuntimeVisionReceiverService` は UDP を受信し、`SSL_WrapperPacket` を復号する。復号失敗は受信診断に記録して破棄し、次の受信を続ける。受信側は最新値バッファに保存して追跡側へ知らせ、計算の完了を待たずに次の受信へ進む。

**同じカメラから複数届いたとき**

`RuntimeVisionPacketBuffer` は、次の取り出しまでに届いた検出情報をカメラごとに 1 件だけ保持する。検出情報のないパケットは別枠で最後に届いた 1 件を保持する。

- 通常は撮影時刻（`TCapture`）が新しい方を残す。フレーム番号では判定しない。
- 時刻が同じか、どちらかが正の有限値でない場合は、後から届いた方を残す。
- 形状の更新順を保つため、後から届いた方だけに形状がある場合や、両者の形状が異なる場合も後から届いた方を残す。先に届いた方に形状があり、別枠や別のカメラに異なる形状が残っている場合も同様。

取り出す前に同じカメラから、新しい撮影（1.00 秒）、古い撮影（0.99 秒）の順で届くと、到着順だけで上書きする方式では古い方が追跡に渡る。形状の差がなければ、現在は受信時に新しい方を残す。受信バッファは取り出した撮影を保持しない。先行出力後の補正は追跡エンジンが担当する。

これは、[受信待ちの各撮影を順に処理する ER-Force](https://github.com/ibis-ssl/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L94-L152) の移植ではなく、カメラごとに 1 件に絞る Duck 独自の選択規則である。

**確認範囲**：逆順を作った試験では、受信から追跡処理を経て送信した追跡結果と録画上の採否を照合した。比較した短縮試合 3 本の録画では、記録順で同じカメラの撮影時刻が逆行した例はなかった。試合中の停止を解消することは確認していない。

録画中は受信した両方の原文を残す。追跡処理に渡さなかった方には、[採用しなかった理由](https://github.com/ibis-ssl/Duck/blob/fc72d3137d6874b9165526c96d75343be2360275/Tracker/Tracker.RuntimeHost/RuntimeVisionReceiverService.cs#L209)として `superseded-before-operation-loop` を記録する。

**受信通知と設定変更の扱い**

| きっかけ | RuntimeHost の処理 |
| --- | --- |
| 受信通知 | `ProcessLatestPacket` で設定変更を反映する。追跡が有効なら最新分をまとめて取り出し、受信時刻順に `TrackerCoordinator.ProcessPacket` へ渡す |
| 取り出した後の受信 | 次の通知が残るため、処理中に届いた入力にも別の受信を待たずに対応する |
| 設定確認の時刻だけが到来 | [`RefreshSettings`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeHostOperationLoop.cs#L114) で設定変更を確認する。新たな撮影として扱わず、保留中の入力も強制確定しない |
| 設定反映に失敗し、撮影を取り出せなかった場合 | 次の通知または設定確認で、バッファに残っている最新分だけを再試行する。取り出し済みの撮影は戻さない |
| ホストの停止 | 受信通知と設定確認の待機を解除する。停止を理由に未確定の結果は送信しない |

確定した追跡フレームごとに最新状態を更新し、パケットを生成する。UDP 送信が無効でもこの二つは行う。確定が 0 件なら新しい追跡結果は作らない（形状変更による状態の消去とは別）。

| 処理 | 条件・例 | 結果 |
| --- | --- | --- |
| 受信 | 設定ファイルの `224.5.23.2:10020/UDP`、`ListenAddress` は `0.0.0.0` | 全 IPv4 で待ち受ける。設定を省略した型のポート既定値は 10006 |
| 受信 | `InterfaceAddress` 未指定／指定 | 利用可能な IPv4 の候補／指定された IPv4 でマルチキャストに参加する |
| 受信 | 参加候補なし、または全候補で参加失敗 | 起動時に受信を開始できない。一部で参加成功なら警告して継続 |
| 受信 | マルチキャスト以外の IPv4 を指定 | マルチキャストに参加せず、指定した待受先で UDP を受ける |
| 受信 | `VisionReceiver:Enabled=false` | 受信口を開かない |
| 復号 | 正常／不正な通信形式 | 保存・受信診断の更新／破棄・復号失敗の記録と受信の継続 |
| 保存 | 取り出す前に、形状なしでカメラ 0 の A、カメラ 1 の B、カメラ 0 の C を順に受信。C の撮影時刻が A より新しい | B、C の受信時刻順に処理。取り出した分は次の通知で再処理しない |
| 保存 | 上と同じ受信順で、C の撮影時刻が A より古い | A、B の受信時刻順に処理。C は追跡に使わない |
| 受信通知 | `Tracker:Enabled=false` または未処理分なし | 追跡処理を呼ばず、次の通知を待つ |
| 確定 | 確定した追跡フレームが 0 件 | 新しい追跡スナップショットも UDP 送信もなし。次の入力を待つ |
| 確定 | 追跡フレームが確定 | 最新スナップショットを更新し、公式形式のパケットを生成する |
| 送信 | `Tracker:PublishUdp=true` | 例：`sim` では `224.5.23.2:11010/UDP` へ送信。送信元名と UUID はともに `ibis` |
| 送信 | `Tracker:PublishUdp=false` | 最新状態の更新とパケット生成は行うが、UDP へ送信しない |
| 送信 | 送信時に例外 | 失敗を統計に記録する |

### 入力の取り出しを受信通知に変えたときの遅延

以下は受信キューの取り出しを比較した過去の測定で、現在の配信周期とは測定対象が異なる。受信通知の効果を測るため、計測時の main（`6416cae`）と、そこに #311 だけを加えた版（`02caa73`）を比較した。同じ試合録画の6区間（各方式で計5,976入力）を、Linuxの同一ホスト内で交互に再生し、追跡結果のUDPを別ソケットで受け取るまで測った。

| 測る区間 | 指標 | 周期で取り出す | 通知で取り出す | 短縮 |
| --- | --- | ---: | ---: | ---: |
| 出力を確定させたVision入力の復号開始からUDP受信まで | 中央値 | 4.784 ms | 0.354 ms | 4.430 ms（93%） |
| 同上 | 95パーセンタイル | 15.057 ms | 1.751 ms | 13.306 ms（88%） |
| 結果に使った最新の観測の受信からUDP受信まで | 中央値 | 22.972 ms | 16.482 ms | 6.490 ms（28%） |

確定させた入力を起点にした中央値は6区間すべてで短くなった。一方、最大値は初回比較で29.264 msから69.242 msに伸びた。該当区間の再測定でも通知方式の最大値は4.834～98.103 msとばらついたため、最長の遅れまで改善したとは言えない。

カメラ入力の並べ替えと統合の待ち時間は残る。撮影からVisionが届くまでの時間、実機での遅延、座標飛びの改善はこの計測の対象ではない。Windowsの標準試合は完走を確認したが、Windows上の遅延は未計測。2台目を待たずに先行出力する変更（[#318](https://github.com/ibis-ssl/Duck/pull/318)）と録画書き込みの分離も含めていない。

[追試の比較条件と結果](https://kero-todo-sync-pilot.ableisle37.chatgpt.site/todo?view=board#work-todo-40d821a7-9dec-4a24-8082-b4b9d7225b1d) · [実装レポートと再実行手順](../../../reports/issue-309-vision-receive-events.md)

### 共通実行処理の境界（`RUNTIME-HOST-005`、`RUNTIME-HOST-009`）

`TrackerCoordinator` は `ITrackerEngine.Update` を直列に実行し、`TrackerUpdateResult.EmittedEvents` の順でイベントを処理する。設定プロファイルの切り替えの制御要求を管理し、確定済み追跡フレームごとに `TrackedSnapshotStore` を更新する。`TrackerPacketGenerator` が公式形式の `TrackerWrapperPacket` を生成し、`ITrackerPacketPublisher` へ送信を依頼する。送信設定の反映、成功・失敗の統計と通知も共通実行処理の責務とする。

`Tracker.Core` は DebugHost の名前空間、Blazor、`VisionPacketCaptureSession`、`TrackerRenderSnapshot`、`TrackerPacketSnapshotLog`、`TrackerSnapshotAlignmentLog` を参照しない。DebugHost の受信・記録経路が `Tracker.Core` を利用する場合も、`TrackerRuntimeResolvedOptions` を渡し、診断固有の `TrackerResolvedOptions` に依存させない。

### 開発構成

![開発用 `base` の代表的な通信経路](runtime-host-development.dio.svg)

| 図の処理名 | 実装関数名（定義への参照） | 説明 |
| --- | --- | --- |
| Simulator（Docker） | 外部実装 | 検出情報を送信する外部製品。 |
| Linux 転送（検出情報） | [`ForwardAsync`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97) | Linux 側で受けた検出情報を Windows に転送する。 |
| Windows 転送（検出情報） | [`ExecuteTransferAsync`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Testing/Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs#L58)、[`ForwardAsync`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97) | Windows 側で転送された検出情報を RuntimeHost の受信先に送る。 |
| RuntimeHost（Windows） | [`ProcessDatagram`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.RuntimeHost/RuntimeVisionReceiverService.cs#L155)、[`ProcessLatestPacket`](https://github.com/ibis-ssl/Duck/blob/6c588d8e1e3cae0f3c8a1781989f0655721fdbb7/Tracker/Tracker.RuntimeHost/RuntimeHostOperationLoop.cs#L75)、[`Publish`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L70) | 検出情報を受け取って追跡し、確定した結果を送る。 |
| Windows 転送（追跡結果） | [`ExecuteTransferAsync`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Testing/Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs#L58)、[`ForwardAsync`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97) | 追跡結果を Windows から Linux へ転送する。 |
| Linux 転送（追跡結果） | [`ForwardAsync`](https://github.com/ibis-ssl/Duck/blob/283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97) | 転送された追跡結果を Docker 内の製品へ送る。 |
| Game Controller / Crane | 外部実装 | 追跡結果を受ける外部製品。 |

Windows の既定の開発用 `base` は、.NET 10 SDK と Linux コンテナを実行できる Docker Desktop を使う。詳細な準備、終了、転送の契約は [開発用 UDP 転送設計](../../../Testing/duck-development-udp-design.md) に委ねる。

| 起動経路 | RuntimeHost の配置 | ビジョンの受信元／追跡結果の送信先 |
| --- | --- | --- |
| 単体起動 | 起動した OS のプロセス | SSL-Vision 互換の送信元／設定した UDP の通信先 |
| `dotnet run --file scripts/start-duck-simulation.cs`（引数なし、または `--host-runtime`） | Windows、`Debug` 構成 | Windows 転送のループバック／WSL の仮想ネットワークインターフェース上の Windows 転送 |
| 同起動ツールの `--helper-free-compose` または `--persistent` | Docker、`Release` 発行物 | Docker 内の Simulator／Game Controller・Crane |

開発用 `base` の `sim` は、Simulator の `224.5.23.2:10020/UDP` を入力、追跡結果の `224.5.23.2:11010/UDP` を出力とする。Windows 構成では両側の製品通信をマルチキャストのまま保ち、境界のみ UDP ユニキャストで運ぶ。AppHost が受信インターフェースと送信インターフェースを設定する。RuntimeHost が開発用の転送を内包するわけではない。

| 方向 | 送信元 → 転送 → 受信先 |
| --- | --- |
| 検出情報 | Simulator → Linux 転送 → Windows 転送 → RuntimeHost |
| 追跡結果 | RuntimeHost → Windows 転送 → Linux 転送 → Game Controller・Crane |

開発用の観測経路として、`Tracker:Receive:Enabled` を有効にすると RuntimeHost は外部の公式形式の追跡結果を受信し、受信診断に記録する。既定は無効で、受信先の既定は `224.5.23.2:11010`。この経路は上図の追跡処理への入力ではない。

AppHost が選ぶ構成ごとに、RuntimeHost の入出力の役割が異なる。

| 開発構成 | RuntimeHost の役割 | AppHost が選ぶ送受信設定 |
| --- | --- | --- |
| `base` | 検出情報を受信し、自ら追跡結果を送信 | `sim`、UDP 送信は有効、送信先 `224.5.23.2:11010` |
| `match` | 検出情報を受信し、外部トラッカーの公式形式出力を観測。自らの UDP 出力は停止 | `Tracker__PublishUdp=false`、`Tracker__Receive__Enabled=true`、受信先 `224.5.23.2:11010`（`Tracker__Receive__MulticastAddress` と `Tracker__Receive__Port`） |

AppHost の比較構成では DebugHost などを追加する。試合準備やチーム情報の設定・反映、転送の再作成手順は [#128](https://github.com/ibis-ssl/Duck/issues/128) および [開発環境の説明](../../../Testing/README.md) を参照する。

### 診断と表示の境界（`RUNTIME-HOST-006`、`RUNTIME-HOST-007`）

RuntimeHost の追跡と送信を画面表示や再生に従属させない。`VisionLiveDisplaySnapshotProvider` が同じ描画更新時点の読み取り用スナップショットを作る境界、外部追跡結果の複製、診断用データの独立した採取周期は DebugHost の責務である。詳細は [DebugHost の設計](../DebugHost/debug-host-maintainability-design.md) と [表示・キャプチャー設計](../DebugHost/raw-vision-viewer-plan.md) を参照する。旧形式の完全互換を求めない。以前の設計で定めた画面と診断採取の詳細は参照先に残し、RuntimeHost の設計には重複させない。

RuntimeHost の診断出力は MCAP の境界を利用するが、記録の契約や再生方法は [診断ログの設計](../DebugHost/debug-host-cli-ui-detail-design.md) に委ねる。UI、MCAP、将来の AutoRef の実装は本書の対象外とする。

### 想定事象

| ID | 区分 | 対象処理 | 条件 |
| --- | --- | --- | --- |
| S-01 | 通常 | 起動・設定 | 既存の `sim` または `fast` |
| S-02 | 失敗 | 起動・設定 | 空の CLI 指定、存在しない名前、設定確認の間隔が 0 |
| S-03 | 通常 | 受信・保存・追跡処理 | 複数のカメラから検出情報を受信 |
| S-04 | 境界・失敗 | 復号・追跡処理 | 不正なパケット、未処理分なし、追跡無効 |
| S-05 | 通常 | 確定・送信 | 追跡フレームの確定 0 件／1 件以上、送信有効／無効 |
| S-06 | 通常 | 開発構成 | Windows／Docker の `base`、または Docker の `match` |
| S-07 | 境界 | 共通実行処理・診断と表示 | 画面表示や診断採取の周期が変わる |

## 受け入れ条件

- AC-01（S-01、S-02）：設定ファイルから確認間隔と送信先を選び、不正な指定では起動を拒否する。
- AC-02（S-03、S-04）：有効な未処理分をカメラごとに保持し、受信時刻順に一度だけ渡す。不正な通信形式は保存せず受信を続ける。受信は設定確認の周期を待たない。追加の受信がなければ同じ入力を再処理しない。
- AC-03（S-05）：確定済み追跡フレームからだけ最新スナップショットと公式形式の出力を生成し、UDP 送信の有効化設定に従う。確定 0 件なら新たな追跡結果の更新・送信はない。送信無効時も確定結果は更新するが UDP へは送信しない。
- AC-04（S-06）：開発環境でも製品側の入出力形式とポートを維持し、境界の転送を AppHost 側に分離する。`match` では自らの UDP 出力を停止し、外部の追跡結果を観測する。
- AC-05（S-07）：RuntimeHost と `Tracker.Core` は表示・再生の実装に依存せず、画面更新から追跡処理を駆動しない。

## テスト内容

既存のテストは確認する契約を示す。追加の確認計画は既存テストとは区別し、実施結果は本書に含めない。

| テスト ID | 条件 | 既存テスト・追加の確認計画 | 期待結果 |
| --- | --- | --- | --- |
| T-01 | AC-01 | [`RuntimeHostOperationLoopTests`](../../Tracker.Tests/RuntimeHostOperationLoopTests.cs)、[`RuntimeHostScaffoldContractTests`](../../Tracker.Tests/RuntimeHostScaffoldContractTests.cs) | 設定による選択と不正な設定の拒否 |
| T-02 | AC-02 | [`RuntimeHostOperationLoopTests`](../../Tracker.Tests/RuntimeHostOperationLoopTests.cs)、[`RuntimeVisionReceiverDiagnosticsTddTests`](../../Tracker.Tests/RuntimeVisionReceiverDiagnosticsTddTests.cs)、[`RuntimeVisionEventTests`](../../Tracker.Tests/RuntimeVisionEventTests.cs) | 受信通知だけで処理を開始する。処理中に届いたカメラごとの最新分を一度だけ渡し、設定確認では入力を再処理しない。不正な通信形式は破棄する |
| T-03 | AC-03 | [`RuntimeHostOperationLoopTests`](../../Tracker.Tests/RuntimeHostOperationLoopTests.cs)、[`TrackerCoordinatorFrameFlowTests`](../../Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs) | 既存：確定済み追跡フレーム、送信と最新スナップショットが対応する。追加計画：確定 0 件なら新規の追跡結果更新・送信なし。送信無効なら確定結果を更新しても UDP 送信は 0 件 |
| T-04 | AC-04 | 追加計画：下表の構成別の観測先を確認する | `base` の入出力が到達し、`match` の自前送信停止・外部受信が区別できる |
| T-05 | AC-05 | [`RuntimeHostDependencyBoundaryContractTests`](../../Tracker.Tests/RuntimeHostDependencyBoundaryContractTests.cs)、[`RuntimeHostDiagnosticsSampleBoundaryContractTests`](../../Tracker.Tests/RuntimeHostDiagnosticsSampleBoundaryContractTests.cs)、[`RuntimeHostSharedOperationLoopBoundaryTests`](../../Tracker.Tests/RuntimeHostSharedOperationLoopBoundaryTests.cs)、[`RuntimeHostDebugHostReadSideSnapshotBoundaryTests`](../../Tracker.Tests/RuntimeHostDebugHostReadSideSnapshotBoundaryTests.cs) | 既存：`Tracker.Core` の依存禁止、DebugHost の表示・診断処理からの周期処理駆動禁止、同じ描画時点での取得、採取周期の分離を保つ |

T-04 の観測計画（実施結果ではない）。

| 構成 | 観測先 | 期待結果 |
| --- | --- | --- |
| Windows の `base` | Windows 上の RuntimeHost の受信ログ、Windows／Linux 転送、Game Controller と Crane の受信ログ | RuntimeHost の `VisionPacketsReceivedTotal` が増加。転送を経て `224.5.23.2:11010/UDP` の公式形式出力を両製品が受信する |
| Docker の `base` | RuntimeHost の `/health/vision` と Game Controller、Crane の受信 | 検出情報の復号件数が増え、公式形式の出力を両製品が受信する。Crane の `/world_model` の `tracker_detected=true`、`available_tracker=true` を確認する |
| Docker の `match` | RuntimeHost の `/health/vision`、UDP の送信元とパケット | `trackerDiagnostics` の外部追跡結果の復号件数が増え、`trackerReceiverEnabled=true`。UDP の送信元を確認し、RuntimeHost 自身からの UDP 送信はない |

実測結果と受け入れ状況は検証記録に分ける。
