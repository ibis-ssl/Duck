# 表示・受け入れ条件・テスト

[全体設計と目次](tracker-architecture-plan.md#実装方針)の詳細です。配信後の表示と、全体を検証するときの条件をまとめます。

## UI 方針

- 現在の raw vision viewer は維持する
- 表示画面上部または詳細表示領域に `Raw / Tracked` のボタン切替を置く
- 追跡結果の表示では状態推定処理後のボール / ロボット / キック情報 / 接触情報を確認できるようにする
- 未加工入力と追跡結果でフィールド表示の見た目を揃え、比較しやすくする

追跡結果の表示の最低限:

- 主対象のボール
- 補助対象のボール
- 追跡中のロボット
- 現在の設定プロファイルの名前
- キックされたボールの有無
- 最終接触者
- ボールのフィールド内外

## 受け入れ条件

| 受け入れ条件 | 事象 ID | 対象処理 | 前提・入力 | 期待する結果 |
| --- | --- | --- | --- | --- |
| AC-01 | S-01 | `TrackerEngine.Update` | 観測が確定境界に達する、または未達 | 観測時刻順に確定し、統合時間幅を守り、0 件以上の確定済みの追跡フレームすべてを返す。 |
| AC-02 | S-02 | `TrackerPacketGenerator.Generate` | 確定済みの追跡フレームの内部単位・観測時刻を受ける | 時刻・位置・速度を公式形式の単位に変換する。 |
| AC-03 | S-03 | `TrackerPacketGenerator.Generate` | 複数のボール・ロボット、継続中または停止したキックを受ける | 主対象を先頭に置き、安定した順序で出力し、移動中のキックだけを出力する。 |
| AC-04 | S-04 | `TrackerEngine.Update` | 設定プロファイルやフィールド形状が変わる | 追跡状態を初期化する条件とイベント順序を維持し、追跡フレームの番号を戻さない。 |
| AC-05 | S-05 | `DispatchResult` | 確定 0 件、初期化通知のみ、または複数件の確定 | 確定分ごとに保存・変換・配信・通知し、確定 0 件では変換しない。初期化通知は確定件数にかかわらず処理する。 |

## テスト内容

| テスト ID | 受け入れ条件 | 事象 ID | 方法 | 期待結果 |
| --- | --- | --- | --- | --- |
| T-01 | AC-01 | S-01 | [`TrackerEngineBufferingContractTests`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L9) | 時刻順・統合幅・遅延到着と確定件数が契約どおり |
| T-02 | AC-02 | S-02 | [`Generate_ConvertsInternalUnitsAndUsesFrameDataTimestamp`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerPacketGeneratorContractTests.cs#L86) | [時刻・位置・速度の変換例](tracker-architecture-io.md#時刻位置速度の変換例)と一致 |
| T-03 | AC-03 | S-03 | [`TrackerPacketGeneratorContractTests`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerPacketGeneratorContractTests.cs#L9) | 主対象、安定順、対応機能、キックの出力条件が一致 |
| T-04 | AC-04 | S-04 | [`TrackerEngineGeometryProfileContractTests`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs#L9) | 初期化と通知順、番号の継続が契約どおり |
| T-05 | AC-05 | S-05 | [`TrackerCoordinatorFrameFlowTests`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs#L12)、[`TrackerCoordinatorResetAndProfileTests`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/TrackerCoordinatorResetAndProfileTests.cs#L12) と、確定複数件を与える追加テストを計画 | 通知順、保存、配信、確定なしの場合の処理が契約どおり |

詳細な追跡処理の事象・受け入れ条件・テストは [追跡エンジンの詳細設計](tracker-core-engine-detail-design.md) に記す。

### テスト方針

TDD の最初の対象は `Tracker.Core` の中核契約に限定する。

### 最初に失敗テストを作る対象

- `TrackerPacketGenerator` が内部単位から公式の通信形式で定める単位へ正しく変換する
- `TrackerPacketGenerator` が `kicked_ball` と対応機能を正しく埋める
- `TrackerPacketGenerator` が複数のボールを `TrackedFrame.Balls` に出し、主対象のボールを先頭に置く
- `TrackerPacketGenerator` が `TrackerFrame.data_timestamp_ns` を `TrackedFrame.timestamp` に使う
- `TrackerEngine` が 1 件の観測フレームの raw vision から primary ball とロボットを持つ `TrackerFrame` を返す
- `TrackerEngine` が複数のボール観測を別追跡状態として保持できる
- `TrackerEngine` が 2 件の観測フレームで得た同一ロボットの観測から速度を推定する
- `TrackerEngine` の閾値、process noise、measurement noise の設定値が設定オブジェクトから供給される
- `TrackerEngine` が複数の設定プロファイルから選択された 1 つを受け取れる
- `TrackerEngine` が到着順の異なる同一入力でも同じ観測時刻順で追跡フレームを確定する
- `TrackerEngine` が `MergeWindow` 外のカメラ観測を同一の追跡結果に混ぜない
- `TrackerEngine` が確定したフィールド全体の追跡フレームに対し、キックや接触などのイベントを安定した順序で通知する
- `TrackerEngine` が 1 入力から `0..N` 件の `CommittedFrames` を返せる
- `TrackerEngine` がフィールド形状の変化による初期化時に未処理の入力バッファを消去する

### 具体的な最初のテスト候補

1. `TrackerPacketGenerator` に 2 個のボールを与えると、主対象に指定したボールが `Balls[0]` になる
2. `TrackerPacketGenerator` が `mm` を `m` に、`ns` を `s` に変換する
3. `TrackerPacketGenerator` が `CAPABILITY_DETECT_MULTIPLE_BALLS` を含める
4. `TrackerPacketGenerator` が `TrackerFrame.data_timestamp_ns` を `TrackedFrame.timestamp` に使う
5. `TrackerEngine` がフィールド形状だけを含むパケットを受けても、例外なくフィールド形状のスナップショットを更新する
6. `TrackerEngine` が 2 件の観測フレームで得た同一ロボットの観測から非 0 の速度を出す
7. `TrackerEngine` が離れた 2 つのボールの観測を、別の追跡状態として保持する
8. `TrackerEngine` が選択する設定プロファイルの名前を切り替えると、新しい設定を参照する
9. `TrackerEngine` が到着順の異なる同一入力でも同じ追跡結果の順序を返す
10. `TrackerEngine` が `MergeWindow` を超えたカメラ観測を別の追跡結果に分ける
11. `TrackerPacketGenerator` が補助対象のボールを安定した並べ替えで出力する
12. `TrackerPacketGenerator` が、ボールの移動が継続していないキックを `kicked_ball` に出さない
13. `TrackerCoordinator` が設定プロファイルの切り替え時に追跡状態を初期化しても `frame_number` を巻き戻さない
14. `TrackerObserver` が未加工の入力パケットではなく、確定済みの `TrackerFrame` と `TrackerEvent` で表す通知を受け取る
15. `TrackerCoordinator` が 1 入力で複数 `CommittedFrames` を受けたとき中間の追跡フレームを落とさない
16. `TrackerObserver` が `ProfileSwitched` / `GeometryReset` / `WorldFrameCommitted` / 派生通知を固定順で受け取る
17. フィールド形状の大幅な変更時に、旧形状に属する未処理の検出情報が破棄される

### 後続で追加する対象

- ボールの可視性の減衰
- 直近の接触・最終接触者
- ボールの場外退出判定
- フィールド形状が大幅に変わったときの追跡状態の初期化
- 遅れて届いたパケットの診断
- 未加工入力と追跡結果の表示を切り替える統合確認
