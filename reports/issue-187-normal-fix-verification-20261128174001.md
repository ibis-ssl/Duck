# Duck #187 / PR #193 通常レビュー・修正確認の統合記録

## 1. 対象、レビュー判定、報告の位置づけ

- Issue: [#187](https://github.com/ibis-ssl/Duck/issues/187)（親課題 #185）。Draft PR: [#193](https://github.com/ibis-ssl/Duck/pull/193)。
- branch: `docs/issue-187-debughost`、base ref: `main`。
- base SHA: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 最終の通常レビュー対象（reviewed implementation HEAD）: `f852acacf869efed3d3c43f2940765572de13489`。
- 報告作業開始時のリモートブランチおよび PR HEAD は上記技術版 SHA と一致。作業元の取得時に Duck / CodexSkill の origin/main を取得し作業木を確認した。
- **通常レビューの必須指摘 R187-01〜07 は全7件閉鎖。技術的な指摘残件は0件。** 指摘の重要度は全て初回の必須指摘のままで、再分類・重要度変更は行っていない。
- ただし、**技術版の自動 CI は failure、既存文書検査違反の正式例外承認は未承認、Draw.io 実アプリによる検証は未確認**。通常レビューの指摘閉鎖をこれらの合格・解消・マージ許可と混同しない。
- 本報告は同じ通常レビュー担当による初回から修正確認までの証拠を一つに保存する通常の報告更新である。実装・修正担当とは別のレビュー担当であり、レビュー時に実装・設計変更は行っていない。独立最終レビューでも報告 attestation でもない。
- レビュアーの連続性は同一の通常レビュー担当として各版の指摘確認を続けた会話内の証拠による。モデルの実適用値、推論強度、親の dispatch profile / 承認記録は本担当が観測していないため断定しない。レビューは単一担当で分解せず行った。
- persistence mode: normal persistence / repository file。技術版の次に本報告1ファイルだけを追加する。報告自身の将来 SHA はここには記入せず、コミット後に親へ返す。報告版の CI は別の版の証拠として扱う。

## 2. 目的・対象範囲・作業規約

現行の Tracker.DebugHost の設計4文書について、全体から処理、入力、条件、結果、失敗分岐、受け入れ条件、テストを辿れるようにし、Markdown と編集可能な Draw.io SVG の内容を現行コード・テストと照合する。

Duck の AGENTS.md、CodexSkill の review-enforcer、design-doc-maintainer、設計書テンプレート、drawio-diagrams、関連する source-layout 規約、文書検査規約を実読した。初回レビューと各修正確認では work-context-manager / review-worker の通常レビュー基準を適用した。本報告は report-output-manager / report-writer の通常保存フェーズとして作成する。

対象外：コード、設定、挙動の変更、#172 / PR #184 の Tracked 画面入力設計、#151 / #177 / PR #178 の録画実装差分の二重編集、旧形式の追加運用手順、許可語の無承認追加、独立最終レビュー、PR 本文・コメント更新、手動 CI、実機、マージ。旧形式は利用者の方針により今後の改修・再利用の対象外であり、履歴上の読取契約として取り扱う。

## 3. 版ごとの通常レビュー・修正確認

| 版（完全 SHA） | 差分・確認範囲 | 指摘の状態 |
| --- | --- | --- |
| `a8ba21b604d121c2fa3109a92f4fe2f2aa1ea509` | 初回。基点との差分2コミット、4文書・SVG5図。全差分、コード、規約、図の実描画、文書検査を照合。 | fail。必須7件。 |
| `a687af3758a3e88541bc3e9bf3e40f6b51a73e12` | 4文書、修正5図・追加5図（全10図）。全10図の原寸・360px実描画、埋め込みモデル・SVG の接続照合、文書検査。 | fail。01、03、04を閉鎖、02、05、06、07が残存。 |
| `fecda01c5c12b88ddb919e8fb1f75f672d580745` | 前版から3文書・diagnostics-alignment.dio.svg の変更。変更図を原寸・360px実描画し、旧形式適用外、比較の応答例、ロボット比較例、受け入れ条件と試験対応を照合。以前の閉鎖項目に退行なし。 | fail。02、05、06を閉鎖、07の DC-03〜05 の証拠対応のみ残存。 |
| `f852acacf869efed3d3c43f2940765572de13489` | 前版から指定文書1件だけ、6行追加・2行削除。DC-03〜05 と実在する試験のコード・未実施の試験計画を照合。コード・図・設定不変。 | R187-07を閉鎖。技術上の必須指摘残件0。CI・文書検査・実アプリ検証の状態は別記。 |

最初の技術版は `1d72c71c2e58374c1a3f40cfcc5cb04b52e9e89f` と `a8ba21b604d121c2fa3109a92f4fe2f2aa1ea509` の2コミット。初回レビューの対象は後者であり、前者に独立した通常レビュー判定を付けない。

## 4. 全7件の指摘と閉鎖根拠

以下の重要度は全件「必須」（初回通常レビューの分類）。閉鎖確認はそれぞれの版で行い、変更のない閉鎖済み範囲を別の新規全体レビューとして扱わない。

### R187-01：全体図の処理経路・責務境界

- 初回箇所：DebugHost/debughost-overview.dio.svg、Testing/debughost-comparison-overview.dio.svg、診断設計28–39行、比較設計33–48行（初回版の行番号）。
- 指摘：Simulator → 三トラッカー → DebugHost の一本道では、DebugHost が視覚情報を直接受信する経路、外部追跡情報の別受信経路、独立した起動単位 MCAP 閲覧、Home と HTTP 準備判定の区別を追えない。
- 必要修正：視覚 UDP 10020、追跡 UDP 11010、ライブ表示、CaptureOn、完成 MCAP 閲覧、HTTP 準備判定を分離して示す。
- 閉鎖版：`a687af3758a3e88541bc3e9bf3e40f6b51a73e12`。debughost-overview / debughost-output / debughost-comparison-overview を分割し、各経路を単独で辿れることを確認。
- コード根拠：VisionReceiverService.cs:117–131、Program.cs:110–166、比較設計の資源表。後の2版に図の退行差分なし。

### R187-02：診断閲覧の条件と失敗分岐

- 初回箇所：diagnostics-read.dio.svg、診断設計30–37行。
- 指摘：CaptureOn の選択から旧形式／制限・推定へ無条件に進む。保存元の列挙失敗・他の保存元の継続、途中ファイルの除外、読み取り失敗、正常対応と候補なしが追えない。
- 必要修正：一覧と読取、形式、対応付け、失敗処理を分離。旧形式を運用する場合でも旧診断行単体で推定できるように読ませない。
- `a687af3758a3e88541bc3e9bf3e40f6b51a73e12`：diagnostics-list / diagnostics-read / diagnostics-alignment に分割。一覧の部分障害、.partial、読取障害、対応あり・候補なしは改善。「旧診断行のみ」からの推定条件が不十分で残存。
- 閉鎖版：`fecda01c5c12b88ddb919e8fb1f75f672d580745`。診断設計48–51、204行目で旧形式は履歴上の契約・現行適用外とし、旧診断行単体から推定しない旨を明記。推定には記録情報、追跡記録、自前比較基準が必要。変更図で旧形式は適用外で終了し、現行のみ保存済み対応と選択時点以前の候補、候補なしへ分岐する。MCAP は比較再生と独立。
- 根拠：TrackerDiagnosticsLogReader.cs:63–121、Diagnostics.razor.cs:129–194、TrackerDiagnosticsComparisonViewStateReader.cs:81–103、164–234、662–739。変更図の原寸、360px 実描画・モデル照合を行い、最終版で図が不変であることを確認。

### R187-03：raw vision のポート既定値

- 初回箇所：raw-vision-viewer-plan.md:36、49。型の初期値10006を同梱設定の解決後既定値として記載していた。
- 必要修正：型初期値と実際の同梱設定値を区別する。
- 閉鎖版：`a687af3758a3e88541bc3e9bf3e40f6b51a73e12`。型初期値10006、同梱設定の解決値10020を区別した。
- 根拠：VisionReceiverOptions.cs:7、VisionReceiverConfigurationResolver.cs:11–26、Tracker.DebugHost/appsettings.json:5–26、40。

### R187-04：表示用状態の取得境界

- 初回箇所：raw-vision-receive.dio.svg、raw-vision-viewer-plan.md:132–134、208以降。
- 指摘：Home がストアから直接状態を読むように描かれ、復号失敗後の継続受信も不明。現行の固定状態取得境界と不一致。
- 必要修正：VisionLiveDisplaySnapshotProvider、3保存先の固定、正常・失敗後の受信継続を明示。
- 閉鎖版：`a687af3758a3e88541bc3e9bf3e40f6b51a73e12`。raw-vision-receive / raw-vision-display の分割、本文の provider 経由の取得、復号後の継続受信を確認。
- 根拠：Home.razor:350–354、710–715、VisionLiveDisplaySnapshotProvider.cs:36–48、VisionReceiverService.cs:113–170。

### R187-05：比較準備判定と HTTP 結果

- 初回箇所：debughost-comparison-readiness.dio.svg、比較設計133–147行。
- 指摘：比較無効、未来時刻、役割・識別子の競合、コンテナ受信診断不足、Pairs と準備状態を分けた結果が不十分。同一 UUID の複数通信先の例に他二役割の条件と HTTP 応答がない。
- `a687af3758a3e88541bc3e9bf3e40f6b51a73e12`：比較無効時の早期応答、現在以前・5秒以内、競合・不足、コンテナ診断不足を readiness / health の2図と表へ反映。複数通信先の既存行のみ残存。
- 閉鎖版：`fecda01c5c12b88ddb919e8fb1f75f672d580745`。比較設計149行目で同一 ibis UUID の2通信先、他二役割も新鮮で一意、最新受信を比較に使用、非コンテナまたは必要な診断成立時200、コンテナ診断不足時503、いずれも Pairs 3組を明記。
- 根拠：TrackerComparisonReadiness.cs:20–81、TrackerDifferenceSnapshotEvaluator.cs:18–70、DebugHostHealthEndpoints.cs:39–85、HostDiagnosticsCompositionTests.cs:369–408。準備判定と個別組の比較可否を混同しない。

### R187-06：数値比較の条件と具体例

- 初回箇所：比較設計194–198、207–219行。単一ボール同士の無条件比較は現行コードと不一致（基点にもあった）。Home の Tracker Difference と診断再生の Tracker Comparison を混同する記述。
- `a687af3758a3e88541bc3e9bf3e40f6b51a73e12`：単一球を含む距離上限・有限座標、複数球の組数最大化・距離最小化・辞書順の例を追加。ライブ表示の数値差分と診断再生を分離。ロボット欠落例が未追加で残存。
- 閉鎖版：`fecda01c5c12b88ddb919e8fb1f75f672d580745`。比較設計200–206行の青3の位置差 (3,4)、黄3 MissingInComparison、黄4 MissingInReference（欠落は差分なし）の例が既存試験入力・assertion と一致。
- 根拠：TrackerDifferenceCalculator.cs:197–229、TrackerDifferenceCalculatorTests.cs:12–102。対象コード自体は不変。

### R187-07：保守性の履歴、受け入れ条件と検証証拠の対応

- 初回箇所：保守性設計12、117–129行、診断設計355–380行、raw vision 設計322–334行。
- 指摘：旧 TrackerCoordinator の不在パスが現行の参照先に見える。受け入れ条件から試験に辿れず、新規診断標本の試験、実復号試験、未実施条件の区別が不足。
- `a687af3758a3e88541bc3e9bf3e40f6b51a73e12`：旧パスを履歴とし Core/Runtime の現行パスをリンク。RuntimeHostDiagnosticsSampleBoundaryContractTests、HostDiagnosticsCompositionTests 等を対応付けたが、全条件対応が不足。
- `fecda01c5c12b88ddb919e8fb1f75f672d580745`：DC-01〜16、CA-01〜11 の全IDを試験表に対応付け、RV-03 は既存投影試験と未実施逆変換試験に分離。DC-03、04 の指定試験では追跡・対応ファイル未生成時のパスを検査し、診断標本は検査しない。DC-05 は生パケット再開だけで外部追跡を直接検査しないため必須残件。
- 閉鎖版：`f852acacf869efed3d3c43f2940765572de13489`。診断設計411–416行のみを更新し、次の既存試験の検証対象と未実施の組成試験計画を正確に分けた。
  - DC-03、04：TrackerCaptureOnSessionSnapshotContractTests.CaptureOnSession_MetadataListsRelativePathsUnderOneSessionFolder（31–83行）。実在する生パケット、記録情報、診断記録、描画記録と相対パス、未生成の追跡・対応記録の相対パス、IsCreated=false、RecordCount=0。
  - VisionPacketCaptureTests.Capture_WhenEnabled_WritesDiagnosticsSampleSidecarMetadataAndRecords（133–195行）：診断標本の保存、相対パス、作成状態、記録数2。
  - TrackerCaptureOnSessionSnapshotContractTests.TrackerSnapshotAlignmentWriter_WritesSeparateSidecarAndMetadata（180–239行）：実在する追跡・対応記録、相対パス、対応記録件数、外部追跡との対応。
  - 全成果物を一つの記録単位で同時に生成し同じ保存先と相対パスを確認する試験は **未実施の試験計画** とした。
  - DC-05：CaptureOnSession_ReenabledCaptureCreatesDifferentSessionFolder（89–119行）の生パケット停止・再開と、TrackerLiveExternalTrackerReceiverTddTests.CaptureOnOffReOn_LiveTrackerConnection_WritesDifferentSessionsToDifferentFolders（118–166行）の外部追跡停止・再開を分離。5401、5403 が各別セッションの唯一の記録となり、停止中の5402がない assertion を確認。
- 本版差分は指定文書のみ、6行追加・2行削除。検証対象の既存テストや実装、図は不変。R187-07 を閉鎖し、全7件の技術的残件が0になった。

## 5. 最終技術版の4文書・10図と確認範囲

基点と技術版の差分は以下の14パスであり、コード、テスト、設定、ワークフロー、旧 MCAP 図は変更していない。

文書（4件）：

- Tracker/Design/DebugHost/debug-host-cli-ui-detail-design.md
- Tracker/Design/DebugHost/debug-host-maintainability-design.md
- Tracker/Design/DebugHost/raw-vision-viewer-plan.md
- Tracker/Design/Testing/tracker-comparison-debug-design.md

全10図の静的 SVG について、a687af3 版で Inkscape の原寸、幅360px描画を別々に行い、PNG を目視確認した。原寸が360px幅のため同じ PNG であることも確認。埋め込み mxfile のラベル、頂点寸法と52接続の始点・終点・方向を静的 SVG と比較した。fecda01 版では変更された diagnostics-alignment を再描画し、8頂点・7接続を再照合。最終 f852aca 版の変更は文書1件のみで図は不変。

| 図（Tracker/Design/ 配下） | 最終の寸法 | 頂点／接続 | 実描画 |
| --- | --- | --- | --- |
| DebugHost/debughost-overview.dio.svg | 360×400 | 6／5 | 成功 |
| DebugHost/debughost-output.dio.svg | 360×425 | 8／4 | 成功 |
| DebugHost/diagnostics-list.dio.svg | 360×460 | 6／6 | 成功 |
| DebugHost/diagnostics-read.dio.svg | 360×390 | 6／5 | 成功 |
| DebugHost/diagnostics-alignment.dio.svg | 360×504 | 8／7 | fecda01 で再描画成功 |
| DebugHost/raw-vision-receive.dio.svg | 360×376 | 5／5 | 成功 |
| DebugHost/raw-vision-display.dio.svg | 360×330 | 4／3 | 成功 |
| Testing/debughost-comparison-overview.dio.svg | 360×300 | 6／4 | 成功 |
| Testing/debughost-comparison-readiness.dio.svg | 360×512 | 7／6 | 成功 |
| Testing/debughost-comparison-health.dio.svg | 360×376 | 5／5 | 成功 |

静的描画では日本語・識別子の判読、文字切れ、配線・図の境界に問題なし。埋め込みモデルと静的描画の整合は確認したが、Draw.io CLI が存在しないため Draw.io 自身のモデル再描画、編集・保存・再オープンの往復は未検証。静的描画と XML 検査を編集可能性の実アプリ検証に代用しない。

MCAP 旧図 diagnostics-mcap-flow.dio.svg は変更なし。本文の起動単位 MCAP 記録・停止時確定・失敗時未確定・.partial 除外・独立閲覧の契約は維持。#184 は同一ファイルに別課題リンクを挿入するが #193 の変更ハンクと非重複、#178 は変更ファイル非重複（初回確認）。GitHub closingIssuesReferences は #187 のみ。親課題 #185 を自動終了しない。

## 6. 文書検査の証拠

各レビュー版の4文書を基点と対象 SHA から別々に一時ディレクトリに展開し、同じリポジトリの設定・既存 node_modules と .venv を用いた。報告作成時にも最終技術版と基点を展開して独立再検査した。

- `npm run lint:md:text -- --files <4文書>`：終了値0。
- `npm run lint:md:spell -- --files <4文書>`：終了値1、CSpell 20件。
- `npm run lint:md:whitelist -- --files <4文書>`：終了値1、Sudachi 38件。
- `git diff --check <base> <HEAD>` および各修正差分：成功。
- 43の相対リンク参照先の Git ツリー存在確認（fecda01 版）；最終版は表の追記のみ。
- `inkscape <SVG> --export-filename=<一時PNG>` と `--export-width=360` を別々に実行。Python の XML パーサーでラベル、寸法、接続と SVG パスを照合。
- 変更された図及び文書は固定 SHA から取得し、検査用一時ファイルをリポジトリに残していない。

CSpell 20件・Sudachi 38件は最終版でもすべて tracker-comparison-debug-design.md の44行目、RuntimeHost 診断識別情報に関する担当外の不変段落に集中する。base 46行目と対象44行目はバイト単位で同一であり、段落文字列 SHA-256 は `3169691b658909ad4ed88d5b75a2f5f822821dd00208b7e9bc8f64710e3a4c8c`。CSpell は行番号差を除いた20件が一致。Sudachi の当該段落だけの stdin 検査も base / HEAD とも38件、診断出力が一致。他の段落の違反は0件。基点の4文書検査では CSpell 100件出力、Sudachi 653件（200件出力 + 453件省略）だった。

**今回差分の新規違反0件、既存残存 CSpell 20件／Sudachi 38件、検査コマンド全体は未通過。** 許可一覧・辞書・条件は変更しておらず、正式な既存違反の例外承認は未承認。新規違反0を検査成功・例外承認とみなさない。

## 7. 自動 CI の版別証拠

すべて GitHub の pull_request の自動実行。以下は各 head_sha と一致する実行の取得結果であり、別の SHA の合格を最終技術版へ転用しない。

| 対象 SHA（略） | 自動実行 | 最終状態 |
| --- | --- | --- |
| a8ba21b | [46168711477](https://github.com/ibis-ssl/Duck/actions/runs/46168711477) | completed / success、17:10:36 UTC |
| a687af3 | [46170003106](https://github.com/ibis-ssl/Duck/actions/runs/46170003106) | completed / success、17:24:32 UTC |
| fecda01 | [46170724760](https://github.com/ibis-ssl/Duck/actions/runs/46170724760) | completed / failure、17:32:05 UTC |
| f852aca | [46171339108](https://github.com/ibis-ssl/Duck/actions/runs/46171339108) | 修正確認時 in_progress、報告作成時 completed / **failure**、17:39:17 UTC |

日付は2026-11-28。初回・第2版の成功は通常 test ジョブ（dotnet test、Docker なし desktop acceptance policy および match recording preservation composition、Linux publish 出力検査）であり ASPIRE-NET-002 と ASPIRE full-stack Linux acceptance は skipped。

### 前版 fecda01 の失敗

- test ジョブの Run dotnet test で成功1634、失敗1、スキップ4、計1639。
- Tracker.Tests.SimulatorInitialSetupResponseTests.CompletingInitialSetupWaitsForBoundedResponseDeadlineInsteadOfCancelingReceive の62行目、25ms以上の待機時間を要求する Assert.True が失敗（Expected True / Actual False）。
- 診断収集と失敗成果物 dotnet-test-failure-46170724760-1 のアップロードは成功。後続検査と2つの Aspire ジョブはスキップ。
- 当該テスト・関連実装の変更はこの PR にない。一過性と断定しない。原因の調査は別担当の範囲であり、この報告作成で再試験や重複調査は実施していない。

### 最終技術版 f852aca の失敗（別の事象）

- test ジョブの Run dotnet test で成功1634、失敗1、スキップ4、計1639。前版とは異なるテストが失敗。
- Tracker.Tests.DockerContainerWrapperLifecycleTests.LogFollowerKillExitRaceStillCleansContainerAndReturnsFailure が failure（Condition was not met before its deadline.）。スタックトレースは DockerContainerWrapperLifecycleTests.cs:1061 の WaitUntilAsync、1016 の WaitForReadyAsync、621 の該当試験。
- CM4 transport native の build/test、AutoRef game-log activation agent のビルドは成功。
- 失敗診断収集・アップロードが成功（成果物：dotnet-test-failure-46171339108-1、36,835,441 bytes）。Docker なし desktop acceptance policy、match recording preservation composition、Linux publish 出力検査、ASPIRE-NET-002 Linux packet flow、ASPIRE full-stack Linux acceptance は skipped。
- 技術版では当該テスト・実装を変更していないが、失敗原因はここでは未確定であり、合格・一過性障害とは扱わない。

本報告を保存するコミットの自動 CI は本報告作成時には未発生である。コミット・push 後に親へ正確な新 SHA とその自動実行状態を返す。手動 CI は実施しない。

## 8. 残存リスク、確認済み範囲、次工程

- 要件・設計、全差分、責務境界、入力／失敗分岐、データ・設定契約、直接依存と既存試験、文書・追跡の適切さを通常レビューで確認し、上記7必須指摘を閉鎖した。コード・API・設定・ワークフローへの変更はなく、実装上の新規変更についての試験追加やセキュリティ変更は対象外。
- 実際の計画済み試験（全成果物を同じ CaptureOn で生成、各実機環境、画面操作など）は未実施であり、設計に記載したこと自体は成功証拠ではない。
- 既存文書検査違反の正式例外承認、Draw.io 実アプリのモデル再描画・編集往復、最終技術版 CI の失敗は未解決・未合格。これらの扱いは親担当へ返す。
- PR 本文の図数を10に更新することは親担当の範囲。独立最終レビューの開始・予約・記録、進捗同期や PR 操作、手動 CI とマージは本報告の範囲外。
- 変更済み設計・図・設定・追跡文書はそのままとし、本通常レビュー報告だけを追加する。独立最終レビューの合格やマージ準備を宣言しない。
