# #190 開発用 UDP 転送設計の独立最終レビュー

## 対象と判定

- Duck [Issue #190](https://github.com/ibis-ssl/Duck/issues/190) / [Draft PR #197](https://github.com/ibis-ssl/Duck/pull/197)
- ブランチ: `docs/issue-190-development-udp-design`（base: `main`）
- 独立初回レビュー対象: `92fcbe347460560a25c4a115dfb70b7040a99000`
- 独立修正確認対象（reviewed_implementation_head）: `c3b451cd856327566b4b2d4c277e55cd76f8ef7b`
- 比較先 main: `85b5d7dd54eaed01b2b3421b88394ffba9081213`、共通祖先: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`
- 確認日: 2026-11-29（UTC）
- 担当: 実装・修正実装・通常レビューに参加していない独立担当。初回の独立レビューと同じ担当による限定修正確認。単一担当で実施し、他の担当に分解していない。GPT-6.2 Sol High は依頼時の指定であり、実効モデル・推論強度を独立に観測した証跡ではない。

**判定: PASS_WITH_HELD（独立初回の必須3件を解消、新規必須指摘0件）。** 技術判定は上記の固定実装 HEAD を対象とする。初回の FAIL を別HEADの判定として保持し、指摘の重要度は変更しない。通常再レビューの必須指摘0件は親担当からの引継ぎ情報であり、独立した技術判断は以下の修正確認に基づく。

目的は開発用 `base` 構成の Windows／Docker UDP 転送について、全体での位置、責務、処理の条件・結果、具体的な送受信先、失敗および復帰の扱いを [CodexSkill の設計書テンプレート](https://github.com/ssaattww/CodexSkill/blob/e401662491695e51d0b8a2d8771c8426dd2b01f1/skills/design-doc-maintainer/references/design-document-template.md) に沿って追跡できるようにすること。製品コード・設定・動作は変更しない。試合進行・固定入力準備・実測の整理は既存の PR が担当する。

## 独立指摘と修正確認

| 指摘・重要度 | 初回の指摘と必要な修正 | 修正確認 |
| --- | --- | --- |
| IFR190-01 / Medium | 全体図に公開ポート管理のクラス・責務、反映先と Windows 転送の参照関係がない。処理の位置を追える全体図に管理側の関係を明示し、更新の詳細は第3詳細図で示す必要がある。 | 解消。全体図のデータ経路とは別の制御関係に `ComposeSimulationStackOwner`、`ComposeEndpointProjection`、`EndpointAnnotation.AllocatedEndpoint` への反映と `WindowsDevelopmentUdpTransfer` の送信時参照を示す。設計書7、139、149行および実装を照合。 |
| IFR190-02 / Medium | ビジョン・トラッカーの受信／送信失敗、並行転送の終了、通常取消と例外の区別が不足。受信1回につき送信1回は成功経路に限定し、両側の失敗結果を図・本文・受け入れ条件・テスト計画で説明する必要がある。 | 解消。両方向の図に共通の終了時処理を示し、設計書87～91、108～112、141～143行とS/AC/T-03、10～12を照合。Windows は異常終了値1・重大ログ・例外の再送出、Linux は起動処理へ例外を伝達する。T-12はWindowsとLinuxそれぞれについて停止要求による取消例外と、両ループが取消を検知して例外なく完了する場合を個別に確認する計画であり、異常記録・重大ログ・例外伝達がないことを確認する。 |
| IFR190-03 / Medium | 監視・復帰待ち・再確認の具体的時間、反復先頭の期限判定、待機中の取得例外、期限切れと例外の発生箇所、復旧後の所有ID更新が不十分。稼働サービス不足の判定と停止要求が監視側の責務であることも区別する必要がある。 | 解消。公開ポート更新図と設計書123～132、149～151行、S/AC/T-02、05～09に反映。既定2秒、2分、250ms、反復先頭での期限確認、期限前に開始した取得が期限後にIDを返す場合の採用、未取得なら `null` を返し監視側が例外化、復旧後の所有ID更新を実装と照合。取得失敗・不足も監視側で扱う。 |

根拠（修正確認対象の固定コミット）:

- [転送先の登録と同じ割り当て情報の共有](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.AppHost/Program.cs#L1031-L1040)、[公開ポートの反映](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.AppHost/ComposeEndpointProjection.cs#L18-L34)。
- [受信後の送信先取得と並行転送の終了](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L73-L115)、[Windows の通常取消・異常終了](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs#L58-L84)、[Linux の転送起動と取消](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.DevelopmentUdpTransfer/Program.cs#L16-L31)。
- [監視・復帰の既定値](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L593-L594)、[監視の失敗・所有ID更新・通常取消](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L912-L960)、[復帰待ち](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L962-L1007)、[従属サービスの再作成と復旧確認](https://github.com/ibis-ssl/Duck/blob/c3b451cd856327566b4b2d4c277e55cd76f8ef7b/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L1009-L1057)。

## 範囲と確認項目

共通祖先から固定実装HEADまでの変更は、[設計書](../Testing/duck-development-udp-design.md)1件、[全体図](../Testing/duck-development-udp.dio.svg)、[ビジョン詳細図](../Testing/duck-development-udp-flow.dio.svg)、[トラッカー詳細図](../Testing/duck-development-udp-tracker-flow.dio.svg)、[公開ポート更新詳細図](../Testing/duck-development-udp-port-flow.dio.svg)と各編集元（計8件）、[通常レビュー修正確認報告](issue-190-normal-fix-verification-20261129.md)1件の合計10件。独立初回HEADからの修正は設計書1件、図・編集元8件のみ。通常レビュー報告自体は変更していない。

| 観点 | 確認結果 |
| --- | --- |
| 要件・設計、図の構成と責務 | 全体図と詳細図3枚を分離。ビジョンとトラッカーの境界方向を比較でき、ポート管理と参照関係も識別可能。独立指摘 IFR190-01～03 解消。 |
| 処理の正しさ、境界・失敗時の扱い | Windows／Dockerのユニキャスト境界、両側のマルチキャスト、送信先取得、データの内容・長さ、失敗と取消、復帰時の所有IDと時間制限を実装と照合。 |
| 具体例と受け入れ条件・テスト | 64076から60463への更新と受信口39111の維持を確認。先行版記録の値を借りた説明であり、現行候補の実測や固定設定とは扱わない。S/AC/T-01～12を対応付け、既存試験と計画を区別。 |
| 図・対応表・定義参照 | 4枚のSVGと編集元の内包XMLが一致。処理名・クラス・関数・対応表、相対リンクおよび固定コミット参照40種類の存在・行範囲を確認。 |
| 判読性・保守性 | 原寸での静的描画と幅360pxでの描画を実施し、4枚を幅360pxで目視確認。処理名や分岐を判読できる。Draw.ioの編集往復確認とは区別する。 |
| 差分範囲、直接依存、API・構成・ワークフロー | 変更範囲は上記10件に限定。直接依存する転送・AppHost・製品の受信送信コード、設定、テスト・ワークフローが比較先mainと一致することを確認。API・データ形式・設定・動作の変更なし。新たな秘密情報の取扱いやセキュリティ境界の変更なし。 |
| 他PRと履歴 | #160の試合起動・実測、#176／#180の固定入力準備の担当箇所は二重変更していない。既存の実測・履歴資料を保持。これらの統合後には #185 の範囲で文書全体の整合と時間・実測・受け入れ状況の分離を再確認する。 |
| 検査・CI・報告 | 対象文書検査と差分検査を実施。固定実装HEADのCIを照合し、スキップと未実施を成功と区別した。 |

上表の技術範囲は確認済みで、新規必須指摘はない。実機・編集往復・全体文書検査の既存不合格・先行PRの統合後確認については、以下の保留事項に留める。

## 検査証跡

固定実装HEADを一時展開し、以下を確認した。ローカルの準備済みツールを使用した。

| 検査 | 結果 |
| --- | --- |
| `npm run lint:md:text -- --files Testing/duck-development-udp-design.md` | PASS（最終報告の保存前に同じHEADで再実行） |
| `npm run lint:md:spell -- --files Testing/duck-development-udp-design.md` | PASS、指摘0件 |
| `npm run lint:md:whitelist -- --files Testing/duck-development-udp-design.md` | PASS |
| `git diff --check`（PR全差分・独立修正差分） | PASS |
| 図の静的描画 | Inkscapeで原寸・幅360pxの4枚を描画、幅360pxを目視確認 |
| 図の編集元・リンク | 4組の内包モデルが一致、相対リンク・固定参照40種類を確認 |

初回独立レビュー時の全体文書検査は、当時の固定HEADとmainの一時展開に対し、32文書中9文書のcspell指摘542件で不合格だった。両者の指摘は完全一致し、対象文書に新規指摘はなかった。以前のPR報告の1,406件という値はその条件で再現していない。今回の固定実装HEADでは対象文書の3検査を再実行して成功したが、全体文書検査の再実行はしていない。全体検査を成功とは扱わない。

### 固定実装HEADの自動CI

[Run 46207835787](https://github.com/ibis-ssl/Duck/actions/runs/46207835787) の `head_sha` は `c3b451cd856327566b4b2d4c277e55cd76f8ef7b`、イベントは `pull_request`、状態は `completed`、結論は `success`。独立修正確認時は実行中だったため成功扱いせず、その後の親担当の追認と、報告保存前のAPI・ジョブログの参照で完了・成功を確認した。

| ジョブ・検査 | 結果 |
| --- | --- |
| test | success |
| .NET テスト | 1,635件成功、0件失敗、4件スキップ（合計1,639件） |
| CM4 nativeビルド・テスト、AutoRef agentビルド | success |
| Dockerなしの受け入れ方針・試合録画保持検査 | success |
| Linux発行物検査 | success |
| ASPIRE-NET-002 Linux packet flow | skipped |
| ASPIRE full-stack Linux acceptance | skipped |

スキップされた検査は実行成功としない。手動CIは開始していない。CIは製品の通常テスト・検査を確認したものであり、設計書の新規試験計画全部やWindows実機の受入成功を示すものではない。

## 保留・境界

- Draw.io CLIによる編集・保存・再読込の往復は未確認。静的描画とモデル一致を編集往復確認済みとはしない。
- Windows実機、Dockerによる受け入れ、T-01～12の新規試験計画の実行は今回の文書変更の範囲外。
- 既存の全体文書検査不合格は別扱い。先行PR統合後の整合性と実測分離・固定参照の再照合も残件であり、親課題 #185 の完了を示さない。
- 技術的な必須指摘は0件。承認後のマージ判断は親担当・利用者に委ねる。

## 管理上の証跡コミット

予約所有者: `review-enforcer`。予約識別子: `Duck-190-PR197-independent-final-20261129002743`。予約先: `reports/issue-190-pr-197-independent-final-review-20261129002743.md`。2026-11-29 00:27:43 UTCにメタデータのみ予約し、独立初回レビューから同一予約を維持した。保存前に固定実装HEADと公開ブランチの一致、予約先の未作成を再確認した。

この報告は `reviewed_implementation_head: c3b451cd856327566b4b2d4c277e55cd76f8ef7b` を最初の親とする単一の管理上の証跡コミット（report attestation）に追加する。報告以外のパスを変更してはならない。技術判定は固定実装HEADに適用し、この報告を追加するコミット自身を実装確認済みとは扱わない。証跡コミットのSHA・最初の親・差分・公開HEAD・公開後の自動CIはコミット後に外部のチャットで記録する。これ以外の後続Gitコミットがある場合は、完了判定を再利用せず通常修正確認と独立担当の限定確認を行う。PRはDraftのまま、マージしない。
