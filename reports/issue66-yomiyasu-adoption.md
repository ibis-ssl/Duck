# Duck の技術文書に yomiyasu を使うか

**提案：変更する段落の見直しに限って使う。CIの合否判定や一括書き換えには使わない。** 今回は2つの長い文を分けると、どの部品が何をするか、どの送信が任意かを先に読めるようになった。ただし採用案の機械採点は原文と同点で、読解時間は測っていない。

## どこを直し、何を残したか

[前回の8段落と比較案](https://github.com/ibis-ssl/Duck/blob/c9c44913d443410ae4768b26faafd48fa367b2e2/reports/diagnostics/issue66-yomiyasu/comparison.json)のうち、[基準版](https://github.com/ibis-ssl/Duck/commit/2cad0838f80011d12e50121f830fcb361732557f)に同じ原文が残る5段落を[編集前に固定](https://github.com/ibis-ssl/Duck/commit/ab9e3123b01fba33253f1c2141a68ba851bea79c)した。設計書1段落と手引き4段落。削除・移動された以前の設計説明3段落は戻していない。

| 対象（基準版の行） | 結果 | 残した意味 |
| --- | --- | --- |
| [設計書・目的、7行](../Tracker/Design/Core/tracker-architecture-plan.md#目的) | 採用。114字の1文を41字と73字に分けた | 追跡を担当する `Tracker.Core` を先に述べ、本番寄りの `Tracker.RuntimeHost` と診断用の `Tracker.DebugHost` を後の文で対比 |
| [DebugHost 手引き・冒頭、3行](../Tracker/Tracker.DebugHost/README.md#trackerdebughost) | 採用。140字の1文を70字と71字に分けた | SSL-Vision の UDP **受信**と、`TrackerWrapperPacket` の任意の UDP **配信**を分離。「必要に応じて」は配信だけに掛かる |
| 同手引き・73行／122行 | 原文のまま | 内部カウンタは実送信の証拠ではない。「通常は HTTPS」を常に必須とはしない |
| 同手引き・157行 | 別案を不採用 | 記録するバイト列、同じ順序での再投入、デコード失敗も対象という条件を維持。別案は文末「ます」が3回以上続いた |

字数は文ごとに、空白と識別子を含み、Markdown のバッククォートと句点を除いて数えた。上記とは別に手引き130行の HTTP メソッド名を `POST` と組み、何の要求かを明記した。コマンドや応答条件は変えていない。

## 検査で分かることと限界

| 検査 | 基準版 → 提案版 | 分かったこと |
| --- | --- | --- |
| yomiyasu（各文書の固定段落） | 設計書 100 → 100、手引き 100 → 100。不採用案の手引きは95 | 文末の反復には気づけたが、受信と配信を分けて説明する良さは点数に現れない |
| yomiyasu（文書全体、参考値） | 設計書 90 → 90、手引き 64 → 64 | 文書全体の点数を上げるために対象外を直すことはしない |
| yomiyasu の前後比較（立場は「説明」） | 選定箇所で抽出語の追加・消失と条件等のマーカー差はいずれも0。文数は設計書 1 → 2、手引き 9 → 10 | 手引きは末尾が定義から動作説明に変わったので、人が「配信は任意」の掛かり先を読み直す。語の一致だけでは意味保持を保証できない |
| 既存の3検査（指定2文書の全文） | textlint 0 → 0、CSpell 1 → 0、許可一覧 2 → 0 | 後二者の基準版の指摘はすべて130行の同じ `POST`。一般文の除外、辞書・検査設定の変更はない |

前後の2文書を HTML に変換し、リンク先と並びが同じことも照合した。実装・通信や端末の表示速度を検証したものではない。人に読んでもらいたいのは、表の最初の2行の役割・条件が読み取りやすいかである。

## 試す方法とやめ方

実行に使ったのは [#66で指定したコミット `0df47749`](https://github.com/nanaism/yomiyasu/tree/0df47749139dfd64ad3d55e7d53d3839e5874848/skills/yomiyasu)。公式リモートの `v1.1.0` タグが現在指す[コミット `c2ffae67`](https://github.com/nanaism/yomiyasu/commit/c2ffae670994fec96daef92e0bc219f5c1923113)とは履歴の識別子が異なる。ただし両者のリポジトリ全体のツリーは `c3571af31e9dcc31130f31223caa4cf177811cca` で一致し、スクリプト・説明・許諾の内容は同一だった。再現時はタグの移動に依存せず、以下のフルSHAを指定する。

`skills/yomiyasu/LICENSE` は MIT、`UNICODE-LICENSE.txt` は Unicode License V3。配る場合は両方を残す。使ったのは同梱の検査2本と共通処理 `markdown_visibility.py` で、実行には Python 3 の標準ライブラリだけを使う。Duck への依存追加はない。

`before.md` と `after.md` には上表の対象段落を文書ごとに抜き出し、空行でつなぐ。前者は基準版、後者はこのPRの版を使う。両ファイルのある場所で次を実行する。通常のクローンはタグと枝からたどれる履歴だけを取得するため、指定SHAを含まないことがある。空のリポジトリを作り、指定SHAだけを公式URLから直接取得する。

```sh
work=$(mktemp -d)
pin=0df47749139dfd64ad3d55e7d53d3839e5874848
git init --bare --quiet "$work/source.git"
git --git-dir="$work/source.git" fetch --no-tags --depth=1 https://github.com/nanaism/yomiyasu.git "$pin"
git --git-dir="$work/source.git" worktree add --detach "$work/tool" "$pin"
test "$(git -C "$work/tool" rev-parse HEAD)" = "$pin"
scripts="$work/tool/skills/yomiyasu/scripts"
python3 -B "$scripts/yomiyasu_lint.py" after.md --json
python3 -B "$scripts/yomiyasu_diff.py" before.md after.md --stance=説明 --json
git --git-dir="$work/source.git" worktree remove "$work/tool"
```

既存の検査は Duck ルートで `npm run lint:md:text`、`npm run lint:md:spell`、`npm run lint:md:whitelist` にそれぞれ `-- --files Tracker/Design/Core/tracker-architecture-plan.md Tracker/Tracker.DebugHost/README.md` を付けて再現できる。

空の一時ディレクトリから実行し、指定SHAを取得できること、手引きの採点と前後比較の出力が既存の検証結果とバイト単位で一致すること、作業ツリーを除去できることを確かめた。不要になったら、この試行で作った一時ディレクトリ（`$work`）だけを削除する。共通設定には登録しないので、Duck のビルドから外す手順はない。更新は明示的に別のコミットを選んだときだけとし、他リポジトリには展開しない。
