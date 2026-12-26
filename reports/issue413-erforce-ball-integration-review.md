# Duck #305 / #413：ER-Force球追跡 C#移植の接続設計レビュー

対象：Duck main `8b23f6396c985183dcaa8544466a5adfe1c83fef`（#416統合後）／ ER-Force framework `9814d05763a426f24e5bb134ad7ae2607c64b71e`。第1〜3節は当初の接続設計・検証計画、第4節は試作・実装の採用と調査結果、第5節は #425・#426 の選択式公開版の検証履歴。2026-12-26の本人指示により初版の製品追跡方式をER-Force式のみに変更し、現行の採用判断と検証を第6節に記録する。

## 1. 方針と接続順

初版はER-ForceのC++実装と同等のC#移植を目標とする。独立照合済みの候補寿命・選択、地上運動、動的CameraInfo、不可視幾何、時刻・自カメラ空フレームを再利用する。地上の低速リセットまで一体照合済み。接触を伴う状態更新、飛行・着地は第4節の内部部品に採用した。#421で周期世界を比較接続し、#422・#423で球候補・機体の時刻処理を調整、#425で選択時の公式公開まで採用した。既定の定期周期と通常世界を保持し、既定切替と実機採用は別の判断とする。単独の地上フィルターへの差し替えは、飛行が関連付けを決める原実装と異なる。

以下は当初の接続計画を示す図である。当時の選択公開経路は [#425の設計](issue413-erforce-selected-world-design-review.md) を参照する。

```mermaid
flowchart TD
    IN["生Vision・Geometry／記録受信時刻"] --> OLD["現行TrackerEngine／現行出力を維持"]
    IN --> Q["受信順キュー・共通観測時計"]
    G["動的CameraInfo・BallModel"] --> W
    Q --> W["周期World Session：失効後、パケット順に処理"]
    W --> R["ロボット状態（観測時刻・候補別）"]
    R --> B["球候補：地上＋接触＋飛行を一体化"]
    B --> S["周期選択：球→優先カメラ→ロボット→球"]
    R --> S
    S --> SNAP["同一tickの確定snapshot"]
    SNAP --> COMP["シャドー照合／独立検証"]
    OLD --> COMP
    COMP -. "全機能検証・採用判断後" .-> OUT["既存DTO／公開プロトコル"]
```

- 周期開始時に失効処理し、同じ受信順のパケットごとにロボット更新→球更新→信頼度更新を行う。二つの時刻を混同せず、#414の受信時計と#415の周期失効を共用する。球のないパケットも処理する。
- 候補毎の過去／現在のロボット状態を内部から照会できる境界を設ける。公開用に選ばれたロボットDTOだけでは、観測時刻での近傍ドリブラーや接触の照会を再現できない。
- Geometryの寸法・線のみでなくカメラ校正情報、球モデル（飛行・跳ね返り係数）を保持する。寸法が同じ更新も反映する。プロファイル切替・Geometryリセット時は内部状態を現行契約に沿って独立に破棄する。
- 原実装のworld照会には状態更新が含まれる。一周期に一度だけ状態を進め、同一tickの参照は確定snapshotから返す。球を後置で更新するだけの接続や、現行のコピー上での純粋な投影とは区別する。

## 2. 実装の差と依存

| 論点 | 現在のDuck | ER-Forceと移植に必要な境界 |
|---|---|---|
| 受信・周期 | [Coordinator](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L90-L103)／[更新](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L205-L216)、[周期ロボット入力](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/TrackerEngine/PeriodicRobotObservations.cs#L9-L36) は球を空にしたロボット専用キュー。 | [tracker::process](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L84-L159) は失効後に受信順でロボットと球を更新。球専用に後からまとめ処理する構成を避ける。 |
| カメラと候補 | [周期投影](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/TrackerEngine/PeriodicProjection.cs#L12-L37)、[ロボット選択](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/RobotTracking/RobotTrackingPipeline.cs#L51-L68) は現行球のSourceCameraIdsから優先カメラを選択しコピー投影。 | [worldState](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L238-L282) は最良球→カメラ→ロボット→球の順、[bestBallFilter](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L188-L236) は候補を並べ替え、履歴・ヒステリシスを持つ。 |
| Geometry | [Geometry](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/TrackerEngine/Geometry.cs#L31-L52) は公開用寸法・線・弧を構成。 | [updateCamera](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L332-L345) は校正座標・焦点距離を保持し座標系と単位を変換。[共有モデル](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/abstractballfilter.h#L88-L108) に動的CameraInfoとBallModel。 |
| 観測と寿命 | [球更新](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs) と[フレーム確定](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L105-L195) はカメラ毎カルマン、クラスタ、識別・イベントを運用。 | [trackBallDetections](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L486-L565) は校正、過密検出、近傍ロボット、候補移動と空観測を処理。[候補失効](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L365-L424) は未成熟・複数0.1秒、安定1秒、不可視可否で10秒。 |
| 接触・飛行 | [Contact](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/TrackerEngine/Contact.cs)・[Kick](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/TrackerEngine/Kick.cs)・[BallLeftField](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Engine/TrackerEngine/BallLeftField.cs) は公開用派生イベント。 | [BallTracker](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/balltracker.cpp#L25-L174) は地上と飛行の両候補に入力し飛行優先で関連付け、出力を選ぶ。[VisionFrame](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/abstractballfilter.h#L35-L56) は面積・時刻・カメラ・最寄りRobotInfoを保持。[ロボット状態](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L403-L429) には中心・ドリブラー・速度・角速度等が含まれる。 |
| 不可視・復帰 | 現行周期投影は速度維持と可視性減衰。 | [地上接触](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundcollisionfilter.cpp#L337-L370) の交差・ドリブル復帰と観測誤差、[空フレーム／出力](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundcollisionfilter.cpp#L545-L663) の低速・影・3回目リセット・衝突を含む。飛行中も地上側入力を維持し、[飛行推定](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballflyfilter.cpp#L515-L632) と[跳ね返り](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballflyfilter.cpp#L639-L803) を揃える。 |
| 出力契約 | [TrackedBallState](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Model/TrackedBallState.cs)／[TrackerFrame](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Model/TrackerFrame.cs) はID、可視性、品質、主球・イベント等を持つ。[PacketGenerator](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs) は単位や公開契約を変換する。 | [SSL出力](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/gamecontroller/sslvisiontracked.cpp#L61-L77) はworldに球が存在する場合に出力し、通常球でもvisibilityはTODOで欠落する。欠落を0・無効と扱う根拠はない。現行可視性失効とクローン候補寿命を二重適用しない。 |

現行設計の根拠：[エンジン詳細](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Design/Core/Details/tracker-core-engine-detail-design.md#L37-L75)／[派生イベント等](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Design/Core/Details/tracker-core-engine-detail-design.md#L421-L443)、[公開方式](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Design/RuntimeHost/tracker-publication-modes.md)、[ロボット比較](https://github.com/ibis-ssl/Duck/blob/8b23f6396c985183dcaa8544466a5adfe1c83fef/Tracker/Design/Core/Details/tracker-robot-comparison.md)。現行の集約・主球・履歴・イベントの契約を維持し、移植の採用時に必要なID・品質・可視性の対応は仕様に明記する。旧球イベントを新候補にそのまま付け替えることは避ける。

## 3. 最少のPR構成と検証条件

Issue #413に紐づく親PRで管理し、次の3段を小さな子PRにまとめて統合する。第1・2段は互いの純粋部品を検証しながら並行できる。第3段の既定切替は全機能の独立照合完了と親の採用判断まで待つ。

| 段階 | 成果物／合格条件 |
|---|---|
| 1. 基礎部品・入力境界 | 独立照合済み部品と観測/校正アダプターを隔離実装。現行設定、既定出力、公開DTOに変化0。 |
| 2. 残機能 | 接触、低速リセット、飛行・着地を原実装と比較。C++対C#の候補系列／成熟・失効／カメラ／地上・飛行選択／状態を同一入力・事前設定した許容値で比較する。関連付けと出力を両方確認する。 |
| 3. 周期Worldへの接続 | 受信順での一体更新と出力アダプターをシャドー接続。後述の固定窓・既存試験と公開契約を満たし、残差を原因別に記録。既定変更はこの段階の最後に判断する。 |

### 検証順序

1. C++基準の純粋単体照合：100/200/1000/10000msの境界、校正変更・未校正・重複、カメラ切替、一眼／両眼欠測、影の3空フレームと低速リセット、接触／回転／ドリブル、飛行／跳ね返り／着地。候補ID系列、選択、時刻、存在、XY/Z・速度を照合し、tickの二重更新と未来観測を0とする。指令の無いログは指令無しで照合し、指令ありを推定して補完しない。
2. 現行経路の回帰：A–L、10分実機記録、2024二眼固定ログ、JO2026固定5窓の現行出力をシャドー追加前後で同一に保つ。GeometryReset、プロファイル切替、ID/イベント重複、BallTracking、Kick/Contact、BallLeftField、PacketGenerator、PeriodicPublicationの契約を再確認する。10分ログにも少数の球検出があるため、無球条件の評価は該当区間を抽出する。
3. 新旧・ER比較：JO2026の全記録長10/30/50/70/90%固定窓、各4秒助走＋40秒評価、元Geometry前置は評価外とする。type4の原受信順とtype5の記録ER-FORCE出力を使用。±15ms受信時刻最近傍と、同一入力が確認できる公式再生の1/3ms範囲を分離する。球の存在不一致、XY/Z、速度、飛び、カメラ、空観測を区間ごとに評価し、集約値だけで採否を決めない。保存済みのA–Lと10分・2024二眼の同じ条件も再評価する。
4. 記録ERの原点出力を真値と見なさない。2024二眼の既知4格子、+77.694176〜77.724176秒ではDuckと生Visionの近傍、ER原点の差が6m超。連続5追跡フレームの球位置・速度が0、次フレームで復帰し、visibility欠落は通常球と共通。原点の意味と同一球性は未確認。採用判断には公式の同一入力照合と現行出力契約の検証を要求する。

### 設計時点の未確認事項（当時）

固定原版実バイナリの同一入力World再生、候補時刻逆行・寿命・物理係数などの残差、既定変更後の公開DTO互換性、実機での動作、2024原点の意味。接触・低速リセット・飛行の内部比較の範囲と未検証点は第4節に記録する。固定原実装にないDuck独自の公開仕様を意図的に残す場合、差の意味と合格条件を実装差として明記する。 当時の確認範囲と残件は第5節、現在は第6節に示す。


## 4. 基礎部品の照合結果（2026-12-25）

固定 ER-Force `9814d057` の元関数とC#試作の比較。実Eigenによる独立確認まで実施した範囲を示す。

| 調査 | 比較件数 | 結果 |
|---|---:|---|
| 地上運動／候補状態 | 316,011数値・1,518状態 | スケール誤差1e-10以下、状態一致 |
| 動的CameraInfo・距離順位 | 2,824出力＋独自11境界 | 一致 |
| 不可視幾何 | 9,644出力＋独自17境界 | 一致 |
| 空フレーム・時刻・候補寿命 | 4,345出力＋独自19境界 | 一致（地上出力を注入） |
| 地上運動・幾何・時刻の接続 | 82,916数値・4,352状態 | 最大スケール誤差1.84182e-13、状態一致。追加11状態・342数値も一致 |

候補と関連付けの一体実験では10,731出力のうち8,387状態行が完全一致し、89,072比較欄（84,384数値と4,688時刻）の誤差は許容内（最大スケール誤差1.09702e-12）。接触は次の子PR #419で比較用部品として確認した。飛行部品は#420の比較で採用し、実世界への比較接続は#421で採用した。上記は比較部品の採用判断の根拠であり、現行の既定動作は変えていない。スケール誤差は `abs(ER-C#)/(1+abs(ER))`。

### 子PR一覧（試作・実装）

| 子PR | 採否 | 採用理由・検証結果 | 統合時点の残件 |
|---|---|---|---|
| [#418 地上球比較の基礎部品と入力境界](https://github.com/ibis-ssl/Duck/pull/418) | 親に採用（16:18 JST、統合 `55a80fd4`） | 固定ERに基づき独立に記述した比較専用部品。通常・独立必須0、軽量170/170、幾何4,038比較行/400数値差0、公開50,209パケット一致、XML lint新規指摘0、[正式CI成功](https://github.com/ibis-ssl/Duck/actions/runs/51745500373)。 | 公開経路への接続、接触・飛行、実世界の精度評価は後続。既定方式は現行を維持。 |
| [#419 地上球の接触・報告位置](https://github.com/ibis-ssl/Duck/pull/419) | 親に採用（16:53 JST、統合 `237e8b32`） | C1〜C6直接243出力・セッション79行一致、通常／独立追加条件一致、軽量182/182、既定公開50,209パケット一致、XML lint新規0、[正式CI成功](https://github.com/ibis-ssl/Duck/actions/runs/51750014953)。 | 実RobotInfo供給、周期世界公開に残る。 |
| [#420 飛行球の軌道推定・着地・候補選択](https://github.com/ibis-ssl/Duck/pull/420) | 親に採用（17:36 JST、統合 `549cf3c3`） | 元版との内部照合でQR20条件、飛行2,182出力／9,448数値（最大スケール誤差1.304e-5）、統合2,501出力／8,488数値（1.269e-5）、追加境界334行、独立4系列664行および寿命535状態／184数値が一致。201/201、既定50,209パケットbyte一致、XML lint新規0、通常・独立必須0、[正式CI成功](https://github.com/ibis-ssl/Duck/actions/runs/51755731710)。 | 原版の退化時非有限値・負高さを比較内部に保持するため、公開境界で有限出力・物理的妥当性・終端を別に検証。周期World接続は#421、実ログの同等性は後続。 |
| [#421 周期Worldへの比較接続](https://github.com/ibis-ssl/Duck/pull/421) | 親に採用（18:38 JST、統合 `7df3c57f`） | 固定原版RobotInfo270照会／2,970数値一致、契約228/228・独立17境界、既定公開3系統各12stream／50,209pkt byte一致、実8窓38,708wrapper（重複含む）欠落・比較棄却0、通常・独立必須0、XML新規0、[正式CI成功](https://github.com/ibis-ssl/Duck/actions/runs/51763703364)。比較用の受信・校正・時刻・候補更新を実ログと接続し、必須項目欠損を隔離。 | JOの候補時刻逆行・p10存在差、2024飛行反発差、固定原版の実バイナリ同一入力再生、実Craneと採用条件は後続。比較経路のみ有効化できる状態で既定を維持。 |
| [#422 球候補ごとの時刻逆行を分離](https://github.com/ibis-ssl/Duck/pull/422) | 親に採用（19:05 JST、統合 `f2251ed9`） | 別カメラの未来待機を確定観測と区別し、原版FIFO・候補継承・同カメラ優先を維持。C++実比較4状態行／304数値許容内、234/234、独立三眼9/9、公開3系統各50,209pkt完全一致、XML新規0、[正式CI成功](https://github.com/ibis-ssl/Duck/actions/runs/51767058922)。JO p90の同4000格子で位置差p95 8.537→0.547mm。 | 確定済み逆行の部分比較では原版の全候補結果が未証明。p10空球169格子・機体時刻逆行・原版同一入力World・物理設定の差は別に調査。既定を維持。 |
| [#423 機体のカメラ間観測逆行](https://github.com/ibis-ssl/Duck/pull/423) | 親に採用（20:57 JST、統合 `1cf8e8ce`） | 比較用の観測受付を固定元の到着順に合わせ、同カメラ拒否・照会ガードを保持。JO実Status5窓の機体247,480状態で位置最大差18.240→0.000333mm、1mm超464→0、存在差0、受理逆行449。契約239/239、独立15/15、公開12ストリーム50,209パケット完全一致、XML新規0、通常・独立必須0、[正式CI成功](https://github.com/ibis-ssl/Duck/actions/runs/51780570244)。公開HEAD `30afff1e` 取得版でも実Statusと公開出力の一致を確認。 | 局所照会29候補イベントの差、通常の10ms受信格子での位置差、実効モデル・実機確認は残件。負の時間差を扱うのは比較専用で、既定公開は維持。 |
| [#424 期限切れUDP観測の試験](https://github.com/ibis-ssl/Duck/pull/424) | 親に採用（統合 `9e09bd71`） | 入力の消費に基づいて試験の取消時点を決定し、時間競合を解消。抽出6/6、期限内を受理する対照も確認。製品コードの変更は0。[調査・試験の根拠](issue413-expired-udp-test-determinism.md)。 | 親の正式CIを確認する。 |
| [#425 ER-Force周期世界の選択・公開](https://github.com/ibis-ssl/Duck/pull/425) | 親に採用（統合 `aa381216`） | 既定Current・Periodicを維持し、起動時に明示した3係数でER-Force世界を利用可能。受信順FIFO、一周期の確定値を公式UDP・状態・録画に共用。通常・独立レビュー必須0、285/285、通常12系列50,209パケット一致、[技術版CI](https://github.com/ibis-ssl/Duck/actions/runs/51800163988)・[最終報告版CI](https://github.com/ibis-ssl/Duck/actions/runs/51801013160)成功。 [実装・検証](issue413-erforce-selected-world-design-review.md)／[独立レビュー](issue413-erforce-selected-world-independent-review.md)。 | 長時間の実負荷、実Crane・実機、実効係数と既定切替は別検証。 |
| [#426 配布用チェックサム追従](https://github.com/ibis-ssl/Duck/pull/426) | 親に採用（統合 `292e7aaa`） | #425のInternalsVisibleTo追加でCore.csprojの配布固定SHAが不一致。配布pin 1行を更新し、旧15/16→新16/16、通常・独立レビュー必須0、[子CI成功](https://github.com/ibis-ssl/Duck/actions/runs/51802517877)。親の[イメージCI](https://github.com/ibis-ssl/Duck/actions/runs/51803143857)も成功。 | 親報告更新版の最終CIを確認する。 |
| [#427 ER-Force式のみの初版](https://github.com/ibis-ssl/Duck/pull/427) | 親に採用（02:25 JST、統合 `22115d56`） | 本人指示に基づく単一製品方式・Viewer/Replay移行。A406/B42独立対象試験・設定CLI14/14・実UDP/録画・旧ログ保存閲覧。通常指摘3と独立指摘4は閉鎖。最終[正式CI](https://github.com/ibis-ssl/Duck/actions/runs/51819536506) 2948成功/0失敗/4skip。公開56変更blob一致。[設計](issue413-erforce-only-design.md)・[検証](issue413-erforce-only-verification.md)。 | 親統合版の正式CI。実機・長時間・実効係数の確認は別。 |

地上・接触・飛行の部品、周期世界接続、球候補別の時刻処理、機体観測順、明示選択時の実公開を親に採用した。試験用修正も親へ集約し、試作・調査の数値と製品として採用した変更を区別する。各行の残件は統合時点の状態であり、現在の確認状況は第6節を参照する。

### 調査記録

- [#416：実機・JOログ比較および実Eigenでの地上運動の照合](https://github.com/ibis-ssl/Duck/pull/416#issuecomment-8057519869)
- この文書の第1〜4節：製品接続の設計と、独立照合済みの基礎試作。
- 飛行の数値計算調査：固定ERと同じ実Eigen3.4.0の列ピボットQRについて20行列の基準出力を取得。`rank()` と `nonzeroPivots()` の差、同ノルム列、非有限・退化時、同時刻観測を分離。この調査を基準に#420で飛行状態・選択を実装・照合した。
- [#421：周期World接続の実記録比較](issue413-erforce-ball-world-comparison.md)：JO5窓・2024飛行陽性、助走長・状態時刻・垂直減衰倍率の診断結果。JOの逆行診断は5窓の助走を含み、機体観測398（276/6/96/20/0）、機体照会8,241、球パケット268。評価部分のみでは398／8,117／266。比較でのみ球が残ったp10の169格子は寿命・不可視の差を切り分け中。2024は記録時の実係数未確認のため診断値を既定に採用していない。
- [#422：候補別時刻処理の比較](issue413-erforce-candidate-clock-comparison.md)：p90の4000共通格子の改善、5秒ごとの比較表、待機のみ222／確定済み16件の独立診断と候補別の限定試作。更新後は部分比較1格子（別候補1、保留0）であり、旧238から同じ事象237件の単純修復という意味ではない。p10の169格子は全て記録ERの空球リストに対応し、比較側の近接・不可視条件が成立した時点から保持される。寿命値そのものの変更は見送り。
- [公式ER実再生と球モデル初期化・不可視寿命の調査](issue413-erforce-ball-model-investigation.md)（実装・設定変更なし）：固定公式AutoRefの2024短窓はVision全696件の順・SHA一致、95格子の正高さは記録46／固定公式0／比較95。JO p10は全5758送受信・順SHA一致、記録と固定公式の4000格子の球存在判定が全一致し、比較のみ169格子の差を再現。固定公式とのp10差は減速度のみ0の診断で存在差169→0、XY p95 8.295→7.607mm、最大213.180→65.936mm。不可視式294状態一致、減速→機体近接→校正交替に伴う影→寿命の条件連鎖を確認。固定AutoRefのCLI起動時モデル伝達経路から未設定0の仮説が強いが実稼働値は未測定。2024初回飛行判定は係数だけで説明不能。図・数値表・採否の限界を別調査文書に収録し、既定値を変更しない。
- [公式再生の時刻基準と初回飛行判定の調査](issue413-erforce-first-flight-replay-investigation.md)（文書のみ）：原時刻の公式再生で2024飛行が0だった理由を、固定C++／C#の同一280観測、公式内部Status、時刻整合対照で切り分けた。撮影時刻とsourceのepochを混ぜるとfloat局所時刻10点が同一（ULP8秒）となりQR階数6→3。共通時刻移動で同一入力の原版飛行判定が回復し、公式実UDPの対照も正高さ0→46（記録46）、高さ最大0.618m（記録0.615m）、高さ差p95 604.198→22.397mm。原byte再生の0は再生条件の影響であり、製品の飛行能力の差と解釈しない。時刻を揃えた公式出力にも残差があり、内部の実効物理モデルや候補状態は未測定。今後は時刻整合済み原版実再生を分離した基準として扱う。

- [JO2026・2024飛行陽性の同一実Statusによる比較](issue413-erforce-first-flight-replay-investigation.md)（追加調査）：JO5窓、全28,780 Vision入力を公式と同じ受信バッチ・状態照会時刻で比較。3係数0診断の球19,490状態は位置最大差0.0003mm以下、存在差0。機体観測逆行の移植差は [#423調査](issue413-erforce-robot-observation-reversal.md) で特定し、採用後は機体247,480状態で最大0.000333mm。2024飛行陽性の95実worldでは共通94に球XY p95 0.0171mm・Z最大差0.028761mm、公式のみの1点は公式と比較内部の負高度が同値で既存の比較出力境界による隔離。比較対象3係数0は実効モデル未測定の診断条件であり、負高度の通常公開・既定値変更は採用対象外。地上・単一飛行例の同一受信比較と、通常周期・正の反発モデル・実機での同等性は別評価とする。

- [通常周期の収束調査・選択式公開への接続案](issue413-erforce-periodic-convergence.md)（文書のみ）：同じJO5窓で実バッチ／内部R閾値／10msの世界照会を分離。p10最大差は消費1入力の先行、p50/p90では消費prefix一致でも照会履歴に伴う主球・希望カメラの違いと対応する。公式26,343 worldのGeometryに配布5係数を確認したがTracker実効値は未測定であり、0診断との区別を維持。次の最小実装案は既定周期を保った選択式公開、到着順受信、比較世界を単一の公開元とするDTO/UDP・記録契約の接続。位相合わせ・既定の無条件切替は見送る。発散するフィルタ改良を増やさず、実機採用条件を検証する。

### 公開互換の追加確認（第3段階）

[Craneの固定受信処理](https://github.com/ibis-ssl/crane/blob/5388b95785be4fd935b2350b0b74511905e1245b/crane_world_model_publisher/src/world_model_data_provider.cpp#L1184-L1196) は通常は球リストの先頭、練習モードで複数候補があれば自陣ゴール最寄りを採用する。[状態更新](https://github.com/ibis-ssl/crane/blob/5388b95785be4fd935b2350b0b74511905e1245b/crane_world_model_publisher/src/world_model_data_provider.cpp#L1360-L1455) は有限座標なら可視性の有無にかかわらず時刻を更新し、空リストは更新しない。当初は次の4条件を出力アダプターの隔離試験で区別する方針とした：同じ主球＋自陣寄り副球、実観測された中央の球、空リスト＋新鮮なVisionと期限、意味未確定の原点球。内部ER同等性と公開互換性を別評価し、原点一律除外やCraneの変更で適合としない。固定ソースから得た条件であり、実機での発生・因果は未証明。

## 5. 選択式公開版の確認結果と採用判断（#425・#426の統合時点）

当時の採用済み子PRは #418〜#426 の9件。選択世界を利用するための実装と独立レビューは #425 までに完了し、配布チェックサムは #426 で追従した。親の製品統合版 `292e7aaa62cdfd45a45f95e03cd8618f47c30b7f` は [.NET](https://github.com/ibis-ssl/Duck/actions/runs/51803143872)、[イメージ](https://github.com/ibis-ssl/Duck/actions/runs/51803143857)、[Linux AppHost YAML](https://github.com/ibis-ssl/Duck/actions/runs/51803143864) の3正式CIすべて成功。

| 確認項目 | 確認結果 | 未確認・別判断 |
|---|---|---|
| ER-Forceとの同等性 | 地上・接触・飛行・候補/機体の観測処理を固定原版と同じ入力で照合し、差を採用表と調査記録に残した。 | 全入力条件の完全一致、実効モデルの値、残る局所照会の差。 |
| JO2026 同じ実Status | 5窓・Vision28,780件・評価20,002実world。球19,490状態（双方空512）、機体247,480状態で片側存在差0。最大平面位置差は球0.000332mm・機体0.000333mm、機体1mm超0。 | 同じ受信バッチ・照会時刻、比較用3係数0の診断条件。通常10ms周期や物理的真値の保証とは区別する。 |
| 2024飛行陽性 | epoch整合後の同じ実Status95状態中、共通94の球平面位置差p95 0.0171mm、高さ最大差0.028761mm。公式のみ1状態は両内部の負高度が同値で、Duckの公開境界が隔離した。 | 記録時の実効係数、複数照会や他の飛行条件、原点出力の意味。 |
| 通常10ms周期との比較 | JOの通常受信格子ではp50機体最大差13.680mm。別のR境界を用いた10ms診断では95.648mm。消費prefixや主球・希望カメラの選択と関係する差も確認した。 | 同じ実Statusの一致を通常周期の一致に置き換えない。 |
| 既定経路と選択公開 | 既定はCurrent・Periodic（10ms）。ErForceを選ぶには起動時設定と有効プロファイルの明示モデルが必要。通常12系列50,209パケットは基準とバイト一致。#425の契約285/285、通常・独立レビューとも必須指摘0。 | 実機での既定変更、実効係数の採否。 |
| 実公開・録画の整合 | p10冒頭4秒・Vision525件を録画無/有で各1回実時間UDP入力。出力410/399件、番号欠落・重複0。初回検出送信から初回出力までは139.557/239.693ms、送信間隔p95は13.000/13.719ms。初回後100ms超間隔0/0。録画ありではraw525/525件、UDP399/399件の保存バイトが一致。 | 各1回の短い試験。長時間・実負荷、録画による性能差の因果、実Craneの受理/世界適用、実機制御を検証する。選択録画の完全再計算は別仕様。 |

同一実Statusでの数値の近さは固定ER-Forceに対する一致度であり、真の物理精度とは区別する。実公開は既存の送信先・配信元設定を利用し、単一主球、有限の真原点、空球リスト、可視性の未提供をそれぞれ区別する。通常世界の複球や派生通知は従来どおり。選択式の設計・試験の詳細は [#425の設計・検証](issue413-erforce-selected-world-design-review.md) と [独立レビュー](issue413-erforce-selected-world-independent-review.md) を参照。

当時の採用判断は、既定を保った選択可能なER-Force移植初版の統合であった。実機での運用・既定方式の切替・実効係数の決定は、上の未確認事項を対象に別途判断する。


## 6. ER-Force式のみの初版（2026-12-26）

本人の追加指示により #427 を採用し、製品で旧Current方式とER-Force式を切り替える構成を整理した。第1〜5節は選択式公開までの採否・実験履歴として保持する。現在の設定・構成は [単一方式の設計](issue413-erforce-only-design.md)、[編集可能なフロー図](../Tracker/Design/RuntimeHost/tracker-erforce-world-flow.dio.svg)、[RuntimeHost検証](issue413-erforce-only-verification.md)を参照する。

| 現行契約 | 採用内容・検証 | 未確認・制約 |
|---|---|---|
| 追跡・公開 | RuntimeHostのER-Force周期世界（既定10ms）を唯一の製品追跡方式とする。既存配信元・UDP・状態・録画を同一確定値に接続。旧切替設定は起動境界で明示拒否。 | 実機・実Craneでの制御受理と長時間動作。 |
| 物理モデル | AutoRef配布field .26 m/s²・水平倍率 .69・垂直倍率 .43。Framework simulator配布 .35/.71/.57をsim用とし、指定時は3係数完備。実CLI14/14で省略・正常・不正を検証。 | 記録時の実効モデルは未測定。3係数0の実Status診断は既定動作と区別。 |
| 同一係数の回帰 | JO2026固定5窓、旧#425と新周期世界を同一入力・.33/.60/.70で実行し、21,995確定wireの窓別バイト列SHAが全一致。 | 論理時計・同係数の回帰。物理真値・実時間配信間隔とは区別。 |
| p10球存在 | 記録ER-FORCE type5受信時計の最近傍±15ms、対応なし0。fieldでは共通あり3,488・双方空512、片側0（4,000/4,000）。比較標準およびsimはDuckのみ169格子。 | 試合の記録と比較時の内部時刻・実効係数の一致は未証明。 |
| 実UDP/録画 | p10冒頭4秒の実RuntimeHost、録画なし/あり各525入力、出力404/408、欠番・重複0。初回出力220.161/207.585ms、公開後p95間隔12.796/12.536ms、100ms超間隔0。録画raw525/525、UDP408/408保存バイト一致。 | 短時間各1回。長時間の性能・原因推定は別。 |
| DebugHost・CaptureReplay | 公式UDPとrawの閲覧・収録を保持し、外部RuntimeHostとのループバック接続で旧ローカル表示を代替。独立の実Cloud起動でVision500/500・記録公式ER573/573、旧profile known/unknown HTTP409。生Visionの新規計算はER周期方式、旧MCAPは保存値とrawの閲覧を保持。 | オフライン再計算は実時間FIFO容量・待機超過による廃棄や内部遅延解析を再現する経路ではない。 |
| レビュー・正式試験 | 通常EFO01〜03、独立EFO04〜07を全閉鎖、独立でA406/406・B42/42と実CLI/Cloudの再確認。子固定e2b1dfa9の正式CIは最終2948成功・0失敗・4skip。子squash `22115d567ecda5fb85ef6253443282ba557b6f7f`、56変更パス全て子最終版とblob一致。 | 親統合版の最終正式CI、実機採用の長期評価。 |

通常指摘は記録プロファイルとモデルの不一致、不正係数の異常終了、再生・旧方式の説明不整合。独立指摘は明示空・誤形状モデルの黙示受理、受信時刻逆行の異常終了、旧Cloud起動指定、録画設計の旧再計算記載。それぞれ最小修正と反証の再実行で閉鎖した。旧CI3件の表現・研究設定の期待と旧profile競合テストは現契約に合わせた。既存Docker lifecycle試験と試合試験の不安定さは旧新対象ソース同一・隔離計380/380および50/50で自然失敗再現なし。後者の同一HEAD失敗ジョブ再実行は成功し、製品・試験閾値の変更は行わなかった。

今回の初版には本人が指示した単一方式を採用する。物理係数の追加調整、長時間の実負荷、Craneとの実試合制御は既存の調査課題として分ける。