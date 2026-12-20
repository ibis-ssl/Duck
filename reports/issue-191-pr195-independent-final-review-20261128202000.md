# Duck #191 / PR #195 独立最終レビュー・指摘解消確認

## 判定と対象

**独立最終判定: `pass_with_held`。必須指摘3件はすべて解消、必須残件0件。**

- Issue: [#191](https://github.com/ibis-ssl/Duck/issues/191)。親課題 #185 は本PRで終了しない。
- Draft PR: [#195](https://github.com/ibis-ssl/Duck/pull/195)。branch: `docs/issue-191-tracker-tests`、base: `main`。
- 作業基点・共通祖先: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。再確認時の origin/main: `85b5d7dd54eaed01b2b3421b88394ffba9081213`（#194 の RuntimeHost 関連文書・報告変更のみ。#191 の変更パスおよび実装に重複なし）。
- 初回独立レビュー対象: `175ea636fd2e4c39b983a91c0fd5288104a487dc`、判定 fail。
- 最後の技術修正: `3657f056c2e3681f286581a0686bb0ec5a839ace`。
- **reviewed_implementation_head: `8429d5a07ca7cb47214548bd16a0fbf25d7f45b0`**（固定HEAD）。3657f05 からの差分は [詳細図の実装対応・通常再確認報告](issue-191-diagram-trace-normal-review-20261129001243.md) の追加1件だけ。
- 対象範囲: 共通祖先から固定HEADまでの12コミット、設計書2本、編集可能な Draw.io SVG 4点、通常報告・対応記録4点。製品コード、テスト実装、設定、workflow、旧PRは変更しない。
- レビュアーの継続性と独立性: 初回独立レビューと指摘解消確認を同じ独立レビュー用チャットで実施。実装、実装修正、通常レビューには参加していない。通常レビュー判定を無条件には継承せず、図、文書、該当実装、テスト断言、差分、CIを独立に照合した。個人名・外部から確認可能なレビュアー識別子・実行時モデルの正確な値は不明のため補わない。
- 適用規約: Duck の AGENTS.md、Issue #191/#185 の指示、CodexSkill の指定設計テンプレート（e401662）と、初回レビュー時の 7d43d1d、再確認時の `450cf987fb0954025299758a45eabd838643ee05` の development-orchestrator、design-doc-maintainer、review-enforcer、review-worker。再確認時は実装関数と図直下の対応表に関する新版基準も確認した。

## 初回独立レビューの指摘と解消確認

| ID | 重大度・起源 | 初回指摘と影響 | 修正後の独立確認・処置 |
| --- | --- | --- | --- |
| IFR191-01 | Medium・今回変更による不足 | 全体接続図と受入設計48–71行では DebugHost から結果・診断へ直接接続し、試験側の判定の位置と3役割の比較入力を追えなかった。起動済み環境と試験側の境界を誤読する可能性があった。 | 起動済みAppHostの点線境界内に Duck、TIGERs、ER-Force、DebugHost と入力を配置し、境界外の受入試験の移動・比較・最終審判の判定から結果へ接続。詳細図との対応を明示した。受入設計63–72行、全体接続図、AppHost Program.cs 1145–1183・1210–1247行、AspireFullStackAcceptanceTests.cs 687–712・1675–1735行を照合し解消。 |
| IFR191-02 | Medium・今回追加した現行契約の不足 | 通常開始の API 準備確認、READY_AUTO、開始済みなら再送しない条件が不足。試合継続ではハーフタイム優先分岐および UDP HALT と API Stop の不一致が不明確で、FORCE_START の選択条件を誤読する可能性があった。 | 受入設計54–59・134–139行で通常開始、開始済み、試合継続、FORCE_START を区別。準備・API・操作の一致、READY_AUTO、再送不要、休憩段階の優先、残時間0の段階移行、HALT/Stop の不一致を確認した。RefereeDriver.cs 212–232・290–345・361–397・563–596・607–695行、GameControllerStateMapping.cs 67–96行、既存試験の断言に照合し解消。 |
| IFR191-03 | Medium・現行フローの異常系の不足 | 並行監視の指令番号不連続を最終確認の不連続と区別できず、状態喪失による再開へ進むかの判断を誤読する可能性があった。 | 移動詳細図の並行監視から監視の欠番（REFEREE_COUNTER_GAP）へ独立分岐。最終確認の不連続は別の結果として維持。受入設計85–86・101–117・130–132・151行、RefereeDriver.cs 423–443・760–774行、AspireFullStackAcceptanceTests.cs 1977–2023行、AcceptanceRefereeCommandTestSupport.cs 70–80行、既存の HttpRefereeCommandSourceFailsClosedWhenCommandCounterSkips と HttpRefereeCommandSourceDoesNotFillCounterGapFromAnotherUdpSource に照合。合成検証は追加計画として区別されており解消。 |

初回の重大度を変更していない。通常修正再確認の記録は [IFR191-01〜03 通常修正再確認報告](issue-191-normal-review-fix-verification-20261128204201.md) として保存されているが、本判定は同報告をそのまま転記したものではない。

## 新版設計基準と追加修正の独立確認

- [保守性詳細設計](../Tracker/Design/Core/tracker-test-maintainability-detail-design.md) と [入力例詳細図](../Tracker/Design/Core/tracker-tests-buffering-detail.dio.svg): 図直下の表の処理名、関数名、説明、固定定義リンクを照合。TrackerEngineBufferingContractTests.cs 20–53行にあるとおり、2.0秒、1.0秒、3.0秒を入力してから 1.0秒、2.0秒の確定結果を断言する順序に一致。Assert.Single と Assert.Equal は xUnit の外部関数であるため呼び出し箇所へのリンクであることも明示されている。
- [全体受入試験設計](../Tracker/Design/Testing/aspire-fullstack-fixture-stability-design.md) と [移動・比較詳細図](../Tracker/Design/Testing/tracker-tests-fullstack-motion-detail.dio.svg): 60秒の共通期限、基準入力、並行監視、移動・比較、再開、最終確認の処理と関数の対応を照合。状態・条件・失敗結果に架空の関数を割り当てていない。
- 全体図は構成と責務、詳細図は実装手順という担当範囲を区別。 [Core責務図](../Tracker/Design/Core/tracker-tests-responsibility-overview.dio.svg) と [全体接続図](../Tracker/Design/Testing/tracker-tests-fullstack-overview.dio.svg) を確認した。
- 最終審判の期限切れは DCP_MOTION_FAILURE、状態喪失は再開可否判定。STOP の診断取得後の motionBudget.IsCancellationRequested を確認し、再開対象外または判定時点で期限切れなら REFEREE_STATE_LOSS、再開待ち中の期限切れなら DCP_MOTION_FAILURE。共通期限を補充せず新しい観測時刻とVisionを再取得する点を照合した。
- 同一ロック競合試験は2台目のプロセスの起動試行、競合理由を伴う非ゼロ終了、2台目の所有コンテナなし、先行側の維持を確認する範囲。CIでは先行外部プロセス、ローカルでは先行管理対象AppHostのライフタイムであり、別ロックの並列試合、実機受入を確認する試験ではない。
- 現行構成と過去 #99/#102 の設計履歴を区別。Core の記録境界、起動と観測の分離、既存テストと追加計画の区別、旧PR #67/#88/#126 の扱いは適切。PR の Closes #191 は親 #185 を終了しない。

## 検証結果と根拠

クラウド内の一時ディレクトリに固定Gitオブジェクトから対象ファイルを展開し、作業元のブランチを切り替えず独立検証した。

| 確認 | 結果 |
| --- | --- |
| git diff --check（共通祖先から固定HEAD） | 成功 |
| npm run lint:md:text -- --files（対象2文書） | 終了コード0 |
| npm run lint:md:spell -- --files（対象2文書） | 終了コード0、2文書・0件 |
| npm run lint:md:whitelist -- --files（対象2文書） | 終了コード0 |
| 固定コードリンク | 対象2文書の26件すべて定義または試験内の呼び出し箇所に到達 |
| 相対・文書内リンク | 対象文書33件、報告44件、計77件で無効0件 |
| 変更範囲 | 10ファイルは文書・図・直接対応する報告のみ。製品コード、テスト、設定、workflow に変更なし |
| 固定HEAD・予約パス | PR/headおよびブランチのSHA一致。予約パスは固定ツリーにも初回レビュー以降の履歴にも存在しない |

### 描画とモデル

Chromium で原寸と幅360pxの実ファイルを再描画し、8枚を目視確認。埋め込みの mxfile、mxGraphModel の全頂点・辺、表示SVGとのラベル、矢印方向、接続先、端点・経由点の一致も確認した。判読不能な文字切れや接続欠落なし。

| SVG | 原寸 | 幅360px表示 | モデル |
| --- | --- | --- | --- |
| 責務図 | 420×498 | 360×427 | 11頂点・8辺 |
| 入力例詳細図 | 400×728 | 360×655 | 7頂点・6辺 |
| 全体接続図 | 480×856 | 360×642 | 14頂点・16辺 |
| 移動・比較詳細図 | 560×1118 | 360×719 | 18頂点・21辺 |

### 固定HEADの自動CI

[run 46205355643](https://github.com/ibis-ssl/Duck/actions/runs/46205355643) のAPI応答で、head_sha が reviewed_implementation_head に完全一致、event は pull_request、completed/success と確認。

- [test](https://github.com/ibis-ssl/Duck/actions/runs/46205355643/job/141166670478): success。
- ASPIRE-NET-002 Linux packet flow: skipped。
- ASPIRE full-stack Linux acceptance: skipped。

技術修正版 3657f05 の [run 46205000432](https://github.com/ibis-ssl/Duck/actions/runs/46205000432) も exact-head で completed/success であることを照会した。標準CI成功はスキップされた実試験の成功を意味しない。報告自身のコミットによる自動CIは作成前には存在しないため、公開後にそのSHAと結び付けて外部で記録する。

### 別件の旧CI失敗

旧ログも独立に確認した。以下は本固定HEADの失敗ではない。

| 旧実行・HEAD | 失敗した既存テスト・診断 |
| --- | --- |
| [46187531632](https://github.com/ibis-ssl/Duck/actions/runs/46187531632)、02e912e6544cb56afc3db96e2dc253e8c337ed83 | DockerContainerWrapperLifecycleTests.LogFollowerReapTimeoutReturnsFailureAndStillCleansContainer、595行目、Assert.Equal の期待値1・実値0 |
| [46204532536](https://github.com/ibis-ssl/Duck/actions/runs/46204532536)、49d72cf94eef7db713fb83cb4ae7601f0b568ed2 | SimulatorInitialSetupResponseTests.CompletingInitialSetupWaitsForBoundedResponseDeadlineInsteadOfCancelingReceive、62行目、Assert.True の期待値True・実値False |

各実行は1634成功・1失敗・4スキップ。異なる旧HEADの異なる事象で、今回の文書変更でテストコードを修正しておらず、原因や恒久的解消は断定しない。

## カバレッジ・保留・非適用

| 観点 | disposition | 根拠 |
| --- | --- | --- |
| 要求・設計適合 | checked_no_finding | 前回3件の解消、最新版の図と対応表 |
| 正常系・境界・異常系・失敗診断 | checked_no_finding | 該当する実装、既存テストの断言、追加計画の区別 |
| 全体／詳細の図の表示・構造・処理意味 | checked_no_finding | 原寸・縮小の描画、モデルと表示、図と本文の照合 |
| 差分・直接依存・適用範囲 | checked_no_finding | 基点と固定HEAD、現行mainの差分、製品無変更 |
| 既存テスト対応と文書検査 | checked_no_finding | 既存の断言と追加計画、3種のlint、リンク |
| CI・報告の正確性 | checked_no_finding | exact-head CI、旧CIの別記録、技術版からの報告のみの差分 |
| 回帰・保守性 | checked_no_finding | 実装無変更、正しい関数の固定リンク |
| API・データ形式・設定・workflow・互換性の変更、TDD | not_applicable | 設計文書のみ |
| セキュリティ機構・秘密情報を扱う実装変更 | not_applicable | 変更対象外 |
| Draw.ioアプリ編集往復 | held | 静的表示・モデル構造の確認とは別 |
| 実機、Aspire全体受入、追加検証計画の実行 | held | 自動CIの対象ジョブはスキップ。独立レビューでは実行していない |
| 旧CI失敗2事例の原因・恒久的対策 | held | 旧実行ログを確認したが原因は断定せず |

保留の管理者は親担当。上記保留は文書整備の判定を妨げないが、合格済みとしない。必要な根拠に未探索の領域はない。実行時モデルの正確な情報は取得していない。

## 管理上の証跡保存

- report_type: independent_final_review_report
- persistence_mode: report_attestation_commit
- reservation_owner: review-enforcer（親担当による予約）
- reservation_identity: `duck-191-pr195-20261128202000`
- reserved_report_path: `reports/issue-191-pr195-independent-final-review-20261128202000.md`
- reservation_state: metadata_only から、同じレビュアーの合格判定後の初回保存へ移行
- reviewed_implementation_head / technical_head / administrative_parent: `8429d5a07ca7cb47214548bd16a0fbf25d7f45b0`
- 保存前の状態: commit_pending、push_pending

この報告は技術判定の対象を変更しない **1件の管理上の report-attestation commit** のために作成する。技術判定は上記の固定HEADにのみ適用する。証跡コミットは同HEADを直接の親とし、本予約パスだけを追加すること。他の報告、図、製品、テスト、Skill、設定、workflow、追跡、引継ぎ等のパスは変更しない。証跡コミット自身のSHAは生成後に外部で記録し、当該コミットを技術実装のレビュー対象とはしない。公開HEADとの一致、唯一の差分、対応する自動CIの確認を別途行う。以後の追加コミットがあれば終端状態は無効となり、規約に従う再確認が必要となる。

この報告の保存はマージを許可するものではない。手動CI・マージは行わない。
