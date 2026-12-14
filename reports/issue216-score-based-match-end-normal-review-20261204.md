# Duck #216 通常レビュー詳細報告（独立レビュー前）

## 対象と判定

- repository: `ibis-ssl/Duck`
- Issue: [#216](https://github.com/ibis-ssl/Duck/issues/216)（親 #128）
- PR: [#217](https://github.com/ibis-ssl/Duck/pull/217)（open / Draft）
- branch: `task/issue216-score-based-match-end`
- base: `main` / `b82a35c66b8ef685d9a97036bc5de08c9a90381e`
- 通常レビュー対象 HEAD: `198ebff9f3e881bcda7336b21a5b10a3c5662010`
- 対象範囲: `b82a35c66b8ef685d9a97036bc5de08c9a90381e..198ebff9f3e881bcda7336b21a5b10a3c5662010`（18 files、+661/-42）
- この報告は、PR に記録された通常レビュー／修正確認の経緯をまとめたもの。ここで新しいコードレビューや独立最終レビューを行ったとはしない。
- 通常再レビューの公開結論: **合格、残存する通常レビュー指摘なし**（PR コメント [#7420521964](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7420521964)）。
- F216-01 / F216-02 の元コメントに重大度は記載されていない。重大度は推測・付与しない。

## 依拠した要求と範囲

Issue #216 は、先行10点以上かつ2点差以上で審判の正規 `END_GAME` 候補を選び、時計満了と得点差終了を区別する。10–8、8–10、10–0、9–0、10–9、古い入力、欠落・不一致、候補なし、時計満了、送信後の新しい `POST_GAME` を含む回帰が要求される。親は #128。

設計 [Testing/duck-match-score-termination-design.md](../Testing/duck-match-score-termination-design.md) は、初回と送信前の得点・状態・候補照合、候補がないときの通常再開継続、時計満了優先、新しい `POST_GAME` と終了後通信確認を定める。

対象外は試合時間 (#211)、ボール配置・再開条件、審判設定、実機受入、PR の Ready 化・マージ。これらはこの PR の通常レビュー合格に含めない。

## 通常レビューの経緯

| 対象 | 内容と結果 | 根拠 |
| --- | --- | --- |
| `8975c572` | 初回レビューで F216-01（`matchState.nextCommand` が `KICKOFF` でも `gcState.continueActions` の正規終了候補を扱う）と F216-02（UDP 得点欠落を実測0点と誤認しない）が指摘された。 | [PR コメント #7418953365](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7418953365) |
| `11664ef9` | F216-02 は解消。F216-01 は、初回観測で候補を見ず送信直前に初めて現れた候補を送れること、および候補がない場合に通常再開判定を継続しない点が残った。 | [PR コメント #7419437208](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7419437208) |
| `8cdf153a` | 初回・送信前の候補照合と通常再開へのフォールバックは直った。公開レビュー形式では初回の `matchState` と `gcState` が別メッセージなのに、Host mock は `matchState` しか返さず、構成テストが16件中13件成功・3件失敗となった。 | [PR コメント #7420166006](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7420166006) |
| `198ebff9` | mock を2種類の応答に合わせ、前回失敗の3件を含むHost構成試験16件が成功。API/UDP双方10–8、終了候補なしで `FORCE_START` のみを提示する再開回帰も追加し、旧判定で同試験が失敗することを確認。通常再レビュー合格。 | [PR コメント #7420521964](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7420521964) |

F216-01 / F216-02 は通常レビューの履歴上の指摘であり、現時点の未解決指摘ではない。最終独立レビューはまだ行っていない。

## 変更対象

### 実装と経路

- `Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs` — 得点差終了候補の選択、初回および送信直前の候補・状態・得点照合、時計満了との結果区別。
- `Testing/Duck.Testing.RefereeDriver/GameControllerStateClient.cs`、`GameControllerStateObserver.cs`、`RefereeApiMatcher.cs` — 同じ API セッションから試合状態と継続候補を取得・伝搬。
- `Testing/Duck.Testing.RefereeDriver.Host/RefereeDriverApplication.cs`、`Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs` — Host と Windows 開発経路で同一ライフサイクル観測を使用。
- `Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs`、`Testing/Duck.Testing.RefereeDriver/RefereeDriverNetworkAdapters.cs`、`Testing/Duck.Testing.RefereeDriver/RefereeReceiveService.cs` — 終了理由・受信根拠の伝搬に関係する変更。

### 設計と検証

- `Testing/duck-match-score-termination-design.md` — 得点差終了の受入条件と照合手順。
- `Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs`
- `Tracker/Tracker.Tests/GameControllerStateMappingTests.cs`
- `Tracker/Tracker.Tests/MatchControllerWorkerTests.cs`
- `Tracker/Tracker.Tests/RefereeApiMatcherTests.cs`
- `Tracker/Tracker.Tests/RefereeDriverFixtureTests.cs`
- `Tracker/Tracker.Tests/RefereeDriverHostCompositionTests.cs`
- `Tracker/Tracker.Tests/RefereeReceiveDiagnosticsTests.cs`
- `Tracker/Tracker.Tests/WindowsDevelopmentMatchTests.cs`

## 指摘と処置の記録

| ID | 元コメントの主題 | 現行状態 | 重大度 |
| --- | --- | --- | --- |
| F216-01 | 終了候補は `gcState.continueActions` に出る。初回・送信前の両観測で候補を確認し、候補がないときは通常再開を続ける。`KICKOFF` を保持する `matchState.nextCommand` だけで拒否しない。 | 通常再レビュー合格。Host mock の別メッセージ応答と候補のみ／通常再開回帰も確認済み。 | 元コメントに未記載 |
| F216-02 | UDP得点・チーム情報の欠落を0点として扱わず、両チームの存在とAPI得点一致を要求する。 | 通常再レビューで解消確認。 | 元コメントに未記載 |

通常レビューの内部 coverage 表と underlying `review-worker` の機械可読出力は、リポジトリおよび取得した PR コメントには含まれていなかった。上の処置は公開レビューコメントの内容・HEADに結び付けた整理であり、詳細な独立レビュー coverage の代用ではない。独立レビュー担当は frozen HEAD の全差分を独立に検査し、coverage、held、unexplored、validation assessment を記録する。

## 検証と証拠

| 証拠 | 結果 | 対象との結び付き |
| --- | --- | --- |
| Host構成テスト `RefereeDriverHostCompositionTests` | 16 passed / 0 failed / 0 skipped | `198ebff9` の前回3失敗を含む。修正前は mock が `matchState` のみで再現失敗。 |
| 通常再開 `ContinueMatchKeepsNormalForceStartWhenItIsTheOnlyReadyManualOffer` | 1 passed / 0 failed | UDP/API双方10–8、提示候補は `FORCE_START` のみ。旧候補ゲートを一時的に外した再現では期待 `[ForceStart]` に対し実送信 `[]` となり失敗。試験後に製品コードを復元。 |
| 合算したローカル対象テスト | 17 passed / 0 failed / 0 skipped | Host構成16件と上記通常再開1件。報告済み実行は前回作業時のもので、今回の準備工程では再実行していない。 |
| 自動CI `.NET tests` run `47397355266`, job `145266321268` | job success。PRコメントに1782件成功・4件skip・0件失敗と記録。 | GitHub の run/Artifact metadata は `head_sha=198ebff9f3e881bcda7336b21a5b10a3c5662010` を示し、通常レビュー対象HEADと一致。 |
| 同runの他job | `ASPIRE-NET-002 Linux packet flow` と `ASPIRE full-stack Linux acceptance` は skipped。 | このCI結果を全受入・実機受入とは扱わない。 |
| CI artifact | ID `15874057137`、`issue81-runtime-bundle-823ceab247acafdab22cac62526ebc02b122ae59-47397355266-1`、SHA-256 `447db969168d081c6f8d7c078adfbbbdabe0bd36244711c8d8ed7f2167a799b1`。 | #81 ランタイム入力の成果物。#216 の得点終了機能の検証証拠には使用していない。 |
| `git diff --check` | exit 0 | `main` base `b82a35c6` から通常レビュー対象 `198ebff9`。 |

## 報告・追跡・保存

- 通常レビューの簡潔な公開記録: [PR コメント #7420521964](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7420521964)。ここに同版CI・16件構成試験・次工程も記録済み。
- 子Todo: [Duck #216 得点差による正規終了](https://kero-todo-sync-pilot.ableisle37.chatgpt.site/todo?view=board#work-todo-577d92cb-481a-43d1-bc2c-1b06bdd875be)。Issue #216 の GitHub コメントは0件。
- `Tracker/Design/tasks-status.md` に #216 の項目はない。同文書は作業分割・整合・進捗同期担当のみ更新できる規則のため、このレビュー準備では編集しない。報告書と引継ぎにPR、Issue、Todo、HEAD、CIを結び付ける。
- 独立最終レビュー報告の予約パス（この報告では本文を作成していない）: `reports/issue216-score-based-match-end-independent-final-review-20261204.md`。
- 通常レビュー詳細報告: `reports/issue216-score-based-match-end-normal-review-20261204.md`。
- 独立レビュー前引継ぎ: `handoffs/issue216-pr217-independent-final-review-pre-freeze-20261204.yaml`。

## 未完事項と次の段階

- この作業時点で実装・通常レビューの必須指摘は残っていない。独立最終レビューは未着手であり、実装担当・通常レビュアーとは別の新規チャット／レビュアーを使う。
- 報告・引継ぎを同じ作業ブランチへコミット・pushした後、PR #217 の公開HEADを読み戻し、独立レビューの `reviewed_implementation_head` として明示する。報告コミット前の `198ebff9...` を新しいPR HEADと取り違えない。新HEADに一致する自動CIが未完了なら、その状態を明示する。手動CIは行わない。
- 最終独立レビューが pass の場合だけ、予約済みパスの報告を別途保存する。報告専用 attestation を作る場合はレビュー対象HEADを第一親とし、差分を予約済み報告パスだけに限定する。独立レビュー後に別のリポジトリ変更を追加しない。
- 実機受入・#128 の試合確認・PR Ready化・マージ・#216 のクローズは別工程であり、この報告はそれらを承認しない。
