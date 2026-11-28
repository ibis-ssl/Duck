# Duck #172 / Draft PR #184 通常修正確認追補

## 対象・判定

- [課題 #172](https://github.com/ibis-ssl/Duck/issues/172)、[Draft PR #184](https://github.com/ibis-ssl/Duck/pull/184)、`design/issue172-live-tracker-settings-successor`。
- 通常修正確認対象 HEAD: `5ad56949cdc5f17d2476b5b5366c7c9d14a5c607`。直前の確認対象: `a1f6a8c84477674f9ee51fd9aafe3297a39a5afa`。
- [既存の通常レビュー報告](issue-172-pr184-normal-review-20261128155924.md)（技術対象 `6a00830e17ebd8066651e27a7de437a9ca446cab`）は保存したまま、本追補を別に記録する。
- 同じ通常担当による修正確認の結果、**合格（pass）、残存必須指摘0件**。独立最終レビューの判定ではない。

## 修正確認

親から指定された独立レビュー IFR184-01～07 の確認条件について、`abd7fa3fc3219c3edfdf13ccac87529e5421c80d` から `a1f6a8c` への差分を確認済み。独立レビュー原文は取得できていないため、個々の番号・重大度の対応や独立判定の解消を代行したとは扱わない。その通常確認で残った3件を今回確認した。

| 必須補足 | 修正確認結果 |
| --- | --- |
| 実効値の下限を適用する項目 | ロボット・ボール各3項目の `ProcessNoise`、`MeasurementNoise`、`VisibilityHalfLifeSeconds` のみに適用。各 `OutputVisibilityThreshold` は0.0001と0.001を異値とする。本文、S-14、AC-01、T-02、T-05が一致。 |
| 記録開始拒否の時間範囲 | 設定変更の適用待ち・処理中に限り拒否し、全要求完了後は通常条件で許可。記録開始が先なら最終書き込みまで変更拒否。S-15、AC-05、T-04も一致。 |
| API の正常受付・既存失敗経路 | 競合なしで既存の設定解決が成功した妥当な設定名だけ202。未登録名の既存失敗経路は維持。条件表、AC-10、T-10、図のラベルと固定出典が一致。 |

[確定版の詳細設計](https://github.com/ibis-ssl/Duck/blob/5ad56949cdc5f17d2476b5b5366c7c9d14a5c607/Tracker/Design/DebugHost/live-tracker-settings-detail-design.md) を確認した。受付時検証と再検証失敗時の扱い（案1）、記録外の画面・API 調停と競合時409（案2）は本人承認前の提案であり、確定仕様・実装済みとは認定しない。記録を理由とする409は旧設計の継承である。

## 図・検証

- 変更した [API 調停案 SVG](https://github.com/ibis-ssl/Duck/blob/5ad56949cdc5f17d2476b5b5366c7c9d14a5c607/Tracker/Design/DebugHost/live-tracker-settings-api.dio.svg) を Inkscape CLI で原寸760×1080pxと幅360px（360×512px）にPNG化して目視。「既存の設定解決へ／成功時202」が切れず、承認前の案2と既存経路が区別されている。埋め込み Draw.io XML と表示文字列が一致し、変更セルは1件、寸法・接続は不変。
- 他の2図は `a1f6a8c` と同一。前回の実描画（全体図760×2540px・360×1203px、競合図760×1300px・360×616px）を今回の新規描画とは扱わない。前回の解消項目を再開する回帰証拠なし。
- 対象差分の `git diff --check`、新設計書の textlint・cspell・whitelist はすべて成功。
- 自動CI: [対象HEADの run 46165382398](https://github.com/ibis-ssl/Duck/actions/runs/46165382398) は通常修正確認時点で実行中。前版の [run 46164751682](https://github.com/ibis-ssl/Duck/actions/runs/46164751682) は失敗（`DockerContainerWrapperLifecycleTests.LogFollowerReapTimeoutReturnsFailureAndStillCleansContainer`）。前版の結果を対象HEADへ転用しない。
- Draw.io GUI、ブラウザ固有表示、実機、将来の録画用 MCAP は未確認。製品実装、手動CI、旧PR変更、マージは対象外。

## 保存状態

通常報告の `normal_persistence`。作成時点は `commit_pending`、判定は上記通常レビュー対象 HEAD に限定する。報告追加後の SHA とその CI は別に扱う。独立レビューの予約・最終報告は本追補では行わない。
