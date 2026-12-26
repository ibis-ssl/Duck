# トラッカー設計文書

## まず読む

[全体設計と目次](tracker-architecture-plan.md) から読み始めてください。役割、全体の処理経路、詳細設計への案内をまとめています。

## 詳細設計

| 読みたいこと | 文書 |
| --- | --- |
| 状態、通知、公開クラスの契約 | [内部状態と公開契約](Details/tracker-architecture-contracts.md) |
| 入力、出力、通信経路 | [入出力と通信経路](Details/tracker-architecture-io.md) |
| 設定の読み込み、適用、切り替え | [設定とその切り替え](Details/tracker-architecture-settings.md) |
| ロボット・ボールの追跡とカメラ統合 | [推定処理](Details/tracker-architecture-estimation.md) |
| 現行の機体・球の追跡と配信 | [ER-Force 方式での周期配信](../RuntimeHost/tracker-publication-modes.md#受信から公開まで) |
| 保存済みの試合結果とビジョンの生入力 | [録画の通常再生と再計算](../DebugHost/match-recording-design.md#通常再生と再計算) |
| イベントの検出と配信順 | [イベントの検出と配信](Details/tracker-architecture-events.md) |
| 表示、受け入れ条件、テスト | [検証](Details/tracker-architecture-verification.md) |
| 更新、確定、境界条件の設計 | [追跡処理の詳細](Details/tracker-core-engine-detail-design.md) |

詳細設計で使う編集可能な図は [`Figures/`](Figures/) にあります。図は各文書からも参照できます。

## 別資料

[保守性設計](tracker-test-maintainability-detail-design.md) は別の設計領域です。[履歴](tracker-history-000-038.md)は過去の記録で、現行設計の読み始めには使いません。

[両カメラが黄5を見失った例（旧 Duck 方式）](Figures/tracker-architecture-robot-dropout.dio.svg)の「旧」は [#259](https://github.com/ibis-ssl/Duck/pull/259) の修正前で、カメラ0の古い予測も使います。「新」は修正後で、直前に採用したカメラ1だけで予測します。図は、[#266](https://github.com/ibis-ssl/Duck/pull/266) で削除した旧 Duck 方式の修正前後を示します。
