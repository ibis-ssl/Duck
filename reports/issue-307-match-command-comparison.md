# 同じ試合の速度指令と撮影で追従を比べる

[子課題 #307](https://github.com/ibis-ssl/Duck/issues/307) ・ [比較器 #308](https://github.com/ibis-ssl/Duck/pull/308) ・ [親 PR #299](https://github.com/ibis-ssl/Duck/pull/299)

**短縮試合は完走。実際の試合での指令の有効性は未判定。**
カメラの撮影が分割されたときの記録と読み取りを直し、合成入力で分割前と同じ採点になることを確認した。
通常起動で指令を使う根拠にはまだしない。

## 短縮試合で起きたこと

[12 月 17 日の試走](https://github.com/ibis-ssl/Duck/actions/runs/49930156781/job/153893896448)は、Linux、前後半各 45 秒、休憩 2 秒、Crane 録画なし。青 0 対 黄 1 で時計満了。
比較器は [2452fe4](https://github.com/ibis-ssl/Duck/commit/2452fe435e7be1801c9091a3fb3f93d49b3eecbe)。
パケット 614,168 件を記録し、カーネルでの破棄は 0 件だったが、比較器が記録の形式を受け付けず終了コード 2 で停止した。

- 取得条件で除外したものは「カーネルでの破棄」に含まれない。
- [当時の処理](https://github.com/ibis-ssl/Duck/blob/a553887e63ef937cf7e16a82012fb28799b35be0/.github/workflows/dotnet-test.yml#L2032-L2046)は指令を含む記録を試走後に削除する。試走で最初に拒否されたパケットは特定できない。
- 次に確認するのは、修正後の実試合で指令を登録でき、物理位置と時刻が合い、同じ機体・撮影の組で差を計算できるか。試合の完走だけでは合格にしない。

## 欠落を再現して直す

[試走の設定](https://github.com/ibis-ssl/Duck/blob/a553887e63ef937cf7e16a82012fb28799b35be0/Testing/Duck.Testing.AppHost/apphost.yaml#L17-L21)は [2020B](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/config/simulator/2020B.txt)。
[両チーム各 11 台](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/simulator/simulator.cpp#L1289-L1305)を撮影すると、[先頭カメラ](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/amun/simulator/simulator.cpp#L485-L531)の映像座標にはフィールドとカメラの情報も付く。

この生成処理と同じ[幾何変換](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/protobuf/geometry.cpp#L130-L161)・Protobuf で、両チーム全員とボールが見える 1 例を組み立てた。
撮影情報 799 B、幾何情報 818 B、ラッパーを含む UDP 本文 1,623 B。IPv4 では 1,651 B になり、上限 1,500 B を超える。後続断片には宛先ポートがない。

| 合成記録を tcpdump 4.99.5 に通した場合 | 記録件数 | 採点 |
| --- | ---: | --- |
| 分割なし | 1,351 | 成功 |
| 分割あり、[旧条件](https://github.com/ibis-ssl/Duck/blob/a553887e63ef937cf7e16a82012fb28799b35be0/scripts/issue-307-match-capture.sh#L47-L54) | 1,351 | 撮影 148 件の後続断片がすべて欠落し、元のエラーを再現 |
| 分割あり、修正条件で取得、旧比較器 | 1,499 | 先頭断片を拒否 |
| 分割あり、修正条件で取得、[修正した比較器](../Tracker/Tracker.CaptureReplay/RobotComparison/Cm4MatchTape.cs) | 1,499 | 148 件の撮影を復元。分割なしと採点結果の JSON がバイト単位で一致 |

修正条件では、試走のシミュレーターが `224.5.23.2` に送る UDP に限り、`dst port 10020` または `ip[6:2] & 0x1fff != 0` を取得する。
復元はポート 10020 の先頭断片と送信元・識別子が一致し、順序と長さが連続する場合だけ。最後の断片が届いた時刻で受け取る。
重複・欠落・時刻の逆転・100 ms を超える分割は比較を中止し、データの中身ではなく件数と理由だけを返す。
指令・物理位置の取得条件と通常の録画は変更しない。

## 何を比べるか

[ER-Force 由来の予測と Duck 独自の選別](issue-300-command-prediction-experiment.md)を使い、黄の機体を同じ撮影順で 2 回計算する。
同じ試合の入力を使うため、指令に反応した結果がさらに次の指令に影響するかは分からない。

| 同じ時計で記録する経路 | 用途 |
| --- | --- |
| 撮影 10020 | 指令なし・ありの双方が受け取る |
| CM4 → シミュレーター 12346 | 黄の機体に対応する速度指令だけを「あり」側の予測に使う |
| シミュレーター → CM4 50100～50110 | [物理演算後の位置](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/simulator/simulator.cpp#L1047-L1116)。採点専用で、推定器には渡さない |

### 時刻をそろえる

[物理更新](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/amun/simulator/simulator.cpp#L272-L313)の時刻を T とする。
[None 設定](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/config/simulator-realism/None.txt#L13-L18)で[撮影の表示時刻](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/amun/simulator/simulator.cpp#L400-L406)は T + 30 ms、送信予定は T + 35 ms。
物理位置は T の値なので、撮影時刻をそのまま使うと 30 ms 先の位置と比べてしまう。

1. 実際にパケットが出た時刻と送信予定との差の中央値を取り、撮影時刻に足して 30 ms を引く。指令の時刻は逆変換する。実機や別設定には適用しない。
2. 複数枚をまとめたロボット出力は、先頭のラベルではなく、最後に更新した撮影と照合する。撮影間隔 16 ms・等速 1 m/s の合成試験で標準側の位置誤差は 16.001 → 0.004 mm。
3. 時刻差の中央値からのずれの 95 パーセンタイルが 10 ms 超なら棄却。速度 300 mm/s 以上の 20 点以上で前後 30 ms より対応が良く、位置差を速度で換算した誤差が 8 ms 未満であることも求める。120 ms ずらした合成入力は位置差 112.416 mm で棄却した。

### 速度変化への追従と副作用

物理位置の前後 16 ms の差から速度を求め、推定速度との二乗誤差が最小のずれを −64～+128 ms の範囲で 4 ms ごとに探す。正は遅れ。最小点が端か複数なら判定しない。
全候補で同じ時刻を使い、物理位置が途切れた箇所や再配置をまたぐ区間は除外する。出力の飛びは、採点できない区間も含め、40 ms 以内に 100 mm を超えた移動を別に数える。

次は **合成した黄 2 台・カメラ 2 台交互の試験**。上の 22 台・カメラ 1 台の分割試験や、実際の短縮試合とは異なる。
各区間は重なるため合計しない。値は指令なし → あり。

| 区間 | 機体・時刻の組 | 速度の遅れ (ms) | 位置の二乗平均平方根誤差 (mm) |
| --- | ---: | ---: | ---: |
| 全体 | 136 | 60 → 44 | 6.088 → 5.121 |
| 発進 | 10 | 60 → 36 | 10.193 → 8.662 |
| 減速 | 12 | 52 → 48 | 10.631 → 8.930 |
| 方向転換 | 10 | 68 → 44 | 14.898 → 13.151 |
| 停止 | 6 | 52 → 48 | 15.034 → 12.629 |
| 指令に反して動かない | 24 | 判定不可 | 0.004 → 0.330 |

- 100 mm を超える飛びは両方とも 0 件。全体の最大位置誤差は 25.019 → 22.946 mm。
- 速度指令が 400 mm/s 以上でも実際の速さが 80 mm/s 以下のとき、速度誤差が 80 mm/s を超え続けた最長時間は 0 → 32 ms。120 ms 以上動けなかった区間では最大位置誤差も 0.012 → 1.078 mm に増えた。原因を接触とは断定しない。
- 1 台のカメラで 22 台を写し、同じ 2 台だけを採点した分割試験では遅れは 36 → 36 ms。改善量を他の撮影条件に当てはめない。

[比較コマンド](../Tracker/Tracker.CaptureReplay/README.md#短縮試合の物理位置と比べる) ・ [再現テスト](../Tracker/Tracker.Tests/RobotComparison/Cm4MatchComparisonTests.cs) ・ [採点の定義](../Tracker/Tracker.CaptureReplay/RobotComparison/Cm4MatchScores.cs)

```shell
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj -c Release --filter FullyQualifiedName~Cm4MatchComparisonTests
```

比較器の Release ビルドは警告・エラーなし。関連 195 件成功。実試合での採点、実機での有効性、通常起動への導入は未確認。
