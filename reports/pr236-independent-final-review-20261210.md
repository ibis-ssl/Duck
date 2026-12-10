# Duck PR #236 独立最終レビュー

## 判定と対象

独立担当（GPT-6.2 Sol High、実装担当・通常レビュアーとは別）が合格と判定。必須指摘は0件。技術判定の対象は、以下の実装版だけです。

| 項目 | 値 |
| --- | --- |
| 対象 | [Duck PR #236](https://github.com/ibis-ssl/Duck/pull/236) |
| ブランチ | `task/128-windows-vision-loopback` |
| 比較先 | [Duck PR #231](https://github.com/ibis-ssl/Duck/pull/231) の作業ブランチ `task/230-windows-match-crane-legacy`、`ee5e9106bad177f307da90020da3fb05b542be34` |
| reviewed_implementation_head | `04baa0333f489e157d025c0e4ab5a3743fe378c8` |
| 実装ツリー | `f9783e431c1def251fe6cf7b447bcde0293c2164` |

## 調査範囲と指摘の解消

- Windows 標準試合で開発 UDP 転送を使う場合、AppHost は既存の `127.0.0.1:39109/UDP` で受信し、RuntimeHost の `127.0.0.1:39113/UDP` へユニキャスト転送する。Linux 内のビジョン、Tracker、標準試合以外、転送を使わない構成は変えない。旧 Windows マルチキャスト宛先を外部から購読しても、この経路の再送は届かない。
- 通常レビューの必須指摘（回帰試験の配線）は、AppHost が実際に使う登録処理で転送先と RuntimeHost の待受を照合する試験を入れ、解消した。新規処理と試験の XML 要約を確認した。
- [既存設計書](../Testing/duck-development-udp-design.md)と構成図・順序図を照合した。通常レビューの図中の関数名が表と一致しない指摘は、Windows のビジョン転送枠に `WindowsDevelopmentUdpTransfer.ExecuteTransferAsync` を記載して解消。編集元、埋め込みモデル、SVG、確認画像を揃えた。

## 検証範囲

- Cloud の焦点試験は7件成功。焦点試験版から凍結版への差分は、ビジョン順序図の編集元と SVG のみ。対象文書の textlint は成功。Cloud 全量は1,882成功、44失敗、4スキップで不合格。ソケット権限や Docker CLI などが異なり、公式 CI と同条件ではない。
- 同一実装版の[自動 CI](https://github.com/ibis-ssl/Duck/actions/runs/48497742637)は成功。CI が使ったマージ候補のツリーも一致。Linux packet flow / full-stack はスキップ。
- FA780 では同一公開版を Windows 標準試合の開発 UDP 構成で起動した。Run `b767299981db479dbd6b545488a89ab7` の[証跡](https://github.com/ibis-ssl/Duck/pull/236#issuecomment-7577745582)は、10051なし、正常なビジョン復号10→47、Tracker送信0→19、両失敗0、Docker内の受信、試走専用資源の片付けを示す。独立担当は親の観測記録を照合し、実機ログ原本や再実行は扱っていない。
- 試合完走・PK終了・Duck #128の正式受入は対象外。別プロセスによる39113の占有時、Markdownの語彙検査、OS側で10051が発生した根因は未確認。

## この報告の保存と取り込み範囲

この報告は `reports/pr236-independent-final-review-20261210.md` に事前予約した管理上の記録です。凍結版を第一親とする報告専用コミットを1件作り、このファイル以外は変更しません。報告コミットの SHA は作成後に PR 側へ記録し、報告自体を実装レビュー済みとは扱いません。以後に別のコミットが入れば、現行版の最終判定を取り直します。取り込み先は #231 の作業ブランチであり、#128の完了や既定ブランチへの取り込みではありません。
