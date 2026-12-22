# 試合診断の HTTP・録画読み戻し試験

RefereeDriver が合成観測から生成した試合診断を、AppHost の送信キューから RuntimeHost の実 HTTP 待受へ送ります。正常停止後は製品の読み戻しを別プロセスで実行します。試合側は合成入力に置き換えるため、Docker、実機、Game Controller の起動は不要です。

## 実行

サブモジュールを取得済みの作業コピーのルートで、.NET 10 SDK を使います。

```text
dotnet run --project Testing/Duck.Testing.MatchLoopRecordingAcceptance -c Release -p:DuckHostRuntimeProfile=true -p:AspireUseCliBundle=false
```

| 環境 | 成功条件 |
| --- | --- |
| Windows | 周回3件の送信が HTTP 202。確定 MCAP 1本に継続・終了判定に対応する周回3件と終了結果1件があり、入力の元時刻と理由を保持。書き込み世代だけが異なる台帳コピーは製品が拒否。 |
| Linux など | RuntimeHost のヘルス確認が成功し、試合診断の要求が HTTP 404、診断の受理が0件。この結果は Linux 側で診断用 HTTP が無効なことを示す。 |

試験専用の一時領域とループバックだけを使います。この試験は上のコマンドで個別に実行します。録画の識別子は試行ごとに発行します。
