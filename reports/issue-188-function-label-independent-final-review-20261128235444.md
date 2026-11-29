# Issue #188 図の実装関数名整備後の独立最終レビュー結果

## 対象と判定

- リポジトリ：`ibis-ssl/Duck`、[Issue #188](https://github.com/ibis-ssl/Duck/issues/188)／[Draft PR #194](https://github.com/ibis-ssl/Duck/pull/194)、親課題 #185。
- ブランチ：`docs/issue-188-runtimehost`、比較元：`main` の `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 変更前の本人確認対象：`283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f`。
- 通常レビュー対象の技術版：`35be91290a790bad6a3e2f70b7549d7f77785ce2`。
- `reviewed_implementation_head`：`8855487063211aa0ec1cb0759d8002ad3bef4376`。第一親は上記技術版、追加は [通常レビュー記録](issue-188-function-label-normal-review-20261128.md) 1ファイルのみ。
- 独立技術レビュー判定：**pass_with_held**（必須指摘0件）。判定は上記 HEAD に対するものであり、管理的証跡のコミットそのものを技術レビューしたことを意味しない。
- 実装・通常レビューには未関与の独立担当が本人指摘による技術差分を新しく確認した。以前の独立担当と同一であり、旧判定・旧報告を今回の承認として流用しない。対象、図、実装定義、検証記録および CI を単一担当で確認し、レビューの分解・並行実行は行わない。担当の個別の実行プロファイルは親の管理証跡に委ね、本報告に未確認の値を補わない。

## 予約・固定対象の確認

前回の依頼はレビューと証拠の返却のみで、報告予約・保存・push は別途扱うとの指示だった。固定候補に対する独立技術確認は 2026-11-28 23:52:00 UTC までに完了し、同時点で PR HEAD 不変および exact 自動 CI の成功を確認した。

今回の別途の保存依頼を受け、PR HEAD、候補の全 Git ツリー、exact CI、既存管理 checkout の正規 origin の公開ブランチ先を確認した。隔離 checkout の HEAD と作業木を確認し、予約先が候補ツリーにもローカルにも存在しないことを確認したうえで、今回版の予約を一度だけメタデータとして記録した。

| 項目 | 内容 |
| --- | --- |
| `reservation_owner` | `review-enforcer` |
| `reservation_identity` | `duck-188-pr194-function-label-20261128235444` |
| 予約先 | `reports/issue-188-function-label-independent-final-review-20261128235444.md` |
| 実際の予約時刻 | 2026-11-28 23:54:44 UTC |
| 予約時の状態 | `metadata_only`、報告本文なし、report-writer 未起動 |
| 予約後の固定・証拠再照合 | 2026-11-28 23:55:02 UTC、対象 HEAD 不変、既レビュー済み6ファイルの SHA 一致、exact CI 成功、予約先不存在 |

今回の予約は先行技術レビュー後、今回の固定・証拠再照合前である。前回の技術レビュー開始前に予約されたとは主張せず、厳密な事前予約の時系列とは区別する。別途の保存依頼に従って予約時刻を遡及せず記録する。固定後に対象・レビュー証拠の同一性を再照合し、先行レビューの結論を維持した。新しい網羅レビュー・変更修正は行っていない。以前の独立報告・予約は変更しない。

## 要件・範囲

本人指摘は各図の各処理ブロックに実装関数名を書き、図の直下に同じ処理名・関数名・短い説明・固定された定義参照を表で併記すること。概念や外部実装の架空関数名は付けない。#188 の元の設計整備範囲と処理の意味は維持し、製品コード・設定・挙動・テスト・ワークフローを変更しない。

CodexSkill の review-worker、review-enforcer、design-doc-maintainer、drawio-diagrams と設計書テンプレートの図・実装対応基準、および親の指定した固定候補と通常レビュー記録を根拠とした。保存時には取得した CodexSkill main `450cf987fb0954025299758a45eabd838643ee05` の review-enforcer、report-output-manager、report-writer を参照した。

独立担当は `283530ab0..88554870` を GitHub の比較と省略されていない全ツリーで確認した。変更は以下の6ファイルのみ。旧通常・独立レビュー報告、コード、設定、テスト、ワークフローは変更なし。

- [RuntimeHost 設計書](https://github.com/ibis-ssl/Duck/blob/8855487063211aa0ec1cb0759d8002ad3bef4376/Tracker/Design/RuntimeHost/runtime-host-plan.md)
- [全体図](https://github.com/ibis-ssl/Duck/blob/8855487063211aa0ec1cb0759d8002ad3bef4376/Tracker/Design/RuntimeHost/runtime-host-overview.dio.svg)
- [単体図](https://github.com/ibis-ssl/Duck/blob/8855487063211aa0ec1cb0759d8002ad3bef4376/Tracker/Design/RuntimeHost/runtime-host-standalone.dio.svg)
- [開発図](https://github.com/ibis-ssl/Duck/blob/8855487063211aa0ec1cb0759d8002ad3bef4376/Tracker/Design/RuntimeHost/runtime-host-development.dio.svg)
- [関数名整備の検証記録](https://github.com/ibis-ssl/Duck/blob/8855487063211aa0ec1cb0759d8002ad3bef4376/reports/issue-188-function-label-verification-20261128.md)
- [関数名整備後の通常レビュー記録](https://github.com/ibis-ssl/Duck/blob/8855487063211aa0ec1cb0759d8002ad3bef4376/reports/issue-188-function-label-normal-review-20261128.md)

レビュー時の実行環境は Linux / Bash、既存 Duck checkout はクリーンな基準版 `6cfdd691`。変更前後の図と設計書および新規報告を一時領域へ取得し、Git blob SHA を照合した。固定リンクの17ソースは基準版作業木・固定リンク版・候補ツリーの実バイトと SHA が一致することを確認した。一時領域は検査後に削除した。

## 独立技術確認

### 図・対応表・固定された定義

| 図 | ブロック／対応表の行 | 頂点／矢印 | 原寸 PNG | 幅360 px PNG |
| --- | --- | --- | --- | --- |
| 全体配置 | 6／6 | 6／5 | 615×682 | 360×399 |
| 単体処理 | 21／21 | 21／23 | 660×1974 | 360×1077 |
| 開発構成 | 7／7 | 7／6 | 540×1095 | 360×730 |
| 合計 | 34／34 | 34／34 | 3枚 | 3枚 |

全34ブロックと図の直下の34行について、処理名（図の改行は表の空白に対応）、関数名、外部実装・分岐結果の表記を照合した。28ブロックは実在する関数名、外部実装4件・分岐結果2件は架空の関数名を作らない区別となっている。固定コミット `283530ab0` を参照する定義リンク38件（22種類・17ソース）をすべて読み、宣言行の関数名と一致することを確認した。

| 処理 | 実装の照合根拠 | 判定 |
| --- | --- | --- |
| 全体の配置・責務 | `BaseSimulationResourceRegistration.Add` による開発資源登録、`AddRuntimeHost` と `ProcessLatestPacket`、`TrackerCoordinator.ProcessPacket`、`VisionLiveDisplaySnapshotProvider.CaptureRenderTickSnapshot` の定義と役割 | `checked_no_finding` |
| 起動・設定と検証 | `ApplyOverrides` 内の `ValidateProfileArguments`、`Resolve` 内の `ResolveProfile`、`AddRuntimeHost` の起動時検証登録を確認 | `checked_no_finding` |
| 受信・周期・バッファ | 受信側と周期側の `RunAsync` を型・定義参照で区別。 `ProcessDatagram`、`RecordDecodeFailure`、`StorePacket`、`TryTakeLatestBatch`、`WaitForNextTickAsync`、`ProcessLatestPacket` を照合 | `checked_no_finding` |
| 確定・更新・送信 | `DispatchResult` の確定イベント、`UpdateLatestFrame`、`Generate`、`Publish` の送信設定分岐を確認。残る入力処理・次周期を上位処理が担う | `checked_no_finding` |
| 開発構成の転送 | Linux 側の entry point と Windows 側の `ExecuteTransferAsync` から `UdpTransfer.RunAsync`、両方向の `ForwardAsync` への接続を確認。RuntimeHost の受信・周期処理・送信関数を照合 | `checked_no_finding` |
| 図と表の整合 | 各図の表が同じ処理名・関数名・短い説明・固定定義リンクを持つ。外部実装と独立した関数のない分岐結果に架空名なし | `checked_no_finding` |

### 描画・モデル・退行

候補SVGの独立した原寸と幅360 pxのPNGを Inkscape で生成した。全6画像を目視して日本語、関数名、矢印方向、分岐、文字切れ・重なりを確認した。埋め込まれた非圧縮 mxfile / mxGraphModel のラベル、ID、親、接続元・接続先、矢印の端点・経由点と静的SVGを照合した。全34頂点のラベルと34矢印の接続関係が一致し、矩形の座標も対応した（単体のレーン見出し2件はモデル上の白い枠に対応する静的テキスト）。外部画像参照なし。

旧版と比較して頂点ID・親・有向接続を維持。単体図の保存から受信待ちに戻る矢印にあった「受信継続」のラベルを省いているが、帰路と本文の説明は残る。受信と周期処理の独立性、最新値バッファ、16 ms の既定値、確定0件、UDP送信無効時の分岐、10020／11010 UDP、base／match の区別、UI・MCAPへの責務分離に退行は認めない。

設計書本文の既存行はすべて維持されており、図の説明と対応表の45行追加のみ。旧通常レビューの必須R-188-01～04（受信・分岐、テスト計画、base/match、#67の分担）の解消状態に退行なし。旧PR #67 や取り込み順の判断は対象外で、旧報告・設計の履歴を変更しない。

## 指摘・判定

**今回の必須指摘0件。** 必須指摘の修正・限定再確認は発生していないため、修正対応の完全性マトリクスは対象外。過去の指摘の重大度を再分類しない。

任意改善（以下のみを理由とした変更は要求しない）：

- 全体図の AppHost に旧図の「開発時のみ」を併記すれば、単体起動には不要という区別が図だけでも明確になる。
- 起動・設定解決の関数を `ApplyOverrides` → `AddRuntimeHost` → `Resolve` の実際の呼出関係に近い順にするか、列挙順は実行順ではないと明記できる。周期の検証は `AddRuntimeHost` が起動時検証を登録し、起動時に評価されることを明記するとさらに正確になる。

変更範囲、要件・設計準拠、正しさ・例外、図・表・定義、テスト計画と既存テスト、直接依存、CI と報告の時系列、回帰・保守性は独立確認で `checked_no_finding`。製品のセキュリティ境界・資格情報等に変更がないため、その実装テストは対象外（`not_applicable`）。判定を妨げる未探索領域は認めなかった。

## 検証と CI

候補と一致する設計書、基準版と候補で一致する文書検査設定等21ファイル、既存依存を用いた隔離領域で以下を実行した。

| 項目 | 結果 |
| --- | --- |
| textlint、CSpell、許可一覧 | 対象設計書を明示して3種とも終了0。CSpell 指摘0 |
| 相対リンク | 設計書20件、検証記録4件、すべて候補ツリー上で実在 |
| 差分空白チェック | `git diff --no-index --check` で6変更ファイルに空白指摘なし（差分ありのため終了1） |
| GitHub blob HTML・raw | 検証記録および通常レビューに既存の確認結果あり。独立担当は候補の Git blob SHA と内容を直接照合 |
| 製品テストの独立実行 | 行っていない。既存の自動CIの結果と区別 |

| 自動 CI | 対象 | トリガー・結果 |
| --- | --- | --- |
| [46202561505](https://github.com/ibis-ssl/Duck/actions/runs/46202561505) | `35be91290a790bad6a3e2f70b7549d7f77785ce2` | pull_request、完了・成功 |
| [46203190896](https://github.com/ibis-ssl/Duck/actions/runs/46203190896) | `8855487063211aa0ec1cb0759d8002ad3bef4376` | pull_request、完了・成功（2026-11-28 23:49:18 UTC） |

候補の exact CI では test ジョブ 141159819122 が成功、ログの .NET テストは1635成功・4スキップ・0失敗（計1639）。ASPIRE-NET-002 Linux packet flow（141159820405）と ASPIRE full-stack Linux acceptance（141160545437）はスキップ。技術版CIでもこれら2ジョブはスキップだった。実試合・実通信の合格証跡として扱わない。

文書・図の独立静的検査はローカル実行が可能（`local_execution_available`）。製品側の検証証跡は親の指定する exact 自動CIであり、追加製品テスト・手動CIは行わない。

## 保留・限界

- Draw.io CLI が未導入であり、3 SVG のモデル再描画を独立に試行したが各終了127、出力なし。Draw.io 本体の再描画・編集往復は未確認。埋め込みモデルと静的 SVG の一致をアプリ本体での編集往復成功と扱わない。
- 候補版での実ブラウザー表示・スマートフォンUI、実機・実通信・実試合、追加の製品テスト計画、非管理者 Windows アカウントでの動作は未確認。
- 旧PR #67 の統合判断、#128／#170、UI／MCAP／AutoRef の実装は対象外。
- 厳密なレビュー前予約の時系列とは異なる点を上記の通り明示した。先行独立技術レビューと今回の固定対象・証拠再照合は同じ候補 SHA であり、技術判定を変えない。

保留を成功と扱わず、本人指摘修正後の技術判定を **pass_with_held（必須指摘0件）** とする。

## 管理的証跡としての保存

本報告は今回版の独立レビュー結果を今回の新規予約先に1回だけ保存する、管理的証跡（`report_attestation_commit`）である。

- `technical_head` / `administrative_parent`：`8855487063211aa0ec1cb0759d8002ad3bef4376`
- 保存前の技術HEADの commit / push / exact CI：確認済み
- 管理的証跡：`commit_pending`、`push_pending`、`ci_wait_pending`。コミットSHAは生成後に報告外の引継ぎへ返す。

第一親を固定HEADとし、予約済みの本報告1ファイルだけを追加する単一コミットを許容する。他の製品、図、過去証跡、設定、スキル、追跡、引継ぎを変更しない。差分を検査し、remote と固定 HEAD の一致を確認して通常pushした後、新HEADの exact 自動 CI を外部で確認する。以後、別の Git コミットによって完成状態は無効となり、通常の修正検証と同一独立担当の指摘・CI差分限定確認が必要となる。

PR は Draft のまま、旧証跡の上書き・手動CI・マージは行わない。この判定はマージ許可を意味しない。
