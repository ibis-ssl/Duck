# イベントの検出と配信

[全体設計と目次](tracker-architecture-plan.md#実装方針)の詳細です。全体図の「イベント順に結果を反映」と、手前でイベントを検出する処理です。

## 概要と全体図上の担当範囲

`TrackerEngine.Update` が返したイベント列を順番に反映し、確定状態と条件成立時の派生通知を担当先へ渡す。イベントの生成条件と反映順を扱う。

共通図は[全体図](tracker-core-overview.dio.svg)です。次の作図では表の対象を目立たせ、前後の経路と他の処理も残したページ別図を追加します。予定名は引き継ぎ用で、まだ参照リンクを置きません。

| 図の対象 | 入口・出口とつながり | 次の図のファイル名（予定） |
| --- | --- | --- |
| `result`（イベント順に結果を反映／`TrackerCoordinator.DispatchResult`） → `reset`（初期化）／`store`（最新結果を保持）／`packet`（公式形式を生成・配信）／`notify`（登録先へ通知） | イベント順に確定結果を反映する入口と出力先を示し、イベント生成条件と反映順を詳述する。 | `tracker-architecture-events-scope.dio.svg` |

## イベントの処理順

全体図の「イベント順に結果を反映」の詳細。黄色は判定、青は処理、緑は終了を示す。条件の詳細は図の後の表を参照する。

![イベントを処理する流れ](tracker-core-event-dispatch.dio.svg)

| 図の処理・状態 | 担当クラスと関数 | 意味 |
| --- | --- | --- |
| `確定済みフレームを FrameNumber で索引化` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | 確定分を番号で索引化する。 |
| `EmittedEvents に 次のイベントがある？` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | 並べ替えず、イベント列の順番で読む。 |
| `終了｜DispatchResult から戻る` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | イベント列の末尾に達したら `DispatchResult` から戻る。 |
| `ProfileSwitched？` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | 設定切替イベントを判定する。 |
| `設定切替を反映して通知` | [`TrackerCoordinator.ApplyProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.ProfileSwitch.cs#L11)、[`TrackedSnapshotStore.SwitchActiveProfile`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L69)、[`TrackerCoordinator.NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | 設定を反映し、最新結果を消去してから `OnProfileSwitched` を通知する。 |
| `GeometryReset？` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | 形状初期化イベントを判定する。 |
| `最新結果を消去して通知` | [`TrackedSnapshotStore.ClearLatestFrame`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L57)、[`TrackerCoordinator.NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | 最新結果を消去してから `OnGeometryReset` を通知する。 |
| `WorldFrameCommitted で 対応フレームがある？` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11)、[`TrackerCoordinator.TryGetFrame`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L82) | 確定イベントと対応する確定結果の両方を確認する。 |
| `最新結果を保持 → 配信 → 通知` | [`TrackedSnapshotStore.UpdateLatestFrame`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L44)、[`TrackerCoordinator.PublishFrame`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L60)、[`TrackerCoordinator.NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | 保持、変換と配信、`OnWorldFrameCommitted` の順に処理する。 |
| `KickDetected で 対応フレームと KickedBall がある？` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L35-L41)、[`TrackerCoordinator.TryGetFrame`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L82-L94) | `DispatchResult` がイベント種別を判定し、`TryGetFrame` で番号を照合する。対応する確定結果があり、その `KickedBall` が `null` でなければ通知へ進む。 |
| `キックを通知` | [`TrackerCoordinator.NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | `OnKickDetected` を通知する。 |
| `ContactChanged で 対応フレームがある？` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L42-L48)、[`TrackerCoordinator.TryGetFrame`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L82-L94) | `DispatchResult` がイベント種別を判定し、`TryGetFrame` で番号を照合する。対応する確定結果があれば通知へ進む。 |
| `接触の変化を通知` | [`TrackerCoordinator.NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | `OnContactChanged` を通知する。 |
| `BallLeftField で 対応フレームと BallLeftField がある？` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L49-L55)、[`TrackerCoordinator.TryGetFrame`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L82-L94) | `DispatchResult` がイベント種別を判定し、`TryGetFrame` で番号を照合する。対応する確定結果があり、その `BallLeftField` が `null` でなければ通知へ進む。 |
| `場外退出を通知` | [`TrackerCoordinator.NotifyObservers`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L74) | `OnBallLeftField` を通知する。 |
| `このイベントの処理なし｜次へ` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | 種別が対象外、または必要な確定結果や状態がない場合は、このイベントの通知や配信を行わず、次のイベントの有無を調べる。 |
| `次のイベントに進む` | [`TrackerCoordinator.DispatchResult`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | 当該イベントの処理後、または処理条件の不成立後に、次のイベントの有無を調べる。 |
| `対応フレーム：TrackerCoordinator.TryGetFrame` | [`TrackerCoordinator.TryGetFrame`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L82) | `FrameNumber` が指定されていれば、その番号で確定済みの追跡フレームを検索する。 |

| 通知 | `DispatchResult` の処理 | 公式形式のパケット |
| --- | --- | --- |
| `ProfileSwitched` | `ApplyProfileSwitch` でイベントの設定名を適用する。設定名がなければ現在の設定名を使う。最新結果を消去して通知する。 | 生成しない |
| `GeometryReset` | `ClearLatestFrame` で最新結果を消去してから通知する。 | 生成しない |
| `WorldFrameCommitted` | 対応する確定済みの追跡フレームごとに `TrackedSnapshotStore` を更新、`PublishFrame`、`NotifyObservers` | 各確定済みの追跡フレームから生成 |
| `KickDetected` | 対応する追跡フレームがあり、`KickedBall` が `null` でない場合に `NotifyObservers` | 生成しない |
| `ContactChanged` | 対応する追跡フレームがあれば `NotifyObservers` | 生成しない |
| `BallLeftField` | 対応する追跡フレームがあり、`BallLeftField` が `null` でない場合に `NotifyObservers` | 生成しない |
| このイベントの処理なし | 種別が対象外、またはこのイベントの処理条件が成立しない。次のイベントの有無を調べる | 生成しない |
| イベント列の末尾 | 次のイベントがなく、`DispatchResult` から戻る | 生成しない |

- 確定が0件なら公式形式のパケットは生成しない。初期化通知があれば処理する。
- 複数件を確定した場合は、それぞれの `WorldFrameCommitted` を順番に処理する。

`PublishFrame` は `TrackerPacketGenerator` と `ITrackerPacketPublisher` を呼ぶ。実装の `UdpTrackerPacketPublisher` は [送信有効時のみ UDP へ送る](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L67-L81)。

`TrackedSnapshotStore` の参照先は [RuntimeHost の診断](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.RuntimeHost/RuntimeVisionDiagnosticsHttpService.cs#L61-L65) と [DebugHost の表示](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionLiveDisplaySnapshotProvider.cs#L36-L48)。`NotifyObservers` は登録済みの `ITrackerObserver` に通知する。例えば [DebugHost の登録](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Program.cs#L75-L86) がある。保存は最新状態の保持であり、記録ファイルの保存とは区別する。

追跡内部の入力受付から確定までの詳細は [追跡エンジンの詳細設計](tracker-core-engine-detail-design.md) を参照する。

## キック検出

確定した観測の組を [`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101) が処理し、主対象のボールと接触の状態からキックを判定する。判定と、検出済みキックの追跡は同じ `TrackerEngine` の次の処理で行う。

| 処理 | 入力 | 判定 | 出力 |
| --- | --- | --- | --- |
| 新規キックの検出 | 現在と直前の主対象ボール、現在と直前の接触状態、確定時刻、設定 | [`TryCreateKickEventState`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/Kick.cs#L70) が平面速度の閾値到達と直近の接触者を確認する。同一追跡 ID の直前速度が閾値以上なら再検出しない。対応する直前状態がなければ直前速度は 0 とする。[`SelectRecentContact`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/Kick.cs#L129) は 200 ms 以内の最新の接触者を選ぶ。 | `KickEventState` と新規検出。開始位置・時刻、初速度、接触したロボット ID、種別を格納し、`CommitGroup` が `KickDetected` を追加する。 |
| 検出済みキックの追跡と停止判定 | 保持中のキックと現在の主対象ボール | [`UpdateKickState`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/Kick.cs#L11) は新規検出がない場合、同じ追跡 ID を追う。平面速度が 400 mm/s 未満の状態が連続 2 組に達すると停止とする。主対象なし、または ID が違う場合は状態を解除する。 | 新規の `KickDetected` は発生しない。停止時には位置と時刻を記録し、`IsStillMoving` を偽にする。公式形式の `kicked_ball` は移動中のみ出力する。 |

例えば、同じボールの平面速度が 600 mm/s から 900 mm/s に上がり、100 ms 前に接触者が記録されていれば、既定閾値 800 mm/s に達して新規通知が出る。次の組も 900 mm/s なら、同じキックの追跡が続く。350 mm/s が 2 組続くと停止を記録する。

[`IsChipKick`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/Kick.cs#L147) は高さ `ZMm` または上向き速度 `VZMmPerS` を `ChipHeightThresholdMm` の数値と比較し、どちらかが閾値以上なら `chip`、それ以外は `flat` とする。停止位置と時刻は停止判定時の状態から記録する。

## ボール接触

[`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L157-L176) は、確定する観測の組ごとに主対象のボール `primaryBall` を選ぶ。[`TrackerEngine.CreateBallContactState`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Engine/TrackerEngine/Contact.cs#L11-L61) は、同じ組で観測された出力対象のロボットから、主対象のボールとの平面距離がロボット半径とボール半径と余白の合計以下のものを接触候補にする。候補は距離、チーム、ロボット ID の順に比較し、先頭を選ぶ。

現在の接触と最終接触者は別に保持する。候補がいれば両方を更新する。候補がいなければ現在の接触はなしとし、同じボールの直前の接触状態から最終接触者のチーム・ロボット ID と接触時刻を引き継ぐ。引き継ぐ状態がなければ接触状態は生成しない。

## ボールのフィールド外退出

[`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L157-L176) は、確定する観測の組ごとに `primaryBall` だけを場外判定へ渡す。[`TrackerEngine.CreateBallLeftFieldState`](https://github.com/ibis-ssl/Duck/blob/a02d31eda59250e6bc53ec79ca017a72b168703b/Tracker/Tracker.Core/Engine/TrackerEngine/BallLeftField.cs#L11-L35) は、現在のフィールド寸法とボール中心を比較する。主対象とフィールド形状がそろい、中心がフィールド境界の外にある場合に場外状態を作る。同じボールの直前の場外状態があれば、それを引き継ぐ。

場外状態には、退出位置と時刻の推定値、および境界種別を格納する。境界種別はタッチライン、ゴールライン、ゴール内部を区別する。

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

通知先は同期的に呼び出す。`TrackerEngine` はイベント列を返し、`TrackerCoordinator.DispatchResult` がその順に observer へ通知する。
