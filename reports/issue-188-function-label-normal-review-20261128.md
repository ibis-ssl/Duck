# Issue #188 図の実装関数名整備後の通常レビュー結果

## 対象と判定

- リポジトリ：`ibis-ssl/Duck`、[Issue #188](https://github.com/ibis-ssl/Duck/issues/188)／[Draft PR #194](https://github.com/ibis-ssl/Duck/pull/194)、親課題 #185。
- ブランチ：`docs/issue-188-runtimehost`、比較元：`main` の `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 変更前の本人確認対象：`283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f`。
- 通常レビュー対象（技術 HEAD）：`35be91290a790bad6a3e2f70b7549d7f77785ce2`。対象の差分は `283530ab0..35be9129`（`8eecd862249c9d525a4245355c5fc39dbd6af002` と `35be91290a790bad6a3e2f70b7549d7f77785ce2` の2コミット）。
- 判定：**pass_with_held**（必須指摘0件、任意改善2件）。通常レビュー担当の判定であり、独立最終レビューではない。
- 記録日：2026-11-28 UTC。同じ作業チャットで実施した今回のHEADの通常レビュー結果を保存する。旧版の通常・独立レビュー証跡を今回の承認に流用しない。

## 範囲と実装根拠

本人指摘の「各図の各処理ブロックに実装関数名を書き、直下に同じ処理名・関数名・短い説明を表で併記する。実装定義にない関数を創作しない」を対象とする。#188 の元の設計整備範囲は維持し、製品コード・テスト・設定、#128／#170、UI／MCAP、#67、他の課題・PRに手を加えない。

レビュー対象の変更5ファイル：

- [RuntimeHost 設計書](https://github.com/ibis-ssl/Duck/blob/35be91290a790bad6a3e2f70b7549d7f77785ce2/Tracker/Design/RuntimeHost/runtime-host-plan.md)
- [全体図](https://github.com/ibis-ssl/Duck/blob/35be91290a790bad6a3e2f70b7549d7f77785ce2/Tracker/Design/RuntimeHost/runtime-host-overview.dio.svg)
- [単体図](https://github.com/ibis-ssl/Duck/blob/35be91290a790bad6a3e2f70b7549d7f77785ce2/Tracker/Design/RuntimeHost/runtime-host-standalone.dio.svg)
- [開発図](https://github.com/ibis-ssl/Duck/blob/35be91290a790bad6a3e2f70b7549d7f77785ce2/Tracker/Design/RuntimeHost/runtime-host-development.dio.svg)
- [関数名整備の検証記録](https://github.com/ibis-ssl/Duck/blob/35be91290a790bad6a3e2f70b7549d7f77785ce2/reports/issue-188-function-label-verification-20261128.md)

GitHub から指定HEADの5ファイルを取得し、Git blob のハッシュを照合した。Cloud のクリーンなベース `6cfdd691` と隔離された一時領域を使い、製品ソースの変更がないことを差分で確認。参照する17ソースの Git blob は固定リンクの `283530ab0` とレビュー対象HEADで一致した。既存の CodexSkill の review-worker、設計書テンプレート、drawio-diagrams、必要な関連基準を参照した。

## 図・表・実装関数の照合

| 図 | ブロック／対応表の行 | 頂点／矢印 | 原寸 PNG | 幅360 px PNG |
| --- | --- | --- | --- | --- |
| 全体配置 | 6／6 | 6／5 | 615×682 | 360×399 |
| 単体処理 | 21／21 | 21／23 | 660×1974 | 360×1077 |
| 開発構成 | 7／7 | 7／6 | 540×1095 | 360×730 |

34ブロックすべてについて図・埋め込みモデル・直下の表の処理名と関数名を照合した。固定定義リンク38件（重複除外22種類）を宣言行まで読み、説明と実装経路を確認した。例えば `ApplyOverrides`、`ResolveProfile`、`ProcessDatagram`、`StorePacket`、`TryTakeLatestBatch`、`ProcessLatestPacket`、`DispatchResult`、`Publish`、`ForwardAsync` は実在する。同名の `RunAsync` は表の型名・定義リンクで区別できる。外部製品は外部実装、独立した関数を持たない起動失敗・出力なしは分岐結果であり、架空の関数名はない。

Inkscape の直接 PNG 出力は原寸と幅360 pxの全6枚で終了0。両サイズを実際に読んだ結果、日本語、実装関数名、処理順と分岐が追え、重大な文字切れや重なりは認めなかった。埋め込み mxfile のラベル、ID、親、接続元／接続先、矢印端点と折れ点を静的SVGと照合し一致した。外部画像参照はない。

## 指摘・旧レビューからの退行

今回の必須指摘は0件。旧通常レビューの次の4件（元の重大度はいずれも中、必須指摘）は解消状態を維持する。重大度を再分類しない。

| ID | 確認した内容 | 判定 |
| --- | --- | --- |
| R-188-01 | 受信と周期の独立経路、バッファを介する接続、復号失敗・未処理なし・確定0件・UDP無効の分岐 | 解消維持 |
| R-188-02 | 既存テストと未実施の追加計画の区別、条件と期待結果 | 解消維持 |
| R-188-03 | base／match の送受信設定と責務の相違 | 解消維持 |
| R-188-04 | #67 と #194 の重複・担当範囲を記録 | 解消維持 |

3図の変更前後の頂点ID、矢印の接続関係が一致した。単体図の保存から受信待ちに戻る矢印は旧ラベル「受信継続」を省いたが、帰路と動作説明は残る。

任意改善は次の2件。必須修正にはしない。

| 対象 | 重要度 | 改善提案 |
| --- | --- | --- |
| 全体図 | 軽微、任意 | AppHost に以前の「開発時のみ」を併記すると、単体起動には不要であることを図だけでも理解しやすい。 |
| 単体図の起動・設定解決ブロック | 軽微、任意 | 関数名を ApplyOverrides、AddRuntimeHost、Resolve の実際の呼出関係に近い順にするか、列挙順は実行順を意味しないと明記するとさらに正確になる。 |

任意改善を理由とする追加変更は行わない。

## 検証・自動 CI

| 項目 | 今回のレビュー対象HEADに対する結果 |
| --- | --- |
| 対象設計書の textlint／cspell／許可一覧 | 全3種終了0、cspell 指摘0。既存の設定・許可一覧で個別検査。 |
| 相対リンク | 設計書20件、関数名検証記録4件の参照先を確認。 |
| GitHub の実際の blob HTML と raw | 画像3枚・表12個。3図の raw データはレビュー対象ファイルとバイト単位で一致。READMEの相対参照は維持。 |
| 差分検査 | 変更5ファイルに空白指摘なし。製品・テスト・設定・旧報告への変更なし。 |
| 自動 CI | [run 46202561505](https://github.com/ibis-ssl/Duck/actions/runs/46202561505) は pull_request、head_sha が `35be91290a790bad6a3e2f70b7549d7f77785ce2` と一致し、完了・成功。test ジョブ 141157843107 で .NET テストと Linux 発行成果物検査が成功。ASPIRE-NET-002 Linux packet flow と ASPIRE full-stack Linux acceptance はスキップ。 |

上記は変更後の通常レビュー時に確認した結果。保存時（2026-11-28 23:44 UTC 頃）も同じ自動 CI の対象HEADと成功を GitHub で読み戻した。報告保存時には同じ検査・製品テストを再実行しない。後続の報告コミットのCIはこの記録作成時には未取得であり、技術HEADの成功を転用しない。

## 保留と限界

- Draw.io CLI が未導入で各図のモデル再描画は終了127、Draw.io 本体の再描画と編集往復は未確認。埋め込みXML・静的描画の一致でそれらの成功を推定しない。
- 実際のGitHub blob HTMLからの取得と静的PNGの目視は行ったが、実ブラウザー画面の描画、実機通信、追加テスト計画の実行は未確認。Aspire のスキップを成功と扱わない。
- 通常レビューは `pass_with_held` のまま保持。独立最終レビューとは区別し、以前の独立レビューを今回の技術HEADの承認として扱わない。

## 保存・変更の境界

通常レビュー報告（repository_file）。保存先：`reports/issue-188-function-label-normal-review-20261128.md`。技術HEADとリモート専用ブランチの一致および隔離された作業木のクリーンな状態を確認し、本報告1ファイルだけを追加する。保存コミットのSHAと公開確認は外部の引継ぎへ返す。過去の通常／独立レビュー記録、設計書、図、製品、テスト、設定は変えない。PRコメント、独立記録作成、CI手動起動、マージは行わない。
