# 試合で主カメラを見失ったときの比較

[親 #299](https://github.com/ibis-ssl/Duck/pull/299)・[課題 #322](https://github.com/ibis-ssl/Duck/issues/322)・[片側欠測の合成比較 #357](https://github.com/ibis-ssl/Duck/pull/357)。

通常の比較結果では、2台で見えている平常時と、主カメラだけが見失ったときの誤差が同じ集計に入る。発進を追えない箇所が短ければ、試合全体の平均では見えにくい。

今回は [#307 の試走で採った3系統](issue-307-match-command-comparison.md) を使う。撮影とチームの速度指令を同じ受信時計で扱い、シミュレーターの物理位置は採点だけに使う。既存の非公開PCAPは一時入力のままにし、結果にはカメラ欠測の区分ごとの件数と誤差だけを追加する。通常の試合、録画形式、実機、配布は対象外。

比較対象は [#356 取り込み後の親](https://github.com/ibis-ssl/Duck/commit/37ec9f8e7529afc728aecdd0f4f7475c1f4f0ce9)。既存の時刻照合を通過しない入力に採点の結論を出さない。
