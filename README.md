# Duck

Duck はロボットサッカー（SSL）のトラッカーです。SSL-Vision が検出したボールとロボットの位置から動きを追跡し、結果を Crane などのプログラムに送ります。

## やりたいことから選ぶ

| やりたいこと | 使うもの |
| --- | --- |
| シミュレータで試合を動かし、Duck の出力が Crane に届くか確かめる | [Windows の開発用試合](#windows-の開発用試合) |
| Linux で Crane と Duck のリポジトリを取得してビルドし、模擬試合や実機で確かめる | [Linux で Crane と Duck を開発する](https://github.com/ibis-ssl/crane/blob/develop/docs/linux-crane-duck-development.md) |
| 検出位置と追跡結果をブラウザーで見比べる | [Tracker.DebugHost](#trackerdebughost) |
| 画面を開かずに追跡結果を送る | [Tracker.RuntimeHost](#trackerruntimehost) |
| 録画した試合をコマンドで分析する | [Tracker.CaptureReplay](#trackercapturereplay) |

以下のコマンドは .NET 10 SDK を使い、リポジトリの最上位で実行します。
試合を起動せずに各ツールを初めて使う場合は、先に[通信定義を準備](#トラッカーを単体で使う)してください。

## Windows の開発用試合

Git と WSL を用意し、Docker Desktop を Linux コンテナで起動します。
接続先は `desktop-linux` です。初回は [Docker Desktop の要件](Testing/README.md#準備)を確認してください。

変更のない作業コピーで次を実行します。起動ツールが不足している通信定義とイメージを取得し、Windows 上の Duck と Docker 内のシミュレータや Crane を接続します。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-match
```

試合後は `artifacts/duck-simulation/<run-id>/windows-match-result.json` を開きます。
`firstTracker` は Duck の追跡結果を受信した記録です。`firstWorldModel` に `tracker_detected: true` と `available_tracker: true` があれば、Crane は追跡結果を利用できる状態です。

試合を自分で操作する場合は、[開発用シミュレーションの起動手順](Testing/README.md)に従い、引数なしで起動します。こちらは初回に通信定義の準備が必要です。

## トラッカーを単体で使う

初回は次のコマンドで通信定義を準備します。現在の動きを追跡するRuntimeHostと検出情報を表示するDebugHostには、別途 SSL-Vision 互換の送信元が必要です。

```bash
git submodule update --init -- SslProto/src/external/ssl-game-controller SslProto/src/external/ssl-simulation-protocol
```

### Tracker.DebugHost

外部への送信を避けて推定結果を画面で確認する場合は、専用のループバック宛先でRuntimeHostを起動し、別の端末画面でDebugHostを起動します。

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- --profile sim --Tracker:Profiles:sim:Publish:MulticastAddress=127.0.0.1 --Tracker:Profiles:sim:Publish:Port=11012
```

```bash
dotnet run --project Tracker/Tracker.DebugHost --launch-profile http -- --Tracker:Enabled=false --Tracker:Receive:Enabled=true --Tracker:Receive:MulticastAddress=127.0.0.1 --Tracker:Receive:Port=11012
```

起動後に `http://localhost:5289` を開きます。この例では追跡結果を同じ機器で動くDebugHostにだけUDP送信します。
画面操作と設定の変更は [DebugHost の利用手順](Tracker/Tracker.DebugHost/README.md)を参照してください。

### Tracker.RuntimeHost

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-launch-profile -- --profile sim
```

ロボットと球の追跡には [ER-Force 方式](Tracker/Design/RuntimeHost/tracker-publication-modes.md)を使います。方式指定は不要で、既定の配信間隔は10 msです。旧方式で記録した試合も [保存結果を再生](Tracker/Tracker.CaptureReplay/README.md#試合録画の通常再生と再計算)できます。

同梱の `sim` 設定では、検出情報を `224.5.23.2:10020` で受信し、追跡結果を `TrackerWrapperPacket` として `224.5.23.2:11010` に送ります。
[設定ファイル](Tracker/Tracker.RuntimeHost/appsettings.yaml)の `Tracker:ActiveProfileName` は既定の名前です。環境変数 `Tracker__ActiveProfileName` で変更でき、起動引数 `--profile` も指定した場合は後者を優先します。別の設定ファイルで起動するには `--RuntimeYaml=/path/to/field.yaml` を渡します。
起動時の設定ファイルは YAML のみです。[上書きの順番と再読込](Tracker/Design/RuntimeHost/runtime-host-plan.md#単体起動と設定)と[旧 JSON からの移行手順](Tracker/Design/RuntimeHost/runtime-host-plan.md#旧-json-から移行する)を参照してください。

### Tracker.CaptureReplay

```bash
dotnet run --project Tracker/Tracker.CaptureReplay -- --capture match.mcap
```

`match.mcap` を録画のファイルパスに置き換えてください。保存時の追跡状態と判定イベントを処理順に表示します。
カメラの検出記録（公式SSL・JSONL）からER-Forceで追跡結果を計算する手順と、保存済みMCAPを再生する手順は [CaptureReplay の利用手順](Tracker/Tracker.CaptureReplay/README.md)を参照してください。

## 開発とテスト

追跡処理のテストには、[単体起動](#トラッカーを単体で使う)と同じ通信定義が必要です。開発用シミュレーションを停止してから実行します。

```bash
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj
```

- [シミュレーションの構成と試験手順](Testing/README.md)：試合の設定、録画、終了後の確認
- [トラッカーの設計](Tracker/Design/Core/README.md)：検出情報の処理から追跡結果の出力まで
- [開発環境の通信経路](Testing/duck-development-udp-design.md)：Windows と Docker の間でやり取りするデータ
- [参考仕様](reference/specs)：実行には不要な参照用サブモジュール
