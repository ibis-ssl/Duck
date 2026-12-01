# Duck #181 実装・検証・通常レビュー報告

## 対象と状態

- Issue: [#181](https://github.com/ibis-ssl/Duck/issues/181)
- Draft PR: [#182](https://github.com/ibis-ssl/Duck/pull/182)、`task/issue181-relay-dispose-idempotent`、base `main`
- base SHA: `a89f4a753a9e84b9df880e1c064178ed180da6fb`
- 通常レビュー対象: `e38f5d4647b819ceeb3f4f97265c73d2ee2ffa06`
- 実装コミット: `4d7f21f445a8381f7021c034ab07d3219b5cc785`
- NR-001 証拠補強コミット: `e38f5d4647b819ceeb3f4f97265c73d2ee2ffa06`
- 通常再レビュー: 合格、必須指摘 0 件。NR-001 は解消済み。
- 独立最終レビューは未開始。本報告は通常工程の記録であり、独立最終レビューの予約・報告ではない。

## 目的と範囲

同一 `SimulationControlDatagramRelay` が具象 singleton と `IHostedService` の双方から解決されるとき、停止と破棄が重複しても例外を出さない。UDP のアドレス、ポート、通信経路、転送内容、画像は変更対象外。AppHost の Ctrl+C 終了値や試合全体の完走をこの修正の受入条件に加えない。

## 実装

- `StopAsync` は共有停止タスクを一度だけ作り、各呼び出し側のキャンセルはその呼び出しの待機だけに適用する。
- `DisposeAsync` は停止完了を待ってから停止用 `CancellationTokenSource` を一度だけ破棄する。
- NR-001 のため、焦点試験から停止完了を保留できる内部ゲートを加えた。既定値は未設定で、通常の relay 動作は変えない。
- 試験は保留中に複数の `StopAsync` と `DisposeAsync` が未完了で重なっていることを確認する。一つの待機だけをキャンセルし、他の待機者が残り、共有停止コアが一度だけ実行されることを検証する。ゲート解放後に待機者が完了し、停止・破棄の反復呼び出しが例外を出さないことも確認する。

変更ファイルは `Testing/Duck.Testing.RefereeDriver.Host/SimulationControlDatagramRelay.cs` と `Tracker/Tracker.Tests/SimulationControlDatagramRelayTests.cs` の2件。既存の焦点テスト4件は維持した。

## 検証

### 修正前の再現

`a89f4a753a9e84b9df880e1c064178ed180da6fb` を基準に回帰テストを追加した未コミット作業木で、次を実行した。

```text
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --filter FullyQualifiedName~SimulationControlDatagramRelayTests --no-restore --nologo
```

結果は 2 failed / 2 passed。DI provider の破棄と明示的な複数回呼び出しが、停止用 `CancellationTokenSource.Cancel()` の `ObjectDisposedException` で失敗した。これは実装前の失敗確認であり、全体テストの失敗としては扱わない。

### 通常レビュー対象の焦点検証

コミット対象と同一内容の `e38f5d4647b819ceeb3f4f97265c73d2ee2ffa06` で、同じコマンドを実行し、4 passed / 0 failed / 0 skipped を確認した。loopback と一時 UDP ポートを使い、Docker、Windows 実機、試合は使っていない。ビルド時に依存パッケージの advisory と既存コードの警告は出たが、焦点テストは成功した。

### 対象 HEAD の自動 CI

[pull_request run 46148935239](https://github.com/ibis-ssl/Duck/actions/runs/46148935239) は HEAD `e38f5d4647b819ceeb3f4f97265c73d2ee2ffa06` に一致し、完了 / success。

- `.NET tests` job: success。`Run dotnet test`、Docker を使わない desktop acceptance policy と match-recording preservation composition、Linux publish 出力検証が成功。
- `ASPIRE-NET-002 Linux packet flow`: skipped。
- `ASPIRE full-stack Linux acceptance`: skipped。

PR 作成後の自動 CI と既実行の焦点テストを証拠として使い、全体テストを重ねて再実行していない。CI が成功したのは標準テストと記載の補助検査であり、実通信・全体受入の成功を示さない。

## 通常レビュー結果

この作業の親から受け取った同じ通常レビュアーの再レビュー結果は pass、必須指摘 0 件。NR-001（`SimulationControlDatagramRelayTests.cs` の並行・個別キャンセル証拠不足）は、保留ゲート、待機状態の明示アサート、単一停止コア呼び出しの検証によって解消した。レビュアー名は引継ぎに含まれておらず、GitHub PR API 上にも review submission は見つからなかったため、本節は引継ぎで受領した判定を出典として記録する。

## 未確認と次工程

- Windows AppHost の停止、ホスト側サービス終了コード、および試合完走は未確認。
- 実 UDP 通信と full-stack / 全体受入 CI job は未実施または skipped。
- NR-001 を含む通常レビューは合格。次工程は別途開始する正式な独立最終レビュー。予約・独立判定・マージはこの報告作業では行わない。

## 記録コミットの状態

本報告は通常実装・検証・レビューの結果を e38f5d4 の後に記録する通常の報告更新である。報告自身の将来 SHA は本文に含めない。報告と進捗文書の更新をコミットする場合、その親は `e38f5d4647b819ceeb3f4f97265c73d2ee2ffa06` とし、独立最終レビューの報告用予約や attestation として扱わない。
