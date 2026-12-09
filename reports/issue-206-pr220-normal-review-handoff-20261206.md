# Duck #206・PR #220 通常レビュー引継ぎ

## 対象と目的

- 記録日：2026年12月6日。
- 対象：[Draft PR #220](https://github.com/ibis-ssl/Duck/pull/220)、ブランチ `review/issue-206-windows-host-standard-match-sequence`。
- 通常レビュー対象の固定 HEAD：`7a7a93e990ae06b5e1ea53b3f55c9f161c55ae7b`。親は `b5ffe9f5e6b53abbb2cf571d9dbdee4df0837680`。
- PR base：`review/issue-128-fixed-input-integration`、`3c5f6ae0a84f375b35fc7a0cebd64abd1f8106b1`。設計書が参照する固定入力の起点は `2d67e55c24bdd5dea620dc5ea2ec21edc92fa651`。
- これは親の作業チャットで共有された通常レビュー結果と固定差分を次の独立レビューへ渡すための記録である。記録者による独立レビュー結果ではない。

## 通常レビューの確認事項

親から、固定 HEAD の通常レビューで F1〜F5 と体裁の指摘2件が閉じたと引き継いだ。確認内容は次のとおり。

| ID | 修正・確認内容 |
| --- | --- |
| F1 | 試行ごとに短縮または通常尺を扱い、短縮は各半45秒、通常尺は各半300秒・休憩0秒とする。各尺に対応する終了条件を示す。設計上の入口を実装済みの引数として扱わない。 |
| F2 | 4試行を同じ FA780・固定候補で行う前提を明記し、各試行で新規クローン、ビルド、必要イメージの作成・取得と、同一実行内の記録を求める。 |
| F3 | 受入図に検証側の転送確認と、Windows 起動側による Windows 所有プロセス停止を示す。 |
| F4 | 資源図でビジョンの配信元を Simulator、審判情報の配信元を Game Controller と示す。 |
| F5 | 選択した尺の明示設定を継承環境値より優先し、AppHost 直接起動で通常尺と矛盾する継続上限があれば資源起動前に拒否する。 |
| 体裁1 | 時間設定表を「確認項目 | 短縮 | 通常尺」に転置し、長い設定キーを表の後へ移す。時間、休憩、上限、正規終了の意味は維持する。 |
| 体裁2 | 受入図から `--play-match` 固定の説明を外し、Docker 内で Duck が動く試合は準備確認、診断モードは正式受入外と表す。専用入口を設計上の未実装として明示する。 |

親は対象版の全10ページと原寸図2点を表示して確認済みと報告した。上記の通常レビュー結果と画像確認は親の引継ぎ情報であり、本記録者が独立に再判定したものではない。

## 対象差分と自動 CI

PR #220 の設計差分は Windows ホスト通常試合の設計書、資源構成図、受入手順図である。PR の既存差分には過去の #219 報告も含まれるが、その内容は今回の範囲外で変更していない。

- 固定設計：[設計書](https://github.com/ibis-ssl/Duck/blob/7a7a93e990ae06b5e1ea53b3f55c9f161c55ae7b/Testing/issue-206-windows-host-standard-match-design.md)
- 図：[資源構成図](https://github.com/ibis-ssl/Duck/blob/7a7a93e990ae06b5e1ea53b3f55c9f161c55ae7b/Testing/issue-206-windows-host-standard-match.dio.svg)・[受入手順図](https://github.com/ibis-ssl/Duck/blob/7a7a93e990ae06b5e1ea53b3f55c9f161c55ae7b/Testing/issue-206-windows-host-standard-match-acceptance.dio.svg)
- [自動 CI run 47594885552](https://github.com/ibis-ssl/Duck/actions/runs/47594885552)：`.NET tests`、完了、成功。GitHub の run 検索は固定 HEAD `7a7a93e990ae06b5e1ea53b3f55c9f161c55ae7b` を指定して確認した。

## 範囲外と次の確認

- 専用入口 `--play-windows-match` は設計上の目標で、実装済みとは扱わない。Windows ホストと Docker 間の実通信、FA780 での試合、短縮3回連続と通常尺1回の正式受入実績はこの記録で確認していない。
- 独立最終レビューとその報告・予約は未実施であり、この文書は通常レビューの引継ぎに限る。
- 次の担当は固定 HEAD と PR の現行差分を確認したうえで、独立レビューを行う。新しい技術差分が生じた場合は対象 HEAD とCI証跡を更新してから判断する。

## 今回の記録作成時の確認

- GitHub PR #220 は Draft / open、head は固定 SHA、base は上記のブランチと SHA。
- 固定 HEAD に対応する自動 CI run 47594885552 は `success`。
- このレポートの対象 Markdown に対する textlint と、レポート差分の `git diff --check` を実行する。
