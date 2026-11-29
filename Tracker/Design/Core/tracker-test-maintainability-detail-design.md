# `Tracker.Tests` 保守性改善 詳細設計

## 目的

追跡処理や記録の契約を責務別のテストで検証する。各テストが何を確認しているかを、日本語の XML documentation comment で明示し、既存の検証条件を保ちながら保守できる構成とする。

この詳細設計は `Tracker.Tests` のテスト保守性改善に限定する。追跡処理、サーバー、CLI、UI の製品のソースコードの分割方針は別の詳細設計で扱う。

## 現行のテスト構成と受入条件

以下の図は追跡エンジンと `TrackerCoordinator` の契約テスト、および独立したホストの記録・読み取りテストの範囲を示す。テストは補助処理から入力と対象のインスタンスを生成し、結果を直接検証する。全体受入試験のように起動済みの AppHost へ接続する経路ではない。

![追跡エンジンと送信・通知の契約テスト](tracker-tests-responsibility-overview.dio.svg)

- `TrackerContractFixture` と `TrackerContractTestData` で追跡エンジンの入力を準備する。
- `Tracker.Core` の `TrackerCoordinator` はスナップショットを更新し、送信と通知を行う。記録用の設定があっても診断ファイルや付属ファイルを直接生成しない。
- ホストの記録処理は `Tracker.Core` と分離する。記録の生成・停止をホスト側のテストで確認し、記録の読み取りは別のテストで確認する。

### 入力の到着順と確定順の検証例

![入力時刻順の契約テスト](tracker-tests-buffering-detail.dio.svg)


| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 追跡エンジンを生成 | [`TrackerContractFixture.CreateEngine`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerContractFixture.cs#L22) | 試験対象の追跡エンジンを生成する。 |
| 並べ替え幅 100 ms / 統合幅 20 ms | [`TrackerContractFixture.CreateSettings`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerContractFixture.cs#L63) | 並べ替え幅と統合幅を指定する。 |
| 観測時刻 2.0 秒の検出パケットを作成 追跡エンジンに渡す | [`TrackerContractTestData.CreateDetectionPacket`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerContractTestData.cs#L40)、[`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | `captureTimeSeconds=2.0` の検出パケットを作り、追跡エンジンへ渡す。戻り値は検証しない。 |
| 観測時刻 1.0 秒の検出パケットを作成 追跡エンジンに渡す | [`TrackerContractTestData.CreateDetectionPacket`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerContractTestData.cs#L40)、[`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | `captureTimeSeconds=1.0` の検出パケットを作り、追跡エンジンへ渡し、`secondResult` を保持する。 |
| 観測時刻 3.0 秒の検出パケットを作成 追跡エンジンに渡す | [`TrackerContractTestData.CreateDetectionPacket`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerContractTestData.cs#L40)、[`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40) | `captureTimeSeconds=3.0` の検出パケットを作り、追跡エンジンへ渡し、`flushResult` を保持する。 |
| 確定結果の観測時刻 1.0 秒を検証 | [`Assert.Single`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L49)、[`Assert.Equal`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L50) | 3.0 秒の入力後、`secondResult.CommittedFrames` が 1 件で、`DataTimestampNs=1000000000` であることを検証する。 |
| 確定結果の観測時刻 2.0 秒を検証 | [`Assert.Equal`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs#L51-L53) | `flushResult.CommittedFrames` の観測時刻が `DataTimestampNs=2000000000` の 1 件であることを検証する。 |

`Assert.Single` と `Assert.Equal` は外部の `xUnit` の関数であり、このリポジトリに定義がないため試験内の呼び出し箇所へリンクする。

観測時刻は `CreateDetectionPacket` の `captureTimeSeconds` から `TCapture` に設定する。並べ替え幅は 100 ms、統合幅は 20 ms とする。入力順は 2.0、1.0、3.0 秒で、全入力後に確定結果の観測時刻が 1.0、2.0 秒の順になることを検証する。

| 到着順 | 観測時刻（秒） | `frameNumber` | `cameraId` | ボール X | `CommittedFrames` の期待値 |
| --- | --- | --- | --- | --- | --- |
| 1 | 2.0 | 20 | 2 | 200 | 戻り値は検証しない。 |
| 2 | 1.0 | 10 | 1 | 100 | 1 件、`DataTimestampNs=1000000000`。 |
| 3 | 3.0 | 30 | 1 | 300 | 1 件、`DataTimestampNs=2000000000`。 |

この例は [`TrackerEngineBufferingContractTests.cs`](../../Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs) の既存テストに対応する。

### 事象・受入条件・テストの対応

| 事象 | 受入条件 | 既存テスト |
| --- | --- | --- |
| 到着順と観測時刻順の違い、統合幅の超過 | 観測時刻順に確定し、統合幅 10 ms に対して 25 ms 離れた入力は別の追跡結果とする。 | [`TrackerEngineBufferingContractTests.cs`](../../Tracker.Tests/Contracts/TrackerEngineBufferingContractTests.cs) |
| 形状変更と設定切り替え | 古い形状や設定の入力を持ち越さない。 | [`TrackerEngineGeometryProfileContractTests.cs`](../../Tracker.Tests/Contracts/TrackerEngineGeometryProfileContractTests.cs) |
| 確定結果と派生イベント | スナップショットの更新と送信、通知順を確認する。 | [`TrackerCoordinatorFrameFlowTests.cs`](../../Tracker.Tests/TrackerCoordinatorFrameFlowTests.cs) |
| 状態の初期化 | 通知前に状態を消去する。 | [`TrackerCoordinatorResetAndProfileTests.cs`](../../Tracker.Tests/TrackerCoordinatorResetAndProfileTests.cs) |
| ロボット・ボールの追跡、接触、場外 | 観測の統合、接触・キックの分類、場外に出た位置の契約を確認する。 | [`TrackerEngineRobotTrackingContractTests.cs`](../../Tracker.Tests/Contracts/TrackerEngineRobotTrackingContractTests.cs)、[`TrackerEngineBallTrackingContractTests.cs`](../../Tracker.Tests/Contracts/TrackerEngineBallTrackingContractTests.cs)、[`TrackerEngineKickContactContractTests.cs`](../../Tracker.Tests/Contracts/TrackerEngineKickContactContractTests.cs)、[`TrackerEngineBallLeftFieldContractTests.cs`](../../Tracker.Tests/Contracts/TrackerEngineBallLeftFieldContractTests.cs) |
| `Tracker.Core` の記録境界 | 設定や記録用の準備があってもファイル・記録先を生成せず、送信 1 件、送信成功数 1 を維持する。 | [`TrackerCoordinatorDiagnosticsCaptureTests.cs`](../../Tracker.Tests/TrackerCoordinatorDiagnosticsCaptureTests.cs) の `ProcessPacket_WithCaptureSession_DoesNotWriteDiagnosticsOrRenderSidecarsFromCoreCoordinator`、`ProcessPacket_WithConfiguredDiagnosticsFile_DoesNotWriteDiagnosticsFileFromCoreCoordinator` |
| ホストの記録 | 記録を有効にすると付属ファイルを生成し、画面操作がなくても記録する。 | [`VisionPacketCaptureTests.cs`](../../Tracker.Tests/VisionPacketCaptureTests.cs) の `Capture_WhenEnabled_WritesDiagnosticsSampleSidecarMetadataAndRecords`、`DiagnosticsSampleCaptureLoop_WhenCaptureEnabled_WritesSamplesWithoutHomeUi` |
| 記録の読み取り | 対応する追跡結果を返し、破損や欠落を拒否する。 | [`TrackerRenderSnapshotLogReaderTests.cs`](../../Tracker.Tests/TrackerRenderSnapshotLogReaderTests.cs) の `ReadFrame_ReturnsSnapshotMatchingDiagnosticsFrame`、`ReadFrame_ReturnsErrorForCorruptRenderSnapshot`、`ReadFrame_ReturnsErrorForRenderSnapshotMissingFrame` |

## 現行の補助処理と保守方針

- 追跡エンジンの契約テストは責務別のクラスを使う。`TrackerEngineContractTestBase` が共通の `TrackerContractFixture` を保持し、`TrackerContractTestData` が未加工の SSL-Vision パケットを生成する。
- `TrackerEngineCloseRobotDuplicateContractTests` は同一検出内の近接重複判定を個別に検証する。
- `TrackerCoordinatorTestFactory` は `TrackerCoordinator` と記録用の補助処理を生成する。`TrackerCoordinatorRecordingTrackerPacketPublisher` と `TrackerCoordinatorRecordingTrackerObserver` は送信と通知を記録する。
- 診断ログの読み取り、映像の記録、表示状態の変換は、それぞれ `TrackerRenderSnapshotLogReaderTests`、`VisionPacketCaptureTests`、`TrackedVisionViewStateTests` で検証する。
- テストの追加では責務別の既存クラスを使う。共有する入力の生成処理は共通の補助処理を利用し、同じ処理を各クラスに作らない。名前空間は `Tracker.Tests` を維持し、テストの整理のためだけに製品へ専用 API を追加しない。
- ファイル内だけで使う補助処理は非公開のままとし、複数クラスで共有する場合に共通化する。記録・再生の検証条件を補助処理に隠さない。表示状態の変換を責務別に整理する場合も、元の公開契約を維持する。

過去の分割前の構成・計画は[当時の分割設計](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Design/Core/tracker-test-maintainability-detail-design.md)、実施経緯は[追跡機能の履歴](tracker-history-000-038.md)の `TRACKER-035` を参照する。

## 日本語コメント追加基準

### 必須コメント

各 `[Fact]` / `[Theory]` の直前に、XML の `summary` 要素で「何を確認しているか」を日本語で 1 から 2 行にまとめる。通常コメント `// 何を確認しているか:` を必須形式とはしない。

```csharp
/// <summary>
/// 何を確認しているか: パケットの到着順と event time の順序が異なる場合でも、追跡フレームが event time の昇順で確定されることを確認する。
/// </summary>
[Fact]
```

XML の `summary` 要素は次を満たす。

- テスト名を日本語へ直訳するだけにしない。
- 「入力条件」「守りたい契約」「壊れると起きる問題」のうち最低 1 つを含める。
- 数値の閾値がテストの本質なら、`ReorderWindow`、`MergeWindow`、`ContactMarginMm` などの設定名を含める。
- 過去の不具合の回帰検証では、現象を短く書く。
  - 例: 別のカメラの正常な観測がある場合、遠方の外れ値で同一ロボット ID の追跡位置が瞬間移動しないことを確認する。

### 任意コメント

テストメソッド内では、次の場合に該当する処理の直前へ短い日本語の通常コメントを置いてよい。

- 複数のパケットを順に投入し、どのパケットが追跡結果の確定のきっかけになるか分かりにくい。
- 設定プロファイルの切り替えや形状変更に伴う追跡状態の初期化のように、イベント順序と内部状態の消去の両方を同時に確認している。
- 繰り返し処理で、観測の揺れ、可視性の減衰、secondary ball を複数回継続して観測した状態などの状態を作っている。

### 避けるコメント

- 検証条件と同じ内容だけを繰り返すコメント。
- 製品のソースコードの内部実装手順を固定しすぎるコメント。
- `Arrange`、`Act`、`Assert` だけの見出しコメント。
- `[Fact]` / `[Theory]` の説明を通常コメントだけで済ませること。
- 英語だけのコメント。識別子や通信規約の名前は英語のままでよい。

## 意味を変えないための注意点

- `TrackerContractFixture.CreateSettings` の既定値を変更しない。
- `TrackerContractTestData.CreateDetectionPacket` / `CreateGeometryPacket` の呼び出し順と引数を変更しない。
- `CommittedFrames` と `EmittedEvents` の期待順序を読みやすさ目的で並べ替えない。
- `Assert.Single` を `First` や `SingleOrDefault` に置き換えない。
- `Assert.InRange` の範囲、`precision`、閾値を変更しない。
- `DateTimeOffset.UtcNow` を使う処理時刻のテストは、保守目的の整理だけでは検証条件を変更しない。
- 一時ディレクトリや一時ファイルを使うテストでは、既存の後片付けを保持する。
- 共通の補助処理を使う場合も、各テストが追跡エンジン、状態の保存用オブジェクト、送信処理、通知先のインスタンスを個別に作る独立性を維持する。
- 補助処理に、変更可能な静的状態を持たせない。
- XML の `summary` 要素を追加する際に、テストの準備、実行、検証の順序を変えない。

## 検証観点

- 保守目的の整理だけでは、既存のテスト数、入力条件、設定値、時刻、期待値や通知順序を変えない。
- 追跡エンジンと `TrackerCoordinator` の契約テスト、および `Tracker.Tests` の全テストで既存の契約を検証する。
- 追加・変更した `[Fact]` / `[Theory]` 直前の XML の `summary` 要素が日本語コメント基準を満たすことを確認する。
- テストだけの整理では、製品のソースコードに変更が混ざっていないことを差分で確認する。
