# Duck 課題 #201 / PR #202 独立最終レビュー

## 1. 対象と判定

| 項目 | 内容 |
|---|---|
| 課題 | [Issue #201](https://github.com/ibis-ssl/Duck/issues/201) |
| PR | [Draft PR #202](https://github.com/ibis-ssl/Duck/pull/202) |
| 基準コミット | `b9519faf4b5230c061f2326bd58887441c9bc484` |
| レビュー対象 HEAD | `96f205a4a311b39456b085a07263a4768670ff0b` |
| 通常再レビュー対象 | `39778000f5c42126c1e29c88da60b1e5a8b1138a` |
| レビュー方式 | 独立最終レビュー |
| 判定 | **合格** |
| 必須修正指摘 | **0 件** |

実装、通常レビュー、修正実装のいずれにも参加していない別担当がレビューした。レビュー終了時にも PR の HEAD が指定コミットと一致しており、PR が未マージの下書きであることを確認した。

リポジトリの `AGENTS.md`、CodexSkill の固定コミット `450cf987fb0954025299758a45eabd838643ee05` における `development-orchestrator`、`review-enforcer`、`review-worker`、`report-writer` を確認した。

## 2. 変更範囲

基準コミットからの変更は5ファイルである。

| ファイル | 確認内容 |
|---|---|
| `RuntimeIdentityControlProtocol.cs` | 試験用時計の注入と通常実行経路の維持 |
| `GameControllerStateDeadlineTests.cs` | 既存の手動時計を分離 |
| `ManualDeadlineClock.cs` | 既存の試験用時計を共用化 |
| `RuntimeIdentityControlNonCooperativeLivenessTests.cs` | 対象2試験の決定的な期限検証と回収処理 |
| `reports/issue-201-pr202-normal-rereview-20261129.md` | 通常再レビュー記録 |

通常再レビュー対象から最終レビュー対象までの差分は、通常再レビュー記録1ファイルの追加だけである。製品コード、試験コード、CI 設定、設計書に追加変更はない。

## 3. 要件と修正内容の確認

| 観点 | 確認結果 |
|---|---|
| 対象処理への到達確認 | 入力読取と出力フラッシュへの到達通知を待ってから時計を進める。 |
| 期限直前 | 149 ms 時点で、取消、処理解放、中継終了が発生していないことを確認する。 |
| 期限到達 | 150 ms 時点で対象処理のトークンが取り消されることを確認する。 |
| 非協力な入出力 | 対象処理が未解放の状態で中継が終了することを確認する。 |
| 終了コード | 入力読取は `2`、フラッシュは `130` 以外という変更前の判定を維持する。 |
| 失敗の区別 | 対象処理に未到達の場合と、期限後に中継が未終了の場合を別の診断にする。 |
| 失敗時の回収 | 解放、取消、2秒を上限とした中継の終了待ちを実施する。 |
| 元の失敗の保持 | 回収にも失敗した場合は元の失敗と追加の例外を集約し、回収待機後の遅延例外にも観測処理を登録する。 |

通常再レビューで扱われた `NR-201-01` と `NR-201-02` についても、最終対象で修正が維持されていることを確認した。

## 4. 通常実行への影響

- 通常呼出しでは試験用の時計を指定せず、従来の `CancelAfter` による実時間の期限を使用する。
- 既定の処理期限30秒、既存呼出しシグネチャ、呼出側の取消による終了コード `130`、タイムアウト時の終了コード `2` は維持される。
- 非協力な処理の待機を期限付きにする処理と、期限後に発生する例外の観測処理に変更はない。
- RuntimeHost の起動入口、常駐サーバー、AppHost の制御処理は既存の呼出し経路を維持する。
- 試験時間の延長、対象試験のスキップ、CI 設定変更、Simulator の別課題への変更はない。

既存の診断識別子受渡し設計、ソケット境界、識別情報の受理条件との矛盾は認められなかった。

## 5. 検証結果

### 独立レビュー担当による検証

固定 HEAD のソースと対応するサブモジュールを別ディレクトリに展開し、既存の Debian GNU/Linux 13、.NET SDK `10.0.401` で実行した。

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj \
  --filter 'FullyQualifiedName~RuntimeIdentityControl|FullyQualifiedName~GameControllerStateDeadlineTests|FullyQualifiedName~RuntimeIdentityBootstrapTests' \
  --logger 'console;verbosity=normal' \
  --nologo -p:NuGetAudit=false
```

結果：**40件成功、失敗0件、未実行0件**。

対象2試験、同期的に停止する出力試験、呼出側取消試験、既定30秒の子プロセス試験、遅延例外観測試験、既存の手動時計利用試験を含む。

`git diff --check` も成功した。Markdown の変更はリポジトリの文書検査設定で除外されている `reports/` の記録のみである。

### 自動 CI

| 対象 | 実行 | 結果 |
|---|---|---|
| 通常再レビュー対象 `39778000…` | [46226598922](https://github.com/ibis-ssl/Duck/actions/runs/46226598922) | 成功 |
| 独立最終レビュー対象 `96f205a4…` | [46226892523](https://github.com/ibis-ssl/Duck/actions/runs/46226892523) | 成功 |

両方の自動 CI ログを確認した。対象 HEAD と基準コミットを統合した試験用コミットをチェックアウトしており、いずれも **1,635件成功、失敗0件、未実行4件、計1,639件** である。

従来からの未実行4件は今回の変更によるものではない。対象外の実機受入ジョブは実施されていない。今回のレビュー担当によるローカル検証と自動 CI は別の検証結果として扱う。

### 変更前と変更後の証拠の区別

- 変更前の自動 CI では、[入力読取試験の終了確認失敗](https://github.com/ibis-ssl/Duck/actions/runs/46208202177/job/141175661376) と、[フラッシュ試験の到達待ち失敗](https://github.com/ibis-ssl/Duck/actions/runs/46212016240/job/141187612328) がそれぞれ発生した。
- PR と通常再レビュー記録によれば、変更前の対象試験の個別実行は成功し、時計を接続していない状態での強化試験は意図どおり失敗した。その後の修正版では成功している。
- 独立レビュー担当が直接再実行したのは最終対象 HEAD の関連40件のみである。

**元の CI の不安定な失敗の厳密な原因は未確定であり、同一の失敗がローカルで再現できたとは判断しない。**

## 6. レビュー網羅性

| 審査項目 | 結果 |
|---|---|
| 要件・設計への適合 | `checked_no_finding` |
| 正常系・取消・境界条件 | `checked_no_finding` |
| 変更範囲と対象外への影響 | `checked_no_finding` |
| 変更ファイルと直接依存 | `checked_no_finding` |
| API・設定・CI・互換性 | `checked_no_finding` |
| 異常処理と失敗診断 | `checked_no_finding` |
| セキュリティ境界・識別情報 | `checked_no_finding` |
| 試験・検証の妥当性 | `checked_no_finding` |
| 対象 HEAD の自動 CI | `checked_no_finding` |
| 記録・課題との整合 | `checked_no_finding` |
| 回帰・保守性 | `checked_no_finding` |

新規の必須指摘、重大度の変更、判定を妨げる未探索領域はない。元の不安定な失敗原因の特定については、既知の未確定事項として残す。

PR 本文は `Closes #201` であり、今回の変更との対応は妥当である。関連する別課題や PR を完了扱いにする根拠ではない。

## 7. 報告書の保存と後続工程

```yaml
review_mode: independent_final
verdict: pass
required_findings: 0
reviewed_implementation_head: 96f205a4a311b39456b085a07263a4768670ff0b
reservation_owner: review-enforcer
reservation_identity: duck-201-pr202-independent-20261129
reservation_state: metadata_only
reserved_report_paths:
  - reports/issue-201-pr202-independent-final-20261129.md
report_persistence_mode: deferred_attestation
report_attestation_allowed: true
report_attestation_head: null
```

予約された報告ファイルが対象 HEAD の Git ツリーに存在しないことを確認し、既存の予約を再利用した。

本報告は、レビュー対象 HEAD に対する技術判定を記録する**管理上の証明コミット**として保存できる。後続担当は、次の条件を満たすことを確認する必要がある。

- 対象 HEAD の直後の1コミットであること。
- 予約済みの報告パスのみを追加すること。
- 実装、試験、設計、設定、進捗、Skill などに別の変更がないこと。
- それ以降のコミットがなく、保存後の正確な HEAD に対応する必要 CI を確認すること。

独立レビューは合格とするが、報告保存後の確認やマージ承認を代替するものではない。
