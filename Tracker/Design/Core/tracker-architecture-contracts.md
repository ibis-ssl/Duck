# 内部状態と公開契約

[全体設計と目次](tracker-architecture-plan.md#実装方針)の詳細です。追跡処理が返す状態・通知と、結果を公開するクラス境界です。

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
- フィールド形状のスナップショット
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

### 入力から確定・初期化までの例

全体設計の「追跡を更新」から「イベント順に結果を反映」へ移る箇所を示す。

![観測の保留・確定と初期化](tracker-architecture-contracts.dio.svg)

| 図の処理・状態 | 担当クラスと関数 | 意味 |
| --- | --- | --- |
| `SSL_WrapperPacket.Detection` | 状態・入力・出力 | 受け取る検出情報の例。 |
| `観測を保留 〔TrackerEngine.Update〕` | [`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 観測を時刻順の確定処理まで保持する。 |
| `通常の観測入力  2.000 s` | 状態・入力・出力 | 確定境界を前に進める後続観測。 |
| `設定切替要求 または 形状の大幅変更` | 状態・入力・出力 | 旧状態を破棄する入力の条件。 |
| `確定可能な組を処理` | [`TrackerEngine.FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11)、[`CommitGroup`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101) | 確定対象の各組を順に処理する。 |
| `旧観測と追跡状態を消去` | [`ClearPendingStateAndAdvanceLateCutoff`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L64) | 旧状態を消去し、破棄した観測の終端を遅延境界に反映する。 |
| `A・B の組と 1.060 s の組を CommittedFrames へ` | 状態・入力・出力 | 確定結果と対応するイベントを返す。 |
| `ProfileSwitched または GeometryReset` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11)、[`TrackedSnapshotStore.SwitchActiveProfile`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L69)、[`TrackedSnapshotStore.ClearLatestFrame`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L57) | 切替または形状更新で最新追跡結果を空にする。 |

観測の例では、`MergeWindowNs` を 20,000,000、`ReorderWindowNs` を 50,000,000 とする。1.000 s と 1.015 s の観測が `pendingDetections` に入り、1.060 s の入力後の確定境界は 1.010 s となる。先頭の組の終端 1.020 s が境界より後のため `CommittedFrames` は 0 件である。2.000 s の入力で境界が 1.950 s に進むと、1.000 s と 1.015 s の組、次に 1.060 s の組が確定し、`WorldFrameCommitted` が確定ごとに入る。2.000 s の観測は保留する。[時系列の具体例](tracker-core-engine-detail-design.md#時系列の処理)で各組を確認できる。

確定前に設定切替や形状の大幅変更が成立した場合、旧 `pendingDetections` を消去し、旧観測からの確定を防ぐ。公開側では `ProfileSwitched` による `SwitchActiveProfile`、または `GeometryReset` による `ClearLatestFrame` が最新結果を解除する。


### `ITrackerEngine`

役割:

- raw vision を 1 件受け取り、観測時刻で並べ替えたうえで内部の追跡状態を進める
- 確定したフィールド全体の追跡フレームとトラッカーの通知を、出力順で返す
- フィールド形状更新だけのパケットでも内部状態を壊さない

最低限の入力:

- `SSL_WrapperPacket?`
  - 検出情報 / フィールド形状を含む通常入力では必須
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
- 最新のフィールド形状
- 追跡フレームの採番用カウンター
- 現在の設定プロファイル
- 現在有効なキック・接触・場外退出に関する情報

`ITrackerEngine` の初期版契約は「パケットを受けるたびに直ちに 1 件の追跡結果を出す」ではなく、バッファに積んだうえで確定可能な観測時刻群だけを順に確定処理する方式とする。

`TrackerUpdateResult` の返却規則:

- 検出情報を含まない入力では `CommittedFrames` が 0 件でもよい
- `ReorderWindow` をまたいで複数の集合が確定した入力では `CommittedFrames` が複数件でもよい
- `TrackerCoordinator` は `CommittedFrames` を先頭から順に処理し、中間の追跡フレームを捨てない
- `TrackerCoordinator` は `CommittedFrames` が 0 件で `ProfileSwitched` / `GeometryReset` も無い入力ではパケット配信、追跡結果の表示更新、`WorldFrameCommitted` 通知を行わない
- `ProfileSwitched` / `GeometryReset` があり、確定済みの追跡フレームが 0 件の場合は、対応する状態の消去と UI・保存状態の更新だけを行ってよい
- 観測入力を伴わない制御専用の入力でも設定変更要求を処理できる。その場合、`CommittedFrames` は 0 件でも、`ProfileSwitched` などの通知だけを返してよい
- 設定プロファイルの切り替え要求を受けたときの設定プロファイルの適用、消去、設定差し替え、`ProfileSwitched` 通知は `ITrackerEngine` の責務とする
- `TrackerCoordinator` は追跡エンジンの状態を直接消去せず、切替要求を次の `Update` 呼び出しへ渡すだけにする
- `ITrackerEngine` は `Update` の先頭で切替要求を消費し、以後のフィールド形状 / 検出情報処理を新しい設定プロファイルで実行する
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

`Tracker.Core` 側の実行時の責務境界として置く。`RUNTIME-HOST-005` では新規の `Tracker.RuntimeHost` プロジェクトは作らず、将来の RuntimeHost から再利用できる、UI に依存しない共通の周期処理を `Tracker.Core` に抽出する。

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
- `TrackerCoordinator` は同一の `TrackerUpdateResult` を反映する際、まず `ProfileSwitched` / `GeometryReset` に対応する自身の状態遷移を `EmittedEvents` 順に適用する。その完了後に、`WorldFrameCommitted` と対応する `CommittedFrame`・公式形式のパケットを処理する
- 設定プロファイルの切り替え要求を受けたら、`TrackerCoordinator` は要求内容を保持したまま次の `Update` に 1 回だけ渡す
- 未加工の入力パケットが来ていなくても適用待ちの要求がある場合は、`TrackerCoordinator` は観測入力を伴わない制御専用の `Update` を即時呼び出し、その要求を処理しなければならない
- 設定プロファイルの切り替え要求に伴う追跡エンジンの状態の消去や `ProfileSwitched` の発火順制御は `TrackerCoordinator` 側で再実装しない
- `TrackerCoordinator` は設定プロファイルの切り替え要求の受付、`Update` の呼び出し、`TrackerUpdateResult` の処理を同じ直列化区間で扱い、1 回の `Update` の処理中に、その処理中の要求を上書きしない
- `TrackerCoordinator` は設定プロファイルの切り替え要求を受け取った時点では、送信先や UI に表示する設定名を即時に反映しない
- `ProfileSwitched` を受け取った時点で、その処理中の要求に対応する適用済み設定のスナップショット、送信先、適用中の設定名の表示、`TrackedSnapshotStore` の現在の設定名を先に更新する。その後、`TrackedSnapshotStore` の最新の追跡フレームと受信時刻を消去する
- 通知先への `ProfileSwitched` の通知は、上記の状態更新と処理中の要求の解放が完了した後に行う
- `GeometryReset` を受け取った時点でも `TrackedSnapshotStore` の最新の追跡フレームと受信時刻を消去し、その消去完了後に `OnGeometryReset` を通知する
- 任意の `Update` 呼び出しの結果の処理が完了した直後に、適用待ちの要求がまだ残っていれば、`TrackerCoordinator` はその場で次の制御専用の `Update` を直ちに実行する。ユーザーが最終的に求める設定に到達するまで、この処理を繰り返す
- `TrackerCoordinator` は、ユーザーが最終的に求める設定のスナップショット、適用待ちの要求、処理中の要求、適用済み設定のスナップショットを別々に保持する。切り替え完了前の古い状態の出力と、新しい状態の表示を混在させない
- これにより、設定プロファイルの切り替え後の最初の公式形式のパケットと `WorldFrameCommitted` は、必ず新しい送信先と適用中の設定プロファイルの下で処理される

### `TrackedSnapshotStore`

`Tracker.Core` 側の実行時の状態を読み取るための保存先とする。DebugHost の UI と将来の RuntimeHost は、この保存先を介して最新の追跡フレーム、適用中の設定プロファイル、送信統計を読む。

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
