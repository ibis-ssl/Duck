# 得点後のボールを中央へ戻す試験（#280）

対象は [#203](https://github.com/ibis-ssl/Duck/issues/203) の Windows 標準試合です。[旧案 #204](https://github.com/ibis-ssl/Duck/pull/204) の試走記録を参考にし、現行の `main`（`6a44de28`）の配置処理を使います。実装は `78891a6d`、録画の判定は `cf1a68e1` です。

## 調べたこと

2026-12-12 の旧試走 `local-20261212T001118Z-0aa15e725e5443faa720dee0e3a6490b` の GC 履歴で、同じ停止中に得点が更新されました。得点した瞬間だけを見ると、その後の中央待ちを見落とします。

| 履歴 ID | 試合の状態 |
| --- | --- |
| 56–58 | プレー中から `HALT` へ。青が得点し、0–0から1–0に変化 |
| 59–63 | `STOP`、指定位置は中央、次は黄のキックオフ |
| 64–66 | 黄のキックオフ準備、`NORMAL_START`、プレー再開。時計は残り約92秒から約89秒に減少 |

これは旧試走の履歴であり、今回の版の実試合結果ではありません。GC の履歴だけでは送信による位置の変化は分からないため、[録画の判定](../Testing/Duck.Testing.AppHost/WindowsGoalCenterRecording.cs)では Vision と審判 UDP を別々に確認します。録画を読み取るのは試合後です。

## 実装と確認

[中央戻しの判定](../Testing/Duck.Testing.AppHost/WindowsGoalCenter.cs)は、得点が確定した `HALT` から直後の `STOP` へ進むケースと、最初に `STOP` で得点が見えるケースを扱います。正式配置のための次の指令を先読みせず、通常の観測ループで中央待ちが続いたときだけ送信します。[設定と確認箇所](../Testing/duck-development-udp-design.md#得点後のセンター戻し)

Windows、.NET SDK 10.0.405 で以下の関連試験が **527件成功、失敗・スキップなし** でした。Linux 専用 CLI を実行する1件はフィルターで除外しています。

- [審判系列](../Tracker/Tracker.Tests/WindowsDevelopmentMatchTests.cs)：試験用の審判パケットと GC 応答を本番の読み取り処理に通しました。青・黄の得点、得点訂正、中央の座標欠落、指令変更、配置の優先を確認しました。送信内容はボールだけです。中央戻しの有効・無効どちらでも、場外配置、担当交代、両者失敗後の再配置を確認しました。
- [録画](../Tracker/Tracker.Tests/WindowsMatchMcapArchiveTests.cs)：試験用の Vision と審判パケットを録画処理で変換し、MCAP の添付を読み戻しました。中央を観測せず再開、中央を観測しても再開しない、別指令に切り替わる、時計が進まない場合を区別しました。開始前・開始時刻・開始後の中央観測、正式配置直後の観測、送信前の最新撮影（100秒）より古い撮影（97・98秒）が遅れて届くケースは、行を入れ替えても同じ結果です。古い撮影の後に新しい撮影が2回届けば中央観測を記録し、1回だけなら記録しません。修正前の8件の誤判定を再現し、修正後にこの20ケースが通ることと、元の審判・Vision の行と順序が変わらないことを確認しました。
- [設定](../Tracker/Tracker.Tests/AppHostYamlTests.cs)：旧設定での既定値、明示的な上書き、不正な値の拒否、対象外構成での無効化を確認しました。

### 送信完了より先に審判が進む場合

ボールを動かす要求を送ってからローカルの完了時刻を記録するまでに、審判が次へ進む場合があります。過去の録画の受信間隔を使った合成試験で、正式配置が完了の2 ms前、中央の観測が完了の約21 ms後でも、修正前は中央到達に含めていました。この版で実試合中に起きたという証拠ではありません。

追加の変換試験12件では、正式な配置指令と試合開始を完了の2 ms前、同時、1 ms後、中央観測より後に置き、行順も反転しました。送信判断時の `STOP` より新しい同じ GC の通知は、送信完了前でも確認します。一方、中央観測に使う Vision は送信完了後、開始や別の指令より前に限ります。古いパケット、古い指令番号や指令時刻、別の GC は境界にしません。修正前は12件中6件が失敗し、修正後は正順・逆順ともすべて通りました。試合制御は変更していません。

```text
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore -p:DuckHostRuntimeProfile=true -m:3 --filter "(FullyQualifiedName~WindowsDevelopmentMatchTests&FullyQualifiedName!~LegacyControlOptionStaysSilentWhileEvidenceOptionWritesPlacementReceipt)|FullyQualifiedName~AppHostYamlTests|FullyQualifiedName~WindowsOfficialPlacementHandoffTests|FullyQualifiedName~WindowsMatchMcapArchiveTests|FullyQualifiedName~WindowsMatchRecordingTests|FullyQualifiedName~WindowsMatchVisionSettingsTests|FullyQualifiedName~RefereeDriverFixtureTests|FullyQualifiedName~CraneFixtureSettingsTests|FullyQualifiedName~SimulatorBallPlacementFixtureTests|FullyQualifiedName~MatchTerminationAcceptanceTests"
```

## 残る確認

この版で Windows 標準試合を起動し、実際の得点後に中央の観測と審判によるキックオフが同じ録画に残るかは未確認です。実試合での再生や音も検証していません。場所が不明な場合に補助はしません。場外補助を正式指令の処理から独立させる設定は含みません。#203 はこの変更だけでは閉じません。

固定版の GC ソースでは、[配置先だけを書き換える処理](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/internal/app/statemachine/change_placementpos.go#L5-L8)があり、同じ `STOP` の指令番号・時刻で座標だけが変わり得ます。録画の添付はこの変更を別指令として扱いません。指令時刻だけが変わる `NORMAL_START` も別指令として扱いませんが、固定版の GC は[番号と時刻を一緒に更新する](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/internal/app/publish/messagegenerator.go#L88-L110)ため、通常の通知で後者が起きる経路は見つかっていません。
