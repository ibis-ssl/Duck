# Duck の技術文書で yomiyasu をどう使うか

## 先に固定した比較対象

[前回の8段落](https://github.com/ibis-ssl/Duck/blob/c9c44913d443410ae4768b26faafd48fa367b2e2/reports/diagnostics/issue66-yomiyasu/comparison.json)のうち、[基準版](https://github.com/ibis-ssl/Duck/commit/2cad0838f80011d12e50121f830fcb361732557f)の指定2文書に原文がそのまま残る5段落を対象とする。残り3段落は設計書本文に同じ形では残っていないので、古い説明を戻さない。

| 文書 | 対象段落と基準行 | 読み手が区別すること |
| --- | --- | --- |
| [トラッカー設計](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Design/Core/tracker-architecture-plan.md#L7) | architecture-01（7行） | 追跡エンジン・本番寄りの実行体・診断画面の役割 |
| [DebugHost の手引き](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/README.md) | debughost-01／02／03／04（3、73、122、157行） | 受信と任意の送信、内部成功と実送信、既定の接続先、元データの再投入 |

対象は設計書1段落・README 4段落。#165が更新したMCAP診断画面の解説と、#144の許可語整理は対象外。既存の検査設定・辞書は変えない。
