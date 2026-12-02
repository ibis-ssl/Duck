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

| 受け入れ条件・事象 | 対象処理 | 前提・入力例 | 確認方法 | 合格基準 |
| --- | --- | --- | --- | --- |
| AC-01 / S-01 | `TrackerEngine.Update` | 統合幅 20 ms、並べ替え幅 50 ms で `1.000 / 1.015 / 1.060 s` の検出を順に渡し、続けて `2.000 s` を渡す。到着順や遅延到着も変えて確認する。 | T-01 [この時刻例のテスト](https://github.com/ibis-ssl/Duck/blob/ea89683c60e22b7252617d6be10b637e100b9b43/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L315-L364)・[バッファの契約テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L9) | **保留:** 最初の 3 入力は各 0 件。<br>**確定:** `2.000 s` で `1.000 / 1.015 s` の組、`1.060 s` の組の順に 2 件を返し、`2.000 s` は保留する。<br>**分離:** 統合幅外の観測は別の組にし、遅延判定で除外した観測は確定結果に含めない。 |
| AC-02 / S-02 | `TrackerPacketGenerator.Generate` | 観測時刻 `12,500,000,000 ns`、ボールの X 座標 `1,200 mm`、X 方向速度 `2,500 mm/s` の確定フレームを渡す。 | T-02 [単位変換の契約テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerPacketGeneratorContractTests.cs#L86)と[変換例](tracker-architecture-io.md#時刻位置速度の変換例) | `timestamp` は観測時刻の `12.5 s`、`Pos.X` は `1.2 m`、`Vel.X` は `2.5 m/s`。 |
| AC-03 / S-03 | `TrackerPacketGenerator.Generate` | 主対象を指定した複数のボールとロボットを渡す。キックは移動中と停止後をそれぞれ確認する。キックも浮遊球もないフレームでも機能フラグを確認する。 | T-03 [パケット生成の契約テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerPacketGeneratorContractTests.cs#L9) | 主対象を `Balls[0]` に置き、補助球は可視性・最終観測時刻・内部追跡 ID で安定して並べる。ロボットは黄 → 青、各チーム内は ID 昇順。機能フラグは常に `DetectKickedBalls` → `DetectFlyingBalls` → `DetectMultipleBalls` の順。`kicked_ball` は移動中だけ出力する。 |
| AC-04 / S-04 | `TrackerEngine.Update` | 設定プロファイルの切替、通常の形状更新、初期化条件を満たす形状の大幅変更を区別する。 | T-04 [形状とプロファイルの契約テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs#L9)。通常の形状更新は既存テストの直接の確認対象に含まれないため、[実装の形状更新分岐](https://github.com/ibis-ssl/Duck/blob/ea89683c60e22b7252617d6be10b637e100b9b43/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L69-L84)を参照する。 | **通常更新:** 形状のスナップショットを更新し、追跡状態を維持する。<br>**初期化:** 切替や大幅変更で旧未確定観測を破棄する。同じ更新に確定があれば、該当する `ProfileSwitched` または `GeometryReset` を `WorldFrameCommitted` より先に返す。<br>**採番:** 初期化後も確定フレーム番号を継続する。 |
| AC-05 / S-05 | `DispatchResult` | 確定 0 件、初期化通知のみ、確定フレームありを区別する。複数件の例には 2 件の確定フレームと対応するイベントを与える。 | T-05 既存確認は[フレーム反映テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs#L12)・[初期化と切替のテスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/TrackerCoordinatorResetAndProfileTests.cs#L12)。変換を呼ばない条件と複数件の出力順の根拠は [`DispatchResult` と `PublishFrame`](https://github.com/ibis-ssl/Duck/blob/ea89683c60e22b7252617d6be10b637e100b9b43/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11-L72)。この 2 点を呼び出し回数・順序で直接確認するテストは追加対象。 | `EmittedEvents` の順に処理する。各確定フレームで保存 → 変換・配信処理 → 通知を行い、中間フレームを落とさない。確定 0 件では変換・配信処理を呼ばない。初期化イベントがあれば、確定件数にかかわらず最新状態を消去してから通知する。 |

## テスト内容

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
