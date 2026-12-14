# Duck #144 / PR #222 の通常レビュー引き継ぎ

通常レビューの判定は合格です。指摘5件はすべて解消しました。確認した実装は `f43c3ecf259d62944f62f74e151dd8ae65a4280b` です。

比較元 `624b815d2c411f2a9a4d93f72b6dbb192881bc00` からの変更は、目的別の案内と各手順をまとめた最上位の `README.md` 1件です。課題 #144 の部分対応です。旧独立レビュー報告の判定は旧実装に適用されます。現在版の独立レビューは別担当へ引き継ぎます。 [固定差分](https://github.com/ibis-ssl/Duck/compare/624b815d2c411f2a9a4d93f72b6dbb192881bc00...f43c3ecf259d62944f62f74e151dd8ae65a4280b) · [課題 #144](https://github.com/ibis-ssl/Duck/issues/144) · [PR #222](https://github.com/ibis-ssl/Duck/pull/222)

## 指摘5件の確認

1. **中**。試合 MCAP は CaptureReplay で再生し、CaptureOn で保存した入力と追跡結果の画面比較には DebugHost を使います。 [README「Tracker.CaptureReplay」](https://github.com/ibis-ssl/Duck/blob/f43c3ecf259d62944f62f74e151dd8ae65a4280b/README.md#L56-L64)
2. **中**。共通の前提から通信定義のサブモジュール2件の準備に進めます。初回は `dotnet restore` を実行してからテスト用プロジェクトをビルドします。 [README「起動に必要なもの」](https://github.com/ibis-ssl/Duck/blob/f43c3ecf259d62944f62f74e151dd8ae65a4280b/README.md#L14-L19) · [README「ビルド」](https://github.com/ibis-ssl/Duck/blob/f43c3ecf259d62944f62f74e151dd8ae65a4280b/README.md#L92-L99)
3. **中**。通常テスト、`comparison`、Linux CI の `match` を区別しています。Linux CI の完走確認は `mode=match` と `require_full_match=true` を使い、リンク先は手順を示す133行目です。Windows の `--play-match` には別の案内があります。 [README「テスト」「Aspire の全体受入試験」](https://github.com/ibis-ssl/Duck/blob/f43c3ecf259d62944f62f74e151dd8ae65a4280b/README.md#L111-L137) · [Linux CI の手順](https://github.com/ibis-ssl/Duck/blob/f43c3ecf259d62944f62f74e151dd8ae65a4280b/Testing/README.md#L133)
4. **低**。既定起動の RuntimeHost は Windows 上で動き、`--persistent` では Docker 内で動きます。保持した資源を止めるには、起動時と同じ `--stack-id` を `--stop-persistent` に渡します。 [README「Docker 内で動かし、起動した資源を保持する」](https://github.com/ibis-ssl/Duck/blob/f43c3ecf259d62944f62f74e151dd8ae65a4280b/README.md#L76-L85)
5. **低**。`base` では Game Controller の操作は手動で、自動審判は検証範囲外です。Windows の試合進行の自動確認と、AutoRef を含む `match` 構成の案内を分けています。 [README「開発用シミュレーションの起動」](https://github.com/ibis-ssl/Duck/blob/f43c3ecf259d62944f62f74e151dd8ae65a4280b/README.md#L66-L88)

## 自動 CI と確認範囲

自動 CI `47588845016` は確認対象と同じ `head_sha` で実行され、`test` は成功しました。Linux の通信確認と Aspire 全体受入は実行条件に当てはまらず、省略されました。 [自動 CI](https://github.com/ibis-ssl/Duck/actions/runs/47588845016)

通常レビューでは固定版の文書と設定を照合しました。Windows と Docker Desktop の実機起動、実際の通信、MCAP の実再生、Linux の全体受入と試合の完走は未確認です。既存の `ibis` 指摘と辞書変更は今回の対象外です。

## 追加の通常レビュー（2026-12-06）

対象は `e6ff5e703e76ed7c225bb5de0b1396fab260c461` です。独立レビューで指摘された2件の解消を確認し、通常レビューは合格です。比較元 `468317b56c232c6f08a4137d3cc53945632b92e5` からの変更は `README.md` 1件です。 [固定差分](https://github.com/ibis-ssl/Duck/compare/468317b56c232c6f08a4137d3cc53945632b92e5...e6ff5e703e76ed7c225bb5de0b1396fab260c461)

1. DebugHost の起動例は既存の `http` 起動設定で `http://localhost:5289` を使います。追跡を有効にし、UDP 出力を止めます。SSL-Vision の入力先と、追跡と UDP 出力を有効にした場合の送信先は、同梱の設定と実装に一致します。 [README の起動例](https://github.com/ibis-ssl/Duck/blob/e6ff5e703e76ed7c225bb5de0b1396fab260c461/README.md#L37-L47)
2. Linux CI の試合完走手順へのリンクは、GitHub の原文表示で `Testing/README.md` の133行を指します。該当行に `mode=match` と `require_full_match=true` の手順があることを確認しました。 [Linux CI の手順](https://github.com/ibis-ssl/Duck/blob/e6ff5e703e76ed7c225bb5de0b1396fab260c461/Testing/README.md?plain=1#L133)

両版の README 全文で `textlint` は成功し、空白の差分検査でも指摘はありませんでした。`cspell` の `ibis`、標準の用語検査の `ibis-ssl`、従来方式の用語検査の `ibis` と `フル` は比較元からある指摘です。追加の検査指摘はありません。

今回は文書、設定、実装を照合しました。DebugHost の実機起動、SSL-Vision の受信、UDP の送信有無、Linux CI の全体受入と試合の完走は未確認です。
