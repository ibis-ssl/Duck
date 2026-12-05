# 管理上の証跡

このファイルは、予約済み `duck-179-pr212-independent-20261205` に対する独立最終レビューの管理上の証跡です。技術判定は reviewed implementation HEAD `9a8fdf2dc28568cab28608d1477234205956feab` に紐づきます。このレポートは予約済みパスだけを追加する一度限りの report-attestation commit として保存します。attestation commit の SHA は作成後にブランチ外で記録します。

---

# Duck #179 / PR #212 独立最終レビュー

**判定 `pass`。IFR-01・IFR-04 は解消し、必須残件は0件です。** FA780 の実機受入は **0/3** です。

## 対象と独立性

- `reviewed_implementation_head` は公開 HEAD `9a8fdf2dc28568cab28608d1477234205956feab`、PR base は `af7e78b39197bf30495327f46b28668e2cc11fda` です。判定の直前に公開 PR の参照と一致することを確認しました。[Draft PR #212](https://github.com/ibis-ssl/Duck/pull/212) · [固定差分](https://github.com/ibis-ssl/Duck/compare/af7e78b39197bf30495327f46b28668e2cc11fda...9a8fdf2dc28568cab28608d1477234205956feab)
- 前回と同じ独立担当が、IFR-01・04 の修正と直接依存を限定再確認しました。実装と通常レビューには関与していません。前回解消済みの IFR-02・03 は限定再確認の対象外です。
- 公開技術親 `3c5f6ae0a84f375b35fc7a0cebd64abd1f8106b1` に対する技術修正は `880481cbbd617374254c01815f7f3f872881b0f9` の5ファイルです。その後は `85745beb3259da69fb396f9937d73ad876ef283e` の通常検証記録1ファイルと、最終 HEAD の設計書1行です。[技術修正](https://github.com/ibis-ssl/Duck/commit/880481cbbd617374254c01815f7f3f872881b0f9) · [通常検証記録](https://github.com/ibis-ssl/Duck/commit/85745beb3259da69fb396f9937d73ad876ef283e) · [設計書の最終差分](https://github.com/ibis-ssl/Duck/commit/9a8fdf2dc28568cab28608d1477234205956feab)

## 指摘の再確認

- **IFR-01 — 解消。** 承認表示、取得対象の照合、承認後の参照照合、Docker の pull 引数は共通の `SelectReference` を使います。固定 HEAD のランチャーを隔離領域でコンパイルし、Docker コマンドを模擬して、1回の `OK` で承認画面に出た完全な参照と pull 引数が **15/15** 一致することを確認しました。内訳は標準試合の Linux/amd64 個別サービス7件と固定上位のビルド用3件、Windows 診断の固定上位5件です。最終の設計書にも同じ区分が記載されています。[承認表示](https://github.com/ibis-ssl/Duck/blob/9a8fdf2dc28568cab28608d1477234205956feab/scripts/start-duck-simulation.cs#L469-L488) · [参照選択](https://github.com/ibis-ssl/Duck/blob/9a8fdf2dc28568cab28608d1477234205956feab/scripts/start-duck-simulation.cs#L2561-L2566) · [設計書](https://github.com/ibis-ssl/Duck/blob/9a8fdf2dc28568cab28608d1477234205956feab/Testing/duck-development-udp-design.md#L245-L251)
- **IFR-04 — 解消。** 配布定義検査は Simulator と Game Controller の digest が `options.MatchMode` の成立時に適用されることを確認します。通常 `base` と Windows 診断で使う `CraneTag` の固定値および設定式の照合も復元されています。固定 HEAD の実ソースを使い、Simulator の分岐反転、Game Controller の分岐反転、`CraneTag` の `latest` への変更をメモリ上で別々に適用し、**3/3** が該当する診断で拒否されることを確認しました。正常例を含む配布検査は **48/48** 成功しました。[設定式の照合](https://github.com/ibis-ssl/Duck/blob/9a8fdf2dc28568cab28608d1477234205956feab/scripts/tests/verify-linux-distribution-definitions.py#L245-L276) · [登録条件の照合](https://github.com/ibis-ssl/Duck/blob/9a8fdf2dc28568cab28608d1477234205956feab/scripts/tests/verify-linux-distribution-definitions.py#L320-L334)

## 検証証拠と残る確認

- 独立担当が実行した `git diff --check` は成功しました。通常検証の記録は配布 **48/48**、Python 全体 **101/101**、.NET 固定入力 **71/71** です。最終文書の textlint は合格し、綴り・許可語の既存指摘は変更前後で一致したとの受領証拠です。[通常検証記録](https://github.com/ibis-ssl/Duck/blob/9a8fdf2dc28568cab28608d1477234205956feab/reports/issue-179-pr212-ifr01-ifr04-normal-verification-20261205.md)
- **最終 HEAD の自動 PR CI `47508809034` は成功**しました。`test` ジョブは成功し、Linux パケットフローとフルスタック受入は skip でした。直前の `85745beb` の自動 PR CI `47507776762` も成功しています。[最終 HEAD の CI](https://github.com/ibis-ssl/Duck/actions/runs/47508809034) · [直前 HEAD の CI](https://github.com/ibis-ssl/Duck/actions/runs/47507776762)
- **助言** — 設計書の段落末に残る「標準5件」は「Windows 診断用5件」とすると、同じ段落で説明する標準試合10件との区別が明確になります。取得ルールと参照一覧は本文で明記されており、必須残件には含めません。[設計書](https://github.com/ibis-ssl/Duck/blob/9a8fdf2dc28568cab28608d1477234205956feab/Testing/duck-development-udp-design.md#L249)
- **実機受入** — FA780 は **0/3** です。実機での固定イメージ取得・再利用・試合開始は未確認です。

## 報告予約と attestation

既存予約 `duck-179-pr212-independent-20261205` の owner は `review-enforcer`、状態は `metadata_only` です。予約先 `reports/issue-179-pr212-independent-final-review-20261205.md` は固定 HEAD のツリーに存在しません。この本文を引き継ぎます。`report_attestation_allowed = true`、`report_attestation_head = null` です。

attestation の受理条件は、上記の reviewed HEAD を直接の親とする単一コミットが予約済み報告パスだけを追加し、本文に reviewed HEAD と管理上の attestation であることを明記し、後続コミットが存在しないことです。技術判定は `9a8fdf2dc28568cab28608d1477234205956feab` に紐づきます。
