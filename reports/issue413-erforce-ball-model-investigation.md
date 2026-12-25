# 接触・不可視寿命差と球減速度の調査（Duck #413）

## 結論

**後続調査の訂正（2026-12-25）**：本報告の2024「固定公式の正高さ0」は、原Visionの撮影時刻と現在の受信時刻を混ぜた再生結果である。後続の[初回飛行・時刻基準の調査](issue413-erforce-first-flight-replay-investigation.md)で、両時刻を整合させると公式実バイナリでも正高さ46点が回復した。以下の係数感度は記録比較の診断として保持し、公式飛行能力の差の根拠とは区別する。

JO2026 p10で固定ER-Force実UDP再生も記録と同じ13.750秒に球を消失（全4000格子の存在一致）。Duck比較は169格子保持する。幾何式の差でなく、比較の地上減速で機体へ近接し、その直後に実入力のカメラ校正が切り替わり、球が遮られ得るという状態が継続することが直接原因。固定公式の実効球モデルは直接測定していない。固定AutoRefの起動経路には、設定ファイルを読み込んでも最初の追跡指令まではTrackerにモデルが伝達されない実装差があり、その初期未設定係数は0。地上減速度だけ0にした診断が球消失と直前の位置・速度を再現した。設定の採否や製品既定変更は別判断とする。

## 実入力・幾何照合

- 親2f139a8e（#422統合）と固定e79f141の比較球関連6blob一致。Core SHA256 3dce84471b8061322ee60c472d744bf0bd3074ce7209df51ffcb5bfbee18eec5。実DLLを使用し、既存4,400格子ledgerと相違0。カメラの位置・過去機体全姿勢・過去球・接触記憶を固定元9814d057の `checkFeasibleInvisibility` に与えた294状態のC++/C#結果は全一致。完全な公式内部状態の照合とは区別する。
- 12.735953136秒の最後の球観測はcam0、原受信Visionの球(-4546.539,-4496.162)mm。比較の候補はcam0、観測1084、未適用0。
- 原始Geometryのみのwrapperではカメラ0/1の完全なderived XYZが両方含まれ、フィールド12000×9000mmは同じ。カメラ0の内部座標は(-0.521238,2.850904,6.314916)mから(0.035659,-4.380719,6.003662)m、13.283009秒で後着更新。15.426343秒に前値へ戻る。カメラ1も同時に交替する。実カメラ機器が切り替わったかは未確認。Duck/ERの固定元は送信者の変化を理由に最新完全校正を拒否しない。

| 相対秒 | 比較（.33） | 比較（配布値.26） | 比較（転がり0） |
|---:|---|---|---|
| 12.740 | 最後の実観測、過去球速184.2mm/s | 186.4mm/s | 194.6mm/s |
| 13.160 | Blue1との距離111.816mm、近接なし | 118.644mm | 144.020mm |
| 13.170 | 距離110.790mm、過去速43.613mm/s、前方正→Nearby | 距離118.091mm、速75.637mm/s、近接なし | 距離145.229mm、速194.588mm/s、近接なし |
| 13.290 | cam0校正交替、Blue1のみ不可視（円内余裕36.707mm、前面-58.837mm、交差あり） | 一時不可視、接触なし | 不可視偽、接触なし |
| 13.650 | Nearby・不可視のまま | 不可視偽に戻る | 不可視偽 |
| 13.740 | 球あり、V(-167.333,368.060)mm/s | 球あり、V(53.045,-76.627) | 球あり、V(110.920,-159.878) |
| 13.750 | 比較のみ保持、通常1秒→不可視10秒の条件成立 | 球なし | 球なし |
| 15.430 | 校正前値に戻り不可視偽 | 球なし | 球なし |
| 15.440 | 候補消失 | 球なし | 球なし |

近接条件：半径90+球半径21.5=111.5mm未満、機体前方、過去速0.1m/s未満。固定元の投影・交差公式を変更する理由は見つからなかった。13.750で接触記憶を使う不可視判定真、過去地上球のままの診断では偽。13.290比較の現在Blue1 SSL(-4569.567,-4446.892)mm、記録(-4569.372,-4447.047)、固定公式(-4569.693,-4446.793)で固定公式との差0.16mm。外部出力は公式内部の過去RobotInfoを表さない。

## 診断試行（採用修正ではない）

球モデルのprotobufには5項目があり、今回の比較用モデルの対象は転がり減速度 `slow_deceleration`（m/s²）、平面速度倍率 `xy_damping` と垂直速度倍率 `z_damping`（いずれも無次元）の3項目である。以下の係数の並びはこの順を示す。

4秒助走後40秒評価、4,000格子。元記録/固定公式の受信時刻最近傍を独立担当の対応台帳で使用。固定公式は元type4を5758件原順送受信、記録と固定公式とも球共通3,488、空512、比較対応なし0。候補ケースの共通3,488格子上のXY/Vxy（mm/mm/s）。

| 条件 | 記録XY p50 / p95 / max | 固定公式XY p50 / p95 / max | 記録V p50 / p95 | 固定公式V p50 / p95 | 比較のみ / ERのみ / 両方空 |
|---|---:|---:|---:|---:|---:|
| Framework配布モデル .33 / .60 / .70 | 1.048 / 11.703 / 212.090 | .471 / 8.295 / 213.180 | 14.531 / 42.897 | 15.000 / 43.060 | 169 / 0 / 343 |
| cam0校正固定（.33） | 同じ | 同じ | 同じ | 同じ | 0 / 0 / 512 |
| AutoRef配布モデル .26 / .69 / .43 | 1.025 / 11.680 / 103.031 | .512 / 8.307 / 103.211 | 11.605 / 39.121 | 12.087 / 40.146 | 0 / 0 / 512 |
| 転がり減速度0、他.60/.70 | .939 / 10.120 / 41.184 | .660 / 7.607 / 65.936 | .275 / 23.881 | 1.718 / 26.719 | 0 / 0 / 512 |
| 比較対象3係数0 | 前行と全ledger/比較CSVがbyte一致 | 同じ | 同じ | 同じ | 0 / 0 / 512 |

13.740消失直前の三者位置・速度（mm/mm/s）：

| 条件 | X | Y | Vx | Vy |
|---|---:|---:|---:|---:|
| 記録ER | -4435.087 | -4657.886 | 111.083 | -160.208 |
| 固定公式ER | -4434.177 | -4658.607 | 111.737 | -160.570 |
| Duck .33 | -4545.876 | -4477.032 | -167.333 | 368.060 |
| Duck .26 | -4493.332 | -4574.030 | 53.045 | -76.627 |
| Duck 0 | -4434.686 | -4658.367 | 110.920 | -159.878 |

![時系列速度と存在](issue413-erforce-ball-model-investigation.svg)

校正の固定は存在差を消すが同じ共通球座標・速度誤差を維持し、原入力の校正交替を破棄するため見送り。減速度0はこの窓の既存地上/接触/不可視規則を保ったまま原因仮説を支持する。配布モデル.26も存在差を解消するが速度と軌跡に差が残る。この感度は記録に合わせた値を無条件採用する根拠ではない。飛行/跳ねの2024陽性窓は固定公式の正高さ0 vs 記録46、現比較95で別検証を要する。係数0の適用経路の確証、固定公式内部消費境界、旧実機設定、全窓の一般化は未確認。

## 固定元の設定経路

- AutoRef [da862ea config](https://github.com/robotics-erlangen/autoref/blob/da862ea353d877fbbb66dd73827543b78364dc6a/config/field-properties/field.txt)：配布値.26/.69/.43に加え、`fast_deceleration` 3.6、`switch_ratio` .67を持つ。[Dockerfile](https://github.com/robotics-erlangen/autoref/blob/da862ea353d877fbbb66dd73827543b78364dc6a/Dockerfile)はbuild・run段の作業ディレクトリを `/home/default` に揃え、build段の `/home/default/config` をrun段へコピーする。[config.h.in](https://github.com/robotics-erlangen/autoref/blob/da862ea353d877fbbb66dd73827543b78364dc6a/src/config/include/config/config.h.in)のLinux設定ディレクトリは `${CMAKE_SOURCE_DIR}/config/` であり、このイメージのビルドでは `/home/default/config/` となる。[CLI](https://github.com/robotics-erlangen/autoref/blob/da862ea353d877fbbb66dd73827543b78364dc6a/src/cli/autorefcli.cpp#L101-L150)初期cmdはstrategy/autorefとamunのポートだけ。別のtracking指令を動的に受ければ以下の伝達が発生する。
- Framework [WorldParameters ctor/handleCommand](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/worldparameters.cpp#L40-L110)はconfigを読み込むが、`handleCommand`で更新signalをemit。ヘッダの`m_ballModelUpdated=true`初期値を確認、最初の空tracking指令でもemitする。Geometryは球モデルを更新しない。[Processor ctor](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/processor.cpp#L126-L143)はWorldParameters生成の後にTracker生成/接続。[Processor command](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/processor.cpp#L668-L670)はhas_trackingのみで呼ぶ。
- [Tracker ctor](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L34-L47)にはモデル初期コピーなし、[Tracker header](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/include/tracking/tracker.h#L76-L102)に独立`world::BallModel`を保持、setter内のみコピー。[world.proto](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/protobuf/world.proto#L42-L50)の各optional floatは明示defaultなしで未設定0。[候補生成 L548-L555](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L548-L555)はTrackerのモデルを渡す。実行時に発行された追加tracking指令の確認は独立担当の調査対象。
- 校正送信者は[worldparameters.cpp L142–155](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/worldparameters.cpp#L142-L155)で警告後にemit、[processor.cpp L552–570](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/processor.cpp#L552-L570)は受信Geometry先、検出queue後。[tracker.cpp L332–343](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L332-L343)は完全derived値を後着適用。[近接と不可視](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundcollisionfilter.cpp#L545-L629)、[過去姿勢判定L409–425](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/ballgroundcollisionfilter.cpp#L409-L425)。

## 判断

調査のみ。製品コード/既定、主PR、他Issueは変更なし。今回の三条件の試作は比較環境のパラメータ・入力置換に限定。固定元の起動時モデル状態とその後の明示更新を区別した仕様確認が必要であり、現段階で係数・寿命・校正固定をPRに追加しない。

### 独立ソース調査による補足

固定AutoRefの実行ログはheadlessモード・init.luaの2021 entrypointで成功。独立担当が固定da862eaのLuaのinitと再帰的require先24ファイルおよびbackendのコマンド経路、固定Framework全体のtracking command記述を確認した。CLI起動cmdにtrackingがなく、AutoRef Luaにtracking/sendCommand記述はない。Framework Luaのtracking commandはsimulator限定の`moveObjects`デバッグ機能（該当呼出なし）で、GCルール発行は別経路。任意コマンドの送信機能自体は存在する。未設定の可能性が強く、実行時にTrackerモデルを直接取得するまで確定係数とはしない。Geometry statusに配布値が含まれてもTrackerへの更新signalを証明しない。

### 2024固定短窓の係数感度（別の調査）

元原Vision696パケット、95格子（元記録の正高さ46格子＋後続49）。固定公式AutoRef同原入力の実UDPでは95格子すべて正高さなし。比較は同一固定Core、原受信順・校正、±15ms記録比較。モデル値を変更しても初回再構成の陽性・最大高は消えず、跳ね返り区間に違いが出る。

| 比較用モデル（転がり/平面/垂直） | 正Z格子 | 最後の正Z（ms） | 共通球数 | 記録XY p95(mm) | Z p95(mm) | V p95(mm/s) |
|---|---:|---:|---:|---:|---:|---:|
| .33/.60/.70 | 95 | 940 | 95 | 92.412 | 154.605 | 1720.106 |
| .26/.69/.43 | 94 | 930 | 95 | 92.412 | 152.538 | 1706.515 |
| 0/.60/.70 | 95 | 940 | 95 | 92.412 | 154.605 | 1720.106 |
| 0/0/0 | 46 | 450 | 94 | 2.143 | 1.479 | 10.187 |

最大正高さは全モデル615.392mm。比較対象3係数0では負高さ1格子を公開境界の規則で除外したため共通94・記録のみ1。比較中断・必須欠落・球時刻逆行0。固定原版Flyは物理モデルを初回飛行再構成ではなく、跳ね区間の`afterBounce`で参照する。比較対象3係数0は記録の落下末尾を説明するが固定公式の初回正高さ0とは一致しない。初回の球関連付け・RobotInfo・観測消費境界/候補履歴が別の検証対象となる。

## 比較仕様を分ける提案（実装・採用前）

| 比較する起動条件 | 比較モデルの出所 | 範囲 |
|---|---|---|
| CLI起動、tracking指令未到達 | Tracker独立protobufの未設定0 | 初期状態の仮説を診断。起動後の実値を取得して判定する |
| AutoRef配布モデルの伝達後 | 固定AutoRef自身のfield config .26/.69/.43 | 明示した実行条件として検証。実機の設定と同一と断定しない |
| Framework配布モデル | Framework配布値 .33/.60/.70 | 既存比較の継続対照 |
| シミュレータ/明示更新 | 実際に追跡指令から伝達された値 | 実入力・実受信境界と同時に照合後に採否判断 |

比較用の起動状態と明示モデル設定を同じものとして扱わず、初期状態から後続指令による更新へ遷移する契約を明確にする。現在の既定値・公開出力を変更せず、今回の係数感度・校正固定は調査だけに留める。
