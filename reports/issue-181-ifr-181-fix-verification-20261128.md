# Duck #181 IFR-181-01/02 通常修正確認記録

## 対象と状態

- Issue: [#181](https://github.com/ibis-ssl/Duck/issues/181)
- Draft PR: [#182](https://github.com/ibis-ssl/Duck/pull/182)
- Branch: `task/issue181-relay-dispose-idempotent`、base `main`
- 修正の起点: `06f1f24899c20f7d724329d73d021eaacd69fac5`
- 独立レビュー対象: `06f1f24899c20f7d724329d73d021eaacd69fac5`
- 製品実装の判定: 必須指摘なし（親からの独立レビュー引継ぎ）
- 本記録の対象: IFR-181-01、IFR-181-02 のテストだけの修正と焦点検証
- この記録の状態: 通常修正確認用。コミット・push・新しい自動 CI はこの記録を作成した時点で未実施。

## 指摘と変更

- IFR-181-01: `Tracker/Tracker.Tests/SimulationControlDatagramRelayTests.cs` の非同期待機に段階名付き10秒期限を付けた。停止開始ゲート、キャンセル待機者、並行する `StopAsync` / `DisposeAsync`、ゲート解放後の完了、反復停止・破棄を引き続き決定的なゲートで検査し、`Delay` は使用しない。
- IFR-181-02: DI provider テストは本体失敗時も `finally` で非同期破棄する。ゲート付きテストは `finally` で停止ゲートを解放し、開始済み待機者を期限付きで回収してから relay の非同期破棄を試みる。後片付け例外が本体の失敗を置き換えないようにした。
- 変更範囲は焦点試験ファイル、#181 の状況を合わせた `Tracker/Design/tasks-status.md` / `Tracker/Design/phases-status.md`、本記録のみ。製品ソース、通信仕様、別 PR、独立レビューの予約・記録は変更していない。

## 検証

実行環境は Linux x86_64、`/workspace/Duck`。ホストには SDK がなかったため、公式 .NET installer で .NET SDK 10.0.404 を `/tmp/issue181-dotnet` に一時配置し、CLI ホームと NuGet キャッシュも `/tmp` に分離した。テストは次のコマンドで実施。

```text
DOTNET_CLI_HOME=/tmp/issue181-dotnet-home NUGET_PACKAGES=/tmp/issue181-nuget /tmp/issue181-dotnet/dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore --filter FullyQualifiedName~SimulationControlDatagramRelayTests -m:1 /nr:false
```

結果: 4 passed / 0 failed / 0 skipped。試験は一時 loopback UDP と停止ゲートを使い、Docker、Windows 実機、試合を使っていない。ビルドには既存の compiler/analyzer warning と、復元済み依存パッケージの NuGet advisory warning が出た。`git diff --check` は成功。

焦点試験のソース内容 SHA-256: `e1545b36b9ae299ec6eb3b09a34598745966b8c3c1db16958fcd3c96bfb2b141`。通常修正確認用コミットにも同一内容を含める。

## 未確認・次工程

- この作業時点では変更をまだコミット・push していないため、新しい exact-HEAD 自動 CI は未実行。公開後の run 状態は別途確認する。
- 親が通常修正確認を依頼し、その後、同じ独立レビュアーと既存予約に戻す予定。
- 実 UDP 経路の受入、Windows AppHost 停止、ホスト側終了コード、試合完走は今回確認していない。製品コードの変更も行っていない。
