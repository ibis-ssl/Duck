# Aspire を使って開発用シミュレーションを起動する

このページでは、Windows 上の Docker Desktop を使い、Aspire で開発用シミュレーション環境を起動する方法を説明します。

日常の起動は、Docker Desktop を起動してリポジトリの最上位ディレクトリで `dotnet run --file scripts/start-duck-simulation.cs` を実行します。Windows 上の RuntimeHost と開発用 UDP 転送を起動します。Windows 実機での通信と終了の先行実測は [課題 #128 の記録](https://github.com/ibis-ssl/Duck/issues/128) を参照してください。これは先行版の結果です。PR #146 の現行候補では、指示により受入試験を実施していません。

## AppHost 設計の読み順

1. **全体配置** — [全体設計の配置図](../Tracker/Design/Testing/aspire-simulation-test-environment.md#配置案)で Windows 上の AppHost と Docker Desktop 内の DCP 管理ブリッジの役割を確認します。
2. **起動資源と順序** — [起動資源・対戦・配布](../Tracker/Design/Testing/aspire-apphost-resources.md)の時系列図と資源配置図で、起動主体と資源を確認します。Windows 上で Duck を動かす経路は同文書内の Windows ホストの節を参照します。
3. **準備確認** — [準備判定と停止・回収](../Tracker/Design/Testing/aspire-apphost-readiness.md)の通知図と準備確認図で、資源の所有照合と準備判定を確認します。
4. **通信と診断** — DCP の通信は[転送設計](../Tracker/Design/Testing/aspire-apphost-transport.md)の全体図を参照します。Windows の開発用 `base` 構成は[開発用 UDP 転送設計](duck-development-udp-design.md)を参照します。起動前から終了までの診断は[診断設計](../Tracker/Design/Testing/aspire-apphost-diagnostics.md)を参照します。
5. **比較** — [比較設計](../Tracker/Design/Testing/tracker-comparison-debug-design.md#同じ入力を三者に渡す)で三追跡器の入力と DebugHost の比較を確認します。

## 構成図

次の編集可能な SVG は、RuntimeHost を Docker コンテナで動かす構成を示します。Windows の既定構成は [開発用 UDP 転送設計図](duck-development-udp-design.md) を参照してください。[#134 当時の構成図](https://github.com/ibis-ssl/Duck/blob/c93c9c1ef2bae7bb2cceaf65cdf94fcd667d1229/Testing/duck-architecture.drawio)は過去の試作構成を示す履歴資料です。

![Duckの開発・実行構成](duck-architecture.dio.svg)

[編集用原図](duck-architecture.drawio)も参照できます。SVG の単一ページ構造と、原図に対する埋込編集データの整合性を確認しています。画面上の重なりや日本語の読みやすさは未確認で、この原稿の PNG 形式の確認用画像も未生成です。

## AppHost の役割

`Testing/Duck.Testing.AppHost` は `Duck.slnx` に登録済みの Aspire AppHost です。AppHost は `base`、`comparison`、`match` の各構成を登録し、Aspire/DCP を通じて Docker Engine 上のシミュレーター、Game Controller、Crane、Duck RuntimeHost などを起動・管理します。本書の Windows 構成では、AppHost 自体は Windows 上で動く .NET プロセスです。

図中のプロジェクトは編集元です。例えば `Tracker/Tracker.RuntimeHost` は編集元の場所で、`dotnet publish` により `Tracker.RuntimeHost.dll` と依存ファイルが発行先に生成されます。AppHost は `Release` 構成の発行先と、そのプロジェクトの `Dockerfile` から `duck-runtime` イメージを作って `duck` リソースのコンテナを起動します。コンテナ内の起動対象は `/app` にコピーされた `Tracker.RuntimeHost.dll` で、実行コマンドは `dotnet Tracker.RuntimeHost.dll` です。

`Tracker/Tracker.Core` も編集元のプロジェクトで、発行物の `Tracker.Core.dll` は RuntimeHost などに組み込まれるライブラリです。図のコンテナ内の処理は、これらの発行済み実行物の動作を表します。DebugHost と `Duck.Testing.RefereeDriver.Host` も、それぞれの発行先からイメージを作り、コンテナ内で対応するホストの `.dll` を `dotnet` で起動します。

後述する `base` の `rvo2` 起動例では、シミュレーター、Game Controller、Crane、Duck RuntimeHost を起動します。`comparison` は比較対象や DebugHost を追加する構成、`match` は対戦相手、AutoRef、ログ記録、試合進行制御を含む構成です。通常の `base` 起動後は Game Controller の試合設定を画面から行います。

RuntimeHost を変更したら起動ツールを実行し直します。AppHost を直接操作して RuntimeHost をコンテナで動かす場合は、後述の手動手順で `dotnet publish` も再実行します。

## Windows の前提条件

- Git と WSL を用意します。
- .NET 10 SDK。CI は `10.0.x` を使います。リポジトリに `global.json` はなく、SDK のパッチ版は固定されていません。
- Docker Desktop を起動し、Linux コンテナを実行できる状態にします。AppHost は Docker CLI と選択中の Docker 接続先を使います。
- Windowsで動かす既定構成では、Docker Desktop側で稼働中のWSL仮想アダプターが1つ必要です。
- 初回起動時は Docker Engine からコンテナレジストリへ接続できる必要があります。
- 引数なしの `base` を初めて起動するときは、依存関係を復元する前に課題 #158 のサブモジュールを準備します。 `--play-match` は不足分を自動で準備します。

課題 #158 の初回準備では、次の2つのサブモジュールだけを対象にします。

- `SslProto/src/external/ssl-game-controller` — `9b0765fe7a07a55124f6ee957d4559348462d227`
- `SslProto/src/external/ssl-simulation-protocol` — `1e719a8d410cc84847ec69104da44fed13738291`

コマンド実行前に、親リポジトリの `HEAD` と `index` の両方で、一覧の各項目に記した版を参照していることを確認します。通常の保存先は `.git/modules/SslProto/src/external/ssl-game-controller` と `.git/modules/SslProto/src/external/ssl-simulation-protocol` です。

作業コピーの有無にかかわらず、準備コマンドの前に両方の保存先ディレクトリを確認します。

各保存先に `index` がある場合は、作業コピーの有無を問わず、対応する固定版の `tree` と照合します。保存先を確認でき、作業コピーがない場合に限り、`index` が単に存在しない状態を未初期化として扱えます。

作業コピーがあるのに `index` がない場合、保存先や `index` を読めない場合、または状態を確認できない場合は準備を停止します。既存の作業コピーがある場合は、参照先が固定版と一致し、利用者の変更がないことも確認してください。別の `GIT_INDEX_FILE` が設定されている場合、参照先の不一致、追跡対象・未追跡の変更、または確認不能があれば準備コマンドを実行せず、人手で状態を解決します。

```powershell
git submodule update --init -- SslProto/src/external/ssl-game-controller SslProto/src/external/ssl-simulation-protocol
```

この手順では `--recursive` を付けません。利用者の `index` や既存ファイルを `reset`、`checkout`、`clean`、`stage` で上書きしないでください。実行後は、親リポジトリの `HEAD` と `index`、各サブモジュールの `HEAD` が固定版と一致し、既存の変更がないことを再確認します。現行 `tools/cloud/prepare.sh` による全リポジトリ準備は別の手順です。この最小準備で置き換えず、通常のクラウド起動にも検査を追加しません。

SDK や Docker の状態を確認する場合は次のコマンドを使います。

```powershell
dotnet --list-sdks
docker version
docker info --format '{{.OSType}}'
```

`dotnet --list-sdks` に .NET 10 SDK が表示されること、`docker version` に `Client` と `Server` の両方が表示されること、`docker info` の結果が `linux` であることを確認します。

## AppHost を直接起動する場合

`base` の `visibility_graph` は CM4 simulator を起動します。起動ツールの `--helper-free-compose` と `--persistent` が使う現行 Docker Compose では、CM4 を共有ネットワーク名前空間の起点にする方式を採用済みです。採用していないのは旧 DCP での実現方式であり、CM4 共有名前空間そのものではありません。この現行 Docker Compose は CM4 補助プログラムを必要としません。AppHost 直接起動で `Testing:Compose:StandardBaseEnabled=true` を指定できるのは、`Testing:Mode=base`、`Testing:Crane:Planner=visibility_graph`、`Testing:RuntimeHostOnWindows=false` の構成です。以下の `rvo2` の例は旧 DCP 経路で、CM4 simulator 自体を起動しません。

AppHost は Docker イメージのビルド元に `Tracker.RuntimeHost` の `Release` 構成の発行先を使います。先に RuntimeHost の `dotnet publish` を実行し、その後 AppHost を起動します。

日常の開発では次節の一コマンド手順を使います。以下の手動手順は AppHost を個別に操作・診断する場合に使います。

```powershell
dotnet publish Tracker/Tracker.RuntimeHost/Tracker.RuntimeHost.csproj --configuration Release --output Tracker/Tracker.RuntimeHost/bin/Release/net10.0/publish
dotnet run --project Testing/Duck.Testing.AppHost/Duck.Testing.AppHost.csproj -- --Testing:Mode=base --Testing:Crane:Planner=rvo2
```

起動時は Aspire の出力に表示された Dashboard URL を開いてください。Game Controller の画面は Dashboard に表示される `game-controller` の HTTP 接続先から開けます。各リソースの公開ポートは動的に割り当てられるため、実際に表示された URL を使ってください。終了時は同じ PowerShell ウィンドウで `Ctrl+C` を押します。別の Duck AppHost が既定の排他ロックを保持している場合は、その AppHost を先に終了してください。

RuntimeHost のコードを変更したら、上記の `dotnet publish` を再実行してから AppHost を起動し直します。AppHost が発行先から Docker イメージを作り、更新後のコードをコンテナ内で実行します。

## .NET ファイルからの起動手順

`scripts/start-duck-simulation.cs` は通常の `base` 構成を準備して起動します。引数なしで使うと、Windows 上で RuntimeHost を動かし、開発用 UDP 転送と Docker 側のサービスを起動します。

通常起動では、成果物の発行・構築・Docker 操作に進む前に、2つのサブモジュールの参照先、既存の作業コピーと保存された `index`、固定版に必要なデータ一式、実際の `.proto` ファイルと固定版の内容一致、取り込み・除外の規則、サブモジュール内の読み込み先を検査します。ファイルの比較では、Git の変更検出結果に頼らず、固定版に記録された内容と作業コピーの実データを直接突き合わせます。Protobuf の標準定義の読み込みと NuGet パッケージの解決は、通常の復元・構築の役割です。

未初期化の保存先がある場合も、固定版に必要なすべてのデータを既存のローカル保管領域だけから検証し、外部通信や不足データの自動取得を行わずに標準配置できる場合だけ準備します。もう一つの確認事項は、Git の処理に割り込む外部プログラムや、ファイルの読み書きを変換する外部プログラムが起動しないことです。どちらかを確認できない場合は変更せず停止します。`--help` と `--stop-persistent` はこの検査を行いません。

```powershell
dotnet run --file scripts/start-duck-simulation.cs
```

起動ファイルは、モードごとに必要なプロジェクトを先に発行します。引数なしと `--host-runtime` では、Windows 上の RuntimeHost に `Debug` 成果物を使い、転送用プロジェクトを `Release` 構成で発行します。転送イメージのビルド元もこの発行物です。

`--helper-free-compose` と `--persistent` は `Tracker.RuntimeHost` プロジェクトを `Release` で発行し、RuntimeHost を Docker 内で動かします。AppHost はこの発行物を使って RuntimeHost イメージを構築します。

Windows の `base` では、環境の境界を UDP ユニキャストでつなぎ、RuntimeHost へのビジョン再送は `224.5.23.2:10020/UDP` のマルチキャストを使います。不足する固定イメージは起動時に取得します。試合設定には管理画面を使ってください。

既定の起動は停止時に実行資源を片付ける方式です。同じ端末で `Ctrl+C` を押した後、プロセスの終了と記録の完了を確認してください。正常停止時の終了値は `0` です。AppHost が異常終了した場合は、その終了値を返します。資源を保持するときは同じ識別子で再起動し、削除時もその識別子を指定します。識別子を省略した場合の既定値は `duck-local-development` です。

RuntimeHost も Docker 内で動かす構成を選ぶ場合は、次のコマンドを実行します。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --helper-free-compose
```

一時起動が既定です。同じ端末で `Ctrl+C` を押し、`dotnet run` が戻るまで待ちます。端末に戻った後、`dotnet run` の終了値と AppHost の子プロセス終了値を別々に確認します。

`artifacts/duck-simulation/<stack-id>/apphost-*.stdout-stderr.log` には `AppHost exited with code ...; stdout and stderr drained.` が記録されます。これは AppHost の終了値と標準出力・標準エラーの回収完了を示します。端末の終了値、AppHost の終了値、ログの回収記録をそれぞれ照合してください。

通常の一時起動では、AppHost の正常終了時に Aspire が所有資源を停止します。AppHost 異常終了時に起動ツールが行う自動回収は、一時起動で今回取得した資源に限られます。`--persistent` は AppHost 終了後も資源を保持し、異常時も自動回収しません。所有関係を確認し、同じ `--stack-id` を指定して `--stop-persistent` で停止します。
```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --persistent --stack-id duck-local-dev
dotnet run --file scripts/start-duck-simulation.cs -- --stop-persistent --stack-id duck-local-dev
```

引数なしと `--host-runtime` は従来どおり Windows の `base` 構成を選びます。Windows RuntimeHost の開発用試合は `--play-match` で起動し、Docker 内 RuntimeHost の標準 `match` は `--play-docker-match` で明示します。Windows RuntimeHost の通信診断は `--windows-match-diagnostic` で明示し、正式受入とは扱いません。経路と製品の配置は [開発用 UDP 転送設計図](duck-development-udp-design.md) を参照してください。

### Windows の開発用試合を起動

[Windows の前提条件](#windows-の前提条件)を満たした端末で、Git、.NET 10 SDK、起動済みの Docker Desktop / WSL を用意し、リポジトリの最上位から次の1コマンドを実行します。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-match
```

変更のない作業コピーで実行します。初回は Git の取得先、NuGet、イメージ配布元へ接続できる必要があります。起動ツールは不足している固定の `Proto` を自動で準備し、現在の `desktop-linux` がローカルの Docker Desktop Linux/amd64 `Engine` を指すことを最初のイメージ取得前に確認します。起動ごとの一時 Docker `Context` と検証済みの `Engine ID` を、イメージ取得、AppHost 起動、起動ツールの異常時回収で共有します。AppHost も `Compose` の起動・再作成・停止前に同じ接続先と `Engine ID` を確認し、変更を検出した場合はその操作を中止します。確認と Docker CLI の操作は別コマンドです。一時 `Context` でも既存の Docker CLI 拡張機能の検索順を引き継ぎます。取得するのは９参照です。９サービスで共有する８件のイメージ参照と、転送イメージの構築に使う .NET 基底イメージ１件です。青 TIGERs と TIGERs の `Tracker` が同じイメージを使います。基底イメージは固定 `digest` で取得し、発行済みの `Dockerfile` が同じ参照を使うことを `Compose` の起動前に確認します。取得、サービス起動、転送イメージの構築は `linux/amd64` を使います。

標準 Windows 試合には `Docker Engine API 1.49` 以上と Docker Desktop の `containerd` によるイメージ保存が必要です。`docker image inspect --platform linux/amd64` から `Descriptor.digest` を読み、起動後はコンテナの `ImageManifestDescriptor` の `digest` と `platform` が取得した値と `linux/amd64` に一致することを確認します。従来のイメージ保存方式では、イメージ検査が成功しても `Descriptor.digest` が欠けることがあります。取得できなければ対象のイメージを表示して `Compose` の起動前に停止します。Docker Desktop の `Settings > General > Use containerd for pulling and storing images` と `Engine API` の版を確認してください。 [イメージ検査の仕様](https://docs.docker.com/reference/cli/docker/image/inspect/) · [Docker Desktop のイメージ保存方式](https://docs.docker.com/desktop/features/containerd/) · [コンテナ検査の仕様](https://docs.docker.com/reference/api/engine/version/v1.49/)

`--play-match` の RuntimeHost は `127.0.0.1:39113/UDP` でビジョンをユニキャスト受信します。環境が成立したかは次の記録で確認します。

- **取得と起動** — 起動した端末の `Prepare match image:` で取得対象を確認します。取得後の参照とイメージ ID は `artifacts/duck-simulation/<run-id>/windows-match-result.json` の `preflight.images`、実行中のイメージとの照合は同じファイルの `runningImages` で確認します。
- **通信** — `visionBefore` と `visionAfter` で `diagnostics.successfullyDecodedCount` と `trackerOutput.publishSuccessCount` の増加を確認します。`firstTracker` は Duck の追跡データの受信、`firstWorldModel` の `tracker_detected: true` と `available_tracker: true` は Crane 側での検出と利用可能を示します。
- **回収** — 終了後に `docker ps -a` で `duck.aspire.owner=duck-apphost` と結果の `runId` に対応する `duck.aspire.stack`、`duck.aspire.run` のラベルを照合し、所有コンテナが残っていないことを確認します。`docker network ls` では結果の `projectName` に対応する `com.docker.compose.project` ラベルを照合します。AppHost 側の停止エラーは `apphost-*.stdout-stderr.log`、異常終了後に起動ツールが行う回収のエラーは起動端末の `Session stack cleanup also failed:` を確認します。

`--play-match` では、タッチラインアウト、ゴールラインアウト、攻撃側の二度触りの後に GC と審判 UDP が同じ公式配置を示すと、試行の Simulator でボールだけを一度配置し、GC の再開判定を待ちます。転送処理の結果は AppHost ログの `WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND` で実行 ID と配置エピソードを照合できます。

起動準備後、初回キックオフの準備と `NORMAL_START` の送信は10秒以内です。ローカル送信完了後の5秒で、審判 UDP の `NORMAL_START` を同じ試合の GC API と照合します。どちらの時間切れも `status=kickoff_confirmation_timeout` です。その確認後、`RUNNING` を別の10秒で確認し、時間切れは `status=start_timeout` です。`RUNNING` 確認から試合終了までの上限は5分です。GC API で `RUNNING` を照合した審判 UDP のマイクロ秒時計で減少を確認し、`inPlayProgress` と `termination` の両方が揃えば試合は完走です。ボール配置の送信は AppHost ログ、配置成功とその後の再開の対応は同じ実行 ID の GC イベント履歴で確認します。時計の進行だけで個別の配置成功は判定しません。前後半の長さは既定45秒で、`--play-match --half-seconds 60` のように1から148秒の範囲で指定できます。#231 の `--on-penalty` は #241 では未提供です。`PK` 発生時の停止・続行の切り替えは別工程です。PK戦には対応しません。

[#231 の実測](https://github.com/ibis-ssl/Duck/pull/231) はコミット `3c0b8b8019a1f7fffdd814dc82cb1c3c071e4f0b`、実行 ID `local-20261211T094903Z-d687c8e966be4cdd971c3b7d40574128` の試行です。９参照がない状態から取得、構築、通信、回収を確認しました。結果は `start_timeout`、終了値は 1 でした。

初回キックオフは、同じ実行ディレクトリの AppHost ログで `WINDOWS_MATCH_KICKOFF_SUMMARY` を検索すると、`NORMAL_START` の送信、GC 応答、準備中の審判 UDP の観測、時計判定を一行で確認できます。`WINDOWS_MATCH_KICKOFF_SEND` と `WINDOWS_MATCH_KICKOFF_UDP` は実行 ID・試行番号・コマンドカウンターで突合できます。`initial_output_received` は制御 WebSocket の送信前の初期応答です。指令単位の ACK はありません。送信結果は WebSocket の終了処理を待たずに記録します。送信の期限は準備開始から10秒です。送信用 WebSocket は初期 `matchState` で準備状態を再確認します。GC がすでに `NORMAL_START` を発行している場合、Duck は送信を中止します。審判 UDP と GC API の照合期限はローカル送信完了から5秒で、照合が成立した時点で判定します。審判 UDP の `NORMAL_START` 確認後、別の10秒で GC API と照合して `RUNNING` を確認します。試合中は GC API で `RUNNING` を照合し、`udp_clock_us` で時計の減少を判定します。`api_clock_us` は GC API 側の観測値です。`clock_window` は時計を判定した時点が期限内か期限後かを示します。期限後に判明した送信結果は `WINDOWS_MATCH_KICKOFF_LATE_SEND`、タイムアウト後に読み直した GC 状態は `WINDOWS_MATCH_KICKOFF_POST_DEADLINE` に出ます。結果 JSON では `startDiagnostics`、`kickoffSummary`、`lateKickoffActions`、`postDeadlineControllerRead` を参照してください。

審判 UDP の `match_consistent_packet_observed` は、送信後に取得した配信が対象 GC API の青黄両チーム名・得点・指令・ステージと一致し、送信前の UDP と同じ送信元 ID でカウンターが一つ進んだことを示します。指令発行時刻とパケット時刻は GC 内の順序確認にのみ使います。Windows の送信時刻との比較は行いません。`unverified_packet_observed` は、UDP は取得したものの対象試合との照合が成立しなかった場合です。どちらもこの試行の指令による反映は `effect=unconfirmed` として記録します。

Windows の試合コマンドでは、SSL Vision 表示画面も自動で起動します。
Aspire の `vision-viewer` にある `vision-viewer-http` を開くと、フィールド上のボールとロボットの位置を見られます。Game Controller の操作画面とは別です。

表示画面のポートは既定では Windows ホストのループバックにだけ割り当てられます。同じ `LAN` からの観戦は、利用環境で設定した転送先を開いてください。

### Docker 内 RuntimeHost の標準 `match`

固定入力の確認・不足分の準備を含む Docker 内 RuntimeHost の標準 `match` は、次の別名で起動します。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-docker-match
```

この経路は青 TIGERs、TIGERs AutoRef、SSL `log recorder`、`match controller` を含みます。入力がそろっていれば確認なしで進みます。不足があれば、固定 `Proto` の URL・コミットと、取得する Docker イメージの固定参照・linux/amd64 の照合値・Docker Desktop の実行環境を一度に表示します。対話端末でその計画に `OK` を入力した場合だけ準備を開始し、準備前に同じ計画か再照合します。拒否、入力終了、非対話端末、または計画の変更では取得・AppHost 起動を行いません。AutoRef の Java `agent` は事前照合済みの固定 AutoRef linux/amd64 イメージ内の `JDK` 25 で生成します。生成時はコンテナがイメージを自動取得しないようにし、イメージが消えていたら停止します。入力は読み取り専用、生成先は AppHost の `obj/Debug/net10.0` です。ビルド後は AppHost が実際に使う `bin/Debug/net10.0` の補助ファイルもハッシュ照合し、不一致なら検証済みの `obj` 出力からその試験用出力内だけを修復します。修復できない場合は AppHost 起動前に停止します。`--prepare-missing` と `--half-seconds` はこの経路では受け付けません。手動の生成・コピーやホストの Java は不要です。固定入力の不一致または取得失敗は理由を表示して試合開始前に停止します。

`--play-docker-match` の取得計画は AppHost の `match` の資源登録と固定 `image lock` に対応します。そこには Simulator、CM4 simulator、Game Controller、Crane、TIGERs、AutoRef、SSL `log recorder` の7サービスと、RuntimeHost と RefereeDriver の `Dockerfile` 基底イメージ2件が含まれます。CM4 補助プログラムの生成用イメージ `match-build-cm4-helper` は、検証済みの生成物がまだない場合に限って計画へ加え、生成物が最新なら取得対象から外します。診断構成向けの転送イメージ を標準 `match` に加えて取得することはありません。参照名を別版へ置き換えず、Linux/amd64 `digest` を照合します。

`Dockerfile` とサービス構成から読む設定を含む詳細は [AppHost の試合設定](Duck.Testing.AppHost/Program.cs) と [固定 `image lock`](Duck.Testing.AppHost/linux-image-lock.json) を参照してください。

### Windows RuntimeHost の診断

既存の Windows 試合コマンドとは分離した診断用 Windows RuntimeHost 実行は、明示して以下を実行します。この診断も正式受入とは扱いません。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --windows-match-diagnostic
```

不足している固定 `Proto` や Docker イメージをこの診断起動で明示的に準備する場合は、`--prepare-missing` を加えます。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --windows-match-diagnostic --prepare-missing
```

診断試合の前後半は既定で各45秒です。 `--windows-match-diagnostic --half-seconds 60` のように指定すると、前後半を同じ秒数へ変更します。指定範囲は1から148秒までの整数です。試合の打ち切り上限5分は別の条件であり、変更しません。通信の確認後、初回キックオフ操作から 10 秒の間に審判の `NORMAL_START`、Game Controller の `RUNNING`、前半時計の減少を確認します。その後も試合を進め、`POST_GAME` と終了後の再受信を確認してから診断の成功とします。これは正式受入とは扱いません。最大試合時間は５分です。終了結果と検証に使ったサンプルは `artifacts/duck-simulation/<run-id>/windows-match-result.json` に残ります。同じ場所に起動条件と AppHost ログが残ります。中断には同じ端末の `Ctrl+C` を使います。

フル試合 CI は候補コミットのブランチを指定し、`.NET tests` の手動実行で `mode=match` と `require_full_match=true` を選びます。`ASPIRE full-stack Linux acceptance` の完了と、試合 artifact の `status=passed`、`fullMatchPassed=true`、`initialKickoff`、`inPlayProgress` を確認します。Linux では正常キックオフ後に前半時計が進んだ二点を確認し、`MATCH_TRANSITION` の `in_play_progress` に時計の値を記録します。時間切れと、試合ジョブの省略は完走の条件を満たしません。この CI の試合構成は Linux 上のフルスタックです。Windows と Docker Desktop 間の実通信は Windows 実機の実行記録で確認します。

AppHost を直接起動する従来手順では、RuntimeHost は Docker コンテナ内で動作します。AppHost がイメージのビルドに使う `Tracker.RuntimeHost` の `Release` 発行物を、起動前に手動で用意します。この手順は、起動ファイルの引数なしの既定構成とは別です。
旧 `Testing:Compose:HostNetworkingEnabled=true` は起動時に拒否されます。転送なしの過去の直接経路試験では、Windows 上の RuntimeHost が受信したビジョンデータは0件でした。[直接経路の試験記録](../reports/issue128-relay-free-direct-path-20261118.md)。現在の起動ファイルは[開発用 UDP 転送](duck-development-udp-design.md)を使います。
## モードと補助ファイル

CM4 補助プログラムの要否は、起動経路とモードで決まります。起動ツールの `--helper-free-compose` と `--persistent` が選ぶ現行 Docker Compose は、`base` の CM4 共有ネットワーク名前空間構成を採用済みで、補助プログラムを必要としません。採用していないのは旧 DCP での構成実現方式であり、共有名前空間ではありません。AppHost 直接起動時の `Testing:Compose:StandardBaseEnabled=true` も、同じ共有名前空間構成を使います。AppHost 直接起動でこの設定を使えるのは、`Testing:Mode=base`、`Testing:Crane:Planner=visibility_graph`、`Testing:RuntimeHostOnWindows=false` の場合です。旧 DCP の `base` と `comparison` は `visibility_graph` で CM4 simulator を使い、`rvo2` では CM4 simulator を起動しません。旧 DCP の `match` は既定の `rvo2` でも CM4 simulator と補助プログラムを使います。

| 補助ファイル | 用途と必要なモード | このリポジトリでの準備 |
| --- | --- | --- |
| `cm4-transport-control` | 旧 DCP の `base`／`comparison` で CM4 simulator を使う場合と、旧 DCP の `match` で必要な Linux x64 補助プログラムです。 | 旧 DCP の `base`／`comparison` で `rvo2` を使う場合は不要です。GitHub Actions は Ubuntu 上で必要な場合に生成します。共有ネットワーク名前空間構成では使いません。 |
| `autoref-game-log-agent.jar` | `match` の AutoRef コンテナに付ける Java エージェントです。AutoRef のモジュールが有効になった後、既存の `GameLogRecorder` を開始します。 | `--play-docker-match` は事前に照合した AutoRef linux/amd64 イメージ内の `JDK` 25 で生成します。生成時にイメージ取得は行わず、イメージが失われた場合は停止します。GitHub Actions は `scripts/build_autoref_game_log_agent.sh` と Ubuntu の `javac --release 17` を使います。AppHost のビルド・発行後に、実際の `bin` 出力を検証済み `obj` 内のファイルと照合し、古い内容なら安全に修復します。 |

コピー元は AppHost プロジェクトの `$(IntermediateOutputPath)` です。`--play-docker-match` と CI は `Testing/Duck.Testing.AppHost/obj/Debug/net10.0` に準備し、ビルド時に `bin/Debug/net10.0` へコピーされます。`Release` など別の構成では中間出力先も変わります。AppHost のビルド自体はファイルが存在する場合だけコピーし、欠落していても生成しません。起動ツールはビルド後、実際に使う `bin` の補助ファイルの SHA-256 を検証済み `obj` 内のファイルと比較し、古い内容を検出した場合は `bin/Debug/net10.0` 内でのみ修復してから起動します。直接起動する場合は事前に準備してください。

一方、Crane の起動を補助する `crane-launch-overlay` は AppHost のビルドで Linux x64 向けに自動発行されます。この処理は CM4 補助プログラムや Java エージェントの生成を含みません。

旧DCPの `base` を `visibility_graph` で起動する場合は CM4 補助プログラムが必要です。`match` では CM4 補助プログラムと Java エージェントの両方を使います。Windows 用の起動ファイルが扱う2つの `base` 構成では、これらの事前準備は不要です。CI は Ubuntu 上で `match` 用の両ファイルを準備します。
[課題 #53](https://github.com/ibis-ssl/Duck/issues/53) の過去調査では、確認した画面なしでの起動、CI 設定、録画クラス、画面設定から自動録画開始の設定・引数は見つからず、Java エージェントから既存の録画開始 API を呼んで実ログ生成を確認しています。全呼出箇所を網羅した調査ではないため、別の開始方法が存在しないと断定したものではありません。

## 検証範囲と未確認事項

本書の起動構成と準備処理は、[AppHostの登録処理](Duck.Testing.AppHost/Program.cs)、[共通資源の登録処理](Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs)、[プロジェクト設定](Duck.Testing.AppHost/Duck.Testing.AppHost.csproj)、[Windows用のファイル起動ツール](../scripts/start-duck-simulation.cs)、[CI定義](../.github/workflows/dotnet-test.yml)と照合しました。今回の文書作業では、掲載した復元、発行、AppHost起動をWindows/Docker Desktop上で実行していません。手順は実装から確認したもので、この作業場所での起動成功を示すものではありません。

通常の `dotnet test` は `Tracker/Tracker.Tests/AspireFullStackAcceptanceTests.cs` を既定でコンパイル対象から外します。そのため、通常のテスト成功は Docker コンテナを使う全体の受入試験の成功を示しません。`.github/workflows/dotnet-test.yml` の `workflow_dispatch` は `comparison` または `match` の受入経路を実行できますが、条件により処理が省略される場合があります。省略を成功とは扱わず、同じコミットでの CI 結果を確認してください。

AppHost が異常終了したときは、端末に表示された起動ツールの終了値と `artifacts/duck-simulation/<stack-id>/apphost-*.stdout-stderr.log` を照合してください。ログファイルには AppHost の終了値に加え、標準出力・標準エラーの回収完了も残ります。起動前に記録先を作れない場合は AppHost を開始せず、稼働中のログ書き込みに失敗した場合は AppHost と子プロセスを停止します。Docker 実機での異常経路確認は未実施です。

### #145 先行版の実機記録

以下は #145 に含まれた先行版の実測記録であり、この候補の受入結果ではありません。[課題56の11月14日の常駐再参加実測](../reports/issue56-local-launch-lifecycle-20261114.md)では、同一の識別子で再参加した7件のうち4件を再利用し、Duck・Game Controller・DebugHostの3件を再作成しました。これはプログラム変更後に更新されることを確かめた結果ではありません。[11月19日の常駐停止検証](../reports/issue-128-pr130-persistent-shutdown-verification-20261119.md)と[一時起動の停止検証](../reports/issue-128-pr130-session-shutdown-verification-20261119.md)には、それぞれの停止処理、終了値、出力回収と所有資源の後片付けを記録しています。既定の識別子を明示した常駐の起動・再起動・停止は[実機で確認しました](../reports/issue-128-pr130-default-stack-id-verification-20261119.md)。

### 現行経路と過去の証跡

Windows の `base` では RuntimeHost へのビジョン再送にマルチキャストを使い、`--play-match` では `127.0.0.1:39113/UDP` へのユニキャストを使います。どちらも Windows と Docker の境界は開発用 UDP 転送で接続します。転送を使わなかった旧試験の画像通知0件や旧ポート切替の記録は、現在の経路の検証結果ではありません。この記録では、引数なしの `base` の実通信、CM4 再作成後の再受信、現行版の対象イメージ不在からの受入は確認していません。

FA780 のキャッシュ使用試行では、実装版 `2de1b5b6fc623aff4e96eeccfecf77bb4caec1ce` の標準 `--play-match` で、Simulator の Vision を Windows の RuntimeHost が受信し、ibis Tracker を出力しました。同じ試行で Docker 内の Crane が Tracker を受信・解析し（`tracker_udp_received`、`tracker_parsed`）、世界モデルに Vision と黄の自陣（`on_positive_half:false`）が記録されました。Game Controller の審判 UDP、時計進行、`POST_GAME` も確認しました。この試行では、引数なしの `base` の実通信、CM4 再作成後の再受信、現行版の対象イメージ不在からの受入は確認していません。[FA780 の検証記録](https://github.com/ibis-ssl/Duck/pull/241#issuecomment-7646269417)。

2026-12-12 の別試行では、新規クローンで FA780 の Docker 資源がない状態から、手動で取得せず標準 `--play-match` を実行しました。対象9参照、Linux amd64、映像受信と追跡情報の送受信、Crane の認識、審判時計の進行、0–0 での `POST_GAME`、終了値0と資源回収を確認しました。この結果は実装版 `1aca53890f49738d902223b5b92b09a799ae43a2` の環境受け入れで、#218 の候補コミット自体の実機結果ではありません。[FA780 キャッシュなしの環境受入記録](https://github.com/ibis-ssl/Duck/pull/241#issuecomment-7648322255)。

PR #135 で検討した旧 DCP での実現方式は採用していません。現行の Docker Compose では、CM4 を共有ネットワーク名前空間の起点とする方式を採用しています。失敗の実測記録と Docker 構成に関する仮説は分けて保持し、Docker 資源作成失敗の実測はありません。レビュー時に案として挙がった模擬器の応答先 `127.0.0.1`、機体制御側の指令 `12345/UDP`・設定 `12350/UDP`・応答用一斉送信、DCP 成立条件の再評価、I81-07H 重複見出しの整理は当時の記録であり、現在の構成や新しい実測の根拠にはしません（[PR #135 通常レビューの4件](https://github.com/ibis-ssl/Duck/pull/135#issuecomment-6997075946)）。

Docker 内 RuntimeHost の標準 `match` は `--play-docker-match` が不足する固定入力と Java エージェントを準備してから AppHost をビルドします。追加の `PowerShell` 準備スクリプトや利用者による生成物のコピーは不要です。

関連する実装・検証記録は [Aspire シミュレーションテスト環境](../Tracker/Design/Testing/aspire-simulation-test-environment.md) と [課題 49 のフォローアップ記録](../Tracker/Design/Testing/issue49-kickoff-api-phase-followup.md)を参照してください。

## 課題 #128 の2026-11-18時点の整理

Windows 上の RuntimeHost と Docker 側の各製品を結ぶ、中継なしの直接 UDP 経路は成立していません。Windows 側 RuntimeHost は 10020/UDP を待ち受け、224.5.23.2 を受信先として登録していましたが、観測時間中のビジョン受信は0件でした。Simulator と Game Controller は同じ Linux ネットワーク名前空間内でビジョンを送受信しましたが、Windows への到達とトラッカーの送信は確認できませんでした。詳細は [課題 #128 の直接 UDP 記録](../reports/issue128-relay-free-direct-path-20261118.md) を参照してください。

### 2026-11-18 の追加実測記録

Simulator は設定成功時に `SimulatorResponse` を返さないため、成功の確認応答は観測できません。Windows 上の RuntimeHost 候補ではビジョンとトラッカーをそれぞれ0件受信しました。別の試験ではビジョンの受信とトラッカーデータの生成まで確認しましたが、Crane の UDP 11010 受信待ち数は0件で、トラッカー未受信の警告が続きました。これらの結果は、Windows と Docker の間の中継なし通信が成功したことを示しません。標準 DCP から CM4 補助プログラムを完全に除く対応も未完了です。

## 課題 #128: 2026-11-18 の補助プログラムなしの一時起動記録

起動ツールの `--helper-free-compose` と `--persistent` では、CM4 用 C 補助プログラムを使わない Docker の構成を起動します。CM4 の所有側、Simulator、Game Controller、Crane は同じネットワーク名前空間にあり、Docker 内の Duck RuntimeHost は同じ Docker ブリッジに接続します。永続化した構成の停止コマンドは `--stop-persistent --stack-id ID` です。

RuntimeHost のビジョン転送設定と実装は削除しました。旧 `Testing:Compose:HostNetworkingEnabled=true` はアプリケーション内の中継を必要としていたため、現在は拒否します。Windows から直接マルチキャストした実測ではビジョンの受信は0件で、Docker 内の受信経路が成立したとは扱いません。

Duck RuntimeHost イメージのビルド対象には `Tracker/Tracker.RuntimeHost/bin/Release/net10.0/publish` を使います。この発行先と Docker のビルド対象には `.cs` / `.csproj` はありません。`Tracker.RuntimeHost.dll` と依存ライブラリは実行用の成果物としてイメージに含めます。現時点では Windows 上で動かす構成に次ぐ暫定代替として扱います。実測時に Crane の `/world_model` は `tracker_detected: true` と `available_tracker: true` を報告しました。詳細な受信状況、所有側の再作成、その証拠の限界は [課題 #128 の標準構成記録](../reports/issue128-standard-dcp-helper-free-20261118.md) を参照してください。

### 2026-11-18 時点の暫定事項

この「補助プログラムを使わないDocker構成」は、現在利用できる中での暫定代替です。`Tracker.RuntimeHost.dll`はDuck RuntimeHostイメージに含まれます。2026-11-18の実測ではCrane自身の`/world_model`がトラッカーを検出し、既存イメージを変更せず、Duckのプロジェクト一式をコンテナに共有せずに処理しました。Windows上のRuntimeHostが直接マルチキャストでビジョンを受信した件数は0です。下図では代替構成の実際の配置と、Windowsからの通信が未成立だった経路を分けて示します。この結果はWindowsから中継なしで直接通信できたことを示さず、Duckのコンパイル済み実行ファイルをコンテナに置かない最終構成でもありません。

```mermaid
flowchart LR
  subgraph LinuxDocker["Docker Desktop Linux: 暫定 fallback（実測済み）"]
    Owner["CM4 owner"] -->|shared network namespace| Sim["Simulator"]
    Owner -->|shared network namespace| GC["Game Controller"]
    Owner -->|shared network namespace| Crane["Crane"]
    Sim -->|Vision multicast 224.5.23.2:10020| GC
    Sim -->|Vision multicast 224.5.23.2:10020| DuckRH["Duck RuntimeHost container\ncompiled Tracker.RuntimeHost.dll"]
    DuckRH -->|Tracker multicast 224.5.23.2:11010| Crane
    Crane -->|CM4 feedback via shared loopback| Owner
  end
  Native["Windows native RuntimeHost\n0 Vision packets in measured run"] -. "direct multicast unproven / failed sample" .-> Sim
```

## 課題 #14: 比較構成の補助プログラムの準備

旧 DCP の CM4 補助実行ファイルを必要とする場合は、全資源の起動前に実行ファイルと生成時の入力を照合します。Linux x64 の既存 C コンパイラーを使える環境では、リポジトリの最上位で次を実行します。

```bash
bash scripts/prepare-cm4-transport.sh Testing/Duck.Testing.AppHost/obj/Debug/net10.0
```

生成された `cm4-transport-control` と `cm4-transport-control.sha256` を一組として扱います。CI の同じソースに対する成果物にもこの2ファイルが含まれます。Windows では正規 CI の成果物とマニフェストを照合してから、この2ファイルだけを対応する中間出力先へ配置し、AppHost を再構築します。Release の場合は中間出力先も Release とします。異なるソースやハッシュの不一致、欠落、Linux x64 の静的実行形式でない場合は起動前に停止します。自動ダウンロードはしません。コンパイラーも正規成果物もない場合は準備できないため、起動を続けません。既存の #158 の Proto 準備とは別です。通常の補助プログラムなしの構成には適用しません。

## Windows 開発用試合の自動録画

### Windows 標準試合のキックオフとカメラ

`--play-match` は 6 × 9 m のフィールドを保ち、左右のカメラ2台と、シミュレーター付属の Realistic を既定で使います。各ハーフの開始準備ではボールだけを中央に置きます。ロボットの位置や速度は書き換えず、各チームに任せます。座標や向きの揺れに加え、検出抜け、カメラ位置誤差、通信ロスも模擬します。

- `--camera-count 1|2`：既定は2台。
- `--vision-noise on|coordinates|off`：`on` は Realistic（既定）、`coordinates` は従来の座標・向き等のノイズのみ、`off` は検出ノイズなしの None です。None でも従来のボール遮蔽は有効です。
- 比較例：`dotnet run --file scripts/start-duck-simulation.cs -- --play-match --camera-count 1 --vision-noise off`
- 採用値とプロファイル名は試走フォルダーと MCAP の `match-settings.json` に記録します。診断モードと Docker 標準試合の既定は変更しません。

標準の `--play-match` は追加設定なしで録画を開始し、Visionの生パケット（複数カメラを含む）、Duck・TIGERs・ER-Forceの各Tracker出力、審判指令を、試走の `recording/match-capture.jsonl` に同じUTC時刻で記録します。フィルターは録画に影響しません。

録画ディレクトリの準備、Composeマウント、受信、書き込み、確定のどこかに失敗した場合、標準試走を録画なしで続行しません。録画結果は試走フォルダーの `artifacts/duck-simulation/<stack-id>/windows-match-recording-result.json` で確認します。`status` は、録画が確定した場合は `complete`、一部を確定できたものの試走全体の録画が不完全な場合は `incomplete`、元のJSONLがない場合は `missing`、元のJSONLはあるもののMCAPを一つも確定できなかった場合は `finalization_failed` です。`archives` に列挙された試走フォルダーからの相対パスを開き、実際に残っているMCAPを確認してください。

MCAPが残らない場合もあります。録画結果のJSON自体がない場合も含め、`recording/` 以下に残っているJSONL、途中の `.partial`、MCAPの有無を確認し、録画のエラーはAppHostの出力や転送サービスログを確認してください。試合の成否や失敗段階は、同じ試走フォルダーの `windows-match-result.json` で録画とは別に確認します。欠けた入力を受信済みとして補いません。不完全な記録は完成MCAPとして扱わず、取得済みの時系列・試合設定・終了結果と区別して確認できます。Windows開発用試合の検証ログであり、RuntimeHostの既存MCAP設定は変更しません。
