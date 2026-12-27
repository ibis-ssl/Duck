# Duck #172 / Draft PR #196 独立最終レビュー報告

## 対象・最終判定

- 対象: [課題 #172](https://github.com/ibis-ssl/Duck/issues/172)、[Draft PR #196](https://github.com/ibis-ssl/Duck/pull/196)、`design/issue172-live-tracker-settings-visual-review`。基点: `main` の `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 初回独立レビュー対象: `337088db6c948e4407423622377031b704dc766f`。不合格、必須指摘4件（高2件、中2件）。
- 同一独立担当の限定再確認対象、最終の `reviewed_implementation_head`: `8e0be7181313ff489715156af010f26030dcfc19`。
- 通常再レビューの技術版: `537476e2a8586bd41e293b0f004cdacf73b34101`。最終レビュー対象との差分は[通常レビュー報告](issue-172-pr196-normal-review-20261129001247.md)1件のみ。同報告は残存必須指摘0件と記録している。
- 独立担当は初回の製品設計・修正・通常レビューを担当していない同一の委任先チャット。初回に指定された設計範囲を独立評価し、修正後の確認は IFR196-01～04、通常レビューの NR196-03 と CI 差分だけに限定した。厳密な実行時モデル・推論設定は確認できていない。
- **最終判定: 合格（`pass_with_held`）、残存必須指摘0件。** IFR196-01～04 の4件を独立担当で閉鎖、NR196-03 の解消を再確認した。本人未承認の設計案2件は保留とし、採用判断・実装済みの認定・マージ承認ではない。

## 課題の範囲と評価基準

#172 は DebugHost 内の自前トラッカーの実行時設定調整の設計であり、#13 の製品実装・実動画面・実機動作は含まない。旧 PR #167・#184 は代替設計の履歴として保持し、重複取り込みしない。旧 #184 のレビュー結果を #196 の合格証拠へ流用していない。

本人の図・画面案に関する指摘に対応する全体位置図、未実装の画面案、シーケンス、条件分岐、本編と旧新比較の分離、承認前の設計制約の継承を対象とした。Duck と CodexSkill の AGENTS.md、review-worker、review-enforcer、work-context-manager、report-output-manager、report-writer、design-doc-maintainer、設計テンプレート、drawio-diagrams を参照した。

設計基準は CodexSkill [450cf987fb0954025299758a45eabd838643ee05](https://github.com/ssaattww/CodexSkill/commit/450cf987fb0954025299758a45eabd838643ee05)。実装対応のある具体的な呼び出しは正確な関数名・図直下の対応表・固定定義リンクから追跡する。本人の補足に従い、全体構成・責務・接続の俯瞰図は実在するクラス名・役割で足り、関数の列挙・関数対応表は要求しない。概念や未実装処理・外部システムに架空の名前を付けない。

## 対象差分と資料

初回独立レビュー対象は基点から2コミット、設計資料9ファイル。

| 対象 | 確認範囲 |
| --- | --- |
| Tracker/Design/Core/tracker-architecture-plan.md、Tracker/Design/DebugHost/debug-host-cli-ui-detail-design.md | 詳細設計への相対リンク、記録設計・設定切り替えの境界 |
| Tracker/Design/DebugHost/live-tracker-settings-detail-design.md | 最新の設計本文、条件、受け入れ条件、テスト計画 |
| Tracker/Design/DebugHost/live-tracker-settings-overview.dio.svg | 全体位置、既存接続、今回の変更範囲 |
| Tracker/Design/DebugHost/live-tracker-settings-sequence.dio.svg | 具体的な担当間の呼び出し |
| Tracker/Design/DebugHost/live-tracker-settings-flow.dio.svg | 詳細手順と具体的な操作例 |
| Tracker/Design/DebugHost/live-tracker-settings-pending.dio.svg、live-tracker-settings-api.dio.svg | 待ち要求と API の条件分岐、承認前の案 |
| Tracker/Design/DebugHost/live-tracker-settings-screen-mock.png | 未実装の画面案 |

初回対象から限定再確認対象への差分は3コミット。詳細設計書、全体図、シーケンス図と通常報告1件だけを変更している。他の図、画面案、製品コード、設定、CI は不変。

固定最新版の [詳細設計](https://github.com/ibis-ssl/Duck/blob/8e0be7181313ff489715156af010f26030dcfc19/Tracker/Design/DebugHost/live-tracker-settings-detail-design.md)、[全体図](https://github.com/ibis-ssl/Duck/blob/8e0be7181313ff489715156af010f26030dcfc19/Tracker/Design/DebugHost/live-tracker-settings-overview.dio.svg)、[シーケンス](https://github.com/ibis-ssl/Duck/blob/8e0be7181313ff489715156af010f26030dcfc19/Tracker/Design/DebugHost/live-tracker-settings-sequence.dio.svg)、[詳細分岐](https://github.com/ibis-ssl/Duck/blob/8e0be7181313ff489715156af010f26030dcfc19/Tracker/Design/DebugHost/live-tracker-settings-flow.dio.svg)、[競合判定](https://github.com/ibis-ssl/Duck/blob/8e0be7181313ff489715156af010f26030dcfc19/Tracker/Design/DebugHost/live-tracker-settings-pending.dio.svg)、[API 調停案](https://github.com/ibis-ssl/Duck/blob/8e0be7181313ff489715156af010f26030dcfc19/Tracker/Design/DebugHost/live-tracker-settings-api.dio.svg)、[画面案](https://github.com/ibis-ssl/Duck/blob/8e0be7181313ff489715156af010f26030dcfc19/Tracker/Design/DebugHost/live-tracker-settings-screen-mock.png) を確認した。

## 初回指摘と限定閉鎖の証拠

初回の4件は独立担当の指摘、NR196-03 は通常担当の指摘である。重大度は変更していない。通常修正確認報告を独立判定の代替とは扱わない。

| 指摘・重大度 | 初回の根拠・影響・要求 | 限定再確認の根拠・判定 |
| --- | --- | --- |
| IFR196-01・高 | 初回全体図は VisionPacketStore を経由して TrackerCoordinator へ入力するように描いていた。実際は受信側が保持と追跡へ別々にデータを渡す。現行接続を正確に示す必要があった。 | 最新全体図と本文 L13 に VisionReceiverService から保持と追跡制御への独立した経路を確認。[VisionReceiverService.cs L117–131](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L117-L131)、[L154–165](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L154-L165) と一致。保持から読み戻さないことを本文にも明記。解消。 |
| IFR196-02・高 | 初回シーケンス図は担当間の具体的な呼び出しを描いたが、正確な関数名・直下の対応表がなかった。新基準の実装追跡性を満たさなかった。 | 最新シーケンス図と本文 L33–47 の直下表を照合。既存の画面・API 入口、要求受付、値解決、追跡制御要求、更新、結果と、それに対応する固定ソースを確認。新設計の編集・世代管理・排他・結果返却を別枠にして未実装と明記。解消。 |
| IFR196-03・中 | 初回 API 条件図の「既存の設定解決へ／成功時202」は実装対応が追跡できず、現行処理と未実装の拒否条件の境界を明示する必要があった。 | 既存の具体的呼び出しを現行正常受付シーケンスとその直下表へ切り出し、API の「成功時202」は適用完了を保証しないと記載。API 条件図は未承認の条件と現行処理への引継ぎを示す図のままであり、関数説明を重複させない。記録中の409は旧設計上の変更、記録外競合による409は本人未承認の案2であり、現行実装と混同しない。解消。 |
| IFR196-04・中 | 初回 PR 本文の設計本文・全体構成図は旧固定 SHA 6d458a3438328c9f2ec180e21f0b552ff6fa7b4b を指し、全体図は720×1495の旧版だった。現行資料へ案内するリンクを修正する必要があった。 | PR 本文の固定リンクは通常再レビュー技術版 537476e2a8586bd41e293b0f004cdacf73b34101。設計本文・5図・画面案の7ファイルの blob SHA が最新レビュー対象とそれぞれ一致。最新 HEAD との内容差なし。解消。PDF 実体は特定できず比較未確認として保留。 |
| NR196-03・中 | 通常担当の直前版 e9e467ec6c768282f25457fa12b57164fffe5904 の関数対応表 L41 は「処理中の要求は待ちに保持する」とあり、処理中の要求を待ちへ移すように読めた。処理中は維持し新規要求だけを最新待ち1件に置く必要があった。 | 最新本文 L41 は処理中を維持し新規要求を最新待ち1件に保持すると修正済み。[TrackerCoordinator.cs L84–96](https://github.com/ibis-ssl/Duck/blob/537476e2a8586bd41e293b0f004cdacf73b34101/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L84-L96) は pendingRequest を代入し、処理中なら戻る。[TrackerCoordinator.ProfileSwitch.cs L35–50](https://github.com/ibis-ssl/Duck/blob/537476e2a8586bd41e293b0f004cdacf73b34101/Tracker/Tracker.Core/Runtime/TrackerCoordinator.ProfileSwitch.cs#L35-L50) は inFlightRequest がある限り昇格しない。通常指摘の解消を再確認。 |

レビューの対象は設計であり、新機能の実装・実行済み結合試験は存在しない。上表を指摘ごとの完全性確認として、現行の実装経路、修正した説明・図・条件、現行ソースおよび関連検証を結び付けた。新規製品機能の動作検証を実施済みとは扱わない。

### 既存呼び出しの対応確認

シーケンス図と直下表から以下の現行の呼び出し・定義箇所を追える。

- [RequestProfileSwitchAsync](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L532-L536)。既存画面の設定切替入口。
- [Program.cs の MapPost と Results.Accepted の利用箇所](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Program.cs#L151-L157)。実在する外部フレームワークの関数であり、リポジトリ内の利用箇所を参照する。
- [TrackerProfileRequestService.RequestProfileSwitch](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L16-L25)、[TrackerConfigurationResolver.Resolve](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Tracking/TrackerConfigurationResolver.cs#L29-L42)、[TrackerCoordinator.RequestProfileSwitch](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L65-L98)、[TrackerEngine.Update](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40-L63)。
- [CaptureLiveDisplaySnapshot](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L710-L715)。受付後の画面状態取得。

現行の要求が処理中なら待ちとして戻る場合があり、API の202は適用完了を保証しない。未実装の画面編集、世代照合、記録との排他、実効値・世代・結果返却、API 409を現行関数として認定していない。

## 仕様継承と画面案

- 初回対象と旧 #184 の設計を比較し、実装詳細以下の本文が完全一致した。限定再確認でも初回対象から実装詳細以下の本文は完全一致。旧新比較を本編へ混ぜていない。
- 詳細図は旧 #184 の全体図部分10要素を除去し、残り45要素と接続を保持した。見出しの番号除去以外の残存ラベル変更はない。競合判定図・API 判定図の blob SHA は旧 #184 と一致する。
- 画面案は未実装と明記され、Tracked 画面の既存設定欄の下に設計値0.462756秒、現在の適用値1.4秒、編集中の値0.8秒と操作を表示する。対象8項目の表示例であり、製品実装や実動画面ではない。画面案への本人の同意はその他の仕様判断・PR 承認とみなさない。
- 案1（待ち要求の置換前検証と適用直前の再検証）、案2（記録外の画面・既存 API 間の競合拒否、HTTP 409）は本人未承認の提案のまま。案1の受付時不適合では Y・W を保持し、妥当な Z への置換後の再検証失敗では W を自動復元しない。案2では先行する別経路の要求を保持し、拒否された要求を自動適用しない。仕様の採用判断を代行していない。
- 旧 #184 の公開 HEAD `283af055807eb175ed5f02fc2258c7ee57a84d10` と予約・証跡は変更しない。旧 #184 の技術合格を本 PR の判定に流用していない。

## 実描画・文書検査

Linux の一時領域に固定 SHA のファイルを取得し、Inkscape により原寸と幅360pxの PNG を生成して目視した。検証能力は該当文書・図について `local_execution_available`。作業木や GitHub への書き込みはレビュー中に行っていない。

| 図 | 初回原寸 | 初回幅360px | 限定再確認 |
| --- | ---: | ---: | --- |
| 全体構成 | 760×2075 | 360×983 | 原寸・360×983を再描画 |
| シーケンス | 760×690 | 360×327 | 新版760×1020、360×483を再描画 |
| 詳細条件分岐 | 760×2170 | 360×1028 | 差分なし |
| 待ち要求競合 | 760×1300 | 360×616 | 差分なし |
| API 調停案 | 760×1080 | 360×512 | 差分なし |
| 画面案 | 720×1500 | 360×750 | 差分なし |

初回の5 SVG で埋め込み Draw.io モデル計157セルと表示の対応・文字列を確認。全図と画面案の狭幅表示は文字切れや重なりを認めなかった。限定再確認では全体図・シーケンス図の計68セル、接続30件と表示上の文字列を照合し、一致を確認した。全体構成の区別はグレー・青枠・破線・ラベルで示される。Draw.io CLI は利用できず、エディターでのモデル再描画・編集・保存の往復確認は未実施。埋め込みモデル解析を編集往復の成功とはみなさない。

初回は変更対象3 Markdown について `npm run lint:md:text -- --files ...`、`npm run lint:md:spell -- --files ...`、`npm run lint:md:whitelist -- --files ...` を実施しすべて成功。限定再確認は変更された詳細設計書に同じ3検査を実行し、すべて成功した。全体の cspell は通常報告が基点と初回対象の既存9文書542件を記録している。独立再確認では全体検査を新たに実行していない。既存違反を新規差分の違反とみなさない。reports/ は通常文書検査の対象外。

初回の旧リンク問題は解消。前回はリポジトリ、一時領域、Library で対応する比較 PDF を特定できず、今回も PDF の一致は確認済みと扱わない。

## 自動 CI・技術対象との区別

| 固定 SHA | pull_request 自動実行 | 結論 |
| --- | --- | --- |
| 337088db6c948e4407423622377031b704dc766f | [46197195792](https://github.com/ibis-ssl/Duck/actions/runs/46197195792) | success（初回独立対象） |
| 537476e2a8586bd41e293b0f004cdacf73b34101 | [46205070669](https://github.com/ibis-ssl/Duck/actions/runs/46205070669) | success（通常再レビュー技術版） |
| 8e0be7181313ff489715156af010f26030dcfc19 | [46205381786](https://github.com/ibis-ssl/Duck/actions/runs/46205381786) | success（限定独立再確認対象、2026-11-29 00:17:35 UTC 完了） |

最終レビュー対象の実行は test が成功し、ASPIRE-NET-002 Linux packet flow、ASPIRE full-stack Linux acceptance は実行条件によりスキップされた。通常報告作成時点では技術版 CI が実行中だったが、後から対応する HEAD の成功を確認した。報告追記後の最終対象の CI と区別する。以前の版の CI を転用しない。CI 成功は未実装の画面調整や実機の検証ではない。

## 判定範囲・保留

| 確認軸 | 結果 |
| --- | --- |
| 全体位置・実装接続 | 初回指摘あり、閉鎖済み |
| 詳細図の実関数対応・固定定義参照 | 初回指摘あり、閉鎖済み |
| API 現行契約と未実装案の区別 | 初回指摘あり、閉鎖済み。本人判断は保留 |
| 固定リンク・資料の版一致 | 初回指摘あり、リンクの相違は閉鎖済み。PDF は未確認 |
| 待ち・処理中の説明と現行実装 | 通常 NR196-03 を閉鎖確認 |
| 画面案、旧設計の継承、作用範囲 | 確認済み |
| 対象 HEAD の CI | 確認済み、指摘なし |
| Draw.io エディター編集往復 | 保留（CLI 未導入） |
| 製品実装・実動画面・実機 | 対象外、後続 #13 |
| 案1・案2の採用判断 | 本人判断待ち |

本人未承認事項を確定仕様とせず、旧 #184 も不変。独立レビューの必須指摘は0件で、保留は技術レビュー合格を妨げないが、本人の採用判断やマージ許可を意味しない。

## 予約・証跡保存と完了識別

- 保存方式: `report_attestation_commit`、review-enforcer の attestation-persistence 段階。
- 予約所有者: `review-enforcer`。
- 予約 ID: `duck-172-pr196-20261129002058`。予約時刻: `2026-11-29T00:20:58.449Z`。今回の限定独立再確認に際して新規に一度だけ確定し、レビュー対象 SHA の GitHub ツリーに存在しないこと（404）を確認した。旧 #184 の予約や報告は再利用していない。
- 予約パス: `reports/issue-172-pr196-independent-final-review-20261129002058.md`。再確認までは `metadata_only`、報告書は未作成。合格後の指示により本報告を初めて保存する。
- `technical_head` と `administrative_parent`: `8e0be7181313ff489715156af010f26030dcfc19`。技術判定はこの reviewed_implementation_head に対するもの。
- 報告の生成時点は `commit_pending`、`push_pending`。対象 HEAD の自動 CI は成功を確認済み。証跡追加後の自動 CI は別の HEAD として確認する。
- 本報告の新規追加1件のみを管理上の証跡コミット（administrative attestation）とする。第一親はレビュー対象 SHA、その他の製品、設計、図、設定、CI、追跡文書、既存報告、旧 PR は変更しない。証跡コミット自体を技術レビューしたものとは扱わない。
- `report_attestation_head` と証跡追加後の自動 CI はコミット外の返却情報へ記録し、本報告本文へ将来の自身の SHA を入れない。
- これ以降の Git コミットは完了識別を無効にする。通常修正確認を経て同一独立担当が指摘・CI 差分に限定して確認するまで、技術判定を後続 HEAD に移さない。
- 対象は #172 の設計に限る。再予約、旧 #184 の変更、マージ、手動 CI は行わない。
