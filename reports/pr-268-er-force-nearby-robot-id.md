# 別番号の読み違いを除く処理の照合（#268）

[設定と動作](../Tracker/Design/Core/Details/tracker-robot-comparison.md#近くの別番号を除くとき) ｜ [回帰テスト](../Tracker/Tracker.Tests/RobotComparison/ErForceNearbyIdTests.cs)

同じ検出を同じ順で渡すと、判定を有効にした Duck は録画 2 本の 14,124 件すべてで ER-Force の出力と許容差内で一致した。
ただし、正しい後続機を見失う例も本家と同じように再現した。**本家との一致は正解の証明ではない**。既定は変更しない。

## 何を変えたか

SSL-Vision がすでに付けた番号を追跡に使うかどうかだけを切り替える。
画像認識、カメラの選択、ボール、UDP の時刻は変更しない。
設定を切り替えた時点でロボットの履歴を初期化し、以前の判定結果を持ち越さない。

ER-Force `38563d1` の[別番号との比較](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L431-L464)、
[距離の条件](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L613-L623)、
[出力の照会](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/tracker.cpp#L229-L262)と
[生位置の更新](https://github.com/robotics-erlangen/framework/blob/38563d11879b4b8dd4ee8009b1d49cc88fae8abf/src/amun/processor/tracking/robotfilter.cpp#L350-L372)を参照し、Duck の候補ごとにカメラ別の出力履歴を持たせた。
本家のコードは転載・翻訳せず、動作を独立に実装した。外部依存は増やしていない。

### なぜ前回の出力が必要か

同じカメラで青 4 を 0 ms に 0 mm、16 ms に 180 mm で観測し、32 ms に青 2 を 310 mm で観測する。
16 ms の補正位置は約 170 mm なので、補正値なら距離は約 140 mm、生位置なら 130 mm になる。

| 本家への入力は同一、出力照会だけを変更 | 32 ms の青 2 |
|---|---|
| 毎回照会する | 除外。直前の生位置との差は 135 mm 未満 |
| 16 ms の照会だけ省く | 出力される。直前の生位置はまだ反映されていない |

Duck は撮影ごとに照会する条件に合わせた。今回の撮影の列挙順で結果が変わらないよう、全番号の判定を終えてから生位置を更新する。

## 録画での照合

#266 と同じ録画 2 本・4 区間から計 642 フレーム、採用した撮影 2,463 枚を使った。
本家を固定版からビルドし、指令なしで撮影ごとに `queuePacket → process → worldState` を実行。
同一時刻は受信順とし、各組の末尾で比較した。UDP の時刻表示が計算時刻より早い 606 フレームも、表示値ではなく計算時刻をそろえた。

| 録画 | 対応した機体出力 | 無効：許容差外 | 無効：Duck のみ | 有効：許容差外 | 有効：片方のみ |
|---|---:|---:|---:|---:|---:|
| A（372 フレーム） | 8,184 | 93 | 58 | 0 | 0 |
| B（270 フレーム） | 5,940 | 15 | 0 | 0 | 0 |

- 区間・フレーム・色・番号を照合。許容差は位置 0.001 mm、速度 0.01 mm/s、向き 0.000001 rad、角速度 0.0001 rad/s。有効時の位置差・速度差の最大はともに 0。
- A の青 4 は無効時に 11 フレームで位置が異なり、最大差は 112.69 mm。有効時は 372 フレームすべてで一致した。無効時の 2 本の集計は変更前の結果とバイト単位で一致した。
- 表では同じ撮影で同色・同番号が重複したときの除外条件もそろえた。重複を本家にそのまま渡す場合、有効でも A 202 件、B 127 件が許容差外。録画に真値はなく、実際の位置精度は未判定。

## 正解を用意した検証

合成 33 系列、撮影 112 枚で、判定有効時の出力 166 件は本家と過不足なく許容差内で一致した。
境界の 134.99 / 135 / 135.01 mm、カメラの違いと順序、他チーム、候補の失効も確認した。

| 状況 | 分かったこと |
|---|---|
| 青 4 の近くで一度だけ青 2 と誤認 | 無効では両方が残る。有効では青 2 を除外 |
| 190 mm 離れた平行な経路ですれ違う | 有効でも 21 回とも両機を保持 |
| 190 mm 間隔で同じ方向へ 3 m/s、撮影間隔 20 ms | 先行機の前回位置と後続機の今回位置は 190 − 60 = 130 mm。正しい後続機を除いてしまう |

最後の例では本家と判定有効の Duck はともに、200 ms 時点で後続機が真値から 600 mm 遅れ、220〜320 ms の 6 回は出力しなかった。
無効なら 17 回とも出力し、最大位置誤差は 2.22 mm 以下だった。方式の採否は別途判断する。

## 再検証

実装 `7f7c34d`、.NET SDK 10.0.401。関連テスト 220 件成功、失敗・スキップなし。

```bash
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj -m:1 \
  --filter 'FullyQualifiedName~RobotTracking|FullyQualifiedName~RobotComparison|FullyQualifiedName~ErForceNearbyId|FullyQualifiedName~CaptureReplay|FullyQualifiedName~RuntimeMatchRecording|FullyQualifiedName~TrackerEngine|FullyQualifiedName~RuntimeHostYaml|FullyQualifiedName~TrackerConfiguration'
```

上のコマンドは Duck の回帰テスト。録画原本と本家の実行環境は含まない。
配布用の入力ファイル一覧、ソース側の固定ハッシュ 10 件、同梱 YAML の一致を確認した。ローカルでは Docker イメージの起動と実機試験は行っていない。
