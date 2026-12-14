# Duck の試験環境の全体設計

> **現行設計案。全体移行・全経路の受入は未完了です。** Windows AppHost から Aspire 13.5.4 の DCP 資源を登録し、利用者自身の Docker Desktop 内で Linux コンテナを実行します。ここでは何を試験し、各経路がどこで動き、どの資料で詳細を確認するかを示します。

## 何を検証するか

同じ試行の資源が正しく起動し、ビジョン・追跡・審判・ロボット制御の通信が進み、準備状態と試合結果を確認してから所有資源を回収できるかを検証します。DCP の資源通知、Docker の所有情報、サービス別の準備確認は異なる証拠として扱います。

## 構成と起動場所

![試験環境の配置](aspire-apphost-placement.dio.svg)

![試験環境の全体の進行](aspire-apphost-flow-overview.dio.svg)

| 経路 | AppHost／RuntimeHost の場所 | 主な資源 | 使いどころ |
| --- | --- | --- | --- |
| Windows `base`（引数なし） | AppHost と `Tracker.RuntimeHost` は Windows | Docker Desktop の Simulator、Game Controller、Crane、CM4 シミュレーター、UDP 転送 | 試合は手動で操作します。青の対戦 AI と自動審判は起動しません。 |
| Windows `--play-match` | AppHost と `Tracker.RuntimeHost` は Windows | Docker Desktop の試合資源。対戦 AI と受動観測器は別サービス | Windows 標準試合の起動・通信・時計・終了記録。実行手順は [試験の起動手順](../../../Testing/README.md)、条件は [Windows 試合設計](../../../Testing/duck-development-udp-design.md)。 |
| DCP `comparison` / `match` | AppHost は Windows、RuntimeHost と試験資源は Linux コンテナ | 同じ DCP 管理のブリッジに所属するコンテナ | 比較、準備確認、統合試合。登録と役割は[資源設計](aspire-apphost-resources.md)、通信は[転送設計](aspire-apphost-transport.md)。 |
| Windows `--play-docker-match` | AppHost は Windows、RuntimeHost と標準 DCP `match` 資源は Linux コンテナ | 固定入力を確認してから DCP が起動する試合資源 | [試合前に入力と接続先を確認](aspire-apphost-match.md#起動前の確認)。 |

DCP は Developer Control Plane の略で、Aspire が資源の作成・状態通知・停止を管理する起動管理機構です。DCP 自体は UDP 転送をしません。Docker Engine がコンテナを実行し、資源間通信は同じ DCP 管理ネットワーク内で行います。コンテナ内で通信を完結させる標準 DCP 経路では、Windows ホストへの UDP 公開、中継、`--network host` は設計経路に含めません。Docker Desktop の Linux 仮想環境や WSL 2 の構成変更も求めません。

AppHost が読む [設定の入口と上書き順](aspire-apphost-yaml.md)は経路ごとの起動手順と分けています。たとえば `--play-match` は起動ツールが `base` の設定を上書きして Windows で試合を進めます。

## 主な通信

| 送信元 → 宛先 | 通信 | この資料で確認すること |
| --- | --- | --- |
| `simulator` → Duck / Game Controller / 観測器 | SSL-Vision `224.5.23.2:10020/UDP` | ビジョン受信と復号の準備判定。 |
| Duck・選択した追跡器 → Game Controller / DebugHost | SSL 追跡情報 `224.5.23.2:11010/UDP`（各経路の出力先はモードによる） | 追跡器と、受信した診断主体を区別。比較は [比較デバッグ設計](tracker-comparison-debug-design.md)。 |
| Game Controller → RefereeDriver | 審判 UDP `224.5.23.1:11003` | 審判 UDP の観測と Game Controller WebSocket API の応答を別に確認。 |
| Crane ↔ CM4 ↔ Simulator | UDP。CM4 の制御入力 `12345`, 設定 `12350`, Simulator 側転送 `12346` | Crane 宛先の決定と再作成後の再適用は[転送設計](aspire-apphost-transport.md)。 |
| Windows ブラウザー → Game Controller / DebugHost | Dashboard の動的 TCP URL。内部 API は Game Controller `8082`、DebugHost `8080` | ホスト側ポートは ループバック に限定し、内部 TCP と区別。 |

全資源の最新登録状態は必ずしも同じ準備状態ではありません。`Starting` 通知、所有確認、サービス診断を読む順序は[診断手順](aspire-apphost-diagnostics.md)、期限・停止・回収条件は[準備確認設計](aspire-apphost-readiness.md)を参照してください。

## 設計記録と受入の範囲

[再編前の設計記録](aspire-simulation-test-environment-history.md)は履歴として保持します。旧 Docker コマンド起動管理とホストネットワークを使った構成は現行経路ではありません。

OS 別の過去の記録は各課題の記録で確認してください: [Linux #55](https://github.com/ibis-ssl/Duck/issues/55)、[Windows #56](https://github.com/ibis-ssl/Duck/issues/56)、[macOS #57](https://github.com/ibis-ssl/Duck/issues/57)。#55 の記録には試合時間上限による `MaximumTimeReached` と `fullMatchPassed=false` が含まれます。#56 は記録された実行のコミット ID が不明、#57 は非対応として扱われています。これらは全要件、現在のPR候補、または全体移行の受入を証明しません。
