# Docker CLI 終了確認テストの安定化

## 原因

[#270のCI](https://github.com/ibis-ssl/Duck/actions/runs/49471618643/job/152293119062) と[別PRのCI](https://github.com/ibis-ssl/Duck/actions/runs/49417683504/job/152109474175) は同じ既存テスト・同じ総期限超過分岐で失敗した。対象の実装とテストは当時の両PRと main で同じ版だった。実Dockerは起動しない。CI上の具体的な遅延要因は未特定。

隔離した疑似プロセス試験では、ワーカーを890msで再開すると成功し、1,120msと1,200msで再開した場合に同じ例外になった。

## 変更

終了期限の通知と残り時間の計算に同じ時計を使い、対象テストだけ既存の手動時計で749msから750msへ進める。通常運用はシステム時計のまま。1秒の総期限、250msの回収枠、期限超過後に待ち直さない動作は変えない。キックオフ処理は対象外。

## 検証

- FA780／.NET SDK 10.0.405: `dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --filter "FullyQualifiedName~DockerCliCommandRunnerProcessTests"`、10件成功。
- 隔離した時刻制御の5条件と、取消・期限超過などのガード3条件が成功。
- 公開版の自動CIと独立レビューは別途確認する。この変更だけで #270 の通常試走や #239 の完了とは扱わない。
