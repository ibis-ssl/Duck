# Duck #172 / Draft PR #184 独立最終レビュー報告

## 対象・判定

- 対象: [課題 #172](https://github.com/ibis-ssl/Duck/issues/172)、[Draft PR #184](https://github.com/ibis-ssl/Duck/pull/184)、`design/issue172-live-tracker-settings-successor`（基点 `main`、`6cfdd691dd2cd3bbd0a042caf4da173e473313a0`）。
- 初回独立レビュー対象: `abd7fa3fc3219c3edfdf13ccac87529e5421c80d`。判定は不合格、必須指摘7件（高4件、中3件）。
- 閉鎖確認後の `reviewed_implementation_head`: `5e6aaccaaa78cba78d3c31fb7237370b785372e6`。技術的な判定はこの固定 HEAD に対するものである。
- 通常レビュー技術版: `6a00830e17ebd8066651e27a7de437a9ca446cab`。初回独立レビュー対象との差分は[通常レビュー報告](issue-172-pr184-normal-review-20261128155924.md)1件のみ。
- 通常再レビュー技術版: `5ad56949cdc5f17d2476b5b5366c7c9d14a5c607`。閉鎖確認対象との差分は[通常修正確認追補](issue-172-pr184-normal-review-supplement-20261128163121.md)1件のみ。通常再レビューは必須指摘0件と記録されている。
- 旧 PR #167 の凍結設計: `7cd900fb866138757d0769b67b4e53aa654362c0`。設計テンプレート: CodexSkill `e401662491695e51d0b8a2d8771c8426dd2b01f1`。
- 独立担当: 初回の実装・修正・通常レビューに参加していない同一の独立レビュー担当（同一の委任先チャット）。初回に網羅レビューを行い、その後は IFR184-01～07 と CI 差分に限定して確認した。実行時モデル・推論設定の厳密な値は確認していない。
- **最終技術判定: 合格（`pass_with_held`）、残存必須指摘0件。** 新規設計案2件の本人判断は保留であり、承認済み仕様とはみなさない。マージや実装開始を許可する判定ではない。

## 目的・対象範囲

#172 の完了対象は、DebugHost 内の自前トラッカーの画面調整について、一時上書き・一括適用・実変更時の初期化・記録中の制約を判断できる設計文書である。親課題 #13 の製品実装、具体的な数値上限の決定、実機確認は本レビューの対象外である。設定ファイルの書き戻し、通信設定の編集、RuntimeHost、外部トラッカー、課題 #27 の領域編集、変更履歴、直前値復元、記録中の変更再現、既存録画形式の移行も含めない。

Duck と CodexSkill の AGENTS.md、review-enforcer、review-worker、設計書テンプレート、design-doc-maintainer、design-executor、drawio-diagrams、markdown-word-checker、work-context-manager、report-output-manager、report-writer を確認した。図は Markdown から参照する編集可能な Draw.io SVG とし、全体の変更位置、詳細分岐、条件・具体値、受け入れ条件とテスト計画の対応を評価した。

## 対象差分と出典

初回固定 HEAD は基点から5コミット、7ファイル。全変更ファイルと関連実装を確認した。

| ファイル | 確認内容 |
| --- | --- |
| Tracker/Design/Core/tracker-architecture-plan.md | 全体設計から機能別設計への導線と同値要求の扱い |
| Tracker/Design/DebugHost/debug-host-cli-ui-detail-design.md | 既存の記録設計と追跡設定調整の境界 |
| Tracker/Design/DebugHost/live-tracker-settings-detail-design.md | 具体値、条件、設計契約、受け入れ条件、テスト計画 |
| Tracker/Design/DebugHost/live-tracker-settings-flow.dio.svg | 全体位置、判定分岐、操作例 |
| Tracker/Design/phases-status.md、Tracker/Design/tasks-status.md | #172 と PR #184 の対応、既存工程記録の保持 |
| reports/issue-172-pr184-normal-review-20261128155924.md | 通常レビューの判定・対象 HEAD・未確認事項 |

初回独立対象から閉鎖確認対象への差分は4コミット、上記詳細設計書と全体・詳細手順の図の修正、競合判定図と API 調停案の図の追加、通常修正確認追補1件である。製品コード、設定、ワークフローは変更されていない。閉鎖確認対象は [詳細設計](https://github.com/ibis-ssl/Duck/blob/5e6aaccaaa78cba78d3c31fb7237370b785372e6/Tracker/Design/DebugHost/live-tracker-settings-detail-design.md)、[全体・詳細・操作例](https://github.com/ibis-ssl/Duck/blob/5e6aaccaaa78cba78d3c31fb7237370b785372e6/Tracker/Design/DebugHost/live-tracker-settings-flow.dio.svg)、[競合判定図](https://github.com/ibis-ssl/Duck/blob/5e6aaccaaa78cba78d3c31fb7237370b785372e6/Tracker/Design/DebugHost/live-tracker-settings-pending.dio.svg)、[API 調停案](https://github.com/ibis-ssl/Duck/blob/5e6aaccaaa78cba78d3c31fb7237370b785372e6/Tracker/Design/DebugHost/live-tracker-settings-api.dio.svg) に固定した。

現行実装の出典は基点 SHA で確認した。

- [画面入口](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L532-L537) から [要求サービス](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L21-L25) を経て [調停処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L65-L98) へ接続する。新設計は実装済みではない。
- [設定ファイル](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L38-L170) の選択は sim、起動時上書き欄は空。default、sim、fast のロボット半減期は0.462756秒、配信ポートは10010、11010、10011。1.4秒、0.8秒、説明用ポート11010は操作例であり実測値ではない。
- [ボールの値解決](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L51-L79)、[ロボットの値解決](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L95-L124)、[未指定値](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L16-L20) と一致。下限0.001は各3項目の計6項目に適用し、出力しきい値の有効範囲は0以上1以下である。
- [再生専用設定](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/DebugHostReplayOnlyConfiguration.cs#L7-L14) は自前トラッカーを無効化する。
- [既存 API](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Program.cs#L151-L157) は設定名を受け、既存の設定解決に成功した場合に202を返す。[未登録名](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Tracking/TrackerConfigurationResolver.cs#L29-L38) は既存の例外経路とする。

## 初回指摘と同一担当による閉鎖

初回の独立レビューで次の7件を特定した。指摘の重大度は変更していない。通常修正確認追補は原指摘を独立担当に代わって閉鎖した報告ではなく、通常担当の判定として保持する。

| 指摘・重大度 | 初回の根拠・影響・必要な修正 | 閉鎖確認の根拠・判定 |
| --- | --- | --- |
| IFR184-01・高 | 初回詳細設計 L81–94、初回 SVG L24–32。待ち・処理中分岐が「本文の条件表へ」で途切れ、新規 Z の不適合時に Y と W をどう扱うか不明。各分岐の終点、受付・再検証・適用の条件をそろえる必要があった。 | 最新設計 L81–112、競合別図、S-07・17、AC-04・09、T-03・09。所有者照合、取消、重複、待ち最新1件、先行完了と再検証、拒否・適用への経路を確認。解消。案1の本人判断は保留。 |
| IFR184-02・高 | 初回詳細設計 L11、L67–94。外部 API を変更対象外としながら既存 API の記録中の応答を変更し、画面以外からの要求の世代・所有者扱いが不明。既存と新規の境界および競合条件を明示する必要があった。 | 最新設計 L73–75、L114–128、API 調停案、S-18、AC-10、T-10。記録中409は旧設計、記録外409と先着優先は本人未承認の案2。既存 API に画面項目を追加せず、通常時の設定解決成功202、未登録名の失敗経路、競合の両受付順、再要求を区別。解消、承認保留。 |
| IFR184-03・高 | 初回詳細設計 L63–71、L136–157。旧設計の同・別画面後続編集、復元後の保持、未指定・0、未指定時既存値、2回目復元、正規化同値の具体的検証が不足。条件とテストへ復元する必要があった。 | 最新設計 L63–71、S-12～14、AC-01・02・06、T-01・02・05。0.8秒・復元後0.462756秒の維持、未指定と0、ファイル未指定と2回目復元に加え、下限対象6項目で0.0001と0.001が同値、両しきい値で異値となることを確認。解消。 |
| IFR184-04・高 | 初回詳細設計 L73–75、L114–116、AC-05・07、T-04・07。記録開始側の拒否と並行要求、最初の入力時の再解決禁止および録画中の固定条件が不十分。両方向の制約を試験計画へそろえる必要があった。 | 最新設計 L75、L150、S-15、AC-05・07、T-04・07。共通制御境界で記録開始と設定変更を順序付け、待ち・処理中は記録開始拒否、全要求完了後は通常条件へ。記録先行時は最終書き込みまで適用拒否し、受付時の値を初回入力時・記録途中に再解決しない。録画用 MCAP 単体に限定した復元計画を確認。解消。 |
| IFR184-05・中 | 初回 SVG L3–12、詳細設計 L9–21。画面編集・復元・結果表示も変更範囲なのに判定と適用だけに明示ラベルがあり、既存要求の接続が不明瞭。全体図の変更境界を追える必要があった。 | 最新設計 L9–21、全体図の Tracked 画面、既存要求サービス、判定・適用、結果表示、下流を確認。画面編集・復元、結果表示も変更範囲として明示。解消。 |
| IFR184-06・中 | 初回 SVG L51–55、詳細設計 L44–52、S-01、T-01。図が0.8秒への適用で終了し、0.462756秒への明示復元がない。ポート維持を含む値遷移を図で示す必要があった。 | 最新全体・詳細・操作例の図、S-01、AC-06、T-01。起動例1.4秒から0.8秒、明示復元0.462756秒、配信ポート11010維持を区別して表示。解消。 |
| IFR184-07・中 | 初回詳細設計 L96–108、T-06。旧設計の初期化の事前表示、消去と維持の境界、追跡番号の意味、非対象事項が不明瞭。実変更時の境界と検証条件を復元する必要があった。 | 最新設計 L11、L67、L138、S-16、AC-02・03、T-06。初期化の事前表示、未処理入力・追跡状態・最新結果の消去、出力 frame_number・送信元識別情報維持、内部追跡 ID の維持非保証、次の追跡出力への反映、旧設計の非対象事項を確認。解消。 |

### 未承認案の扱い

案1は、受付時に不適合な Z を拒否し、処理中 Y と待ち W を維持する。受付時に妥当なら W を Z に置換し、適用直前の再検証で不適合なら Z を全体拒否して取り消し済み W を自動復元しない案である。受付時点で判定できる条件と最新実効状態に依存する条件を分けている。

案2は、記録外で画面と既存 API の受付が競合した場合に、同じ制御境界で先に成立した要求を優先する案である。画面先行は API を409で拒否、API 先行は画面を拒否して API 要求を保持する。拒否要求を自動適用せず明示再要求とする。記録中の409は旧設計の継承だが、記録外の409は現行契約からの変更である。

いずれも本文・図・条件表に本人未承認の提案と明記されている。独立レビューは既存合意との区別および検討可能な設計記述を確認したものであり、本人の仕様判断を代行していない。

### 指摘閉鎖の完全性

対象は設計文書であるため、新機能の実装経路・実行済み結合試験は存在しない。代わりに、上記の指摘ごとに現行接続先と設計上の変更箇所、想定事象、受け入れ条件、具体的な入力と期待結果をもつ未実施のテスト計画を照合した。実際に行った検証は以下の固定版文書検査・実描画・モデル照合・既存自動 CI の確認であり、計画中の製品テストを実行済みとは扱わない。

## 実描画と文書検査

独立レビューは Linux の作業環境（Bash）で、GitHub の固定コミットから取得した一時領域のソースを使用した。対象文書の検査と Inkscape 1.4 の実描画が利用可能であり、該当範囲の検証能力は `local_execution_available`。既存製品に対する自動 CI は GitHub の対象 SHA に結び付く結果を参照した。作業木、GitHub 上のソースへの書き込みはレビュー中に行っていない。

| 対象 | 原寸 | 実描画・目視 |
| --- | ---: | ---: |
| 初回固定 HEAD の図 | 760×2400 | 760×2400、360×1137 |
| 閉鎖確認対象の全体・詳細・操作例 | 760×2540 | 360×1203 |
| 閉鎖確認対象の競合判定図 | 760×1300 | 360×616 |
| 閉鎖確認対象の API 調停案 | 760×1080 | 360×512 |

`inkscape <対象SVG> --export-filename=<一時PNG>` と `--export-width=360` により実描画した。初回・閉鎖確認とも日本語の文字切れ・重なり・分岐矢印の交差は認めなかった。初回の内容上の不足は上記指摘として扱った。閉鎖確認対象は表示とモデルの計103セルのラベル、矩形・判定図形50件の座標・寸法、接続を照合し、不一致なし。外部画像参照はない。Draw.io CLI は未導入であり、初回にモデル再描画を試みた際は終了127だったため、エディターでの再描画・編集・保存・再読込は未確認として保持する。

初回の文書検査では固定基点と固定 HEAD のスナップショットを用い、対象文書について `npm run lint:md:text -- --files ...`、`npm run lint:md:spell -- --files ...`、`npm run lint:md:whitelist -- --files ...` を実施した。全体検査も同3種を個別に行った。

| 初回確認の文書検査 | 基点 | 初回固定 HEAD | 差分 |
| --- | ---: | ---: | --- |
| 新設計書の3検査 | 対象なし | 成功 | 追加違反なし |
| 変更対象文書の cspell | 118件 | 118件 | 増減0件 |
| 変更対象文書の許可一覧 | 1,478件 | 1,478件 | 増減0件 |
| 全体の textlint | 成功 | 成功 | 追加違反なし |
| 全体の cspell | 542件 | 542件 | 増減0件 |
| 全体の許可一覧 | 4,198件 | 4,198件 | 増減0件 |

変更対象の既存診断を基点行に対応させて増減0件と確認した。閉鎖時は唯一変更された Markdown 設計書の3検査を再実行し、すべて成功した。差分の空白検査には違反出力がなかった。全体検査を閉鎖時に改めて実施したとは扱わない。既存違反は残存しているが、今回の新規違反と区別し、検査設定・他文書の変更はしていない。reports/ はリポジトリの通常文書検査対象外である。

### 既存記録の訂正

- 通常レビュー報告の L37 は許可一覧違反を200件と記載している。検査スクリプトは先頭200件までを表示する。独立確認での変更対象文書の実数は基点・初回固定 HEAD とも1,478件（表示外1,278件を含む）であり、「200件」を全数と扱わない。新規違反0件という結論は変わらない。歴史的な通常報告は変更しない。
- 初回 PR 本文で780×2400と記載された図は初回固定 HEAD では760×2400だった。最新 PR 本文の3図の寸法は現物と一致している。
- 最新版のロボット側の値解決処理への固定行リンクが追加されている。

## 自動 CI

全ての行は対象 SHA と一致する `pull_request` の自動実行を区別して記録する。

| 対象 | 実行 | 結論 | 備考 |
| --- | --- | --- | --- |
| 66384b859af65da6b0d927bde8663da36d202973 | [46161260850](https://github.com/ibis-ssl/Duck/actions/runs/46161260850) | failure | 通常報告では RelayCancelsWhenOutputWriterDoesNotComplete |
| 720281b262611d8794181df4a19475482a775f77 | [46161978108](https://github.com/ibis-ssl/Duck/actions/runs/46161978108) | success | 旧版 |
| 6a00830e17ebd8066651e27a7de437a9ca446cab | [46162356549](https://github.com/ibis-ssl/Duck/actions/runs/46162356549) | success | 通常レビュー技術版 |
| abd7fa3fc3219c3edfdf13ccac87529e5421c80d | [46162739168](https://github.com/ibis-ssl/Duck/actions/runs/46162739168) | success | 初回独立対象 |
| a1f6a8c84477674f9ee51fd9aafe3297a39a5afa | [46164751682](https://github.com/ibis-ssl/Duck/actions/runs/46164751682) | failure | 通常追補では DockerContainerWrapperLifecycleTests.LogFollowerReapTimeoutReturnsFailureAndStillCleansContainer |
| 5ad56949cdc5f17d2476b5b5366c7c9d14a5c607 | [46165382398](https://github.com/ibis-ssl/Duck/actions/runs/46165382398) | success | 通常再レビュー技術版 |
| 5e6aaccaaa78cba78d3c31fb7237370b785372e6 | [46165631407](https://github.com/ibis-ssl/Duck/actions/runs/46165631407) | success | 閉鎖確認対象。2026-11-28 16:35:21 UTC 完了 |

閉鎖確認対象の [test](https://github.com/ibis-ssl/Duck/actions/runs/46165631407/job/141042413224) は成功。[ASPIRE-NET-002 Linux packet flow](https://github.com/ibis-ssl/Duck/actions/runs/46165631407/job/141042414348) と [ASPIRE full-stack Linux acceptance](https://github.com/ibis-ssl/Duck/actions/runs/46165631407/job/141043407323) は実行条件によりスキップされた。前版の失敗を最新 HEAD へ転用しない。最新の実行には Issue81 runtime bundle が1件存在したことを確認したが、成果物の内容を調整機能の実機検証済みとは扱わない。

## 確認範囲・保留事項

| 確認軸 | 初回および閉鎖の結果 |
| --- | --- |
| 要求・設計テンプレート適合 | 初回指摘あり、閉鎖済み |
| 処理・境界・障害時の扱い | 初回指摘あり、閉鎖済み |
| 作用範囲、旧設計、直接依存、API・設定・互換性 | 初回指摘あり、閉鎖済み。未承認案は別に判断待ち |
| 文書・図と受け入れ条件、テスト計画 | 初回指摘あり、閉鎖済み |
| 最新対象 HEAD の自動 CI | 確認済み、指摘なし |
| 製品コード、設定、ワークフローの実変更 | 対象外 |
| 既存文書の検査違反 | 保留（差分外、既存報告の数の誤記は本書で訂正） |
| Draw.io エディターでの編集往復 | 保留（利用可能な CLI がなく未確認） |
| 実機、ブラウザ固有表示、親課題 #13 実装、将来の録画用 MCAP 実装 | 未検証・対象外 |
| 承認前の案1・案2 | 本人判断を保留 |

初回独立レビューの7件を同じ担当で閉鎖し、必須指摘は0件。保持された指摘の重大度に再分類はない。製品実装・実機・未承認案の承認を CI 成功から推定しない。保留事項は独立した技術レビューの合格を妨げないが、本人の判断なく確定仕様や取り込み許可とはしない。

## 報告保存・完了識別

- 保存方式: `report_attestation_commit`（review-enforcer の attestation-persistence 段階）。
- 予約所有者: `review-enforcer`。事前予約 ID: `duck-172-pr184-20261128160041`、時刻: `2026-11-28T16:00:41.166Z`。初回独立レビューの開始時と閉鎖確認対象 HEAD で予約ファイルの不存在（GitHub 404）を確認し、同じ予約を再使用した。
- 予約パス: `reports/issue-172-independent-final-review-20261128160041.md`。予約状態はレビュー完了まで `metadata_only`。再予約は行わない。
- `technical_head` および `administrative_parent` は `5e6aaccaaa78cba78d3c31fb7237370b785372e6`。
- 生成時の保存状態: `commit_pending`、`push_pending`。閉鎖確認対象の自動CIは確認完了。報告追加後の自動CIは別の HEAD として確認する。
- 本報告だけを追加する1件の管理上の証跡コミット（administrative attestation）を作り、その第一親は上記 reviewed_implementation_head とする。変更可能なパスは予約済みの本報告だけである。証跡コミットそのものを製品・設計の技術レビュー対象とはしない。
- コミット作成後の `report_attestation_head` およびその自動 CI の結果は、コミット外の返却情報で記録する。本報告本文に自身の将来の SHA は記載しない。
- これ以降の Git コミットが生じる場合、本完了識別は無効となり、通常修正確認と同一独立担当の指摘・CI 差分限定確認が必要。本報告以外の設計・追跡・構成・ワークフロー・非最終報告・製品内容に変更を加えない。
- #172 だけが対象である。マージ、手動 CI、旧 PR の変更は実施しない。
