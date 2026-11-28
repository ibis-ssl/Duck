# Duck #186 / PR #192 通常修正確認追補

## 対象と判定

- Issue: [#186](https://github.com/ibis-ssl/Duck/issues/186)、Draft PR: [#192](https://github.com/ibis-ssl/Duck/pull/192)、ブランチ `docs/issue-186-tracker-core`、base `main`
- 基点: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`
- 比較起点: `657ce677f35ca9f9cadbec15c90258d5fe0efa59`
- 今回の通常修正確認対象（reviewed_implementation_head）: `63a6be4f6419b0c01de55fd0d04c0f8088ef3f6e`
- 既存の[通常レビュー報告](https://github.com/ibis-ssl/Duck/blob/657ce677f35ca9f9cadbec15c90258d5fe0efa59/reports/issue-186-pr192-normal-review-20261128162754.md)は、対象 `96e32672c17d029474cb8df1265d3ec19d43829e` の記録として改変しない。本追補は独立レビューで指摘された3件への修正について同じ通常レビュー担当が確認した記録であり、独立最終レビューの判定、報告、予約、attestation ではない。
- 通常修正確認の判定: 合格（pass）。今回の必須修正事項 IFR-01、IFR-02、IFR-03 は全件解消。新規必須指摘なし。Draw.io アプリでの編集往復は引き続き未確認。
- 担当: 初回の通常レビューからの同一担当。今回の設計・図・コードの修正には携わっていない。モデルや推論強度の指定・適用について新たな観測証拠はなく、推定しない。
- 記録時刻: 2026-11-28 16:44 UTC。

Duck と CodexSkill の `origin/main` を取得し、固定対象と作業木を確認した。今回も CodexSkill の設計書テンプレート、通常修正確認と通常報告保存の手順（`e401662491695e51d0b8a2d8771c8426dd2b01f1`）に従った。

## 対象差分と規模

比較起点から今回の対象までの差分は、`Tracker/Design/Core/` 配下の次の3件のみ。

- [tracker-architecture-plan.md](https://github.com/ibis-ssl/Duck/blob/63a6be4f6419b0c01de55fd0d04c0f8088ef3f6e/Tracker/Design/Core/tracker-architecture-plan.md)
- [tracker-core-engine-detail-design.md](https://github.com/ibis-ssl/Duck/blob/63a6be4f6419b0c01de55fd0d04c0f8088ef3f6e/Tracker/Design/Core/tracker-core-engine-detail-design.md)
- [tracker-engine-update.dio.svg](https://github.com/ibis-ssl/Duck/blob/63a6be4f6419b0c01de55fd0d04c0f8088ef3f6e/Tracker/Design/Core/tracker-engine-update.dio.svg)

製品コード、公開契約、設定、テストコード、履歴、進捗管理、ワークフロー、既存通常報告、他3図に変更なし。[PR #184](https://github.com/ibis-ssl/Duck/pull/184) の設定切り替え箇所と今回差分は重複しない。PR の自動終了指定は `Closes #186` のみ。

## 独立指摘の通常修正確認

指摘の出典は親からの依頼と [PR #192 の「独立レビューへの対応」](https://github.com/ibis-ssl/Duck/pull/192)。独立指摘の必須という重要度を維持する。独立担当の判定や独立報告の内容は本追補で代替・変更しない。

### IFR-01（必須）: 形状なし・検出なしの経路

**解消。** 以前の図では形状なしから検出判定へ入る線と、検出なしから確定へ向かう線が逆方向で同じ区間を使用し、判定を飛ばす経路に見えた。今回の図は経路を分離した。

- 形状なし: 左側から検出判定の上側斜辺へ到達する矢印。静的 SVG の折れ線は `62,351 4,351 4,1038 151.429,1038`。
- 検出なし: 検出判定の左端から別の折れ線で `FlushCommittedFrames` へ到達する矢印。折れ線は `80,1063 18,1063 18,1085 4,1085 4,1422 30,1422`。両線に逆向きの共用区間なし。
- 埋め込みモデルも `geometry` → `detection` と `detection` → `flush` の異なる接続で、途中点と接続位置が静的図に対応。検出ありでは観測時刻の選択、遅延判定、破棄／受付を通る。

幅360pxの実描画で形状なしの矢印が検出判定へ入り、検出なしの矢印が検出判定から出ることを区別できた。[実装](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L69-L115) の二つの独立判定、最後の確定処理と一致している。

### IFR-02（必須）: 確定組ごとの通知件数・順序・非 null 条件

**解消。** [詳細設計 L84–104](https://github.com/ibis-ssl/Duck/blob/63a6be4f6419b0c01de55fd0d04c0f8088ef3f6e/Tracker/Design/Core/tracker-core-engine-detail-design.md#L84-L104) と更新詳細図は、状態を構成する順序とイベントの追加順序を分離した。

- 初期化の通知は確定件数によらず先頭に置く。確定0件の場合にイベントが空のケースと初期化通知のみのケースを区別している。
- 各確定組につき `WorldFrameCommitted` 1件を追加し、その後、各条件が成立した場合だけ `KickDetected`、`ContactChanged`、`BallLeftField` をこの順に追加して次の組へ進む。1件・2件の具体的な順序例がある。
- [FrameCommit.cs の反復](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L52-L58) と[イベント追加処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L181-L235) に照らし、件数と順序、条件式が一致する。
- [全体設計 L40–49](https://github.com/ibis-ssl/Duck/blob/63a6be4f6419b0c01de55fd0d04c0f8088ef3f6e/Tracker/Design/Core/tracker-architecture-plan.md#L40-L49) の通知表では、対応フレームが必要なことに加え `KickDetected` は `KickedBall`、`BallLeftField` は `BallLeftField` が非 null であることを明示し、`ContactChanged` にはその追加条件を課さない。[DispatchResult の条件](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L26-L55) と一致する。

[既存の実構成による通知順テスト](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs#L70-L99) は、対象入力で `world-frame:2` → `kick:2` → `contact:2` を期待している。これは全条件の実測結果ではないと文書が明示している。複数件のイベント列およびその他の条件はコードから確認した設計上の期待結果であり、全組合せを個別テストで実証したとは扱わない。

### IFR-03（必須）: 旧手順と確定数・UDP 有効条件の整合

**解消。** [全体設計「受信から配信まで」L568–579](https://github.com/ibis-ssl/Duck/blob/63a6be4f6419b0c01de55fd0d04c0f8088ef3f6e/Tracker/Design/Core/tracker-architecture-plan.md#L568-L579) の手順5〜7で、0件以上の確定フレーム・イベントを受け、確定0件ならパケット生成なし、初期化通知は処理し、複数件は全件処理することが明確になった。UDP 送信有効時だけマルチキャストする条件も追加。既存の受信、キャプチャー、未加工状態保存、表示の順序や責務は保持している。

[確定処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L11-L58)、[DispatchResult と PublishFrame](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11-L71)、[UdpTrackerPacketPublisher](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L67-L81) に一致する。パケット生成と実送信の有効条件を区別しており、前回修正した全体図とも矛盾しない。この確認は設計文書と既存実装の照合であって、通信の実測ではない。

## 検証

- 指定 HEAD から `git show <HEAD>:<PATH>` により変更図を一時領域に取得し、`inkscape <diagram.dio.svg> --export-width=360 --export-filename=<diagram-360.png>` で実際に描画。結果は 360 × 2270 px（SVG 原寸属性 720 × 4540）。文字の欠け・重なりを認めず、上記分岐の到達先と確定組ごとの通知列を目視した。
- 埋め込み `mxGraphModel` の XML、セル ID の一意性、接続先、表示ラベルを照合。29頂点、35接続、静的矢印35本、ラベル一致。変更なしの3図は前回版と同一である。Draw.io アプリによるモデル再描画、編集保存・再読込の往復は未実施であり、静的描画・XML 照合とは区別する。
- 固定 HEAD の一時コピーで、既存設定を使用し `npm run lint:md:text -- --files <対象2文書>`、`npm run lint:md:spell -- --files <対象2文書>`、`npm run lint:md:whitelist -- --files <対象2文書>` をそれぞれ実行。すべて終了コード0、cspell 指摘0件。対象は `Tracker/Design/Core/tracker-architecture-plan.md` と `Tracker/Design/Core/tracker-core-engine-detail-design.md`。
- 全文書 `npm run lint:md` の基点・対象 HEAD の追跡済み32文書で同条件比較。双方終了コード1、既存違反542件・9ファイルの検出内容が一致し、新規違反0件。PR 本文の53文書・1406件・30ファイルとは別の対象集合。全文書検査の失敗を成功と扱わず、対象文書個別検査の成功と区別する。
- 基点からの追加相対リンク11箇所（図リンク4件）、固定コミット行リンク24件は、ファイル・見出し・行範囲を確認して全件解決。基点および比較起点からの `git diff --check` は成功。PR 本文は今回 HEAD、図寸法、リンク数に一致する。

### 対象 HEAD の自動 CI

[.NET tests #1344 / run 46166489104](https://github.com/ibis-ssl/Duck/actions/runs/46166489104) は今回対象 `63a6be4f6419b0c01de55fd0d04c0f8088ef3f6e` の pull_request run であり、報告保存時に完了・success を確認した。

- [test job 141045056231](https://github.com/ibis-ssl/Duck/actions/runs/46166489104/job/141045056231): success。`Run dotnet test` および Linux publish 出力検証が成功。
- [ASPIRE-NET-002 Linux packet flow](https://github.com/ibis-ssl/Duck/actions/runs/46166489104/job/141045057630): skipped。
- [ASPIRE full-stack Linux acceptance](https://github.com/ibis-ssl/Duck/actions/runs/46166489104/job/141045949514): skipped。

前回報告の対象 HEAD の CI 成功と今回 HEAD の結果を混同していない。手動 CI やローカル製品テスト・実機検証は行っていない。CI の成功はスキップされた実通信・全体受入を実証しない。

## 判定、未確認事項、保存境界

通常修正確認では独立指摘3件の必須修正を図、本文、直接依存のソースと既存テスト根拠に照らし解消と判断した。新規必須指摘はない。前回通常レビュー R-01〜R-07 について、今回の変更範囲内で回帰の証拠を認めなかった。Draw.io 編集往復、既存全文書違反、スキップされた CI 検証は引き続き区別して記録する。

本追補は `reports/issue-186-pr192-normal-review-addendum-20261128164448.md` の通常報告（repository_file / normal_persistence）1件として、今回の技術的判定対象の直後に追加する。既存報告の判定や過去の証拠、独立報告パス・予約には触れない。追補自身の将来 SHA を本文に含めず、push 後の HEAD は外部返信で記録する。追補コミットに対する自動 CI は、上記の技術的判定対象の CI とは別である。

次工程は親が同じ独立担当による指摘・CI 差分に限定した確認へ戻すこと。本追補は独立最終の合格判定ではない。設計・コード・図・他ファイルの変更、PR 本文またはコメントの変更、手動 CI、マージ、独立最終レビューの予約を行わない。
