# Duck の開発試験を始める

通常の Windows `base` では、Windows の Duck と Docker Desktop の試験資源を UDP 転送で接続します。下図はこの経路の配置です。

![Windows と Docker Desktop の開発環境](duck-development-udp.dio.svg)

[構成図を原寸で開く](duck-development-udp.dio.svg)

## 起動経路を選ぶ

| 用途 | コマンド | 起動する RuntimeHost | 詳細 |
| --- | --- | --- | --- |
| 日常の Windows `base` | `dotnet run --file scripts/start-duck-simulation.cs` | Windows | [Windows と Docker の準備・転送](duck-development-udp-design.md) |
| Windows 上で標準試合 | `dotnet run --file scripts/start-duck-simulation.cs -- --play-match` | Windows | [試合の手順と受入条件](duck-development-udp-design.md#実機記録と受入状況) |
| Docker 内で標準 DCP `match` | `dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match` | Linux コンテナ | [資源登録と準備済み DCP match](../Tracker/Design/Testing/aspire-apphost-resources.md#windows-docker-desktop-からの準備済み-dcp-match) |

`--windows-match-diagnostic` は通信診断用です。正式な試合受入には使いません。

## 準備

共通して Git、WSL、.NET 10 SDK、Linux コンテナを実行する Docker Desktop が必要です。初回起動では Docker Engine から固定入力・イメージを取得できる必要があります。

Windows `base` の初回起動前に、次のサブモジュールを指定版で準備します。作業コピーに変更がある場合は先に状態を確認し、`reset` や `clean` で上書きしないでください。

```powershell
git submodule update --init -- SslProto/src/external/ssl-game-controller SslProto/src/external/ssl-simulation-protocol
```

`--play-match` は不足する固定 Proto と試合用イメージを起動前に準備します。Windows の標準試合には Docker Engine API 1.49 以上と Docker Desktop の containerd イメージ保存が必要です。`--play-docker-match` で固定入力が不足している場合は、準備計画を確認して端末で `OK` を入力したときだけ取得・起動します。詳しい確認項目は各経路の設計リンクを参照してください。

## 設定例と起動

前後半を各60秒にする例です。既定は各45秒で、指定できる範囲は1〜148秒です。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-match --half-seconds 60
```

Windows 標準試合はキックオフ準備から `NORMAL_START` の送信まで15秒、送信完了後の審判 UDP と Game Controller API の照合まで5秒、その後 `RUNNING` の確認まで10秒です。`RUNNING` から `POST_GAME` までの上限は5分です。停止中も時間が経過するため完走は保証されません。PK戦と PK 中の停止・続行切替には対応しません。各段階と失敗条件は[試合の設計・制限](duck-development-udp-design.md#実機記録と受入状況)を参照してください。

## 結果を確認する

- **Windows `base`** — Aspire Dashboard、起動端末、`artifacts/duck-simulation/<run-id>/apphost-*.stdout-stderr.log` を確認します。
- **Windows `--play-match`** — `artifacts/duck-simulation/<run-id>/windows-match-result.json` の起動、通信、キックオフ、時計、終了の証拠を確認します。環境の起動成功だけでは試合完走になりません。`RUNNING` 後の時計進行と `POST_GAME` を確認してください。
- **Windows の録画** — 同じ試行フォルダーの `windows-match-recording-result.json` で録画状態と保存先を確認します。完成時は `recording/match-capture.mcap` に保存します。[録画と再生](duck-development-udp-design.md#windows-標準試走の録画と再生)
- **Docker `--play-docker-match`** — 試合結果は Windows の一時フォルダーにある `duck-aspire-match-results/<stackId>/match-result.json` で確認します。資源・ログ回収は[対戦の結果保存](../Tracker/Design/Testing/aspire-apphost-resources.md#試合の開始配置終了)の保存先に従います。

[#241 のキャッシュなし受入記録](https://github.com/ibis-ssl/Duck/pull/241#issuecomment-7648322255)は実装版 `1aca53890f49738d902223b5b92b09a799ae43a2` の `--play-match` 実測です。#218 の候補コミット自体の実機結果ではありません。`--play-match` の15秒期限と配置確認の詳細は [Windows 試合設計](duck-development-udp-design.md)を参照してください。

## 設計と診断

- [試験環境の配置と起動](../Tracker/Design/Testing/aspire-simulation-test-environment.md)
- [起動資源・標準 DCP match・試合結果](../Tracker/Design/Testing/aspire-apphost-resources.md)
- [通信と診断ログの読み方](../Tracker/Design/Testing/aspire-apphost-diagnostics.md)
- [準備確認・停止と回収](../Tracker/Design/Testing/aspire-apphost-readiness.md)
- [Windows／Docker UDP 転送](duck-development-udp-design.md)
