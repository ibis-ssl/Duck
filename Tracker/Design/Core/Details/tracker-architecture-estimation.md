# ロボット・ボールの追跡とカメラ統合

[全体設計と目次](../tracker-architecture-plan.md#実装方針)の詳細です。全体図の追跡エンジンが観測を統合し、位置や速度を推定する処理です。

## 概要と全体図上の担当範囲

ロボットを [ER-Force 方式](tracker-robot-comparison.md)で追跡します。
ER 方式では、同じ箇所で機体ごとに候補を更新し、組の最後の撮影を処理した時点の結果を返します。

![全体図上の担当範囲（ロボット・ボールの追跡とカメラ統合）](../Figures/tracker-architecture-estimation-scope.dio.svg)

受信済みの検出情報を `TrackerEngine.Update` が受け取り、観測を時刻でまとめます。確定する組ごとにボールをカメラ間で統合し、機体ごとの候補を更新して、確定した状態と派生イベントを結果の反映へ渡します。

### 検出情報から追跡結果まで

![検出情報から追跡結果まで](../Figures/tracker-architecture-estimation-flow.dio.svg)

青は処理、黄は判定、灰は確定結果なしで戻る状態を示します。

| 図の処理・状態 | 担当クラスと関数 | 結果 |
| --- | --- | --- |
| 検出情報を受け取る | [`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 遅延判定を通過した検出情報を保持する。 |
| 観測を時刻順にまとめる | [`TrackerEngine.FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 観測時刻で並べ、統合の時間幅で組にする。 |
| 確定できる観測の組がある？ | [`TrackerEngine.FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 確定境界までに閉じた組を選ぶ。形状の大幅変更による強制確定では残っている組を選ぶ。 |
| 確定結果なし | [`TrackerEngine.FlushCommittedFrames`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) | 未確定の組は保留する。初期化イベントまで抑止するわけではない。 |
| カメラ別のボール状態を更新 | [`TrackerEngine.UpdateCameraBallTrackStates`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L11) | 確定する観測の組からカメラごとのボール状態を更新する。 |
| ボールを統合し、候補を選別 | [`TrackerEngine.CollectMergedBallStates`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L193)、[`TrackerEngine.AssignMergedBallIdentity`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L309)、[`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L114-L140) | ボールの状態を統合して識別子を割り当て、可視性・主対象の継続・補助候補の観測条件を使って出力対象を選ぶ。 |
| 機体ごとに候補を更新 | [`RobotTrackingSession.Update`](../../../Tracker.Core/Engine/TrackerEngine/RobotTrackingSession.cs) | 同じ色と機体番号の観測を撮影ごとに処理する。 |
| 機体ごとに出力を選ぶ | [`RobotTrackingPipeline.Step`](../../../Tracker.Core/Engine/RobotTracking/RobotTrackingPipeline.cs) | 候補から 1 台分の位置と速度を返す。有効な候補がなければ出力しない。 |
| 確定状態とイベントを返す | [`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101)、[`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 観測の組ごとの確定状態とイベントを `TrackerUpdateResult` で返す。 |

## アルゴリズム設計

追跡は決定的な古典的手法とし、状態推定には線形 Kalman filter を使う。パーティクルフィルターや学習に基づく推定方式は使わない。

ボールと後続処理では、TIGERs の次の実装を参考にする。

- `VisionFilterImpl`
  - カメラごとの処理、統合、品質評価、公開周期の分離
- `BallFilterPreprocessor`
  - ボール追跡処理群の統合、キック検出、キック推定の前処理分離
- `BallTracker`
  - 個々のボールの Kalman filter、追跡状態の健全度、追跡状態が確立したかの判定、外れ値の除外
- `TrackerPacketGenerator`
  - フィールド全体の状態表現から official tracker proto への専用変換
  - 競技規則の判定側が、未加工の入力パケットを直接扱わずに済む責務境界を保つ

寄せる対象は「考え方」と「責務分離」であり、Java の構造そのものを複製することではない。

### TIGERs との対応関係

- `VisionFilterImpl`
  - 本設計では `TrackerCoordinator` と `TrackerEngine` の分担に相当
- `BallTracker`
  - 本設計のカメラごとのボール追跡状態に相当
- `BallFilterPreprocessor`
  - 本設計のボール統合、キック検出、キック推定の前処理段に相当
- `TrackerPacketGenerator`
  - 本設計の `TrackerPacketGenerator` にそのまま相当
- `BotBallContactAutoRefCalc`
  - 本設計の `BallContactState` と最終接触者計算に相当
- `BallLeftFieldAutoRefCalc`
  - 本設計の `BallLeftFieldState` に相当

### 全体方針

- カメラごとの未加工の観測を時系列順に処理する
- ボールはカメラごとにいったん局所的に追跡し、その結果を統合してフィールド全体の状態を作る
- 対象の識別はボール / チーム / ロボット ID で分けて管理する
- 対応付けは明示的な規則で決める
- 状態推定の動作は設定で調整できるようにする
- 推定処理には直線運動を前提とする Kalman filter を使う
- ボールについては、追跡本体と、キックや追加の付随情報を推定する処理を分離する
- ボールはカメラごとの追跡状態を不確かさに応じて重み付けし、フィールド全体の状態を作る。統合後に別の状態推定は重ねない。
- ボールの追跡 ID を次のフレームに引き継ぐため、前フレームの位置・速度・最終観測時刻を保持する。

ボール追跡の実装契約:

- カメラごとのボールの追跡状態は、観測値をそのまま上書きする簡易追跡ではなく、予測と観測更新を持つ線形 Kalman filter で更新する
- 各追跡状態は少なくとも状態の推定値と共分散相当の不確かさを保持する
- `ProcessNoise` は `KalmanProcessNoiseScale` を通して process noise の共分散へ、`MeasurementNoise` は `MeasurementNoiseVarianceScale` を通して measurement noise の共分散へ反映する。`Gate` は、観測値と予測値の差や距離に基づき、観測を追跡状態へ対応付けてよいかの判定に使う
- `KalmanInitialVelocityVariance`、`KalmanProcessNoiseScale`、`MeasurementNoiseVarianceScale` は設定プロファイルごとの外部設定値とし、静止時の検出情報の小さな揺れと移動への追従性の兼ね合いを、ソースコードの変更なしで調整できるようにする
- `VisibilityHalfLifeSeconds` は観測欠測時の追跡状態の生存管理に使う値であり、Kalman の共分散更新を省略する理由にはならない
- フィールド全体の状態を統合する際の不確かさは、カメラごとの Kalman filter の更新後の不確かさから導く
- 単純な等速外挿、観測値による上書き、手動での不確かさの加算だけで済ませる実装は、この契約を満たさない

段階分割:

1. raw vision の正規化
2. カメラごとにボールを追跡し、カメラ間で統合
3. 機体ごとにロボットを追跡
4. キック・接触・ボールの場外退出の計算
5. 公式の通信形式への変換
6. 競技規則の判定で使うイベント通知

### キック検出の入力と結果

観測の組を確定する際、統合後の主対象ボールと直近の接触状態から、新規キックを判定する。[`UpdateKickState` から呼ぶ `TryCreateKickEventState`](https://github.com/ibis-ssl/Duck/blob/d73c8c0e92df48a76aa61be635a6e1744f6dfd3f/Tracker/Tracker.Core/Engine/TrackerEngine/Kick.cs) は、推定した平面速度が閾値に達し、直前の速度が閾値未満で、直近の接触者がいるときに新規キックを返す。

同じ観測例では、カメラ1で `1.000 s` にボールを `x = 0 mm`、接触した黄ロボット4を `x = 80 mm` に観測し、`1.100 s` にボールを `x = 110 mm` に観測する（ロボットの観測なし）。両ウィンドウは `0` とする。

| キック速度閾値 | `1.100 s` の確定結果 |
| --- | --- |
| 既定値 `800 mm/s` | 黄4の平らなキックを検出する。`WorldFrameCommitted` → `KickDetected` → `ContactChanged` の順に返す。 |
| `1,200 mm/s` | `KickedBall` は `null`。`WorldFrameCommitted` → `ContactChanged` の順に返す。 |

比較元は[キック・接触の契約テスト](https://github.com/ibis-ssl/Duck/blob/d73c8c0e92df48a76aa61be635a6e1744f6dfd3f/Tracker/Tracker.Tests/Contracts/TrackerEngineKickContactContractTests.cs)。検出後の継続・停止は[イベントの詳細](tracker-architecture-events.md)を参照。

### ロボット追跡

同じ色と機体番号の組を 1 台として扱います。複数のカメラから得た位置を単純に平均せず、撮影時刻ごとに予測と観測の差で候補を更新します。

例えば黄 5 を見失っても、有効な候補があれば短時間は予測を返します。最後の観測から 200 ミリ秒を超えた候補は削除します。候補が 1 件で更新回数が 5 回以上なら期限は 1 秒です。欠測による可視性の減衰はありません。

[ER-Force 由来の処理と Duck 独自の重複判定](tracker-robot-comparison.md#撮影から出力まで)を参照してください。

### 観測が欠落したときの状態例

全体設計の「追跡を更新」の内部で、確定する観測の組ごとに行うカメラ単位のボール追跡を示す。

![ボールの観測、予測だけの更新、復帰と削除](../Figures/tracker-architecture-estimation.dio.svg)

| 図の処理・状態 | 担当クラスと関数 | 意味 |
| --- | --- | --- |
| `BallTrackState を保持` | 状態・入力・出力 | 既存のカメラ別追跡状態。 |
| `カメラ別の追跡状態を更新` | [`TrackerEngine.UpdateCameraBallTrackStates`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L11) | 確定する観測の組ごとに更新する。 |
| `既存 track に割り当てた ボール観測あり？` | [`TrackerEngine.UpdateCameraBallTrackStates`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L11) | 対応付けを済ませた観測の有無を調べる。 |
| `観測で補正｜例 1.100 s` | [`TrackerEngine.CreateObservedBallTrackState`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L113) | 既存の同じ追跡 ID の状態を予測し、観測で補正する。 |
| `観測なし｜例 1.050 s` | [`TrackerEngine.CreatePredictedBallTrackState`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L139) | 観測が欠落した状態を予測し、可視性と品質を減衰する。 |
| `予測結果があり Visibility > 0.01？` | [`TrackerEngine.UpdateCameraBallTrackStates`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L11) | 寿命超過による予測結果なし、または可視性 0.01 以下なら削除する。 |
| `camera-local track を削除` | [`TrackerEngine.UpdateCameraBallTrackStates`](https://github.com/ibis-ssl/Duck/blob/09aaaa70eee4301965bf09d15d09876dd0a1aea3/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L11) | カメラ別の追跡一覧から取り除く。 |
| `予測だけの BallTrackState を保持` | 状態・入力・出力 | 予測値を保持し、次の組であらためて観測との対応を調べる。 |

例えばあるカメラで 1.000 s の組にボールの観測があり、1.050 s の組ではその観測が欠落した場合、`BallTrackState` は予測だけで更新される。最後に見えた時刻を維持し、可視性と品質は減衰する。1.100 s の組で予測に対応する観測が戻れば同じ追跡状態を補正する。欠落が続き、例えば保持時間を 1 s としたときに最後の観測から 1 s を超えた組を処理するか、可視性が 0.01 以下になれば、そのカメラの `BallTrackState` を削除する。時刻は観測の組の処理時刻であり、観測パケットを受信しないだけで直ちに削除することはない。


### ボール追跡

ボールは ID がないため、対応付けを明示設計する。

TIGERs の `BallTracker` と `BallFilterPreprocessor` に合わせ、ボールの処理は、個別の追跡状態群を扱う段階と、主対象のボールを決めてキックを推定する段階の 2 段に分ける。

処理段階:

1. カメラごとの未加工のボール観測を正規化する
2. カメラごとにボール追跡状態群を維持する
3. 追跡状態ごとに予測位置との距離と最大速度上限で外れ値を除外する
4. 更新できた追跡状態は健全度を上げ、まだ確立していない追跡状態と、観測を重ねて確立した追跡状態を分ける
5. カメラをまたいでボール追跡状態群を統合する
6. 状態推定処理で得られた直前のボール位置の近くを優先する探索半径で、主対象の候補を絞る
7. 古くなった追跡状態は可視性を減衰し、閾値以下で除外する
8. 主対象のボールを競技規則上重要な優先度で 1 つ選ぶ

TIGERs 由来で重視する点:

- `BallTracker` 単位の Kalman filter
- 追跡状態の健全度と、観測を重ねて追跡状態が確立したかの判定
- 最大速度による外れ値除外
- 直前のボール位置や空中ボール投影位置を基準にした探索半径
- カメラごとに 1 つまでの代表追跡状態を選んで統合する考え方

ボールごとの生存管理:

- 生成直後は、まだ追跡状態が確立していないものとして扱う
- 一定回数の更新後に、追跡状態が確立したとみなす
- まだ追跡状態が確立していないボールは、主対象の候補としての優先度を下げる
- primary ball 以外の secondary ball は、3 回以上観測されて追跡状態が確立したものだけを外部出力する
- 1 回だけ検出された、実体のない補助対象のボールは、camera-local track として短時間残せる。ただし、追跡結果・表示画面・公式形式のパケットへは出さない
- 長時間更新されない追跡状態は削除する

ボールの状態表現:

- 状態量
  - `x, y, z, vx, vy, vz`
- 観測量
  - `x, y, z`
- 推定
  - 等速移動

ボール追跡の Kalman filter 要件:

- カメラごとのボールの各追跡状態に線形 Kalman filter を持たせ、観測による更新と、欠測時の予測を分ける
- `ProcessNoise` と `MeasurementNoise` は、ボールを追跡する Kalman filter の共分散更新に直接使う
- `Gate` は新規観測を既存ボール追跡状態へ結び付ける可否判定に使い、対応付け失敗時だけ新規追跡状態を生成する
- 追跡状態の不確かさは、観測の信頼度の単純な逆数ではなく、Kalman filter の観測更新後の共分散から導く
- カメラをまたぐ重み付き統合では、ボールの Kalman filter の観測更新後の不確かさを重みに使う
- 追跡状態の健全度、追跡状態の確立、可視性の管理は、Kalman filter による更新とは別の責務とし、状態推定の代わりにはしない
- 欠測により可視性が十分低下した更新の途絶えた追跡状態は内部状態として短時間残せるが、追跡フレーム / 表示画面 / 公式形式のパケットへ出し続けてはならない
- 外部出力の可否は `OutputVisibilityThreshold` で判定する。`TrackLifetimeNs` の基準値は `1.0s` とする。

複数のボール対応:

- 内部では `TrackedBallState` を複数保持する
- 外部の `TrackedFrame.Balls` には primary ball と、追跡状態が確立した secondary ball だけを出す
- `Balls[0]` は主対象のボールに固定する
- 主対象の選定では直前の主対象の追跡状態を優先し、その後に可視性、経過時間、フィールド上の重要度、直近の接触との整合を使う
- secondary ball は出力規則節の安定した並べ替えに従う。ただし、1 観測フレームだけに現れた誤検出を抑えるため、まだ追跡状態が確立していないものは出力しない

### カメラ統合

複数のカメラから同じボールが見えるときは、単純平均ではなく「規則に基づく候補選別 + 不確かさに応じた重み付き統合」を行う。

- まず位置の近さによる判定と ID 規則で同一候補を束ねる
- ボールでは、状態推定処理で得られた直前のボール位置、または浮き球キックの投影位置の近くにある camera-local track だけを、主対象の候補に残す
- ボールはカメラごとに代表追跡状態を 1 つ選んでから統合する
- 統合自体はカメラごとの状態推定の内部状態の不確かさを重みとして使う
- ボール観測の信頼度は、不確かさの算出に反映する。
- 統合後のフィールド全体には、別の状態推定を重ねない
- `TrackedBallState` は、camera-local track 群から追跡フレームごとに合成した フィールド全体の状態を表すスナップショットとする

統合時の安定性要件:

- 同時刻近傍の観測のみを統合対象にする
- 明らかに古いカメラ追跡状態は統合対象から外す
- 統合順序で結果がぶれないよう、安定した並び順を持つ
- 統合前に候補を、カメラ ID、カメラ内の追跡 ID の順で安定して並べ替える
- 不確かさが同じ場合の候補選択は、カメラ ID とカメラ内の追跡 ID で決める

### ER-Force 地上・飛行球比較の内部基礎

ER-Force の動作と照合するための地上・飛行球候補を `Tracker.Core.Balls` に置く。
現行の球追跡・周期配信・公開パケット生成は上記の方式を継続する。この内部基礎の入口は比較テストだけが使用する。

| 部品 | 担当 |
| --- | --- |
| `BallInput`、`BallCameraRegistry` | 受信時に生観測を複製し、完全な三次元カメラ校正を反映する。入力時刻と撮影時刻を区別し、元カメラの観測順を保持する。 |
| `ErForceBallGroundMotion` | 地上球の二次元運動と補正済み状態・照会時の予測を分離する。摩擦係数は比較条件として与える。 |
| `ErForceBallGeometry` | 円弧とドリブラー面の幾何、カメラ位置に応じた遮蔽・観測偏差を評価する。 |
| `ErForceBallGroundCandidate` | 観測数、カメラ別の候補、継承関係、信頼度、不可視状態、候補時刻と地上・飛行運動を保持する。 |
| `ErForceGroundBallSession` | 周期開始で失効を評価し、各受信パケットの機体状態を得てから球を更新する。主球の候補カメラを機体照会へ渡し、同一周期には確定した比較スナップショットを返す。 |

比較セッションの入力は、受信境界で復元済みのナノ秒時刻、球の生の XY・画像上の面積、観測時刻と世界照会時刻の機体姿勢である。
未校正カメラは球を生成しない。近傍球数は観測領域の内外を含む生検出から数え、同じカメラの候補と他カメラからの複製を区別する。
飛行中は投影位置から厳密 350 mm 未満、飛行で受理できない観測は地上状態から厳密 450 mm 未満とし、成熟した最古候補と信頼度によって比較用主球を選ぶ。
候補の空フレーム進行には主カメラの最終時刻を使用する。観測キュー・候補時計・世界照会時計を分離し、同一周期の再照会による更新の重複を防ぐ。

比較の制約:

- 部品単体の照合では観測条件と機体姿勢をテスト側で確定する。撮影時計が欠ける場合は飛行履歴を初期化し、地上比較を継続する。元飛行フィルタに既知の撮影時計を与える条件と区別する。退化した機体外周への射影や未確定の候補距離は例外で示す。例外となったセッションは破棄する。
- 世界照会の逆行と周期より未来の観測は比較外とする。カメラ内の同一・逆行観測は除外する。カメラをまたいだ球候補は後述の候補単位の時計境界に従う。機体の観測時照会と世界公開時の照会も後述の規則で区別する。
- 校正が退化する場合や完全同値の複数候補の並び順は、元実装の数値挙動と物理妥当性を区別して評価する。
- 候補識別子と内部座標は比較用であり、通常公開トラック ID、イベント、可視性、設定値、配信元名との統合は採用段階で定義する。

参照した ER-Force はコミット [9814d057](https://github.com/robotics-erlangen/framework/tree/9814d05763a426f24e5bb134ad7ae2607c64b71e)。
球候補の受信・失効・選択は [tracker.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp)、
候補の状態とカメラ別の関連付けは [balltracker.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/balltracker.cpp)、
地上運動と観測補正は [ballgroundfilter.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundfilter.cpp) と [kalmanfilter.h](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/kalmanfilter.h)、
遮蔽と接触の幾何条件は [ballgroundcollisionfilter.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundcollisionfilter.cpp) を参照した。

この比較基礎は、固定版の実行結果と数式・状態契約から C# の部品として記述し、元の C++ ファイル、コメント、元のテストファイル、原本ログ、外部依存を追加せずに比較する。
元ソースの GPL-3.0-or-later と Duck の MIT は別に扱う。元原文を使用した内部オラクルは製品のソース配布に含めない。
照合結果は同じ入力条件での動作の根拠であり、全機能の同等性やライセンスの適合性を保証するものではない。

#### 地上の接触と不可視追跡

比較用の地上候補に、機体との接触位置・旋回追従・速度履歴を扱う `ErForceBallContact` を接続する。
機体識別子（チームと番号）、機体の現在・過去姿勢、並進速度、角速度を使い、観測時刻と世界照会時刻の値を区別する。
コマンド情報が欠ける場合は固定元と同様にドリブラーの活動を偽として比較する。

- 接触状態が残る球を再捕捉したとき、確定交差または空更新6回以上なら地上運動を再初期化する。接触なしの再捕捉は観測補正を継続する。将来の機体交差が消失した高速ボレーも別条件で再初期化する。
- 主カメラの新しい空フレームでは、確定済み接触の追従、機体外周との交差、16回以上の近接ドリブル観測による旋回、低速のドリブラー近接を順に評価する。
- 世界照会は接触点の位置を補正する。速度の上書きは観測後の経過整数ミリ秒が150を超える場合、旋回追従中、または最後の非交差速度が2 m/s未満の場合とする。補正済み地上運動と報告位置を分けて保持する。
- 接触状態がある間の関連付けは、地上予測からの距離と直前の報告位置からの距離の小さい方を使う。厳密450 mm未満の受理条件を維持し、カメラ継承では接触履歴を値として複製する。
- 最高速度の履歴を機体近傍・大加速の区切りで集計する。飛行出力を選んだ場合も地上側の観測から最高速度を集計する。

固定元の接触・速度状態は [ballgroundcollisionfilter.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundcollisionfilter.cpp)、[robotfilter.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L403-L426) の状態契約と同一入力の値で比較する。
既存の公開キック・接触イベント、配信設定・DTOは維持し、現行の公開経路とは状態を分離し、内部の比較用周期世界でこのセッションを呼び出す。

#### 飛行と跳ね返りの比較

`ErForceBallFlight` は候補ごとの観測窓、発射状態、再構成済み区間を保持する。地上・飛行の両方へ同じ受理観測を時刻順に適用する。
`ErForceBallFlightFit` は二眼を含む投影観測と動的カメラ校正から放物線を再構成する。次の表は内部比較状態の責務であり、既存公開球の出力形式を変更しない。

| 項目 | 内部の比較契約 |
| --- | --- |
| 発射の検知 | 滑動窓の最大8観測のうち最後の4観測から離脱距離・速度増分・初期ドリブラー近接を判定する。指令を併用しても視覚判定を通す。0 より大きく 0.5 未満のキック強度の観測指令は線形に分類し、発射窓の指令をビット和で集約する。集約結果が線形のみなら再構成を打ち切り、線形と浮き球の両方なら視覚による判定を継続する。 |
| 再構成 | 候補生成時刻からの単精度秒を使い、6未知数の撮影時計による投影解、3未知数の復元時計による方向拘束解、4未知数の地上対照を区別する。過去に作った投影方程式を保持し、新規観測はその時の校正を使う。開始位置重みは 0.1 から始め、開始位置差が 30 mm を超える間 1.2 倍し、収束後は下げて次回へ引き継ぐ。 |
| 最小二乗 | `ErForceFlightLeastSquares` は列ピボット付き直交三角分解（ハウスホルダー変換による QR 分解）で単精度行列を解く。相対許容による階数と実際の解法の有効ピボット数を区別する。積の累積には倍精度を使い単精度に丸めるため、固定元で使う線形代数ライブラリ Eigen のベクトル化演算と丸め順は異なる。同一入力で分岐・係数・残差を比較する。 |
| 採用と終了 | 視覚窓の発射後に浮き球検知と再構成済み区間の存在を別々に判定する。速度分布・再構成残差・高さ・観測数・指令を用いて、無拘束解または方向拘束解を選ぶ。発射後の衝突・同一機体の近接ドリブル・検知待ち・観測上限も評価する。 |
| 着地と跳ね | 重力加速度 9.81 m/s² の放物線区間を保持し、観測に応じて着地と跳ねを追加・修正する。同一終端カメラからの曲がり判定と時刻に基づく着地判定を区別する。平面・垂直速度の減衰倍率は比較用共有モデルで指定する（既定0.60、0.70）。照会時は区間を一時的に最大1回跳ねさせ、観測履歴を維持する。 |
| 関連付けと寿命 | 飛行区間があるときは照会位置を観測カメラへ投影し、厳密 350 mm 未満の最小距離を優先する。飛行側で受理なしの場合は地上候補を使う。カメラ間の継承は両運動・観測履歴を値としてコピーし、未適用キューは新規にする。主球が飛行中の場合は飛行候補の開始位置差をカメラ順位へ使う。主球選択では受理観測3回以上の候補を成熟候補とする。飛行中は地上不可視保持を適用せず、失効判定の期限は受理観測5回未満または成熟候補が複数なら 100 ms、受理観測5回以上かつ成熟候補が1件なら 1 秒とする。期限を厳密に超えた候補が失効判定の対象となる。 |
| 比較結果 | 飛行区間があるときは三次元位置・速度・着地点・観測済み跳ねを返し、地上候補の空フレーム照会を進めない。地上観測補正と最高速度集計は継続する。結果が地上のときは従来の地上・接触照会を使う。 |

固定参照は [ballflyfilter.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballflyfilter.cpp) の発射・再構成・跳ね・出力、[balltracker.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/balltracker.cpp) の二状態関連付けと世界照会である。検証では Eigen 3.4.0 を使う固定 C++ と独立した C# の数式・状態契約を同じ入力で比較する。元 C++・元コメント・元テストは製品ソースに含めない。
数値の一致は固定元の動作の根拠とする。飛行区間の存在は出力値の有限性と別の状態である。跳ね後の速度計算で撮影時刻が区間始点と同値になる退化入力では、ゼロ除算により位置・平面速度・着地点が非有限となる場合がある。内部比較では元の数値挙動を保持し、後続の公開アダプタでは全出力値の有限性を確認することを接続条件とする。長時間の観測欠落で1回分の予測後に高さが負となるなど、元の数値挙動と物理的妥当性を分けて記録する。実受信境界との接続と比較用出力の座標変換を次節に示す。公開球・イベントへの採用は後続段階で検討する。

#### 周期世界での比較

内部の `TrackerEngine.EnableBallWorldComparison` を観測開始前に呼び出した場合、通常の周期照会と同じ受信時刻・観測時計・周期から比較世界を進める。既定は比較未使用である。`ErForceWorldComparison` は球・機体候補の状態を独立に保ち、通常の球・機体・通知や設定を維持する。比較結果は最後の一周期の読み取り用スナップショットとして取得し、公開送信とは分ける。

| 時点 | 比較世界の処理 |
| --- | --- |
| 受信 | 周期機体観測と同じ単調受信時計・復元式 `受信時刻 − (Vision送信時刻 − 撮影時刻)` を使用する（伝送遅延の既定0）。比較の時刻原点とカメラ別受理時刻は、有効なwrapperから独立に決める。原球・原機体検出と観測領域を受信順に複製し、同じパケット内の同番号観測も列順を維持する。 |
| 校正 | 受信時に完全な三次元位置を持つ校正を登録する。旧値は不完全な任意校正値の更新から保持し、比較が受理したGeometryだけの寸法差によるリセット・プロファイル切替に合わせて候補と校正を初期化する。 |
| 周期開始 | 全機体の共通リセット起点は初めの周期時刻である。球と機体の候補を失効させる。 |
| 各パケット | 黄、青の順に機体観測を関連付ける。校正済みカメラについては球が0件の場合も観測時刻・そのカメラを希望して機体候補を照会し、同じ選択結果から各球の近傍機体を求める。校正が欠ける場合は機体観測だけを取り込む。 |
| 世界照会 | 主球の候補カメラを希望して現在時刻の機体候補を選び、球の主候補を再選択して世界出力を一度確定する。自カメラの空フレーム時刻・報告位置・接触と飛行の状態を進める。反復読み取りは追加の観測消費を行わない。 |

比較受信入口ではproto2の必須フィールドをwrapper全体で再帰確認する。必須項目が一つでも不足したwrapperは球・機体・Geometryの全体を比較から棄却し、累計数を記録する。明示した0値や任意項目の不足はこの検査を通過する。比較の時計原点、カメラ受理時計、候補・校正・世界周期を棄却wrapperから分離し、通常公開の受信・リセット処理は従来のまま扱う。

機体の比較候補には既存ER機体フィルタを用いる。リセット後100msを過ぎた観測時照会、500msを過ぎた世界照会では、候補の主カメラ受理数5以上を要する。希望カメラの適格候補を優先し、選んだ候補を先頭へ移す。黄・青と番号の組で識別し、観測時機体の順序は黄→青、各チーム内番号昇順である。等距離の近傍機体は先頭の候補が残る。過去中心は最後に確定したKalman予測（補正前）、現在中心と速度は照会時刻へ進めた状態から得る。既存のSSL座標（mm、rad）を内部の `(-Y, X) / 1000` メートル系へ変換し、方位の回転を一度だけ適用してドリブラー中心を機体前方80mmに置く。この接続はVisionのみで実施し、無指令としてキック・ドリブラー活動を偽、強度0を供給する。

主球比較には地上・接触・飛行の既存比較部品を接続する。物理モデルは呼び出し時に明示する。固定元の実機設定は減速度0.33 m/s²、平面・垂直速度の減衰倍率0.60・0.70、シミュレータ設定は0.35・0.71・0.57である。Vision Geometryのモデル値と実際に採用されたモデルは別である。固定元は設定ファイルと追跡指令から物理モデルを更新し、Geometryの値を自動反映する方式は採用していない。

比較用の隔離プロトコル生成器は内部の主球を一球としてSSL座標 `(Y,-X,Z)` に戻し、機体は青→黄、各番号昇順、単球・機体の可視性は未設定、飛行検知能力を付与する。原点の有限な球を維持し、空リストと区別する。位置・速度・着地点の全値が有限かつ高さが非負であるときだけ球を出力候補とする。内部比較の非有限・負高さは分類して保存する。通常の公開方式（主球を先頭に出し副候補も保持）と練習時に受信側が副球を選ぶ契約を保つため、この生成器は通常の配信に接続しない。

比較の制約:

- 世界公開時は、候補の確定時刻が照会時刻より新しい場合に除外する。観測時の照会は機体候補を選び、先頭から照会時刻以前の待機観測を補正に適用した後、固定元の時間差の符号を保って照会時刻の値を予測する。予測した値は確定状態へ書き戻さない。機体観測のカメラ間逆行は後述の受理規則に従う。球は候補ごとに判定する。生成時刻、最終適用時刻または地上運動の確定時刻が観測より新しい候補と、同じカメラの待ち行列末尾より古い観測を分離する。別カメラの未来の待機観測だけが残る候補は、先頭から観測時刻以前のデータだけを適用して関連付ける。未適用の観測は継承先へコピーせず、元候補に残す。寿命基点や最後の照会時刻だけではこの関連付けを制限しない。分離した候補があるパケットでは適格な同カメラ候補への受理を継続し、受理した同カメラ候補がない球の新規生成・継承を保留する。比較では該当パケット数、分離候補数（候補照会ごとの累計）、保留観測数を別々に記録する。元の受信順を維持し、時刻の並べ替えや丸めは行わない。分離した候補の固定元出力は未確定である。
- 同一パケットで既存の球を更新し、新しい球候補も追加したとき、Duck は最初の観測が未適用の候補を現在の位置に残し、距離が確定した候補だけを元の枠内で並べ替える。次の観測処理で初回の位置が適用されると、その候補も通常の距離順に加わる。飛行中の主球がある場合は、飛行候補の開始位置の残差が順位を決める。これにより機体・主球の周期配信が続く。固定元（ER-Force）では[初期化](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/balltracker.cpp#L25-L38)時点で最終観測位置が未定義のまま[全候補の距離順を更新する](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L188-L210)。観測適用前の候補を固定するのは、この未定義の場合に限った Duck の規則である。
- 無指令条件で単眼・複数カメラの生Vision、校正、周期を比較する。実機で実際に使った物理モデル、固定原版の同一受信境界、フィールド反転・仮想変換、機体指令の同期は採用判断の追加検証対象である。比較値は物理的な正解を示すものではない。既定切替は別の採用判定とする。

固定参照は [tracker.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L84-L159) の失効・受信順、[世界照会](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L238-L282) と[観測時機体照会](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L441-L519)、[robotfilter.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L403-L426) の機体情報、[worldparameters.cpp](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/worldparameters.cpp#L42-L110) のモデル設定である。数式・状態契約を独立したC#として記述し、元のソース・ログ・依存は製品に含めない。

#### 機体の受信順と候補時刻（比較専用）

旧 #423 の比較検証時点の経緯を示す。当時は機体比較の観測入口を既定で使用せず、通常公開と分離していた。固定元の実受信バッチ・復元観測時刻・世界照会時刻を用いた[機体観測逆行の調査](../../../../reports/issue413-erforce-robot-observation-reversal.md)で、カメラ間の復元観測時刻の逆行時に機体全体の観測を棄却していた変更前の比較受付と、ER-Force Release相当の動作との差を確認した。固定元は受信順で候補ごとの更新・関連付けを行い、待ち行列へ到着順で観測を追加する。別カメラの新しい確定時刻や待機中の観測を持つこと自体は、機体観測全体を棄却する条件にしていない。観測適用時の負の時間差は固定元のRelease相当の計算に現れる。これは同じ数値動作を比較するための扱いであり、実機向けの物理的な予測方法として採用する判断とは分ける。

旧 #423 は通常公開には接続せず、比較用の観測受理だけを揃えた。

#### 機体の受信順と候補時刻（現行製品）

現行製品の唯一の追跡状態は ER-Force 世界である。その観測時の機体照会が球の更新にも使われ、確定した球・機体の値を公式パケットへ反映する。今回の変更では照会による機体情報だけを元版に揃え、配信方式・パケット形式・設定は変更しない。

| 境界 | 現行製品の動作 |
| --- | --- |
| 有効なパケット・同カメラ時計 | 必須項目、観測領域、カメラ別単調受理の既存判定を維持する。同カメラ別パケットの同時刻・逆行は拒否し、同一受理パケット内の同一機体の同時刻検出は列順で取り込む。 |
| 任意方位・識別 | Visionの機体方位は任意項目であり、省略時はprotobuf既定の0 radを固定元と同じく観測値として使う。機体番号の欠落と非有限な位置・方位は機体検出単位で分離し、必須項目不足時のwrapper全体の棄却は維持する。[比較結果](../../../../reports/issue438-erforce-optional-orientation.md)を参照。 |
| カメラ間逆行 | 受理済みの別カメラ観測より古い復元時刻であっても、候補の確定時刻・任意の待機観測が新しいことだけを理由に機体全体を拒否しない。既存の候補別更新・関連付け・生成・継承を到着順で行う。 |
| 待ち行列・数式 | 先頭の観測時刻が照会以下の間だけ適用し、未来の先頭を飛び越えない。後から古い時刻を持つ観測も既存の関連付け先の末尾へ追加する。符号付き時間差は既存の予測・補正式へ渡す。並べ替え、時刻の切り上げ、候補一律削除、新たな補正モデルを導入する変更とは分ける。 |
| 診断 | 観測受理直前、任意候補の確定時刻または任意の未適用観測が新しい状態を検出し、そのような受理済み機体検出を1件につき1回、独立した数として記録する。待ち行列末尾だけで判断しない。実際に棄却した同カメラ時計、照会逆行、球候補の部分比較を別カウンタとする。 |
| 選択・照会 | 成熟条件を満たす希望カメラの候補を選ぶ。該当する候補がなければ、成熟条件を満たす既存の先頭候補を選ぶ。世界公開時は候補の確定時刻が照会時刻より新しい場合に除外する。観測時はこの条件で除外せず、選んだ候補を先頭へ移す。復元時刻までの待ち行列を先頭から補正に適用した後、時間差の符号を保って照会時刻の機体情報を予測する。予測した値は確定状態へ書き戻さない。失効規則は維持する。球の候補時刻・部分比較・接触/飛行モデルには変更を加えない。 |
| 製品公開 | 観測時の機体情報で更新した球・機体の値は、製品の唯一の追跡状態から公式パケットへ反映する。配信方式・パケット形式・設定、イベントの契約は維持する。 |

旧 #423 で実装した範囲は `RobotTrackingPipeline.ObserveForWorld` の受理判定と `WorldRobotObservationAcceptance` による受理済み逆行の結果返却、`ErForceCandidate.HasObservationAfter` の任意待ち行列要素の確認、`ErForceWorldRobotTracking.Observe` の診断集計、`BallWorldComparisonSnapshot` の独立診断値 `AcceptedReferenceBackwardsRobotObservations` である。従来の `BackwardsRobotObservations` は同カメラ受理時計による機体検出の棄却数を記録する。各診断値は周期ごとの値である。今回の変更は `QueryForWorld` の除外を世界公開時に限定する。既存の `Associate`・`AdvanceTo`・予測補正数式は維持する。周期ごとに世界公開時の照会で除外した機体数には、観測時に受理した逆行を含めない。診断値は内部状態として扱い、外部データ形式・設定へ追加しない。

検証条件：

1. 固定元Release相当の同じ入力で、確定未来と待機未来、待ち行列中間に未来があり末尾が過去の状態を分ける。カメラ間復元時刻の逆行受理、FIFOの先頭停止、符号付き時間差による適用、予測補正後の姿勢・有限性・非負分散と共分散の軸行列式、次の正常観測と世界照会を照合する。
2. 同カメラの別パケットの重複・逆行拒否と同パケット内同番号同時刻の受理を識別する。複候補の一部だけが未来のときも機体検出単位の診断は1件、別番号の機体は独立に動作する。候補別の待ち行列と関連付け・継承・失効を確認する。

旧 #423 の比較検証では、Blue11の実Statusの同一時刻比較を再現し、JO固定5窓の実Statusと周期受信格子で機体・球の有無、位置、速度、向き、主カメラ、非有限の隔離、受理・拒否・照会の各診断を別集計した。固定JO5窓と合成の到着・周期公開12ストリームの50,209パケットの基準・比較off/onでのバイト一致を確認し、関連する契約試験とCIを通した。
旧 #423 の比較用観測だけの変更によりBlue11の世界出力は固定元と一致した一方、局所観測時照会の29候補イベントの時計・待ち行列・状態差は残り、照会逆行診断30件が残る。したがって当時の世界出力の照合結果を全内部状態・全実機条件の同等性と同一視しない。

今回の変更に先立つ合成比較で近傍機体の欠落が球の影判定と観測偏差を変え、世界球の出力が異なることを確認した。固定元の機体情報と地上球の同じ合成条件での照合を根拠に、観測時の照会だけを変更する。世界公開時の逆行拒否、球の時計境界、同カメラ拒否、次の正常公開を回帰試験で確認する。

固定根拠：[機体の関連付け](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L567-L630)、[候補の観測適用・将来予測](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L64-L118)、[時間差と共分散](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L132-L250)、[観測追加](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L389-L396)。参照コードやログは製品に含めず、既存の独立C#の数学・状態遷移を利用する。

### ER-Force世界の製品公開

[選択の起動・受信・時計契約](../../RuntimeHost/tracker-publication-modes.md#追跡世界の選択)に従い、独立比較世界と同じ候補・機体・接触・飛行処理を製品の唯一の追跡状態として用いる。従来世界の球・ロボット追跡や `ProjectFrame` は過去の記録・研究に限り、製品の受信・周期入口から `ErForceWorldComparison` を進める。受信は初期化済みwrapperを順次検査し、既存のGeometry寸法判定、校正、カメラ受理時計、復元時刻とFIFOの責務を共有する。同一周期に一度だけ確定し、複数の公開参照は値スナップショットから返す。比較用の受理済み逆行、分離、照会逆行、死活診断も維持する。ER-Forceで未実装の指令・帰還補正を旧方式で混ぜることは今回の選択範囲に含めない。

既存比較APIのシャドー検証は研究用に保持する。製品公開は有効プロファイルの物理モデルまたは配布既定値で初期化する。既知の非有限・負高さを比較内部の数値状態として保存し、[選択公開境界](tracker-architecture-contracts.md#er-force周期世界を選択した場合)で区別する。リセット時に入力待機列・旧世界・校正・候補状態を更新する条件は[受信と時計の仕様](../../RuntimeHost/tracker-publication-modes.md#追跡世界の選択)を使う。比較試験の独立した入力条件は保持する。
