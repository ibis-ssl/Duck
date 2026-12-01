# Tracker DebugHost / CLI / UI 保守性改善 設計

## 目的

この文書は `TRACKER-034` で実施した旧 `Tracker.Server`、`Tracker.CaptureReplay`、診断画面の巨大ファイル分割と日本語コメント追加の保守性改善を記録する。現行のプロジェクト、名前空間、起動経路では、旧 `Tracker.Server` の Web UI と診断機能を担当する実行体を `Tracker.DebugHost` と呼ぶ。

CaptureOn 比較ログの機能仕様は `debug-host-cli-ui-detail-design.md` に分離し、この文書では扱わない。

## 対象範囲

- `Tracker/Tracker.CaptureReplay/Program.cs`
- 旧配置（履歴）：`Tracker/Tracker.DebugHost/Tracking/TrackerCoordinator.cs`。現行は [追跡調整処理](../../Tracker.Core/Runtime/TrackerCoordinator.cs) と [結果配信](../../Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs)、[設定切り替え](../../Tracker.Core/Runtime/TrackerCoordinator.ProfileSwitch.cs)。
- `Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor`
- `Tracker.DebugHost/Tracking` の診断、render snapshot、設定プロファイルの切り替えに関わる処理
- `Tracker.DebugHost/Vision` のキャプチャー、受信、状態の保存に関わる既存の責務境界の確認

対象外:

- `Tracker.Core` の追跡エンジンの実装の分割
- テストファイルの分割
- UI の新機能追加
- 診断ログとキャプチャーファイルの保存形式の変更
- official tracker packet の送信内容変更
- CaptureOn 比較ログの機能設計

## 設計履歴

`TRACKER-034` の主作業は、`Program.cs`、`TrackerCoordinator.cs`、`Diagnostics.razor` の責務分離と主要なクラス、プロパティ、メソッドへの日本語コメント追加だった。

詳細な実装証跡とレビューは次を正とする。

- [責務分離の実装記録](../../../reports/tracker-034-server-worker-20260511074000.md)
- [コメント追加の実装記録](../../../reports/tracker-034-comment-followup-worker-20260511082000.md)
- [初回レビュー記録](../../../reports/tracker-034-review-20260511081000.md)
- [再レビュー記録](../../../reports/tracker-034-review-r2-20260511083000.md)

旧作業一覧上の位置づけは、[追跡機能の設計履歴](../Core/tracker-history-000-038.md) の `TRACKER-034` と「保守」の段階に記録している。

## 実装方針

[Duck 全体から DebugHost への案内](debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ)を参照する。

### 受信の全体構成

全体図の [**① 受信：比較構成の接続**](debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、①-1 受信の全体構成です。視覚・外部追跡の受信と、有効な場合の自前追跡状態の保持を示します。

入口：Simulator の視覚送信と三追跡器の追跡送信 → DebugHost が別々に受信 → 最新の視覚状態・外部追跡状態と、有効な場合の自前追跡状態。

![①-1 受信の全体構成](debughost-overview.dio.svg)

視覚・外部追跡は別の UDP 経路で受ける。自前追跡が有効な場合のみ確定結果を `TrackedSnapshotStore` に保持する。比較構成では自前追跡を無効とし、RuntimeHost の Duck の結果は `ExternalTrackerSnapshotStore` に保持する。処理名と関数の対応は[①-1 受信の全体構成](debug-host-cli-ui-detail-design.md#受信の全体構成)を参照する。これら三つの保存先からの取得は[ライブ表示と比較](#ライブ表示と比較)に示す。

### ライブ表示と比較

全体図の [**② DebugHost：表示と準備判定**](debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、②-1 ライブ表示と比較の詳細です。①の保存状態を画面更新のたびに読み、描画と比較可能な場合の数値差へ渡します。

入口：`Home` の画面更新周期 → 保存状態を取得して選択表示元を比較 → 描画と比較可能な場合の数値差。

![②-1 ライブ表示と比較](../Testing/debughost-comparison-overview.dio.svg)

処理名と関数の対応は[②-1 ライブ表示と比較](debug-host-cli-ui-detail-design.md#ライブ表示と比較)を参照する。

三つの保存先から同じ画面更新でそれぞれ取得する。[画面更新の詳細](raw-vision-viewer-plan.md#画面更新の詳細)を参照する。二つの表示元は描画できるが、数値差は追跡結果同士で両方に追跡情報がある場合だけ算出する。HTTP の準備判定は別の情報取得時点を持つ。

### 比較の準備判定

全体図の [**② DebugHost：表示と準備判定**](debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、②-2 比較の準備判定の詳細です。①の外部追跡状態を HTTP 要求ごとに判定します。

入口：HTTP の比較準備要求 → 役割・鮮度・受信診断を評価 → HTTP 応答。

画面更新とは独立して要求時点の準備状態を判定する。[②-2 比較の準備判定](../Testing/tracker-comparison-debug-design.md#比較の準備判定)と[②-3 コンテナの受信診断](../Testing/tracker-comparison-debug-design.md#コンテナの受信診断)を参照する。

### CaptureOn の記録

全体図の [**③ CaptureOn 3系統・起動単位 MCAP**](debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) の詳細です。視覚の生パケット、追跡更新、独立した診断標本の記録を示します。

入口：視覚受信・追跡更新・独立した診断採取 → それぞれ有効時だけ保存 → 本体・記録情報・追跡記録・診断標本。

記録の3経路の図と関数対応は[③-1 視覚パケットの記録](debug-host-cli-ui-detail-design.md#視覚パケットの記録)、[③-2 追跡器更新の記録](debug-host-cli-ui-detail-design.md#追跡器更新の記録)、[③-3 独立した診断標本の記録](debug-host-cli-ui-detail-design.md#独立した診断標本の記録)を参照する。

### 起動単位の MCAP 記録

全体図の [**③ CaptureOn 3系統・起動単位 MCAP**](debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ) のうち、③-4 起動単位の MCAP 記録の詳細です。各ホストの診断ログを CaptureOn とは独立して記録します。

入口：各ホストの `ILogger` → 起動単位で診断情報を記録 → 正常停止かつ記録確定成功で完成 MCAP、障害時は完成名で公開しない。

![③-4 起動単位の MCAP 記録](debughost-mcap-overview.dio.svg)

起動単位の MCAP の記録だけを示す。CaptureOn の開始・停止とは独立する。処理名と関数の対応は[③-4 起動単位の MCAP 記録](debug-host-cli-ui-detail-design.md#起動単位の-mcap-記録)を参照する。

### 責務境界

[全体図](debug-host-cli-ui-detail-design.md#duck-全体から-debughost-へ)の①〜④を通して、各ホストがどこまで担当するかを示します。

旧 TrackerCoordinator の責務分離は履歴として保持する。現行の型は `Tracker.Core/Runtime/TrackerCoordinator.cs` にあり、両ホストの共通処理である。現行の実時間追跡は RuntimeHost が担当し、DebugHost は [起動処理](../../Tracker.DebugHost/Program.cs) で受信、診断、表示の依存を登録する。設定入力・反映の仕様は #172、録画・再生契約は #151 / #177 の範囲とし、ここでは責務分離による外部契約の維持を扱う。

| 境界 | 入力 | 結果 |
| --- | --- | --- |
| 起動処理 | 再生専用が有効 | 視覚受信の登録を省き、追跡受信・送信・記録開始を無効化 |
| ライブ表示 | 100 ms の表示更新 | 最新状態を表示 |
| 診断画面 | 記録一覧と選択 | 記録形式に応じてログまたは比較を表示 |

## 分割方針

- 1 ファイル 1 主責務を基本とする。起動処理、処理全体の制御、画面構造の記述から、副作用のない補助処理、入出力、表示状態の管理、表示内容の整形、コマンドラインオプションの解析を分離する。
- `public` / `internal` の既存型名は可能な限り維持し、外部参照がある型の名前変更は避ける。
- `.` 区切りのファイル名はフレームワークや開発ツールの慣習に限って許容する。手書き C# の責務を示すために `TypeName.Responsibility.cs` を使わない。
- partial class を責務別に分ける場合は、type-owned folder（型名のフォルダ）を作り、その中のファイル名が責務を表す配置にする。
- 挙動維持のため、分割前後で同じ入力から外部に観測できる同じ出力を返すことを最優先にする。

## コメント追加基準

コメントは「何をしているか」ではなく「この型や型のメンバーがどの契約を守るか」を説明する。自明な値の設定処理や局所変数には追加しない。

C# のクラス、プロパティ、メソッドの契約説明は、原則として XML documentation comment の形式で日本語を記述する。通常コメント `//` はメソッド内の複雑な処理、不変条件、順序制約の直前だけに置く。

追加対象:

- `public` のクラス、`record`、`interface`、列挙型
- `internal` のクラス、`record`、列挙型のうち、ファイル外から参照されるもの
- `public` / `internal` のプロパティのうち、設定値、出力する指標、UI の状態、外部のデータ形式と対応するもの
- `public` / `internal` のメソッド
- `private` のメソッドのうち、設定プロファイルの切り替え順序、診断ログやキャプチャーの形式、UI の選択状態など保守時に破壊しやすい契約を持つもの

追加しない対象:

- 単純な複製を行う非公開の補助処理すべてへの逐語的コメント
- `ToString`、小さな整形用の補助処理など、名前と型で十分に意図が読めるもの
- 通信形式の定義から自動生成した型や、外部ライブラリの型
- 局所変数や局所的な LINQ の説明

## 検証観点

CaptureReplay:

- `--help` が使い方を表示して exit code 0 になる。
- `--capture` なし、未知のコマンドラインオプション、不正な数値、不正な指標の指定が、従来と同じエラーメッセージと exit code 2 になる。
- `--expect` 成功時は exit code 0、失敗時は exit code 1 になる。
- `--detail-filter` と `--max-details` による詳細行数と省略件数が変わらない。
- `--settings` で `appsettings.json` 形式の設定と capture metadata の両方を読める。

旧作業の追跡調整処理（履歴）：

- 1 入力に複数の `CommittedFrames` がある場合、すべての追跡結果をイベント順に処理する。
- 確定済みの追跡結果が 0 件の通常入力では、送信、保存状態の更新、通知先への通知をしない。
- 観測データを伴わない設定プロファイルの切り替え要求も、未加工のパケットなしで処理される。
- `ProfileSwitched` と `GeometryReset` に伴う保存状態の消去と、通知先への通知順序が変わらない。
- 送信設定は `ProfileSwitched` 後にだけ反映される。
- 診断ログの各行は確定済みの追跡フレームの source detections を使い、未加工の検出件数と追跡フレームとの対応がずれない。
- render snapshot の補助ファイルは、診断ログと同じ追跡フレームの番号で参照できる。

診断画面:

- 診断ログがない場合、ログがないことを示す既存の通知を表示する。
- ログの選択と再読み込みで、選択する記録を先頭へ戻す。
- 時系列表示のクリック、timeline scrubber の操作、マウスホイールによる移動で、同じ記録を選択する。
- render snapshot があるときは、未加工の入力と追跡結果のフィールド表示が並ぶ。
- render snapshot がないときは、既存のエラー表示になる。
- capture metadata があると、設定プロファイルの内容を示すダイアログを開ける。
- `VisionFieldCanvas` のフィールド形状、ボール、黄色・青色のロボットの見え方が分割前と一致する。

## リスク

- `TrackerCoordinator` は順序制御が密なため、責務分離でメソッドの呼び出し順を読み違えると、設定プロファイルの切り替えと送信設定の切り替え時点がずれる。
- CaptureReplay の標準出力は調査・自動検証で使われるため、表示文言の整理でも互換性リスクがある。
- 診断画面は画面構造の記述と状態更新が結びついているため、partial class に分割する際に `selectedEntry`、`profileMetadata`、`selectedRenderSnapshot` の同期順序を崩しやすい。
- コメント追加時に設計意図を広げすぎると、実装契約と異なる将来仕様を書いてしまう。

## 受け入れ条件

- MH-01：起動、受信、状態保持と表示の責務を混同しない。
- MH-02：再生専用では UDP 受信と記録開始を禁止する。
- MH-03：診断画面の記録選択と比較結果の対応を維持する。

## テスト内容

| 条件 | テスト | 期待結果 |
| --- | --- | --- |
| MH-01 | `RuntimeHostDebugHostReadSideSnapshotBoundaryTests` | 実時間処理と表示の境界を維持 |
| MH-02 | `VisionPacketCaptureRuntimeControlTests` | 記録開始を拒否 |
| MH-03 | `TrackerDiagnosticsComparisonViewStateTests` | 選択時点に対応する比較 |
| MH-03 | `RuntimeHostDiagnosticsSampleBoundaryContractTests` | 採取時点と追跡結果の確定を分離 |
| MH-01 | `HostDiagnosticsCompositionTests` | 実復号と診断情報の HTTP 応答を接続 |
| MH-02 | 試験計画：再生専用の実行体を起動 | UDP 受信・送信と記録開始が無効 |
