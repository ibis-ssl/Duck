# 自動レフェリー向けトラッカー設計

本書で raw vision は SSL-Vision の検出情報を指す。カメラの画像や動画そのものではない。

## 目的

`Tracker.Core` に自動レフェリー向けの高品質な追跡エンジンを分離実装する。本番寄りの実行体は `Tracker.RuntimeHost`、デバッグ・診断用の Web UI は `Tracker.DebugHost` として分ける。

初期目標は次の 4 点に置く。

- `SSL-Vision` の未加工の検出情報とフィールド形状から決定的に追跡結果を生成できる
- 公式形式の `TrackerWrapperPacket / TrackedFrame` をマルチキャスト配信できる
- 公式の通信形式より豊富な内部情報を保持し、将来の自動レフェリー判定に再利用できる
- 将来の自動レフェリー判定はフィールド全体の状態のスナップショットとキックや接触などの通知から記述しやすい構造にする

試合録画と通常再生における入出力の契約は、[試合録画と通常再生の設計](../DebugHost/match-recording-design.md)で定める。

## 対象範囲

- `Tracker.Core` にトラッカーの内部状態表現、追跡エンジンの契約、公式の通信形式への変換処理を実装する
- `Tracker.RuntimeHost` から raw vision を `Tracker.Core` に渡し、最新の追跡スナップショットと official tracker packet を生成できるようにする
- `Tracker.DebugHost` は Web UI、診断、キャプチャー・再生、比較表示に専念し、トラッカーの周期処理を描画やログの保存の周期から切り離す
- UI は raw vision viewer に加えて追跡結果の表示画面を持ち、ボタンで切り替えられるようにする
- 初期版では primary ball（主対象のボール）を先頭にしつつ、複数のボールを同時に維持して出力できるようにする
- 初期版では決定性と競技規則上重要な品質を優先し、過剰な機械学習や非決定的要素は入れない

## 対象外

- ロボットからの応答パケットやロボットの稼働情報をトラッカー入力に使うこと
- TIGERs と完全な挙動一致を取ること
- 自動レフェリーの判定処理を今回の対象範囲で実装すること
- 永続化や再生データベースを初期版で持つこと

## 実装方針

![全体での追跡エンジンの位置](Figures/tracker-core-overview.dio.svg)

青い箱は `Tracker.Core` が行う処理、灰色の箱は入出力である。全体図ではイベントごとの分岐を省き、[イベントの検出と配信](Details/tracker-architecture-events.md#イベントの処理順)で扱う。図中の `RuntimeHost` の入口は [`RuntimeHostOperationLoop`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.RuntimeHost/RuntimeHostOperationLoop.cs#L42-L45)、`DebugHost` の入口は [`VisionReceiverService`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L128-L131) である。両者はそれぞれの `TrackerCoordinator.ProcessPacket` に入力する。

`TrackerCoordinator` は `TrackerEngine.Update` の結果を受け、`DispatchResult` で通知順に処理する（[該当箇所](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11-L57)）。

### 詳細設計の目次

| 読みたいこと | 詳細 |
| --- | --- |
| 処理が返す状態・通知と、結果を公開するクラス境界です。 | [内部状態と公開契約](Details/tracker-architecture-contracts.md) |
| 全体図の「検出情報を受け取る」と「結果を配信する」に対応します。 | [入力・出力と通信経路](Details/tracker-architecture-io.md) |
| 全体図の入力から追跡に渡す設定と、実行中の切り替え条件を示します。 | [設定とその切り替え](Details/tracker-architecture-settings.md) |
| 標準起動時のロボット追跡と、撮影から出力までの違いを調べます。 | [ロボット追跡の方式と比較](Details/tracker-robot-comparison.md) |
| 全体図の追跡エンジンが観測を統合し、位置や速度を推定する処理です。 | [ロボット・ボールの追跡とカメラ統合](Details/tracker-architecture-estimation.md) |
| 全体図の「イベント順に結果を反映」と、手前でイベントを検出する処理です。 | [イベントの検出と配信](Details/tracker-architecture-events.md) |
| 配信後の表示と、全体を検証するときの条件をまとめます。 | [表示・受け入れ条件・テスト](Details/tracker-architecture-verification.md) |
| 更新、確定、時系列境界の詳しい処理を示します。 | [追跡処理の詳細](Details/tracker-core-engine-detail-design.md) |

### イベントの処理順

全体図の「イベント順に結果を反映」は[イベントの処理順](Details/tracker-architecture-events.md#イベントの処理順)を参照する。

### 実行形態

- 実行体は本番寄りの `Tracker.RuntimeHost` とデバッグ用の `Tracker.DebugHost` に分ける
- 追跡アルゴリズム本体は `Tracker.Core` に置く
- `Tracker.RuntimeHost` はトラッカーの実時間処理、UDP 送信、将来の自動レフェリーモードを同一プロセスで実行する処理を担当する
- `Tracker.DebugHost` は Web UI、診断、キャプチャー・再生、比較、デバッグ設定を担当する
- `Tracker.DebugHost` の Web UI の描画と診断ログの保存は `Tracker.RuntimeHost` のトラッカーの周期処理を直接駆動しない

### 品質優先順位

1. 決定的であること
2. 競技規則上重要な情報を落とさないこと
3. official tracker proto と互換であること
4. 未加工入力・追跡結果の観察性が高いこと

### 参考実装の扱い

`Tracker/Design/Core/Ref/AutoReferee` は構成参考として使う。

- 採用する
  - raw vision とフィールド全体の追跡結果の責務分離
  - 公式形式の追跡出力と、内部で持つフィールド全体の状態表現の分離
  - キックされたボール、接触、ボールの場外退出など、自動レフェリーに必要な情報を内部で保持する考え方
- 採用しない
  - Java 実装構造そのもの
  - TIGERs 固有の構成分割や命名への追従
  - 完全一致を前提とした複雑な最適化

### 調査結果の参照先

TIGERs および公式の通信形式の調査結果は次を参照する。

- [TIGERs と公式通信形式の調査結果](../../../reports/TRACKER-000-tigers-investigation-20260501115618.md)

この設計書では要点のみを書く。クラス名ごとの根拠や読み取り結果は調査メモ側に寄せる。

本書と詳細設計の6文書を契約の正本として扱う。初期開発時の作業分割と設計管理は[作業分割記録](../../../reports/tracker-architecture-development-history.md)、設計承認の履歴は[トラッカー履歴](tracker-history-000-038.md)を参照する。

## 構成

### `Tracker.Core`

- `ITrackerEngine`
  - raw vision からトラッカーの状態を進める中核契約
- `TrackerEngine`
  - 初期版の決定的トラッカー実装
- `TrackerPacketGenerator`
  - `TrackerFrame` から `TrackerWrapperPacket` を生成する
- `TrackerFrame` と各状態型
  - 内部状態表現

### `Tracker.DebugHost`

- raw vision の受信処理
  - 既存 `VisionReceiverService` を入力源として再利用する
- `TrackerCoordinator` を継続して動かす処理
  - raw vision パケットを `Tracker.Core` に流し、最新の追跡フレームを更新する
- 追跡スナップショットの保存先
  - UI 用に、フィールド全体の最新の追跡状態を保持する
- 追跡パケットの送信処理
  - 公式形式の追跡パケットをマルチキャストで配信する
- 表示画面
  - `Raw / Tracked` ボタン切替を提供する

### 層ごとの責務境界

- `VisionReceiverService`
  - UDP の受信と通信データのデコード
  - 問題再現用に、必要な調査時だけ、受信した UDP パケットを圧縮したキャプチャーとして保存する
- `VisionPacketStore`
  - 未加工入力のスナップショット保持
- `TrackerCoordinator`
  - 未加工入力から追跡結果への橋渡し
- `Tracker.Core`
  - 追跡アルゴリズム本体
- `TrackerPacketGenerator`
  - 公式の通信形式への変換
- `Tracker.CaptureReplay`
  - 保存済みキャプチャーを再生し、集計指標と条件式で回帰検証 / 調査を行う CLI
- `TrackedSnapshotStore`
  - 追跡結果の UI 読み取り用状態
- 表示画面
  - 可視化のみ

## データの流れ

[入力・出力のデータの流れ](Details/tracker-architecture-io.md#データの流れ)を参照する。

### 公式形式への変換

[公式形式への変換と単位の例](Details/tracker-architecture-io.md#公式形式への変換)を参照する。

## 設定プロファイルの切り替え

[設定プロファイルの切り替えの詳細](Details/tracker-architecture-settings.md#設定プロファイルの切り替え)を参照する。

実行中の画面調整と設定値復元の詳細は[追跡設定調整 詳細設計](../DebugHost/live-tracker-settings-detail-design.md)を参照する。同じ設定内の同値要求では追跡状態を初期化しない。

## 練習用の観測領域（課題27）

関連課題: [課題27](https://github.com/ibis-ssl/Duck/issues/27)

観測領域は、全体図の `Tracker.Core` にある `TrackerEngine.CommitGroup` 内で、追跡用観測だけを候補選定前に領域で絞る。記録・通常再生・再計算の詳細は[練習用の観測領域の詳細設計](Details/tracker-architecture-observation-region.md)を参照する。

## アルゴリズム設計

[追跡アルゴリズム設計](Details/tracker-architecture-estimation.md#アルゴリズム設計)を参照する。

## 前提

- ソースコードを根拠に確認する方針で進める
- 初期入力は raw vision のみ
- 配信はライブラリ + UDP
- 表示画面は `ssl-vision-client` のように未加工入力・追跡結果をボタンで切り替える
