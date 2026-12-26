# Duck の開発試験を始める

Duck を Windows と Docker のどちらで動かすかによって、試合の制御と通信の経路が変わります。

![Windows で動かす自動試合と Docker 内で動かす自動試合](../Tracker/Design/Testing/aspire-apphost-match-hosts.dio.svg)

[構成図を原寸で開く](../Tracker/Design/Testing/aspire-apphost-match-hosts.dio.svg)

手元で環境を起動せずに得点や完走を確認したい場合は、[GitHub Actions で短縮試合を実行する](../Tracker/Design/Testing/aspire-apphost-match.md#github-actions-で短縮試合を実行する)を参照してください。

Ubuntu 24.04 で Crane と Duck のリポジトリを取得して開発するには、[Linux で Crane と Duck を開発する](https://github.com/ibis-ssl/crane/blob/develop/docs/linux-crane-duck-development.md)を参照してください。両方を手元でビルドして接続を確かめ、実機に切り替えたり、模擬試合に戻したりする手順です。以下は Duck の付属起動ツールを使った手順です。

## 起動経路を選ぶ

3経路とも、シミュレータ、審判情報を送信する Game Controller、Crane、CM4 シミュレータ、Duck を使います。違うのは Duck の実行場所と、試合を自動で進めるサービスです。

| 目的 | 起動方法 | 共通の5つに加えて動くもの | 動かないもの |
| --- | --- | --- | --- |
| Windows で手動試験 | 引数なし | Windows の Duck と Docker をつなぐ UDP 転送 | 青の対戦 AI、自動審判、試合の自動進行と自動録画、Docker 内の Duck |
| Windows で自動試合 | `--play-match` | UDP 転送、青の対戦 AI、自動審判、観測用トラッカー、Duck の追跡結果を表示する画面。Windows の AppHost が試合を進め、MCAP を保存 | Docker 内の Duck、Docker 側の試合制御 `match-controller`、`ssl-log-recorder` |
| Docker 内で自動試合 | `--play-docker-match` | 青の対戦 AI、自動審判、`match-controller`、`ssl-log-recorder`。Duck も Docker 内 | Windows の Duck、Windows／Docker 間の開発用 UDP 転送、Windows 試合の観測サービスと MCAP 録画 |

次のコマンドはリポジトリの最上位で実行します。

```powershell
dotnet run --file scripts/start-duck-simulation.cs
dotnet run --file scripts/start-duck-simulation.cs -- --play-match
dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match
```

試合を自分で操作するには、引数なしで起動し、Aspire Dashboard の `game-controller` に表示された接続先を開きます。試合の通信だけを診断するなら `--windows-match-diagnostic` を使います。受入判定に使うのは自動試合の結果です。

起動ツールは、[AppHost の設定ファイル](Duck.Testing.AppHost/apphost.yaml)の初期値を、選んだ起動経路に合わせて上書きします。たとえば `--play-match` は AppHost の `base` に対戦用資源を追加し、Windows 上で Duck を起動します。直接起動のモード、別の設定ファイルの指定方法、上書きの順序は [AppHost の設定](../Tracker/Design/Testing/aspire-apphost-yaml.md)を参照してください。Duck 単体の設定は `appsettings.yaml` で指定します。

## 準備

共通して Git、WSL、.NET 10 SDK、Linux コンテナを実行する Docker Desktop が必要です。初回起動では Docker Engine から固定入力・イメージを取得できる必要があります。

Windows `base` の初回起動前に、次のサブモジュールを指定版で準備します。作業コピーに変更がある場合は先に状態を確認し、`reset` や `clean` で上書きしないでください。

```powershell
git submodule update --init -- SslProto/src/external/ssl-game-controller SslProto/src/external/ssl-simulation-protocol
```

`--play-match` は不足している固定版の `.proto` ファイルと試合用イメージを起動前に準備します。Windows の標準試合には Docker Engine API 1.49 以上と Docker Desktop の `containerd` イメージ保存が必要です。`--play-docker-match` で固定入力が不足している場合は、準備計画を確認して端末で `OK` を入力したときだけ取得・起動します。詳しい確認項目は各経路の設計リンクを参照してください。

## 設定例と起動

Windows 標準試合の機体帰還には、[128 バイトの共通形式](duck-development-udp-design.md#windows-標準試合の機体帰還)を使います。

### 配置補助と Crane の録画を選ぶ

Windows 標準試合（`--play-match`）では、[apphost.yaml](Duck.Testing.AppHost/apphost.yaml) の `instances` にある `name: apphost` の `settings.Testing.WindowsMatch` に、次の設定があります。

| 設定 | 既定値 | `true` のときの動作 |
| --- | --- | --- |
| `GoalCenterPlacement` | `true` | 得点後、審判が再開を待っている間にボールを中央に戻す |
| `OfficialBallPlacement` | `true` | 通常の前後半で、審判が指定した位置へボールを置く。担当交代後も対象 |
| `CraneRecordingEnabled` | `false` | Duck の試合録画に加えて、Crane の ROS 録画を保存する |

得点後の中央戻しだけを止めるなら `GoalCenterPlacement: false` にし、`OfficialBallPlacement` は `true` のままにします。補助の有効・無効にかかわらず、審判が再開を判定し、Duck は `STOP` 中に審判が明示した手動配置に対応します。[配置の判定条件と録画の見方](duck-development-udp-design.md#得点後のセンター戻し)。

チームで設定を共有するときは、同梱の設定ファイルを編集し、試験用ブランチにコミットしてから起動します。起動時には、試合結果と実行したコミットを対応付けるため、未コミットの変更が残っていないかを確認します。

手元の試走用に設定を変える場合は、リポジトリの外に設定を用意します。初回はリポジトリの最上位で次のコマンドを実行し、3つの YAML ファイルを新しいフォルダに複製してください。

```powershell
$configDir = Join-Path $env:LOCALAPPDATA 'Duck-match-config'
if (-not (Test-Path -LiteralPath $configDir)) {
    New-Item -ItemType Directory -Path $configDir -ErrorAction Stop | Out-Null
    Copy-Item -LiteralPath @(
        'Testing/Duck.Testing.AppHost/apphost.yaml'
        'Testing/Duck.Testing.AppHost/apphost-simulation.yaml'
        'Testing/Duck.Testing.AppHost/apphost-match.yaml'
    ) -Destination $configDir -ErrorAction Stop
}
```

3ファイルがそろったら、複製した `apphost.yaml` を編集してください。試走に使う端末でこのファイルの場所を一度指定し、その端末から試合を起動します。次の試合で設定を変えるときは、同じファイルを編集してから起動してください。

```powershell
$env:AppHostYaml = Join-Path $env:LOCALAPPDATA 'Duck-match-config/apphost.yaml'
dotnet run --file scripts/start-duck-simulation.cs -- --play-match
```

`AppHostYaml` が指定するのは、起動時に読み込む設定ファイルの場所です。個々の値を一時的に上書きする場合は、[AppHost の設定の優先順](../Tracker/Design/Testing/aspire-apphost-yaml.md#上書きの例)を参照してください。

### 試合時間を変える

前後半を各5分、休憩なしにする例です。既定は各45秒、休憩2秒です。各半は1〜300秒、休憩は0〜60秒で指定できます。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-match --half-seconds 300 --half-time-seconds 0
```

### Windows 標準試合の制約

Windows 標準試合は `PREPARE_KICKOFF` から `NORMAL_START` の送信まで15秒、送信完了後の審判 UDP と Game Controller API の照合まで5秒、その後 `RUNNING` の確認まで10秒です。`RUNNING` から `POST_GAME` までの上限は各半148秒以下で休憩を含む合計が300秒以下なら5分、それ以外は30分です。上限には停止中の時間も含みます。自動進行の対象は通常の前後半です。PK 戦と PK 中の停止・続行切り替えは対象外です。各段階と失敗条件は[試合の設計・制限](duck-development-udp-design.md#実機記録と受入状況)を参照してください。

## 結果を確認する

### Windows で手動試験（引数なし・`base`）

Aspire Dashboard と起動端末で起動状況を確認します。AppHost のログは `artifacts/duck-simulation/<stack-id>/apphost-*.stdout-stderr.log` です。

### Windows で自動試合（`--play-match`）

**試合の完走と録画の完成は個別に判定します。** 同じ試行の `artifacts/duck-simulation/<run-id>/` で次の二つを確認します。

**試合：`windows-match-result.json`**

起動・通信・試合開始の記録に加え、`RUNNING` 後に時計が進み、`POST_GAME` に到達したかを確認します。試合終了後の通信確認も通ると、`status` は `passed` になります。

**録画：`windows-match-recording-result.json`**

`status` が `complete` なら、録画は `recording/match-capture.mcap` にあります。`archives` は試行フォルダからの相対パスで保存先を示します。[録画と再生](duck-development-udp-design.md#windows-標準試走の録画と再生)

[#241 のキャッシュなし受入記録](https://github.com/ibis-ssl/Duck/pull/241#issuecomment-7648322255)は実装版 `1aca53890f49738d902223b5b92b09a799ae43a2` の `--play-match` 実測です。#218 の候補コミットの実機結果とは区別してください。`--play-match` の15秒期限と配置確認の詳細は [Windows 試合設計](duck-development-udp-design.md)を参照してください。

### Docker 内で自動試合（`--play-docker-match`）

Windows の一時フォルダで `duck-aspire-match-results/<stackId>/match-result.json` を開きます。終了判定と失敗理由は[試合結果の読み方](../Tracker/Design/Testing/aspire-apphost-match.md#試合結果を読む)で確認します。

## 設計と診断

| 確かめたいこと | 参照先 |
| --- | --- |
| 試験環境の全体像 | [試験環境の全体構成図（原寸）](duck-architecture.dio.svg) |
| どの処理をどこで動かすか | [試験環境の配置と起動](../Tracker/Design/Testing/aspire-simulation-test-environment.md) |
| 対戦と観測をどのサービスが担うか | [起動するサービスと試合結果](../Tracker/Design/Testing/aspire-apphost-resources.md) |
| 試験がどこで止まったか | [通信と診断ログの読み方](../Tracker/Design/Testing/aspire-apphost-diagnostics.md) |
| 起動後と終了時に何を確認するか | [準備確認・停止と回収](../Tracker/Design/Testing/aspire-apphost-readiness.md) |
| Windows と Docker の間で何を送るか | [Windows／Docker UDP 転送](duck-development-udp-design.md) |
