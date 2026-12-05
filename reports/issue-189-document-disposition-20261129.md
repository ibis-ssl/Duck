# #189 関連文書の扱いの確認記録

## 確認対象

- [Issue #189](https://github.com/ibis-ssl/Duck/issues/189)（親課題 #185）
- Duck の確認時点: `ae221ba6b9dbeb875a2254d11c644a4f7d2b2872`
- [設計書の基準](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/SKILL.md)
- [Aspire の現行設計](../Tracker/Design/Testing/aspire-simulation-test-environment.md)を AppHost の環境・接続・準備判定および周辺資源との共有契約の正本とする。

## 関連5文書の判断

| 文書 | 扱い | 根拠と境界 |
| --- | --- | --- |
| [aspire-004a-workflow.md](../Tracker/Design/Testing/aspire-004a-workflow.md) | 履歴として保持 | PR #28 の作業順と当時の試験条件を定める。冒頭で製品仕様ではないことを明記し、現行設計を正本としている。当時の接続条件を現行の配置へ書き換えない。 |
| [aspire-006c2-integration-plan.md](../Tracker/Design/Testing/aspire-006c2-integration-plan.md) | 別担当へ委譲 | PR #69、#70 の情報源特定・差分計算への接続と性能測定の計画である。比較結果の生成や表示の設計は [#187](https://github.com/ibis-ssl/Duck/issues/187) の担当とし、当時の検証計画は保持する。AppHost の接続境界だけを正本で扱う。 |
| [issue114-positive-readiness-tracking.md](../Tracker/Design/Testing/issue114-positive-readiness-tracking.md) | 更新対象は正本のみ。原本は保持 | 対戦参加資源ごとの開始前・開始後の証跡、帰属・鮮度、証跡不足時に準備未完了とする現行契約を含む。正本の対戦開始・最終判定と整合する範囲で参照する。#114 は終了済みであり、実機検証記録や当時の未確認事項を現行の合格結果に置き換えない。試合進行・完走の変更は既存の担当へ委譲する。 |
| [issue49-kickoff-api-phase-followup.md](../Tracker/Design/Testing/issue49-kickoff-api-phase-followup.md) | 履歴として保持 | 固定版で観測した状態不一致と限定した修正、PR #116 の終端記録を残す資料であり、承認済み設計を変更しないと明記されている。現行の試合開始契約の変更は [PR #160](https://github.com/ibis-ssl/Duck/pull/160) と重ねない。 |
| [issue49-positive-readiness-followup.md](../Tracker/Design/Testing/issue49-positive-readiness-followup.md) | 履歴として保持 | 受入不足、PR #115 の証跡契約、準備判定だけの検証結果、および #50 との境界を記録する資料である。開始前の証跡を試合完走の証明へ広げず、当時の残件と確認結果を保持する。 |

## 変更範囲

#189 では上記5文書の原本を一律に改訂しない。配置・通信・準備判定・停止の図とその対応表は正本で管理し、#160 の起動・試合進行と #187 の DebugHost 固有設計を二重編集しない。この記録は文書の扱いを確認したものであり、製品の実行や実機での受入を証明するものではない。
