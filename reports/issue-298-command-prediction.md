# 制御指令の追従比較
[親 #298](https://github.com/ibis-ssl/Duck/issues/298) ・ [子 #322](https://github.com/ibis-ssl/Duck/issues/322)

[短縮試合 #308 の検証](issue-307-match-command-comparison.md)で、同一撮影・物理位置と指令を比較する手段を用意した。[完走した試走](https://github.com/ibis-ssl/Duck/actions/runs/49943753372/job/153940367625)は青0対黄0、時計満了。減速の遅れ40→12ms、旋回40→16ms、停止40→4ms、100mm超の飛び11→11。指令に反して動かない場面の速度誤差80mm/s超の最長時間は31.838→191.658msに悪化した。

[#323](https://github.com/ibis-ssl/Duck/pull/323) では横ずれを抑えたが、指令変更前の移動から静止中の見かけの速度を作る反例が残ったため採用しない。次の候補では補正後の観測状態と出力の速度予測を分け、指令の影響を一周期に限定して比較する。この限定は Duck 独自。ER-Force 由来なのは指令の適用時間を区切り、古い指令を使わない発想である。通常起動への接続や既定の変更は別に判断する。
