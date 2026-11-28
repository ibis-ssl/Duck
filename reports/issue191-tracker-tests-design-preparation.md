# #191 Tracker.Tests 設計整備の準備記録

## 対象と重複

2026-11-28 時点の Duck main: `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
CodexSkill main: `7d43d1d8b5b51d01c3598f32e4da6d34dd3cdc71`。
両方の origin/main を取得した。公開中の PR の変更ファイルを比較した結果は次のとおり。

| 対象 | 重複 PR | 扱い |
| --- | --- | --- |
| [テスト保守性詳細設計](../Tracker/Design/Core/tracker-test-maintainability-detail-design.md) | [#67](https://github.com/ibis-ssl/Duck/pull/67) | 本文は変更せず、分割前の記述を履歴として扱う案を準備する。 |
| [全体受入試験設計](../Tracker/Design/Testing/aspire-fullstack-fixture-stability-design.md) | [#88](https://github.com/ibis-ssl/Duck/pull/88)、[#126](https://github.com/ibis-ssl/Duck/pull/126) | 本文は変更せず、現行の受入経路を整理する案を準備する。 |

重複のない図4点を先に作成した。重複解消後、各設計本文へ相対リンクで組み込み、下記の対応表を反映する。現時点で設計本文の更新完了とはしない。

## 保守性詳細設計の更新案

旧単一クラスを分割する計画ではなく、現行の責務境界を示す。対象はテストであり、製品の構成変更ではない。

![追跡エンジンと Coordinator の契約試験](../Tracker/Design/Core/tracker-tests-responsibility-overview.dio.svg)

[TrackerContractFixture](../Tracker/Tracker.Tests/Contracts/TrackerContractFixture.cs) が Engine と設定を生成し、TestData が入力を生成する。Coordinator の試験は通知・送信・診断の観測を扱う。図はこの二つの代表経路であり、全テスト一覧ではない。外部 AppHost を起動する経路と混同しない。

![入力時刻順の契約試験の具体例](../Tracker/Design/Core/tracker-tests-buffering-detail.dio.svg)

| 事象 | 受入条件 | 既存試験の根拠 |
| --- | --- | --- |
| 到着順と観測時刻順が異なる | 2.0、1.0、3.0 秒の順に入力。並べ替え幅 100 ms、統合幅 20 ms。2番目で 1.0 秒、3番目で 2.0 秒が確定 | [TrackerEngineBufferingContractTests](../Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs) の Update_FlushesBufferedDetectionsInEventTimeOrder_WhenArrivalOrderDiffers |
| 統合幅を超過 | 1.000、1.025 秒、統合幅 10 ms。別の2フレームとして確定 | 同上の Update_SplitsFrames_WhenObservationsExceedMergeWindow |
| 確定したフレーム、派生イベント | スナップショット更新と送信、イベントの通知順を確認 | [TrackerCoordinatorFrameFlowTests](../Tracker/Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs) |
| 形状変更、設定切替 | 旧世代の状態や入力を持ち越さない | [TrackerEngineGeometryProfileContractTests](../Tracker/Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs)、[TrackerCoordinatorResetAndProfileTests](../Tracker/Tracker.Tests/TrackerCoordinatorResetAndProfileTests.cs) |
| ロボット、ボール、接触、場外 | 責務ごとに独立した契約を保つ | [Contracts](../Tracker/Tracker.Tests/Contracts)：RobotTracking、BallTracking、KickContact、BallLeftField の各契約試験 |
| 診断記録 | キャプチャー時の診断内容、読み取りを確認 | [TrackerCoordinatorDiagnosticsCaptureTests](../Tracker/Tracker.Tests/TrackerCoordinatorDiagnosticsCaptureTests.cs)、[TrackerRenderSnapshotLogReaderTests](../Tracker/Tracker.Tests/TrackerRenderSnapshotLogReaderTests.cs) |

追加計画: 文書の差分で旧クラスへの参照を整理し、既存メソッド名と検証条件を保つ。試験実装の追加や変更は今回の対象外。

## 全体受入試験設計の更新案

![全体受入試験の起動・観測境界](../Tracker/Design/Testing/tracker-tests-fullstack-overview.dio.svg)

[Tracker.Tests.csproj](../Tracker/Tracker.Tests/Tracker.Tests.csproj) は通常のビルドで AspireFullStackAcceptanceTests.cs を除外する。全体受入は `RunAspireFullStackAcceptance=true` で有効にする。[CI の起動と受入の定義](../.github/workflows/dotnet-test.yml) では AppHost を先に起動し、準備完了後に試験を呼ぶ。試験メソッド自体は AppHost を起動しない。

[FullStack_ReachesActiveRefereeAndMovesCraneRobot](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs#L423) では `DUCK_ASPIRE_STACK_ID` と同一実行の manifest を読み、動的な endpoint を解決する。Game Controller の WebSocket 操作と RefereeDriver の HTTP 観測、Simulator control relay による初期配置、DebugHost の Vision・比較観測を使う。Simulator の Vision は Duck RuntimeHost/Tracker と DebugHost の入力であり、比較時の Tracker 出力は DebugHost の観測対象となる。試験はホスト側で UDP 審判・Vision を直接受信する経路ではない。

![移動・審判状態の判定](../Tracker/Design/Testing/tracker-tests-fullstack-motion-detail.dio.svg)

右側の監視は移動から比較、最終状態確認を含む callback と並行する。再開時は残時間で ACTIVE を取得し直し、新しい Vision を基準にする。図の監視・再開分岐の詳細は次表のとおり。

| 事象 | 受入条件・失敗 | 既存試験の根拠 |
| --- | --- | --- |
| チーム名・色・実行識別子 | 既定 crane / YELLOW、別実行 manifest や BLUE は拒否 | [CraneFixtureSettingsTests](../Tracker/Tracker.Tests/CraneFixtureSettingsTests.cs)、[CraneFixtureManifestTests](../Tracker/Tracker.Tests/CraneFixtureManifestTests.cs) |
| チーム情報欠落・回復 | 最大3要求、1秒間隔、最終要求後1秒の猶予、回復上限10秒 | [RefereeReadinessStateTests](../Tracker/Tracker.Tests/RefereeReadinessStateTests.cs) |
| 起動済み環境の初期確認 | 2分の全体信号期限、HALT と期待名が一致、初期配置後の Vision、ACTIVE への遷移 | [AspireFullStackAcceptanceTests](../Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs) |
| ACTIVE 後に Vision が来ない | 60秒の移動枠内に新しい Yellow Vision がない場合 VISION_INGRESS_FAILURE | 同上 |
| 同じロボットの移動 | 同一チーム・ID で 100 mm 以上。別 ID、Yellow を含まない frame は不可 | [RobotMotionAcceptanceVerifierTests](../Tracker/Tracker.Tests/RobotMotionAcceptanceVerifierTests.cs) |
| 移動後の比較・再確認 | Duck、ER-Force、TIGERs の3役割と3組の Compared を確認。最終状態の ready、進行指令、counter が一致。移動・比較期限超過は DCP_MOTION_FAILURE | AspireFullStackAcceptanceTests |
| 進行指令の喪失 | HALT、direct-free STOP は残り時間で再開。それ以外は状態喪失診断。UDP の回帰経路では停止注入から REFEREE_STATE_LOSS を検証する | AspireFullStackAcceptanceTests、[ActiveRefereeMotionWaitTests](../Tracker/Tracker.Tests/ActiveRefereeMotionWaitTests.cs) |
| 後始末 | 同じ実行の所有資源だけを後始末し、試験結果・診断を保存 | CI の起動と受入の定義 |

上記は実装・既存試験から読んだ契約であり、今回の実測ではない。追加計画は重複解消後の文書反映と、その時点の HEAD での再照合のみ。実機、手動 CI、コード、設定、テスト実装は対象外。

## 図と文書の確認

- 独立 SVG の描画: Inkscape で4図とも原寸幅400 px、縮小幅360 px の PNG を生成。文字、矢印、境界、切れを目視確認。
- 埋め込みモデル: SVG の content 属性から mxfile、mxGraphModel を展開。4図ともラベル、頂点、矢印の接続先、独立 SVG の線数を確認。
- Draw.io CLI は未導入。Draw.io による再描画、編集・保存・再読込は未確認。静的画像・構造確認をアプリでの確認と同一視しない。
- 設計本文は既存 PR と重複するため未編集。図は本記録から相対リンクする。重複解消後に本文の文書検査と相対リンク確認を再実施する。
- reports 配下の記録はリポジトリの Markdown 検査対象外。相対リンクの参照先を別途確認する。
- 変更前の対象2文書を指定して `lint:md:text`、`lint:md:spell`、`lint:md:whitelist` を実行し、いずれも終了コード0。記録は対象リストに含まれないことを確認した。
- 記録からの相対リンク22件は全て参照先が存在する。設計本文未変更のため、記録の確認は更新後の本文検査を代替しない。
