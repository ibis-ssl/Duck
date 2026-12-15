# 診断時の接続先と設定

[症状から最初に見る記録を選ぶ](aspire-apphost-diagnostics.md)

## ビジョン入力だけの試験

`--Testing:VisionSimulationOnly=true` を [AppHost](../../../Testing/Duck.Testing.AppHost/Program.cs) に渡すと、Simulator、Duck の順で起動します。UDP はホストに公開しません。

[固定イメージ一覧](../../../Testing/Duck.Testing.AppHost/linux-image-lock.json)の `framework-simulator` に対する起動例です。イメージの起動処理にある `tini` は一度だけ使います。

```text
tini -- ./bin/simulator-cli -g 2020B --realism None --ibis-port 12346 --ibis-team-color yellow
```

## Docker への接続を確認する

AppHost は分岐前に Docker CLI を選びます。明示した `DockerExecutable` を優先し、未指定なら Windows の Docker Desktop CLI（存在する場合）、それ以外は `PATH` 上の `docker` を使います。CLI のディレクトリ指定は AppHost プロセスの `PATH` にだけ反映します。

| モード／条件 | Docker への照会 | 接続先の決め方・理由 |
| --- | --- | --- |
| `base` / `comparison` / `match` | 常に照会 | 標準 DCP 資源の所有識別に使う。 |
| `RuntimeHostOnly` / `VisionSimulationOnly` | `DesktopBridgeEnabled=true` の時だけ | ブリッジが Docker 所有情報を使う場合に限る。 |
| `GameControllerVisionOnly` | `DesktopBridgeEnabled=true` の時だけ | 明示した識別ブリッジの所有照合に使う。 |
| 上記の診断モードでブリッジ無効 | 照会しない | Docker CLI の選択は行うが、所有ブリッジがないため `context show` / `info` を呼ばない。 |
| 所有再構成 | `GameControllerVisionOnly` とブリッジが必須 | 組合せが不足・不正なら照会前に起動を拒否する。 |

接続先は明示した `DockerContext`、または選択済み CLI の `docker context show` で解決します。`docker --context <context> info --format '{{.ID}}'` から得た `Engine ID` は、`ExpectedEngineId` があれば完全一致を確認します。CLI の失敗、15秒超過、空または複数行の値、1024文字を超える出力、ID 不一致は資源作成前に停止します。これらは意図しない Docker 接続先を避けるための照合で、DCP 内部のアドレスを保証するものではありません。

実装根拠: [モード分岐と照会](../../../Testing/Duck.Testing.AppHost/Program.cs)、[接続先と `Engine ID` の解決](../../../Testing/Duck.Testing.AppHost/DockerIdentitySettingsResolver.cs)。

## 接続先を選ぶ理由

| 通信 | 接続先 | 確認点 |
| --- | --- | --- |
| コンテナ間 UDP | DCP ネットワーク内の資源名または実装で検証済みの端点 | 別コンテナの `127.0.0.1` は共有されない。再作成後は端点を取り直し、古い接続先を無効化する。[Crane の資源名解決と起動停止条件](aspire-apphost-transport-details.md#crane-起動時の宛先設定)を参照。 |
| Game Controller API | 通常 `ws://game-controller:8082/api/control` | 同じ DCP ネットワーク上のサービス名を使う。所有再構成時のみ、検証済み IPv4 から作った接続先を使う。 |
| Windows の画面 | Dashboard が示す `game-controller` / `debug-host` URL | 動的ポートを使用し、ホスト側は `127.0.0.1` に限定する。コンテナ内部ポートと Windows のポートを混同しない。 |
| 準備確認 API | 対象コンテナ内の役割別 TCP ポート | 診断値は `run-id`・資源 ID・完全コンテナ ID に結び付ける。通信の役割は[資源設計](aspire-apphost-resources.md#dcp-経路の対象資源)を参照。 |

## 所有再構成の診断

`OwnedReconfiguration` は明示設定かつ `GameControllerVisionOnly=true` と デスクトップブリッジ がそろう場合だけ動きます。状態は `Initial → Reconfiguring → Active` または `Suspended` です。

1. Docker `Engine ID`、Game Controller と RefereeDriver の DCP 資源、完全コンテナ ID、実行 ID／役割ラベルを照合します。不一致や完全 ID 欠落時は命令を出しません。
2. RefereeDriver を停止し、Game Controller を DCP で再作成します。新しい `Running` 通知と完全 ID を得てから、同じ `Engine ID` と所有ラベルを読み取り専用 `inspect` で確認します。
3. 同じ DCP ネットワーク上の一意な IPv4 を検証できた時だけ `ws://<IPv4>:8082/api/control` を有効にし、RefereeDriver を再作成します。

失敗・取消・期限切れ・遅れて到着した `Running` 通知では接続先を無効化し、名前や以前の IP を代わりに使いません。Docker から直接停止・削除はしません。命令成功は Game Controller API の応答や実通信の受入証拠ではありません。

## 設定例と記録の保存先

| 利用場面 | 設定・実例 | 記録の見方 |
| --- | --- | --- |
| RefereeDriver の審判 UDP と API を照合する | `RefereeDriver:Enabled=true`、`Testing:ContainerMode=true`、`RefereeDriver:GameControllerUri=ws://game-controller:8082/api/control`、`Testing:Diagnostics:RunId` と資源識別情報。`RefereeDriver:AutoDriveToActive=true` は制御を明示選択する場合だけ指定する。 | [ホストの構成検査](../../../Testing/Duck.Testing.RefereeDriver.Host/RefereeDriverApplication.cs) は API の `/api/control`、`ws` / `wss` とコンテナ内の自己・ループバック 宛先を検査する。審判受信と API 観測は別々の証拠。 |
| DebugHost の比較結果を調べる | `Testing:Mode=comparison` の `debug-host` は ビジョン `224.5.23.2:10020`、追跡結果 `224.5.23.2:11010` を受信し、自身の追跡・UDP送信を無効にする。 | 入力、各追跡器の出力、比較診断を順に見る。[比較デバッグ設計](tracker-comparison-debug-design.md) が表示と受入の詳細。 |
| 保存済み記録だけを再生する | `Testing:DebugHost:ReplayOnly=true` と既存の絶対パス `Testing:DebugHost:ReplayDirectoryPath` を指定する。 | 再生データは `/data/replay` へ読み取り専用で接続されます。再生専用モードは通常の AppHost モードと併用しません。[DebugHost UI・再生の詳細](../DebugHost/debug-host-cli-ui-detail-design.md)を参照。 |
| DebugHost の入力パケット記録を探す | 通常は `%LOCALAPPDATA%\Duck\Aspire\<run-id>\captures` を `/data/captures` に割り当てます。 | 同じ実行 ID の保存先を通常起動で再利用せず、`ReparsePoint` 属性のある保存先は拒否します。[保存先の生成・検査](../../../Testing/Duck.Testing.AppHost/DebugHostCaptureMountSettings.cs) を参照。 |
