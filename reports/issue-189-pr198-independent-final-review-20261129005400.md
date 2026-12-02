# Duck #189 / Draft PR #198 独立最終レビュー

## レビューの識別と保存条件

- レビュー種別: independent final review（独立最終レビュー）
- 予約識別子: `duck-189-pr198-20261129005400`（kero）
- 予約報告パス: `reports/issue-189-pr198-independent-final-review-20261129005400.md`
- [Issue #189](https://github.com/ibis-ssl/Duck/issues/189)、[Draft PR #198](https://github.com/ibis-ssl/Duck/pull/198)
- ブランチ: `issue-189/apphost-design-diagrams`、ベース: `main`（`85b5d7dd54eaed01b2b3421b88394ffba9081213`）
- reviewed_implementation_head: `f7d2b96253e300d846ae490fa9af32eab8c7c8e7`
- 対象範囲: 上記ベースからレビュー対象 HEAD までの3コミット（`ae221ba6b9dbeb875a2254d11c644a4f7d2b2872`、`ae30cd8999d9f6040eba98be7ca84f775f600f75`、`f7d2b96253e300d846ae490fa9af32eab8c7c8e7`）
- 設計書基準: [CodexSkill 統合版 450cf987fb0954025299758a45eabd838643ee05](https://github.com/ssaattww/CodexSkill/commit/450cf987fb0954025299758a45eabd838643ee05) の [設計書テンプレート](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/references/design-document-template.md) と [図・実装関数対応の基準](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/SKILL.md)

このレビューを担当した独立チャットは、実装・レビュー修正・通常レビューを担当していない。依頼者から通常レビューの必須指摘0件と提示されているが、独立した差分・定義・描画・CI 確認に基づいて判定した。通常レビューの結果そのものを合格の根拠にしていない。レビュー開始時と終了時に公開 PR HEAD の一致を確認した。

本報告は上記の実装 HEAD に対する技術判定を保存する**管理的な報告証跡（report-attestation）**である。技術判定は報告追加前の実装 HEAD にのみ適用される。依頼者が指定した予約パス1件が未作成であり、公開 HEAD が一致する場合に限り、最初の親を reviewed_implementation_head とする報告専用コミットを1件だけ作成する。他のパスは変更しない。証跡コミットの識別子・最初の親・変更パス・公開 HEAD はコミット後にチャットで記録する。以降の別コミットはこの完了証跡を無効にし、必要なレビュー経路を再度実施する。マージを承認する報告ではない。

## 判定

**pass_with_held（保留事項ありの合格）**

必須修正指摘: **0件**。非必須指摘: 1件。Draw.io アプリによる編集・保存・再読込みの往復は未検証。実通信・フルスタックの受入も未検証である。設計文書、図の静的表示、埋め込みモデル、実装との対応および変更範囲で、必須修正を要する問題は認めなかった。

## 差分・要求の照合

製品コード、設定、テスト、CI ワークフローは変更されていない。レビュー対象 HEAD の差分は次の6ファイルである。

| ファイル | 内容 |
| --- | --- |
| [aspire-simulation-test-environment.md](../Tracker/Design/Testing/aspire-simulation-test-environment.md) | 設計正本、図への相対リンク、処理名・実関数・説明の対応表、判定条件と結果 |
| [aspire-apphost-placement.dio.svg](../Tracker/Design/Testing/aspire-apphost-placement.dio.svg) | 配置・責務の全体図 |
| [aspire-apphost-communication.dio.svg](../Tracker/Design/Testing/aspire-apphost-communication.dio.svg) | 通信の全体図 |
| [aspire-apphost-readiness.dio.svg](../Tracker/Design/Testing/aspire-apphost-readiness.dio.svg) | 標準 DCP の準備判定詳細図 |
| [aspire-apphost-shutdown.dio.svg](../Tracker/Design/Testing/aspire-apphost-shutdown.dio.svg) | 標準 DCP の停止と CM4 前景実行の回収詳細図 |
| [issue-189-document-disposition-20261129.md](issue-189-document-disposition-20261129.md) | 関連5文書の処置記録 |

配置・通信・準備・停止の4分離を確認した。全体図は資源・構成要素（型ないしクラス相当）と役割・責務を表す概念図であり、実装関数を架空に割り当てない。詳細図は実在する関数と処理名を示し、図直下の3列対応表を置く。準備図の登録・通知・再検証・資源別判定と、停止図の通知監視・停止・回収・解放が対応している。

新規記載の固定定義行・補足範囲への22リンク（準備図直下13件、補足範囲5件、停止図直下4件）を調べ、定義行が実在することを確認した。参照先4ソースファイル（`BaseSimulationResourceRegistration.cs`、`DcpBaseResourceReadiness.cs`、`DcpBaseResourceOwnershipEventConsumer.cs`、`ContainerIdentityExecHandoff.cs`）は、参照コミット `6cfdd691dd2cd3bbd0a042caf4da173e473313a0` と reviewed_implementation_head の内容が一致した。

### 通信経路と準備確認

旧図の27有向経路を差分から数え、新図と照合した。集約表示は経路を削除したものではない。

| 分類 | 経路数 |
| --- | ---: |
| SSL-Vision 10020 | 5 |
| 追跡情報 11010 | 6 |
| 審判情報 11003 | 4 |
| 準備確認の受信証跡 | 3 |
| CM4 制御・応答 UDP | 4 |
| RefereeDriver の制御 API | 1 |
| ブラウザー・TCP 接続 | 4 |
| 合計 | **27** |

準備確認の受信証跡は simulator → Duck、Game Controller → RefereeDriver、Duck → DebugHost と送受信主体を明示する。AppHost の資源登録、RuntimeHost・DebugHost の受信診断、RefereeDriver の単一受信・自身診断の実装を照合した。各資源の現行所有・識別・世代、診断結果と新しさの区別は保持される。外部イメージの実通信・未確定制御契約を検証済みと主張していない。

`DcpBaseResourceReadinessHealthCheck.CheckHealthAsync` は一呼出しで一つの確認方法を選ぶ。Simulator・Crane・Game Controller の検査条件と登録状態へのフォールバック、取得前後の所有照合、診断期限、失敗・取消、復号件数の基準と増加・減少・同値時の分岐を定義と対照した。通知反映と再検証要求、独立した所有照合、独立したヘルスチェックの境界を確認した。

### 停止・回収

[回収処理の定義](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/DcpBaseResourceReadiness.cs#L1040-L1073) と図・対応表・本文が、次の3条件で一致する。

- `session is not null`
- `sessionResourceStopped`
- `session.Completion.IsCompletedSuccessfully`

3条件すべてが成立した場合だけ回収する。終了値0は条件ではない。排他待ち中の取消では回収を開始しない。解放処理 `DisposeAsync` が例外終了した場合、同じ前景実行の管理情報解除へ進まず、正常回収とはならない。取得済みの排他は `finally` で解除する。現行の終端通知確認とホスト停止時処理の独立性を維持し、停止通知の順序や回収成功を保証していない。DCP の停止・削除は外部機構と明記される。

### 関連文書の扱いと非侵入

[文書処置記録](issue-189-document-disposition-20261129.md) の5件と原本を照合した。

- `aspire-004a-workflow.md`: 製品仕様と作業手順を区別して履歴保持。
- `aspire-006c2-integration-plan.md`: 比較結果の生成・表示の固有設計を #187 に委譲し、当時の計画を保持。
- `issue114-positive-readiness-tracking.md`: 正本で扱うべき契約を識別し、実測・当時の未確認事項を残す。#114 の closed/completed を確認。
- `issue49-kickoff-api-phase-followup.md`: 既存開始契約の変更は #160 に委譲し、履歴保持。
- `issue49-positive-readiness-followup.md`: 準備だけの証拠を試合完走に拡大せず、履歴保持。

#160 の HEAD `32926a24cf9915654f01b12f1a9d5af6c612ed7c`、共通ベース `68ff65fbfedd5e933b553d6ce4f5d3ea535f33fa`、#198 のベースとレビュー対象 HEAD を照合した。共通変更パスは設計正本のみで、`git merge-file -p` による3-way照合は競合0（終了コード0）。#187 の対象である DebugHost 固有設計ファイルは変更されていない。#185 を自動終了せず、PR 本文は #189 に紐づけている。

## 検証

### 静的描画と埋め込みモデル

Inkscape の PNG 出力で、4図の原寸と幅360pxを独立に再描画し、8画像を目視した。文字・枠・矢印・分岐を追えることを確認した。

| 図 | 原寸 | 幅360px |
| --- | --- | --- |
| 配置 | 480 × 1004 | 360 × 753 |
| 通信 | 480 × 1552 | 360 × 1164 |
| 準備 | 480 × 1538 | 360 × 1154 |
| 停止 | 480 × 1180 | 360 × 885 |

4件の埋め込み `mxfile` / `mxGraphModel` を XML として解析し、参照先のないエッジ・親要素の欠落・静的 SVG にないモデルラベルがないことを確認した。これは **静的描画およびモデル構造の検証**である。Draw.io アプリの編集往復の検証ではない。

### 文書検査

レビュー時に対象 HEAD のファイルを取得し、既存の文書検査環境を使用した。

| 検査 | 結果 |
| --- | --- |
| textlint | 合格 |
| CSpell | 既存92件、新規0件（終了コード1。ベースとの指摘内容比較で差分なし） |
| 用語検査 | 既存181件、新規0件（終了コード1。ベースとの指摘内容比較で差分なし） |
| 相対リンクと固定定義行 | 欠落なし |
| 差分の空白検査 | 指摘なし |

`reports/` は Markdown 検査の対象除外設定に従う。処置記録自体は本文とリンクを目視確認した。既存指摘を文書検査の全件合格とは扱わない。

### exact-HEAD CI

[CI #46207818815](https://github.com/ibis-ssl/Duck/actions/runs/46207818815)（`.NET tests`、attempt 1）は、`head_sha=f7d2b96253e300d846ae490fa9af32eab8c7c8e7`、`event=pull_request`、`status=completed`、`conclusion=success` と確認した。

| ジョブ | 結論 |
| --- | --- |
| test（141174458356） | success |
| ASPIRE-NET-002 Linux packet flow（141174459625） | skipped |
| ASPIRE full-stack Linux acceptance（141175318057） | skipped |

`test` の .NET テスト、CM4 ネイティブのビルド・テスト、デスクトップ受入ポリシー・記録保持組成、Linux 配布出力確認のステップは成功と表示された。失敗時の診断・成果物ステップは skipped。成果物 `issue81-runtime-bundle-0f6d09550ec867a4e237503a3af3381630d850c1-46207818815-1`（ID 15288542784）が列挙されたことを確認したが、成果物内容は検査していない。実機通信やスキップされた受入ジョブの成功を意味しない。

## 指摘・確認範囲・残るリスク

### 必須指摘

なし（0件）。

### 非必須指摘

- **IFR-189-001**（低／記録上の不整合、必須修正なし）。場所: PR #198 本文「既存設計文書1件・図4件のみの変更」。実際の PR 差分はこれらに文書処置記録1件を加えた計6ファイルであり、PR 本文の件数が古い。変更範囲の説明精度に影響するが、設計・製品コード・受入条件を変更する不備ではない。将来、PR 本文説明を実態と合わせることを推奨する。この報告の保存では PR 本文を変更しない。

### 保留・未検証

- Draw.io アプリの編集・保存・再読込みの往復。レビュー環境に Draw.io CLI がなく未実行。静的 SVG の表示・埋め込み XML の構造検証をアプリ上の編集成功に置き換えない。残るリスクは、アプリの再描画や保存後表示の差異である。必要なら Draw.io が利用可能な環境で別の確認を行う。
- 実機通信およびフルスタック受入は文書だけのレビューの範囲外。該当 CI 2ジョブは skipped。外部契約や OS 固有の実到達性の成立を主張しない。

### カバレッジ

| 観点 | 処置 |
| --- | --- |
| 要求・設計への適合、図と実装の対応 | checked_no_finding |
| 条件・境界・失敗処理、取消・解放診断 | checked_no_finding |
| 変更ファイル・直接依存、別 PR/Issue への非侵入 | checked_no_finding |
| 製品 API・データ・設定・ワークフローへの影響 | checked_no_finding（製品差分なし） |
| セキュリティ・秘密情報 | not_applicable（製品コードや秘密情報の変更なし。設計の所有境界を確認） |
| 静的描画、XML、相対リンク、文書検査、exact-HEAD CI | checked_no_finding（既存指摘・skip を明示） |
| 報告、追跡、文書の正確性 | checked_finding（非必須 IFR-189-001） |
| Draw.io アプリでの編集往復 | held |
| 実通信・フルスタックの実測 | held（範囲外、CI skipped） |
| 回帰・保守性 | checked_no_finding（変更範囲と参照先を照合済み） |

実装変更、既存報告や PR 本文の変更、製品・設定の変更、手動 CI、マージは行わない。技術判定は reviewed_implementation_head に固定し、この予約報告だけを証跡として追加する。
