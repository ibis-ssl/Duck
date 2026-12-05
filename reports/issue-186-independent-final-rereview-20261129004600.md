# Duck #186 / PR #192 独立再レビュー報告

## 対象・判定

- Issue: [#186](https://github.com/ibis-ssl/Duck/issues/186)（正式な親課題 [#185](https://github.com/ibis-ssl/Duck/issues/185)）。
- Draft PR: [#192](https://github.com/ibis-ssl/Duck/pull/192)、ブランチ `docs/issue-186-tracker-core`、base `main`。
- 分岐基点: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 旧独立最終レビュー対象: `04d68e18c2f366a05798e3aab52ed9463feb4bc4`。
- 旧独立最終レビュー報告証跡: `6f161daa692ec03e1ef593ec6b22c8348115fbf1`。
- 今回の設計レビュー対象（reviewed_design_head / reviewed_implementation_head）: `84018980102ba04fe04979a1c270fde4a36f68c2`。
- レビュー時の公開 HEAD、今回の報告を追加する管理上の親（administrative_parent）: `4f18ff53dc008607c8a94f493a3d7688ba2b0026`。
- 文書・設計の判定: **pass_with_held**（必須指摘0件）。
- 公開 HEAD の CI 判定: **failure**。PR 全体の検証完了とは判定しない。

この報告は上記4f18ff53の時点で実施した独立再レビューの正式な保存記録である。設計判定と公開 HEAD の CI 失敗を分けて記録し、報告コミットを新しい技術レビュー対象とはみなさない。旧独立最終レビューの判定は `04d68e18c2f366a05798e3aab52ed9463feb4bc4` に限り有効な歴史的証拠として保持し、今回の設計変更へ流用しない。旧報告ファイルは変更しない。

## 目的・権威ある要求・独立性

[#186](https://github.com/ibis-ssl/Duck/issues/186) の設計整備の範囲内で、詳細図中の処理名と実在する関数名、図直下の対応表、固定コミットでの定義行、既存の分岐・反復・具体例と可読性を確認する。製品コード、挙動、設定、既存試験、ワークフローは変更しない。#184 の設定変更設計は範囲外。

Duck の AGENTS.md と CodexSkill 最新 origin/main `450cf987fb0954025299758a45eabd838643ee05` の [design-doc-maintainer](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/SKILL.md)、[設計書テンプレート](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/references/design-document-template.md)、[review-worker](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/review-worker/SKILL.md) の関数対応規則、既読の [review-enforcer](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/review-enforcer/SKILL.md) と [drawio-diagrams](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/drawio-diagrams/SKILL.md) に照合した。今回追加された規則は実在する関数の定義参照、図と表での対応、それらの可読性を求める。

旧独立最終レビューを実施した同じ独立担当が、旧報告後の追加設計差分と CI を対象に独立照合を実施した。今回の実装・修正および通常レビューには関与していない。親担当の指定モデル・推論強度は GPT-6.2 Sol High。実際に適用されたランタイム値の独立確認証拠はなく、指定を適用実績としては扱わない。

## 差分および追跡の確認

旧証跡から今回の設計対象までの2コミットは設計書2件、図2件のみの変更。

| パス | 扱い |
| --- | --- |
| `Tracker/Design/Core/tracker-core-engine-detail-design.md` | 対応表と説明を追加 |
| `Tracker/Design/Core/tracker-architecture-plan.md` | 公式形式への変換例の対応表と範囲説明を追加 |
| `Tracker/Design/Core/tracker-engine-update.dio.svg` | 処理ラベルに実在する関数名を併記 |
| `Tracker/Design/Core/tracker-packet-conversion.dio.svg` | 具体例を維持して生成器の関数名を併記 |

設計 HEAD `84018980102ba04fe04979a1c270fde4a36f68c2` から公開 HEAD `4f18ff53dc008607c8a94f493a3d7688ba2b0026` までの差分は、通常レビュー報告 [issue-186-pr192-function-mapping-normal-review-20261129001410.md](https://github.com/ibis-ssl/Duck/blob/4f18ff53dc008607c8a94f493a3d7688ba2b0026/reports/issue-186-pr192-function-mapping-normal-review-20261129001410.md) の追加だけである。通常再レビューは必須指摘0件となった記録を保持する。

旧[独立最終レビュー報告](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/reports/issue-186-independent-final-review-20261128163119.md) とその他の旧証跡、製品コード、設定、テストコード、ワークフロー、全体図、時系列境界例、履歴、進捗管理は変更されていない。今回の追加設計差分は #184 の設定プロファイル切り替え節と重複しない。closingIssuesReferences は #186 のみで、親 #185 は自動終了対象ではない。

レビュー時に取得した origin/main は `85b5d7dd54eaed01b2b3421b88394ffba9081213`、PR の分岐基点は上記6cfdd69のままである。本報告は指定差分の独立照合であり、最新 main へ統合した結果の検証を主張するものではない。

## 独立レビューの証拠

### 実在する関数名と図直下の固定参照

[更新詳細図直下の表 L31–51](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-core-engine-detail-design.md#L31-L51)、[変換例直下の表 L546–550](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-architecture-plan.md#L546-L550) の参照を独立に抽出した。更新詳細21箇所、変換例1箇所、計22箇所が旧証跡コミット `6f161daa692ec03e1ef593ec6b22c8348115fbf1` の次の実在する関数定義を指していた。同じパスのソース内容は公開 HEAD でも一致した。

| 関数の実装 | 固定定義行 |
| --- | --- |
| TrackerEngine.Update | [TrackerEngine.cs L40](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) |
| ClearPendingStateAndAdvanceLateCutoff | [FrameCommit.cs L64](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L64) |
| CreateGeometrySnapshot | [Geometry.cs L31](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/Geometry.cs#L31) |
| ShouldResetForGeometryChange | [Geometry.cs L11](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/Geometry.cs#L11) |
| CreateBufferedDetection | [DetectionBuffer.cs L11](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L11) |
| SelectEventTimeSeconds | [DetectionBuffer.cs L44](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L44) |
| FlushCommittedFrames | [FrameCommit.cs L11](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11) |
| BuildDetectionGroups | [DetectionBuffer.cs L52](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L52) |
| CommitGroup | [FrameCommit.cs L101](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101) |
| TrackerPacketGenerator.Generate | [TrackerPacketGenerator.cs L39](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L39) |

実装対応表は各図の直下に配置されている。BuildDetectionGroups の表は既に並べ替えられた観測を統合時間幅でグループ化することを記し、実際の並べ替えが FlushCommittedFrames で行われるコードと整合する。変換図は単位変換の数値例であって、ボール・ロボット・キックの個別関数の呼び出し順を示すものではないことも明示している。

### 分岐・反復と具体例の維持

更新詳細図の形状なし、検出なしの分離、初期化判定、遅延破棄、確定対象0件経路を実描画で確認した。各組の WorldFrameCommitted（1件）、条件付き KickDetected、ContactChanged、BallLeftField の順序と次の組への反復を維持した。これは旧独立レビューで閉鎖した部分の回帰がないことを、今回の変更範囲内で確認したものである。

変換図は以下の具体例を保持する。

- 12,500,000,000 ns → 12.5 s
- (1200, -3400, 150) mm → (1.2, -3.4, 0.15) m
- (2500, -1250, 300) mm/s → (2.5, -1.25, 0.3) m/s

[生成処理 L39–65](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L39-L65)、[変換関数 L209–217](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L209-L217)、[既存の単位変換テスト L86–114](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Tests/Contracts/TrackerPacketGeneratorContractTests.cs#L86-L114) の入力と assertion に一致する。実測結果ではなく、設計例である。

### 実表示・編集モデルの検証

レビュー時の公開 HEAD の図を git show で一時領域へ取得した。公開 HEAD は通常報告のみを追加したため、この2図の内容は設計レビュー対象と同一。Inkscape によって下記の4画像を実際に描画・目視確認した。

| 図 | 原寸 | 幅360px | 結果 |
| --- | --- | --- | --- |
| 更新詳細図 | 720×4540 | 360×2270 | 両描画終了コード0。関数名・文字・分岐と反復を判読できる |
| 公式形式への変換例 | 720×664 | 360×332 | 両描画終了コード0。数値例・関数名・矢印を判読できる |

```bash
inkscape <diagram.svg> --export-filename=<native.png>
inkscape <diagram.svg> --export-width=360 --export-filename=<360.png>
```

旧図の埋め込み mxGraphModel と比較し、更新詳細図29頂点・35接続、変換図4頂点・2接続。辺の XML 定義と静的 SVG の折れ線（更新詳細35本、変換2本）が旧図と完全一致。セルIDの一意性、モデルと静的描画のラベル一致を確認。外部画像参照なし。重大な文字の欠け・重なりはなかった。

**Draw.io アプリ本体でのモデル再描画・編集保存・再読込の往復検証は未確認。** 今回も drawio コマンドを利用できず、アプリ内の動作・保存往復を静的表示と XML 検証の成功で代替しない。この未確認事項は持ち越す。

### 文書検査

Linux の Codex Cloud 上、Bash で /workspace/Duck の固定 SHA から一時コピーを作成し、既存依存を利用して対象2文書へ次の検査を実行した。元の作業木は変更していない。

```bash
npm run lint:md:text -- --files Tracker/Design/Core/tracker-architecture-plan.md Tracker/Design/Core/tracker-core-engine-detail-design.md
npm run lint:md:spell -- --files Tracker/Design/Core/tracker-architecture-plan.md Tracker/Design/Core/tracker-core-engine-detail-design.md
npm run lint:md:whitelist -- --files Tracker/Design/Core/tracker-architecture-plan.md Tracker/Design/Core/tracker-core-engine-detail-design.md
git diff --check 6f161daa692ec03e1ef593ec6b22c8348115fbf1 4f18ff53dc008607c8a94f493a3d7688ba2b0026
```

対象2文書の textlint、cspell、whitelist はすべて終了コード0、cspell 指摘0件。diff --check も成功。今回の追加差分限定の独立確認では全文書検査の再実行は行っていない。先行通常レビューの追跡済み32文書の cspell 既存違反542件・9ファイルは同報告の証拠として区別する。旧独立報告の53文書の既存違反は解消したとは扱わない。

検査用一時ファイルは削除済み。ローカル検査実行能力は local_execution_available。製品コード変更を含まないため、ローカルで製品試験を追加実行せず、下記の実際の自動 CI と試験ソースを検査証拠とする。

## HEAD ごとの自動 CI と失敗の扱い

| HEAD | 自動 pull_request CI | 結果 |
| --- | --- | --- |
| 設計対象 `84018980102ba04fe04979a1c270fde4a36f68c2` | [.NET tests #1399 / 46205127418](https://github.com/ibis-ssl/Duck/actions/runs/46205127418) | completed / **success**、attempt 1、2026-11-29T00:14:12Z |
| 公開 HEAD `4f18ff53dc008607c8a94f493a3d7688ba2b0026` | [.NET tests #1403 / 46205573619](https://github.com/ibis-ssl/Duck/actions/runs/46205573619) | completed / **failure**、attempt 1、2026-11-29T00:19:21Z |

いずれも head_sha と event を実際に照合した。設計対象の test ジョブ141165934531は success、Aspire Linux packet flow 141165935653 と full-stack acceptance 141166816851 は skipped。

公開 HEAD の [test job 141167363488](https://github.com/ibis-ssl/Duck/actions/runs/46205573619/job/141167363488) は failure。Run dotnet test ステップの失敗ログを取得し、以下の1件を特定した。

- Tracker.Tests.SimulatorInitialSetupResponseTests.CompletingInitialSetupWaitsForBoundedResponseDeadlineInsteadOfCancelingReceive
- [SimulatorInitialSetupResponseTests.cs L62](https://github.com/ibis-ssl/Duck/blob/4f18ff53dc008607c8a94f493a3d7688ba2b0026/Tracker/Tracker.Tests/SimulatorInitialSetupResponseTests.cs#L62): `Assert.True(DateTimeOffset.UtcNow - startedAt >= TimeSpan.FromMilliseconds(25));`
- Assert.True() Failure、Expected: True、Actual: False。
- Tracker.Tests.dll: Failed 1、Passed 1634、Skipped 4、Total 1639。
- 失敗診断収集と失敗 artifact のアップロードは success。artifact: dotnet-test-failure-46205573619-1（ID 15287815574）。

公開 HEAD の実通信・全体受け入れ試験（141167364555、141168134772）は skipped。test ジョブ内の後続 Linux publish 出力検査なども failure のため skipped。これらの成功は主張しない。

設計対象と公開 HEAD の差分は通常レビュー報告のみ。失敗試験と製品コードは今回の差分外である。**失敗原因は未確定であり、再実行で成功することも仮定しない。** 設計対象の CI 成功で公開 HEAD の失敗を上書きせず、現 PR の完了条件を未充足とする。既存試験の修正、手動起動、リトライは行っていない。

## 評価基準、持ち越し、判定

| 評価基準 | 評価 |
| --- | --- |
| 図と実在関数、対応表、固定参照の正確さ | checked_no_finding |
| 分岐、反復、変換例、変更箇所の読解性 | checked_no_finding |
| 変更範囲、旧文書証跡、実装・テスト非変更、#184との分離 | checked_no_finding |
| 対象文書個別検査、変更箇所の回帰 | checked_no_finding |
| 新たな製品API・設定・ワークフロー・秘密情報への影響 | not_applicable（変更なし） |
| Draw.io アプリ内の編集往復 | held |
| 旧全文書既存違反、実機・スキップされた Aspire 試験 | held |
| 設計対象に対応する CI | checked_no_finding（success） |
| 公開 HEAD に対応する CI | failure（文書判定とは別、原因未確定） |

今回の指定範囲において、**文書・設計の必須指摘0件**。旧正式報告の履歴は不変であり、過去の指摘の重要度は再分類していない。

持ち越しとして、Draw.io の編集往復、既存の全文書検査違反、既存テストの CI 失敗とスキップ試験、実機検証がある。PR 本文の検証記録は旧技術版63a6be4fのままであるため、最終的な証跡整理時には今回の対象と区別する必要がある。これらを解消済みと扱わず、今回は PR 本文更新を行わない。

## 報告保存の境界

親担当から kero による以下の既存予約を使用して独立再レビュー結果を保存するよう指示を受けた。

- reservation_identity: duck-186-pr192-20261129004600
- reserved_report_path: reports/issue-186-independent-final-rereview-20261129004600.md
- 予約済みファイルは公開・親 HEAD に存在しないことを確認した。再予約しない。

```yaml
report_type: independent_final_review_report
review_mode: independent_rereview
persistence_mode: repository_file
reviewed_design_head: 84018980102ba04fe04979a1c270fde4a36f68c2
reviewed_implementation_head: 84018980102ba04fe04979a1c270fde4a36f68c2
administrative_parent: 4f18ff53dc008607c8a94f493a3d7688ba2b0026
old_report_attestation_head: 6f161daa692ec03e1ef593ec6b22c8348115fbf1
design_verdict: pass_with_held
required_document_findings: 0
design_ci: success
reviewed_public_head_ci: failure
completion_state: held
verification_capability: local_execution_available
reservation_identity: duck-186-pr192-20261129004600
report_commit_state: commit_pending
report_push_state: push_pending
report_ci_wait_state: ci_wait_pending
```

この報告コミットは親4f18ff53の直後に指定報告1件のみを追加する管理上の記録であり、PR 全体の合格や完了を意味する passing attestation ではない。自身の SHA は作成後に外部で記録し、公開後の自動 CI の結果があれば正確な新 HEAD と対応させて別途記録する。製品・設計・既存報告・追跡・テスト・その他のファイルを変更しない。PR 本文・コメント更新、手動 CI、マージも行わない。
