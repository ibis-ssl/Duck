# テスト

テスト用プロジェクトには、シミュレーションの AppHost、実行ホスト、自動検査があります。まず関連するコマンドを実行し、選択する構成の前提と受け入れ条件を設計書で確認してください。

## プロジェクトの役割

| プロジェクト | 役割 |
| --- | --- |
| `Duck.Testing.AppHost` | シミュレーション資源の登録と起動管理 |
| `Duck.Testing.CraneLaunchOverlay` | Crane 起動時の宛先設定を補助 |
| `Duck.Testing.DevelopmentUdpTransfer` | Docker 内の開発用 UDP 転送 |
| `Duck.Testing.Diagnostics` | 試験プロセスの共通診断 |
| `Duck.Testing.FakeDockerCli` | 自動試験用の Docker CLI 代替 |
| `Duck.Testing.RefereeDriver` | 審判情報の受信と Game Controller の操作 |
| `Duck.Testing.RefereeDriver.Host` | RefereeDriver を試験環境で実行 |

![テスト用プロジェクトの構成](testing-projects.dio.svg)

## 最短の確認

リポジトリの最上位でテスト一式を実行します。

```bash
dotnet test Duck.slnx
```

Windows の Docker Desktop でシミュレーションを起動する場合は、[開発用シミュレーションの起動方法](duck-development-udp-design.md#windows-標準起動での試合確認)を参照してください。Docker の準備、固定イメージ、構成ごとの前提を記載しています。

## 目的別の設計書

- [テスト用プロジェクトとローカル実行](../README.md)
- [保存データの再生 CLI](../Tracker/Tracker.CaptureReplay/README.md)

### AppHost 設計の読み順

1. **全体配置** — [全体設計の配置図](../Tracker/Design/Testing/aspire-simulation-test-environment.md#配置案)で Windows 上の AppHost と Docker Desktop 内の DCP 管理ブリッジの役割を確認します。
2. **起動資源と順序** — [起動資源・対戦・配布](../Tracker/Design/Testing/aspire-apphost-resources.md)の全体時系列図と資源配置図で、起動主体と DCP 資源を確認します。Windows 上で Duck を動かす経路は、同じ文書の Windows ホストの節を参照します。
3. **準備確認** — [準備判定と停止・回収](../Tracker/Design/Testing/aspire-apphost-readiness.md)の通知と準備確認の図で、所有照合と資源ごとの準備判定を確認します。
4. **通信と診断** — DCP の全体通信は[転送設計](../Tracker/Design/Testing/aspire-apphost-transport.md)の図で確認します。[開発用 UDP 転送](duck-development-udp-design.md)の図は、Windows ホストで Duck を動かす開発用の `base` 構成を示します。Windows 標準試合の設計と実装は下記の関連 PR を参照してください。[診断設計](../Tracker/Design/Testing/aspire-apphost-diagnostics.md)で起動前から終了までの記録をたどります。
5. **比較** — [比較設計](../Tracker/Design/Testing/tracker-comparison-debug-design.md)の図で、同じ入力を受ける三つの追跡器と DebugHost の表示・記録の関係を確認します。

### 関連する下書き

- [PR #220](https://github.com/ibis-ssl/Duck/pull/220) は Windows ホストの Duck から Docker 側の Crane までの通常試合の受け入れ設計です。専用入口 `--play-windows-match` の設計案を扱う統合作業枝向けの下書きです。
- [PR #224](https://github.com/ibis-ssl/Duck/pull/224) は、Docker 内で RuntimeHost を動かす `--play-docker-match` の承認付き固定入力準備を示す図です。確認から AppHost 起動までを扱う統合作業枝向けの下書きで、Windows 標準試合の `--play-match` は対象外です。
- [PR #240](https://github.com/ibis-ssl/Duck/pull/240) は `main` 未取り込みの送信診断の参照です。送信結果は `WINDOWS_MATCH_KICKOFF_SEND`、期限後に判明した送信結果は `WINDOWS_MATCH_KICKOFF_LATE_SEND` で読みます。Game Controller の初期応答は制御接続の開始時の応答で、指令ごとの確認応答はありません。審判 UDP は観測結果として読みます。
- [PR #241](https://github.com/ibis-ssl/Duck/pull/241) は Windows 標準試合の `--play-match` 経路の実装です。実機の受け入れは、同 PR の作業枝と実行に対応する報告で確認します。

[旧混在差分の追跡先（PR #198）](https://github.com/ibis-ssl/Duck/pull/198)

## 検証範囲と未確認事項

この案内はテストの実行入口と目的別の設計資料を示します。実行結果は個別の実行 ID に対応する成果物で確認し、資源の再利用を伴う過去の記録と今回の実行を区別してください。

[PR #231 の FA780 実測記録](https://github.com/ibis-ssl/Duck/pull/231#issuecomment-7611884309)は、コミット `3c0b8b8019a1f7fffdd814dc82cb1c3c071e4f0b`、実行 ID `local-20261211T094903Z-d687c8e966be4cdd971c3b7d40574128` の結果です。起動と通信は成立し、時計判定は `start_timeout` で終了しました。
