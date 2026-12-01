# イベントの検出と配信

[全体設計と目次](tracker-architecture-plan.md#実装方針)の詳細です。全体図の「イベント順に結果を反映」と、手前でイベントを検出する処理です。

## イベントの処理順

全体図の「イベント順に結果を反映」の詳細。黄色は判定、青は処理、緑は終了を示す。条件の詳細は図の後の表を参照する。

![イベントを処理する流れ](tracker-core-event-dispatch.dio.svg)

| 図の処理名 | 関数名 | 処理の意味 |
| --- | --- | --- |
| 確定済み追跡結果を整理／次のイベント | [`DispatchResult`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | `FrameNumber` で結果を引けるようにし、イベント列を順に読む。 |
| 初期化通知 | [`DispatchResult`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11)、[`NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | 選択した設定を適用するか、最新結果を消去して通知する。 |
| 追跡結果の確定 | [`DispatchResult`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11)、[`PublishFrame`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L60)、[`NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | 対応する追跡結果があるとき、保持して配信し、通知する。 |
| キック・接触・場外 | [`DispatchResult`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11)、[`NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | 下表に示す条件を満たしたイベントを登録先に通知する。 |

| 通知 | `DispatchResult` の処理 | 公式形式のパケット |
| --- | --- | --- |
| `ProfileSwitched` / `GeometryReset` | 設定適用または最新状態の消去、`NotifyObservers` | 生成しない |
| `WorldFrameCommitted` | 対応する確定済みの追跡フレームごとに `TrackedSnapshotStore` を更新、`PublishFrame`、`NotifyObservers` | 各確定済みの追跡フレームから生成 |
| `KickDetected` | 対応する追跡フレームがあり、`KickedBall` が `null` でない場合に `NotifyObservers` | 生成しない |
| `ContactChanged` | 対応する追跡フレームがあれば `NotifyObservers` | 生成しない |
| `BallLeftField` | 対応する追跡フレームがあり、`BallLeftField` が `null` でない場合に `NotifyObservers` | 生成しない |
| 通知なし／処理終了 | 結果を返す | 新たに生成しない |

- 確定が0件なら公式形式のパケットは生成しない。初期化通知があれば処理する。
- 複数件を確定した場合は、それぞれの `WorldFrameCommitted` を順番に処理する。

`PublishFrame` は `TrackerPacketGenerator` と `ITrackerPacketPublisher` を呼ぶ。実装の `UdpTrackerPacketPublisher` は [送信有効時のみ UDP へ送る](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L67-L81)。

`TrackedSnapshotStore` の参照先は [RuntimeHost の診断](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.RuntimeHost/RuntimeVisionDiagnosticsHttpService.cs#L61-L65) と [DebugHost の表示](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionLiveDisplaySnapshotProvider.cs#L36-L48)。`NotifyObservers` は登録済みの `ITrackerObserver` に通知する。例えば [DebugHost の登録](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Program.cs#L75-L86) がある。保存は最新状態の保持であり、記録ファイルの保存とは区別する。

追跡内部の入力受付から確定までの詳細は [追跡エンジンの詳細設計](tracker-core-engine-detail-design.md) を参照する。

## キック検出

キックは自動レフェリーに重要なので初期版から入れる。TIGERs の `BallFilterPreprocessor` のように、ボールの主追跡から分離した前処理段で扱う。

候補条件:

- ボール速度が短時間で閾値以上に増加した
- 増加直前に近傍ロボットの接触候補がある
- ボール進行方向とロボット前方がある程度整合する

処理方針:

- 早期検出系と安定検出系の 2 系統を持てる構造にする
- 推定結果がある場合はそちらを優先する
- キック検出後は平面キック・浮き球キックの推定器へ流す

初期版の最小実装:

- 1 本の判定器から開始してよい
- ただし構造は 2 系統へ増やせる形にしておく

出力:

- キックしたロボットの ID
- キック開始時刻
- 開始位置 / 初速度
- 平面キック・浮き球キック候補
- 停止予測があれば停止時刻 / 停止位置

`kicked_ball` の寿命規則:

- 公式の通信形式には、キック済みでボールが動き続けている間だけ出力する
- 継続中のキックは、対応するボールの平面速度が `KickStillMovingSpeedThreshold` を下回る状態が `KickStillMovingGraceFrames` 続いたら消去する
- 対応するボールの追跡状態が削除された場合、または `BallInvisibleTimeout` を超えて見えなくなった場合も消去する
- 別のキックが確定した場合は古いキックを置き換える

平面キックと浮き球キックは次で近似判定する。

- `vz` または `z` 上昇が閾値以上なら浮き球キック候補
- それ以外は平面キック候補

## ボール接触

接触は専用状態として保持する。TIGERs の `BotBallContactAutoRefCalc` と同様に、「現在接触中」と「最終接触者」を分ける。

- ロボット半径 + ボール半径 + 余白に入ったら接触候補
- 方向整合や相対速度で誤判定を減らす
- 現在接触中と最終接触者を分けて保持する

出力規則:

- 現在接触中がいなければ、直前のキック情報も使って最終接触者を維持する
- 複数候補がある場合は距離と進行方向で優先順位を付ける

## ボールのフィールド外退出

フィールド形状の線分群またはフィールド寸法を使って判定する。TIGERs の `BallLeftFieldAutoRefCalc` と同じく、フィールド全体の状態から、ボールが場外へ出た位置とフィールド内外の状態を作る。

- ボール中心がフィールドの内側から外へ出た時刻を記録する
- 横切った線分種別を持つ
  - タッチライン
  - ゴールライン
  - ゴール内部
- 複数のボールがある場合も各ボール追跡状態ごとに判定する

ゴールの判定では、次の状態を分けて保持する。

- ゴール開口部を通ってゴール内部に入ったか
- 単にゴールラインを横切っただけか

## 競技規則の判定との連携

自動レフェリーなどの競技規則の判定側は、未加工の入力パケットや camera-local track を直接読むのではなく、確定済みのフィールド全体の状態を表すスナップショットとキックや接触などの通知を読む前提とする。

競技規則の判定側へ渡す基本要素:

- 最新 `TrackerFrame`
- 必要に応じた、直近数件の追跡フレームの履歴
- キックや接触などの通知
  - `WorldFrameCommitted`
  - `KickDetected`
  - `ContactChanged`
  - `BallLeftField`
  - `ProfileSwitched`
  - `GeometryReset`

設計方針:

- 競技規則の判定処理ごとに、通知を受け取る処理を持てる構造にする
- 通知を受け取る処理は raw vision パケットを直接購読しない
- 通知を受け取る処理は `TrackerFrame` と、`TrackerEvent` で表すキックや接触などの通知を入力にする
- キック / 接触 / ボールの場外退出の計算はトラッカー側で担当し、競技規則の判定側で同じ計算を重複させない
- 競技規則を判定する順序に依存しないよう、トラッカーで確定した順に通知する
- 競技規則の判定処理が追加されても、追跡処理の中核となる数値処理へ影響しない責務境界を保つ

通知順は次で固定する。

1. 状態の消去や意味の切替を伴う通知
   - `ProfileSwitched`
   - `GeometryReset`
2. 追跡フレームの本体
   - `WorldFrameCommitted`
3. その追跡フレームに従属する派生通知
   - `KickDetected`
   - `ContactChanged`
   - `BallLeftField`

同一段階内の並びは `TrackerUpdateResult.EmittedEvents` に格納された順を正とする。

最小限の公開 API の考え方:

- `ITrackerObserver`
  - `OnProfileSwitched(string profileName)`
  - `OnGeometryReset()`
  - `OnWorldFrameCommitted(TrackerFrame frame)`
  - `OnKickDetected(KickEventState kick, TrackerFrame frame)`
  - `OnContactChanged(TrackerFrame frame)`
  - `OnBallLeftField(BallLeftFieldState state, TrackerFrame frame)`

初期版では、通知先を同期的に呼び出す方式でよい。将来、非同期配信や通知を中継する仕組みへ差し替えられるよう、`TrackerEngine` 本体から通知の配信処理を分離できる余地を残す。
