# Duck #187 / PR #193 独立最終レビュー・限定閉鎖報告

## 1. 対象と最終判定

- リポジトリ: `ibis-ssl/Duck`、Issue [#187](https://github.com/ibis-ssl/Duck/issues/187)（親課題 #185）、Draft PR [#193](https://github.com/ibis-ssl/Duck/pull/193)。
- branch: `docs/issue-187-debughost`、base ref: `main`、基点 SHA: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 初回独立最終レビュー対象: `15e0c7d1c7ec702aa345418865557dc1cc6e9af5`。
- 限定閉鎖確認の最終技術版: `32f16e0bc10cbc438f20ac188821ecaa8eaaba3c`。
- reviewed_implementation_head: `f1a90f2f415606c1a32879ec590d6b816f4e9667`。技術版から正式通常修正確認報告1ファイルだけを追加した固定版。固定版の自動 CI [46175037644](https://github.com/ibis-ssl/Duck/actions/runs/46175037644) は completed / success。
- **最終判定: 適用範囲内で `pass_with_held`（独立最終レビューの必須指摘 IFR187-01 を閉鎖、必須残件0件）。** 初回独立レビューは fail であり、今回の限定閉鎖で判定を更新する。過去の報告、過去の CI 失敗、既存の未検証範囲を取り消さない。
- 技術判定の対象は上記 reviewed_implementation_head のみ。本報告はレビュー証拠を保存するための管理上の attestation であり、報告自身のコミットを実装としてレビューしたこと、全検査合格、実機受け入れ、マージ許可を意味しない。

### 独立性・継続性と手順

独立担当は実装、修正実装、通常レビューに参加していない新規担当として、初回の全域レビューを単独で実施した。IFR187-01 の指摘後は通常の文書修正・通常修正確認を経由し、**同一独立担当**が既発行指摘と CI 差分の限定閉鎖確認を行った。新しい全域レビュー、担当交代、レビューの分解や見えない委任は行っていない。

- decomposability: `independent_workstreams`、decomposition_policy: `forbidden`、parallelism_mode: `single_agent`、decomposition_disposition: `prohibited_by_review_lifecycle`。
- レビュアー実行のモデル実適用値、推論強度、親側の dispatch profile / 承認記録は本担当から観測していない。未観測値を推定しない。
- 初回レビューでは Duck の `AGENTS.md`、CodexSkill の `review-enforcer`、`design-doc-maintainer`、`drawio-diagrams`、`markdown-word-checker` と設計書テンプレートを実読し、work-context-manager / review-worker の独立レビュー基準を適用した。報告保存は親の明示指示に基づき `report-output-manager` の attestation persistence phase、`work-context-manager`、`report-writer` を使用する。
- 親の pre-freeze 判断は文書、通常記録、作業範囲を固定し、追加の Skill 更新やフィードバック台帳変更を行わないもの。固定版 CI の正式確認と、既存の通常報告の保存後に限定閉鎖の合格を確定した。

## 2. 要件・範囲と変更ファイル

目的は Tracker.DebugHost の処理位置、入力、条件、結果、失敗分岐、受け入れ条件、試験を辿れる設計文書に整えること。Issue #187、[指定設計書テンプレート](https://github.com/ssaattww/CodexSkill/blob/e401662491695e51d0b8a2d8771c8426dd2b01f1/skills/design-doc-maintainer/references/design-document-template.md)、現行のコード・設定・試験を基準とする。

基点から固定版までは9コミット、設計4件、編集可能形式の SVG 10件、通常報告2件の計16パスである。

| パス（Tracker/Design/ 配下） | 扱い |
| --- | --- |
| DebugHost/debug-host-cli-ui-detail-design.md | 更新。現行記録、閲覧、既存読取契約、条件・試験を分離 |
| DebugHost/debug-host-maintainability-design.md | 更新。旧保守性改善を履歴として保持、現行責務を参照 |
| DebugHost/raw-vision-viewer-plan.md | 更新。直接受信と表示状態の固定、設定・試験を整理 |
| Testing/tracker-comparison-debug-design.md | 更新。DebugHost 比較の準備判定、数値差分、条件・試験を整理 |

図は後述の10件。通常報告2件:

- [通常レビュー・修正確認](issue-187-normal-fix-verification-20261128174001.md)
- [IFR187-01 通常修正確認](issue-187-ifr187-01-normal-fix-verification-20261128181433.md)

#172 / PR #184 の Tracked 画面入力設計は委譲範囲として維持する。#184 と同一文書1件の変更は別設計へのリンク挿入であり、#193 の変更ハンクとは非重複。#151 / #177 / PR #178 の録画実装差分の二重編集はない（#178 は変更パス非重複）。起動単位 MCAP 図 `diagnostics-mcap-flow.dio.svg` は履歴として不変のまま保持する。旧形式の挙動、実装、試験コードは対象外とし、記録・閲覧の既存契約を変更しない。

コード、テスト、設定、ワークフロー、他の設計、許可語、既存報告、タスク追跡、Skill、フィードバック台帳への新規変更はない。PR は `Closes #187` のみで #185 の自動終了を指定していない。手動CI、実機、フル試合、マージは実施しない。

## 3. 独立レビューの経過と指摘記録

| 対象（完全 SHA） | 内容・判定 |
| --- | --- |
| `15e0c7d1c7ec702aa345418865557dc1cc6e9af5` | 通常レビューの7件を閉鎖した報告版。独立の全域レビューを実行し IFR187-01 を発見、fail。 |
| `d9abace7cb99ed6655274fe8321615488b8536c4` | 文書修正1件。通常修正確認で本文の関連記述に残件があり fail。独立の新規全域レビューは実施していない。 |
| `32f16e0bc10cbc438f20ac188821ecaa8eaaba3c` | 同じ文書1件で全関連箇所を整合。通常修正確認で必須残件0。 |
| `f1a90f2f415606c1a32879ec590d6b816f4e9667` | 直前の技術版から正式通常報告1件だけ追加。限定閉鎖確認により IFR187-01 を閉鎖し、固定版 CI 成功と合わせ pass_with_held。 |

### IFR187-01 — 現行記録契約と旧形式の試験用生成物の区別

- 重要度: `medium`（修正必須）。初回指摘の重要度を保持し、再分類なし。
- 起因: 今回の受け入れ条件・試験対応表への整理における検証範囲の混同（旧形式の実装不具合の指摘ではない）。
- 初回対象: `debug-host-cli-ui-detail-design.md` DC-03 / DC-04 / DC-15、411、413、414、425行付近。
- 問題: 新規 CaptureOn について、旧診断ファイル、render snapshot、alignment sidecar を含む全成果物を同時生成することが受け入れ条件として読める。現行ホストの生成経路と、既存部品単体試験・試験専用生成物が混同されている。旧形式を現行の要件として誤認させ、試験証拠の適用範囲が過大になる。
- 根拠: `TrackerCaptureOnSessionSnapshotContractTests.cs:31–83` は存在・相対パスを検査するが、`TrackerCoordinatorTestFactory.cs:95–102,144–171` の試験専用 `CaptureArtifactObserver` が描画記録を生成し、File.Open で診断ファイルを作る。後者は診断行の生成・標準ホスト組成を証明しない。 `Program.cs:75–102`、`VisionReceiverProfileSwitchObserver.cs:20–22`、`DiagnosticsSampleCaptureLoop.cs:30–39` では現行組成が異なる。 `TrackerCaptureOnSessionSnapshotContractTests.cs:180–239` は alignment writer を直接生成し、CaptureRenderSnapshot / CaptureDiagnosticsEntry を呼ぶ部品試験である。
- 必要修正: 現行生成物、記録情報上の参照、旧形式・既存部品試験を分離し、DC-03 / DC-04 の試験対応表に生成元と証明限界を明記する。DC-15 の対応記録の読取契約と現行ホストの生成を区別する。未実施の組成試験計画は現行成果物に限定する。コードや旧形式・試験コードは変更しない。
- disposition: `addressed`。限定閉鎖対象は新固定HEAD。

#### 限定閉鎖の確認結果

修正版対象文書の関連記述の全出現（122–133、178–188、200–216、251–273、283–305、311–341、352–362、379–391、413–430行ほか）と、前回の直接依存・実在試験を照合した。

| 必須修正 | 閉鎖根拠 |
| --- | --- |
| 現行生成物と旧形式 | 現行4成果物（視覚パケット本体、記録情報、診断標本、追跡受信有効時の追跡パケット状態記録）の生成経路を分離。相対パスは生成物の存在を意味せず、旧診断ログ、描画記録、対応記録の生成は要件外。 `Program.cs:80,95–132`、`VisionReceiverService.cs:117–120`、`VisionPacketCaptureSession.cs:67–94,179–214`、`DiagnosticsSampleLog.cs:260–295,342–360`、`TrackerConnectionLibSnapshotRecorder.cs:16–45` に一致。 |
| DC-03 / DC-04 | 試験専用 observer の生成を明記し、追跡記録・対応記録は旧部品組成試験では未作成・記録数0を確認するだけと分離。 `VisionPacketCaptureTests.Capture_WhenEnabled_WritesDiagnosticsSampleSidecarMetadataAndRecords` は診断標本・相対パス・作成状態・記録数2を検査。 alignment writer の直接入力によるファイル存在・件数・関連付けの確認と標準ホストの生成検証を区別。 |
| DC-15 と本文 | 選択時点の既存対応を優先し、過去の対応候補もなければ受信時刻索引から同じ表示元の選択時点以前の最新状態を選ぶ。受信時刻が同じ場合の最新受信索引の順位は保存順の位置番号が大きいもの。未来の候補で代用しない。 `TrackerDiagnosticsComparisonViewStateReader.cs:507–519,662–700,755–797,1485–1547` と整合。 |
| DC-15の試験 | `TrackerDiagnosticsComparisonViewStateTests.LoadFieldSourceFrame_WithSavedAlignment_UsesExternalSnapshotWhenDataTimestampRangesDoNotOverlap` は保存済み対応の読み取り。 `LoadFieldSourceFrame_WithSelectedReplayTimelineWithoutAlignment_UsesLatestBeforeSnapshotByReceivedAt` は対応なしで40msに対する20ms・3101を選択。 `Load_WithSelectedReplayTimeline_WhenOnlyFutureSourceSnapshotExists_ReturnsMissingWithoutFutureFallback` は対応ありの試験データで対象の未来候補を採用せず NoCandidateSnapshot / CandidateMissing を返す。 |
| 現行組成の試験計画 | 416、430行の計画は現行4成果物と対応記録なしの読戻しに限定し、未実施と明記。コード照合や部品試験合格を実組成試験の成功としない。 |
| 付随する記録・閲覧の契約 | 記録開始は最初の視覚・追跡入力又は診断標本の採取。CLI の trackerSnapshot と旧診断行を使う trackerComparison を区別（`CaptureReplayRunner.cs:148–175`、`TrackerSnapshotReplayReader.cs:106–155`）。フィールド形状はキャプチャー本体優先、既存描画記録は補助（`Diagnostics.razor.cs:632–638`）。 |

通常レビュー R187-01〜07 の閉鎖記録は当時の判断として維持する。独立指摘は IFR187-01 として区別し、通常レビューの重要度や歴史的結果を書き換えない。

## 4. レビュー範囲・確認済み証拠

初回の固定版で15ファイルを GitHub API から取得し、内容と Git blob SHA の一致を確認した。作業木は基点 SHA であり、基点と固定版の差分にコード・テスト・設定変更がないことを確認して直接依存を照合した。限定閉鎖では修正後の対象文書、通常報告、前回対象との差分、関連図・他文書の不変性を確認した。最終固定版は基点から設計・図・通常報告に限定されている。

| 必須評価観点 | 最終 disposition と証拠 |
| --- | --- |
| 要件・設計書テンプレート・責務境界 | checked_no_finding。初回 checked_finding IFR187-01 は限定閉鎖済み |
| 視覚直接受信・追跡受信・状態保持・ライブ表示 | checked_no_finding。VisionReceiverService、VisionLiveDisplaySnapshotProvider、Home、型初期値10006と同梱設定10020、視覚／追跡UDP10020／11010の区別 |
| 診断閲覧、失敗分岐、MCAPとCaptureOn | checked_no_finding。TrackerDiagnosticsLogReader、Diagnostics。完成MCAPの独立閲覧、途中ファイル除外、保存元ごとの障害分離、最大10,000件。旧形式を現行生成へ戻さない |
| 比較準備・HTTP・数値差分 | checked_no_finding。TrackerComparisonReadiness、DebugHostHealthEndpoints、TrackerDifferenceSnapshotEvaluator、TrackerDifferenceCalculator と対応試験。5秒境界・未来受信・識別子競合、コンテナ診断とPairsの分離、ロボット欠落とボール候補の例 |
| 直接依存・API・設定・ワークフロー・範囲 | checked_no_finding。挙動変更なし、#184 / #178 と分離 |
| 受け入れ条件と試験の対応 | checked_no_finding。初回 checked_finding IFR187-01 は限定閉鎖済み。既存の単体・部品試験と未実施の実組成試験を区別 |
| 図の静的表示・埋め込みモデル・リンク | checked_no_finding。以下の個別証拠 |
| 図のモデル再描画・実アプリ編集往復 | held。CLI 不在 |
| 文書検査 | held。今回差分の新規違反0、担当外段落の既存20/38は残存 |
| 固定HEADのCI | checked_no_finding。46175037644 成功、実行範囲は次節 |
| 報告・追跡の正確さ | checked_no_finding。通常報告、初回判定と限定閉鎖の履歴を分離。PR本文の図数5枚は10枚へのメタデータ同期事項 |
| 回帰・保守性 | checked_no_finding。図・コード・設定・他文書の不変、旧契約維持 |
| 実組成・実機・試合 | held。下記のとおり未実施 |
| 新規実装のセキュリティ変更 | not_applicable。実行コード等の差分なし |

適用範囲の判定を阻害する未探索の必須評価項目はない。未検証の試験・受け入れ・編集アプリは明示的に持ち越しており、実施していない範囲の成功を推定しない。

### 図の検証

前回の独立全域レビューでは、各図を Inkscape により原寸と幅360px（それぞれ別実行）で静的 PNG 描画し、全20描画成功。原寸の幅が360pxのため生成画像も一致した。日本語文字、識別子、切れ、配線、ページ境界を目視確認した。XML解析により、埋め込みモデルと静的描画の頂点寸法・ラベル・52接続の始点と終点・矢印方向を照合した。外部画像参照なし。

| 図（Tracker/Design/ 配下） | 寸法 | 頂点／接続 | 静的描画 |
| --- | --- | --- | --- |
| DebugHost/debughost-overview.dio.svg | 360×400 | 6／5 | success |
| DebugHost/debughost-output.dio.svg | 360×425 | 8／4 | success |
| DebugHost/diagnostics-list.dio.svg | 360×460 | 6／6 | success |
| DebugHost/diagnostics-read.dio.svg | 360×390 | 6／5 | success |
| DebugHost/diagnostics-alignment.dio.svg | 360×504 | 8／7 | success |
| DebugHost/raw-vision-receive.dio.svg | 360×376 | 5／5 | success |
| DebugHost/raw-vision-display.dio.svg | 360×330 | 4／3 | success |
| Testing/debughost-comparison-overview.dio.svg | 360×300 | 6／4 | success |
| Testing/debughost-comparison-readiness.dio.svg | 360×512 | 7／6 | success |
| Testing/debughost-comparison-health.dio.svg | 360×376 | 5／5 | success |

初回の43相対リンク参照は欠落なし。今回の固定版でも報告保存前に4文書の46相対リンク参照を確認し欠落なし。 `git diff --check <base> <reviewed_implementation_head>` は終了値0。

限定閉鎖・報告保存では図の変更がなく、原寸・360pxの再描画は繰り返していない。**Draw.io の CLI は存在せず、アプリ自身のモデル再描画・編集・保存・再オープンの往復は未実施・未検証**。静的表示と埋め込みXMLの確認を、編集アプリによる実証に代用しない。

### 文書検査の区別

初回独立レビュー時は固定版4文書と基点を別々に取得し、一時ディレクトリで同じ既存検査環境を利用した。 `npm run lint:md:text -- --files <4文書>` は終了値0、`lint:md:spell` は終了値1（20件）、`lint:md:whitelist` は終了値1（38件）。基点は CSpell 100件、Sudachi 653件（200件出力・453件省略）。

残る全違反は比較設計44行目の担当外RuntimeHost診断識別情報段落に集中。基点46行目とバイト単位で同一。段落文字列 SHA-256 は `3169691b658909ad4ed88d5b75a2f5f822821dd00208b7e9bc8f64710e3a4c8c`。CSpell 20件は行番号差を除き一致、Sudachi は段落だけの stdin 検査も基点・対象各38件で診断出力一致。

修正対象文書の textlint / CSpell / Sudachi は通常修正確認報告上すべて違反0、終了値0。限定閉鎖では同報告を根拠として差分と比較設計の不変性を確認し、ファイル生成を伴う重複検査は実施していない。今回差分の新規違反は0で、担当外不変段落の修正を #187 の必須範囲へ広げない。**全体の検査は未通過であり、既存20/38の免除・正式例外は未承認、合格扱いもしない。** 設定・許可語は変更していない。

## 5. 自動CI（HEAD別の履歴）

CI は自動 `pull_request` 実行。親からの提示・通常報告・GitHub の取得結果を区別し、異なる版の成功を転用しない。

| 版（SHA略） | 自動CI | 結論 |
| --- | --- | --- |
| a8ba21b | [46168711477](https://github.com/ibis-ssl/Duck/actions/runs/46168711477) | success（通常報告上の記録） |
| a687af3 | [46170003106](https://github.com/ibis-ssl/Duck/actions/runs/46170003106) | success（通常報告上の記録） |
| fecda01 | [46170724760](https://github.com/ibis-ssl/Duck/actions/runs/46170724760) | failure |
| f852aca | [46171339108](https://github.com/ibis-ssl/Duck/actions/runs/46171339108) | failure |
| 15e0c7d | [46171947399](https://github.com/ibis-ssl/Duck/actions/runs/46171947399) | success（初回独立レビュー対象） |
| d9abace | [46173660200](https://github.com/ibis-ssl/Duck/actions/runs/46173660200) | success |
| 32f16e0 | [46174316104](https://github.com/ibis-ssl/Duck/actions/runs/46174316104) | success（最終技術版） |
| f1a90f2 | [46175037644](https://github.com/ibis-ssl/Duck/actions/runs/46175037644) | completed / success（最終固定版） |

初回独立レビュー対象の test job 141062107851、最終技術版の test job 141069466580、最終固定版の test job 141071693210 の各ログで、通常試験1635成功、0失敗、4スキップ、合計1639を確認した。最終固定版の成果物 ID は `15274504528`（Issue81 runtime bundle、artifact metadata の head_sha は固定HEAD）。bundle のファイル名に含まれる PR マージ用 SHA を reviewed_implementation_head と混同しない。

最終固定版の実行範囲:

| ジョブ・ステップ | 結果 |
| --- | --- |
| test (141071693210) | success |
| CM4 transport native build/test | success |
| AutoRef game-log activation agent build | success |
| Run dotnet test | success、1635成功／4スキップ |
| desktop acceptance policy without Docker | success |
| match recording preservation composition without Docker | success |
| Linux application publish outputs | success |
| verified Issue81 runtime inputs upload | success |
| ASPIRE-NET-002 Linux packet flow (141071694618) | skipped |
| ASPIRE full-stack Linux acceptance (141072699340) | skipped |

最終固定版の自動実行は限定確認開始時 in_progress であり、その後に completed / success とログを確認した。二つの試合関連ジョブの合格や実行を主張しない。CIでの Docker なし組成検査を、今回の現行CaptureOn実組成計画・実機検証に代用しない。

### 過去の失敗診断

- 46170724760: `fecda01c5c12b88ddb919e8fb1f75f672d580745`、test job 141058325485、成功1634、失敗1、スキップ4。 `SimulatorInitialSetupResponseTests.CompletingInitialSetupWaitsForBoundedResponseDeadlineInsteadOfCancelingReceive` 62行目で待機時間条件の Assert.True が失敗。診断収集と失敗成果物アップロードは成功。同じ62行目のクラウド再現は親担当からの検証証拠であり、本独立担当が再試験した結果ではない。
- 46171339108: `f852acacf869efed3d3c43f2940765572de13489`、test job 141060217858、成功1634、失敗1、スキップ4。 `DockerContainerWrapperLifecycleTests.LogFollowerKillExitRaceStillCleansContainerAndReturnsFailure` の期限超過（1061／1016／621行目）。診断収集と失敗成果物アップロードは成功。焦点再現しなかったことは親の証拠である。

両事象は別の既存試験であり、本PRの差分は試験と関連実装に及ばない。根本原因は確定していない。固定版CI成功で過去の失敗を取り消さず、解消済み・一過性とは断定しない。手動CI、追加試験実行は行っていない。

## 6. 持ち越し、残存リスク

| 項目 | 状態 / 理由 | 判定への影響 |
| --- | --- | --- |
| CSpell20件 / Sudachi38件 | 担当外RuntimeHost不変段落。既存違反。正式例外未承認。文書検査全体は未通過 | held。差分の技術判定と文書検査ゲートを区別し、親の判断事項として残す |
| Draw.io 実アプリのモデル再描画・編集往復 | CLI 不在。静的描画と埋め込みモデルの照合のみ実施 | held。アプリによる検証未実施 |
| 現行ホストの同一CaptureOnで4成果物を生成・読戻す実組成 | 明記された未実施試験計画 | held。設計証拠対実動作の境界 |
| フル試合・Windows実機・実画面操作 | 未実施。CI上の2試合関連ジョブも skipped | held。実運用受け入れではない |
| 以前のCI失敗2件 | 個々の失敗・再現状況を保持。原因未確定 | held。新固定版成功は履歴の取り消しではない |
| 固定役割の比較選択など既存の設計意図 | 実画面で確認したとは扱わない。現行Homeの候補生成は動的 | held。既存の設計・受け入れ条件として保持 |
| PR本文の図数5枚 | 実際は10枚。通常報告にも記載済み | 親が扱うメタデータの同期事項。今回はPR本文を変更しない |
| MCAP節の文中参照ラベル | 隣接する閲覧図への非必須な表記差 | 必須不備ではない。今回新たな修正を求めない |

本判定は以上の適用範囲内の技術レビューの合格であり、未検証条件の実施、未承認例外の承認、既存語彙違反の解消、マージ判断を含まない。

## 7. 予約・報告 attestation と公開後の検証境界

初回レビュー前の既存予約をそのまま利用する。

- reservation_owner: `review-enforcer`
- reservation_identity: `duck-187-pr193-20261128175110`
- reserved_at: `2026-11-28T17:51:10.693Z`
- reservation_state（凍結・レビュー段階）: `metadata_only`
- reserved_report_path: `reports/issue-187-independent-final-review-20261128175110.md`
- report_persistence_mode: `deferred_attestation`、persistence: `report_attestation_commit`
- frozen technical_head / administrative_parent: `f1a90f2f415606c1a32879ec590d6b816f4e9667`
- pre-persistence: `commit_pending`

予約時、初回独立対象、限定閉鎖後の新固定HEADおよび報告保存開始時に、予約パスが未作成であることを GitHub API の404で確認した。新固定版のローカルGitツリーでもパス未存在。報告保存開始時点でリモートPR HEADと既存ブランチHEADが同じ固定版であることを確認した。新しい環境では Duck と CodexSkill の origin/main を取得してHEADと作業木を確認し、指定固定版の別作業木を用いた（原作業木のブランチ切替・上書きなし）。既存予約の再作成や別の報告ファイルは行わない。

本報告を最初に保存する単一の管理上の attestation コミットは、第一親が reviewed_implementation_head の完全SHAであること、差分が **予約されたこの報告1パスの追加のみ** であること、実行ファイル、Skill、設計、設定、ワークフロー、追跡、フィードバック、ハンドオフ、その他の報告・製品ファイルを変更しないことを条件とする。

実際の報告コミット SHA は作成・差分検証後に外部の親への報告へ記録し、自己参照しない。通常 push 後の正確な報告コミット HEAD の自動CIは別の結果として取得する。本報告では未発生のCIを成功扱いしない。報告コミット以降の追加Gitコミットは認めず、後続コミットがある場合は新たな適切なレビューライフサイクルを経るまで完了判定を無効とする。

**最終結論：IFR187-01 閉鎖。必須指摘0件、固定HEADの技術判定 pass_with_held。** 本報告のみの管理上の attestation とその検証・通常 push を親から委任されており、PR本文、設計、コード、手動CI、再予約、実機、マージは権限範囲外である。
