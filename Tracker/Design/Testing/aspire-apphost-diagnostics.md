# 試験が止まった場所を調べる

同じ試行の記録を `run-id` でそろえます。試合が始まらなかったときは、まず **どちらの構成で起動したか** を確認してください。

| 起動方法 | 最初に見る記録 |
| --- | --- |
| Windows で Duck を実行（`--play-match`） | `artifacts/duck-simulation/<run-id>/windows-match-result.json` の試合開始・時計・終了の各結果 |
| Docker で試合（`--play-docker-match`） | [試行別の `match-result.json` と最後の `MATCH_TRANSITION`](aspire-apphost-match.md#試合結果を読む) |
| 試合前に停止し、結果がない | 起動ツールのエラーと AppHost の登録ログ。[Docker の接続先](aspire-apphost-diagnostics-details.md#docker-への接続を確認する)で止まっていないか |

## 全体のどこか

[試験環境](aspire-simulation-test-environment.md)の起動から回収まで、下の図で最後に進んだ段階を探します。

![資源登録、通信、準備判定、終了の順](aspire-apphost-flow-overview.dio.svg)

| 症状 | 次に見る場所 |
| --- | --- |
| サービスが見つからない | AppHost の登録ログと DCP（Aspire の起動管理機能）の通知。登録前の停止と、登録後の起動失敗を区別します |
| 同じ名前のコンテナが複数ある | [所有情報](aspire-apphost-readiness.md#通知監視と所有再検証)で実行 ID、役割、完全なコンテナ ID、世代を照合します |
| 起動済みなのに入力がない | Duck の `/health/vision` で受信数と復号数が増えるか確認します。[サービス別の準備判定](aspire-apphost-readiness.md#独立した準備確認) |
| 試合が始まらない | [審判の指令](#審判の指令を調べる)と API の状態を照合します。[Windows 試合の待ち時間と制限](../../../Testing/duck-development-udp-design.md#実機記録と受入状況) |
| 終了後に記録が欠ける | 起動ツール・AppHost・子プロセスの終了値とログ回収の完了を別々に確認します。`--persistent` では明示的に停止します |

## 審判の指令を調べる

**機能**：RefereeDriver が受けた審判 UDP と Game Controller の制御 API が返した状態を比べます。

**設定**：AppHost に `--Testing:GameControllerVisionOnly=true` を渡します。Simulator、Duck、Game Controller、RefereeDriver が起動します。Dashboard の `game-controller` から画面を開きます。

**制限**：既定では観測だけです。UDP を受けたことは、制御操作の成功を意味しません。審判 UDP は Windows に公開しません。

[再作成した Game Controller に接続する条件](aspire-apphost-diagnostics-details.md#所有再構成の診断)

## 追跡結果を比較する

**機能**：[DebugHost](tracker-comparison-debug-design.md) で Duck、TIGERs、ER-Force の出力を比べます。表示がないときは、ビジョン入力 → 各トラッカーの出力 → `/health/comparison` の順に確認します。

**設定**：AppHost に `--Testing:Mode=comparison` を渡し、Dashboard の `debug-host` を開きます。

**制限**：この画面自体は追跡計算も UDP 送信もしません。試合が進むかどうかは別の試験で確かめます。

[入力の保存先と再生専用の設定](aspire-apphost-diagnostics-details.md#設定例と記録の保存先)
