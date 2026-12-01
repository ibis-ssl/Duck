# Duck #181／Draft PR #182 独立最終レビュー・指摘閉鎖確認

**判定：`pass_with_held`（別の受入事項を保留した合格）。未解消の必須指摘は 0 件。**

## 1. 対象と独立性

| 項目 | 内容 |
| --- | --- |
| Issue・PR | [#181](https://github.com/ibis-ssl/Duck/issues/181)、[Draft PR #182](https://github.com/ibis-ssl/Duck/pull/182) |
| Branch・base | `task/issue181-relay-dispose-idempotent`・`main` |
| Base SHA | `a89f4a753a9e84b9df880e1c064178ed180da6fb` |
| 初回独立レビュー HEAD | `06f1f24899c20f7d724329d73d021eaacd69fac5` |
| 今回の閉鎖確認 HEAD | `aa556c251487d444d40efb7360a7bbaee497d650` |
| 今回の tree | `6065d8c54d5dd837e3c2502ba71aa137ac7c8211` |
| 通常修正確認 | 合格（親からの引継ぎ） |

初回の独立担当と同じ作業チャットで実施した。実装・修正・通常レビューには参加していない。初回は全変更と直接依存を独立にレビューし、製品コードに必須指摘なし、焦点試験に IFR-181-01/02 を提示した。

今回は同じ予約と担当で上記二つの指摘及び CI 差分だけを閉鎖確認した。新しい総合レビューや新規予約は実施していない。Duck の `AGENTS.md`、CodexSkill の `origin/main` (`04947ca368e71ea3b792681a6d00b25e1302ef59`) の `review-enforcer`、`review-worker`、`work-context-manager`、`report-writer`、`report-output-manager` に従った。

## 2. 必須指摘の閉鎖

- **IFR-181-01（medium、今回追加した回帰試験の待機上限不足）：解消。**
  - 初回の要求は、決定的な停止ゲートを保ったまま、停止到達・個別キャンセル・ゲート解放後の待機に有限の上限と識別できる診断を設けること。
  - [修正されたテスト](https://github.com/ibis-ssl/Duck/blob/aa556c251487d444d40efb7360a7bbaee497d650/Tracker/Tracker.Tests/SimulationControlDatagramRelayTests.cs#L79-L122) で、停止開始ゲート、個別キャンセル、共有停止後の複数待機者、反復停止・破棄を段階名付きで待つことを確認した。
  - [共通の待機処理](https://github.com/ibis-ssl/Duck/blob/aa556c251487d444d40efb7360a7bbaee497d650/Tracker/Tracker.Tests/SimulationControlDatagramRelayTests.cs#L165-L175) は `Task.WaitAsync` に10秒の上限を渡し、タイムアウトに段階名と元例外を保持する。固定時間の Sleep/Delay で並行状態を推測していない。
- **IFR-181-02（medium、今回追加した回帰試験の失敗経路での回収不足）：解消。**
  - 初回の要求は、DI provider の破棄を失敗時にも試み、共有停止テストではゲートを確実に解放して開始済みタスクの回収と relay 破棄を有限時間で試み、テスト本体の主例外を維持すること。
  - [DI 試験](https://github.com/ibis-ssl/Duck/blob/aa556c251487d444d40efb7360a7bbaee497d650/Tracker/Tracker.Tests/SimulationControlDatagramRelayTests.cs#L25-L54) は解決・同一インスタンス確認・起動を try 内で行い、finally で provider の非同期破棄を期限付きで試みる。本体に失敗がある場合にのみ後片付け側例外を抑制する。
  - [共有停止試験](https://github.com/ibis-ssl/Duck/blob/aa556c251487d444d40efb7360a7bbaee497d650/Tracker/Tracker.Tests/SimulationControlDatagramRelayTests.cs#L124-L162) は finally で `TrySetResult` によりゲートを解放し、開始済みの停止・破棄・未キャンセル待機者を期限付きで待つ。さらに内側の finally で relay の破棄を期限付きで試みる。本体の失敗を後片付けの失敗で置き換えない。正常時の破棄・後片付け失敗は失敗として扱う。

| 指摘 | 実行経路・合成試験 | 焦点証拠 |
| --- | --- | --- |
| IFR-181-01 | `StopAsync` の共有タスク、`DisposeAsync`、停止完了ゲート付きの `CancelledWaiterDoesNotCancelSharedShutdownOrOtherWaiters` | 修正対象のソースハッシュ一致、焦点4件成功、対象 HEAD の標準自動 CI 成功 |
| IFR-181-02 | 具象 singleton と hosted service の同一参照を解決する `SharedHostedServiceRegistrationCanBeStoppedAndDisposedByProvider`、上記ゲート付き試験の両 finally | 修正対象のソースハッシュ一致、焦点4件成功、対象 HEAD の標準自動 CI 成功。失敗経路の構造は静的確認 |

初回の指摘 ID・重要度を変更していない。今回の変更はテストと記録文書3件のみ。製品側の `SimulationControlDatagramRelay`、`RefereeDriverApplication` の登録、通信構成・ワークフローに差分がないことを確認した。初回の製品コードに対する判定を維持する。追加の故障注入は実施していない。待機期限は非同期待機の期限であり、任意の同期呼出しが戻らない障害の強制終了を保証するものではない。

## 3. 検証・CI 証拠

初回独立レビューでは Linux Codex Cloud の隔離 worktree、SDK 10.0.401 で4件成功した。サブモジュール未展開による初回ビルド失敗は、固定サブモジュールの取得後に解消した。

今回の修正については [通常修正確認記録](issue-181-ifr-181-fix-verification-20261128.md) の既存焦点結果を使用した。Linux x86_64、SDK 10.0.404 で以下を実行し、4 passed / 0 failed / 0 skipped と記録されている。

```text
DOTNET_CLI_HOME=/tmp/issue181-dotnet-home NUGET_PACKAGES=/tmp/issue181-nuget /tmp/issue181-dotnet/dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore --filter FullyQualifiedName~SimulationControlDatagramRelayTests -m:1 /nr:false
```

記録のソース SHA-256 `e1545b36b9ae299ec6eb3b09a34598745966b8c3c1db16958fcd3c96bfb2b141` が今回の Git blob の内容と一致した。閉鎖確認ではこの既存証拠と対象 HEAD の CI を再利用し、全体テストや焦点試験の重複実行はしていない。

| 実行 | HEAD | 結果 |
| --- | --- | --- |
| [初回独立対象の自動 CI 46150255571](https://github.com/ibis-ssl/Duck/actions/runs/46150255571) | `06f1f24899c20f7d724329d73d021eaacd69fac5` | success |
| [閉鎖確認対象の自動 CI 46151905725](https://github.com/ibis-ssl/Duck/actions/runs/46151905725) | `aa556c251487d444d40efb7360a7bbaee497d650` | success |

閉鎖確認対象は pull_request 自動実行であり、API の headSha が今回の HEAD と一致する。標準テストのログは 1635 passed / 0 failed / 4 skipped。Docker を使わない desktop acceptance policy、match recording preservation composition、Linux publish 出力検証も成功。ASPIRE-NET-002 Linux packet flow と ASPIRE full-stack Linux acceptance は skipped であり、実通信・全体受入成功とは扱わない。

`git diff --check` は初回対象から閉鎖対象まで成功。報告はリポジトリの文書検査対象外（`tools/lint/README.md`）。PR の HEAD は閉鎖確認時点で一致し、予約済み報告パスは存在しない。

## 4. 保留・境界

- Windows AppHost の Ctrl+C、全コンテナ停止、Duck のホスト経路、実通信、実試合全体の受入は親の別工程であり、今回の試験や自動 CI で確認済みとはしない。
- 製品変更、追加の設計・追跡変更、他 PR の変更、手動 CI、マージ、Windows 実機操作は行わない。
- 初回独立レビューの要求・設計、変更範囲、API・互換性、例外処理、セキュリティ（該当なし）、テスト、CI、報告追跡、保守性の各観点を維持し、今回の閉鎖は上記2指摘・CI差分のみ。未解消必須指摘 0 件、受入を妨げる未調査事項なし。

## 5. 既存予約・報告確定

```yaml
review_mode: independent_final_closure
initial_independent_reviewed_head: 06f1f24899c20f7d724329d73d021eaacd69fac5
closure_reviewed_heads:
  - aa556c251487d444d40efb7360a7bbaee497d650
reviewed_implementation_head: aa556c251487d444d40efb7360a7bbaee497d650
verdict: pass_with_held
closed_required_findings: 2
remaining_required_findings: 0
reviewer_continuity: same_independent_review_chat
verification_capability: local_execution_available
reservation_owner: review-enforcer
reservation_identity: duck-pr182-issue181-ifr-06f1f248-20261128
reserved_at: 2026-11-28T13:40:42Z
reservation_state_at_review: metadata_only
pre_reserved_report_path: reports/issue-181-independent-final-review-20261128.md
report_attestation_allowed: true
persistence_mode: report_attestation_commit
commit_state: commit_pending
technical_head: aa556c251487d444d40efb7360a7bbaee497d650
administrative_parent: aa556c251487d444d40efb7360a7bbaee497d650
report_attestation_head: null
```

技術判定は上記 reviewed_implementation_head にのみ適用する。この報告は初回の同一予約に基づく一回限りの事務的報告確定であり、報告コミット自体をレビュー済み実装として扱わない。コミットの第一親を今回の reviewed_implementation_head とし、変更は予約パスの1ファイルだけとする。報告確定 SHA、差分許可一覧の検証、通常 push と報告版の最終自動 CI はコミット後にブランチ外の引継ぎに記録する。以後のコミットは、通常修正確認と同じ独立担当による限定閉鎖確認なしには完了状態を無効にする。マージは本人の判断とする。
