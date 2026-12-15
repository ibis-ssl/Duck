# Duck #191 詳細図の実装対応・通常再確認報告

## 対象と判定

**今回の図に関する通常再確認: 必須指摘解消、残件0件。**

- Issue [#191](https://github.com/ibis-ssl/Duck/issues/191)、Draft PR [#195](https://github.com/ibis-ssl/Duck/pull/195)。
- 対象ブランチ: `docs/issue-191-tracker-tests`、base: `main`。作業の基点は `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`、報告時点で取得した origin/main は `85b5d7dd54eaed01b2b3421b88394ffba9081213`。今回の再確認対象は固定HEADであり、baseの更新・統合は行わない。
- 新基準適用前の公開HEAD: `ef410b438601cc84c6d9d2150108fc8cd754d32b`。
- 詳細図への実装対応追加: `49d72cf94eef7db713fb83cb4ae7601f0b568ed2`。
- 今回の通常再確認対象: `3657f056c2e3681f286581a0686bb0ec5a839ace`。保存開始時ローカルHEAD、PR HEAD一致、作業木clean。
- 判定の出典: 親から受領した今回の通常再確認結果、対象コミットの差分、修正時の図・文書検証結果。本報告は通常再確認の保存であり、新しいレビューや独立最終レビューの判定ではない。レビュアーの個人名・実行時モデルは引継ぎに含まれないため補わない。

## 指摘と修正内容

CodexSkill [450cf987 の設計書基準](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/SKILL.md) と本人補足に基づき、全体図は構成・役割の説明として保持し、詳細図に実装関数と図直下の対応表を付けた。定義は Duck の固定基点コミットにリンクし、実装のない状態・条件・結果に架空の関数名を付けない。移動と審判監視を同じ図に残す理由は、共通期限内の並行処理と再開・失敗条件の比較である。

通常レビューの必須指摘1件は、入力例詳細図と直下表の処理順が実テストと一致しない点であった。[TrackerEngineBufferingContractTests.cs の33–53行](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L33-L53) では、1.0秒を入力してsecondResultを取得し、3.0秒を入力してflushResultを取得した後、両方を順に断言する。図と直下表も2.0秒、1.0秒、3.0秒の入力後、1.0秒、2.0秒の確定結果を検証する順に修正した。

| 指摘 | 修正・確認結果 | 状態 |
| --- | --- | --- |
| 入力例の呼び出し・断言順が実装と不一致 | 1.0秒の入力後に3.0秒の入力を行い、その後にAssert.Single・Assert.Equal、最後にAssert.Equalを行う順序へ修正。静的SVG、埋め込みモデル、図直下の表を一致させた。 | 解消、必須残件0件 |

## 対象差分と検証

| 対象 | 確認結果 |
| --- | --- |
| [保守性詳細設計](../Tracker/Design/Core/tracker-test-maintainability-detail-design.md)・[入力例詳細図](../Tracker/Design/Core/tracker-tests-buffering-detail.dio.svg) | 最終修正3657f05で変更した2点のみ。静的SVGと埋め込みモデルの7ブロック6矢印、表の順序・関数名が一致。原寸400×728 px、幅360×655 pxの静的描画・目視確認済み。対象文書のtextlint、cspell、whitelist、git diff --check成功。 |
| [全体受入試験設計](../Tracker/Design/Testing/aspire-fullstack-fixture-stability-design.md)・[移動・比較判定詳細図](../Tracker/Design/Testing/tracker-tests-fullstack-motion-detail.dio.svg) | 49d72cfの実装対応検証を保持（原寸560×1118/360×719 px、18頂点21辺、ラベル・形状・経由点・対応表一致）。3657f05で変更なし。 |
| 構成・責務の全体図、既存報告、製品・試験・設定 | 変更なし。 |

49d72cf時点の2詳細図・2文書のリンク確認は固定定義26件、相対・文書内33件。今回は指摘に限定した静的・モデル・表の照合と対象文書検査であり、既存試験の再実行ではない。CodexSkill 450cf987のreport-output-manager、work-context-manager、report-writerと命名規則に従い、通常報告として保存する。

## 自動CIと別件の試験失敗

対象HEADの [自動CI 46205000432](https://github.com/ibis-ssl/Duck/actions/runs/46205000432) はレビュー時進行中だった。報告作成時に再照会し、headShaが3657f056c2e3681f286581a0686bb0ec5a839aceと一致、completed/successと確認した。標準testはsuccess、ASPIRE-NET-002 Linux packet flowとASPIRE full-stack Linux acceptanceはskipped。

旧実行に関する事実は今回の図の指摘と区別する。

- [旧CI 46187531632](https://github.com/ibis-ssl/Duck/actions/runs/46187531632)（02e912e）は失敗。DockerContainerWrapperLifecycleTests.LogFollowerReapTimeoutReturnsFailureAndStillCleansContainerの595行目、期待値1・実値0。1634成功、1失敗、4スキップ。
- [旧CI 46204532536](https://github.com/ibis-ssl/Duck/actions/runs/46204532536)（49d72cf）は失敗。今回ログで確認した失敗はSimulatorInitialSetupResponseTests.CompletingInitialSetupWaitsForBoundedResponseDeadlineInsteadOfCancelingReceive、期待値True・実値False。1634成功、1失敗、4スキップ。Docker終了試験の失敗とは別の実行・試験である。
- 今回の図と文書だけの変更で製品・試験コードを修正していない。旧失敗の原因や恒久的解消はこの報告で断定しない。

## 保留事項・記録の保存

- Draw.ioアプリによる再描画・編集往復はCLI未導入のため未確認。独立SVG静的描画・埋め込みモデル検査とは区別する。
- 実機、Aspire全体受入、追加検証計画の実行は未確認。CIのskippedを成功としない。
- 通常再確認の必須残件は0件。独立レビューの予約・報告・判定は対象外。
- 通常報告パス: `reports/issue-191-diagram-trace-normal-review-20261129001243.md`。technical_headは3657f056c2e3681f286581a0686bb0ec5a839ace、commit_pending、push_pending。公開HEADと新自動CIは外部で返す。報告自身のSHAは技術判定対象ではない。
- 本報告1点だけを新規追加して既存非mainブランチへ通常pushする。旧報告、図、製品、試験に触れず、手動CI・マージは行わない。
