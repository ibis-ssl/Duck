# Duck #206・PR #219 通常設計再レビュー記録

## 対象と判定

- 記録日：2026年12月5日。
- 対象：[Draft PR #219](https://github.com/ibis-ssl/Duck/pull/219)、`task/issue206-windows-host-standard-match`。
- 確認した技術版：`99318da59b6a86635ce9d167832f0572a7df38f0`。前版の `24752f01b261c9d3030b051c38737b8cbc2baf77` からの修正は設計書1件。 [技術差分](https://github.com/ibis-ssl/Duck/compare/24752f01b261c9d3030b051c38737b8cbc2baf77...99318da59b6a86635ce9d167832f0572a7df38f0)
- 設計の固定起点：`2d67e55c24bdd5dea620dc5ea2ec21edc92fa651`。記録時の親 PR #212 の公開先端：`73c105f1a7c40bca67e735a30abc18aae3e92a4a`。判定は固定起点に対する設計差分に適用する。 [固定起点](https://github.com/ibis-ssl/Duck/commit/2d67e55c24bdd5dea620dc5ea2ec21edc92fa651)
- 親担当から受領した通常設計再レビューの判定は**合格**。必須指摘3件は解消済み。判定対象は Windows ホスト通常試合の設計。

## 必須指摘の確認

| 指摘 | 技術版で確認した内容 | 判定 |
| --- | --- | --- |
| 実取得の区分 | 通常起動では起動処理が不足分だけ取得する。受入では検証側が毎試行、同じ固定計画の全必須イメージを承認済みの取得元から取得し、取得元との通信、ダイジェスト、取得結果、使用実体を当該試行の証拠で照合する。FA780 の既知の拒否が出た場合は停止理由を記録する。 | 解消 |
| 試行と証拠 | 新規に取得した作業コピーから構築する。各試行の同じ観測区間で Crane の受信と `/world_model` の値を照合する。途中停止時は審判段階、現指令と次指令、配置、再開の有無、停止理由、時刻を保存する。 | 解消 |
| 判定と報告の担当 | 起動側は終了判定、証拠の保存、所有資源の片付けを行う。検証側は証拠と残存資源を確認し、各試行と3回連続の合否を判定する。課題担当は試行識別子、証拠、途中停止理由と受入可否を #206 の報告に反映する。 | 解消 |

[対象の設計書](https://github.com/ibis-ssl/Duck/blob/99318da59b6a86635ce9d167832f0572a7df38f0/Testing/issue-206-windows-host-standard-match-design.md)

## 文書と図の検証

Cloud の作業コピーが技術版と一致した状態で、設計書を明示指定して `npm run lint:md:text -- --files`、`npm run lint:md:spell -- --files`、`npm run lint:md:whitelist -- --files` を再実行し、すべて終了値0。技術差分に対する `git diff --check`、設計書内の相対参照、対応表と編集用モデルの7識別子も確認した。

[構成図](https://github.com/ibis-ssl/Duck/blob/99318da59b6a86635ce9d167832f0572a7df38f0/Testing/issue-206-windows-host-standard-match.dio.svg) の Git blob は前版と技術版で同一の `d91687a56d1a4bed08774a74ae29879f2dce8377`。同一の図に対する既存の Inkscape 静的表示と Draw.io 編集用モデルの再描画は、通常確認でそれぞれ合格。両経路で出力された 1060 × 410 の PNG を再確認した。一時モデルでのラベル編集は確認済みで、変更後の保存と再読込は未検証。

## 残る検証

製品実装、固定イメージの実取得、FA780 での通信・完走・3回連続受入は未実施。手動 CI の結果はこの記録の判定根拠に含めていない。独立レビューの既存予約を示す情報は、参照可能な引き継ぎとリポジトリ内では確認できなかった。
