# Duck #191 / PR #195 本人指摘対応の独立限定再確認報告

## 対象・判定

**今回の本人指摘対応2ファイルの独立限定再確認: `pass_with_held`、必須残件0件。**

- Issue: [#191](https://github.com/ibis-ssl/Duck/issues/191)。親課題 #185 は終了対象外。
- Draft PR: [#195](https://github.com/ibis-ssl/Duck/pull/195)、branch: `docs/issue-191-tracker-tests`、base: `main`。
- reviewed_implementation_head: `2a5e35e1027ff5a0f33835ba65d17ee52332ff0b`。
- 比較元の旧独立最終証跡HEAD: `f43546f4c20623e2745b0e683e5c8633372ad5cf`。その技術判定は `8429d5a07ca7cb47214548bd16a0fbf25d7f45b0` に適用される。旧報告は[独立最終レビュー・指摘解消確認](issue-191-pr195-independent-final-review-20261128202000.md)として不変の履歴とする。
- 共通祖先: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。再確認時 origin/main: `85b5d7dd54eaed01b2b3421b88394ffba9081213`。CodexSkill: `450cf987fb0954025299758a45eabd838643ee05`。
- レビュアー: 初回独立最終レビューおよびその指摘解消確認と同じ独立レビュー用チャット。本人指摘対応の実装者・通常レビュアーではない。通常判定を無条件に継承せず、固定HEADの差分、実装、断言、図、リンク、CIを照合した。個人名・実行時モデルの正確な値は不明のため補わない。
- 本回は本人指摘対応の [保守性詳細設計](../Tracker/Design/Core/tracker-test-maintainability-detail-design.md) と [入力例詳細図](../Tracker/Design/Core/tracker-tests-buffering-detail.dio.svg) の限定再確認。現行制限事項の横断点検は親が指定する別担当の範囲であり、実施済みとしない。旧最終報告の判定を新HEADの終端証跡に転用しない。

## 確認根拠

| 観点 | 独立確認結果 |
| --- | --- |
| 観測時刻・単位 | 図の2.0秒、1.0秒、3.0秒は検出の観測時刻。TrackerContractTestData.cs 40–75行の CreateDetectionPacket が秒単位の captureTimeSeconds を TCapture に設定する。DetectionBuffer.cs 11–19・44–47行、Settings.cs 309–312行、TrackerFrame.cs 14–17行から DataTimestampNs の単位が ns と確認。正の TCapture を優先する今回の例の1.0秒・2.0秒は1000000000 ns・2000000000 ns に一致する。 |
| 処理名と関数名 | 追跡エンジン生成、並べ替え幅100 ms・統合幅20 ms、検出パケットの作成と追跡エンジンへの受け渡しを図中に明示。TrackerContractFixture.cs 22–25・63–89行、TrackerContractTestData.cs 40–75行、TrackerEngine.cs 40行以降の実装に対応する。図直下の表の処理名、関数名、固定コードリンクも一致。 |
| 入力順と断言 | [TrackerEngineBufferingContractTests.cs の20–53行](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L20-L53) に一致。2.0秒 → 1.0秒 → 3.0秒の検出パケットで Update を3回呼び、全入力後に secondResult.CommittedFrames の Assert.Single・Assert.Equal、次に flushResult.CommittedFrames の Assert.Equal を行う。確定結果の観測時刻1.0秒 → 2.0秒を検証する。最初の戻り値は検証しない。 |
| 日本語コメント基準 | 旧独立証跡HEADと今回の固定HEADから「日本語コメント追加基準」節を抽出し、文字列単位で同一と確認。 |
| 現行と歴史の区別 | 現行の補助処理と保守方針を独立章とし、旧巨大ファイルの分割前構成、当時の実行順序などは[固定コミットの分割設計](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Design/Core/tracker-test-maintainability-detail-design.md)へ参照。固定先に旧「現状」と TRACKER-035 の実行順序が存在すること、[追跡機能の履歴](../Tracker/Design/Core/tracker-history-000-038.md)48行に TRACKER-035 の完了記録があることを確認。過去計画を現行の未実施作業と誤認させない。 |
| 変更範囲 | 旧証跡HEADから固定HEADの1コミットは上記2ファイルだけ（24行追加、142行削除）。元の製品コード、テスト実装、設定、workflow、通常・独立報告は不変。 |

必須指摘なし。過去の独立指摘ID・重大度・判断を改変または再分類しない。

## 検証

クラウド内の一時領域に固定Gitオブジェクトから対象ファイルを展開し、共有作業元を切り替えずに確認した。

| 検証 | 結果 |
| --- | --- |
| 実SVG原寸・縮小描画 | Chromium で原寸400×782 px、幅360×704 pxを目視確認。判読不能な文字切れ・重なりや矢印欠落なし。 |
| 編集可能モデル | mxfile/mxGraphModel の7頂点・6矢印を展開し、表示SVGとラベル、方向、接続先、端点の一致を確認。 |
| 文書検査 | 対象1文書の textlint、cspell、whitelist は終了コード0。cspell は指摘0件。 |
| リンク | 対象文書の固定リンク12件、相対リンク15件、無効0件。固定先の旧分割計画と実在コードを確認。 |
| 差分 | git diff --check 成功。対象2ファイルのみ。 |

### 固定HEADの自動CI

[run 46211487038](https://github.com/ibis-ssl/Duck/actions/runs/46211487038) の head_sha が reviewed_implementation_head に完全一致し、event は pull_request、completed/success。

- [標準 test](https://github.com/ibis-ssl/Duck/actions/runs/46211487038/job/141185995240): success。
- ASPIRE-NET-002 Linux packet flow: skipped。
- ASPIRE full-stack Linux acceptance: skipped。

旧CIの Docker終了処理・Simulator応答期限の失敗事例は旧独立最終報告に保存されており、今回の固定HEADの失敗ではない。原因や恒久的解消を確認済みとはしない。

## 保留・対象外

- Draw.ioアプリでの編集・保存・再読込は未実施。静的SVGの表示と埋め込みモデルの構造検証とは区別する。
- 実機、Aspire全体受入、追加検証計画の実行は未確認。標準CI成功を全体受入成功としない。
- 現行制限事項の横断点検は別担当の範囲。本限定確認では判定しない。
- 製品・試験実装の変更、TDD、旧報告の修正は対象外。保留の管理者は親担当。

## 証拠の保存条件

- report_type: independent_owner_feedback_verification
- reviewed_implementation_head / technical_head / administrative_parent: `2a5e35e1027ff5a0f33835ba65d17ee52332ff0b`
- reservation_identity: `duck-191-pr195-202611290138`
- reserved_report_path: `reports/issue-191-pr195-independent-owner-feedback-202611290138.md`
- 保存前: commit_pending、push_pending。公開HEADと固定HEADの一致、予約ファイルが固定ツリーに存在しないことを確認した。

本報告は今回の本人指摘対応に限定した管理上の証拠保存であり、旧独立最終報告を書き換えない。固定HEADを直接の親とする1コミットに本報告1件のみを含め、同一非mainブランチへの通常push後、公開SHA・親・差分・自動CIを外部で記録する。報告コミット自身を技術レビュー済みとは扱わない。横断点検を含めた最終終端判断は親担当が行う。手動CI・マージは行わない。
