# トラッカー比較デバッグ設計

## 目的

Aspire のシミュレーション試験環境で、同じ SSL-Vision 入力を Duck、TIGERs、ER-Force のトラッカーへ同時に与え、出力差を `Tracker.DebugHost` で確認できるようにする。

比較は単なる起動確認ではなく、どの入力時点に対する差か、どの表示元同士を比較したか、物体ごとの差がどこで発生したかを追跡できるデバッグ経路とする。

初期対象は次の三つのトラッカーとする。

- Duck `Tracker.RuntimeHost`。
- TIGERs Sumatra のフィールド全体の状態予測と追跡機能。
- ER-Force AutoRef に含まれる追跡情報の送信元。

未加工の検出情報は共通の比較入力として扱うが、シミュレータの真値とは扱わない。

## 既存機能の再利用

`Tracker.DebugHost` には、公式形式の `TrackerWrapperPacket` の外部受信、UUID を優先した表示元の識別、分割表示／重ね合わせ表示、CaptureOn 中の追跡パケットの状態記録の保存、診断再生時の対応付けが既にある。

したがって Aspire 側で別の比較画面を新設せず、`Tracker.DebugHost` を比較デバッグの表示・記録面として再利用する。

ライブ表示では同じ画面更新時点で各表示元の最新スナップショットを固定する。異なる UDP の受信経路のパケット時刻が厳密に一致することは要求しない。

保存後の比較では診断採取時点を共通の選択時点とし、各トラッカーを同じ選択時点へ独立に対応付ける。選択時点より後の追跡状態を比較対象へ使わない。

## Aspire 資源

本節は主設計の移行後の構成を示し、現行の起動管理プログラムの実装とは区別する。Windows は AppHost、DCP、ブラウザーを動かす。以下の比較資源と通常の simulator、Game Controller、Duck、Crane、必要な cm4-sim、RefereeDriver、および UDP 準備確認機能は、すべて同じ DCP 管理の Docker Desktop ブリッジに置く。利用者管理の Ubuntu 上の別 Docker Engine、ホスト上の UDP 受信、中継、ホストネットワークは使わない。

| 資源名 | 実行形態 | 役割 |
| --- | --- | --- |
| `duck` | DCP が管理する `Tracker.RuntimeHost` コンテナ | SSL-Vision `224.5.23.2:10020` を受信し、`sim` 設定で `224.5.23.2:11010` へ公式形式の追跡情報を送る。 |
| `tracker-tigers` | DCP が管理する Sumatra 追跡機能コンテナ | 同じ10020と Game Controller の11003を受信し、11010へ追跡情報を送る。TIGERs AI と内蔵 Game Controller は起動しない。 |
| `tracker-erforce` | DCP が管理する ER-Force AutoRef 追跡機能コンテナ | 同じ10020と11003を受信し、11010へ追跡情報を送る。 |
| `debug-host` | DCP が管理する `Tracker.DebugHost` コンテナ | 自身の追跡と UDP 送信を無効にする。10020と三者の11010を受信し、比較表示・記録・再生を行う。Windows ブラウザーは限定された TCP 接続先で画面を開く。 |

コンテナの完全 ID、イメージのハッシュ値、実行 ID、資源 ID、ネットワーク ID を結び付ける。サービス自身の受信・復号と送信元の新しさは当該資源内で確認し、マルチキャストだけを所有者の証明には使わない。DCP が唯一のコンテナ管理者であり、外部の起動管理プログラムは併用しない。

Game Controller は `224.5.23.1:11003` の唯一の送信者とする。TIGERs は `source=NETWORK`、`port=11003`、`gameController=false`、`publishRefereeMessages=false` の比較用設定を使う。ER-Force の `--gc-port 11003` も受信側の指定であり、審判情報を送信させない。Game Controller の視覚検出／追跡情報の入力、RefereeDriver の11003観測、既存の準備確認機能も同じブリッジ内に置く。

### RuntimeHost診断識別情報の制御経路

比較モードで診断識別情報を渡すのは AppHost です。全体図の [**① 受信：比較構成の接続**](../DebugHost/debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) にある RuntimeHost の起動側で行う識別情報の受渡しです。DebugHost の受信・表示とは別の処理です。コンテナはホスト側の HTTP ではなく、照合した完全な識別子で選びます。

| 段階 | 確認と処理 |
| --- | --- |
| 対象を選ぶ | `ResourceNotificationService.WatchAsync` の実通知と `TryGetCurrentState` の現在状態から、登録資源参照、不透明な `ResourceId`、役割名、完全な `container.id` を照合する。 |
| 実行先を確かめる | 明示的に有効にした場合だけ、Docker Desktop の接続設定と期待する `EngineID` を確認する。完全な識別子、`Running` 状態、当該 `RunId` / 役割のラベルを `inspect` で照合してから、同じ完全な識別子へ `exec` を行う。照合に失敗したら実行しない。 |
| 識別情報を渡す | 同じコンテナで `dotnet Tracker.RuntimeHost.dll --identity-control` を実行し、固定した Unix ソケットで常駐 RuntimeHost と `prepare`、`challenge`、`commit` を行う。`RunId`、`ResourceId`、役割名、完全な `ContainerId`、`Generation` と実行プロセスの `BootId` の対応を検査し、受理後に受信状態を初期化する。 |
| 起動時に資源識別子が決まらない場合 | `RunId` と期待する役割を先に固定する。`ResourceId` は未帰属のまま保持し、役割名の一致だけでは確定しない。AppHost が照合した対象への同じ Unix ソケット接続で初回の `commit` が成功したときに確定する。起動時に明示された場合は厳格に一致を確認する。 |

コンテナの起動・停止・削除は DCP だけが管理し、HTTP は利用者への診断表示に限る。通常構成と `RuntimeHostOnly` では Docker Desktop のブリッジを暗黙に有効化しない。照合範囲は Docker Desktop の接続設定内の当該実行資源に限り、DCP の接続先の直接比較や通知の全順序を保証しない。これは識別情報の受渡し契約であり、外部追跡器が正常に復号したこと、送信 UDP パケットのコンテナ起源、実 Docker Desktop 上での `exec` 成功を証明するものではない。

コンテナ配置と RuntimeHost の識別制御は[主設計](aspire-simulation-test-environment.md)に従う。DebugHost 固有の入力・表示経路を次に示す。

[Duck 全体から DebugHost への案内](../DebugHost/debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ)を参照する。

### 受信の全体構成

全体図の [**① 受信：比較構成の接続**](../DebugHost/debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、①-1 受信の全体構成です。視覚・外部追跡の受信と、有効な場合の自前追跡状態の保持を示します。

入口：Simulator の視覚送信と三追跡器の追跡送信 → DebugHost が別々に受信 → 最新の視覚状態・外部追跡状態と、有効な場合の自前追跡状態。

![①-1 受信の全体構成](../DebugHost/debughost-overview.dio.svg)

視覚・外部追跡は別の UDP 経路で受ける。自前追跡が有効な場合のみ確定結果を `TrackedSnapshotStore` に保持する。比較構成では自前追跡を無効とし、RuntimeHost の Duck の結果は `ExternalTrackerSnapshotStore` に保持する。処理名と関数の対応は[①-1 受信の全体構成](../DebugHost/debug-host-cli-ui-detail-design.md#受信の全体構成)を参照する。これら三つの保存先からの取得は[ライブ表示と比較](#ライブ表示と比較)に示す。

### CaptureOn の記録

全体図の [**③ CaptureOn 3系統・起動単位 MCAP**](../DebugHost/debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) の詳細です。視覚の生パケット、追跡更新、独立した診断標本の記録を示します。

入口：視覚受信・追跡更新・独立した診断採取 → それぞれ有効時だけ保存 → 本体・記録情報・追跡記録・診断標本。

記録の3経路の図と関数対応は[③-1 視覚パケットの記録](../DebugHost/debug-host-cli-ui-detail-design.md#視覚パケットの記録)、[③-2 追跡器更新の記録](../DebugHost/debug-host-cli-ui-detail-design.md#追跡器更新の記録)、[③-3 独立した診断標本の記録](../DebugHost/debug-host-cli-ui-detail-design.md#独立した診断標本の記録)を参照する。

### 起動単位の MCAP 記録

全体図の [**③ CaptureOn 3系統・起動単位 MCAP**](../DebugHost/debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、③-4 起動単位の MCAP 記録の詳細です。各ホストの診断ログを CaptureOn とは独立して記録します。

入口：各ホストの `ILogger` → 起動単位で診断情報を記録 → 正常停止かつ記録確定成功で完成 MCAP、障害時は完成名で公開しない。

![③-4 起動単位の MCAP 記録](../DebugHost/debughost-mcap-overview.dio.svg)

起動単位の MCAP の記録だけを示す。CaptureOn の開始・停止とは独立する。処理名と関数の対応は[③-4 起動単位の MCAP 記録](../DebugHost/debug-host-cli-ui-detail-design.md#起動単位の-mcap-記録)を参照する。

### ライブ表示と比較

全体図の [**② DebugHost：表示と準備判定**](../DebugHost/debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、②-1 ライブ表示と比較の詳細です。①の保存状態を画面更新のたびに読み、描画と比較可能な場合の数値差へ渡します。

入口：`Home` の画面更新周期 → 保存状態を取得して選択表示元を比較 → 描画と比較可能な場合の数値差。

![②-1 ライブ表示と比較](debughost-comparison-overview.dio.svg)

処理名と関数の対応は[②-1 ライブ表示と比較](../DebugHost/debug-host-cli-ui-detail-design.md#ライブ表示と比較)を参照する。

三つの保存先から同じ画面更新でそれぞれ取得する。[画面更新の詳細](../DebugHost/raw-vision-viewer-plan.md#画面更新の詳細)を参照する。二つの表示元は描画できるが、数値差は追跡結果同士で両方に追跡情報がある場合だけ算出する。HTTP の準備判定は別の情報取得時点を持つ。

## RefereeDriver の共通契約

比較時も[主設計の実行・内部診断](aspire-simulation-test-environment.md#refereedriver-の実行と内部診断)を使う。`Testing/Duck.Testing.RefereeDriver.Host` にHTTP依存を分離し、既存の受信・制御ライブラリと利用側の実行条件を維持する。`Program` は標準の依存登録と起動へ委譲し、単一の受信処理を観測と明示制御で共有する。比較追跡器やGame Controllerの代わりに11003を送信しない。

構成は起動時に読み取る。`RefereeDriver:Enabled=true` と `Testing:ContainerMode=true` で内部HTTP39110を待ち受け、`RefereeDriver:GameControllerUri=ws://game-controller:8082/api/control` を観測と明示制御へ渡す。`RefereeDriver:InterfaceAddress` は任意のコンテナ内IPv4で、`Testing:Diagnostics:RunId`、`Testing:Diagnostics:ResourceId`、`Testing:Diagnostics:ContainerId`、`Testing:Diagnostics:Generation` を明示する。完全IDの構造検査をDCP所有証明とはみなさない。

自動制御は `RefereeDriver:AutoDriveToActive=true` を追加で明示した場合だけ選ぶ。既定の観測専用は書込みを行わず、Windowsブラウザーの手動操作を保持する。自動改名設定を追加せず、既存の制御JSONと明示的なチーム名設定を維持する。無効時はUDP受信・Game Controller接続・制御・診断経路の登録を行わず、診断は404となる。HTTPサーバー自体を起動しない契約ではない。

`GET /health/referee` は `isReady`、現在の `reason`、自身の `diagnostic`、有効なAPI観測の `api` を返す。正常な復号と進捗、完全ID、同じ受信世代・送信元・件数に対応する証跡、UDPの5秒以内とAPI取得開始から3秒以内の新しさ、状態一致が揃う場合だけ200とする。欠落・未知の経過時間・古入力・不一致は503で、再取得により新しさを延命しない。協定世界時の受信日時は時差を含む形式で表示し、単調時刻を異なるプロセス間で比較しない。APIの指令番号を仮定せず、異なる通信規約の原子的な同期とはしない。

応答の全項目と設定の型・既定値は主設計に従う。失敗後の理由は `NoObservation` となり得て、最後の失敗履歴を保持する契約ではない。内部39110の待受、コンテナ用でない127.0.0.1待受、将来のWindows動的127.0.0.1公開を分ける。

標準のUDP生成処理と要求ごとの `ClientWebSocket` 生成を本番経路へ登録する。CIの組成試験は通信口と時計を置換して実復号・依存登録・常駐処理・HTTP・停止・制御順を確認し、実ソケット設定は別の動的ポート試験で確認する。薄い入口の単独起動、すべての標準通信口を使う実行、実Game Controllerと名前の再解決、Docker Desktop／Windows／DCP所有の受入は未検証である。資源配線や配布物、名前空間共有候補の採用・適用を完了扱いにしない。

## TIGERs の追跡機能

TIGERs は `tigersmannheim/sumatra` イメージを使用する。Sumatra の `simulation_protocol` 構成は 未加工の SSL-Vision `224.5.23.2:10020` を受信し、追跡情報 を `224.5.23.2:11010` へ送信する。

比較専用起動では AI を有効化しない。Crane の既存対戦構成にある `--aiBlue` は付けず、フィールド全体の状態予測と追跡機能 の出力だけを比較対象にする。

代表起動引数は次の形とする。

```text
--headless
--visionAddress 224.5.23.2:10020
--refereeAddress 224.5.23.1:11003
--moduli simulation_protocol_comparison
```

Sumatra のイメージは参照先が変わる版名をそのまま再現試験の識別子にしない。利用できる固定の版名がある場合はそれを使い、ない場合は Docker イメージのハッシュ値を AppHost の設定と試験証跡へ保存する。

## ER-Force の追跡機能

ER-Force は Crane の開発用 Docker Compose で利用実績がある `roboticserlangen/autoref:2025.1.0` を初期イメージとする。

代表起動引数は次とする。

```text
--vision-port 10020
--tracker-port 11010
--gc-port 11003
```

新しい ER-Force AutoRef のイメージへ更新する場合は固定の版名または `commit-<hash>` を固定し、比較結果と イメージの版 を同じ証跡に残す。

## DebugHost の起動設定

`debug-host` はブリッジ内の `Tracker.DebugHost` コンテナとして起動する。比較専用の監視役とし、自身の追跡と UDP 送信は動かさない。受信開始後に同じ有限窓の Duck / TIGERs / ER-Force の追跡情報を調べ、三つの比較対象の役割が互いに別の送信元識別子へ一意に対応した場合だけ `Ready` とする。コンテナ開始だけでは準備完了としない。`Testing:IdentityControl:DesktopBridgeEnabled=true` を明示した構成では、DebugHost は共通の `prepare` / `challenge` / `commit` による識別情報受渡し契約を通じて、当該実行・資源・役割・完全コンテナIDに帰属する診断入力を受け取る。`Ready` は三つの異なる追跡役割の診断入力が現在の識別世代で新たに復号された証跡を要求する。視覚検出の鮮度はこの比較準備判定とは別に、#102 の全体受入で確認する。

simulator の起動を Duck／DebugHost の受信待ちに依存させない。比較追跡器は simulator と Game Controller の準備を待つ。DebugHost の起動前に三者の受信完了を要求せず、起動後の比較の準備確認で判定する。各受信証跡と外部サービスの準備確認はブリッジ内で採取し、主設計に定めた限定 HTTP 接続先で DCP／AppHostへ伝える。旧ホスト側の `TrackerPacketReadinessMonitor` 等をそのまま残さない。

AppHost から最低限、次を上書きする。

- `VisionReceiver:MulticastAddress=224.5.23.2`。
- `VisionReceiver:Port=10020`。
- `Tracker:Enabled=false`。
- `Tracker:PublishUdp=false`。
- `Tracker:Receive:Enabled=true`。
- `Tracker:Receive:MulticastAddress=224.5.23.2`。
- `Tracker:Receive:Port=11010`。
- `Tracker:Uuid=debug-host-observer`。
- `Tracker:SourceName=debug-host-observer`。

`debug-host-observer` を DebugHost 自身の識別子とすることで、Duck の `uuid=ibis` を DebugHost 自身と誤って同一視しない。TIGERs / ER-Force はパケットの UUID を優先し、UUID が無い場合だけ送信元名と送信元の通信先を補助識別に使う。

`Tracker.DebugHost` の既存契約を維持し、外部トラッカーの送信元識別子は UUID を優先する。同じ UUID が複数の送信元の通信先から届いても一つの送信元として集約し、候補のうち `ReceivedAt` が最新の状態を代表にする。通信先ごとの物体を寄せ集めて一つの状態を合成しない。UUID が空または不明な場合だけ送信元名と送信元の通信先を代用して送信元を分ける。

比較モードでは、既存の `SourceRole` (`own` / `external` / `unknown`) と、比較対象を表す比較対象の役割 (`Duck` / `TIGERs` / `ER-Force`) を別概念として扱う。既存の `SourceRole` は変更せず、比較対象の役割の解決にはパケットの送信元名を使う。

| 比較対象の役割 | Aspire 資源 | 必須送信元名 |
| --- | --- | --- |
| `Duck` | `duck` | `ibis` |
| `TIGERs` | `tracker-tigers` | `TIGERs` |
| `ER-Force` | `tracker-erforce` | `ER-FORCE` |

送信元名は `StringComparison.Ordinal` で完全一致させる。UUID は送信元識別子の判定には使うが、比較対象の役割の判定には使わない。固定したイメージまたは Duck の `sim` 設定プロファイルを更新して送信元名が変わる場合は、この対応表と対象を絞った試験を同じ変更で更新し、未定義の名称を推測して役割へ割り当てない。

比較対象の役割の解決処理は、代表状態へ集約する前の受信時の送信元情報を入力にする。各パケットを上表の比較対象の役割候補へ割り当てた後、既存の UUID 優先規則で比較用の送信元識別子を求める。UUID がある場合は UUID が識別子を決め、UUID が無い場合だけ送信元名と送信元の通信先を代用する。

比較モードの `Ready` は通信先数ではなく、Duck / TIGERs / ER-Force の三つの比較対象の役割が互いに別の比較用の送信元識別子へ一意に解決できたかで判定する。各役割はちょうど一つの識別子に対応し、一つの識別子を複数の役割へ割り当てず、一つの役割に複数の識別子が同時に対応しないことを必須とする。同じ UUID に複数の役割の送信元名が現れた場合は通信先ごとに分裂させず、役割解決不足として `Ready` にしない。同じ役割と UUID が複数の通信先から届く場合だけは一つの識別子として扱い、`ReceivedAt` が最新の状態を代表にする。

ライブ表示の比較対象の選択欄は `Duck` / `TIGERs` / `ER-Force` を固定の選択肢とし、各役割から一意な比較用の送信元識別子を参照する。CaptureOn の保存では既存の送信元の通信先を含む識別キーを維持し、通常の診断再生にある `External` / `Unknown` / 表示元名で集約した選択肢も変更しない。比較モードの再生だけが、保存済みの送信元名 / UUID / 送信元の通信先に同じ比較対象の役割の解決処理と UUID 優先識別子規則を再適用して三つの役割を解決する。したがってライブ表示と再生の役割判定は同じ契約を使いながら、既存 DebugHost の汎用表示元名による再生契約は維持する。

<a id="debughost-の準備判定"></a>
## 比較の準備判定

全体図の [**② DebugHost：表示と準備判定**](../DebugHost/debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、②-2 比較の準備判定の詳細です。①で保持した外部追跡状態を比較要求の入口で読み、準備判定の候補と差分を求めます。

入口：HTTP の比較準備要求 → 外部追跡状態の役割と鮮度を評価 → 準備判定の候補と差分。

![②-2 比較の準備判定](debughost-comparison-readiness.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| `GET /health/comparison` | [`GetComparisonHealthResult`](https://github.com/ibis-ssl/Duck/blob/642ac87dd2f817addc9d52457f8ebf66f07a0764/Tracker/Tracker.DebugHost/Tracking/DebugHostHealthEndpoints.cs#L33) | 比較モードを判定し、無効なら早期応答する。 |
| 比較無効 | —（状態・概念） | 200 と無効状態を返す。 |
| 比較有効 | —（状態・概念） | 外部追跡状態を取得する条件。 |
| 比較用の状態を評価 | [`ExternalTrackerSnapshotStore.GetSnapshot`](https://github.com/ibis-ssl/Duck/blob/642ac87dd2f817addc9d52457f8ebf66f07a0764/Tracker/Tracker.DebugHost/Tracking/ExternalTrackerSnapshotStore.cs#L31)、[`TrackerDifferenceSnapshotEvaluator.Evaluate`](https://github.com/ibis-ssl/Duck/blob/642ac87dd2f817addc9d52457f8ebf66f07a0764/Tracker/Tracker.DebugHost/Tracking/TrackerDifferenceSnapshotEvaluator.cs#L12) | 外部追跡状態を取得して比較処理へ渡す。 |
| 現在以前・5 秒以内 | [`TrackerComparisonReadiness.Evaluate`](https://github.com/ibis-ssl/Duck/blob/642ac87dd2f817addc9d52457f8ebf66f07a0764/Tracker/Tracker.DebugHost/Tracking/TrackerComparisonReadiness.cs#L9)、[`TrackerComparisonSourceResolver.Resolve`](https://github.com/ibis-ssl/Duck/blob/642ac87dd2f817addc9d52457f8ebf66f07a0764/Tracker/Tracker.DebugHost/Tracking/TrackerComparisonSourceResolver.cs#L6) | 現在以前の5秒以内の受信を抽出し、役割と識別子の一意性を判定する。 |
| 欠落または競合 | —（状態・概念） | 503、組は空。 |
| 3役割が一意 | —（状態・概念） | 全3組を計算する条件。 |
| 全3組の差分と欠落判定 | [`CalculatePair`](https://github.com/ibis-ssl/Duck/blob/642ac87dd2f817addc9d52457f8ebf66f07a0764/Tracker/Tracker.DebugHost/Tracking/TrackerDifferenceSnapshotEvaluator.cs#L49) | 各組の追跡結果の有無と物体差を判定する。役割の準備判定は行わない。 |
| ②-3 コンテナの受信診断 | —（状態・概念） | 3役割が一意の場合は[②-3 コンテナの受信診断](#コンテナの受信診断)へ進む。 |

### コンテナの受信診断

全体図の [**② DebugHost：表示と準備判定**](../DebugHost/debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、②-3 コンテナの受信診断の詳細です。[②-2 比較の準備判定](#比較の準備判定)で外部追跡の3役割が一意に決まった後の確認です。

入口：比較準備要求で3役割が一意 → 受信診断を照合 → HTTP の準備判定と差分。

![②-3 コンテナの受信診断](debughost-comparison-health.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| ②-2 比較の準備判定から：3役割が一意・`Pairs` を計算済み | —（状態・概念） | 組の計算が終わった入力状態。 |
| 各受信診断を照合 | [`GetComparisonHealthResult`](https://github.com/ibis-ssl/Duck/blob/642ac87dd2f817addc9d52457f8ebf66f07a0764/Tracker/Tracker.DebugHost/Tracking/DebugHostHealthEndpoints.cs#L33)、[`GetSnapshots`](https://github.com/ibis-ssl/Duck/blob/642ac87dd2f817addc9d52457f8ebf66f07a0764/Testing/Duck.Testing.Diagnostics/ServiceReceiveDiagnostics.cs#L170) | コンテナ時は送信元ごとの受信診断も照合する。 |
| 非コンテナまたは | —（状態・概念） | 受信診断が準備済みなら HTTP 200。 |
| コンテナで診断不足 | —（状態・概念） | HTTP 503、不足・競合の一覧は空。 |
| いずれも `Pairs` を返す | —（状態・概念） | 計算した組を応答に含める。 |

[比較準備判定処理](../../Tracker.DebugHost/Tracking/TrackerComparisonReadiness.cs) は現在時刻以前かつ 5 秒以内の受信を抽出する。[比較状態の HTTP 応答処理](../../Tracker.DebugHost/Tracking/DebugHostHealthEndpoints.cs) は `Testing:Mode=comparison` の場合に比較を判定する。コンテナでは各送信元の受信診断の準備状態も要求する。

| 入力例 | 判定 | HTTP 応答 |
| --- | --- | --- |
| 比較モード以外 | 外部追跡状態の取得前に応答 | 200 / `mode=disabled, ready=true` |
| `ibis=A`、`TIGERs=B`、`ER-FORCE=C`、受信が現在からちょうど5秒前 | 三者が一意。コンテナでは診断も準備済みと仮定 | 200、`IsReady=true`、`Pairs` 3組 |
| `ibis=A` が二つの通信先。他の2役割も5秒以内で一意 | 一つの識別子、最新受信を比較に使用 | 非コンテナまたは受信診断が準備済みなら200。コンテナで受信診断が不足なら503。いずれも `Pairs` 3組 |
| `ibis=A`、`TIGERs=A` | 識別子の競合 | 503、`ConflictingRoles` に両役割、`Pairs=[]` |
| `ibis=A` と `ibis=B` が同時に新しい | 一つの役割に複数の識別子 | 503、`ConflictingRoles` に Duck、`Pairs=[]` |
| `ER-FORCE` の受信が5秒を超過、または現在より未来 | 役割不足 | 503、`MissingRoles` に当該役割、`Pairs=[]` |
| 三者が一意、コンテナで受信診断が不足 | 役割判定は成功、診断は不足 | 503、`IsReady=false, MissingRoles=[], ConflictingRoles=[]`、`Pairs` 3組 |

[差分の算出処理](../../Tracker.DebugHost/Tracking/TrackerDifferenceSnapshotEvaluator.cs) は役割判定が成立したときだけ全3組を計算し、追跡フレームが欠けた組は欠落状態で返す。受信診断による HTTP の準備可否と各組の比較可否は別である。

ボールの距離上限は `TrackerComparison:BallDistanceGateMeters`（既定 0.5 m）とする。比較の物体対応と画面の時刻基準は本書を正本とする。

## 比較の時刻基準

### ライブ表示での比較

ライブ表示での比較は同じ画面更新時点で Duck / TIGERs / ER-Force の最新状態を固定する。

各送信元について追跡フレームの時刻、UDP 受信時刻、表示更新時点の採取時刻を表示し、送信元間の時刻差と状態の経過時間を併記する。

時刻差が大きい場合は物体差を隠さず表示するが、「同時刻に近い比較ではない」ことを状態として明示する。閾値は設定値とし、初期実装では値を製品の実装へ固定しない。

### CaptureOn / 再生

CaptureOn では既存の追跡パケットの状態記録の補助ファイルに Duck / TIGERs / ER-Force の未加工の `TrackerWrapperPacket` と送信元情報をすべて保存する。

再生では診断採取時点を共通基準にする。各送信元は保存済み対応付けを優先し、対応が無い場合は同じ送信元の選択時点以前の最新状態を使う。

三つの送信元を比較する場合でも時系列の選択位置は一つとし、送信元ごとに別の時点へ移動させない。

## 数値差分

既存の分割表示／重ね合わせ表示に加え、比較用の数値差分を表示する。

比較は一つの基準送信元と一つ以上の比較送信元で行う。既定の基準送信元は Duck とし、次を標準の組合せとする。

- Duck ↔ TIGERs。
- Duck ↔ ER-Force。
- TIGERs ↔ ER-Force は必要に応じて選択可能にする。

### ロボット

ロボットは `(team color, robot id)` を同一物体のキーとして対応付ける。

両送信元に存在するロボットについて、公式形式の追跡パケットに値が存在する項目だけを比較する。

- 位置 X/Y と二次元位置差。
- 速度 X/Y と二次元速度差。
- 向きと最短角度差。
- 角速度の差。

片方だけに存在するロボットは数値 0 として比較せず、`Missing in <source>` として別の差分種別にする。

`TrackerDifferenceCalculatorTests.Calculate_RobotsMatchesByTeamAndIdAndReportsMissingWithoutZeroDelta` の実際の試験入力と期待値を示す。

| 色と識別番号 | 基準側 X/Y | 比較側 X/Y | 状態と位置差 |
| --- | --- | --- | --- |
| 青 3 | 1 / 2 | 4 / 6 | `Matched`、(3, 4) |
| 黄 3 | 10 / 20 | なし | `MissingInComparison`、位置差・速度差は `null` |
| 黄 4 | なし | 100 / 200 | `MissingInReference`、位置差は `null` |

### ボール

トラッカーごとのボール追跡識別子は同一性を保証しないため、異なるトラッカー間の対応付けキーには使わない。

単一ボール同士も含め、X/Y 平面の位置距離に基づく一対一対応を行う。各送信元の `TrackedFrame.balls` に現れる順序を送信元内の順序番号として保持し、追跡識別子は対応付けに使わない。有限な X/Y 座標を持つ二つのボールについて、ユーザー設定の距離上限以下の組だけを候補とする。距離が上限と等しい組は候補に含め、上限を越える組は候補に含めない。

対応付けの結果は、まず候補の組の中で対応する組数を最大化し、次に全組の X/Y 距離合計を最小化する。同じ組数かつ同じ距離合計になる解が複数ある場合は、`(reference source-local index, comparison source-local index)` の組を基準側の順序番号、比較側の順序番号の順に並べた列を辞書順比較し、最小の列を採用する。特定の対応付けの方式は要求しないが、この優先順位と同順位の決定規則から得られる結果は実装によらず同一でなければならない。候補へ使えない位置のボールと、採用した組に含まれないボールは対応なしとする。

対応したボールについて、存在する項目だけを比較する。

- X/Y/Z 位置と位置差。
- X/Y/Z 速度と速度差。

[差分計算](../../Tracker.DebugHost/Tracking/TrackerDifferenceCalculator.cs) の入力例を示す。下表は Y=0、位置と上限の単位は m、順序番号は0始まりとする。

| 基準側の X | 比較側の X | 上限 | 結果 |
| --- | --- | --- | --- |
| 0 | 0.5 | 0.5 | (0,0) が対応 |
| 0 | 1 | 0.5 | 両側とも対応なし |
| `NaN` | 0 | 0.5 | 有限座標ではないため対応なし |
| 0, 5 | 0, -5 | 5 | 組数を優先し (0,1)、(1,0) |
| 0, 2 | 1, 1 | 2 | 同順位から (0,0)、(1,1) |
| 0, 4 | 3 | 10 | (1,0) が対応、基準側の順序番号0は対応なし |

## 差分 UI

`Home.razor` の `Tracker Difference` は選択した二つの追跡状態の数値差分を表示する。未加工入力を選んだ場合や追跡状態が欠落した場合は数値差分を得られないことを示す。診断画面の `Tracker Comparison` は選択した採取時点と保存済みの対応を使う比較再生であり、ライブ表示と同じ数値差分表を提供する契約ではない。詳細は[診断閲覧設計](../DebugHost/debug-host-cli-ui-detail-design.md)を参照する。

最低限、次を確認できるようにする。

- 基準送信元と比較送信元。
- 各送信元の UUID / 表示元名 / 追跡フレームの番号。
- 各送信元の追跡時刻 / 受信時刻 / 経過時間。
- 送信元間の時刻差。
- ボールの対応あり / 対応なし状態と位置・速度差。
- ロボットごとの対応あり / 欠落状態と位置・速度・角度差。
- 送信元ごとのボールとロボットの件数。

フィールド上の重ね合わせ表示と数値表は同じ固定済み状態の組から生成し、描画と数値で別の時点を参照しない。

## デバッグ操作

比較モードでは次の手順で確認する。デバッグ接続、記録先、取り出しと再生の共通契約は[主設計](aspire-simulation-test-environment.md#debughost-のデバッグと記録)に従う。

1. Windows AppHost から、同じ Docker Desktop ブリッジの simulator、Game Controller、Crane、必要な cm4-sim、Duck、TIGERs、ER-Force、DebugHost、RefereeDriver、準備確認機能を選択して起動する。
2. Dashboard の `debug-host` の 127.0.0.1 URL を Windows ブラウザーで開く。三つの比較対象の役割の別識別子と受信時刻を確認する。Game Controller は別の 127.0.0.1 URL から操作する。
3. 分割表示／重ね合わせ表示と `Tracker Difference` で、固定した同じ二つの追跡状態の物体差と時刻差を見る。
4. 実行を一時停止する場合は、DCP の当該所有コンテナ完全 ID とプロセスIDを確認し、Windows のデバッグ環境から `docker.exe --context desktop-linux exec -i <完全ID> /vsdbg/vsdbg --interpreter=vscode` の標準入出力で接続する。同じ版のソースコードとデバッグ情報ファイルを対応付け、デバッグ TCP ポートは公開しない。停止中の古いパケットを受入計測へ含めない。
5. CaptureOn／CaptureOff で記録を確定し、`%LOCALAPPDATA%\\Duck\\Aspire\\<run-id>\\captures` に未加工の検出情報、診断、三者の追跡情報と時刻・送信元の関連ファイルが残ったことを確認する。コンテナの `/data/captures` とこの保存先を割り当てる。
6. `/diagnostics` では同じ診断採取時点に三者を合わせる。取り出す場合は Windows の記録保存先全体を複製する。後日の再生専用起動は保存先を `/data/replay` へ読み取り専用で割り当てる。通常停止や再作成で元記録を削除しない。

Windows の接続、配布物、保存先の権限、再生時の読み取り専用動作はそれぞれ独立した受け入れ条件とする。

再生専用の起動は主設計の `Testing:DebugHost:ReplayOnly=true` と `Testing:DebugHost:ReplayDirectoryPath` を明示し、`DebugHost` だけを起動する。`/data/replay` はホスト上の既存保存先を読み取り専用で割り当て、`CaptureOn` と実行制御による記録開始、UDP送受信・追跡データ送信を無効にする。保存元は変更・削除しない。
通常用 `DebugHost` の基底、固定参照、発行出力の入力元は[Linux配布設計](aspire-simulation-test-environment.md#linux-向け通常コンテナの配布定義-i81-04b2)のI81-04B2に従う。`/vsdbg/vsdbg` などの追加デバッグ資材とWindowsからの接続はI81-04B3および実機受入で別に確認し、通常用コンテナイメージの定義を成功根拠にしない。

## 起動失敗と部分起動

TIGERs または ER-Force トラッカーの一方が起動できなくても Duck と Simulator の通常試験まで巻き込んで停止させない。

ただし比較モードの状態は、要求した追跡情報の送信元が受信できていない場合、または Duck / TIGERs / ER-Force の三つの比較対象の役割を別々の比較用送信元識別子へ解決できない場合に `Ready` としない。同一 UUID の複数の通信先は一つの送信元として扱い、通信先数だけで `Ready` を落とさない。Aspire の資源状態と DebugHost の送信元一覧の両方で欠落または役割解決不足を確認できるようにする。送信元が一時的に消失したときは DebugHost 比較の準備判定も準備不足とし、資源の状態と表示状態を一致させる。

## OS 別ネットワーク動作確認

主設計の `ASPIRE-NET-001`〜`ASPIRE-NET-009`、`ASPIRE-HOST-001`、`ASPIRE-DEBUG-001`、`ASPIRE-CAPTURE-001` を適用する。今回の移行受入は Windows AppHost と利用者の Docker Desktop を対象とする。Linux／macOSへの対応も、同じ配置契約で個別に実測する。

- 同じブリッジの Duck、DebugHost、TIGERs、ER-Force が、simulator の `224.5.23.2:10020` を同じ有限窓で受信する。Duck 自身は安定起動後5秒以内に新しい検出データ10件以上を復号する。
- 三者の `224.5.23.2:11010` を DebugHost が同時に受信し、三つの比較対象の役割を別々の識別子として保持する。Game Controller等の必要受信側にも届く。
- Game Controller が唯一生成する `224.5.23.1:11003` を両比較追跡器と必要な観測機能が受信し、Windows画面操作、API状態、内部審判情報で同じ試合遷移を確認する。
- 同じマルチキャストの宛先／ポートの受信者を開始・停止しても、他の受信件数が止まらない。コンテナ内の `InterfaceAddress` 未指定と明示IPv4の双方を確認する。
- 個別再作成後に新しい完全IDと接続先を取得し、応答先の更新、マルチキャストの宛先への再参加、三者の新しさに基づく準備復帰を確認する。
- RefereeDriverの既定観測は書込み0を維持し、Windows画面の手動操作と明示自動制御を分ける。自身の `GET /health/referee` で完全ID、受信世代、件数、協定世界時の受信日時、単調経過時間、API照合を確認し、無効404／準備不足503／一致200を区別する。
- WindowsブラウザーからGame ControllerとDebugHostへ到達し、127.0.0.1以外の待受がないことを準備確認口も含めて確認する。記録の取り出し・再生とデバッグ接続も別条件として記録する。

ブリッジ内の独立観測器の件数だけ、Windowsホストだけの観測、別Docker Engineや別OSでの成功は対象サービス自身とWindows Docker Desktopの受入に代用しない。通信が成立しない場合は `Ready` とせず、UDP公開、中継、ホストネットワークへ自動変更しない。

## テスト方針

実装は TDD で行う。

AppHost の構成試験で次を先に固定する。

- `tracker-tigers`、`tracker-erforce`、`debug-host` が比較モードに存在する。
- Duck、両外部追跡器、DebugHost、RefereeDriver、準備確認機能が DCP の同じコンテナネットワークに所属する。所有ID照合とサービス自身の準備確認を分ける。
- 両トラッカーが基底構成の準備完了な `simulator` / `game-controller` に準備完了を `WaitFor` で待ち、11003 の送信者を追加しない。
- `tracker-tigers` が `gameController=false`、`publishRefereeMessages=false` の外部 Game Controller 用設定を使う。
- 全UDP参加者が同じブリッジを使い、ホストネットワーク、UDPホスト公開、旧Docker起動管理プログラムを使わない。
- TIGERs が未加工の検出情報を 10020 で受信し、追跡情報を 11010 へ送信する設定である。
- ER-Force が `--vision-port 10020 --tracker-port 11010` で起動する。
- DebugHost のトラッカー受信処理が 11010 で有効になる。
- DebugHost 自身のトラッカーが無効である。
- `debug-host` はコンテナ資源で、受信開始後に三者の準備を判定する。simulatorと受信側の起動に循環依存を作らない。
- Game ControllerとDebugHostのUI、HTTP準備確認は、主設計の内部ポートから127.0.0.1の動的TCPへ対応付け、再作成後に更新する。
- RefereeDriverの明示設定、既定観測の書込み0、内部接続先の自己宛先拒否、同じ受信処理を使う明示制御、停止と所有資源回収、診断本文と200／503／無効404を標準組成試験で固定する。
- RefereeDriverのUDP観測と旧準備確認の受信をWindowsに残さない。記録のWindows保存先、デバッグ接続の対象IDを実行IDと結び付ける。
- 通常の比較起動では実行ID別の新規Windows保存先だけを作成して `/data/captures` を読み書き可能で割り当てる。再生専用の明示選択では `DebugHost` だけを起動し、既存保存先を `/data/replay` に読み取り専用で割り当て、`CaptureOn` をUIと実行制御から拒否し、視覚入力と追跡データのUDP受信・送信を登録しない。保存先の指定に問題がある場合は割当て前に失敗し、既存保存元は作成・変更・削除しない。
- DebugHost 比較の準備判定が三送信元識別子の個別解決と同じ確認窓の新しいパケットを要求する。追跡資源の準備完了と DebugHost 送信元の準備判定を別々に構成試験と対象を絞った試験で固定する。

DebugHost の対象を絞った試験では次を固定する。

- 送信元名 `ibis` / `TIGERs` / `ER-FORCE` がそれぞれ比較対象の役割 `Duck` / `TIGERs` / `ER-Force` にだけ解決され、既存 `SourceRole` は三者とも `external` のままでも比較対象の役割を識別できる。
- UUID が異なる Duck / TIGERs / ER-Force を別々の比較用送信元識別子として保持する。
- 同一比較対象の役割と UUID が複数の通信先から届く場合は既存契約どおり一つの識別子に集約し、`ReceivedAt` が最新の状態だけを代表にする。
- 同一 UUID に複数比較対象の役割の送信元名が対応する場合は通信先ごとに別送信元とせず、役割解決不足として比較モードを `Ready` にしない。
- 同一比較対象の役割に異なる UUID が同時に対応する場合も役割解決不足として `Ready` にしない。
- UUID が空または不明な場合は送信元名と送信元の通信先の代用識別子で分離し、異なる通信先のパケットを一つの状態へ混ぜない。
- 同じ保存済み送信元情報をライブ表示と再生の解決処理へ与えると同じ比較対象の役割と比較用の送信元識別子に解決され、通常の診断再生の表示元名による集約は変更されない。
- ロボットはチームの色と識別番号で対応付ける。
- ボール追跡識別子をトラッカー間対応付けに使わない。
- 2 対 1 と 1 対 2 のボール試験入力で、組数最大化後に距離合計最小化で対応相手を決め、残りを対応なしにする。
- 2 対 2 で局所的な最近傍選択では組数が減る試験入力を使い、組数最大化を距離最小化より優先する。
- 2 対 2 で組数と距離合計が同じになる試験入力を使い、送信元内の順序番号の辞書順同順位の決定規則で結果が固定される。
- ボール距離が距離上限と等しい試験入力は対応あり、距離上限を越える試験入力は対応なしとする。
- 欠落 / 対応なし物体を差分 0として扱わない。
- ライブ表示の重ね合わせ表示と数値差分が同じ状態の組を使う。
- 再生の三送信元が同じ選択中の診断採取時点を基準にし、選択時点より後の状態を使わない。

準備判定・差分の受け入れ条件と試験を次に対応付ける。実行結果ではなく、試験内容と計画を示す。

| 条件 | 既存試験・計画 | 期待結果 |
| --- | --- | --- |
| CB-01：役割と識別子 | `TrackerComparisonReadinessTests` | 欠落・古い時刻・競合は準備不足 |
| CB-02：診断と比較可否を分離 | `HostDiagnosticsCompositionTests`、`TrackerDifferenceSnapshotEvaluatorTests` | コンテナで診断不足は503。役割不足では組を計算しない |
| CB-03：複数球の対応 | `TrackerDifferenceCalculatorTests` | 上限・有限座標、組数、距離合計、同順位、欠落を判定 |
| CB-03：単一球の境界 | 試験計画：上表の単一球3例を与える | 上限と有限座標で対応可否を判定 |
| CB-04：固定済みの2表示元 | `VisionLiveComparisonViewStateTests` | 描画と数値差分を同じ状態から算出 |
| CB-05：保存時点との対応 | `RuntimeHostDiagnosticsSampleBoundaryContractTests`、`TrackerDiagnosticsComparisonViewStateTests` | 採取時点の復元、旧形式の制限 |
| CB-01、CB-02 | 試験計画：比較無効、5秒ちょうどと超過、未来の受信時刻、全役割一意で診断不足 | 上表の HTTP 応答と各一覧・組の内容を確認 |

## 実装単位

- `ASPIRE-006A`: 比較資源の役割と準備確認を維持する。#81でDuck／DebugHostを含む標準コンテナ資源へ移し、DCP所有・同じブリッジ・限定TCP接続先を構成試験で固定する。旧起動管理の実装の検証は移行後の証拠にしない。
- `ASPIRE-006B`: 送信元識別子、三トラッカーの同時パケット受信の準備判定、DebugHost 比較の準備判定の回帰試験を追加する。
- `ASPIRE-006C`: `Tracker Difference` の物体対応付けと数値差分の状態表現を TDD で追加する。
- `ASPIRE-006D`: ライブ表示の分割表示／重ね合わせ表示と数値差分を同じ状態の組へ接続する。
- `ASPIRE-006E`: CaptureOn / 再生で三トラッカーを同じ診断採取時点に揃える比較を確認する。

## 対象外

- TIGERs / ER-Force の追跡方式の改変。
- 外部トラッカーの出力を Duck トラッカーの入力へ戻す処理。
- 外部トラッカーの追跡識別子を Duck の追跡識別子へ変換する処理。
- 未加工の検出情報や Simulator 出力を真値として自動採点する機能。
- 初期段階での統計的な優劣判定や追跡器の順位付け。
- 比較結果の `CSV` / `JSON` 形式への出力。

## 受け入れ条件

- CA-01：一回の Windows Aspire 起動で、Duck／TIGERs／ER-Force／DebugHostと全UDP参加者を同じDCP管理のDocker Desktopブリッジへ起動できる。DCPが唯一のコンテナ管理者である。
- CA-02：両比較追跡器は準備完了した simulator／Game Controllerを待つ。DebugHostは起動後に三つの比較対象の役割に対応する別々の識別子と新しいパケットを確認する。受信を待つ起動循環を作らない。
- CA-03：三トラッカーが同じ未加工の検出情報の受信経路を入力として使用する。
- CA-04：DebugHost が三送信元の公式形式の追跡パケットを別送信元として識別できる。
- CA-05：ライブ表示で分割表示／重ね合わせ表示と数値差分を確認できる。
- CA-06：CaptureOn 後に同じ選択時点へ三送信元を対応付けて再現できる。
- CA-07：ロボットの位置・速度・角度・存在差と、ボールの対応・位置・速度・存在差を追跡できる。
- CA-08：時刻差が物体差と分離して表示され、古い状態を同時刻の結果と誤認しない。
- CA-09：比較機能が利用できない場合でも通常の Duck + Crane シミュレーション試験は維持される。
- CA-10：Windowsの実機でブリッジ内のマルチキャストと同じマルチキャストの宛先／ポートの複数受信を示す。他OSは個別確認し、未確認OSを対応済みと扱わない。
- CA-11：WindowsからのGame Controller／比較画面操作、限定TCP待受、所有IDを確認したデバッグ接続、記録の取り出しと停止後の再生を主設計の条件で示す。

| 条件 | 既存試験・計画 | 期待結果 |
| --- | --- | --- |
| CA-01 | `AppHostApplicationModelTests`、試験計画：Windows の同一 DCP 管理環境で起動 | 全資源が同じ構成で起動し、所有者は DCP のみ |
| CA-02 | `AppHostApplicationModelTests`、CB-01、CB-02 | 起動の待機と受信後の準備確認を分離 |
| CA-03 | 試験計画：三追跡器で同じ視覚検出の受信を観測 | 同一の入力を使用 |
| CA-04 | `TrackerComparisonReadinessTests`、`HostDiagnosticsCompositionTests` | 三送信元を区別 |
| CA-05 | CB-04、試験計画：画面で分割・重ね合わせと数値差を確認 | 同じ状態を表示と比較に使用 |
| CA-06 | CB-05、試験計画：三送信元を記録して同じ採取時点を選ぶ | 未来の状態を使わず再現 |
| CA-07 | `TrackerDifferenceCalculatorTests`、CB-03 | 位置・速度・角度・存在差を判定 |
| CA-08 | `VisionLiveComparisonViewStateTests`、試験計画：時刻差のある状態を表示 | 数値差と時刻差を区別 |
| CA-09 | 試験計画：外部追跡器が利用できない構成で通常試験を実行 | Duck と Crane の通常試験を維持 |
| CA-10 | 試験計画：Windows と他の対象 OS で通信を個別確認 | 参加者自身の受信と複数受信を確認 |
| CA-11 | 試験計画：主設計の操作、待受、所有確認、記録と再生を実施 | 主設計の条件を満たす |
