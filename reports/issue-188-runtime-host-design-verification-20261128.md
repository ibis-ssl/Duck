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
