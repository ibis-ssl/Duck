# Tracker DebugHost / CLI / UI CaptureOn 比較ログ 詳細設計

本書で raw vision は SSL-Vision の検出情報を指す。カメラの画像や動画そのものではない。

現行の DebugHost の「録画を開始」「録画を停止して保存」は、[単一 MCAP の録画・復元設計](capture-on-recording-design.md)に従います。以下の session folder、JSONL、補助ファイルは旧形式の読み取り仕様です。起動ごとの診断ログは、手動録画と独立した現行の MCAP です。本書で説明する「選択時点以前の最新候補」の検索は、旧形式の複数ファイルを読む場合に限ります。

## 目的

DebugHost の手動録画では、生の視覚入力、追跡パケット、画面比較用の標本を一つの MCAP に保存します。従来の複数ファイル形式（旧 CaptureOn）は過去の録画を読み戻すために扱います。

この文書は CaptureOn 比較ログの DebugHost / CLI / UI 側の機能設計を定める。旧 `TRACKER-034` の巨大ファイル分割やコメント追加などの保守性改善は機能仕様に含めない。保守性改善の履歴と運用設計は `debug-host-maintainability-design.md` と `../Core/tracker-history-000-038.md` を参照する。

試合録画と通常再生の保存・読み戻しの契約は、[試合録画と通常再生の設計](match-recording-design.md)で定める。

## 対象範囲

旧版の Tracked 画面の追跡設定調整は[別課題の詳細設計](live-tracker-settings-detail-design.md)を参照する。現行Viewerの手動録画は受信・表示設定を記録する。


- 手動録画：復号前の視覚パケット、追跡パケット、標本・描画・対応、適用済み設定を一つの MCAP に保存する。
- 旧 CaptureOn：本体、記録情報、診断標本、追跡状態などに分かれた過去のファイルを読み戻す。
- 起動単位の診断：各ホストのログを別の MCAP に記録する。手動録画の開始・停止や再生とは独立する。
- `/diagnostics` または `Tracker.CaptureReplay` で、後から外部トラッカーのスナップショットを再生・比較表示するための入力契約

対象外:

- `Tracker.Core` の追跡アルゴリズム変更
- 自前トラッカーの公式形式のパケットの出力内容変更
- 既存のキャプチャー、診断ログ、render snapshot のデータ構造の破壊的変更
- 旧保守性改善作業の巨大ファイル分割、履歴の退避、追跡処理の軽量化

## 実装方針

### Duck 全体から DebugHost へ

現行の `Tracker.RuntimeHost` が Duck の ER-Force 式追跡を担当する。`Tracker.DebugHost` は、生 Vision と公式追跡パケットを受信・表示する Viewer であり、Duck 本体の結果も外部配信元から受け取る。下表の①〜④は詳細への案内で、実行順ではない。

- ②-1の画面更新と②-2の HTTP 要求は独立する。
- 起動単位の MCAP はホストごとに独立する。別の実行体 `Tracker.CaptureReplay` での読み戻しは[診断ログ・再生の最新経路と旧形式の表示](#診断ログ再生の最新経路と旧形式の表示)を参照する。

| 読みたい処理 | 何を受け取り、どこへ渡すか | 詳細 |
| --- | --- | --- |
| ① 受信：比較構成の接続 | 視覚 UDP と公式追跡 UDP を別々に受信し、Duck 本体も配信元の一つとして保持する。最新状態を②・③へ、受信パケット・更新を③へ渡す。 | [①-1 受信の全体構成](#受信の全体構成)、[①-2 視覚受信の詳細](raw-vision-viewer-plan.md#視覚受信の詳細) |
| ② DebugHost：表示と準備判定 | ①の状態から画面を描画する。数値差は両方が追跡元で双方に追跡情報がある場合だけ算出する。HTTP の準備判定は別経路で、3役割が一意ならコンテナでは受信診断も確認する。 | [②-1 ライブ表示と比較](#ライブ表示と比較)、[画面更新の詳細](raw-vision-viewer-plan.md#画面更新の詳細)、[②-2 比較の準備判定](#比較の準備判定)、[②-3 コンテナの受信診断](../Testing/tracker-comparison-debug-design.md#コンテナの受信診断) |
| ③ 記録 | 現行の手動録画は視覚・追跡更新・診断標本を一つの MCAP に保存する。図の「旧 CaptureOn」は従来形式の生成経路、起動単位 MCAP はホストごとの診断経路。 | [現行の手動録画](capture-on-recording-design.md)、旧形式の[③-1 視覚](#視覚パケットの記録)・[③-2 追跡](#追跡器更新の記録)・[③-3 標本](#独立した診断標本の記録)、[③-4 起動単位の診断](#起動単位の-mcap-記録) |
| ④ DebugHost：閲覧・比較再生 | 起動ごとの診断 MCAP はログを閲覧する。手動録画の MCAP は保存した標本を再生する。旧形式の複数ファイルは補助情報から比較再生する。 | [④-1 記録一覧の取得](#記録一覧の取得)、[④-2 選択した記録の読み取り](#選択した記録の読み取り)、[④-3 比較再生の対応付け](#比較再生の対応付け) |

[旧構成の全体図を開く（編集可能な SVG、履歴）](debughost-guide.dio.svg)。黄は外部の送信元、緑は Duck 本体、青は DebugHost、灰は保存した記録、白は説明・共通処理を示す。②の詳細図では淡い青を入口、淡い灰を処理の背景にも使う。主体は箱の名称でも区別する。

各ホストの担当範囲は[責務境界](debug-host-maintainability-design.md#責務境界)も参照する。

### 受信の全体構成

現行の経路は、直接の生 Vision 受信と、外部の公式追跡パケット受信の2系統です。生 Vision の受信値と外部配信元ごとの追跡値を採取し、[手動録画 v2](capture-on-recording-design.md)へ渡します。

以下の①-1図・関数表は旧実装（固定コミット c0697117）の履歴です。旧版のローカル追跡経路も当時の構成として記載しています。

旧版の入口：Simulator の視覚送信と三追跡器の追跡送信 → DebugHost が別々に受信 → 最新の視覚状態・外部追跡状態と、有効な場合の自前追跡状態。

![①-1 旧版の受信構成（履歴）](debughost-overview.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 外部：Simulator / カメラ | —（状態・概念） | 視覚入力を送信する。 |
| Duck 本体・外部追跡器 | —（状態・概念） | 別の実行体で追跡結果を生成し UDP で送信する。 |
| DebugHost 直接受信 | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L65) | 視覚 UDP を受信する。 |
| 復号成功で視覚状態を保持 | [`DecodeDatagram`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L154)、[`VisionPacketStore.StorePacket`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Vision/VisionPacketStore.cs#L56) | 自前追跡の有効・無効と独立して復号した視覚状態を保持する。 |
| 自前追跡が有効な場合 | [`TrackerCoordinator.ProcessPacket`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L51)、[`DispatchResult`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.Core/Runtime/TrackerCoordinator.Dispatch.cs#L11) | DebugHost 内の追跡処理で確定結果を通知する。 |
| 自前追跡状態を保持 | [`TrackedSnapshotStore.UpdateLatestFrame`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L44) | 確定結果を保持する。比較構成では視覚受信から自前追跡処理を呼ばない。 |
| DebugHost 追跡受信 | [`TrackerConnectionLibReceiverHostedService.ProcessDecodedPacket`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerConnectionLibReceiverHostedService.cs#L60) | `UdpTrackerReceiver` から `MultiTrackerManager` へ追跡パケットを渡す。 |
| 外部追跡状態を保持 | [`ExternalTrackerSnapshotStore.CaptureTrackerUpdate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/ExternalTrackerSnapshotStore.cs#L52) | 更新イベントから外部追跡状態を保持する。RuntimeHost の Duck の送信結果もここに含む。 |

旧版の比較構成の AppHost は DebugHost に `Tracker__Enabled=false`、`Tracker__PublishUdp=false`、`Tracker__Receive__Enabled=true` を設定する（[設定箇所](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Testing/Duck.Testing.AppHost/Program.cs#L1325)）。この構成では直接視覚を保持するが、DebugHost 内の `TrackedSnapshot.LatestFrame` は `null` のままである。別の実行体である RuntimeHost の追跡結果は外部追跡 UDP 経路で受信する。[①-2 視覚受信の詳細](raw-vision-viewer-plan.md#視覚受信の詳細)と[②-1 ライブ表示と比較](#ライブ表示と比較)を参照する。

### ライブ表示と比較

以下の図・関数表は固定コミット c0697117 の旧表示経路です。現行は、生 Vision と受信した各公式追跡配信元から画面の標本を採取します。

全体図の [**② DebugHost：表示と準備判定**](#duck-全体から-debughost-へ) のうち、②-1 ライブ表示と比較の詳細です。①で保持した最新状態から画面を描画し、両方が追跡元で双方に追跡情報がある場合だけ数値差を算出します。

入口：`Home` の画面更新周期 → 保存状態を取得して選択表示元を比較 → 描画と比較可能な場合の数値差。

![②-1 ライブ表示と比較](../Testing/debughost-comparison-overview.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| `VisionPacketStore`：視覚、`TrackedSnapshotStore`：自前追跡、`ExternalTrackerSnapshotStore`：外部追跡 | —（状態・概念） | 同じ画面更新で読み取る三つの保存先。 |
| 同じ画面更新で各状態を固定 | [`VisionLiveDisplaySnapshotProvider.CaptureRenderTickSnapshot`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Vision/VisionLiveDisplaySnapshotProvider.cs#L36) | 比較と描画に使う状態を固定する。 |
| 選択した2表示元を描画 | —（画面・概念） | `Home` で選択した表示元を描画する。 |
| 両方が追跡元で双方に追跡情報があるか | [`VisionLiveComparisonViewState.CreateTrackerDifference`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Vision/VisionLiveComparisonViewState.cs#L262) | 両方が自前追跡または外部追跡で、対応する追跡フレームがある場合に限り比較する。 |
| はい：数値差を算出 | —（状態・概念） | 比較可能な組として物体の差分を返す。 |
| いいえ：数値差なし | —（状態・概念） | 比較対象外または追跡情報の欠落として数値差を返さない。 |

三つの保存先から同じ画面更新でそれぞれ取得する。[画面更新の詳細](raw-vision-viewer-plan.md#画面更新の詳細)を参照する。二つの表示元は描画できるが、数値差は追跡結果同士で両方に追跡情報がある場合だけ算出する。HTTP の準備判定は別の情報取得時点を持つ。

### 比較の準備判定

全体図の [**② DebugHost：表示と準備判定**](#duck-全体から-debughost-へ) のうち、②-2 比較の準備判定の詳細です。①で保持した外部追跡状態を、画面更新とは別に HTTP 要求ごとに判定します。

入口：HTTP の比較準備要求 → 役割・鮮度・受信診断を評価 → HTTP 応答。

![②-2 比較の準備判定](../Testing/debughost-comparison-readiness.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| `GET /health/comparison` | [`GetComparisonHealthResult`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/DebugHostHealthEndpoints.cs#L33) | 比較モードを判定し、無効なら早期応答する。 |
| 比較無効 | —（状態・概念） | 200 と無効状態を返す。 |
| 比較有効 | —（状態・概念） | 外部追跡状態を取得する条件。 |
| 比較用の状態を評価 | [`ExternalTrackerSnapshotStore.GetSnapshot`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/ExternalTrackerSnapshotStore.cs#L31)、[`TrackerDifferenceSnapshotEvaluator.Evaluate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDifferenceSnapshotEvaluator.cs#L12) | 外部追跡状態を取得して比較処理へ渡す。 |
| 現在以前・5 秒以内 | [`TrackerComparisonReadiness.Evaluate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerComparisonReadiness.cs#L9)、[`TrackerComparisonSourceResolver.Resolve`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerComparisonSourceResolver.cs#L6) | 現在以前の5秒以内の受信を抽出し、役割と識別子の一意性を判定する。 |
| 欠落または競合 | —（状態・概念） | 503、組は空。 |
| 3役割が一意 | —（状態・概念） | 全3組を計算する条件。 |
| 全3組の差分と欠落判定 | [`CalculatePair`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDifferenceSnapshotEvaluator.cs#L49) | 各組の追跡結果の有無と物体差を判定する。役割の準備判定は行わない。 |
| ②-3 コンテナの受信診断 | —（状態・概念） | 3役割が一意の場合は[②-3 コンテナの受信診断](../Testing/tracker-comparison-debug-design.md#コンテナの受信診断)で最終的な HTTP の準備判定を示す。 |

画面更新とは独立して要求時点の準備状態を判定する。[②-3 コンテナの受信診断](../Testing/tracker-comparison-debug-design.md#コンテナの受信診断)を参照する。

### 手動録画と旧 CaptureOn

現行の手動録画では、三つの入力を同じ MCAP に追記します。視覚入力は録画の受信設定に一致するソケットからのものを保存します。Viewerの受信・記録・表示設定と、実際に受信した公式パケットの配信名・UUIDを記録します。外部トラッカーの内部計算設定が未提供の場合は、未提供として扱います。[設定・停止・再生の契約](capture-on-recording-design.md)を参照してください。

以下の③-1～③-3の図・表は、旧 CaptureOn の各ファイルの意味を説明するため、当時の生成処理と保存先を示します。③-4 は現行のホスト診断です。

#### 視覚パケットの記録

旧 CaptureOn の記録経路（③-1）。①で受信した視覚パケットを復号前に記録し、④で利用する本体と記録情報を作ります。

入口：視覚受信処理が UDP パケットを渡す → 復号前に CaptureOn の状態を確認 → 本体と記録情報。

![③-1 視覚パケットの記録](debughost-output.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 視覚 UDP パケットを受信 | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L65) | UDP パケットを受け、復号前に記録処理へ渡す。 |
| 復号前のパケットを記録 | [`VisionPacketCaptureWriter.Capture`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Vision/VisionPacketCaptureWriter.cs#L33) | 記録が有効なら本体へ追記し、無効なら停止する。 |
| CaptureOn | —（状態・概念） | 保存が有効な状態。 |
| Capture Off | —（状態・概念） | 保存しない状態。 |
| 記録単位の本体 | —（状態・概念） | 保存済みの本体と記録情報。 |

復号前の受信パケットを記録する。記録が有効な場合だけ本体を保存する。

#### 追跡器更新の記録

旧 CaptureOn の記録経路（③-2）。①で受信した追跡器更新からパケットがある場合だけ追跡記録を作り、④の比較再生に渡します。

入口：`MultiTrackerManager` の受信更新 → パケットなしなら終了、ありなら記録状態を確認 → 有効時に追跡記録と記録情報。

![③-2 追跡器更新の記録](debughost-tracker-capture.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 受信が有効な追跡器の更新 | —（状態・概念） | 受信更新の入力。 |
| 更新にパケットがあるか | [`CaptureTrackerUpdate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerConnectionLibSnapshotRecorder.cs#L33) | `TrackerConnectionLibSnapshotRecorder` が更新にパケットがある場合だけ書き込み処理へ渡す。 |
| パケットなし | —（状態・概念） | 記録せず終了する。 |
| パケットあり | —（状態・概念） | 記録処理へ進む。 |
| 追跡パケットの記録 | [`CapturePacket`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerPacketSnapshotLogWriter.cs#L104)、[`Append`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerPacketSnapshotLogWriter.cs#L154) | `TrackerPacketSnapshotLogWriter` が記録を作り、記録が有効な場合だけ追記する。 |
| CaptureOn | —（状態・概念） | 保存が有効な状態。 |
| Capture Off | —（状態・概念） | 保存しない状態。 |
| `tracker-packet-snapshots.jsonl` | —（状態・概念） | 追跡記録と記録情報。 |

追跡受信が有効で更新されたパケットがある場合に記録する。記録が無効なら書き込まない。

#### 独立した診断標本の記録

旧 CaptureOn の記録経路（③-3）。①の保存状態を独立した診断周期で採取し、④の比較再生の採取時点を作ります。

入口：診断採取の常駐処理が周期ごとに呼ぶ → 最新状態を固定し有効時に保存 → 診断標本と記録情報。

![③-3 独立した診断標本の記録](debughost-sample-capture.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 独立した診断採取周期 | [`DiagnosticsSampleHostedService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/DiagnosticsSampleHostedService.cs#L48) | 常駐処理が一定間隔で採取処理を呼ぶ。 |
| CaptureOn の確認 | [`CaptureOnce`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/DiagnosticsSampleCaptureLoop.cs#L30) | `DiagnosticsSampleCaptureLoop` が有効なら採取へ、無効なら停止へ進む。 |
| 有効 | —（状態・概念） | 採取する条件。 |
| 無効 | —（状態・概念） | 保存を停止する条件。 |
| 3系統の状態を固定 | [`CaptureRenderTickSnapshot`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Vision/VisionLiveDisplaySnapshotProvider.cs#L36) | 未加工・自前追跡・外部追跡を固定する。 |
| 診断標本を保存 | [`CaptureSample`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/DiagnosticsSampleLog.cs#L260) | `DiagnosticsSampleLogWriter` が記録有効時に採取記録を保存する。 |
| `diagnostics-samples.jsonl` | —（状態・概念） | 診断標本と記録情報。 |

受信の発生や画面更新に依存せず、採取周期ごとに記録する。最初の対象入力または採取で記録単位を開始し、記録情報を同じ保存先へ更新する。

### 起動単位の MCAP 記録

現行のホスト診断（③-4）です。各ホストの診断ログを CaptureOn とは独立して記録し、正常停止と記録確定に成功した完成 MCAP を④のログ閲覧へ渡します。

入口：各ホストの `ILogger` → 起動単位で診断情報を記録 → 正常停止かつ記録確定成功で完成 MCAP、障害時は完成名で公開しない。

![③-4 起動単位の MCAP 記録](debughost-mcap-overview.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 各ホストの `ILogger` | —（状態・概念） | RuntimeHost と DebugHost の診断ログを別々に受ける。 |
| 各ホストで独立して診断ログを記録 | [`McapDiagnosticsLoggerProvider.Log`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.Diagnostics.Mcap/McapDiagnosticsLoggerProvider.cs#L208) | CaptureOn とは独立して診断ログを記録する。 |
| ホスト停止結果と記録確定を確認 | [`McapDiagnosticsHostRunner.RunAsync`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.Diagnostics.Mcap/McapDiagnosticsHostRunner.cs#L19)、[`McapDiagnosticsLoggerProvider.Complete`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.Diagnostics.Mcap/McapDiagnosticsLoggerProvider.cs#L135) | ホストと記録の終了結果を確認する。 |
| 正常停止・確定成功 | —（状態・概念） | 完成 MCAP を公開する。 |
| ホスト・記録の障害 | —（状態・概念） | 完成名で公開しない。 |
| ④-1 記録一覧の取得へ | —（画面・概念） | [④-1 記録一覧の取得](#記録一覧の取得)から選択し、[④-2 選択した記録の読み取り](#選択した記録の読み取り)でログを閲覧する。 |

起動単位の MCAP の記録だけを示す。CaptureOn の開始・停止とは独立する。正常停止と記録確定の契約は[起動単位の MCAP 診断ログ](#起動単位の-mcap-診断ログ課題-151)に従う。

### 記録一覧の取得

全体図の [**④ DebugHost：閲覧・比較再生**](#duck-全体から-debughost-へ) のうち、④-1 記録一覧の取得の詳細です。③の完成 MCAP と CaptureOn の記録を列挙し、④-2に選択した記録を渡します。

入口：診断画面の初期表示または一覧更新 → 保存元ごとに列挙 → 選択可能な一覧と警告。

![④-1 記録一覧の取得](diagnostics-list.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 記録一覧を取得 | [`ListFilesIsolated`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L64) | MCAP、CaptureOn、記録情報と明示された既存ログの一覧を得る。 |
| 保存元ごとに列挙 | [`TryAddMcapFiles`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L284)、[`TryAddFiles`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L398)、[`AddMetadataBackedDiagnosticsLogs`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L473)、[`TryAddConfiguredFile`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L419) | 保存元ごとに障害を分離する。 |
| `.partial` を除外 | [`IsIncompleteFile`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L235) | 各列挙処理で途中名を除外する。 |
| 列挙成功 | —（状態・概念） | 取得した項目を保持する。 |
| 列挙失敗 | —（状態・概念） | 警告を保持する。 |
| 他の保存元も列挙 | —（状態・概念） | 取得できた一覧と警告を返す。 |
| 選択を決定 | [`LoadFiles`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L129) | 選択中の記録がなければ一覧の先頭を選ぶ。 |
| 選択なし | —（状態・概念） | 一覧が空なら空の表示にする。 |
| 選択あり | —（状態・概念） | [④-2 選択した記録の読み取り](#選択した記録の読み取り)へ進む。 |

### 選択した記録の読み取り

全体図の [**④ DebugHost：閲覧・比較再生**](#duck-全体から-debughost-へ) のうち、④-2 選択した記録の読み取りの詳細です。④-1で選んだ記録を読みます。同じ `.mcap` でも用途は異なります。

診断画面の初期表示・一覧更新・記録選択が入口です。選択がある場合は再生を止め、記録を読みます。エラー情報も保持したうえで、選択形式で分岐します。

| 記録の選択 | 次に行うこと |
| --- | --- |
| 選択なし | 状態を空にし、比較状態を同期して終了する。 |
| 起動ごとの診断 MCAP | ログを最大 10,000 件表示する閲覧専用の機能。 |
| 手動録画の MCAP | 録画の種類と内容を検査し、保存した設定と診断標本を[再生画面に復元する](capture-on-recording-design.md#再生用に復元)。稼働中の設定は維持する。 |
| 非 MCAP | 記録の補助情報から設定・視覚形状・描画・再生時系列の索引を読み込む。採取時点があれば先頭を選んで[④-3 比較再生の対応付け](#比較再生の対応付け)へ進む。なければ描画・比較状態を同期する。 |

[読み取りの詳細図（編集可能な SVG）](diagnostics-read.dio.svg)の「MCAP：ログ閲覧」は起動ごとの診断ログの経路です。手動録画の再生経路は[単一 MCAP の図](capture-on-recording-flow.dio.svg)を参照してください。

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 選択した記録を読み取る | [`LoadSelectedFile`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L141) | 選択有無を判定する。 |
| 選択なし | —（状態・概念） | 状態を空にする。 |
| 選択あり | —（状態・概念） | 再生を停止して読み取りへ進む。 |
| 状態を同期して終了 | [`SyncComparisonState`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L667) | 選択なしの場合の比較状態を同期して戻る。 |
| 記録を読み取る | [`ReadFile`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L100)、[`IsIncompleteFile`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L235)、[`ReadMcapFile`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L550)、[`ReadMetadataBackedFile`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs#L505) | `.partial`、不存在、読み取り障害を判定して読み取る。 |
| 読み取り結果を保持 | —（状態・概念） | エラー情報があれば画面に通知するが、エラー情報だけで読み取り後の処理を終了しない。 |
| MCAP の選択か | —（状態・概念） | 読み取り結果に関係なく選択形式で分岐する。 |
| 診断 MCAP：ログ閲覧 | —（状態・概念） | 起動ごとの診断ログを直接閲覧する。 |
| 非 MCAP | —（状態・概念） | 記録の補助情報を使う経路へ進む。 |
| 設定情報・形状を取得 | [`LoadProfileMetadataIndex`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L970)、[`LoadRawGeometryIndex`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L978)、[`UpdateProfileMetadataForSelectedEntry`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L984) | 記録情報と視覚形状の索引を取得し、選択行の設定情報を更新する。 |
| 描画・再生時系列の索引を取得 | [`LoadRenderSnapshotIndex`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L1021)、[`LoadReplayTimelineIndex`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L1041) | 描画記録と診断採取時点の索引を取得する。 |
| 採取時点なし | —（状態・概念） | 選択処理を通らず、描画・比較の状態同期へ進む。 |
| 採取時点あり | —（状態・概念） | 先頭の採取時点で選択処理へ進む。 |
| 採取時点を選択 | [`SelectReplayTimelineTick`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L248) | 採取時点と選択行を更新し、設定情報を更新してから、内部で `LoadSelectedRenderSnapshot` と `SyncComparisonState` を呼び、そのまま読み取り処理を終了する。 |
| 描画状態・比較状態を直接同期 | [`LoadSelectedRenderSnapshot`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L925)、[`SyncComparisonState`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L667) | 採取時点なしの場合だけ読み取り処理から直接呼ぶ。採取時点ありの場合は選択処理内部で呼ぶ。 |

外部の追跡結果との対応は録画の種類で決まる。手動録画の MCAP は、標本に保存された対応だけを使う。保存された参照がなければ「対応なし」と表示する。旧形式の複数ファイルの読み取りだけが[④-3の経路](#比較再生の対応付け)を使う。

### 比較再生の対応付け

全体図の [**④ DebugHost：閲覧・比較再生**](#duck-全体から-debughost-へ) のうち、④-3 比較再生の対応付けの詳細です。ここで扱うのは旧形式の複数ファイルだけです。診断標本の採取時点と表示元から描画・比較結果を求めます。

入口：診断画面の採取時点と表示元 → 対応状態または時点以前の候補を取得 → 描画と比較結果。

![④-3 従来の複数ファイルの比較再生](diagnostics-alignment.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 比較と表示元の状態を決定 | [`CreateSelectedEntryComparison`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsComparisonViewStateReader.cs#L662)、[`CreateFieldSourceFrame`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsComparisonViewStateReader.cs#L755) | 選択時点と表示元から比較・描画の状態を決める。 |
| 診断標本の採取時点か | —（状態・概念） | 旧形式の複数ファイルに選択できる標本があるかで分岐する。 |
| 診断標本なし | —（状態・概念） | 対応の決定は診断標本がある場合に限る。 |
| 診断標本あり | —（状態・概念） | 保存済みの対応を参照する。 |
| 選択時点の対応を検索 | [`FindAlignedTimelineCandidate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsComparisonViewStateReader.cs#L1459)、[`FindAlignedTimelineFieldSourceCandidate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsComparisonViewStateReader.cs#L1505) | 保存された対応を探す。描画では同じ索引を使う。 |
| 対応あり | —（状態・概念） | 対応する状態を表示する。 |
| 旧形式の複数ファイルで対応なし | —（状態・概念） | 選択時点以前の候補を検索する。 |
| 選択時点以前を検索 | [`FindLatestBeforeTimelineCandidate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsComparisonViewStateReader.cs#L1485)、[`FindLatestBeforeTimelineFieldSourceCandidate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsComparisonViewStateReader.cs#L1513)、[`FindLatestBeforeReceivedAtCandidate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsComparisonViewStateReader.cs#L1524)、[`FindLatestBeforeReceivedAtFieldSourceCandidate`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/TrackerDiagnosticsComparisonViewStateReader.cs#L1542) | 対応記録または受信時刻から候補を検索する。 |
| 候補あり | —（状態・概念） | 最新状態を表示する。 |
| 候補なし | —（状態・概念） | 未来の候補を使わず比較不可を表示する。 |

### 記録と表示の条件

| 入力 | 選択・判定 | 表示結果 |
| --- | --- | --- |
| 起動ごとの診断 MCAP | 診断ディレクトリから選択 | 最大 10,000 件のログ。再生操作なし |
| 手動録画の MCAP | 録画の保存先から完成ファイルを選択 | 録画時の設定と保存した診断標本を表示。標本がなければその旨を表示 |
| 未確定の途中ファイル | 一覧・読み取り対象外 | 選択不可 |
| 旧形式の複数ファイル | 採取時点を選択 | 比較・フィールド表示 |
| 一つの保存元の列挙失敗 | 他の保存元を列挙 | 取得できた一覧と警告 |
| 選択なし | 一覧が空 | 記録の表示なし |
| 読み取り失敗 | 不存在・途中名・MCAP の破損など | エラー情報を表示 |
| 保存済み対応あり | 採取時点と表示元が一致 | 保存済みの状態を表示 |
| 手動録画の MCAP | 表示元に保存された参照なし | 「対応なし」。過去の追跡結果では補わない |
| 旧形式の複数ファイル | 保存済みの対応がなく、選択時点以前の候補あり | 同じ表示元の最新状態 |
| 旧形式のみ | 現行の比較再生の適用外 | 新規経路では復元しない |
| 候補なし | 代替候補もない | 比較不可または制限を表示 |

④-3の図が示す候補検索は旧形式の複数ファイルの読み取りに限る。手動録画の MCAP は保存済みの対応を使う。既存の推定経路は、記録情報、追跡記録、自前の比較基準がすべて揃う場合に限り比較を推定する。起動単位の MCAP は独立したログ閲覧で扱う。

[診断画面](../../Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs)は、[読み取り処理](../../Tracker.DebugHost/Tracking/TrackerDiagnosticsLogReader.cs)が返したエラー情報を表示する。補助情報の索引を読み込むかどうかは、エラーの有無ではなく選んだ記録の形式で決まる。MCAP では索引を作らない。

試合録画の情報を含む MCAP は、[録画の検査](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.Diagnostics.Mcap/RecordingMcapReader.cs#L25)を通してから `/diagnostics` の記録を読む。観測領域の項目がなくても保存済みの結果を表示できるのは [CaptureReplay の通常再生](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.CaptureReplay/CaptureReplayCommand.cs#L79)であり、診断画面や再計算には適用しない。

録画・再生の実装差分は #151 / #177 の担当範囲とし、旧補助ファイルの契約は変更しない。

## 起動単位の MCAP 診断ログ（課題 #151）

この節の診断ログは、`Tracker.RuntimeHost` と `Tracker.DebugHost` の `ILogger` に記録する診断情報を指す。CaptureOn の入力パケット、`diagnostics-samples.jsonl`、追跡結果・時刻の対応付け記録の補助ファイル、外部トラッカーの記録とは別に保存する。これらを MCAP に変換せず、MCAP の読み取りにキャプチャー情報を必要としない。

起動単位の記録・停止契約は以下に示す。閲覧については[記録と表示の条件](#記録と表示の条件)を参照する。

<a id="入力と記録契約"></a>
### 共通の記録経路

#### 起動ごとに MCAP を1本作成

- 起動ごとに `diagnostic-logs` を既定とする保存先へ MCAP を1本作成する。相対パスは実行ファイルを置いた場所を起点に解決し、絶対パスはそのまま使う。`Tracker.RuntimeHost` はコマンド行の上書きを含む解決後の `Tracker:Diagnostics:DirectoryPath` を使う。`Tracker.DebugHost` の書き込み側と `TrackerDiagnosticsLogReader` は同じ `TrackerOptions.Diagnostics.DirectoryPath` から求めた保存先を使う。
- 1つのトピック `/diagnostics` に標準の `foxglove.Log` JSON Schema を記録する。型付き `ILogger` の分類名を `name` に記録し、重要度を `level` に対応付ける（`.NET` の `LogLevel.Trace` / `LogLevel.Debug`=1、`LogLevel.Information`=2、`LogLevel.Warning`=3、`LogLevel.Error`=4、`LogLevel.Critical`=5、未対応値=0）。表示時は1を `DEBUG`、5を `FATAL` とし、他の既知値は標準ラベルを使う。整形済み本文を `message` に記録し、取得できない `file` と `line` は空文字と0にする。
- JSON オブジェクトの `timestamp`、MCAP の `log_time`、`publish_time` は各ログを受け取った時点で取得した UTC 時刻から作る。`log_time` と `publish_time` は同じ Unix 時刻値を記録し、JSON の `timestamp` も同じ値を `sec` と `nsec` に分けて格納する。ログ本文の `message` とは別のフィールドである。これはイベント発生元の時刻や100 nsより細かな時計精度を保証しない。
- 初期範囲はホスト内の型付き `ILogger` 入力に限る。Docker Compose からの標準出力・標準エラー、Aspire が転送するログ、外部製品のログ、Foxglove 画面での表示は後続とし、重要度や発生元を推測で補わない。

<a id="ホストと記録の終了契約"></a>
### 停止結果を判定

#### 正常停止

- ホスト実行結果と記録側の確定結果は別に保持する。ホストの実行と停止が戻った後、正常終了の場合に MCAP の `Complete`、ファイル出力の `FlushToDisk`、MCAP 書き込み器の `Dispose`、途中名から最終名への変更を順に行う。すべて成功した場合だけ `.mcap` として公開し、その後記録機能を破棄する。

#### ホスト障害と記録障害

- ファイルは初期化中に `.mcap.partial` として所有し、すべての閲覧入口で列挙・読取対象から除外する。初期化が失敗した場合は初期化段階を標準エラーへ通知し、その初期化が作成した出力だけを閉じて削除する。既存ファイルは削除しない。
- ログの書き込みまたは最終化に失敗した場合は、失敗段階と最初の例外を MCAP の書き込み処理へ戻さない経路（標準エラー）で通知し、完成名にしない。所有する記録側と `Stream` を閉じ、失敗した実行が作った途中ファイルを削除する。失敗を終了値にも反映する。
- ホストが起動・実行中に失敗した場合は、その例外を一次原因として保持する。記録側の停止処理も失敗した場合は二次障害を別途標準エラーへ記録し、ホストの例外を置き換えない。ホストが正常終了していない限り MCAP を完成名へ昇格せず、その実行が所有する出力を片付ける。
- `McapDiagnosticsLoggerProvider` の `Dispose` は未確定ファイルを成功扱いで公開しない。正常終了を判断できるホスト側が明示的に完了処理を行い、同じ失敗を `Dispose` 経由で再送出して元の例外を隠さない。
- `IHost.RunAsync()` の内部で `ILoggerFactory` がログ出力先を破棄しても、中継用の登録は記録機能を破棄しない。ホスト実行が戻った後、共通処理が記録機能の `Complete` を呼び、書き込み器の完了・保存・破棄・ファイル名変更を行い、最後に記録機能を破棄する。`RuntimeHost` と `DebugHost` はこの順序を共有する。
- `StopHost` による障害停止では `RunAsync()` が例外を返さないことがある。対象の常駐処理は未処理例外を起動単位の共有状態へ保存してから再送出する。停止要求は既存のホスト動作に従う。共通実行境界はログ設定に関係なく共有状態を取得し、通常の停止に伴う取消だけでは失敗としない。
- 対象は RuntimeHost の視覚受信、追跡の周期処理、識別制御、任意の診断 HTTP と、DebugHost の視覚受信、診断標本の定期保存、任意の識別制御。各処理が回復可能と判断して処理済みの例外は従来どおり扱う。ホストから直接返る起動・停止例外も確定結果に反映する。常駐処理の障害と後続の停止例外が両方ある場合は発端を先頭にして両方を返し、完成名で公開しない。
- 受入試験では両ホストの実登録経路について、正常停止時に終了時の識別ログが完成 MCAP から読めることを確認する。ホスト障害時と記録障害時は成功終了や完成名にならず、ホスト障害と後続の停止例外が併発した場合は両方が保持されることを確認する。これらは試験条件であり、この文書だけでは実施結果を示さない。

<a id="debughost-の保存先と閲覧画面"></a>
### DebugHost の読み戻し

- 書き込み側と読み取り側は同じ診断ディレクトリ設定を使う。任意の設定値を使う契約試験では既定値と異なる相対または絶対保存先を指定し、完成した MCAP を同じ読み取り側で列挙・読み取りできることを確認する。
- **表示する内容：** 完成した MCAP から記録時刻・重要度・発生元・本文を表示する。記録情報（`.metadata.json`）、設定情報、画面表示用の補助ファイル、診断標本は使わない。これらがなくてもエラーにしない。
- **件数の数え方：** 読み取れなかった記録は「読み飛ばし」に数える。読み取れた記録は時刻順に並べ、直近の最大10,000件を表示する。表示件数と、上限で省略した件数を分けて示す。省略があれば、その分は元の MCAP に残っていることも表示する。
- **再生との違い：** MCAP 閲覧では追跡結果の比較、再生時系列とその操作、`CaptureOn` 専用の警告は表示しない。
- `MCAP` は診断ディレクトリ内の完成した `.mcap` ファイルを直接読み取る。共通一覧で `CaptureOn` 側の列挙が失敗しても読み取りでき、`CaptureOn` の記録一覧や記録情報の参照とは独立する。
- 一覧では MCAP、キャプチャー側の既存ログ、記録情報、明示された既存ログを別々に列挙する。一つの保存元の列挙失敗は警告に残し、他の保存元の一覧と読取を続ける。記録情報が示す診断ログが MCAP の場合でも、診断ディレクトリ内のファイル一覧に現れないものは表示しない。
- 診断ページの初期表示と再読込では、CaptureOn の列挙が失敗しても MCAP の一覧を取得できれば、警告とともにその一覧からの選択・読取を提供する。診断ログの一覧も取得できなければ両方の障害を警告し、画面の選択は空になる。課題 #151 の閲覧要件は読み取り可能な完成ファイルの利用を対象とし、一覧の二重障害で以前の選択を維持する動作は後続の判断とする。
- 過去の `.tracker-diagnostics.log` 等を読む処理は、既存記録を読むために維持してよい。新しい書き込み処理は旧形式への書き込みや変換機能を提供しない。通常の MCAP 列挙、明示 `FilePath`、記録情報からの参照のいずれも `.partial` を公開しない。

### 対応資産と検証境界

対象資産は `Fizzy.McapSharp` 0.2.0 の Linux x64、Linux arm64、Windows x64。各環境でのビルド・読み込み・実行、正常停止および異常停止は別の検証条件とする。実動作記録は [PR #154 の記録](https://github.com/ibis-ssl/Duck/pull/154#issuecomment-7091991620) を参照する。当時の[記録経路図](diagnostics-mcap-flow.dio.svg)も残す。

## 責務境界

- official tracker packet のキャプチャー処理の接続先は、`TrackerConnectionLib` を第一候補とする。
- `Tracker.DebugHost` へ組み込む際は、既存の `UdpTrackerReceiver` / `MultiTrackerManager` / `TrackerPacketAdapter` の責務を優先して使う。CaptureOn の開始・停止と session folder に合わせる必要がある場合だけ、必要最小限の接続処理を置く。
- official tracker packet はマルチキャストの受信先へ届く前提とし、受信処理は設定済みのマルチキャスト用の通信アドレスと通信ポートを使ってマルチキャストグループに参加する。同じ端末内へのユニキャスト受信だけでは、CaptureOn 比較ログの実行時の正常系証跡として扱わない。
- トラッカーの受信処理の通信アドレスと通信ポートは起動時に解決する。`Tracker:Receive:MulticastAddress` / `Port` を明示した場合は受信処理独自の受信先を監視し、未指定項目は、起動時に有効な設定プロファイルと `Tracker:RuntimeOverrides:Publish` から解決した自前トラッカーの送信先の値で代用する。`Tracker:Receive:InterfaceAddress` は従来どおり、この端末でマルチキャストグループへの参加に使う NIC の通信アドレスを指定する設定であり、受信先の代用規則とは独立して扱う。
- 実行中の設定プロファイルの切り替え後にトラッカーの受信処理のソケットを再構成することは、`TRACKER-054` の対象外とする。切り替え後も受信処理は起動時に解決した受信先を監視し続けるため、運用手順と README では起動時固定であることを明記する。
- 旧 CaptureOn を使用していた当時のホストでは、1回の記録の保存先に本体、記録情報、診断標本、受信した追跡パケットの状態記録を集めていた。現行ホストでは旧形式の診断標本を読み戻し、`Vision Input` / `ibis tracker` の再生入力にする。新規の手動録画は[単一 MCAP](capture-on-recording-design.md)に保存する。起動単位の診断 MCAP は、手動録画や旧形式の記録情報とは独立した記録として扱う。
- `Tracker.Core` には、official tracker packet のキャプチャー、snapshot sidecar への保存、自前トラッカーと他のトラッカーの後処理での比較を入れない。`Tracker.Core` は自前トラッカーの内部の追跡フレームと公式形式のパケット生成だけを担当する。

## 保存形式

ここから末尾の受け入れ条件・テストまでの CaptureOn は、従来の複数ファイル形式の記録と表示を指す。その形式の変更履歴でいう「新規」は当時の区分を指す。現行の録画は[手動録画の単一 MCAP](capture-on-recording-design.md#再生用に復元)を参照する。

tracker packet snapshot の主記録は、既存の `.tracker-diagnostics.log` の破壊的拡張ではなく、CaptureOn の session folder 配下の sidecar JSONL とする。異なる CaptureOn の開始時点に属するログは別フォルダへ分け、同じ階層に多数のログファイルを横並びにしない。

session folder は `VisionReceiver:PacketCapture:DirectoryPath` 配下に作成し、名前には既存の `<prefix>-<timestamp>-<guid>` 形式の共通名を使う。フォルダ内のファイル名も同じ共通名を含めるか、または `packets.jsonl.gz` のような用途名を使う。どちらの場合も capture metadata から相対パスで辿れるようにし、既存の共通名を揃える考え方は、session folder 名またはフォルダ内のファイル名で維持する。

以下は旧形式の記録が生成されたときの経路である。CaptureOn が有効な場合に、入力や採取に応じて次の成果物を同じ記録単位へ保存する。

| 成果物 | 生成経路 |
| --- | --- |
| キャプチャー本体 | `VisionReceiverService` の受信から `VisionPacketCaptureWriter` へ渡す |
| 記録情報 | `VisionPacketCaptureSession.EnsureStarted` が最初の対象入力または診断標本の採取で生成し、各保存処理が更新する |
| `diagnostics-samples.jsonl` | `DiagnosticsSampleHostedService` が [診断標本の採取処理](../../Tracker.DebugHost/Tracking/DiagnosticsSampleCaptureLoop.cs) を呼ぶ。表示画面の有無に依存しない |
| `tracker-packet-snapshots.jsonl` | 追跡受信が有効な場合に `TrackerConnectionLibSnapshotRecorder` が受信した追跡パケットを保存する |

旧形式の[記録情報の生成処理](../../Tracker.DebugHost/Vision/VisionPacketCaptureSession.cs) にある旧診断ログ、描画記録、対応記録への相対パスは、各ファイルを読み取るための参照先を示す。当時のホストは描画・対応記録の書き込み処理を登録していたが、`CaptureFrame`、`CaptureRenderSnapshot`、`CaptureDiagnosticsEntry` を呼ぶ生成経路はなく、診断標本の採取処理もこれらを呼ばなかった。以下は旧形式の読み戻しと部品試験のための契約とする。現行の生成経路は単一 MCAP の設計を参照する。

記録情報には保存先と、キャプチャー本体、診断標本、画面表示用の補助ファイル、追跡結果・時刻の対応付け記録の補助ファイルへの相対パスを記録する。過去の記録情報に `DiagnosticsLogPath` がある場合は、旧形式の診断ログを既存の読み取り処理で読むために使う。新規 CaptureOn の `DiagnosticsLogPath` は既存の診断標本表示との対応付けに使う値であり、旧形式のログや起動単位の MCAP を生成する設定ではない。起動ごとの MCAP は記録情報から参照しない。`DiagnosticsSampleLog`、`TrackerSnapshotLog`、`TrackerSnapshotAlignmentLog` は、それぞれ作成状態・記録数・省略数・エラー数を個別に保持する。一つの補助ファイルの成否を他の成否に当てはめない。

診断ログの保存・再生の主経路は、capture metadata から解決する新規の補助ファイル群と、ログを開くときに構築する索引を使う。既存の `.tracker-diagnostics.log` のデータ構造の破壊的変更は避けるが、旧診断ログや旧 render snapshot の補助ファイルの完全互換は要件にしない。旧形式を読む場合は、旧形式としての表示、正確な対応を保証しない推定表示、機能を制限した表示に留める。新規記録の書き込み周期、探索量を制限した参照、RuntimeHost / DebugHost の分離、diagnostics sample sidecar の設計を犠牲にしない。

- 既存の `key=value` 行は、旧記録を機能制限付きで開くために必要な範囲に限り、正確な復元を保証しない補助経路で読む。旧形式との互換性のために、新規読み取り処理の主経路を旧ログの解析処理へ固定しない
- capture metadata から解決できる snapshot sidecar の相対パス、表示元数、分類別件数、近傍比較の概要などを省略可能な項目として追加する
- snapshot sidecar がない記録では、外部トラッカーの比較に必要な記録がないことを示す。診断標本が利用可能なら `Vision Input` / `ibis tracker` は復元できる。旧形式の代用処理は追加しない

sidecar JSONL の各記録は、後から外部トラッカーの追跡結果を再生し、自前トラッカーの追跡結果と再比較できるよう、次を保持する。スナップショットは表示用データとして扱ってよいが、表示用のスナップショットだけでは比較元データとして不十分である。通常経路では、受信したパケットの元データ、またはそれを復元できる参照を必ず保持する。round-trip（書き込み後の読み戻し）により、保存済み記録から元データを復元または再デコードできることを入力契約にする。

- `receivedAt`
- 送信元の通信アドレスと通信ポート
- `uuid`
- `sourceName`
- source role、source label、source metadata
- tracked frame number
- tracked frame timestamp
- 受信パケットのバイト列の Base64 表現、または元データを session folder 内で復元できる参照情報
- 元データから作れるボール・ロボット数、チーム・ロボット ID、代表位置、表示元情報の概要など、比較・一覧表示用の概要情報
- デコード失敗、追跡フレームの欠落、時刻の欠落などを示す、処理を省略した理由やエラーの情報

既存記録の読み取りと部品試験で扱う tracker snapshot の alignment sidecar は、`tracker-packet-snapshots.jsonl` とは別の `tracker-snapshot-alignment.jsonl` とする。スナップショット記録自体へ診断記録との対応を埋め込むと、同じスナップショットを複数の診断記録、Field source、aggregate source から参照するときに、重複と後方互換の分岐が増える。また、snapshot sidecar の破損と、対応付け情報の破損を分けて扱いにくくなる。別ファイルにすることで、前者は受信パケットの主記録、後者は再生用の索引として責務を分け、対応付けが欠落または破損しても、元のスナップショット保存の成否を独立に診断できる。

既存の対応記録の各項目は、診断側の選択時点と tracker source snapshot を対応付けるために使う。以下は既存記録の読み取りと部品の契約であり、現行ホストでの生成項目ではない。

- 診断記録の安定した識別子: 診断ログの行番号、tracked frame number、診断記録の時刻、自前トラッカーの `TrackerFrame.data_timestamp_ns`
- render snapshot への参照: render snapshot の追跡フレームの番号、保存順の位置番号またはそのキャプチャー内の相対位置
- 記録開始を基準とする相対時間: 記録開始から診断記録までの時間、SSL-Vision のパケットと render snapshot の `receivedAt` の相対時間、対応付けに使った収録時の `receivedAt`
- source key: source role、source label、UUID、送信元の通信アドレスと通信ポート、正規化済みの source key
- 選択した tracker snapshot への参照: tracker snapshot の保存順の位置番号、tracker snapshot の `receivedAt`、tracked frame number、tracked frame timestamp、比較や描画に使う概要情報の有無
- 対応規則: `saved-session-alignment`、`saved-session-received-at-nearest`、`legacy-nearest-timestamp`、`unsupported-alignment-missing` など
- 時刻差: 診断記録または収録時刻と tracker snapshot の `receivedAt` との差。必要なら自前トラッカーのデータ時刻と外部トラッカーの時刻との差
- 集約情報: source label や source role で集約して選ばれた場合の代表 source key、同条件の候補から選んだ理由、同一表示名・UUID の送信元の通信アドレスと通信ポートの組の数
- 状態: 準備済み、表示元なし、スナップショットなし、対応付けの省略、対応付けの破損など

既存の alignment sidecar があれば、ログを開くときに一度索引化し、診断記録の安定した識別子と Field source 識別子から対応記録を参照する。ない場合も受信した追跡パケットの記録から索引を構築する。timeline scrubber の操作、playback tick、Field source selector の変更時に、`tracker-packet-snapshots.jsonl` や対応付け用 JSONL 全体を再読込しない。

## 表示元の識別と分類

`Tracker:Uuid` と `Tracker:SourceName` は保存除外の条件ではなく、後続の表示・比較用に source role、source label、source metadata を付与するために使う。自前トラッカーの実行時の識別情報と一致する `TrackerWrapperPacket` も受信した場合は保存対象とする。

どちらかが空、設定と異なる、または他のトラッカーと衝突する場合も、記録を破棄しない。送信元の通信アドレスと通信ポート、受信経路を併記し、分類を `unknown` や `ambiguous` として扱う。自前・外部・不明の判別は、保存後の表示名、絞り込み、比較対象の選択のための付随情報であり、保存可否を決める条件ではない。

同じ `uuid` で `sourceName` が異なる場合や、`sourceName` が空の場合も、記録を破棄せず、source identity の不足として保存する。表示元ごとに利用中のトラッカーを取得する API の扱いと、同じ `uuid` が衝突する場合の扱いは、表示元の概要と source role の判定に関するリスクとして、引き続き確認する。通常経路では元データと source identity を落とさず、衝突時も `unknown` / `ambiguous` として保存できれば比較元データは保持されるため、保存処理を止める理由にはしない。

ER-FORCE のように同じ source label と UUID が複数の送信元の通信アドレスと通信ポートから届く場合、保存上の source key は `sourceRole + sourceLabel + sourceUuid + remoteEndpoint` とし、送信元の通信アドレスと通信ポートの組ごとに分ける。UI の `External` や source label による選択は aggregate source とする。選択した診断採取時点に既存の対応記録があれば優先し、ない場合は同じ表示元の選択時点以前の受信から最新のものを選ぶ。従来の複数ファイル記録では対応記録を新たに書かない。

## 時刻による比較

この節は従来の複数ファイルを対象とする。手動録画の MCAP は保存された対応だけを使い、参照がなければ「対応なし」とする。

自前トラッカーの確定済みの追跡フレームと tracker packet snapshot は、同じ tracked frame number や送信頻度を持つとは限らない。従来の複数ファイルの診断再生では診断標本の採取時点を共通の選択時点にする。

外部トラッカーの比較とフィールド表示は、既存の対応記録が選択時点にあれば優先する。既存の対応記録に選択時点以前の候補があれば参照し、それもない場合は受信時刻の索引から同じ表示元の選択時点以前の最新状態を選ぶ。同じ受信時刻では保存順の位置番号が大きい候補を選ぶ。

`TrackedFrame.timestamp` はトラッカー実装ごとの時刻系であり、自前と外部のトラッカーが同じ起点や単調増加する時計を使うとは限らない。新規キャプチャーの diagnostics replay と Field source は diagnostics sample tick を選択時点とし、`Vision Input` / `ibis tracker` は diagnostics sample sidecar から復元する。外部トラッカーの比較には `receivedAt` を使い、外部のデータ時刻の近さを選択基準にしない。

従来の複数ファイル記録では対応記録のファイルがなくても `latest-before` で比較できる。これは、それ以前の旧診断行だけを用いる推定とは異なる。同じ表示元の選択時点以前の候補だけを比較に使い、その範囲に候補がなければ比較不可とする。旧診断行を基準にする近傍時刻の選択は既存の読み取り経路に限る。

## CaptureOn の開始・停止と記録の切り替え

トラッカーのパケットをネットワークから受信する処理は、明示設定で有効化する。既定設定ではソケットのバインドや受信を始めず、運用者が公式形式の追跡パケットのマルチキャスト受信を有効化した場合だけ受信処理を起動する。

`Tracker:Receive:MulticastAddress` / `Port` が未指定なら、トラッカーの受信処理は起動時に解決した自前トラッカーの送信先と同じ通信アドレスと通信ポートを監視する。外部トラッカーが別の送信先へ送る運用では、`Tracker:Receive` に受信処理独自の受信先を明示する。`Tracker:Receive:Enabled=false` の場合、外部トラッカーのパケットは CaptureOn 中でも記録されない。

CaptureOn は受信処理の起動条件ではなく、記録用の補助ファイルへの書き込み条件を制御する。Capture Off 中に受信処理がパケットを受けても、snapshot sidecar を作成・追記しない。

Capture Off 中は snapshot sidecar を作成・追記しない。Capture Off から再度記録を開始するときは session folder を更新し、前の session folder の snapshot sidecar へ追記しない。

CaptureOn に切り替えた後、最初の保存対象の視覚パケット、追跡パケット、または診断標本の採取で `VisionPacketCaptureSession.EnsureStarted` が記録単位の保存先を確定する。後続の保存処理は同じ保存先を使う。

他のトラッカーのパケットを受信しない場合も、視覚パケットと診断標本を保存できる。記録情報には追跡パケットの状態記録が未作成、または記録0件である状態を示す。旧診断ログ、描画記録、対応記録の生成は要件としない。

## 診断ログ・再生の最新経路と旧形式の表示

この節の再生・速度選択・異なる更新周期の手順は、従来の複数ファイル形式だけを対象とする変更履歴である。

CaptureOn 比較ログの読み取り処理、`Tracker.CaptureReplay`、再生画面は、記録情報にある相対パスから必要な記録を取得する。従来の複数ファイルの診断再生は診断標本と追跡パケットの状態記録を基準にする。旧形式の読み取りは別の既存経路である。課題 #151 の起動単位 `MCAP` は、CaptureOn の再生とは独立したログ表示機能で読む。

`Tracker.CaptureReplay` は、保存済みの追跡パケットを読み戻して `trackerSnapshot` 行として出力する。既存の診断行と比較に必要な記録がある場合は `trackerComparison` 行も出力する。現行ホストが生成するのは現行形式の記録であり、後者の出力は入力に旧診断行と比較用記録が揃う場合に限る。診断画面の採取時点による比較と区別する。

`/diagnostics` の再生は選択中の replay timeline tick に合わせて tracker snapshot の比較を更新し、source identity、source role、source label で対象を切り替えられる `Tracker Comparison` 領域を持つ。従来の複数ファイル記録では診断標本を選択軸とし、外部トラッカーの状態は「時刻による比較」の規則に従って選ぶ。近傍時刻の選択は旧形式の読み取りに限る。

新規記録の比較と Field source は、capture metadata から解決する diagnostics sample sidecar と tracker packet snapshot を使う。既存の対応記録があれば採用し、なければ `latest-before` を使う。対応記録の不在だけで旧形式や非対応と判定しない。追跡記録が破損している場合や、読み取る対応記録が破損している場合は読み取りエラーを示す。旧診断ログや旧 render snapshot を現行経路へ代用しない。

tracker snapshot の比較は、timeline scrubber の操作や playback tick のたびに、snapshot sidecar や既存の alignment sidecar の JSONL を再読込しない。ログ選択時に、capture metadata、snapshot sidecar、alignment sidecar、diagnostics log の各ファイルパスと、各ファイルの最終更新時刻・長さをキーにした索引を作成またはキャッシュする。選択時点を変えるときは、この索引から source option、既存の対応付けまたは `latest-before` の比較を生成する。

100メガバイトは上限ではなく、通常のキャプチャーで到達し得るサイズとして扱う。100メガバイト以上の補助ファイルでも、再生更新や位置のドラッグ時に、ファイルサイズへ比例した入出力、JSON 解析、protobuf 解析を発生させない。初回のログ選択時の索引構築には既存の補助 JSONL ファイルを活かし、使用メモリに上限を持つキャッシュによって、同じ状態のファイルの再読込を避ける。

### replay timeline と通常再生

`RUNTIME-HOST-007` 以降の新規キャプチャーでは、`/diagnostics` の再生、早送り、位置のドラッグは `diagnostics-samples.jsonl` の diagnostics sample tick を replay timeline の選択軸にする。時刻軸は `sampleReceivedAt` とし、`Vision Input` と `ibis tracker` は同じ diagnostics sample tick の概要から復元する。外部トラッカーの tracker snapshot はこの選択時点に保存済みの alignment sidecar、または選択時点以前の latest-before snapshot で対応付け、外部トラッカー自身の `TrackedFrame.timestamp` を再生順序には使わない。

通常再生は、統合した replay timeline の全時点を順番に描画しない。再生開始時に、開始時の wall-clock と、selected replay timeline tick の収録時刻 `ReceivedAt` を基準として保持する。表示更新は毎秒30回相当、つまり約33.3 msごとの描画間隔を目標に行い、各更新時に `targetReceivedAt = startTick.ReceivedAt + (currentWallClock - startWallClock)` を計算する。UI は replay timeline から `ReceivedAt <= targetReceivedAt` を満たす最新時点を選択し、そこへ直接追従する。トラッカーの更新が 100 Hz / 200 Hz 相当で存在する場合でも、通常再生では中間時点の表示を省略してよく、wall-clock に対する等倍速の再生位置を優先する。

通常再生で表示を省略した diagnostics sample tick も、timeline scrubber、Field source selector、`Tracker Comparison` から任意に選択できる状態を維持する。外部トラッカーの高頻度な tracker snapshot と alignment record は比較データとして保持するが、それらを新規記録の replay timeline へ別の選択時点として追加しない。

### 再生操作と速度選択の変更履歴

`TRACKER-062` では、`TRACKER-061` の巨大な再生選択ボタンの配置を撤回し、操作部は従来どおり `Play` / `Fast Forward` のアイコンボタンと `Stop` ボタンの配置へ戻す。`等倍速`、`4x`、`16x`、`64x` は再生操作のボタンではなく、速度選択側の小さなタブ、または同等の選択部として並べる。選択欄へ単純に項目を追加するより、ユーザーの「選択肢のタブ」という意図と、`等倍速` と調査用の倍率が独立した選択肢に見える自然さを優先する。ただし、タブは再生位置を操作する行の補助部品として小さく置き、`TRACKER-061` のような巨大な操作ボタンの集合にはしない。数値の等倍ラベルは使わず、表示は必ず `等倍速` とする。

`TRACKER-062` における速度選択と再生操作の対応は、次の通り固定する。`等倍速` は `DiagnosticsPlaybackMode.Play` と、`TRACKER-060` の毎秒30回相当の実時間追従に対応する。`4x` / `16x` / `64x` は `DiagnosticsPlaybackMode.FastForward` と該当倍率に対応し、`TRACKER-059` の時点を間引かない挙動を維持する。この段階では、再生ボタンを押すと `等倍速` を選択して再生を開始する。早送りボタンは選択中の早送り倍率で開始し、現在の選択が `等倍速` の場合は既定の早送り倍率へ切り替えて開始する。

動作中のモードは、対応する再生・早送りの操作部が停止ボタンへ入れ替わるか、同じ位置の停止ボタンで止める構成とし、速度タブ自体を停止操作に変えない。停止、末尾到達時の先頭戻り、モード切り替え、速度切り替えでは、古い更新要求を破棄する保護を通常再生・早送りの両方で維持する。旧モードまたは旧倍率で待機していた更新要求が選択位置を進めないことを契約にする。保存済みの第2版の対応付け、timeline scrubber、Field source selector、`Tracker Comparison` 領域、`Tracker.CaptureReplay` による任意時点の比較経路は変更しない。

`TRACKER-063` では、上記の `TRACKER-062` のボタン配置を維持したまま、再生ボタンの意味を「現在選択中の速度で再生開始」に補正する。選択中の速度が `等倍速` なら `DiagnosticsPlaybackMode.Play`、早送り倍率なら再生ボタンでも `DiagnosticsPlaybackMode.FastForward` とその倍率で開始する。これにより、早送り速度の選択中に再生ボタンを押しても、選択速度を `等倍速` へ戻さない。

早送りボタンは早送りを明示する操作部として維持し、選択中の速度が早送り倍率なら同じ倍率で開始する。`等倍速` の選択中なら既定の早送り倍率へ切り替えて `FastForward` を開始する。動作中モードの停止ボタンへの入れ替え、末尾到達時の先頭戻り、モード・速度切り替え後の古い更新要求の破棄は、`TRACKER-062` と同じ契約とする。有効な更新要求かどうかの判断では、モードと倍率の両方を照合する。

速度選択 UI は巨大な操作ボタンの集合へ戻さず、再生位置を操作する行の小さな部品として扱う。最小形は、`等倍速` タブと `早送り倍率` の数値入力を同じ速度選択領域へ置く。`4x` / `16x` / `64x` は固定の選択肢一覧ではなく、数値入力へあらかじめ決めた倍率を入れる小さなボタンとして残してよい。表示名は `等倍速` または現在の早送り倍率の `${multiplier}x` とし、数値の等倍ラベル `1x` は使わない。

早送り倍率は固定の `[4, 16, 64]` のいずれかへ丸めず、UI と状態の契約で定める範囲の上下限に制限する。初期範囲は `2x` 以上 `1024x` 以下を目安にし、範囲外の入力は最寄りの有効値へ制限する。既定の早送り倍率は従来の `16x` を維持する。

64倍超の実効速度は、早送りで時点を間引かず、再生時点を 1 つずつ進める `TRACKER-059` の契約を維持したうえで、タイマー間隔を `max(FastForwardTimerFloor, normalizedTimelineDelta / fastMultiplier)` として計算する。現行の `FastForwardMinimumInterval = 30ms` を固定下限として残すと、`64x` 以上が同じ 30 ms 間隔へ丸められ、64倍超の可変倍率が実効速度へ反映されない。

`TRACKER-063` では `30ms` の下限を早送りの実効速度の上限として使わず、待機なしで処理を繰り返すことを避けるためのタイマー間隔の小さな下限値、例えば `1ms` 程度へ分離する。`MinimumPlaybackInterval` は時刻差が 0 以下の場合の保護には使ってよいが、早送り倍率を適用した後の間隔を 30 ms へ再拡大してはならない。非常に密な時系列では、タイマー下限によって高速化が頭打ちになる可能性は許容する。ただし、少なくとも代表的な 1.6 秒の時刻差などでは、`64x` より `128x` / `256x` の間隔が短くなり、実効速度が上がることを固定する。

### 異なる更新周期の保持と対応記録

診断標本を含む複数ファイルの再生位置は diagnostics sample tick で進む。`Vision Input` と `ibis tracker` は各 diagnostics sample tick に保存された未加工入力・追跡結果の概要を使い、ER-FORCE のように外部トラッカーがより高頻度でも、replay timeline の選択軸は diagnostics sample tick を維持する。外部トラッカーは選択中の diagnostics sample tick に対応する保存済みの alignment sidecar、またはその時点以前の latest-before snapshot を描画・比較へ使う。

既存の alignment sidecar がある場合は、外部トラッカーを含む tracker source snapshot を診断側の選択時点へ対応付ける補助索引として読む。現行ホストで新たに生成する契約ではない。高頻度な外部トラッカーの各 tracker snapshot は失わず保存するが、新規記録の replay timeline の選択軸は diagnostics sample sidecar とし、`Vision Input` / `ibis tracker` を render snapshot から復元するためには使わない。

既存の対応記録の保存形式は `tracker-snapshot-alignment.jsonl` の第2版の仕様とする。以下は既存記録の読み取りと部品の契約であり、現行ホストの生成要件ではない。別の補助ファイルは、capture metadata、状態、読み取り処理、手動検証の分岐が増え、性能面でも不利なため作らない。互換性は `TRACKER-059` の非要件とし、第1版の読み取りによる代用、省略可能な項目による代用、旧位置引数のコンストラクターを維持するための分岐は入れない。

第2版の記録は、`replayTimelineIndex`、`replayTimelineReceivedAt`、`replayTimelineKind`、`diagnosticsLineNumber?`、`renderFrameNumber?`、`renderReceivedAt?`、`renderMatchRule`、`sourceKey`、`sourceRole`、`sourceLabel`、`remoteEndpoint`、`trackerSnapshotRecordIndex?`、`trackerSnapshotReceivedAt?`、`receivedAtDeltaTicks`、`status` を明示的な項目として持つ。読み取り処理はログを開くときに第2版の JSONL を 1 回だけ読み、再生時点の配列、表示元識別子の索引、基準時点以前の最新描画を探す索引、トラッカーの表示元の索引を構築する。

再生処理の出力または診断画面の UI 表示では、少なくとも次を確認できるようにする。

- 自前トラッカーの確定済みの追跡フレームの時刻
- 対応する source identity、source role、source label
- 採用した時刻の対応規則
- 既存の alignment sidecar がある場合はその対応規則、従来の複数ファイル記録の候補を使う場合は `latest-before` と受信時刻の差
- tracker snapshot の tracked frame number と tracked frame timestamp
- 時刻差
- ボール・ロボット数
- 処理を省略した件数とエラー数
- 元データへの参照または復元状態

外部トラッカーのパケットは状態記録として保持する。新規記録の `/diagnostics` は diagnostics sample sidecar を replay timeline と `Vision Input` / `ibis tracker` の読み取り元にし、tracker packet snapshot の受信時刻から外部トラッカーの比較・フィールド表示元を選ぶ。既存の alignment sidecar は存在する場合だけ利用する。 `Tracker.CaptureReplay` の追跡パケット読み戻しと旧診断行を使う比較は「診断ログ・再生の最新経路と旧形式の表示」に従う。

記録情報、診断標本、追跡パケットの状態記録について、未作成・欠落・空・破損と読み取りエラーを区別する。対応記録の不在は従来の複数ファイル記録では正常であり、同じ表示元の選択時点以前の候補を探す。旧 render snapshot だけで新規経路を正常扱いしない。

## 診断画面の Field source の切り替え

`TRACKER-056` では、`/diagnostics` の下部フィールド表示を、左右それぞれ独立した Field source selector で切り替えられるようにする。既定は左 `Vision Input`、右 `ibis tracker` とする。新規記録では両者を diagnostics sample sidecar の同一 diagnostics sample tick から復元し、tracker packet snapshot に `own` の記録がなくても表示できる。旧 render snapshot だけの記録は旧形式または機能制限付きとして扱う。Field source selector は左右のフィールド表示の見出し行に置き、`Tracker Comparison` の折りたたみ中も使える状態を維持する。左右の選択はページ状態として保持し、ログ変更時だけ既定へ戻し、timeline scrubber や再生時点の変更では維持する。

Field source selector は、`Tracker Comparison` 領域内ではなく左右のフィールド表示の見出し行に置く。`Tracker Comparison` 領域は、その見出し行にある切り替えボタンで折りたためるようにし、折りたたみ中も左右の選択欄とフィールド描画は使える状態を維持する。比較領域の折りたたみ状態と左右の表示元選択は、`Diagnostics.razor.cs` のページ状態として保持し、URLクエリ、`sessionStorage`、`localStorage`には保存しない。ログファイルの変更時は左を `Vision Input`、右を自前トラッカーの出力へ戻し、timeline scrubber の操作や playback tick では選択状態を維持する。再読み込み時はページ状態を保持してよいが、選択した source option が新しい表示状態に存在しない場合は既定へ戻す。

Field source の選択肢は次の通りとする。

- `Vision Input`: 新規記録では選択中の diagnostics sample tick に保存された未加工入力の概要から描画する仮想的な表示元。diagnostics sample sidecar がない旧形式では、新規経路へ render snapshot を代用しない。
- `ibis tracker`: 新規記録では選択中の diagnostics sample tick に保存された追跡結果の概要から描画する仮想的な表示元。分類は `own` に相当するが、tracker packet snapshot に `own` の記録がなくても diagnostics sample sidecar から表示できる。
- `External`: 分類が `external` の表示元を集約した代表スナップショットを描画する。選択時点に対応する既存の記録がなければ `latest-before` を使う。
- `Unknown`: 分類が `unknown` の表示元を集約した代表スナップショットを、`External` と同じ時刻選択の規則で描画する。
- source label: snapshot sidecar 内の正規化済みの source label と完全一致するスナップショット群から、同じ時刻選択の規則で代表を描画する。対応記録を新たに生成しない。

`All` は Field source には使わない。複数の表示元のうち何を描くかが曖昧であり、既存の比較用絞り込みにある「自前以外を優先する」規則をフィールドへ持ち込むと、既定表示や左右比較の根拠が不明確になるためである。`All` は `Tracker Comparison` 領域の数値比較の絞り込みにだけ残す。

トラッカーを表示元とするフィールド描画データは、`TrackerDiagnosticsComparisonViewStateReader` のキャッシュ済み索引、または `TRACKER-059` で置き換える `TrackerDiagnosticsReplayTimelineIndex` 相当の UI に依存しない状態表現から作る。`TRACKER-059` 以降の `Load` は、selected replay timeline tick、比較の絞り込み、左右 Field source 選択を受け取り、既存の `SelectedEntryComparison` 相当の比較結果に加えて、左右の `TrackerDiagnosticsFieldSourceFrame` を返せるようにする。この型は少なくとも次を持つ。

- フィールドの側: 左または右
- 選択中の表示元の種類: `VisionInput` / `IbisOwn` / `External` / `Unknown` / `SourceLabel`
- 状態: 準備済み、診断記録なし、diagnostics sample sidecar 利用不可、`tracker-packet-snapshots.jsonl` 利用不可、旧形式の読み取り時の自前トラッカーの比較基準なし、比較候補のスナップショットなし、描画対象なし、エラー
- source role と source label
- 対応規則: 従来の複数ファイル記録は `latest-before`、既存の対応記録を使う場合は `saved-session-alignment`。旧形式では既存の読み取り規則を使う。
- 自前トラッカーの比較基準時刻（ns）
- 診断記録の時刻と、記録開始からの相対受信時間
- 選択した tracker snapshot の tracked frame number、tracked frame timestamp（ns）、受信時刻の差
- 対応付けに使った source key
- 元データを復元できたかを示すフラグ
- `TrackerPacketSnapshotSemanticSummary`、または同等のボール・ロボットの位置を表す描画用データ

新規記録では、`Vision Input` と `ibis tracker` は selected replay timeline tick に対応する diagnostics sample tick の採取記録から直接解決する。`External` / `Unknown` / source label は、同じ選択時点に保存済みの alignment sidecar の対応記録があればその tracker snapshot を使い、なければ選択時点以前の同じ表示元の latest-before snapshot を使う。フィールドと比較領域で別々の規則によって外部トラッカーを選ばないよう共通の索引を使う。diagnostics sample sidecar がない旧形式で近傍選択を許可する場合だけ、推定であることを明示して既存の時刻比較を使い、新規経路へ render snapshot を代用しない。

`TRACKER-055` のキャッシュと索引の経路を維持するため、timeline scrubber の操作、playback tick、Field source selector の変更で、snapshot sidecar や alignment sidecar の JSONL 全体を再読込しない。索引構築は、diagnostics log、capture metadata、snapshot sidecar、alignment sidecar の各ファイルパス、最終更新時刻、長さをキーにした既存のキャッシュ経路へ統合する。フィールド用には元データ全体ではなく、描画に必要な概要情報または最小限の描画用データだけを索引に保持する。通常の書き込み処理が作る記録では `SemanticSummary` を使い、古い記録などで概要情報がない場合だけ、索引構築時に元データから復元する。統合した replay timeline もログ選択時の索引構築で作成し、更新や位置のドラッグごとに補助ファイルを全件再読込しない。

ただし、`TRACKER-059` は性能第一とし、既存の `TrackerDiagnosticsComparisonViewStateReader`、対応付けの読み取り処理、選択中の診断記録を前提とする状態表現が、統合した replay timeline の性能を制限する場合は温存しない。必要なら `TrackerDiagnosticsReplayTimelineIndex` 相当の UI やファイルの入出力から独立した索引を主経路にし、既存の読み取り処理は削除するか、必要最小限の接続処理へ縮小する。判断基準は、ログを開くときに一度だけ構築し、再生・早送り・位置のドラッグ・表示元変更では、補助ファイルの再読込なしで探索量を制限して参照できるかどうかとする。

フィールド描画はすべて `VisionFieldCanvas` を使う。新規記録の `Vision Input` / `ibis tracker` のボール・ロボットは diagnostics sample sidecar の概要から復元する。フィールド形状は `DiagnosticsRawGeometryLoader` がキャプチャー本体から読み込んだ形状を選択時刻で参照する。ない場合は既存の描画記録にある形状を使えるが、旧描画記録を生成する要件ではない。外部トラッカーのボール・ロボットは `TrackerPacketSnapshotSemanticSummary` から `SSL_DetectionBall` と黄色・青色チーム別の `SSL_DetectionRobot` へ変換する。チームを黄色・青色と判定できないロボットは無理に描画せず、状態や概要で描画対象が欠落し得ることを示す。

欠落・空・エラー時もフィールド表示領域は消さず、空の `VisionFieldCanvas` または同等の空表示を出し、見出し付近に状態を示す。従来の複数ファイル記録では診断標本と追跡パケットの状態記録の未作成・欠落・空・破損、比較候補なし、描画対象なしを区別する。対応記録がないことだけでは比較候補なしとしない。旧 render snapshot の有無を診断標本の正常性の代用にしない。

`TRACKER-057` の重ね表示は `TRACKER-056` の対象外とする。ただし `TrackerDiagnosticsFieldSourceFrame` は単一表示元の描画入力として独立させ、後続で複数の `TrackerDiagnosticsFieldSourceFrame` を同じ `VisionFieldCanvas` 相当の重ね描画処理へ渡せる最小限の状態表現として再利用する。`TRACKER-056` では重ね合わせ、色分け、凡例、表示・非表示の切り替えは実装しない。

対象を絞ったテストでは、少なくとも次を固定する。

- 新規記録の replay timeline は diagnostics sample tick を選択単位にする。例えば diagnostics sample tick が 0 ms / 100 ms、ER-FORCE の tracker snapshot が 0 / 20 / 40 / 60 / 80 / 100 ms の場合、再生位置は 0 ms / 100 ms とし、ER-FORCE の中間の tracker snapshot は 外部トラッカーの比較候補として保持する。
- 従来の複数ファイル記録では対応記録がない状態でも、選択時点以前の同じ表示元の最新受信を選ぶ。未来の状態で代用しない。既存の対応記録がある場合の読み取り試験とは分ける。
- ER-FORCE の `TrackedFrame.timestamp` を自前トラッカーと重ならない値にしても、replay timeline の順序と描画内容の保持は `ReceivedAt` または記録開始からの相対受信時間で決まる。
- `/diagnostics` の再生・早送り・位置のドラッグは diagnostics sample tick の時系列を使い、`Vision Input` / `ibis tracker` は選択中の採取記録から復元する。外部トラッカーは追跡パケットの状態記録から選択し、既存の対応記録があれば優先する。
- 等倍速の `Play` は毎秒30回相当の表示更新で、開始時の wall-clock と開始時点の `ReceivedAt` から目標の収録時刻を計算し、その時刻以下の最新再生時点へ追従する。200 Hz の更新を持つテストデータでは、開始から 1 秒後に約 30 回分だけ進んだ逐次更新位置ではなく、wall-clock で 1 秒相当の時点へ進むことを固定する。
- 通常再生で表示を省略した diagnostics sample tick も、timeline scrubber、Field source selector、比較から選択できることを固定する。外部トラッカーの高頻度な tracker snapshot は比較候補として保持し、再生位置を外部側の時刻へ動かさない。
- 早送りは通常再生専用の実時間追従へ巻き込まず、既存の調査用の収録時刻差を倍率で割る挙動を維持する。
- 再生操作は `Play` / `Fast Forward` のアイコンボタンと `Stop` ボタンの従来配置を持ち、`等倍速` / `4x` / `16x` / `64x` を巨大な操作ボタンとして描画しないことを固定する。
- 速度選択は小さなタブ、または同等の選択部として `等倍速`、`4x`、`16x`、`64x` を並べ、数値の等倍ラベルを表示しないことを固定する。
- `等倍速` の選択は `DiagnosticsPlaybackMode.Play` と `TRACKER-060` の毎秒30回相当の実時間追従に対応し、早送り倍率を変更しないことを、UI の状態とコンポーネントの契約で固定する。
- `4x` / `16x` / `64x` の選択は `DiagnosticsPlaybackMode.FastForward` と該当倍率に対応し、`TRACKER-059` の時点を間引かない挙動を維持することを固定する。
- 再生ボタンは現在選択中の速度で開始し、`等倍速` なら通常再生、早送り倍率なら `FastForward` とその倍率で開始することを固定する。早送りボタンは選択中または既定の早送り倍率で `FastForward` を開始することを固定する。
- 動作中のモードは停止ボタンで停止でき、停止・モード切り替え・速度切り替えの後は、待機中の古い更新要求が破棄されることを固定する。
- `TRACKER-063` の速度選択は、`等倍速` タブと可変の `早送り倍率` 入力を小さく並べ、`4x` / `16x` / `64x` はあらかじめ決めた倍率を数値入力へ入れる任意の補助ボタンに留める。状態の契約は固定の選択肢一覧ではなく、範囲の上下限によって64倍超を扱うことを固定する。
- `TRACKER-063` の早送り間隔は、`normalizedTimelineDelta / fastMultiplier` にタイマー間隔の小さな下限値だけを適用する。30 ms の固定下限や固定の選択肢への丸めによって、`128x` / `256x` などが `64x` と同じ実効速度に制限されないことを固定する。
- Field source の選択肢は `Vision Input`、`ibis tracker`、`External`、`Unknown`、source label を持ち、`All` を含めない。
- 既定は左 `Vision Input`、右が自前トラッカーの出力であり、ログ変更時に既定へ戻る。
- selected replay timeline tick と source label / source role から、比較と同じ規則で選んだスナップショットの概要情報が `TrackerDiagnosticsFieldSourceFrame` に返される。
- 従来の複数ファイル記録で対応記録がなくても、受信時刻の索引から同じ表示元の選択時点以前の最新状態が `TrackerDiagnosticsFieldSourceFrame` に返される。
- 外部トラッカーと自前トラッカーのデータ時刻が重ならなくても、従来の複数ファイル記録では受信時刻で比較する。
- 既存の対応記録を持つ入力を用いた読み取り試験では、データ時刻が重ならなくても保存済みの対応から外部スナップショットを選ぶ。現行ホストが対応記録を生成することの証明とはしない。
- 対応付け結果の時間軸検査では、選択時点の受信時刻と選んだ状態の受信時刻との差を確認する。現行の `latest-before` は選択時点以前を条件とし、固定の許容時間幅は要求しない。
- 同じ表示元の選択時点以前の候補がなく、未来の候補だけがある場合は比較候補なしとする。旧形式の推定とは区別する。
- 表示元変更、再生位置のドラッグ、再生更新で補助ファイルや対応付けの全件再読込へ戻らず、`TRACKER-055` の索引キャッシュと、ログ選択時に構築した replay timeline の索引を使う。
- 欠落、空、破損、自前の比較基準なし、比較候補なし、描画対象なしの状態が、フィールド表示用の状態表現に残る。
- `DiagnosticsFieldViewFactory` が、概要情報に含まれるボールと黄色・青色チームのロボットを `VisionFieldCanvas` 用 DTO へ変換する。

## 診断画面のフィールド重ね合わせ表示

`TRACKER-057` では、`TRACKER-056` の左右の Field source selector と `TrackerDiagnosticsFieldSourceFrame` を再利用し、選択中の診断記録に対する 2 つの表示元の重ね表示を追加する。必須ではない要望として扱うため、重ね表示専用の表示元選択を別に追加する実装や、任意個数の表示元を重ねる機能は、この PR の最小実装に含めない。

重ね表示の切り替えは、フィールド表示領域の見出し行へ置く。左右の表示元選択は維持し、表示方式は、`Split` / `Overlay` を選ぶ操作部または同等の二択操作で、フィールド表示領域全体を切り替える。`Split` は現行どおり左右のフィールドを並べ、`Overlay` は同じ左右の選択結果を `Layer A` / `Layer B` として 1 枚のフィールドに重ねる。`Tracker Comparison` 領域の折りたたみ状態とは独立させ、折りたたみ中も表示方式の切り替え、左右の選択欄、重ね表示の凡例と表示・非表示操作を使えるようにする。

重ねる対象は現在の左右のフィールド表示の 2 つの表示元に限定する。既定は左 `Vision Input`、右が自前トラッカーの出力であるため、初期の重ね表示は両者の重ね合わせになる。`External`、`Unknown`、source label は `TRACKER-056` の `TrackerDiagnosticsFieldSourceFrame` を使い、従来の複数ファイル記録では選択時点以前の最新の受信を使い、既存の対応記録があれば優先する。`All` は引き続き使わない。左右が同じ表示元なら 1 層として扱い、凡例に同一の表示元であることを示す。

色分けは表示層の識別用であり、黄色・青色チームの意味を置き換えない。最小仕様では、`Layer A` をシアン系の線と表示名、`Layer B` をマゼンタ系の線と表示名とし、ロボット本体の黄色・青色の塗りは維持する。ボールは層の色の円形の目印または線で区別する。重なりを読めるように、`Layer B` は破線または半透明の線を使う。凡例は重ねたフィールドの近くへ置き、各層の表示名、source role / source label、状態、対応付けの時刻差または推定比較の時刻差、記録件数または描画対象数を最小限表示する。

表示・非表示は凡例内の層ごとのチェックボックスまたは切り替え操作で制御し、既定は両層とも表示とする。この状態は `Diagnostics.razor.cs` のページ状態に保持し、URLクエリ、`sessionStorage`、`localStorage`には保存しない。ログファイルの変更時は両層とも表示へ戻し、再生位置のドラッグ、再生更新、表示元変更では現在の表示・非表示を維持する。片方を非表示にしても、表示元の選択自体は変えない。

描画部品は、既存の `VisionFieldCanvas` を複数表示元の入力へ拡張するのではなく、`Tracker.DebugHost` の診断用の重ね表示コンポーネントを追加する。`VisionFieldCanvas` は raw vision や単一表示元の汎用コンポーネントとして維持する。重ね表示側は `VisionFieldProjection`、`VisionFieldLines`、`VisionRenderOptions`、既存のフィールド形状 DTO を再利用する。層別のマーカーの見た目が必要な場合は、`VisionBallMarker` / `VisionRobotMarker` に任意の `class` と `stroke` の指定を最小限追加するか、重ね表示側で層のマーカーを直接描く。既存の単一表示元の表示、拡大縮小、表示位置の移動、カーソル座標の重ね表示を壊さない範囲に留める。

重ね表示用の状態表現は `TRACKER-056` の `TrackerDiagnosticsFieldSourceFrame` を直接再利用し、`Vision Input` と自前トラッカーの出力も同じ表示層へ変換できる小さな表示用の状態表現を `Diagnostics.razor.cs` または専用の生成処理で作る。トラッカーの層は `TrackerPacketSnapshotSemanticSummary` を `DiagnosticsFieldViewFactory` の変換処理で、ボール・黄色チームのロボット・青色チームのロボットへ変換する。旧描画記録の層は既存の読み取り経路であり、現行の採取記録とは区別する。選択時点以前の最新状態、比較候補なし等の状態判定は、`TrackerDiagnosticsComparisonViewStateReader.LoadFieldSourceFrame(...)` とキャッシュ済み索引を使い、重ね表示専用に補助 JSONL ファイルを再読込しない。

欠落、空、フィールド形状なし、比較候補なしの扱いは `TRACKER-056` と揃える。キャプチャー本体から取得した形状も既存の描画記録の形状もない場合は形状なしとして扱い、追跡パケットの状態記録だけから形状を復元しない。capture metadata なし、補助ファイル未作成・欠落・空・破損、自前の比較基準なし、比較候補なし、描画対象なしは、層の状態として凡例へ示す。他に準備済みの層があれば、その層だけを描画する。両層とも描画不可でも領域は消さず、空のフィールドと状態を表示する。

対象を絞ったテストでは、少なくとも次を固定する。

- 表示方式の状態は `Split` / `Overlay` を持ち、ログファイル変更時に `Split` または既定の方式へ戻す。再生位置のドラッグと再生更新では、表示方式と表示・非表示を維持する。
- 重ねる対象は左右の選択欄の 2 つの表示元であり、専用の表示元一覧や `All` を追加しない。
- 表示層は `Vision Input`、自前トラッカー、`External`、`Unknown`、source label を混在できる。トラッカーの表示元は `TRACKER-056` と同じ `TrackerDiagnosticsFieldSourceFrame`、対応付けの検索、キャッシュ済み索引を使う。
- 補助ファイル利用不可、自前の比較基準なし、比較候補なし、描画対象なし、フィールド形状なしが層の状態として残り、準備済みの層まで消さない。
- 表示・非表示の切り替えは表示元の選択を変えず、非表示の層を重ね描画から除外する。
- コンポーネントまたは生成処理で、Layer A/B の色分け、凡例の表示値、概要情報からボールと黄色・青色それぞれのロボットへの変換を検証する。

実装対象は `TrackerDiagnosticsComparisonUiState`、`TrackerDiagnosticsComparisonViewStateReader`、`Diagnostics.razor` / `.cs` / `.css`、診断用の重ね表示コンポーネント、`DiagnosticsFieldViewFactory`、関連する対象を絞ったテスト、必要なら `Tracker.DebugHost/README.md` に限定する。対象外は、受信処理、スナップショットの書き込み、capture metadata のデータ構造、`Tracker.Core` の追跡アルゴリズム、`Tracker.CaptureReplay` の出力変更、任意個数の表示元の重ね合わせ、設定の永続化とする。

## 受け入れ条件：旧 CaptureOn の複数ファイル形式

以下は本体と複数の補助ファイルに分ける旧 CaptureOn の条件である。現行の手動録画は[単一 MCAP の録画・復元設計](capture-on-recording-design.md)を参照する。

- DC-01：CaptureOn 中に見えている追跡パケットを、自前のパケットも除外せず補助 JSONL ファイルに保存できる。
- DC-02：トラッカーの受信処理は起動時に解決した自前トラッカーの送信先を既定で監視し、`Tracker:Receive:MulticastAddress` / `Port` の指定時は受信処理独自の受信先を監視できる。
- DC-03：旧 CaptureOn を使用していた当時のホストでは、キャプチャー本体、記録情報、診断標本、受信した追跡パケットの状態記録が、一つの記録単位の保存先にまとまる。録画を開始し直すと別フォルダに分かれる。この旧経路の必須生成物は前述の記録に限る。
- DC-04：記録情報から保存先と各記録への相対パスを辿れる。参照情報と実ファイルの存在を区別し、旧形式の参照があっても生成済みとは扱わない。
- DC-05：Capture Off から再度記録を開始するときに、session folder とスナップショットの書き込み処理が切り替わり、前のフォルダへ追記しない。
- DC-06：他のトラッカーが存在しない新規記録でも diagnostics sample sidecar を作成でき、`Vision Input` / `ibis tracker` を同じ diagnostics sample tick から再生できる。旧 render snapshot だけの記録は機能制限付きの旧形式として扱う。
- DC-07：旧診断ログ・旧 render snapshot の補助ファイルは現行の比較再生へ代用しない。diagnostics sample sidecar がある最新経路では `Vision Input` / `ibis tracker` を diagnostics sample tick の採取記録から復元し、tracker snapshot の記録がある場合は外部トラッカーの比較情報を追加する。既存の alignment sidecar があれば優先するが、新規生成を必須としない。
- DC-08：外部トラッカーの状態記録を `Tracker.CaptureReplay` の CLI 出力で読み戻し、`/diagnostics` の `Tracker Comparison` 領域と再生機能で選択時点の比較を表示できる。CLI の旧診断行を基準とする比較は、従来の複数ファイル記録の要件外とする。
- DC-09：`/diagnostics` の左右のフィールド表示で `Vision Input`、`ibis tracker`、`External`、`Unknown`、source label を選択でき、既定は左 `Vision Input`、右 `ibis tracker` とする。新規記録の既定2表示元は diagnostics sample sidecar の同一 diagnostics sample tick から復元される。
- DC-10：`Tracker Comparison` 領域を折りたたんでも、Field source selector とフィールド描画を使える。
- DC-11：`/diagnostics` の重ね表示方式で、左右の選択欄の2つの表示元を同じフィールドへ重ね、層ごとの色分け、凡例、表示・非表示を確認できる。
- DC-12：外部トラッカーが diagnostics sample tick より高頻度でも、診断標本を含む複数ファイルの再生位置は diagnostics sample tick で進む。外部トラッカーは選択中の diagnostics sample tick に対応する alignment sidecar、または選択時点以前の latest-before snapshot として表示・比較する。
- DC-13：等倍速の `Play` は毎秒30回相当の表示更新で、wall-clock の経過時間に対応する最新の replay timeline tick へ追従し、高頻度な更新を全件逐次描画して遅れ続けない。
- DC-14：再生 UI は再生・早送り・停止の従来のボタン配置を持ち、速度選択側に `等倍速`、`4x`、`16x`、`64x` の小さなタブを表示する。
- DC-15：従来形式の診断標本と追跡パケットの状態記録から、選択時点以前の同じ表示元の最新状態を選べる。既存の対応記録がある場合の読み取りと、対応記録を直接書く旧形式用部品の契約は別であり、この受け入れ条件は既存記録の読み取りと旧形式用部品の契約を対象とする。
- DC-16：再生位置のドラッグ、再生更新、表示元変更で、追跡パケットや対応付けの補助 JSONL ファイル全体を再読込しない。

## テスト内容：旧 CaptureOn の複数ファイル形式

以下の表は旧 CaptureOn の補助ファイルを使う経路と、当時の診断 MCAP 閲覧の試験・計画を示す。現行の手動録画は[単一 MCAP の録画・復元設計](capture-on-recording-design.md)を参照する。

| 条件 | テスト | 期待結果 |
| --- | --- | --- |
| 完成 MCAP の閲覧 | `TrackerDiagnosticsMcapReaderTests` | 完成ファイルからログ表示、途中ファイルは対象外 |
| 記録の選択時点 | `TrackerDiagnosticsReplayTimelineIndexTests` | 選択時点の索引を参照 |
| 比較の読み取り | `TrackerDiagnosticsComparisonViewStateTests`、`CaptureReplayTests` | 保存された対応を使用し、欠落時に制限を示す |
| 一覧の部分障害 | `TrackerDiagnosticsMcapReaderTests` | MCAP または CaptureOn の列挙障害を警告し、他の保存元を選択可能 |
| 採取時点の独立 | `RuntimeHostDiagnosticsSampleBoundaryContractTests` | 追跡結果の確定が進まなくても採取時点を保持。旧描画記録のみでは新方式の復元を行わない |
| 読み取り失敗 | 試験計画：選択した MCAP を読み取り不能にする | エラー情報を表示し、成功とは扱わない |

記録・再生の受け入れ条件と対応する試験を示す。試験計画は未実施の内容である。

| 条件 | 既存試験・計画 | 期待結果 |
| --- | --- | --- |
| DC-01 | `TrackerCaptureOnSessionSnapshotContractTests`、試験計画：自前と外部の受信パケットを記録 | 両者の追跡記録を保存 |
| DC-02 | 試験計画：送信先を変えずに受信先の上書き有無を比較 | 既定と指定受信先で受信 |
| DC-03、DC-04 | `TrackerCaptureOnSessionSnapshotContractTests.CaptureOnSession_MetadataListsRelativePathsUnderOneSessionFolder` | 生パケット、記録情報、診断記録、描画記録の存在と相対パスを検査。ただし後二者は `TrackerCoordinatorTestFactory.CaptureArtifactObserver` が試験用に生成。追跡記録と対応記録は相対パスと記録情報上の未作成・記録数0を検査するだけ |
| DC-03、DC-04 | `VisionPacketCaptureTests.Capture_WhenEnabled_WritesDiagnosticsSampleSidecarMetadataAndRecords` | 診断標本の保存、記録情報の相対パス、作成状態、記録数2を検査 |
| DC-03、DC-04、DC-15 | `TrackerCaptureOnSessionSnapshotContractTests.TrackerSnapshotAlignmentWriter_WritesSeparateSidecarAndMetadata` | 部品への直接入力で追跡記録と対応記録の存在と相対パスを検査し、対応記録の件数と外部追跡との対応を確認。当時のホストでの生成を確認する試験ではない |
| DC-03、DC-04 | 旧形式の未実施試験計画：当時のホストで CaptureOn を有効にして視覚と追跡の入力を与える | 本体、記録情報、診断標本、追跡パケットの状態記録が同じ保存先に生成され、記録情報から辿れる。旧診断ログ、描画記録、対応記録の生成は対象外 |
| DC-05 | `TrackerCaptureOnSessionSnapshotContractTests.CaptureOnSession_ReenabledCaptureCreatesDifferentSessionFolder` | 生パケットの記録を停止・再開すると、異なる二つの保存先が作られる |
| DC-05 | `TrackerLiveExternalTrackerReceiverTddTests.CaptureOnOffReOn_LiveTrackerConnection_WritesDifferentSessionsToDifferentFolders` | 外部追跡の記録を停止・再開すると別の保存先へ切り替わり、停止中の5402は保存せず5401と5403を別々に保存 |
| DC-06、DC-07 | `VisionPacketCaptureTests`、`RuntimeHostDiagnosticsSampleBoundaryContractTests` | 採取時点で復元し、旧描画記録のみでは代用しない |
| DC-08 | `CaptureReplayTests`、`TrackerDiagnosticsComparisonViewStateTests` | CLI の追跡記録読み戻しと診断画面の比較 |
| DC-09 | `TrackerDiagnosticsComparisonViewStateTests`、`RuntimeHostDiagnosticsSampleBoundaryContractTests` | 選択肢と同一採取時点の復元 |
| DC-10 | `TrackerDiagnosticsComparisonViewStateTests`、試験計画：比較領域を折りたたむ | 左右の選択と描画を維持 |
| DC-11 | `TrackerDiagnosticsComparisonViewStateTests`、`DiagnosticsFieldViewFactoryTests`、試験計画：画面で2層の色と凡例を確認 | 2層の表示・非表示を確認 |
| DC-12 | `RuntimeHostDiagnosticsSampleBoundaryContractTests`、`TrackerDiagnosticsComparisonViewStateTests` | 外部追跡の周期と独立した採取時点、未来の候補を使わない |
| DC-13 | `DiagnosticsPlaybackStateTests`、試験計画：高頻度記録の等倍再生を計測 | 約毎秒30回の更新で実時間に追従 |
| DC-14 | `DiagnosticsPlaybackStateTests` | 操作ボタンと速度選択を分離 |
| DC-15 | `TrackerDiagnosticsComparisonViewStateTests.LoadFieldSourceFrame_WithSavedAlignment_UsesExternalSnapshotWhenDataTimestampRangesDoNotOverlap` | 保存済み対応を持つ記録の読み取り |
| DC-15 | `TrackerDiagnosticsComparisonViewStateTests.LoadFieldSourceFrame_WithSelectedReplayTimelineWithoutAlignment_UsesLatestBeforeSnapshotByReceivedAt` | 対応記録なし。選択時点40 ms、同じ表示元の受信0 msと20 msから20 msの状態3101を選ぶ |
| DC-15 | `TrackerDiagnosticsComparisonViewStateTests.Load_WithSelectedReplayTimeline_WhenOnlyFutureSourceSnapshotExists_ReturnsMissingWithoutFutureFallback` | 対応記録あり。選択時点40 ms、指定表示元の受信は60 msのみ。未来の候補を使わず `NoCandidateSnapshot` / `CandidateMissing` を返す |
| DC-15 | 旧形式の未実施試験計画：当時のホストが生成した診断標本と追跡パケットの状態記録を読み戻す | 同じ表示元の選択時点以前の最新状態を選ぶ。対応記録は生成しない |
| DC-16 | `TrackerDiagnosticsComparisonViewStateTests` | 同じ記録を選択中は索引を再利用 |
