# RuntimeHost の練習領域と試合録画（#278）

[親課題 #27](https://github.com/ibis-ssl/Duck/issues/27) ／ [仕様とフィールド図](../Tracker/Design/Core/Details/tracker-architecture-observation-region.md) ／ [試合録画の契約](../Tracker/Design/DebugHost/match-recording-design.md)

## 何を直したか

基点は `6a44de28cf28989f2f786c2d2aa90c924386fa9a`。#171 の設計と #225 の追跡部分はあったが、起動時に練習領域を指定できず、手動で矩形を渡しても録画には「全域」と書かれていた。

- 単体 RuntimeHost の起動時に四辺を検査し、再読込される設定とは分けて保持する。プロファイルの変更でも最初の領域を渡す。
- 追跡前の生パケットは従来どおり残す。録画開始時と設定変更時に MCAP の実効設定 `AreaSelection` へ、全域か矩形かと、矩形ならその四辺を保存する。
- 読み戻し時は座標系、単位、有効状態、四辺と設定の世代間の一致を検査する。欠落や矛盾を「全域」に読み替えない。

通常レビューで、標準の JSON 読み込みでは空オブジェクトと明示の `null` が同じ値になると分かった。実際に起動すると、空オブジェクトでも YAML の矩形が解除された。そこで通常の値と同じ読み取り内容から領域の構造を調べ、空オブジェクト、配列、座標の型違いを起動前に拒否する。明示の `null` と正当な上書きは維持した。

## 1 本だけを持ち出した試験

`StartupRegion_SurvivesReloadAndTravelsWithUnfilteredPackets` で配布時と同じ YAML の合成、サービス登録、受信処理、追跡、試合録画を通した。パケットはソケットではなく受信処理の入口にバイト列で渡した。別のディレクトリへ MCAP だけをコピーし、設定ファイルと元の録画を含む作業ディレクトリを破棄してから読んだ。

| 試験 | 矩形を指定 | JSON の null で全域に戻す |
| --- | --- | --- |
| 起動時の実効範囲（mm） | X = −20 ～ 20.5、Y = −30 ～ 30 | 全域 |
| 毎回送信する黄ロボット | 7 番 X = 10、8 番 X = 200 | 同左 |
| 追跡結果 | 各フレーム 1 台、X = 10。ボールも X = 10 | 各フレーム 2 台 |
| 生入力 | 3 パケットとも送信したバイト列と一致。2 台・2 球とも残存 | 同左 |
| 実効設定 | 初期・変更後とも同じ矩形 | 両方とも全域 |

2 回目の受信前に互換 JSON の X 上限を 400 に変更した。3 回目の前に JSON の領域を空オブジェクトに変え、近接 ID 判定の有効化を同時に指定した。運転中に領域は変更されず、近接 ID 判定だけが変わった。

## 検証と残件

.NET SDK 10.0.401、Linux、対象フィルターで **156 件成功**。起動時の欠落・不正値、上書き順、録画の不整合、既存の全域録画、受信順、観測領域に関する既存の回帰試験を含む。

RuntimeHost の実プロセスを使い、JSON の不正な領域指定 9 例が終了コード 2 となり、受信開始ログ、診断用・録画用ディレクトリが作られないことを確認した。正当な JSON の省略、上書き、`null` はサービス登録とホスト構築を通して実効値を確認した。

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --filter 'FullyQualifiedName~RuntimeMatchRecording|FullyQualifiedName~RecordingMcap|FullyQualifiedName~CaptureReplayTests|FullyQualifiedName~RuntimeTrackerConfiguration|FullyQualifiedName~RuntimeHostOperationLoop|FullyQualifiedName~RuntimeHostServiceCollection|FullyQualifiedName~RuntimeRobotTracking|FullyQualifiedName~TrackerCoordinator|FullyQualifiedName~RuntimeVisionReceiver|FullyQualifiedName~RuntimeHostYamlTests|FullyQualifiedName~TrackerEngineObservationRegionContractTests|FullyQualifiedName~TrackerCoordinatorResetAndProfileTests'
```

初回の試験では更新順を表す世代名を通番と誤認し、テスト 2 件が失敗した。格納された世代 ID で読むようテストを直して再確認した。

今回の対象は単体 RuntimeHost と MCAP の保存・読み戻し。実機のネットワーク試験、AppHost の試合、DebugHost での指定、再生画面の表示は検証していない。
