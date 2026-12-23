# Duck 開発環境の Windows／Docker UDP 転送設計

Duck #128 のWindows開発環境では、Duck RuntimeHostをWindowsで起動し、Simulator、Game Controller、Crane、CM4 simulatorは既存の固定イメージで動かす。Duckと各製品のプログラムは本番と開発で共通にする。ビジョンとトラッカーのデータ形式は共通とし、Windows 標準試合のビジョンは専用のループバック受信先を使う。開発用の転送機能はAppHostと専用イメージに置く。

![開発環境の Windows と Docker の UDP 転送設計](duck-development-udp.dio.svg)

図の編集元ファイルは[draw.io](duck-development-udp.drawio)です。図は開発用 `base` の UDP 転送と、Windows 標準試合で選ぶビジョンの転送先を示します。適用範囲は[制限事項](#制限事項)を参照してください。 Windows 転送は `WindowsDevelopmentUdpTransfer`、両側の共通転送処理は `UdpTransfer` が担う。図は構成・責務・接続関係を示し、関数単位の処理は後述の詳細図で示す。 公開ポートは `ComposeSimulationStackOwner` が管理し、`ComposeEndpointProjection` が `EndpointAnnotation.AllocatedEndpoint` に反映する。同じ割り当て情報を Windows 転送が送信時に参照する。

## 本番と共通の部分と開発環境の違い

製品プログラムと UDP データ形式は本番と共通です。
開発環境では Windows と Docker の境界を UDP ユニキャストで接続します。
Windows 標準試合では RuntimeHost へのビジョン再送にもユニキャストを使います。
Windows のループバック、WSL 仮想 NIC、Docker の共有ネットワーク名前空間は開発用の配置です。

図のアドレスとポートは開発用`base`の値です。Duckのトラッカーは起動ツールが選ぶ`sim`設定で`11010/UDP`を使います。リポジトリの設定では`default`が`10010/UDP`、`fast`が`10011/UDP`です。本番との適用範囲の違いは[制限事項](#制限事項)を参照してください。[RuntimeHostの設定定義](../Tracker/Tracker.RuntimeHost/appsettings.yaml)。

| 方向 | Docker 外の Windows | Windows と Docker の境界 | Docker 内の Linux |
| --- | --- | --- | --- |
| ビジョン · Linux → Windows | AppHost が `127.0.0.1:39109/UDP` で受信。Windows 標準試合では RuntimeHost の `127.0.0.1:39113/UDP` へユニキャストし、その他の転送ありの構成では `224.5.23.2:10020/UDP` へマルチキャスト | Linux転送 → Windows転送。`host.docker.internal:39109/UDP`へユニキャスト | Simulator → Linux転送、Game Controller、Crane。共有ネットワーク名前空間で`224.5.23.2:10020/UDP`にマルチキャスト |
| トラッカー · Windows → Linux | Duck → Windows転送。WSL仮想NIC上で`224.5.23.2:11010/UDP`にマルチキャスト | Windows転送 → Linux転送。Windowsの`127.0.0.1`に公開された動的UDPポートへユニキャストし、Dockerがコンテナの`39111/UDP`に配送 | Linux転送 → Game Controller、Crane。共有ネットワーク名前空間の`eth0`から`224.5.23.2:11010/UDP`にマルチキャスト |

## 制限事項

### 適用範囲と採用しない経路

- 開発用 `base` 構成のビジョンとトラッカーの通常の転送を対象とする。TIGERs は別設定で扱い、試合の起動・進行・固定入力の準備は転送の契約に含めない。CM4 の応答は既存の共有ネットワーク名前空間内で扱う。
- Windows 標準試合（`--play-match`）で開発用 UDP 転送が有効な場合だけ、
  AppHost から RuntimeHost の `127.0.0.1:39113/UDP` へビジョンをユニキャストする。
  その他の Windows 転送ありの構成では従来のマルチキャストを使う。
  転送なしの構成、Linux 内のビジョン、トラッカー転送、本番は従来の設定を使う。
- この標準試合構成では、Windows 側の `224.5.23.2:10020/UDP` を購読していた外部ツールに AppHost の再送は届かない。
- 境界の転送とインターフェースの割り当ては開発環境固有であり、本番環境の配置や設定に含めない。本番で選ばれている設定や実際のネットワーク配置は本設計の確認範囲外とする。
- Windows と Docker の境界は UDP ユニキャストで接続し、境界を越える直接のマルチキャスト経路は採用しない。これは直接経路が不可能であるとの判断ではない。
- CM4 の共有ネットワーク名前空間は現行の Docker Compose で採用する。採用しなかったのは旧 DCP でこの構成を実現する方式であり、共有名前空間そのものではない。
- 製品側は通常の送受信を使い、旧試作にあった Simulator のポート切替とテスト用ロボットの検出数計測を製品側に含めない。

### 実行環境の制約

開発用の Windows 既定構成には、.NET 10 SDK、Linux コンテナを実行できる Docker Desktop、および Docker Desktop 側で稼働中の WSL 仮想ネットワークアダプターが1つ必要である。初回の復元・イメージ取得にはネットワーク接続が必要となる。準備・起動手順は[開発者の操作](#開発者の操作)を参照する。

Docker Desktopのホストネットワーク機能は、版4.34以降で設定から有効にできます。Linuxコンテナとホスト間の双方向TCP・UDP通信に対応しますが、処理は第4層で行われます。コンテナはホストのネットワークインターフェースを直接使えず、そのIPアドレスで待ち受けることもできません。[Docker公式資料「ホストネットワークドライバー」](https://docs.docker.com/engine/network/drivers/host/)。

### Windows 標準試合の確認範囲

標準の `--play-match` は不足する試合用イメージ参照9件を自動取得して環境を構築する。先行版 `00421d0bf56215a3e604b1a621c0783c7b07143a` のFA780試行では、新規クローンで対象イメージ参照と旧イメージIDがない状態から、手動の取得や設定なしで9件を取得した。取得時には共有されている既存イメージ層の一部を再利用してビルド・起動した。Duckがビジョンを受信して追跡情報を送信し、Craneの受信と試合時計の進行を確認した。環境の成立と試合の完走は別に判定する。

同じ先行版の短縮試行3回のうち、既存イメージを使った2回は完走した。対象イメージを再取得した1回も環境構築・通信・時計進行は成立したが、前半の青の公式配置カウンター12をUDP送信した後、審判は配置待ちのまま5分上限に達して終了値1となった。この配置時の受動座標がなく、配置の適用とその後の球の動きは未確認である。別の完走試行では公式配置の送信記録6件のうち座標を観測した5件で、球は公式目標から0〜2.7cmの範囲にあった。[FA780の試行記録](https://github.com/ibis-ssl/Duck/pull/241#issuecomment-7619183322)。

公開候補 `2de1b5b6fc623aff4e96eeccfecf77bb4caec1ce` は、FA780で既存イメージを使い、Windowsの標準コマンド `--play-match --half-seconds 15` で試行した。前後半は各15秒で、時計が進み、0–0で `POST_GAME` に到達して終了値0となった。同じ版の自動CIでは `test` が成功し、Linux受入2項目はスキップされた。この版での対象イメージ不在からの受入と得点後の再開は未確認である。[検証記録](https://github.com/ibis-ssl/Duck/pull/241#issuecomment-7646269417)、[同じ試行のリプレイ](https://duck-match-replay.ableisle37.chatgpt.site/?run=6ca4501240aa60d7f31cdfacfefcc37853b34499ab2c9e00e075339dc9d50a34)。

AppHostの `WINDOWS_MATCH_OFFICIAL_PLACEMENT_SEND` は公式目標とUDP送信の開始・戻りを記録するが、Simulatorへの適用、Game Controllerの配置成功、その後の審判再開を証明しない。これらは同じ実行の受動記録で個別に確認する。手動配置後に試合が進んでも、自動配置成功の証拠とはしない。

`--play-match` の前後半は各1〜300秒（既定45秒）で、休憩は0〜60秒（既定2秒）。`RUNNING` 照合から `POST_GAME` までの実時間上限は、各半148秒以下かつ休憩込みで300秒以下なら5分、それ以外は30分とする。停止中も時間が経過するため、上限内の完走は保証しない。前後半各5分の通常尺は未確認（[#206](https://github.com/ibis-ssl/Duck/issues/206)）。`PK`戦および停止・続行の切替は今回の対象外。`[#234](https://github.com/ibis-ssl/Duck/issues/234)`は通常試合中の`PK`用ボール配置のみを追跡する。

### 転送と復旧で保証しないこと

- UDP データの分割・結合・復号・再送保証は行わない。送信成功は相手の受信成功を意味せず、送信元アドレスや送信元ポートの維持は契約に含めない。
- Windows のトラッカー送信先は動的な公開ポートであり、固定値としない。送信先の割り当てがない場合は失敗とするが、古い割り当てが残っている場合や UDP が途中で失われた場合の検出は保証しない。
- CM4 の再作成中の到達や欠落のない通信は保証しない。復帰待ちの既定2分は、反復開始時の期限判定に用い、開始した ID 取得操作に対する厳密な打ち切りではない。監視の既定値と復旧処理は[公開ポートの取得と更新](#公開ポートの取得と更新)を参照する。

## Windows と Docker Desktop の通信記録と未確認事項

### 実機の通信記録

転送を使わなかった試験では、同じLinuxネットワーク名前空間のGame ControllerがSimulatorからビジョンを受信しました。Windows上のRuntimeHostはビジョン用ポートで待ち受け、224.5.23.2を受信先として登録しましたが、受信は0件でした。[直接経路の試験記録](../reports/issue128-relay-free-direct-path-20261118.md)。

Docker Desktop のホストネットワーク機能を有効にした Windows 実機（Docker Engine 29.9.1）では、`--network host` を指定した UDP ユニキャスト試験で、受信側の起動を確認してから計測しました。Windows → Docker の `127.0.0.1:49280` と Docker → Windows の `127.0.0.1:49281` ではそれぞれ1件を受信しました。同じ端末のマルチキャスト試験では両方向とも受信0件でした。ただし、送信時に受信側が起動していたことは時刻付きで確認できていません。

2026-11-18の先行版を使った実機試験では、Windows側でビジョンデータを復号し、Docker内でGame ControllerとCraneがトラッカーデータを受信しました。CM4を再作成して公開ポートが変わった後も、両データの受信が復旧しました。[課題 #128 の先行版記録](https://github.com/ibis-ssl/Duck/issues/128)。11月19日の候補ではCM4再作成前に確認を中断したため、製品側の受信と再作成後の復旧は未確認です（[課題 #136 の中断記録](https://github.com/ibis-ssl/Duck/issues/136)）。

### 未確認のこと

公式資料は、マルチキャスト宛てUDPがWindowsとDockerの境界を越えて届くかを明記していません。

マルチキャストの直接試験でパケットがどこで欠落したかは特定できていません。別のDocker Desktopの版、ネットワークやインターフェースの設定で届くかも未確認です。上記の受信0件は試験条件下の観測であり、境界を越えるマルチキャストが不可能だとする根拠にはなりません。

### ユニキャストを使う理由

Windows 実機で受信を確認したユニキャストを境界で使う。
Windows 標準試合では、ビジョン再送時の送信エラー 10051 を回避するため、
RuntimeHost の専用ループバックへ転送する。
OS 側の発生原因と試合完走はこの転送確認の範囲外とする。

### Windows の UDP 送信失敗を調べる

AppHost の重大ログで、どちらの送信に失敗したかを確認する。

| ログの方向 | 実際の送信先 |
| --- | --- |
| Vision (Linux to Windows host) | 標準試合は `127.0.0.1:39113`、通常の開発構成は `224.5.23.2:10020` |
| Tracker (Windows host to Docker Linux) | `127.0.0.1` と、その送信時に Docker が公開していたポート |

送信で `SocketException` が発生すると、方向・宛先・ソケットエラー名・OS のエラー番号・元の例外が同じログに残る。
受信失敗やポート未割り当ては送信失敗と区別する。Linux 側の中継は元の例外をそのまま返す。
このログは送信後のパケット消失や、宛先での受信成否までは示さない。

## 開発者の操作

| 場面 | 操作 |
| --- | --- |
| 初回 | .NET 10 SDK と Linux コンテナを実行できる Docker Desktop を準備し、取得したリポジトリで  [Windows の前提条件](README.md#準備) に従う。初回の復元・イメージ取得にはネットワーク接続が必要。 |
| 起動 | Docker Desktopを起動後、リポジトリの最上位ディレクトリで `dotnet run --file scripts/start-duck-simulation.cs` を実行する。起動ツールが発行とビルドを行う。試合設定が必要な場合は管理画面からGame Controllerを開く。 |
| 終了 | 起動に使った端末で `Ctrl+C` を押す。AppHostがWindows上のプロセスと対象のDocker Composeプロジェクトを停止する。 |

引数なしで起動ツールを実行すると、Windows 上の RuntimeHost と開発用 UDP 転送が起動する。`--host-runtime` も同じ構成を選ぶ。開発者がポート番号を入力したり、別端末で転送プログラムを起動したりする必要はない。Windows の既定構成に必要な環境は[実行環境の制約](#実行環境の制約)を参照する。

起動ツールで起動すると、初回のDocker Compose実行時に、手元にない固定イメージだけを取得し、準備済みのイメージは再利用する。AppHostを直接起動する従来手順と稼働中コンテナの再作成には、従来のイメージ取得方針を適用する。

```powershell
dotnet run --file scripts/start-duck-simulation.cs
```

Linux 内で受信を確認済みの構成は `--helper-free-compose` で選ぶ。`--persistent` も既存の Linux 内構成を選び、同じ構成 ID で再起動と停止を管理する。AppHost を直接起動する場合の構成選択は従来どおりとする。

### Windows 標準試合で機体フィードバックを選ぶ

`--play-match` の既定は `legacy` です。`--feedback-profile legacy` と明記しても同じ構成です。128 バイトの共通形式を試すときだけ、リポジトリの最上位で次を実行します。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-match --feedback-profile common128
```

起動ツールと AppHost は、Simulator、CM4、Crane の対応イメージを一組で選びます。対応する版は [起動ツール](../scripts/start-duck-simulation.cs) の `ResolveWindowsMatchImages` を参照してください。表の通信は Docker 内で完結します。Windows とのビジョン・トラッカー転送の設定は変えません。

| 経路 | `legacy`（既定） | `common128`（明示） |
| --- | --- | --- |
| Crane の指令を CM4 が受信 | `12345/UDP` | `12400 + 機体 ID` の UDP ポート |
| Simulator から CM4 への応答 | `50100 + 機体 ID` | 128 バイトの共通形式を `50100 + 機体 ID` で受信 |
| Crane から CM4 への購読 | なし | Crane の受信ソケットから `127.0.0.1:(12360 + 機体 ID)` に送信 |
| CM4 から Crane への帰還 | `50800 + 機体 ID` へ再配信 | 購読元のソケット（`50900 + 機体 ID`）へ 128 バイトをユニキャスト |

どちらの形式でも Crane は `CRANE_TRACKER_SOURCE=port` を使います。標準試合では `11010` に Duck だけが送り、TIGERs の追跡結果は別ポートです。購読には既存の共有ネットワーク名前空間を使い、Windows 側のポート追加は不要です。

`--feedback-profile` は Windows 標準試合専用です。Docker 内の試合や Windows 診断との併用、値の不足や誤記、重複指定を拒否します。

`common128` は、次の AppHost 設定のいずれかが `true` の場合に起動を拒否します。

| 設定名 | 有効にする処理 |
| --- | --- |
| `Testing:NamespaceProbe:GenerateModel` | ネットワーク名前空間の検査モデル生成 |
| `Testing:RuntimeHostOnly` | RuntimeHost 単体 |
| `Testing:VisionSimulationOnly` | ビジョン専用 |
| `Testing:GameControllerVisionOnly` | Game Controller 付きのビジョン専用 |
| `Testing:OwnedReconfiguration:Enabled` | 所有資源の再構成 |
| `Testing:DebugHost:ReplayOnly` | DebugHost の再生専用 |

環境変数では設定名の `:` を `__` に置き換えます。例えば `Testing__VisionSimulationOnly=true` が残っていると、AppHost は競合した設定名を表示し、資源を登録する前に停止します。別の構成に切り替えて続行しません。

旧形式の強制指定、対応外のイメージも拒否します。

**Simulator 指令入力のポート**（`Testing:Simulator:IbisPort`、既定 `12346`）は、`common128` の共有ネットワークで次の固定 UDP と重複すると Docker の起動前に拒否します。

| 用途 | 予約ポート |
| --- | --- |
| Vision、審判、追跡、録画、Linux 側の転送 | `10010`、`10011`、`10020`、`11003`、`11010–11012`、`11033`、`39111` |
| Simulator 制御、CM4 指令・設定・購読 | `10300–10302`、`12350`、`12360–12371`、`12400–12410` |
| Simulator の帰還、Crane の機体状態・診断・駆動状態・購読返信 | `50100–50110`、`50200–50211`、`50300–50311`、`50400–50411`、`50900–50911` |

範囲の末尾は、[CM4 の担当 ID（0～10）](https://github.com/ibis-ssl/crane/blob/20ea45aa/docker/scenario/docker-compose.yaml#L46-L53) と [Crane の受信 ID（11 を含む）](https://github.com/ibis-ssl/crane/blob/20ea45aa/crane_robot_receiver/src/robot_receiver_node.cpp#L443-L477) に合わせています。共通形式の CM4 指令は `12400 + ID` なので、従来の指令ポート `12345` は Simulator 入力に指定できます。Windows 側だけの `39109` や `39113`、TCP 専用ポートはこの UDP 検査の対象外です。`legacy` の起動条件は変えません。外部プロセスによる占有や OS が動的に選ぶポートの空きは保証しません。

共通形式を選んだ実行の `startup-mode-*.txt` には `windows_match_feedback_profile=common128` が残ります。この記録は、実通信の成功を示しません。

クラウドではイメージの選択、資源の登録、競合時の停止を確認しました。**未検証**なのは Windows Docker Desktop の標準試合です。対応する 3 イメージを同時に起動し、同じ機体 ID の Crane 指令、CM4 の受理、Crane の応答受信、生ビジョンで観測する機体の動きを、一つの試合で照合します。上の [Windows 標準試合の確認記録](#windows-標準試合の確認範囲) は、共通形式の検証結果ではありません。

## 転送の契約

### 目的と責務

UDP データの内容を保ち、Windows と Docker の境界および Windows 標準試合の RuntimeHost へのビジョン再送をユニキャストで接続する。転送の対象と対象外の処理は[適用範囲と採用しない経路](#適用範囲と採用しない経路)を参照する。

| 配置 | 担当する処理 | 担当しない処理 |
| --- | --- | --- |
| Windows の AppHost | WSL 仮想ネットワークアダプターの選択、公開ポートの取得と更新 | 製品データの復号 |
| Windows の転送 | ビジョンをループバックへ再送、トラッカーを動的公開ポートへ送信 | Linux 内の製品受信の判定 |
| Docker の Linux 転送 | ビジョンを Windows へ送信、トラッカーを共有ネットワーク名前空間へ再送 | CM4 の応答の転送 |
| 製品 | 構成で指定された宛先での送受信 | 開発用の境界ポートの管理 |

### 実装詳細

冒頭の全体図は役割の色と実行場所の枠を区別して示す。Docker 内にも外部製品と開発用転送の両方が配置される（[製品のコンテナ登録](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L84-L99)、[共有名前空間の設定](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L347-L349)）。詳細図はビジョンとトラッカーの送受信の順序図、および公開ポートの監視・更新を示す処理図に分ける。

起動時に AppHost は開発用 Linux 転送とその公開先を登録する。Windows 転送にはトラッカーの公開先を渡し、ビジョンの再送先を RuntimeHost の待受と対で設定する。[AppHost の登録](Duck.Testing.AppHost/Program.cs)、[Windows のビジョン設定](Duck.Testing.AppHost/WindowsDevelopmentVisionRegistration.cs)。 配置の管理を担う `ComposeSimulationStackOwner` も [AppHost のサービスとして登録](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L445-L451) される。各経路が動き始める条件は次のとおり。

| 発動する条件 | 処理を担う型・起動箇所 | 後続の詳細 |
| --- | --- | --- |
| Windows 転送サービスの起動、Linux 転送コンテナの起動 | `WindowsDevelopmentUdpTransfer` と Linux の `Program.cs` が受信・送信用ソケットを準備し、`UdpTransfer` の並行転送を開始する | 下記2つの転送図の起動前提 |
| Simulator のビジョンデータ到着 | Linux 転送と Windows 転送が、受信したデータを順に転送する | [ビジョンの転送](#ビジョンの転送) |
| Duck のトラッカーデータ到着 | Windows 転送が公開ポートの割り当てを参照して送り、Linux 転送が受信したデータを再送する | [トラッカーの転送](#トラッカーの転送) |
| AppHost の起動と、その後の監視反復 | `ComposeSimulationStackOwner` が初回の公開先取得と起動時の準備確認後に監視を開始し、所有 ID の変更時に従属サービスの再作成・公開先更新を行う | [公開ポートの更新](#公開ポートの更新) |

根拠: [Windows 転送の起動](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs#L51-L73)、[Linux 転送の起動](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/Program.cs#L22-L31)、[AppHost の起動と監視開始](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L694-L716)、[監視中の更新](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L912-L960)。

受信による転送と公開ポートの監視は別の処理であり、データの受信ごとに公開ポートを再割り当てする構成ではない。転送図のソケット準備は起動時に行う。転送図の上部にある参加者の色は役割、枠は実行場所、横長の帯は矢印に対応する処理の説明を示す。図中の受信・送信は転送の処理であり、製品側の受信成功を表すものではない。型名と関数名を別行にした箇所も、表では一つの名前で示す。

#### ビジョンの転送

![ビジョンの転送の処理](duck-development-udp-flow.dio.svg)

[ビジョン転送図を原寸で開く](duck-development-udp-flow.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| Simulator からの入力（外部） | —（外部） | 製品側からのマルチキャスト入力。製品内部の関数は対象外。 |
| Linux のビジョン転送 | [`UdpTransfer.ListenMulticast`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L23-L38)、[`UdpTransfer.ForwardAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97-L115) | eth0 で受けるソケットを準備し、Windows へ送信する。 |
| Windows のビジョン転送 | [`WindowsDevelopmentUdpTransfer.ExecuteTransferAsync`](Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs) | `127.0.0.1:39109/UDP` で受信し、標準試合では専用のループバック宛先へ、それ以外の転送ありの構成ではマルチキャスト宛先へ再送する。 |
| Duck のビジョン受信 | [`RuntimeVisionReceiverService.RunAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.RuntimeHost/RuntimeVisionReceiverService.cs#L55-L112) | 製品側の UDP 受信処理。 |
| 並行転送の停止 | [`UdpTransfer.RunAsync`](Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs) | 双方の転送を並行実行し、一方が終了すると他方を取り消して両方の完了を待つ。 |
| 終了理由（条件） | —（条件） | 正常完了・停止要求に伴う取り消し例外と、それ以外の受信・送信等の例外を区別する。 |
| 通常終了・通常取消 | [`UdpTransfer.RunAsync`](Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs)、[`WindowsDevelopmentUdpTransfer.ExecuteTransferAsync`](Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs) | 停止要求がある場合の取り消し例外は処理し、異常終了値や重大ログを設定しない。正常完了も失敗としない。 |
| Windows の転送例外 | [`WindowsDevelopmentUdpTransfer.ExecuteTransferAsync`](Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs)、[`AppHostTerminationState.MarkFailed`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/AppHostTerminationState.cs#L15) | 例外を受けて終了値 1 を記録し、重大ログを出力して再送出する。 |
| Linux の転送例外 | [`UdpTransfer.RunAsync`](Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs) | 例外は [`Program.cs` の起動処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/Program.cs#L16-L31) に伝達される。Windows の終了値は設定しない。 |

図の編集元は [draw.io](duck-development-udp-flow.drawio)。Linux 側のソケット準備と転送開始は [`Program.cs` の型や関数に属さない処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/Program.cs#L22-L31) にある。

#### トラッカーの転送

![トラッカーの転送の処理](duck-development-udp-tracker-flow.dio.svg)

[トラッカー転送図を原寸で開く](duck-development-udp-tracker-flow.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| Duck のトラッカー送信 | [`UdpTrackerPacketPublisher.Publish`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Core/Runtime/UdpTrackerPacketPublisher.cs#L70-L82) | 製品側のトラッカーデータを送信する。 |
| Windows の受信・公開先参照 | [`WindowsDevelopmentUdpTransfer.ExecuteTransferAsync`](Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs)、[`UdpTransfer.ListenMulticast`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L23-L38)、[`UdpTransfer.ForwardAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97-L115) | 受信口を準備し、受信ごとに割り当てを参照する。送信先取得はラムダ式である。 |
| 公開ポートの割り当て（条件） | —（条件） | 割り当て情報の有無で分岐する。独立した関数ではない。 |
| 割り当てあり：送信 | [`UdpTransfer.ForwardAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97-L115) | 取得した公開ポートへデータを送信する。 |
| Linux のトラッカー再送 | [`UdpTransfer.SendMulticast`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L45-L60)、[`UdpTransfer.ForwardAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97-L115) | eth0 のマルチキャスト送信口を準備し、受信口 39111 のデータを再送する。 |
| 製品の受信経路（外部） | —（外部） | Linux 内の製品への受信経路。製品自身の受信成功を意味しない。 |
| 割り当てなし：送信せず失敗 | [`UdpTransfer.RunAsync`](Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs)、[`AppHostTerminationState.MarkFailed`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/AppHostTerminationState.cs#L15) | 送信先取得の例外で並行転送を停止し、異常終了値を記録する。 |
| 並行転送の停止 | [`UdpTransfer.RunAsync`](Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs) | 双方の転送を並行実行し、一方が終了すると他方を取り消して両方の完了を待つ。 |
| 終了理由（条件） | —（条件） | 正常完了・停止要求に伴う取り消し例外と、それ以外の受信・送信等の例外を区別する。 |
| 通常終了・通常取消 | [`UdpTransfer.RunAsync`](Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs)、[`WindowsDevelopmentUdpTransfer.ExecuteTransferAsync`](Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs) | 停止要求がある場合の取り消し例外は処理し、異常終了値や重大ログを設定しない。正常完了も失敗としない。 |
| Windows の転送例外 | [`WindowsDevelopmentUdpTransfer.ExecuteTransferAsync`](Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs)、[`AppHostTerminationState.MarkFailed`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/AppHostTerminationState.cs#L15) | 例外を受けて終了値 1 を記録し、重大ログを出力して再送出する。 |
| Linux の転送例外 | [`UdpTransfer.RunAsync`](Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs) | 例外は [`Program.cs` の起動処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/Program.cs#L16-L31) に伝達される。Windows の終了値は設定しない。 |

図の編集元は [draw.io](duck-development-udp-tracker-flow.drawio)。

#### 公開ポートの更新

![公開ポートの更新の処理](duck-development-udp-port-flow.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 起動時の公開ポート取得 | [`ComposeSimulationStackOwner.ProjectPublishedPortsAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L810-L834) | Docker Compose の公開ポートを取得し、起動時の割り当てを設定する。 |
| 所有IDの監視 | [`ComposeSimulationStackOwner.MonitorAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L912-L960)、[`ComposeSimulationStackOwner.ReadOwnerContainerIdAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L962-L974) | 既定では各監視反復の先頭で2秒待機して CM4 の実行中コンテナ ID を取得する。取得処理の例外は監視失敗となる。 |
| 所有IDの取得（条件） | —（条件） | 実行中の ID が1件なら比較へ進み、0件なら復帰を待つ。複数件や取得処理の例外は監視失敗となる。 |
| 所有コンテナの復帰待ち | [`ComposeSimulationStackOwner.WaitForOwnerContainerAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L976-L992)、[`ComposeSimulationStackOwner.ReadOwnerContainerIdAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L962-L974) | 開始時に既定2分の期限を定める。各反復の先頭で期限を確認し、取り消し確認後に ID を取得する。ID がなければ250ms待機し再確認する。ID が得られれば返し、期限到達で未取得なら `null` を返し、呼出元の監視側が期限切れ例外にする。ID 取得例外はそのまま監視へ伝える。 |
| 復帰IDの取得（条件） | —（条件） | 復帰待ちが ID を返せば比較へ進む。期限切れで `null` が返れば監視側が失敗とする。 |
| 所有IDの比較（条件） | —（条件） | 以前の ID と不変なら再作成・公開ポート取得をせず稼働確認へ、変更時だけ再作成へ進む。 |
| 従属サービスの再作成 | [`ComposeSimulationStackOwner.RecreateOwnerNamespaceFollowersAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L1009-L1057) | 名前空間を共有する従属サービスを再作成する。失敗は監視処理へ例外を伝える。 |
| 公開ポートの再取得・反映 | [`ComposeSimulationStackOwner.ProjectPublishedPortsAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L810-L834)、[`ComposeEndpointProjection.SetAllocatedPort`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeEndpointProjection.cs#L18-L34) | 再取得し割り当て情報へ反映する。取得・反映の失敗は監視処理へ例外を伝える。 |
| 復旧状態の確認 | [`ComposeSimulationStackOwner.RecreateOwnerNamespaceFollowersAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L1009-L1057)、[`ComposeSimulationStackOwner.WaitForPublishedHttpEndpointsAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L836-L880)、[`ComposeSimulationStackOwner.WaitForCraneReadinessAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L882-L910)、[`ComposeSimulationStackOwner.ReadOwnerContainerIdAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L962-L974)、[`ComposeSimulationStackOwner.ReadRunningServicesAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L994-L1007) | 準備確認対象の HTTP または制御接続と Crane の準備完了を待ち、置き換え後の ID と各サービスの稼働を確認する。失敗は監視処理へ例外を伝える。 |
| 所有IDの更新 | [`ComposeSimulationStackOwner.MonitorAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L912-L960) | 従属サービスの再作成と復旧確認が成功して戻った後、新しい ID を所有 ID として記録する。 |
| 稼働サービスの確認 | [`ComposeSimulationStackOwner.ReadRunningServicesAsync`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L994-L1007) | 実行中のサービス名一覧を取得し、監視処理が必要な全サービスと照合する。全件稼働なら次の監視へ戻り、不足または取得失敗は例外とする。 |
| 稼働状態の判定（条件） | —（条件） | 必要な全サービスが稼働していれば次の監視へ進み、不足していれば例外とする。 |
| 監視失敗：異常終了 | [`AppHostTerminationState.MarkFailed`](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/AppHostTerminationState.cs#L15) | 復帰待ちの期限切れによる `null` を監視側が期限切れ例外にする。例外時は終了値 1 を記録し、各サービスを異常状態として AppHost の停止を要求する。通常停止の取り消しは異常終了にしない。 |
| 更新後の割り当て（説明例） | —（説明例） | 更新された割り当ては次のトラッカー送信で参照される。固定値ではない。 |

図の編集元は [draw.io](duck-development-udp-port-flow.drawio)。監視は初回の公開ポート取得などの起動処理が成功した後に開始する。初回取得失敗は[起動失敗の処理](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L694-L744)であり、図中の監視失敗とは区別する。

**ビジョン（Linux → Windows）:** Simulator が Linux 内の `224.5.23.2:10020/UDP` に送信する。Game Controller と Crane は同じ名前空間で直接受信する経路を持つ。Linux 転送は `eth0` で受信し、起動時に IPv4 を解決した `host.docker.internal:39109/UDP` に送る。Windows 転送は `127.0.0.1:39109/UDP` で待ち受ける。Windows 標準試合では RuntimeHost が `127.0.0.1:39113/UDP` で待ち受け、AppHost はその宛先へユニキャストする。それ以外の Windows 転送ありの構成では、従来どおりループバック上の `224.5.23.2:10020/UDP` に再送し、RuntimeHost は `VisionReceiver:InterfaceAddress` で参加インターフェースを指定する。

**トラッカー（Windows → Linux）:** Duck は `Tracker:Profiles:sim:Publish:InterfaceName` で指定された WSL 仮想ネットワークアダプターから `224.5.23.2:11010/UDP` に送信する。Windows 転送は同じアダプターで受信し、送信ごとに公開ポートを参照して `127.0.0.1` へ送る。公開先は CM4 の共有ネットワーク名前空間の `39111/UDP` であり、Linux 転送は全 IPv4 アドレスで待ち受け、`eth0` から `224.5.23.2:11010/UDP` に再送する。

双方とも、受信と送信が成功する経路では UDP データの内容・長さを変更せず、受信一回につき一回送信する。保証範囲は[転送と復旧で保証しないこと](#転送と復旧で保証しないこと)を参照する。

Windows と Linux のどちらでも、ビジョンまたはトラッカーの受信・送信（送信先取得を含む）で例外が発生すると、その転送と並行するもう一方も取り消し、両方の完了を待つ。停止要求に伴う取り消し例外は通常終了として扱う。それ以外の例外は Windows では終了値 1 の記録と重大ログの出力後に再送出し、Linux では呼出元の起動処理へ伝達する。通常の停止要求とそれ以外の例外を混同しない。

根拠: [Linux の受信・送信設定](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/Program.cs#L10-L31)、[Windows の受信・送信処理](Duck.Testing.AppHost/WindowsDevelopmentUdpTransfer.cs)、[RuntimeHost の待受設定](Duck.Testing.AppHost/WindowsDevelopmentVisionRegistration.cs)、[UDP データ単位の送信](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.DevelopmentUdpTransfer/UdpTransfer.cs#L97-L115)。

### 公開ポートの取得と更新

AppHost は Linux 転送の `tracker-transport` を登録し、同じ割り当て情報を Windows 転送へ渡す。起動時には Docker Compose の公開ポートを取得する。CM4 の実行中のコンテナを監視する。既定は各反復の前に2秒待機する。ID が不変なら従属サービスを再作成せず、公開ポートを取得し直さない。停止などで ID が得られなければ、復帰待ち開始時から既定2分の期限を設ける。反復の先頭で期限を確認してから ID を取得し、未取得なら250ms待機する。開始した ID 取得操作に対する厳密な2分の打ち切りではなく、取得結果があればその ID を返す。期限到達で未取得の場合は `null` を返し、監視側が期限切れ例外とする。ID の取得処理の例外はそのまま監視側へ伝える。復帰後を含め ID が変わった場合だけ、名前空間を共有する従属サービスを再作成して公開ポートを取得し直す。再作成と復旧確認が成功した後は所有 ID を更新する。復帰待ちの期限切れ、再作成や公開ポートの取得・反映の失敗、各サービスの稼働確認の失敗は監視処理の異常終了となり、終了値 1 を記録して AppHost の停止を要求する。変更後の割り当てを参照するのは次の UDP データの送信時であり、Windows 転送を再作成する必要はない。再作成中の保証範囲は[転送と復旧で保証しないこと](#転送と復旧で保証しないこと)を参照する。

根拠: [監視・復帰待ちの既定値](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L593-L594)、[復帰待ち](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L976-L992)、[転送の登録](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/Program.cs#L1031-L1040)、[公開ポートの取得](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L810-L834)、[CM4 の監視](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L912-L960)、[従属サービスの再作成](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L1009-L1057)。

次は後掲の11月18日の先行版記録にある公開ポート値を借りた説明例であり、固定設定でも現行候補の受け入れ結果でもない。各行の入力を一つの UDP データとする。例えば説明用の 3 バイト `01 02 03` を入力すると、転送先があり Linux の受信口まで到達する場合は両転送とも同じ 3 バイトを一回ずつ送る（製品が復号できるデータの例ではない）。

| 事象 | Windows のトラッカー入力 | 送信ごとに参照する公開先 | Linux の受信口 | Linux のトラッカー出力 |
| --- | --- | --- | --- | --- |
| 更新前 | `224.5.23.2:11010` | `127.0.0.1:64076` | `39111/UDP` | `224.5.23.2:11010` |
| 更新後 | 同じ | `127.0.0.1:60463` | 同じ | 同じ |
| 割り当てなし | 同じ | なし（送信しない） | 到達しない | 再送なし |

### 想定事象と受け入れ条件

| 事象 ID | 条件 | 期待結果 |
| --- | --- | --- |
| S-01 | ビジョンまたはトラッカーを受信し送信先が確定して送信が成功 | AC-01: 内容と長さを維持して該当方向のみに送信する |
| S-02 | CM4 の置き換え後、公開ポートが更新される | AC-02: 復旧確認後に所有 ID を更新し、次のトラッカー送信で新しい割り当てを使う |
| S-03 | トラッカー受信後、送信先取得時に割り当てがない | AC-03: 送信先取得で例外を発生させ、この UDP データを送信しない。同じ Windows サービスの並行するビジョン転送も停止し、AppHost の異常終了を記録する（終了値 1）とともに重大ログを出力し例外を再送出する |
| S-04 | WSL 仮想ネットワークアダプターを一意に選べない、または必要な受信ポートを確保できない | AC-04: 理由を示して起動または転送を失敗とする |
| S-05 | CM4 の ID が不変で全サービスが稼働 | AC-05: 従属サービスの再作成と公開ポートの再取得をせず、各反復の先頭で既定2秒待機する監視を継続する |
| S-06 | CM4 の ID が未取得で、期限前に開始した確認から ID が得られる | AC-06: 反復先頭で期限を確認し、未取得なら250ms待機。取得後の ID を比較し、不変なら AC-05、変更なら AC-02 の経路を選ぶ |
| S-07 | 復帰待ちの反復先頭で既定2分の期限に達し、それまで ID が未取得 | AC-07: 復帰待ちが `null` を返し、監視側が期限切れ例外として終了値 1 を記録して AppHost を停止する |
| S-08 | ID 変更後の従属サービス再作成、公開ポートの取得・反映、復旧確認のいずれかが失敗 | AC-08: AC-07 と同じ異常終了とし、復旧成功として扱わない |
| S-09 | 所有 ID または稼働サービスの取得失敗、もしくは必要サービス不足 | AC-09: AC-07 と同じ異常終了とする |
| S-10 | Windows のビジョンまたはトラッカーの受信・送信で通常取消以外の例外 | AC-10: 並行する他方の転送も取り消し、両方の完了を待つ。終了値 1 と重大ログを記録して例外を再送出する |
| S-11 | Linux のビジョンまたはトラッカーの受信・送信で通常取消以外の例外 | AC-11: 並行する他方の転送も取り消し、両方の完了を待って起動処理へ例外を伝達する |
| S-12 | 停止要求による通常の取り消し、または双方の正常完了 | AC-12: 両転送が停止し、停止要求に伴う取り消し例外は異常終了値や重大ログを記録しない。その他の例外とは区別する |

S-03 は割り当てなしの場合の契約である。古い割り当てや通信欠落の扱いは[転送と復旧で保証しないこと](#転送と復旧で保証しないこと)を参照する。

### テスト内容

| テスト ID | 対応 | 方法と期待結果 |
| --- | --- | --- |
| T-01 | AC-01 | 各方向で長さ・内容の異なる UDP を送り、受信側で一件ずつ内容を照合する計画。送信ログと Duck・Game Controller・Crane 自身の受信を別々に確認する |
| T-02 | AC-02 | [既存の公開ポート試験](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/ComposeSimulationStackTests.cs#L15-L54) と [既存の再作成試験](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/ComposeSimulationStackTests.cs#L228-L278) を参照する。後者は Game Controller の TCP 割り当てを模擬する試験であり、トラッカーの UDP 復旧や Crane の受信試験ではない。復旧確認後の所有 ID 更新、トラッカーの更新前後の送信先参照と到達確認は別の試験計画とする |
| T-03 | AC-03 | トラッカー受信後の送信先取得時に割り当てをなくす計画。当該 UDP データの無送信、同じ Windows サービスで並行するビジョン転送の停止、終了値 1 の記録の3条件を確認し、重大ログと例外の再送出も確認する |
| T-04 | AC-04 | [既存のポート確保失敗試験](https://github.com/ibis-ssl/Duck/blob/6cfdd691dd2cd3bbd0a042caf4da173e473313a0/Tracker/Tracker.Tests/ComposeSimulationStackTests.cs#L362-L380) は終了値 1 を期待する。アダプター選択失敗は別の試験計画とする |
| T-05 | AC-05 | 同じ ID と全サービス稼働を複数回返す模擬試験を計画。各反復で既定2秒待機後の監視継続と再作成・公開ポート再取得なしを確認する |
| T-06 | AC-06 | ID 未取得から復帰する模擬試験を計画。既定2分の期限を反復先頭で確認し、未取得時の250ms待機、ID が返された後の比較、不変時と変更時の経路、復旧確認成功後の所有 ID 更新を確認する。期限前に開始した取得中に期限を越えて ID が返る場合も採用することを確認する |
| T-07 | AC-07 | ID が復帰待ち期限まで取得できない模擬試験を計画。反復先頭の期限到達で新しい取得を行わず `null` を返すこと、監視側が例外化し終了値 1 と AppHost の停止要求を記録することを確認する |
| T-08 | AC-08 | 再作成、公開ポート取得・反映、復旧確認の各処理で個別に失敗する模擬試験を計画。終了値 1 と AppHost の停止要求を確認する |
| T-09 | AC-09 | 通常監視時と復帰待ち中の所有 ID の取得例外（複数 ID や取得処理の失敗）、稼働サービス取得の失敗、必要サービス不足を個別に模擬する計画。終了値 1 と AppHost の停止要求を確認する |
| T-10 | AC-10 | Windows の両方向について受信失敗と送信失敗を個別に模擬する計画。他方の停止、両方の完了、終了値 1、重大ログ、例外の再送出を確認する |
| T-11 | AC-11 | Linux の両方向について受信失敗と送信失敗を個別に模擬する計画。他方の停止、両方の完了、起動処理への例外伝達を確認する |
| T-12 | AC-12 | Windows と Linux のそれぞれで、停止要求に伴う取り消し例外で転送が終了する場合と、両転送ループが取り消しを検知して例外なく正常完了する場合を個別に模擬する計画。双方で両転送が停止・完了し、異常終了値の設定、重大ログの出力、呼出元への例外伝達がいずれもないことを確認する |

## 実装範囲と受け入れ条件

製品側は通常の受信・送信を使い、Simulatorは既定のマルチキャスト先へ送信する。旧試作との違いは[適用範囲と採用しない経路](#適用範囲と採用しない経路)を参照する。

開発用の配置先にUDP転送プログラムと`Dockerfile`を置く。WindowsではAppHost内のサービスが、LinuxではDocker Compose内の専用コンテナが同じ転送処理を担う。現行 Docker Compose は CM4 を共有ネットワーク名前空間の起点として採用済みで、Simulator、Game Controller、Crane がその名前空間を共有する。採用しない方式は[適用範囲と採用しない経路](#適用範囲と採用しない経路)を参照する。起動ツールはWindows用の成果物を発行し、Docker Composeはその成果物から転送イメージを作成する。AppHostは公開されたLinux側UDPポートをWindows側の転送先に設定する。Linux転送コンテナは共有ネットワーク名前空間の従属側として再作成され、変更後の公開ポートはAppHostに反映される。

## 実機記録と受入状況
Windows と Docker Desktop の固定構成では、先行版の標準起動で視覚データの復号、追跡結果の転送、Crane の受信を確認した。直接 AppHost の対戦モードでは統合版 `05baca7075f0115a2d126f75414e4efa46a9f4ed` が試合を完走し、録画の位置変化検査にも合格した。これは標準起動の完走や最終版の CI 合格を示すものではない。現行版での CM4 再生成後の宛先更新と、青機体の動きが AI の指令によるものかは未確認である。

### Windows 標準起動での試合確認

`--play-match` は Windows の一時実行を使う。起動時に Git コミットと実行 ID を記録し、不足する固定 `Proto` と９件のイメージ参照を取得する。内訳は９サービスで共有する８件のイメージ参照と、転送イメージの構築に使う .NET 基底イメージ１件。青 TIGERs と TIGERs の `Tracker` が同じイメージを使う。発行済みの転送用 `Dockerfile` は取得に使った固定 `digest` を含む手順全体と照合する。`Compose` のサービス起動、転送イメージの構築には取得と同じ `linux/amd64` を指定する。

Windows 標準試合は実行ごとの GC 初期状態で青の自陣を +X、黄の自陣を −X に設定する。攻撃先は青が −X 側、黄が +X 側になる。標準のキックオフ準備では球だけを配置する。後半は GC がキックオフ担当を切り替え、自陣の割当は別操作で変更しない限り維持する。

通常公式配置のDocker所有照合は、試合起動時に実行する。起動時に検証したDocker Desktopの固定接続先と転送コンテナの完全IDを、その試合の送信に使う。送信前の指令選別・審判と`Game Controller`の再照合は維持し、Dockerの追加照会は行わない。送信失敗時だけ同じ接続先・完全IDへ最大2秒の読み取り診断を行い、接続先やIDの取り直し、再送はしない。イメージの再ビルドだけで送信前の再確認は増やさない。転送コンテナが置換された場合も新IDへ追従せず、元の送信結果を保持する。送信完了は球の到達・維持や`Game Controller`の配置成功認定を意味しない。

一つの場外判定で、青から黄へ配置担当が変わる場合を例にします。青への配置指令のあと、Game Controller が青の `PLACEMENT_FAILED` を記録し、同じ位置を黄に指示したときだけ、Duck は黄の指令に対して1回送信します。最初の青指令を観測していない場合は送信しません。

配置担当と、直接フリーキックで再開するチームは別です。Div A の場外では両方が交代します。ダブルタッチで場外の履歴がない場合は配置担当だけが交代し、再開するチームは元のままです。

送信直前に、審判 UDP と Game Controller API で担当・目標位置・再開先を照合します。場外判定、審判の送信元、両チーム、得点も同じであることを確認します。指令番号だけが変わった場合や、送信結果が不明な場合は再送しません。得点後にボールを中央へ戻す処理は、この担当切替とは別です。

[#231 の実測](https://github.com/ibis-ssl/Duck/pull/231) はコミット `3c0b8b8019a1f7fffdd814dc82cb1c3c071e4f0b`、実行 ID `local-20261211T094903Z-d687c8e966be4cdd971c3b7d40574128` に対応する。対象９参照がない状態から取得、構築、Duck の Vision・Tracker と Crane の通信、回収を確認した。時計進行確認は `start_timeout`、終了値 1 だった。環境の成立と試合の進行は別々に記録する。イメージ、通信、回収の確認先は [Windows の試合手順](README.md#設定例と起動)を参照する。#231 の `--on-penalty` は #241 では未提供。`PK` 発生時の停止・続行の切り替えは別工程とする。

`--play-docker-match` の固定入力が不足している場合、`Proto` と Docker の読み取り検査で不足を確定し、実際に取得する固定 URL・コミット・参照・ハッシュ値、配置先と Docker 接続先を一つの計画として提示する。対話端末で明示的に `OK` を入力した場合だけ、その計画を再検査して取得・配置へ進む。拒否、入力終了、非対話端末、承認後の計画変更は取得や AppHost 起動の前に停止し、新しい計画は次回の明示的な起動で確認する。最初から入力が揃っていれば確認を省く。Windows 診断で固定 `Proto` や Docker イメージの不足も明示的に準備するコマンドは `--windows-match-diagnostic --prepare-missing` である。`--prepare-missing` はこの診断用であり、`--play-match` と `--play-docker-match` では受け付けない。

AppHost の実効参照名を取得前に固定値と照合し、同じ実効値を起動引数で渡す。ローカルの `appsettings` や実行時の基準ディレクトリ上書きによって解決不能なら停止する。各イメージ取得の直前に取得済み参照を除いた不足一覧と参照名・固定参照を再照合し、変化があればその取得を行わない。すべての配置・取得後は起動準備の前に両方を読み取り専用で再検査し、Docker 参照の変化は今回取得した固定参照の追加だけを許す。設定ディレクトリの読み取り拒否や列挙失敗は対象の場所を示して準備前に停止する。拒否、入力終了、非対話時、承認前後の計画不一致は対話端末での再実行方法を表示し、取得・配置・試合開始の前に停止する。`Proto` の保管領域がない場合は、既存の作業コピーと静的構成を先に検査し、公式 HTTPS URL から固定コミットを隔離領域に取得する。複数の不足があれば全件を取得後にまとめて検査し、既存の入力も含め再照合してから配置する。配置後も既存の起動前検査を行う。不一致や検査不能、取得・配置・清掃の失敗があれば起動を停止する。Docker は同じ接続先で手元の参照を先に照合する。`--play-docker-match` では実行サービス7件を個別の `PlatformReference` で取得し、RuntimeHost と RefereeDriver の `Dockerfile` 基底イメージ2件を固定 `PinnedReference`（上位参照）で取得する。`match-build-cm4-helper` は検証済み生成物がない、または古い場合にだけ計画へ含め、現行生成物があれば取得しない。Windows 診断で `--prepare-missing` を指定した場合は、設定で選んだ Simulator、CM4、Game Controller、Crane の参照と転送用基底イメージを照合し、不足分を取得する。転送用基底イメージには固定 `digest` を使う。

AutoRef の補助ファイルは `obj/Debug/net10.0` の入力記録と内容を確認し、AppHost のビルド後に `bin/Debug/net10.0` の実体もハッシュ照合する。ビルドが古い内容を残した場合は、検証済みの `obj` 出力から同じ `bin` 試験用ディレクトリ内だけを修復し、修復できなければ AppHost を起動しない。

既存の短時間試合設定と初期配置を使い、黄色を Crane とする。Duck の `Detection` 復号数と `Tracker` 送信数の増加、Crane の新しい `world model`、同じ `Compose` プロジェクトでの審判 UDP と Game Controller API を照合する。ホストの診断は HTTP 200 と `IsReady=false / Unattributed` が併存する。審判の `NORMAL_START` を同じ試合の GC API と照合し、GC の `RUNNING` を確認して試合継続へ進む。標準 Windows 試合では前後半の開始準備でボールだけを中央に置き、ロボットの位置・速度は書き換えない。キックオフ準備開始から `NORMAL_START` のローカル送信完了まで15秒、送信完了から審判 UDP と GC API の照合まで5秒、照合から `RUNNING` の確認まで10秒とし、期限超過した段階を結果に記録する。時計の減少は、前半または後半の同じハーフ内の記録から完走判定に用いる。成立後は前後半を進めて `POST_GAME` を待つ。上限到達、通信経路の未成立、中断はそれぞれ記録する。結果は `artifacts/duck-simulation/<run-id>/windows-match-result.json` に残し、停止処理はこの `Compose` プロジェクトの所有資源に適用する。
Windows 標準試合と Windows 診断では `--half-seconds` で各半、`--half-time-seconds` で休憩の秒数を指定する。Windows 標準試合では、試合時計の確認と試合の続行は同じ期限を使う。変更は実行ごとの通常戦の複製に限り、延長戦と元の設定は変更しない。`--play-docker-match` はどちらの指定も受け付けない。Windows 診断は正式受入とは扱わない。

開始診断はこの判定を変更しない。初期 Simulator 配置は実行 ID、送信前の Referee command/stage/counter/packet timestamp/残り時間、UDP payload の長さと SHA-256、ローカル送信開始・完了時刻を記録する。配置後の Vision は既存 RuntimeHost health endpoint の新しい復号数と実受信時刻を、開始条件の結果が確定してから別タスクで最大3秒観測する。送信完了 UTC と実受信 UTC の両方があり、後者が新しい場合だけ「配置送信後」と分類し、片方でも欠ければ時刻未確認と記録する。開始処理はこの観測を待たず、未観測や観測エラーでも試合判定を変えない。Game Controller 操作ごとに送信前後の状態と時刻、Referee UDP の command/stage/counter/packet timestamp/残り時間と受信時刻を関連付ける。Referee StageTimeLeft は未設定と明示0を区別する。WS 操作メソッドの完了は送信完了としてだけ扱い、Game Controller の応答とは表示しない。

### 得点後のセンター戻し

たとえば青が得点し、ボールが青の攻撃先のゴールに残っているとします。Windows 標準試合では次の順で進みます。

| 場面 | Duck の動作 |
| --- | --- |
| 審判が青に1点を加え、黄のキックオフを予告 | 得点確定が `HALT` 中なら次の `STOP` を待つ |
| 同じ `STOP` で中央からの距離が再開を妨げている | 審判 UDP と Game Controller の応答を2回照合し、ボールだけを中央に置く |
| 中央から再び離れ、同じ `STOP` で距離が再開を妨げている | 前回のローカル送信完了から1秒以上たった UDP と審判応答で、距離による待機を2回続けて確認する。同じ条件がそろうたびに再配置する |
| 審判が正式な配置を指示 | 中央戻しの待機を解除する。正式配置の補助が有効なら通常の配置処理で指定位置を扱う |
| ボールが中央に来た | 審判がキックオフの開始を判断する。Duck の中央戻しはボールだけを対象とする |

通常ハーフの残り時間が正で、得点が確定し、審判 UDP と Game Controller API が次のキックオフ担当と明示的な中央座標 `(0, 0)` で一致したときに送信候補とします。再送には直前のローカル送信完了が必要です。その完了から1秒以上たった観測を再配置の判定に使います。転送先は起動時に確認したものを使います。

[設定と起動手順](README.md#配置補助と-crane-の録画を選ぶ)にある `Testing:WindowsMatch` の `GoalCenterPlacement` は得点後の中央戻し、`OfficialBallPlacement` は正式配置の補助を指定します。標準の `--play-match` ではどちらも既定で有効です。

`OfficialBallPlacement: false` にすると、審判の正式配置指令に対する最初の自動送信と、担当交代後の自動送信が止まります。設定にかかわらず、審判が配置指令と再開を判断し、Duck は `STOP` 中の明示的な手動配置に対応します。Windows 診断起動と Linux の試合はそれぞれ従来の処理を使います。

実効値は `windows-match-result.json` の `goalCenterPlacement` と `officialBallPlacement`、中央戻しの送信時刻は MCAP の `/match/placement-send` の `GOAL_CENTER` で確認します。添付 `goal-center-observations.json` は同じ得点後の停止を1行にまとめます。`sentAtUtc` は最初の送信完了、`sendTimesUtc` は時刻が判明した全送信です。次の項目には、その得点後に観測できた時刻や位置を記録します。観測できなかった項目は `null` です。配置の成功は、送信記録とその後の観測を分けて確認します。

- `centerObserved`：中央戻しの送信後、開始や別の指令より前にボールが1個だけ中央から150 mm以内に見えた時刻と位置。同じカメラで、それまでの最新より新しい撮影を2回以上受けた場合に記録します。この値が示すのはカメラがボールを中央付近で観測した時刻と位置です。
- `prepareKickoffAtUtc`、`normalStartAtUtc`、`clockAdvancedAtUtc`：予告どおりの準備、開始、同じ開始指令での残り時間減少。中央戻しを判断した停止から続く指令だけを記録します。

前後関係は受信時刻で判定し、審判の通知は中央戻しを判断した `STOP` からたどります。中央到達の観測対象は送信完了後から、同じ審判の新しい正式配置指令または試合開始の前までです。その指令が送信完了より前か同時に届いた場合、対象区間は空です。同じカメラの撮影時刻は元データのまま比較し、遅れて届いた古い撮影を除きます。

配置性能を比較する試験では、評価したい配置の補助を無効にします。

### Linux フル試合 CI の進行証跡

Linux の試合コントローラーは、既存の初回キックオフ手順で取得した `NORMAL_START` のステージ、指令番号、UDP パケット時刻を `initialKickoff` に保存する。その後の前半で、審判 UDP と GC API の指令がともに `NormalStart` またはともに `ForceStart` で、API のフェーズが `Running` の二点を採る。二点の指令と指令番号は同じで、UDP 時刻は初回キックオフより後かつ増加し、正の残り時間は厳密に減少する。再開の `ForceStart` は初回キックオフより後の指令番号を必要とする。

CI は `match-result.json` のキックオフ、時計の二点、`POST_GAME` と、録画・資源ログを確認したゲート結果を照合する。試合時間の上限到達は不合格。既存の `MATCH_TRANSITION` ログに実行 ID と採用した二点を出し、証跡が欠けた場合は重複を除いた棄却理由を出す。

旧採取規則の [run 45506489489](https://github.com/ibis-ssl/Duck/actions/runs/45506489489) では、初回キックオフ、前半の `ForceStart / Running`、黄 1–0 青での `POST_GAME`、証跡保存まで確認した。必須ゲートは `MATCH_IN_PLAY_PROGRESS_MISSING` で失敗した。当時の時計の生値と、`NormalStart / Running` の有効な二点が採れなかった理由は未確認。合成試験では従来の規則が正常キックオフ後の `ForceStart / Running` における時計の減少を採取しないことを再現した。

### 2026-11-18の先行版実測（PR #146 現行候補の受入とは別）

2026-11-18の先行版では、Windows上のRuntimeHostがビジョンデータ643件を復号し、トラッカーデータ315件を送信しました。これは先行版の実測で、PR #146 の現行候補の受入結果ではありません。Game Controllerのログには形状の更新とトラッカー送信元の切替が残っています。Craneはトラッカーを検出し、CM4の応答受信を記録しています。同日のCM4所有側だけを再作成した後、公開UDPポートが変わった状態で通信が復旧しました。これは11月18日の旧版で得た結果です。

### PR #146 現行候補の受入状況

PR #146 の現行候補では本人指示により受入を実施していません。11月18日の実測は先行版で得た結果であり、この候補の受入結果として扱いません。

### 2026-11-19に中断した別候補の実機確認

11月19日の実機確認は候補 `d04be004683775209a319bacccb968677cfe7578` を起動後、CM4の再作成前に`Ctrl+C` で中断しました。製品側でビジョンデータ、トラッカーデータ、CM4の応答を受信した確認、パケット件数、再作成後の通信復旧は採取していません。AppHostの記録値は0、端末の終了値は1で、出力回収は別に記録されています。この候補の実機受入は未完了です。[課題 #128 の旧版記録](https://github.com/ibis-ssl/Duck/issues/128)、[課題 #136 の実機中断記録](https://github.com/ibis-ssl/Duck/issues/136)。

比較資料: [標準構成の既存実機検証](../reports/issue128-standard-dcp-helper-free-20261118.md)、[Windows と Docker 間の既存測定](../reports/issue128-relay-free-direct-path-20261118.md)。

## Windows 標準試走の録画と再生

標準の `--play-match` は、起動時に受信専用の録画を自動で開始します。
ビューワーの表示フィルターは収録対象に影響しません。

| 記録するもの | 意味 |
| --- | --- |
| Vision、Duck・TIGERs・ER-ForceのTracker | Visionの複数カメラを含む生受信パケットと受信時刻、3系統それぞれのTracker出力を保存する。未受信の入力は補わない。 |
| 審判指令、Duckの配置指令送信 | 審判から受け取った指令と、シミュレーターへの送信記録を別の時系列に置く。送信を配置成功とは扱わない。 |
| 実際に使った試合設定と終了結果 | `match-settings.json` と設定の原本を同じMCAPに添付する。前後半の秒数と、ビューワー独自の自動配置およびDuckの配置補助を区別する。 |

### 自動審判の判定と試合指令を見比べる

標準の Windows 試合（`--play-match`）では、試合ごとの `match-engine.json` で ER-Force の既知の判定を記録専用（`BEHAVIOR_LOG`）に設定し、試合録画に収録します。Game Controller の投票は従来の TIGERs 採用条件で進みます。Windows 診断モードの録画は従来の系列を使います。

例えばボールが外に出たときは、同じ MCAP の次の 2 系列を時刻で照合します。

| 確認したいこと | 系列と読み方 |
| --- | --- |
| 誰が何を判定したか | `/match/gc/autoref-event` の `origins` と `eventType` を見る。`logged` は記録のみ、`proposed` は提案、`accepted` は提案グループの採用を示す。 |
| 実際にどの指令が配信されたか | `/match/referee` の審判 UDP で、Game Controller が停止を指示した時刻と指令を確認する。 |

録画の確定時に Game Controller の `state-store.json.stream` を読み、録画区間内の判定を元の記録時刻で保存します。
補助の状態ファイルがない場合は既存の試合録画を確定します。読み取りが途中で止まった場合は、読み取れた分を加えて確定します。

### 録画の確定

録画は既存転送と別の受信ソケットで行い、試合進行に指令を送りません。
`--play-match` では出力ディレクトリ、Composeバインド、5系統の受信、ファイルの確定までを必須にし、録画なしへ切り替えて続行しません。
録画エラーは転送プロセスを失敗させ、試走の結果も失敗として残します。保存できた受信行と一次エラーをJSONL部分記録および転送サービスログに保持します。

終了時は `recording/match-capture.mcap` を確定します。時間切れでも5系統が受信され、録画が閉じていればその試合の記録を保存します。
入力系統の欠落や途中停止では `match-capture.incomplete.mcap` として明示し、既知の受信行・不足系統・試合設定・失敗段階を含めます。停止行のないJSONL部分記録も、不完全MCAPへ検査付きでまとめます。元のJSONL部分記録は確定後も残し、正常な試合や完成録画とは扱いません。
録画結果は試合結果とは別に `windows-match-recording-result.json` に保存します。`status` は `complete`、`incomplete`、`missing`、`finalization_failed` のいずれかです。`archives` に試行ディレクトリからの相対パスを記録し、`complete` 以外はコマンドも失敗とします。
転送コンテナを再作成した場合は、各世代の原本を `recording/segment-*` に残し、回収できた区間ごとにMCAPを作り、区間の確定状態と試走全体の中断理由を別々に記録します。配置送信は、記録時刻が一つの区間にだけ含まれる場合にその区間に記録します。該当区間がない、複数区間に該当する、または時刻が不明な送信は試走全体の録画結果に残します。部分JSONLの末尾に改行のない壊れたJSONがあれば、その行を原本に残して先頭の完全な行を回収します。途中の壊れた行は変換エラーとします。
試走に録画の分断がある場合、各MCAPの `/match/manifest` に `completionStatus: incomplete` と `interruptionReason: capture_restarted` を記録し、`/match/capture-status` にも `capture_incomplete` イベントを出します。区間自体の確定状態と中断理由は `segmentCompletionStatus` と `segmentInterruptionReason` に記録します。停止行がない場合も、完全な受信行で5系統を確認できれば `allReceived: true` と記録し、録画の中断状態も保持します。

RuntimeHostの既存録画設定と通常運用は変更しません。RuntimeHostが異常終了したときは、既存の`.mcap.partial`をまず全体検証します。検証に通る完成構造だけを同一バイトの`.mcap.incomplete`として確定し、読み戻し検証します。通常再生はこの不完全名を拒否します。検証できない途中構造は元の`.mcap.partial`に残し、削除・完成扱いしません。この確定は構造が読めることを示すだけで、試合や全ソースの録画完了を意味しません。

本人専用の再生ページへのアップロードでは、元のMCAPを送らず、再生に必要な座標・審判・配置指令と試合設定だけを抽出します。
試合設定がない旧ファイルは「未記録」と表示し、推測で補いません。

### 初回キックオフの提示待ち

Game Controller が最初のキックオフを提示するまで、Windows の AppHost は受信済みの審判指令と、管理 API が返す次の操作を照合します。たとえば `STOP` が2回続いてから操作が可能になった場合、周回ごとに待ち2件と成立1件を残します。

AppHost は各周回を診断送信器に渡すと同時に、開始待ちの表示用記録をメモリに保持します。送信器は既存の診断 HTTP 経由で RuntimeHost に送り、RuntimeHost が補助 MCAP に記録します。試合進行は既存の観測と送信を使います。診断の HTTP 応答とディスクへの書き込みは送信側と RuntimeHost が処理し、試合進行は次の処理へ進みます。録画を確定するとき、開始待ちの表示用記録は試合用 MCAP の `/duck/match/loop_diagnostic` に保存します。

周回番号、管理 API の取得時刻、判定結果を記録します。読取りに失敗した周回には、当該試行の失敗を記録し、取得できなかった観測値を空にします。終了記録では最終試行と最終有効観測の周回番号を区別します。録画が分断された場合は時刻が一意に属する区間だけに記録し、保存できなかった周回数を `windows-match-recording-result.json` の `unarchivedKickoffOffers` で確認できます。

`matchOutcome` は試合進行の判定結果です。実行全体の成否は `windows-match-result.json` の保存結果と終了コードも確認します。結果の保存に失敗した実行は `evidence_failed` になる場合があります。

録画確定前に AppHost が異常終了した場合、RuntimeHost 側で確定した補助ファイルは独立した証跡として扱います。メモリだけに残った表示用記録は AppHost とともに失われます。

### 試合用録画と RuntimeHost の補助診断

| ファイル | 系列と役割 |
| --- | --- |
| `recording/match-capture.mcap` | 試合用の主録画です。Vision・追跡・審判に加え、`/duck/match/loop_diagnostic` に AppHost の初回キックオフ提示待ちと試合結果を保存します。`/duck/match/runtime_loop_diagnostic` は補助 MCAP と照合できた周回と終了記録だけを収録します。 |
| `loop-diagnostics/duck-match-loop-<runId>.mcap` | RuntimeHost が既存の診断書き込み処理で作る補助原本です。本文ログとは別の `/duck/match/loop_diagnostic` に、初回キックオフの提示待ちを含む試合全体の型付き診断を保存します。結合後も原本を残します。 |

初回キックオフの提示待ちは二つの系列に現れます。同じ判断の表示用記録と型付き原本なので、主録画で周回数を集計するときは目的に応じて片方の系列を使います。

試合用録画を一つのファイルとして確定できる場合に、補助 MCAP を結合します。起動時の試合 ID、保存済みの試合結果、書き込み世代、送信台帳を照合し、同じ読み取りで取得した JSON と観測時刻・発行時刻・順序番号を保存します。補助 MCAP がない場合、読めない場合、試合・世代が異なる場合は、回収できた元の Vision・審判の録画と試合成否を維持します。試合用録画が未完了または分断の場合も、元の記録だけを回収します。`windows-match-recording-result.json` の `runtimeLoopJoin: verified` が結合済みを示します。

送信と照合の詳細は [試合ループ診断の設計](issue-208-match-loop-diagnostics-design.md) を参照してください。
