# Tracker DebugHost 実行中の追跡設定調整 詳細設計

## 目的

Tracked 画面で DebugHost 内の自前トラッカーを調整する際、設定ファイルの設計値、起動時解決値、画面の未適用値、適用済み一時値を区別する。設計値へ戻す操作、設定切り替え、記録中の拒否、同時要求の結果も定める。課題 #172 は設計のみとし、親課題 #13 の製品実装は含めない。

## 実装方針

### 全体の変更位置

![Duck 全体の変更位置](live-tracker-settings-overview.dio.svg)

この全体図は個々の関数ではなく構成と責務を示す。現行の SSL-Vision 受信から自前追跡、追跡結果の保持・画面表示・UDP 出力、記録までを示す。`VisionReceiverService` は受信データを記録処理へ渡し、復号後のデータを保持処理と自前追跡へ別々に渡す。自前追跡は `VisionPacketStore` から読み戻さない（[受信処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L117-L131)、[復号と保持処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L154-L165)）。表示・比較では raw vision、自前と外部の追跡結果を合成する。RuntimeHost は同じ `Tracker.Core` の追跡処理を使うが、DebugHost とは別の実行状態を持つ。審判 UDP は試験の RefereeDriver が受信し、自前追跡には直接入力しない。RuntimeHost と外部トラッカーの比較用受信、再生専用、記録形式は変更対象外である。

設定ファイルは起動時と設定切り替え時の値解決に使う。下段は上段の DebugHost 内の追跡制御に対する設計であり、別の追跡処理を追加しない。青は今回の変更箇所、青の破線は未実装の設計経路を示す。記録開始との排他、受付時の設定固定、画面への実効値・世代・結果の返却を示し、将来の録画用 MCAP と現行の CaptureOn を区別する。要求受付と適用の条件・分岐は下の[詳細手順](#詳細手順)を参照する。

[Tracked 画面案（未実装）](live-tracker-settings-screen-mock.png) は既存の設定切り替え欄の下に追加する設定欄の位置と、適用中の値と編集値の違いを示す。

全体では Tracked 画面の要求を既存の `TrackerProfileRequestService` から `TrackerCoordinator.RequestProfileSwitch` へ渡す。今回の設計範囲は画面値の編集・適用・復元と、その要求を受け付ける条件である。追跡アルゴリズム、CaptureOn の記録形式、外部向け API の新設は行わない。既存の設定切り替え API の記録中の拒否は旧設計の契約を引き継ぐ。記録外の画面との競合拒否は後述の承認前の新規設計案である。RuntimeHost、外部トラッカー、課題 #27 の領域編集、通信設定の編集、永続保存、変更履歴、前回値復元、記録中の変更再現は対象外。

現行の画面入口は [画面の要求処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L532-L536) である。既存の設定切り替え処理では、`TrackerProfileRequestService` が値を解決して `TrackerCoordinator.RequestProfileSwitch` に渡す。以下の短い抜粋はその経路を示す。画面編集、世代照合、記録中の拒否、設計値へ戻す操作が実装済みという意味ではない（[固定コミットの実装箇所、行21–25](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L21-L25)）。

```csharp
var resolved = TrackerConfigurationResolver.Resolve(options.Value, profileName, runtimeOverrides);
coordinator.RequestProfileSwitch(
    resolved,
    requestedAt ?? DateTimeOffset.UtcNow,
    runtimeOverrides);
```

### 詳細手順

![現行の設定切り替え要求（正常受付の例）](live-tracker-settings-sequence.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 画面入口 | [`RequestProfileSwitchAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L532-L536) | 選択した設定名で設定を切り替える。 |
| API 入口 | [`MapPost`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Program.cs#L151-L157)（`Program.cs`） | `POST /api/tracker/profile-switch/{profileName}` で同じ設定要求を受け付ける。 |
| 設定要求 | [`TrackerProfileRequestService.RequestProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Tracking/TrackerProfileRequestService.cs#L16-L25) | 画面と API の共通入口。 |
| 値解決 | [`TrackerConfigurationResolver.Resolve`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Tracking/TrackerConfigurationResolver.cs#L29-L42) | 指定した設定と上書き値から解決済み設定を作る。未登録の設定名は例外となる。 |
| 追跡制御へ要求 | [`TrackerCoordinator.RequestProfileSwitch`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L65-L98) | 同値の要求は処理不要の場合があり、処理中の要求は維持し、その間に受け付けた新規要求を最新の待ち要求1件として保持する。処理可能な要求は追跡処理へ渡す。 |
| 処理開始時 | [`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40-L63) | [制御処理の呼び出し](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/TrackerCoordinator.cs#L113-L118) で設定切り替えを処理し、`TrackerUpdateResult` を返す。 |
| 画面 | [`CaptureLiveDisplaySnapshot`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Components/Pages/Home.razor#L710-L715) | 受付呼び出しの後に表示用の状態を取得する。 |
| API | [`Results.Accepted`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Program.cs#L155-L156) | 正常受付時は HTTP 202 を返す。適用完了を保証しない。 |
| 未実装の設計 | —（設計案） | 画面編集、世代照合、記録との排他、実効値・世代・結果の返却、API の HTTP 409。 |

現行の画面または API の正常受付例を示す。処理中は待ち要求として戻る場合もある。青い枠は未実装の設計であり、実装関数や結果の伝達方式を規定しない。記録外での HTTP 409 は承認前の新規設計案である。受付条件と分岐は次の図に示す。

![追跡設定の要求を受け付けて適用する詳細手順](live-tracker-settings-flow.dio.svg)

図は上から下へ読み、矢印のラベルが続行条件を示す。判定から分岐先へ矢印を引く。操作例は独立した図と表で示し、処理本体には接続しない。

## 実装詳細

### 再現条件

| 項目 | 条件 |
| --- | --- |
| 対象 | `Tracker.DebugHost` の `net10.0`。自前トラッカーが有効な Tracked 画面 |
| OS | 本設計は OS 固有の挙動を追加しない |
| 設定 | 起動時に選択された設定と、その設定に対する `Tracker:RuntimeOverrides` |
| 永続化 | 画面変更は実行中の一時値。設定ファイルは読み取りのみ |

### 設定値・操作例

以下の「実設定」は固定コミットの `appsettings.json` にある値である。「操作例」は状態遷移を説明する設計値であり、現在の設定ファイルに保存された値や実測値ではない。現ファイルの `ActiveProfileName` は `sim`、起動時 `RuntimeOverrides` は空である（[固定コミットの選択値と上書き欄](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L38-L50)）。

| 区分 | 選択・操作 | ロボットの `VisibilityHalfLifeSeconds` | `Publish.Port` | 扱い |
| --- | --- | ---: | ---: | --- |
| 実設定 | `default` | 0.462756 秒 | 10010 | 設定値（[設定行](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L52-L70)） |
| 実設定 | `sim`（起動時選択） | 0.462756 秒 | 11010 | 現在選択された設定値（[設定行](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L94-L112)） |
| 実設定 | `fast` | 0.462756 秒 | 10011 | 設定値（[設定行](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L136-L154)） |
| 操作例 | `default` の設定値 | 0.462756 秒 | 10010 | 選択した設定の設計値 |
| 操作例 | 起動時上書き | 1.4 秒 | 11010 | 半減期 1.4 秒とポート 11010 は説明用の上書き |
| 操作例 | 画面でロボット値を適用 | 0.8 秒 | 11010 | 対象項目だけを一時変更 |
| 操作例 | 設計値へ戻す | 0.462756 秒 | 11010 | 8項目を戻し、ポートと設定ファイルは変えない |

初版の対象はロボット・ボールそれぞれ4項目、計8項目である。3設定の値は[実設定](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L66-L86)、[`sim`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L108-L128)、[`fast`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/appsettings.json#L150-L170) を参照する。

| 対象項目 | ロボット | ボール | 入力条件・実効値 |
| --- | ---: | ---: | --- |
| `ProcessNoise` | 0.1 | 0.1 | 有限の正数。画面独自の上限なし。既存処理の下限は 0.001 |
| `MeasurementNoise` | 20.0 | 100.0 | 有限の正数。画面独自の上限なし。既存処理の下限は 0.001 |
| `VisibilityHalfLifeSeconds` | 0.462756 秒 | 1.0 秒 | 有限の正数。画面独自の上限なし。既存処理の下限は 0.001 秒 |
| `OutputVisibilityThreshold` | 0.05 | 0.0 | 0以上1以下 |

設定ファイルで対象値が未指定または `null` の場合だけ既存の追跡処理値を使う。ロボット・ボールとも、`ProcessNoise` は50、`MeasurementNoise` は1、`VisibilityHalfLifeSeconds` は1秒、`OutputVisibilityThreshold` は0である（[ボールの値解決処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L51-L79)、[ロボットの値解決処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/Settings.cs#L95-L124)、[既存の未指定値](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L16-L20)）。既存処理はロボット・ボールそれぞれの `ProcessNoise`、`MeasurementNoise`、`VisibilityHalfLifeSeconds` を0.001以上にする。この6項目では入力0.0001の実効値は0.001であり、画面表示・記録・同値判定も実効値に揃える。両方の `OutputVisibilityThreshold` は0から1の範囲に制限するため、0.0001と0.001は異なる実効値である。有限の入力でも後続計算が非有限になる場合は全体を拒否する。画面固有の上限は追加しない。

### 画面入力の編集

画面では適用中の値と編集値を分ける。自前トラッカーが無効な場合や再生専用の場合は適用・復元・設定切り替えを拒否する。現行の再生専用構成では [設定を無効化する処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/DebugHostReplayOnlyConfiguration.cs#L7-L14) が `Tracker:Enabled` を偽にする。今回の拒否は新設計である。画面要求は適用済み世代と今回明示的に変更した項目を持つ。`null` は今回変更しない意味で、適用済み一時値を消さない。数値の0や設計値とも区別する。未指定項目は現在の一時値を保ち、一時値がなければ起動時解決値を使う。状態取得では起動時解決値・適用済み一時値・世代を分けて返す。画面要求は通信設定と対象外の追跡設定を保つ。値変更により初期化が必要になることを適用前に画面へ表示する。

### 操作の入口

Tracked 画面で値を編集し、変更する項目を明示して要求する。用意する操作は、画面で明示変更、設計値へ戻す操作、設定切り替え、未適用値の取消である。設計値へ戻す要求は対象8項目をすべて明示し、選択中設定のファイル値を使う。未指定の項目だけ既存の追跡処理値に戻す。取消は未適用の画面値または待ち要求だけを対象とし、直前値の復元ではない。

### 記録中の判定

記録開始受付から記録中、停止後の最終書き込みまで、適用・設計値へ戻す操作・設定切り替えを拒否する。画面で編集中の値は捨てず、編集欄に保持する。既存の共通要求受付で拒否し、要求を保留しない。既存の `POST /api/tracker/profile-switch/{profileName}` は HTTP 409 を返し、HTTP 202 を返さない。設定変更の適用待ち・処理中要求がある間だけ、その要求を理由に記録開始を拒否する。全要求の完了後は通常の記録開始条件に従って記録できる。停止指示だけでは変更を許可しない。新しい遠隔変更 API は作らない。現行の [API 実装](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Program.cs#L151-L157) は設定名のみを受け、既存の設定解決に成功して要求を受け付けた場合に HTTP 202 を返す。未登録の設定名は [既存の設定解決処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.DebugHost/Tracking/TrackerConfigurationResolver.cs#L29-L38) で例外となる。この失敗経路は変更しない。記録による拒否時の HTTP 409 は [旧 PR #167 の設計](https://github.com/ibis-ssl/Duck/blob/7cd900fb866138757d0769b67b4e53aa654362c0/Tracker/Design/DebugHost/live-tracker-settings-detail-design.md#記録との関係) に明記された変更である。記録との排他は画面・既存 API 共通の要求受付とする。画面の世代・所有者の照合は画面要求に対する設計であり、API に同じ項目を追加しない。記録外の競合時の応答変更は後述の承認前の新規設計案とする。記録開始と設定変更は同じ制御境界で順序付ける。

### 適用済み世代の照合

要求世代を要求番号と区別し、同値判定・取消の解釈より先に照合する。古い世代は現在値と同じ内容でも拒否し、A の待ち・処理中要求を変えず、B に最新値と世代を返す。世代一致後は取消と待ち・処理中の競合を判定する。

### 待ち・処理中の競合判定

![待ち要求の競合と取消](live-tracker-settings-pending.dio.svg)


| 条件 | 結果 |
| --- | --- |
| 別画面 B が A と同世代で要求 | 画面間競合として B を拒否し、A の要求を保持して B に最新値・世代を返す |
| 画面 A 自身が処理中の値の後に現値 X へ戻す | 同値として捨てず復帰要求を適用待ちの最新1件として保持。先行要求の完了後、同じ制御境界で最新の適用値を基準に記録制約と一括検証を確認し、妥当なら適用。先行する A 自身の適用による世代更新だけを理由に保持済み復帰要求を拒否しない。他画面との競合は拒否する |
| 同じ画面 A で現値 X、処理中 Y の間に新規 Z を要求 | 処理中 Y は変更せず、適用待ちを最新1件 Z に置き換える。要求を複数蓄積しない。置換前検証と不適合時の扱いは既存全体設計と旧設計に明記がなく、後述の承認前の新規設計案で補う（[全体設計の設定切り替え](../Core/tracker-architecture-plan.md#設定プロファイルの切り替え)） |
| 保持中の最終要求と同じ内容を再要求 | 重複要求を作らず、保持中の要求を維持 |
| 明示的な取消 | 待ち要求の所有者を照合する。自身の未適用の待ち要求だけを取り消して終了。処理中要求と適用済み値は維持 |
| 別画面 B による A の要求の取消 | 所有者が異なるため B を拒否し、A の待ち・処理中要求を維持 |

### 一括検証

世代が一致し、競合がない要求を同じ制御境界で検証する。8項目すべての形式・有限性・意味・範囲と後続計算の有限性を確認し、1項目でも不適合なら要求全体を拒否する。部分適用しない。待ち要求は先行処理完了後に最新状態を基準に記録制約と一括検証を確認し、妥当なら適用し、不適合なら全体拒否する。新規要求で待ち要求を置き換える際の検証時点は後述の承認前の新規設計案で補う。

### 新規設計案（承認前）

以下の2件は既存合意に含まれない。設計レビュー時の判断項目であり、本人の承認前は確定仕様として扱わない。

#### 案1：待ち要求の置換前検証と再検証

同じ画面の世代・所有者を照合した後、受付時点で判定可能な全項目の形式、有限性、意味、範囲を一括検証する。妥当な要求のみ同値判定へ進む。処理中 Y は固定し、妥当な要求だけで待ち要求 W を最新1件 Z に置き換える。受付時点で判定できない後続計算や実効状態に依存する条件は、適用直前に当時の実効状態を使って再確認する。

| 条件 | 新規設計案の結果 |
| --- | --- |
| Z の受付時検証が不適合 | Z を拒否。処理中 Y と既存 W を維持 |
| Z の受付時検証が妥当 | Y を維持し、W を Z に置換。W は取り消された状態とする |
| 先行処理の完了後に Z の再検証が妥当 | 設定切り替えと実効値比較へ進み、結果を返す |
| Z の再検証が不適合 | Z 全体を拒否し、適用済み状態を維持。取り消し済み W を自動復元しない |

#### 案2：既存 API と画面要求の調停

![既存 API と画面要求の調停案](live-tracker-settings-api.dio.svg)

画面識別子を持たない既存 API は画面 A を名乗らない。記録中の HTTP 409 は旧設計から継承する。記録外で画面の待ち・処理中要求がある場合も HTTP 409 を返すことは、現行の妥当な設定名に対する HTTP 202 契約からの変更であり、本人未承認の新規提案である。API の入力項目や遠隔変更 API は追加しない。

受付の順序は同じ制御境界で決まり、先に成立した要求の処理を後続の別経路の要求で上書きしない。API 同士は既存全体設計の最新待ち1件・処理中固定の規則に従う。画面と API の競合後、自動再要求は作らず、各要求元が最新状態を確認して明示的に再要求する。

| 受付順・条件 | 新規設計案の結果 |
| --- | --- |
| 記録中に API 要求（旧設計の継承） | HTTP 409。要求を保留しない |
| 画面の待ち・処理中要求が先に成立し、API が後から要求 | HTTP 409。画面の待ち・処理中要求と適用済み値を変更しない |
| API の待ち・処理中要求が先に成立し、画面が後から要求・取消 | 画面要求を競合として拒否し、編集値を保持。API の待ち・処理中要求は変更せず、画面に最新値と世代を返す |
| 記録も画面の待ち・処理中要求もない API 要求 | 既存の設定解決を行い、妥当な設定名の受付成功時は HTTP 202。未登録名の既存失敗経路は変更しない。先行 API が処理中なら処理中は維持し、API の待ち要求は既存規則に従う |
| 先行要求が完了して両経路の競合が解消 | 自動で拒否要求を適用しない。API の再要求は通常受付、画面は最新世代を取得してから再要求する |

### 設定切り替えの判定

| 選択中設定との比較 | 実効値との比較 | 結果 |
| --- | --- | --- |
| 異なる設定 | 同じ、または異なる | 設定切り替えとして未適用値を破棄し、世代を1つ進め、追跡状態を1回初期化 |
| 同じ設定 | 異なる | 値変更として世代を1つ進め、追跡状態を1回初期化 |
| 同じ設定 | 同じ | 世代・追跡状態とも変更しない |

実変更では未処理入力、追跡状態、最新の追跡結果を消去する。出力の `frame_number` と送信元識別情報は維持する。内部の追跡 ID は初期化対象の追跡状態に属し、維持を保証しない。同じ設定内の値変更では UDP 送受信先を維持する。設定切り替えでは選択された設定の起動時上書きを適用する。

### 同じ設定内の値比較

表のとおり実効値が同じなら世代・追跡状態を維持し、異なるなら世代を1つ進めて初期化を1回行う。

### 適用結果

適用後は正規化後の実効値と世代を画面へ返す。記録中に拒否した場合も編集欄の値を保持する。

### 記録用 MCAP

記録受付時点の適用済み設定構成と実効値を固定する。初回入力時に再解決せず、記録途中も書き換えない。その1回分の録画用 MCAP 内に保存し、将来の録画用 MCAP 単体から再生時に復元できるようにする。これは未実装の設計である。既存の録画形式、CaptureOn、capture metadata、補助成果物、起動単位の診断 MCAP は変更・統合しない。旧記録の移行も対象外とする。

### 想定事象

| 事象 | 条件・期待結果 | 受け入れ条件 | テスト |
| --- | --- | --- | --- |
| S-01 | 選択した `default` の設計値 → 説明用起動値1.4 → 画面値0.8 → 明示復元0.462756。10010から11010へ起動時上書きし維持 | AC-01、AC-06 | T-01、T-02、T-06 |
| S-02 | 同じ設定・同じ実効値の要求。世代と追跡状態を維持 | AC-02 | T-05 |
| S-03 | 同じ設定で実効値を変更。世代+1、初期化1回 | AC-02 | T-05 |
| S-04 | 異なる設定へ切り替え、実効値は同じ。世代+1、初期化1回 | AC-03 | T-05 |
| S-05 | 古い世代の B が現在値 X を要求。先に拒否し A を保持 | AC-04 | T-03 |
| S-06 | A の処理中に同世代の別画面 B が要求。B を拒否し A を保持 | AC-04 | T-03 |
| S-07 | 現世代の A が X へ戻す、新規 Z で待ち要求を置き換える、同じ要求を再要求、または自身の待ち要求を取消。別画面 B の取消は拒否 | AC-04 | T-03 |
| S-08 | 記録中に適用を拒否。編集値を画面に保持 | AC-05 | T-04 |
| S-09 | 複数値の一部が不適合 | AC-01 | T-02 |
| S-10 | 記録開始時の設定構成と実効値を固定し、将来の記録単体から復元 | AC-07 | T-07 |
| S-11 | 自前トラッカー無効または再生専用で適用要求 | AC-08 | T-08 |
| S-12 | 0.8秒の適用後、同じ画面と最新状態の別画面が別項目を更新。復元後も同様 | AC-06 | T-01 |
| S-13 | 未指定、明示した0、明示復元、ファイル未指定、2回目の復元 | AC-02、AC-06 | T-01、T-05 |
| S-14 | ロボット・ボール各3項目の0.0001と0.001は実効同値。両方の `OutputVisibilityThreshold` は異値 | AC-01、AC-02 | T-02、T-05 |
| S-15 | 設定変更の待ち・処理中と完了後、記録開始先行と最終書き込み中 | AC-05 | T-04 |
| S-16 | 実変更前の初期化表示と適用後の次の追跡出力 | AC-02、AC-03 | T-06 |
| S-17 | 承認前の案1：Z の受付時不適合・適用直前不適合 | AC-09 | T-09 |
| S-18 | 承認前の案2：画面と API の受付順を反転し、競合解消後に再要求 | AC-10 | T-10 |

## 受け入れ条件

- AC-01: 8項目を一括検証し、すべて妥当な場合だけ全体を適用する。画面独自の上限を追加しない。妥当な0と未指定を区別し、ロボット・ボール各3項目（`ProcessNoise`、`MeasurementNoise`、`VisibilityHalfLifeSeconds`）の0.0001と0.001は実効値0.001として表示・記録・比較する。両方の `OutputVisibilityThreshold` では異値として扱う。
- AC-02: 同じ設定の同値適用は世代・追跡状態を維持する。値変更は世代を1つ進め、初期化を1回行う。初期化は適用前に予告し、未処理入力・追跡状態・最新結果を消去し、`frame_number` と送信元識別情報を保持する。次の追跡出力に適用値を反映する。
- AC-03: 異なる設定への切り替えは実効値が同じでも世代を1つ進め、初期化を1回行い、未適用値を破棄する。
- AC-04: 古い世代は同値より先に拒否する。同世代の別画面要求は既存要求を維持して拒否し、現世代の同画面復帰は保持する。同画面の新規要求は処理中要求を維持し、適用待ちの最新1件だけを置き換える。同内容を重複させない。取消は所有者を照合し、自身の未適用の待ち要求だけに適用する。別画面 B の取消は A の要求を維持して拒否する。
- AC-05: 記録中の適用・復元・切り替えを拒否し、画面の未適用編集値は保持する。既存 API は記録による拒否時に HTTP 409 を返し要求を保留しない。設定変更が適用待ち・処理中の間は記録開始を拒否する。全要求の完了後は通常の記録開始条件に従って許可する。記録開始が先なら最終書き込みまで設定変更を拒否する。
- AC-06: 設計値へ戻す操作は8項目だけに作用し、設定ファイルと通信設定は不変。`default` 10010、`sim` 11010、`fast` 10011 の選択値を正しく保つ。別項目のみの変更で0.8秒と明示復元後の0.462756秒を維持する。未指定は現値保持、有効な0は明示適用、復元はファイル値または未指定時の既存処理値とする。2回目の復元は世代・状態不変。
- AC-07: 将来の録画用 MCAP は設定構成と実効値を単体で復元できる。受付時に固定し、初回入力時と記録途中に再解決しない。既存 CaptureOn と保存契約は変更しない。

- AC-08: 自前トラッカー有効時のみ適用できる。無効・再生専用では適用・復元・設定切り替えを拒否する。

- AC-09（案1・承認前）: 受付時不適合では Y と W を保持し、妥当なら W を Z に置換する。適用直前の再検証で不適合なら Z を拒否し W を自動復元しない。
- AC-10（案2・承認前）: 記録外の画面要求との競合で API は HTTP 409。逆順では画面を拒否し API 要求を保持する。競合なしで既存の設定解決に成功した場合の202と未登録名の既存失敗経路、記録中409、API 同士の既存規則を維持し、拒否要求を自動適用しない。

## テスト内容

| テスト ID・目的 | 対応する受け入れ条件 | 方法 | 期待結果 |
| --- | --- | --- | --- |
| T-01: 設定値・復元 | AC-06 | 3設定、`default` の0.462756→1.4→0.8→0.462756、10010→11010の起動時上書き、0.8秒と復元後の0.462756秒で同画面・最新状態の別画面から別項目のみを更新。未指定、明示0、ファイル未指定の復元、2回目の復元 | 対象外の値、ポート11010、ファイル保持。未指定は維持、0は適用、復元はファイル値または既存処理値。2回目は世代・状態不変 |
| T-02: 入力検証 | AC-01 | 妥当な8項目の一括適用、形式不正、非有限、意味範囲外、ロボット・ボール各3項目と両方の `OutputVisibilityThreshold` の0.0001と0.001、後続計算が非有限となる値を含む複数項目を要求 | 妥当な値は全体適用し、実効値に正規化する。下限のある6項目では0.0001と0.001は実効同値で表示・記録・比較を揃える。両方の `OutputVisibilityThreshold` は異値を保つ。不適合なら全体拒否 |
| T-03: 世代・競合 | AC-04 | 古い世代 B、同世代 B、A の現値復帰、現値 X・処理中 Y・適用待ち W に対する新規 Z、同内容再要求、A と B の取消を確認 | 世代照合優先。A の復帰は保持後に改めて検証・適用。Y を維持し、W を Z に置き換えて最新1件だけ保持。重複を作らず、A 自身の未適用要求のみ取消。B の取消は拒否し A を保持。Z の受付時検証と不適合時の W の扱いは承認前の T-09 で確認する |
| T-04: 記録制約 | AC-05 | 設定変更が適用待ち、処理中、全要求完了後の場合と記録開始先行を個別に確認。停止指示後の最終書き込み中も編集、適用、復元、切り替え、既存 API を確認 | 待ち・処理中だけ記録開始拒否。全要求完了後は通常の記録開始条件に従って許可。記録先行なら最終書き込みまで適用系拒否、編集値保持。既存 API は記録による拒否時409、保留なし。記録外の画面との競合は承認前の T-10 で確認。API の入力項目を増やさない |
| T-05: 同値・実変更・切替 | AC-02、AC-03 | 同設定の同値・値変更、6項目と両方の `OutputVisibilityThreshold` それぞれの0.0001から0.001への要求、2回目の復元、異なる設定で同じ実効値を個別に確認 | 同値および下限のある6項目での0.0001と0.001の実効同値、2回目の復元は世代不変・初期化なし。両方の `OutputVisibilityThreshold` は異値として世代更新・初期化1回。値変更と切替は各1回だけ世代+1・初期化 |
| T-06: 追跡状態・通信先 | AC-02、AC-03、AC-06 | 適用前表示、同一設定の実変更と別設定切替で未処理入力・追跡状態・最新結果、次の追跡出力、通信先・`frame_number`・送信元識別情報を確認 | 初期化予告と1回の消去、次の出力に新値。内部追跡 ID の維持は保証しない。番号と識別情報を保持。同一設定では通信先維持 |
| T-07: 将来の記録復元 | AC-07 | 受付時と初回入力時、記録途中の設定解決を比較し、録画用 MCAP 単体の読み戻し・再生を計画 | 受付時の値を固定し再解決なし。単体に保存した設定構成・実効値を復元。既存記録形式は不変 |
| T-08: 画面状態 | AC-08 | 自前トラッカー有効・無効と再生専用で適用、復元、設定切り替えを確認 | 有効時のみ適用可能。無効・再生専用では拒否 |
| T-09: 案1（承認前） | AC-09 | Y 処理中・W 待ちの状態で受付時に不適合な Z、妥当な Z、適用直前に不適合となる Z を個別に要求 | 不適合受付は W と Y を維持。妥当なら W を Z に置換し、直前の再検証失敗では Z を全体拒否、W の自動復元なし |
| T-10: 案2（承認前） | AC-10 | 記録中、画面待ち・処理中に API、API 待ち・処理中に画面の適用・取消、API 同士、競合解消後の明示再要求、競合なしで登録・未登録の設定名を確認 | 画面先行は409、API 先行は画面拒否と API 要求維持。記録中409、競合なしで設定解決に成功した場合は202、未登録名の既存失敗経路は不変。API 同士は処理中固定・待ち最新1件。自動再要求なし。別経路の要求と適用済み値を上書きしない |
