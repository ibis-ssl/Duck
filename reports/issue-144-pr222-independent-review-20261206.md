# Duck PR #222 の独立最終レビュー

2026年12月6日（JST）。独立レビューの判定は**合格**です。前回の必須指摘2件を同じ独立レビュー担当が再確認し、両方の解消を確認しました。今回の判定は、Issue #144 のルート README を対象とする部分対応に適用します。 [Draft PR #222](https://github.com/ibis-ssl/Duck/pull/222) · [Issue #144](https://github.com/ibis-ssl/Duck/issues/144)

- `reviewed_implementation_head` は `7125ef5d6b8bfe1638592d58260077deb9eed739` です。
- 初回の独立レビュー対象は `468317b56c232c6f08a4137d3cc53945632b92e5`、修正版は `e6ff5e703e76ed7c225bb5de0b1396fab260c461` です。
- 証跡の予約パスは `reports/issue-144-pr222-independent-review-20261206.md`、予約の管理は `review-enforcer` です。

この報告の追加は独立レビュー結果を記録する事務的な証跡であり、製品・文書変更ではありません。技術判定は上記の `reviewed_implementation_head` に適用します。証跡コミットは予約済みの本ファイルの追加1件に限り、その SHA は報告の外で記録します。以後にコミットが追加された場合は、通常の修正確認と同じ独立レビュー担当による差分・CI の確認を経て、判定を確定します。

## レビュー範囲

初回は `624b815d2c411f2a9a4d93f72b6dbb192881bc00` からルート README の全差分を実装、設定、各利用手順と照合しました。再レビューでは、前回の必須2件と、それを直したルート README の差分に範囲を絞りました。`468317b` から `e6ff5e7` への技術差分はルート README 1件です。`e6ff5e7` から `7125ef5` への追加は通常レビュー報告の追記だけで、ルート README の内容は両版で一致しています。 [ルート README の全差分](https://github.com/ibis-ssl/Duck/compare/624b815d2c411f2a9a4d93f72b6dbb192881bc00...7125ef5d6b8bfe1638592d58260077deb9eed739) · [修正差分](https://github.com/ibis-ssl/Duck/compare/468317b56c232c6f08a4137d3cc53945632b92e5...e6ff5e703e76ed7c225bb5de0b1396fab260c461) · [通常レビュー追記](https://github.com/ibis-ssl/Duck/commit/7125ef5d6b8bfe1638592d58260077deb9eed739)

## 必須指摘の確認

1. **中｜DebugHost の最短例と追跡・送信の条件。解消。** 初回のコマンドは既定の `Tracker:Enabled=false` のままで、検出情報を受信しても追跡結果を更新できませんでした。修正版の `http` 起動設定は `http://localhost:5289` を使い、コマンドの `Tracker:Enabled=true` で追跡を有効にし、`Tracker:PublishUdp=false` で UDP 出力を止めます。既定の `sim` では SSL-Vision 互換の検出情報を `224.5.23.2:10020` で受信します。追跡と UDP 出力を有効にした場合の宛先は `224.5.23.2:11010` です。起動設定、設定値、受信処理、送信処理を突き合わせました。 [README の起動例](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/README.md#trackerdebughost) · [HTTP 起動設定](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/Tracker/Tracker.DebugHost/Properties/launchSettings.json#L3-L11) · [同梱設定](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/Tracker/Tracker.DebugHost/appsettings.json) · [受信処理](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L117-L131) · [送信処理](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L67-L81)
2. **中｜Linux CI のリンク先。解消。** 初回のリンクは GitHub の Markdown プレビューを開くため、133行目に移動できませんでした。公開固定版のルート README でリンクを実際に開き、`Testing/README.md?plain=1#L133` の原文表示が133行目に移動し、`mode=match` と `require_full_match=true` の指定を表示することを確認しました。 [リンク元](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/README.md#aspire-の全体受入試験) · [到達先の133行目](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/Testing/README.md?plain=1#L133)

## 画像と文書の確認

公開固定版のルート README 全文を4枚、DebugHost コマンドの横スクロール後と Linux CI リンクの到達先を各1枚に画像化し、計6枚を目視しました。表と起動例を確認し、長いコマンドは補足画像で `--Tracker:PublishUdp=false` まで読み取りました。リンク先の画像には133行目と両方の CI 入力が表示されました。固定版の README に対する `textlint` と、対象差分の空白検査でも指摘はありませんでした。 [表示を確認した README](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/README.md) · [表示を確認したリンク先](https://github.com/ibis-ssl/Duck/blob/7125ef5d6b8bfe1638592d58260077deb9eed739/Testing/README.md?plain=1#L133)

## 自動 CI と未確認範囲

公開 HEAD に対応する自動 CI `47601376018` は成功しました。GitHub が作成した PR 検証用のマージコミットで通常テストを実行し、1,756件成功、4件スキップ、0件失敗でした。Linux パケット通信と Aspire 全体受入のジョブは省略されました。技術版 `e6ff5e7` に対応する自動 CI `47600821848` でも通常ジョブの成功を確認しました。 [公開 HEAD の自動 CI](https://github.com/ibis-ssl/Duck/actions/runs/47601376018) · [公開 HEAD の通常テスト](https://github.com/ibis-ssl/Duck/actions/runs/47601376018/job/145930132696) · [技術版の自動 CI](https://github.com/ibis-ssl/Duck/actions/runs/47600821848)

DebugHost の実機起動、SSL-Vision の実受信、UDP の実送信、Windows／Docker Desktop の起動、Linux の全体受入と試合完走は未確認です。独立再レビューは文書、設定、実装、公開 GitHub の表示と既存の自動 CI を根拠としました。
