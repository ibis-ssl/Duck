# Duck #354：起動方法から試験結果を探す

[試験手順の「結果を確認する」](../Testing/README.md#結果を確認する)を、冒頭の3経路と同じ順にした。Windows の自動試合では、**録画が完成しても、試合が完走したとは限らない**。時間切れでも録画を保存するため、同じ試行の二つの結果ファイルを別々に読む。最後の「設計と診断」は、調べたいことから参照先を引く表にした。

## 保存先と判定の照合

| 何を確かめるか | 実装・設計との照合結果 |
| --- | --- |
| Windows の手動試験 | [起動処理](../scripts/start-duck-simulation.cs#L64)の試行フォルダに [AppHost のログ](../scripts/start-duck-simulation.cs#L289) がある。 |
| Windows の試合 | [時計進行と終了の判定](../Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L428-L434)に加え、[終了後の通信](../Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L241-L252)を確認してから、[試合結果](../Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L282-L292)に `passed` を記録する。 |
| 同じ試合の録画 | [録画結果](../Testing/Duck.Testing.AppHost/WindowsMatchMcapArchive.cs#L230-L255)の `archives` は試行フォルダからの相対パス。`complete` の場合の[保存先](../Testing/Duck.Testing.AppHost/WindowsMatchMcapArchive.cs#L314-L315)と、[時間切れの扱い](../Testing/duck-development-udp-design.md#windows-標準試走の録画と再生)を照合した。 |
| Docker 内の試合 | [ホストの一時フォルダ](../Testing/Duck.Testing.AppHost/Program.cs#L1146)にある試行別のフォルダと、[試合制御の出力先](../Testing/Duck.Testing.AppHost/Program.cs#L1206-L1211)を照合した。 |

表示画面は [Duck の追跡結果を表示する役割](../Tracker/Design/Testing/aspire-apphost-resources.md#L33)を明記した。Duck の試合録画と [Crane の別録画](../Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L581-L583)を区別し、[既定値](../Testing/Duck.Testing.AppHost/apphost.yaml#L35)と有効にする設定名を維持した。

## 文書検査

[変更前の main](https://github.com/ibis-ssl/Duck/tree/61aee95c9f977ebf35385bc9e6dd04f643db8405) と、この PR の `Testing/README.md` を比較した。読みやすさの警告は箇条書きの割合（変更前は非空行29行中10行）に対する1件から0件に減った。許可語検査は「ビューワー」「バッグ」が各1件減った。残る8件は11・27行の「ゲーム」「コントローラー」が各2件、29行の `apphost.yaml` が1件、29・51行の YAML が3件。名称や設定先は変えずに残した。

| [#144](https://github.com/ibis-ssl/Duck/issues/144) の5文書を全文で検査した組み合わせ | 読みやすさの警告 | 参考 | 許可語の指摘（延べ） |
| --- | ---: | ---: | ---: |
| main | 41 | 4 | 1,515 |
| main ＋ この PR | 40 | 4 | 1,513 |
| main ＋ #349 ＋ #351 | 5 | 4 | 1,339 |
| main ＋ #349 ＋ #351 ＋ この PR | 4 | 4 | 1,337 |

併用時は [#349 のルート README](https://github.com/ibis-ssl/Duck/blob/ee5422fd9db114585d1991d680cb61378ebd89d0/README.md) と [#351 の工程・作業台帳](https://github.com/ibis-ssl/Duck/tree/40e31ee821582c7c19700c1e519a7b7f96a29e8f/Tracker/Design) のファイルだけを検査用に差し替えた。実際のマージではない。試験環境の設計書は全組み合わせで両検査の指摘なし。残る警告4件は両台帳のリスト比率と表現に各1件ずつ。過去の記録は変更していない。

| 3件併用時のファイル | 警告（参考） | 許可語の指摘 | 終了値：読みやすさ／許可語 |
| --- | ---: | ---: | --- |
| `README.md` | 0（0） | 1 | 0／1 |
| `Testing/README.md` | 0（0） | 8 | 0／1 |
| `Tracker/Design/Testing/aspire-simulation-test-environment.md` | 0（0） | 0 | 0／0 |
| `Tracker/Design/phases-status.md` | 2（0） | 1,292 | 1／1 |
| `Tracker/Design/tasks-status.md` | 2（4） | 36 | 1／1 |

### 再検査の方法と限界

[CodexSkill の固定版](https://github.com/ssaattww/CodexSkill/blob/5b102a5cbfa54ae6abe8eaf92fe226ab6a4e60d6/scripts/cloud-yomiyasu.sh)で取得した Yomiyasu と、[指定の依存関係](../tools/lint/requirements.txt)を使った。`$yomiyasu` は展開先。前の2コマンドは各ファイルごとに実行し、未登録語は `--list-unknown` の4列目を合計した。

```bash
doc=Testing/README.md
python -I -S -B "$yomiyasu/scripts/yomiyasu_lint.py" "$doc" --json --strict
python -B tools/lint/scripts/check-markdown-whitelist-sudachi.py --files "$doc" --list-unknown
node tools/lint/scripts/run-markdown-targets.js text --files "$doc"
node tools/lint/scripts/run-markdown-targets.js spell --files "$doc"
```

試験手順の終了値は順に 1→0、1→1、0→0、1→1。CSpell は変更前後とも YAML 関連の4件を報告した。辞書、検査条件、実装は変更していない。

試験手順のコードブロック3個と画像を含むリンク先15件は変更前後で一致した。リポジトリ内の参照先10ファイルと見出し3件を確認した。#241 の実測を #218 の実機結果としない注記も維持した。

起動経路・録画設定・結果・診断と、#349・#351 の変更箇所の抜粋を Pandoc、LibreOffice、Poppler で PDF から画像にして確認した。試合と録画の見出しを見分けられ、診断表の文字の重なりはなかった。GitHub や iOS での表示確認、アプリの起動・試走は行っていない。
