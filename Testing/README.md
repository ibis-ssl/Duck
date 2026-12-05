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

リポジトリのルートでテスト一式を実行します。

```bash
dotnet test Duck.slnx
```

Windows の Docker Desktop でシミュレーションを起動する場合は、[開発用シミュレーションの起動方法](duck-development-udp-design.md#windows-標準起動での試合確認)を参照してください。Docker の準備、固定イメージ、構成ごとの前提を記載しています。

## 目的別の設計書

- [テスト用プロジェクトとローカル実行](../README.md)
- [AppHost 環境の全体設計](../Tracker/Design/Testing/aspire-simulation-test-environment.md)
- [AppHost の資源登録](../Tracker/Design/Testing/aspire-apphost-resources.md)
- [転送と観測](../Tracker/Design/Testing/aspire-apphost-transport.md)
- [準備判定と停止・回収](../Tracker/Design/Testing/aspire-apphost-readiness.md)
- [失敗時の診断](../Tracker/Design/Testing/aspire-apphost-diagnostics.md)
- [開発用 UDP 転送](duck-development-udp-design.md)
- [保存データの再生 CLI](../Tracker/Tracker.CaptureReplay/README.md)

構成条件、受け入れ基準、実装との対応は各設計書に記載します。

## 検証範囲と未確認事項

この案内はテストの実行入口と目的別の設計資料を示します。実行結果は個別の実行 ID に対応する成果物で確認し、資源の再利用を伴う過去の記録と今回の実行を区別してください。
