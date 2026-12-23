# 試験ごとに起動するサービス

**どこで Duck を動かしますか？** 同じ Windows 端末から試合を始めても、次の二つは別の構成です。

| 試験 | Duck トラッカー | 試合を進めるのは | 結果を読む |
| --- | --- | --- | --- |
| [`--play-match`](#windows-で-duck-を動かす) | Windows | Windows の AppHost | `windows-match-result.json` |
| [`--play-docker-match`](#docker-で-duck-を動かす) | Linux コンテナ | `match-controller` コンテナ | [`match-result.json`](aspire-apphost-match.md#試合結果を読む) |

試合をせずに [ビジョンやトラッカーを比較する](#試合を始めずに確認する)こともできます。起動コマンドと準備は [試験の起動手順](../../../Testing/README.md) を参照してください。

## 全体のどこか

[試験環境全体](aspire-simulation-test-environment.md)のうち「資源を登録・起動」を扱います。
**資源**とは、AppHost が管理するサービスやプロセスです。DCP（Aspire の起動管理機能）がコンテナを作成し、状態を AppHost に通知します。

![構成の選択から資源登録・通信・準備判定・終了まで](aspire-apphost-flow-overview.dio.svg)

## Windows で Duck を動かす

`--play-match` では Windows の Duck がビジョンを受け取り、追跡結果を Docker に返します。
Docker 内の `duck` と `match-controller` は起動しません。

![Windows と Docker で異なる Duck の場所、試合制御と観測の担当](aspire-apphost-match-hosts.dio.svg)

| 図の役割 | サービス名 | 何をするか |
| --- | --- | --- |
| Windows の試合制御 | AppHost の `WindowsDevelopmentMatch` | 試合を進め、実行ごとの結果を保存 |
| Windows の追跡 | `duck-host-runtime` | `Tracker.RuntimeHost` で位置を推定 |
| 転送 | `development-udp-transfer` | Windows 側の転送処理とビジョン・追跡結果をやり取り |
| 試合 | `simulator`、`game-controller`、`autoref-tigers` | 競技環境の再現、審判指令の配信、自動審判 |
| 対戦 | `crane`、`cm4-sim`、`tigers-blue` | Crane の制御と中継、青チームの対戦 AI |
| 観測 | `tracker-tigers`、`tracker-erforce`、`vision-viewer` | `vision-viewer` は Duck の追跡結果（11010）を表示。TIGERs（11011）と ER-Force（11012）の結果は MCAP に記録し、再生時に比較 |

**TIGERs が二つ見える理由**：青の AI と観測用トラッカーは同じイメージを使いますが、別のコンテナです。
観測用は対戦に参加しません。[対戦側の登録](../../../Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs)と[観測側の登録](../../../Testing/Duck.Testing.AppHost/WindowsDevelopmentMatchInputs.cs)で役割を分けています。

[Windows 試合の入力一覧](../../../Testing/duck-development-udp-design.md#windows-標準起動での試合確認)の9参照はコンテナ数ではありません。
9サービスで共用する外部イメージ8件と、転送用のイメージを作るための .NET 基底1件です。

## Docker で Duck を動かす

`--play-docker-match` では Windows の起動ツールが入力を確認し、AppHost に `Testing:Mode=match` を渡します。
Duck・試合制御・記録は Docker 内で動きます。**ビジョンを Windows に戻す経路は使いません。**

- **開始前**：[入力と Docker 接続先](aspire-apphost-match.md#起動前の確認)を確認します。
- **試合中**：[開始から終了までの流れ](aspire-apphost-match.md#試合の開始から終了まで)と[ボールの配置先](aspire-apphost-match.md#ボールをどこに置くか)を確認します。
- **設定を変えるとき**：[試合時間・初期状態・審判の設定ファイル](aspire-apphost-match-settings.md#試合の設定ファイル)を確認します。

試合制御を除いて準備だけを確認する場合は、AppHost に `Testing:MatchReadinessOnly=true` を渡します。
この場合も記録用の `ssl-log-recorder` を登録しますが、`match-controller` がないため試合結果は生成しません。

## 試合を始めずに確認する

以下の指定は [AppHost](../../../Testing/Duck.Testing.AppHost/Program.cs) への起動引数です。たとえばビジョンだけを調べるなら、`--Testing:VisionSimulationOnly=true` を渡します。

| 確認したいこと | 指定 | 確認先 |
| --- | --- | --- |
| Duck 単体の起動 | `Testing:RuntimeHostOnly=true` | Duck だけを起動。Simulator は含まない |
| Simulator の入力 | `Testing:VisionSimulationOnly=true` | Simulator → Duck の復号数が `/health/vision` で増えるか |
| 審判の指令 | `Testing:GameControllerVisionOnly=true` | [RefereeDriver の UDP と API](aspire-apphost-diagnostics.md#審判の指令を調べる) |
| 追跡結果の差 | `Testing:Mode=comparison` | [DebugHost の比較画面](aspire-apphost-diagnostics.md#追跡結果を比較する) |

ビジョンだけの試験では [Simulator の起動設定](aspire-apphost-diagnostics-details.md#ビジョン入力だけの試験)を使います。比較モードとは違い、受信と復号までが確認範囲です。

## DCP 経路の対象資源

起動時に実行 ID、資源 ID、完全なコンテナ ID、ネットワーク ID を記録します。
次の図は **Docker 内で通信する構成** です。比較用と試合用の資源を一緒に示しており、すべてを同時には起動しません。

![Docker 内の配置。下の比較モードの枠は追跡結果を比べるときだけ使う](aspire-apphost-placement.dio.svg)

- **入力**：`simulator` がビジョンを `224.5.23.2:10020` へ送ります。別の SSL-Vision は起動しません。
- **追跡**：`duck` がトラッカー本体です。基本・比較では `sim` 設定で `TrackerWrapperPacket` を `224.5.23.2:11010` へ送ります。DCP の対戦では同じ宛先で受信し、Duck の送信は止めます。
- **比較**：`tracker-tigers` と `tracker-erforce` もビジョンと審判情報を受けて 11010 へ出力します。[比較用の `debug-host`](tracker-comparison-debug-design.md) は表示・記録・再生を担当し、自分では追跡も送信もしません。青の対戦 AI は起動しません。基本構成でビジョンだけを表示する場合は、追跡結果を受信しません。
- **審判**：`game-controller` だけが `224.5.23.1:11003` に指令を送ります。`referee-driver` を選んだ場合はコンテナ内で受信し、制御 API の応答と照合します。

## 対戦時の CM4 通信経路

図の下段がロボットの制御経路です。入力だけの試験では、上段の Simulator から Duck への通信だけを見ます。

![ビジョン・追跡・審判の配信と下段の Crane、CM4、Simulator 間の制御・応答](aspire-apphost-communication.dio.svg)

Docker 内で Duck を動かす `match` 構成では、`CraneIbisPacketAdapter` が 65 バイトの指令を11台分（計715バイト）まとめて `cm4-sim:12345` に送ります。
設定の送信先は `cm4-sim:12350` です。CM4 が `mode 3` で Simulator に渡し、Crane から直接は送りません。[転送と再接続](aspire-apphost-transport.md)

Windows 標準試合では [機体フィードバックの選択](../../../Testing/duck-development-udp-design.md#windows-標準試合で機体フィードバックを選ぶ) によって Docker 内の機体通信を切り替えます。

## イメージと実行ファイル

[Linux コンテナの構築に使うファイル](aspire-apphost-match-settings.md#コンテナに入れるファイル)は、[試合で使う設定ファイル](aspire-apphost-match-settings.md#試合の設定ファイル)とは別です。
起動後は [サービスごとの準備判定](aspire-apphost-readiness.md)で、同じ試行の入力や復号が進んでいるかを確認します。
