# 入力・出力と通信経路

[全体設計と目次](../tracker-architecture-plan.md#実装方針)の詳細です。全体図の「検出情報を受け取る」と「結果を配信する」に対応します。

## 概要と全体図上の担当範囲

ホストの入力から追跡結果の保持・公式形式の配信・通知までを扱う。受信源と後続処理の境界、記録と配信の担当を分ける。

![全体図上の担当範囲（入力・出力と通信経路）](../Figures/tracker-architecture-io-scope.dio.svg)

現在の製品では RuntimeHost がビジョンを受信し、[ER-Force 方式で機体・球を追跡して周期配信](../../RuntimeHost/tracker-publication-modes.md#受信から公開まで)します。DebugHost は受信したビジョンと公式の追跡結果を表示・収録します。本書の入力バッファ、確定通知、DebugHost 内での追跡の図は、旧経路の設計記録です。

## 実装詳細

### 入力する通信データ

トラッカーが直接扱う入力の型は次の通り。

- `SSL_WrapperPacket`
  - raw vision を含む UDP パケットの受信データ全体
  - `Detection` と `Geometry` を内包する最上位パケット
- `SSL_DetectionFrame`
  - カメラ単位の検出情報
  - 主に `FrameNumber`, `TCapture`, `TSent`, `CameraId`, `Balls`, `RobotsYellow`, `RobotsBlue`
- `SSL_DetectionBall`
  - ボール観測
  - 主に `X`, `Y`, `Z`, `Confidence`, `Area`
- `SSL_DetectionRobot`
  - ロボット観測
  - 主に `RobotId`, `X`, `Y`, `Orientation`, `Confidence`, `Height`
- `SSL_GeometryData`
  - フィールド形状全体
  - `Field` を保持し、必要に応じてカメラの校正情報は診断表示へ回す
- `SSL_GeometryFieldSize`
  - フィールド寸法と線分 / 円弧情報
  - 主に `FieldLength`, `FieldWidth`, `GoalWidth`, `GoalDepth`, `BoundaryWidth`, `BoundaryWidthGoalLine`, `PenaltyAreaDepth`, `PenaltyAreaWidth`, `CenterCircleRadius`, `LineThickness`, `FieldLines`, `FieldArcs`

## 外部出力

### 公式形式の出力

初期版の外部配信は official tracker proto に限定する。

- `TrackerWrapperPacket`
  - `uuid`
  - `source_name`
  - `tracked_frame`
- `TrackedFrame`
  - `frame_number`
  - `timestamp`
  - `balls`
  - `robots`
  - `kicked_ball`
  - `capabilities`

初期版で出力する対応機能は次の通り。

- `CAPABILITY_DETECT_KICKED_BALLS`
- `CAPABILITY_DETECT_FLYING_BALLS`
- `CAPABILITY_DETECT_MULTIPLE_BALLS`

### キャプチャーと再生の責務境界

`Tracker.Core` は `SSL_WrapperPacket` を入力として追跡し、内部状態から公式形式の `TrackerWrapperPacket` を生成して、注入された publisher に渡す。入力の UDP 受信やファイル記録、比較ログの保存・再生はホスト側の責務である。

`Tracker.DebugHost` の受信パケット収録と CaptureOn 比較ログは [DebugHost / CLI / UI 詳細設計](../../DebugHost/debug-host-cli-ui-detail-design.md) を参照する。`Tracker.RuntimeHost` の試合録画は、1 試合を 1 本の MCAP に記録する契約であり、保存・通常再生・再計算の詳細は [試合録画と通常再生の設計](../../DebugHost/match-recording-design.md#通常再生と再計算) を参照する。AppHost から起動する比較試験の設計は [トラッカー比較デバッグ設計](../../Testing/tracker-comparison-debug-design.md) を参照する。ホストごとの記録形式や再生規則は本書で重複定義しない。

### 内部出力

公式の通信形式だけでは自動レフェリーに必要な情報が不足するため、`Tracker.Core` はより豊かな内部の追跡フレームを持つ。

- `TrackerFrame`
- `TrackedBallState`
- `TrackedRobotState`
- `KickEventState`
- `BallContactState`
- `BallLeftFieldState`
- `TrackerFrameMetadata`

## 入出力詳細

### 入力パケットの扱い

`SSL_WrapperPacket` の扱いは 3 種に分ける。

1. 検出情報のみを含むパケット
2. フィールド形状のみを含むパケット
3. 検出情報とフィールド形状の両方を含むパケット

これに加えて、`TrackerCoordinator` から追跡エンジンへ、観測入力を伴わずに設定変更要求だけを渡す、制御専用の `Update` 呼び出しを許可する。

処理規則:

- フィールド形状があれば、まずフィールド形状のスナップショットを更新する
- 検出情報があれば、`TCapture` を第 1 優先、`TSent` を第 2 優先の観測時刻として未処理の入力バッファに積む
- 未処理の入力バッファは、観測時刻、カメラ ID、観測フレームの番号の順で安定して並べ替え、処理する
- 最新に見えた観測時刻から `ReorderWindow` を越えた検出情報の集合を確定処理対象にする
- 検出情報の確定処理時は、その時点のフィールド形状のスナップショットを参照しつつ追跡処理を進める
- 検出情報がないパケットでは `frame_number` を無理に進めない
- すでに確定処理済みの観測時刻より古い遅れて到着したパケットは診断に記録し、状態更新には使わない
- フィールド形状が[初期化条件](#フィールド形状の扱い)を満たした場合、未処理の入力バッファに残った旧形状の検出情報は確定処理せず破棄する
- 観測入力を伴わない制御専用の `Update` では検出情報 / フィールド形状を追加せず、適用待ちの要求の消費と通知生成だけを行う

### 複数のカメラの時系列契約

既存 `VisionReceiverService` は UDP 到着順でパケットを渡すが、トラッカーは到着順に依存しないよう次を守る。

- `ReorderWindow`
  - パケットを並べ替えるための猶予時間
  - 設定値として外部から指定できるようにする
- `MergeWindow`
  - 同じフィールド全体の追跡フレームに統合してよい、カメラ間の時刻差の上限
  - 設定値として外部から指定できるようにする
- 1 つのフィールド全体の追跡フレームは「基準とする観測時刻から `MergeWindow` 以内のカメラごとの状態」のみを使って構成する
- フィールド全体の追跡フレームは観測時刻の昇順で確定し、同時刻の場合はカメラ ID の昇順で順序を安定させる
- `frame_number` は確定処理されたフィールド全体の追跡フレームごとに 1 ずつ進める
- フィールド形状だけを含むパケットは追跡フレームを進めないが、次に確定処理される追跡フレームから新フィールド形状を参照できる
- 観測時刻の基準は検出データの Unix 時刻であり、受信時刻は統合順序の決定に使わない

### 出力パケットの並び順

`TrackedFrame` の出力規則は次とする。

- `Balls[0]` は主対象のボール
- `Balls[1..]` は secondary ball（主対象以外で追跡を続けるボール）
- `Robots` はチームと ID で安定順を持たせる
- `Capabilities` は毎回同じ順で出す

補助対象のボールの安定順は次で固定する。

- 主対象を除いた残りを `visibility desc`、`last_visible_timestamp_ns desc`、`internal_track_id asc` の順で整列する
- `internal_track_id` は追跡エンジンの内部で単調増加の採番とし、状態の初期化時のみ採番を初期化してよい

### フィールド形状の扱い

フィールド形状は次の 2 つの用途を持つ。

1. 追跡時のフィールド内外判定
2. UI の表示と、自動レフェリー向けの付随情報の計算

初回は受信した形状を保存し、追跡状態を維持する。2回目以降は、保存済みの形状と比較し、[設定設計の初期化条件](https://github.com/ibis-ssl/Duck/blob/main/Tracker/Design/Core/Details/tracker-architecture-settings.md#フィールド寸法による初期化)を満たすときだけ追跡状態を初期化する。フィールドとゴールの寸法がすべて同じなら、しきい値が 0 mm でも初期化しない。

判定の後、初期化の有無にかかわらず、今回の形状を保存する。

[契約テストの例](https://github.com/ibis-ssl/Duck/blob/62240b0342d57f5dcf18dec338b1ed98c3675589/Tracker/Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs#L133-L177)では、フィールドを 9000 × 6000 mm のまま、ゴール幅を 1800 → 2000 mm、奥行きを 180 → 240 mm に変更する。フィールドの長さ・幅のしきい値がどちらも 500 mm でも、この更新で初期化する。

現行の周期配信では、寸法変化で候補・未適用の観測・校正を初期化し、後続の受信入力を新しい世代に登録する。[形状更新時の処理](../../RuntimeHost/tracker-publication-modes.md#時計欠測geometry)を参照。以下は旧経路の初期化時の扱い。

- `ClearPendingStateAndAdvanceLateCutoff` は各カメラのボール・ロボットの追跡状態、ボールの接触・場外退出・統合後の識別状態、継続中のキック、直前の主対象のボールを消去する。ボール追跡 ID の採番とキック停止判定の回数も初期化する
- `TrackerCoordinator` は `GeometryReset` を受け、保存中の最新の `TrackerFrame` と受信時刻を消去する
- 未処理の入力バッファを消去し、旧形状の未確定の検出情報を次の追跡フレームへ持ち越さない
- `frame_number` と実行中のトラッカーの識別情報は維持する

## データの流れ

### 入力から公開までの経路

この図と対応表は、DebugHost が受信から追跡・公開まで担っていた時点の実装を示す。現行の追跡・公開は RuntimeHost が担う。

![入力の受信、制御要求、確定結果の公開](../Figures/tracker-architecture-io.dio.svg)

青は処理、黄は判定、緑は入力またはこの経路の終了を示します。

| 図の処理・状態 | 担当クラスと関数 | 意味 |
| --- | --- | --- |
| `外部入力｜SSL-Vision UDP` | 状態・入力・出力 | SSL-Vision の受信元。 |
| `UDP 受信` | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L65) | UDP パケットの受信バイト列を受け取る。 |
| `収録が有効なら受信バイト列を記録` | [`VisionPacketCaptureWriter.Capture`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionPacketCaptureWriter.cs#L33-L60) | 受信直後に呼び出し、収録が有効なときはデコード前のデータをファイルへ書く。 |
| `受信バイト列をデコード` | [`VisionReceiverService.DecodeDatagram`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L154-L170) | 受信バイト列を `SSL_WrapperPacket` に変換する。 |
| `デコード成功？` | [`VisionReceiverService.DecodeDatagram`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L154-L170)、[`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L120-L130) | 成功した場合だけ入力を保持する。失敗した場合は診断に記録し、この入力を終了する。 |
| `この入力を終了（デコード失敗）` | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L121-L127) | 保持や追跡に進まず、次の受信へ移る。 |
| `デコードできた入力をメモリーに反映` | [`VisionPacketStore.StorePacket`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionPacketStore.cs#L56) | 検出、形状、または両方を持つ `SSL_WrapperPacket` を診断や表示用に保持する。 |
| `追跡が有効？` | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L128-L131) | 入力を保持した後、追跡が有効な場合だけ追跡処理に渡す。 |
| `この入力を終了（追跡無効）` | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L128-L131) | 表示用の入力を保持した状態で次の受信へ移る。 |
| `受信入力を追跡へ渡す` | [`TrackerCoordinator.ProcessPacket`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L51) | デコード済みの入力を追跡処理へ渡す。 |
| `制御入力｜設定切替要求（観測なし）` | 状態・入力・出力 | 観測パケットを伴わない設定変更要求。 |
| `設定切替を要求` | [`TrackerCoordinator.RequestProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L65) | 設定変更要求を渡し、必要なら制御専用の更新を行う。解決済み設定と上書き値の両方が現在の要求値と同じで、適用待ちの要求も処理中の要求もなければ、要求を追加せず戻る。更新中に受け付けた要求は適用待ちに置く。図は要求が更新に渡される場合を示す。 |
| `追跡処理｜観測入力 または 制御専用 Update` | [`TrackerCoordinator.ExecuteUpdates`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L100)、[`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 観測入力または制御専用で更新を行う。 |
| `返されたイベントを順に処理` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | 確定件数と独立にイベント列を順に処理する。 |
| `このイベントは対応フレームのある WorldFrameCommitted？` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L26-L34)、[`TrackerCoordinator.TryGetFrame`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L82-L94) | イベント種別と、番号に対応する確定済みの追跡フレームがそろえば公開処理へ進む。 |
| `このイベントから公式形式は生成しない` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L15-L56) | 種別に応じて処理し、次のイベントへ進む。確定 0 件でも初期化イベントは処理する。 |
| `最新結果をメモリーに保持（診断・表示）` | [`TrackedSnapshotStore.UpdateLatestFrame`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L44) | 確定分ごとに最新結果をメモリに保持する。 |
| `公式形式を生成して送信処理へ渡す` | [`TrackerCoordinator.PublishFrame`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L60-L72)、[`TrackerPacketGenerator.Generate`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L39) | 確定結果を公式形式へ変換し、送信処理を呼び出す。 |
| `UDP 送信が有効？` | [`UdpTrackerPacketPublisher.Publish`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L70-L77) | 有効なら UDP 送信へ進む。無効なら送信処理から戻り、確定イベントの通知へ進む。 |
| `UDP マルチキャストへ送信` | [`UdpTrackerPacketPublisher.Publish`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L79-L81) | `TrackerWrapperPacket` を外部の受信先へ送る。送信処理の後は確定イベントの通知へ進む。 |
| `確定イベントを登録先へ通知` | [`TrackerCoordinator.NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74-L80)、[`ITrackerObserver`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/ITrackerObserver.cs#L18-L21) | 最新結果の保持と公式形式の生成・送信処理の後に `OnWorldFrameCommitted` を通知する。 |
| `次のイベントへ（列末尾なら結果処理を終了）` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L15-L17) | イベントごとの処理を繰り返し、列を読み終えたら戻る。 |

初期化や派生イベントの条件と通知順は [イベントの処理順](tracker-architecture-events.md#イベントの処理順) を参照する。収録ファイルと最新結果の保持先は [キャプチャーと再生の責務境界](#キャプチャーと再生の責務境界) に示す。

### 公式形式への変換

![公式形式への単位変換例](../Figures/tracker-packet-conversion.dio.svg)

| 処理 | 実装関数 | 責務 |
| --- | --- | --- |
| 公式形式への変換 | [`TrackerPacketGenerator.Generate`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L39) | 確定済みの追跡フレームから公式形式を生成し、観測時刻・位置・速度の単位を変換する。 |

図は単位変換の数値例であり、ボールやロボット、キックの個別処理順を示すものではない。

`TrackerPacketGenerator.Generate` は確定済みの `TrackerFrame` を受け取り、観測時刻を使う。次はソースコードの抜粋（[該当箇所](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L41-L45)）。

```csharp
Timestamp = ToSeconds(frame.DataTimestampNs),
```

#### 時刻・位置・速度の変換例

次の例は既存の単位変換テスト（[該当箇所](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerPacketGeneratorContractTests.cs#L86-L114)）の入力と期待値であり、実測値ではない。入力のボールは 1 個で、内部追跡 ID と primary ball の指定はともに 10。

| 項目 | 入力 | 期待する出力 |
| --- | --- | --- |
| `DataTimestampNs` | 12,500,000,000 ns | `timestamp` = 12.5 s |
| ボール位置 | (1200, -3400, 150) mm | (1.2, -3.4, 0.15) m |
| ボール速度 | (2500, -1250, 300) mm/s | (2.5, -1.25, 0.3) m/s |
| primary ball | ID 10 | `Balls[0]` に配置 |

| 処理 | 条件 | 期待する結果 |
| --- | --- | --- |
| `TrackerEngine.Update` | 確定可能な観測の組なし | `CommittedFrames` は空 |
| `TrackerPacketGenerator.Generate` | 確定した `TrackerFrame` | 観測時刻と内部単位を公式形式に変換 |
| `TrackerPacketGenerator.Generate` | `KickedBall.IsStillMoving` が `true` | `kicked_ball` を出力 |
| `TrackerPacketGenerator.Generate` | `KickedBall` が `null` または停止 | `kicked_ball` を出力しない |

### 受信から配信まで

受信、収録、デコード、追跡、配信の順序は [入力から公開までの経路](#入力から公開までの経路) を参照する。UI は未加工入力のスナップショットまたは追跡スナップショットをボタンで切り替えて描画する。

比較用に受け取った外部トラッカーのパケットは、この追跡入力の経路には流さない。
