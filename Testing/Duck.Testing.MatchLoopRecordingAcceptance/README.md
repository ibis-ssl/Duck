# 試合診断の HTTP・録画読み戻し試験

通常の試合は起動せず、RefereeDriver が合成観測から生成した試合診断を AppHost の送信キューから RuntimeHost の実 HTTP 待受へ送ります。正常停止後は製品の読み戻しを別プロセスで実行します。Docker や実機は不要で、GC に指令を送りません。

## 実行

サブモジュールを取得済みの作業コピーのルートで、.NET 10 SDK を使います。

```text
dotnet run --project Testing/Duck.Testing.MatchLoopRecordingAcceptance -c Release -p:DuckHostRuntimeProfile=true -p:AspireUseCliBundle=false
```

| 環境 | 成功条件 |
| --- | --- |
| Windows | 周回3件の送信が HTTP 202。確定 MCAP 1本に継続・終了判定に対応する周回3件と終了結果1件があり、入力の元時刻と理由を保持。書き込み世代だけが異なる台帳コピーは製品が拒否。 |
| Linux など | RuntimeHost のヘルス確認が成功し、試合診断の要求が HTTP 404、診断の受理が0件。Windows の録画経路は成功扱いにしない。 |

試験専用の一時領域とループバックだけを使います。通常のテスト実行には組み込まず、上の手順で明示実行します。
一時ディレクトリ名にピリオドが含まれても、録画の識別子はディレクトリ名から生成しません。
