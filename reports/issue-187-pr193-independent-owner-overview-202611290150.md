# Duck #187 / PR #193 本人指摘対応・案内図限定の独立確認報告

## 1. 対象と判定

- リポジトリ: `ibis-ssl/Duck`。Issue [#187](https://github.com/ibis-ssl/Duck/issues/187)（親課題 #185）、Draft PR [#193](https://github.com/ibis-ssl/Duck/pull/193)、branch: `docs/issue-187-debughost`、base ref: `main`。
- Issueの設計整理の基点: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 今回の本人指摘対応の起点: `67a5c5c1e83713bb4b3bf8b6ff945ed909338c62`（図再整理の旧報告attestation）。
- reviewed_implementation_head: `ca9d480ecbe5e5a8c4a053cfba15442501b3c68b`。
- **判定: 今回の案内図限定の適用範囲内で `pass_with_held`、必須指摘0件。** 親から通常再レビュー必須残件0との判断を受領し、同じ独立担当が本人指摘対応の限定差分を実コード、図、文書と照合した。今回の固定HEADの自動CI [46212383988](https://github.com/ibis-ssl/Duck/actions/runs/46212383988) は completed / success。
- 起点への以前の独立判定と証拠は履歴として保持し、今回の確認に転用した不変範囲と今回直接確認した差分を区別する。新規全域レビューや再委任は行っていない。
- この判定の対象は上記の reviewed_implementation_head の技術内容のみ。本報告は証拠を保持するための管理上の report attestation であり、報告自身のコミットを実装としてレビューしたこと、全検査通過、実機受け入れ、マージ許可を意味しない。

## 2. 本人指摘への対応範囲と差分

対象は、Duck 全体の中で DebugHost がどこに位置し、接続・処理・保存・診断表示のどの経路に関係するかを、4番号の案内図と詳細節へのリンクから辿れるようにする文書上の改善である。

起点から固定HEADまでは1コミット、4設計文書への追記（計77行）と新規案内図1件の5パス。

| パス | 変更内容 |
| --- | --- |
| `Tracker/Design/DebugHost/debug-host-cli-ui-detail-design.md` | Duck全体からDebugHostへの案内図、番号別の読む節、詳細節の入口・処理・出力を追加 |
| `Tracker/Design/DebugHost/debug-host-maintainability-design.md` | 正本の案内図への参照、入口・処理・出力を追加 |
| `Tracker/Design/DebugHost/raw-vision-viewer-plan.md` | 案内図参照と、受信・画面更新を含む詳細節の入口・処理・出力を追加 |
| `Tracker/Design/Testing/tracker-comparison-debug-design.md` | 案内図参照、比較準備・コンテナ受信診断などの入口・処理・出力を追加 |
| `Tracker/Design/DebugHost/debughost-guide.dio.svg` | 比較構成の全体案内（追加） |

既存13詳細図、旧設計契約、既存報告、コード、試験、設定、ワークフロー、追跡、許可語は今回差分に含まれない。旧起動単位MCAP図も履歴として保持する。通常の実装や録画・設定契約を二重編集しない。

関連PRの変更パスとハンクを読み取って確認した結果、#172 / PR #184 と同一文書1件を共有するが、#184の別設計へのリンク挿入と今回の案内追加ハンクは非重複。#177 / PR #178 との変更パス重複なし。#151の診断MCAPの実装契約は不変。PR本文の `Closes #187` はこの子課題のみを対象とし、#185を自動終了しない。

既存報告を変更しない。今回の固定版で以下のblobを照合済み。

- [旧独立最終レビュー報告](issue-187-independent-final-review-20261128175110.md): `bf8053a3cc04a554775ba1373de9a68baeee533d`
- [図再整理の独立最終レビュー・限定閉鎖報告](issue-187-independent-final-review-20261129002917.md): `d567ce3823858f753343e75a2501512cfaecc11b`

前回のIFR187-01 / 02 / 03の閉鎖、通常R187-01〜11の記録、既存保留事項を上書きしない。

## 3. 案内図4番号と実装・詳細節の整合

診断設計27–38行付近の案内図と番号表、他3文書の案内図へのリンク、各詳細節に追加した入口の説明を照合した。案内図は比較構成の接続と処理位置を示す役割の概念図であり、詳細図の代替ではない。黄は外部、緑は Duck 本体の Tracker.RuntimeHost、青は Tracker.DebugHost、灰色は保存データ。①〜④は**詳細節を参照する案内番号であり、順番に実行される処理ではない**と本文に明記している。

| 番号 | 入口、位置と出力 | 実コード・詳細節の根拠 |
| --- | --- | --- |
| ① 受信 | Simulator の SSL-Vision UDP10020 は Duck RuntimeHost／外部追跡器／DebugHostへ届き、Duckと外部の追跡出力は DebugHost の11010で受信する。視覚と外部追跡の保持先は別。比較構成では DebugHost 自身の追跡・UDP送信を無効とする。 | `Testing/Duck.Testing.AppHost/Program.cs:920–951,1150–1183,1218–1226`、`simulation_protocol_comparison.xml:132`、RuntimeHost appsettings の sim 送信11010、`VisionReceiverService.cs:117–132`、DebugHost Programの受信登録。案内表①から受信全体構成と視覚受信詳細に辿れる。 |
| ② 表示・準備判定 | Homeの画面更新周期で保存状態を確定して描画、比較できる場合に数値差。HTTP要求は独立して外部追跡状態の役割・鮮度・診断を判定しHTTP応答を返す。数値差の条件は詳細節内で双方が追跡結果である場合と明記。 | `Home.razor:348–356,696–715`、`VisionLiveDisplaySnapshotProvider.cs:36–48`、`VisionLiveComparisonViewState.cs:262–281`、DebugHost `Program.cs:158–164`、`DebugHostHealthEndpoints.cs:33–85`。案内表②からライブ表示、画面更新詳細、比較準備判定とそのコンテナ診断詳細へ辿れる。 |
| ③ 記録 | 視覚受信、追跡更新、独立した診断採取はそれぞれ有効時に記録し、現行の4成果物（本体、記録情報、追跡状態記録、診断標本）を保存。RuntimeHostとDebugHostの起動単位ログはホストごとに独立し、CaptureOnとは別。 | `VisionReceiverService.cs:117–122`、`VisionPacketCaptureWriter.cs:33–62`、`TrackerConnectionLibSnapshotRecorder.cs:33–45`、`TrackerPacketSnapshotLogWriter.cs:104–118,154–181`、`DiagnosticsSampleHostedService.cs:48–56`、`DiagnosticsSampleCaptureLoop.cs:30–39`。RuntimeHost `Program.cs:36–42`、DebugHost `Program.cs:168–173` と McapDiagnosticsHostRunner の起動単位終了処理。案内表③から3記録経路と起動単位MCAPに辿れる。 |
| ④ 閲覧・再生 | 記録の保存先のうち診断画面から参照可能なものを列挙し、画面を開く・記録を選ぶ入口から形式別に閲覧する。完成MCAPはログ閲覧のみ、CaptureOnは採取時点を選択して描画・比較再生する。 | `TrackerDiagnosticsLogReader.cs:63–85,99–138`、`Diagnostics.razor.cs:129–194,248–255` と既存の対応付け契約。案内表④から記録一覧、選択記録の読み取り、比較再生の対応付けへ辿れる。別実行体の CaptureReplay は本文から既存のCLI読取契約を参照する。 |

案内図の簡略な表現を、詳細節にある受理・拒否、比較可能条件、記録有効条件、ホスト正常停止から完成MCAPへの確定条件、参照可能な保存先の制約を緩和するものとは扱わない。旧IFR187-01の現行生成物・旧形式の区別と、旧IFR187-02 / 03の関数対応及びエラー時の形式別後続処理は保持されている。今回差分に明確な回帰なし。

## 4. 検証証拠・カバレッジ

固定HEADと起点の取得内容は GitHub から読み取り、一時ディレクトリのファイル9件をGit blob SHAと照合した。直接依存として基点のコード・設定を確認し、基点から固定HEADにコード差分がないことを確認した。今回の新規案内図と4文書の関連追記に検証を限定し、既存13詳細図は不変性と以前の検証証拠を利用した。

| 観点 | disposition |
| --- | --- |
| 本人指摘の全体案内、色の責務境界、4番号と参照先 | checked_no_finding |
| 各処理の入口・条件・出力、実コードとの照合 | checked_no_finding |
| 既存13詳細図および既存契約、旧指摘閉鎖からの回帰 | checked_no_finding |
| 図の静的表示、モデル、相対リンク | checked_no_finding |
| #184／#178、子課題と親課題への範囲影響 | checked_no_finding |
| 文書検査 | held。既存語彙違反が残る |
| 固定HEAD自動CI | checked_no_finding |
| 実アプリ編集往復、実組成、実機、試合 | held。未実施 |
| 新規コード・設定・セキュリティ変更 | not_applicable。文書と新規案内図のみ |

今回の限定範囲の必須指摘0件。新規必須指摘なし。適用範囲外の確認は保留し、既存の独立報告を書き換えない。

### 図の静的表示と埋め込みモデル

`debughost-guide.dio.svg` の固定HEADの blob SHA は `23b90755b1db98358c8ee4eba7f26e0a5a1bbec2`。Inkscapeで原寸と幅360pxを個別にPNG出力し、双方成功（360×1510）。一時プロファイルでも再実行し、画像が一致することを確認した。日本語、識別子、配線、枠・境界、文字切れを目視して重大な問題なし。

XML解析で24頂点（凡例、番号枠、処理・保存データを含む）・8接続のラベル、寸法、色、接続元・先を静的SVGと照合し一致した。既存13詳細図は変更なし。Draw.io実アプリによるモデル再描画・編集保存再オープンの往復は未実施であり、静的描画・モデルの照合で置き換えない。

案内追加の新規相対参照15（既存参照との重複を除く）について参照先ファイルと見出しを照合し欠落なし。保存前に固定コミット差分の `git diff --check` も成功。

### 文書検査

新旧の4文書を同じ検査構成で個別に再検査。

| 検査 | 結果 |
| --- | --- |
| `npm run lint:md:text -- --files <4文書>` | 新旧とも終了値0 |
| `lint:md:spell` | 新旧とも終了値1、CSpell 20件 |
| `lint:md:whitelist` | 新旧とも終了値1、Sudachi 38件 |

新旧の診断出力は同一。全違反は比較設計44行の担当外RuntimeHost診断識別情報の不変段落で、基点46行と完全一致（段落 SHA-256: `3169691b658909ad4ed88d5b75a2f5f822821dd00208b7e9bc8f64710e3a4c8c`）。新規違反0件。**文書検査全体は未通過で、既存20／38を免除・解消・合格扱いしない。正式例外は未承認。** 対象外段落や許可語の変更は今回の必須範囲へ広げない。

## 5. Exact HEAD の自動CI

- [46212383988](https://github.com/ibis-ssl/Duck/actions/runs/46212383988) は reviewed_implementation_head `ca9d480ecbe5e5a8c4a053cfba15442501b3c68b` に対応する `.NET tests`、run number 1424、completed / success。
- test job `141188748090` のログを取得し、1635成功、失敗0、4スキップ、合計1639を確認。
- CM4 transport native build/test、AutoRef game-log activation agent build、Dockerなしの desktop acceptance policy と match recording preservation composition、Linux発行出力検査、verified Issue81 runtime inputs upload は success。
- ASPIRE-NET-002 Linux packet flow（141188749651）と ASPIRE full-stack Linux acceptance（141189679727）は skipped。
- 成果物ID `15290750239`（Issue81 runtime bundle、artifact metadata の head_sha は固定HEAD）。ファイル名のマージ用SHAと技術判定対象を混同しない。

固定HEADの自動CIの実施範囲だけを成功証拠とする。過去の独立報告が保持するCI失敗とその再現状況は取り消さない。

## 6. 持ち越し・残存リスク

- 既存語彙違反 CSpell20／Sudachi38、全体検査未通過、正式例外未承認。
- Draw.io実アプリによる再描画と編集往復は未実施。
- 実ホストの同一CaptureOnでの4成果物生成・読戻し組成試験、Windows実機・実画面操作、フル試合は未実施。スキップ4件とAspire 2ジョブを合格扱いしない。
- PR本文の旧独立証拠・旧CI参照は親によるメタデータ同期事項であり、今回のHEADの証拠と区別。本報告でPR本文を変更しない。
- 当該範囲の判定は文書・図の技術確認であり、保留条件の解消やマージ判断を意味しない。

## 7. 予約と証拠保存

- reservation_identity: `duck-187-pr193-202611290150`（親が指定した既存予約）
- reserved_report_path: `reports/issue-187-pr193-independent-owner-overview-202611290150.md`
- reservation_state（保存前）: `metadata_only`
- persistence: `report_attestation_commit`（今回の限定確認）
- reviewed_implementation_head / administrative_parent: `ca9d480ecbe5e5a8c4a053cfba15442501b3c68b`
- pre-persistence: `commit_pending`

予約の詳細な生成時刻の証拠は親所管とし、本担当から推定しない。保存開始時にGitHub API 404および固定版のGitツリーで予約パス未作成を確認した。PR HEAD、既存リモートブランチHEADは指定版に一致。Duck と CodexSkill の origin/main を取得し、元作業木を変更せず指定固定版の別作業木を作成した。mainの新しい先端は本固定版へ統合しない。

今回の管理上の報告コミットは指定の第一親の直後に、この予約パス1件だけを追加する単一コミットとする。既存文書、旧証拠、PR本文、他のファイルは変更しない。通常push後にリモート公開HEAD、第一親、唯一の差分パス、同HEADに対する自然起動の自動CIを取得し、親へ外部記録として返す。本報告自身の将来SHAや未完了CIの成功を本文に記録しない。報告後に別のGitコミットを追加した場合は、適切なレビューライフサイクルなしに完了判定を引き継がない。

**結論: 本人指摘対応の案内図限定の独立確認は `pass_with_held`、必須指摘0件。** 他文書・旧証拠・コード・設定・PR本文の変更、手動CI、マージは実施しない。
