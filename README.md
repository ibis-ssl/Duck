# Duck

Duck は SSL ロボット向けの支援リポジトリです。現在は SSL-Vision パケットの受信、未加工入力 / 追跡結果の可視化、公式形式の `TrackerWrapperPacket` の送信を行うトラッカー関連機能を中心にしています。

Windows と Docker Desktop を使った Aspire 開発環境の準備・起動手順と構成図は、[開発用シミュレーション環境の利用手順](Testing/README.md)を参照してください。

## リポジトリ構成

- `Tracker/Tracker.Core`: トラッカーの中核処理、パケット生成、実行契約。
- `Tracker/Tracker.RuntimeHost`: 画面なしで SSL-Vision を受信し、トラッカーを周期実行して公式形式の `TrackerWrapperPacket` を送信する実行用アプリケーション。
- `Tracker/Tracker.DebugHost`: SSL-Vision から受信した検出情報とトラッカーの追跡結果を表示する ASP.NET Core のアプリケーション。
- `Tracker/Tracker.CaptureReplay`: 保存済みのキャプチャーを再生・分析する CLI ツール。
- `Tracker/Tracker.Tests`: トラッカーとサーバー周辺のテスト。
- `TrackerConnectionLib`: トラッカー接続用の再利用ライブラリ。
- `TrackerConnectionLibExample`: `TrackerConnectionLib` の利用例となるクライアント。
- `SslProto`: トラッカーのコンポーネントが使う通信形式の生成型。
- `reports`: 調査、レビュー、引き継ぎ、検証レポート。

## 参考仕様資料

[ibis-ssl の仕様資料](reference/specs)は、参照用の Git サブモジュールです。親リポジトリは参照先の Git コミットを固定して記録し、資料を更新するときはサブモジュールの参照コミットを更新します。Duck の実行には不要です。

## 前提

- .NET SDK 10.0
- `Tracker.RuntimeHost` または `Tracker.DebugHost` で SSL-Vision を受信する場合は SSL-Vision 互換のパケット送信元

## ビルド

リポジトリの最上位から実行します。

```bash
dotnet build Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore
```

Codex の隔離環境でキャッシュの影響を避けた検証記録を取りたい場合は、リポジトリ内の一時領域を明示します。

```bash
mkdir -p .codex-dotnet-home .codex-nuget-packages

DOTNET_CLI_HOME="$PWD/.codex-dotnet-home" \
NUGET_PACKAGES="$PWD/.codex-nuget-packages" \
dotnet build Tracker/Tracker.Tests/Tracker.Tests.csproj --no-cache --force
```

## テスト

```bash
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore
```

## Aspire全体受入の起動設定

全体受入試験では、AppHostと受入試験に同じ識別子と設定ファイルの場所を渡します。設定ファイルは実行ごとに別の名前を使い、既存のものを再利用しません。AppHostの起動前に次を設定してください。

```bash
stack_id="local-$(date -u +%Y%m%dT%H%M%SZ)-$$"
results_dir="$PWD/artifacts/aspire-full-stack"
mkdir -p "$results_dir"
manifest_path="$results_dir/crane-fixture-$stack_id.json"
export Testing__StackOwnership__StackId="$stack_id"
export Testing__StackOwnership__LockPath="${TMPDIR:-/tmp}/duck-aspire-$stack_id.lock"
export Testing__Crane__FixtureManifestPath="$manifest_path"
export DUCK_ASPIRE_STACK_ID="$stack_id"
export DUCK_ASPIRE_FIXTURE_MANIFEST="$manifest_path"
```

起動から全資源の準備完了、所有者と識別子の確認、受入試験、所有資源の後始末まで、CIと同じ順序で行います。手順と後始末の対象は[CIの設定](.github/workflows/dotnet-test.yml)を参照してください。準備完了前に全体受入試験を開始しません。

## Tracker.DebugHost の起動

```bash
dotnet run --project Tracker/Tracker.DebugHost --launch-profile https
```

既定の起動設定では、次の URL に接続できます。

- `https://localhost:7042`
- `http://localhost:5289`

`Tracker.DebugHost` の設定、UI、設定プロファイルの切り替え、API の詳細は [DebugHost の利用手順](Tracker/Tracker.DebugHost/README.md) を参照してください。

## `sim` 設定プロファイルで起動する例

### `Tracker.RuntimeHost` の場合

Crane で使う場合は、[Docker イメージの作成手順](Tracker/Tracker.RuntimeHost/README.md) を参照してください。

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- --profile sim
```

`--profile <name>` は `Tracker.RuntimeHost` の起動時に有効な設定プロファイルを指定します。未指定時は `appsettings.json` の `Tracker:ActiveProfileName` を使います。
同梱の `sim` 設定では、順序を補正する時間幅は 10 ms（`ReorderWindowNs=10000000`）です。

### `Tracker.DebugHost` の場合

```bash
dotnet run --project Tracker/Tracker.DebugHost --launch-profile https
```

`sim` 設定プロファイルの既定設定では SSL-Vision を `224.5.23.2:10020` で受信し、公式形式の `TrackerWrapperPacket` を `224.5.23.2:11010` へ送信します。

## 開発用シミュレーションの起動

Windows で以下を実行します。起動するファイルが属する作業木を使い、必要な発行と構築を毎回行います。停止するときは同じ端末で `Ctrl+C` を押し、終了と記録が完了したことを確認してください。

```powershell
dotnet run --file scripts/start-duck-simulation.cs
```

追跡処理の試験は起動した環境を停止してから実行します。

```powershell
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore
```

資源を保持する場合は、起動と削除に同じ識別子を指定します。保持した資源は再起動時に再利用される場合があるため、変更を反映するには通常起動を使うか、既存の資源を明示的に削除してから起動します。資源を再利用した過去の測定と今回の検証範囲は、[起動手順の検証範囲](Testing/README.md#検証範囲と未確認事項)を参照してください。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --persistent --stack-id duck-local-dev
# 終了後、同じ識別子で再起動
dotnet run --file scripts/start-duck-simulation.cs -- --persistent --stack-id duck-local-dev
# 使い終えた資源を削除
dotnet run --file scripts/start-duck-simulation.cs -- --stop-persistent --stack-id duck-local-dev
```

引数なしの `base` では、Game Controller の試合設定と画面操作は手動です。

### Windows の開発用試合を起動

Git、.NET 10 SDK、WSL と、Linux コンテナを実行できる Docker Desktop を用意します。Docker の現在の接続先を `desktop-linux` にして、取得直後などの変更のない作業コピーの最上位で実行します。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-match
```

起動ツールが不足している固定 `Proto` と試合用イメージを取得し、Duck と転送イメージを構築して、Windows 上の Duck と Docker 側の Simulator、Game Controller、Crane、TIGERs、AutoRef を接続します。試合環境の成立は、イメージの照合、ビジョン・追跡データと Crane の通信、終了後の資源の回収で確認します。時計進行と完走は別に確認します。起動条件と結果ファイルの場所は [Windows の試合手順](Testing/README.md#windows-の開発用試合を起動)を参照してください。
