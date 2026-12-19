# 手動試験で開く Game Controller の案内と文書検査

[試験手順](https://github.com/ibis-ssl/Duck/blob/e93c96c4ed859961ac391ad51f6da28460f85f79/Testing/README.md#L11-L27)の11行目と27行目を変更した。共通の構成には審判情報を送信する Game Controller を挙げ、引数なしで手動起動した人には、Aspire Dashboard で探す資源名 `game-controller` を示した。コマンドと試合の判定条件は変えていない。

## 名前の根拠

- [既存の許可語](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/tools/lint/markdown-whitelist.yaml#L17-L18)は「Game Controller」を審判情報の送信機能として登録している。試験手順の53行目も同じ名前を使う。11行目はコード引用ではなく本文でこの名称を使った。
- [AppHost の登録](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L256-L283)では、Compose の資源名が `game-controller`、公開する接続先の名前が `game-controller-control` である。[Compose 登録処理](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L246-L280)は資源名をそのまま Aspire に渡す。27行目のコード表記は実際に探す資源名だけに使った。

## 5文書の全文検査

[変更前の main](https://github.com/ibis-ssl/Duck/tree/6416caeae7160c7f7f7997a7b899876108bc21ee)と修正後を同じ設定で比べた。許可語は延べ指摘数。ほかの件数と終了値は両版で同じ。終了値は左から Yomiyasu、許可語、textlint、CSpell の順。

| 対象 | Yomiyasu 警告／参考 | 許可語（前 → 後） | textlint | CSpell 表示件数 | 終了値 |
| --- | ---: | ---: | ---: | ---: | --- |
| ルート README | 0／0 | 1 → 1 | 0 | 1 | 0・1・0・1 |
| 試験 README | 0／0 | 8 → 4 | 0 | 4 | 0・1・0・1 |
| Aspire 試験環境設計書 | 0／0 | 0 → 0 | 0 | 0 | 0・0・0・0 |
| 工程台帳 | 2／0 | 1,292 → 1,292 | 0 | 100（表示上限） | 1・1・0・1 |
| 作業台帳 | 2／4 | 36 → 36 | 0 | 18 | 1・1・0・1 |

許可語の合計は1,337件から1,333件になった。11・27行で各2件あった「ゲーム」「コントローラー」の指摘が消えた。試験 README では29行の `apphost.yaml` と YAML 2件、51行の YAML 1件が残る。形式名やファイル名を書き換えず、辞書も変更していない。5文書に残る指摘の整理は[親課題 #144](https://github.com/ibis-ssl/Duck/issues/144)で続ける。

## 再現方法と未確認の範囲

- [Yomiyasu 固定版](https://github.com/nanaism/yomiyasu/tree/0df47749139dfd64ad3d55e7d53d3839e5874848)の `yomiyasu_lint.py --strict --json <文書>`、リポジトリの `lint:md:whitelist`、`lint:md:text`、`lint:md:spell` が呼ぶスクリプトを各版・各文書の全文に実行した。許可語には `run-python-script.js` と `check-markdown-whitelist-sudachi.py --files <文書>`、ほかの2種には `run-markdown-targets.js text|spell --files <文書>` を使った。SudachiPy 0.6.11、辞書 20260428、PyYAML 6.0.3、textlint 15.7.0、CSpell 9.8.0。
- Markdown の構造を比較し、リンク14本、画像1点、コマンドを含むコードブロック3個、見出し9個、表2個が変わっていないことを確認した。既存のインラインコード48個もすべて維持した。
- 試験 README の確認用 PDF を全3ページ画像化し、追加した名称と接続先の案内、図表に欠けや重なりがないことを確認した。実際の Dashboard と GitHub の画面表示、実機での試合は確認していない。
