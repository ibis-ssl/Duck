# #191 Tracker.Tests 設計整備・通常レビュー対応記録

## 対象と履歴

Duck main: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。CodexSkill main: `7d43d1d8b5b51d01c3598f32e4da6d34dd3cdc71`。
初回準備（PR #195 HEAD `58c7a7f`）では同一パスを編集せず図4点と対応記録を用意した。その後、各旧PR自身の差分と main を照合し、本文2点へ反映（`ff73f55`）、旧 #102 と現行経路を区別（`2da09c4`）。本文未編集は初回の履歴であり、現在の状態ではない。

| 対象 | 同一パスの旧PR | 実編集の判断 |
| --- | --- | --- |
| [保守性詳細設計](../Tracker/Design/Core/tracker-test-maintainability-detail-design.md) | [#67](https://github.com/ibis-ssl/Duck/pull/67) | PR自身の6箇所の文言変更を保護。現行構成・受入条件は独立した節に追加。 |
| [全体受入試験設計](../Tracker/Design/Testing/aspire-fullstack-fixture-stability-design.md) | [#88](https://github.com/ibis-ssl/Duck/pull/88)、[#126](https://github.com/ibis-ssl/Duck/pull/126) | #88 は参照専用の旧版ファイル追加で #102 節なし。#126 の対象は main と同じ blob（SHA-256 `7b3f419150d7bfb102a8486e1607606155b3cf0b6a75f21544274cf441b284b5`）。同一パスを実編集の重複とみなさず、現行節へ追記し旧 #99/#102 の契約を保存。 |

## 通常レビュー対応

対象レビュー HEAD: `2da09c4f764278255e8d2debcf9110ad03afd510`。

| 指摘 | 対応・根拠 |
| --- | --- |
| Core の責務境界 | [TrackerCoordinatorDiagnosticsCaptureTests.cs](../Tracker/Tracker.Tests/TrackerCoordinatorDiagnosticsCaptureTests.cs) 23–93行はファイルやディレクトリを生成しないことと送信成功数1を検証。ホスト記録は [VisionPacketCaptureTests.cs](../Tracker/Tracker.Tests/VisionPacketCaptureTests.cs)、読み取りは [TrackerRenderSnapshotLogReaderTests.cs](../Tracker/Tracker.Tests/TrackerRenderSnapshotLogReaderTests.cs) へ分離。 |
| 並行監視と再開 | [AspireFullStackAcceptanceTests.cs](../Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs) 649–823行の外側の共通期限、初回 Vision、並行監視、再開、再基準取得を図示。再開可否の判定時点で motionBudget.IsCancellationRequested が真なら REFEREE_STATE_LOSS、再開待ち中の期限切れは DCP_MOTION_FAILURE。1376行以降の最終確認の3理由も記載。 |
| 旧契約と現行契約 | [RefereeDriver.cs](../Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs) の IsActive、DriveToActiveAsync、ContinueMatchUntilPostGameAsync、IsCurrentForceStartContext、SelectNormalMatchContinueAction を照合。旧 #99 の2指令、現行の4指令、試合継続の選択条件を区別。 |
| 試験根拠と追加計画 | [RefereeDriverFixtureTests.cs](../Tracker/Tracker.Tests/RefereeDriverFixtureTests.cs)、[RobotMotionAcceptanceVerifierTests.cs](../Tracker/Tracker.Tests/RobotMotionAcceptanceVerifierTests.cs)、AspireFullStackAcceptanceTests の個別メソッド、[DockerContainerWrapperLifecycleTests.cs](../Tracker/Tracker.Tests/DockerContainerWrapperLifecycleTests.cs) を本文で対応。共通期限・初回 Vision・再開からの基準取得の合成検証は追加計画とし、実施済みとは扱わない。 |
| 設計の処理例とデータ方向 | [TrackerEngineBufferingContractTests.cs](../Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs) 20–53行に合わせ入力値、CommittedFrames を記載。 [AppHost Program.cs](../Testing/Duck.Testing.AppHost/Program.cs)、AspireFullStackAcceptanceTests の接続先、[workflow](../.github/workflows/dotnet-test.yml) を照合し、移動試験による起動済み環境の観測と同一ロック競合試験（2545–2698行）を区別。 |
| 記録 | 初回準備の状態と現行の本文編集を区別し、こちらの記録へ反映。 |

## 図と文書の確認

- [Core 責務図](../Tracker/Design/Core/tracker-tests-responsibility-overview.dio.svg)
- [入力の契約試験図](../Tracker/Design/Core/tracker-tests-buffering-detail.dio.svg)
- [全体受入試験の接続図](../Tracker/Design/Testing/tracker-tests-fullstack-overview.dio.svg)
- [移動・比較判定詳細図](../Tracker/Design/Testing/tracker-tests-fullstack-motion-detail.dio.svg)

対象は文書2点、対応する図4点、直接対応する記録のみ。製品コード・テスト実装・旧PRは変更せず、製品テスト、実機、手動CI、画面操作、マージは行わない。

- 独立 SVG: 4図とも Inkscape の原寸（400 / 420 / 460 px）と縮小360 px の画像を出力し、各画像を目視確認。
- 埋め込みモデル: mxfile、mxGraphModel、ラベル、頂点と接続先を展開確認。更新3図はさらに端点と経由点が独立 SVG の polyline と一致することを確認（責務図 11頂点8辺、接続図 10頂点11辺、移動詳細図 16頂点17辺）。既存入力例図は7頂点6辺。
- Draw.io CLI は未導入。アプリによる再描画、編集・保存・再読込は未確認。構造検査と静的描画を実アプリ確認と同一視しない。
- 対象2文書の textlint、cspell、whitelist はすべて終了コード0。報告は文書検査の対象外。
- 相対リンク・文書内リンク: 本文2点28件、記録17件、計45件を確認。git diff --check 成功。
- 再開可否判定時点の期限超過、再開待ち中の期限切れ、初回・再開後の基準取得を組み合わせた試験は未実施の追加計画。製品試験の結果は主張しない。

### a192d2b の通常再確認後の限定修正

R191-02・04 のみ対応。最終審判確認中の期限切れ・状態喪失の分岐を追加し、起動制御の回復・期限の既存2試験と、観測時刻欠落・最終確認中の期限切れの追加検証計画を本文に対応付けた。上記の4図・2文書の検査は前回の記録であり、今回は変更した移動詳細図と受入設計文書だけ再検査した。原寸460 px・縮小360 pxを目視、埋め込みモデルの17頂点20辺と独立SVGの端点・経由点の一致を確認、文書検査3種は終了コード0。相対・文書内リンクは受入設計15件、記録17件を確認。Draw.ioアプリでの再描画・編集往復と製品試験は未実施。
