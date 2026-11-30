# Issue #188 独立最終レビュー結果

## 対象・判定

- リポジトリ：ibis-ssl/Duck
- [Issue #188](https://github.com/ibis-ssl/Duck/issues/188)／[Draft PR #194](https://github.com/ibis-ssl/Duck/pull/194)、親課題 #185
- ブランチ：`docs/issue-188-runtimehost`、比較元：`main`（`6cfdd691dd2cd3bbd0a042caf4da173e473313a0`）
- `reviewed_implementation_head`：`3f5e6873b2c2a7356212e7164859c5bf069b2294`
- 初回独立レビュー対象は上記 HEAD。独立レビュー後の修正・限定再確認はない。
- 独立担当の判定：**pass_with_held**。必須指摘0件。
- 独立担当は実装・通常レビュー・その修正に未関与。CI 進行中で開始を見送った前回と同一の担当で、2026-11-28 UTC に一度の独立技術レビューを実施した。複数作業領域があるが、単一担当で実施し、分解・並行レビューなし。個別の実行プロファイルは親の管理証跡に委ね、この報告では未確認のため補わない。
- 判定は上記の固定実装 HEAD に対するものであり、本報告の保存コミットを技術レビューしたことを意味しない。

## 開始条件・報告予約

固定候補の第一親 `c52eba82051a53c613a777b777e989ededc93a24` からの変更は [通常レビュー報告](issue-188-normal-review-20261128.md) 1ファイルの追加のみ。親がこれを確認済みで、独立担当も GitHub のコミット情報で再確認した。通常レビューでの必須 R-188-01～04 は解消済みと記録されている。

前回は exact 自動 CI #46178862836 が進行中のため、予約もレビューも行わなかった。2026-11-28 に PR HEAD と同 CI の完了・成功を再取得し、固定候補の省略されていない全 Git ツリー上で、本報告の予約先にファイルが存在しないことを確認した。以下をレビュー前の一度限りの予約として記録した。

| 項目 | 内容 |
| --- | --- |
| `reservation_owner` | `review-enforcer` |
| `reservation_identity` | `duck-188-pr194-20261128190100` |
| `pre_reserved_report_path` | `reports/issue-188-independent-final-review-20261128190100.md` |
| `reservation_timestamp_utc` | 2026-11-28 19:10:44 UTC |
| `reservation_state` | `metadata_only` |
| `report_writer_invoked`（予約時） | false |

レビュー終了時の 19:14:56 UTC に PR HEAD 不変と予約先不存在、exact CI の成功を再照合した。予約の再発行、レビュー前の報告本文の作成は行っていない。

## 範囲と根拠

#188 の完了条件は、RuntimeHost の処理・条件・結果、単体起動と開発構成、目的・方針・実装詳細・受け入れ条件・テストの設計を、編集可能な図、条件・具体例の表とともに整備し、文書の扱い・検証を記録すること。製品コード・設定・挙動は変更しない。#170 の汎用設定合成、#128 の試合準備と開発用転送の詳細、UI・MCAP の契約は既存課題・文書へ委ねる。

CodexSkill の `review-enforcer`、`review-worker`、`design-doc-maintainer`、`drawio-diagrams` を確認し、#188 の指定する[設計書テンプレート](https://github.com/ssaattww/CodexSkill/blob/e401662491695e51d0b8a2d8771c8426dd2b01f1/skills/design-doc-maintainer/references/design-document-template.md) と照合した。レビュー時に確認した CodexSkill main は `7d43d1d8b5b51d01c3598f32e4da6d34dd3cdc71`。

変更ファイルは、基準版と候補版の省略されていない Git ツリーを全比較して次の6件に限定されることを確認した。

- [設計書](https://github.com/ibis-ssl/Duck/blob/3f5e6873b2c2a7356212e7164859c5bf069b2294/Tracker/Design/RuntimeHost/runtime-host-plan.md)
- [全体図](https://github.com/ibis-ssl/Duck/blob/3f5e6873b2c2a7356212e7164859c5bf069b2294/Tracker/Design/RuntimeHost/runtime-host-overview.dio.svg)
- [単体図](https://github.com/ibis-ssl/Duck/blob/3f5e6873b2c2a7356212e7164859c5bf069b2294/Tracker/Design/RuntimeHost/runtime-host-standalone.dio.svg)
- [開発図](https://github.com/ibis-ssl/Duck/blob/3f5e6873b2c2a7356212e7164859c5bf069b2294/Tracker/Design/RuntimeHost/runtime-host-development.dio.svg)
- [実装・検証記録](https://github.com/ibis-ssl/Duck/blob/3f5e6873b2c2a7356212e7164859c5bf069b2294/reports/issue-188-runtime-host-design-verification-20261128.md)
- [通常レビュー報告](https://github.com/ibis-ssl/Duck/blob/3f5e6873b2c2a7356212e7164859c5bf069b2294/reports/issue-188-normal-review-20261128.md)

製品コード、設定、テスト、ワークフロー、履歴資料そのものの変更はない。PR は Draft のままで、`Closes #188` のみを使用し、親課題 #185 を自動終了しない。

## 技術レビューと網羅性

独立担当は通常レビューの結論をそのまま採用するのではなく、候補の設計・図・実装根拠・検証記録を照合した。レビュー時のローカル実行環境は Linux / Bash。既存 Duck 作業木は基準版 HEAD のまま変更せず、候補の変更ファイルを GitHub から独立した一時領域に取得し、Git blob SHA の一致を確認した。直接依存のコード・設定・テスト・参照文書・ワークフロー等54ファイルについても基準版の作業木の実バイトおよび候補ツリーの SHA 一致を確認した。文書検査の設定等21ファイルは候補と一致する基準版から隔離領域に取得した。

| 対象・基準 | 確認内容 | 判定 |
| --- | --- | --- |
| 要件・設計・文書構成 | 目的、方針、実装詳細、S-01～07、AC-01～05、T-01～05の対応。各文書の更新・委譲・履歴保持を記録 | `checked_no_finding` |
| 起動・構成・既定値 | `RuntimeHostCommandLine`、`RuntimeTrackerConfigurationResolver`、`RuntimeHostOptions` と設定ファイル・DI登録を照合。sim/default/fast、空・未知の指定、16 ms の既定周期と非正値拒否、10 ms 順序補正との区別 | `checked_no_finding` |
| 受信・バッファ・周期 | `RuntimeVisionReceiverService`、`RuntimeVisionPacketBuffer`、`RuntimeHostLifecycleService`、`RuntimeHostOperationLoop` を照合。復号失敗の記録・破棄・受信継続、受信と周期処理の独立性、カメラごとの最新分・検出情報なしの別枠、受信時刻順の取り出し・消去、追跡無効・未処理なしの分岐。A/B/C は同じ周期内の説明例 | `checked_no_finding` |
| 確定と出力 | `TrackerCoordinator.Dispatch.cs` と `UdpTrackerPacketPublisher.cs` により確定0件で新規追跡結果の更新・送信なし、確定時の更新・公式形式の生成、UDP送信無効時も状態更新・パケット生成、送信失敗統計を照合。形状変更による消去は新規結果更新とは別 | `checked_no_finding` |
| API・データ・開発構成 | AppHost の Windows／Docker 配置と `sim` のポート、製品側マルチキャスト・境界ユニキャスト、転送の分離。match 分岐の `Tracker__PublishUdp=false`、`Tracker__Receive__Enabled=true` と `224.5.23.2:11010` 受信、外部観測の診断経路を `Testing/Duck.Testing.AppHost/Program.cs` と受信サービスで照合 | `checked_no_finding` |
| UI・MCAP 等の依存境界 | RuntimeHost／Core の表示・再生依存禁止、DebugHost の読み取り用スナップショット・診断採取周期を既存の設計と契約テストで確認。別 PR #193 は未統合で取り込まない | `checked_no_finding` |
| テスト・検証の適切性 | 既存テストの対象と assertion を照合。再周期の重複防止、確定0件・非送信、構成別観測を未実施の追加計画として区別 | `checked_no_finding` |
| 図・表示・リンク | 下記の独立静的描画、埋め込みモデル・相対リンク確認 | `checked_no_finding`（Draw.io本体・実ブラウザーは保留） |
| 変更範囲・回帰・保守性 | 全ツリー比較で製品変更なし。用語と境界、委譲、既存文書の取り扱いを確認 | `checked_no_finding` |
| CI・報告・追跡 | 下記 exact CI、通常報告の時系列、旧 PR #67 の重複・分担を照合 | `checked_no_finding` |
| セキュリティ・秘密情報 | 製品のセキュリティ境界・資格情報・設定に変更なし。SVG の外部画像参照なし。侵入試験等は対象外 | `not_applicable` |

独立レビューの必須指摘は0件。通常レビュー報告の必須 R-188-01～04（受信・分岐、テスト計画、base/match、#67 分担）についても残存する問題は認めなかった。重要度の再分類はない。必須指摘の修正・限定再確認は発生しておらず、対応完全性マトリクスは対象外。

### #67 との重複

[旧 Draft PR #67](https://github.com/ibis-ssl/Duck/pull/67) の HEAD `dff81bd3e924d161c51c18815d75d34e7d9f0791` の対象文書差分（4行追加・4行削除）を独立取得した。BOM、目的段落、カメラごとの未処理最新パケット、用語脚注の重複が検証記録と一致する。#67 の対象は #66 の文章改善、#194 は #188 の設計整備。#67 自体を変更せず、取り込み順・統合判断を今回の範囲外とすることを確認した。

## 独立検証

### 図

候補の SVG データを取得し、Git blob SHA の一致を確認してから Inkscape 1.4 で SVG を直接 PNG に描画した。3枚それぞれ原寸と360 px幅を描画して終了0、画像をすべて目視した。埋め込み非圧縮 mxfile / mxGraphModel と独立 SVG のラベル、矢印数、接続元・接続先、分岐を照合した。ID の一意性、親・接続・幾何情報も確認した。

| 図 | 原寸 | 360 px 幅 | 埋め込みモデル | 目視 |
| --- | --- | --- | --- | --- |
| 全体 | 540×645 | 360×430 | 6頂点・5矢印 | ラベル・方向・切れ・重なりを確認 |
| 単体 | 600×1515 | 360×909 | 21頂点・23矢印 | 受信／周期の分岐・合流、復号失敗と送信可否を確認 |
| 開発 | 540×792 | 360×528 | 7頂点・6矢印 | 転送方向・ポート・境界を確認 |

図に関する必須指摘なし。描画に際し Inkscape の環境由来の警告はあったが、各画像を取得・確認できた。Draw.io CLI のモデル再描画は3枚とも独立に試みたが、未導入で終了127・出力なし。アプリ本体での再描画・編集往復は未確認。埋め込み XML と静的 SVG の一致から、アプリ本体による再描画・編集往復の成功を推定しない。一時ファイルは確認後に削除した。

### 文書

候補と一致する設計書を、候補と一致する文書検査設定等をコピーした一時領域に置き、既存の依存を使った。対象を明示した以下の検査を独立実行した。

| 検査 | 結果 |
| --- | --- |
| `npm run lint:md:text -- --files Tracker/Design/RuntimeHost/runtime-host-plan.md` | 終了0 |
| `npm run lint:md:spell -- --files Tracker/Design/RuntimeHost/runtime-host-plan.md` | 終了0、1ファイル、指摘0 |
| `npm run lint:md:whitelist -- --files Tracker/Design/RuntimeHost/runtime-host-plan.md` | 終了0 |
| 相対リンクの候補 Git ツリー照合 | 設計書20件、検証記録9件、すべて実在。README 見出しと一致 |
| `git diff --no-index --check`（6変更ファイル対基準版または /dev/null） | 空白指摘なし。差分ありのため終了1 |

検証記録の過去のブラウザー確認は過去の HEAD に対するもの。独立担当は今回の HEAD で画面操作・実ブラウザー確認をしていない。製品テストはローカルで新規実行していない。

### exact 自動 CI

[.NET tests run #46178862836](https://github.com/ibis-ssl/Duck/actions/runs/46178862836) は `pull_request`、attempt 1、`head_sha=3f5e6873b2c2a7356212e7164859c5bf069b2294` に一致し、2026-11-28 19:03:57 UTC に完了・成功。開始前と終了時に再取得した。

| ジョブ | ID | 結果 |
| --- | --- | --- |
| test | 141083664534 | 成功。CM4 native code のビルド・テスト、.NET テスト、Dockerなしの既存確認、Linux発行成果物検査等が成功 |
| ASPIRE-NET-002 Linux packet flow | 141083665897 | スキップ |
| ASPIRE full-stack Linux acceptance | 141084653586 | スキップ |

test ログの `Tracker.Tests.dll (net10.0)` は1635件成功、4件スキップ、0失敗（計1639件）。上記 Aspire 2ジョブは実試合・通信の合格証跡にしない。追加受け入れ計画の遂行や実機確認とは別である。

文書の静的検証にはローカル実行環境を利用できた（`local_execution_available`）。製品側の検証証跡は親の指定による上記 exact 自動 CI であり、独立担当による追加の製品テスト・手動 CI はない。

## 残る保留と範囲外

- Draw.ioアプリ本体でのモデル再描画および編集往復：CLI未導入で未確認。
- 対象HEADの実ブラウザー表示、スマートフォン実UI：未実施。原寸および360 px幅の静的描画とは区別する。
- Windows／Dockerの実機環境・実通信、追加の確認計画、実試合の受け入れ：未実施。既存自動CIの成功および2つのAspireジョブのスキップと区別する。非管理者Windowsアカウントでの起動も対象外で保留。
- #67の取り込み順や重複差分の統合判断、#128・#170の実装・受け入れ、UI／MCAP／AutoRefの実装は対象外。

必要な技術レビュー範囲に判定を妨げる未探索領域は認めなかった。これらの保留は成功扱いせず、今回の文書整備の技術判定は **pass_with_held（必須0件）** とする。

## 保存と管理的証跡の境界

本報告は独立最終レビュー結果を同じ予約先へ初めて保存する、単一の管理的証跡（`report_attestation_commit`）である。報告作成時点では以下の状態とする。

- `technical_head` / `administrative_parent`：`3f5e6873b2c2a7356212e7164859c5bf069b2294`
- 技術HEADの検証・commit・push・exact CI：確認済み
- 管理的証跡：`commit_pending`、`push_pending`、`ci_wait_pending`
- `report_attestation_head`：生成前のため未確定。コミット後の SHA は報告外の引継ぎに返す。

この管理的コミットは上記の固定HEADを第一親とし、予約済みの本報告1パスの追加だけを許容する。ほかの製品コード・設計・設定・ワークフロー・スキル・追跡・引継ぎ文書を変更しない。差分を検査後、通常 push し、新しい exact HEAD の自動CIを別途確認する。以後の Git コミットによって完成状態は無効となり、通常の修正検証と同一独立担当による指摘・CI差分限定の確認が必要になる。

PR本文の変更、手動CI、実機、マージは行わない。合格はマージ許可を意味しない。
