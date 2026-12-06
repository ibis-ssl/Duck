# Duck

Duck は SSL ロボット用のトラッカーです。SSL-Vision が送るボールとロボットの検出情報を受け取り、追跡結果を計算します。結果をほかのプログラムへ送信するほか、ブラウザーで表示したり、保存済みの試合を再生したりできます。

## やりたいことから選ぶ

| やりたいこと | 使うもの |
| --- | --- |
| 画面を開かず、追跡結果をほかのプログラムへ送る | [Tracker.RuntimeHost](#trackerruntimehost) |
| ブラウザーで検出情報や追跡結果を確認する | [Tracker.DebugHost](#trackerdebughost) |
| 保存済みの記録をコマンドで再生・分析する | [Tracker.CaptureReplay](#trackercapturereplay) |
| シミュレータと Duck をまとめて起動する | [開発用シミュレーションの起動](#開発用シミュレーションの起動) |

## 起動に必要なもの

- .NET SDK 10.0
- 以下の起動手順を使う前に、[固定の通信定義を揃える手順](Testing/README.md#windows-の前提条件)に従って、必要な2つのサブモジュールを準備します。
- RuntimeHost または DebugHost で現在の検出情報を受け取るには、SSL-Vision 互換の送信元が必要です。
- 以下のコマンドはリポジトリの最上位で実行します。

## Tracker.RuntimeHost

画面のない実行用プログラムです。SSL-Vision の検出情報から追跡結果を計算し、公式形式の `TrackerWrapperPacket` として送ります。別のプログラムで追跡結果を使う場合に選びます。

### シミュレーション用の設定で起動する

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- --profile sim
```

`--profile sim` はシミュレーション用の設定を選びます。省略すると、RuntimeHost の `appsettings.json` にある `Tracker:ActiveProfileName` の設定が使われます。同梱の `sim` 設定では、受信したデータの順序を補正する時間幅は 10 ms（`ReorderWindowNs=10000000`）です。

## Tracker.DebugHost

ブラウザーで検出情報と追跡結果を見比べられる画面を提供します。設定の調整や動作の確認にはこちらを使います。

### 起動してブラウザーで確認する

```bash
dotnet run --project Tracker/Tracker.DebugHost --launch-profile http -- --Tracker:Enabled=true --Tracker:PublishUdp=false
```

起動後は `http://localhost:5289` を開きます。この例は追跡を有効にし、UDP 出力を無効にします。追跡結果を表示するには SSL-Vision 互換の送信元が必要です。

### シミュレーション用の通信先

同梱の `appsettings.json` では起動時に `sim` が選ばれます。SSL-Vision の検出情報は `224.5.23.2:10020` で受信します。`TrackerWrapperPacket` の UDP 出力先 `224.5.23.2:11010` は、追跡 (`Tracker:Enabled`) と UDP 出力 (`Tracker:PublishUdp`) の両方を有効にした場合に使われます。

画面の操作、設定の切り替え、API の詳細は [DebugHost の利用手順](Tracker/Tracker.DebugHost/README.md) を参照してください。

## Tracker.CaptureReplay

保存済みの記録を、画面を使わずにコマンドで再生・分析するツールです。たとえば、記録済みの試合ファイル `match.mcap` から、保存時の追跡状態と判定イベントを表示するには次を実行します。

```bash
dotnet run --project Tracker/Tracker.CaptureReplay -- --capture match.mcap
```

試合の MCAP は CaptureReplay で再生します。CaptureOn で保存した入力と追跡結果を画面で見比べる場合は、[DebugHost の利用手順](Tracker/Tracker.DebugHost/README.md) を参照してください。入力形式や分析方法は [CaptureReplay の利用手順](Tracker/Tracker.CaptureReplay/README.md) にあります。

## 開発用シミュレーションの起動

Windows と Docker Desktop で、シミュレータと追跡処理をまとめて試す手順です。[開発用シミュレーション環境の利用手順](Testing/README.md)で構成と準備を確認してから起動してください。このコマンドは実行した作業コピーのソースコードをビルドして起動します。停止するときは同じ端末で `Ctrl+C` を押し、終了と記録の完了を確認します。

```powershell
dotnet run --file scripts/start-duck-simulation.cs
```

[追跡処理のテスト](#テスト)を実行する場合は、起動した環境を先に停止します。

### Docker 内で動かし、起動した資源を保持する

引数なしの既定起動では RuntimeHost は Windows 上で動きます。`--persistent` を指定すると Docker 内で動き、停止後も資源を保持します。保持した資源を止めるには、通常テストの前でも起動時と同じ `--stack-id` を `--stop-persistent` に渡します。変更を反映したい場合は、資源を削除してから再起動するか、通常起動を選びます。[起動手順の検証範囲](Testing/README.md#検証範囲と未確認事項)も参照してください。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --persistent --stack-id duck-local-dev
# 終了後、同じ識別子で再起動
dotnet run --file scripts/start-duck-simulation.cs -- --persistent --stack-id duck-local-dev
# 使い終えた資源を削除
dotnet run --file scripts/start-duck-simulation.cs -- --stop-persistent --stack-id duck-local-dev
```

ここで紹介する `base` 構成では、Game Controller の試合設定や画面操作は手動です。この起動例では自動審判を検証しません。[Windows の試合を自動確認する手順](Testing/README.md#windows-の試合を自動確認)と、自動審判を含む [`match` 構成](Testing/README.md#apphost-の役割)は別の手順です。

## 開発者向けの確認

### ビルド

初回は通信定義の準備後、テスト用プロジェクトの依存関係を復元してからビルドします。

```bash
dotnet restore Tracker/Tracker.Tests/Tracker.Tests.csproj
dotnet build Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore
```

Codex の隔離環境でキャッシュの影響を避けた検証記録を取りたい場合は、リポジトリ内の一時領域を明示します。

```bash
mkdir -p .codex-dotnet-home .codex-nuget-packages

DOTNET_CLI_HOME="$PWD/.codex-dotnet-home" \
NUGET_PACKAGES="$PWD/.codex-nuget-packages" \
dotnet build Tracker/Tracker.Tests/Tracker.Tests.csproj --no-cache --force
```

### テスト

ソースコードを変更した後は、依存関係を復元済みの状態で通常テストを実行します。開発用シミュレーションを起動している場合は先に停止します。次のコマンドには Aspire の全体受入試験は含まれません。

```bash
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore
```

### Aspire の全体受入試験

シミュレータや Game Controller も含めた環境をまとめて検証する手順です。環境を立ち上げる AppHost と、動作を確認する受入試験に同じ識別子と設定ファイルの場所を渡します。設定ファイルは実行ごとに別の名前を使い、既存のものを再利用しません。AppHostの起動前に次を設定してください。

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

起動から全資源の準備完了、所有者と識別子の確認、受入試験、所有資源の後始末まで、CIと同じ順序で行います。準備が完了してから、[CI の全体受入試験の手順](.github/workflows/dotnet-test.yml#L584)に沿って実行します。比較用の `comparison` は `RunAspireFullStackAcceptance=true` を使います。

試合を Linux の CI で最後まで進める場合は、[フル試合 CI の手順](Testing/README.md?plain=1#L133)に従い、`mode=match` と `require_full_match=true` を指定します。[Windows の試合を自動確認する手順](Testing/README.md#windows-の試合を自動確認)は別の確認です。

## リポジトリの構成

| 場所 | 役割 |
| --- | --- |
| `Tracker/Tracker.Core` | 追跡処理と、追跡結果を送信するためのデータの生成 |
| `Tracker/Tracker.RuntimeHost`、`Tracker/Tracker.DebugHost` | 追跡結果の送信と画面表示。それぞれの用途は[やりたいことから選ぶ](#やりたいことから選ぶ)を参照 |
| `Tracker/Tracker.CaptureReplay`、`Tracker/Tracker.Tests` | 記録の再生・分析と、追跡処理の自動テスト |
| `TrackerConnectionLib`、`TrackerConnectionLibExample` | 追跡結果を受け取るライブラリとその利用例 |
| `SslProto` | 通信データの形式から生成した型 |
| `reports` | 調査・検証の記録 |

## 参考仕様資料

[ibis-ssl の仕様資料](reference/specs)は、参照用の Git サブモジュールです。親リポジトリは参照先の Git コミットを固定して記録し、資料を更新するときはサブモジュールの参照コミットを更新します。Duck の実行には不要です。
