# Windows 開発試合の起動経路と診断 writer の照合

基点は `af7e78b39197bf30495327f46b28668e2cc11fda`。公開記録とコードの読み取りによる確認。

| 記録・コード | 照合結果 |
| --- | --- |
| [Windows 開発 base 構成と旧試作](https://github.com/ibis-ssl/Duck/pull/136) | 引数なしの起動で Windows RuntimeHost が Vision 643件を復号し、Game Controller と Crane の受信を確認した記録。現行版の試合完走を示す試行とは区別する。 |
| [11月26日の記録](https://github.com/ibis-ssl/Duck/pull/160#issuecomment-7193099676)・[固定基点の取りまとめ](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/reports/issue-128-windows-match-evidence.md) | 旧 DCP の `match` では Windows で AppHost を直接起動し、Duck は Docker。45秒ハーフで2試合完走した結果はこの配置に属する。 |
| [Windows 診断統合候補の報告](https://github.com/ibis-ssl/Duck/pull/204)・[当時の起動手順](https://github.com/ibis-ssl/Duck/blob/e6ea2f684d46cb26ed9060879420c1a3fc803605/Testing/README.md#L120-L133) | Windows 標準ランチャーの開発試合経路を参照。報告の無得点完走と診断 MCAP の66件の読戻しは同じ試行。得点後再開と配置比較には別試行が含まれる。 |
| [固定基点のランチャー](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/scripts/start-duck-simulation.cs#L83-L102)・[引数解析](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/scripts/start-duck-simulation.cs#L1533-L1566) | `--play-match` は Windows native RuntimeHost を要求する。モードは base のままで、結果ディレクトリが試合進行を有効にする。 |
| [固定基点の AppHost](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Testing/Duck.Testing.AppHost/Program.cs#L1060-L1086) | 開発用 UDP 転送の登録後、WindowsDevelopmentMatch に Game Controller と Duck の endpoint を渡す。Windows 側の Duck は `duck-host-runtime` 実行リソースで、listener は非コンテナ設定の loopback。 |
| [固定基点の RuntimeHost](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Tracker/Tracker.RuntimeHost/Program.cs) | `McapDiagnosticsLoggerProvider` の生成と `McapDiagnosticsHostRunner` の実行は RuntimeHost 内。対象構成の writer は Windows 上のそのプロセス。 |

今回の確認はコード、公開報告、SVG と埋め込み XML の構文まで。製品の起動・実機試験、Draw.io の編集往復は未実施。

## 統合候補の確認

静的 SVG は Inkscape で PNG 化。埋め込み mxGraphModel は XML を取り出し、座標・矢印・ラベルから Pillow で別に PNG 化した。公式 Draw.io CLI は環境に見つからず、公式再描画と編集往復は未確認。候補ブランチのリモート先端は固定基点と一致。

| 受入項目 | 実装後の検証（今回未実施） |
| --- | --- |
| 周回・元時刻 | 同値の連続2周、再読込、continue、失敗、POST_GAME の件数と入力を照合し、既存 API と指令の順序を比較。 |
| listener | POST の読取と writer を別々に停止させても GET は応答。切断は試合結果と指令列を変えず、writer 故障だけ既存障害経路へ伝わる。 |
| 上限と末尾 | 件数とバイトの両方を個別に飽和させ、始動失敗後の復帰時に同一 MCAP の末尾と中間欠番を照合。末尾消失は診断失敗。 |
| 受理・再送 | 部分書き込み後の応答消失、同一 ID の一致・競合、writer 故障と世代交代で、重複と二本目を成功扱いしない。 |
| 期限と確定 | 正常・始動失敗・Ctrl+C の各経路で未送信と結果不明を区別し、進入済み書き込みと Complete の順序を検証。既存本文ログと型付きトピックを同一ファイルから別々に確認し、試合結果とは独立して診断を判定。 |

## 再指摘に対する追加の受入確認（実装後）

| 対象 | 入力と確認 |
| --- | --- |
| 開始判定 | HALT→STOP、古い PREPARE、NORMAL_START の前提不一致、API再読込で READY_AUTO、既開始の分岐を固定入力で通し、各周回の比較元・現値・時刻・分岐と既存指令順を照合する。 |
| 初回時計 | 同じ counter で最初の適格値、等しい時計、古い packet timestamp、進んだ timestamp と減った時計を与え、最後の周だけで Evidence が成立することを照合する。 |
| 二つの末尾 | 通常枠を飽和させて有効 N、現値取得前の失敗 N+1、始動失敗後の送信復帰を再現する。確定 MCAP で両 ID と元時刻または試行時刻を照合する。片方の欠落と同一 ID の重複を別々に注入し、診断失敗と試合結果が独立していることを確認する。 |

## 当時の Ctrl+C 案と図の確認

- 固定基点の [ランチャーの共有コンソール処理](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/scripts/start-duck-simulation.cs#L1368-L1430)、[AppHost の結果保存と StopApplication](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L209-L265)、[RuntimeHost runner の確定順](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Tracker/Tracker.Diagnostics.Mcap/McapDiagnosticsHostRunner.cs#L32-L58) を照合した。
- 旧案では、初回の Ctrl+C で試合判断だけを取り消して診断送信を待ち、二回目で強制終了する想定だった。この方式は実装・検証していない。
- 現行は共有コンソールの Ctrl+C を使う。ランチャーは AppHost の終了と出力を待つが、AppHost や RuntimeHost の早期停止を防がない。診断送信と補助録画の確定は保証されない。[現行の停止順](../Testing/issue-208-match-loop-diagnostics-design.md#ctrlc-の受け渡し)を参照。
- 静的 SVG は Inkscape、埋め込みモデルは XML の座標から Pillow で別々に再描画した。公式 Draw.io CLI での再描画は未確認。
