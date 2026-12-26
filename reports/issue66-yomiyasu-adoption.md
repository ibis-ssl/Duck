# Duck の技術文書に yomiyasu を使うか

**提案：設計書や README の段落を手で推敲するときに使う。** 今回は、長い一文に並んでいた役割を分けた。採点は変わらなかった。採用判断には原文との読み比べが要る。

## 現行仕様での試行

[基準版 `efe53114`](https://github.com/ibis-ssl/Duck/commit/efe53114286e066d556f798f992cddeac69e0ef0)から、設計書の「目的」冒頭（7行目）と手引きの冒頭（3行目）を編集前に固定した。各文書1段落、計2段落を比較した。

| 対象 | 変更前 → 変更後の文の字数 | 読み分ける内容 |
| --- | --- | --- |
| [追跡設計の目的](../Tracker/Design/Core/tracker-architecture-plan.md#目的) | 114 → 41・73 | 追跡エンジンを置く `Tracker.Core` を先に示し、本番寄りの実行体 `Tracker.RuntimeHost` と診断用 Web UI `Tracker.DebugHost` を次の文で対比する。 |
| [DebugHost 手引きの冒頭](../Tracker/Tracker.DebugHost/README.md#trackerdebughost) | 118・24 → 89・30・24 | 公式 UDP パケットの受信、ブラウザーで閲覧する内容、追跡計算を担当する RuntimeHost を一文ずつ読む。受信元の「SSL-Vision と RuntimeHost など」も残した。 |

字数は空白と識別子を含み、Markdown のバッククォートと句点を除く。読了時間、読者の理解度、実行性能は未計測。

### 再測定結果

| 検査と範囲 | 設計書：変更前 → 変更後 | 手引き：変更前 → 変更後 |
| --- | --- | --- |
| yomiyasu：固定段落の点数 | 100 → 100 | 100 → 100 |
| yomiyasu：全文の参考点 | 90 → 90 | 70 → 70 |
| 前後比較（立場「説明」）：文数 | 1 → 2 | 2 → 3 |
| 前後比較：抽出語の追加・消失、マーカー差 | 各0 | 各0 |

下表は **2文書の全文** に対する既存検査。終了コードを括弧に記す。CSpell と許可一覧の指摘はすべて手引きの編集対象外の行にあり、指摘の行と語は前後で一致した。

| 検査 | 基準版 → 推敲後：指摘件数（終了コード） |
| --- | --- |
| textlint | 0（0）→ 0（0） |
| CSpell | 13（1）→ 13（1） |
| 許可一覧 | 38（1）→ 38（1） |

変更した2段落への指摘は0件。Issue #66 の「全文で3検査が成功」という条件は、2検査の既存指摘が残っているため未達。読みやすさの評価と、既存指摘を解消する判断を分ける。今回の試行で辞書や検査対象の設定を変更した箇所はない。

### 前回の試行で測った値

[旧評価記録](https://github.com/ibis-ssl/Duck/blob/fad9a3a8178ebca48fc8c4c055222fb0948bc8a5/reports/issue66-yomiyasu-adoption.md)は、[旧基準版](https://github.com/ibis-ssl/Duck/commit/2cad0838f80011d12e50121f830fcb361732557f)の設計書1段落と手引き4段落の測定記録である。設計書の原文は現在と同じで、今回も同じ文分割を採用した。

旧手引きの140字 → 70・71字は、当時の DebugHost が必要に応じて UDP 配信する説明を分けた値。現在は受信・閲覧を担うので、旧文を戻す代わりに現行の冒頭で試した。旧手引きの全文点数64 → 64、および旧 `POST` 表記整理による CSpell 1 → 0・許可一覧 2 → 0 も前回だけの結果である。現行の旧プロファイル切替 API は HTTP 409 と移行案内を返す。その説明は今回の変更対象に含めていない。

## 試す方法とやめ方

実行に使ったのは [#66で指定したコミット `0df47749`](https://github.com/nanaism/yomiyasu/tree/0df47749139dfd64ad3d55e7d53d3839e5874848/skills/yomiyasu)。前回確認時に公式リモートの `v1.1.0` タグが指していた[コミット `c2ffae67`](https://github.com/nanaism/yomiyasu/commit/c2ffae670994fec96daef92e0bc219f5c1923113)とは履歴の識別子が異なる。ただし両者のリポジトリ全体のツリーは `c3571af31e9dcc31130f31223caa4cf177811cca` で一致し、スクリプト・説明・許諾の内容は同一だった。再現時はタグの移動に依存せず、以下のフルSHAを指定する。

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

前回は上記の手順で取得から作業ツリー除去まで確認した。今回は同じSHAを取得し、現行の2段落と文書全文の採点を実行した。不要になったら、この試行で作った一時ディレクトリ（`$work`）だけを削除する。共通設定には登録しないので、Duck のビルドから外す手順はない。更新は明示的に別のコミットを選んだときだけとし、他リポジトリには展開しない。
