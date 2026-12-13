# CM4 の転送・所有照合・再作成

## 何のため

Docker 内の DCP 試合で、Crane の制御を CM4 経由で Simulator に届けます。コンテナの作り直しが必要になったときは、この試行が所有する新しい接続先を確認してから転送を再開します。

## 実行例と処理順

固定入力を準備した Windows 端末で、リポジトリの最上位から次を実行します。準備条件と試合結果の場所は [Testing README](../../../Testing/README.md) を参照してください。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match
```

![転送と観測の処理順](aspire-apphost-transport-flow.dio.svg)

| 段階 | 処理 | 利用者が確認すること |
| --- | --- | --- |
| [起動](aspire-apphost-transport-details.md#起動と資源登録) | AppHost が資源を登録し、DCP がコンテナを起動します。 | Dashboard の `cm4-sim` が `Starting` なら起動処理中です。転送可能かどうかは後続の診断で確認します。 |
| [通知と対象確認](aspire-apphost-transport-details.md#通知と所有確認) | 通知を同じ試行の Docker 資源と照合します。 | 所有情報が欠ける、候補が曖昧、または接続先が異なる場合は、準備が未完了のままです。同じ試行の AppHost ログを確認します。 |
| [初回接続と転送](aspire-apphost-transport-details.md#初回接続と転送) | 確認した宛先で Crane、CM4、Simulator を接続します。 | 宛先解決に失敗すると Crane の起動が止まります。転送先の適用後は、受信・復号の診断を別に確認します。 |
| [再作成と再接続](aspire-apphost-transport-details.md#再作成と再接続) | 旧宛先を無効にし、再作成した資源を確認してから再適用します。 | 期限切れや確認不能時は再接続が確定しません。再適用の診断と新しい資源の状態を確認します。 |
| [終了と回収](aspire-apphost-transport-details.md#終了と回収) | 所有する資源を停止・回収します。 | 試行の終了値と回収ログを照合します。[停止と回収の確認](aspire-apphost-readiness.md) |

## 設定

以下は AppHost プロセスへの指定例です。PowerShell の環境変数は専用の端末で設定し、AppHost 起動時に渡します。準備済みの Docker 試合では、ランチャーが選ぶ構成と一致させます。

| 用途 | AppHost の設定キー | 環境変数と値の例 |
| --- | --- | --- |
| DCP の対戦を選ぶ | `Testing:Mode` | `$env:Testing__Mode = 'match'`。通常は `--play-docker-match` が選びます。 |
| Crane の送信先を明示する | `Testing:Crane:TargetAddress` | `$env:Testing__Crane__TargetAddress = 'cm4-sim'`。省略時は構成が選んだ資源名を使います。 |
| 所有確認に使う Docker 接続先を照合する | `Testing:IdentityControl:DockerContext` と `Testing:IdentityControl:ExpectedEngineId` | `$env:Testing__IdentityControl__DockerContext = 'desktop-linux'` と `$env:Testing__IdentityControl__ExpectedEngineId = '<照合済みの Engine ID>'`。 |

[Windows Docker Desktop での入力準備と接続先の照合](aspire-apphost-resources.md#windows-docker-desktop-からの準備済み-dcp-match)

## 制限事項

- Crane の宛先は構成が選んだ `simulator` または `cm4-sim` の資源名に限ります。この設定の対象は標準 DCP 経路です。Windows ホストの UDP 転送は [Windows／Docker UDP 転送設計](../../../Testing/duck-development-udp-design.md) を参照してください。
- Dashboard の起動状態、所有確認、転送先の適用、UDP の受信・復号は、それぞれ別の記録で確認します。転送先が確定しても、パケットの配送や試合進行は保証されません。
- 宛先があいまいな場合や適用結果が不明な場合は、転送を再開したと判定しません。[再作成の条件と期限](aspire-apphost-transport-details.md#再作成と再接続)

[コンテナ間の通信配置](aspire-apphost-communication.dio.svg) · [転送と所有確認の実装詳細](aspire-apphost-transport-details.md)
