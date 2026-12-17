# Duck #350 工程台帳と作業台帳の検査結果

[親課題 #144](https://github.com/ibis-ssl/Duck/issues/144) の5文書で、読みやすさの指摘は45件から11件（警告41件から7件、参考4件は変化なし）、許可語検査の指摘は1,515件から1,342件に減った。**残る指摘は未解決**。別の [README 修正 #349](https://github.com/ibis-ssl/Duck/pull/349) は含まない。

## 台帳のどこを直したか

- [工程台帳の課題 #52](../Tracker/Design/phases-status.md#issue-52-status-update-2026-11-07) は、2026年11月7日の二つの英文を日本語にした。各記録を通常レビュー、CI、実通信の試験を見送った理由と当時の保留事項に分けた。2回目だけで解消した指摘 I52-IFR-001 と、再度の独立レビューを待つ点を区別した。
- [作業台帳](../Tracker/Design/tasks-status.md) は「完了条件」「実装証跡」「レビュー証跡」「検証証跡」の行末のコロンを計34か所で外した。変更行はこの34行だけで、Markdown の構文木で位置情報と当該記号を除いて比べると、312個のリスト項目の階層と内容は一致した。

当時の [実装版の CI](https://github.com/ibis-ssl/Duck/actions/runs/42380286902) と [修正版の CI](https://github.com/ibis-ssl/Duck/actions/runs/42381288692) で、対象コミットと各ジョブの結果を照合した。どちらも標準テストは成功し、Linux の疎通試験と全体の受入試験は未実施だった。課題や PR の状態は当時の記録で、現在の状態ではない。

## 5文書の検査

[変更前](https://github.com/ibis-ssl/Duck/tree/647e3e7407688707822ac74c115d04580213e6d5) と [台帳の変更後](https://github.com/ibis-ssl/Duck/tree/1747d2409c1549d53593f403ac1ca8a355786bc1) で、同じ検査器と辞書を使用した。読みやすさは Yomiyasu 厳格モードの全指摘数（警告 `warn` と参考 `info` の合計）、語彙は許可語検査の延べ指摘数を示す。

| 文書 | 読みやすさ：前 → 後 | 語彙：前 → 後 |
| --- | ---: | ---: |
| README.md | 2 → 2 | 4 → 4 |
| Testing/README.md | 1 → 1 | 10 → 10 |
| Tracker/Design/Testing/aspire-simulation-test-environment.md | 0 → 0 | 0 → 0 |
| Tracker/Design/phases-status.md | 2 → 2 | 1,465 → 1,292 |
| Tracker/Design/tasks-status.md | 40 → 6 | 36 → 36 |

工程台帳の対象本文では、変更前の388行に87件、392行に88件の指摘があった。変更後は試験名 ASPIRE-MATCH-003 の MATCH に対する読みの指摘が各1件残った。識別子は原文のまま残した。作業台帳のコロン以外の6件は同じ行に残る。警告はリストの割合と語句の2件。参考は343、411、515、519行にある否定との対比4件で、これだけでは検査は失敗しない。辞書への追加や検査対象の除外はしていない。

2台帳の textlint は前後とも終了値0。CSpell は前後とも工程台帳100件、作業台帳18件で終了値1だった。これは出力された件数で、上限を超えた指摘の有無は判定していない。行と列を除いた指摘語と出現数に差はなかった。

## 再検査

`$yomiyasu` は [固定版](https://github.com/ssaattww/CodexSkill/blob/5b102a5cbfa54ae6abe8eaf92fe226ab6a4e60d6/scripts/cloud-yomiyasu.sh) を展開した場所。リポジトリのルートで、[指定の依存関係](../tools/lint/requirements.txt) を導入した環境を使う。各文書で、Yomiyasu は警告かエラーが残ると終了値1、許可語検査は未登録語が残ると終了値1になる。該当しない場合は終了値0だった。許可語検査の件数は、表示が200件で止まるエラー出力ではなく、`--list-unknown` の4列目を合計した。

```powershell
$docs = @(
  'README.md',
  'Testing/README.md',
  'Tracker/Design/Testing/aspire-simulation-test-environment.md',
  'Tracker/Design/phases-status.md',
  'Tracker/Design/tasks-status.md'
)
foreach ($doc in $docs) {
  python -I -S -B "$yomiyasu/scripts/yomiyasu_lint.py" $doc --json --strict
  python -B tools/lint/scripts/check-markdown-whitelist-sudachi.py --files $doc --list-unknown
}
node tools/lint/scripts/run-markdown-targets.js text --files Tracker/Design/phases-status.md Tracker/Design/tasks-status.md
node tools/lint/scripts/run-markdown-targets.js spell --files Tracker/Design/phases-status.md Tracker/Design/tasks-status.md
```

アプリの起動や実通信の試験は実施していない。
