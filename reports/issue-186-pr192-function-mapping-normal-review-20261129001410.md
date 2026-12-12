# Duck #186 / PR #192 関数対応の通常レビュー・修正確認報告

## 対象と判定

- Issue: [#186](https://github.com/ibis-ssl/Duck/issues/186)、Draft PR: [#192](https://github.com/ibis-ssl/Duck/pull/192)、ブランチ `docs/issue-186-tracker-core`、base `main`
- PR の設計差分の基点: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`
- 今回の比較元・新基準の初回確認対象: `6f161daa692ec03e1ef593ec6b22c8348115fbf1`
- 関数対応の変更を通常レビューした対象: `cfdd392c77a57661a2992deaa40c43b3be22d455`
- 今回の通常修正確認対象（reviewed_implementation_head）: `84018980102ba04fe04979a1c270fde4a36f68c2`
- **判定: 通常再レビュー合格（pass）、F-01・F-02 の必須指摘2件は解消。残存必須指摘0件。**
- 通常レビュー担当: 当初の #186 通常レビューおよび今回の関数対応の確認と同じ担当。実装・修正には関与せず、閲覧・検査・報告のみを行った。選定されたモデルや推論強度の適用結果の証拠はないため推定しない。
- 記録時刻: 2026-11-29 00:14 UTC。

## 今回の基準と範囲

CodexSkill PR [#130](https://github.com/ssaattww/CodexSkill/pull/130) の統合版 `450cf987fb0954025299758a45eabd838643ee05` の [design-doc-maintainer](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/SKILL.md) と[日本語テンプレート](https://github.com/ssaattww/CodexSkill/blob/450cf987fb0954025299758a45eabd838643ee05/skills/design-doc-maintainer/references/design-document-template.md) を参照した。依頼者の補足に従い、全体俯瞰図は実在クラス・責務・接続の説明で足りるものとし、具体的な処理を追う詳細図に限り実在する関数名、図直下の処理・関数・説明の対応表、固定定義行を確認した。状態や概念、外部システムに架空の関数名は付けない。

比較元から今回の対象までの差分は `Tracker/Design/Core/` 配下の以下の4件のみ。

- [tracker-architecture-plan.md](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-architecture-plan.md)
- [tracker-core-engine-detail-design.md](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-core-engine-detail-design.md)
- [tracker-engine-update.dio.svg](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-engine-update.dio.svg)
- [tracker-packet-conversion.dio.svg](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-packet-conversion.dio.svg)

全体俯瞰図・時系列境界例は比較元と内容が同一である。製品コード、設定、テストコード、ワークフロー、履歴、既存の通常・独立レビュー報告に今回の差分なし。新基準による確認を旧基準でのレビュー判定の書き換えとは扱わない。

## 必須指摘と解消確認

初回の新基準の確認では更新詳細図と公式形式変換図の実装関数と対応表の不足を指摘した。その対応版 `cfdd392c77a57661a2992deaa40c43b3be22d455` では関数名と対応表が追加されたが、処理の分岐と反復が直列化され、次の2件を必須指摘として返した。発見時の重要度を保持し、再分類していない。

### F-01（必須）: 更新詳細図の分岐・反復の消失

直列の処理ブロックと文章への置き換えによって、形状なし／検出なし、初回・小幅・大幅変更、確定対象0件での返却、確定組ごとの通知と反復を矢印から追えなくなった。[実際の Update の分岐](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L52-L105) と [FlushCommittedFrames の早期返却・反復](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11-L58) に対し、旧図の分岐を維持するよう求めた。

**解消。** [対象の更新詳細図](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-engine-update.dio.svg)は、比較元 `6f161daa` の全35接続（source・target・ラベル・埋め込みモデルの接続定義）と静的 SVG の全35折れ線の座標を維持している。

- 初回／小幅は形状更新、大幅は初期化・強制確定を指定して形状更新へ進む。
- 形状なしは検出判定へ入り、検出なしはそこから確定判定へ別経路で進む。従来の逆方向の線の共用は再発していない。
- 未確定分なし／確定対象なしの2経路は結果返却へ進み、確定対象がある場合は各組の確定・通知の後、次の組への反復を追える。
- 各組に `WorldFrameCommitted` 1件、条件付き通知をその後順に追加する表示を維持。従来の通知条件や UDP 送信条件の文書は変更されていない。

図中の正確な既存関数名と[直下の対応表](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-core-engine-detail-design.md#L29-L49)を照合した。関数が独立していない処理は実際の包含関数に対応し、判定やイベント・結果を架空の関数として扱っていない。

### F-02（必須）: 変換図の条件付き呼び出しの直列化

公式形式への変換全体を新たに直列図にした結果、キックがない場合や停止している場合にも `CreateKickedBall` のブロックを通るように見えた。[Generate の実際の条件](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L54-L65)に対応する分岐を示すか、元の単位変換例を維持して対応表だけを追加するよう求めた。

**解消。** [対象の変換図](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-packet-conversion.dio.svg)は元の具体的な入力値・出力値と2接続を維持し、`TrackerPacketGenerator.Generate` に「公式形式への変換」を併記している。[図直下の対応表・説明](https://github.com/ibis-ssl/Duck/blob/84018980102ba04fe04979a1c270fde4a36f68c2/Tracker/Design/Core/tracker-architecture-plan.md#L544-L550)には [Generate の固定定義](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs#L39)へのリンクがある。ボール・ロボット・キックを個別に呼び出す順序を示す図ではないことを明記し、不要な一体化や条件付き呼び出しの誤認を解消した。

## 検査と証拠

- 比較元と対象 HEAD を固定し、旧図の埋め込みモデルの接続定義と静的 SVG の折れ線座標を機械的に比較。更新詳細図35接続、変換図2接続はそれぞれ完全一致。セル ID の一意性、接続先、静的図と埋め込みモデルの表示ラベルの一致も確認した。
- 変更2図を `git show <HEAD>:<PATH>` で一時領域へ取得し、`inkscape <diagram.dio.svg> --export-width=360 --export-filename=<diagram-360.png>` で実描画して目視。更新詳細図 360 × 2270、公式形式への変換図 360 × 332。文字を読み取れ、分岐と通知・結果到達を追える。原寸属性はそれぞれ 720 × 4540、720 × 664。Draw.io アプリでの再描画・編集保存・再読込の往復検証は未実施であり、静的描画や XML 照合と区別する。
- 新しい対応表の固定関数定義へのリンク22箇所（更新詳細21、変換1）について、比較元固定コミットの該当行で実在の関数定義と一致することを確認。
- 対象2文書 `tracker-architecture-plan.md`、`tracker-core-engine-detail-design.md` への `npm run lint:md:text -- --files <対象2文書>`、`npm run lint:md:spell -- --files <対象2文書>`、`npm run lint:md:whitelist -- --files <対象2文書>` を固定 HEAD の一時コピーで実行。すべて終了コード0、cspell 指摘0件。
- 比較元と対象 HEAD の追跡済み対象32文書を同条件で `npm run lint:md` で検査。双方終了コード1、既存cspell違反542件・9ファイルで内容が完全一致し、新規違反なし。全文書検査の失敗を成功とは扱わない。
- `git diff --check 6f161daa692ec03e1ef593ec6b22c8348115fbf1 84018980102ba04fe04979a1c270fde4a36f68c2` は成功。変更4件以外への回帰なし。

### 対象 HEAD の自動 CI

[.NET tests #1399 / run 46205127418](https://github.com/ibis-ssl/Duck/actions/runs/46205127418) は今回の技術的判定対象 `84018980102ba04fe04979a1c270fde4a36f68c2` の pull_request run。報告作成時に完了・success を確認。

- [test job](https://github.com/ibis-ssl/Duck/actions/runs/46205127418/job/141165934531): success。`Run dotnet test` と Linux publish 出力検証も success。
- [ASPIRE-NET-002 Linux packet flow](https://github.com/ibis-ssl/Duck/actions/runs/46205127418/job/141165935653): skipped。
- [ASPIRE full-stack Linux acceptance](https://github.com/ibis-ssl/Duck/actions/runs/46205127418/job/141166816851): skipped。

通常再レビュー自体では CI の起動やローカル製品テスト・実機検証は行っていない。上記は報告作成に際して読み取った実際の自動 CI 結果であり、過去の CI やスキップされた実通信・全体受入の成功を主張しない。

## 保存境界・次工程

本報告は今回分の通常レビュー記録1件（repository_file / normal_persistence）として `84018980102ba04fe04979a1c270fde4a36f68c2` の直後に追加する。旧[通常報告](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/reports/issue-186-pr192-normal-review-20261128162754.md)、[通常修正確認追補](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/reports/issue-186-pr192-normal-review-addendum-20261128164448.md)、[独立最終レビュー報告](https://github.com/ibis-ssl/Duck/blob/6f161daa692ec03e1ef593ec6b22c8348115fbf1/reports/issue-186-independent-final-review-20261128163119.md) は、それぞれのレビュー対象の歴史的証拠のまま保持する。今回の対象に旧独立判定を転用せず、本報告は独立最終レビューの報告・予約・attestation ではない。

報告自身の未確定 SHA は本文に含めない。保存後の HEAD とその自動 CI は今回の技術的判定対象とは別である。PR の本文・コメント、設計・図・製品コード・その他のファイル、独立報告・予約には触れず、手動 CI・マージを行わない。
