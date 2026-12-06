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
