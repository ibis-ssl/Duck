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

## 静止が続くと結果は逆になる

[Realistic](https://github.com/ibis-ssl/framework/blob/c7a7f7d927f5095516c5af7afeb1058f34475d89/config/simulator-realism/Realistic.txt#L16) の 2 台で、シミュレーターの物理位置と推定位置の距離を比べました。表の値は小さい順に並べたときの 95 パーセンタイルです。

| 区間 | Duck | ER-Force |
| --- | ---: | ---: |
| 走行中の 28 点 | 113.30 mm | 49.03 mm |
| 停止直後を含む 59 点 | 89.58 mm | 23.31 mm |
| そのうち末尾 25 点 | 2.79 mm | 20.37 mm |

末尾では、機体を左右に約 20 mm ずつずらして検出する 2 台の偏りが、Duck の統合でほぼ打ち消し合います。1 台だけなら 22.13 mm と 21.65 mm です。

## 比較の条件と限界

- 同じ直進と停止を 2 条件で記録しました。両実装に同じ Vision パケットを同時に渡し、走行指令は渡していません。16 ms ごとの通知時点で、その時点の物理状態と利用できる最新出力を比較しました。
- Duck の `sim` は 100 時点で 49 回確定しました。[main](https://github.com/ibis-ssl/Duck/tree/d553382785fc092dc18f9eca2120f7da41a7d01c) と [試作を無効にした版](https://github.com/ibis-ssl/Duck/tree/1622c158f3c0be61ddeab55e36bbbafd57581f06) は 6 条件の 294 回で位置・速度・採用観測が一致しました。
- [ER-Force の外部入力](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L94-L132) は 100 回の出力要求にすべて応答しました。両実装を別の場所でビルドし直し、比較結果が一致することを確かめました。
- シミュレーターの通知はパケット内の送信時刻より 27 ms 早く届きました。両方の入力を 32 ms 遅らせても、Realistic 2 台の停止後の最大移動量は Duck 104.14 mm、ER-Force 8.83 mm です。通信遅延の測定ではありません。
- 走行例は青 8 の 1 パターンです。[録画 A・B](tracker-robot-second-camera.md) や録画 C、実機での原因はこの試験だけでは分かりません。通常の推定処理と設定は変えていません。
