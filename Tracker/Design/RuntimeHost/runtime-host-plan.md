# Tracker.RuntimeHost 設計

## 目的

SSL-Vision の検出情報から追跡結果を周期的に生成・送信する処理を、画面表示や診断データの再生から分離する。単体でも開発環境でも同じ実行体を使い、実時間処理に専念できる構造にする。

## 実装方針

![Duck 内の RuntimeHost の位置](runtime-host-overview.dio.svg)

`Tracker.RuntimeHost` は画面を持たない .NET 10 の実行体である。`Tracker.Core` を同一プロセス内で利用し、公式形式の追跡結果を通信先へ送る。将来の AutoRef mode も同一プロセスに置ける境界を残すが、判定処理の実装は対象外とする。`Tracker.Executer` / `Tracker.Executor` はトラッカー専用の名称になるため採らない。

| 構成要素 | 責務 | 境界 |
| --- | --- | --- |
| RuntimeHost | 受信・設定の解決・周期処理・送信 | DebugHost の型や画面を参照しない |
| `Tracker.Core` | 追跡状態、設定に従う実行処理、公式形式への変換 | 画面・診断ログの保存と再生を参照しない |
| DebugHost（旧 Tracker.Server） | 検出情報・追跡結果の表示、キャプチャー、再生、比較 | UDP の購読または `Tracker.Core` の読み取り用スナップショットを使う |
| AppHost | 開発環境の起動と通信経路の準備 | 製品の追跡処理を変更しない |

raw vision は SSL-Vision の検出情報を指し、カメラの画像や動画そのものではない。

## 実装詳細

### 単体起動と設定

リポジトリの最上位から起動する例（[README の単体起動](../../../README.md#trackerruntimehost-の場合)）。

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- --profile sim
```

`RuntimeHostCommandLine` は .NET のコマンドライン設定と対応表を使って `--profile <name>` または `--profile=<name>` を `Tracker:ActiveProfileName` に反映する。環境変数・設定ファイルからも設定を受け、`RuntimeTrackerConfigurationResolver` が既存の設定プロファイルを解決し、`TrackerRuntimeResolvedOptions` を生成する。CLI から設定プロファイルの定義は作らない。

設定ファイルの値は [`appsettings.json`](../../Tracker.RuntimeHost/appsettings.json) を参照する。汎用の設定合成方式は [#170](https://github.com/ibis-ssl/Duck/issues/170) の設計に委ねる。

| 入力・操作 | 条件 | 採用値・結果 |
| --- | --- | --- |
| 引数なし | 設定ファイルの値を変更しない | `sim`、送信先 `224.5.23.2:11010` |
| `--profile=default` | 既存の名前 | `224.5.23.2:10010` |
| `--profile fast` | 既存の名前 | `224.5.23.2:10011` |
| `--profile=` または値なし | 不正な CLI 指定 | 起動失敗。既定値で代用しない |
| `--profile unknown` | 名前が設定にない | 設定解決で失敗 |
| 設定の `ActiveProfileName` が空 | CLI の空指定とは別 | `default` が存在すれば採用、なければ失敗 |
| `RuntimeHost:OperationLoopIntervalMilliseconds` | 既定値 16 ms、0 以下 | 正の値で周期を決める。0 以下は起動時の検証エラー |

`sim` では順序補正の時間幅も 10 ms（`ReorderWindowNs=10000000`）となる。これは受信後の周期 16 ms とは別の値である。

運用時に調整する値は設定に出す。通信形式の項目名など、固定すべき契約は設定化しない。

### 単体の受信と周期処理

![単体起動の代表的な処理](runtime-host-standalone.dio.svg)

`RuntimeVisionReceiverService` は UDP を受信し、`SSL_WrapperPacket` を復号する。受信と周期処理は独立し、`RuntimeVisionPacketBuffer` が受信時刻とパケットの複製を保持する。検出情報はカメラ番号ごとの最新分、検出情報を持たないパケットは別の一件を保持する。

`RuntimeHostLifecycleService` は周期ごとに `RuntimeHostOperationLoop.ProcessLatestPacket` を呼ぶ。追跡が有効な場合だけ未処理分を一括で取り出し、受信時刻順に `TrackerCoordinator.ProcessPacket` へ渡す。取り出した分はバッファから除く。

| 処理 | 条件・例 | 結果 |
| --- | --- | --- |
| 受信 | 設定ファイルの `224.5.23.2:10020/UDP`、`ListenAddress` は `0.0.0.0` | 全 IPv4 で待ち受ける。設定を省略した型のポート既定値は 10006 |
| 受信 | `InterfaceAddress` 未指定／指定 | 利用可能な IPv4 の候補／指定された IPv4 でマルチキャストに参加する |
| 受信 | 参加候補なし、または全候補で参加失敗 | 起動時に受信を開始できない。一部で参加成功なら警告して継続 |
| 受信 | マルチキャスト以外の IPv4 を指定 | マルチキャストに参加せず、指定した待受先で UDP を受ける |
| 受信 | `VisionReceiver:Enabled=false` | 受信口を開かない |
| 復号 | 正常／不正な通信形式 | 保存・受信診断の更新／破棄・復号失敗の記録 |
| 保存 | カメラ 0 の A、カメラ 1 の B、カメラ 0 の C の順に受信 | 次の周期で B、C の順に処理。A は上書き（説明用の例） |
| 周期処理 | `Tracker:Enabled=false` または未処理分なし | 追跡処理を呼ばない |
| 確定 | 追跡フレームが確定 | 最新スナップショットを更新し、公式形式のパケットを生成する |
| 送信 | `Tracker:PublishUdp=true` | 例：`sim` では `224.5.23.2:11010/UDP` へ送信。送信元名と UUID はともに `ibis` |
| 送信 | `Tracker:PublishUdp=false` | UDP へ送信しない |
| 送信 | 送信時に例外 | 失敗を統計に記録する |

### 共通実行処理の境界（`RUNTIME-HOST-005`、`RUNTIME-HOST-009`）

`TrackerCoordinator` は `ITrackerEngine.Update` を直列に実行し、`TrackerUpdateResult.EmittedEvents` の順でイベントを処理する。設定プロファイルの切り替えの制御要求を管理し、確定済み追跡フレームごとに `TrackedSnapshotStore` を更新する。`TrackerPacketGenerator` が公式形式の `TrackerWrapperPacket` を生成し、`ITrackerPacketPublisher` へ送信を依頼する。送信設定の反映、成功・失敗の統計と通知も共通実行処理の責務とする。

`Tracker.Core` は DebugHost の名前空間、Blazor、`VisionPacketCaptureSession`、`TrackerRenderSnapshot`、`TrackerPacketSnapshotLog`、`TrackerSnapshotAlignmentLog` を参照しない。DebugHost の受信・記録経路が `Tracker.Core` を利用する場合も、`TrackerRuntimeResolvedOptions` を渡し、診断固有の `TrackerResolvedOptions` に依存させない。

### 開発構成

![開発用 `base` の代表的な通信経路](runtime-host-development.dio.svg)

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

AppHost の比較構成では DebugHost などを追加する。試合準備やチーム情報の設定・反映、転送の再作成手順は [#128](https://github.com/ibis-ssl/Duck/issues/128) および [開発環境の説明](../../../Testing/README.md) を参照する。

### 診断と表示の境界（`RUNTIME-HOST-006`、`RUNTIME-HOST-007`）

RuntimeHost の処理周期を画面表示や再生に従属させない。`VisionLiveDisplaySnapshotProvider` が同じ描画更新時点の読み取り用スナップショットを作る境界、外部追跡結果の複製、診断用データの独立した採取周期は DebugHost の責務である。詳細は [DebugHost の設計](../DebugHost/debug-host-maintainability-design.md) と [表示・キャプチャー設計](../DebugHost/raw-vision-viewer-plan.md) を参照する。旧形式の完全互換を求めない。以前の設計で定めた画面と診断採取の詳細は参照先に残し、RuntimeHost の設計には重複させない。

RuntimeHost の診断出力は MCAP の境界を利用するが、記録の契約や再生方法は [診断ログの設計](../DebugHost/debug-host-cli-ui-detail-design.md) に委ねる。UI、MCAP、将来の AutoRef の実装は本書の対象外とする。

### 想定事象

| ID | 区分 | 対象処理 | 条件 |
| --- | --- | --- | --- |
| S-01 | 通常 | 起動・設定 | 既存の `sim` または `fast` |
| S-02 | 失敗 | 起動・設定 | 空の CLI 指定、存在しない名前、周期 0 |
| S-03 | 通常 | 受信・保存・周期処理 | 複数のカメラから検出情報を受信 |
| S-04 | 境界・失敗 | 復号・周期処理 | 不正なパケット、未処理分なし、追跡無効 |
| S-05 | 通常 | 確定・送信 | 追跡フレームの確定、送信有効／無効 |
| S-06 | 通常 | 開発構成 | Windows の `base`、または Docker 内の `base` |
| S-07 | 境界 | 共通実行処理・診断と表示 | 画面表示や診断採取の周期が変わる |

## 受け入れ条件

- AC-01（S-01、S-02）：設定に従って周期と送信先を選び、不正な指定では起動を拒否する。
- AC-02（S-03、S-04）：有効な未処理分をカメラごとに保持し、受信時刻順に一度だけ渡す。不正な通信形式は保存しない。
- AC-03（S-05）：確定済み追跡フレームから最新スナップショットと公式形式の出力を生成し、UDP 送信の有効化設定に従う。
- AC-04（S-06）：開発環境でも製品側の入出力形式とポートを維持し、境界の転送を AppHost 側に分離する。
- AC-05（S-07）：RuntimeHost と `Tracker.Core` は表示・再生の実装に依存せず、画面更新から追跡処理を駆動しない。

## テスト内容

| テスト ID | 条件 | 方法 | 期待結果 |
| --- | --- | --- | --- |
| T-01 | AC-01 | [`RuntimeHostOperationLoopTests`](../../Tracker.Tests/RuntimeHostOperationLoopTests.cs)、[`RuntimeHostScaffoldContractTests`](../../Tracker.Tests/RuntimeHostScaffoldContractTests.cs) | 設定による選択と不正な設定の拒否 |
| T-02 | AC-02 | [`RuntimeHostOperationLoopTests`](../../Tracker.Tests/RuntimeHostOperationLoopTests.cs)、[`RuntimeVisionReceiverDiagnosticsTddTests`](../../Tracker.Tests/RuntimeVisionReceiverDiagnosticsTddTests.cs) | カメラごとの最新分、正常な復号と不正な通信形式の破棄。未処理分なし・追跡無効は追加の確認条件とする |
| T-03 | AC-03 | [`RuntimeHostOperationLoopTests`](../../Tracker.Tests/RuntimeHostOperationLoopTests.cs)、[`TrackerCoordinatorFrameFlowTests`](../../Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs) | 確定済み追跡フレーム、送信と最新スナップショットが対応する |
| T-04 | AC-04 | 開発用 UDP 転送設計に従い製品側の受信と送信を観測する | 同じ入出力形式で受信・送信できる |
| T-05 | AC-05 | [`RuntimeHostDependencyBoundaryContractTests`](../../Tracker.Tests/RuntimeHostDependencyBoundaryContractTests.cs)、[`RuntimeHostDiagnosticsSampleBoundaryContractTests`](../../Tracker.Tests/RuntimeHostDiagnosticsSampleBoundaryContractTests.cs) | 依存関係と採取周期の分離を保つ |

実測結果と受け入れ状況は検証記録に分ける。
