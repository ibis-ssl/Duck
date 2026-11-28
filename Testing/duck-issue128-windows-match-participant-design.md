# Duck #128 Windows 標準試合の参加者構成

## 目的

Windows の .NET 10 と Docker Desktop (Linux/amd64) で、`dotnet run --file scripts/start-duck-simulation.cs -- --play-match` の一コマンドから必要な参加者を起動し、既存の試合規則で完走を確認できる構成にする。配置停止の原因は未特定である。構成比較と実測は[レビュー用記録](../reports/issue128-windows-participant-design-review.md)に分離する。

## 実装方針

![全体構成と変更範囲](duck-issue128-participants-overview.dio.svg)

Windows 側の試合制御 `WindowsDevelopmentMatch` と外部 Duck RuntimeHost を維持する。標準試合のときだけ Blue と AutoRef を既存 Compose ネットワークへ追加する。既存の `SimulationControlDatagramRelay` を中継専用ホストとして同ネットワークに置き、名前を `match-controller` とする。Docker 側の試合制御は登録しない。通常 base と既存の直接 match は従来どおりとする。

![準備から試合までの順序](duck-issue128-participants-flow.dio.svg)

## 実装詳細

### 固定入力

現在の Windows 固定入力5件と、既存 Linux の固定入力を以下に照合する。固定参照は一覧の digest、選択対象は明示した Linux/amd64 digest とする。タグだけの存在を準備済みとみなさない。

| 用途 | 参照名 | 固定参照 | Linux/amd64 digest | 適用範囲 |
| --- | --- | --- | --- | --- |
| simulator | `ghcr.io/ibis-ssl/framework-simulatorcli:a52b6bd` | `ghcr.io/ibis-ssl/framework-simulatorcli@sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79` | `sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554` | Windows 固定入力 |
| cm4-sim | `ghcr.io/ibis-ssl/orion-cm4-sim:d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a` | `ghcr.io/ibis-ssl/orion-cm4-sim@sha256:aef193194cce7c1c3729ac344065945b3d92c0a7ccdca0d5036cc472a8bfa61a` | `sha256:e67b773e8b1391d755ec93d4dce30af074481fe02c1cdca21754aa1273c6223b` | Windows 固定入力 |
| game-controller | `robocupssl/ssl-game-controller:3.20.3` | `robocupssl/ssl-game-controller@sha256:d62d772de063c2951f600a0b7898803f97822f4f46a412a731e42f7d82a99dc7` | `sha256:bd0d621373098bbf6f27243a2c1b9a219d6402a96dd30b9825ded5258c106721` | Windows 固定入力 |
| crane | `ghcr.io/ibis-ssl/crane:scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d` | `ghcr.io/ibis-ssl/crane@sha256:db6ab99009f98003c2f078e5d0820004a8e726c7a293965e7022ecfdb1bb2a49` | `sha256:ce12b180bc689c792178b9c0990038f5f3acab9fd461f914356167cd170d47ac` | Windows 固定入力 |
| transfer-base | `mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3` | `mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3` | `sha256:1bac183f0f5e1b7dd58cf1083fa79e6310d47afe3ca5c9130c910ebba7720929` | Windows 固定入力 |
| Blue | `tigersmannheim/sumatra:latest` | `tigersmannheim/sumatra@sha256:9ad3f65410f1c33b5b00400390dd3fb85c35ba6d76500fa68b4d51b4c3cd90c1` | `sha256:0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c` | Linux 固定版、Windows 採用未決 |
| AutoRef | `tigersmannheim/auto-referee:latest` | `tigersmannheim/auto-referee@sha256:e3571a2c10218522483d25261426681dd75a734f66c0c85877fec61481a158a3` | `sha256:96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d` | Linux 固定版、Windows 採用未決 |
| 中継用基底候補 | `mcr.microsoft.com/dotnet/aspnet:10.0` | `mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca` | `sha256:f879b8a9cb3f6694b8b0c9fa530eb0c39d8920db09c05a7edbd6c4c6c104ae1b` | 既存 Dockerfile の固定版、Windows 基底の採用未決 |

出典: Windows の5件は [prepare-match-inputs.cs](../scripts/prepare-match-inputs.cs) の `WindowsFixedImagePins`、残り3件は [linux-image-lock.json](Duck.Testing.AppHost/linux-image-lock.json) の `sumatra`、`tigers-auto-referee`、`dotnet-aspnet`。Blue と AutoRef の選択 digest は [BaseSimulationResourceRegistration.cs](Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs) の MatchMode と一致する。中継の基底候補は [既存 Dockerfile](Duck.Testing.RefereeDriver.Host/Dockerfile) の FROM と一致するが、Windows 用の固定入力としての採用は未確定である。

中継の実行形式は既存 RefereeDriver Host の Linux 向け Release 発行成果物を利用するコンテナを候補とする。既存 Dockerfile の再利用に必要な基底と発行・構築経路を確定してから準備計画へ含める。

### 構成と通信

| 用途 | 設定と影響 |
| --- | --- |
| Blue | 既存 Sumatra の青 AI 設定。Vision `224.5.23.2:10020`、Referee `224.5.23.1:11003` を受信。既存の `sumatra-user.xml` の固定宛先 `match-controller` を保持 |
| AutoRef | 既存 Tigers AutoRef の active 設定。上記 Vision、Referee と Tracker `224.5.23.2:11010` を受信。既存 GC への登録を確認 |
| 中継 | `SimulationControlRelay:Enabled=true`、`RefereeDriver:Enabled=false`。UDP 10300/10301 を既存 simulator に中継。試合制御・審判 worker を起動しない |
| Windows 試合制御 | GC 制御 API の既存 loopback 経路、外部 Duck の新鮮な Vision/Tracker、Crane 自身の受信確認を保持。追加参加者の起動・受信・登録状態も確認してから試合を開始 |

設定の根拠は [既存参加者登録](Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs)、[Sumatra 設定](Duck.Testing.AppHost/Fixtures/match/sumatra-user.xml)、[中継専用ホスト](Duck.Testing.RefereeDriver.Host/RefereeDriverApplication.cs)。

### 変更境界と準備

- CM4 イメージ、標準 Crane 固定版、外部 Duck、試合時間、ボール配置と停止判定、既存録画は変更しない。SSL recorder や AutoRef 録画用 JAR、別形式の記録を追加しない。
- 標準試合の参加者登録は base の固定入力・構成と独立させる。必要な追加固定入力を既存の読み取り計画へ明示し、承諾前に取得・生成・起動しない。承諾後も対象と実効接続先を再確認し、計画外の取得を拒否する。
- 最小の承認範囲は、既存 Blue と AutoRef の固定版を標準試合の準備対象に加えること、および既存中継ホストの実行形式と基底を選定して準備対象に加えること。新タグや固定版の変更は不要。基底の採用と発行・構築手順は確定後に承認対象とする。

## 受け入れ条件・テスト計画

| ID | 試験 | 期待結果 |
| --- | --- | --- |
| T-01 | 構成モデル（標準試合、通常 base、直接 match） | 標準試合だけ追加参加者・中継を持つ。既存構成と録画は不変 |
| T-02 | 公開準備入口の合成入力（全揃い、欠落、固定参照不一致、承諾後変化） | 既存固定入力を再利用し、承諾外の副作用なし。異常なら起動前に停止 |
| T-03 | 中継の単体・合成通信と構成モデル | 同じネットワークで固定宛先、UDP 10300/10301、simulator への経路を確認。既存制御 worker が二重起動しない |
| T-04 | 起動と準備判定の回帰 | 外部 Duck・Crane の既存観測と参加者の生存・受信・登録を確認。欠落時は試合開始しない |
| T-05 | Windows 実試合 | 一コマンドで準備から既存配置・再開・時計進行・試合完了まで観測。停止時は参加者、通信、審判状態を記録 |

T-01〜T-04 が緑になり、基底と追加固定入力の承認、所有範囲・接続先の確認が済んでから、別途承認された Windows 実機で T-05 を行う。構成モデルの成功は実通信や完走の証明とはしない。
