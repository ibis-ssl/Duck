# 表示・受け入れ条件・テスト

[全体設計と目次](../tracker-architecture-plan.md#実装方針)の詳細です。配信後の表示と、全体を検証するときの条件をまとめます。

## 概要と全体図上の担当範囲

画面表示のデータ経路と受け入れ条件・テストを対応づける。条件ごとに対象処理、前提入力、期待結果が追えるようにする。

![全体図上の担当範囲（表示・受け入れ条件・テスト）](../Figures/tracker-architecture-verification-scope.dio.svg)

診断と画面表示は保持された最新結果を参照します。受け入れ条件は、その結果を作る追跡更新や公式形式の出力も対象とします。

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

最初の列は、受け入れ条件（AC）と実行時の事象（S）の対応を示します。

| AC/S&nbsp;ID | 対象処理 | 前提・入力例 | 確認方法 | 合格基準 |
| --- | --- | --- | --- | --- |
| `AC-01`<br>`S-01` | `TrackerEngine.Update` | 統合幅 20 ms、並べ替え幅 50 ms で `1.000 / 1.015 / 1.060 s` の検出を順に渡し、続けて `2.000 s` を渡す。到着順や遅延到着も変えて確認する。 | T-01 [この時刻例のテスト](https://github.com/ibis-ssl/Duck/blob/ea89683c60e22b7252617d6be10b637e100b9b43/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L315-L364)・[バッファの契約テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L9) | **保留:** 最初の 3 入力は各 0 件。<br>**確定:** `2.000 s` で `1.000 / 1.015 s` の組、`1.060 s` の組の順に 2 件を返し、`2.000 s` は保留する。<br>**分離:** 統合幅外の観測は別の組にし、遅延判定で除外した観測は確定結果に含めない。 |
| `AC-02`<br>`S-02` | `TrackerPacketGenerator.Generate` | 観測時刻 `12,500,000,000 ns`、ボールの X 座標 `1,200 mm`、X 方向速度 `2,500 mm/s` の確定フレームを渡す。 | T-02 [単位変換の契約テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerPacketGeneratorContractTests.cs#L86)と[変換例](tracker-architecture-io.md#時刻位置速度の変換例) | `timestamp` は観測時刻の `12.5 s`、`Pos.X` は `1.2 m`、`Vel.X` は `2.5 m/s`。 |
| `AC-03`<br>`S-03` | `TrackerPacketGenerator.Generate` | 主対象を指定した複数のボールとロボットを渡す。キックは移動中と停止後をそれぞれ確認する。キックも浮遊球もないフレームでも機能フラグを確認する。 | T-03 [パケット生成の契約テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerPacketGeneratorContractTests.cs#L9) | 主対象を `Balls[0]` に置き、補助球は可視性・最終観測時刻・内部追跡 ID で安定して並べる。ロボットは黄 → 青、各チーム内は ID 昇順。機能フラグは常に `DetectKickedBalls` → `DetectFlyingBalls` → `DetectMultipleBalls` の順。`kicked_ball` は移動中だけ出力する。 |
| `AC-04`<br>`S-04` | `TrackerEngine.Update` | 設定プロファイルの切替、同じ寸法の再送、[初期化条件を満たす寸法変更](tracker-architecture-settings.md#フィールド寸法による初期化)を区別する。 | T-04 [形状とプロファイルの契約テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs#L9)と[同じ寸法の再送・しきい値の回帰試験](../../../Tracker.Tests/TrackerUnchangedGeometryTests.cs)。 | **通常更新:** 形状のスナップショットを更新し、しきい値 0 mm でも同じ寸法なら追跡状態を維持する。<br>**初期化:** 切替や条件を満たす寸法変更で旧未確定観測を破棄する。同じ更新に確定があれば、該当する `ProfileSwitched` または `GeometryReset` を `WorldFrameCommitted` より先に返す。<br>**採番:** 初期化後も確定フレーム番号を継続する。 |
| `AC-05`<br>`S-05` | `DispatchResult` | 確定 0 件、初期化通知のみ、確定フレームありを区別する。複数件の例には 2 件の確定フレームと対応するイベントを与える。 | T-05 既存確認は[フレーム反映テスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs#L12)・[初期化と切替のテスト](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Tests/TrackerCoordinatorResetAndProfileTests.cs#L12)。変換を呼ばない条件と複数件の出力順の根拠は [`DispatchResult` と `PublishFrame`](https://github.com/ibis-ssl/Duck/blob/ea89683c60e22b7252617d6be10b637e100b9b43/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11-L72)。この 2 点を呼び出し回数・順序で直接確認するテストは追加対象。 | `EmittedEvents` の順に処理する。各確定フレームで保存 → 変換・配信処理 → 通知を行い、中間フレームを落とさない。確定 0 件では変換・配信処理を呼ばない。初期化イベントがあれば、確定件数にかかわらず最新状態を消去してから通知する。 |

## テスト内容

詳細な追跡処理の事象・受け入れ条件・テストは [追跡エンジンの詳細設計](tracker-core-engine-detail-design.md) に記す。

### 現行の検証範囲

上表の AC-01〜AC-05 を Tracker.Core の現行の合否条件とする。テストコードの所在は各行の「確認方法」を参照する。可視性減衰・最終接触者・場外退出・形状変更時の初期化・遅延パケットも、次の契約テストで確認する。

- [ボール可視性の減衰](https://github.com/ibis-ssl/Duck/blob/80b8e8e08bb9ecb795ba1c145d04641e6f78cd2a/Tracker/Tracker.Tests/Contracts/TrackerEngineBallTrackingContractTests.cs#L238)
- [最終接触者](https://github.com/ibis-ssl/Duck/blob/80b8e8e08bb9ecb795ba1c145d04641e6f78cd2a/Tracker/Tracker.Tests/Contracts/TrackerEngineKickContactContractTests.cs#L81)
- [場外退出](https://github.com/ibis-ssl/Duck/blob/80b8e8e08bb9ecb795ba1c145d04641e6f78cd2a/Tracker/Tracker.Tests/Contracts/TrackerEngineBallLeftFieldContractTests.cs#L17)
- [形状変更時の初期化](https://github.com/ibis-ssl/Duck/blob/80b8e8e08bb9ecb795ba1c145d04641e6f78cd2a/Tracker/Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs#L85)
- [遅延パケット](https://github.com/ibis-ssl/Duck/blob/80b8e8e08bb9ecb795ba1c145d04641e6f78cd2a/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L137)

Raw / Tracked の表示状態は [TrackedVisionViewStateTests](https://github.com/ibis-ssl/Duck/blob/80b8e8e08bb9ecb795ba1c145d04641e6f78cd2a/Tracker/Tracker.Tests/TrackedVisionViewStateTests.cs#L24) と [VisionLiveComparisonViewStateTests](https://github.com/ibis-ssl/Duck/blob/80b8e8e08bb9ecb795ba1c145d04641e6f78cd2a/Tracker/Tracker.Tests/VisionLiveComparisonViewStateTests.cs#L23) で確認する。これらは表示に渡すデータのテストです。実際の画面での切り替えは、別途確認します。

AC-05 で示した通り、確定 0 件時に変換・配信処理を呼ばないことと、複数確定フレームの処理順を直接確認するテストは、追加検証の対象として残す。

### 同じ寸法を再送する録画での比較

公式 SSL ログを先頭から再計算し、同じ受信時刻の区間を比較した。旧比較ログの生成器は、フィールドの長さ・幅のしきい値を 0 mm にする。比較出力では、直前の出力から 33 ms 未満の行を系列ごとに省く。

| 入力と数え方 | 修正前 | 修正後 |
| --- | --- | --- |
| 20 秒、カメラ検出 870 枚での追跡の初期化 | 20 回 | 0 回 |
| 同じ 20 秒の確定フレームで青 8 を出力した枚数 | 7 / 870 枚 | 0 / 870 枚 |
| 同じ区間を旧比較ログの生成器に通した後の青 8 | 4 / 445 枚 | 0 / 443 枚 |
| 別の 12 秒で継続して検出された青 9 の比較出力 | 283 / 283 枚 | 283 / 283 枚 |

20 秒の区間ではカメラから青 8 が 5 枚届いた。修正後も観測は変わらず、短い検出を追跡結果に残さなくなった。黄 0 は確認が揃うまで最初の 4 枚では出力せず、初出が 82.7 ms 後ろになった。修正後は記録された ER-Force より 8.5 ms 早い。別の 12 秒では、間引く前も青 9 を修正前後とも 561 枚すべてで出力した。映像による機体の確認は行っていない。

しきい値だけを同梱設定と同じ 500 mm にした対照では、同じ 20 秒で初期化は修正前後とも 0 回だった。この比較には、通常起動の全設定、実機試走、録画の全区間は含めない。[比較の条件と差分](https://github.com/ibis-ssl/Duck/pull/390)を参照する。
