# 停止した青 8 が約 10 cm 戻って見える理由

**機体は止まっています。Duck の推定だけが進み、観測位置に戻りました。**
カメラの雑音をなくし、1 台だけにしても再現します。今回の約 10 cm の跳ねには、2 台の観測の約 40 mm のずれは必要ありません。

## どの処理で戻るか

無雑音の 2 台で、進行方向の位置 X と速度を追いました。時刻は出力を比較した時点です。

| 時刻 | 機体の X | Duck の X | Duck の速度 | 採用した撮影番号 |
| --- | ---: | ---: | ---: | ---: |
| 1.720 秒 | 66.04 mm | 155.01 mm | 1,121 mm/s | 43 |
| 1.752 秒 | 66.04 mm | 168.13 mm | 820 mm/s | 44 |
| 1.784 秒 | 66.04 mm | 66.04 mm | 0 mm/s | 47 |

1.752 秒には、[観測を選ぶ処理](https://github.com/ibis-ssl/Duck/blob/d553382785fc092dc18f9eca2120f7da41a7d01c/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L85-L115)が予測から 120 mm 以内の撮影 44 を残します。新しい撮影 45 は 124.84 mm 離れています。

次は 46、47 とも範囲外です。信頼度が同じなので新しい 47 を選びます。
その撮影時点の予測は 207.51 mm、観測は 66.04 mm。差が 141.47 mm になり、[追跡を初期化する処理](https://github.com/ibis-ssl/Duck/blob/d553382785fc092dc18f9eca2120f7da41a7d01c/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L343-L358)が位置を観測値に、速度をゼロに戻します。

## カメラを 1 台にしても跳ねるか

停止後の **32 ms 間の最大移動量** です。16 ms ごとに開始時点をずらし、停止後 59 点から取れる全 57 区間を調べました。Duck が出力を更新した時点だけには絞っていません。

| 入力 | Duck | ER-Force |
| --- | ---: | ---: |
| 無雑音・2 台 | 102.09 mm | 7.67 mm |
| 無雑音・どちらか 1 台 | 102.09 mm | 7.73 mm |
| Realistic・2 台 | 104.14 mm | 7.66 mm |
| Realistic・カメラ 0 のみ | 102.57 mm | 7.31 mm |
| Realistic・カメラ 1 のみ | 105.80 mm | 7.12 mm |

## 撮影を間引かずに更新すれば直るか

**窓内の全画像を使っても、停止後の跳ねは残りました。** カメラ 0 の同じ無雑音データ 100 枚を Duck の Core に直接入力しました。
20 ms の集約窓、予測式、係数、120 mm の判定条件は固定し、窓内の更新方法だけを変えました。

| 窓内の更新 | 再初期化した撮影番号（予測との差） | 停止後の最大位置誤差 | 32 ms の最大移動量 |
| --- | ---: | ---: | ---: |
| 現行：1 枚を選ぶ | 47（141.47 mm） | 102.09 mm | 102.09 mm |
| 比較：撮影順にすべて使う | 44（121.51 mm） | 113.91 mm | 113.91 mm |

現行は撮影 43 → 44 → 47 を選び、内部の更新間隔が 16 ms から 48 ms に延びます。
全画像を使うと毎回 16 ms ですが、撮影 43 では機体の X が 66.04 mm に対し、推定はすでに 179.95 mm です。
そのため、48 ms の空白がなくても撮影 44 で予測と観測の差が 120 mm を超えました。

両条件とも再初期化は 1 回です。途中の推定は出力せず、同じ 49 回の出力のうち停止後の 29 回（28 区間）を比較しました。RuntimeHost の受信順は試験対象外です。

## 同じ撮影を使っても速度に差が出るか

**差が出ます。** 指令なしで次の位置を予測する式はどちらも「位置 ＋ 速度 × 経過時間」です。違うのは、観測から速度を直す方法と、その計算にどの撮影を使うかです。

| 処理 | Duck | ER-Force |
| --- | --- | --- |
| 観測の採用 | [カメラ・チーム・機体ごとに窓内で 1 枚を選択](https://github.com/ibis-ssl/Duck/blob/d553382785fc092dc18f9eca2120f7da41a7d01c/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L47-L115) | [同じ ID の近い追跡候補に振り分ける](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L598-L668)。今回は全撮影を使用 |
| 更新時刻 | [撮影時刻を優先](https://github.com/ibis-ssl/Duck/blob/d553382785fc092dc18f9eca2120f7da41a7d01c/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L42-L46) | [受信時刻から処理時間などを差し引く](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L105-L139) |
| 予測から大きく離れた観測 | [120 mm を超えた撮影 47 で再初期化](https://github.com/ibis-ssl/Duck/blob/d553382785fc092dc18f9eca2120f7da41a7d01c/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L343-L358) | [500 mm は対応付けの上限](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L613-L668)。今回は同じ追跡を継続 |
| 通常の補正 | [位置と差分速度に同じ割合を適用](https://github.com/ibis-ssl/Duck/blob/d553382785fc092dc18f9eca2120f7da41a7d01c/Tracker/Tracker.Core/Engine/TrackerEngine/Kalman.cs#L87-L125) | [位置と速度の誤差の連動から速度用の係数を別に計算](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/kalmanfilter.h#L48-L83) |
| 出力 | [カメラ別の推定を統合](https://github.com/ibis-ssl/Duck/blob/d553382785fc092dc18f9eca2120f7da41a7d01c/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L470-L499)。比較側で次の確定まで保持 | [補正後の状態とは別に、出力要求時刻まで予測](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/robotfilter.cpp#L72-L120) |

無雑音のカメラ 0 に絞り、撮影 44 の同じ観測 X（66.04 mm）を追いました。Duck の予測は前回の状態から復元し、ER-Force は観測更新の前後を記録しました。記録の追加前後で 100 回の出力の比較列はすべて一致しました。

| 実装 | 予測 X | 観測 − 予測 | 位置の補正量 | 補正後 X | 補正後の速度 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Duck | 172.94 mm | −106.90 mm | −4.81 mm | 168.13 mm | 820.42 mm/s |
| ER-Force | 70.26 mm | −4.22 mm | −2.15 mm | 68.11 mm | 11.15 mm/s |

撮影 44 を処理したのは Duck が 1.752 秒、ER-Force が 1.720 秒です。同じ 1.752 秒の出力なら、ER-Force は撮影 46 まで使って 65.73 mm です。**同じ撮影でも、補正する前から予測が異なります。** 撮影 37 の状態と以後の採用順をそろえても、撮影 44 の補正後の速度は Duck の式で 820 mm/s、ER-Force の式で −17 mm/s でした。

<details>
<summary>予測の出発点と採用順をそろえた再計算（撮影 37〜44）</summary>

撮影 37 の Duck の位置・速度・分散から始め、両方に 39 → 41 → 43 → 44 を渡しました。出力時の先読みはありません。以下は実装の出力ではなく、X 軸だけの計算です。

| 撮影 | Duck の式：位置 / 速度 | ER-Force の式：位置 / 速度 |
| --- | ---: | ---: |
| 37（開始） | 35.85 mm / 1,369 mm/s | 35.85 mm / 1,369 mm/s |
| 39 | 78.86 mm / 1,344 mm/s | 64.00 mm / 1,365 mm/s |
| 41 | 119.13 mm / 1,258 mm/s | 76.68 mm / 642 mm/s |
| 43 | 155.01 mm / 1,121 mm/s | 72.81 mm / 99 mm/s |
| 44 | 168.13 mm / 820 mm/s | 69.22 mm / −17 mm/s |

撮影 39 は予測 79.67 mm、観測 63.89 mm とも共通です。ER-Force の式は位置を大きく直しても、最初の 1 回では速度をより多く残します。再初期化が起きる前に、その後の補正で差が広がりました。

</details>

### 前回の位置ずれを速度補正から外せばよいか

**撮影 35 では減速に追いつきやすくなりますが、停止後の撮影 44 では逆効果です。** 無雑音の撮影 35 では、直前の観測 X は 10.80 mm、補正後の X は −50.75 mm でした。現行の[速度補正](https://github.com/ibis-ssl/Duck/blob/c08f993b480bdf652e2f50ed68568b0b8def9188/Tracker/Tracker.Core/Engine/TrackerEngine/Kalman.cs#L87-L125)では、この差も次の 32 ms に進んだ距離に含めます。そのため、観測間の速度が 810 mm/s に落ちても推定速度は上がりました。

速度補正だけで前回の補正位置の代わりに前回の観測位置を使い、補正率は変えません。各行は現行と同じ状態から 1 回だけ更新した X 方向の速度です。撮影時点の値で、出力時刻までの先読みは含みません。

| 撮影 | 補正前 | 現行 | 前回のずれを除外 |
| --- | ---: | ---: | ---: |
| 35 | 1,253 mm/s | 1,337 mm/s | 1,228 mm/s |
| 44 | 1,121 mm/s | 820 mm/s | 1,071 mm/s |

次に、録画 3 本で採用観測と時刻をそろえ、補正後の状態を次の予測に使いました。前回の更新時刻に観測がない場合は現行の式を使います。位置補正と 120 mm の判定基準は同じです。

| カメラ別の追跡での再初期化 | 録画 1 | 録画 2 | 録画 3 |
| --- | ---: | ---: | ---: |
| 現行 | 767 | 639 | 673 |
| 前回のずれを除外 | 1,493 | 1,044 | 1,138 |

この回数は比較区間内で予測と観測の距離が基準を超えて状態を作り直した回数で、統合後の座標が跳ねた回数ではありません。全録画で再初期化が増えたため、**この変更は採用せず、既定の処理を維持します。**

### 急停止と誤検出を両方抑えられるか

[共分散の比較試験](tracker-robot-covariance.md)から、次の 3 項目を独立に切り替えました。

- A：位置と速度の共分散を保持し、速度用の係数を分ける。
- B：[加速度の標準偏差 4 m/s²](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/robotfilter.cpp#L203-L249) から経過時間に応じて運動のばらつきを加える。
- C：計算で仮定する観測の標準偏差を 200 mm から 4 mm に下げる。

| 変更 | 再初期化した撮影 | 停止後の最大移動 | 速度が収まるまで | 静止中の誤検出 2 枚での最大位置ずれ |
| --- | ---: | ---: | ---: | ---: |
| 現行 | 47 | 102.09 mm | 96 ms | 19.48 mm |
| C | なし | 11.54 mm | 160 ms | 57.91 mm |
| B | 47 | 101.73 mm | 96 ms | 24.23 mm |
| B＋C | なし | 8.25 mm | 128 ms | 64.86 mm |
| A | 47 | 109.39 mm | 96 ms | 10.80 mm |
| A＋C | なし | 4.37 mm | 128 ms | 56.41 mm |
| A＋B | 47 | 108.42 mm | 96 ms | 15.01 mm |
| A＋B＋C | なし | 3.86 mm | 32 ms | 67.77 mm |

この停止で再初期化を避けたのは C を含む 4 条件です。ただし、3 項目すべてを変えると静止中の誤検出による最大位置ずれは 19.48 mm から 67.77 mm に増えます。誤検出が 1 枚でも 9.77 mm から 40.74 mm に増えるため、一律には変更しません。

<details>
<summary>再計算の手順と指標</summary>

- 撮影 37 の初期値は X = 35.846068 mm、速度 = 1,369.419640 mm/s、位置分散 = 2,154.205948 mm²、速度分散 = 9,468.508936 (mm/s)²、共分散 = 0。撮影 44 の次は 47 から 97 までの奇数。撮影番号の差に 16 ms を掛けて間隔を求め、信頼度は 1 とします。
- 採用順を固定し、予測と観測の X の差が 120 mm を超えると観測位置、速度 0、初期分散 40,000 と 10,000、共分散 0 に戻します。製品の判定は XY 距離です。撮影 41 以降の隣接更新間の最大移動を測るため、前節の固定 32 ms 幅とは異なります。速度の絶対値が以後 100 mm/s 以下に収まるまでを撮影 41 から測り、再初期化も含めます。
- 誤検出は別の合成試験です。16 ms 間隔の 300 枚で初めの 184 枚は X = 0、次の 1 枚または 2 枚だけ 80 mm、以後は 0。初期分散は再初期化時と同じです。誤検出での再初期化はなく、誤検出なしの静止対照では全条件で位置と速度が 0 のままでした。
- 時間差を秒で t、位置分散を p、速度分散を w、共分散を c とします。予測値は p′ = p + 2tc + t²w + Qxx、w′ = w + Qvv、c′ = c + tw + Qxv。A なしでは c と c′ を 0 に固定します。追加分 (Qxx, Qvv, Qxv) は B なしで (1000t², 1000, 0)、B ありで (4000000t⁴, 16000000t², 8000000t³) です。
- 観測分散を R とし、位置係数 K = p′ / (p′ + R)、速度係数 L は A ありで c′ / (p′ + R)、なしで K / t。予測位置と速度にそれぞれ残差の K 倍、L 倍を加えます。補正後は p = (1 − K)p′、c = (1 − K)c′、w は A ありで w′ − Lc′、なしで (1 − K)w′。p と w の下限は 0.001 です。

</details>

## 静止が続くと結果は逆になる

[Realistic](https://github.com/ibis-ssl/framework/blob/c7a7f7d927f5095516c5af7afeb1058f34475d89/config/simulator-realism/Realistic.txt#L16) の 2 台で、シミュレーターの物理位置と推定位置の距離を比べました。表の値は小さい順に並べたときの 95 パーセンタイルです。

| 区間 | Duck | ER-Force |
| --- | ---: | ---: |
| 走行中の 28 点 | 113.30 mm | 49.03 mm |
| 停止直後を含む 59 点 | 89.58 mm | 23.31 mm |
| そのうち末尾 25 点 | 2.79 mm | 20.37 mm |

末尾では、機体を左右に約 20 mm ずつずらして検出する 2 台の偏りが、Duck の統合でほぼ打ち消し合います。1 台だけなら 22.13 mm と 21.65 mm です。

## ER-Force は誤検出でも位置を保てるか

停止直後の跳ねと誤検出への強さは別です。静止した青 8 の位置を、カメラ 0 が X 方向に 80 mm ずらして検出する入力を合成しました。走行指令なしで [ER-Force 本体](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/robotfilter.cpp#L270-L319) に 32 ms 間隔で 224 枚を渡しました。

誤検出なしの出力との X の差は、**1 枚だけで最大 93.13 mm、2 枚連続で 109.38 mm** でした。検出の信頼度を 1 から 0.1 に下げても同じです。この条件では、ER-Force と同じ処理にするだけでは誤検出による跳ねを防げません。

## 比較の条件と限界

- 誤検出の合成試験とは別に、同じ直進と停止を 2 条件で記録しました。両実装に同じ Vision パケットを同時に渡し、走行指令は渡していません。16 ms ごとの通知時点で、その時点の物理状態と利用できる最新出力を比較しました。
- Duck の `sim` は 100 時点で 49 回確定しました。[main](https://github.com/ibis-ssl/Duck/tree/d553382785fc092dc18f9eca2120f7da41a7d01c) と [試作を無効にした版](https://github.com/ibis-ssl/Duck/tree/1622c158f3c0be61ddeab55e36bbbafd57581f06) は 6 条件の 294 回で位置・速度・採用観測が一致しました。
- [ER-Force の外部入力](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L94-L132) は 100 回の出力要求にすべて応答しました。両実装を別の場所でビルドし直し、比較結果が一致することを確かめました。
- シミュレーターの通知はパケット内の送信時刻より 27 ms 早く届きました。両方の入力を 32 ms 遅らせても、Realistic 2 台の停止後の最大移動量は Duck 104.14 mm、ER-Force 8.83 mm です。通信遅延の測定ではありません。
- 走行例は青 8 の 1 パターンです。[録画 A・B](tracker-robot-second-camera.md) や録画 C、実機での原因はこの試験だけでは分かりません。通常の推定処理と設定は変えていません。
