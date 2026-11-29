# Duck #187 / PR #193 図の再整理に対する独立最終レビュー・限定閉鎖報告

## 1. 対象・最終判定

- リポジトリ: `ibis-ssl/Duck`。Issue [#187](https://github.com/ibis-ssl/Duck/issues/187)（親課題 #185）、Draft PR [#193](https://github.com/ibis-ssl/Duck/pull/193)、branch: `docs/issue-187-debughost`、base ref: `main`、基点: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 再整理前の公開版: `642ac87dd2f817addc9d52457f8ebf66f07a0764`（旧独立報告の attestation）。
- 今回の独立再レビュー開始時の固定版: `6ec0589e5ef08444bbffe1119bac658e156e202f`（技術版 `e31959f75c8a43a9f99d62d2b63023b708312d52` 直後の通常報告1ファイル追加版）。
- reviewed_implementation_head: `a82c3ef1b599071c0cec04fde275878243c20681`。同一独立担当が前回独立指摘と差分の限定閉鎖確認を行った公開版。
- **最終判定: 適用範囲内で `pass_with_held`。IFR187-02 / IFR187-03 を閉鎖、必須指摘残件0件、新規必須指摘0件。** Exact HEAD の自動 CI [46207526081](https://github.com/ibis-ssl/Duck/actions/runs/46207526081) は completed / success。
- 判定は上記 reviewed_implementation_head の技術内容に適用する。本報告は管理上の report attestation として保存するもので、報告コミット自身を実装としてレビューしたこと、全文書検査合格、実機受け入れ、マージ許可を意味しない。

### 独立性・継続性

今回の図再整理への独立レビューは実装・通常レビューに参加していない独立担当が単独で実施した。初回は IFR187-02 / IFR187-03 を必須として fail。通常の文書修正・修正確認に戻し、同一独立担当が新固定版について限定閉鎖を行った。レビューの分割、別担当への再委任、新規全域レビューの繰り返しを行わない。

- 指定モデル・推論強度: GPT-6.2 Sol High。
- decomposability: `independent_workstreams`、decomposition_policy: `forbidden`、parallelism_mode: `single_agent`、decomposition_disposition: `prohibited_by_review_lifecycle`。
- Duck の `AGENTS.md`、CodexSkill の `review-enforcer`、`drawio-diagrams`、`design-doc-maintainer`（現行の[処理ブロックと関数・対応表の規則](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/SKILL.md#L65)）、work-context-manager / review-worker の規則を用いた。予約は `review-enforcer` の所有で metadata-only、保存は合格後の `report-output-manager` attestation persistence と `report-writer` による。

## 2. 要件・変更範囲

Issue #187 の目的は DebugHost の設計を、処理の位置、条件、結果、実在コード・試験を追える形に整理すること。本人の希望による図の再整理として、受信、ライブ表示、比較準備、CaptureOn、起動単位 MCAP の5区分を設け、記録3経路は独立させる。全体構成と詳細処理を分け、実装処理に対応する詳細図には関数名と直下の対応表を添える。

対象文書:

- `Tracker/Design/DebugHost/debug-host-cli-ui-detail-design.md` — 診断、現行記録、閲覧・再生・対応付けの詳細と正本の関数対応表。
- `Tracker/Design/DebugHost/debug-host-maintainability-design.md` — 責務境界と旧保守性改善の履歴。
- `Tracker/Design/DebugHost/raw-vision-viewer-plan.md` — 受信・ライブ表示の詳細。
- `Tracker/Design/Testing/tracker-comparison-debug-design.md` — 比較準備、コンテナ診断、ライブ比較。

基点から reviewed_implementation_head の差分は14コミット、4設計文書・13図・既存通常報告3件・旧独立報告1件の計21パスである。今回の旧公開版から独立再レビュー開始版までの差分は4文書・13図（旧10図を修正し3図を追加）、通常報告1件。今回の限定閉鎖差分（`6ec0589…` → `a82c3ef…`）は1コミット、上記4文書と次の4図のみ:

- `Tracker/Design/DebugHost/debughost-output.dio.svg`
- `Tracker/Design/DebugHost/debughost-tracker-capture.dio.svg`
- `Tracker/Design/DebugHost/debughost-sample-capture.dio.svg`
- `Tracker/Design/DebugHost/diagnostics-read.dio.svg`

他9図、コード、試験、設定、既存報告は不変。#172 / PR #184 の画面入力設計、#151 / #177 / PR #178 の録画実装差分、旧形式の挙動・試験コードは二重編集しない。旧MCAP図は履歴として保持する。PR は `Closes #187` のみで親 #185 の自動終了を指定しない。

以前の証拠は上書きしない:

- [旧独立最終レビュー報告](issue-187-independent-final-review-20261128175110.md)（blob `bf8053a3cc04a554775ba1373de9a68baeee533d`、不変）。
- [通常レビュー・修正確認](issue-187-normal-fix-verification-20261128174001.md)。
- [IFR187-01 通常修正確認](issue-187-ifr187-01-normal-fix-verification-20261128181433.md)。
- [図の再整理 R187-08〜11 通常再レビュー・修正確認](issue-187-r187-08-11-normal-fix-verification-20261129002351.md)。

旧独立判定の履歴は、当時の固定版に対する証拠である。今回の独立結果を以前の版へ遡って適用せず、過去のCI失敗や保留条件も取り消さない。

## 3. 独立再レビューの経過・指摘・閉鎖

| 対象版 | 確認結果 |
| --- | --- |
| `642ac87dd2f817addc9d52457f8ebf66f07a0764` | 旧公開版・旧独立証跡。 |
| `e31959f75c8a43a9f99d62d2b63023b708312d52` | 通常修正確認の技術版。通常報告は R187-08〜11 を閉鎖したと記録。 |
| `6ec0589e5ef08444bbffe1119bac658e156e202f` | 直前の技術版から通常報告1ファイルのみ追加。今回の独立全域レビューで IFR187-02 / 03 を発見し fail。 |
| `a82c3ef1b599071c0cec04fde275878243c20681` | 親から通常再レビュー必須残件0との判断を受領。同一独立担当の限定閉鎖で2件を閉鎖、必須残件0。 |

### IFR187-02: CaptureOn の3記録経路の関数対応不足

- 重要度: `medium`（修正必須）、初回から変更なし。
- 起因: 図再整理で新たに具体的な実装処理と記録条件を表したが、実在する関数名と直下対応表を欠いていた。
- 初回対象: `debughost-output.dio.svg`、`debughost-tracker-capture.dio.svg`、`debughost-sample-capture.dio.svg` と診断設計の各記録節。型名だけで処理を示すため、実装の定義・呼出し・無効時の扱いを直接辿れない。現行 design-doc-maintainer の処理ブロック・関数対応規則に対する不足。
- 必要修正: 3経路の関数名、図直下の関数対応表、固定版定義リンクを示す。重複表の作成は要求しない。
- disposition: `addressed`。新固定版の診断設計59–102行と3図を照合し、以下を確認した。

| 経路 | 図・表と実在コードの対応 |
| --- | --- |
| 視覚パケット | `VisionReceiverService.RunAsync`（65行、117–122行）の復号前の保存呼出し → `VisionPacketCaptureWriter.Capture`（33–62行）。無効時は Stop して戻り、有効時の本体・記録情報を区別する。 |
| 追跡器更新 | `TrackerConnectionLibSnapshotRecorder.CaptureTrackerUpdate`（33–45行）のパケットあり条件 → `TrackerPacketSnapshotLogWriter.CapturePacket`（104–118行）→ `Append`（154–181行）。無効時の停止、有効時の追記・記録情報更新を示す。 |
| 診断標本 | `DiagnosticsSampleHostedService.RunAsync`（48–56行）→ `DiagnosticsSampleCaptureLoop.CaptureOnce`（30–38行）→ `VisionLiveDisplaySnapshotProvider.CaptureRenderTickSnapshot`（36行）→ `DiagnosticsSampleLogWriter.CaptureSample`（260行）。採取周期と3系統の状態固定、無効時停止は画面更新に依存しない。 |

各図直下に同じ処理名・関数名・短い説明と固定版 `6ec0589…` の実在定義リンクがある。状態・概念のみのブロックはその旨を区別する。他3文書は正本の三つの節への相対参照へ整理し、図・表の重複を回避。受信・追跡・採取の独立した記録経路、現行4成果物と旧形式の区別に回帰なし。

### IFR187-03: 診断読み取り障害の後続処理が実コードと不一致

- 重要度: `medium`（修正必須）、初回から変更なし。
- 起因: 新詳細図の失敗条件の分岐が、エラー情報だけで後続処理を終端にするように読める。
- 初回対象: `diagnostics-read.dio.svg`、診断設計の読み取り対応表（旧105–116行付近）。実コードには `snapshot.Error` の有無を理由とした早期終了がなく、非MCAPでは補助情報・索引・状態同期へ進む。図による誤った挙動理解を招く。
- 根拠: `Diagnostics.razor.cs:141–194,248–255`、`Diagnostics.razor:39–45`。旧図はエラー通知を終端として示した。
- 必要修正: エラーの表示を一律の終了条件としない。MCAP選択、非MCAP、採取時点あり／なしの状態同期を事実どおり示す。コード及び旧形式の動作・試験コードを変更しない。
- disposition: `addressed`。修正版の読み取り図および診断設計131–149行付近、180行付近を照合した。

| 条件・処理 | 図・表と実在コードの対応 |
| --- | --- |
| 未選択 | `LoadSelectedFile` の141–158行で空状態にし、`SyncComparisonState` を呼んで終了。 |
| 選択あり・エラー情報 | 161–174行で停止・読取・状態の初期化。 `Diagnostics.razor:39–45` でエラーを通知するが、エラー自体は早期終了条件ではない。 |
| MCAP | 175–178行は選択形式がMCAPである場合に補助情報の索引を取得せず戻る。 |
| 非MCAP | 180–184行の `LoadProfileMetadataIndex`、`LoadRawGeometryIndex`、`UpdateProfileMetadataForSelectedEntry`、`LoadRenderSnapshotIndex`、`LoadReplayTimelineIndex` を区別した。 |
| 採取時点なし | 192–193行で `LoadSelectedRenderSnapshot`、`SyncComparisonState` を直接実行。 |
| 採取時点あり | 185–189行で先頭の時点を選択し、`SelectReplayTimelineTick`（248–255行）の内部で選択行、設定情報、描画、比較状態を更新して戻る。図の共通同期ブロックは対応表で内部呼出しと直接呼出しを区別。 |

新規参照先の `SyncComparisonState:667`、`LoadProfileMetadataIndex:970`、`LoadRawGeometryIndex:978`、`UpdateProfileMetadataForSelectedEntry:984`、`LoadRenderSnapshotIndex:1021`、`LoadReplayTimelineIndex:1041`、`SelectReplayTimelineTick:248`、`LoadSelectedRenderSnapshot:925` は固定版の定義行と一致する。エラー情報の保存・通知と形式判定を分けたため、前版の誤った終端分岐は解消した。

## 4. 評価範囲と証拠

今回の独立全域レビュー時、対象の4文書・13図を固定HEADから取得し blob SHA を照合して実コード・試験・図の対応を確認した。限定閉鎖では前回固定版と新固定版の差分、関連する4文書と4変更図の全差分、前回指摘、直接依存、CI差分を確認。コード・設定は基点との差分になく、基点の実コードを根拠として固定版の定義行と一致することを確認した。変更のない他9図・他領域に対する新規全域レビューの繰り返しは行わない。

| 必須評価観点 | 最終 disposition |
| --- | --- |
| 要件・テンプレート、5区分と実装経路 | checked_no_finding。初回の IFR187-02 / 03 は限定閉鎖済み |
| R187-08：受信・ライブ表示 | checked_no_finding。視覚・外部追跡の保持先、3保存先からの同一画面更新取得、双方が追跡結果であるときの差分 |
| R187-09：記録の独立経路 | checked_no_finding。3経路の生成条件と IFR187-02 の関数対応を確認 |
| R187-10：比較準備 | checked_no_finding。5秒境界、競合・不足、CalculatePair と準備判定・コンテナ診断の分離 |
| R187-11：診断読み取り | checked_no_finding。部分障害、途中ファイル、MCAP／非MCAP、エラー後の継続と採取時点による同期 |
| 旧 IFR187-01 の適用範囲 | checked_no_finding。現行生成物、旧形式の参照、部品試験と未実施の組成を区別する文書内容に今回差分の回帰なし |
| 直接依存・API・設定・ワークフロー・互換性 | checked_no_finding。実装差分なし |
| 受け入れ条件と試験の対応 | checked_no_finding。既存試験と未実施計画の区別を維持 |
| 図の静的表示・モデル・リンク・関数対応 | checked_no_finding。以下の実描画・モデル・リンク証拠 |
| 文書検査 | held。新規違反0、既存20／38を保持 |
| Draw.io実アプリのモデル再描画・編集往復 | held。実施していない |
| 固定HEADのCI | checked_no_finding。46207526081 success |
| 報告の正確さ・範囲 | checked_no_finding。旧独立証跡と通常報告を保持。PR本文の旧版参照は親のメタデータ同期事項 |
| 実組成・Windows実機・フル試合 | held。未実施 |
| 新規コードのセキュリティ評価 | not_applicable。設計・図のみの修正 |

今回の必須範囲を阻害する未探索部分はない。適用範囲外の検証は保留とし、成功には置き換えない。

### 図の表示、モデル、固定参照

独立再レビュー開始版の13図は Inkscape による原寸・幅360pxの静的描画（計26回）が成功し、表示を目視した。埋め込みモデルと静的 SVG の88頂点・78接続についてラベル、寸法、接続元・先、方向を照合した。

新固定版で変更された4図を再び別々に原寸および360px幅で静的 PNG 描画・目視。全8描画成功。原寸幅はいずれも360pxで、原寸と360px画像は一致した。

| 変更図 | 寸法 | 頂点／接続 | 結果 |
| --- | --- | --- | --- |
| debughost-output | 360×418 | 5／4 | 原寸・360px成功、静的 SVG とモデル一致 |
| debughost-tracker-capture | 360×544 | 6／5 | 同上 |
| debughost-sample-capture | 360×638 | 7／6 | 同上 |
| diagnostics-read | 360×1508 | 15／15 | 同上 |

文字、関数名、配線、ページ境界を目視し、重大な欠け、重なりはない。全4図のラベル・寸法・始点・終点・矢印方向をXML解析で照合した。外部画像参照なし。

5区分（受信の全体構成、ライブ表示と比較、比較の準備判定、CaptureOn の記録、起動単位の MCAP 記録）は維持されている。3記録図の詳細と関数対応の正本は診断設計に置き、他3文書から各節に参照する。13図のうち変更なしの9図は前回の描画・モデル証拠を維持する。

新固定版で追加された17の固定コミット関数参照（関数の重複参照を含む新しい参照箇所）を実際の定義行と照合し不一致0。既存を含め関数リンク63参照、50の異なる定義箇所。相対ファイル参照69、局所アンカー4について参照先ファイルの欠落なし。今回の新規3節への参照は存在する見出しと一致する。比較設計に残る旧参照の表記差は本限定差分からの新規不備ではない。 `git diff --check 6ec0589e5ef08444bbffe1119bac658e156e202f a82c3ef1b599071c0cec04fde275878243c20681` は保存前の固定コミット比較で成功。

**Draw.io 実アプリによるモデル再描画、編集・保存・再オープンの往復は未実施。** 静的 SVG の描画と埋め込みモデル対応の確認を実アプリによる編集可能性の証明とは扱わない。

### 文書検査

前回の固定版と今回固定版の4文書を取得し、同じ既存リポジトリの検査構成を用いて一時ディレクトリで個別に検査した。

| チェック | 前回固定版 | 新固定版 |
| --- | ---: | ---: |
| `npm run lint:md:text -- --files <4文書>` | 終了値0 | 終了値0 |
| `lint:md:spell` | 終了値1、20件 | 終了値1、20件 |
| `lint:md:whitelist` | 終了値1、38件 | 終了値1、38件 |

CSpell20件・Sudachi38件の診断出力が新旧で同一。比較設計44行目の担当外RuntimeHost診断識別情報段落に集中し、基点46行目とも同一。段落 SHA-256 は `3169691b658909ad4ed88d5b75a2f5f822821dd00208b7e9bc8f64710e3a4c8c`。新規違反0件。設定・許可語、当該段落は変更しない。

**文書検査全体は未通過、正式例外は未承認。既存20／38を免除、合格、解消済みとは扱わない。** 担当外の不変段落の修正を今回の差分の必須修正へ拡大しない。

## 5. Exact HEAD 自動CI

- [46207526081](https://github.com/ibis-ssl/Duck/actions/runs/46207526081)、`.NET tests`、run number 1412、head SHA `a82c3ef1b599071c0cec04fde275878243c20681`、completed / success。
- test job ID `141173529216` のログを取得し、**1635成功、0失敗、4スキップ、合計1639** を確認。
- 成果物 ID `15288417668`（verified Issue81 runtime bundle、artifact metadata の head_sha は同じ固定HEAD）。ファイル名に含まれるマージ用SHAと技術判定対象を混同しない。

| ジョブ・ステップ | 結果 |
| --- | --- |
| test | success |
| CM4 transport native build/test | success |
| AutoRef game-log activation agent build | success |
| dotnet test | success、1635成功／4スキップ |
| desktop acceptance policy without Docker | success |
| match recording preservation composition without Docker | success |
| Linux application publish outputs | success |
| verified Issue81 runtime inputs upload | success |
| ASPIRE-NET-002 Linux packet flow (141173530855) | skipped |
| ASPIRE full-stack Linux acceptance (141174379233) | skipped |

正式CIは新固定HEADの実行結果のみを成功根拠とする。CI成功を実施していない試験や以前のCI失敗の取消しへ転用しない。手動CIと本担当による試験再実行は行っていない。

## 6. 持ち越し・判定境界

- 担当外の既存語彙違反 CSpell20件、Sudachi38件、正式例外未承認。新規違反0であっても全検査合格ではない。
- Draw.io 実アプリによるモデル再描画・編集往復は未実施。
- 現行ホストの同一CaptureOnで4成果物を生成・読戻す実組成の試験計画は未実施。
- Windows実機、実画面操作、フル試合は未実施。Aspire 2ジョブと通常試験の4件はスキップであり、合格扱いしない。
- 旧CI失敗2件と再現状況、原因未確定、旧独立報告上の保留事項を保持。今回の固定版成功は過去の失敗を取り消さない。
- PR本文の図数と旧独立報告、旧CI参照は旧公開版の情報である。本報告ではPR本文を書き換えず、親が扱うメタデータ同期事項とする。

以上は適用範囲の技術判定と別に保留する。マージ・実運用受け入れの判断は実行しない。

## 7. 既存予約と管理上の報告 attestation

- reservation_owner: `review-enforcer`
- reservation_identity: `duck-187-pr193-20261129002917`
- reserved_at: `2026-11-29T00:29:17Z`
- reservation_state（レビュー段階）: `metadata_only`
- reserved_report_path: `reports/issue-187-independent-final-review-20261129002917.md`
- persistence: `deferred_attestation` / `report_attestation_commit`
- frozen technical_head / administrative_parent: `a82c3ef1b599071c0cec04fde275878243c20681`
- pre-persistence: `commit_pending`

初回独立再レビュー前に新規未使用パスを一度だけ metadata-only で予約した。初回レビュー開始・終了、限定閉鎖の開始・終了、報告保存開始時に GitHub contents API 404 を確認し、予約ファイル未作成を確認した。予約を再作成していない。報告保存開始時の PR HEAD とリモート既存ブランチHEADは同じ固定版。既存の旧独立報告のblobも不変と確認。Duck と CodexSkill の origin/main を取得し元作業木を確認したうえで指定固定版の別作業木を作成した。origin/main の更新を固定版へ統合しない。

本報告を初めて保存する単一の管理上のコミットは第一親が reviewed_implementation_head であり、変更パスは予約された本報告1ファイルの追加だけとする。実行ファイル、設計、Skill、設定、ワークフロー、追跡、他の報告、フィードバック、ハンドオフ・製品等への変更を認めない。作成・通常pushの後で attestation HEAD、第一親、差分の許可範囲と公開HEADを確認し、結果を親へ外部記録として返す。報告自身の将来SHAは本文へ記入せず、報告版の自動CIを技術版と別に追跡する。未発生または未完了の自動CIを成功扱いしない。

本報告以降に追加Gitコミットがある場合は、適切な新たなレビューライフサイクルを経るまで完了判定を無効とする。既存報告、PR本文、設計・コード・設定の変更、手動CI、再予約、マージ、実機作業は今回の権限範囲外。

**結論: IFR187-02 / IFR187-03 閉鎖、必須指摘残件0件、新規必須指摘0件。技術判定 `pass_with_held`。**
