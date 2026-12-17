# 三つの追跡結果を比較する設計

## 比較の目的

同じ SSL-Vision の観測フレームを Duck、TIGERs、ER-Force に配信し、各追跡器が独立に受信した結果を DebugHost で比べます。検出情報はシミュレータの真値ではありません。結果が一致しても、追跡位置が正しいとは限りません。

## 同じ入力を三者に渡す

Simulator が配信する観測フレームの識別情報と送信元時刻は共通です。各追跡器が受け取る時刻や、取りこぼした観測フレームは異なる場合があります。

![同一入力から三つの追跡結果を比較する](tracker-comparison-debug-design.dio.svg)

| 入力 | 出力 | 役割 |
| --- | --- | --- |
| Simulator が配信する観測フレーム、送信元時刻・識別情報 | 各追跡器が独立に受信した入力 | 入力系列の由来を三者間で対応付ける。受信時刻は各追跡器で個別に記録する。 |
| Duck が独立に受信した観測フレーム | Duck 追跡結果 | Duck 資源の識別と準備を確認する。 |
| TIGERs が独立に受信した観測フレーム | TIGERs 追跡結果 | TIGERs 資源の識別と準備を確認する。 |
| ER-Force が独立に受信した観測フレーム | ER-Force 追跡結果 | ER-Force 資源の識別と準備を確認する。 |
| 画面更新時の各表示元の最新状態 | DebugHost のライブ表示 | 選んだ2表示元を描画し、追跡結果同士の差分を表示する。 |
| CaptureOn で保存した入力と追跡結果 | DebugHost の比較再生 | 保存済みの対応情報があれば優先して使う。 |

## 追跡結果を比べて表示する

図の「近傍時刻」は、同じ画面更新で各表示元の最新状態を読むことを指します。過去の記録から時刻が最も近い組を探す処理ではありません。

| 確認したいこと | いつの状態を使うか |
| --- | --- |
| [②-1 ライブ表示と比較](../DebugHost/debug-host-cli-ui-detail-design.md#ライブ表示と比較) | 画面更新時点。両方に追跡情報がある場合だけ数値差を表示します。 |
| [④-3 比較再生の対応付け](../DebugHost/debug-host-cli-ui-detail-design.md#比較再生の対応付け) | 選択した採取時点。対応情報がなければ、その時点以前の同じ表示元の最新状態を使います。 |

## 比較の準備判定

`GET /health/comparison` は画面更新とは独立に、要求時点の状態を確認します。`Testing:Mode=comparison` の場合、[準備判定](../../Tracker.DebugHost/Tracking/TrackerComparisonReadiness.cs)の対象は受信時刻が現在以前で、5秒以内の送信元です。

[役割の識別](../../Tracker.DebugHost/Tracking/TrackerComparisonSourceResolver.cs)には `ibis`、`TIGERs`、`ER-FORCE` の送信元名を使います。送信元の識別子は UUID を優先し、なければ送信元名と通信先の組にします。各役割に別々の識別子が一つずつ必要です。

### コンテナの受信診断

[②-2 比較の準備判定](../DebugHost/debug-host-cli-ui-detail-design.md#比較の準備判定)で3役割が一意に決まった後、コンテナではさらに受信診断を照合します。診断が不足しても、計算した3組は応答に残ります。

![②-3 コンテナの受信診断](debughost-comparison-health.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| ②-2 比較の準備判定から：3役割が一意・`Pairs` を計算済み | —（状態・概念） | 組の計算が終わった入力状態。 |
| 各受信診断を照合 | [`GetComparisonHealthResult`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Tracker/Tracker.DebugHost/Tracking/DebugHostHealthEndpoints.cs#L33)、[`GetSnapshots`](https://github.com/ibis-ssl/Duck/blob/c0697117fb1b6aa9a11c1541efb4e1682ef9d33e/Testing/Duck.Testing.Diagnostics/ServiceReceiveDiagnostics.cs#L171) | コンテナ時は送信元ごとの受信診断も照合する。 |
| 非コンテナ、または全送信元の診断が準備済み | —（状態・概念） | HTTP 200。 |
| コンテナで診断不足 | —（状態・概念） | HTTP 503、不足・競合の一覧は空。 |
| いずれも `Pairs` を返す | —（状態・概念） | 計算した組を応答に含める。 |

[比較状態の HTTP 応答処理](../../Tracker.DebugHost/Tracking/DebugHostHealthEndpoints.cs)は `Testing:ContainerMode=true` のとき、判定対象の各送信元に対して、同じ `SourceKey` で `IsReady=true` の受信診断を要求します。[診断キーの生成](../../Tracker.DebugHost/Tracking/DiagnosticTrackerDeserializer.cs)には送信元の識別子と送信元名を使います。UUID と送信元名が同じなら、通信先が異なっても診断を共有します。

下表の A、B、C は送信元の UUID です。特記がなければ残りの役割と診断は条件を満たしています。

| 入力例 | 判定 | HTTP 応答 |
| --- | --- | --- |
| 比較モード以外 | 外部追跡状態の取得前に応答 | 200 / `mode=disabled, ready=true` |
| `ibis=A`、`TIGERs=B`、`ER-FORCE=C`、受信が現在からちょうど5秒前 | 三者が一意。コンテナでは診断も準備済みと仮定 | 200、`IsReady=true`、`Pairs` 3組 |
| 同じ `ibis=A` を二つの通信先から5秒以内に受信 | 同じ識別子。差分には最新の受信を使う | 200、`Pairs` 3組。コンテナでも同じ `SourceKey` の診断1件でよい |
| UUID のない `ibis` を二つの通信先から5秒以内に受信 | 通信先ごとに別の識別子 | 503、`ConflictingRoles` に Duck、`Pairs=[]` |
| `ibis=A`、`TIGERs=A` | 識別子の競合 | 503、`ConflictingRoles` に両役割、`Pairs=[]` |
| `ibis=A` と `ibis=B` が同時に新しい | 一つの役割に複数の識別子 | 503、`ConflictingRoles` に Duck、`Pairs=[]` |
| `ER-FORCE` の受信が5秒を超過、または現在より未来 | 役割不足 | 503、`MissingRoles` に当該役割、`Pairs=[]` |
| 三者が一意、コンテナで受信診断が不足 | 役割判定は成功、診断は不足 | 503、`IsReady=false, MissingRoles=[], ConflictingRoles=[]`、`Pairs` 3組 |

[差分の算出処理](../../Tracker.DebugHost/Tracking/TrackerDifferenceSnapshotEvaluator.cs)は役割判定が成立したときだけ全3組を計算します。追跡フレームが欠けた組は欠落状態で返します。HTTP 200 でも、全組の数値差が得られるとは限りません。

## 失敗時の扱い

入力の欠落、追跡結果の欠落、対応付け不能、比較処理の失敗を区別して記録します。失敗を空の差分や一致として表示せず、どの入力・結果まで取得できたかを保持します。人が時系列に沿って目視する場合は DebugHost の診断画面を使い、保存記録の再現や自動検証では [CaptureReplay](../../Tracker.CaptureReplay/README.md) を使います。

## 受け入れ条件とテスト

| 確認する条件 | 期待する結果 | 既存試験または試験計画 |
| --- | --- | --- |
| 役割の欠落・競合、古い受信 | 準備不足と判定する | [役割と鮮度の試験](../../Tracker.Tests/TrackerComparisonReadinessTests.cs) |
| 同一識別子に複数の通信先、または追跡フレームの欠落 | 最新の受信を使い、欠落した組を区別する | [差分の試験](../../Tracker.Tests/TrackerDifferenceSnapshotEvaluatorTests.cs) |
| 三者の追跡結果と視覚の受信件数 | 3組の差分と視覚の受信件数を混同せずに返す | [HTTP 応答の試験](../../Tracker.Tests/DebugHostHealthEndpointTests.cs) |
| 5秒ちょうどと超過、未来の受信、診断の共有と不足 | 上表の HTTP 応答と組数を返す | 試験計画：各条件で応答と `Pairs` を照合する |
