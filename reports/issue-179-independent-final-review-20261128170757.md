# Duck #179 / PR #180 独立最終レビュー報告

## 判定と対象

**pass_with_held — 必須指摘残件0件。** 初回独立レビューの IFR179-01〜05 はすべて解消した。技術判定は凍結した実装 HEAD のみに付属する。Windows 実機、実試合、録画統合の受入完了やマージ承認を意味しない。

- 対象：[Issue #179](https://github.com/ibis-ssl/Duck/issues/179)、[Draft PR #180](https://github.com/ibis-ssl/Duck/pull/180)
- repository: `ibis-ssl/Duck`
- branch: `task/issue-179-windows-auto-prepare`
- base: `task/issue-128-prepare-missing`、`03c1c90985fa73693d75877fd6e366a512486c79`
- initial_independent_reviewed_head: `459a4ad8b030d839861988089c8e41390e75d668`
- closure_reviewed_head / reviewed_implementation_head: `bc29f21fab3665a6cb7caa62f6a21bfc1dfaa3b9`
- 通常修正確認の技術版: `a69c20cd451cb3f08f289373c0161808b6c4ae02`。凍結版への後続差分は [通常修正確認報告](issue-179-pr-180-normal-fix-verification-20261128205805.md) 1ファイルのみ。
- review mode: `independent_final_review` → `independent_final_closure`
- reviewer: 元の同一独立最終レビュー担当。実装、指摘修正、通常レビューには不参加。単独で初回全範囲レビューと後続の指摘・CI差分限定解消確認を行い、分割・再委任していない。実行モデル・reasoning の正確な適用値は独立に観測していない。
- decomposition: `independent_workstreams`、`decomposition_policy: forbidden`、`parallelism_mode: single_agent`
- verification_capability: `local_execution_available`（Linux クラウド、既存 .NET SDK 10.0.401）。Windows 実機の検証能力及び実行結果は別。
- reservation_owner: `review-enforcer`
- reservation_identity: `duck-179-pr180-20261128170757`
- reservation_time: `2026-11-28T17:07:57.089Z`、事前予約は `metadata_only`。予約パスは本報告 `reports/issue-179-independent-final-review-20261128170757.md`。初回、限定解消確認、報告作成前の各段階で対象 Git tree に存在せず、GitHub contents API も HTTP 404 であることを確認した。

## 要求・レビュー範囲

新規コピーから標準試合入口一コマンドで固定 Proto、固定イメージ及び必要な生成物を検査・準備する。正しいローカル入力を再利用し、外部取得は明示承諾の範囲でのみ実行する。拒否、不一致、準備不能の場合は試合を開始せず、既存出力、他の作業コピー、固定イメージ、通信経路、試合時間を変更しない。直接 `match` の必要な補助入力も共通準備処理で扱う。

初回独立レビューでは base から initial HEAD までの13コミット、18ファイルの全差分を確認した。対象はランチャー、共有準備スクリプト、AppHost、固定参照、native／Java 生成処理、テスト、CI、配布検査、README／設計、通常報告及び直接依存である。元の通常判定は [通常修正確認報告](issue-179-pr-180-normal-fix-verification-20261128170122.md) で確認した。

初回の verdict は `fail`（High 2件、Medium 2件、Low 1件）。限定解消確認は同じ独立担当が上記5指摘と CI 差分だけを対象とした。initial HEAD から凍結候補への変更は14ファイル（通常報告を含む）。最後の技術差分 `98f2389ce39c9c8de3a942fc37fcfa705474284b..a69c20cd451cb3f08f289373c0161808b6c4ae02` はランチャーと SimulationLauncherTests の2ファイル。新規の全範囲レビューは行っていない。

PR #180 は #176 を base とし、#176 は #160 に積み重なっている。#179 固有の差分は区別できるが、両依存 PR から独立して main へ適用・受入できるとは扱わない。初回確認時の依存 HEAD は #176 が `03c1c90985fa73693d75877fd6e366a512486c79`、#160 が `32926a24cf9915654f01b12f1a9d5af6c612ed7c`。

## 独立指摘の履歴と限定解消確認

下記の元の重大度・指摘識別子を維持する。すべて `introduced_by_change`、解消済み。重大度の再分類や新たな必須指摘はない。

| 指摘（初回） | 初回の問題・影響・必須対応 | 最終の実装経路と合成試験・解消根拠 |
| --- | --- | --- |
| IFR179-01 / High | ランチャー選択 CLI が準備処理に引き継がれず、準備対象と実起動対象の Docker Engine の同一性が副作用前に保証されない。一コマンド起動不能又は別 Engine への準備を防止するため、CLI／context／Engine の確定・両入口での読み取り再検査と引き渡しを要求。 | `scripts/start-duck-simulation.cs:47–108, 177–226, 249–253, 2097–2153` で選択 CLI、作業ディレクトリ、PATH、PATHEXT、NoDefaultCurrentDirectoryInExePath を実照会と AppHost 引き渡しで一致させる。既存環境を保持したまま overlay を適用し、明示 context と実効 Engine を照合する。直接入口は `Program.cs:205–238, 743–757`、`DockerIdentitySettingsResolver.cs`、`prepare-match-inputs.cs:307–360, 540–651` で読み取り確定及び承諾後の再検査を行う。`DcpIdentityChecksPassTheResolvedProcessContextToEveryCapture` は初回・承諾後・引き渡し前の9照会を検査。実効 Engine 変化、CLI 不一致、検索条件不一致を拒否する既存合成試験と `DirectPreparationRechecksEffectiveEngineAfterConsentBeforeAnyPullOrGeneration` も確認。**閉鎖。** |
| IFR179-02 / High | 承諾後の Proto 再検査で静的入力検査が省略され得る。不足ストアだけを比較しローカル配置対象を比較しない。変化した計画で外部取得・配置するリスクがあるため、承諾前同等の再検査、ローカル配置対象照合、副作用前拒否を要求。 | `scripts/start-duck-simulation.cs:99–108, 275–332` で承諾後の完全な静的計画を再検査し、`SameProtoReadOnlyPlan` が MissingStores と LocalWorkingCopies を比較する。 `ApprovedProtoPreparationStopsWhenLocalWorkingCopyStateChanges`、`CompleteProtoPlanIsRecheckedWithoutApprovalBeforeReturningToMatchStartup`、`CompleteProtoPlanStopsWhenStaticProtoInputsChangeWithoutApproval` と不変時の通過試験を確認。**閉鎖。** |
| IFR179-03 / Medium | 直接入口では外部承諾計画がないため承諾後の builder イメージ再検査が省略され、標準経路では既に利用可能になった builder も当初の不足リストにより再取得し得る。両経路で再検査し、許可済みで現時点でも不足している pin のみを取得することを要求。 | `scripts/prepare-match-inputs.cs:575–615, 679–741` で全入口が `VerifyApprovedImageStateAsync` を使用し、現時点で不足する承諾済み builder の集合だけを取得する。直接入口の承諾後 Engine 再検査と既存の固定 builder・生成・再利用・拒否試験を確認。**閉鎖。** |
| IFR179-04 / Medium | 出力先の祖先が他の作業コピーへ解決されても配置が進み得る。正規化文字列のみのロックでは作業コピー所有境界を保証できない。計画、ビルド、配置前の所有境界・既存パス確認と拒否試験を要求。 | `scripts/start-duck-simulation.cs:85–88, 189–212, 1749–1815`、`scripts/prepare-match-inputs.cs:49–93, 503–516, 549, 575–581, 622, 650–667, 784–817` で作業木内、reparse point のない祖先、ディレクトリ形状を検査する。結果記録先も Proto 準備前に検査。 `FileBasedPlanRejectsRegularFileOutputBeforeInvokingDocker`、`ExistingRegularFileIsRejectedAsMatchResultDirectoryBeforePreparationCallback`、正常ディレクトリの通過試験を確認。既存ファイルを保存し、不適合時の副作用前拒否に合致。**閉鎖。** |
| IFR179-05 / Low | README の Linux staging／copy 説明と実際の bin 直接配置が不一致。旧直接起動契約では準備入力確認がオプトインであり、現行必須化との説明が不一致。実際の出力先と直接入口の前提を現行文書に記載するよう要求。 | `Testing/README.md:156–158`、`Testing/duck-development-udp-design.md` で Debug／Release AppHost 実行先、native 一時出力、RuntimeHost／RefereeDriver の Docker build context、Linux 実試合記録と Windows 標準記録先、直接入口の必須入力を区別。workflow と配布検査スクリプトの実処理に一致。過去の #128 直接起動資料に旧オプトイン契約の説明が残るが、記載コマンド自体は成立し、現行契約は主文書で明確化されているため必須残件ではない。**閉鎖。** |

上記の焦点試験は通常修正確認報告の85件（85成功、0失敗、0スキップ）と凍結版の自動 CI で証跡を確認した。本独立担当自身はテストを再実行していない。

## 回帰・カバレッジ

共有 Crane の生成用・試合用両役割を維持すること、標準固定 Crane `ce12b180…` と直接用 `40435ed8…` の区別、Sumatra 固定 index と `0c05451f…` platform digest の区別、拒否・非対話時に取得・生成・試合開始へ進まないこと、片方欠落・stale 成果物の上書き拒否、`MatchReadinessOnly` との分離、readelf 失敗時の停止、ホストへの JDK／C コンパイラー導入をしないことを確認した。

`FileBasedApprovalMatrixPreservesCraneRolesAndStopsInvalidPlansBeforeStartup` は次の5状態を確認する。

- 全固定イメージ完備: 取得なし、補助生成成功。
- Crane のみ不足: 生成・試合の両役割を保持し固定 Crane を一回だけ取得。
- 全固定イメージ不足: 全試合用 pin を保持し、子で固定 Crane を一回取得。
- タグのみ存在し digest 別名なし: 初期計画で拒否し取得・生成なし。
- 承諾後のイメージ不足: 親で使用する再検査関数で拒否。

これらは実際の file-based 準備アプリと親側関数の合成試験であり、模擬 Docker CLI を使う。Windows 上の実ランチャー全体や実 AppHost／実試合を通した5状態の成功ではない。

| 必須カバレッジ | 初回 | 最終限定解消確認 |
| --- | --- | --- |
| 要求・設計適合 | checked_finding | 対応済み |
| 正しさ・境界条件 | checked_finding | 対応済み |
| スコープ | checked_no_finding | 関連差分のみ |
| 変更ファイル・直接依存 | checked_finding | 対応済み |
| API・設定・workflow・互換性 | checked_finding | 対応済み |
| 失敗処理・診断 | checked_finding | 対応済み |
| 安全性・取得配置境界 | checked_finding | 対応済み |
| 秘密情報取扱い | checked_no_finding | 変更なし |
| テスト・検証妥当性 | checked_finding、実機 held | 指摘対応済み、実機 held |
| 現行 HEAD CI | checked_no_finding | exact-HEAD 成功、skip は別 |
| 報告・追跡・文書 | checked_finding | 対応済み |
| 回帰・保守性 | checked_finding | 対応済み |

必須レビュー範囲の未探索項目なし。実行環境による受入確認は下記の通り保留。

## 検証証拠

- 初回凍結版の自動 CI: [46168286244](https://github.com/ibis-ssl/Duck/actions/runs/46168286244)、`459a4ad8b030d839861988089c8e41390e75d668`、1,747 成功、0失敗、4スキップ、Linux 配布検査成功。通常修正確認技術版 `e59105ca3ddd942466ab7cd3156f54e6793b1c7a` の [46167541035](https://github.com/ibis-ssl/Duck/actions/runs/46167541035) も同数、成功。
- 最終通常修正確認: 上記技術版 `a69c20cd451cb3f08f289373c0161808b6c4ae02` の焦点テスト85成功、0失敗、0スキップ（通常報告の証跡）。同 SHA の [CI 46188289517](https://github.com/ibis-ssl/Duck/actions/runs/46188289517) は成功。
- 最終独立レビュー対象の自動 CI: [46189370303](https://github.com/ibis-ssl/Duck/actions/runs/46189370303)、event `pull_request`、head_sha `bc29f21fab3665a6cb7caa62f6a21bfc1dfaa3b9`、run attempt 1、completed／success。API と実ジョブログを独立に読み取り確認した。
  - test job `141116420261`: **1,777 成功、0失敗、4スキップ（計1,781）**。
  - CM4 native 検証、AutoRef agent build、Docker なしの受入ポリシー・録画証跡構成試験、Linux publish output 検証成功。
  - runtime bundle artifact `15280868873` のアップロード成功。これは Linux 配布入力であり試合完走証跡ではない。
  - ASPIRE-NET-002 Linux packet flow job `141116421323`: **スキップ**。
  - ASPIRE full-stack Linux acceptance job `141117396805`: **スキップ**。
  - xUnit の4スキップは Windows reader lock 2件、DCP probe 2件。実行成功に算入していない。
- 独立担当の初回・限定差分の `git diff --check`、初回対象のシェルスクリプト4件の `sh -n`／`bash -n`: 成功。対象 Git object を読み取り確認し、実機・Docker を起動していない。

凍結時点で実装は commit 済み・公開済み、exact-HEAD CI 確認済み。ここに記載する CI は凍結実装の証拠であり、後続の報告コミットの CI ではない。

## 残る QA・保留

- Windows 実機での標準入口、直接入口、実 DCP 起動、初回クローンからの一コマンド実試合起動。
- 標準固定 Crane `ce12b180…` 内の cc／readelf の存在、実際の CM4 helper 静的生成・照合。
- Linux パケット転送、フルスタック／フル試合 CI と実試合受入。通常 CI の skip を受入成功扱いしない。
- #178 の録画変更との統合互換性と、録画・再計算そのものの実測。

上記は Windows 実機受入又は関連課題・統合受入の担当に残す。今回の限定解消レビューの必須指摘残件ではない。依存 PR の統合、実機受入、最終マージ可否の判断は別である。

## 報告 attestation

- persistence mode: `report_attestation_commit`（事前予約は deferred attestation）
- technical_head / administrative_parent: `bc29f21fab3665a6cb7caa62f6a21bfc1dfaa3b9`
- 本報告は合格した技術版判定を保存するための**管理上の証明コミット**であり、後続コミットの実装をレビューしたとするものではない。
- 第一親が上記固定 HEAD である一コミットだけを作成し、差分は予約済み報告パスのみとする。製品、テスト、設計、workflow、設定、追跡、handoff、他報告は変更しない。
- 証明コミットの SHA、公開結果及びその自動 CI はコミット後に外部の返却証跡で記録する。この報告本文に将来の自己参照 SHA は入れない。
- これ以外の後続 Git コミットがあれば terminal 判定は引き継がれない。通常修正確認後、同じ独立担当で指摘・CI 差分の限定解消確認が必要となる。
- PR 本文・コメントの更新、手動 CI、Windows 実機、マージは実施しない。
