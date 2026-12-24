# 周期照会をCraneが受け取った場合の互換性

## 結論

周期照会でER-Forceに近い位置を出せるだけでは、Crane側の判断が同じとは限らない。現行のCraneの既定設定では個体が含まれないフレームを定期的に受け取ることで、Aの長い欠測中に利用不可へ移行できた。反対に、任意設定の「同じ速度が5フレーム続いたら外挿とみなす」処理を有効にすると、10ms周期の候補は現行の受信駆動方式と異なる判定を生じた。実際の構成でこれらの任意設定が有効かは未確認。Crane・Duckの製品コード、設定、公開を変更しない。

## 受信側の契約

現行Duckの [TrackerPacketGenerator](https://github.com/ibis-ssl/Duck/blob/7847ed26604f97cef6852870c6905b6623455fee/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs) は、Coreの `FrameNumber`、`DataTimestampNs / 1e9`、位置・速度のmm→m、単精度の各フィールドをofficial protobufへ格納する。

Crane develop `2878b190` の [WorldModelDataProvider](https://github.com/ibis-ssl/crane/blob/2878b190/crane_world_model_publisher/src/world_model_data_provider.cpp#L1067-L1186) は、フレームの時刻・番号・受信壁時計を `TrackerFrameGate` へ渡し、棄却されたフレームでも経過した保持期限を評価する。対象ロボットが含まれる正常フレームは受信処理時のROS時刻を新たなVisionのstampとして採用する。位置の有限性で利用可否を決めるため、対象が含まれる限り、撮影がなく推定だけを繰り返す状態でもstampが進む。Visibilityの値だけを変えてもこの利用可否とは直接対応しない（[変換 L1381以降](https://github.com/ibis-ssl/crane/blob/2878b190/crane_world_model_publisher/src/world_model_data_provider.cpp#L1381-L1438)）。

| 入力状態 | 判定（外挿検知無効、保持0.15秒） |
|---|---|
| 対象あり、位置有限 | 受信処理時刻を記録し利用可能 |
| フレームあり、対象なし | 最後の採用時刻から0.15秒超で利用不可 |
| フレーム全体なし | 受信処理自体が呼ばれないため、その経路の期限判定は進まない |

[Publish経路 L570–583](https://github.com/ibis-ssl/crane/blob/2878b190/crane_world_model_publisher/src/world_model_data_provider.cpp#L570-L583) には、味方の帰還との統合でオドメトリ代用を有効にした場合に、受信がない間も保持判定を進める分岐がある。下記の薄い再現はこの代用を無効とした受信時の判断までで、全ROS publish経路、後段のWorldModel Wrapper、フィードバック統合や制御を再現していない。実際の利用可否が同じだけ残ると断定しない。

```mermaid
flowchart LR
    I[official tracker frame] --> G{FrameGate}
    G -->|棄却| H[保持期限のみ評価]
    G -->|採用| P{対象あり}
    P -->|なし| H
    P -->|あり| S[受信時刻でstamp更新]
    S --> E{味方4WSかつ任意検知ON}
    E -->|はい| D[同速度連続数とframe時刻差で検知]
    D --> K[検知中は正常位置とstamp保持]
    E -->|いいえ| U[利用可]
```

公式の純粋な判定ヘッダー [tracker_frame_gate.hpp](https://github.com/ibis-ssl/crane/blob/2878b190/crane_world_model_publisher/include/crane_world_model_publisher/tracker_frame_gate.hpp) と [tracker_stale_detector.hpp](https://github.com/ibis-ssl/crane/blob/2878b190/crane_world_model_publisher/include/crane_world_model_publisher/tracker_stale_detector.hpp) をそのまま実行して確認した。既定は [crane.launch.xml](https://github.com/ibis-ssl/crane/blob/2878b190/crane_bringup/launch/crane.launch.xml#L36-L48) の各guard=0、vision hold=0.15秒、odom fallback=0。実機起動時に変更した設定の有無は未特定。

## データと方法

- 実機クリップA/B/Gを現行Duck Coreで再生し、#402の実験パッチと#403の固定時計写像で周期照会も実施した。実験専用コピーでは、周期照会の戻り値に元の速度2成分と姿勢を取り出すための項目を加えた。
- 現行Core出力および周期候補の対象ロボット位置・速度・方位を**本番TrackerPacketGenerator**でofficial protobufへ変換し、シリアライズ→デシリアライズした。受信したフィールドの単精度を維持してC++へ渡した。現行は各受信駆動出力の番号と撮影時刻、周期は仮のwire契約として毎周期新番号、`timestamp` は照会時刻を記録受信時計に写像した時刻T、個体が失効すれば対象を含めない。
- 公式のC++ヘッダーを変更せずLinuxでコンパイル。FrameGateの棄却、StaleDetectorの状態機械と、上の保持判定に対応する最小の受信時状態だけを模した。全5,490出力の直列再現、A/B/G中心前後1.5秒、各300個の10ms比較点。実際のROSノードを起動せず、UDP送信なし。送信・受信遅延0、ROS時計と記録受信時計を同一としている。
- 任意guardの試験は全対象が味方かつ4WSで有効なことを仮定する。記録の機体種別を推測して実設定扱いしない。位置・速度の変換は実protobuf生成器を用いるが、全ボールや全ロボットの同期出力は試験外。

## 判定結果

「利用可能」は受信処理モデルによる値。各300比較点あたり利用可能だった点数を示す。現行／周期候補。

| 仮のguard設定 | A | B | G |
|---|---:|---:|---:|
| 既定（guardすべてOFF） | 300 / 272 | 300 / 300 | 300 / 300 |
| 遅れ0.3秒・再開間隔0.5秒・再開3新規フレーム棄却 | 292 / 272 | 300 / 300 | 296 / 300 |
| 連続同速度5フレームのみ（最小速度0.3m/s、復帰保持2） | 184 / 172 | 212 / 223 | 300 / 274 |
| フレーム時刻間隔0.25秒・同速度のみ | 300 / 272 | 300 / 300 | 297 / 300 |
| 上記guardをすべて有効 | 176 / 172 | 212 / 223 | 296 / 274 |

既定条件のAで、現行は全300点が利用可のまま。そのうち35点は最後の採用時刻から0.15秒超で、受信がないためこの受信経路では期限判定が回らなかった。周期候補は対象不在フレームを出し続け、+1,200msで利用不可、+1,480msに復帰した（300点中28点が不在）。B/Gでは対象不在フレームがあっても0.15秒の保持期限内に復帰し、全300点が利用可だった。

任意のFrameGateを有効にした現行Aは古いフレーム1件と再開2件、Gは古いフレーム1件を棄却した。周期候補では全3区間で棄却0件。10ms周期で現在時刻のframeを発行することは、FrameGateから見た「古さ」「全受信の停止」の意味も変える。個体の観測が止まったことを同じgateで識別できる訳ではない。

任意の同速度5フレームguardでは、現行→周期の外挿検知開始回数はA 1→5、B 2→8、G 0→5。Gは利用不可が0→26点になった。Aの中心以降の初回利用不可は+230→+220ms、Bは+140→+130ms。受信間隔を短くして速度の同値の出力が増えれば、固定フレーム回数は短時間で到達する。実機上の誤検知の有無・物理真値は未確定。

## フレーム番号・時刻の同一性

同じ速度1m/sの8入力（10ms間隔）を公式StaleDetectorに与えた最小試験。5フレーム条件を有効とする。

| 番号と時刻 | 重複件数 | 検知開始回数 |
|---|---:|---:|
| 同じ番号・同じ時刻を8回 | 7 | 0 |
| 同じ番号・時刻だけ更新 | 0 | 1 |
| 番号も時刻も更新 | 0 | 1 |

周期出力の番号だけを固定しても、時刻が変われば新規フレームになる。この試験の本質は実装内の `frame_number == last_frame_number` **かつ** `frame_timestamp == last_frame_timestamp` の判定である。最小再現：

```cpp
#include "tracker_stale_detector.hpp"
// 上記の固定コミットにある純粋なヘッダーを使用する。
crane::TrackerStaleDetector detector({5, 0.0, 0.3, 2, 0.5});
for (int i = 0; i < 8; ++i) {
  auto result = detector.update({
    true, 1u, 1.0 + i * 0.01, 1000000000LL + i * 10000000LL,
    0.0, 0.0, 0.0, 1.0, 0.0
  });
  // 同じ番号でも時刻が更新されるため duplicate は false。
}
```

## 採否

- 利点：定期的な対象不在フレームにより既存の受信時の失効判定が働く。Aの既定guard OFFで確認できた。
- 欠点：任意のguardは周期・タイムスタンプ・新規フレーム数に依存する。周期出力だけでは物理観測の鮮度をCraneに通知できない。本番のwire設計、Craneの実設定、帰還統合込みの動作を確認する必要がある。
- 判断：既存設定の変更・周期候補の採用はまだ行わない。**「現在時刻へ予測したフレーム」と「最後に生観測が得られた時刻」は異なる情報**として扱う必要がある。現在時刻フレームだけを配信する場合に、旧任意guardの意図が保たれるかを設計・レビュー時に確認する。

検証材料の元データ、個別座標CSVは非公開。仮wire契約の全フレーム生成・受信側最小比較はクラウド上の実験に留めた。
