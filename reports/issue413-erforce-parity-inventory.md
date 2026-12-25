# ER-Force と Duck の追跡実装差の調査（#413・第2段階）

比較基準：Duck [cb3362f](https://github.com/ibis-ssl/Duck/commit/cb3362f9929511cbb95869b34e11072a23a73da6)、ER-Force [9814d057](https://github.com/robotics-erlangen/framework/commit/9814d05763a426f24e5bb134ad7ae2607c64b71e)（AutoRef 2025.1.0 固定版の参照元）。ER の通常トラッカー（robotsOnly=false、isSpeedTracker=false）の無指令経路を比較した。#414 の観測時計修正を前提とする。公式の実行結果は追跡の参照であり、真値ではない。

| 対象 | ER-Force | Duck main | 照合状態・優先度 |
| --- | --- | --- | --- |
| 静止・等速・加減速時の機体 XY | 位置/速度とその共分散を使う Kalman。無指令では等速、加速度雑音 4 m/s² | ER 移植の同型式。受信時計で撮影時刻を復元するよう #414 で変更済み | H〜L（静止・加速・減速・旋回・欠測）で #414 の比較済み。K の再検出直後3点で速度ベクトル差 0.000126/0.000090/0.000004 m/s、UDP受信時刻の代理を使用 |
| 周期・キュー | 周期開始に全候補を失効判定した後、受信キューを順に処理 | 受信ごとに観測時刻で失効。公開は複製で予測・失効 | **今回の最小試作対象**。消えた安定候補が遅い撮影で復活する合成反例を再現 |
| 失効期限・初期表示 | 通常：単独安定候補1秒、未成熟/競合200ms、5観測、リセット直後500msは未成熟表示 | 同じ値。ただしリセットの時計起点と失効処理境界が異なる | 失効境界を今回扱う。リセット時刻と候補の厳密な初期化順は残件 |
| 複数カメラ | 関連距離500mm、主カメラの最新時刻42ms、候補を複製して引継ぐ。球の主カメラを選好 | 距離・時間は移植済み。球の主カメラ選好がなく、早期切替/補間の独自規則あり | 複数カメラの実データを追加した後に順次照合。#414で同じ機体の観測逆行を防止 |
| 複数台・近接別ID | この固定版ではチーム別・ID別のフィルター。現在の本家版との差を混ぜない | 同じ分離。任意の別ID抑制は既定オフ。座標欠損・同一撮影でのID重複をDuck独自に除外 | H〜Lに複数台区間Kのみ。番号誤検出・多数台の検証は未実施 |
| 旋回・角速度 | headingを近傍角へ整列し、速度を推定する。同型Kalman | ER移植の計算と角速度上限、単精度化 | 実ログの角速度の公式値を再取得する必要がある。視野切替がない無指令の比較を先行 |
| 球の静止・転がり | 地面モデルの減速度を持つ GroundFilter、0を超えて逆向きにしない摩擦 | XYZ各軸の Kalman、周期照会で等速外挿。信頼度に応じた観測雑音・減衰 | 式そのものが異なる。球の実ログ比較用出力が必要。別段階 |
| 球の遮蔽・衝突・飛行 | ロボットと球の衝突、遮蔽の幾何、ドリブル、飛行軌跡を別のフィルターで処理 | カメラ別球を位置でクラスタ化、接触・キック・飛行状態のルールを別に適用 | 式と推定対象の違いが大きい。小修正ではなく分割し、公式出力と比較して扱う |
| 球候補の選定 | 信頼度の積算と主カメラの優先から主候補を選択し、worldState の球は一つ | 複数候補も出力し主球IDを維持、独自の候補選定 | 外部出力の多球契約も関係する。移植と外部仕様の判断を分ける |

ソース：ER の [周期・失効・主カメラ選択](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L75-L285)、[失効期限](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L348-L437)、[機体予測・補正](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L132-L313)、[球の摩擦](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundfilter.cpp#L59-L94)、[球の地上衝突](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundcollisionfilter.cpp)、[飛行推定](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballflyfilter.cpp)、[球候補](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/balltracker.cpp)。Duck：[周期公開](../Tracker/Tracker.Core/Engine/TrackerEngine/PeriodicProjection.cs)、[周期観測](../Tracker/Tracker.Core/Engine/TrackerEngine/PeriodicRobotObservations.cs)、[機体候補](../Tracker/Tracker.Core/Engine/RobotTracking/RobotTrackingPipeline.cs)、[機体の方式・独自切替の設計](../Tracker/Design/Core/Details/tracker-robot-comparison.md)、[球追跡](../Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs)。

## 今回絞った反例

0.15 m/s の直線上の同一機体を単一カメラで20 ms間隔の36回検出。最終撮影は10.700秒、次の周期照会は11.709秒。Duck mainは失効して公開0台。その後、11.610秒の撮影が109 msの処理後に11.719秒で届くと、保存された古い安定候補が復活し1台・0.15m/sを返す。ER元ソースでは現在時刻で消した候補はキューの中の撮影時刻で復活せず、新規候補として5観測必要となる。この反例は合成データと実製品 DLL によるもの。ERの合成入力バイナリ実行は未実施。

今回の試作は周期の機体に限って、観測を一旦積み、周期開始時の失効後に受信順で消費する。球、撮影時刻による外部ラベル、カメラ到着時配信は維持。実ログの既存結果と新規再現の両方を確認して、採否を決める。

| 合成の照会条件 | 変更前の台数 / 速度 | 試作の台数 / 速度 |
| --- | --- | --- |
| 最終観測直後10.710s | 1 / 0.15000 m/s | 1 / 0.15000 m/s |
| 失効直後11.709s | 0 / — | 0 / — |
| 遅い観測の受信11.719s | 1 / 0.15000 m/s | 0 / — |
| 4回目の再検出11.779s | 1 / 0.15000 m/s | 0 / — |
| 5回目の再検出11.799s | 1 / 0.15000 m/s | 1 / 0.15094 m/s |

コード上の差は「予測速度の選択」ではなく、「失効の判断に使う現在時刻と、失効した候補を実際に除くタイミング」。失効時刻以降に配信がない条件も含めて検証した。過去の正規入力5区間（3,701 Visionレコード、カメラ0のみ）では機体出力CSV・比較score CSVとも変更前とバイト一致した。球の公式出力・複数カメラ・多数の機体・実機制御は次の検証の対象。
