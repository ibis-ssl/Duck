# ロボット・ボールの追跡とカメラ統合

[全体設計と目次](../tracker-architecture-plan.md#実装方針)の詳細です。全体図の追跡エンジンが観測を統合し、位置や速度を推定する処理です。

## 概要と全体図上の担当範囲

標準の RuntimeHost はロボットを [ER-Force 方式](tracker-robot-comparison.md)で追跡します。
以下の図で「カメラ別のロボット状態を更新」から「ロボットを統合し、出力対象を選ぶ」までは、従来方式（`Duck`）を選んだ場合です。
ER 方式では、同じ箇所で機体ごとに候補を更新し、組の最後の撮影を処理した時点の結果を返します。

![全体図上の担当範囲（ロボット・ボールの追跡とカメラ統合）](../Figures/tracker-architecture-estimation-scope.dio.svg)

受信済みの検出情報を `TrackerEngine.Update` が受け取り、観測を時刻でまとめます。確定する組ごとにカメラ別の状態を更新・統合し、確定した状態と派生イベントを結果の反映へ渡します。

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
| カメラ別のロボット状態を更新 | [`TrackerEngine.UpdateCameraRobotTrackStates`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L11) | ボールの候補選別を終えてから、カメラごとのロボット状態を更新する。 |
| ロボットを統合し、出力対象を選ぶ | [`TrackerEngine.CollectMergedRobotStates`](https://github.com/ibis-ssl/Duck/blob/b600632d130b2c8a1d305f4eb4b39a47e85f8d7a/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L437-L467)、[`TrackerEngine.CreateTrackedRobot`](https://github.com/ibis-ssl/Duck/blob/b600632d130b2c8a1d305f4eb4b39a47e85f8d7a/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L472-L502)、[`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/b600632d130b2c8a1d305f4eb4b39a47e85f8d7a/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L145-L157) | [合成に使うカメラを選び](#見失ったときに使うカメラ)、可視性の基準を満たす機体を出力順に並べる。 |
| 確定状態とイベントを返す | [`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101)、[`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/53a4e713ff0f3f99fdd4d8d4ac7fdc587af70d4c/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | 観測の組ごとの確定状態とイベントを `TrackerUpdateResult` で返す。 |

## アルゴリズム設計

追跡は決定的な古典的手法とし、状態推定には線形 Kalman filter を使う。パーティクルフィルターや学習に基づく推定方式は使わない。

この方針では、TIGERs の次の実装を参考にする。

- `VisionFilterImpl`
  - カメラごとの処理、統合、品質評価、公開周期の分離
- `BallFilterPreprocessor`
  - ボール追跡処理群の統合、キック検出、キック推定の前処理分離
- `BallTracker`
  - 個々のボールの Kalman filter、追跡状態の健全度、追跡状態が確立したかの判定、外れ値の除外
- `RobotTracker`
  - 個々のロボットの位置と角度を別々に推定する処理、向きの連続化、外れ値の除外
- `TrackerPacketGenerator`
  - フィールド全体の状態表現から official tracker proto への専用変換
  - 競技規則の判定側が、未加工の入力パケットを直接扱わずに済む責務境界を保つ

寄せる対象は「考え方」と「責務分離」であり、Java の構造そのものを複製することではない。

### TIGERs との対応関係

- `VisionFilterImpl`
  - 本設計では `TrackerCoordinator` と `TrackerEngine` の分担に相当
- `RobotTracker`
  - 本設計のカメラごとのロボット追跡状態に相当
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
- カメラごとにいったん局所的に追跡し、その結果を統合してフィールド全体の状態を作る
- 対象の識別はボール / チーム / ロボット ID で分けて管理する
- 対応付けは明示的な規則で決める
- 状態推定の動作は設定で調整できるようにする
- 推定処理には直線運動を前提とする Kalman filter を使う
- ボールについては、追跡本体と、キックや追加の付随情報を推定する処理を分離する
- カメラごとの追跡状態を不確かさに応じて重み付けし、フィールド全体の状態を作る。統合後に別の状態推定は重ねない。
- ボールの追跡 ID を次のフレームに引き継ぐため、前フレームの位置・速度・最終観測時刻を保持する。

実装契約:

- カメラごとのボール・ロボットの追跡状態は、観測値をそのまま上書きする簡易追跡ではなく、予測と観測更新を持つ線形 Kalman filter で更新する
- 各追跡状態は少なくとも状態の推定値と共分散相当の不確かさを保持する
- `ProcessNoise` は `KalmanProcessNoiseScale` を通して process noise の共分散へ、`MeasurementNoise` は `MeasurementNoiseVarianceScale` を通して measurement noise の共分散へ反映する。`Gate` は、観測値と予測値の差や距離に基づき、観測を追跡状態へ対応付けてよいかの判定に使う
- `KalmanInitialVelocityVariance`、`KalmanProcessNoiseScale`、`MeasurementNoiseVarianceScale` は設定プロファイルごとの外部設定値とし、静止時の検出情報の小さな揺れと移動への追従性の兼ね合いを、ソースコードの変更なしで調整できるようにする
- `VisibilityHalfLifeSeconds` は観測欠測時の追跡状態の生存管理に使う値であり、Kalman の共分散更新を省略する理由にはならない
- フィールド全体の状態を統合する際の不確かさは、カメラごとの Kalman filter の更新後の不確かさから導く
- 単純な等速外挿、観測値による上書き、手動での不確かさの加算だけで済ませる実装は、この契約を満たさない

段階分割:

1. raw vision の正規化
2. カメラ単位の追跡状態の更新
3. カメラをまたいだ統合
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

以下は従来方式の処理です。標準の処理は[撮影から出力まで](tracker-robot-comparison.md#撮影から出力まで)を参照してください。

同じチーム・同じ番号のロボットを、カメラごとに追跡します。TIGERs の `RobotTracker` を参考に、位置と速度、向きと角速度を分けて推定します。

#### 見失ったときに使うカメラ

黄5を最後に捉えたのがカメラ1だけなら、次の瞬間に両方のカメラが見失っても、**カメラ1の予測だけ**を使います。位置を固定するのではなく、最後に採用したカメラで予測を続けます。

![黄5の欠測時の比較。古いカメラ0の予測を混ぜると出力が場外に飛び、カメラ1だけなら直前の近くに留まる](../Figures/tracker-architecture-robot-dropout.dio.svg)

録画の同じ区間を新旧の処理で再生し、時刻を手動で16ミリ秒進めて比べました。図の距離は出力位置の変化で、実際の位置との誤差ではありません。

| 確定した観測の組で起きたこと | この機体の合成に使うカメラ |
| --- | --- |
| 観測を採用した | 今回採用した全台。外れ値は含めず、別のカメラだけが捉えればそのカメラに切り替える。 |
| どの観測も採用できなかった | 最後に採用した組のうち、追跡が続いているカメラだけ。以前の別のカメラには戻さない。 |
| その全台の追跡が途切れた | 新しい観測を採用するまで、この機体を出力しない。 |

複数台なら位置の不確かさが小さいほど重く合成します。欠測中は可視性が下がり、出力基準を下回ると内部に追跡状態が残っていても表示しません。追跡状態の初期化時にはカメラの選択も消去します。

この欠測時の選び方は **Duck の録画を基にした独自の対策**です。[ER-Force の実装](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L155-L262) はボールの主カメラを優先し、候補を1つ選んで先頭に残します。Duck は加重合成を続けます。[位置・速度の推定実験](https://github.com/ibis-ssl/Duck/pull/256)とは別の処理です。

#### ロボットの状態と判定

ロボットの状態表現:

- 状態量
  - 位置用 Kalman filter: `x, y, vx, vy`
  - 向き用 Kalman filter: `theta, omega`
- 観測量
  - 位置用 Kalman filter: `x, y`
  - 向き用 Kalman filter: `theta`
- 推定
  - 位置用 Kalman filter: 等速移動
  - 向き用 Kalman filter: 一定角速度

ロボット追跡の Kalman filter 要件:

- `team + robot id` ごとに camera-local track を維持し、位置系と向き系を独立した線形 Kalman filter として更新する
- 同一カメラ / チームの未加工の検出情報に、既に採用済みロボットと近すぎる別 ID ロボットが含まれる場合は、TIGERs の `Geometry.getBotRadius() * 1.5` 相当の距離を基準に後続候補を採用しない
- 近接して重複したロボットの採用順は一意に決める。検出の信頼度が高い候補を優先し、信頼度が同じ場合はロボット ID の小さい候補を優先する
- 同じカメラ・チームの別 ID の追跡状態の近くで、検出されたロボット ID だけが突然変わる候補は、同一 ID の通常の位置ずれより起きにくいものとして扱う。`RobotTracker.IdentitySwitchDistanceMm` の範囲では既存の識別情報を優先し、新しい ID の観測を採用しない
- 同じカメラ・チーム・ロボット ID の候補が統合する時間幅内に複数ある場合は、既存の同一 ID の追跡状態に近い候補を遠方の候補より優先する。後続の検出情報に含まれる誤った ID により、追跡位置を瞬間移動させない
- 向き観測は観測更新前に角度を連続化して、`-pi` / `pi` 境界の不連続を状態推定外へ漏らさない
- 向き用 Kalman filter の観測分散、予測分散、初期角速度分散は、角度 rad と角速度 rad/s に対応する単位で扱い、位置 mm 用の不確かさをそのまま流用しない。設定プロファイルの `MeasurementNoiseVarianceScale`、`KalmanProcessNoiseScale`、`KalmanInitialVelocityVariance` は、既定値との比率で角度系の基準値へ反映する
- 静止したロボットの向きの小さな揺れが、過大な角速度として表示されないよう、向き用 Kalman filter の速度更新には角速度の上限を適用する
- 対応付けの判定は、生の観測値との差分だけではなく、予測状態に対する対応付け規則として使う
- 観測が欠けた場合は予測のみを行い、可視性減衰と追跡状態削除判定は別責務として扱う
- 統合に使う不確かさは、最新の観測の信頼度だけでなく、状態推定処理後の位置の不確かさを基準にする
- 欠測により可視性が十分低下した更新の途絶えた追跡状態は内部状態として短時間残せるが、追跡フレーム / 表示画面 / 公式形式のパケットへ出し続けてはならない
- 外部出力の可否は `OutputVisibilityThreshold` で判定し、設定値の基準は `0.05` とする

向きを連続した角度として扱い、`-pi` / `pi` 境界での跳びを状態管理側で吸収する。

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

複数のカメラから同一対象が見えるときは、単純平均ではなく「規則に基づく候補選別 + 不確かさに応じた重み付き統合」を行う。

- まず位置の近さによる判定と ID 規則で同一候補を束ねる
- ボールでは、状態推定処理で得られた直前のボール位置、または浮き球キックの投影位置の近くにある camera-local track だけを、主対象の候補に残す
- ボールはカメラごとに代表追跡状態を 1 つ選んでから統合する
- ロボットは同一 `team + robot id` の camera-local track だけを束ねる
- 統合自体はカメラごとの状態推定の内部状態の不確かさを重みとして使う
- ボール観測の信頼度は、不確かさの算出に反映する。
- 統合後のフィールド全体には、別の状態推定を重ねない
- `TrackedBallState` / `TrackedRobotState` は、camera-local track 群から追跡フレームごとに合成した フィールド全体の状態を表すスナップショットとする

統合時の安定性要件:

- 同時刻近傍の観測のみを統合対象にする
- 明らかに古いカメラ追跡状態は統合対象から外す
- 統合順序で結果がぶれないよう、安定した並び順を持つ
- 統合前に候補を、カメラ ID、カメラ内の追跡 ID の順で安定して並べ替える
- 不確かさが同じ場合の候補選択は、カメラ ID とカメラ内の追跡 ID で決める
