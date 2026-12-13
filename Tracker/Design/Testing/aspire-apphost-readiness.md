# 準備判定と停止・回収

**起動済みでも、通信できるとは限りません。** たとえば比較試験で Simulator が起動しても、Duck が同じ試行のビジョンを受けて復号件数が増えるまでは準備中です。

## 全体のどこか

[試験環境](aspire-simulation-test-environment.md)のうち、サービスの起動後と試験終了後を扱います。
AppHost が管理するサービスやプロセスを **資源** と呼びます。DCP はコンテナを起動・停止し、状態を通知する Aspire の機能です。

![試験環境の全体の進行](aspire-apphost-flow-overview.dio.svg)

## 通知監視と所有再検証

AppHost は DCP の通知を受け、実行 ID と役割のラベルを使って **今回使うコンテナか** を確かめます。作り直したコンテナに古い診断結果を使わないためです。

![資源通知から所有再検証まで](aspire-apphost-readiness.dio.svg)

[通知が重なった場合の処理と担当関数](aspire-apphost-readiness-details.md#資源登録と通知監視)

## 独立した準備確認

Aspire の準備確認機能は通知監視とは別に、対象の資源について一回に一つの確認を行います。両者が共有するのは現在の所有情報です。

![AppHost の 準備確認機能が独立に呼ぶ準備確認と共有状態](aspire-apphost-health-check.dio.svg)

たとえば Docker 内で Duck が動く場合、Simulator の判定には Duck の `/health/vision` を使います。期限切れや対象の変更時に別の確認方法で代用しません。準備完了は試合の完走を意味しません。

[診断の登録条件と判定結果](aspire-apphost-readiness-details.md#準備判定の条件) · [入力が進まない場合](aspire-apphost-diagnostics.md)

## 停止と回収

コンテナの停止・削除は DCP が担当します。AppHost は CM4 の実行が停止したことを確認してから、対象プロセスの保持情報を解放します。

停止通知と AppHost の終了処理は別々に動きます。停止通知だけで回収済みとは判断せず、他の試行の資源と Windows に保存した記録は残します。

[停止中に取消や例外が発生した場合](aspire-apphost-readiness-details.md#回収時の処理)
