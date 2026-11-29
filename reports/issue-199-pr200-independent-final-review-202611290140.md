# Issue #199 / Draft PR #200 独立最終レビュー報告

## 固定対象と管理上の attestation

- repository: `ibis-ssl/Duck`
- Issue: [#199 シミュレーター初期設定の応答期限テストを安定させる](https://github.com/ibis-ssl/Duck/issues/199)
- Draft PR: [#200](https://github.com/ibis-ssl/Duck/pull/200)
- branch: `codex/issue-199-deterministic-simulator-deadline`
- base: `main` / `85b5d7dd54eaed01b2b3421b88394ffba9081213`
- reviewed_implementation_head: `b5735f31b6ef06c2d25a73f961537174e65889f6`
- review range: `85b5d7dd54eaed01b2b3421b88394ffba9081213..b5735f31b6ef06c2d25a73f961537174e65889f6`（実装2コミット）
- reservation_identity: `duck-199-pr200-202611290140`
- reserved_report_path: `reports/issue-199-pr200-independent-final-review-202611290140.md`
- 独立レビューの完了および報告保存日: 2026-11-29 (UTC)

本報告は、完了した独立最終レビュー結果を予約済みの1パスに保存する、管理上の報告 attestation である。技術判定は上記固定実装HEADに適用し、報告コミット自体をレビュー済み実装として扱わない。報告コミットは最大1個、唯一の親を固定実装HEADとし、差分は予約パスへの本報告ファイル追加のみとする。保存前に公開ブランチHEADの一致と予約パス未作成を確認した。生成される報告コミットSHAと公開後の自動CIは報告本文に先取りせず外部に記録する。他の追加コミットがあれば本完了判定は引き継がず、通常検証と新たな独立レビューの手続きが必要となる。

## 独立性と判定

モード: independent_final_review。担当は本独立レビューチャットであり、対象実装・実装修正・通常レビューのいずれにも関与していない。通常再レビュー必須指摘0件という引継ぎ結果のみに依存せず、固定コミットの全差分、直接依存、要件および独立実行結果から判定した。通常レビューの詳細な原報告は本レビューの証跡として直接確認していない。

- verdict: `pass_with_held`（技術的合格）
- 必須修正指摘: **0件**
- findings: [] / severity_records: []
- 対象範囲内の判定阻害となる未探索事項: なし
- held: 別Relay試験・既存依存警告、PR本文の古い記載（後述。いずれも対象実装の合格を阻害しない）

## 要件・変更範囲・独立確認

Issue #199の完了条件は、送信前から開始される期限と試験の時計・起点を一致させ、実時間の下限に依存せず境界を確認し、既存の送信・取消・期限の契約と応答時の動作を維持することである。40msは当該試験の設定値であり、製品の既定期限は変更前後とも5秒である。製品待ち時間の変更、設計書PR修正、他Relay期限試験修正は対象外。

確認した全変更ファイルは次の3件（149行追加、12行削除）。

| パス | 照合結果 |
| --- | --- |
| `Testing/Duck.Testing.RefereeDriver.Host/InitialSetupResponseCapture.cs` | 46–56行: 監視開始時に任意の注入時計を受け取り、`CancellationTokenSource(timeout, timeProvider ?? TimeProvider.System)` で送信前に期限を登録。受信・期限/外部取消の連結・例外処理・ソケット解放の既存契約は不変。 |
| `Testing/Duck.Testing.RefereeDriver.Host/SimulatorBallPlacementFixture.cs` | 32–35、108–158行: 内部クライアントの任意引数から時計を渡す。既定5秒、送信前の捕捉開始、単一UDP送信、送信受付結果を応答待ちなしで返す動作を保持。161–190行の後続観測要求は受信を取り消さず、観測完了後に破棄する。 |
| `Tracker/Tracker.Tests/SimulatorInitialSetupResponseTests.cs` | 48–79行: 40ms登録1件・未発火・未完了を確認し、期限1 tick前で未発火かつ未完了、1 tick進めて1回発火、`no_response_observed` と `within 0.04s` を確認。83–114行: 完了要求後、期限1 tick前で正常UDP応答を返し、状態・データ長・SHA-256・未発火を確認。117–197行: finallyでの期限進行・完了待ちおよび単発手動タイマーを確認。 |

基準コミットの旧試験62行目では送受信確認後に時刻を記録して25ms以上の経過を求めていた。送信前に始まる40ms期限とは起点が異なるため、仕様どおりの実装も失敗し得た。新試験は待機延長・アサーション削除による回避ではなく、同一の注入時計・起点で期限境界を直接検査する置換である。試験の2秒の待機上限はハング防止であり、40msの期限ではない。

送信payload、宛先、要求ID、送信・受信タイムスタンプ、ハッシュ、無応答理由の契約に変更なし。受信開始が送信に先行する順序、観測用取消、送信所有権解放後のソケット破棄、重複初期送信禁止を維持する。既存呼出箇所 `SimulatorControlRelayApplication` および `RefereeDriverApplication` は引数省略時のシステム時計のまま、`MatchControllerWorker` の観測完了呼出も不変。既存の応答・異常応答・外部取消・期限切れ・ソケット所有権・受信エラーの試験も保持した。インターフェース・パッケージ・ビルド設定・CIワークフローは変更なし。

## Coverage dispositions

| criterion | disposition | 根拠 |
| --- | --- | --- |
| 正式要件・設計 | checked_no_finding | Issue #199の完了条件、時計・起点・期限境界・応答時の動作を照合 |
| 正常/境界動作 | checked_no_finding | タイマー登録、発火回数、1 tick前と到達、期限前完了要求後のUDP応答 |
| scope・全変更ファイル・直接依存 | checked_no_finding | 基準コミットからの全3ファイル差分、直接呼出および関連試験を確認 |
| API/データ/設定/互換性 | checked_no_finding | internal型の省略可能な時計引数のみ、従来のシステム時計、payload、製品既定5秒 |
| 送信/取消/ソケット所有権 | checked_no_finding | 受信先行、送信受付と観測分離、linked CTS、sendCompleted後の破棄を保持 |
| error handling・診断 | checked_no_finding | 期限・取消・受信異常・Protobuf異常・応答ハッシュの契約と既存試験を確認 |
| security・secret | checked_no_finding | 新しい権限・secret・公開経路・パッケージ変更なし |
| 試験・検証の十分性 | checked_no_finding | 旧実時間下限を同一時計の厳密境界と応答の回帰試験で置換。独立22件成功、焦点2件×3回成功 |
| exact-head CI | checked_no_finding | 自動CI 46211617286 success、合成マージとhead_shaの一致 |
| 報告・追跡・文書の正確性 | held | PR本文の旧件数・製品期限の表記。親担当へ通知、コード判定を阻害しない |
| 回帰・保守性 | checked_no_finding | 手動時計は試験専用かつ単発、変更は狭く既存の関連試験が通過 |
| 別Relay期限試験・既存依存警告 | held | 対象外、今回修正したとは判定しない |
| full-stack / 実構成の新規受入 | not_applicable | 本Issueの要求外、CIでも該当ジョブはskip |

## 独立実行と exact-head 自動CI

固定候補を隔離コピーへ取得し、そのHEADを確認して既存 .NET SDK 10.0.401 を使用した。既存のNuGetキャッシュを利用し、Protobuf用submoduleは固定されたコミットを使用した。元の作業木は変更せず、HEADも `6cfdd691dd2cd3bbd0a042caf4da173e473313a0` のままであった。報告の保存を除きリポジトリへの書き込みなし。

| 検証 | 結果 |
| --- | --- |
| `git diff --check 85b5d7dd54eaed01b2b3421b88394ffba9081213...HEAD` | exit 0 |
| `SimulatorInitialSetupResponseTests` | 10件成功、0件失敗 |
| `SimulatorControlRelayClientTests` | 12件成功、0件失敗 |
| 対象・関連合わせたローカル独立試験 | 22件成功、0件失敗、exit 0 |
| 焦点2件の反復 1 / 2 / 3 | 各2件成功・0件失敗、全6件成功、各exit 0 |

実行コマンド（1回目）:

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj \
  --filter 'FullyQualifiedName~SimulatorInitialSetupResponseTests|FullyQualifiedName~SimulatorControlRelayClientTests' \
  --logger 'console;verbosity=normal' --verbosity minimal
```

焦点の同一ビルド反復（3回）:

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-build --no-restore \
  --filter 'FullyQualifiedName~CompletingInitialSetupWaitsForBoundedResponseDeadlineInsteadOfCancelingReceive|FullyQualifiedName~CompletingInitialSetupBeforeDeadlineStillObservesUdpResponse' \
  --logger 'console;verbosity=normal'
```

独立ローカルの全テスト網羅実行や実構成受入は今回の指定範囲外であり、下記自動CIを別証跡として記録する。ローカルの生ログは一時領域の `/tmp/duck199-tests.log` および `/tmp/duck199-focus-{1,2,3}.log` に存在したが、保存対象の報告以外へコミットしていない。

- exact CI: [.NET tests run 46211617286](https://github.com/ibis-ssl/Duck/actions/runs/46211617286) / conclusion: **success**.
- test job: [141186390449](https://github.com/ibis-ssl/Duck/actions/runs/46211617286/job/141186390449)。ログで合成マージコミット `9dcdbe204e508df7c67de4f7bdd307dcff03d484` が固定実装HEADを上記baseへマージしたものであることを照合。
- Run dotnet test: **1,636件成功、4件skip、0件失敗**（計1,640件）。Linux publish等の実行済み工程も成功。
- artifact id: `15290112757` / `issue81-runtime-bundle-9dcdbe204e508df7c67de4f7bdd307dcff03d484-46211617286-1`。メタデータのworkflow_run.head_shaと実装HEAD一致を確認。Artifact内容自体の再検証は本Issueの必須 scope ではない。
- ASPIRE-NET-002 Linux packet flow / ASPIRE full-stack Linux acceptance: skip。成功とみなさない。

## 既存失敗の分離、Heldと残余リスク

Issue #199の発端である [CI 46205573619](https://github.com/ibis-ssl/Duck/actions/runs/46205573619) および [CI 46208812586](https://github.com/ibis-ssl/Duck/actions/runs/46208812586) の失敗ログを確認した。両方とも旧 `SimulatorInitialSetupResponseTests.CompletingInitialSetupWaitsForBoundedResponseDeadlineInsteadOfCancelingReceive` の62行目の実時間下限アサーションで失敗した。実装と試験の起点の不一致を除去したが、当時の直接的なスケジューリング要因までは断定しない。

- H199-01 / 親担当・別課題: 旧候補 `8367393c45a4029daeaa6cf773e6520a955ce469` の [CI 46210951097](https://github.com/ibis-ssl/Duck/actions/runs/46210951097) は別の `RuntimeIdentityControlNonCooperativeLivenessTests.RelayReturnsWhenOutputCallBlocksSynchronously(blockWriteLine: True)` の30行目で `TimeoutException` を記録。該当コード・試験は本差分の対象外、未修正、独立再現調査未実施。最新CI成功はこの別試験の不安定性解消を意味しない。
- H199-02 / 親担当: Draft PR本文の旧「9 passed」「既定40msの製品動作」は、実装上の製品既定5秒および最終対象10件・関連12件・試験40msと表記が異なる。非阻害の記載差異として保持し、今回PR本文は変更しない。
- H199-03 / 既存依存の管理者: ローカルrestore/buildで既存依存パッケージのNU190x等の警告と既存コンパイル警告を確認した。パッケージ・設定の差分なし、今回の変更に起因する新規依存の問題ではない。別管理事項とする。

## 保存・公開境界

通常再レビュー必須0件の引継ぎに対し、独立必須0件を確認済み。予約パスのみの管理上の報告コミットを通常pushする権限に限って、親担当の追加入力により保存・公開する。報告後の公開HEAD、唯一の親、変更パス、当該報告HEADに対応する自動CIの状態は外部引継ぎに記録する。実装・設定・設計・追跡・PR本文の変更、手動CI起動、PRコメント投稿、マージは行わない。
