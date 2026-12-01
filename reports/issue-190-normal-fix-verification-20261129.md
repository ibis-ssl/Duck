# #190 開発用 UDP 転送設計の通常レビュー修正確認

## 対象と判定

- Duck Issue #190 / [Draft PR #197](https://github.com/ibis-ssl/Duck/pull/197)
- ブランチ: `docs/issue-190-development-udp-design`（base: `main`）
- 通常レビュー対象: `c06c628f0f4f7340bb0798e490f8d280845347da`
- 今回の修正確認対象: `5949914b304b1ab8721019bb01bedcb226bf92b4`
- 比較先 main: `85b5d7dd54eaed01b2b3421b88394ffba9081213`、共通祖先: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`
- 確認日: 2026-11-29（UTC）。前回と同じ通常レビュー担当による限定修正確認。独立最終レビューではない。

**判定: PASS_WITH_HELD（必須3件解消、新規必須指摘なし）。** 技術判定および下記の成功済み CI は修正確認対象の固定 HEAD に適用する。この報告の保存後の HEAD に対する独立レビューや CI の成功を意味しない。

## 指摘の修正確認

| 指摘・重要度 | 判定 | 前回の問題と今回の確認根拠 |
| --- | --- | --- |
| R190-01 / High | 解消 | 全体図のクラス名・役割不足と幅360pxでの判読性。全体図を1540pxから430px幅の縦型に変更。`WindowsDevelopmentUdpTransfer`、`UdpTransfer` と両方向の役割を明示。原寸と幅360pxの静的描画を目視し判読可能。比較が必要なビジョン・トラッカーの方向と境界は同じ図に残し、詳細図は分離を維持。 |
| R190-02 / Medium | 解消 | 公開ポート更新図の一本道を修正。所有ID不変時は再作成なし、復帰待ちと期限切れ、再作成・公開ポート取得・復旧状態・稼働サービス確認の失敗を分岐で示す。説明表112～124行、本文136行、S/AC/T-05～09を現行実装と照合。 |
| R190-03 / Medium | 解消 | S-03（154行）を「トラッカー受信後、送信先取得時に割り当てがない」に修正。T-03（170行）で当該データの無送信、並行ビジョン転送停止、終了値1の記録の3点を確認する計画を明記。 |

図・本文・表の根拠:

- [全体図](../Testing/duck-development-udp.dio.svg)、[公開ポート更新図](../Testing/duck-development-udp-port-flow.dio.svg)、[設計書](../Testing/duck-development-udp-design.md)。
- [所有IDの監視と失敗時停止](https://github.com/ibis-ssl/Duck/blob/5949914b304b1ab8721019bb01bedcb226bf92b4/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L912-L960)、[復帰待ち・稼働確認](https://github.com/ibis-ssl/Duck/blob/5949914b304b1ab8721019bb01bedcb226bf92b4/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L962-L1007)、[従属サービスの再作成と復旧確認](https://github.com/ibis-ssl/Duck/blob/5949914b304b1ab8721019bb01bedcb226bf92b4/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L1009-L1057)。
- [受信後の送信先取得・並行転送停止](https://github.com/ibis-ssl/Duck/blob/5949914b304b1ab8721019bb01bedcb226bf92b4/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L73-L115)、[割り当てなしの例外と異常終了記録](https://github.com/ibis-ssl/Duck/blob/5949914b304b1ab8721019bb01bedcb226bf92b4/Testing/Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs#L68-L84)。

## 範囲と退行確認

前回の HEAD から今回の技術 HEAD までの差分は次の5ファイルのみ:

- `Testing/duck-development-udp-design.md`
- `Testing/duck-development-udp.dio.svg`
- `Testing/duck-development-udp.drawio`
- `Testing/duck-development-udp-port-flow.dio.svg`
- `Testing/duck-development-udp-port-flow.drawio`

共通祖先からのPR差分は設計書1件、SVG4件、編集元4件の計9件（報告追加前）。製品コード・設定・挙動に変更なし。現行mainの直接依存コードと一致。既存の #160（試合起動・実測）、#176／#180（固定入力準備）担当の節への退行なし。公開ポートの説明例64076から60463への更新と39111の受信口不変は維持。先行版の値を現行測定値や固定設定として扱っていない。

## 確認結果

| 項目 | 結果 |
| --- | --- |
| 静的 SVG 描画 | 4枚とも Inkscape の原寸・幅360pxの描画成功。変更図の文字、接続、分岐を目視確認。 |
| 編集元・内包モデル | 4組の XML が一致。外部画像参照なし。 |
| 図・表・実装・リンク | 図のラベルと対応表、固定コミットのコード根拠を確認。相対リンクと固定定義参照36件の存在・行範囲を確認。 |
| 対象文書 textlint | PASS |
| 対象文書 cspell | PASS |
| 対象文書 許可一覧 | PASS |
| 差分検査 | git diff --check PASS（修正差分およびPR全差分）。 |

対象文書の検査は固定HEADの一時展開で実施。既存の全体文書検査不合格は前回確認で変更対象外と基準側の同一指摘を確認済み。今回は全体検査を再実行せず、対象文書の成功と区別する。

### 対象HEADの自動CI

[run 46205567359](https://github.com/ibis-ssl/Duck/actions/runs/46205567359) の head_sha は `5949914b304b1ab8721019bb01bedcb226bf92b4` と一致。完了、全体結論 success。

| ジョブ | 結果 |
| --- | --- |
| test | success |
| ASPIRE-NET-002 Linux packet flow | skipped |
| ASPIRE full-stack Linux acceptance | skipped |

## 保留・次工程

Draw.io CLI が未導入のため、モデルの再描画と編集・保存・再読込の往復は未確認。静的描画やモデル一致を編集往復成功とは扱わない。既存の全体lint不合格、先行PR統合後の文書整合と実測記録分離は別扱い。実機、Dockerによる受け入れ試験、新規手動CIは今回対象外。

通常レビューの必須修正確認は完了。今回の報告のみを同じDraftブランチに追加する。設計・図・旧証跡・製品・設定を変更しない。独立最終レビュー、マージ、親課題 #185 の終了は行わない。
