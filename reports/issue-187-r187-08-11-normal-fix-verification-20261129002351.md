# Duck #187 / PR #193 図の再整理に対する通常再レビュー・修正確認

## 1. 対象と判定

- Issue [#187](https://github.com/ibis-ssl/Duck/issues/187)（親課題 #185）、Draft PR [#193](https://github.com/ibis-ssl/Duck/pull/193)、branch: `docs/issue-187-debughost`。
- 図の再整理前の公開版: `642ac87dd2f817addc9d52457f8ebf66f07a0764`。
- 通常再レビュー版: `aad386d2cca480ef514771fff029889362e95499`。必須指摘4件（R187-08〜11）により fail。
- 通常修正確認版: `e31959f75c8a43a9f99d62d2b63023b708312d52`。報告開始時、リモートブランチ先端および Draft PR HEAD と一致。
- **最終判定: 通常再確認合格。R187-08〜11を全件閉鎖、今回の必須指摘残件0件。** 重要度は変更していない。今回の差分に新たな明確な退行なし。
- 同じ通常担当による再レビュー・修正確認。Duck の AGENTS.md、CodexSkill の review-enforcer、design-doc-maintainer、drawio-diagrams と work-context-manager / review-worker / report-writer の通常手順を適用した。担当の連続性は会話で確認。モデル、推論強度、親の dispatch profile の実適用値は未観測。
- 本報告は normal persistence の日本語通常報告1ファイルである。既存の通常報告、独立報告、設計・図・コード・設定を変更せず技術版直後に追加する。独立最終レビュー、独立報告の attestation、マージ許可ではない。

## 2. 版別の差分と判定

| 版 | 差分と結果 |
| --- | --- |
| `aad386d2cca480ef514771fff029889362e95499` | 旧公開版から4設計文書と11図（修正10、追加1）。受信、ライブ表示、準備判定、CaptureOn、起動単位 MCAP の目的別分割は改善した。図単独で追う契約と詳細図の条件に必須4件の不足があり fail。 |
| `e31959f75c8a43a9f99d62d2b63023b708312d52` | 前版から同じ4文書・8図（修正6、追加2）、12ファイル、104行追加・38行削除。以下4件を限定確認し、全件閉鎖。現行4設計文書と13図、コード・設定は維持。変更のない5図と既存閉鎖範囲を新規の全体レビューとして再評価していない。 |

対象文書は `Tracker/Design/DebugHost/debug-host-cli-ui-detail-design.md`（診断設計）、`debug-host-maintainability-design.md`、`raw-vision-viewer-plan.md`、`Tracker/Design/Testing/tracker-comparison-debug-design.md`（比較設計）。

## 3. 必須指摘と閉鎖根拠

### R187-08: 受信経路とライブ表示・比較

- 前版の `debughost-overview.dio.svg`、`debughost-comparison-overview.dio.svg` では受信側の保持先から表示側取得元へ追えず、任意の2表示元で数値差分を算出できるようにも読めた。
- 修正版では追跡受信の `MultiTrackerManager` から `ExternalTrackerSnapshotStore` の更新保持を追加。ライブ表示の図と本文（診断設計31–37行ほか4文書）は `VisionPacketStore`、`TrackedSnapshotStore`、`ExternalTrackerSnapshotStore` の同じ画面更新での取得、選択した2表示元の描画、数値差は追跡結果同士のみ（双方に追跡情報がある場合）を明示している。自前追跡が有効で結果が確定したときの保持も本文に記載する。HTTP の準備判定は独立した要求時点。
- 根拠: `ExternalTrackerSnapshotStore.cs:17–25,52–76`、`VisionLiveDisplaySnapshotProvider.cs:36–48`、`Home.razor:348–356,710–715`、`VisionLiveComparisonViewState.cs:262–281`。同じ入力に対する三者の出力差を追う目的は比較設計5–15行。全体図に関数対応表は要求しない。
- 判定: 閉鎖。

### R187-09: CaptureOn の独立した記録経路

- 前版 `debughost-output.dio.svg` は視覚受信・追跡受信・標本採取を単一箱へ集約し、3処理を一律に起動するようにも見えた。
- 修正版では `debughost-output.dio.svg`、`debughost-tracker-capture.dio.svg`、`debughost-sample-capture.dio.svg` の3図に分けた。復号前の生パケットは CaptureOn 時に本体（.jsonl.gz）と記録情報、追跡受信が有効でパケットのある更新は同状態に応じて tracker-packet-snapshots.jsonl と記録情報、独立した周期の診断採取は diagnostics-samples.jsonl と記録情報へ進む。無効時の保存なし／停止を分岐。最初の対象入力または採取で記録単位を開始し、画面更新の発生に依存しない（診断設計57–75行、他3文書も同契約）。
- 根拠: `VisionReceiverService.cs:117–122`、`VisionPacketCaptureWriter.cs:35–62,82–96`、`VisionPacketCaptureFile.cs:99–105`、`TrackerConnectionLibSnapshotRecorder.cs:22,33–45`、`TrackerPacketSnapshotLogWriter.cs:154–178`、`DiagnosticsSampleHostedService.cs:48–56`、`DiagnosticsSampleCaptureLoop.cs:30–38`、`VisionPacketCaptureSession.cs:67–94,179–214`。
- MCAP は別の起動単位の記録として不変。旧形式の読み取り契約や現行生成の条件を追加変更していない。
- 判定: 閉鎖。

### R187-10: 比較の準備判定と関数責務

- 前版 `debughost-comparison-readiness.dio.svg` と対応表では HTTP の入口、現在以前、識別子の照合が図から消え、`CalculatePair` に役割の準備判定まで記載していた。
- 修正版の図・診断設計45–53行・比較設計175–183行は GET /health/comparison、比較モード、現在以前・5秒以内、役割・識別子の照合、欠落・競合時503と空の Pairs、成立時に全3組の差分と欠落判定、その後のコンテナ診断を示す。 `TrackerComparisonReadiness.Evaluate` と `TrackerComparisonSourceResolver.Resolve`、`CalculatePair` の責務を分けた。
- 根拠: `Program.cs:158–164`、`DebugHostHealthEndpoints.cs:33–85`、`TrackerComparisonReadiness.cs:20–81`、`TrackerComparisonSourceResolver.cs:6–25`、`TrackerDifferenceSnapshotEvaluator.cs:18–46,49–70`。新規関数リンクは固定版の定義行に一致。コンテナ受信診断図は不変。
- 判定: 閉鎖。

### R187-11: 診断一覧と読み取り・再生の分岐

- 前版 `diagnostics-list.dio.svg`、`diagnostics-read.dio.svg` で .partial 除外、未選択と読み取り、不存在・読み取り障害の条件が消えた。 `LoadReplayTimelineIndex` に採取時点の選択の責務を重ねていた。
- 修正版の一覧図と診断設計89–97行で .partial 除外、列挙成功または警告を保持、他保存先継続、選択なしの空表示と選択ありの読み取りを復元。読み取り図と105–116行で未選択、.partial・不存在・障害、完成 MCAP と CaptureOn の分離、索引取得と採取時点あり／なし、採取時点の選択を区別した。
- 根拠: `TrackerDiagnosticsLogReader.cs:63–85,99–138,234–235,429–433`、`Diagnostics.razor.cs:129–194,248–255,1041–1046`。索引取得と `SelectReplayTimelineTick` の選択・比較・表示の同期を区別し、固定版定義リンクを確認。旧形式のみは現行設計の適用外、保存済み対応、選択点以前の候補、候補なしの分岐を保つ。
- 判定: 閉鎖。

## 4. 図と文書検査

前版11図の原寸・360px静的描画、埋め込みモデルのラベル・接続とSVG（63頂点・55接続）の一致を確認した。修正版は変更8図を Inkscape でそれぞれ原寸および360pxで実描画した。いずれも原寸幅360px、重大な欠け・重なりなし。変更図のモデルとSVGのラベル・接続元／先を直接比較した結果はすべて一致。

| 変更図 | 原寸／360px | 頂点／接続 |
| --- | --- | --- |
| debughost-overview | 360×524 | 7／6 |
| debughost-comparison-overview | 360×416 | 4／3 |
| debughost-output | 360×418 | 5／4 |
| debughost-tracker-capture | 360×520 | 6／5 |
| debughost-sample-capture | 360×622 | 7／6 |
| debughost-comparison-readiness | 360×806 | 9／8 |
| diagnostics-list | 360×770 | 9／9 |
| diagnostics-read | 360×914 | 12／11 |

残る5図は前版と不変。図の目的別分割、詳細図直下の関数対応表と固定版の定義リンクを維持。Draw.io CLI が利用できないため、**実アプリによるモデル再描画と編集往復は未検証**。静的描画・モデル検査と同一扱いしない。

| 対象4文書の検査 | 旧公開版 | 再レビュー版 | 修正確認版 |
| --- | ---: | ---: | ---: |
| textlint | 0 | 0 | 0 |
| CSpell | 20 | 20 | 20 |
| Sudachi | 38 | 38 |

CSpell20件・Sudachi38件は比較設計44行の同一不変段落のみ（段落 SHA256: `3169691b658909ad4ed88d5b75a2f5f822821dd00208b7e9bc8f64710e3a4c8c`）。**今回新規違反0件、全体検査は未通過、正式例外承認は未確認・未承認。** 許可語を変更していない。git diff --check は合格。

## 5. 自動CIと検証範囲

- 再レビュー版の自動CI [46204712088](https://github.com/ibis-ssl/Duck/actions/runs/46204712088): head SHA `aad386d2cca480ef514771fff029889362e95499`、pull_request、completed / success、更新2026-11-29 00:09:00 UTC。
- 修正確認版の自動CI [46205685585](https://github.com/ibis-ssl/Duck/actions/runs/46205685585): head SHA `e31959f75c8a43a9f99d62d2b63023b708312d52`、pull_request。通常修正確認の回答時は in_progress だった。報告保存時に再読取し、**completed / success、更新2026-11-29 00:20:38 UTC** と確認。
- 修正確認版では test job 成功。CM4 transport native build/test、AutoRef game-log activation agent build、dotnet test、desktop acceptance policy without Docker、match recording preservation composition without Docker、Linux application publish output verification、verified Issue81 runtime inputs upload が成功。ASPIRE-NET-002 Linux packet flow と ASPIRE full-stack Linux acceptance は skipped。
- これらは現在の実組成の4成果物読戻し試験計画、実機試験、Draw.io実アプリ検証を実施済みとする証拠ではない。以前の通常報告の検証限界を保持する。
- 手動CI・実機・マージは行わない。報告版の自動CIとコミットSHAは保存後に親へ別途報告し、技術版のCIと同一視しない。

**通常再確認: 合格、必須指摘R187-08〜11はすべて閉鎖、必須残件0件。**
