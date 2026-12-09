# Duck #206・PR #220 独立レビュー報告

2026-12-06 JST ／ 設計判定 **合格（pass）** ／ 未解消の必須指摘0件

## 対象とレビューの継続

- 対象は [Draft PR #220](https://github.com/ibis-ssl/Duck/pull/220) の設計本文と、参照する資源図・受入手順図。レビュー対象の公開 HEAD は `44e847dba5022dd351bb13bbebe22b80a8fc30e7`。親は `ee8f20c2c3d23b573c70bd16e295d243ab6f70b8`。公開 HEAD を GitHub API と `refs/pull/220/head` で照合し、同じコミットのローカルファイルから表示を生成した。
- PR base は `review/issue-128-fixed-input-integration` の `3c5f6ae0a84f375b35fc7a0cebd64abd1f8106b1`、merge base は `4e8e47c4459dafaba7e71916ffc3e8e504c53753`。今回の親からの差分は `Testing/issue-206-windows-host-standard-match-design.md` のみ。PR 全体の差分は設計3ファイル、旧 #219 報告4ファイル、通常レビュー引継ぎ1ファイル。
- 同じ独立担当が、初回 HEAD `fda0498d9898dc8503a3619b6dd1af808b8e2997` で要修正と判定し、`ee8f20c2c3d23b573c70bd16e295d243ab6f70b8` で IR-206-02 を解消、今回の `44e847dba5022dd351bb13bbebe22b80a8fc30e7` で残る IR-206-01 を確認した。設計執筆、修正、通常レビューへの関与はない。通常レビュー報告は引継ぎに用いた。旧 #219 報告の判定は根拠から除外した。
- 要求は [Issue #206](https://github.com/ibis-ssl/Duck/issues/206) と [親 Issue #128](https://github.com/ibis-ssl/Duck/issues/128) の現行受入条件。現行 CodexSkill の `origin/main` は `1cfa88051b1fa9c7e08ce47052ed7002a7ea035c`。同じ独立担当による指摘と CI 差分の確認、および予約済みパスへの報告保存を適用した。

## 指摘の確認

| 指摘・重大度 | 確認した条件 | 根拠と判定 |
| --- | --- | --- |
| IR-206-01・P1 | 短縮と通常尺の値、時間の起点、記録対象 | L31–41 の短縮は各半45秒、選んだ固定入力の休憩実効値を記録し、試合開始後5分を上限とする。通常尺は各半300秒、休憩0秒、試合開始後30分。選択尺、Game Controller 設定、上限の実効値は同じ `RunId` に結び付く。**解消**。 |
| IR-206-01・P1 | Windows 側の消費点 | L45–47、L49 はランチャーから AppHost に伝えた選択尺の上限を同一の解決済み `TimeSpan` として、Windows 側の進行キャンセルと `ContinueMatchUntilPostGameAsync` の終了待ちに適用する。前後半・休憩の Game Controller 設定と、実時間の上限の役割が対応する。**解消**。 |
| IR-206-01・P1 | 直接起動、未指定、優先順位 | L39、L41、L49 は、直接起動時に `MatchController:MaximumDuration` が短縮5分／通常尺30分と矛盾すれば資源登録前に拒否し、未指定なら選択尺から解決する。ランチャー経由では明示値が継承環境値より優先する。**解消**。 |
| IR-206-02・P2 | 試行ごとの準備と引き渡し | 両 SVG は親とバイト一致。受入図の手順1、L106 の表、L112 の詳細で、新規クローン、固定 SHA のビルド、固定参照からの取得・照合、派生イメージ作成を確認した。詳細は取得・構築の結果と識別子を同じ `RunId` にひも付け、表は確認済み入力と識別子を Windows 起動側へ渡す。短縮3回連続の後の通常尺1回、および前回の取得・生成・証拠を流用しない条件も維持している。**解消を維持**。 |

現行の Windows 診断は `WindowsDevelopmentMatch` の固定5分を `CancelAfter` と `ContinueMatchUntilPostGameAsync` に使用する。ランチャーは診断時に Windows 診断の設定を渡し、既存の `MatchController__MaximumDuration` は Docker の `match-controller` 用である。専用入口 `--play-windows-match` と短縮・通常尺に共通の設定接続、直接起動時の拒否は設計目標として確認した。 [時間設定の設計](https://github.com/ibis-ssl/Duck/blob/44e847dba5022dd351bb13bbebe22b80a8fc30e7/Testing/issue-206-windows-host-standard-match-design.md#L31-L51)・[既存の Windows 進行と終了待ち](https://github.com/ibis-ssl/Duck/blob/44e847dba5022dd351bb13bbebe22b80a8fc30e7/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L153-L159)・[ランチャーの診断設定](https://github.com/ibis-ssl/Duck/blob/44e847dba5022dd351bb13bbebe22b80a8fc30e7/scripts/start-duck-simulation.cs#L148-L153)・[Docker 側の設定先](https://github.com/ibis-ssl/Duck/blob/44e847dba5022dd351bb13bbebe22b80a8fc30e7/Testing/Duck.Testing.AppHost/Program.cs#L1157-L1172)

試行時の証拠も引き続き区別されている。Windows の Duck の送信、区間別の UDP 転送、Docker の Crane が採用した電文と新しい状態を照合する。通常尺の両半の満了と `POST_GAME`、終了理由の記録、保存の成否にかかわらず所有資源を停止して残存を確認する条件に変更はない。 [Duck 出力の照合](https://github.com/ibis-ssl/Duck/blob/44e847dba5022dd351bb13bbebe22b80a8fc30e7/Testing/issue-206-windows-host-standard-match-design.md#L70-L74)・[受入手順と終了判定](https://github.com/ibis-ssl/Duck/blob/44e847dba5022dd351bb13bbebe22b80a8fc30e7/Testing/issue-206-windows-host-standard-match-design.md#L98-L130)

## 画像の目視

Cloud の Linux 環境で `git archive` から3ファイルを取得し、Pandoc の GFM、Chromium の A4 PDF、`pdftoppm -r 120 -png` で本文を7枚にした。SVG 2点は Chromium で原寸の静的画像を追加生成した。計9枚を表示して、改ページ、表と図の対応、文字、矢印、凡例、読み順を確認した。切れや読み取りを妨げる重なりは見られなかった。

画像と PDF の保存先は Cloud 作業領域の `/workspace/scratch/issue-206-pr220-44e847d-kSmekC/Testing/`。下表のファイル名はこの保存先を基準とする。図のレンダリング元は固定版の2ファイル。 [資源図の原本](https://github.com/ibis-ssl/Duck/blob/44e847dba5022dd351bb13bbebe22b80a8fc30e7/Testing/issue-206-windows-host-standard-match.dio.svg)・[受入手順図の原本](https://github.com/ibis-ssl/Duck/blob/44e847dba5022dd351bb13bbebe22b80a8fc30e7/Testing/issue-206-windows-host-standard-match-acceptance.dio.svg)

| 画像 | 目視結果 |
| --- | --- |
| 本文1ページ `page-1.png` | 資源図の W1/W2/B1/D1–D4 と対応表が同ページ。 |
| 本文2ページ `page-2.png` | 尺比較表の45秒・300秒、5分・30分、直接起動の拒否を確認。続いて既存挙動と設計上の適用先を読める。 |
| 本文3ページ `page-3.png` | 直接起動時の値の解決と優先順位がページ冒頭に続く。AutoRef の通信表と Duck 照合の前半まで読める。 |
| 本文4ページ `page-4.png` | Duck 採用の照合と固定入力の承認・取得・照合・停止条件を確認。 |
| 本文5ページ `page-5.png` | 受入図と表の1〜3行。準備段の作業から起動側への矢印を追える。 |
| 本文6ページ `page-6.png` | 表の4・5行に見出しが再掲され、詳細手順1〜5、通常尺終了判定へ続く。 |
| 本文7ページ `page-7.png` | 終了判定表の続き。休憩・正規遷移・途中終了と出典を確認。 |
| 原寸の資源図 `issue-206-windows-host-standard-match-native.png` | 1400×780。Windows と CM4 共有名前空間、境界転送と配信分岐が判読できる。 |
| 原寸の受入手順図 `issue-206-windows-host-standard-match-acceptance-native.png` | 1160×960。各工程の番号、担当、操作と観測の矢印、停止・残存確認を区別できる。 |

本文PDF `design.pdf`。両 .dio.svg の埋め込み `mxGraphModel` と表示ラベルの集合は資源図24件、受入図29件で一致した。Draw.io CLI がこの環境にないため、モデルからの再描画と編集往復は未確認。

## 検証結果と残件

- 当該 SHA の本文を入力にした textlint と CSpell、および PR 差分の `git diff --check` は終了値0。直前版比較で2図と C# は差分なし。既存のローカルブランチは切り替えず、別の固定 HEAD 作業ツリーを報告の保存先とした。
- GitHub の `pull_request` を HEAD `44e847dba5022dd351bb13bbebe22b80a8fc30e7` で検索し、自動 `.NET tests` run 47598466306 の完了・成功を確認した。`test` ジョブは成功。Linux パケットフローと Linux フルスタック受入ジョブはスキップ。 [対象 HEAD の CI](https://github.com/ibis-ssl/Duck/actions/runs/47598466306)
- FA780 の正式受入は短縮 **0/3**、通常尺 **0/1**。専用入口の実装、Windows・Docker の稼働、各試行の取得・構築、パケット採用の実測、正規終了と片付けの実績は未確認。固定候補の実行と報告は #206 / #128 の受入で扱う。 [親 Issue の受入状況](https://github.com/ibis-ssl/Duck/issues/128)

## 予約と保存

- 予約所有者 `review-enforcer` ／ 予約日 2026-12-06 JST ／ 予約パス `reports/issue-206-pr220-independent-review-20261206.md`。初回に指定された予約を引き継いだ。予約 ID と作成時刻の追加情報は受領していない。
- `reviewed_implementation_head: 44e847dba5022dd351bb13bbebe22b80a8fc30e7`。このコミットは事務的なレビュー証跡であり、レビューした設計そのものではない。合格判定はこの完全 SHA の設計に適用する。
- 証跡コミットの親は上記 SHA とし、予約済み報告の1ファイルだけを追加する。証跡コミットの SHA と公開確認結果は別途記録する。
