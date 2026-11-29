# #188 RuntimeHost 設計整備の検証記録（2026-11-28 UTC）

## 範囲と基準

- Duck の取得済み main: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- CodexSkill の取得済み main: `7d43d1d8b5b51d01c3598f32e4da6d34dd3cdc71`。design-doc-maintainer、design-executor、設計書テンプレート、drawio-diagrams、markdown-word-checker を確認した。
- #188 と #128・#170、技術確定済みの PR #193（`642ac87dd2f817addc9d52457f8ebf66f07a0764`）を確認した。#193 は main に未統合のため取り込まず、競合解消も本作業で行わない。
- 別ディレクトリの clone から専用ブランチを作成した。コード、設定、動作、実機、マージ、手動 CI は対象外。

## 文書の扱い

| 文書 | 扱い |
| --- | --- |
| [RuntimeHost 設計](../Tracker/Design/RuntimeHost/runtime-host-plan.md) | 更新。目的、配置、入力、処理、出力、条件、テスト計画を再構成 |
| [開発用 UDP 転送設計](../Testing/duck-development-udp-design.md)、[開発環境の説明](../Testing/README.md) | 既存 #128 に委譲し、境界だけを参照 |
| [DebugHost の表示設計](../Tracker/Design/DebugHost/raw-vision-viewer-plan.md)、[保守設計](../Tracker/Design/DebugHost/debug-host-maintainability-design.md)、[診断ログの設計](../Tracker/Design/DebugHost/debug-host-cli-ui-detail-design.md) | 既存設計に委譲。006・007 の表示、採取、旧形式の扱いを保持する参照先。PR #193 は変更しない |
| [#170](https://github.com/ibis-ssl/Duck/issues/170) | 汎用設定合成は委譲 |
| 旧 RuntimeHost 設計 | [main の旧版](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Design/RuntimeHost/runtime-host-plan.md) および既存の Archive を履歴として保持。新規の履歴ファイルは作らない |

## 値・経路を確認した根拠

- `Tracker/Tracker.RuntimeHost/appsettings.json`、`RuntimeHostOptions.cs`、`RuntimeVisionReceiverOptions.cs`：16 ms、10020（型の既定は 10006）、IPv4 待受先、sim 11010、default 10010、fast 10011、ibis、10 ms の順序補正。
- `RuntimeHostCommandLine.cs`、`RuntimeTrackerConfigurationResolver.cs`、`RuntimeHostServiceCollectionExtensions.cs`：CLI と設定値の選択、空指定・未知の名前・非正周期の拒否。
- `RuntimeVisionReceiverService.cs`、`RuntimeVisionPacketBuffer.cs`、`RuntimeHostLifecycleService.cs`、`RuntimeHostOperationLoop.cs`：復号、複製、受信時刻順、カメラごとの最新分、周期処理。
- `Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs`、`UdpTrackerPacketPublisher.cs`：確定した追跡フレームから最新状態、公式形式、送信可否、失敗の記録。
- `Testing/Duck.Testing.AppHost/Program.cs`、`scripts/start-duck-simulation.cs`、開発用 UDP 転送設計：Windows / Docker の配置、sim、送信元と送信先、転送境界。
- `RuntimeTrackerReceiveOptions.cs`、`RuntimeTrackerReceiverService.cs`：任意の外部追跡結果の受信は診断であり追跡処理の入力とは別。
- 設計書のテスト表に挙げた既存テストのファイルと対象処理を確認した。テストを動かした結果ではない。

## 図の確認

| 図 | 埋め込みモデル | 独立した SVG の原寸／360 px | Draw.io モデル再描画 |
| --- | --- | --- | --- |
| [配置](../Tracker/Design/RuntimeHost/runtime-host-overview.dio.svg) | 6 頂点、5 矢印 | 540 × 645 / 360 × 430、成功 | 未確認（終了 127） |
| [単体](../Tracker/Design/RuntimeHost/runtime-host-standalone.dio.svg) | 13 頂点、12 矢印 | 540 × 1146 / 360 × 764、成功 | 未確認（終了 127） |
| [開発](../Tracker/Design/RuntimeHost/runtime-host-development.dio.svg) | 7 頂点、6 矢印 | 540 × 792 / 360 × 528、成功 | 未確認（終了 127） |

3 枚とも SVG の content から非圧縮 mxfile を XML として展開し、ID の一意性、親・接続元・接続先、mxGeometry、ラベル、SVG の矢印数の一致を検査した。外部画像参照なし。Inkscape で直接 PNG にした原寸と 360 px の各画像を目視し、日本語・英字、矢印、方向、重なりと切れを確認した。初回の配置図で Core が RuntimeHost の説明を覆う点を修正し、再描画後の両幅を再確認した。

Draw.io CLI の PNG 出力を SVG ごとに独立して試したが、CLI が未導入で終了コード 127。出力なし。編集往復とモデル再描画は未確認であり、埋め込みモデルの解析から編集往復の成功を推定しない。既存環境の道具を再導入しないという Duck の作業開始規則に従い、新規ダウンロードは行わなかった。

## 文書とリンク

| 確認 | 結果 |
| --- | --- |
| `npm run lint:md:text -- --files Tracker/Design/RuntimeHost/runtime-host-plan.md` | 0 |
| `npm run lint:md:spell -- --files Tracker/Design/RuntimeHost/runtime-host-plan.md` | 0、指摘 0 |
| `npm run lint:md:whitelist -- --files Tracker/Design/RuntimeHost/runtime-host-plan.md` | 0 |
| 相対リンク（18 件、重複を含む） | すべての参照ファイルが存在。README の見出しと一致 |
| GitHub Markdown API（gfm、context ibis-ssl/Duck） | 成功。画像 3、表 7、主要見出し 5 |
| git diff --check | 0 |

初回の文書検査で固有名・語彙の指摘を受け、型名・実際の設定名はコード表記、一般語は許可されている日本語に修正した。許可一覧は変更していない。検証記録は既存の lint 除外範囲 reports/ にあり、設計書のみを対象に限定検査した。全体 lint は本子課題外の設計・検証結果も拾うため実施しない。テスト計画の実行、製品起動、実機通信、手動 CI は実施していない。

## GitHub 上での確認

通常 push 後、設計書と図のコミット `1802257639b5914c41f4c8f122fd1f63c34dac5c` を GitHub の実際の blob HTML で取得し、画像 3 枚、表 7 個を確認した。3 枚の SVG は GitHub の raw データとローカルのバイト列が一致した。

[設計書の GitHub Preview](https://github.com/ibis-ssl/Duck/blob/docs/issue-188-runtimehost/Tracker/Design/RuntimeHost/runtime-host-plan.md) を実際の Chrome で開き、目次見出し・相対リンク・3 枚の画像が Markdown 本文に表示されることを確認した。DOM の画像は全件 complete=true、自然幅と表示幅はすべて 540 px、高さは 645 / 1146 / 792 px。スマートフォン幅については上記の独立 SVG 描画で確認しており、GitHub の実機スマートフォン UI は未確認。

[Draft PR #194](https://github.com/ibis-ssl/Duck/pull/194) の差分が設計書、SVG 3 枚、検証記録の 5 ファイルのみであることを確認した。

## 初回レビュー（041bb526）後の修正・再確認

通常レビューの必須4件に対して、以下を修正した。今回も設計書、図、検証記録以外は変更しない。製品テストの新規追加・実行、実機、画面操作、マージ、手動 CI は行わない。

| 指摘 | 対応と根拠 |
| --- | --- |
| 1. 単体の処理図と分岐 | 受信処理と周期処理を別々に開始し、最新値バッファだけを接点とした。復号失敗は記録して受信継続、追跡無効・未処理なしは次周期、確定 0 件は新たな追跡結果の出力なし、確定ありは更新・生成後に UDP 送信可否で分岐する。16 ms は設定可能な既定値と明記。A/B/C は同じ処理周期の間の例とした。実装根拠は RuntimeVisionReceiverService、RuntimeVisionPacketBuffer、RuntimeHostLifecycleService、RuntimeHostOperationLoop、TrackerCoordinator.Dispatch、UdpTrackerPacketPublisher。形状変更によるスナップショットの消去は新規追跡結果の更新とは区別した |
| 2. テスト計画 | T-02 は新たな受信なしの次周期に重複処理しない計画、T-03 は確定 0 件・送信無効で非送信の計画、T-04 は Windows と Docker の観測先・期待結果を記載。T-05 は直接の既存テスト参照を追加。計画は実測結果として扱わない |
| 3. 開発構成 | base は自らの追跡結果を送信し、match は AppHost の環境変数で自らの UDP 出力を停止して外部の追跡結果を観測する表を追加。Testing/Duck.Testing.AppHost/Program.cs の match 分岐（945–952 行）で設定値を確認。試合準備は参照のみ |
| 4. 旧 Draft PR との分担 | 下記の #67 との対象文書の重複を確認し、#194 は #188 の設計整備範囲を扱うことを記録 |
| 任意改善 | 全体図の AppHost → RuntimeHost の矢印に「起動・設定」を追加 |

T-05 の直接の既存テストは、`RuntimeHostSharedOperationLoopBoundaryTests.CoreRuntimeSource_DoesNotReferenceDebugHostUiDiagnosticsOrCaptureWriters`、`RuntimeHostDebugHostReadSideSnapshotBoundaryTests.LiveDisplayAndComparisonSource_DoNotReferenceTrackerOperationLoopApis`、同 `LiveDisplayProvider_CapturesRawTrackedAndExternalSnapshotsOncePerRenderTick`、以前から参照していた `RuntimeHostDependencyBoundaryContractTests.DebugHostUiDiagnosticsAndRenderSources_DoNotDriveTrackerOperationLoop` と `RuntimeHostDiagnosticsSampleBoundaryContractTests.LoadReplayTimeline_UsesDiagnosticsSampleTicksEvenWhenWorldFrameCommittedDoesNotAdvance`。テストの実行ではなく、ファイル・契約の存在を確認した。

T-02 の既存 `ProcessLatestPacket_WithMultipleCameraInputsBeforeTick_ProcessesLatestPacketPerCamera` は初回処理の最新分を確認するテストで、新規受信なしの再周期は追加の確認計画。T-03 の既存 `RuntimeHostTrackerOptions_BindsPublishDestinationAndMetadata` は無効設定の解決を確認するテストで、UDP 非送信そのものの確認は追加計画。T-04 は Windows の受信ログ、転送、Game Controller と Crane、Docker の /health/vision と製品受信、match の trackerDiagnostics と UDP 送信元を観測する計画とした。無効時にも publisher の呼出成功統計が更新され得るため、UDP 自体の送信元を観測する。

### #67 と #194 の分担

[旧 Draft PR #67](https://github.com/ibis-ssl/Duck/pull/67) の HEAD は `dff81bd3e924d161c51c18815d75d34e7d9f0791`。同 PR の [差分](https://github.com/ibis-ssl/Duck/pull/67/files) のうち本設計書は4行追加・4行削除で、次が重複する。

| #67 の変更箇所 | #194 の対応箇所 |
| --- | --- |
| 文書先頭 BOM | #194 は main の文字コードを維持 |
| 目的段落：画面を持たない実行体・同一プロセスの説明を分割 | 目的と実装方針 |
| RUNTIME-HOST-009：カメラごとの未処理最新パケットの表現を改善 | 単体の受信と周期処理および具体例 |
| 用語脚注：画面を持たない実行体の説明を分割 | 実装方針と責務表 |

#67 は #66 に紐づく文章改善の試行・追加作業であり、その評価・受入・他文書は本作業に取り込まない。#194 は #188 に紐づく RuntimeHost の設計整備を担当する。この文書の重複した説明は #194 の設計構造内で意味を保持する。#67 のブランチ・PR・Issue は変更しない。両方の取り込み順や重複差分の統合判断は本子課題の範囲外とする。

### 修正後の再検査

- SVG の content から mxfile を展開した結果：全体図 6 頂点・5 矢印、単体図 21 頂点・23 矢印、開発図 7 頂点・6 矢印。ID、親、接続元・先、mxGeometry、ラベルと SVG 矢印数を検査しすべて成功。単体図で両処理間を横断する接続は buffer → check のみ。復号失敗・成功後の受信復帰、未処理なし、確定なし、UDP 無効・有効の各接続を検査した。
- Inkscape の直接 PNG 出力は全3図の原寸と360 px幅とも終了0。全体図 540×645／360×430、単体図 600×1515／360×909、開発図 540×792／360×528。各画像を目視確認し、日本語の文字、矢印、方向、重なり、切れを確認した。受信と周期の見出しを矢印が横切らないよう改善した。変更のない開発図も再描画した。
- Draw.io CLI で3枚それぞれ再描画を試したが、未導入で終了127。モデル再描画・編集往復は引き続き未確認。
- 対象設計書の textlint、cspell、許可一覧検査は再実施し、すべて終了0。cspell 指摘0。許可一覧、lint設定は変更なし。検証記録は既存の lint 対象外。全体 lint は実施しない。
- 設計書の相対リンク20件（重複含む）を確認し、すべて参照ファイルが存在。GitHub Markdown API（gfm）は画像3枚、表9個を返した。今回の再確認は画面操作を伴わない。
- git diff --check は終了0。変更対象は本設計書、全体図、単体図、検証記録の4ファイル。
