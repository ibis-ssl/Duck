# 内部状態と公開契約

[全体設計と目次](../tracker-architecture-plan.md#実装方針)の詳細です。追跡処理が返す状態・通知と、結果を公開するクラス境界です。

## 概要と全体図上の担当範囲

追跡エンジンが返す `TrackerFrame` は競技場の確定状態、`TrackerUpdateResult` は確定状態と通知を表す。たとえば `TrackedBallState` は確定状態に含まれる個々のボールの位置・速度などを表す。`TrackerCoordinator` は確定状態を `TrackedSnapshotStore` に保持し、`TrackerPacketGenerator` に公式形式への変換を渡し、通知を `ITrackerObserver` に届ける。

本書のフィールド定義は、SSL-Vision が送る競技場とゴールの寸法、線分、円弧などの情報を指します。

![全体図上の担当範囲（内部状態と公開契約）](../Figures/tracker-architecture-contracts-scope.dio.svg)

確定した状態と通知は、追跡更新から結果の反映に渡ります。初期化は最新結果を消去し、確定分は保持・配信・通知へ進みます。

## 内部状態表現の方針

### 単位

内部単位は次で統一する。

- 位置: `mm`
- 速度: `mm/s`
- 角度: `rad`
- 時刻: `ns`

公式の通信形式へ変換する箇所でのみ、内部単位から公式形式の単位へ変換する。

- `mm` -> `m`
- `mm/s` -> `m/s`
- `ns` -> `s`

### `TrackerFrame`

`TrackerFrame` は UI とパケット生成処理の両方が参照する内部参照用の状態表現とする。

最低限の内容:

- 単調増加する `frame_number`
- 観測データの時刻
- 診断用の処理完了時刻
- フィールド定義のスナップショット
- 追跡中のボールの状態一覧
- 主対象のボールの位置または参照
- 追跡中のロボットの状態一覧
- キックされたボールの状態
- 直近の接触状態と最終接触者
- ボールがフィールドの内側・外側のどちらにあるかと、場外退出の状態
- source metadata

時刻の意味は次で固定する。

- `TrackerFrame.data_timestamp_ns`
  - フィールド全体の状態を構成した観測の基準時刻
  - 検出情報を含むパケットでは `SSL_DetectionFrame.TCapture` を Unix 時刻とみなして `ns` 化した値を使う
  - `TCapture` が欠落または 0 以下なら `TSent` を使う
  - 受信時刻・処理時刻は観測データの時刻には使わない
- `TrackerFrame.processed_at_ns`
  - 追跡エンジンがその追跡フレームを確定した、この端末での処理時刻
  - 診断用であり公式の通信形式には出さない

`TrackerPacketGenerator` は `TrackerFrame.data_timestamp_ns` を `TrackedFrame.timestamp` に変換する。

[先行出力](tracker-core-engine-detail-design.md#カメラごとの先行出力)では、後着補正で `timestamp` が同じまま `frame_number` が進むことがある。受け手は同じ時刻の更新も扱う。UDP に補正専用の区分は追加しない。内部の `SourceDetections` には今回の更新を起こした撮影だけを記録する。

### `TrackedBallState`

最低限の内容:

- 現在位置 / 速度 / 高さ
- 可視性
- 参照元のカメラの範囲
- 浮遊中かどうか
- 最終観測時刻
- 品質値

### `TrackedRobotState`

最低限の内容:

- チーム / ロボット ID
- 位置 / 向き
- 並進速度 / 角速度
- 可視性
- 品質値
- 直近にボールへ接触したかを示すフラグ

### `KickEventState`

最低限の内容:

- 開始位置
- 初速度
- 開始時刻
- 追跡対象ボールの内部追跡 ID
- ボールが動き続けているかを判定するための最新速度 / 最新更新時刻
- 任意の停止予測
- 必要に応じて、キックしたロボットの ID
- キック種別候補

### `BallLeftFieldState`

最低限の内容:

- 内外状態
- 横切った線分種別
- 横切り位置
- 横切り時刻

## 契約詳細

### 入力・確定・切替後の反映例

図1は「図の入力」表の第4行にある、検出と明示の設定切替要求を同時に受ける例です。図中の処理番号は直下の表の処理名と対応します。枠内の処理は、枠に示した条件を満たすときだけ行います。

**図1. 同一更新のイベント順と外部反映**

![同一更新のイベント順と外部反映](../Figures/tracker-architecture-contracts.dio.svg)

| 処理名 | 実装 | 説明 |
| --- | --- | --- |
| 01 入力受付 | `TrackerCoordinator.ProcessPacket` | 検出と明示の設定切替要求を受け取る。 |
| 02 追跡更新 | `TrackerEngine.Update` | 要求を先に適用してから検出を処理する。 |
| 03 結果返却 | `TrackerEngine.Update` | この例では確定結果1件と、`ProfileSwitched`、`WorldFrameCommitted` の順のイベント列を返す。フィールド定義の入力はなく、`GeometryReset` は発生しない。 |
| 04 順次反映 | `TrackerCoordinator.DispatchResult` | イベント列を先頭から一度だけ処理する。 |
| 05 設定切替と消去 | `ApplyProfileSwitch` → `TrackedSnapshotStore.SwitchActiveProfile` | `ProfileSwitched` があるとき、設定名を切り替え、最新の追跡結果と受信時刻を消去する。この例では `inFlightRequest` がなく、配信設定は維持する。 |
| 06 設定切替通知 | `NotifyObservers` → `ITrackerObserver.OnProfileSwitched` | 05 の消去を終えてから通知する。 |
| 07 確定結果の保存 | `TrackedSnapshotStore.UpdateLatestFrame` | `WorldFrameCommitted` に対応する確定結果があるとき、最新の追跡結果として保存する。 |
| 08 パケット配信 | `PublishFrame` → `TrackerPacketGenerator.Generate` → `publisher.Publish` | 07 で保存した結果を公式形式に変換して配信する。この例では既存の配信設定を使う。 |
| 09 確定通知 | `NotifyObservers` → `ITrackerObserver.OnWorldFrameCommitted` | 08 の配信処理の後に同じ確定結果を通知する。 |

| 図の入力 | `TrackerUpdateResult` の返却値（順序） | 後続処理（順序） |
| --- | --- | --- |
| `TrackerEngine.Update` に検出のみの入力 `1.000 s`、`1.015 s`、`1.060 s` を順に渡す。派生イベントは発生しない。`MergeWindowNs = 20,000,000`、`ReorderWindowNs = 50,000,000`。 | 最後の入力後も `CommittedFrames = []`、`EmittedEvents = []`。確定境界は `1.010 s` で、`1.000 s` と `1.015 s` の組の終端 `1.020 s` は境界より後。3 件とも保留する。 | 確定フレームがないため、保存・パケット配信・`WorldFrameCommitted` 通知はない。 |
| 同じ条件で検出のみの `2.000 s` を渡す。派生イベントは発生しない。 | `CommittedFrames = [1.000/1.015 s の組, 1.060 s の組]`。完全な例の `EmittedEvents` は `WorldFrameCommitted(1.000/1.015 s の組)`、`WorldFrameCommitted(1.060 s の組)` の順。`2.000 s` は保留する。 | `TrackerCoordinator` はイベント列を一度だけ順に処理する。各フレームについて、その場で最新結果を保存 → パケット生成・配信 → `OnWorldFrameCommitted` 通知を行う。 |
| Coordinator が処理中でないとき、現在の設定と異なる fast の解決済み `targetOptions` と `receivedAt` を指定して `RequestProfileSwitch(targetOptions, receivedAt)` を呼ぶ。 | 公開メソッドは `void`。この例では要求を処理中に昇格して制御専用 `Update(null, request)` を実行し、`CommittedFrames = []`、`EmittedEvents = [ProfileSwitched("fast")]` を得る。 | `inFlightRequest` があるため publisher 設定を適用し、active profile と最新結果を更新・消去した後、`OnProfileSwitched("fast")` を通知する。フレーム配信はない。 |
| 新規 Coordinator / Engine で、遅延判定境界が `1.000 s` より前の状態から `ProcessPacket(packet@1.000 s, profileSwitchRequest: request)` を呼ぶ。検出のみで派生イベントなし。request の fast 設定は両 Window が `0`。 | `CommittedFrames = [frame#1@1.000 s]`、`EmittedEvents = [ProfileSwitched("fast"), WorldFrameCommitted(1)]`。`inFlightRequest` は空。 | 明示 request は `PromotePendingRequest` を経由しない。`ProfileSwitched` では active profile を切り替えて最新結果を消去し通知するが、publisher 設定は変更しない。続く `WorldFrameCommitted` は保存 → **現在の publisher 設定で**配信 → `OnWorldFrameCommitted` 通知となる。 |

設定切替またはフィールド定義の変更による初期化では旧未確定観測を破棄し、破棄した観測の終端を遅延判定境界へ反映する。フィールド定義をすでに保持している場合、フィールドの長さまたは幅の差がそれぞれの設定しきい値以上か、ゴールの幅または奥行きが異なるときに初期化し、`GeometryReset` を返す。[判定条件](https://github.com/ibis-ssl/Duck/blob/6c85b004f98b728dde959ba5676fe60ac91beac9/Tracker/Tracker.Core/Engine/TrackerEngine/Geometry.cs#L10-L25)。[消去と境界更新](https://github.com/ibis-ssl/Duck/blob/c585913d0bd832fb51ca1c15815aa10a55ea89c9/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L61-L93)。

実装とテスト: [`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/c585913d0bd832fb51ca1c15815aa10a55ea89c9/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs)、[`FrameCommit`](https://github.com/ibis-ssl/Duck/blob/c585913d0bd832fb51ca1c15815aa10a55ea89c9/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs)、[`DispatchResult`](https://github.com/ibis-ssl/Duck/blob/c585913d0bd832fb51ca1c15815aa10a55ea89c9/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs)、[`ApplyProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/c585913d0bd832fb51ca1c15815aa10a55ea89c9/Tracker/Tracker.Core/Runtime/TrackerCoordinator.ProfileSwitch.cs)、[`Update_OrdersProfileSwitchBeforeWorldFrameCommitted_WhenSwitchAndFrameShareAResult`](https://github.com/ibis-ssl/Duck/blob/c585913d0bd832fb51ca1c15815aa10a55ea89c9/Tracker/Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs)。


### `ITrackerEngine`

役割:

- raw vision を 1 件受け取り、観測時刻で並べ替えたうえで内部の追跡状態を進める
- 確定したフィールド全体の追跡フレームとトラッカーの通知を、出力順で返す
- フィールド定義更新だけのパケットでも内部状態を壊さない

最低限の入力:

- `SSL_WrapperPacket?`
  - 検出情報 / フィールド定義を含む通常入力では必須
  - 観測入力を伴わない設定変更 `Update` では省略可
- 現在有効な設定プロファイル
- 必要に応じて設定プロファイルの切り替え要求
  - `TrackerProfileSwitchRequest`
    - `RequestVersion`
    - 適用対象の設定プロファイルの名前
    - その時点の基本設定を解決し、変更不能にしたスナップショット
    - その時点の `RuntimeOverrides` スナップショット

最低限の出力:

- `TrackerUpdateResult`
  - `CommittedFrames`
    - この入力処理で確定した `TrackerFrame` の列
    - 0 件以上を許可する
    - 出力順に並ぶ
  - `EmittedEvents`
    - `ProfileSwitched`、`GeometryReset`、`WorldFrameCommitted`、`KickDetected`、`ContactChanged`、`BallLeftField` の列
    - 通知順に並ぶ
    - 通知は必要に応じて対象 `frame_number` を参照する

最低限の保持状態:

- 観測時刻順の未処理の検出情報のバッファ
- カメラごとの最新パケット時刻
- カメラごとのロボット追跡状態群
- カメラごとのボール追跡状態群
- 直近に確定したフィールド全体の状態のスナップショット
- 最新のフィールド定義
- 追跡フレームの採番用カウンター
- 現在の設定プロファイル
- 現在有効なキック・接触・場外退出に関する情報

`ITrackerEngine` は、先行出力が有効なら採用した検出情報ごとに 1 件を返す。無効なら検出情報を蓄積し、確定できる観測時刻群を順に確定する。

`TrackerUpdateResult` の返却規則:

- 検出情報を含まない入力では `CommittedFrames` が 0 件でもよい
- 先行出力が無効で `ReorderWindow` をまたいで複数の集合が確定した入力では `CommittedFrames` が複数件でもよい
- `TrackerCoordinator` は `CommittedFrames` を先頭から順に処理し、中間の追跡フレームを捨てない
- `TrackerCoordinator` は `CommittedFrames` が 0 件で `ProfileSwitched` / `GeometryReset` も無い入力ではパケット配信、追跡結果の表示更新、`WorldFrameCommitted` 通知を行わない
- `ProfileSwitched` / `GeometryReset` があり、確定済みの追跡フレームが 0 件の場合は、対応する状態の消去と UI・保存状態の更新だけを行ってよい
- 観測入力を伴わない制御専用の入力でも設定変更要求を処理できる。その場合、`CommittedFrames` は 0 件でも、`ProfileSwitched` などの通知だけを返してよい
- 設定プロファイルの切り替え要求を受けたときの設定プロファイルの適用、消去、設定差し替え、`ProfileSwitched` 通知は `ITrackerEngine` の責務とする
- `TrackerCoordinator` は追跡エンジンの状態を直接消去せず、切替要求を次の `Update` 呼び出しへ渡すだけにする
- `ITrackerEngine` は `Update` の先頭で切替要求を消費し、以後のフィールド定義 / 検出情報処理を新しい設定プロファイルで実行する
- `ProfileSwitched` は新しい設定プロファイルの反映と状態の消去が完了した直後に通知し、同じ `TrackerUpdateResult` に `WorldFrameCommitted` がある場合はそれより前に並べる
- `ProfileSwitched` と `GeometryReset` が同じ `TrackerUpdateResult` に共存する場合も、`EmittedEvents` の順序を正とし、`TrackerCoordinator` はその順に自身が管理する状態遷移を適用する
- `TrackerCoordinator` は `Update` 呼び出しごとに適用待ちの要求を最大 1 件だけ処理中の要求に移し、その内容を結果の処理が終わるまで変更不能として扱う

### `TrackerPacketGenerator`

役割:

- `TrackerFrame` を公式形式の `TrackerWrapperPacket` に変換する

最低限の責務:

- `uuid` / `source_name` の設定
- 内部単位から公式形式の単位への変換
- 複数のボールの出力
- 主対象のボールを先頭に配置
- `kicked_ball` の組み立て
- 対応機能の設定

### `TrackerCoordinator`

`Tracker.Core` 側の実行時の責務境界として置く。RuntimeHost は `RuntimeHostOperationLoop` から、DebugHost は `VisionReceiverService` から `TrackerCoordinator.ProcessPacket` を呼び、UI に依存しない共通の追跡処理を利用する。

役割:

- raw vision パケットを `ITrackerEngine` へ渡す
- `TrackerUpdateResult` に含まれる `CommittedFrames` を、順に状態の保存先と通知先へ反映する
- 設定プロファイルの変更時に追跡エンジンへ切替要求を渡す
- 必要に応じて UDP 配信を行う
- 送信先の切り替えや UI に表示する適用中の設定名の更新など、追跡エンジンの外部にある状態を反映する

境界規則:

- `TrackerCoordinator`、`ITrackerPacketPublisher`、`TrackerPublisherOptions`、`TrackedSnapshot`、`TrackedSnapshotStore` は `Tracker.Core` に置く
- `UdpTrackerPacketPublisher` は、UI に依存しない送信処理として `Tracker.Core` に置いてよい
- `Tracker.Core` の実行時処理のソースコードは `Tracker.DebugHost`、Blazor、診断処理やキャプチャーの書き込み・読み取り処理、`VisionPacketCaptureSession`、`TrackerRenderSnapshot`、`TrackerPacketSnapshotLog`、`TrackerSnapshotAlignmentLog` を参照しない
- 診断ファイルの保存、render snapshot の記録、対応付けの記録、キャプチャーに属する補助ファイルのファイルパスへの依存は、DebugHost 側の別処理として扱う。これらを `Tracker.Core` の周期処理へ入れない
- DebugHost の `VisionReceiverService` は、UDP のデコード、未加工入力の状態保存、キャプチャーの後に、`Tracker.Core` の `TrackerCoordinator.ProcessPacket` を呼ぶ接続用の処理とする
- DebugHost の診断設定の解決結果は `TrackerResolvedOptions` に残せるが、`Tracker.Core` の周期処理が必要とする設定は `TrackerRuntimeResolvedOptions` として、`Tracker.Core` に置ける構造に分離する

処理規則:

- `CommittedFrames` が複数件ある場合、古い順に全件を処理する
- UI 用 `TrackedSnapshotStore` には最後の `CommittedFrame` を残す
- official tracker packet は各 `CommittedFrame` ごとに生成する
- 通知先への通知は `EmittedEvents` の順序に従う
- `TrackerCoordinator` は同一の `TrackerUpdateResult` の `EmittedEvents` を先頭から一度だけ順に処理する。`ProfileSwitched` / `GeometryReset` の状態遷移・通知をその位置で行い、各 `WorldFrameCommitted` では対応する `CommittedFrame` の保存、公式形式のパケット生成・配信、observer 通知を続けて行う
- 設定プロファイルの切り替え要求を受けたら、`TrackerCoordinator` は要求内容を保持したまま次の `Update` に 1 回だけ渡す
- 未加工の入力パケットが来ていなくても適用待ちの要求がある場合は、`TrackerCoordinator` は観測入力を伴わない制御専用の `Update` を即時呼び出し、その要求を処理しなければならない
- 設定プロファイルの切り替え要求に伴う追跡エンジンの状態の消去や `ProfileSwitched` の発火順制御は `TrackerCoordinator` 側で再実装しない
- `TrackerCoordinator` は設定プロファイルの切り替え要求の受付、`Update` の呼び出し、`TrackerUpdateResult` の処理を同じ直列化区間で扱い、1 回の `Update` の処理中に、その処理中の要求を上書きしない
- `TrackerCoordinator` は設定プロファイルの切り替え要求を受け取った時点では、送信先や UI に表示する設定名を即時に反映しない
- `ProfileSwitched` を受け取った時点で、対応する `inFlightRequest` があれば、その要求の適用済み設定・publisher 設定・適用中の設定名を更新し、`TrackedSnapshotStore.SwitchActiveProfile` で active profile と最新結果を切り替え・消去する。`inFlightRequest` がなければ `SwitchActiveProfile` による active profile の切替・最新結果の消去だけを行い、publisher 設定は変更しない
- 通知先への `ProfileSwitched` の通知は、上記の状態更新と処理中の要求の解放が完了した後に行う
- `GeometryReset` を受け取った時点でも `TrackedSnapshotStore` の最新の追跡フレームと受信時刻を消去し、その消去完了後に `OnGeometryReset` を通知する
- 任意の `Update` 呼び出しの結果の処理が完了した直後に、適用待ちの要求がまだ残っていれば、`TrackerCoordinator` はその場で次の制御専用の `Update` を直ちに実行する。ユーザーが最終的に求める設定に到達するまで、この処理を繰り返す
- `TrackerCoordinator` は、ユーザーが最終的に求める設定のスナップショット、適用待ちの要求、処理中の要求、適用済み設定のスナップショットを別々に保持する。切り替え完了前の古い状態の出力と、新しい状態の表示を混在させない
- 対応する `inFlightRequest` がある切替では、新しい publisher 設定を適用した後に後続イベントを処理する。明示 `profileSwitchRequest` を渡し `inFlightRequest` がない経路では送信先は切り替わらないため、最初のパケットが必ず新しい送信先で送られるとは限らない

### `TrackedSnapshotStore`

`Tracker.Core` 側の実行時の状態を読み取るための保存先とする。DebugHost の UI と RuntimeHost の診断処理は、この保存先を介して最新の追跡フレーム、適用中の設定プロファイル、送信統計を読む。

最低限の内容:

- 最新 `TrackerFrame`
- 受信時刻
- 現在の設定プロファイルの名前
- 送信成功回数 / 失敗回数
- 設定プロファイルの切り替え直後に追跡結果が未確定であることを表す空の状態

実行時の設定プロファイルの選択操作の UI 規則:

- 追跡結果の詳細表示領域は、適用中の設定名の表示と、設定プロファイルの切り替えを要求する操作部を持つ
- 適用中の設定プロファイルの表示には、`TrackedSnapshotStore.ActiveProfileName` の値を使う
- 設定プロファイルの候補一覧は `TrackerOptions.Profiles` から作り、空なら現在の適用中の設定プロファイル 1 件だけを操作できない状態で表示する
- 設定プロファイルの切り替え要求 UI は `ProfileSwitched` 直後に最新の追跡フレームが消去されても操作不能にならないよう、追跡結果の有無とは独立して描画する
