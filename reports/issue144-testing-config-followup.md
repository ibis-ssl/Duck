# 開発試験の設定案内を分ける検証（課題 #144）

[手動試験の案内 #373](https://github.com/ibis-ssl/Duck/pull/373) の e93c96c を基準に、[試験 README](https://github.com/ibis-ssl/Duck/blob/cc7723ff0ba6e55a74e32e2bffdb770a58d42b60/Testing/README.md) の設定説明2か所だけを見直した。Game Controller の名称と接続先は #373 の差分であり、この候補で変更していない。

| 読み手の疑問 | 案内 |
| --- | --- |
| どの設定を変えるか | AppHost の入口 `apphost.yaml` と Duck 単体の `appsettings.yaml` を同じ段落で区別する。起動ツールによる上書きは次の段落で説明する。 |
| Windows 標準試走で Crane も録画するには | 環境変数と AppHost の設定項目を区別し、Duck の録画や他の起動経路とは切り分ける。 |

`--play-match` の経路は従来どおり：AppHost の `base` に対戦用の資源を追加し、`match` モードは使わない。[設定ファイルの合成と優先順](../Tracker/Design/Testing/aspire-apphost-yaml.md)を照合した。プログラム・設定値・検査の辞書は変えていない。

## 確認結果

[前回の検査手順](./issue144-game-controller-guide.md#再現方法と未確認の範囲)と同じ固定版で、対象5文書を全文検査した。試験 README の許可語指摘と CSpell はそれぞれ4件から2件となった。ファイル名 `apphost.yaml` と形式名 YAML は必要なので残した。Yomiyasu の警告・参考情報と textlint は各0件。許可語の指摘は5文書合計1,333件から1,331件で、他の4文書の指摘数・内容は変更していない。

HTMLを表示する画面は操作せず、Markdown の見出し9個、リンク14本、画像1点、表の内容、コマンドブロック3個、インラインコードの値が変更前と一致することを照合した。GitHub・iOSの表示と実機での起動は確認していない。#144 全体の完了、辞書登録の可否、本候補への独立レビュー・CI成功は、この検証からは判断しない。
