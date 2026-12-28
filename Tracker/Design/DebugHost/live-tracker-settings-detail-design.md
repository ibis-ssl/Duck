# 実行中の追跡設定調整 詳細設計

## 目的

課題 #13 では、追跡設定の設計値、起動時解決値、画面の未適用値、適用済みの実効値を区別する。追跡計算は RuntimeHost[^1] が担当し、[DebugHost](../../Tracker.DebugHost/README.md)[^2] は受信・表示・比較・再生を担当する。計算元の設定を変更する画面と、その認可の方式は未決である。

本書の前半は課題 #13 の現行実装範囲を示す。後半は課題 #172 で作成した、DebugHost 内の旧自前追跡構成に対する設計案を残す。旧案の図や操作例は現行画面の仕様や実装済み機能を表さない。

### 旧構成の参照版

| 対象の版 | 当時の Tracked 画面でできること |
| --- | --- |
| [当時の本体 `2cad0838`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/README.md#L75-L84) | 定義済みの設定を切り替える。以下のボール値の編集は含まない。 |
| [当時の録画排他案 #376](https://github.com/ibis-ssl/Duck/blob/d4ffa021840841998c073fbcc9c3abaeaa5bd880/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L39-L51) | 設定切り替えを録画開始受付から最終保存まで拒否する候補。API は既にある HTTP 409 を返す。 |
| [当時の編集案 #379 `0ccfab21`](https://github.com/ibis-ssl/Duck/blob/0ccfab219f72b075c1aa3a114c3e9dc4d3787355/Tracker/Tracker.DebugHost/Components/Vision/BallVisibilityEditor.razor) | 採用すれば、ボールの出力下限と半減期を編集できる。 |
| [当時の子 #384 `4b88e811`](https://github.com/ibis-ssl/Duck/blob/4b88e811cc428ed942961f4634d07cb9d4534176/Tracker/Tracker.DebugHost/README.md#L90-L101) | #379 に加えて予測ノイズと観測ノイズも編集できる候補。ロボットの編集と全項目の復元は含まない。 |

## 現行の追跡処理で効く設定

現行の製品は [ER-Force の周期世界](../RuntimeHost/tracker-publication-modes.md)[^3] を使う。旧案の8項目は設定値として読み取れても、現行の追跡計算では使われない。旧方式を復活させず、実際に出力を変えられる設定と区別する。

| 旧設定項目 | ロボット | ボール |
| --- | --- | --- |
| `ProcessNoise`（予測雑音） | 未接続 | 未接続 |
| `MeasurementNoise`（観測雑音） | 未接続 | 未接続 |
| `VisibilityHalfLifeSeconds`（可視度の半減期） | 未接続 | 未接続 |
| `OutputVisibilityThreshold`（出力下限） | 未接続 | 未接続 |

| 現行の球の物理係数 `ErForceBallModel` | 通常の設定値（`default`、`fast`） | 模擬試合用（`sim`） | 現在の変更範囲 |
| --- | ---: | ---: | --- |
| `RollingDeceleration`（地上減速度、m/s²） | 0.26 | 0.35 | 起動時と実行中の内部適用 |
| `XyDamping`（水平反発後の速度倍率） | 0.69 | 0.71 | 起動時の設定のみ |
| `ZDamping`（垂直反発後の速度倍率） | 0.43 | 0.57 | 起動時の設定のみ |

[設定値の解決](https://github.com/ibis-ssl/Duck/blob/5d01e16d1d68d71ee3991fcf36e4665a22ded6fa/Tracker/Tracker.RuntimeHost/RuntimeTrackerConfigurationResolver.cs) と [選択世界への適用](https://github.com/ibis-ssl/Duck/blob/5d01e16d1d68d71ee3991fcf36e4665a22ded6fa/Tracker/Tracker.Core/Engine/TrackerEngine/SelectedWorld.cs) で、3係数を渡す。反発後の速度倍率を実行中に変更する場合は、既存の飛行履歴と着地条件の扱いを決める必要がある。観測領域、初期化の寸法閾値、配信周期、通信設定は別の設定として扱う。

固定版 `5d01e16` の比較では、同じ入力・周期・選択世界で旧8項目を一つずつ変えた。各条件の設定が解決済みの値に反映されたことを確認した上で、時刻と連番を含む公式パケット 2,000 件を比較し、2,000 件すべてでバイトが一致した。対照として地上減速度だけを 0.26 から 0.8 m/s² に変えると、250 件中 236 件の出力が変わった。配信前の確定値を比較した試験であり、実際の通信や反発後の速度倍率の変更は未検証である。

## 現行の実装範囲

| 実装した単位 | 現在できること |
| --- | --- |
| 設計値と起動値 | 起動時に選択した設定で、YAML の設計値と上書き後の起動値を分けて保持する。不正な設計値は未取得とする。 |
| 地上減速度の適用 | 観測前は初期値に反映し、観測後は既存の周期で有効にする。受信準備前、停止中、または試合録画先を指定した実行では変更を拒否する。 |
| 変更記録と反映の根拠 | 適用前の変更意図 B と、追跡処理が返した結果 D を別々に保存する。適用 C は追跡処理で一度だけ実行する。 |
| 履歴 | 保存順で反映確認済みの実変更と反映未確認を読み戻す。起動による履歴の追加はしない。 |
| 二つの復元 | 地上減速度を設計値に戻す操作と、確認済みの変更を操作IDで指定して元の値に戻す操作を区別する。同値の操作では履歴を増やさない。 |

ここまでの内部処理は [設定変更履歴と復元の実装範囲](live-tracker-settings-history-design.md#現行の実装範囲) に示す。既定起動から操作する入口、画面、実行中の設定切り替えは未実装である。認可、直前値復元で次の復元元を自動選択する順序、起動をまたぐ復元、保存先と保持上限も未決である。

## 旧構成で効いた設定

以下は #172 設計当時の追跡方式の記録である。現行の ER-Force 周期世界の編集対象を表さない。

| 対象 | 当時の処理 | 当時の画面への反映条件 |
| --- | --- | --- |
| ボールの予測雑音、観測雑音、可視度の半減期、出力下限 | [設定値を解決](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L49-L80)し、[予測と減衰](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L151-L184)、[観測の不確かさ](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L116-L124)、[出力判定](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L110-L125)に使う。 | 最初に編集を有効にする候補。 |
| ロボットの予測雑音、観測雑音、可視度の半減期 | [当時の方式](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTrackingSession.cs#L13-L30)はこの3値を読まない。 | 値が保存されていても編集不可。 |
| ロボットの出力下限 | [出力時の可視度は常に1](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTrackingSession.cs#L103-L109)。[出力判定](https://github.com/ibis-ssl/Duck/blob/6416caeae7160c7f7f7997a7b899876108bc21ee/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTrackingSession.cs#L144-L152)は下限以上を通すため、下限を0から1のどこに変えても結果は変わらない。 | この判定だけでは編集を有効にしない。 |

効かない値だけの変更で追跡を初期化してはならない。旧案ではロボットの4項目について、出力の違いを確認できるまで編集対象にしない条件を設けていた。現行の選択世界では旧8項目とも追跡計算に接続していない。

## 実装方針

以下の図・表・操作例・受け入れ条件は #172 の旧構成案である。DebugHost 内で追跡計算を行う前提や旧8項目、画面・API の接続案を当時の記録として残す。現行の内部処理は上の[実装範囲](#現行の実装範囲)を参照する。

Tracked 画面で操作者が送る変更と、既存 API で呼び出し元が送る設定名は、**S 設定要求受付**に入る。既存 CaptureOn の記録開始要求は **G 受付判定**で設定変更と順序付ける。変更を認めたときは **A 設定反映**から自前追跡へ、記録開始を認めたときは **R 記録中の排他**を開始し、既存の DebugHost CaptureOn 経路をそのまま使う。

### 全体の変更位置

![画面・API の設定変更と録画開始が共通の受付判定で分かれ、追跡・表示または記録へ届く経路](live-tracker-settings-overview.dio.svg)

主図は提案全体を示す。上段の要求元から下へ読む。設定変更と記録開始が G で分かれ、それぞれの出力へ進む。青は今回の設計が扱う責務、灰は既存の経路。実線の矢印は要求・値・データ、破線の矢印は画面への応答を示す。点線枠は G 受付判定から詳細への参照を示す。主図の各責務は、次の詳細の入力と出力に対応する。

| 主図の処理 | 入力 | 次に渡すもの・詳細 |
| --- | --- | --- |
| S 設定要求受付 | [画面の操作](#操作の入口)、既存 API の設定名 | 設定要求を G へ渡す。[当時の呼び出し順](#詳細手順) |
| G 受付判定 | 設定要求または記録開始要求 | [画面の受付条件](#画面要求の受付条件)、[画面間の競合](#待ち処理中の競合判定)、[記録開始の条件](#記録中の排他)を確認する。変更要求は[反映直前にも記録状態を確認](#設定切り替えの判定)する。 |
| [画面と既存 API の調停](#既存-api-と画面要求の調停) | G 受付判定で記録外の API と画面要求が競合する場合 | 先に受け付けた要求を保持し、後着を拒否する |
| A 設定反映 | G を通った変更要求 | [選択設定と実効値の比較](#設定切り替えの判定)を経て追跡に反映し、画面への適用結果を返す |
| R 記録中の排他 | G で成立した記録開始と、その時点の適用済み設定 | 既存の DebugHost CaptureOn 経路中は設定変更を拒否し、終了確認まで適用済み設定を維持する |

### 自前追跡から表示・配信へ

[主図の A 設定反映](#全体の変更位置)から受け取る適用済み設定と、受信処理から届くカメラ観測が自前追跡の入力になる。

![適用済み設定とカメラ観測を入力する自前追跡、表示用の状態合成から画面表示・記録への受け渡しと UDP 配信](live-tracker-settings-vision.dio.svg)

| 処理名 | 担当クラス・関数 | 短い説明 |
| --- | --- | --- |
| 受信・復号 | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L65) | 受信データを記録処理と復号処理へ渡す。 |
| 受信・復号 | [`VisionReceiverService.DecodeDatagram`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L154) | 復号した観測を保持し、自前追跡にも渡せる形で返す。 |
| 受信データ記録／CaptureOn | [`VisionPacketCaptureWriter.Capture`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.DebugHost/Vision/VisionPacketCaptureWriter.cs#L33) | 受信したバイト列を既存の記録処理へ渡す。 |
| raw Vision 保持 | [`VisionPacketStore.StorePacket`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.DebugHost/Vision/VisionPacketStore.cs#L56) | 復号した観測を保持する。 |
| 自前追跡 | [`TrackerCoordinator.ProcessPacket`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L51) | 自前追跡が有効なときに観測を処理する。 |
| 自前追跡結果の保持 | [`TrackedSnapshotStore.UpdateLatestFrame`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.Core/Runtime/TrackedSnapshotStore.cs#L44) | 確定した最新の追跡結果を保持する。 |
| 追跡結果の UDP 配信 | [`UdpTrackerPacketPublisher.Publish`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L70) | 出力が有効なときに追跡結果を送る。 |
| 比較用受信 | [`TrackerConnectionLibReceiverHostedService.ProcessDecodedPacket`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.DebugHost/Tracking/TrackerConnectionLibReceiverHostedService.cs#L60) | 復号した外部追跡結果を比較用に渡す。 |
| 外部追跡結果の保持 | [`ExternalTrackerSnapshotStore.CaptureTrackerUpdate`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.DebugHost/Tracking/ExternalTrackerSnapshotStore.cs#L52) | 比較用の最新状態を保持する。 |
| 表示用の状態を合成 | [`VisionLiveDisplaySnapshotProvider.CaptureRenderTickSnapshot`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.DebugHost/Vision/VisionLiveDisplaySnapshotProvider.cs#L36) | 観測と自前・外部の追跡結果から表示用の状態を取得する。 |
| 画面表示 | [`Home.razor` の `CaptureLiveDisplaySnapshot`](https://github.com/ibis-ssl/Duck/blob/f2d888f56eac099c5bf96f5c2e9a1f8698162532/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L710-L716) | 表示用の状態を取得する。画面側で[観測・追跡画面](https://github.com/ibis-ssl/Duck/blob/f2d888f56eac099c5bf96f5c2e9a1f8698162532/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L73-L114)と [比較画面](https://github.com/ibis-ssl/Duck/blob/f2d888f56eac099c5bf96f5c2e9a1f8698162532/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L162-L207)に表示する。 |
| 診断用の記録／CaptureOn | [`DiagnosticsSampleLogWriter.CaptureSample`](https://github.com/ibis-ssl/Duck/blob/69bac4130954ae00ec90d8b2dcf122beef411fa8/Tracker/Tracker.DebugHost/Tracking/DiagnosticsSampleLog.cs#L260) | 表示用の状態を診断用に記録する。 |

`VisionReceiverService` は受信データを記録処理へ渡し、復号後のデータを保持処理と自前追跡へ別々に渡す。自前追跡は `VisionPacketStore` から読み戻さない（[受信処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L117-L131)、[復号と保持処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L154-L165)）。表示・比較では raw vision、自前と外部の追跡結果を合成する。当時は RuntimeHost と DebugHost が別々の追跡状態を持つ構成だった。現在は RuntimeHost が追跡計算を担当する。審判 UDP は試験の RefereeDriver が受信し、自前追跡には直接入力しない。RuntimeHost と外部トラッカーの比較用受信、再生専用、記録形式は変更対象外である。

設定ファイルは起動時と設定切り替え時の値解決に使う。当時の CaptureOn は受信データや診断用の表示状態を記録する。[R 記録中の排他](#記録中の排他)は、既存の DebugHost CaptureOn 経路に設定変更の拒否を加える提案である。

[Tracked 画面案](live-tracker-settings-screen-mock.png) の 設定切り替え欄 で設定を選び、その下の追跡設定欄で値を編集する。図はロボットの項目を将来有効にできた場合の画面案である。現行の動作画面ではない。図の半減期は設計値 0.462756 秒、現在の適用値 1.4 秒、編集値 0.8 秒で、[操作例](#設定値操作例)と対応する。適用前の初期化予告と、適用・設計値へ戻す・取消の操作が [S 設定要求受付の画面入口](#操作の入口)に対応する。

旧課題 #172 の設計範囲は画面値の編集・適用・復元と、その受付条件である。追跡アルゴリズムと CaptureOn の記録形式は変更せず、外部向け API は新設しない。RuntimeHost、外部トラッカー、課題 #27 の領域編集、通信設定の編集、永続保存、変更履歴、前回値復元、記録中の変更再現はこの旧案の対象外だった。

### 詳細手順

上の[主図](#全体の変更位置)は提案全体を示す。ここでは、当時の本体（[`2cad0838`](https://github.com/ibis-ssl/Duck/commit/2cad0838f80011d12e50121f830fcb361732557f)）にあるプリセット切り替えだけを説明する。録画による排他や設定値の編集は含まない。

| 入口 | 共通受付に渡すもの | 呼び出し元に返るもの |
| --- | --- | --- |
| Tracked 画面 | [`RequestProfileSwitchAsync`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L538-L544) が、設定名と画面に表示した世代を [`RequestScreenProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L27-L29) へ渡す。 | 受付結果にかかわらず、表示用の状態を取り直す。 |
| 既存 API | [`TrackerProfileEndpoints`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/Tracking/TrackerProfileEndpoints.cs#L6-L13) の `POST /api/tracker/profile-switch/{profileName}` が、設定名を [`RequestProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L18-L25) へ渡す。 | 受付なら HTTP 202。先行する画面要求と競合したら HTTP 409。202 は反映完了を保証しない。 |

両方の入口は [`TrySwitch`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L31-L60) で合流する。画面からの要求は、先行する API がある場合や表示した世代が古い場合も拒否する。受付を通ったら、次の順に進む。

1. [`TrackerConfigurationResolver.Resolve`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/Tracking/TrackerConfigurationResolver.cs#L29-L45) が設定名と上書き値から設定を解決する。未登録の設定名は例外になる。
2. [`TrackerCoordinator.RequestProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L65-L106) が処理中の要求を保ち、待ち要求は最新の1件を残す。待ち・処理中の要求がなく同値なら処理しない。
3. [`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L37-L63) が切り替えを処理して `TrackerUpdateResult` を返す。

[設定切り替えのシーケンス図（旧版参考）](live-tracker-settings-sequence.dio.svg)は、[`6cfdd691`](https://github.com/ibis-ssl/Duck/commit/6cfdd691dd2cd3bbd0a042caf4da173e473313a0)時点の呼び出し順を示す。当時の入口と受付判定は上の表と手順を参照する。

### 画面要求の受付条件

次の図は、画面で数値を編集できるようにした場合の受付条件を示す。[主図の G 受付判定](#全体の変更位置)に S から画面の操作・世代・編集値が届く。適用系は適用・設計値へ戻す操作・設定切り替えである。

![G 受付判定で画面の有効状態、記録中の制約、適用済み世代を順に判定](live-tracker-settings-flow.dio.svg)

受付条件は上から下の順で確認し、拒否の場合は右に進む。青の菱形は設計上の条件である。世代が一致した要求・取消は [G の画面間の競合判定](#待ち処理中の競合判定)へ渡す。競合と[一括検証](#一括検証)を通った変更は [A 設定反映](#設定切り替えの判定)へ進む。

## 実装詳細

### 再現条件

| 項目 | 条件 |
| --- | --- |
| 対象 | `Tracker.DebugHost` の `net10.0`。自前トラッカーが有効な Tracked 画面 |
| OS | 本設計は OS 固有の挙動を追加しない |
| 設定 | 起動時に選択された設定と、その設定に対する `Tracker:RuntimeOverrides` |
| 永続化 | 画面変更は実行中の一時値。設定ファイルは読み取りのみ |

### 設定値・操作例

設計候補はロボット・ボールそれぞれ4項目、計8項目。下表の数値はファイル値で、ロボットへの効果を示すものではない。[現行の追跡処理で効く設定](#現行の追跡処理で効く設定)と区別する。3設定の値は[実設定](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L66-L86)、[`sim`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L108-L128)、[`fast`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L150-L170) を参照する。

| 設定キー | 何を変えるか | ロボット | ボール | 入力条件・実効値 |
| --- | --- | ---: | ---: | --- |
| `ProcessNoise` | 予測した動きの不確かさ。大きいほど観測による補正が効きやすくなる。 | 0.1 | 0.1 | 有限の正数。画面独自の上限なし。既存処理の下限は 0.001 |
| `MeasurementNoise` | カメラ観測の不確かさ。大きいほど一回の観測で位置を動かしにくくなる。 | 20.0 | 100.0 | 有限の正数。画面独自の上限なし。既存処理の下限は 0.001 |
| `VisibilityHalfLifeSeconds` | 見失った後、追跡の可視度が半分になるまでの秒数。大きいほど可視度がゆっくり下がる。 | 0.462756 秒 | 1.0 秒 | 有限の正数。画面独自の上限なし。既存処理の下限は 0.001 秒 |
| `OutputVisibilityThreshold` | 追跡結果を出力するための可視度の下限。これを下回る結果は出力しない。 | 0.05 | 0.0 | 0以上1以下 |

ボールの半減期が0.8秒なら、観測が途切れてから0.8秒で可視度が半分、1.6秒で4分の1になる（[可視度の計算](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L146-L151)）。`Publish.Port` は追跡結果の UDP 送信先ポートで、画面から変更する8項目には含まれない。

以下の「ファイル値」は `appsettings.json` に定義する値。「適用の例」は、画面で値を変更してから設計値へ戻す順で読む。 `ActiveProfileName` は `sim`、起動時 `RuntimeOverrides` は空である（[固定コミットの選択値と上書き欄](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L38-L50)）。

| 区分 | 選択・操作 | ロボットの `VisibilityHalfLifeSeconds` | `Publish.Port` | 扱い |
| --- | --- | ---: | ---: | --- |
| ファイル値 | `default` | 0.462756 秒 | 10010 | 設定値（[設定行](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L52-L70)） |
| ファイル値 | `sim`（起動時選択） | 0.462756 秒 | 11010 | 現在選択された設定値（[設定行](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L94-L112)） |
| ファイル値 | `fast` | 0.462756 秒 | 10011 | 設定値（[設定行](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L136-L154)） |
| 適用の例 | `default` の設定値 | 0.462756 秒 | 10010 | 選択した設定の設計値 |
| 適用の例 | 起動時上書き | 1.4 秒 | 11010 | 半減期 1.4 秒とポート 11010 は説明用の上書き |
| 適用の例 | 画面でロボット値を適用 | 0.8 秒 | 11010 | 対象項目だけを一時変更 |
| 適用の例 | 設計値へ戻す | 0.462756 秒 | 11010 | 8項目を戻し、ポートと設定ファイルは変えない |

設定ファイルで対象値が未指定または `null` の場合だけ既存の追跡処理値を使う。旧方式の設計で、`ProcessNoise` は50、`MeasurementNoise` は1、`VisibilityHalfLifeSeconds` は1秒、`OutputVisibilityThreshold` は0である（[ボールの値解決処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L51-L79)、[ロボットの値解決処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L95-L124)、[既存の未指定値](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L16-L20)）。当時のボールと旧方式のロボットはそれぞれの `ProcessNoise`、`MeasurementNoise`、`VisibilityHalfLifeSeconds` を0.001以上にする。この6項目では入力0.0001の実効値は0.001であり、状態取得の応答・画面表示・同値判定では正規化後の実効値に揃える。この実行時状態の保持と応答は、設定値を録画ファイルへ保存する要件を含まない。設定構成や実効値を録画へ保存する方式は別課題 #226 の対象とする。両方の `OutputVisibilityThreshold` は0から1の範囲に制限するため、0.0001と0.001は異なる実効値である。明示入力した値で後続計算が非有限になる場合は要求全体を拒否する。未編集のボールのノイズは[一括検証](#一括検証)のとおり扱う。画面固有の上限は追加しない。数値の具体的な上限を運用に設けるかは親課題 #13 の範囲であり、この設計の確認を止める条件ではない。

### 画面入力の編集

画面では適用中の値と編集値を分ける。自前トラッカーが無効な場合や再生専用の場合は適用・復元・設定切り替えを拒否する。当時の再生専用構成では [設定を無効化する処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/DebugHostReplayOnlyConfiguration.cs#L7-L14) が `Tracker:Enabled` を偽にする。今回の拒否は新設計である。画面要求は適用済み世代と今回明示的に変更した項目を持つ。`null` は今回変更しない意味で、適用済み一時値を消さない。数値の0や設計値とも区別する。未指定項目は現在の一時値を保ち、一時値がなければ起動時解決値を使う。状態取得では起動時解決値・適用済み一時値・世代を分けて返す。画面要求は通信設定と対象外の追跡設定を保つ。値変更により初期化が必要になることを適用前に画面へ表示する。

### 操作の入口

[画面案](live-tracker-settings-screen-mock.png)の追跡設定欄で値を編集し、変更する項目を明示して要求する。用意する操作は、画面で明示変更、設計値へ戻す操作、設定切り替え、未適用値の取消である。設計値へ戻す要求は対象8項目をすべて明示し、選択中設定のファイル値を使う。未指定の項目だけ既存の追跡処理値に戻す。取消は未適用の画面値または待ち要求だけを対象とし、直前値の復元ではない。

画面要求は [S 設定要求受付から G 受付判定](#画面要求の受付条件)へ渡る。記録操作からの開始要求は [G から R 記録中の排他](#記録中の排他)へ進む。

### 記録中の判定

記録開始受付から排他解除までの経路は[記録中の排他の図](#記録中の排他)を参照する。記録による排他中も、画面の編集欄での編集と未適用値の保持は続けられる。取消は[画面要求の受付条件](#画面要求の受付条件)と[所有者の照合](#待ち処理中の競合判定)に従う。

記録開始受付から記録中、停止後の最終書き込みまで、適用・設計値へ戻す操作・設定切り替えを拒否する。画面で編集中の値は捨てず、編集欄に保持する。既存の共通要求受付で拒否し、要求を保留しない。この排他を採用すると、既存の `POST /api/tracker/profile-switch/{profileName}` も録画を理由に HTTP 409 を返す。設定変更の適用待ち・処理中要求がある間だけ、その要求を理由に記録開始を拒否する。全要求の完了後は通常の記録開始条件に従って記録できる。停止指示だけでは変更を許可しない。新しい遠隔変更 API は作らない。当時の本体の [API](#詳細手順) は設定名だけを受ける。受付成功時は従来どおり HTTP 202 を返す。受付で拒否されなかった未登録の設定名は、従来どおり解決時に例外となる。記録との排他は画面・既存 API 共通の要求受付とする。画面の世代・所有者の照合は画面要求に対する設計であり、API に同じ項目を追加しない。記録外の競合時の応答は画面と既存 API の調停で定める。記録開始と設定変更は同じ制御境界で順序付ける。画面と既存 API の変更は、即時反映と待ちのどちらでも、受付時と反映直前に最新の記録状態を確認する。いずれかで記録による排他が有効なら拒否し、保留や自動適用を行わない。受付後の反映直前の拒否は適用結果として扱い、返却済みの HTTP 202 は変更しない。HTTP 202 は受付結果であり、反映の成功を保証しない。

### 適用済み世代の照合

世代は、画面が読み取った適用済み設定の版を表す。以下では最初に変更を送った画面を「先行画面」、別のタブや端末から開いた画面を「別画面」と呼ぶ。

要求世代を要求番号と区別し、同値判定・取消の解釈より先に照合する。古い世代は現在値と同じ内容でも拒否し、先行画面の待ち・処理中要求を変えず、別画面に最新値と世代を返す。世代一致後は取消と待ち・処理中の競合を判定する。

### 待ち・処理中の競合判定

**処理中**は反映を始めた要求、**待ち**は受け付けたがまだ反映を始めていない要求。処理中の要求は置き換えず、待ちは最新の1件だけを置く。

[G 受付判定の世代照合](#画面要求の受付条件)を通った画面要求・取消を、先に受け付けた要求の所有者と照らし合わせる。

![G 画面間の競合判定で所有者と取消を確認し、待ち要求または設定反映へ渡す](live-tracker-settings-pending.dio.svg)

図の「待ちを調停」は保持する要求の規則を示す。反映直前の判定は、反映対象になった待ち要求に対して行う。画面の受付条件と所有者の照合を通った同一画面の変更に限って、以下の待ち置換規則を適用する。処理可能な変更は [A 設定反映](#設定切り替えの判定)へ渡す。自分の待ちがなければ処理中の有無を判定する。自身の待ちがある場合は、同じ内容なら重複を作らず、異なる内容なら待ち1件だけを置き換える。処理中の要求は維持する。置換前の値検証と、不適合時に置換前の待ちをどう扱うかは本仕様で定めない。

| 条件 | 結果 |
| --- | --- |
|別画面が、先行画面と同じ世代で変更を送る |別画面の要求を拒否し、先行画面の要求を保持する。別画面に最新値と世代を返す |
|先行画面が、処理中の変更のあとに元の値へ戻す要求を送る | 元の値と同じでも捨てず、最新の待ち要求にする。先行要求の完了後に記録制約と値を再検証する。同じ画面の先行適用による世代更新だけを理由には拒否しない。別画面との競合は拒否する |
| 自分の要求が処理中のみで、最終要求と異なる変更を送る | 処理中を維持し、新しい待ち1件を作る |
| 自分の要求が待ちのみで、最終要求と異なる変更を送る | 元の待ち1件を置き換える |
| 自分の待ち要求と処理中の要求があり、最終要求と異なる変更を送る | 処理中を維持し、元の待ち1件を置き換える |
| 保持中の最終要求と同じ内容を再要求 | 重複要求を作らず、保持中の要求を維持 |
| 明示的な取消 | 待ち要求の所有者を照合する。自身の未適用の待ち要求だけを取り消して終了。処理中要求と適用済み値は維持 |
|別画面が、先行画面の変更を取り消そうとする |別画面の取消を拒否し、先行画面の待ち・処理中の要求を維持する |

処理中の要求は維持し、待ちは最大1件とする。反映する待ち要求は、処理中の要求があればその完了を待って、反映直前に記録制約と値を再確認する。画面と既存 API の競合は別経路の調停に従う。[追跡基盤の設定設計](../Core/tracker-architecture-plan.md)から参照する運用上の受付規則であり、追跡基盤の設定反映自体に画面所有者の判定は加えない。

### 一括検証

世代が一致し、競合がない要求を同じ制御境界で検証する。適用は要求単位とし、1項目でも不適合なら何も反映しない。待ち要求は、処理中の要求が完了してから、反映直前の記録状態と値を再確認する。

ボールの編集案（#379・#384）では、出力下限と半減期の実効値を確認する。#384 の予測ノイズ・観測ノイズは、明示入力した場合に形式・範囲と分散を有限に計算できることを確認する。未編集のノイズは入力として検証せず、他の項目を適用しても現在の設定値を上書きしない。[入力の判定](https://github.com/ibis-ssl/Duck/blob/4b88e811cc428ed942961f4634d07cb9d4534176/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L93-L123)

### 既存 API と画面要求の調停

[主図の G 受付判定](#全体の変更位置)に設定名が届いた場合と、API が先行して画面から要求・取消が届いた場合を示す。

![G 受付判定で記録中の拒否と記録外の競合を区別する](live-tracker-settings-api.dio.svg)

灰は[当時の設定解決と正常受付](#詳細手順)、青は記録との排他など今回の設計で扱う責務、黄は記録外の別経路競合を示す。右列は記録外で画面要求が届いた場合を示し、画面は [G の画面受付条件](#画面要求の受付条件)を通す。API は既存の設定名の解決と受付を通す。両経路とも、反映に進む変更は [A 設定反映](#設定切り替えの判定)で最新の記録状態を再確認する。

[当時の API](#詳細手順) は、正常受付では HTTP 202、先行する画面要求との競合では HTTP 409 を返す。本設計では録画による排他も同じ HTTP 409 で通知する。録画で拒否する条件は未マージの #376 が扱う。受付後、反映直前に排他が有効なら反映を拒否し、適用結果として扱う。API の入力項目は変更せず、遠隔変更 API は追加しない。

以下は本設計の採用後の判定である。受付の順序は同じ制御境界で決まり、先に成立した要求の処理を後続の別経路の要求で上書きしない。API 同士は既存全体設計の最新待ち1件・処理中固定の規則に従う。画面と API の競合後、自動再要求は作らず、各要求元が最新状態を確認して明示的に再要求する。

| 受付順・条件 | 結果 |
| --- | --- |
| 記録による排他中に API 要求 | HTTP 409。要求を保留しない |
| 画面の待ち・処理中要求が先に成立し、API が後から要求 | HTTP 409。画面の待ち・処理中要求と適用済み値を変更しない |
| API の待ち・処理中要求が先に成立し、画面が後から要求・取消 | 画面要求を競合として拒否し、編集値を保持。API の待ち・処理中要求は変更せず、画面に最新値と世代を返す |
| 記録も画面の待ち・処理中要求もない API 要求 | 既存の設定解決を行い、妥当な設定名の受付成功時は HTTP 202。反映に進む変更は A で記録状態を再確認する。未登録名の既存失敗経路は変更しない。先行 API が処理中なら処理中は維持し、API の待ち要求は既存規則に従う |
| 記録外で API の先行要求がない画面要求 | G の画面受付条件を通す。取消は所有者を照合し、自身の未適用の待ちだけを取り消して終了する。反映に進む変更だけが A で記録状態を再確認する |
| 先行要求が完了して両経路の競合が解消 | 自動で拒否要求を適用しない。API の再要求は通常受付、画面は最新世代を取得してから再要求する |

### 設定切り替えの判定

G の画面受付条件を通った画面要求と、既存の設定名解決・受付を通った API 要求は、[主図の A 設定反映](#全体の変更位置)で合流する。[G の一括検証](#一括検証)を通った変更要求は、同じ A の反映直前に最新の記録状態を再確認する。排他中なら変更を反映せず拒否し、排他がなければ設定切り替えを先に判定する。通常受付の HTTP 202 と、記録による拒否および画面・API 競合時の HTTP 409 は、それぞれの受付条件に従う。

![A 設定反映で設定名と実効値を順に比べ、追跡状態と画面への応答を決める](live-tracker-settings-apply.dio.svg)

図は設計上の比較と状態の変化を示す。実変更は[次の自前追跡出力](#自前追跡から表示配信へ)へ、画面要求の実効値・世代は[適用結果](#適用結果)として画面へ返す。

| 選択中設定との比較 | 実効値との比較 | 結果 |
| --- | --- | --- |
| 異なる設定 | 同じ、または異なる | 切り替え先の設定を適用。世代を1つ進め、追跡状態を1回初期化。旧設定の下書きは適用しない |
| 同じ設定 | 異なる | 値変更として世代を1つ進め、追跡状態を1回初期化 |
| 同じ設定 | 同じ | 世代・追跡状態とも変更しない |

ボールの編集案では、切り替え先の適用値を確認できるまで「適用」はできない。確認後も、適用値と旧設定の下書きは別に表示する。「現在の設定で編集を続ける」を選ぶと、旧設定の適用値から変更した項目だけを下書きとして引き継ぐ。実効値が同じ項目には切り替え先の値を使う。再読込や編集の続行だけでは反映せず、最後に「適用」が必要になる。不正な下書きは修正できるように残す。[編集の続行](https://github.com/ibis-ssl/Duck/blob/4b88e811cc428ed942961f4634d07cb9d4534176/Tracker/Tracker.DebugHost/Components/Vision/BallVisibilityEditor.razor#L103-L129)

実変更では未処理入力、追跡状態、最新の追跡結果を消去する。出力の `frame_number` と送信元識別情報は維持する。内部の追跡 ID は初期化対象の追跡状態に属し、維持を保証しない。同じ設定内の値変更では UDP 送受信先を維持する。設定切り替えでは選択された設定の起動時上書きを適用する。

### 同じ設定内の値比較

表のとおり実効値が同じなら世代・追跡状態を維持し、異なるなら世代を1つ進めて初期化を1回行う。

### 適用結果

適用後は正規化後の実効値と世代を画面へ返す。記録中に拒否した場合も編集欄の値を保持する。

### 記録中の排他

[主図の G 受付判定](#全体の変更位置)で記録開始の可否を判定し、記録開始受付から書き込みの終了を確認するまで設定要求との排他を維持する設計を示す。設定要求側は同じ判定を参照する。

![既存 CaptureOn の開始から完了まで維持する設定変更の排他](live-tracker-settings-record.dio.svg)

記録開始受付・記録中・停止要求後の最終書き込み中は、画面の適用・復元・切り替えと既存 API の設定切り替え要求を[記録中の判定](#記録中の判定)に従って拒否する。排他解除後は[画面の通常の受付条件](#画面要求の受付条件)や[既存 API の設定解決](#詳細手順)へ進む。拒否した要求は保留しない。

記録開始、記録中、最終書き込みのいずれかで失敗した場合は失敗を通知する。R の記録処理側が書き込み終了を確認し、G の受付判定側が他の操作との競合が解消したことを確認する。すぐに確認できない場合は記録による排他を維持し、後で両条件を再確認する。両条件を満たした後、記録による排他だけを解除し、新しい要求を通常どおり判定する。別の変更による排他は維持する。確認できない間は正常終了と扱わない。失敗後の再確認と解除はこの設計上の責務である。

図に示す録画中の排他は、この設計が提案する責務である。CaptureOn の保存形式や設定の保存・復元は対象外。当時の本体の [`ToggleCaptureAsync`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L546-L560) は、停止するときに記録状態を変更してから各記録処理を止める。当時の本体の [`TrySwitch`](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L31-L60) には録画状態による拒否がなく、録画による拒否は未マージの #376 の候補である。

記録中は受付時点の適用済み設定構成と実効値を維持し、設定変更を拒否する。既存 CaptureOn の保存形式や設定値の永続化は変更しない。当時の DebugHost の CaptureOn は、設定済みの保存先の記録単位の保存場所にデータと capture metadata を保存し、読み戻しでは記録情報と補助ファイルを使う。保存形式と読み戻しは[単一の録画から設定を復元する設計](capture-on-recording-design.md)、運転中の値を過去値へ戻す操作は[設定変更履歴の設計](live-tracker-settings-history-design.md)を参照する。本書の「設計値へ戻す」は履歴からの復元ではない。別経路の [RuntimeHost の試合録画](match-recording-design.md)は試合 MCAP を保存し、`Tracker.CaptureReplay --capture` で読み込む。既存の録画形式、CaptureOn、capture metadata、補助成果物、起動単位の診断 MCAP は変更・統合しない。旧記録の移行も対象外とする。

### 想定事象

| 事象 | 条件・期待結果 | 受け入れ条件 | テスト |
| --- | --- | --- | --- |
| S-01 | 選択した `default` の設計値 → 説明用起動値1.4 → 画面値0.8 → 明示復元0.462756。10010から11010へ起動時上書きし維持 | AC-01、AC-06 | T-01、T-02、T-06 |
| S-02 | 同じ設定・同じ実効値の要求。世代と追跡状態を維持 | AC-02 | T-05 |
| S-03 | 同じ設定で実効値を変更。世代+1、初期化1回 | AC-02 | T-05 |
| S-04 | 異なる設定へ切り替え、実効値は同じ。世代+1、初期化1回 | AC-03 | T-05 |
| S-05 |別画面が古い世代で現在と同じ値を要求。世代の違いで先に拒否し、先行画面の要求を保持 | AC-04 | T-03 |
| S-06 |先行画面の処理中に同世代の別画面が要求。別画面の要求を拒否し、先行画面の要求を保持 | AC-04 | T-03 |
| S-07 |先行画面が元の値へ戻す、別の値へ変更する、同じ要求を再送する、または自身の待ちを取り消す。別画面からの取消は拒否 | AC-04 | T-03 |
| S-08 | 記録中に適用を拒否。編集値を画面に保持 | AC-05 | T-04 |
| S-09 | 複数値の一部が不適合 | AC-01 | T-02 |
| S-10 | 既存 CaptureOn の記録中に設定変更を拒否し、適用済み設定を維持 | AC-07 | T-07 |
| S-11 | 自前トラッカー無効または再生専用で適用要求 | AC-08 | T-08 |
| S-12 | 0.8秒の適用後、同じ画面と最新状態の別画面が別項目を更新。復元後も同様 | AC-06 | T-01 |
| S-13 | 未指定、明示した0、明示復元、ファイル未指定、2回目の復元 | AC-02、AC-06 | T-01、T-05 |
| S-14 | ロボット・ボール各3項目の0.0001と0.001は実効同値。両方の `OutputVisibilityThreshold` は異値 | AC-01、AC-02 | T-02、T-05 |
| S-15 | 設定変更の待ち・処理中と完了後、記録開始先行、最終書き込み中、開始・記録中・最終書き込みの失敗と、その後の排他解除 | AC-05 | T-04 |
| S-16 | 実変更前の初期化表示と適用後の次の追跡出力 | AC-02、AC-03 | T-06 |
| S-17 | 受付時と反映直前の記録制約。即時反映と待ちをそれぞれ確認 | AC-09 | T-09 |
| S-18 | 画面と API の受付順を反転し、競合解消後に再要求 | AC-10 | T-10 |

## 受け入れ条件

以下は旧案の受け入れ条件である。まず同じ観測を使い、ボールの4項目はそれぞれが効く場面で出力の差を確かめる。ロボットの未対応項目は編集できず、変更要求を送っても世代・追跡状態を変えないことを確認する。以下の8項目の試験は、全項目で効果を確認した段階の条件であり、現行実装での試験合格を示さない。

- AC-01: 明示した変更のうち1項目でも不適合なら、要求全体を適用しない。未編集のボールの予測・観測ノイズは別項目の変更を妨げず、上書きもしない。画面独自の上限を追加しない。妥当な0と未指定を区別し、ロボット・ボール各3項目（`ProcessNoise`、`MeasurementNoise`、`VisibilityHalfLifeSeconds`）の0.0001と0.001は実効値0.001として状態取得の応答・画面表示・比較に使う。録画ファイルへの保存はこの条件に含めず、別課題 #226 で扱う。両方の `OutputVisibilityThreshold` では異値として扱う。
- AC-02: 同じ設定の同値適用は世代・追跡状態を維持する。値変更は世代を1つ進め、初期化を1回行う。初期化は適用前に予告し、未処理入力・追跡状態・最新結果を消去し、`frame_number` と送信元識別情報を保持する。次の追跡出力に適用値を反映する。
- AC-03: 異なる設定への切り替えは実効値が同じでも世代を1つ進め、初期化を1回行う。ボールの旧設定の下書きは自動で適用しない。明示的に編集を続けてから適用した場合だけ、変更した項目を切り替え先へ反映する。
- AC-04: 古い世代は同値より先に拒否する。同世代の別画面要求は既存要求を維持して拒否し、現世代の同画面復帰は保持する。同画面の新規要求は処理中要求があれば維持し、処理中のみなら待ち1件を作り、待ちがあればその1件だけを置き換える。同内容を重複させない。取消は所有者を照合し、自身の未適用の待ち要求だけに適用する。別画面の取消は先行画面の要求を維持して拒否する。
- AC-05: 記録中の適用・復元・切り替えを拒否し、画面の未適用編集値は保持する。既存 API は記録による拒否時に HTTP 409 を返し要求を保留しない。設定変更が適用待ち・処理中の間は記録開始を拒否する。全要求の完了後は通常の記録開始条件に従って許可する。記録開始が先なら最終書き込みまで設定変更を拒否する。開始・記録中・最終書き込みの失敗を通知し、書き込み終了と競合解消をすぐ確認できない間は排他を維持し、正常終了と扱わない。後で両条件を再確認して録画分だけを解除し、新規要求を通常受付へ戻す。
- AC-06: 設計値へ戻す操作は8項目だけに作用し、設定ファイルと通信設定は不変。`default` 10010、`sim` 11010、`fast` 10011 の選択値を正しく保つ。別項目のみの変更で0.8秒と明示復元後の0.462756秒を維持する。未指定は現値保持、有効な0は明示適用、復元はファイル値または未指定時の既存処理値とする。2回目の復元は世代・状態不変。
- AC-07: 既存の DebugHost CaptureOn 経路を使い、記録開始受付から停止後の最終書き込み完了まで設定変更を拒否する。設定構成・実効値の保存形式、MCAP 単体化、読み戻し・復元は本設計の対象外とし、別作業で扱う。RuntimeHost の試合録画は変更しない。

- AC-08: 自前トラッカー有効時のみ適用できる。無効・再生専用では適用・復元・設定切り替えを拒否する。

- AC-09: 画面と既存 API の変更は即時反映と待ちの両方で、受付時と反映直前に最新の記録状態を確認する。排他中は変更を拒否し、保留や自動適用を行わない。
- AC-10: 記録外の画面要求との競合で API は HTTP 409。逆順では画面を拒否し API 要求を保持する。競合なしで既存の設定解決に成功した場合の202と未登録名の既存失敗経路、記録中409、API 同士の既存規則を維持し、拒否要求を自動適用しない。

## テスト内容

| テスト ID・目的 | 対応する受け入れ条件 | 方法 | 期待結果 |
| --- | --- | --- | --- |
| T-01: 設定値・復元 | AC-06 | 3設定、`default` の0.462756→1.4→0.8→0.462756、10010→11010の起動時上書き、0.8秒と復元後の0.462756秒で同画面・最新状態の別画面から別項目のみを更新。未指定、明示0、ファイル未指定の復元、2回目の復元 | 対象外の値、ポート11010、ファイル保持。未指定は維持、0は適用、復元はファイル値または既存処理値。2回目は世代・状態不変 |
| T-02: 入力検証 | AC-01 | 妥当な8項目の一括適用、形式不正、非有限、意味範囲外、ロボット・ボール各3項目と両方の `OutputVisibilityThreshold` の0.0001と0.001、後続計算が非有限となる値を含む複数項目を要求 | 妥当な値は全体適用し、実効値に正規化する。下限のある6項目では0.0001と0.001は実効同値で状態取得の応答・画面表示・比較を揃える。録画ファイルへの保存はこの試験条件に含めない。両方の `OutputVisibilityThreshold` は異値を保つ。不適合なら全体拒否 |
| T-02 補足: ボールの未編集ノイズ | AC-01 | 予測・観測それぞれで、新規入力なら分散が非有限になる既存値に触れず、出力下限を変更する。次に同じノイズ値を明示入力して出力下限も変える | 未編集ならノイズを保ったまま出力下限だけ変わる。明示入力なら全項目が未適用のまま |
| T-03: 世代・競合 | AC-04 |別画面が古い世代または同じ世代で送る場合、先行画面からの元の値への復帰・別の値への変更・同内容の再送を処理中のみ、待ちのみ、両方の状態で確認し、両画面からの取消を確認 | 世代を先に照合する。待ち要求は処理中があればその完了を待ち、適用直前に再検証する。新しい要求は処理中があれば維持し、処理中のみなら待ち1件を作り、待ちがあればその1件を置き換える。重複は作らず、待ちの取消は送信元の画面だけに許可する。記録状態の再確認は T-09 で確認する |
| T-04: 記録制約 | AC-05 | 設定変更が適用待ち、処理中、全要求完了後の場合と記録開始先行を個別に確認。開始・記録中・最終書き込みの各失敗と、書き込み終了と競合解消をすぐ確認できず、後で確認できる場合を確認。停止指示後の最終書き込み中も編集、適用、復元、切り替え、既存 API を確認 | 待ち・処理中だけ記録開始拒否。全要求完了後は通常の記録開始条件に従って許可。記録先行なら最終書き込みまで適用系拒否、編集値保持。既存 API は記録による拒否時409、保留なし。記録外の画面との競合はT-10 で確認。失敗を通知する。確認できない間は排他を維持し、正常終了と扱わない。後で両条件を確認し、別の変更による排他を保ったまま記録分だけを解除し、新規要求を通常どおり判定する。API の入力項目を増やさない |
| T-05: 同値・実変更・切替 | AC-02、AC-03 | 同設定の同値・値変更、6項目と両方の `OutputVisibilityThreshold` それぞれの0.0001から0.001への要求、2回目の復元、異なる設定で同じ実効値を個別に確認 | 同値および下限のある6項目での0.0001と0.001の実効同値、2回目の復元は世代不変・初期化なし。両方の `OutputVisibilityThreshold` は異値として世代更新・初期化1回。値変更と切替は各1回だけ世代+1・初期化 |
| T-05 補足: 下書きがある設定切り替え | AC-03 | 出力下限を編集して適用前に設定を切り替える。旧設定と実効値が同じ半減期と、触れていない両ノイズには、切り替え先で異なる値を用意する | 再読込しても下書きは残り、自動では反映しない。「現在の設定で編集を続ける」→「適用」で出力下限だけが変わり、他は切り替え先の値を保つ |
| T-06: 追跡状態・通信先 | AC-02、AC-03、AC-06 | 適用前表示、同一設定の実変更と別設定切替で未処理入力・追跡状態・最新結果、次の追跡出力、通信先・`frame_number`・送信元識別情報を確認 | 初期化予告と1回の消去、次の出力に新値。内部追跡 ID の維持は保証しない。番号と識別情報を保持。同一設定では通信先維持 |
| T-07: CaptureOn 中の変更拒否 | AC-07 | DebugHost CaptureOn の開始受付から記録中、停止要求後の最終書き込み完了まで画面と API の設定変更を確認し、最終保存の正常完了を確認後に画面・API の新規要求を送る | 記録中と最終保存中は変更を拒否し、停止要求だけでは許可しない。最終保存の正常完了後は新規要求を通常の画面・API 受付条件で判定する。既存 CaptureOn の保存形式・復元経路と RuntimeHost の試合録画に変更がない |
| T-08: 画面状態 | AC-08 | 自前トラッカー有効・無効と再生専用で適用、復元、設定切り替えを確認 | 有効時のみ適用可能。無効・再生専用では拒否 |
| T-09: 記録状態の再確認 | AC-09 | 画面と既存 API の即時反映と待ちについて、通常の排他では受付時に拒否することを確認。防御的な再確認は、受付を通った後に反映直前の判定が排他中を返す条件を個別に確認 | 受付で拒否した要求は A に渡さない。反映直前に排他を検出した要求は反映せず、どちらも保留や自動適用を行わない。受付成功済みの202は適用成功を表さない |
| T-10: 画面と既存 API の競合 | AC-10 | 記録中、画面先行と API 先行を逆順で確認し、待ちのみ、処理中のみ、両方を確認。画面先行に API、API 先行に画面の適用・取消、API の先行要求がない場合の画面の取消と適用、API 同士、競合解消後の明示再要求、競合なしで登録・未登録の設定名を確認 | 画面先行は409、API 先行は画面の適用・取消を拒否し、API 要求と画面編集値を保持して最新値と世代を返す。API の先行要求がない場合、取消は自身の未適用の待ちだけを取り消して終了し、反映対象の変更だけが A に進む。記録中409、競合なしで設定解決に成功した場合は202、未登録名の既存失敗経路は不変。API 同士は処理中固定・待ち最新1件。自動再要求なし。別経路の要求と適用済み値を上書きしない |

[^1]: RuntimeHost は SSL-Vision の検出情報を受信し、追跡を計算して結果を配信する実行体。
[^2]: DebugHost は検出情報と追跡結果を受信し、画面表示・比較・再生を行う実行体。追跡計算は RuntimeHost に任せる。
[^3]: ER-Force の周期世界は、受信した検出情報を使い、定められた周期ごとに追跡結果を一度確定する計算状態。本書では選択世界とも呼ぶ。
