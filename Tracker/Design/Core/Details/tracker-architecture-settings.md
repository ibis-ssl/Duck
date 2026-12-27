# 設定とその切り替え

[全体設計と目次](../tracker-architecture-plan.md#実装方針)の詳細です。全体図の入力から追跡に渡す設定と、実行中の切り替え条件を示します。

## 概要と全体図上の担当範囲

ホストが設定値を読み込み、設定名と上書き値を解決して追跡・配信へ渡す経路と、実行中の切り替えを扱う。設定表は同梱例と実装既定値を区別する。

![全体図上の担当範囲（設定とその切り替え）](../Figures/tracker-architecture-settings-scope.dio.svg)

ホストで解決した設定は追跡更新で使われます。実行中の設定切替では初期化が発生し、配信設定は切替の経路に応じて適用されます。

## 設定

特記のない設定例は [DebugHost の同梱設定](https://github.com/ibis-ssl/Duck/blob/71ee042ad92379d6b7d5ff0294a5eee203bc22c4/Tracker/Tracker.DebugHost/appsettings.json#L29-L177) に基づく。 `default` と `sim` は下の表で比較し、`fast` は差分を併記する。実装の既定値は同梱例と区別する。

| 設定名 | 意味 | 単位 | 設定例 | 効く箇所 |
| --- | --- | --- | --- | --- |
| `Tracker:Enabled` | 追跡の起動 | なし | 無効 | 追跡の起動条件 |
| `Tracker:ErForceNearbyIdRejection` | [同じカメラで近くに現れた別番号を除く](tracker-robot-comparison.md#近くの別番号を除くとき) | なし | 無効 | ロボット観測の選別 |
| `Tracker:PublishUdp` | UDP への送信 | なし | 有効 | 公式形式の配信 |
| `Tracker:SourceName` | 表示元名 | なし | `ibis` | 公式形式の送信元 |
| `Tracker:Uuid` | 送信元識別子 | なし | `ibis` | 公式形式の送信元 |
| `Tracker:ActiveProfileName` | 起動時の設定名 | なし | `sim` | 設定の解決 |
| `Tracker:Diagnostics:FilePath` | 既存の診断ログを読む任意のパス | なし | 未指定 | 診断ログの読み込み |
| `Tracker:Diagnostics:DirectoryPath` | 新規 MCAP の保存先ディレクトリ | なし | `diagnostic-logs` | 診断ログの記録 |
| `Tracker:Receive:Enabled` | 外部トラッカーの UDP 受信を有効にする | なし | `false` | 比較用パケットの受信 |
| `Tracker:Receive:MulticastAddress` | 外部トラッカーの受信グループ | なし | `null` | 比較用パケットの受信 |
| `Tracker:Receive:Port` | 外部トラッカーの受信ポート | なし | `null` | 比較用パケットの受信 |
| `Tracker:Receive:InterfaceAddress` | 受信に使うローカル IP アドレス | なし | `null` | 比較用パケットの受信 |
| `Tracker:Profiles:<profile-name>:Publish:InterfaceName` | 配信に使う送信インターフェース名 | なし | 未指定 | UDP 送信 |
| `Tracker:Profiles` | 名前付きの設定を保持 | なし | `default`、`sim`、`fast` | 設定の解決 |
| `Tracker:RuntimeOverrides` | 実行時の上書き | なし | 空の設定 | 設定プロファイルに適用 |

上表は DebugHost の同梱値。`TrackerOptions` の既定値は、`Enabled` が `true`、`SourceName` と `Uuid` が `ibisduck-tracker`、`ActiveProfileName` が `default`。同梱の `fast` は `default` と比べて、配信ポートが `10011`、`RobotTracker:Gate` と `BallTracker:Gate` がともに `0.85`。

設定解決では、明示した上書きセットがあればそのセットだけを使い、セット自体が未指定なら `Tracker:RuntimeOverrides` を使う。選んだセットに値がない場合は、既定の上書きセットではなくプロファイルの値に戻る。配信の `SourceName` と `Uuid` は例外で、未指定なら `Tracker` 直下の値を使う。`Engine` と `Publish:InterfaceName` はプロファイルから読む。[設定解決コード](https://github.com/ibis-ssl/Duck/blob/71ee042ad92379d6b7d5ff0294a5eee203bc22c4/Tracker/Tracker.DebugHost/Tracking/TrackerConfigurationResolver.cs)

説明用の例として、`sim` の配信ポート `11010` は、使用する上書きセットの `Publish:Port` に `12000` を指定すると `12000` になる。外部トラッカーの受信では、`Tracker:Receive` のアドレスとポートを個別に優先し、`null` の項目だけ解決済みの配信先から補う。受信インターフェースは `Tracker:Receive:InterfaceAddress` を使う。[受信先の解決コード](https://github.com/ibis-ssl/Duck/blob/71ee042ad92379d6b7d5ff0294a5eee203bc22c4/Tracker/Tracker.DebugHost/Tracking/TrackerReceiveEndpointResolver.cs)

| 設定名 | 意味 | 単位 | 設定例 | 効く箇所 |
| --- | --- | --- | --- | --- |
| `VisionReceiver:PacketCapture:Enabled` | 起動時の収録 | なし | 無効 | 受信データの収録 |
| `VisionReceiver:PacketCapture:DirectoryPath` | 保存先 | なし | `packet-captures` | 受信データの収録 |
| `VisionReceiver:PacketCapture:FilePrefix` | ファイル名の接頭辞 | なし | `ssl-vision-packets` | 受信データの収録 |
| `VisionReceiver:PacketCapture:FlushEachPacket` | パケットごとに書き出す | なし | 有効 | 収録ファイル |
| `VisionReceiver:PacketCapture:DiagnosticsSampleIntervalMilliseconds` | 診断記録の採取間隔 | ms | `100` | 診断記録 |

`Tracker.Core` は選択中のプロファイルと解決済みの実行時設定を追跡処理・配信に使う。設定値や記録ファイルの永続化は Core の責務ではない。

表の `VisionReceiver:PacketCapture:*` は DebugHost の受信パケット収録設定を示す。受信パケット収録と CaptureOn 比較ログの記録・読み戻しは [DebugHost / CLI / UI 詳細設計](../../DebugHost/debug-host-cli-ui-detail-design.md) を参照する。RuntimeHost の試合録画では、適用中の設定と変更を MCAP に記録する。詳細は [試合録画と通常再生の設計](https://github.com/ibis-ssl/Duck/blob/e4b1ab13e615b5b35738c12f52a04e79fe454597/Tracker/Design/DebugHost/match-recording-design.md) を参照する。AppHost の比較試験については [トラッカー比較デバッグ設計](../../Testing/tracker-comparison-debug-design.md) を参照する。

録画時の設定は、プロファイル名だけでなく、実行時の上書きを反映した適用値で追えるようにする。追跡結果と未加工入力を比較するときは、確定フレームを生成した検出情報の組を使う。

既定配信先は公式形式のトラッカーの慣例値に合わせる。

- `224.5.23.2:10010`

ただし既定値は埋め込み固定せず、すべて設定から注入する。

- マルチキャスト用の通信アドレス / 通信ポート / 表示元名 / UUID は設定から指定できるようにする
- 追跡パラメーターは設定から指定できるようにする
- `Tracker:Diagnostics:FilePath` は、既存の診断ログを読み込む任意のパス。新しい起動単位の診断 MCAP の保存先には `Tracker:Diagnostics:DirectoryPath` を使う。
- キャプチャーは `VisionReceiver:PacketCapture:Enabled` を起動時の初期値として持ち、起動後は UI から有効・無効を切り替えられるようにする
- 初期版標準である Kalman filter の process noise / measurement noise / 対応付けを許可する閾値も、設定として外部から指定可能にする
- 近傍判定、可視性の減衰、キック速度の閾値、浮き球キック判定閾値も設定から指定できるようにする

要望として、これらの設定は最終的に UI から動的変更できる構成にする。

初期版では次の 2 段階で進める。

1. `appsettings` と設定値のバインドにより、すべての設定を外部から指定可能にする
2. 実行時設定保存領域を追加し、UI から変更した値を `TrackerCoordinator` が再読込できるようにする

### 設定の読み込み・選択・適用

DebugHost の起動時に選ぶ設定と、実行中の切り替えで追跡・配信・受信へ反映する順序を示す。

![設定の読み込み・選択・適用](../Figures/tracker-architecture-settings.dio.svg)

青は処理、黄は判定、緑は現在の受信を継続する結果を示します。

| 図の処理・条件・結果 | 担当クラスと関数 | 意味 |
| --- | --- | --- |
| 起動時の設定を読み込む | [DebugHost の `Program.cs`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Program.cs#L44-L63) | `Tracker` と `VisionReceiver` を読み、`ActiveProfileName` を起動時に使う。 |
| 実行中の設定名・上書き値を受け取る | [`TrackerProfileRequestService.RequestProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L16-L25) | 要求された設定名と任意の上書き値を設定の解決に渡す。 |
| 選択した設定と上書き値を解決 | [`TrackerConfigurationResolver.Resolve`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Tracking/TrackerConfigurationResolver.cs#L16-L68) | 設定名と上書き値から追跡設定と配信設定を作る。 |
| 起動時の適用？ | [DebugHost の `Program.cs`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Program.cs#L51-L79)、[`TrackerProfileRequestService.RequestProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L16-L25) | 起動時は初期設定に使う。実行中は切替要求として処理する。 |
| 起動時の追跡設定・配信先を反映 / 同名の受信元設定があれば適用 | [`TrackerCoordinator`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L27-L45) のコンストラクター、[`VisionReceiverConfigurationResolver.Resolve`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Vision/VisionReceiverConfigurationResolver.cs#L5-L29) | 追跡の初期設定を保持し、配信先を設定する。SSL-Vision の受信元は、同名の設定があれば個別の値を受信側の既定値に重ねる。 |
| 適用待ちの設定を保持し、更新へ渡す | [`TrackerCoordinator.RequestProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L65-L97)、[`TrackerCoordinator.PromotePendingRequest`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackerCoordinator.ProfileSwitch.cs#L35-L50) | 適用待ちの要求を 1 件保持し、更新に使う設定を固定して渡す。解決済み設定と上書き値の両方が現在の要求値と同じで、適用待ちの要求も処理中の要求もなければ、要求を追加せず戻る。更新中に受け付けた要求は適用待ちに置く。図は要求が更新に渡される場合を示す。 |
| 更新の先頭で新設定へ切り替え、追跡状態を初期化 | [`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40-L63) | `ProfileSwitched` を結果に積む。以降の観測処理には新しい設定を使う。 |
| `ProfileSwitched` を受け、配信先と現在の設定名を反映 | [`TrackerCoordinator.ApplyProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackerCoordinator.ProfileSwitch.cs#L11-L29)、[`UdpTrackerPacketPublisher.ApplyConfiguration`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L27-L42)、[`TrackedSnapshotStore.SwitchActiveProfile`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L69-L76) | 処理中の要求を適用済みに反映し、配信先と設定名を切り替えて最新結果を消去する。その後 `OnProfileSwitched` を通知する。 |
| 通知後に SSL-Vision の受信元設定を解決・反映 | [`VisionReceiverProfileSwitchObserver.OnProfileSwitched`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Vision/VisionReceiverProfileSwitchObserver.cs#L10-L14)、[`VisionReceiverConfigurationResolver.Resolve`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Vision/VisionReceiverConfigurationResolver.cs#L5-L29)、[`VisionReceiverRuntimeOptionsStore.ApplyConfiguration`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Vision/VisionReceiverRuntimeOptionsStore.cs#L22-L41) | 通知された設定名で受信元設定を解決し、受信側へ渡す。 |
| 受信元設定が変わった？ / 現在の UDP 受信を続ける | [`VisionReceiverRuntimeOptionsStore.ApplyConfiguration`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Vision/VisionReceiverRuntimeOptionsStore.cs#L22-L41) | 受信元設定が同じなら現在の受信を続ける。変更があれば現在の受信を中断する。 |
| 新しい設定で UDP 受信を再開 | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L65-L91) | 更新された受信元設定から UDP ソケットを作り直す。変更通知で受信を中断する処理は [受信ループの該当箇所](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L133-L137) にある。 |

### 設定プロファイルの切り替え

設定値は個別項目だけでなく、まとまりで切り替えられるようにする。

`Profiles` は 2 個以上の設定プロファイルを保持できるようにする。

初期例:

- `Profiles.Simulation`
- `Profiles.RealHardware`
- `Profiles.RealHardwareB`

それぞれの設定プロファイルには少なくとも次を含める。

- raw vision 受信元
  - `MulticastAddress`
  - `Port`
  - `InterfaceAddress`
- 配信先
  - `MulticastAddress`
  - `Port`
- `RobotTracker`
  - process noise
  - measurement noise
  - 対応付けの判定
  - 外れ値上限
- `BallTracker`
  - process noise
  - measurement noise
  - 対応付けの判定
  - 外れ値上限
  - 追跡寿命
- `KickDetector`
  - キック判定閾値
  - 浮き球キック判定閾値
  - 接触余白

`RuntimeOverrides` の意図:

- 選択中の設定プロファイルの上に一時上書きをかける
- UI からの微調整はまずここへ入れる
- 設定プロファイルそのものの保存は別操作に分ける
- 初期版では UI の微調整はまず編集段階の上書き設定として `TrackerCoordinator` 側に保持し、追跡エンジンへは明示適用時のスナップショットだけを渡す
- 適用待ちまたは処理中の要求に入った上書き設定のスナップショットは変更不能とし、その後の UI 編集は次の要求候補にだけ反映する

切替要件:

- 起動時に任意の設定プロファイルを 1 つ選べる
- UI から登録済み設定プロファイルの一覧を選択できる
- UI からの切替後は `TrackerCoordinator` が新しい設定プロファイルへの切替要求を追跡エンジンへ渡す
- 同名の `VisionReceiver` 設定プロファイルが存在する場合、起動時と設定プロファイルの切り替え完了後にその受信元設定へ追従できる
- 個別値の微調整は選択中の設定プロファイルに対する上書きとして扱えるようにする
- 設定プロファイルは将来的に追加できる前提にする
- `TrackerCoordinator` はユーザーが最終的に求める設定のスナップショットを保持し、利用側で受け付けた設定プロファイルの選択や上書き設定の適用操作に応じて、その内容を最新の受理済みの意図に合わせて置き換える
- 未適用の切り替え要求がある間も、`TrackerCoordinator` が適用待ち要求を置き換えるのは、利用側で新たに受け付けた要求に限る。後着でも利用側に受け付けられていない要求は、先に受け付けた適用待ち要求を置き換えない。受け付け済み要求は適用待ち1件にまとめ、要求を列として蓄積しない
- `ProfileSwitched` は追跡エンジンへ実際に渡されて適用された `RequestVersion` に対してのみ 1 回通知される
- 上書き設定の明示適用要求も初期版では同じ設定変更要求経路で扱う。利用側で受け付けた要求に限り、設定プロファイルの名前と編集段階の上書き設定のスナップショットを組にして適用待ちの要求を置き換える
- 処理中の要求がある間に上書き設定を編集しても、その要求は書き換えず、次の適用待ちの要求候補だけを更新する
- 新しいユーザー操作で求める設定が、保持している最終的に求める設定と同値の場合だけ、重複とみなして新たな要求を作らない
- 最終的に求める設定が適用済みの設定と同値でも、適用待ちまたは処理中の要求が別の設定を指している場合は、その差分を打ち消す要求を残す

切替責務の境界:

以下の待ち更新規則は、利用側で受け付けられた要求にだけ適用する。入口間の受付順と後着要求の拒否は各利用側が調停する。DebugHost の画面・既存 API では、[G 受付判定](../../DebugHost/live-tracker-settings-detail-design.md#既存-api-と画面要求の調停)を通った要求だけを対象とし、異なる入口からの後着要求は既存の待ちを置き換えない。

- `TrackerCoordinator`
  - UI や設定保存領域から新しい設定プロファイルの選択を受け取る
  - 最終的に求める設定のスナップショットを保持し、利用側で受け付けた後続の設定プロファイルの選択や上書き設定の適用操作に応じて、最新の受理済みの意図で置き換える
  - 利用側で受け付けた要求の適用待ちを 1 件だけ保持し、受け付け済みの後続要求に応じて最終的に求める設定へ収束する内容に上書きする。利用側で受け付けられていない後着要求は既存の待ちを置き換えない
  - 新しいユーザー操作で求める設定が、保持している最終的に求める設定と同値の場合だけ、変更不要として破棄する
  - `Update` の呼び出し直前に適用待ちの要求を処理中の要求へ移し、結果の処理が完了するまで内容を固定する
  - `ProfileSwitched` を受けるまでは、送信先や適用中の設定名の表示を切り替えない
  - `ProfileSwitched` を受けた時点で、その処理中の要求に対応する適用済み設定のスナップショット、送信先、適用中の設定名の表示、`TrackedSnapshotStore` の現在の設定名を、原子的に切り替える
  - 受信側の設定プロファイルの切り替えは、`ProfileSwitched` 後に通知を受ける側で行い、トラッカー側の適用中の設定プロファイルと受信元設定の、外部から観測できる切り替え時点を揃える
  - 上記の状態遷移と保存状態の消去を完了してから、`OnProfileSwitched` を通知する
  - 任意の `Update` の結果の処理後に適用待ちの要求が残る場合は、その場で、最終的に求める設定に一致するまで制御専用の `Update` を繰り返す
  - `TrackerProfileSwitchRequest` を次の `ITrackerEngine.Update` へ 1 回だけ渡す
- `ITrackerEngine`
  - `TrackerProfileSwitchRequest` を受けたら `Update` の先頭で新しい設定プロファイルと `RuntimeOverrides` を確定する
  - 解決済みの基本設定と上書き設定の変更不能なスナップショットを、要求そのものから読む
  - `TrackerCoordinator` が重複要求を除外する前提とし、追跡エンジンは受け取った要求を実変更として扱う
  - camera-local track、キック・接触の状態、未処理の入力バッファ、フィールド全体の状態のスナップショットを消去する
  - 消去完了後に `ProfileSwitched` を `EmittedEvents` へ積む
  - 同じ `Update` 呼び出し内で後続パケットを処理する場合、その確定処理結果は新しい設定プロファイルの状態だけを使う

実行中のトラッカーの識別情報は設定プロファイルとは分離する。

- `Uuid` はプロセス起動中に一定とし、設定プロファイルの切り替えでは変更しない
- `SourceName` も初期版では起動時固定とし、設定プロファイルの切り替えでは変更しない
- `MulticastAddress` / `Port` は設定プロファイルの切り替えで変えてよい
- raw vision 受信元 `MulticastAddress` / `Port` / `InterfaceAddress` も設定プロファイルの切り替えで変えてよい

設定プロファイルの切り替え時の状態規則:

- `ITrackerEngine` は新しい設定プロファイルの適用時に camera-local track、キック・接触の状態、未処理の入力バッファ、フィールド全体の状態のスナップショットを消去する
- 最新フィールド形状のスナップショットと実行中のトラッカーの識別情報は維持する
- `frame_number` は単調増加を保つため継続する
- これにより、以前の設定プロファイルで推定した状態を、新しい設定プロファイルへ持ち越さない
- 設定プロファイルの切り替え要求を受けた `Update` 呼び出しでは、消去前に未処理の入力バッファを確定処理しない
- その入力が検出情報を含む場合、消去後に新しい設定プロファイルの空状態へ積み直して処理する
- これにより `ProfileSwitched` より後に通知される `WorldFrameCommitted` は必ず新しい設定プロファイルの状態だけから生成される

初期実装では、設定プロファイルの切り替えは `appsettings` と実行時設定保存領域で扱う。

### 状態推定設定

Vision 到着時と定期周期の選び方、および欠測時の位置差は [RuntimeHost の配信方式](../../RuntimeHost/tracker-publication-modes.md)にまとめる。下記の `Engine:PublishOnCameraArrival` はカメラ観測から追跡状態を作る時点を指定する。

この表は [RuntimeHost の同梱設定](../../../Tracker.RuntimeHost/appsettings.yaml) に基づく。設定名は `Tracker:Profiles:<profile-name>` に続く。

- RuntimeHost の `sim`：先行出力あり。10 ms 以内の後着を補正する。
- [DebugHost の `sim`](../../../Tracker.DebugHost/appsettings.json)：先行出力あり。100 ms 以内の後着を補正する。

| 設定名 | 意味 | 単位 | 設定例 | 効く箇所 |
| --- | --- | --- | --- | --- |
| `Publish:MulticastAddress` | 配信先の通信アドレス | なし | `224.5.23.2` | UDP 送信 |
| `Publish:Port` | 配信先の通信ポート | なし | `default` `10010`、`sim` `11010` | UDP 送信 |
| `Engine:PublishOnCameraArrival` | [カメラごとの先行出力](tracker-core-engine-detail-design.md#カメラごとの先行出力) | なし | 両ホストの全プロファイルで省略時も `true`。個別に `false` で無効化 | 出力時期と後着補正 |
| `Engine:ReorderWindowNs` | 先行出力時は後着を許す撮影時刻差、従来は確定前の猶予 | ns | `default` は `100000000`、`sim` は `10000000` | 観測の採否 |
| `Engine:MergeWindowNs` | 撮影を一組にまとめる幅。先行時は `ReorderWindowNs` 以下に制限し、一台につき一枚まで | ns | `20000000` | 観測の組分け |
| `Engine:GeometryResetFieldLengthThresholdMm` | 初期化を行う長さの差 | mm | `500` | 形状変更判定 |
| `Engine:GeometryResetFieldWidthThresholdMm` | 初期化を行う幅の差 | mm | `500` | 形状変更判定 |
| `Engine:KalmanInitialVelocityVariance` | 初期速度の分散 | (mm/s)² | `10000.0` | 推定の初期化 |
| `Engine:KalmanProcessNoiseScale` | 予測時の雑音に掛ける係数 | なし | `10000.0` | 状態予測 |
| `Engine:MeasurementNoiseVarianceScale` | 観測の分散に掛ける係数 | なし | `100.0` | 観測補正 |
| `RobotTracker:ProcessNoise` | 予測時の雑音の設定値 | 実装内の係数 | `0.1` | 旧方式で使用。現行方式では未使用 |
| `RobotTracker:MeasurementNoise` | 位置観測の雑音 | mm | `20.0` | 旧方式で使用。現行方式では未使用 |
| `RobotTracker:VisibilityHalfLifeSeconds` | 可視性が半分になる時間 | s | `0.462756` | 旧方式で使用。現行方式では未使用 |
| `RobotTracker:OutputVisibilityThreshold` | 出力する可視性の下限 | なし | `0.05` | 現行方式の出力可視度は常に1。0以上1以下の設定で出力差はない |
| `RobotTracker:Gate` | 観測との対応距離を決める係数 | なし | `1.0` | 観測と追跡状態の対応付け |
| `RobotTracker:OutlierLimitMm` | 外れ値の距離上限 | mm | `120.0` | 観測の選別 |
| `RobotTracker:IdentitySwitchDistanceMm` | 旧方式の設定。ER-Force 式の判定距離は 135 mm 固定 | mm | `135.0` | 現行の判定では未使用 |
| `RobotTracker:OrientationMeasurementNoiseRad` | 向き観測の雑音 | rad | `0.05` | 向きの観測補正 |
| `RobotTracker:OrientationProcessNoise` | 向きの予測に使う雑音の設定値 | 実装内の係数 | `0.05` | 向きの予測 |
| `RobotTracker:InitialAngularVelocityVariance` | 初期角速度の分散 | (rad/s)² | `10.0` | 向き推定の初期化 |
| `RobotTracker:AngularVelocityLimitRadPerS` | 角速度の上限 | rad/s | `6.283185307179586` | 向きの予測と補正 |
| `BallTracker:ProcessNoise` | 予測時の雑音の設定値 | 実装内の係数 | `0.1` | 位置・速度推定 |
| `BallTracker:MeasurementNoise` | 位置観測の雑音 | mm | `100.0` | 観測補正 |
| `BallTracker:VisibilityHalfLifeSeconds` | 可視性が半分になる時間 | s | `1.0` | 観測欠落時の可視性 |
| `BallTracker:OutputVisibilityThreshold` | 出力する可視性の下限 | なし | `0.0` | 統合結果の選別 |
| `BallTracker:Gate` | 観測との対応距離を決める係数 | なし | `1.0` | 観測と追跡状態の対応付け |
| `BallTracker:OutlierLimitMm` | 外れ値の距離上限 | mm | `120.0` | 観測の選別 |
| `BallTracker:TrackLifetimeNs` | 最後に観測してから保持できる時間 | ns | `1000000000` | ボール予測と削除 |
| `KickDetector:KickSpeedThresholdMmPerS` | 新規キックの平面速度閾値 | mm/s | `800.0` | キック検出 |
| `KickDetector:ChipHeightThresholdMm` | 浮き球判定の高さ閾値 | mm | `120.0` | キックの種別判定 |
| `KickDetector:ContactMarginMm` | 接触判定に加える距離 | mm | `25.0` | ボールとロボットの接触判定 |

実装の既定値は [`TrackerEngineSettings`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Configuration/TrackerEngineSettings.cs#L7-L113) と [設定を読む処理](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L19-L304) を参照する。例えばキック速度は 800 mm/s、浮き球判定の高さは 120 mm、接触の余裕は 25 mm が実装の既定値である。設定ファイルが値を読み取っても、現行の追跡処理がその値を使うとは限らない。[画面で調整する対象と出力への効果](../../DebugHost/live-tracker-settings-detail-design.md#現行の追跡処理で効く設定)を参照する。

### フィールド寸法による初期化

フィールド形状を受信すると、スナップショットを更新する。同じ寸法を受信しただけでは、しきい値が 0 mm でも追跡状態を初期化しない。

| 前回の形状との違い | 形状を理由とした初期化 |
| --- | --- |
| 初回、またはフィールドの長さ・幅とゴールの幅・奥行きがすべて前回と同じ | しない。スナップショットだけを保存する。 |
| フィールドの長さか幅の差が 1 mm 以上で、その項目のしきい値以上 | する。差の絶対値を長さ・幅ごとに比較する。 |
| ゴールの幅か奥行きが変わった | する。フィールドの長さ・幅のしきい値は使わない。 |
| 以上の初期化条件を満たさない | しない。確定済みの追跡と処理待ちの観測を維持する。 |

しきい値 0 mm では、長さ・幅のどちらかが 1 mm 変われば初期化する。500 mm では 499 mm の差なら維持し、500 mm の差で初期化する。スナップショットを更新する順序と、初期化時に消す状態は [入出力設計](tracker-architecture-io.md#フィールド形状の扱い) を参照する。

旧比較ログの生成器は、[Core の設定](../../../Tracker.Core/Configuration/TrackerEngineSettings.cs)を直接作り、寸法しきい値を指定しない。この場合は長さ・幅とも 0 mm。同梱の [RuntimeHost の設定](../../../Tracker.RuntimeHost/appsettings.yaml) と [DebugHost の設定](../../../Tracker.DebugHost/appsettings.json) では、どちらも 500 mm を指定する。この変更は設定値を変えない。[回帰試験と同一録画の比較](tracker-architecture-verification.md#同じ寸法を再送する録画での比較)で、両者を分けて示す。
