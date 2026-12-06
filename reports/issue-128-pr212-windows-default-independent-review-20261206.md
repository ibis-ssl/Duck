# Duck #128 / Draft PR #212 Windows 起動と固定取得の独立最終レビュー

2026年12月6日 JST。判定は合格（`pass_with_held`）です。必須指摘2件を閉鎖しました。FA780 の正式受入は保留です。 [課題 #128](https://github.com/ibis-ssl/Duck/issues/128) [Draft PR #212](https://github.com/ibis-ssl/Duck/pull/212)

## 対象と証跡

- レビュー対象（`reviewed_implementation_head`）は `d4da210ac4305c9b6a7b99e9b7a70c15920798e9`。ブランチは `review/issue-128-fixed-input-integration`、PR の比較先は `docs/issue-206-windows-match-evidence` です。 [レビュー対象コミット](https://github.com/ibis-ssl/Duck/commit/d4da210ac4305c9b6a7b99e9b7a70c15920798e9)
- 初回独立レビューは `e8888ae1c99eedcf380b7f553b453bd4926cd7b4` を対象とし、比較基準 `786275ddb81dc7e4b9fb5cc12311f7492925d121` からの追加7パスを確認しました。同じ独立担当が `2122db934f5157b4f00ef88e6b3425ad253edb8a`、次いで最終対象で、指摘の修正と関連する CI 差分を確認しました。独立担当は実装、修正、通常レビューに参加していません。最終対象の直前の技術版は `0e55ee10d7612fe5d680cd5bb1258dd98ed7150e` で、その後の差分は通常レビュー引継ぎ1ファイルです。 [初回差分](https://github.com/ibis-ssl/Duck/compare/786275ddb81dc7e4b9fb5cc12311f7492925d121...e8888ae1c99eedcf380b7f553b453bd4926cd7b4) [第1回の修正差分](https://github.com/ibis-ssl/Duck/compare/e8888ae1c99eedcf380b7f553b453bd4926cd7b4...2122db934f5157b4f00ef88e6b3425ad253edb8a) [最終修正差分](https://github.com/ibis-ssl/Duck/compare/2122db934f5157b4f00ef88e6b3425ad253edb8a...d4da210ac4305c9b6a7b99e9b7a70c15920798e9) [通常レビュー引継ぎ](https://github.com/ibis-ssl/Duck/blob/d4da210ac4305c9b6a7b99e9b7a70c15920798e9/reports/issue-128-pr212-normal-review-handoff-20261206.md)
- この文書は `review-enforcer` が独立レビュー前にメタデータとして予約した `reports/issue-128-pr212-windows-default-independent-review-20261206.md` に保存する管理用の証跡です。技術判定は上記レビュー対象 SHA に適用します。証跡専用コミットはその SHA を直接の第一親とする1件で、変更は予約ファイルの追加だけです。証跡の SHA は作成後にブランチ外の引継ぎに記録します。それ以降に Git コミットを加える場合は、通常の修正確認と同じ独立担当による指摘・CI 差分の確認が必要です。

## 指摘の閉鎖

| 指摘 | 必須だった修正と確認結果 |
| --- | --- |
| IR-212-01（P2） | 準備前後の両方で `--ignore-submodules=none` を明示しました。独立確認では隔離した Git 作業木を使い、無視設定のある別サブモジュールの変更を両段階で拒否しました。照合済みの未初期化の固定 Proto 2件はローカルから準備でき、同じ HEAD のまま準備後の厳密な clean 検査を通りました。最終差分でも両段階の検査と例外の範囲を確認しました。 [起動時の検査](https://github.com/ibis-ssl/Duck/blob/d4da210ac4305c9b6a7b99e9b7a70c15920798e9/scripts/start-duck-simulation.cs#L64-L146) |
| IR-212-02（P2） | 端末の読み書き障害、EOF、非対話は `ApprovalUnavailable`、明示拒否は `ApprovalDeclined`、承認後の再検査失敗は `InspectionRecheck` と対応する失敗理由で記録します。イメージの不足がなくても試行全体に理由が残ります。Proto のみ、イメージのみ、両方が不足する組み合わせで追加の模擬21件を確認し、イメージ別の記録がある場合は試行 ID・段階・理由が一致しました。全ケースで Proto 準備とイメージ取得は0件でした。 [診断処理](https://github.com/ibis-ssl/Duck/blob/d4da210ac4305c9b6a7b99e9b7a70c15920798e9/scripts/start-duck-simulation.cs#L652-L700) [回帰テスト](https://github.com/ibis-ssl/Duck/blob/d4da210ac4305c9b6a7b99e9b7a70c15920798e9/Tracker/Tracker.Tests/FixedInputPreparationTests.cs#L83-L139) |

## 起動経路と検証

- 引数なしと `--host-runtime` は Windows の `base`、`--play-match` は Windows ホスト試合です。Docker 内の標準試合は `--play-docker-match`、Windows 診断は `--windows-match-diagnostic` で選びます。固定入力の準備では不足分の承認、承認後の再照合、取得直前の再検査、公式 HTTPS の固定 Proto と Docker レジストリの検査、取得後の Linux/amd64 digest 照合を確認しました。取得記録は転送の根拠が足りない場合に `Unknown` を保持します。 [起動手順](https://github.com/ibis-ssl/Duck/blob/d4da210ac4305c9b6a7b99e9b7a70c15920798e9/Testing/README.md#L118-L157) [固定イメージ取得](https://github.com/ibis-ssl/Duck/blob/d4da210ac4305c9b6a7b99e9b7a70c15920798e9/scripts/start-duck-simulation.cs#L3191-L3277)
- レビュー対象 SHA の Cloud スナップショットで、固定入力103件とランチャー24件の計127件が成功しました。失敗・スキップは0件です。最終確認で Cloud 全体スイートは再実行していません。 [テストの公開ソース](https://github.com/ibis-ssl/Duck/tree/d4da210ac4305c9b6a7b99e9b7a70c15920798e9/Tracker/Tracker.Tests)
- 技術版の自動 CI `47604317691` とレビュー対象 SHA の自動 CI `47604602867` は、それぞれ完了・成功しました。どちらも Linux パケットフローと Linux フル試合受入のジョブは省略されました。 [技術版 CI](https://github.com/ibis-ssl/Duck/actions/runs/47604317691) [レビュー対象の CI](https://github.com/ibis-ssl/Duck/actions/runs/47604602867)

## 保留中の実機受入

FA780 の正式受入は短縮 **0/3**、通常尺 **0/1** です。正式受入の専用入口は未実装です。実 Docker と FA780 での取得、起動、通信、完走、片付けは未確認です。Windows 診断と Docker 内の標準試合は正式受入の試行数から除外します。 [正式受入条件](https://github.com/ibis-ssl/Duck/issues/128)
