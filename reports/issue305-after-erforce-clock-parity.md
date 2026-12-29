# ER-Force移植の観測時刻をそろえた後の再評価

調査対象は [#408](https://github.com/ibis-ssl/Duck/pull/408) の先行成果と、[受信時計への移植差修正 #414](https://github.com/ibis-ssl/Duck/pull/414) の統合後の現行製品。ロボットの移植版を初版として本家とそろえることを優先する。比較は無指令の追跡に限り、Duck独自の試作を採用する根拠とは分ける。

- 変更前：main `502343e44fbaecb57c044fe3ca72102c1b495a3e`。変更後：main `cb3362f9929511cbb95869b34e11072a23a73da6`（tree `f3f0f366499f556ec9d7382ee564252066eac333`）。親PRは最新mainを通常マージして追従した。#408の追加製品コード・設定変更は0件。
- 比較対象：12/20のA〜L、同日の追加10分、2024年RoboCup Div.A RoboDragons対ER-Forceの保存済み104.976秒（接頭部の完全レコードのみ）。原本と受信台帳はリポジトリ外。2026 Japan Openの追加取得はまだ行っていない。
- 旧新で同じ入力と設定を使用。10ms間隔で照会するDuckの公開protobufを再符号化・復号して比較。出力同士の一致度は位置の真値や閉ループ制御の良否とは区別する。

## 解消・縮小・残存した差

12/20 A〜Gでは注目点前後1.5秒の300周期ずつ、同色・同番号の対象機体を公式ER出力の受信時刻最近傍（±15ms）と比較。双方出力のある点の分位点を算出した。入力境界をまたぐ組み合わせを含む診断値であり、位置精度の判定に使わない。Bの共通数が変わるため分母も併記する。

| 区間 | 共通点数 旧→新 | ERとの位置差p95 (mm) 旧→新 | 最大 (mm) 旧→新 |
|---|---:|---:|---:|
| A 長い欠測 | 257→257 | 33.01→5.14 | 82.34→11.70 |
| B 復帰 | 292→297 | 23.27→3.46 | 618.57→8.50 |
| C 短い欠測 | 300→300 | 10.03→7.25 | 22.25→13.78 |
| D | 300→300 | 37.87→8.89 | 76.72→47.47 |
| E | 300→300 | 11.80→4.67 | 163.48→164.89 |
| F 黄14 | 106→106 | 40.82→7.72 | 50.59→8.01 |
| G 受信間隔の差 | 292→292 | 52.02→5.89 | 70.29→24.78 |

Bの片側出力（Duckのみ2、ERのみ5）は両方0へ、FのERのみ2は残った。Eの最大は注目点+22.06msの一周期に残った。A〜Gのうち6区間の元公式送出台帳を今回の作業環境で確認できなかったため、Eの残差が異なる入力消費か、フィルタかは未確定。Dは台帳照合可能。

H〜Lは元ログ3,701件の受信時刻・ペイロードのハッシュを公式送出台帳と照合。注目点±0.5秒、両者の入力前後境界から1ms離れた点のみ。同じ指標で旧新を再生し、#414の報告値を再現した。

| 区間 | 入力境界をそろえた点数 | ERとの位置差p95 (mm) 旧→新 | 後着Visionまでの距離p95 (mm) 旧Duck→新Duck / ER |
|---|---:|---:|---:|
| H 加速 | 69 | 8.539→7.660 | 19.6→19.9 / 20.4 |
| I 減速 | 75 | 6.045→5.852 | 26.2→26.1 / 22.9 |
| J 旋回 | 89 | 13.922→3.707 | 43.5→44.7 / 44.5 |
| K 高速欠測 | 73 | 21.124→16.406 | 41.1→42.5 / 50.6 |
| L 静止 | 65 | 0.034→0.031 | 0.7→0.7 / 0.7 |

後着Visionの分母は重複除去済み49/49/36/31/48観測。旧評価手順を再現した指標として、Duckの公開パケット時刻から0〜35ms先の未受信観測へ外挿する。#414は機体内部の時刻を受信時計へ分離したため、この時刻は内部の観測時刻そのものではない。Dの同じ手順33観測ではDuck 98.4→90.0mm、ER 90.4mm。

Kの復帰後3観測に限って公式再生のUDP送出時刻をDuck受信時計の代理として与えた [#414の診断](issue413-erforce-observation-clock.md) では、速度ベクトル差0.306/0.081/0.179m/sが0.000126/0.000090/0.000004m/sへ縮小した（固定treeの既存検証結果を参照）。公式プロセス内の受信時刻は未取得。これまでのK速度差の起因だった観測更新間隔を製品移植で再現できた。

## 追加10分：同じ受信時間軸の再生

旧新Duckには保存済みの実UDP受信台帳の時刻を入力し、29,996ペイロードすべてのSHA-256一致を確認した。そのとき同じネットワークで取った公式ER出力60,202フレームを再利用する。内訳はカメラ0の検出28,801、助走4秒を除く10ms格子、ER最近傍±15ms。入力境界の前後1msから双方が離れた共通機体のみの集計も分離する。公式の実際のパケット消費完了は未観測。

| 指標 | 変更前 | 変更後 |
|---|---:|---:|
| 比較周期数 | 59,650 | 59,650 |
| 共通機体数（延べ） | 60,434 | 60,435 |
| ERとの位置差p95 (mm) | 5.600 | 4.213 |
| 100mm超の点数 | 2 | 2 |
| 最大位置差 (mm) | 600.166 | 598.548 |
| 入力境界を除いた共通機体数 | 21,255 | 21,255 |
| 上記の位置差p95 / 最大 (mm) | 5.753 / 23.071 | 4.740 / 8.004 |
| 上記の速度ベクトル差p95 / 最大 (m/s) | 0.012032 / 0.117350 | 0.000227 / 0.021619 |
| 上記の100mm超 | 0 | 0 |
| 上記の片側出力 Duckのみ / ERのみ | 0 / 2 | 0 / 2 |

大きな差は入力境界を除くと消えた。これは入力範囲が同じとみなせる点では観測時刻の移植が有効だった根拠になる。入口の処理順や出力位相も比較対象であり、600mm級の全点を新しいフィルタ欠陥と扱わない。元の実機の独立位置・採用配信元は未確定。10分の球は生観測77フレーム（100検出）、Duck旧新819延べ球出力。保存済み公式CSVに球の座標がなく、球の一致度はこの区間では算出できない。

## 独立した二眼大会ログ：残る差

2024年の保存済み16MiB圧縮接頭部を最後の完全レコードまで読んだ。途中で終わった最後のレコードは使用しなかった。記録に含まれるVision14,745レコード中、検出14,675枚（カメラ0:7,338、1:7,337）。公式追跡レコードの配信元を分離するとER-FORCE20,992件、TIGERs8,399件の追跡レコード。同一フレーム番号・ペイロードが数十µs間隔で重複記録された例があるため、レコード数は一意のフレーム数と区別する。ここでは前者のみを基準とした。助走4秒、10ms格子、記録ERの最近傍受信±15msでの比較。公式への送受信・処理台帳がないため、入力の一致を確定した比較ではない。12/20の設定を両版で同じにして使用した。

| 指標 | 変更前 | 変更後 |
|---|---:|---:|
| 比較周期数 | 10,097 | 10,097 |
| 共通機体数（延べ） | 212,037 | 212,037 |
| 片側だけの機体数 Duck / ER | 0 / 0 | 0 / 0 |
| 位置差p95 (mm) | 6.155 | 7.511 |
| 位置差最大 (mm) | 188.128 | 189.106 |
| 100mm超の点数 | 34 | 35 |
| 両方が単球を出力した周期 | 9,625 | 9,625 |
| 単球位置差p95 / 最大 (mm) | 85.101 / 6,433.827 | 85.101 / 6,433.827 |
| 球の有無不一致周期 | 227 | 227 |

ロボットの一致度は単一カメラの場合と異なりわずかに悪化した。3.226秒の短い対照は助走4秒未満なので比較点が0、8.271秒の別対照は共通機体8,967件で位置差p95 4.468→4.626mmだった。二眼記録の最大受信間隔は全カメラ21.660ms、カメラ0:37.814ms、1:38.429ms。100ms以上のカメラ受信欠測は片眼・両眼とも0件。カメラ欠測時の処理の比較には別入力か、同じ記録に明示的な入力マスクをかけた検証が必要となる。

球は今回の#414で変更していない。単球比較の大きな差と存在の食い違いが残るため、まず時刻・受信した入力、球の候補選択、座標変換、空中球かどうかを分けて調べる。単球だけの比較では複数球の対応は評価できず、球6m超の残差は物理誤差とは断定しない。
独立照合では6m超は4格子（記録先頭から+77.694176〜77.724176秒）。最大差のDuck位置は(-5.6117, +3.1468)m、ERはほぼ(0, 0)mで、ERパケットはDuck照会の3.961ms後に受信した。直前8.707msのカメラ0（フレーム1826088）の生Visionは(-5609.528, +3146.804)mm、次のVision受信は6.064ms後。直近の観測座標はDuckに近い。ERの元protobufも照合し、連続するフレーム2520715〜2520719では位置(-0, -0, 0)m・速度(-0, -0, 0)m/sで視認性の項目が欠落していた。次のフレーム2520720（記録先頭+77.738240秒）で位置(-5.619376, 3.1456423, 0)mへ戻った。ERの固定版 [SSLVisionTracked::createTrackedFrame](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/gamecontroller/sslvisiontracked.cpp#L61-L77) は state.has_ball() のとき球を出力するが、視認性の設定は未実装（TODO）で通常球も未設定。したがって原点5フレームに球フィールドが存在する事実は確認できるが、視認性の欠落だけで無効とは判定できない。ERの原点出力の意味や有効性、同一の球を示すかは未確定。入力の食い違い・球選別の確認を優先する。

## #414取り込み後の実装差と、残る因果の確認順

下記はロボットの同等性を評価するための実装差。無指令等速予測・位置速度相関補正・主カメラ位置観測雑音4mm／加速度雑音4m/s²・候補距離500mm／別主カメラ42ms・成熟5件／安定候補1秒と未成熟・複数200msは原則共通。具体的な条件を [Duckの予測・補正](../Tracker/Tracker.Core/Engine/RobotTracking/ErForceMotionBlocks.cs)、[観測候補](../Tracker/Tracker.Core/Engine/RobotTracking/ErForceObservation.cs)、[選別・失効](../Tracker/Tracker.Core/Engine/RobotTracking/RobotTrackingPipeline.cs) と [ERの予測・補正](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp)、[選別・失効](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp) で照合する。

| 分類 | Duck | ER-Force | 今回の根拠・判断 |
|---|---|---|---|
| 本体の観測時刻・逆行 | [ObservePeriodicRobots](../Tracker/Tracker.Core/Engine/TrackerEngine/PeriodicRobotObservations.cs) | [Tracker::process](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L83-L159) | R−(S−P)、同一カメラの時刻逆行破棄へ移植済み。Kの速度差、単眼10分で縮小 |
| 入力処理と失効順 | [ProcessPacket / PublishPeriodic](../Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs)、[RobotTrackingSession.Update](../Tracker/Tracker.Core/Engine/TrackerEngine/RobotTrackingSession.cs) | [Processor::handleVisionPacket / process](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/processor.cpp#L303-L326)、[Tracker::process](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L83-L159) | Duck受信時の更新と周期照会、ER周期先頭の失効と一括入力。E・10分の境界や残る片側2件を切り分ける候補 |
| 複数カメラの選択 | [RobotTrackingPipeline.Step](../Tracker/Tracker.Core/Engine/RobotTracking/RobotTrackingPipeline.cs) の早期切替・48ms位置残差解除 | [bestFilter / worldState](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L164-L185) の希望カメラ優先（球の主カメラ） | 二眼でわずかに悪化。発動条件・候補ID・時刻を対応づけ、独自処理の寄与を調べる。今回の二眼位置差の因果は未確定 |
| 不正入力・同じIDの重複 | [RobotTrackingSession.Update.Read](../Tracker/Tracker.Core/Engine/TrackerEngine/RobotTrackingSession.cs) は有限値・必須項目・同じ撮影の同ID重複を検証 | [Tracker::trackRobot](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L567-L629) はID・領域の検証後、検出ごとの候補処理 | 入力保護として区別。実機の因果は未確認 |
| 球 | [BallTracking](../Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs) のカメラ別候補・クラスタ・主球選択と [PeriodicProjection](../Tracker/Tracker.Core/Engine/TrackerEngine/PeriodicProjection.cs) の外挿・視認性減衰 | [Tracker::bestBallFilter / invalidateBall / trackBallDetections](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp) | 構造が異なる。二眼の球差は大きく、独立した要因分析が必要 |
| 外部接続と公開時刻 | RuntimeHostの設定・公式protobufの公開時刻・球／キックに使うVision時計 | ER内部時計でworld stateを照会 | 外部契約は別の仕様として維持。受信口・公開形式までクローンにする必要性は別判断 |
| 制御指令・角速度 | [ErForceMotionBlocks.Advance](../Tracker/Tracker.Core/Engine/RobotTracking/ErForceMotionBlocks.cs) 無指令主体の予測 | [RobotFilter::predict](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L132-L194) 指令中の制御入力・正負の角速度範囲外で制御増分を制限 | 今回は無指令XY比較。指令併用と角度・角速度の同等性は未検証 |

過去の試作（#410の短期減速・滑らかな解除、#412の再検出局所補正）は当初ベースからの利得と復帰段差悪化を保存する。#414でKの速度差を大きく縮め、比較基準が変わった。旧試作の数値を新ベースへの効果として流用せず、既定の採用は3方式とも見送ったままとする。次は移植自体の差（処理順・候補・球）を小さく検証し、既存の同等挙動を悪化させないことを先に確認する。

## 再現方法

[再評価用ファイルベースアプリ](../tools/Tracker.VisionLossExperiments/reevaluation/) を .NET 10 とサブモジュール取得済みの専用チェックアウトで実行する。旧新それぞれ同じ実行ファイルを置き、製品参照先のコミットだけを切り替える。以下の入力ディレクトリおよびCSVは非公開のまま扱う。出力先はリポジトリ外とする。

- `CompareWindow.cs`: A〜Gの原本切片7本、公式参照 `*.frames.csv` / `*.robots.csv`、`settings.json`、`clip-manifest.json` とD〜Gの中心情報 `ClipCandidates.cs` を含む専用入力。CSVの `periodic_error_mm` を共通存在点で集計する。
- `ReplayHoldout.cs`: H〜L（およびD）専用入力の `manifest.json`・`settings.json`・生Visionログ、公式出力・送出台帳・実行時計情報のディレクトリ。入力順・元受信時刻・ハッシュ一致を検査し、入力境界フラグと後着観測距離を別集計する。入力ディレクトリにCSVを出すのでコピーを用いる。
- `ReplayWide.cs`: 保存済み10分の原本、設定、実受信台帳、公式を含むフレーム・機体CSV、時計原点のrun.txt。全ペイロードハッシュ照合を行い、分位点・存在・速度を集計する。2024大会記録は同スクリプトに2引数（圧縮記録と設定）だけ渡すと記録内の公式追跡パケットを配信元別に比較する。

```bash
tool=tools/Tracker.VisionLossExperiments/reevaluation
dotnet run --file "$tool/CompareWindow.cs" -c Release -- "$AG" > "$OUT/ag.csv"
dotnet run --file "$tool/ReplayHoldout.cs" -c Release -- "$HL" "$OFFICIAL"
dotnet run --file "$tool/ReplayWide.cs" -c Release -- "$LONG" "$SETTINGS" "$RECEIVED" "$FRAMES" "$ROBOTS" "$RUN"
dotnet run --file "$tool/ReplayWide.cs" -c Release -- "$TOURNAMENT_PREFIX" "$SETTINGS"
```

今回の実行はファイルベースのソースを .NET 10 Roslynでコンパイルし、固定treeでビルド済みのTracker.Core.dllを参照している。新Core SHA-256 `f5aa15bc92e941beda68182951e549d79bdd067d7dd4813d143128a853f87069`。旧Core SHA-256 `efdb6bbdbba707a6a944600a5a1b014d26528ca8189d67db9e297d19843023f3`。独立担当は別のチェックアウトで上記3ツールを `dotnet run --file … -c Release -- …` により実際にビルド・起動し、いずれも終了コード0を確認した。A〜G、H〜L、2024年大会記録の出力は元の検証結果とバイト単位で一致した。本PRは最新mainへの追従と記録更新、比較用ツールのみ。実機制御の評価、追加試合の取得、新しい移植変更は別対応。

## #415取り込み後：周期失効・受信キューの再評価

比較基準をmain `798bfab6711388a2e29d41a4cf9ac18e55ece5a7`（tree `1529406918157406686348268beddccff06d57ee`）に更新した。[#415](https://github.com/ibis-ssl/Duck/pull/415) の変更は周期機体の受信観測をキューに保持し、周期開始時に古い候補を失効させてから観測を処理すること。受信時は観測を複製し、公開を見送る周期も処理する。成熟済み候補の失効後に遅着観測が来ても以前の速度で復活させず、新候補として成熟条件を適用する。合成反例と関連85テスト、独立レビューの根拠は[移植差・周期失効の記録](issue413-erforce-parity-inventory.md)を参照。球・公開時刻・到着時方式は据え置き。

同じ再評価用ツール・設定・入力で、#414直後（`cb3362f`）の結果と#415直後（`798bfab`）を比較した。上に記録した#414の変更前後とは別段階である。

| 入力 | #415による差 |
|---|---|
| A〜G（各300周期、計2,100周期） | 比較CSVはバイト一致 |
| H〜L（3,701入力）、Dの入力境界付き再採点（745入力） | 機体・フレーム・採点CSV及び集計がすべてバイト一致 |
| 12/20追加10分（受信台帳29,996入力のハッシュ一致） | 59,650比較周期、共通機体60,435、位置差p95 4.213mm・最大598.548mm、100mm超2件で同じ。入力境界を除く21,255件では位置差p95 / 最大4.740 / 8.004mm、速度差p95 / 最大0.000227 / 0.021619m/s、片側0 / 2も同じ。生Vision受信間隔100ms以上6回・最大274.262ms |
| 2024二眼104.976秒（14,675検出） | 全集計がバイト一致。共通機体212,037、位置差p95 / 最大7.511 / 189.106mm、100mm超35件、片側0 / 0。単球9,625周期の位置差p95 / 最大85.101 / 6,433.827mm、存在不一致227周期も同じ |

短区間での欠測前後に新しい出力差は観測されず、広範囲の10分・二眼記録の集計指標も変化しなかった。周期失効順の変更による合成反例の解消と、これらの既存比較での挙動維持を区別する。広範囲の結果は集計の一致であり、全パケットのバイト一致を主張するものではない。E・10分の入力境界、別主カメラ選択、球の移植差の原因は引き続き検証する。#415以外の球摩擦候補や独自の速度補正は含めていない。

#415版のTracker.Core.dll SHA-256は `cc81beb33a5a2f5e5b58bdef8997de7b510a6e408b594eada149678f1aa98ffa`。公開#408 `d0c7f3f8` から最新mainへ通常マージし、製品差分0件を確認した。次の移植変更と2026 Japan Open取得の判断は別段階で行う。
