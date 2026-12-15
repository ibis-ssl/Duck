# Duck #225 / PR #229 独立最終レビュー報告

## 判定

**第1段階は `pass_with_held`。必須指摘は0件です。** 技術判定は、レビュー対象の実装HEAD `293ff06954996b290abbb0a44ff7c57b334fb49d` にのみ適用されます。留保は対象外の Windows 標準ユーザー起動確認です。この留保は第1段階の技術判定を妨げません。

## 対象・予約・レビュー担当

- Issue: [#225](https://github.com/ibis-ssl/Duck/issues/225)
- PR: [#229](https://github.com/ibis-ssl/Duck/pull/229)
- リポジトリ / ブランチ: `ibis-ssl/Duck` / `task/issue-225-tracker-observation-region`
- `reviewed_implementation_head`: `293ff06954996b290abbb0a44ff7c57b334fb49d`
- `initial_independent_reviewed_head`: `293ff06954996b290abbb0a44ff7c57b334fb49d`
- 基準および merge base: `1288c3d38b47eea93f176c42331dafb97acddcef`
- 対象範囲: 基準の直後からレビュー対象HEADまでの4コミット、11ファイル。公開PR参照とローカルHEADは一致し、作業treeはclean、`git diff --check` は成功していました。`35ea2c8` 以降の2コミットは同じ通常検証報告書だけを変更しています。
- 独立レビュアー: この委任で着任した単独のレビュアー（GPT-6.2 Sol High）。実装、実装修正、通常レビューには関与していません。
- 通常レビュー必須指摘への対応表、必須finding、重大度変更、独立レビュー後の closure はありません。

予約情報:

```yaml
report_persistence_mode: deferred_attestation
reservation_owner: review-enforcer
reservation_identity: duck-225-pr229-independent-final-v1
reservation_state: metadata_only
reserved_path: reports/issue-225-pr229-independent-final-review.md
report_attestation_head: null
report_attestation_allowed: true
```

## 要求適合・確認内容

第1段階では、設定した練習用観測領域で**追跡候補だけ**を絞ります。ホスト起動設定、領域の保存・表示・再計算、録画後の領域変更は対象外です。

### 時系列確定、候補選別、原観測

- `Update` → `FlushCommittedFrames` → `CommitGroup` の順で進み、時系列で確定したグループから追跡用観測を生成します。領域判定は `CommitGroup` 内で観測中心の X/Y に適用され、ボール対応付け、両チームのロボット候補登録、近接抑制、カメラ間外れ値除外より前に候補を絞ります。[FrameCommit.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101)
- 四辺・四隅、境界ちょうどと各辺の直外、同番号、近接する別番号、複数球・複数カメラの回帰試験を確認しました。[TrackerEngineObservationRegionContractTests.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Tests/Contracts/TrackerEngineObservationRegionContractTests.cs#L23)
- 元の `SourceDetections` は確定順、各観測の順序、時刻、カメラID、入力番号を保持します。領域外の観測も確定され、既存の欠測予測・可視性減衰・失効へ進みます。[DetectionBuffer.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Core/Engine/TrackerEngine/DetectionBuffer.cs#L25)
- `BallLeftField` は従来どおり主対象ボールと競技フィールド形状で判定します。領域境界を越えたことだけで競技フィールド退出とみなさない経路を確認しました。[BallLeftField.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Core/Engine/TrackerEngine/BallLeftField.cs#L11)・[欠測・退出の回帰試験](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Tests/Contracts/TrackerEngineObservationRegionContractTests.cs#L151)

### Coordinator、設定、記録・再生境界

- 公開 `TrackerCoordinator` の初期設定とプロファイル切替で領域が複製されます。同じ座標の別インスタンスは同値、座標変更は設定切替として扱われ、実エンジンの追跡結果まで回帰試験で確認しました。[TrackerCoordinator.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L27)・[TrackerCoordinatorResetAndProfileTests.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Tests/TrackerCoordinatorResetAndProfileTests.cs#L28)
- 両ホストの既存設定経路では領域は `null` で、全域が追跡対象です。RuntimeHost はデコードと追跡より前に生パケットを記録し、既存の `AreaSelection` 無効形式を読み書きします。
- `JsonIgnore` により `ObservationRegion` は通常設定JSONおよびMCAP設定メタデータに含まれません。MCAPの移動後読戻し、無効設定の保持、領域状態欠落時の従来どおりの拒否、CaptureReplayの設定入力を確認しました。[RuntimeVisionReceiverService.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.RuntimeHost/RuntimeVisionReceiverService.cs#L195)・[RuntimeMatchRecordingTests.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Tests/RuntimeMatchRecordingTests.cs#L499)・[CaptureReplayTests.cs](https://github.com/ibis-ssl/Duck/blob/293ff06954996b290abbb0a44ff7c57b334fb49d/Tracker/Tracker.Tests/CaptureReplayTests.cs#L206)
- API・データ互換性、エラー処理、設定・ワークフロー、セキュリティ、保守性に必須指摘はありません。

## 主要カバレッジ

| 観点 | 判定 | 証拠・注記 |
| --- | --- | --- |
| 要求・設計への適合 | `checked_no_finding` | 確定後、候補追跡処理より前に観測中心で選別。領域外は既存欠測経路へ渡る。 |
| 境界・番号・近接・球・複数カメラ | `checked_no_finding` | 境界・直外、同番号と別番号、複数球・カメラの契約試験と呼出し順。 |
| 入力の順序・時刻・カメラ・番号の保持 | `checked_no_finding` | 原観測は変更せず `SourceDetections` に渡る。 |
| 競技フィールド退出・無効設定時の動作 | `checked_no_finding` | `BallLeftField` は競技フィールド形状で判定。既存無効形式と欠測処理を維持。 |
| API・JSON・MCAP・CaptureReplay互換性 | `checked_no_finding` | 通常JSONとMCAP metadata に練習領域を保存しない。既存経路・拒否動作を保持。 |
| エラー診断・セキュリティ・保守性 | `checked_no_finding` | 必須指摘なし。重大度の再分類なし。 |
| 検証・CI | `checked_no_finding` | 親の全体試験結果と、独立レビュー担当が読み戻した同一HEAD CIを下記に記録。独立レビュアー自身は試験を再実行していません。 |

## 検証・CI証拠

- 親から受領した通常検証結果: Cloud Codex、.NET SDK 10.0.401、通常ユーザー、既存Docker接続で `/usr/local/bin/docker-init -s` を親プロセスとして実行。`Tracker.Tests` は **1,775成功・0失敗・4スキップ**です。
- 独立レビュアーが読み戻した同一HEADの自動 `pull_request` run: [CI run 47884178921](https://github.com/ibis-ssl/Duck/actions/runs/47884178921)。`test` および `Run dotnet test` は成功、ASPIRE関連2ジョブはスキップでした。独立レビューでは試験を再実行していません。
- PR本文の検証欄は初期候補 `866cf2db` の結果です。ここではそれを指定HEADの検証証拠として扱わず、指定HEADに対応する親の全体結果とCIを上記に記録しました。

## 留保・参考所見

- **Held（対象外）:** Windows標準ユーザーでの起動確認は未実施です。これは第1段階の技術判定を妨げません。
- FA780、Windows実機、運用で収録した過去MCAPの独立再生は未実施です。ホスト起動設定、領域のMCAP保存・表示・再計算、録画後の領域変更は後続範囲です。
- 領域外観測だけを与えるテストにはフィールド形状がなく、形状を与えた状態で `BallLeftField` が発火しない負例を直接assertする試験は確認できませんでした。複数カメラ試験も既存トラックを持つ外れ値除外分岐を直接通す証拠ではありません。一方、領域候補の選別がそれらの処理より前にあることは呼び出し経路で確認しました。これらは参考所見であり、必須指摘や判定変更ではありません。
- 重大度変更はありません。必須finding ID、closure対象、未解決の技術findingはありません。

## 証明コミットと完了条件

本報告は予約された独立最終レビューの結果を保存するもので、技術判定を証明コミットへ拡張しません。`reviewed_implementation_head` は `293ff06954996b290abbb0a44ff7c57b334fb49d` のままです。

- 予約先: `reports/issue-225-pr229-independent-final-review.md`。
- 証明コミットは、実装HEADを第一親とし、本報告ファイル1件だけを変更する**単一の管理目的コミット**として作成します。
- 証明コミットのSHAは、作成・検証後にこの報告書の外部で記録します。本報告書には未来の自己参照SHAを記載しません。
- 追加コミットが後続した場合、この完了判定は無効です。新しい変更を含めるには通常の修正確認を経て、同じレビュアーによる必要な指摘・CI差分のclosureと新しいレビューライフサイクルが必要です。
- 自動CIとマージ前の実利用確認は親が別途扱います。手動CI、FA780、マージは本レビューおよび証明作業の範囲外です。
