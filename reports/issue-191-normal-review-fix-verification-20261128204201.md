# Duck #191 IFR191-01〜03 通常修正再確認報告

## 対象と判定

**通常再確認: `pass_with_held`。必須残件0件。**

- Issue [#191](https://github.com/ibis-ssl/Duck/issues/191)、Draft PR [#195](https://github.com/ibis-ssl/Duck/pull/195)。
- Branch `docs/issue-191-tracker-tests`、base `main`（`6cfdd691dd2cd3bbd0a042caf4da173e473313a0`）。
- 元の通常レビュー結果: [通常レビュー報告](issue-191-normal-review-20261128201014.md)、判定 `pass_with_held`（R191-01〜06解消）。
- 独立レビューで指摘を受けた公開HEAD: `175ea636fd2e4c39b983a91c0fd5288104a487dc`。
- 一括修正: `6d1539a1eb30e65dbffe72a0ab8508787caad015`。
- 最終通常再確認の対象HEAD: `02e912e6544cb56afc3db96e2dc253e8c337ed83`。報告作成開始時にローカルHEADとPR HEADの一致、作業木cleanを確認。

本報告は独立レビューで受領した3件の指摘を通常修正・再確認した結果の保存である。親から受領した判定、修正・検証記録を根拠とする。独立レビュアー自身の最終判定、独立レビューの予約・attestationではない。レビュアー名・実行時モデルは引継ぎにないため補わない。

## 指摘の解消

| ID | 重大度 | 当初の指摘と修正 | 通常再確認の結果 |
| --- | --- | --- | --- |
| IFR191-01 | 中・必須 | 起動済みAppHostの境界内にDuck、TIGERs、ER-Forceの比較入力とDebugHostの観測を示し、境界外の受入試験で移動・比較・最終審判を判定し、結果・診断を保存する構成にした。詳細図が全体図の判定処理に対応。 | closed。6d1539aの全体図・本文で解消、02e912eで図不変。 |
| IFR191-02 | 中・必須 | 通常開始では現行準備に対応するAPI、継続問題なしのREADY_AUTO、正常開始済みなら再送しない条件を明記。試合継続のハーフタイム優先、残時間ゼロの段階移行、UDP HALTとAPI Stopの不一致を区別。最後に4条件を既存試験の断言に対応付けた。開始済みの一般条件はMatchesUdpCommandであり、Kickoff/Runningは経路例とした。 | closed。02e912eの文書1点修正で解消。 |
| IFR191-03 | 中・必須 | 並行監視中のREFEREE_COUNTER_GAPを状態喪失による再開から分離。最終審判の再読結果における不連続も別分岐とし、command sourceの既存2試験と未実施の合成経路試験計画を区別した。 | closed。6d1539aの詳細図・本文で解消、02e912eで図不変。 |

### IFR191-02 の既存試験対応（最終修正）

| 条件 | 既存試験と断言 |
| --- | --- |
| 開始済みなら再送しない | [HttpLifecycleWaitsForFreshMatchedKickoffAndReadyAutoBeforeNormalStart](../Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L231-L249)。準備11、開始12、NormalStartを取得。送信操作はNextCommandのみ、ReadinessReadsは0。 |
| ハーフタイムの待機とNEXT_STAGE | [ContinueMatchUntilPostGameUsesFreshManualActionsAcrossBothNormalHalves](../Tracker/Tracker.Tests/RefereeDriverFixtureTests.cs#L313-L354)。残り5秒のHALTと残り-1秒のHALTを経て期待操作列とPostGameを断言。 |
| 残時間0の段階移行優先 | [ContinueMatchUsesOfferedNextStageAtRoundedZeroAndDoesNotChooseLaterKickoff](../Tracker/Tracker.Tests/RefereeDriverFixtureTests.cs#L806-L828)。次指令FORCE_STARTでもNextStageのみ、MaximumTimeReachedを断言。 |
| UDP HALTとAPI Stopの不一致 | [MatchesOnlyExplicitCommandAndPhasePairs](../Tracker/Tracker.Tests/GameControllerStateMappingTests.cs#L150-L188)。Stop/StopとUDP Haltの組はfalseであり、期待値をMatchesUdpCommandの結果と比較する。 |

4件はコード・断言の照合であり、今回の報告や最終修正で試験を実行したという意味ではない。

## 対象差分・検証

- 175ea636から対象02e912eまでの技術差分は、[全体受入試験設計](../Tracker/Design/Testing/aspire-fullstack-fixture-stability-design.md)、[全体接続図](../Tracker/Design/Testing/tracker-tests-fullstack-overview.dio.svg)、[移動詳細図](../Tracker/Design/Testing/tracker-tests-fullstack-motion-detail.dio.svg)の3点のみ。
- 6d1539aから02e912eまでの最後の修正は、受入設計文書1点（5行追加、1行置換）。製品コード、試験本体、図、既存報告は変更していない。
- 6d1539aで確認済みの図: 全体図480×856/360×642 px、14頂点16辺。移動詳細図460×866/360×678 px、18頂点21辺。独立SVGの静的描画・目視、モデルのラベル・形状・端点・経由点の一致は成功。02e912eで図を変更していない。
- 02e912eの最終修正: textlint、cspell、whitelistはいずれも成功。相対リンク・文書内リンク19件、うち追加4件は行範囲と断言を確認。git diff --check成功。これらは修正時の記録と親の通常再確認結果に帰属する。
- 検証経路はlocal_execution_available（Codex Cloud Linux、bash、/workspace/Duck で文書・SVGの検証が可能）。CodexSkill HEAD `7d43d1d8b5b51d01c3598f32e4da6d34dd3cdc71`、origin/main一致。report-output-managerの通常保存、work-context-manager、report-writer、report-filename-policyの規則を適用。報告作成では再描画・製品試験は行わない。

## 対象HEADの自動CI

[自動CI run 46187531632](https://github.com/ibis-ssl/Duck/actions/runs/46187531632) の headSha は `02e912e6544cb56afc3db96e2dc253e8c337ed83`、event は pull_request。レビュー時実行中であり、報告作成時にGitHub CLIで再確認した時点でも **in_progress**。

| ジョブ | 確認時の状態 |
| --- | --- |
| [test](https://github.com/ibis-ssl/Duck/actions/runs/46187531632/job/141110692581) | in_progress（結論なし） |
| [ASPIRE-NET-002 Linux packet flow](https://github.com/ibis-ssl/Duck/actions/runs/46187531632/job/141110694034) | skipped |
| ASPIRE full-stack Linux acceptance | 確認時のジョブ一覧に未出現。実施・成功を主張しない。 |

## 保留事項・保存

- Draw.io アプリでの再描画・編集・保存・再読込はCLI未導入により未確認。Aspire実試験、実機、追加検証計画の実行も未確認。静的図検証と文書検査をこれらの合格とはみなさない。
- 必須残件0件・pass_with_heldは通常再確認の判定。独立レビュアーへの戻しと最終判定、既存の独立報告予約の扱いは親が管理する。
- 通常修正再確認報告の保存パスは `reports/issue-191-normal-review-fix-verification-20261128204201.md`。technical_headは02e912e6544cb56afc3db96e2dc253e8c337ed83、commit_pending、push_pending。公開後のSHAと新しい自動CIは外部で返す。
- 本報告1点だけを新規追加し通常pushする。過去の報告、予約された独立報告パス、製品、別文書は変更せず、手動CI・マージは行わない。
