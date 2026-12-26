# DebugHost 手動録画：Viewer 形式 v2 の検証

対象：Duck #376 / Issue #226。検査したコードは `270ac1b`（main `de77fc8f` 追従後）。[設計](../Tracker/Design/DebugHost/capture-on-recording-design.md)・[ホスト通し試験](../Tracker/Tracker.Tests/DebugHostCaptureHostTests.cs)・[再生と破損の試験](../Tracker/Tracker.Tests/DebugCaptureReplayTests.cs)。

## 1本だけを別のViewerに渡す

1. Linuxの実DebugHostをライブモードで起動し、画面と同じ録画コントロールで開始。ループバックのUDPで生Visionと公式Trackerを入力した。既知の2配信元に加え、別プロセスで実際の `Tracker.RuntimeHost` も起動し、その公式出力を受信した。
2. 録画を停止し、録画用ディレクトリに完成したMCAPが1本だけあることを確認。別名で空フォルダへコピーし、条件の違う再生専用DebugHostを起動した。設定ファイル・旧録画の付随ファイルはコピーしなかった。
3. 診断一覧から録画を読み、次の値を照合した。読み取り前後のコピーのSHA-256も一致した。

| 対象 | 入力／録画時 | 復元結果 |
|---|---|---|
| ボール比較距離 | 0.75 m（再生先の設定は3.5 m） | 録画の表示には0.75 mを採用 |
| Vision・Tracker受信 | 独立に割り当てたUDPポート | 録画時の両ポート番号が一致 |
| 生Vision | ボールX 2,345 mm | 表示標本で2,345 mm |
| 公式Tracker | 同名 `shared`、UUID `own-A`／`other-B`、同じ時刻11.25 s、X 1.5／2.75 m | UUID別に2系列を復元。自チーム標本は1,500 mm、記録した時差から復元した受信時刻も一致 |
| 実RuntimeHost | 別プロセスの `actual-runtime` がVisionを受けて配信 | このUUIDの実フレームを同じ録画の標本から取得 |
| 受信専用境界 | 再生専用ホスト、旧プロファイル切替POST | Vision・Tracker受信サービス0、POSTはHTTP 409 |

v2に保存するのはViewer自身が使った受信・比較・記録設定。公式Trackerが内部計算設定を送っていない場合、画面には「配信元から未提供」と表示する。位置が一致したのは保管・復元の検証であり、実機の追跡精度の評価とは別である。

## 互換性・失敗時

録画開始直後に停止した空録画、遅着と受信世代切替、完成前の `.partial`、破損した記録、正常A→破損→正常Bの再生、読み取り専用の旧v1、旧付随ファイル、ホスト起動時に生成する診断MCAPの分類を関連テストで検査した。新しい手動録画だけをv2で書き出す。RuntimeHostの試合録画とCoreはmainに対する製品差分ゼロ。

## 再実行と範囲

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~DebugHostCaptureHostTests|FullyQualifiedName~DebugCaptureArchiveTests'
```

.NET 10 Releaseで関連180件を検査。既定受信設定では179件成功。残り1件は、このクラウド環境で既存RuntimeHostのマルチキャスト受信用NIC列挙が `Operation not permitted` となった。受信先だけ `VisionReceiver__MulticastAddress=127.0.0.1` とした同じ180件は全件成功。実機のマルチキャスト、Windows、実ブラウザー操作は今回の検証範囲外。画面文言はコンポーネントのHTML描画で検証した。

## 通常レビューの指摘への対応

- N376-1: 録画開始前に受信した自チームパケットの表示標本を、記録済みの配信名・UUID付きで選択できるようにした。元のUDPパケットが録画内にない場合は、標本の座標と「対応なし」を同時に表示する。
- 回帰試験では録画前の自チーム（ER / own-A、X 1500・Y 2250 mm）、録画中の同名別UUID（other-B、X 3000・Y 2250 mm）を切り替えた。自チームに戻って次の標本に進み、自チームの記録がない場合には座標が消えることも確認した。
- N376-2: 受信専用Viewerの実シグネチャとXMLコメントを揃え、旧形式の標本停止／追加処理と再生・照合用の補助手順を説明した。
- 修正したコード `df35278` に対し `FullyQualifiedName~DebugCaptureArchiveTests` を Release で実行し、51/51成功。画面選択は Blazor の描画とイベントを用いた回帰であり、実ブラウザー操作は範囲外のまま。
