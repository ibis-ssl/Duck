# Duck #206・Draft PR #219 独立最終設計レビュー

## 判定と対象

2026年12月5日、独立最終レビューの修正確認は**合格**。必須指摘 IFR-01、IFR-02 はともに解消し、必須残件は0件。判定は Windows ホスト通常試合の設計に適用する。 [Draft PR #219](https://github.com/ibis-ssl/Duck/pull/219)

| 項目 | 値 |
| --- | --- |
| 対象ブランチ | `task/issue206-windows-host-standard-match` |
| 設計の固定起点 | `2d67e55c24bdd5dea620dc5ea2ec21edc92fa651` |
| 初回の独立レビュー対象 | `e62e2d18c1ebedde205b5a3500acf94730598b3e` |
| `reviewed_implementation_head` | `284d9012d95b7d87013a6b48c503fb80eefbc9ce` |
| 独立担当の継続 | 初回指摘と修正確認は同一担当 `6b13c46e-269c-83ee-92f4-67dd82a9409f` |
| 通常の修正確認 | 代替担当 `6b13cd44-fa10-83ee-a919-0543780f208f`。必須指摘0件。 |

## 必須指摘と修正確認

| 指摘 | 初回の問題 | 同じ独立担当が修正後に確認した内容 |
| --- | --- | --- |
| IFR-01（必須、解消） | AutoRef のトラッカー送信先が受信先として記述され、Crane の受信を Duck 由来と判定する証拠が不足していた。 | AutoRef の `10010/UDP` と Duck の `11010/UDP` の分離、AutoRef の審判情報受信と `10007/TCP` の登録・試合事象報告・応答、および D3 の図表を確認した。Duck が付けた UUID と送信元名、フレーム番号、電文の SHA-256 を中継後も追跡し、Crane が採用した電文と新しい `/world_model` を対応付ける。欠測や別の送信元の出力は受入に数えない。 |
| IFR-02（必須、解消） | `POST_GAME` 到達だけでは通常尺の両半が満了したと判定できなかった。 | 前後半それぞれの300秒満了、休憩0秒、正規の段階遷移、新たな `POST_GAME` を同じ試行の Game Controller と審判情報で照合する。自動 `END_GAME` を直前の後半満了時計と審判状態に結び付け、手動停止・段階飛ばし・得点差での早期終了を通常尺の合格から除外する。 |

[設計書](../Testing/issue-206-windows-host-standard-match-design.md) · [構成図](../Testing/issue-206-windows-host-standard-match.dio.svg) · [初回から修正確認までの差分](https://github.com/ibis-ssl/Duck/compare/e62e2d18c1ebedde205b5a3500acf94730598b3e...284d9012d95b7d87013a6b48c503fb80eefbc9ce)

## 検証の範囲

- 通常の修正確認では文書 lint と相対参照17件を確認した。図は静的 SVG と Draw.io の編集モデルの表示を確認した。通常確認で目視した画像の実測は 1696 × 656 ピクセル。 [修正担当の確認記録](issue-206-pr219-design-fix-verification-20261205.md)
- 技術HEADと一致する自動 CI の `test` は成功。`ASPIRE-NET-002 Linux packet flow` と `ASPIRE full-stack Linux acceptance` はいずれもスキップ。 [CI 47497683870](https://github.com/ibis-ssl/Duck/actions/runs/47497683870)
- 製品実装、実通信、FA780 の試合受入は未実施。FA780 の連続受入は0/3。SSL 記録の全件再読込は今回の必須判定の対象外。

## 証跡の保存

予約識別子は `duck-206-pr219-independent-20261205`、所有者は `review-enforcer`。レビュー時の予約は `metadata_only` で、予約先は `reports/issue-206-pr219-independent-final-review-20261205.md`。

この記録は技術版 `284d9012d95b7d87013a6b48c503fb80eefbc9ce` を直接の親とする管理上の証跡である。保存コミットの差分は予約先1ファイルに限り、その SHA は保存後に記録の外で示す。技術判定は上記のレビュー対象にひも付く。以降にコミットを追加した場合は、通常の修正確認と同じ独立担当による差分確認が必要になる。
