# Issue #188 通常レビュー結果

## 対象と判定

- 対象リポジトリ：ibis-ssl/Duck
- [Issue #188](https://github.com/ibis-ssl/Duck/issues/188)／[Draft PR #194](https://github.com/ibis-ssl/Duck/pull/194)、親課題 #185
- ブランチ：`docs/issue-188-runtimehost`、比較元：`main`（`6cfdd691dd2cd3bbd0a042caf4da173e473313a0`）
- 初回レビュー対象：`041bb52614690f52432dccfc8b2a7e425f776120`
- 通常レビュー再確認対象（技術 HEAD）：`c52eba82051a53c613a777b777e989ededc93a24`
- 通常レビュー担当の判定：**pass_with_held**。必須指摘 R-188-01～04 はすべて解消、残存必須指摘 0 件。
- 記録日：2026-11-28 UTC。通常レビュー担当の結果を依頼元から受領して保存する記録であり、本保存担当による独立最終レビューではない。

## 範囲・確認根拠

#188 の完了条件は RuntimeHost の設計書の整備、編集可能な図による位置・処理・条件・結果の説明、リンク・文書検査の記録。文書のみを対象とする。#128 の試合準備、#170 の設定合成、UI／MCAP の契約、#67 の文章改善の取り扱いは変更しない。

確認対象は、[RuntimeHost 設計書](https://github.com/ibis-ssl/Duck/blob/c52eba82051a53c613a777b777e989ededc93a24/Tracker/Design/RuntimeHost/runtime-host-plan.md)、[全体図](https://github.com/ibis-ssl/Duck/blob/c52eba82051a53c613a777b777e989ededc93a24/Tracker/Design/RuntimeHost/runtime-host-overview.dio.svg)、[単体図](https://github.com/ibis-ssl/Duck/blob/c52eba82051a53c613a777b777e989ededc93a24/Tracker/Design/RuntimeHost/runtime-host-standalone.dio.svg)、[開発図](https://github.com/ibis-ssl/Duck/blob/c52eba82051a53c613a777b777e989ededc93a24/Tracker/Design/RuntimeHost/runtime-host-development.dio.svg)、[実装・検証記録](https://github.com/ibis-ssl/Duck/blob/c52eba82051a53c613a777b777e989ededc93a24/reports/issue-188-runtime-host-design-verification-20261128.md)。通常レビューの根拠は依頼元から受領した再確認結果およびこの検証記録。実装修正差分は `041bb526..c52eba820` の4ファイル（設計書、全体図、単体図、検証記録）であり、保存時に差分を確認した。

## 指摘と解消判定

| ID | 元の重要度 | 初回指摘の要旨と対象 | 再確認の根拠・解消内容 | 判定 |
| --- | --- | --- | --- | --- |
| R-188-01 | 必須 | 単体図と設計書：受信と周期処理の独立性、確定・送信の分岐、周期設定、具体例を明確にする | 受信処理と周期処理を別々に配置し、最新値バッファだけを接点とした。復号失敗後は受信継続、未処理なしでは次周期、確定0件では新規の追跡結果更新・送信なし、送信無効なら非送信。16 ms を設定可能な既定値とし、A/B/C は同一周期間の受信と明記した。埋め込みモデルおよび静的描画の接続・ラベルを照合 | 解消 |
| R-188-02 | 必須 | 設計書のテスト計画：再周期での重複防止、非送信、構成別の観測先・期待結果、直接の既存テスト参照が不足 | T-02 に新規受信なしの再周期、T-03 に確定0件・送信無効、T-04 に Windows／Docker の観測先・期待値、T-05 に直接の既存テスト参照を追加。未実施の追加計画と既存テストを区別した | 解消 |
| R-188-03 | 必須 | 開発構成：base と match の RuntimeHost の役割を区別する | 役割表を追加。match の `Tracker__PublishUdp=false`、`Tracker__Receive__Enabled=true`、受信先 `224.5.23.2:11010` を明示。試合準備は既存資料への参照のみ | 解消 |
| R-188-04 | 必須 | #67 と本設計書の重複範囲・分担 | 検証記録に BOM、目的段落、未処理最新パケット、用語脚注の重複を列挙し、#194 は #188 の設計整備を担当すると記録。#67 自体を変更しない | 解消 |

元の重要度は依頼元から受領した「必須」をそのまま保持し、再分類しない。任意改善の全体図 AppHost 矢印「起動・設定」も反映された。レビュー担当の個別の実行ログや氏名は提供されていないため、追加の証跡や独立した判定は補わない。

## 検証結果

以下は通常レビューの判定根拠として受領した結果であり、保存担当が今回新たに実行した製品テストではない。

| 検査 | 結果 |
| --- | --- |
| Inkscape で3図を独立した SVG として原寸・360 px 幅で描画 | 成功、原寸と縮小画像を確認 |
| 埋め込み Draw.io モデルと静的表示 | ラベル・接続・分岐の一致を確認。全体 6 頂点・5 矢印、単体 21 頂点・23 矢印、開発 7 頂点・6 矢印 |
| GitHub 対象コミットの HTML・raw | 画像3枚、表9個。SVG 3枚の raw とローカルのバイト列が一致 |
| 相対リンク | 20件成功（重複を含む） |
| 対象設計書の textlint、cspell、許可一覧 | 3種成功、cspell 指摘0。検証記録等 reports/ は既存の文書検査対象外 |
| 差分検査 | 成功 |

## 自動 CI：判定時と保存時の区別

通常レビュー判定時の [自動 CI 46178357963](https://github.com/ibis-ssl/Duck/actions/runs/46178357963) は進行中であった。この時点の判定を遡って CI 成功に書き換えない。

保存担当が 2026-11-28 18:59 UTC に `gh run view 46178357963 --json status,conclusion,headSha,event,url,jobs` で取得した現状は、技術 HEAD `c52eba82051a53c613a777b777e989ededc93a24` に一致する pull_request run が完了・成功。test ジョブ（141082088316）は 18:58:08 UTC に成功し、.NET テスト、native code のビルド・テスト、Linux 発行成果物検査、既存の Docker なし試験を含む。ASPIRE-NET-002 Linux packet flow と ASPIRE full-stack Linux acceptance はスキップ。手動 CI は実行していない。

この CI は技術 HEAD のもの。報告保存用の後続コミットは作成前なので、その HEAD の CI は未取得であり成功と扱わない。

## 保留と限界

- Draw.io 本体によるモデルの再描画と編集往復は CLI 未導入のため未確認。XML と静的描画の確認で代替できない。
- この再レビュー対象 HEAD での実ブラウザー表示は未実施。以前の HEAD でのブラウザー確認とは区別する。
- 実機、追加の確認計画に記した製品テストの実行・追加は未実施。自動 CI の既存テスト成功と混同しない。
- #67 の取り込み順・今後の統合判断は対象外。
- 判定は pass_with_held のまま保持する。保留を成功扱いせず、独立最終レビューは別工程とする。

## 保存・変更の境界

通常レビュー報告（repository_file）、保存先 `reports/issue-188-normal-review-20261128.md`。保存時は技術 HEAD が c52eba820 で作業木がクリーンであることを確認済み。追加するのは本報告のみ。保存コミットの SHA は生成後に外部の引継ぎへ返す。設計書・図・製品・設定・#67・追跡文書は変更しない。PR は Draft のままとし、`Closes #188` だけを維持する。独立報告予約、マージ、手動 CI は対象外。
