# 練習用の観測領域

[全体設計の「練習用の観測領域」](../tracker-architecture-plan.md#練習用の観測領域課題27)を詳述する。対象は練習で使う長方形の判断領域と、その追跡・記録・閲覧への適用である。

## 目的

同じ番号のロボットや複数のボールが同時に検出されても、練習に使う領域の外にある観測を追跡候補の選定と状態更新に使わない。画面で隠すだけの処理にはせず、`TrackerEngine.CommitGroup` 内で候補選定に使う追跡用観測だけを領域で絞る。一方、後から全域を確認できるよう、録画には未加工入力全域を残す。

## 追跡全体のどこか

観測領域は `Tracker.Core` の追跡処理内に置く。検出情報群を観測時刻で統合した後、ボール・ロボットの追跡候補を選ぶ前に、追跡用観測だけを領域で絞る。全体図では、青枠が `Tracker.Core` の処理、灰色枠が入出力を表す。観測領域は青枠の `TrackerEngine.Update` から呼び出される `TrackerEngine.CommitGroup` の処理位置に置く。

![全体図上のトラッカーと入出力](https://github.com/ibis-ssl/Duck/blob/6c85b004f98b728dde959ba5676fe60ac91beac9/Tracker/Design/Core/Figures/tracker-core-overview.dio.svg)

| 全体図の処理 | 関連する実装箇所 | 仕様上の責務 |
| --- | --- | --- |
| 追跡を更新 | [`TrackerEngine.Update`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.Core/Engine/TrackerEngine/TrackerEngine.cs#L40)、[`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101)、[`UpdateCameraBallTrackStates`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L11)、[`UpdateCameraRobotTrackStates`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L11) | `CommitGroup` の処理位置で、時系列処理により確定した検出情報群から追跡用観測を作る際に領域を適用する。ロボットは `CollectCameraRobotObservations` の候補登録、番号間の近接判定、カメラ間の外れ値除外より前に絞る。ボールは信頼度順の対応付けと追跡状態の生成より前に絞る。 |

以下は設計上の後続範囲であり、[#229](https://github.com/ibis-ssl/Duck/pull/229) 時点では起動設定から領域を指定できない。

両ホストの設定解決は `Tracker.ObservationRegion.MinXMm`、`MaxXMm`、`MinYMm`、`MaxYMm` を `TrackerEngineSettings` へ渡す。設定の複製・比較や設定プロファイルの切り替えでも領域を保持する。`Tracker.CaptureReplay` の再計算も同じ追跡処理内の領域適用を通る。

## 記録・通常再生・再計算の違い

| 処理 | 使うデータと領域の扱い |
| --- | --- |
| 練習中の追跡と記録 | 全域の未加工入力を録画し、追跡候補の選定前に領域内の観測だけを使う。判断領域の有効／無効状態と、有効時の矩形は入力と同じ自立MCAPに記録する。 |
| 保存結果の通常再生 | 保存済み追跡結果はそのまま再生し、録画時の領域を表示して確認する。保存済み結果へ領域を適用し直さない。 |
| 録画時入力からの再計算 | 同じMCAPの未加工入力を使い、同MCAPに記録した領域を追跡候補選定前に適用する。録画後の領域変更や、別の明示設定による領域上書きは行わない。 |

### 処理の流れ

![未加工入力の記録、保存結果の再生、録画時入力からの再計算](../observation-region-flow.dio.svg)

図の青枠は受信・録画入口・再計算入口、橙枠は全域入力と判断領域を含む自立MCAP、緑枠は保存結果の通常再生と追跡前の領域適用位置を表す。
図中の処理名と表の処理名を揃え、関連する実装箇所と仕様上の責務を分けて示す。

| 処理名 | 関連する実装箇所 | 仕様上の責務 |
| --- | --- | --- |
| 受信 | [`VisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.DebugHost/Vision/VisionReceiverService.cs#L65) | 受信時刻を付けた入力を録画入口とデコード処理へ渡す。 |
| 録画入口 | [`VisionPacketCaptureWriter.Capture`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.DebugHost/Vision/VisionPacketCaptureWriter.cs#L33) | デコードや追跡より前に受信した全域のパケットを録画する。 |
| 自立MCAP | MCAP記録形式 | 全域の未加工入力と判断領域の状態を同じMCAPに記録する。 |
| 保存結果の通常再生 | [`Diagnostics.razor`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor#L1)、[`SelectReplayTimelineTick`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor.cs#L248) | 保存済み結果を再生し、記録時領域を表示して確認する。追跡結果に領域を適用し直さない。 |
| 同じMCAPの未加工入力から再計算 | [`Tracker.CaptureReplay` CLI](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.CaptureReplay/Program.cs#L3)、[`CaptureReplayRunner.Run`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.CaptureReplay/CaptureReplayRunner.cs#L14) | 同じMCAPから未加工入力と判断領域を取得し、記録時の領域で再計算する。 |
| 候補選定前に記録時領域を適用 | [`TrackerEngine.CommitGroup`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.Core/Engine/TrackerEngine/FrameCommit.cs#L101)、[`UpdateCameraBallTrackStates`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.Core/Engine/TrackerEngine/BallTracking.cs#L11)、[`UpdateCameraRobotTrackStates`](https://github.com/ibis-ssl/Duck/blob/bd9e541731f524eabaf84b06577fe9e7f97b880e/Tracker/Tracker.Core/Engine/TrackerEngine/RobotTracking.cs#L11) | `CommitGroup` の処理位置で、追跡状態更新関数に渡す候補観測を作る前に記録時領域を適用する。 |

## 具体例

緑枠は練習領域、灰色の外枠は競技フィールド全体を表す。SSL-Vision 座標（mm）で観測中心を判定し、緑枠の四辺と角も領域内に含める。外側の観測は追跡に使わず、元の入力には残す。

![SSL-Vision 座標で示した練習領域の四辺と、内外の背番号7の観測](../Figures/observation-region-field-example.dio.svg)

後続で使う設計上の設定例。既存のホスト設定と同じJSONの階層で、`Tracker.ObservationRegion` の4値を示す。未設定の場合は全域を追跡対象とする。

```json
{
  "Tracker": {
    "ObservationRegion": {
      "MinXMm": -3000,
      "MaxXMm": 3000,
      "MinYMm": -2000,
      "MaxYMm": 2000
    }
  }
}
```

[#229](https://github.com/ibis-ssl/Duck/pull/229) の実装範囲は `Tracker.Core` での領域適用まで。現行のホスト起動設定からは指定できない。実効領域のMCAP保存、通常再生時の表示、実効領域を使う再計算は後続の実装範囲となる。

| 観測 | 座標 | 領域内外 | 追跡と記録 |
| --- | --- | --- | --- |
| 黄ロボット、背番号 7 | `(2500, 500)` mm | 内側 | 未加工入力を録画し、追跡候補に使う。 |
| 黄ロボット、背番号 7 | `(4200, 500)` mm | 外側 | 未加工入力には残すが、候補選定と観測更新には使わない。内側の同番号ロボットを抑制しない。 |
| ボール | `(0, 0)` mm | 内側 | 未加工入力を録画し、追跡候補に使う。 |
| ボール | `(0, 2300)` mm | 外側 | 未加工入力には残すが、候補選定と観測更新には使わない。 |

後続の設計では、同じMCAPに内外の全観測と録画時の矩形を残す。記録済みの矩形で再計算すると、この例の外側の背番号7は追跡候補に入らない。

## 制限事項

- 領域は起動時に指定する軸に平行な長方形で、座標は SSL-Vision の `X`、`Y` と同じフィールド座標（mm）を使う。設定項目は `Tracker.ObservationRegion.MinXMm`、`MaxXMm`、`MinYMm`、`MaxYMm` とする。項目を省略するか `null` にすると全域を対象にする。有効時は4つの有限値が必要で、各軸の最小値が最大値を下回らなければならない。不正値は起動時に拒否する。領域変更にはプロセスの再起動が必要である。
- 判定対象はボールとロボットの観測中心である。高さ、向き、半径、信頼度、描画座標変換、公式出力時の単位変換は判定に使わない。フィールド形状の受信前でも判定できる。
- 判断領域の状態と有効時の矩形は、全域の未加工パケットと同じ自立MCAPに記録する。領域用の別ファイルは追加しない。記録で「機能無効」が明示されていれば再計算は全域を使う。一方、必要な判断領域の状態や有効時の矩形が欠けていれば再計算を拒否し、全域扱いに置き換えない。保存結果の再生では領域の記録がなければ領域を確認できないことを示す。
- 領域適用は追跡用観測だけに限る。元の検出情報群を保持し、カメラID、入力番号（`FrameNumber`）、観測時刻も維持する。全観測が領域外でも時系列の並べ替え、統合、確定処理は進める。
- 領域外の観測は欠測として扱う。既存の状態減衰、削除、出力可視性の規則を維持し、別の時計による失効は加えない。対象の推定位置が一時的に領域外へ出力される場合がある。
- 練習領域の境界は競技フィールドの境界ではない。`BallLeftField` は主対象ボールとフィールド形状で判定し、練習領域を退出判定に使わない。領域外の観測を除外すると実際のフィールド退出を検出する情報が欠ける場合があるため、その正確性が必要な運用では領域を無効にする。

## 受け入れ条件とテスト計画

| 確認 | 期待する結果 |
| --- | --- |
| 領域内外に同じ背番号、複数の球、複数カメラの検出を置く | 領域外の観測が候補登録、近接判定、外れ値除外、状態更新に影響しない。 |
| 四辺・角・直外、不足値、非有限値、軸ごとの逆転を確認する | 四辺と角を領域内に含め、直外を除外する。不正な設定は起動時に拒否する。 |
| 全域の未加工入力と領域状態を録画して読み返す | 両方が同じ自立MCAPにあり、別ファイルを必要としない。 |
| 保存済み結果の通常再生 | 記録時の領域を表示して確認し、追跡結果は絞り込み直さない。 |
| 同じMCAPの未加工入力から再計算する | 記録時の領域を追跡前に使い、後からの領域上書きを認めない。必要な領域データの欠落時は拒否し、明示された機能無効だけを全域として扱う。 |
| 全観測を領域外にする、または対象を領域内から外へ移す | 時系列確定は継続し、既存の状態失効規則に従う。練習領域の境界で `BallLeftField` を発生させない。 |
