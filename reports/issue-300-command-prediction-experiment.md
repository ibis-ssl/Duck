# 自チームの指令を使うと、どれだけ早く動きに追い付けるか

[子課題 #300](https://github.com/ibis-ssl/Duck/issues/300) ・ [親 PR #299](https://github.com/ibis-ssl/Duck/pull/299)

**同じ観測を再生した模擬実験では、照会時の速度の遅れが平均 63 ms から 26 ms になりました。**
一方、壁に阻まれた機体では、瞬間的に実際より速く動いていると推定します。
まずは比較に限って有効にし、通常起動は変えません。実機や通常の試合の測定値ではありません。

## 何を手掛かりにするか

たとえば青 2 番が右へ走り、上へ曲がる場面です。
カメラで曲がり始めを確認する前でも、機体に届く速度目標から進行方向の変化を先読みできます。

```mermaid
flowchart LR
  a[Crane の目的地] --> b[CM4 の位置制御]
  b --> c[青 2 番への速度目標]
  c --> d[時刻を合わせて予測]
  e[前回の推定位置と速度] --> d
  d --> f[撮影位置で補正]
  g[Vision で見えた青 2 番] --> f
  f --> h[青 2 番の位置と速度]
```

**指令は動きの予告であって、動いた証拠ではありません。** ロボットから返る位置情報は予測に使いません。
指令に添付された位置は、対象を取り違えないための照合にだけ使います。

| 参照した処理 | 取り入れた点 |
| --- | --- |
| ER-Force の[遅延補正](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/processor.cpp#L402-L408)、[宛先の選択](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L677-L691) | 機体で効き始める時刻、チーム、番号を合わせる |
| ER-Force の[撮影前の予測と照会](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/robotfilter.cpp#L72-L120)、[速度からの加速度計算](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/robotfilter.cpp#L159-L201) | 指令の切替時刻で区切る。速度を変える時間を最低 10 ms とし、区間末で 20 ms 以上古い指令は使わない |
| [Crane の位置目標](https://github.com/ibis-ssl/crane/blob/46972b141a43b465487e0ef04f92c5b0e6b14e89/crane_sender/src/ibis_sender_node.cpp#L405-L435) → [CM4 の変換](https://github.com/ibis-ssl/Orion_CM4/blob/d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a/cm4/bridge/cm4_sim.cpp#L659-L725) | 目的地での終端速度（mode 4）ではなく、位置制御後の並進速度（mode 3）を使う |
| ibis の[受信形式](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/simulator/ibis_protocol.h#L130-L199)と[速度制限](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/simulator/simulator.cpp#L718-L864) | 再送を除き、非常停止は制動目標と区別。平面上の加速度は加速 4、減速 6 m/s² とし、より低い指令上限があれば優先 |

ER-Force の実装（GPL-3.0-or-later）は動作を調査し、C# で独自に実装しました。
同一出力を狙った移植ではありません。角速度・共分散は従来どおりです。

## うまくいかなかった条件と対策

- **先読みし過ぎる。** 最初の各軸 10 m/s² の試作は、発進で 54 ms、直角旋回で 100 ms 先行しました。そこで軸ごとではなく、速度差の大きさを上限で抑えました。
- **指令どおりに動けない。** 同じカメラで 80 ms 以上、位置が 12 mm 以内に留まると、連続した発進指令の重みを 80 ms かけてゼロにします。4 m/s² の発進なら 80 ms で 12.8 mm 動くためです。動きが見えれば再び使います。これは Duck 独自の扱いです。
- **見失ったまま指令だけが続く。** 最後の観測から 80 ms を超えて加減速しません。指令だけで新規の機体を生成したり、追跡期限を延長したりしません。

## 同じ入力での比較

固定版の CM4 で、発進、2 回の方向転換、停止を含む 4.8 秒の速度指令を生成しました。
位置制御とパケットは実装そのものです。目的地、撮影、機体の運動、伝達遅れは模擬しています。

| 3 mm の撮影雑音、位相 12 通りの平均 | Vision のみ | 指令あり |
| --- | ---: | ---: |
| 照会時の速度遅れ（前回の出力を持ち越す行を含む） | 63.08 ms | 25.75 ms |
| 撮影時の速度遅れ（新規に確定した行のみ） | 38.42 ms | 0.67 ms |
| 位置の二乗平均平方根誤差 | 1.964 mm | 1.378 mm |
| 速度の二乗平均平方根誤差 | 88.675 mm/s | 42.421 mm/s |
| 1 回の移動量の最大誤差 | 4.040 mm | 3.616 mm |
| 停止後の最大位置誤差 | 1.837 mm | 1.825 mm |

撮影時の遅れを取り除いても、出力をまとめて確定する待ち時間は残ります。
停止後の最大誤差は 12 通り中 3 通りで増え、停止後の位置の二乗平均平方根誤差は平均 1.309 → 1.310 mm でした。

| 追加した条件 | 観測したこと |
| --- | --- |
| 雑音なし | 位置誤差 1.474 → 0.279 mm。照会時の遅れ 63 → 26 ms |
| 5 件に 1 件と 650 ms ごとの連続 55 ms の指令を欠落 | 位置誤差 1.969 → 1.421 mm。照会時の遅れ 63 → 28 ms |
| 指令の時計だけを ±12、±40 ms ずらす | 指令ありの撮影時の遅れ −3 ～ +5 ms。負は先行 |
| 0.4 ～ 1.15 秒に壁で動けない状態、雑音あり | 動けない間の最大推定速度は Vision のみ 47.8、対策前 192.7、対策後 83.8 mm/s。対策後でも最大位置誤差 2.40 mm（Vision のみ 1.79 mm） |

**壁で止まったままの時間**：上の拘束例では 400 ms に移動を指令し、412 ms に効き始め、450 ms に推定速度が最大になりました。
両方式の位置の差は最大 1.31 mm（483 ms）です。速度ベクトルの差は 650 ms に 1.21 mm/s、683 ms 以降は解放まで 1 mm/s 未満でした。
指令の適用から、差が十分小さくなったと確認できるまで 271 ms です。これは 1 例であり、収束時間の保証ではありません。

20 条件すべてで 100 mm を超える移動量の誤差は両方とも 0 件です。
元から発生していないため、**座標飛びが減ったとは言えません**。

<details>
<summary>測り方と単体テストの結果</summary>

CM4 を 1 ms ごとに呼び、12 ms 後に目標速度を模擬機体へ渡します。
機体は時定数 30 ms の一次遅れと加減速上限 3.7 / 5.2 m/s² を持ち、Duck とは異なる式で進みます。
1 台のカメラを毎秒 60 枚とし、両軸に位相の異なる周期的な雑音を加えました。独立した 12 試合ではありません。

先頭・末尾 100 ms を除き、同じ 277 件の照会と 138 件の新規出力を照合します。
速度遅れは模擬機体の真の速度と推定速度の二乗誤差が最小となる時刻差（±100 ms を 1 ms 刻みで探索）です。
CPU の処理時間ではありません。位置・移動量は時刻をずらさず撮影時刻で測り、停止後は停止指令後に機体速度が 5 mm/s 未満になった部分です。

別に、速度を直接与えるテストで 16 ms ごとに 51 点を比較しました。
下の時刻差は速度変化の半分に初めて到達したときのずれで、上の時刻探索とは異なります。

| 運動（最大 1.2 m/s） | 時刻差（Vision のみ → 指令あり） | 位置誤差（同左） |
| --- | ---: | ---: |
| 発進 4 m/s² | 42 → 10 ms | 1.636 → 0.370 mm |
| 停止 6 m/s² | 44 → 12 ms | 1.964 → 0.017 mm |
| 直角旋回 4 m/s² | 43.9 → 11.9 ms | 1.967 → 0.012 mm |

停止後の最大誤差は 4.153 → 0.090 mm。実際の加速度と設定をずらした 6 条件も含む 9 条件で、時刻差の絶対値、位置・移動・到達後の誤差はすべて縮小しました。

</details>

## 試すには

既に時刻付きの指令があれば [CaptureReplay の手順](../Tracker/Tracker.CaptureReplay/README.md#自チームの指令で追従が変わるかを調べる) で再生できます。
通常の Vision 録画だけでは宛先や適用時刻は分かりません。色と時刻の出所を確認した入力を使ってください。

<details>
<summary>固定版 CM4 から 20 条件を再現する</summary>

Duck のルートから Bash で実行します。.NET 10、C++17、OpenSSL 開発用ヘッダー、固定版を含む Orion_CM4 の取得済みリポジトリが必要です。
[比較プログラム](issue-300-paired.cpp) は出力先の入力ファイルを上書きするため、専用の一時ディレクトリで動かします。通信は行いません。

```bash
set -eu
: "${ORION_CM4:?Orion_CM4 リポジトリの絶対パスを指定してください}"
dotnet build Tracker/Tracker.CaptureReplay -c Release
cli="$PWD/Tracker/Tracker.CaptureReplay/bin/Release/net10.0/Tracker.CaptureReplay.dll"
src="$PWD/reports/issue-300-paired.cpp"
cd "$(mktemp -d)"
git -C "$ORION_CM4" archive d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a cm4/bridge cm4/control | tar xf -
g++ -std=c++17 -O2 -I. -Icm4/control "$src" cm4/control/position_controller.cpp -lcrypto -o paired
./paired --fixture | sha256sum

run() {
  echo "delay,offset,noise,drop=$* phase=${PHASE:-0} blocked=${BLOCKED:-0}"
  ./paired "$@"
  dotnet "$cli" compare-robots input.tsv --parts runtime --parameters sim > original.tsv
  dotnet "$cli" compare-robots input.tsv --parts runtime --parameters sim --cm4-commands cm4.tsv --own-team B > prediction.tsv
  ./paired "$@" original.tsv prediction.tsv
}
run 12 0 0 0
for i in {0..11}; do PHASE=$i run 12 0 3 0; done
run 12 0 3 1
for offset in -12 12 -40 40; do run 12 "$offset" 3 0; done
BLOCKED=1 run 12 0 0 0
BLOCKED=1 run 12 0 3 0

# 最後の拘束例。左から撮影時刻（ms）、2 方式の位置差（mm）、速度差（mm/s）
awk -F '\t' '
  $8 == "out" && $3 >= 1400000000 && $3 < 2150000000 {
    if (NR == FNR) { x[$3]=$9; y[$3]=$10; vx[$3]=$11; vy[$3]=$12; next }
    print ($3-1000000000)/1000000, sqrt(($9-x[$3])^2+($10-y[$3])^2), sqrt(($11-vx[$3])^2+($12-vy[$3])^2)
  }
' original.tsv prediction.tsv
```

単体テストの 715 バイトの確認用入力は、現在位置 (0, 0) m、目標 (0.6, 0.8) m、速度上限 1.2 m/s、加速度上限 4 m/s²、青 2 番、連番 9 です。
`--fixture` の SHA-256 は `d49cf094b4b057c43fda32a23cce18410422d693e106e95d89224d121e6493b6` です。

</details>

## 採用の範囲

- 通常の `TrackerEngine()` は従来どおりです。比較時のみ自チームを指定し、確定済みの観測がある機体に `TryQueueRobotVelocity` で指令を渡します。
- 相手やボールの予測には指令を渡しません。接触判定など、推定位置に依存する後段の全判定が同じとは限りません。
- 実試合での指令記録、時計の同期精度、複数機体・複数カメラでの効果は未確認です。試合で確認する前に起動の既定値は変更しません。
