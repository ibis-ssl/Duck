# `Tracker.Core` 追跡エンジンの詳細設計

本書で raw vision は SSL-Vision の検出情報を指す。カメラの画像や動画そのものではない。

## 目的

`TRACKER-033` で `Tracker.Core` の巨大ファイルを責務別に分割し、主要なクラス、プロパティ、メソッドに日本語コメントを追加できるように、追跡エンジンの分割境界、実行順序、挙動維持の確認観点を固定する。

この設計は保守性改善の詳細設計であり、`TRACKER-033` ではトラッカーの追跡挙動、公開契約、通信形式での出力、設定値の意味を変更しない。

## 対象範囲

- `Tracker/Tracker.Core/Engine/` と `Tracker/Tracker.Core/Configuration/` — 公開契約、追跡エンジン、設定
- `Tracker/Tracker.Core/Model/` — 状態表現
- `Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs` — 公式形式への変換

上記は現行構成である。分割前の3ファイルは [分割前の巨大ファイルと責務](#分割前の巨大ファイルと責務) に当時の構成として残す。

対象外:

- DebugHost / CLI / UI 側の詳細設計
- テストファイルの分割設計
- 追跡アルゴリズム、設定値、通信形式での出力の仕様変更

## 実装方針

全体の入出力は [トラッカー全体設計のデータの流れ](tracker-architecture-plan.md#データの流れ) を参照する。本書はそのうち `TrackerEngine.Update`、`TrackerFrame`、`TrackerPacketGenerator` の内部責務を分け、公開境界と挙動を維持する設計である。

![検出情報を含む追跡更新の全体](tracker-engine-update.dio.svg)

| 処理 | 実装関数 | 責務 |
| --- | --- | --- |
| 入力／制御要求 | [`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 入力と設定、任意の切り替え要求を受け取る。 |
| 設定・名前を切り替え | [`Update`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40)、[`ClearPendingStateAndAdvanceLateCutoff`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L64) | 切り替え前の設定で旧状態を消去し、`ProfileSwitched` を追加する。 |
| 名前を設定 | [`Update`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 切り替え要求がなければ設定の名前を使用する。 |
| 形状の変換と初期化判定 | [`CreateGeometrySnapshot`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/Geometry.cs#L31)、[`ShouldResetForGeometryChange`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/Geometry.cs#L11) | 形状がある場合のみ内部表現へ変換し、既存形状の有無と大幅変更を判定する。 |
| 旧状態を消去 | [`ClearPendingStateAndAdvanceLateCutoff`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L64)、[`Update`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 大幅変更時のみ有効な設定で旧状態を消去し、`GeometryReset` を追加して強制確定を指定する。 |
| 新しい形状へ更新 | [`Update`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 初回・小幅・大幅のいずれでも形状があれば内部表現を更新する。 |
| 観測時刻を選ぶ | [`CreateBufferedDetection`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L11)、[`SelectEventTimeSeconds`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L44) | 検出がある場合のみ受付用の観測情報を作り、観測時刻を選ぶ。 |
| 破棄 | [`Update`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 遅延境界以下の観測を破棄し、件数を増やす。 |
| 正常受付 | [`Update`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 遅延境界より後または境界未設定の観測を保持し、最新観測時刻を更新する。 |
| 未確定分を判定 | [`FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 検出の有無にかかわらず未確定分を調べる。[確定処理の詳細](#確定処理の詳細)を参照する。 |
| 全確定結果・イベント・診断 | [`Update`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 確定結果・イベント・遅延破棄件数を返す。 |

### 確定処理の詳細

上の図の「未確定分を判定」から進む。確定結果を返した後は、上の図の「全確定結果・イベント・診断」で結果をまとめる。

![未確定分の判定と通知を追加する流れ](tracker-engine-update-commit.dio.svg)

| 処理 | 実装関数 | 責務 |
| --- | --- | --- |
| 未確定分を判定 | [`FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 検出の有無にかかわらず未確定分を調べ、なければ確定 0 件を返す。 |
| 時刻・カメラ・番号順 | [`BuildDetectionGroups`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L52) | 時刻・カメラ ID・入力番号順に並べ替え済みの観測を統合する時間幅で組に分ける。 |
| 全て確定対象 | [`FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 形状の大幅変更による強制確定では全組を対象とする。 |
| 通常確定 | [`FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 通常は組の終端が確定境界以下の組を対象とする。 |
| 残りを保留 | [`FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 確定対象があれば残りの観測を保持し、対象がなければ確定 0 件を返す。 |
| 1 組を確定 | [`CommitGroup`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101) | 確定対象の各組から追跡フレームを生成する。 |
| 各組の通知を順に追加 | [`CommitGroup`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101) | 確定した組ごとに図の順で関連イベントを追加する。 |
| 確定結果を返す | [`FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 確定結果を返し、通知は呼び出し元のイベント列に追加する。 |

図中の `Update` は `TrackerEngine.Update`、それ以外の関数も同じクラスの非公開の処理である。分岐の条件は各処理内の判定を示す。設定切り替え、形状変更、検出の有無を同じ図に示すのは、同一入力で成立した条件によって消去する状態、確定条件、通知順が変わるためである。

図は検出情報がある入力と制御要求だけの入力を示す。`TrackerEngine.Update` は [処理順](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L52-L105) に従い、まず設定プロファイルの切り替え要求を扱う。要求があれば設定と名前を切り替え、切り替え前の `MergeWindowNs` で `ClearPendingStateAndAdvanceLateCutoff` を呼び、`ProfileSwitched` を追加する。要求がなければ設定の名前を使用する。

次に形状がある場合だけ `CreateGeometrySnapshot` と `ShouldResetForGeometryChange` を呼ぶ。[初期化判定](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/Geometry.cs#L11-L25) は初回の形状では成立せず、既存形状がある場合は長さ・幅の差が設定閾値以上、またはゴールの幅・深さに差があれば成立する。大幅変更時だけ切り替え後の有効な設定で旧状態を消去し、`GeometryReset` を追加して強制確定を指定する。初回または小幅の変更でも形状があれば `geometrySnapshot` を更新する。形状がなければ更新せず、検出情報の処理に進む。

同一入力で設定プロファイルの切り替えと形状の大幅変更が成立した場合、`ProfileSwitched`、`GeometryReset`、確定があれば `WorldFrameCommitted` の順となる。制御要求だけの場合は検出情報の受付・破棄判定を通らず、未確定分の処理へ進む。画面操作の競合は #184 の設計に委ねる。

## 実装詳細

### 時系列の処理

`SelectEventTimeSeconds` は観測時刻を選び、`BuildDetectionGroups` は未確定の観測を時刻・カメラ ID・入力の観測フレームの番号順で統合する。`FlushCommittedFrames` は確定可能な観測の組だけを `CommitGroup` へ渡す。遅延到着の検出を捨てた場合も、既存の未確定分は確定判定の対象とする。正常受付では `pendingDetections` に追加し、`maxSeenDetectionTimestampNs` を更新する（[受付処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L87-L115)）。確定対象すべてに対して順に `CommitGroup` を呼び、残りは保持する（[確定処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L16-L58)）。

ソースコードの抜粋（[該当箇所](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L44-L47)）：

```csharp
return detection.TCapture > 0 ? detection.TCapture : detection.TSent;
```

確定可能な時刻の境界のソースコード（[該当箇所](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L33-L35)）：

```csharp
var flushCutoffTimestampNs = maxSeenDetectionTimestampNs.Value - settings.ReorderWindowNs;
```

| 処理 | 条件 | 期待する結果 |
| --- | --- | --- |
| `SelectEventTimeSeconds` | `TCapture` > 0 | `TCapture` を採用 |
| `SelectEventTimeSeconds` | `TCapture` <= 0 | `TSent` を採用 |
| `TrackerEngine.Update` | event time が遅延境界（`lastCommittedGroupCloseTimestampNs`）以下 | 破棄し `LatePacketDropCount` を増やす |
| `TrackerEngine.Update` | 遅延境界がない、または event time が境界より後 | バッファに追加し最大観測時刻を更新 |
| `BuildDetectionGroups` | 最初の観測からの差が `MergeWindowNs` 以下 | 同じ観測の組へ追加 |
| `BuildDetectionGroups` | 差が `MergeWindowNs` を超える | 別の観測の組へ追加 |
| `FlushCommittedFrames` | 通常時、観測の組の終端が確定境界以下 | `CommitGroup` へ渡す |
| `FlushCommittedFrames` | 通常時、観測の組の終端が確定境界より後 | 保留 |
| `FlushCommittedFrames` | フィールド形状の大幅変更で強制確定 | 初期化後の観測の組をすべて確定対象とする |
| `ClearPendingStateAndAdvanceLateCutoff` | 初期化時に未確定の観測が残っている | 破棄する観測の組の最大終端と従来の遅延境界の大きい方を採用し、旧状態を消去 |
| `FlushCommittedFrames` | 未確定分なし、または確定対象なし | 確定 0 件。初期化通知があれば結果に残る |

遅延境界は直近の確定済みの観測の組の終端だけでなく、初期化で破棄した観測の組の終端まで進む場合がある（[初期化処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L64-L96)）。通常の確定境界とは別の値である。形状変更時は初期化の後に新しい観測を受け付け、`forceFlushBufferedGroups` を指定する（[形状変更処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L69-L105)）。

既存の [形状変更テスト](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs#L88-L127) では、`ReorderWindowNs` = 100,000,000、`MergeWindowNs` = 20,000,000。9000 × 6000 mm の形状で 1.000 s / X = 100 mm を保留した後、9400 × 6400 mm の形状と 2.000 s / X = 200 mm の観測を同時に入力する。旧観測の組は破棄され、初期化直後の遅延境界は少なくとも 1.020 s へ進む。通常の確定境界は 1.900 s だが強制確定により 2.000 s の追跡フレーム 1 件を確定し、`GeometryReset`、`WorldFrameCommitted` の順で通知することを期待する。遅延境界そのものはソースコードから導いた値であり、この既存テストでは直接検証していない。

![時系列境界での入力と期待結果](tracker-engine-buffer-example.dio.svg)

既存テスト（[該当箇所](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L315-L364)）の例。`ReorderWindowNs` = 50,000,000、`MergeWindowNs` = 20,000,000。値はテスト入力と期待値であり、実測結果ではない。時刻は説明上秒で表す。図の列は左から時刻順であり、間隔は時間差に比例しない。確定境界と各観測の組の終端を比較し、確定対象を A、B の順で処理する。

| 入力順 | カメラ ID / 入力番号 | 観測時刻 / ボール X | 確定境界 | 期待する確定結果 |
| --- | --- | --- | --- | --- |
| 1 | 1 / 10 | 1.000 s / 100 mm | 0.950 s | 保留 |
| 2 | 2 / 11 | 1.015 s / 110 mm | 0.965 s | 同じ観測の組、保留 |
| 3 | 3 / 12 | 1.060 s / 120 mm | 1.010 s | 終端 1.020 s が境界より後、0 件 |
| 4 | 1 / 20 | 2.000 s / 200 mm | 1.950 s | 1.000 s のボール X は 105 mm、1.060 s は別の追跡フレーム。2.000 s は保留 |

`CommitGroup` はボール、ロボット、接触・フィールド外退出・キックの順で状態を構成し、`TrackerFrame` とイベントを確定する。状態の構成順と通知の追加順は異なる。確定対象の各観測の組について追跡フレーム 1 件を確定し、次の順にイベントを追加してから次の組へ進む（[確定と通知の処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L181-L235)）。

| 順番 | イベント | 追加条件 |
| --- | --- | --- |
| 1 | `WorldFrameCommitted` | 確定する各観測の組につき 1 件 |
| 2 | `KickDetected` | `kickUpdate.KickDetected` |
| 3 | `ContactChanged` | `DidBallContactChange` |
| 4 | `BallLeftField` | `DidBallLeaveField` |

初期化通知は観測の組ごとのイベントとは別であり、確定件数によらず先に追加される。以下の W、K、C、L は上表の 1、2、3、4 に対応し、括弧内のイベントは条件成立時のみ追加する。

| 確定件数・条件 | 期待するイベントの並び |
| --- | --- |
| 0 件、初期化なし | 空 |
| 0 件、初期化のみ | `ProfileSwitched` または `GeometryReset`、両方ならこの順 |
| 1 件（初期化なしの例） | W1 → (K1) → (C1) → (L1) |
| 複数件（2 件の例） | 初期化通知があれば先頭 → W1 → (K1) → (C1) → (L1) → W2 → (K2) → (C2) → (L2) |

添字は確定順を表す。例えば既存の [通知順のテスト](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs#L70-L99) は `world-frame:2` → `kick:2` → `contact:2` を期待する。これはこの入力の期待値であり、全条件の実測結果ではない。

`TrackerCoordinator.DispatchResult` はイベントの順序を保持して通知する。ただし `KickDetected` と `BallLeftField` は対応する追跡フレームがあることに加え、各 `KickedBall` と `BallLeftField` が `null` でないことを要する（[通知条件](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L26-L55)）。

公式形式への変換と単位の具体例は [全体設計の公式形式への変換](tracker-architecture-plan.md#公式形式への変換) を参照する。

### 追跡の更新と派生状態

`CommitGroup` の処理条件は次のとおり。詳細な推定方法は [全体設計のアルゴリズム設計](tracker-architecture-plan.md#アルゴリズム設計) を参照する。

| 処理 | 条件 | 期待する結果 |
| --- | --- | --- |
| `UpdateCameraBallTrackStates` → `CollectMergedBallStates` | 複数カメラから同じボールを観測 | 統合したボールの状態を生成 |
| `AssignMergedBallIdentity` → `IsFreshPreviousPrimaryBall` | 前回の primary ball が継続条件を満たす | 主対象を先頭に置く |
| `UpdateCameraRobotTrackStates` → `CollectMergedRobotStates` | 同じロボット ID に近傍観測と遠方の外れ値がある | 近傍観測を優先 |
| `CreateBallContactState` → `CreateBallLeftFieldState` → `UpdateKickState` | 接触・退出・キックの各判定条件に該当 | 派生状態を更新 |

次は既存テストの期待値の例である。実測値ではない。

- [ボール統合のテスト](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineBallTrackingContractTests.cs#L20-L53)：カメラ 1 の 1.000 s / (100, 200) mm、カメラ 2 の 1.010 s / (140, 240) mm（いずれも信頼度 1.0）を受け、2.000 s / (400, 500) mm の入力で確定する。設定は `ReorderWindowNs` = 50,000,000、`MergeWindowNs` = 20,000,000。統合結果は (120, 220) mm、観測元はカメラ 1 と 2。
- [ロボットの外れ値のテスト](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineRobotTrackingContractTests.cs#L380-L428)：`TrackerTeam.Yellow` の ID 1 の初期観測はカメラ 0 の 1.000 s / (5160, -2000) mm とカメラ 1 の 1.005 s / (5162, -1998) mm（向きはともに 2.9 rad）。次にカメラ 0 の 1.100 s / (-5275, -2255) mm / 3.2 rad、カメラ 1 の 1.105 s / (5161, -1997) mm / 2.9 rad を受け、1.200 s のボールだけの入力で確定する。設定は `ReorderWindowNs` = 0、`MergeWindowNs` = 20,000,000。確定結果の X は 5100〜5200 mm、Y は -2050〜-1950 mm。

### 分割前の巨大ファイルと責務

### `TrackerExecutionContracts.cs`

分割前は約 2200 行を超え、次の責務が 1 ファイルに混在している。

- 追跡エンジンの公開契約
  - `ITrackerEngine`
  - `TrackerUpdateResult`
  - `TrackerEngineDiagnostics`
  - `TrackerEvent`
  - `TrackerEventKind`
  - `ITrackerObserver`
- `TrackerEngine` 本体
  - `Update` による設定プロファイルの切り替え、フィールド形状の更新、バッファへの検出情報追加、追跡結果の確定の実行
  - 未確定の検出情報の保持、event time 順の並べ替え、観測を統合する時間幅の管理
  - フィールド形状の大幅変更に伴う追跡状態の初期化と最新状態の消去
  - world frame（フィールド全体の追跡フレーム）の確定とイベント発行
- ボール追跡
  - camera-local ball track の観測更新、予測、可視性の減衰
  - 複数カメラの観測を同じボールとしてまとめる処理と統合後のボールの識別情報の維持
  - primary ball の安定化と secondary ball の出力順序
- ロボット追跡
  - カメラごとのロボット観測の収集
  - 同一ロボット ID の遠方の外れ値の除去
  - ロボット追跡状態の観測更新、予測、複数カメラの追跡結果の統合
  - 向きの角度の連続化と正規化
  - 向きを推定する Kalman filter で使う、rad 単位に対応する共分散と角速度の範囲制限
- AutoRef 向けの派生イベント
  - ボール接触
  - キック検出と kicked ball の状態の継続
  - ball left field（ボールのフィールド外判定）と、境界を横切る位置の推定
- フィールド形状の変換
  - `SSL_GeometryData` から `TrackerGeometrySnapshot` への変換
  - 線分と円弧の情報をスナップショットとして保持
- Kalman filter と数値計算の補助処理
  - 軸ごとの状態の初期化、予測、更新
  - measurement noise、process noise、可視性の閾値に関する設定の解決
  - 距離の計算、時刻の変換、速度の計算
- 非公開の状態保持用の `record` と比較処理
  - `BufferedDetection`
  - `BallObservation`
  - `KalmanAxisState`
  - `BallTrackState`
  - `MergedBallState`
  - `MergedBallIdentityState`
  - `RobotKey`
  - `CameraRobotKey`
  - `RobotObservation`
  - `RobotTrackState`
  - `BufferedDetectionGroup`
  - `TrackedBallComparer`
  - `TrackedRobotComparer`
- 追跡エンジンの設定と実行時の上書き設定の契約
  - `TrackerEngineSettings`
  - `TrackerRuntimeOverrides`
  - `TrackerPublishOverrides`
  - `TrackerRobotTrackerOverrides`
  - `TrackerBallTrackerOverrides`
  - `TrackerKickDetectorOverrides`
  - `TrackerProfileSwitchRequest`

### `TrackerModelContracts.cs`

分割前は約 230 行で、内部で使うフィールド全体の状態表現、フィールド形状のスナップショット、追跡状態、接触・キック・フィールド外判定などの派生状態、source detection、チームの列挙型が 1 ファイルにまとまっている。行数は `TrackerExecutionContracts.cs` より小さいが、公開 DTO が多く、`TRACKER-033` の日本語コメント追加時に責務単位で分けた方が読みやすい。

主な責務:

- 追跡フレームとその付随情報: `TrackerFrame`, `TrackerFrameMetadata`
- フィールド形状: `TrackerGeometrySnapshot`, `TrackerGeometryLineSegment`, `TrackerGeometryCircularArc`
- 追跡対象: `TrackedBallState`, `TrackedRobotState`, `TrackerTeam`
- AutoRef 向けの派生状態: `KickEventState`, `BallContactState`, `BallLeftFieldState`
- 診断・再生の元情報: `TrackerSourceDetectionFrame`

### `TrackerPacketGenerator.cs`

分割前は約 190 行で、`TrackerFrame` から公式形式の `TrackerWrapperPacket` への変換を担っている。巨大ではないが、`Tracker.Core` の公開境界として日本語コメント追加対象に含める。

主な責務:

- パケット全体に付随する情報の設定
- `TrackedFrame` の tracked frame number と tracked frame timestamp の設定
- primary ball を先頭に置く処理と、secondary ball の安定した並び順
- ボール、ロボット、kicked ball の情報を通信形式へ変換
- `TrackerTeam` から公式形式の `Team` への変換
- `mm` / `mm/s` / `ns` から公式の単位への変換
- 対応機能を固定した順序で出力

## 分割後の推奨ファイル構成

`TRACKER-033` では名前空間を `Tracker.Core` のまま維持し、同一アセンブリ内のソースファイルの分割だけを行う。公開する型名、型のメンバーの名前、公開範囲、`null` を許可する箇所は変更しない。

### ファイル命名と `partial` 配置

`.` 区切りのファイル名は、フレームワークや開発ツールの慣習に限って許容する。例: `.csproj`、`.sln`、`.razor.cs`、`.razor.css`、`.g.cs`、`.Designer.cs`、`.AssemblyInfo.cs`、自動生成物やビルド出力。

手書き C# の責務を示すために `TypeName.Responsibility.cs` を使わない。partial class を責務別に分ける場合は type-owned folder を作り、`TypeName/Responsibility.cs` 形式を基本にする。フォルダが型名、ファイルが責務名を表すため、名前空間と公開契約を維持したまま責務境界をファイルパスで読める。

`public` / `internal` の最上位の型 1 つにつき、1 ファイルを基本にする。複数の最上位の型を同居させるのは、親子 DTO、密結合した小さな列挙型や拡張処理、同じ外部データ形式の一部で単独参照されない型の場合に限る。

### 公開契約

- `Tracker/Tracker.Core/Engine/ITrackerEngine.cs`
  - `ITrackerEngine`
- `Tracker/Tracker.Core/Engine/TrackerUpdateResult.cs`
  - `TrackerUpdateResult`
  - `TrackerEngineDiagnostics`
  - `TrackerEvent`
  - `TrackerEventKind`
- `Tracker/Tracker.Core/Engine/ITrackerObserver.cs`
  - `ITrackerObserver`
- `Tracker/Tracker.Core/Engine/TrackerProfileSwitchRequest.cs`
  - `TrackerProfileSwitchRequest`

### 追跡エンジンの本体

- `Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs`
  - `TrackerEngine` の状態を保持する変数、明示的なコンストラクターを持たない構成、`Update`
  - 設定プロファイルの切り替え、フィールド形状の更新、検出情報の受け付け、追跡結果の確定の呼び出しをまとめる最上位の制御処理
- `Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs`
  - `FlushCommittedFrames`
  - `ClearPendingStateAndAdvanceLateCutoff`
  - `CommitGroup`
  - 追跡結果とイベントを出力する処理の組み立て
- `Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs`
  - `CreateBufferedDetection`
  - `CreateSourceDetectionFrames`
  - `SelectEventTimeSeconds`
  - `BuildDetectionGroups`
  - `BufferedDetection`
  - `BufferedDetectionGroup`
- `Tracker/Tracker.Core/Engine/TrackerEngine/Geometry.cs`
  - `ShouldResetForGeometryChange`
  - `CreateGeometrySnapshot`
  - `CreateGeometryLineSegment`
  - `CreateGeometryCircularArc`
- `Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs`
  - `UpdateCameraBallTrackStates`
  - `CreateObservedBallTrackState`
  - `CreatePredictedBallTrackState`
  - `PredictBallTrackState`
  - `CollectMergedBallStates`
  - `BuildBallClusters`
  - `CanAttachBallTrackToCluster`
  - `AssignMergedBallIdentity`
  - `CreateTrackedBall`
  - `IsFreshPreviousPrimaryBall`
  - ボール追跡に関する非公開の `record`
- `Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs`
  - `UpdateCameraRobotTrackStates`
  - `CollectCameraRobotObservations`
  - `DropFarRobotOutliersWhenSameRobotHasNearObservation`
  - `IsNearExistingRobotTrack`
  - `AddRobotObservations`
  - `HasCloseRobotObservationWithDifferentId`
  - `AddRobotObservation`
  - `CreateObservedRobotTrackState`
  - `CreatePredictedRobotTrackState`
  - `PredictRobotTrackState`
  - `CollectMergedRobotStates`
  - `CreateTrackedRobot`
  - ロボットの識別子・観測・追跡に関する非公開の `record`
- `Tracker/Tracker.Core/Engine/TrackerEngine/Contact.cs`
  - `CreateBallContactState`
  - `ApplyBallContactFlags`
  - `UpdateLatestBallContactState`
  - `PruneLatestBallContactStates`
  - `DidBallContactChange`
- `Tracker/Tracker.Core/Engine/TrackerEngine/Kick.cs`
  - `UpdateKickState`
  - `TryCreateKickEventState`
  - `SelectRecentContact`
  - `GetPlanarSpeedMmPerS`
  - `IsChipKick`
- `Tracker/Tracker.Core/Engine/TrackerEngine/BallLeftField.cs`
  - `CreateBallLeftFieldState`
  - `UpdateLatestBallLeftFieldState`
  - `PruneLatestBallLeftFieldStates`
  - `DidBallLeaveField`
  - `IsBallOutOfField`
  - `ProjectBallCrossing`
  - `ClassifyBoundaryNameFromCurrentPosition`
  - `TryProjectFirstPerimeterCrossing`
  - `ProjectTouchLineCrossing`
  - `ProjectGoalLineCrossing`
  - `InterpolateTimestamp`
- `Tracker/Tracker.Core/Engine/TrackerEngine/Kalman.cs`
  - `KalmanAxisState`
  - `CreateInitialKalmanAxis`
  - `PredictKalmanAxis`
  - `UpdateKalmanAxis`
  - 向きを推定する Kalman filter の速度分散、予測に伴う分散、速度の範囲制限の指定
- `Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs`
  - 設定値を決定する非公開の補助処理
  - 可視性と観測品質の減衰処理
  - 単位と時刻の変換処理
  - 角度と距離の計算処理
- `Tracker/Tracker.Core/Engine/TrackedStateComparers.cs`
  - `TrackedBallComparer`
  - `TrackedRobotComparer`

`TrackerEngine` は `partial sealed class` に変更してよい。ただし分割対象の補助処理は `private` のまま残し、`internal` にしてテストから直接触る形にはしない。テストは公開契約経由で挙動を固定する。

### 設定と上書き設定の契約

- `Tracker/Tracker.Core/Configuration/TrackerEngineSettings.cs`
  - `TrackerEngineSettings`
- `Tracker/Tracker.Core/Configuration/TrackerRuntimeOverrides.cs`
  - `TrackerRuntimeOverrides`
  - `TrackerPublishOverrides`
  - `TrackerRobotTrackerOverrides`
  - `TrackerBallTrackerOverrides`
  - `TrackerKickDetectorOverrides`

既存の `Tracker.DebugHost` と `Tracker.CaptureReplay` が参照している型名は維持する。`Tracker.Core` 内のフォルダ移動によって、これらが参照する名前空間は変えない。

### 状態表現の契約

- `Tracker/Tracker.Core/Model/TrackerFrame.cs`
  - `TrackerFrame`
  - `TrackerFrameMetadata`
- `Tracker/Tracker.Core/Model/TrackerGeometrySnapshot.cs`
  - `TrackerGeometrySnapshot`
  - `TrackerGeometryLineSegment`
  - `TrackerGeometryCircularArc`
- `Tracker/Tracker.Core/Model/TrackedBallState.cs`
  - `TrackedBallState`
- `Tracker/Tracker.Core/Model/TrackedRobotState.cs`
  - `TrackedRobotState`
  - `TrackerTeam`
- `Tracker/Tracker.Core/Model/TrackerMetaStates.cs`
  - `KickEventState`
  - `BallContactState`
  - `BallLeftFieldState`
- `Tracker/Tracker.Core/Model/TrackerSourceDetectionFrame.cs`
  - `TrackerSourceDetectionFrame`

### パケット生成器

- `Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs`
  - `TrackerPacketGenerator`

`TrackerPacketGenerator` は現状の 1 ファイル維持でよい。将来さらに肥大化した場合のみ、`Tracker/Tracker.Core/Proto/TrackerPacketGenerator/Balls.cs`、`Robots.cs`、`KickedBall.cs` のような type-owned folder による partial class の分割を検討する。

## 日本語コメント追加基準

`TRACKER-033` では日本語の XML documentation comment を追加する。固有名詞、型名、設定キー、通信形式の名前、単位記号は英字のままでよい。

クラス、プロパティ、メソッドの説明は、原則として XML documentation comment に記述する。通常コメント `//` はメソッド内の複雑な処理、不変条件、順序制約の直前に限定し、型や型のメンバーの契約説明には使わない。

### クラス・`interface`・列挙型

次の型には必ず `/// <summary>` を付ける。

- `public` / `internal` のクラス、`interface`、`record`、`record struct`、列挙型
- `TrackerEngine` の非公開の入れ子の `record` と比較処理のうち、分割後も非公開の補助処理として残す型

`summary` 要素の説明文には「何を表すか」「どの境界で使うか」を 1 から 2 文で書く。実装手順や履歴は書かない。

例:

```csharp
/// <summary>
/// raw vision のパケットから確定済みの追跡フレームとイベントを生成する、追跡エンジンの契約。
/// </summary>
```

### プロパティ

次のプロパティには必ず `/// <summary>` を付ける。

- `public` / `internal` DTO のプロパティ
- 設定値を表すプロパティ
- 単位、時刻、設定プロファイル、識別情報、出力順序に関わるプロパティ
- `null` が何を意味するかが、対象の仕様上重要なプロパティ

`summary` 要素の説明文では、単位と `null` / 0 / 空の値の意味を明記する。特に次は省略しない。

- `Mm`, `MmPerS`, `Rad`, `RadPerS`, `Ns` の単位
- `DataTimestampNs` と `ProcessedAtNs` の違い
- `PrimaryBallTrackId` が `null` の条件
- `KickedBall` が `null` または `IsStillMoving == false` の扱い
- `RuntimeOverrides` が設定プロファイルのスナップショットに対する一時上書きであること

### メソッド

次のメソッドには `/// <summary>` を付ける。

- `public` / `internal` のメソッド
- `TrackerEngine.Update`
- 分割後に各ファイルの入口になる非公開のメソッド
- 並べ替え、統合、Kalman filter、形状変更に伴う追跡状態の初期化、識別情報の割り当て、イベント発行、通信形式への変換の境界となるメソッド

単純な値の取得処理、数式そのものが明らかな非公開の補助処理、1 行で別の処理を呼び出すだけのメソッドには無理に付けない。ただし「なぜこの順序か」「どの挙動を固定するか」が読み手に伝わりにくい場合は、非公開のメソッドでも `summary` 要素の説明文または短い通常コメントを追加する。

### 通常コメント

通常コメントは複雑な処理のまとまりの前にだけ置く。既存のソースコードをなぞるだけのコメントは追加しない。

追加対象の例:

- 設定プロファイルの切り替えイベントを `WorldFrameCommitted` より前に発行する箇所
- `ReorderWindow` と `MergeWindow` によって、確定する追跡結果を決める箇所
- フィールド形状の大幅変更に伴う追跡状態の初期化で未処理の検出情報を捨てる箇所
- primary ball の継続を、secondary ball の並べ替えより優先する箇所
- Kalman filter の更新で予測状態と前回の位置を併用する箇所
- ロボットの遠方外れ値を同一ロボット ID の近傍観測で落とす箇所

## `TRACKER-033` 実行順序

1. 作業前に `Tracker/Design/Core/tracker-core-engine-detail-design.md` と `Tracker/Design/Core/tracker-architecture-plan.md` を読み、設計上の挙動固定点を確認する。
2. `TrackerExecutionContracts.cs` から公開契約を先に分離する。`ITrackerEngine`、結果とイベント、通知先、設定プロファイルの切り替え要求の型名と名前空間を変えない。
3. `TrackerEngine` を `partial sealed class` にして、最上位の `Update` と状態を保持する変数を `Engine/TrackerEngine/TrackerEngine.cs` に残す。
4. 検出情報を保持するバッファと追跡結果の確定処理を分離する。ここで `CommittedFrames` と `EmittedEvents` の順序が変わらないことを、対象を絞ったテストで確認する。
5. フィールド形状の変換と、形状変更に伴う追跡状態の初期化判定を分離する。未確定の検出情報の消去、追跡フレームの番号の維持、遅延到着の判定境界の扱いを変えない。
6. ボール追跡を分離する。camera-local track の ID、統合後の内部追跡 ID、primary ball の継続、secondary ball の追跡が確立する条件を変えない。
7. Kalman filter の補助処理を分離する。`UpdateKalmanAxis` の引数と、予測状態・前回の位置を使う計算の基準を変えない。
8. ロボット追跡を分離する。同一ロボット ID の複数カメラの追跡結果を統合する処理、遠方の外れ値の除去、向きの角度を連続化する処理の順序を変えない。
9. 接触、キック、ball left field を分離する。イベントの発火条件、直近の接触とみなす時間範囲、境界名を変えない。
10. 設定と実行時の上書き設定の契約を `Configuration` 配下へ分離し、`Tracker.RuntimeHost`、`Tracker.DebugHost`、`Tracker.CaptureReplay`、テストの参照がソースファイルのファイルパスに依存していないことを確認する。
11. 状態表現の契約を `Model` 配下へ分離し、公開プロパティの構造を変えずに日本語の XML documentation comment を追加する。
12. `TrackerPacketGenerator` を `Proto` 配下へ移動し、primary ball を先頭に置く処理、ロボットの並べ替え、対応機能の順序、単位変換のコメントを追加する。
13. 全分割後に `TrackerExecutionContracts.cs` と `TrackerModelContracts.cs` が残る場合は、空の互換用ファイルを残さず削除する。
14. 対象を絞ったテストを実行し、`Tracker.Core` の契約、時系列の契約、`TrackerPacketGenerator`、`TrackerCoordinator` での設定プロファイルの切り替えの正常系が通ることを確認する。
15. 全テストを実行する。失敗した場合は、分割による参照漏れか、挙動差分かを切り分けてから修正する。

## 挙動を変えないための注意点

- 名前空間は `Tracker.Core` のまま維持する。
- `public` / `internal` の型名、型のメンバーの名前、プロパティの型、`null` を許可するかどうか、既定値を変えない。
- `ITrackerEngine.Update` の引数順、引数の既定値、`null` を許す条件を変えない。
- `ProfileSwitched` は状態の消去後、同じ結果内の `WorldFrameCommitted` より前に発行する。
- `GeometryReset` はフィールド形状の大幅変更に伴う追跡状態の初期化時だけ発行し、追跡フレームの番号と実行時の識別情報は維持する。
- 検出情報の event time は `TCapture > 0` を優先し、これを使えない場合の代用は `TSent` のままにする。
- 未処理の検出情報から追跡結果を確定する順序は、event time、カメラ ID、source frame number（入力の観測フレームの番号）の安定した順序を維持する。
- `ReorderWindow` と `MergeWindow` の意味を入れ替えない。
- 遅延到着パケットの破棄では、event time が `lastCommittedGroupCloseTimestampNs` 以下の入力を状態更新に使わない。
- 形状変更に伴う追跡状態の初期化や設定プロファイルの切り替え時に、未処理の入力バッファ、camera-local track、統合後のボールの識別情報、接触と ball left field の状態、継続中のキック状態、primary ball を消去する範囲を変えない。
- `nextCommittedFrameNumber` は状態の消去で戻さない。
- primary ball の継続判定を、secondary ball の並べ替えより優先する。
- secondary ball は、可視性の降順、最後に観測できた時刻の降順、内部追跡 ID の昇順という安定した順序を維持する。
- secondary ball の出力は、新しい観測と、追跡の確立に必要な観測回数の条件を維持する。
- ボールとロボットの Kalman filter の更新は予測状態を基準にし、観測値から速度を算出する際には前回の位置を使う。
- Kalman filter の向きの軸では、位置（mm）用の共分散を流用しない。角度（rad）用の measurement noise と process noise に対応する分散と、角速度の範囲制限を使う。設定プロファイルの Kalman filter の倍率設定は、既定値との比で rad 用の基準値へ反映する。
- ロボットの観測収集では、統合する時間範囲内でカメラ、チーム、ロボット ID が同じ候補について、既存の同一 ID の追跡位置への近さを優先する。さらに、既存の別 ID の追跡位置の近傍への突然の ID 変更候補を `RobotTracker.IdentitySwitchDistanceMm` で抑制する。ID が急に入れ替わることは小さな位置ずれより起きづらいという前提を、対応付けに反映する。
- 上書き設定の解決処理は `null` の意味と既定値を変えない。
- `TrackerPacketGenerator` の単位変換は `mm -> m`、`mm/s -> m/s`、`ns -> s` のままにする。
- `TrackerPacketGenerator` は `KickedBall` が `IsStillMoving == true` の場合だけ公式形式の `kicked_ball` を出す。
- `Capabilities` の内容と順序を変えない。

## 受け入れ条件

| 事象 ID | 区分 | 対象処理 | 前提・操作 |
| --- | --- | --- | --- |
| S-01 | 通常 | `TrackerEngine.Update` | 到着順と観測時刻順が異なる |
| S-02 | 境界 | `FlushCommittedFrames` | 観測の組の終端まで確定境界が進まない |
| S-03 | 失敗 | `TrackerEngine.Update` | 遅延境界以下の観測が届く |
| S-04 | 境界 | `ClearPendingStateAndAdvanceLateCutoff` | 設定または形状変更による初期化 |
| S-05 | 通常 | `CommitGroup` | ボール・ロボットの観測と派生状態の変化 |
| S-06 | 通常 | `TrackerPacketGenerator` | 確定済みの追跡フレームの変換 |
| S-07 | 境界 | `FlushCommittedFrames` | 大幅な形状変更と新しい検出情報を同時に入力 |
| S-08 | 失敗 | `TrackerEngine.Update` | 初期化で破棄した観測の組の終端以下の観測が後から届く |

- AC-01（S-01、S-02、S-03）：時刻順、統合範囲、確定件数、遅延破棄を維持する。
- AC-02（S-04、S-07、S-08）：旧状態を消去し、遅延境界を後退させない。形状変更時の強制確定、イベント順序と追跡フレームの番号の継続を維持する。
- AC-03（S-05）：追跡対象の識別、更新、統合、派生イベントの契約を維持する。
- AC-04（S-06）：公開契約と公式形式の変換・出力順序を維持する。

## テスト内容

| テスト ID | 対応条件 | 方法 | 期待結果 |
| --- | --- | --- | --- |
| T-01 | AC-01（S-01） | `Update_FlushesBufferedDetectionsInEventTimeOrder_WhenArrivalOrderDiffers` | 観測時刻順に確定 |
| T-02 | AC-01（S-02） | `Update_WaitsForTheOldestGroupMergeWindowToCloseBeforeFlushingIt` | 境界例の確定結果と一致 |
| T-03 | AC-01（S-03） | `Update_DropsLatePacketsThatFallInsideAnAlreadyCommittedMergeWindow` | 遅延観測を破棄 |
| T-04 | AC-02（S-04、S-07） | `TrackerEngineGeometryProfileContractTests` | 初期化条件、形状変更時の強制確定、イベント順、番号の継続が一致 |
| T-05 | AC-03 | `TrackerEngineBallTrackingContractTests`、`TrackerEngineRobotTrackingContractTests`、`TrackerEngineKickContactContractTests`、`TrackerEngineBallLeftFieldContractTests` | 統合、識別、更新、接触、キック、退出が契約どおり |
| T-06 | AC-04 | `TrackerCoreContractSurfaceTests`、`TrackerPacketGeneratorContractTests` | 公開型、変換、出力条件と順序が一致 |
| T-07 | AC-02（S-08） | 制御要求だけで初期化し、破棄した観測の組の終端ちょうどの観測を後から入力するテストを計画 | 遅延破棄される |

### 検証観点

`TRACKER-033` で対象を絞って検証する際は、少なくとも次を含める。

- `Tracker.Core` の公開契約
  - 公開する型とプロパティが引き続き参照できること
  - `TrackerRuntimeOverrides` と `TrackerProfileSwitchRequest` のスナップショットの構造が変わらないこと
- 追跡エンジンの時系列処理
  - event time 順の並べ替え
  - 統合する時間幅に応じた追跡フレームの分割
  - 遅延到着パケットの破棄
  - 確定済みの追跡フレームを含まない結果
  - `WorldFrameCommitted` イベントの順序
- 設定プロファイルの切り替え / 形状変更に伴う追跡状態の初期化
  - `ProfileSwitched` の発行順序
  - 観測データを伴わない制御要求の処理
  - フィールド形状の大幅変更に伴う追跡状態の初期化
  - 状態の消去後も追跡フレームの番号が維持されること
- ボール追跡
  - primary ball の継続
  - 複数カメラのボール追跡の統合
  - secondary ball の安定順
  - Kalman filter の更新の基準として予測状態を使うこと
- ロボット追跡
  - 複数カメラのロボット追跡の統合
  - 同一ロボット ID の遠方の外れ値で、統合したロボットの追跡位置が瞬間移動しないこと
  - 向きの角度の連続化と正規化
- AutoRef 向けの派生状態
  - 接触の変化
  - キック検出と kicked ball の状態の継続
  - ball left field と境界を横切る位置の判定
- パケット生成
  - source name と UUID
  - 時刻変換
  - primary ball を先頭に配置
  - ロボットの並べ替え
  - kicked ball の出力条件
  - 対応機能

推奨コマンド:

```bash
DOTNET_CLI_HOME="$PWD/.codex-dotnet-home" \
NUGET_PACKAGES="$PWD/.codex-nuget-packages" \
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj \
  --filter "FullyQualifiedName~TrackerCoreContractSurfaceTests|FullyQualifiedName~TrackerEngineBufferingContractTests|FullyQualifiedName~TrackerEngineGeometryProfileContractTests|FullyQualifiedName~TrackerEngineBallTrackingContractTests|FullyQualifiedName~TrackerEngineRobotTrackingContractTests|FullyQualifiedName~TrackerEngineKickContactContractTests|FullyQualifiedName~TrackerEngineBallLeftFieldContractTests|FullyQualifiedName~TrackerPacketGeneratorContractTests|FullyQualifiedName~TrackerCoordinatorFrameFlowTests|FullyQualifiedName~TrackerCoordinatorResetAndProfileTests" \
  -m:1 /nr:false
```

```bash
DOTNET_CLI_HOME="$PWD/.codex-dotnet-home" \
NUGET_PACKAGES="$PWD/.codex-nuget-packages" \
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj -m:1 /nr:false
```

## 残るリスク

- 非公開の補助処理の分割だけでも、`partial` 化の際に非公開の入れ子の `record` の参照順やファイル配置を誤るとコンパイルエラーになりやすい。
- コメント追加量が多いため、実装移動とコメント追加を同時に広く行うとレビューが難しくなる。`TRACKER-033` では責務単位で分割し、各単位ごとに対象を絞ったテストを挟む。
- `TrackerPacketGenerator` は行数が小さいため、過剰分割すると可読性が下がる。`TRACKER-033` では移動とコメント追加を優先し、partial class の分割は必要になった場合だけ行う。
